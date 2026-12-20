using System.Net;
using System.Net.Sockets;
using System.Text;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Gpu;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

public class TcpOverflowGpuReaderTests
{
    private const string TwoGpus = "0, 11164, 11264, 0, NVIDIA GeForce GTX 1080 Ti\n1, 5045, 5120, 2, Quadro P2200\nmac, 0a:1b:2c:3d:4e:5f\n";

    private readonly ListLogger<TcpOverflowGpuReader> _logger = new();
    private IReadOnlyList<string> _macAddresses = [];

    private async Task<IReadOnlyList<OverflowGpuReading>> ReadFromAsync(Func<NetworkStream, Task> answer, int timeoutMilliseconds = 5000)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await answer(client.GetStream());
        });

        var readings = await new TcpOverflowGpuReader(_logger).ReadAsync(
            "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port, timeoutMilliseconds, CancellationToken.None);
        await serving;
        _macAddresses = readings.MacAddresses;
        return readings.Gpus;
    }

    // The reply can arrive in pieces: it ends when the far end closes, not at the first read.
    [Fact]
    public async Task EveryGpuInTheReplyIsRead()
    {
        var readings = await ReadFromAsync(async stream =>
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(TwoGpus[..20]));
            await stream.FlushAsync();
            await Task.Delay(50);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(TwoGpus[20..]));
        });

        Assert.Equal([new(0, 11164, 0), new(1, 5045, 2)], readings);
        Assert.Equal(["0a:1b:2c:3d:4e:5f"], _macAddresses);
        Assert.Empty(_logger.Entries);
    }

    [Theory]
    [InlineData("")]
    [InlineData("NVIDIA-SMI has failed because it couldn't communicate with the NVIDIA driver.\n")]
    public async Task AReplyWithoutAGpuReadsAsNone(string reply)
    {
        Assert.Empty(await ReadFromAsync(stream => stream.WriteAsync(Encoding.ASCII.GetBytes(reply)).AsTask()));
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("without any readable GPU", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnEndlessReplyIsCutOff()
        => Assert.Equal(3, (await ReadFromAsync(async stream =>
        {
            try
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("0, 1, 2, 3, A\n1, 1, 2, 3, B\n2, 1, 2, 3, C\n" + new string('x', 1024 * 1024)));
            }
            catch (IOException)
            {
                // The reader hanging up early is the point.
            }
        })).Count);

    [Fact]
    public async Task AServerThatNeverAnswersTimesOut()
    {
        var release = new TaskCompletionSource();
        var reading = ReadFromAsync(_ => release.Task, timeoutMilliseconds: 100);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        release.SetResult();

        Assert.Empty(await reading);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("timed out", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AServerThatIsOffReadsAsNone()
    {
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        Assert.Empty((await new TcpOverflowGpuReader(_logger).ReadAsync("127.0.0.1:" + port, 2000, CancellationToken.None)).Gpus);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("could not be read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACancelledRequestIsCancelledRatherThanBlamedOnTheServer()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new TcpOverflowGpuReader(_logger).ReadAsync("127.0.0.1:5051", 2000, cancelled.Token));
        Assert.Empty(_logger.Entries);
    }

    [Theory]
    [InlineData("gpu.example:5051", "gpu.example", 5051)]
    [InlineData(" 192.0.2.10:1 ", "192.0.2.10", 1)]
    [InlineData("[2001:db8::1]:65535", "2001:db8::1", 65535)]
    public void AnAddressIsHostAndPort(string address, string expectedHost, int expectedPort)
    {
        Assert.True(TcpOverflowGpuReader.TryParseAddress(address, out var host, out var port));
        Assert.Equal((expectedHost, expectedPort), (host, port));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("gpu.example")]
    [InlineData(":5051")]
    [InlineData("[]:5051")]
    [InlineData("gpu.example:0")]
    [InlineData("gpu.example:65536")]
    [InlineData("gpu.example:http")]
    public async Task AnythingElseIsNotConnectedTo(string? address)
    {
        Assert.Empty((await new TcpOverflowGpuReader(_logger).ReadAsync(address!, 2000, CancellationToken.None)).Gpus);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("is not host:port", StringComparison.Ordinal));
    }

    [Fact]
    public void AGpuThatCannotSayHowItIsDoingIsLeftOut()
        => Assert.Equal(
            [new OverflowGpuReading(2, 5000, 1)],
            NvidiaSmiOutputParser.ParseOverflowServer("0, [N/A], 11264, 0, A\n1, 5000, 5120, [N/A], B\n2, 5000, 5120, 1, C, with a comma\nshort, row\n-1, 5, 5, 5, D").Gpus);

    [Fact]
    public void OnlyRealNetworkCardsAreRemembered()
        => Assert.Equal(
            ["0A-1B-2C-3D-4E-5F", "0a:1b:2c:3d:4e:60"],
            NvidiaSmiOutputParser.ParseOverflowServer("mac, 0A-1B-2C-3D-4E-5F\nmac, 0a:1b:2c:3d:4e:60\r\nmac, 00:00:00:00:00:00\nmac, nonsense\nmac,\nother, 0a:1b:2c:3d:4e:61").MacAddresses);

    [Fact]
    public void NoReplyIsNoGpus() => Assert.Empty(NvidiaSmiOutputParser.ParseOverflowServer(null).Gpus);
}

public class OverflowClientProbeTests
{
    private static async Task<string?> ProbeAsync(string body, int timeoutMilliseconds = 5000)
    {
        var path = Path.Combine(Path.GetTempPath(), "transcode-guard-client-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        try
        {
            return await new OverflowClientProbe(NullLogger<OverflowClientProbe>.Instance).ExplainUnusableAsync(path, timeoutMilliseconds, CancellationToken.None);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [UnixFact]
    public async Task AClientThatAnswersCanBeUsed()
        => Assert.Null(await ProbeAsync("[ \"$*\" = -version ] && echo 'ffmpeg version 8.1.3-Jellyfin'"));

    [UnixFact]
    public async Task AClientThatCannotReachItsServerSaysWhy()
        => Assert.EndsWith("exited with code 1: dial tcp: connection refused", await ProbeAsync("echo 'dial tcp: connection refused' >&2; exit 1"), StringComparison.Ordinal);

    [UnixFact]
    public async Task AClientThatHangsIsGivenUpOn()
        => Assert.EndsWith("did not respond within 200 ms", await ProbeAsync("sleep 30", 200), StringComparison.Ordinal);

    [Fact]
    public async Task AMissingClientCannotBeUsed()
        => Assert.Contains("is not available", await new OverflowClientProbe(NullLogger<OverflowClientProbe>.Instance)
            .ExplainUnusableAsync("/nowhere/ffmpeg", 1000, CancellationToken.None), StringComparison.Ordinal);
}

public class EncoderRouteTests
{
    private const string OwnPath = "/usr/lib/jellyfin-ffmpeg/ffmpeg";

    private static IMediaEncoder Encoder(out ScriptedProxy script)
    {
        var encoder = ScriptedProxy.Create<IMediaEncoder>(out script);
        script.Handlers["get_EncoderPath"] = _ => OwnPath;
        return encoder;
    }

    // Jellyfin's manager awaits before it reads the path, and starts of several jobs overlap.
    private static async Task<string> ReadPathLikeJellyfinAsync(IMediaEncoder encoder)
    {
        await Task.Delay(Random.Shared.Next(1, 10));
        return encoder.EncoderPath;
    }

    [Fact]
    public async Task EachLaunchSeesItsOwnPath_AndNothingElseDoes()
    {
        var route = new EncoderRoute();
        var routed = route.TryWrap(typeof(TakesAnEncoder), Encoder(out _))!;

        var paths = await Task.WhenAll(Enumerable.Range(0, 300).Select(async index => index % 3 == 0
            ? (OwnPath, await ReadPathLikeJellyfinAsync(routed))
            : ("/gpu" + index, await route.RunAsync("/gpu" + index, () => ReadPathLikeJellyfinAsync(routed)))));

        Assert.All(paths, path => Assert.Equal(path.Item1, path.Item2));
        Assert.Equal(OwnPath, routed.EncoderPath);
        Assert.True(route.IsInstalled);
    }

    [Fact]
    public void EverythingElseReachesJellyfinsEncoder_WithItsOwnExceptions()
    {
        var routed = new EncoderRoute().TryWrap(typeof(TakesAnEncoder), Encoder(out var script))!;
        script.Handlers["get_IsPkeyPauseSupported"] = _ => true;
        script.Handlers["GetTimeParameter"] = _ => throw new FormatException("the encoder's own");

        Assert.True(routed.IsPkeyPauseSupported);
        Assert.Equal("the encoder's own", Assert.Throws<FormatException>(() => routed.GetTimeParameter(1)).Message);
    }

    // A constructor argument the manager does not take would keep Jellyfin from building it.
    [Fact]
    public void AManagerThatTakesNoEncoderIsLeftAlone()
    {
        var route = new EncoderRoute();

        Assert.Null(route.TryWrap(typeof(TakesNoEncoder), Encoder(out _)));
        Assert.Null(route.TryWrap(typeof(TakesAnEncoder), null));
        Assert.False(route.IsInstalled);
    }

    private sealed class TakesAnEncoder(IMediaEncoder encoder)
    {
        public IMediaEncoder Encoder { get; } = encoder;
    }

    private sealed class TakesNoEncoder;
}

public sealed class OverflowServersTests : IDisposable
{
    private const string Address = "gpu.example:5051";
    private const string Mac = "0a:1b:2c:3d:4e:5f";

    private readonly FakeOverflowGpuReader _reader = new(new OverflowGpuReading(0, 11164, 0)) { MacAddresses = [Mac] };
    private readonly FakeWakeOnLan _wake = new();
    private readonly TestOverflowServerStore _store = new();
    private readonly ListLogger<OverflowServers> _logger = new();
    private readonly PluginConfiguration _config = new()
    {
        EnableGpuOverflow = true,
        OverflowGpus =
        [
            new OverflowGpu { ClientPath = "/a", StatsAddress = Address },
            new OverflowGpu { ClientPath = "/b", StatsAddress = " GPU.example:5051 ", GpuIndex = 1 },
            new OverflowGpu { ClientPath = "/c" },
            null!
        ]
    };

    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() => _store.Dispose();

    private OverflowServers Create() => new(_reader, _wake, _store.Open(), _logger, () => _now);

    private async Task SeeThenLoseAsync()
    {
        Assert.NotEmpty(await Create().ReadAsync(_config, Address, CancellationToken.None));
        _reader.Readings = [];
        _reader.MacAddresses = [];
    }

    // Asleep is exactly when it cannot be asked, and Jellyfin may have restarted since.
    [Fact]
    public async Task AServerSeenBeforeIsWoken_EvenAfterARestart()
    {
        await SeeThenLoseAsync();

        Assert.Empty(await Create().ReadAsync(_config, Address, CancellationToken.None));

        Assert.Equal(["gpu.example " + Mac], _wake.Woken);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("sent a Wake-on-LAN packet to gpu.example", StringComparison.Ordinal));
    }

    // The card that wakes a server may be another one than its address belongs to.
    [Theory]
    [InlineData(" 192.0.2.250 ", "192.0.2.250")]
    [InlineData(" ", "gpu.example")]
    [InlineData(null, "gpu.example")]
    public async Task TheWakeAddressReplacesTheServersOwn(string? wakeAddress, string expected)
    {
        await SeeThenLoseAsync();
        _config.OverflowGpus = [new OverflowGpu { ClientPath = "/a", StatsAddress = Address, WakeAddress = wakeAddress! }];

        await Create().ReadAsync(_config, Address, CancellationToken.None);

        Assert.Equal([expected + " " + Mac], _wake.Woken);
    }

    // Entered by hand, so a server that is asleep the first time it is needed wakes too.
    [Fact]
    public async Task AServerNeverSeenIsWokenByTheMacAddressOnItsGpu()
    {
        _reader.Readings = [];
        _config.OverflowGpus[0].MacAddress = " 02:00:5E:10:00:01 ";
        _config.OverflowGpus[0].WakeAddress = "192.0.2.250";
        _config.OverflowGpus[1].MacAddress = "02:00:5e:10:00:01";
        _config.OverflowGpus[1].WakeAddress = "192.0.2.250";
        var servers = Create();

        await servers.ReadAsync(_config, Address, CancellationToken.None);

        Assert.Equal(["192.0.2.250 02:00:5E:10:00:01"], _wake.Woken);
        Assert.True(servers.IsWaking(Address));
    }

    [Fact]
    public async Task GpusWithTheirOwnWakeSettingsEachGetAPacket()
    {
        await SeeThenLoseAsync();
        _config.OverflowGpus[0].MacAddress = "02:00:5e:10:00:01";
        _config.OverflowGpus[1].WakeAddress = "192.0.2.250";

        await Create().ReadAsync(_config, Address, CancellationToken.None);

        Assert.Equal(["gpu.example 02:00:5e:10:00:01", "192.0.2.250 " + Mac], _wake.Woken);
    }

    // A server that never comes up must not keep viewers waiting for it, however often they try.
    [Fact]
    public async Task AServerIsWakingUntilItAnswers_OrHasHadLongEnough()
    {
        await SeeThenLoseAsync();
        var servers = Create();
        async Task<bool> WakingAfterAsync(TimeSpan wait)
        {
            _now += wait;
            await servers.ReadAsync(_config, Address, CancellationToken.None);
            return servers.IsWaking(Address);
        }

        Assert.False(servers.IsWaking(Address));
        Assert.True(await WakingAfterAsync(TimeSpan.Zero));
        Assert.True(await WakingAfterAsync(TimeSpan.FromMinutes(2)));
        Assert.False(await WakingAfterAsync(TimeSpan.FromMinutes(1)));
        Assert.True(await WakingAfterAsync(TimeSpan.FromMinutes(7)));

        _reader.Readings = [new(0, 11164, 0)];
        Assert.False(await WakingAfterAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task AServerNeverSeenCannotBeWoken()
    {
        _reader.Readings = [];
        _reader.MacAddresses = [];

        await Create().ReadAsync(_config, Address, CancellationToken.None);

        Assert.Empty(_wake.Woken);
        Assert.False(_store.Open().Recall(Address).Count > 0);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("no MAC address is set for its GPUs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASilentServerIsWokenAgainOnlyAfterAWhile()
    {
        await SeeThenLoseAsync();
        var servers = Create();

        for (var second = 0; second < 18; second += 3)
        {
            await servers.ReadAsync(_config, Address, CancellationToken.None);
            _now += TimeSpan.FromSeconds(3);
        }

        Assert.Equal(2, _wake.Woken.Count);
    }

    [Fact]
    public async Task WithWakingSwitchedOffNothingIsSent()
    {
        await SeeThenLoseAsync();
        _config.WakeOverflowServers = false;
        var servers = Create();

        await servers.ReadAsync(_config, Address, CancellationToken.None);
        await servers.PrepareAsync(_config);

        Assert.Empty(_wake.Woken);
    }

    [Fact]
    public async Task AnAddressThatIsNotOneIsNotWoken()
    {
        _reader.Readings = [];

        await Create().ReadAsync(_config, "gpu.example", CancellationToken.None);

        Assert.Empty(_wake.Woken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APacketThatCouldNotBeSentIsSaid(bool hangs)
    {
        await SeeThenLoseAsync();
        _config.GpuCheckTimeoutMilliseconds = 50;
        _wake.Result = hangs
            ? async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return 1;
            }
        : _ => Task.FromResult(0);

        Assert.Empty(await Create().ReadAsync(_config, Address, CancellationToken.None));

        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("no Wake-on-LAN packet could be sent", StringComparison.Ordinal));
    }

    // Two GPUs in one server are one machine to wake.
    [Fact]
    public async Task PreparingAsksEachServerOnce_AndNotAgainForAWhile()
    {
        var servers = Create();

        await servers.PrepareAsync(_config);
        await servers.PrepareAsync(_config);
        Assert.Equal(1, _reader.ReadCount);

        _now += TimeSpan.FromSeconds(30);
        await servers.PrepareAsync(_config);
        Assert.Equal(2, _reader.ReadCount);
    }

    [Fact]
    public async Task PreparingNeverFails()
    {
        _reader.Failure = new InvalidOperationException("boom");
        await Create().PrepareAsync(_config);
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Error);

        _config.OverflowGpus = null!;
        await Create().PrepareAsync(_config);
    }

    [Fact]
    public void AServersNetworkCardsAreReplacedWhenTheyChange()
    {
        var store = _store.Open();
        store.Remember(Address, [Mac]);
        File.Delete(_store.DataFile);
        store.Remember(Address, [Mac.ToUpperInvariant()]);
        store.Remember(Address, []);
        Assert.False(File.Exists(_store.DataFile), "nothing changed, so nothing is written");

        store.Remember(Address, ["0a:1b:2c:3d:4e:60"]);

        Assert.Equal(["0a:1b:2c:3d:4e:60"], _store.Open().Recall(Address.ToUpperInvariant()));
        Assert.Empty(_store.Open().Recall("another:5051"));
    }

    [Fact]
    public void ADamagedFileIsStartedAfresh()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_store.DataFile)!);
        File.WriteAllText(_store.DataFile, "{ not json");
        var store = _store.Open();

        Assert.Empty(store.Recall(Address));
        store.Remember(Address, [Mac]);

        Assert.Equal([Mac], _store.Open().Recall(Address));
        Assert.Contains(_store.Logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public void AServerIsStillKnownWhenItCannotBeSaved()
    {
        Directory.CreateDirectory(_store.DataFile);
        var store = _store.Open();

        store.Remember(Address, [Mac]);

        Assert.Equal([Mac], store.Recall(Address));
        Assert.Contains(_store.Logger.Entries, entry => entry.Message.Contains("Could not save", StringComparison.Ordinal));
    }
}

public class WakeOnLanTests
{
    private static readonly byte[] Mac = [0x0a, 0x1b, 0x2c, 0x3d, 0x4e, 0x5f];

    [Fact]
    public async Task ThePacketIsSixBytesOfOnesAndTheAddressSixteenTimes()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var wake = new WakeOnLan(NullLogger<WakeOnLan>.Instance, () => [], ((IPEndPoint)server.Client.LocalEndPoint!).Port);

        Assert.Equal(1, await wake.SendAsync("127.0.0.1", ["0a:1b:2c:3d:4e:5f", "not a mac"], CancellationToken.None));

        var packet = (await server.ReceiveAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Buffer;
        Assert.Equal(Enumerable.Repeat((byte)0xFF, 6).Concat(Enumerable.Repeat(Mac, 16).SelectMany(bytes => bytes)), packet);
    }

    // The loopback network stands in for a LAN both servers are on.
    [Theory]
    [InlineData("127.0.0.5", 8, 2)]
    [InlineData("192.0.2.5", 24, 1)]
    [InlineData("127.0.0.1", 32, 1)]
    [InlineData("::1", 64, 1)]
    public async Task TheBroadcastIsOnlyUsedOnASharedNetwork(string local, int prefixLength, int expected)
    {
        var wake = new WakeOnLan(NullLogger<WakeOnLan>.Instance, () => [(IPAddress.Parse(local), prefixLength), (IPAddress.Parse(local), prefixLength)], 9);

        Assert.Equal(expected, await wake.SendAsync("127.0.0.1", ["0a:1b:2c:3d:4e:5f"], CancellationToken.None));
    }

    // What a VPN container's kill switch does to one of the two ways.
    [Fact]
    public async Task OneWayBeingBlockedDoesNotStopTheOther()
    {
        var logger = new ListLogger<WakeOnLan>();
        var wake = new WakeOnLan(logger, () => [(IPAddress.Parse("127.0.0.5"), 8)], 0);

        Assert.Equal(0, await wake.SendAsync("127.0.0.1", ["0a:1b:2c:3d:4e:5f"], CancellationToken.None));
        Assert.Equal(2, logger.Entries.Count);
    }

    [Fact]
    public async Task AServerWhoseNameIsGoneIsNotAnError()
        => Assert.Equal(0, await new WakeOnLan(NullLogger<WakeOnLan>.Instance).SendAsync("does-not-exist.invalid", ["0a:1b:2c:3d:4e:5f"], CancellationToken.None));

    [Fact]
    public async Task ThisServersOwnNetworksAreRead()
        => Assert.True(await new WakeOnLan(NullLogger<WakeOnLan>.Instance).SendAsync("127.0.0.1", ["0a:1b:2c:3d:4e:5f"], CancellationToken.None) >= 1);

    [Theory]
    [InlineData("192.0.2.50", 24, "192.0.2.255")]
    [InlineData("198.51.100.50", 23, "198.51.101.255")]
    [InlineData("198.18.10.200", 16, "198.18.255.255")]
    public void TheBroadcastAddressFollowsThePrefix(string address, int prefixLength, string expected)
        => Assert.Equal(IPAddress.Parse(expected), WakeOnLan.GetBroadcast(IPAddress.Parse(address), prefixLength));
}
