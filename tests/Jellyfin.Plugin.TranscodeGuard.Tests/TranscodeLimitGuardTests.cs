using Jellyfin.Plugin.TranscodeGuard.Api;
using Jellyfin.Plugin.TranscodeGuard.Browser;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Limits;
using Jellyfin.Plugin.TranscodeGuard.Messaging;
using Jellyfin.Plugin.TranscodeGuard.Prerolls;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

public class TranscodeLimitGuardTests
{
    private static readonly Guid AliceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid MovieId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string DeviceId = "device-1";

    [Fact]
    public async Task AllowsEverythingWhileTheLimitIsSwitchedOff()
    {
        using var harness = new LimitHarness(new PluginConfiguration { EnableTranscodeLimit = false, TranscodeLimitThreshold = 1 });
        await harness.RecordBadTranscodesAsync(AliceId, 9);

        var decision = await harness.AssessAsync(Request());

        Assert.True(decision.IsAdmitted);
        Assert.Empty(harness.Messages.SentMessages);
    }

    // Finding the session is an input to the decision, not part of it: a lookup that throws
    // leaves the decision standing, and with nobody to tell, the refusal is still a refusal.
    [Fact]
    public async Task ASessionThatCannotBeFound_StillGetsTheRefusal()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 10), messages: new SessionLookupFails());
        await harness.RecordBadTranscodesAsync(AliceId, 10);

        var decision = await harness.AssessAsync(Request());

        Assert.False(decision.IsAdmitted);
    }

    // A logging provider is diagnostic infrastructure; one that throws must not turn a refusal
    // into an allowance.
    [Fact]
    public async Task ALoggerThatThrows_NeverTurnsARefusalIntoAnAllowance()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 10), logger: new ThrowingLogger<TranscodeLimitGuard>());
        await harness.RecordBadTranscodesAsync(AliceId, 10);

        var decision = await harness.AssessAsync(Request());

        Assert.False(decision.IsAdmitted);
    }

    [Fact]
    public async Task NothingIsRefusedBeforeThePluginHasLoaded()
    {
        using var store = new TestEventStore();
        var guard = new TranscodeLimitGuard(store.Store, new RecordingClientMessageService(), NullLogger<TranscodeLimitGuard>.Instance, () => null);

        Assert.True((await guard.AssessAsync(Request(), CancellationToken.None)).IsAdmitted);
    }

    // The list an admin sees has to be the count the limit acts on, or a reset looks pointless.
    [Fact]
    public async Task TheCountsListedAreTheOnesThatCount()
    {
        var bobId = Guid.NewGuid();
        var excludedId = Guid.NewGuid();
        var config = EnabledConfig(threshold: 10);
        config.LoginNagTimeWindow = "Week";
        config.ExcludedClientPatterns = ["Kodi"];
        config.ExcludedUserIds = [excludedId.ToString("N")];
        using var harness = new LimitHarness(config);
        await harness.RecordBadTranscodesAsync(AliceId, 1);
        await harness.RecordBadTranscodesAsync(AliceId, 1, DateTime.UtcNow.AddDays(-8));
        await harness.RecordBadTranscodesAsync(AliceId, 1, client: "Kodi");
        await harness.RecordBadTranscodesAsync(bobId, 2);
        await harness.RecordBadTranscodesAsync(excludedId, 3);
        var controller = new TranscodeCountsController(harness.Guard);

        var counts = await controller.GetCounts();

        Assert.Equal("week", counts.TimeWindow);
        Assert.Equal([(bobId.ToString(), "tester", 2), (AliceId.ToString(), "tester", 1)], counts.Users.Select(user => (user.UserId, user.UserName, user.Count)));

        config.LoginNagTimeWindow = "Month";
        Assert.Equal(("month", 2), ((await controller.GetCounts()).TimeWindow, (await controller.GetCounts()).Users.Single(user => user.UserId == AliceId.ToString()).Count));
    }

    [Fact]
    public async Task AResetLetsTheUserPlayAgainAtOnce_AndNobodyElse()
    {
        var bobId = Guid.NewGuid();
        using var harness = new LimitHarness(EnabledConfig(threshold: 2));
        await harness.RecordBadTranscodesAsync(AliceId, 2);
        await harness.RecordBadTranscodesAsync(bobId, 2);
        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);

        var counts = await new TranscodeCountsController(harness.Guard).ResetCounts([AliceId, Guid.NewGuid()]);

        Assert.Equal(bobId.ToString(), Assert.Single(counts.Users).UserId);
        Assert.True((await harness.AssessAsync(Request())).IsAdmitted);
    }

    [Fact]
    public async Task WithoutAConfigurationTheCountsUseTheDefaults()
    {
        using var store = new TestEventStore();
        await store.SeedBadTranscodesAsync(AliceId, 1);
        var guard = new TranscodeLimitGuard(store.Store, new RecordingClientMessageService(), NullLogger<TranscodeLimitGuard>.Instance, () => null);

        Assert.Equal(1, Assert.Single((await guard.GetCountsAsync()).Users).Count);
    }

    // Who watched what, and letting people past the limit, are the admin's business only.
    [Fact]
    public void OnlyAnAdminGetsAtTheCounts()
    {
        var policy = Assert.Single(typeof(TranscodeCountsController).GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>()).Policy;

        Assert.Equal(Policies.RequiresElevation, policy);
        Assert.DoesNotContain(typeof(TranscodeCountsController).GetMethods(), method => method.IsDefined(typeof(AllowAnonymousAttribute), false));
    }

    private sealed class SessionLookupFails : IClientMessageService
    {
        public SessionInfo? ResolveSession(string? deviceId, Guid userId, Guid itemId) => throw new InvalidOperationException("session table busy");

        public void CancelPendingMessages(SessionInfo session, string? context = null)
        {
        }

        public Task<bool> SendMessageAsync(SessionInfo session, MessageCommand command, bool useStickyMessages, string context, string detail, bool enableLogging, Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken)
            => throw new InvalidOperationException("nobody to send to");

        public Task<bool> SendMessageAsync(SessionInfo session, MessageCommand command, IReadOnlyDictionary<string, string>? extraArguments, bool useStickyMessages, string context, string detail, bool enableLogging, Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken)
            => throw new InvalidOperationException("nobody to send to");
    }

    [Fact]
    public async Task AllowsAUserBelowTheLimit()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 10));
        await harness.RecordBadTranscodesAsync(AliceId, 9);

        var decision = await harness.AssessAsync(Request());

        Assert.True(decision.IsAdmitted);
        Assert.Empty(harness.Messages.SentMessages);
    }

    [Fact]
    public async Task RefusesAtTheLimitAndTellsTheClientWithTheConfiguredNumbers()
    {
        var config = EnabledConfig(threshold: 10);
        config.TranscodeLimitHeader = "Stop";
        config.TranscodeLimitMessage = "{{transcodes}} of {{limit}} this {{timewindow}}.";
        using var harness = new LimitHarness(config);
        await harness.RecordBadTranscodesAsync(AliceId, 10);

        var decision = await harness.AssessAsync(Request());

        Assert.False(decision.IsAdmitted);
        Assert.Equal(10, decision.TranscodeCount);
        Assert.Equal(10, decision.Threshold);
        Assert.Equal("week", decision.TimeWindowLabel);
        Assert.Contains("10 counted transcodes", decision.BuildRefusalReason(), StringComparison.Ordinal);

        var sent = Assert.Single(harness.Messages.SentMessages);
        Assert.Equal("Stop", sent.Command.Header);
        Assert.Equal("10 of 10 this week.", sent.Command.Text);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task LimitClipReplacesOnlyTheRefusedQueueOrFallsBackToTheMessage(
        bool supportsControl, bool fileExists, bool sendFails)
    {
        var path = Path.Join(Path.GetTempPath(), Guid.NewGuid() + ".mp4");
        using var file = fileExists ? File.Create(path, 4096, FileOptions.DeleteOnClose) : null;

        var clip = new Video { Id = Guid.NewGuid(), Path = path, DateModified = File.GetLastWriteTimeUtc(path) };
        var library = ScriptedProxy.Create<ILibraryManager>(out var libraryScript);
        libraryScript.Handlers["GetNewItemId"] = args =>
        {
            Assert.Equal(path, args[0]);
            return clip.Id;
        };
        libraryScript.Handlers["GetItemById"] = _ => clip;
        var manager = ScriptedProxy.Create<ISessionManager>(out var sessionScript);
        var plays = new List<(string SessionId, PlayRequest Command)>();
        sessionScript.Handlers["SendPlayCommand"] = args =>
        {
            plays.Add(((string)args[1]!, (PlayRequest)args[2]!));
            return sendFails ? Task.FromException(new IOException("connection closed")) : Task.CompletedTask;
        };

        var videos = new PrerollVideos(library, ScriptedProxy.Create<IProviderManager>(out _),
            ScriptedProxy.Create<IFileSystem>(out _), manager, NullLogger<PrerollVideos>.Instance);
        var config = EnabledConfig(threshold: 1);
        config.TranscodeLimitClipPath = path;
        var now = DateTimeOffset.UtcNow;
        using var harness = new LimitHarness(config, () => now, videos: videos);
        harness.Session.Capabilities = new ClientCapabilities { SupportsMediaControl = supportsControl };
        harness.Session.AddController(new ActiveSessionController());

        Assert.True((await harness.AssessAsync(Request())).IsAdmitted);
        Assert.Empty(plays);
        await harness.RecordBadTranscodesAsync(AliceId, 1);
        now = now.AddSeconds(10);
        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);
        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);

        if (supportsControl && fileExists)
        {
            var play = Assert.Single(plays);
            Assert.Equal(harness.Session.Id, play.SessionId);
            Assert.Equal(PlayCommand.PlayNow, play.Command.PlayCommand);
            Assert.Equal(clip.Id, Assert.Single(play.Command.ItemIds));
            Assert.Equal(0L, play.Command.StartPositionTicks);
            if (!sendFails)
            {
                harness.SetNowPlaying(clip.Id);
                now = now.AddSeconds(10);
                Assert.False((await harness.AssessAsync(Request())).IsAdmitted);
                Assert.Single(plays);
            }
        }
        else
        {
            Assert.Empty(plays);
        }

        Assert.Equal(supportsControl && fileExists && !sendFails ? 0 : 1, harness.Messages.SentMessages.Count);
        var clipRequest = Request(itemId: clip.Id);
        clipRequest.MediaPath = path;
        Assert.True((await harness.AssessAsync(clipRequest)).IsAdmitted);
    }

    [Fact]
    public async Task RefusalToJellyfinWebCarriesTheBrowserWarningWithTheBlockText()
    {
        var config = EnabledConfig(threshold: 10);
        config.TranscodeLimitHeader = "Stop";
        config.TranscodeLimitMessage = "{{transcodes}} of {{limit}} this {{timewindow}}.";
        config.EnableBrowserInstallNag = true;
        config.BrowserInstallUrl = "https://example.com/client";
        using var harness = new LimitHarness(config);
        await harness.RecordBadTranscodesAsync(AliceId, 10);

        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);

        // The box says what the popup it replaces says, with the numbers filled in.
        var arguments = Assert.Single(harness.Messages.SentExtraArguments);
        Assert.NotNull(arguments);
        Assert.Equal(BrowserNagRules.MarkerValue, arguments[BrowserNagRules.MarkerArgument]);
        Assert.Equal("Stop", arguments[BrowserNagRules.TitleArgument]);
        Assert.Equal("10 of 10 this week.", arguments[BrowserNagRules.MessageArgument]);
        Assert.Equal("Video codec not supported", arguments[BrowserNagRules.ReasonArgument]);
        Assert.Equal("https://example.com/client", arguments[BrowserNagRules.InstallUrlArgument]);
        Assert.Equal(BrowserNagRules.RefusalDismissLabel, arguments[BrowserNagRules.DismissLabelArgument]);
        Assert.Equal(BrowserNagRules.RefusalReasonLabel, arguments[BrowserNagRules.ReasonLabelArgument]);
    }

    [Theory]
    [InlineData("Jellyfin Web", false)]
    [InlineData("Jellyfin Media Player", true)]
    [InlineData("Jellyfin Android", true)]
    public async Task RefusalToOtherClientsOrWithTheFeatureOffIsOnlyThePlainPopup(string client, bool featureOn)
    {
        var config = EnabledConfig(threshold: 10);
        config.EnableBrowserInstallNag = featureOn;
        using var harness = new LimitHarness(config);
        harness.Session.Client = client;
        await harness.RecordBadTranscodesAsync(AliceId, 10);

        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);

        Assert.Single(harness.Messages.SentMessages);
        Assert.Null(Assert.Single(harness.Messages.SentExtraArguments));
    }

    [Fact]
    public async Task CountsTheSameMonthLongWindowTheLoginNagUses()
    {
        var config = EnabledConfig(threshold: 3);
        config.LoginNagTimeWindow = "Month";
        using var harness = new LimitHarness(config);

        // Older than a week, inside a month: only the month-long window sees these.
        await harness.RecordBadTranscodesAsync(AliceId, 3, DateTime.UtcNow.AddDays(-20));

        var decision = await harness.AssessAsync(Request());

        Assert.False(decision.IsAdmitted);
        Assert.Equal("month", decision.TimeWindowLabel);
    }

    [Fact]
    public async Task NeverRefusesABitrateOnlyTranscode()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 1));
        await harness.RecordBadTranscodesAsync(AliceId, 5);

        var decision = await harness.AssessAsync(Request(reasons: 0));

        Assert.True(decision.IsAdmitted);
        Assert.Empty(harness.Messages.SentMessages);
    }

    [Fact]
    public async Task NeverRefusesATranscodeForAReasonTheAdminDidNotSelect()
    {
        var config = EnabledConfig(threshold: 1);
        config.AlertTranscodeReasons = new[] { nameof(TranscodeReason.VideoCodecNotSupported) };
        using var harness = new LimitHarness(config);
        await harness.RecordBadTranscodesAsync(AliceId, 5);

        var decision = await harness.AssessAsync(Request(reasons: TranscodeReason.ContainerBitrateExceedsLimit));

        Assert.True(decision.IsAdmitted);
    }

    [Fact]
    public async Task NeverRefusesAnAudioOnlyStream()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 1));
        await harness.RecordBadTranscodesAsync(AliceId, 5);

        var decision = await harness.AssessAsync(Request(isVideoRequest: false));

        Assert.True(decision.IsAdmitted);
    }

    [Fact]
    public async Task NeverRefusesAnExcludedUser()
    {
        var config = EnabledConfig(threshold: 1);
        config.ExcludedUserIds = new[] { AliceId.ToString() };
        using var harness = new LimitHarness(config);
        await harness.RecordBadTranscodesAsync(AliceId, 5);

        var decision = await harness.AssessAsync(Request());

        Assert.True(decision.IsAdmitted);
    }

    [Fact]
    public async Task NeverRefusesAClientWhoseHistoryIsFilteredOut()
    {
        var config = EnabledConfig(threshold: 1);
        config.ExcludedClientPatterns = new[] { "Jellyfin Web" };
        using var harness = new LimitHarness(config);
        await harness.RecordBadTranscodesAsync(AliceId, 5, client: "Kodi");

        var decision = await harness.AssessAsync(Request());

        Assert.True(decision.IsAdmitted);
        Assert.Empty(harness.Messages.SentMessages);
    }

    [Fact]
    public async Task NeverRefusesLiveTvWhileLiveTvIsExcluded()
    {
        var config = EnabledConfig(threshold: 1);
        config.ExcludeLiveTv = true;
        using var harness = new LimitHarness(config);
        await harness.RecordBadTranscodesAsync(AliceId, 5);

        Assert.True((await harness.AssessAsync(Request(isLiveStream: true))).IsAdmitted);
        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);
    }

    [Fact]
    public async Task RefusesNothingWhileTheThresholdIsBelowOne()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 0));

        var decision = await harness.AssessAsync(Request());

        Assert.True(decision.IsAdmitted);
    }

    [Fact]
    public async Task RefusesAnUnknownUserNever()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 1));
        await harness.RecordBadTranscodesAsync(AliceId, 5);

        var decision = await harness.AssessAsync(Request(userId: Guid.Empty));

        Assert.True(decision.IsAdmitted);
    }

    [Fact]
    public async Task LetsAnAlreadyPlayingStreamKeepGoingWhenItsOwnPlaybackCrossedTheLimit()
    {
        // The event recorded for the current movie is what puts its owner over. Seeking starts a
        // fresh FFmpeg job, and refusing that would cut off the very film that reached the limit.
        var now = DateTimeOffset.UtcNow;
        using var harness = new LimitHarness(EnabledConfig(threshold: 1), () => now);
        Assert.True((await harness.AssessAsync(Request())).IsAdmitted);
        harness.Guard.RecordTranscodeStarted(Request());
        await harness.RecordBadTranscodesAsync(AliceId, 1);
        harness.SetNowPlaying(MovieId);
        now = now.AddHours(4);

        Assert.True((await harness.AssessAsync(Request())).IsAdmitted);
        Assert.Empty(harness.Messages.SentMessages);

        // Anything else they start is still refused.
        Assert.False((await harness.AssessAsync(Request(itemId: Guid.NewGuid()))).IsAdmitted);
    }

    [Theory]
    [InlineData("play-2")]
    [InlineData(null)]
    [InlineData("")]
    public async Task ANewOrUnidentifiedPlaybackOfTheSameItemDoesNotInheritAdmission(string? playSessionId)
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 1));
        harness.Guard.RecordTranscodeStarted(Request());
        await harness.RecordBadTranscodesAsync(AliceId, 1);
        harness.SetNowPlaying(MovieId);

        Assert.False((await harness.AssessAsync(Request(playSessionId: playSessionId))).IsAdmitted);
    }

    [Fact]
    public async Task AReplacementSessionDoesNotInheritAdmission()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 1));
        harness.Guard.RecordTranscodeStarted(Request());
        await harness.RecordBadTranscodesAsync(AliceId, 1);

        var replacement = TestSessions.Create(harness.Session.Id, DeviceId, AliceId);
        replacement.NowPlayingItem = new BaseItemDto { Id = MovieId };
        harness.Messages.AddSession(replacement);

        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);
    }

    [Fact]
    public async Task AUserSwitchDoesNotInheritAdmission()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 1));
        harness.Guard.RecordTranscodeStarted(Request());
        var otherUserId = Guid.NewGuid();
        await harness.RecordBadTranscodesAsync(otherUserId, 1);
        harness.Session.UserId = otherUserId;
        harness.SetNowPlaying(MovieId);

        Assert.False((await harness.AssessAsync(Request(userId: otherUserId))).IsAdmitted);
    }

    [Fact]
    public async Task RefusesAFirstLaunchThatHasNotReportedPlaybackYet()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 5));
        await harness.RecordBadTranscodesAsync(AliceId, 5);

        // No now-playing item: the client has requested the stream but not started it.
        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);
    }

    [Fact]
    public async Task RefusedPlaybackCannotBecomeAContinuationByReportingNowPlaying()
    {
        var now = DateTimeOffset.UtcNow;
        using var harness = new LimitHarness(EnabledConfig(threshold: 1), () => now);
        await harness.RecordBadTranscodesAsync(AliceId, 1);

        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);

        // Jellyfin Web reports playback start even when its first player.play call fails.
        // Its subsequent fallbacks must still be refused, including after both caches expire.
        harness.SetNowPlaying(MovieId);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            now = now.AddSeconds(10);
            Assert.False((await harness.AssessAsync(Request(playSessionId: $"retry-{attempt}"))).IsAdmitted);
        }
    }

    [Fact]
    public async Task NowPlayingReportedBeforeTheFirstRequestDoesNotExemptIt()
    {
        using var harness = new LimitHarness(EnabledConfig(threshold: 1));
        await harness.RecordBadTranscodesAsync(AliceId, 1);
        harness.SetNowPlaying(MovieId);

        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);
    }

    [Fact]
    public async Task KeepsTheRefusalWhenTheClientPopupCannotBeDelivered()
    {
        // ClientMessageService does not catch every failure Jellyfin's WebSocket send can raise.
        // One escaping here would reach the decorator's fail-open catch and admit the transcode.
        using var harness = new LimitHarness(
            EnabledConfig(threshold: 1),
            messages: new ThrowingClientMessageService(TestSessions.Create("session-1", DeviceId, AliceId)));
        await harness.RecordBadTranscodesAsync(AliceId, 5);

        var decision = await harness.AssessAsync(Request());

        Assert.False(decision.IsAdmitted);
    }

    [Fact]
    public async Task CollapsesARetryBurstToOnePopupWithoutSofteningAnyRefusal()
    {
        var now = DateTimeOffset.UtcNow;
        using var harness = new LimitHarness(EnabledConfig(threshold: 1), () => now);
        await harness.RecordBadTranscodesAsync(AliceId, 5);

        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);
        now = now.AddSeconds(1);
        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);
        Assert.Single(harness.Messages.SentMessages);

        // A lull, then a deliberate retry, gets its own popup.
        now = now.AddSeconds(30);
        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);
        Assert.Equal(2, harness.Messages.SentMessages.Count);
    }

    [Fact]
    public async Task ReReadsTheCountOnceItsShortLivedCacheExpires()
    {
        var now = DateTimeOffset.UtcNow;
        using var harness = new LimitHarness(EnabledConfig(threshold: 5), () => now);
        await harness.RecordBadTranscodesAsync(AliceId, 4);

        Assert.True((await harness.AssessAsync(Request())).IsAdmitted);

        await harness.RecordBadTranscodesAsync(AliceId, 1);

        // Still answering from the cached count.
        Assert.True((await harness.AssessAsync(Request())).IsAdmitted);

        now = now.AddSeconds(30);
        Assert.False((await harness.AssessAsync(Request())).IsAdmitted);
    }

    private static PluginConfiguration EnabledConfig(int threshold) => new()
    {
        EnableTranscodeLimit = true,
        TranscodeLimitThreshold = threshold,
        LoginNagTimeWindow = "Week"
    };

    private static TranscodeLimitRequest Request(
        Guid? userId = null,
        TranscodeReason reasons = TranscodeReason.VideoCodecNotSupported,
        bool isVideoRequest = true,
        bool isLiveStream = false,
        Guid? itemId = null,
        string? playSessionId = "play-1")
    {
        return new TranscodeLimitRequest
        {
            IsVideoRequest = isVideoRequest,
            TranscodeReasons = reasons,
            IsLiveStream = isLiveStream,
            DeviceId = DeviceId,
            PlaySessionId = playSessionId,
            UserId = userId ?? AliceId,
            ItemId = itemId ?? MovieId,
            ItemName = "Movie"
        };
    }

    private sealed class LimitHarness : IDisposable
    {
        private readonly TestEventStore _store = new();
        private readonly SessionInfo _session = TestSessions.Create("session-1", DeviceId, AliceId);

        public LimitHarness(
            PluginConfiguration config,
            Func<DateTimeOffset>? clock = null,
            IClientMessageService? messages = null,
            PrerollVideos? videos = null,
            ILogger<TranscodeLimitGuard>? logger = null)
        {
            Messages = new RecordingClientMessageService();
            Messages.AddSession(_session);

            Guard = new TranscodeLimitGuard(
                _store.Store,
                messages ?? Messages,
                logger ?? NullLogger<TranscodeLimitGuard>.Instance,
                () => config,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(3),
                clock ?? (() => DateTimeOffset.UtcNow), videos);
        }

        public RecordingClientMessageService Messages { get; }

        public SessionInfo Session => _session;

        public TranscodeLimitGuard Guard { get; }

        public Task<TranscodeLimitDecision> AssessAsync(TranscodeLimitRequest request)
            => Guard.AssessAsync(request, CancellationToken.None);

        public Task RecordBadTranscodesAsync(Guid userId, int count, DateTime? timestamp = null, string client = "Jellyfin Web")
            => _store.SeedBadTranscodesAsync(userId, count, timestamp, client);

        /// <summary>
        /// Puts the session into the state Jellyfin leaves it in once playback has been reported.
        /// </summary>
        /// <param name="itemId">The item the session is playing.</param>
        public void SetNowPlaying(Guid itemId)
        {
            _session.NowPlayingItem = new BaseItemDto { Id = itemId, Name = "Movie" };
        }

        public void Dispose() => _store.Dispose();
    }
}
