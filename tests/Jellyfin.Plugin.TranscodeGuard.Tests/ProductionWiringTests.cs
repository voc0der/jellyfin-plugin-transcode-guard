using Jellyfin.Plugin.TranscodeGuard.Browser;
using Jellyfin.Plugin.TranscodeGuard.Messaging;
using Jellyfin.Plugin.TranscodeGuard.Sessions;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

/// <summary>
/// The public constructors are the ones Jellyfin's container calls. They adapt Jellyfin's own
/// services into the delegates the rest of each class is tested through, so these tests check
/// that adaptation against scripted Jellyfin services.
/// </summary>
public class ClientMessageServiceWiringTests
{
    private static readonly Guid UserId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task APlainMessage_GoesThroughJellyfinsMessageCommand()
    {
        var session = ActiveSession();
        var sessionManager = ScriptedProxy.Create<ISessionManager>(out var script);
        var sent = new List<(string? Controlling, string SessionId, MessageCommand Command)>();
        script.Handlers["get_Sessions"] = _ => new[] { session };
        script.Handlers["SendMessageCommand"] = args =>
        {
            sent.Add(((string?)args[0], (string)args[1]!, (MessageCommand)args[2]!));
            return Task.CompletedTask;
        };
        await using var service = new ClientMessageService(sessionManager, new TestLifetime());

        var delivered = await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "Transcode Guard", Text = "text", TimeoutMs = 9000 },
            false,
            "test",
            "plain delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.True(delivered);
        var (controlling, sessionId, command) = Assert.Single(sent);
        Assert.Null(controlling);
        Assert.Equal("session-1", sessionId);
        Assert.Equal("text", command.Text);
        Assert.Same(session, service.ResolveSession("device-1", UserId, Guid.Empty));
    }

    [Fact]
    public async Task AMessageWithExtras_IsSentAsADisplayMessageThatCarriesThem()
    {
        var session = ActiveSession();
        var sessionManager = ScriptedProxy.Create<ISessionManager>(out var script);
        var sent = new List<GeneralCommand>();
        script.Handlers["get_Sessions"] = _ => new[] { session };
        script.Handlers["SendGeneralCommand"] = args =>
        {
            sent.Add((GeneralCommand)args[2]!);
            return Task.CompletedTask;
        };
        await using var service = new ClientMessageService(sessionManager, new TestLifetime());
        var extras = new Dictionary<string, string> { ["TranscodeGuardReason"] = "VideoCodecNotSupported" };

        var delivered = await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "Transcode Guard", Text = "text", TimeoutMs = 9000 },
            extras,
            false,
            "test",
            "delivery with extras",
            false,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.True(delivered);
        var command = Assert.Single(sent);
        Assert.Equal(GeneralCommandType.DisplayMessage, command.Name);
        Assert.Equal("text", command.Arguments["Text"]);
        Assert.Equal("VideoCodecNotSupported", command.Arguments["TranscodeGuardReason"]);
    }

    // Jellyfin stops its hosted services on shutdown; a message queued then must not go out.
    [Fact]
    public async Task ApplicationStopping_RefusesMessagesFromThenOn()
    {
        var session = ActiveSession();
        var sessionManager = ScriptedProxy.Create<ISessionManager>(out var script);
        script.Handlers["get_Sessions"] = _ => new[] { session };
        var lifetime = new TestLifetime();
        await using var service = new ClientMessageService(sessionManager, lifetime);

        await lifetime.StopAsync();
        var delivered = await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "Transcode Guard", Text = "text", TimeoutMs = 9000 },
            false,
            "test",
            "after shutdown",
            false,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.False(delivered);
    }

    internal static SessionInfo ActiveSession()
    {
        var session = TestSessions.Create("session-1", "device-1", UserId);
        session.AddController(new ActiveSessionController());
        return session;
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public Task StopAsync() => _stopping.CancelAsync();

        public void StopApplication() => _stopping.Cancel();
    }
}

public class PausedTranscodeReaperWiringTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task TheStopCommandGoesThroughJellyfinsSessionManager()
    {
        var session = PausedTranscodeTrackerTests.PausedTranscode();
        var harness = new Harness(session, new ServiceCollection().BuildServiceProvider());

        await harness.RunUntilStoppedAsync();

        var (sessionId, request) = Assert.Single(harness.Stops);
        Assert.Equal(session.Id, sessionId);
        Assert.Equal(PlaystateCommand.Stop, request.Command);
    }

    [Fact]
    public async Task AClientThatIgnoresTheStop_HasItsDevicesJobsEndedByTheTranscodeManager()
    {
        var session = PausedTranscodeTrackerTests.PausedTranscode();
        var transcodeManager = ScriptedProxy.Create<ITranscodeManager>(out var script);
        var killed = new List<(string DeviceId, string? PlaySessionId)>();
        script.Handlers["KillTranscodingJobs"] = args =>
        {
            killed.Add(((string)args[0]!, (string?)args[1]));
            return Task.CompletedTask;
        };
        var harness = new Harness(session, new ServiceCollection().AddSingleton(transcodeManager).BuildServiceProvider());

        await harness.RunUntilKilledAsync();

        Assert.Equal((session.DeviceId, (string?)null), Assert.Single(killed));
    }

    [Fact]
    public async Task WithoutATranscodeManager_TheClientIsStillStopped_AndTheGapIsLogged()
    {
        var session = PausedTranscodeTrackerTests.PausedTranscode();
        var harness = new Harness(session, new ServiceCollection().BuildServiceProvider());

        await harness.RunUntilKilledAsync();

        Assert.Single(harness.Stops);
        Assert.Single(harness.Logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("could not be resolved", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATranscodeManagerThatCannotBeBuilt_CostsOnlyTheServerSideKill()
    {
        var session = PausedTranscodeTrackerTests.PausedTranscode();
        var services = new ServiceCollection()
            .AddSingleton<ITranscodeManager>(_ => throw new InvalidOperationException("not on this server"))
            .BuildServiceProvider();
        var harness = new Harness(session, services);

        await harness.RunUntilKilledAsync();

        Assert.Single(harness.Stops);
        Assert.Contains(harness.Logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("transcode manager is unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASessionWithoutADeviceId_CannotHaveItsJobEnded()
    {
        var session = PausedTranscodeTrackerTests.PausedTranscode();
        session.DeviceId = null;
        var harness = new Harness(session, new ServiceCollection().BuildServiceProvider());

        await harness.RunUntilKilledAsync();

        Assert.Contains(harness.Logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("has no device ID", StringComparison.Ordinal));
    }

    private sealed class Harness
    {
        private readonly PausedTranscodeReaper _reaper;
        private readonly Configuration.PluginConfiguration _config = PausedTranscodeTrackerTests.EnabledConfig();

        internal Harness(SessionInfo session, IServiceProvider services)
        {
            _config.PausedTranscodeWarningMinutes = 0;
            var sessionManager = ScriptedProxy.Create<ISessionManager>(out var script);
            script.Handlers["get_Sessions"] = _ => new[] { session };
            script.Handlers["SendPlaystateCommand"] = args =>
            {
                Stops.Add(((string)args[1]!, (PlaystateRequest)args[2]!));
                return Task.CompletedTask;
            };
            _reaper = new PausedTranscodeReaper(sessionManager, new RecordingClientMessageService(), services, Logger);
        }

        internal List<(string SessionId, PlaystateRequest Request)> Stops { get; } = new();

        internal ListLogger<PausedTranscodeReaper> Logger { get; } = new();

        internal async Task RunUntilStoppedAsync()
        {
            await _reaper.RunOnceAsync(_config, Start);
            await _reaper.RunOnceAsync(_config, Start.AddMinutes(25));
        }

        // The client is asked to stop at the timeout, and its job is ended a tick after that.
        internal async Task RunUntilKilledAsync()
        {
            await RunUntilStoppedAsync();
            await _reaper.RunOnceAsync(_config, Start.AddMinutes(26));
        }
    }
}

[Collection(PlaybackMonitorCollection.Name)]
public sealed class PluginTests : IDisposable
{
    private readonly Plugin? _previousPlugin = Plugin.Instance;
    private readonly string _root = Directory.CreateTempSubdirectory("transcode-guard-plugin-").FullName;
    private readonly Plugin _plugin;

    public PluginTests()
    {
        _plugin = new Plugin(new TestApplicationPaths(_root), new PlaybackConfigurationSerializer());
    }

    public void Dispose()
    {
        typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, _previousPlugin);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Identity_IsTheCatalogueIdentity()
    {
        Assert.Equal("Transcode Guard", _plugin.Name);
        Assert.Equal(Plugin.PluginId, _plugin.Id);
        Assert.False(string.IsNullOrWhiteSpace(_plugin.Description));
        Assert.Same(_plugin, Plugin.Instance);
    }

    [Fact]
    public void TheConfigurationPage_IsEmbedded()
    {
        var page = Assert.Single(_plugin.GetPages());

        Assert.Equal("Transcode Guard", page.Name);
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath);
        Assert.NotNull(stream);
    }

    // JavaScript Injector is optional, so uninstalling must not depend on it being loaded. The
    // test process has no injector, which is the case this pins.
    [Fact]
    public void OnUninstalling_CompletesWithoutJavaScriptInjector()
    {
        Assert.Null(JavaScriptInjectorBridge.LocatePluginInterface());

        Assert.Null(Record.Exception(_plugin.OnUninstalling));
    }
}

/// <summary>
/// The timer's tick around <see cref="PausedTranscodeReaper.RunOnceAsync"/>: it reads the live
/// settings, never overlaps itself, and never lets a failure stop the next tick.
/// </summary>
[Collection(PlaybackMonitorCollection.Name)]
public sealed class PausedTranscodeReaperTickTests : IDisposable
{
    private readonly Plugin? _previousPlugin = Plugin.Instance;
    private readonly string _root = Directory.CreateTempSubdirectory("transcode-guard-reaper-").FullName;
    private readonly ListLogger<PausedTranscodeReaper> _logger = new();
    private int _sessionReads;

    public void Dispose()
    {
        typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, _previousPlugin);
        Directory.Delete(_root, recursive: true);
    }

    private void LoadPlugin()
    {
        var plugin = new Plugin(new TestApplicationPaths(_root), new PlaybackConfigurationSerializer());
        plugin.Configuration.EnablePausedTranscodeReaper = true;
    }

    private PausedTranscodeReaper Reaper(Func<IEnumerable<SessionInfo>> sessions)
        => new(() =>
        {
            Interlocked.Increment(ref _sessionReads);
            return sessions();
        }, (_, _) => Task.CompletedTask, null, new RecordingClientMessageService(), _logger);

    [Fact]
    public async Task ATickBeforeThePluginHasLoaded_DoesNothing()
    {
        typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, null);
        using var reaper = Reaper(() => []);

        await reaper.RunTickAsync();

        Assert.Equal(0, _sessionReads);
    }

    [Fact]
    public async Task ATickThatFails_IsLogged_AndTheNextTickStillRuns()
    {
        LoadPlugin();
        using var reaper = Reaper(() => throw new InvalidOperationException("session table busy"));

        await reaper.RunTickAsync();
        reaper.OnTick(null);
        await WaitFor(() => Volatile.Read(ref _sessionReads) == 2);

        Assert.Contains(_logger.Entries.ToArray(), entry => entry.Level == LogLevel.Error
            && entry.Message.Contains("Error reaping paused transcodes", StringComparison.Ordinal));
    }

    // Two passes over the same session would send the stop command twice.
    [Fact]
    public async Task ATickStillRunning_SkipsTheNextOne()
    {
        LoadPlugin();
        var release = new TaskCompletionSource();
        using var reaper = Reaper(() =>
        {
            release.Task.Wait(TimeSpan.FromSeconds(5));
            return [];
        });

        // The timer calls OnTick on a pool thread; the first tick holds that thread here.
        var first = Task.Run(() => reaper.OnTick(null), TestContext.Current.CancellationToken);
        await WaitFor(() => Volatile.Read(ref _sessionReads) == 1);
        reaper.OnTick(null);
        release.SetResult();
        await first;

        Assert.Equal(1, Volatile.Read(ref _sessionReads));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}

/// <summary>
/// The constructors Jellyfin's container calls read the live settings from the plugin. Before
/// the plugin has loaded there are none, and every guard stands aside.
/// </summary>
[Collection(PlaybackMonitorCollection.Name)]
public sealed class GuardsBeforeThePluginLoadsTests : IDisposable
{
    private readonly Plugin? _previousPlugin = Plugin.Instance;

    public GuardsBeforeThePluginLoadsTests()
        => typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, null);

    public void Dispose() => typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, _previousPlugin);

    [Fact]
    public async Task EveryGuardAdmitsWhileThereAreNoSettings()
    {
        using var store = new TestEventStore();
        var messages = new RecordingClientMessageService();
        var request = new Limits.TranscodeLimitRequest { UserId = Guid.NewGuid(), ItemId = Guid.NewGuid(), DeviceId = "device-1", IsVideoRequest = true, OutputVideoCodec = "h264" };

        var limit = new Limits.TranscodeLimitGuard(store.Store, messages, NullLogger<Limits.TranscodeLimitGuard>.Instance, null!);
        var concurrent = new Limits.ConcurrentTranscodeGuard(messages, NullLogger<Limits.ConcurrentTranscodeGuard>.Instance);
        var gpu = new Gpu.GpuResourceGuard(FakeGpuMemoryProvider.WithFreeMiB(1), messages, NullLogger<Gpu.GpuResourceGuard>.Instance);

        Assert.True((await limit.AssessAsync(request, CancellationToken.None)).IsAdmitted);
        Assert.True((await concurrent.AssessAsync(request, CancellationToken.None)).IsAdmitted);
        Assert.True((await gpu.TryReserveAsync(new Gpu.GpuTranscodeRequest { IsVideoRequest = true, OutputVideoCodec = "av1", CommandLineArguments = "-hwaccel cuda -i in.mkv -c:v av1_nvenc out.ts" }, CancellationToken.None)).IsAdmitted);
    }
}
