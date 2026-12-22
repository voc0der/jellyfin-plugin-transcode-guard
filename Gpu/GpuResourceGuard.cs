using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TranscodeGuard.Browser;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Messaging;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Admission control for GPU-backed video transcodes.
/// </summary>
/// <remarks>
/// This is admission control, not a GPU scheduler. A fresh reading is taken immediately before
/// Jellyfin launches FFmpeg and compared with a measured budget for that job. Short-lived in-flight
/// reservations cover the gap before a new process's allocation appears in nvidia-smi. Admission
/// cannot guarantee every driver allocation succeeds; it rejects the predictable failures while
/// allowing smaller jobs to use the VRAM that is genuinely left.
/// </remarks>
public sealed class GpuResourceGuard
{
    // One press of play can produce several refusals. On a playback error jellyfin-web's
    // playbackmanager falls back to progressively stricter transcode options, and each fallback
    // is a fresh /Items/{id}/PlaybackInfo call, so Jellyfin mints a new PlaySessionId every time.
    // Those retries are indistinguishable from a new request except by timing.
    //
    // Timing separates them well, because the fallback delay is setTimeout(..., 100) and the
    // chain is bounded - enablePlaybackRetryWithTranscoding stops once video and audio stream
    // copy are both disallowed. A whole burst is therefore around three hops of ~100ms plus two
    // round trips: comfortably under a second. A person dismissing the error dialog and pressing
    // play again takes far longer.
    //
    // So this is a debounce on the gap between refusals, not a window from the first one: a burst
    // collapses to one popup however long it runs, and any lull announces the next refusal. Three
    // seconds leaves several times the headroom a real burst needs while still announcing a
    // deliberate re-open.
    private static readonly TimeSpan DefaultNotificationQuietPeriod = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DefaultInFlightReservationLifetime = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ProcessObservationInterval = TimeSpan.FromMilliseconds(250);
    private const int ProcessObservationSampleCount = 3;

    private const string DefaultDeniedHeader = "Transcoding unavailable";
    private const string DefaultDeniedMessage = "GPU resources are currently busy. Please try again later or use Direct Play.";
    private const string DefaultWakingHeader = "Almost ready";
    private const string DefaultWakingMessage = "Additional resources are waking up for this video. Please try it again in a minute.";

    private readonly IGpuMemoryProvider _gpuMemoryProvider;
    private readonly IClientMessageService _clientMessageService;
    private readonly ILogger<GpuResourceGuard> _logger;
    private readonly Func<PluginConfiguration?> _configurationAccessor;
    private readonly GpuOverflow? _overflow;
    private readonly OverflowReadyNotice? _readyNotice;

    private readonly Dictionary<string, DateTimeOffset> _lastRefusalUtc = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InFlightReservation> _inFlightReservations = new(StringComparer.Ordinal);
    private readonly TimeSpan _notificationQuietPeriod;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _suppressionLock = new();
    private readonly object _reservationLock = new();
    private readonly SemaphoreSlim _admissionGate = new(1, 1);
    private long _nextReservationId;

    public GpuResourceGuard(
        IGpuMemoryProvider gpuMemoryProvider,
        IClientMessageService clientMessageService,
        ILogger<GpuResourceGuard> logger,
        GpuOverflow? overflow = null,
        OverflowReadyNotice? readyNotice = null)
        : this(gpuMemoryProvider, clientMessageService, logger, () => Plugin.Instance?.Configuration, overflow, readyNotice)
    {
    }

    internal GpuResourceGuard(
        IGpuMemoryProvider gpuMemoryProvider,
        IClientMessageService clientMessageService,
        ILogger<GpuResourceGuard> logger,
        Func<PluginConfiguration?> configurationAccessor,
        GpuOverflow? overflow = null,
        OverflowReadyNotice? readyNotice = null)
        : this(
            gpuMemoryProvider,
            clientMessageService,
            logger,
            configurationAccessor,
            DefaultNotificationQuietPeriod,
            () => DateTimeOffset.UtcNow,
            overflow,
            readyNotice)
    {
    }

    internal GpuResourceGuard(
        IGpuMemoryProvider gpuMemoryProvider,
        IClientMessageService clientMessageService,
        ILogger<GpuResourceGuard> logger,
        Func<PluginConfiguration?> configurationAccessor,
        TimeSpan notificationQuietPeriod,
        Func<DateTimeOffset> clock,
        GpuOverflow? overflow = null,
        OverflowReadyNotice? readyNotice = null)
    {
        _gpuMemoryProvider = gpuMemoryProvider;
        _clientMessageService = clientMessageService;
        _logger = logger;
        _configurationAccessor = configurationAccessor;
        _notificationQuietPeriod = notificationQuietPeriod;
        _clock = clock;
        _overflow = overflow;
        _readyNotice = readyNotice;
    }

    /// <summary>
    /// Decides whether Jellyfin may launch this transcode, notifying the requesting client on refusal.
    /// </summary>
    /// <param name="request">The transcode Jellyfin is about to launch.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the transcode may proceed.</returns>
    public async Task<bool> IsAdmittedAsync(GpuTranscodeRequest request, CancellationToken cancellationToken)
    {
        var attempt = await AssessAsync(request, reserveInFlight: false, cancellationToken).ConfigureAwait(false);
        return attempt.IsAdmitted;
    }

    /// <summary>
    /// Decides whether Jellyfin may launch and reserves the job's budget until FFmpeg allocates it.
    /// </summary>
    internal async Task<GpuAdmissionAttempt> TryReserveAsync(
        GpuTranscodeRequest request,
        CancellationToken cancellationToken)
    {
        var attempt = await AssessAsync(request, reserveInFlight: true, cancellationToken).ConfigureAwait(false);
        if (attempt.IsAdmitted)
        {
            _readyNotice?.Forget(request);
        }

        return attempt;
    }

    /// <summary>
    /// Reorders the codecs a player accepts when this GPU has no room for another heavy transcode, so
    /// that Jellyfin picks one an overflow GPU may take.
    /// </summary>
    /// <remarks>
    /// Jellyfin encodes to the first codec on the player's list and names it in the playlist. Once
    /// FFmpeg starts it is too late for another one, so this is asked before there is a playlist.
    /// </remarks>
    /// <param name="videoCodecs">The accepted codecs, separated by commas, in the player's order.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The new order, or null to leave it as it is.</returns>
    internal async Task<string?> PreferOverflowCodecsAsync(string videoCodecs, CancellationToken cancellationToken)
    {
        var config = _configurationAccessor();
        if (_overflow == null || config is not { EnableGpuResourceGuard: true })
        {
            return null;
        }

        var codecs = videoCodecs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (_overflow.PreferCodecs(config, codecs) is not { } preferred)
        {
            return null;
        }

        // There is no command to estimate yet, so this assumes a heavy job. Wrong is harmless: a
        // lighter one still runs here when it fits, only in the other codec.
        GpuMemoryQueryResult memory;
        int inFlightBudgetMiB;
        await _admissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            memory = await ReadMemoryAsync(config, config.GpuIndex, cancellationToken).ConfigureAwait(false);
            inFlightBudgetMiB = GetInFlightBudgetMiB(config.GpuIndex, string.Empty, out _);
        }
        finally
        {
            _admissionGate.Release();
        }

        if (GpuAdmissionPolicy.Evaluate(config, true, memory, GpuVramEstimator.UnknownSourceFloorMiB, inFlightBudgetMiB) != GpuAdmissionOutcome.Denied)
        {
            return null;
        }

        if (preferred.Length == 0)
        {
            _logger.LogInformation("GPU {GpuIndex} is nearly full, and no overflow GPU may take the codecs this player accepts: {Codecs}", config.GpuIndex, OverflowEligibility.Describe(codecs));
            return null;
        }

        _logger.LogInformation(
            "GPU {GpuIndex} is nearly full: preferring {Preferred} over {Original}, so that a transcode can go to an overflow GPU",
            config.GpuIndex,
            OverflowEligibility.Describe(preferred[0]),
            OverflowEligibility.Describe(codecs[0]));
        return string.Join(',', preferred);
    }

    private async Task<GpuMemoryQueryResult> ReadMemoryAsync(PluginConfiguration config, int gpuIndex, CancellationToken cancellationToken)
    {
        var memory = await _gpuMemoryProvider.GetFreeMemoryAsync(gpuIndex, config.GpuCheckTimeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        return memory.LimitedTo(config.GpuMemoryLimitMiB);
    }

    private async Task<GpuAdmissionAttempt> AssessAsync(
        GpuTranscodeRequest request,
        bool reserveInFlight,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var config = _configurationAccessor();
        if (config == null)
        {
            // The plugin is not fully loaded; never stand between Jellyfin and playback.
            return GpuAdmissionAttempt.AllowedWithoutReservation;
        }

        var requiresGpu = GpuAdmissionPolicy.RequiresGpuVideoTranscode(
            request.IsVideoRequest,
            request.OutputVideoCodec,
            request.CommandLineArguments);

        var features = requiresGpu
            ? NvidiaTranscodeDetector.Analyze(request.CommandLineArguments)
            : default;
        var gpuIndex = features.GpuIndex ?? config.GpuIndex;
        int? reservationGpuIndex = features.HasConflictingGpuIndices ? null : gpuIndex;
        var estimate = requiresGpu ? GpuVramEstimator.Estimate(request) : GpuVramEstimate.Zero;
        var reservationKey = BuildReservationKey(reservationGpuIndex, request);
        var inFlightBudgetMiB = 0;
        var decisionJobBudgetMiB = estimate.BudgetMiB;
        var currentJobAlreadyTracked = false;
        GpuMemoryQueryResult? memory = null;
        GpuAdmissionOutcome outcome;
        GpuAdmissionReservation? reservation = null;

        // Only a real launch may take an overflow GPU's place, and only a job this guard judges.
        var overflow = reserveInFlight && GpuAdmissionPolicy.RequiresGpuQuery(config, requiresGpu) ? _overflow : null;
        if (overflow != null
            && await overflow.TryReturnAsync(config, request, estimate.BudgetMiB, cancellationToken).ConfigureAwait(false) is { } returned)
        {
            return new GpuAdmissionAttempt(true, null, returned);
        }

        if (!GpuAdmissionPolicy.RequiresGpuQuery(config, requiresGpu))
        {
            outcome = GpuAdmissionPolicy.Evaluate(
                config,
                requiresGpu,
                memory,
                estimate.BudgetMiB);
        }
        else
        {
            // Query, decide, and record the temporary budget as one serial operation. Otherwise
            // simultaneous starts can all spend the same pre-allocation free-memory reading.
            await _admissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (features.HasConflictingGpuIndices)
                {
                    // A contradictory FFmpeg command does not identify which GPU will allocate.
                    // Treat that telemetry as unavailable instead of querying the wrong device.
                    memory = GpuMemoryQueryResult.Failed("FFmpeg selected conflicting GPU indices");
                }
                else
                {
                    try
                    {
                        memory = await ReadMemoryAsync(config, gpuIndex, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException && ex is not OperationCanceledException)
                    {
                        // Providers are expected to return a failed result, but a provider bug must
                        // still preserve fail-open behaviour. Keep a reservation for the launch below
                        // so the next successful query cannot spend the same pre-allocation memory.
                        memory = GpuMemoryQueryResult.Failed(
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "GPU memory provider threw {0}",
                                ex.GetType().Name));
                    }
                }

                inFlightBudgetMiB = GetInFlightBudgetMiB(
                    gpuIndex,
                    reservationKey,
                    out currentJobAlreadyTracked);
                if (currentJobAlreadyTracked)
                {
                    // Repeated StartFfMpeg calls for one server output path reuse one process.
                    // Neither this job nor unrelated pending jobs need to be charged again merely
                    // to let Jellyfin retrieve another segment from that existing job.
                    decisionJobBudgetMiB = 0;
                    inFlightBudgetMiB = 0;
                }

                outcome = GpuAdmissionPolicy.Evaluate(
                    config,
                    requiresGpu,
                    memory,
                    decisionJobBudgetMiB,
                    inFlightBudgetMiB);

                if (reserveInFlight
                    && outcome is GpuAdmissionOutcome.AllowedSufficientMemory
                        or GpuAdmissionOutcome.AllowedQueryFailed)
                {
                    reservation = AddReservation(reservationGpuIndex, reservationKey, estimate.BudgetMiB);
                }
            }
            finally
            {
                _admissionGate.Release();
            }
        }

        if (outcome == GpuAdmissionOutcome.AllowedQueryFailed)
        {
            BestEffort(() => LogQueryFailure(gpuIndex, memory));
        }

        if (outcome != GpuAdmissionOutcome.Denied)
        {
            if (outcome == GpuAdmissionOutcome.AllowedSufficientMemory)
            {
                BestEffort(() => _logger.LogDebug(
                    "GPU resource guard allowed transcode of {ItemName}: free VRAM {FreeMiB} MiB{Limit} fits decision budget {DecisionBudgetMiB} MiB plus in-flight budget {InFlightBudgetMiB} MiB on GPU {GpuIndex}; profile budget {ProfileBudgetMiB} MiB, existing output job {ExistingOutputJob}",
                    request.ItemName ?? "Unknown",
                    memory!.Value.FreeMiB,
                    DescribeLimit(config),
                    decisionJobBudgetMiB,
                    inFlightBudgetMiB,
                    gpuIndex,
                    estimate.BudgetMiB,
                    currentJobAlreadyTracked));
            }
            else
            {
                BestEffort(() => _logger.LogDebug(
                    "GPU resource guard allowed transcode of {ItemName}: {Outcome}",
                    request.ItemName ?? "Unknown",
                    outcome));
            }

            // Nothing is woken for a transcode that fits: a server woken in case is a server left on.
            overflow?.Forget(request.OutputPath);

            return new GpuAdmissionAttempt(true, reservation);
        }

        if (overflow != null
            && await overflow.TryPlaceAsync(config, request, estimate.BudgetMiB, cancellationToken).ConfigureAwait(false) is { } placement)
        {
            return new GpuAdmissionAttempt(true, null, placement);
        }

        // The decision is made. Everything past this point is notification and logging, and none
        // of it may reverse the refusal: an exception escaping here would reach the decorator's
        // fail-open catch and admit the very transcode we just judged unsafe. ClientMessageService
        // does not catch every failure Jellyfin's WebSocket send path can raise.
        try
        {
            await DenyAsync(
                request,
                config,
                memory!.Value,
                estimate,
                inFlightBudgetMiB,
                gpuIndex,
                overflow?.IsWaking(config, request) == true,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            BestEffort(() => _logger.LogError(
                ex,
                "Failed to notify the client about the refused GPU transcode of {ItemName}; the refusal still stands",
                request.ItemName ?? "Unknown"));
        }

        return GpuAdmissionAttempt.Denied;
    }

    /// <summary>
    /// Builds the server-side refusal text. This travels in the exception, not to the client:
    /// Jellyfin only returns exception messages to callers in a Development environment.
    /// </summary>
    /// <returns>The server-side refusal reason.</returns>
    public string BuildRefusalReason(GpuTranscodeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var config = _configurationAccessor();
        if (config == null)
        {
            return "Transcode Guard refused this hardware transcode: insufficient free GPU memory.";
        }

        var estimate = GpuVramEstimator.Estimate(request);
        var selectedGpuIndex = NvidiaTranscodeDetector.Analyze(request.CommandLineArguments).GpuIndex;

        return string.Format(
            CultureInfo.InvariantCulture,
            "Transcode Guard refused this hardware transcode: its conservative {1} MiB VRAM budget does not fit in the memory available on GPU {0}.",
            selectedGpuIndex ?? config.GpuIndex,
            estimate.BudgetMiB);
    }

    private async Task DenyAsync(
        GpuTranscodeRequest request,
        PluginConfiguration config,
        GpuMemoryQueryResult memory,
        GpuVramEstimate estimate,
        int inFlightBudgetMiB,
        int gpuIndex,
        bool overflowIsWaking,
        CancellationToken cancellationToken)
    {
        var session = _clientMessageService.ResolveSession(request.DeviceId, request.UserId, request.ItemId);
        var notify = ShouldNotify(BuildSuppressionKey(request));

        if (!notify)
        {
            // Still refused - only the popup and the warning are de-duplicated.
            BestEffort(() => _logger.LogDebug(
                "GPU transcode blocked again for item {ItemName} within the notification suppression window",
                request.ItemName ?? "Unknown"));
            return;
        }

        BestEffort(() => _logger.LogWarning(
            "GPU transcode blocked for session {SessionId}, user {UserName}, device {DeviceName}, item {ItemName}: free VRAM {FreeMiB} MiB{Limit} cannot fit conservative job budget {JobBudgetMiB} MiB plus in-flight budget {InFlightBudgetMiB} MiB on GPU {GpuIndex}; shape {SourceWidth}x{SourceHeight} {SourceBitDepth}-bit {SourceCodec} to {OutputWidth}x{OutputHeight} {OutputBitDepth}-bit {OutputCodec}, CUDA tonemap {UsesTonemap}, metadata fallback {UsedFallbackMetadata}",
            session?.Id ?? "Unknown",
            session?.UserName ?? "Unknown",
            session?.DeviceName ?? "Unknown",
            request.ItemName ?? "Unknown",
            memory.FreeMiB,
            DescribeLimit(config),
            estimate.BudgetMiB,
            inFlightBudgetMiB,
            gpuIndex,
            estimate.SourceWidth,
            estimate.SourceHeight,
            estimate.SourceBitDepth,
            request.SourceCodec ?? "unknown",
            estimate.OutputWidth,
            estimate.OutputHeight,
            estimate.OutputBitDepth,
            request.OutputVideoCodec ?? "unknown",
            estimate.UsesTonemap,
            estimate.UsedFallbackMetadata));

        if (session == null)
        {
            BestEffort(() => _logger.LogDebug(
                "No session could be correlated to the refused transcode of {ItemName}; the refusal still stands",
                request.ItemName ?? "Unknown"));
            return;
        }

        // An admin who blanks these fields should still get a usable popup.
        var header = overflowIsWaking
            ? Fallback(config.OverflowWakingHeader, DefaultWakingHeader)
            : Fallback(config.GpuGuardDeniedHeader, DefaultDeniedHeader);
        var text = overflowIsWaking
            ? Fallback(config.OverflowWakingMessage, DefaultWakingMessage)
            : Fallback(config.GpuGuardDeniedMessage, DefaultDeniedMessage);

        // Delivery is best effort. A client that cannot show a popup is still refused.
        var delivered = await _clientMessageService.SendMessageAsync(
            session,
            new MessageCommand
            {
                Header = header,
                Text = text,
                TimeoutMs = config.MessageTimeoutMs
            },
            BuildBrowserNagArguments(session, config, request, header, text),
            config.UseStickyGpuGuardMessages,
            "gpu guard denial",
            "Hardware transcode refused",
            config.EnableLogging,
            _logger,
            cancellationToken).ConfigureAwait(false);

        // Only a viewer who was asked to wait is told that the wait is over.
        if (delivered && overflowIsWaking && _readyNotice != null)
        {
            _ = _readyNotice.FollowAsync(request, estimate.BudgetMiB);
        }
    }

    /// <summary>
    /// For Jellyfin Web, adds the install warning to the refusal's own DisplayMessage. A refused
    /// browser is by definition transcoding, and Jellyfin Web's playback error covers the toast,
    /// so the dialog is where the viewer actually learns why playback failed.
    /// </summary>
    private Dictionary<string, string>? BuildBrowserNagArguments(
        SessionInfo session,
        PluginConfiguration config,
        GpuTranscodeRequest request,
        string header,
        string text)
    {
        if (!BrowserNagRules.ShouldUseBrowserNag(session, config))
        {
            return null;
        }

        var nagId = Guid.NewGuid();
        if (config.EnableLogging)
        {
            BestEffort(() => _logger.LogInformation(
                "Session {SessionId} is Jellyfin Web ({DeviceName}); attaching browser install warning {NagId} to the GPU refusal for user {UserName}",
                session.Id,
                session.DeviceName ?? "Unknown",
                nagId.ToString("N"),
                session.UserName ?? "Unknown"));
        }

        return BrowserNagRules.BuildRefusalArguments(config, request.TranscodeReasons, nagId, header, text);
    }

    private void LogQueryFailure(int gpuIndex, GpuMemoryQueryResult? memory)
    {
        if (!ShouldNotify("query-failure|" + gpuIndex.ToString(CultureInfo.InvariantCulture)))
        {
            return;
        }

        _logger.LogWarning(
            "Unable to query free VRAM for GPU {GpuIndex}; allowing playback because GPU resource guard is fail-open ({Reason})",
            gpuIndex,
            memory?.FailureReason ?? "no result");
    }

    // Without it, the free memory in the log would not match what nvidia-smi shows.
    private static string DescribeLimit(PluginConfiguration config)
        => config.GpuMemoryLimitMiB > 0
            ? string.Format(CultureInfo.InvariantCulture, " within the {0} MiB limit", config.GpuMemoryLimitMiB)
            : string.Empty;

    private static string Fallback(string? configured, string defaultText)
        => string.IsNullOrWhiteSpace(configured) ? defaultText : configured;

    /// <summary>
    /// Identifies "this client, this item" across renegotiation. Deliberately excludes
    /// PlaySessionId: Jellyfin issues a new one per PlaybackInfo call, so including it would make
    /// every renegotiated retry look like a first refusal.
    /// </summary>
    /// <param name="request">The refused transcode.</param>
    /// <returns>The suppression key.</returns>
    private static string BuildSuppressionKey(GpuTranscodeRequest request)
    {
        return string.Join(
            '|',
            request.DeviceId ?? string.Empty,
            request.ItemId.ToString("N", CultureInfo.InvariantCulture));
    }

    private static string BuildReservationKey(int? gpuIndex, GpuTranscodeRequest request)
    {
        // Jellyfin's output path identifies the FFmpeg job. PlaySessionId is client supplied and
        // can be reused across distinct jobs, so using it here could merge two real allocations
        // and admit more memory than is available.
        if (!string.IsNullOrWhiteSpace(request.OutputPath))
        {
            return string.Join(
                '|',
                gpuIndex?.ToString(CultureInfo.InvariantCulture) ?? "any",
                "path",
                request.OutputPath);
        }

        // The decorator always supplies an output path. If another caller does not, never merge
        // identities on weaker client metadata: temporary over-reservation is safer than treating
        // two different FFmpeg processes as one.
        return string.Join(
            '|',
            gpuIndex?.ToString(CultureInfo.InvariantCulture) ?? "any",
            "unknown",
            Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
    }

    private static void BestEffort(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Logging and notification bookkeeping are diagnostic only. In particular, a logger
            // implementation must not reverse a denial or strand an admitted reservation.
        }
    }

    private int GetInFlightBudgetMiB(
        int gpuIndex,
        string currentReservationKey,
        out bool currentJobAlreadyTracked)
    {
        lock (_reservationLock)
        {
            PruneExpiredReservations(_clock());
            currentJobAlreadyTracked = _inFlightReservations.ContainsKey(currentReservationKey);

            var total = _inFlightReservations
                .Where(entry => !entry.Value.AllocationVisible
                    && (!entry.Value.GpuIndex.HasValue || entry.Value.GpuIndex.Value == gpuIndex)
                    && !string.Equals(entry.Key, currentReservationKey, StringComparison.Ordinal))
                .Sum(entry => (long)entry.Value.BudgetMiB);

            return (int)Math.Min(int.MaxValue, total);
        }
    }

    private GpuAdmissionReservation AddReservation(int? gpuIndex, string key, int budgetMiB)
    {
        long reservationId;
        lock (_reservationLock)
        {
            if (!_inFlightReservations.TryGetValue(key, out var reservation))
            {
                reservation = new InFlightReservation
                {
                    GpuIndex = gpuIndex,
                    Id = Interlocked.Increment(ref _nextReservationId)
                };
                _inFlightReservations.Add(key, reservation);
            }

            reservation.BudgetMiB = Math.Max(reservation.BudgetMiB, budgetMiB);
            reservation.ActiveHolders++;
            reservationId = reservation.Id;
        }

        return new GpuAdmissionReservation(this, key, reservationId);
    }

    internal void CompleteReservation(string key, long reservationId, bool launched)
    {
        lock (_reservationLock)
        {
            if (!_inFlightReservations.TryGetValue(key, out var reservation)
                || reservation.Id != reservationId)
            {
                return;
            }

            reservation.ActiveHolders = Math.Max(0, reservation.ActiveHolders - 1);
            if (launched)
            {
                reservation.WasLaunched = true;
                reservation.ExpiresUtc = _clock() + DefaultInFlightReservationLifetime;
            }

            if (reservation.ActiveHolders == 0 && !reservation.WasLaunched)
            {
                _inFlightReservations.Remove(key);
            }
        }
    }

    internal Task BeginProcessObservation(
        string key,
        long reservationId,
        int processId,
        GpuTranscodeRequest request)
    {
        if (_gpuMemoryProvider is not IGpuProcessMemoryProvider processMemoryProvider)
        {
            return Task.CompletedTask;
        }

        PluginConfiguration? config;
        try
        {
            config = _configurationAccessor();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Task.CompletedTask;
        }

        if (config == null)
        {
            return Task.CompletedTask;
        }

        lock (_reservationLock)
        {
            if (!_inFlightReservations.TryGetValue(key, out var reservation)
                || reservation.Id != reservationId
                || reservation.ObservationStarted)
            {
                return Task.CompletedTask;
            }

            reservation.ObservationStarted = true;
        }

        return ObserveProcessMemoryAsync(
            key,
            reservationId,
            processId,
            request,
            config.GpuCheckTimeoutMilliseconds,
            processMemoryProvider);
    }

    private async Task ObserveProcessMemoryAsync(
        string reservationKey,
        long reservationId,
        int processId,
        GpuTranscodeRequest request,
        int timeoutMilliseconds,
        IGpuProcessMemoryProvider processMemoryProvider)
    {
        try
        {
            var maxUsedMiB = -1;
            string? lastFailure = null;
            for (var sample = 0; sample < ProcessObservationSampleCount; sample++)
            {
                if (sample > 0)
                {
                    await Task.Delay(ProcessObservationInterval).ConfigureAwait(false);
                }

                var result = await processMemoryProvider.GetUsedMemoryAsync(
                    processId,
                    timeoutMilliseconds,
                    CancellationToken.None).ConfigureAwait(false);

                if (!result.Success)
                {
                    lastFailure = result.FailureReason;
                    continue;
                }

                maxUsedMiB = Math.Max(maxUsedMiB, result.UsedMiB);
                if (result.UsedMiB > 0)
                {
                    MarkAllocationVisible(reservationKey, reservationId);
                }
            }

            if (maxUsedMiB >= 0)
            {
                var estimate = GpuVramEstimator.Estimate(request);
                BestEffort(() => _logger.LogInformation(
                    "GPU VRAM calibration for FFmpeg PID {ProcessId}: observed {ActualMiB} MiB maximum across {SampleCount} samples versus {BudgetMiB} MiB budget; shape {SourceWidth}x{SourceHeight} {SourceBitDepth}-bit {SourcePixelFormat} {SourceCodec} at {SourceFramerate} fps to {OutputWidth}x{OutputHeight} {OutputBitDepth}-bit {OutputCodec}, CUDA tonemap {UsesTonemap}",
                    processId,
                    maxUsedMiB,
                    ProcessObservationSampleCount,
                    estimate.BudgetMiB,
                    estimate.SourceWidth,
                    estimate.SourceHeight,
                    estimate.SourceBitDepth,
                    request.SourcePixelFormat ?? "unknown",
                    request.SourceCodec ?? "unknown",
                    request.SourceFramerate,
                    estimate.OutputWidth,
                    estimate.OutputHeight,
                    estimate.OutputBitDepth,
                    request.OutputVideoCodec ?? "unknown",
                    estimate.UsesTonemap));
            }
            else
            {
                BestEffort(() => _logger.LogDebug(
                    "Could not attribute GPU memory to FFmpeg PID {ProcessId}; retaining the timed reservation ({Reason})",
                    processId,
                    lastFailure ?? "no process-memory result"));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Calibration is observational. It must never affect a process that already launched.
            BestEffort(() => _logger.LogDebug(ex, "GPU process-memory observation failed for PID {ProcessId}", processId));
        }
    }

    private void MarkAllocationVisible(string key, long reservationId)
    {
        lock (_reservationLock)
        {
            if (!_inFlightReservations.TryGetValue(key, out var reservation)
                || reservation.Id != reservationId)
            {
                return;
            }

            reservation.AllocationVisible = true;
        }
    }

    private void PruneExpiredReservations(DateTimeOffset now)
    {
        var expired = _inFlightReservations
            .Where(entry => entry.Value.ActiveHolders == 0
                && entry.Value.WasLaunched
                && entry.Value.ExpiresUtc <= now)
            .Select(entry => entry.Key)
            .ToList();

        foreach (var key in expired)
        {
            _inFlightReservations.Remove(key);
        }
    }

    private bool ShouldNotify(string key)
    {
        var now = _clock();

        lock (_suppressionLock)
        {
            var notify = !_lastRefusalUtc.TryGetValue(key, out var previousRefusal)
                || now - previousRefusal >= _notificationQuietPeriod;

            // Recorded on every refusal, not just the announced ones: this measures the gap since
            // the last attempt, so an ongoing burst keeps extending and a lull always resets.
            PruneExpired(now);
            _lastRefusalUtc[key] = now;

            return notify;
        }
    }

    private void PruneExpired(DateTimeOffset now)
    {
        if (_lastRefusalUtc.Count == 0)
        {
            return;
        }

        var expired = _lastRefusalUtc
            .Where(entry => now - entry.Value >= _notificationQuietPeriod)
            .Select(entry => entry.Key)
            .ToList();

        foreach (var key in expired)
        {
            _lastRefusalUtc.Remove(key);
        }
    }

    private sealed class InFlightReservation
    {
        internal long Id { get; init; }

        internal int? GpuIndex { get; init; }

        internal int BudgetMiB { get; set; }

        internal int ActiveHolders { get; set; }

        internal bool WasLaunched { get; set; }

        internal DateTimeOffset ExpiresUtc { get; set; }

        internal bool ObservationStarted { get; set; }

        internal bool AllocationVisible { get; set; }
    }
}
