using Jellyfin.Plugin.TranscodeGuard.Browser;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Data;
using Jellyfin.Plugin.TranscodeGuard.Gpu;
using Jellyfin.Plugin.TranscodeGuard.Limits;
using Jellyfin.Plugin.TranscodeGuard.Messaging;
using Jellyfin.Plugin.TranscodeGuard.Prerolls;
using Jellyfin.Plugin.TranscodeGuard.Sessions;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

public class GuardedTranscodeManagerTests
{
    private const string CudaNvencArguments =
        "-init_hw_device cuda=cu:0 -filter_hw_device cu -hwaccel cuda -hwaccel_output_format cuda " +
        "-i \"/media/movie.mkv\" -vf \"tonemap_cuda=format=yuv420p,scale_cuda=1920:1080\" " +
        "-codec:v:0 h264_nvenc -codec:a:0 libfdk_aac";

    private static readonly Guid AliceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid MovieTwoId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    /// <summary>
    /// Stands in for Jellyfin's TranscodeManager: records whether FFmpeg would have been launched.
    /// </summary>
    private sealed class SpyTranscodeManager : ITranscodeManager, IDisposable
    {
        public int StartFfMpegCallCount { get; private set; }

        public int DisposeCallCount { get; private set; }

        public int StartFailuresRemaining { get; set; }

        public System.Diagnostics.Process? JobProcess { get; set; }

        public bool Disposed => DisposeCallCount > 0;

        public Task<TranscodingJob> StartFfMpeg(
            StreamState state,
            string outputPath,
            string commandLineArguments,
            Guid userId,
            TranscodingJobType transcodingJobType,
            CancellationTokenSource cancellationTokenSource,
            string? workingDirectory = null)
        {
            StartFfMpegCallCount++;
            if (StartFailuresRemaining > 0)
            {
                StartFailuresRemaining--;
                throw new InvalidOperationException("inner start failed after process creation");
            }

            return Task.FromResult(new TranscodingJob(NullLogger<TranscodingJob>.Instance) { Process = JobProcess });
        }

        public TranscodingJob? GetTranscodingJob(string playSessionId) => null;

        public TranscodingJob? GetTranscodingJob(string path, TranscodingJobType type) => null;

        public void PingTranscodingJob(string playSessionId, bool? isUserPaused)
        {
        }

        public Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles)
            => Task.CompletedTask;

        public void ReportTranscodingProgress(
            TranscodingJob job,
            StreamState state,
            TimeSpan? transcodingPosition,
            float? framerate,
            double? percentComplete,
            long? bytesTranscoded,
            int? bitRate)
        {
        }

        public TranscodingJob? OnTranscodeBeginRequest(string path, TranscodingJobType type) => null;

        public void OnTranscodeEndRequest(TranscodingJob job)
        {
        }

        public ValueTask<IDisposable> LockAsync(string outputPath, CancellationToken cancellationToken)
            => ValueTask.FromResult<IDisposable>(new MemoryStream());

        public void Dispose() => DisposeCallCount++;
    }

    private sealed class ThrowingGpuMemoryProvider : IGpuMemoryProvider
    {
        public Task<GpuMemoryQueryResult> GetFreeMemoryAsync(
            int gpuIndex,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("boom");
    }

    private static StreamState CreateHardwareVideoState(string outputVideoCodec = "av1")
    {
        var state = new StreamState(null!, TranscodingJobType.Hls, null!)
        {
            Request = new VideoRequestDto
            {
                Id = MovieTwoId,
                DeviceId = "device-2",
                PlaySessionId = "play-2",
                MaxWidth = 1920,
                MaxHeight = 1080
            },
            OutputVideoCodec = outputVideoCodec,
            MediaSource = new MediaSourceInfo { Name = "Movie Two" },
            VideoStream = new MediaStream
            {
                Width = 3840,
                Height = 2160,
                BitDepth = 10,
                Codec = "hevc",
                RefFrames = 4,
                ColorTransfer = "smpte2084",
                ColorPrimaries = "bt2020"
            }
        };

        return state;
    }

    /// <summary>
    /// A limit guard that is switched off, for the tests that are about the GPU guard. Its store
    /// is never read, so it needs no seeding and no cleanup.
    /// </summary>
    /// <returns>The guard.</returns>
    private static TranscodeLimitGuard DisabledLimitGuard()
    {
        return CreateLimitGuard(
            new PluginConfiguration { EnableTranscodeLimit = false },
            new TestEventStore().Store,
            new RecordingClientMessageService());
    }

    /// <summary>
    /// A simultaneous transcode guard that is switched off, for the tests about the other guards.
    /// </summary>
    /// <returns>The guard.</returns>
    private static ConcurrentTranscodeGuard DisabledConcurrentGuard()
    {
        return new ConcurrentTranscodeGuard(
            new RecordingClientMessageService(),
            NullLogger<ConcurrentTranscodeGuard>.Instance,
            () => new PluginConfiguration());
    }

    private static TranscodeLimitGuard CreateLimitGuard(
        PluginConfiguration config,
        TranscodeEventStore store,
        RecordingClientMessageService messages)
    {
        return new TranscodeLimitGuard(
            store,
            messages,
            NullLogger<TranscodeLimitGuard>.Instance,
            () => config);
    }

    private static (GuardedTranscodeManager Decorator, SpyTranscodeManager Inner, RecordingClientMessageService Messages)
        CreateDecorator(int freeMiB, bool guardEnabled = true)
    {
        var config = new PluginConfiguration
        {
            EnableGpuResourceGuard = guardEnabled,
            GpuIndex = 0
        };

        var messages = new RecordingClientMessageService();
        messages.AddSession(TestSessions.Create("session-2", "device-2", AliceId));

        var guard = new GpuResourceGuard(
            FakeGpuMemoryProvider.WithFreeMiB(freeMiB),
            messages,
            NullLogger<GpuResourceGuard>.Instance,
            () => config);

        var inner = new SpyTranscodeManager();
        var decorator = new GuardedTranscodeManager(inner, guard, DisabledLimitGuard(), DisabledConcurrentGuard(), NullLogger<GuardedTranscodeManager>.Instance);

        return (decorator, inner, messages);
    }

    [Fact]
    public async Task StartFfMpeg_LowVramRefusesWithoutEverLaunchingFfmpeg()
    {
        var (decorator, inner, messages) = CreateDecorator(freeMiB: 700);
        using var cts = new CancellationTokenSource();

        // Jellyfin's own SecurityException, not the BCL type of the same name: its exception
        // middleware resolves the name against MediaBrowser.Controller.Net, maps this to HTTP 403,
        // and logs it without a stack trace. Verified against a live 10.11.11 server - the BCL
        // type falls through to 500 with a full trace.
        var ex = await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
            CreateHardwareVideoState(),
            "/config/transcodes/abc.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            cts));

        Assert.Equal("MediaBrowser.Controller.Net.SecurityException", ex.GetType().FullName);
        Assert.Contains("VRAM budget", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, inner.StartFfMpegCallCount);
        Assert.Single(messages.SentMessages);
    }

    [Fact]
    public async Task StartFfMpeg_LowVramRefusalTellsABrowserWhyItWasTranscoding()
    {
        var config = new PluginConfiguration
        {
            EnableGpuResourceGuard = true,
            GpuIndex = 0,
            EnableBrowserInstallNag = true
        };

        var messages = new RecordingClientMessageService();
        messages.AddSession(TestSessions.Create("session-2", "device-2", AliceId));

        var guard = new GpuResourceGuard(
            FakeGpuMemoryProvider.WithFreeMiB(700),
            messages,
            NullLogger<GpuResourceGuard>.Instance,
            () => config);
        var decorator = new GuardedTranscodeManager(
            new SpyTranscodeManager(),
            guard,
            DisabledLimitGuard(),
            DisabledConcurrentGuard(),
            NullLogger<GuardedTranscodeManager>.Instance);

        var state = CreateHardwareVideoState();
        state.Request.TranscodeReasons = nameof(TranscodeReason.VideoCodecNotSupported);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
            state,
            "/config/transcodes/abc.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            cts));

        var arguments = Assert.Single(messages.SentExtraArguments);
        Assert.NotNull(arguments);
        Assert.Equal("Video codec not supported", arguments[BrowserNagRules.ReasonArgument]);
    }

    [Fact]
    public async Task StartFfMpeg_SufficientVramLaunchesNormally()
    {
        var (decorator, inner, messages) = CreateDecorator(freeMiB: 2500);
        using var cts = new CancellationTokenSource();

        var job = await decorator.StartFfMpeg(
            CreateHardwareVideoState(),
            "/config/transcodes/abc.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            cts);

        Assert.NotNull(job);
        Assert.Equal(1, inner.StartFfMpegCallCount);
        Assert.Empty(messages.SentMessages);
    }

    [Fact]
    public async Task StartFfMpeg_RemuxLaunchesEvenWhenVramIsExhausted()
    {
        var (decorator, inner, messages) = CreateDecorator(freeMiB: 10);
        using var cts = new CancellationTokenSource();

        await decorator.StartFfMpeg(
            CreateHardwareVideoState("copy"),
            "/config/transcodes/abc.m3u8",
            "-i \"/media/movie.mkv\" -codec:v:0 copy -codec:a:0 libfdk_aac",
            AliceId,
            TranscodingJobType.Hls,
            cts);

        Assert.Equal(1, inner.StartFfMpegCallCount);
        Assert.Empty(messages.SentMessages);
    }

    [Fact]
    public async Task StartFfMpeg_GuardDisabledLeavesBehaviourUnchanged()
    {
        var (decorator, inner, _) = CreateDecorator(freeMiB: 10, guardEnabled: false);
        using var cts = new CancellationTokenSource();

        await decorator.StartFfMpeg(
            CreateHardwareVideoState(),
            "/config/transcodes/abc.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            cts);

        Assert.Equal(1, inner.StartFfMpegCallCount);
    }

    [Fact]
    public async Task StartFfMpeg_AllowsPlaybackWhenTheGuardItselfFails()
    {
        // A guard that throws must never become an outage.
        var guard = new GpuResourceGuard(
            new ThrowingGpuMemoryProvider(),
            new RecordingClientMessageService(),
            NullLogger<GpuResourceGuard>.Instance,
            () => new PluginConfiguration { EnableGpuResourceGuard = true });

        var inner = new SpyTranscodeManager();
        var decorator = new GuardedTranscodeManager(inner, guard, DisabledLimitGuard(), DisabledConcurrentGuard(), NullLogger<GuardedTranscodeManager>.Instance);
        using var cts = new CancellationTokenSource();

        await decorator.StartFfMpeg(
            CreateHardwareVideoState(),
            "/config/transcodes/abc.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            cts);

        Assert.Equal(1, inner.StartFfMpegCallCount);
    }

    [Fact]
    public async Task StartFfMpeg_InnerFailureRetainsTheRaceWindowReservation()
    {
        var (decorator, inner, _) = CreateDecorator(freeMiB: 2000);
        inner.StartFailuresRemaining = 1;
        using var firstCts = new CancellationTokenSource();
        using var secondCts = new CancellationTokenSource();

        await Assert.ThrowsAsync<InvalidOperationException>(() => decorator.StartFfMpeg(
            CreateHardwareVideoState(),
            "/config/transcodes/first.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            firstCts));

        await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
            CreateHardwareVideoState(),
            "/config/transcodes/second.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            secondCts));

        Assert.Equal(1, inner.StartFfMpegCallCount);
    }

    [Fact]
    public async Task StartFfMpeg_RefusalReasonFailureStillReturnsJellyfins403()
    {
        var accessCount = 0;
        var config = new PluginConfiguration { EnableGpuResourceGuard = true };
        var guard = new GpuResourceGuard(
            FakeGpuMemoryProvider.WithFreeMiB(10),
            new RecordingClientMessageService(),
            NullLogger<GpuResourceGuard>.Instance,
            () => ++accessCount == 1 ? config : throw new InvalidOperationException("config reload failed"));
        var inner = new SpyTranscodeManager();
        var decorator = new GuardedTranscodeManager(
            inner,
            guard,
            DisabledLimitGuard(),
            DisabledConcurrentGuard(),
            new ThrowingLogger<GuardedTranscodeManager>());
        using var cts = new CancellationTokenSource();

        var exception = await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
            CreateHardwareVideoState(),
            "/config/transcodes/abc.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            cts));

        Assert.Equal("MediaBrowser.Controller.Net.SecurityException", exception.GetType().FullName);
        Assert.Equal(0, inner.StartFfMpegCallCount);
    }

    [Fact]
    public async Task StartFfMpeg_RefusesAUserOverTheTranscodeLimitBeforeFfmpegStarts()
    {
        using var store = new TestEventStore();
        await store.SeedBadTranscodesAsync(AliceId, 3);

        var messages = new RecordingClientMessageService();
        messages.AddSession(TestSessions.Create("session-2", "device-2", AliceId));
        var config = new PluginConfiguration
        {
            EnableTranscodeLimit = true,
            TranscodeLimitThreshold = 3,
            EnableGpuResourceGuard = false
        };

        var inner = new SpyTranscodeManager();
        var decorator = new GuardedTranscodeManager(
            inner,
            new GpuResourceGuard(
                FakeGpuMemoryProvider.WithFreeMiB(100000),
                messages,
                NullLogger<GpuResourceGuard>.Instance,
                () => config),
            CreateLimitGuard(config, store.Store, messages),
            DisabledConcurrentGuard(),
            NullLogger<GuardedTranscodeManager>.Instance);

        var state = CreateHardwareVideoState();
        state.Request.TranscodeReasons = nameof(TranscodeReason.VideoCodecNotSupported);
        using var cts = new CancellationTokenSource();

        var exception = await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
            state,
            "/config/transcodes/abc.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            cts));

        Assert.Equal("MediaBrowser.Controller.Net.SecurityException", exception.GetType().FullName);
        Assert.Equal(0, inner.StartFfMpegCallCount);
        Assert.Single(messages.SentMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartFfMpeg_LimitRefusalSurvivesPlaybackReportsAndRepeatedFallbacks(bool replacePlaySessionId)
    {
        using var store = new TestEventStore();
        await store.SeedBadTranscodesAsync(AliceId, 1);
        var config = new PluginConfiguration { EnableTranscodeLimit = true, TranscodeLimitThreshold = 1 };
        var messages = new RecordingClientMessageService();
        var session = TestSessions.Create("session-2", "device-2", AliceId);
        messages.AddSession(session);
        var now = DateTimeOffset.UtcNow;
        var (decorator, inner) = CreateLimitDecorator(config, store.Store, messages, () => now);
        var state = CreateHardwareVideoState();
        state.Request.TranscodeReasons = nameof(TranscodeReason.VideoCodecNotSupported);

        for (var attempt = 0; attempt < 6; attempt++)
        {
            using var cts = new CancellationTokenSource();
            await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
                state, $"/config/transcodes/retry-{attempt}.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts));

            // A failed start is still reported by the browser. Fallbacks can obtain a new
            // playback ID, and later requests can outlive the count and notification caches.
            session.NowPlayingItem = new BaseItemDto { Id = MovieTwoId };
            if (replacePlaySessionId)
            {
                state.Request.PlaySessionId = $"retry-{attempt}";
            }

            now = now.AddSeconds(attempt < 2 ? 1 : 10);
        }

        Assert.Equal(0, inner.StartFfMpegCallCount);
        Assert.Equal(4, messages.SentMessages.Count);

        // Raising the policy limit releases the playback without restarting the server.
        config.TranscodeLimitThreshold = 2;
        using var allowedCts = new CancellationTokenSource();
        await decorator.StartFfMpeg(
            state, "/config/transcodes/allowed.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, allowedCts);
        Assert.Equal(1, inner.StartFfMpegCallCount);
    }

    [Fact]
    public async Task StartFfMpeg_SuccessfulPlaybackCanSeekAtTheLimitButCannotGrantANewPlaybackAdmission()
    {
        using var store = new TestEventStore();
        var config = new PluginConfiguration { EnableTranscodeLimit = true, TranscodeLimitThreshold = 1 };
        var messages = new RecordingClientMessageService();
        var session = TestSessions.Create("session-2", "device-2", AliceId);
        messages.AddSession(session);
        var now = DateTimeOffset.UtcNow;
        var (decorator, inner) = CreateLimitDecorator(config, store.Store, messages, () => now);
        var state = CreateHardwareVideoState();
        state.Request.TranscodeReasons = nameof(TranscodeReason.VideoCodecNotSupported);
        using var cts = new CancellationTokenSource();

        await decorator.StartFfMpeg(
            state, "/config/transcodes/start.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);
        await store.SeedBadTranscodesAsync(AliceId, 1);
        session.NowPlayingItem = new BaseItemDto { Id = MovieTwoId };
        now = now.AddHours(4);

        await decorator.StartFfMpeg(
            state, "/config/transcodes/seek.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);
        Assert.Equal(2, inner.StartFfMpegCallCount);
        Assert.Empty(messages.SentMessages);

        state.Request.PlaySessionId = "new-playback";
        await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
            state, "/config/transcodes/replay.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts));
        Assert.Equal(2, inner.StartFfMpegCallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartFfMpeg_FailedOrGpuRefusedLaunchDoesNotGrantContinuation(bool gpuRefusal)
    {
        using var store = new TestEventStore();
        var config = new PluginConfiguration
        {
            EnableTranscodeLimit = true,
            TranscodeLimitThreshold = 1,
            EnableGpuResourceGuard = gpuRefusal
        };
        var messages = new RecordingClientMessageService();
        var session = TestSessions.Create("session-2", "device-2", AliceId);
        messages.AddSession(session);
        var now = DateTimeOffset.UtcNow;
        var (decorator, inner) = CreateLimitDecorator(config, store.Store, messages, () => now);
        inner.StartFailuresRemaining = 1;
        var state = CreateHardwareVideoState();
        state.Request.TranscodeReasons = nameof(TranscodeReason.VideoCodecNotSupported);
        using var cts = new CancellationTokenSource();

        var firstFailure = await Record.ExceptionAsync(() => decorator.StartFfMpeg(
            state, "/config/transcodes/start.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts));
        Assert.IsType(gpuRefusal ? typeof(SecurityException) : typeof(InvalidOperationException), firstFailure);

        config.EnableGpuResourceGuard = false;
        await store.SeedBadTranscodesAsync(AliceId, 1);
        session.NowPlayingItem = new BaseItemDto { Id = MovieTwoId };
        now = now.AddSeconds(10);
        var launchAttempts = inner.StartFfMpegCallCount;

        var refusal = await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
            state, "/config/transcodes/retry.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts));
        Assert.Contains("configured limit of 1", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(launchAttempts, inner.StartFfMpegCallCount);
    }

    private static (GuardedTranscodeManager Decorator, SpyTranscodeManager Inner) CreateLimitDecorator(
        PluginConfiguration config,
        TranscodeEventStore store,
        RecordingClientMessageService messages,
        Func<DateTimeOffset> clock)
    {
        var inner = new SpyTranscodeManager();
        var decorator = new GuardedTranscodeManager(
            inner,
            new GpuResourceGuard(
                FakeGpuMemoryProvider.WithFreeMiB(10), messages, NullLogger<GpuResourceGuard>.Instance, () => config),
            new TranscodeLimitGuard(
                store, messages, NullLogger<TranscodeLimitGuard>.Instance, () => config,
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3), clock),
            DisabledConcurrentGuard(),
            NullLogger<GuardedTranscodeManager>.Instance);
        return (decorator, inner);
    }

    [Fact]
    public async Task StartFfMpeg_LetsABitrateOnlyTranscodeThroughForTheSameOverLimitUser()
    {
        using var store = new TestEventStore();
        await store.SeedBadTranscodesAsync(AliceId, 3);

        var messages = new RecordingClientMessageService();
        messages.AddSession(TestSessions.Create("session-2", "device-2", AliceId));
        var config = new PluginConfiguration
        {
            EnableTranscodeLimit = true,
            TranscodeLimitThreshold = 3,
            EnableGpuResourceGuard = false
        };

        var inner = new SpyTranscodeManager();
        var decorator = new GuardedTranscodeManager(
            inner,
            new GpuResourceGuard(
                FakeGpuMemoryProvider.WithFreeMiB(100000),
                messages,
                NullLogger<GpuResourceGuard>.Instance,
                () => config),
            CreateLimitGuard(config, store.Store, messages),
            DisabledConcurrentGuard(),
            NullLogger<GuardedTranscodeManager>.Instance);

        // Jellyfin reports no reason when the client is simply capping bitrate.
        var state = CreateHardwareVideoState();
        using var cts = new CancellationTokenSource();

        await decorator.StartFfMpeg(
            state,
            "/config/transcodes/abc.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            cts);

        Assert.Equal(1, inner.StartFfMpegCallCount);
        Assert.Empty(messages.SentMessages);
    }

    private static (GuardedTranscodeManager Decorator, SpyTranscodeManager Inner, RecordingClientMessageService Messages)
        CreateConcurrencyDecorator(PluginConfiguration config, int freeMiB = 100000)
    {
        var messages = new RecordingClientMessageService();
        messages.AddSession(TestSessions.Create("session-1", "device-1", AliceId));
        messages.AddSession(TestSessions.Create("session-2", "device-2", AliceId));

        var inner = new SpyTranscodeManager();
        var decorator = new GuardedTranscodeManager(
            inner,
            new GpuResourceGuard(
                FakeGpuMemoryProvider.WithFreeMiB(freeMiB), messages, NullLogger<GpuResourceGuard>.Instance, () => config),
            DisabledLimitGuard(),
            new ConcurrentTranscodeGuard(messages, NullLogger<ConcurrentTranscodeGuard>.Instance, () => config),
            NullLogger<GuardedTranscodeManager>.Instance);
        return (decorator, inner, messages);
    }

    private static StreamState CreateHardwareVideoStateOn(string deviceId)
    {
        var state = CreateHardwareVideoState();
        state.Request.DeviceId = deviceId;
        state.Request.PlaySessionId = "play-" + deviceId;
        return state;
    }

    private static PluginConfiguration OneTranscodeAtATime(bool gpuGuardEnabled = false)
    {
        return new PluginConfiguration
        {
            EnableConcurrentTranscodeLimit = true,
            MaxConcurrentTranscodes = 1,
            EnableGpuResourceGuard = gpuGuardEnabled
        };
    }

    [Fact]
    public async Task StartFfMpeg_RefusesADeviceOverTheSimultaneousLimitBeforeFfmpegStarts()
    {
        var (decorator, inner, messages) = CreateConcurrencyDecorator(OneTranscodeAtATime());
        using var cts = new CancellationTokenSource();

        await decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-1"), "/config/transcodes/a.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);

        var refusal = await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-2"), "/config/transcodes/b.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts));

        Assert.Equal("MediaBrowser.Controller.Net.SecurityException", refusal.GetType().FullName);
        Assert.Contains("limit of 1 at a time", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(1, inner.StartFfMpegCallCount);
        Assert.Equal("session-2", Assert.Single(messages.SentMessages).Session.Id);
    }

    [Fact]
    public async Task StartFfMpeg_ASeekOnTheTranscodingDeviceIsNeverRefusedByTheSimultaneousLimit()
    {
        var (decorator, inner, _) = CreateConcurrencyDecorator(OneTranscodeAtATime());
        using var cts = new CancellationTokenSource();

        await decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-1"), "/config/transcodes/a.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);
        await decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-1"), "/config/transcodes/a-seek.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);

        Assert.Equal(2, inner.StartFfMpegCallCount);
    }

    [Fact]
    public async Task StartFfMpeg_ALaunchedTranscodeHoldsItsPlaceUntilFfmpegExits()
    {
        var (decorator, inner, _) = CreateConcurrencyDecorator(OneTranscodeAtATime());
        using var cts = new CancellationTokenSource();

        var job = await decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-1"), "/config/transcodes/a.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);
        await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-2"), "/config/transcodes/b.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts));

        job.HasExited = true;

        await decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-2"), "/config/transcodes/b.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);
        Assert.Equal(2, inner.StartFfMpegCallCount);
    }

    [Fact]
    public async Task StartFfMpeg_AGpuRefusalGivesTheSimultaneousPlaceBack()
    {
        var config = OneTranscodeAtATime(gpuGuardEnabled: true);
        var (decorator, inner, _) = CreateConcurrencyDecorator(config, freeMiB: 700);
        using var cts = new CancellationTokenSource();

        var refusal = await Assert.ThrowsAsync<SecurityException>(() => decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-1"), "/config/transcodes/a.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts));
        Assert.Contains("VRAM budget", refusal.Message, StringComparison.Ordinal);

        // Device 1 never started, so it must not be holding the user's only place.
        config.EnableGpuResourceGuard = false;
        await decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-2"), "/config/transcodes/b.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);

        Assert.Equal(1, inner.StartFfMpegCallCount);
    }

    [Fact]
    public async Task StartFfMpeg_AFailedStartGivesTheSimultaneousPlaceBack()
    {
        var (decorator, inner, _) = CreateConcurrencyDecorator(OneTranscodeAtATime());
        inner.StartFailuresRemaining = 1;
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAsync<InvalidOperationException>(() => decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-1"), "/config/transcodes/a.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts));

        await decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-2"), "/config/transcodes/b.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);

        Assert.Equal(2, inner.StartFfMpegCallCount);
    }

    [Fact]
    public async Task StartFfMpeg_RemuxIsNeverCountedByTheSimultaneousLimit()
    {
        var (decorator, inner, _) = CreateConcurrencyDecorator(OneTranscodeAtATime());
        using var cts = new CancellationTokenSource();

        var remux = CreateHardwareVideoStateOn("device-1");
        remux.OutputVideoCodec = "copy";
        await decorator.StartFfMpeg(
            remux, "/config/transcodes/a.m3u8", "-i \"/media/movie.mkv\" -codec:v:0 copy", AliceId, TranscodingJobType.Hls, cts);
        await decorator.StartFfMpeg(
            CreateHardwareVideoStateOn("device-2"), "/config/transcodes/b.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);

        Assert.Equal(2, inner.StartFfMpegCallCount);
    }

    [Fact]
    public async Task StartFfMpeg_MissingRequestMetadataDoesNotBreakPlayback()
    {
        var (decorator, inner, _) = CreateDecorator(freeMiB: 2500);
        var state = new StreamState(null!, TranscodingJobType.Hls, null!)
        {
            OutputVideoCodec = "h264",
            VideoStream = new MediaStream
            {
                Width = 1920,
                Height = 1080,
                BitDepth = 8,
                Codec = "h264"
            }
        };
        using var cts = new CancellationTokenSource();

        await decorator.StartFfMpeg(
            state,
            "/config/transcodes/abc.m3u8",
            CudaNvencArguments,
            AliceId,
            TranscodingJobType.Hls,
            cts);

        Assert.Equal(1, inner.StartFfMpegCallCount);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var (decorator, inner, _) = CreateDecorator(freeMiB: 2500);

        decorator.Dispose();
        decorator.Dispose();

        Assert.Equal(1, inner.DisposeCallCount);
    }

    [Fact]
    public void Dispose_DisposesTheInnerManager()
    {
        var (decorator, inner, _) = CreateDecorator(freeMiB: 2500);

        decorator.Dispose();

        Assert.True(inner.Disposed);
    }

    private static ServiceCollection BuildDecoratableCollection()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITranscodeManager, SpyTranscodeManager>();
        services.AddSingleton<IGpuMemoryProvider>(FakeGpuMemoryProvider.WithFreeMiB(2500));
        services.AddSingleton<IClientMessageService>(new RecordingClientMessageService());
        services.AddSingleton(new GpuResourceGuard(
            FakeGpuMemoryProvider.WithFreeMiB(2500),
            new RecordingClientMessageService(),
            NullLogger<GpuResourceGuard>.Instance,
            () => new PluginConfiguration()));
        services.AddSingleton(DisabledLimitGuard());
        services.AddSingleton(DisabledConcurrentGuard());
        services.AddSingleton<ILogger<GuardedTranscodeManager>>(NullLogger<GuardedTranscodeManager>.Instance);
        return services;
    }

    [Fact]
    public void DecorateTranscodeManager_ReplacesJellyfinsRegistrationInPlace()
    {
        var services = BuildDecoratableCollection();

        PluginServiceRegistrator.TryDecorateTranscodeManager(services);

        Assert.Null(PluginServiceRegistrator.DecorationFailure);

        // Exactly one registration must remain, or Jellyfin would resolve an unguarded manager.
        Assert.Single(services, service => service.ServiceType == typeof(ITranscodeManager));

        using var provider = services.BuildServiceProvider();
        var resolved = provider.GetRequiredService<ITranscodeManager>();

        var decorator = Assert.IsType<GuardedTranscodeManager>(resolved);
        Assert.Same(decorator, provider.GetRequiredService<ITranscodeManager>());
    }

    [Fact]
    public void DecorateTranscodeManager_LeavesAFactoryRegistrationAlone()
    {
        // Only a concrete implementation type can be rebuilt safely; anything else is left as-is.
        var services = new ServiceCollection();
        services.AddSingleton<ITranscodeManager>(_ => new SpyTranscodeManager());

        PluginServiceRegistrator.TryDecorateTranscodeManager(services);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<SpyTranscodeManager>(provider.GetRequiredService<ITranscodeManager>());
        Assert.NotNull(PluginServiceRegistrator.DecorationFailure);
    }

    [Fact]
    public void DecorateTranscodeManager_IsANoOpWhenNothingRegisteredTheService()
    {
        var services = new ServiceCollection();

        PluginServiceRegistrator.TryDecorateTranscodeManager(services);

        Assert.Empty(services);
        Assert.NotNull(PluginServiceRegistrator.DecorationFailure);
    }

    // Each guard is an extra; one that fails must cost its own check, never the playback.
    [Theory]
    [InlineData("limit")]
    [InlineData("simultaneous")]
    [InlineData("gpu")]
    public async Task StartFfMpeg_ABrokenGuardLetsTheTranscodeThrough(string broken)
    {
        Func<PluginConfiguration?> unreadable = () => throw new InvalidOperationException("settings unreadable");
        using var store = new TestEventStore();
        var limitGuard = broken == "limit"
            ? new TranscodeLimitGuard(store.Store, new RecordingClientMessageService(), NullLogger<TranscodeLimitGuard>.Instance, unreadable)
            : DisabledLimitGuard();
        var concurrentGuard = broken == "simultaneous"
            ? new ConcurrentTranscodeGuard(new RecordingClientMessageService(), NullLogger<ConcurrentTranscodeGuard>.Instance, unreadable)
            : DisabledConcurrentGuard();
        var gpuGuard = new GpuResourceGuard(
            FakeGpuMemoryProvider.WithFreeMiB(8000),
            new RecordingClientMessageService(),
            NullLogger<GpuResourceGuard>.Instance,
            broken == "gpu" ? unreadable : () => new PluginConfiguration());
        var logger = new ListLogger<GuardedTranscodeManager>();
        var inner = new SpyTranscodeManager();
        using var decorator = new GuardedTranscodeManager(inner, gpuGuard, limitGuard, concurrentGuard, logger);
        using var cts = new CancellationTokenSource();

        await decorator.StartFfMpeg(CreateHardwareVideoState(), "/config/transcodes/abc.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);

        Assert.Equal(1, inner.StartFfMpegCallCount);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error
            && entry.Message.Contains("allowing the transcode to proceed", StringComparison.Ordinal));
    }

    // The process ID only feeds calibration. A launched job whose process cannot be read (one
    // never started, or already disposed) is still a launched job.
    [Fact]
    public async Task StartFfMpeg_AProcessThatCannotBeReadStillLaunches()
    {
        var (decorator, inner, _) = CreateDecorator(freeMiB: 8000);
        using var unstarted = new System.Diagnostics.Process();
        inner.JobProcess = unstarted;
        using var cts = new CancellationTokenSource();

        var job = await decorator.StartFfMpeg(CreateHardwareVideoState(), "/config/transcodes/abc.m3u8", CudaNvencArguments, AliceId, TranscodingJobType.Hls, cts);

        Assert.Same(unstarted, job.Process);
        Assert.Equal(1, inner.StartFfMpegCallCount);
    }

    // The decorator replaces Jellyfin's own registration, so every member other than launching
    // FFmpeg must reach Jellyfin's manager untouched: a dropped kill or ping would leave jobs
    // running or let them time out.
    [Fact]
    public async Task EverythingButLaunchingFfmpeg_IsPassedToJellyfinsManagerUnchanged()
    {
        var inner = ScriptedProxy.Create<ITranscodeManager>(out var script);
        var calls = new List<string>();
        var job = new TranscodingJob(NullLogger<TranscodingJob>.Instance);
        using var lockHandle = new MemoryStream();
        Func<string, bool> deleteFiles = _ => true;
        script.Handlers["GetTranscodingJob/1"] = args => Called(calls, "job " + args[0], job);
        script.Handlers["GetTranscodingJob/2"] = args => Called(calls, "job " + args[0] + " " + args[1], job);
        script.Handlers["PingTranscodingJob"] = args => Called(calls, "ping " + args[0] + " " + args[1], null);
        script.Handlers["KillTranscodingJobs"] = args => Called(calls, "kill " + args[0] + " " + (args[1] ?? "every session") + " " + ReferenceEquals(args[2], deleteFiles), Task.CompletedTask);
        script.Handlers["ReportTranscodingProgress"] = args => Called(calls, "progress " + args[4], null);
        script.Handlers["OnTranscodeBeginRequest"] = args => Called(calls, "begin " + args[0], job);
        script.Handlers["OnTranscodeEndRequest"] = args => Called(calls, "end " + ReferenceEquals(args[0], job), null);
        script.Handlers["LockAsync"] = args => Called(calls, "lock " + args[0], ValueTask.FromResult<IDisposable>(lockHandle));
        var guard = new GpuResourceGuard(
            FakeGpuMemoryProvider.WithFreeMiB(8000),
            new RecordingClientMessageService(),
            NullLogger<GpuResourceGuard>.Instance,
            () => new PluginConfiguration());
        using var decorator = new GuardedTranscodeManager(inner, guard, DisabledLimitGuard(), DisabledConcurrentGuard(), NullLogger<GuardedTranscodeManager>.Instance);

        Assert.Same(job, decorator.GetTranscodingJob("play-1"));
        Assert.Same(job, decorator.GetTranscodingJob("/transcodes/a.m3u8", TranscodingJobType.Hls));
        decorator.PingTranscodingJob("play-1", true);
        await decorator.KillTranscodingJobs("device-1", null, deleteFiles);
        decorator.ReportTranscodingProgress(job, null!, null, null, 42.5, null, null);
        Assert.Same(job, decorator.OnTranscodeBeginRequest("/transcodes/a.m3u8", TranscodingJobType.Hls));
        decorator.OnTranscodeEndRequest(job);
        Assert.Same(lockHandle, await decorator.LockAsync("/transcodes/a.m3u8", CancellationToken.None));

        Assert.Equal(
            new[]
            {
                "job play-1",
                "job /transcodes/a.m3u8 Hls",
                "ping play-1 True",
                "kill device-1 every session True",
                "progress 42.5",
                "begin /transcodes/a.m3u8",
                "end True",
                "lock /transcodes/a.m3u8"
            },
            calls);
    }

    private static object? Called(List<string> calls, string call, object? result)
    {
        calls.Add(call);
        return result;
    }

    [Fact]
    public void RegisterServices_RegistersTheGuardsAndHostedServices()
    {
        var services = BuildDecoratableCollection();

        new PluginServiceRegistrator().RegisterServices(services, null!);

        Assert.Null(PluginServiceRegistrator.DecorationFailure);
        foreach (var type in new[] { typeof(IClientMessageService), typeof(IGpuMemoryProvider), typeof(TranscodeEventStore), typeof(PrerollVideos), typeof(IOverflowGpuReader), typeof(IOverflowClientProbe), typeof(IWakeOnLan), typeof(OverflowServerStore), typeof(OverflowServers), typeof(EncoderRoute), typeof(GpuOverflow), typeof(OverflowReadyNotice) })
        {
            Assert.Contains(services, service => service.ServiceType == type && service.Lifetime == ServiceLifetime.Singleton);
        }

        var hosted = services.Where(service => service.ServiceType == typeof(IHostedService)).Select(service => service.ImplementationType).ToArray();
        Assert.Contains(typeof(PlaybackMonitor), hosted);
        Assert.Contains(typeof(PausedTranscodeReaper), hosted);
        Assert.Contains(typeof(BrowserScriptRegistrar), hosted);
    }

    // Jellyfin marks a plugin malfunctioned when its registrator throws, which would also cost
    // the nags. Any failure while decorating has to degrade to "no guard" instead.
    [Fact]
    public void DecorateTranscodeManager_AFailureIsRecordedRatherThanThrown()
    {
        var services = BuildDecoratableCollection();
        services.MakeReadOnly();

        PluginServiceRegistrator.TryDecorateTranscodeManager(services);

        Assert.StartsWith(nameof(InvalidOperationException), PluginServiceRegistrator.DecorationFailure, StringComparison.Ordinal);
    }

    /// <summary>
    /// Built as Jellyfin builds its own: with the server's encoder, whose path it reads per launch.
    /// </summary>
    private sealed class PathReadingTranscodeManager(IMediaEncoder encoder, List<string> launchedWith) : LaunchOnlyTranscodeManager
    {
        public override async Task<TranscodingJob> StartFfMpeg(
            StreamState state,
            string outputPath,
            string commandLineArguments,
            Guid userId,
            TranscodingJobType transcodingJobType,
            CancellationTokenSource cancellationTokenSource,
            string? workingDirectory = null)
        {
            await Task.Yield();
            launchedWith.Add(encoder.EncoderPath);
            return new TranscodingJob(NullLogger<TranscodingJob>.Instance);
        }
    }

    // The whole chain, put together by the registrator: a full GPU here, room on the first overflow
    // GPU for one transcode, and AV1 that no overflow GPU may take.
    [Fact]
    public async Task AFullGpuSendsTheTranscodeToAnOverflowGpu_AndRefusesWhatCannotGo()
    {
        var config = new PluginConfiguration
        {
            EnableGpuResourceGuard = true,
            EnableGpuOverflow = true,
            OverflowGpus = [new OverflowGpu { Name = "Overflow", ClientPath = "/foip/ffmpeg", StatsAddress = "gpu.example:5051", MaxTranscodes = 1 }]
        };
        using var store = new TestOverflowServerStore();
        var messages = new RecordingClientMessageService();
        messages.AddSession(TestSessions.Create("session-2", "device-2", AliceId));
        var encoder = ScriptedProxy.Create<IMediaEncoder>(out var script);
        script.Handlers["get_EncoderPath"] = _ => "/usr/lib/jellyfin-ffmpeg/ffmpeg";
        var memory = new SequencedGpuMemoryProvider(8000, 100, 100, 100);
        var launchedWith = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(launchedWith);
        services.AddSingleton(encoder);
        services.AddSingleton<ITranscodeManager, PathReadingTranscodeManager>();
        services.AddSingleton<EncoderRoute>();
        services.AddSingleton(provider => new GpuResourceGuard(
            memory,
            messages,
            NullLogger<GpuResourceGuard>.Instance,
            () => config,
            new GpuOverflow(
                new OverflowServers(new FakeOverflowGpuReader(new OverflowGpuReading(0, 11164, 0)), new FakeWakeOnLan(), store.Open(), NullLogger<OverflowServers>.Instance),
                new FakeOverflowClientProbe(),
                provider.GetRequiredService<EncoderRoute>(),
                NullLogger<GpuOverflow>.Instance)));
        services.AddSingleton(DisabledLimitGuard());
        services.AddSingleton(DisabledConcurrentGuard());
        services.AddSingleton<ILogger<GuardedTranscodeManager>>(NullLogger<GuardedTranscodeManager>.Instance);
        PluginServiceRegistrator.TryDecorateTranscodeManager(services);
        await using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredService<ITranscodeManager>();
        var arguments = CudaNvencArguments.Replace("-i ", "-i file:", StringComparison.Ordinal);
        using var cts = new CancellationTokenSource();
        Task<TranscodingJob> Start(string output, string command) => manager.StartFfMpeg(
            CreateHardwareVideoState("h264"), output, command, AliceId, TranscodingJobType.Hls, cts);

        await Start("/transcodes/a.m3u8", arguments);
        await Start("/transcodes/b.m3u8", arguments);
        Assert.Equal(["/usr/lib/jellyfin-ffmpeg/ffmpeg", "/foip/ffmpeg"], launchedWith);
        Assert.Empty(messages.SentMessages);

        await Assert.ThrowsAsync<SecurityException>(() => Start("/transcodes/c.m3u8", arguments));
        await Assert.ThrowsAsync<SecurityException>(() => Start("/transcodes/d.m3u8", arguments.Replace("h264_nvenc", "av1_nvenc", StringComparison.Ordinal)));
        Assert.Equal(2, launchedWith.Count);
        Assert.Equal("/usr/lib/jellyfin-ffmpeg/ffmpeg", provider.GetRequiredService<IMediaEncoder>().EncoderPath);
    }

    // Transcoding on this server must not depend on a feature most servers never switch on.
    [Fact]
    public void DecorateTranscodeManager_AnEncoderThatCannotBeRoutedCostsOnlyTheOverflow()
    {
        var logger = new ListLogger<EncoderRoute>();
        var services = BuildDecoratableCollection();
        services.AddSingleton<EncoderRoute>();
        services.AddSingleton<ILogger<EncoderRoute>>(logger);
        services.AddSingleton<IMediaEncoder>(_ => throw new InvalidOperationException("not on this server"));

        PluginServiceRegistrator.TryDecorateTranscodeManager(services);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<GuardedTranscodeManager>(provider.GetRequiredService<ITranscodeManager>());
        Assert.False(provider.GetRequiredService<EncoderRoute>().IsInstalled);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public void DecorateTranscodeManager_RunTwiceDoesNotDoubleWrap()
    {
        // Guards against a reload path registering the plugin's services more than once.
        var services = BuildDecoratableCollection();

        PluginServiceRegistrator.TryDecorateTranscodeManager(services);
        PluginServiceRegistrator.TryDecorateTranscodeManager(services);

        Assert.Single(services, service => service.ServiceType == typeof(ITranscodeManager));

        using var provider = services.BuildServiceProvider();
        var decorator = Assert.IsType<GuardedTranscodeManager>(provider.GetRequiredService<ITranscodeManager>());
        Assert.NotNull(decorator);
    }
}

/// <summary>
/// A transcode manager that only launches, for tests about what a launch sees.
/// </summary>
internal abstract class LaunchOnlyTranscodeManager : ITranscodeManager
{
    public abstract Task<TranscodingJob> StartFfMpeg(
        StreamState state,
        string outputPath,
        string commandLineArguments,
        Guid userId,
        TranscodingJobType transcodingJobType,
        CancellationTokenSource cancellationTokenSource,
        string? workingDirectory = null);

    public TranscodingJob? GetTranscodingJob(string playSessionId) => throw new NotSupportedException();

    public TranscodingJob? GetTranscodingJob(string path, TranscodingJobType type) => throw new NotSupportedException();

    public void PingTranscodingJob(string playSessionId, bool? isUserPaused) => throw new NotSupportedException();

    public Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles) => throw new NotSupportedException();

    public void ReportTranscodingProgress(TranscodingJob job, StreamState state, TimeSpan? transcodingPosition, float? framerate, double? percentComplete, long? bytesTranscoded, int? bitRate) => throw new NotSupportedException();

    public TranscodingJob? OnTranscodeBeginRequest(string path, TranscodingJobType type) => throw new NotSupportedException();

    public void OnTranscodeEndRequest(TranscodingJob job) => throw new NotSupportedException();

    public ValueTask<IDisposable> LockAsync(string outputPath, CancellationToken cancellationToken) => throw new NotSupportedException();
}
