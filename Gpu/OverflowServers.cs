using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Data;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Asks overflow servers for their GPUs, remembers how to wake them, and wakes one that is silent.
/// </summary>
public sealed class OverflowServers
{
    // One refused press of play is several attempts in under a second. A server that is switched
    // off costs each of them the full timeout unless the first failure is remembered.
    private static readonly TimeSpan UnreachableWindow = TimeSpan.FromSeconds(2);

    // A server takes longer than this to wake, so a packet that got lost is made up for in time.
    private static readonly TimeSpan WakeInterval = TimeSpan.FromSeconds(15);

    // Long enough to start from switched off. A server that is still silent then is not coming, and
    // nobody should be told to keep waiting for it until it has been left alone for a while.
    private static readonly TimeSpan WakingWindow = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan WakingRetryWindow = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan PrepareInterval = TimeSpan.FromSeconds(30);

    private readonly IOverflowGpuReader _reader;
    private readonly IWakeOnLan _wakeOnLan;
    private readonly OverflowServerStore _store;
    private readonly ILogger<OverflowServers> _logger;
    private readonly Func<DateTimeOffset> _clock;

    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _unreachableUntilUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _nextWakeUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _wakingSinceUtc = new(StringComparer.OrdinalIgnoreCase);
    private long _nextPrepareTicks;

    public OverflowServers(
        IOverflowGpuReader reader,
        IWakeOnLan wakeOnLan,
        OverflowServerStore store,
        ILogger<OverflowServers> logger)
        : this(reader, wakeOnLan, store, logger, () => DateTimeOffset.UtcNow)
    {
    }

    internal OverflowServers(
        IOverflowGpuReader reader,
        IWakeOnLan wakeOnLan,
        OverflowServerStore store,
        ILogger<OverflowServers> logger,
        Func<DateTimeOffset> clock)
    {
        _reader = reader;
        _wakeOnLan = wakeOnLan;
        _store = store;
        _logger = logger;
        _clock = clock;
    }

    /// <summary>
    /// Reads one server's GPUs. One that does not answer is sent a wake-up, for the next attempt.
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="address">The server's stats address.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Its GPUs; empty when it did not answer.</returns>
    internal async Task<IReadOnlyList<OverflowGpuReading>> ReadAsync(
        PluginConfiguration config,
        string address,
        CancellationToken cancellationToken)
    {
        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_unreachableUntilUtc.TryGetValue(address, out var until) && _clock() < until)
            {
                return Array.Empty<OverflowGpuReading>();
            }

            var reading = await _reader.ReadAsync(address, config.GpuCheckTimeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            if (reading.Gpus.Count > 0)
            {
                _wakingSinceUtc.TryRemove(address, out _);
                _store.Remember(address, reading.MacAddresses);
                return reading.Gpus;
            }

            if (config.WakeOverflowServers)
            {
                await WakeAsync(address, config, cancellationToken).ConfigureAwait(false);
            }

            _unreachableUntilUtc[address] = _clock() + UnreachableWindow;
            return reading.Gpus;
        }
        finally
        {
            _readGate.Release();
        }
    }

    /// <summary>
    /// Returns true while a server that was sent a wake-up can still be expected to come up.
    /// </summary>
    /// <param name="address">The server's stats address.</param>
    /// <returns>True when trying again shortly is worth it.</returns>
    internal bool IsWaking(string address)
        => _wakingSinceUtc.TryGetValue(address, out var since) && _clock() - since < WakingWindow;

    /// <summary>
    /// Wakes every sleeping server while there is still room here, because waking takes longer than
    /// a player waits. Never throws, so the transcode that noticed does not have to wait for it.
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <returns>A task that ends when every server has been asked.</returns>
    internal async Task PrepareAsync(PluginConfiguration config)
    {
        var now = _clock();
        var next = Interlocked.Read(ref _nextPrepareTicks);
        if (!config.WakeOverflowServers
            || now.UtcTicks < next
            || Interlocked.CompareExchange(ref _nextPrepareTicks, (now + PrepareInterval).UtcTicks, next) != next)
        {
            return;
        }

        try
        {
            foreach (var address in (config.OverflowGpus ?? Array.Empty<OverflowGpu>())
                .Select(gpu => gpu?.StatsAddress?.Trim())
                .Where(address => !string.IsNullOrEmpty(address))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                await ReadAsync(config, address!, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Checking the overflow servers failed");
        }
    }

    private async Task WakeAsync(string address, PluginConfiguration config, CancellationToken cancellationToken)
    {
        if ((_nextWakeUtc.TryGetValue(address, out var next) && _clock() < next)
            || !TcpOverflowGpuReader.TryParseAddress(address, out var host, out _))
        {
            return;
        }

        _nextWakeUtc[address] = _clock() + WakeInterval;
        var reported = _store.Recall(address);
        var targets = (config.OverflowGpus ?? Array.Empty<OverflowGpu>())
            .Where(gpu => string.Equals(gpu?.StatsAddress?.Trim(), address, StringComparison.OrdinalIgnoreCase))
            .GroupBy(
                gpu => string.IsNullOrWhiteSpace(gpu.WakeAddress) ? host : gpu.WakeAddress.Trim(),
                gpu => string.IsNullOrWhiteSpace(gpu.MacAddress) ? reported : [gpu.MacAddress.Trim()],
                StringComparer.OrdinalIgnoreCase)
            .Select(target => (Address: target.Key, MacAddresses: target.SelectMany(macs => macs).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()))
            .Where(target => target.MacAddresses.Length > 0)
            .ToArray();
        if (targets.Length == 0)
        {
            _logger.LogInformation("Overflow server {Address} cannot be woken: no MAC address is set for its GPUs, and it has never reported one", address);
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Math.Max(1, config.GpuCheckTimeoutMilliseconds));
        var sentTo = string.Join(", ", targets.Select(target => target.Address));
        try
        {
            var sent = 0;
            foreach (var target in targets)
            {
                sent += await _wakeOnLan.SendAsync(target.Address, target.MacAddresses, timeout.Token).ConfigureAwait(false);
            }

            if (sent > 0)
            {
                // Counted from the first packet, or a dead server would be "waking" for as long as
                // someone keeps trying.
                var now = _clock();
                _wakingSinceUtc.AddOrUpdate(address, now, (_, since) => now - since < WakingRetryWindow ? since : now);
                _logger.LogInformation("Overflow server {Address} does not answer; sent a Wake-on-LAN packet to {Target}", address, sentTo);
                return;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Looking up its name took too long. Said below.
        }

        _logger.LogWarning("Overflow server {Address} does not answer, and no Wake-on-LAN packet could be sent to {Target}", address, sentTo);
    }
}
