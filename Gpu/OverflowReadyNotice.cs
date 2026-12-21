using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Messaging;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Tells a viewer who was asked to wait for a waking overflow server how that ended: the video can be
/// played now, or the server did not come up in time.
/// </summary>
/// <remarks>
/// Ready means what it will mean for the next attempt: a GPU with room, whose client answers.
/// </remarks>
public sealed class OverflowReadyNotice
{
    private const string DefaultReadyHeader = "Ready to play";
    private const string DefaultReadyMessage = "The additional resources are awake. You can play the video now.";
    private const string DefaultFailedHeader = "Not available";
    private const string DefaultFailedMessage = "The additional resources did not wake up in time. Please try again later or use Direct Play.";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    private readonly GpuOverflow _overflow;
    private readonly IClientMessageService _clientMessageService;
    private readonly ILogger<OverflowReadyNotice> _logger;
    private readonly Func<PluginConfiguration?> _configurationAccessor;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _clock;
    private readonly CancellationToken _stopping;

    // The last video each viewer was asked to wait for.
    private readonly Dictionary<(string? DeviceId, Guid UserId), GpuTranscodeRequest> _waiting = new();
    private readonly object _waitingLock = new();

    public OverflowReadyNotice(
        GpuOverflow overflow,
        IClientMessageService clientMessageService,
        IHostApplicationLifetime applicationLifetime,
        ILogger<OverflowReadyNotice> logger)
        : this(
            overflow,
            clientMessageService,
            logger,
            () => Plugin.Instance?.Configuration,
            Task.Delay,
            () => DateTimeOffset.UtcNow,
            applicationLifetime.ApplicationStopping)
    {
    }

    internal OverflowReadyNotice(
        GpuOverflow overflow,
        IClientMessageService clientMessageService,
        ILogger<OverflowReadyNotice> logger,
        Func<PluginConfiguration?> configurationAccessor,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<DateTimeOffset> clock,
        CancellationToken stopping = default)
    {
        _overflow = overflow;
        _clientMessageService = clientMessageService;
        _logger = logger;
        _configurationAccessor = configurationAccessor;
        _delay = delay;
        _clock = clock;
        _stopping = stopping;
    }

    /// <summary>
    /// Watches for the refused transcode to find room, and tells its viewer when it does or when it is
    /// not going to.
    /// </summary>
    /// <param name="request">The refused transcode.</param>
    /// <param name="budgetMiB">Its memory budget.</param>
    /// <returns>A task that ends with the watch. It never fails, so nobody has to wait for it.</returns>
    internal async Task FollowAsync(GpuTranscodeRequest request, int budgetMiB)
    {
        var until = _clock() + OverflowServers.WakingWindow;
        lock (_waitingLock)
        {
            _waiting[Viewer(request)] = request;
        }

        try
        {
            while (_clock() < until)
            {
                await _delay(CheckInterval, _stopping).ConfigureAwait(false);

                if (!IsWaiting(request) || _configurationAccessor() is not { } config)
                {
                    return;
                }

                if (await _overflow.IsReadyAsync(config, request, budgetMiB, _stopping).ConfigureAwait(false))
                {
                    // Taken off the list first: the viewer may have tried again during the check.
                    if (StopWaiting(request))
                    {
                        await NotifyAsync(
                            config,
                            request,
                            Fallback(config.OverflowReadyHeader, DefaultReadyHeader),
                            Fallback(config.OverflowReadyMessage, DefaultReadyMessage),
                            "overflow ready").ConfigureAwait(false);
                    }

                    return;
                }
            }

            if (StopWaiting(request) && _configurationAccessor() is { } current)
            {
                _logger.LogWarning(
                    "No overflow GPU became ready for {ItemName} within {Seconds} seconds",
                    request.ItemName ?? "Unknown",
                    OverflowServers.WakingWindow.TotalSeconds);
                await NotifyAsync(
                    current,
                    request,
                    Fallback(current.OverflowFailedHeader, DefaultFailedHeader),
                    Fallback(current.OverflowFailedMessage, DefaultFailedMessage),
                    "overflow failed").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Jellyfin is shutting down.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Could not tell the viewer of {ItemName} whether an overflow GPU is ready", request.ItemName ?? "Unknown");
        }
        finally
        {
            StopWaiting(request);
        }
    }

    /// <summary>
    /// Stops watching for a viewer whose transcode has started: they found out for themselves.
    /// </summary>
    /// <param name="request">The started transcode.</param>
    internal void Forget(GpuTranscodeRequest request)
    {
        lock (_waitingLock)
        {
            _waiting.Remove(Viewer(request));
        }
    }

    private static string Fallback(string? configured, string defaultText)
        => string.IsNullOrWhiteSpace(configured) ? defaultText : configured;

    private static (string? DeviceId, Guid UserId) Viewer(GpuTranscodeRequest request) => (request.DeviceId, request.UserId);

    private bool IsWaiting(GpuTranscodeRequest request)
    {
        lock (_waitingLock)
        {
            return _waiting.TryGetValue(Viewer(request), out var latest) && ReferenceEquals(latest, request);
        }
    }

    private bool StopWaiting(GpuTranscodeRequest request)
    {
        lock (_waitingLock)
        {
            return IsWaiting(request) && _waiting.Remove(Viewer(request));
        }
    }

    private async Task NotifyAsync(PluginConfiguration config, GpuTranscodeRequest request, string header, string text, string context)
    {
        // Looked up again: the client may have reconnected since the refusal. One that is playing
        // something else by now has moved on, and is not interrupted.
        var session = _clientMessageService.ResolveSession(request.DeviceId, request.UserId, request.ItemId);
        if (session == null || (session.NowPlayingItem != null && session.NowPlayingItem.Id != request.ItemId))
        {
            return;
        }

        await _clientMessageService.SendMessageAsync(
            session,
            new MessageCommand
            {
                Header = header,
                Text = text,
                TimeoutMs = config.MessageTimeoutMs
            },
            config.UseStickyGpuGuardMessages,
            context,
            "Follow-up to the waking message",
            config.EnableLogging,
            _logger,
            _stopping).ConfigureAwait(false);
    }
}
