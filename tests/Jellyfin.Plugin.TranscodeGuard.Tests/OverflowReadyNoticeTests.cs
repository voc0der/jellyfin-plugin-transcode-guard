using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Gpu;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

public sealed class OverflowReadyNoticeTests : IDisposable
{
    private const string Client = "/foip/ffmpeg";

    private static readonly Guid ViewerId = Guid.NewGuid();
    private static readonly Guid MovieId = Guid.NewGuid();

    private readonly PluginConfiguration _config = new()
    {
        EnableGpuResourceGuard = true,
        EnableGpuOverflow = true,
        OverflowGpus = [new OverflowGpu { ClientPath = Client, StatsAddress = "gpu.example:5051", MacAddress = "02:00:5e:10:00:01" }]
    };

    private readonly FakeOverflowGpuReader _reader = new();
    private readonly FakeOverflowClientProbe _probe = new();
    private readonly RecordingClientMessageService _messages = new();
    private readonly TestOverflowServerStore _store = new();
    private readonly ListLogger<OverflowReadyNotice> _logger = new();
    private readonly SessionInfo _session = TestSessions.Create("session-1", "device-1", ViewerId);
    private readonly CancellationTokenSource _stopping = new();
    private readonly GpuOverflow _overflow;
    private readonly OverflowReadyNotice _notice;

    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private int _checks;

    // Runs before each check, with its number.
    private Action<int> _beforeCheck = _ => { };

    public OverflowReadyNoticeTests()
    {
        _messages.AddSession(_session);
        var servers = new OverflowServers(_reader, new FakeWakeOnLan(), _store.Open(), NullLogger<OverflowServers>.Instance, () => _now);
        _overflow = new GpuOverflow(servers, _probe, GpuOverflowTests.InstalledRoute(), NullLogger<GpuOverflow>.Instance, () => _now);
        _notice = new OverflowReadyNotice(_overflow, _messages, _logger, () => _config, DelayAsync, () => _now, _stopping.Token);
    }

    public void Dispose()
    {
        _store.Dispose();
        _stopping.Dispose();
    }

    private Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        _now += delay;
        _beforeCheck(++_checks);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task JellyfinShuttingDownEndsTheWatch()
    {
        var lifetime = new TestLifetime();
        var notice = new OverflowReadyNotice(_overflow, _messages, lifetime, _logger);

        var watch = notice.FollowAsync(Request(), 1408);
        Assert.False(watch.IsCompleted);
        await lifetime.StopAsync();
        await watch.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Empty(_messages.SentMessages);
        Assert.Empty(_logger.Entries);
    }

    private void Awaken() => _reader.Readings = [new(0, 11164, 0)];

    private static GpuTranscodeRequest Request(string encoder = "h264_nvenc") => new()
    {
        IsVideoRequest = true,
        OutputVideoCodec = "h264",
        SourceCodec = "hevc",
        DeviceId = "device-1",
        UserId = ViewerId,
        ItemId = MovieId,
        ItemName = "Movie",
        OutputPath = "/transcodes/a.m3u8",
        CommandLineArguments = $"-init_hw_device cuda=cu:0 -hwaccel cuda -i file:/media/movie.mkv -codec:v:0 {encoder} out.m3u8"
    };

    [Theory]
    [InlineData("Go", "Press play.", "Go", "Press play.")]
    [InlineData(" ", "", "Ready to play", "The additional resources are awake. You can play the video now.")]
    public async Task TheViewerIsToldOnce_AsSoonAsTheClientAnswers(string header, string text, string expectedHeader, string expectedText)
    {
        _config.OverflowReadyHeader = header;
        _config.OverflowReadyMessage = text;
        _probe.Unusable[Client] = "exited with code 1";
        _beforeCheck = check =>
        {
            if (check == 3)
            {
                Awaken();
            }
            else if (check == 5)
            {
                _probe.Unusable.Clear();
            }
        };

        await _notice.FollowAsync(Request(), 1408);

        Assert.Equal(5, _checks);
        var (session, command, _) = Assert.Single(_messages.SentMessages);
        Assert.Same(_session, session);
        Assert.Equal((expectedHeader, expectedText), (command.Header, command.Text));
    }

    [Theory]
    [InlineData("Sorry", "It stayed asleep.", "Sorry", "It stayed asleep.")]
    [InlineData("", " ", "Not available", "The additional resources did not wake up in time. Please try again later or use Direct Play.")]
    public async Task AfterThreeMinutesTheViewerIsToldThatItFailed(string header, string text, string expectedHeader, string expectedText)
    {
        _config.OverflowFailedHeader = header;
        _config.OverflowFailedMessage = text;
        var started = _now;

        await _notice.FollowAsync(Request(), 1408);

        Assert.Equal(TimeSpan.FromMinutes(3), _now - started);
        var command = Assert.Single(_messages.SentMessages).Command;
        Assert.Equal((expectedHeader, expectedText), (command.Header, command.Text));
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureDoesNotInterruptAViewerWhoMovedOn(bool started)
    {
        _beforeCheck = check =>
        {
            if (check == 36 && started)
            {
                _notice.Forget(Request());
            }
            else if (check == 36)
            {
                _session.NowPlayingItem = new BaseItemDto { Id = Guid.NewGuid() };
            }
        };

        await _notice.FollowAsync(Request(), 1408);

        Assert.Equal(36, _checks);
        Assert.Empty(_messages.SentMessages);
    }

    [Theory]
    [InlineData("started")]
    [InlineData("started during the check")]
    [InlineData("plays something else")]
    [InlineData("left")]
    public async Task AViewerWhoIsNoLongerWaitingIsNotInterrupted(string what)
    {
        Awaken();
        switch (what)
        {
            case "started":
                _beforeCheck = _ => _notice.Forget(Request());
                break;
            case "started during the check":
                _probe.OnAsked = () => _notice.Forget(Request());
                break;
            case "plays something else":
                _session.NowPlayingItem = new BaseItemDto { Id = Guid.NewGuid() };
                break;
            default:
                _messages.RemoveSession(_session);
                break;
        }

        await _notice.FollowAsync(Request(), 1408);

        Assert.Empty(_messages.SentMessages);
    }

    // Jellyfin Web reports the refused video as playing.
    [Fact]
    public async Task TheRefusedVideoItselfDoesNotCountAsSomethingElse()
    {
        Awaken();
        _session.NowPlayingItem = new BaseItemDto { Id = MovieId };

        await _notice.FollowAsync(Request(), 1408);

        Assert.Single(_messages.SentMessages);
    }

    [Fact]
    public async Task OnlyTheLastVideoTriedIsAnnounced()
    {
        var second = Task.CompletedTask;
        _beforeCheck = check =>
        {
            if (check == 1)
            {
                Awaken();
                second = _notice.FollowAsync(Request(), 1408);
            }
        };

        await _notice.FollowAsync(Request(), 1408);
        await second;

        Assert.Single(_messages.SentMessages);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("not its codec")]
    public async Task AVideoThatCouldNotGoThereIsNeverCalledReady(string setup)
    {
        Awaken();
        _config.EnableGpuOverflow = setup != "off";

        await _notice.FollowAsync(Request(setup == "off" ? "h264_nvenc" : "av1_nvenc"), 1408);

        Assert.Equal("Not available", Assert.Single(_messages.SentMessages).Command.Header);
        Assert.Empty(_probe.Asked);
    }

    [Fact]
    public async Task ShuttingDownEndsTheWatchQuietly()
    {
        _beforeCheck = _ => _stopping.Cancel();

        await _notice.FollowAsync(Request(), 1408);

        Assert.Equal(1, _checks);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task AFailureIsLoggedRatherThanLost()
    {
        _reader.Failure = new InvalidOperationException("boom");

        await _notice.FollowAsync(Request(), 1408);

        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    // The whole exchange: refused while it sleeps, then told when it is awake.
    [Fact]
    public async Task ARefusalThatWakesAServerIsFollowedUp_AndAnOrdinaryOneIsNot()
    {
        var guard = new GpuResourceGuard(
            FakeGpuMemoryProvider.WithFreeMiB(100), _messages, NullLogger<GpuResourceGuard>.Instance, () => _config, _overflow, _notice);
        _beforeCheck = _ => Awaken();

        Assert.False((await guard.TryReserveAsync(Request("av1_nvenc"), CancellationToken.None)).IsAdmitted);
        Assert.Equal(0, _checks);

        var other = Request();
        other.ItemId = Guid.NewGuid();
        Assert.False((await guard.TryReserveAsync(other, CancellationToken.None)).IsAdmitted);

        Assert.Equal(["Transcoding unavailable", "Almost ready", "Ready to play"], _messages.SentMessages.Select(message => message.Command.Header));
        Assert.True((await guard.TryReserveAsync(other, CancellationToken.None)).IsAdmitted);
    }
}
