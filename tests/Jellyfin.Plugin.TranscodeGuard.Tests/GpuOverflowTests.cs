using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Gpu;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

public sealed class GpuOverflowTests : IDisposable
{
    private const string Server = "gpu.example:5051";
    private const string FirstClient = "/config/foip/first/ffmpeg";
    private const string SecondClient = "/config/foip/second/ffmpeg";

    private readonly PluginConfiguration _config = new()
    {
        EnableGpuResourceGuard = true,
        EnableGpuOverflow = true,
        OverflowGpus =
        [
            new OverflowGpu { Name = "First", ClientPath = FirstClient, StatsAddress = Server, GpuIndex = 0, MaxTranscodes = 2 },
            new OverflowGpu { Name = "Second", ClientPath = SecondClient, StatsAddress = Server, GpuIndex = 1, MaxTranscodes = 1 }
        ]
    };

    private readonly FakeOverflowGpuReader _reader = new(new(0, 11164, 0), new(1, 5045, 0));
    private readonly FakeOverflowClientProbe _probe = new();
    private readonly TestOverflowServerStore _store = new();
    private readonly ListLogger<GpuOverflow> _logger = new();
    private readonly EncoderRoute _route = InstalledRoute();
    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    internal static EncoderRoute InstalledRoute()
    {
        var route = new EncoderRoute();
        Assert.NotNull(route.TryWrap(typeof(ManagerWithEncoder), ScriptedProxy.Create<IMediaEncoder>(out _)));
        return route;
    }

    public void Dispose() => _store.Dispose();

    private OverflowServers Servers()
        => new(_reader, new FakeWakeOnLan(), _store.Open(), NullLogger<OverflowServers>.Instance, () => _now);

    private GpuOverflow Create(EncoderRoute? route = null) => new(Servers(), _probe, route ?? _route, _logger, () => _now);

    private static GpuTranscodeRequest Request(string outputPath = "/transcodes/a.m3u8", string encoder = "h264_nvenc") => new()
    {
        IsVideoRequest = true,
        OutputVideoCodec = "h264",
        ItemName = "Movie",
        SourceCodec = "hevc",
        SourcePixelFormat = "yuv420p10le",
        OutputPath = outputPath,
        CommandLineArguments = $"-init_hw_device cuda=cu:0 -hwaccel cuda -i file:\"/media/movie.mkv\" -codec:v:0 {encoder} out.m3u8"
    };

    private async Task<string?> PlaceAsync(GpuOverflow overflow, int budgetMiB = 1408, string outputPath = "/transcodes/a.m3u8")
        => (await overflow.TryPlaceAsync(_config, Request(outputPath), budgetMiB, CancellationToken.None))?.Name;

    private static Task<TranscodingJob> Launch(TranscodingJob job) => Task.FromResult(job);

    private static TranscodingJob Job() => new(NullLogger<TranscodingJob>.Instance);

    [Fact]
    public async Task TranscodesAreSpreadOverTheGpus_AndGpusInOneServerShareOneReading()
    {
        var overflow = Create();

        Assert.Equal("First", await PlaceAsync(overflow, outputPath: "a"));
        Assert.Equal("Second", await PlaceAsync(overflow, outputPath: "b"));
        Assert.Equal("First", await PlaceAsync(overflow, outputPath: "c"));
        Assert.Null(await PlaceAsync(overflow, outputPath: "d"));

        Assert.Equal(4, _reader.ReadCount);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("First is running 2 of at most 2 transcodes; Second is running 1 of at most 1 transcodes", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1407, "Second")]
    [InlineData(1408, "First")]
    public async Task AGpuWithoutTheMemoryIsPassedOver(int freeMiB, string expected)
    {
        _reader.Readings = [new(0, freeMiB, 0), new(1, 5045, 0)];

        Assert.Equal(expected, await PlaceAsync(Create()));
    }

    [Theory]
    [InlineData(0, 0, "First")]
    [InlineData(1, 0, "Second")]
    [InlineData(1, 1, "First")]
    [InlineData(1, 2, "First")]
    [InlineData(2, 1, "Second")]
    public async Task TheGpuRunningTheFewestIsUsed_AndTheFirstListedOfEquals(int onFirst, int onSecond, string expected)
    {
        _config.OverflowGpus[0].MaxTranscodes = _config.OverflowGpus[1].MaxTranscodes = 3;
        _reader.Readings = [new(0, 11164, onFirst), new(1, 5045, onSecond)];

        Assert.Equal(expected, await PlaceAsync(Create()));
    }

    // Nothing here started those sessions, but they slow the encoder all the same.
    [Fact]
    public async Task SessionsOpenedByAnyoneCountTowardsTheMaximum()
    {
        _reader.Readings = [new(0, 11164, 2), new(1, 5045, 0)];

        Assert.Equal("Second", await PlaceAsync(Create()));
    }

    [Fact]
    public async Task ATranscodeHoldsItsPlaceUntilItsFfmpegEnds()
    {
        _config.OverflowGpus = [_config.OverflowGpus[1]];
        var overflow = Create();
        var job = Job();
        var placement = await overflow.TryPlaceAsync(_config, Request("a"), 512, CancellationToken.None);
        await placement!.LaunchAsync(() => Launch(job));
        _now += TimeSpan.FromHours(2);

        Assert.Null(await PlaceAsync(overflow, outputPath: "b"));
        job.HasExited = true;
        Assert.Equal("Second", await PlaceAsync(overflow, outputPath: "b"));
    }

    // Until a job's memory shows in the reading, the next one must not be promised the same memory.
    [Fact]
    public async Task AJobStillStartingIsChargedItsBudget_AndOneThatHasStartedIsNot()
    {
        _reader.Readings = [new(0, 2000, 0)];
        var overflow = Create();
        var placement = await overflow.TryPlaceAsync(_config, Request("a"), 1408, CancellationToken.None);
        await placement!.LaunchAsync(() => Launch(Job()));

        Assert.Null(await PlaceAsync(overflow, outputPath: "b"));
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("2000 MiB free for a 1408 MiB job and 1408 MiB still starting", StringComparison.Ordinal));

        _now += TimeSpan.FromSeconds(3);
        Assert.Equal("First", await PlaceAsync(overflow, outputPath: "b"));
    }

    [Fact]
    public async Task AStreamReturnsToTheGpuThatRanIt_UntilThisServerTakesItOver()
    {
        _reader.Readings = [new(0, 11164, 2), new(1, 5045, 0)];
        var overflow = Create();
        var job = Job();
        var first = await overflow.TryPlaceAsync(_config, Request(), 512, CancellationToken.None);
        await first!.LaunchAsync(() => Launch(job));
        job.HasExited = true;
        _reader.Readings = [new(0, 11164, 0), new(1, 5045, 0)];

        // The first GPU has room again, but the player holds the second one's initialization data.
        Assert.Equal("Second", (await overflow.TryReturnAsync(_config, Request(), 512, CancellationToken.None))?.Name);
        Assert.Null(await overflow.TryReturnAsync(_config, Request("another stream"), 512, CancellationToken.None));

        overflow.Forget(null);
        overflow.Forget("/transcodes/a.m3u8");
        Assert.Null(await overflow.TryReturnAsync(_config, Request(), 512, CancellationToken.None));
    }

    [Fact]
    public async Task WhereAStreamRanIsNotRememberedForever()
    {
        var overflow = Create();
        Assert.Equal("First", await PlaceAsync(overflow));
        _now += TimeSpan.FromHours(24);
        Assert.NotNull(await PlaceAsync(overflow, outputPath: "later"));

        Assert.Null(await overflow.TryReturnAsync(_config, Request(), 512, CancellationToken.None));
    }

    // After a failed launch Jellyfin leaves the viewer's next request waiting, so the next one
    // has to go somewhere that works.
    [Fact]
    public async Task AGpuWhoseLaunchFailedIsRested()
    {
        var overflow = Create();
        var placement = await overflow.TryPlaceAsync(_config, Request(), 512, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => placement!.LaunchAsync(() => throw new InvalidOperationException("FFmpeg exited with code 1")));

        Assert.Equal("Second", await PlaceAsync(overflow));
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("First did not start (FFmpeg exited with code 1)", StringComparison.Ordinal));
        _now += TimeSpan.FromSeconds(30);
        Assert.Equal("First", await PlaceAsync(overflow));
    }

    // The viewer leaving says nothing about the GPU.
    [Fact]
    public async Task ACancelledLaunchDoesNotRestTheGpu()
    {
        var overflow = Create();
        var placement = await overflow.TryPlaceAsync(_config, Request(), 512, CancellationToken.None);

        await Assert.ThrowsAsync<OperationCanceledException>(() => placement!.LaunchAsync(() => throw new OperationCanceledException()));
        _now += TimeSpan.FromSeconds(3);

        Assert.Equal("First", await PlaceAsync(overflow));
    }

    [Fact]
    public async Task AClientThatCannotLaunchIsPassedOver()
    {
        _probe.Unusable[FirstClient] = "exited with code 1";

        Assert.Equal("Second", await PlaceAsync(Create()));
        Assert.Equal([FirstClient, SecondClient], _probe.Asked);
        Assert.Equal(3000, _probe.LastTimeoutMilliseconds);
    }

    [Fact]
    public async Task AnUnreadableServerIsNotAskedAgainAtOnce_AndIsUsedOnceItAnswers()
    {
        _reader.Readings = [];
        var overflow = Create();

        Assert.Null(await PlaceAsync(overflow));
        Assert.Null(await PlaceAsync(overflow));
        Assert.Equal(1, _reader.ReadCount);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("First could not be read; Second could not be read", StringComparison.Ordinal));

        _now += TimeSpan.FromSeconds(2);
        _reader.Readings = [new(0, 11164, 0)];
        Assert.Equal("First", await PlaceAsync(overflow));
    }

    [Fact]
    public async Task AJobAnotherGpuMightNotRunStaysHere()
    {
        Assert.Null(await Create().TryPlaceAsync(_config, Request(encoder: "av1_nvenc"), 512, CancellationToken.None));

        Assert.Equal(0, _reader.ReadCount);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("the video codec is av1_nvenc", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AJobOnlyGoesToAGpuThatTakesItsCodec()
    {
        _config.OverflowGpus[0].AllowHevc = false;

        Assert.Equal("Second", (await Create().TryPlaceAsync(_config, Request(encoder: "hevc_nvenc"), 512, CancellationToken.None))?.Name);
    }

    [Theory]
    [InlineData("av1,hevc,h264", "hevc,h264,av1")]
    [InlineData("AV1,vp9,h264,h265", "h264,h265,AV1,vp9")]
    [InlineData("av1", "")]
    [InlineData("hevc,av1", null)]
    [InlineData("", null)]
    public void CodecsAnOverflowGpuMayTakeComeFirst(string accepted, string? expected)
    {
        // Asked before Jellyfin has built its transcode manager, so the route is not there yet.
        var overflow = Create(new EncoderRoute());
        var codecs = accepted.Split(',', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(expected, overflow.PreferCodecs(_config, codecs) is { } preferred ? string.Join(',', preferred) : null);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("no GPU")]
    [InlineData("AV1 elsewhere")]
    public void CodecsStayAsTheyAreWhenThereIsNothingToGain(string setup)
    {
        _config.EnableGpuOverflow = setup != "off";
        _config.OverflowGpus = setup == "no GPU" ? [] : _config.OverflowGpus;
        if (setup == "AV1 elsewhere")
        {
            _config.OverflowGpus[1].AllowAv1 = true;
        }

        Assert.Null(Create().PreferCodecs(_config, ["av1", "hevc"]));
    }

    // Without the route the client's path would be ignored, and the job would start on this server.
    [Fact]
    public async Task NothingIsPlacedWhileJellyfinsEncoderPathCannotBeRouted()
    {
        Assert.Null(await PlaceAsync(Create(new EncoderRoute())));

        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("this Jellyfin version does not allow it", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("none")]
    [InlineData("missing")]
    [InlineData("blank")]
    public async Task WithoutAnOverflowGpuNothingIsAsked(string setup)
    {
        _config.EnableGpuOverflow = setup != "off";
        _config.OverflowGpus = setup switch
        {
            "none" => [],
            "missing" => null!,
            "blank" => [null!, new OverflowGpu { Name = "No client" }],
            _ => _config.OverflowGpus
        };

        Assert.Null(await PlaceAsync(Create()));
        Assert.Equal(0, _reader.ReadCount);
        Assert.Empty(_logger.Entries);
    }

    // The settings page never saves these, but a hand-edited file can.
    [Fact]
    public async Task HandEditedSettingsAreReadLeniently()
    {
        _config.OverflowGpus = [new OverflowGpu { Name = " ", ClientPath = " " + FirstClient + " ", StatsAddress = null!, MaxTranscodes = 0 }];
        var overflow = Create();

        Assert.Equal(FirstClient, await PlaceAsync(overflow, outputPath: "a"));
        Assert.Null(await PlaceAsync(overflow, outputPath: "b"));
        Assert.Equal(string.Empty, _reader.LastAddress);
    }

    [Fact]
    public async Task ServersAreOnlyPreparedWhileTheOverflowIsOn()
    {
        var overflow = Create();

        _config.EnableGpuOverflow = false;
        await overflow.PrepareAsync(_config);
        Assert.Equal(0, _reader.ReadCount);

        _config.EnableGpuOverflow = true;
        await overflow.PrepareAsync(_config);
        Assert.Equal(1, _reader.ReadCount);
    }

    // An exception from here would reach the decorator's fail-open catch and start the job on the
    // very GPU that has no room for it.
    [Fact]
    public async Task AFailureWhileLookingMeansNoPlace()
    {
        _reader.Failure = new InvalidOperationException("boom");

        Assert.Null(await PlaceAsync(Create()));
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task ACancelledRequestIsCancelled()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create().TryPlaceAsync(_config, Request(), 512, cancelled.Token));
    }

    [Fact]
    public async Task ALoggerThatThrowsCostsNoPlace()
    {
        var overflow = new GpuOverflow(Servers(), _probe, _route, new ThrowingLogger<GpuOverflow>());

        Assert.NotNull(await overflow.TryPlaceAsync(_config, Request(), 512, CancellationToken.None));
    }

    private sealed class ManagerWithEncoder(IMediaEncoder encoder)
    {
        public IMediaEncoder Encoder { get; } = encoder;
    }
}

public class OverflowEligibilityTests
{
    // Taken from what Jellyfin 12.4 logs for an NVENC job.
    private const string Command =
        "-analyzeduration 200M -probesize 1G -f matroska -init_hw_device cuda=cu:0 -filter_hw_device cu -hwaccel cuda "
        + "-hwaccel_output_format cuda -noautorotate -hwaccel_flags +unsafe_output -threads 1 -i file:\"/media/Test Film (2020).mkv\" "
        + "-noautoscale -map_metadata -1 -map 0:0 -map 0:1 -codec:v:0 h264_nvenc -preset p1 -b:v 4000000 "
        + "-vf \"scale_cuda=format=yuv420p\" -codec:a:0 libfdk_aac -f hls \"/cache/transcodes/a.m3u8\"";

    private static string? Explain(string command = Command, string codec = "hevc", string? pixelFormat = "yuv420p10le", OverflowGpu? gpu = null)
        => OverflowEligibility.ExplainIneligible(new GpuTranscodeRequest
        {
            CommandLineArguments = command,
            SourceCodec = codec,
            SourcePixelFormat = pixelFormat
        }, gpu ?? new OverflowGpu());

    [Theory]
    [InlineData("h264_nvenc")]
    [InlineData("hevc_nvenc")]
    public void WhatEveryNvencGpuCanDoMayGo(string encoder)
        => Assert.Null(Explain(Command.Replace("h264_nvenc", encoder, StringComparison.Ordinal), pixelFormat: null));

    [Theory]
    [InlineData("h264_nvenc", false, true, true)]
    [InlineData("hevc_nvenc", true, false, true)]
    [InlineData("av1_nvenc", true, true, false)]
    public void ACodecMayOnlyGoWhereTheSettingsAllowIt(string encoder, bool h264, bool hevc, bool av1)
    {
        var command = Command.Replace("h264_nvenc", encoder, StringComparison.Ordinal);

        Assert.Equal("the video codec is " + encoder, Explain(command, gpu: new OverflowGpu { AllowH264 = h264, AllowHevc = hevc, AllowAv1 = av1 }));
        Assert.Null(Explain(command, gpu: new OverflowGpu { AllowH264 = !h264, AllowHevc = !hevc, AllowAv1 = !av1 }));
    }

    [Theory]
    [InlineData("h264,AV1", "av1, h264")]
    [InlineData("av1,x\n[ERR] forged", "av1")]
    [InlineData("x", "unknown codecs")]
    public void OnlyKnownCodecNamesReachTheLog(string accepted, string expected)
        => Assert.Equal(expected, OverflowEligibility.Describe(accepted.Split(',')));

    [Fact]
    public void AGpuThatEncodesAv1AlsoDecodesIt()
        => Assert.Null(Explain(codec: "av1", gpu: new OverflowGpu { AllowAv1 = true }));

    [Fact]
    public void AHardwareDecoderIsNotMistakenForTheEncoder()
        => Assert.Null(Explain(Command.Replace("-i file:", "-c:v hevc_cuvid -i file:", StringComparison.Ordinal)));

    [Theory]
    [InlineData("h264_nvenc", "av1_nvenc", "av1_nvenc")]
    [InlineData("h264_nvenc", "libx264", "libx264")]
    [InlineData("-codec:v:0 h264_nvenc", "", "no video encoder")]
    [InlineData("cuda=cu:0", "cuda=cu:1", "other than index 0")]
    [InlineData("-filter_hw_device cu", "-hwaccel_device 1", "other than index 0")]
    [InlineData("file:\"/media/Test Film (2020).mkv\"", "\"http://127.0.0.1:8096/LiveTv/stream\"", "not a file")]
    public void ACommandAnotherServerMightNotRunStays(string part, string replacement, string expected)
        => Assert.Contains(expected, Explain(Command.Replace(part, replacement, StringComparison.Ordinal)), StringComparison.Ordinal);

    [Theory]
    [InlineData("av1", "yuv420p10le", "AV1")]
    [InlineData("hevc", "yuv422p10le", "yuv422p10le")]
    [InlineData("hevc", "yuv444p", "yuv444p")]
    public void ASourceAnOlderGpuCannotDecodeStays(string codec, string pixelFormat, string expected)
        => Assert.Contains(expected, Explain(codec: codec, pixelFormat: pixelFormat), StringComparison.Ordinal);

    [Fact]
    public void ADiscConcatListIsAFileToo()
        => Assert.Null(Explain(Command.Replace("file:\"/media/Test Film (2020).mkv\"", "\"/cache/concat/a.concat\"", StringComparison.Ordinal)));

    [Fact]
    public void AJobWithoutACommandStays()
        => Assert.NotNull(OverflowEligibility.ExplainIneligible(new GpuTranscodeRequest(), new OverflowGpu()));
}
