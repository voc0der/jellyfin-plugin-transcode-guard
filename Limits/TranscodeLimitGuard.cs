using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TranscodeGuard.Browser;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Data;
using Jellyfin.Plugin.TranscodeGuard.Messaging;
using Jellyfin.Plugin.TranscodeGuard.Models;
using Jellyfin.Plugin.TranscodeGuard.Prerolls;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using static Jellyfin.Plugin.TranscodeGuard.Diagnostics.BestEffortLogging;

namespace Jellyfin.Plugin.TranscodeGuard.Limits;

/// <summary>
/// Turns the login nag's transcode count into an enforceable limit: once a user is at or over
/// <see cref="PluginConfiguration.TranscodeLimitThreshold"/>, their next transcode is refused
/// before FFmpeg is launched.
/// </summary>
/// <remarks>
/// <para>
/// The count, the window, and which transcodes count are all the login nag's, so an admin sets
/// one policy and picks two points on it: nag here, stop there. Anything the nag would ignore -
/// a bitrate-only transcode, an excluded user, a filtered client, Live TV when it is excluded -
/// is never refused either.
/// </para>
/// <para>
/// Every failure path allows the transcode. A limit that cannot be evaluated must not become an
/// outage.
/// </para>
/// </remarks>
public sealed class TranscodeLimitGuard
{
    // A refused client retries: jellyfin-web's playbackmanager falls back through progressively
    // stricter transcode options, and each hop is another StartFfMpeg, so answering from a few
    // seconds of memory keeps a retry storm off the event store's lock. A refusal records
    // nothing, so a refusing burst reads a count that genuinely cannot move. An admitted one can:
    // starts within the same window share a count that a preceding start is still on its way to
    // incrementing, so a user at the boundary can slip a small, bounded number of extra
    // transcodes through. That is the right trade for a limit whose input is a rolling weekly
    // count - it is not a licence check - and the same staleness is why an edited client filter
    // or time window takes effect within a window rather than instantly.
    private static readonly TimeSpan DefaultCountCacheLifetime = TimeSpan.FromSeconds(5);

    // Same burst, one popup. See GpuResourceGuard for the timing this is derived from.
    private static readonly TimeSpan DefaultNotificationQuietPeriod = TimeSpan.FromSeconds(3);

    private const string DefaultDeniedHeader = "Transcode limit reached";
    private const string DefaultDeniedMessage = "You have reached this server's transcoding limit. Switch to a client that can direct play to keep watching.";

    private readonly PrerollVideos? _videos;
    private readonly TranscodeEventStore _eventStore;
    private readonly IClientMessageService _clientMessageService;
    private readonly ILogger<TranscodeLimitGuard> _logger;
    private readonly Func<PluginConfiguration?> _configurationAccessor;
    private readonly TimeSpan _countCacheLifetime;
    private readonly TimeSpan _notificationQuietPeriod;
    private readonly Func<DateTimeOffset> _clock;

    private readonly Dictionary<string, CachedCount> _countCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastRefusalUtc = new(StringComparer.Ordinal);
    private readonly object _countCacheLock = new();
    private readonly object _suppressionLock = new();

    // Keep only the latest successful launch per live session. Weak keys release the record
    // when Jellyfin retires a session, without expiring a long-running or paused playback.
    private readonly ConditionalWeakTable<SessionInfo, StartedPlayback> _startedPlaybacks = new();

    public TranscodeLimitGuard(
        TranscodeEventStore eventStore,
        IClientMessageService clientMessageService,
        ILogger<TranscodeLimitGuard> logger,
        PrerollVideos videos)
        : this(eventStore, clientMessageService, logger, () => Plugin.Instance?.Configuration, videos)
    {
    }

    internal TranscodeLimitGuard(
        TranscodeEventStore eventStore,
        IClientMessageService clientMessageService,
        ILogger<TranscodeLimitGuard> logger,
        Func<PluginConfiguration?> configurationAccessor,
        PrerollVideos? videos = null)
        : this(
            eventStore,
            clientMessageService,
            logger,
            configurationAccessor,
            DefaultCountCacheLifetime,
            DefaultNotificationQuietPeriod,
            () => DateTimeOffset.UtcNow, videos)
    {
    }

    internal TranscodeLimitGuard(
        TranscodeEventStore eventStore,
        IClientMessageService clientMessageService,
        ILogger<TranscodeLimitGuard> logger,
        Func<PluginConfiguration?> configurationAccessor,
        TimeSpan countCacheLifetime,
        TimeSpan notificationQuietPeriod,
        Func<DateTimeOffset> clock,
        PrerollVideos? videos = null)
    {
        _videos = videos;
        _eventStore = eventStore;
        _clientMessageService = clientMessageService;
        _logger = logger;
        _configurationAccessor = configurationAccessor;
        _countCacheLifetime = countCacheLifetime;
        _notificationQuietPeriod = notificationQuietPeriod;
        _clock = clock;
    }

    /// <summary>
    /// Decides whether Jellyfin may launch this transcode, notifying the requesting client on refusal.
    /// </summary>
    /// <param name="request">The transcode Jellyfin is about to launch.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The decision, which carries the numbers behind a refusal.</returns>
    public async Task<TranscodeLimitDecision> AssessAsync(
        TranscodeLimitRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var config = _configurationAccessor();
        if (config == null)
        {
            // The plugin is not fully loaded; never stand between Jellyfin and playback.
            return TranscodeLimitDecision.Allowed;
        }

        if (!config.EnableTranscodeLimit)
        {
            return TranscodeLimitDecision.Allowed;
        }

        // A limit of zero or less would refuse every transcode the moment the feature is switched
        // on, which is never what an admin means by a limit. Treat it as unconfigured.
        if (config.TranscodeLimitThreshold < 1)
        {
            if (ShouldNotify("invalid-threshold"))
            {
                _logger.LogWarning(
                    "Transcode limit is enabled but its threshold is {Threshold}; no transcode will be refused until it is set to 1 or more",
                    config.TranscodeLimitThreshold);
            }

            return TranscodeLimitDecision.Allowed;
        }

        // An unauthenticated request cannot be attributed to anyone's history.
        if (request.UserId == Guid.Empty)
        {
            return TranscodeLimitDecision.Allowed;
        }

        // Only what the login nag counts is refused: audio-only streams and bitrate-driven
        // transcodes never counted toward the limit, so they must not be stopped by it.
        if (!request.IsVideoRequest
            || PrerollRules.IsLimitClip(request.MediaPath, config)
            || !TranscodeGuardRules.MatchesConfiguredNagReasons(request.TranscodeReasons, config))
        {
            return TranscodeLimitDecision.Allowed;
        }

        if (TranscodeGuardRules.IsUserExcluded(request.UserId, config.ExcludedUserIds))
        {
            return TranscodeLimitDecision.Allowed;
        }

        // Live TV excluded from the nag means excluded from the limit: a channel that never
        // counted toward the total must not be the stream that gets refused because of it.
        if (config.ExcludeLiveTv && request.IsLiveStream)
        {
            return TranscodeLimitDecision.Allowed;
        }

        var session = TryResolveSession(request);

        // A filtered client's history never counted toward the total, so it must not be the
        // stream refused because of one. Only a positively identified filtered client is spared:
        // a request whose session cannot be correlated is still refused, or the limit would be
        // trivially avoidable.
        if (session != null && !TranscodeGuardRules.IsClientAllowed(session.Client, config))
        {
            return TranscodeLimitDecision.Allowed;
        }

        // A seek in an admitted playback must survive the event that pushes its owner over the
        // limit. NowPlayingItem alone is not proof of admission: Jellyfin Web reports playback
        // start even after player.play fails, then retries the refused stream. Only a successful
        // server-side launch for this exact playback can earn the continuation exemption.
        if (IsStartedPlayback(request, session))
        {
            return TranscodeLimitDecision.Allowed;
        }

        var (days, timeWindowLabel) = TranscodeGuardRules.ResolveLoginNagWindow(config.LoginNagTimeWindow);
        var transcodeCount = await GetTranscodeCountAsync(request.UserId, days, config).ConfigureAwait(false);

        if (transcodeCount < config.TranscodeLimitThreshold)
        {
            return TranscodeLimitDecision.Allowed;
        }

        var decision = TranscodeLimitDecision.Denied(transcodeCount, config.TranscodeLimitThreshold, timeWindowLabel);

        // The decision is made. Everything past this point is notification and logging, and none
        // of it may reverse the refusal: an exception escaping here would reach the decorator's
        // fail-open catch and admit the very transcode we just refused. ClientMessageService does
        // not catch every failure Jellyfin's WebSocket send path can raise.
        try
        {
            await DenyAsync(request, session, config, decision, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            BestEffort(() => _logger.LogError(
                ex,
                "Failed to notify the client about the blocked transcode of {ItemName}; the refusal still stands",
                request.ItemName ?? "Unknown"));
        }

        return decision;
    }

    /// <summary>
    /// Records a successful FFmpeg launch so seeks in that playback can continue at the limit.
    /// Must only be called after both guards and the underlying transcode manager succeed.
    /// </summary>
    internal void RecordTranscodeStarted(TranscodeLimitRequest request)
    {
        if (!request.IsVideoRequest
            || request.UserId == Guid.Empty
            || request.ItemId == Guid.Empty
            || string.IsNullOrEmpty(request.DeviceId)
            || string.IsNullOrEmpty(request.PlaySessionId))
        {
            return;
        }

        var session = TryResolveSession(request);
        if (session == null || !string.Equals(session.DeviceId, request.DeviceId, StringComparison.Ordinal))
        {
            return;
        }

        _startedPlaybacks.AddOrUpdate(session, new StartedPlayback(
            request.UserId,
            request.ItemId,
            request.DeviceId,
            request.PlaySessionId));
    }

    /// <summary>
    /// Lists what each user has toward the limit, leaving out those it never applies to.
    /// </summary>
    /// <returns>The counts.</returns>
    internal async Task<TranscodeCounts> GetCountsAsync()
    {
        var config = _configurationAccessor() ?? new PluginConfiguration();
        var (days, timeWindowLabel) = TranscodeGuardRules.ResolveLoginNagWindow(config.LoginNagTimeWindow);
        var users = await _eventStore.CountBadTranscodesAsync(
            days,
            storedEvent => TranscodeGuardRules.IsStoredEventAllowed(storedEvent, config)
                && !(Guid.TryParse(storedEvent.UserId, out var userId) && TranscodeGuardRules.IsUserExcluded(userId, config.ExcludedUserIds))).ConfigureAwait(false);

        return new TranscodeCounts(timeWindowLabel, users);
    }

    /// <summary>
    /// Starts some users again from zero, for the limit and for the login nag, which share the count.
    /// </summary>
    /// <param name="userIds">The users to reset.</param>
    /// <returns>The counts that are left.</returns>
    internal async Task<TranscodeCounts> ResetCountsAsync(IReadOnlyCollection<Guid> userIds)
    {
        await _eventStore.RemoveBadTranscodesAsync(userIds.Select(userId => userId.ToString()).ToHashSet(StringComparer.Ordinal)).ConfigureAwait(false);

        // Or a user who tries again straight away would still be refused on the old count.
        lock (_countCacheLock)
        {
            _countCache.Clear();
        }

        _logger.LogInformation("Reset the transcode count of {UserCount} user(s)", userIds.Count);
        return await GetCountsAsync().ConfigureAwait(false);
    }

    private bool IsStartedPlayback(TranscodeLimitRequest request, SessionInfo? session)
    {
        return session?.NowPlayingItem?.Id == request.ItemId
            && _startedPlaybacks.TryGetValue(session, out var started)
            && started.UserId == request.UserId
            && started.ItemId == request.ItemId
            && string.Equals(started.DeviceId, request.DeviceId, StringComparison.Ordinal)
            && string.Equals(started.PlaySessionId, request.PlaySessionId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Resolves the session behind a streaming request, treating a failure as "unknown session"
    /// rather than letting it escape. Session lookup is an input to the decision, so it must not
    /// be able to throw the decision away.
    /// </summary>
    /// <param name="request">The transcode being judged.</param>
    /// <returns>The session, or null when it cannot be identified.</returns>
    private SessionInfo? TryResolveSession(TranscodeLimitRequest request)
    {
        try
        {
            return _clientMessageService.ResolveSession(request.DeviceId, request.UserId, request.ItemId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            BestEffort(() => _logger.LogDebug(
                ex,
                "Could not resolve the session behind the transcode of {ItemName}; judging it without one",
                request.ItemName ?? "Unknown"));
            return null;
        }
    }

    private async Task<int> GetTranscodeCountAsync(Guid userId, int days, PluginConfiguration config)
    {
        var cacheKey = string.Join(
            '|',
            userId.ToString("N", CultureInfo.InvariantCulture),
            days.ToString(CultureInfo.InvariantCulture));
        var now = _clock();

        lock (_countCacheLock)
        {
            if (_countCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > now)
            {
                return cached.Count;
            }
        }

        var status = await _eventStore.GetUserNagStatusAsync(
            userId.ToString(),
            days,
            storedEvent => TranscodeGuardRules.IsStoredEventAllowed(storedEvent, config)).ConfigureAwait(false);

        lock (_countCacheLock)
        {
            PruneExpiredCounts(now);
            _countCache[cacheKey] = new CachedCount(status.BadTranscodeCount, now + _countCacheLifetime);
        }

        return status.BadTranscodeCount;
    }

    private async Task DenyAsync(
        TranscodeLimitRequest request,
        SessionInfo? session,
        PluginConfiguration config,
        TranscodeLimitDecision decision,
        CancellationToken cancellationToken)
    {
        var notify = ShouldNotify(BuildSuppressionKey(request));

        if (!notify)
        {
            // Retries keep the refusal without restarting the clip or repeating the message.
            BestEffort(() => _logger.LogDebug(
                "Transcode blocked again for item {ItemName} within the notification suppression window",
                request.ItemName ?? "Unknown"));
            return;
        }

        BestEffort(() => _logger.LogWarning(
            "Transcode blocked for session {SessionId}, user {UserName}, item {ItemName}: {TranscodeCount} counted transcodes in the last {TimeWindow} is at or over the limit of {Threshold}; reasons {TranscodeReasons}",
            session?.Id ?? "Unknown",
            session?.UserName ?? request.UserId.ToString(),
            request.ItemName ?? "Unknown",
            decision.TranscodeCount,
            decision.TimeWindowLabel,
            decision.Threshold,
            request.TranscodeReasons));

        if (session == null)
        {
            BestEffort(() => _logger.LogDebug(
                "No session could be correlated to the blocked transcode of {ItemName}; the refusal still stands",
                request.ItemName ?? "Unknown"));
            return;
        }

        // A popup may use a user-only session match. Replacing a queue requires the device
        // that actually made the request, so another screen can never be interrupted.
        var clipPath = config.TranscodeLimitClipPath?.Trim();
        if (!string.IsNullOrEmpty(clipPath) && _videos != null && !string.IsNullOrEmpty(request.DeviceId)
            && string.Equals(session.DeviceId, request.DeviceId, StringComparison.Ordinal))
        {
            try
            {
                if (await _videos.TryPlayLimitClipAsync(clipPath, session, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Could not play transcode limit clip {Path} on {Device}; sending the blocked message", clipPath, request.DeviceId);
            }
        }

        // An admin who blanks these fields should still get a usable popup.
        var header = Fallback(config.TranscodeLimitHeader, DefaultDeniedHeader);
        var text = TranscodeGuardRules.FormatTranscodeLimitMessage(
            Fallback(config.TranscodeLimitMessage, DefaultDeniedMessage),
            decision.TranscodeCount,
            decision.TimeWindowLabel,
            decision.Threshold);

        // Delivery is best effort. A client that cannot show a popup is still refused.
        await _clientMessageService.SendMessageAsync(
            session,
            new MessageCommand
            {
                Header = header,
                Text = text,
                TimeoutMs = config.MessageTimeoutMs
            },
            BuildBrowserNagArguments(session, config, request, header, text),
            config.UseStickyTranscodeLimitMessages,
            "transcode limit block",
            $"{decision.TranscodeCount} counted transcodes against a limit of {decision.Threshold}",
            config.EnableLogging,
            _logger,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// For Jellyfin Web, adds the install warning to the block's own DisplayMessage. The block
    /// already tells the viewer to switch clients, and Jellyfin Web's playback error covers the
    /// toast, so the dialog is where the viewer actually sees it.
    /// </summary>
    private Dictionary<string, string>? BuildBrowserNagArguments(
        SessionInfo session,
        PluginConfiguration config,
        TranscodeLimitRequest request,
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
                "Session {SessionId} is Jellyfin Web ({DeviceName}); attaching browser install warning {NagId} to the transcode limit block for user {UserName}",
                session.Id,
                session.DeviceName ?? "Unknown",
                nagId.ToString("N"),
                session.UserName ?? "Unknown"));
        }

        return BrowserNagRules.BuildRefusalArguments(config, request.TranscodeReasons, nagId, header, text);
    }

    private static string Fallback(string? configured, string defaultText)
        => string.IsNullOrWhiteSpace(configured) ? defaultText : configured;

    /// <summary>
    /// Identifies "this client, this item" across renegotiation, matching the GPU guard so one
    /// press of play produces one popup however many times Jellyfin retries it.
    /// </summary>
    /// <param name="request">The refused transcode.</param>
    /// <returns>The suppression key.</returns>
    private static string BuildSuppressionKey(TranscodeLimitRequest request)
    {
        return string.Join(
            '|',
            request.DeviceId ?? string.Empty,
            request.ItemId.ToString("N", CultureInfo.InvariantCulture));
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
            PruneExpiredRefusals(now);
            _lastRefusalUtc[key] = now;

            return notify;
        }
    }

    private void PruneExpiredRefusals(DateTimeOffset now)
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

    private void PruneExpiredCounts(DateTimeOffset now)
    {
        if (_countCache.Count == 0)
        {
            return;
        }

        var expired = _countCache
            .Where(entry => entry.Value.ExpiresUtc <= now)
            .Select(entry => entry.Key)
            .ToList();

        foreach (var key in expired)
        {
            _countCache.Remove(key);
        }
    }

    private sealed record StartedPlayback(Guid UserId, Guid ItemId, string DeviceId, string PlaySessionId);

    private readonly struct CachedCount
    {
        internal CachedCount(int count, DateTimeOffset expiresUtc)
        {
            Count = count;
            ExpiresUtc = expiresUtc;
        }

        internal int Count { get; }

        internal DateTimeOffset ExpiresUtc { get; }
    }
}
