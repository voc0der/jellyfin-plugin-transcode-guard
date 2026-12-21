using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TranscodeGuard.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Finds room on another server's GPUs for a transcode this server's GPU cannot take.
/// </summary>
/// <remarks>
/// The local guard fails open, because not seeing this server's GPU must not become an outage. This
/// fails closed: a GPU that cannot be read, or might not run the job, is not used, and the transcode
/// is refused exactly as it would be without any overflow.
/// </remarks>
public sealed class GpuOverflow
{
    // As for the local guard: how long a launched job's memory may take to show in nvidia-smi.
    private static readonly TimeSpan AllocationWindow = TimeSpan.FromSeconds(3);

    // A GPU whose launch failed is likely to fail the next one too, and a failed launch is worse for
    // the viewer than a refusal or the next GPU along.
    private static readonly TimeSpan FailedLaunchRest = TimeSpan.FromSeconds(30);

    // The far FFmpeg is a large binary, and the first start after a while reads it from disk.
    private const int MinimumProbeTimeoutMilliseconds = 3000;

    // Long enough for any sitting. Only stops the list from growing for as long as Jellyfin runs.
    private static readonly TimeSpan StreamMemory = TimeSpan.FromHours(24);

    private readonly OverflowServers _servers;
    private readonly IOverflowClientProbe _probe;
    private readonly EncoderRoute _route;
    private readonly ILogger<GpuOverflow> _logger;
    private readonly Func<DateTimeOffset> _clock;

    private readonly SemaphoreSlim _placementGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly List<GpuOverflowPlacement> _placements = new();
    private readonly Dictionary<string, (string ClientPath, DateTimeOffset PlacedUtc)> _streams = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _restingUntilUtc = new(StringComparer.Ordinal);

    public GpuOverflow(
        OverflowServers servers,
        IOverflowClientProbe probe,
        EncoderRoute route,
        ILogger<GpuOverflow> logger)
        : this(servers, probe, route, logger, () => DateTimeOffset.UtcNow)
    {
    }

    internal GpuOverflow(
        OverflowServers servers,
        IOverflowClientProbe probe,
        EncoderRoute route,
        ILogger<GpuOverflow> logger,
        Func<DateTimeOffset> clock)
    {
        _servers = servers;
        _probe = probe;
        _route = route;
        _logger = logger;
        _clock = clock;
    }

    /// <summary>
    /// Returns a stream to the GPU that last ran it.
    /// </summary>
    /// <remarks>
    /// Jellyfin starts a new FFmpeg job at every seek. With fMP4 segments the player keeps the first
    /// job's initialization data, which describes that job's encoder, so a stream that began on one
    /// GPU stays there while it can rather than moving back as soon as this server has room.
    /// </remarks>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="request">The pending transcode.</param>
    /// <param name="budgetMiB">Its memory budget.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The placement, or null when the stream has no such GPU or it has no room now.</returns>
    internal async Task<GpuOverflowPlacement?> TryReturnAsync(
        PluginConfiguration config,
        GpuTranscodeRequest request,
        int budgetMiB,
        CancellationToken cancellationToken)
    {
        string? clientPath = null;
        lock (_stateLock)
        {
            if (request.OutputPath != null && _streams.TryGetValue(request.OutputPath, out var stream))
            {
                clientPath = stream.ClientPath;
            }
        }

        return clientPath == null
            ? null
            : await TryPlaceAsync(config, request, budgetMiB, clientPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Places a transcode on the overflow GPU that runs the fewest, among those with room for it.
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="request">The pending transcode.</param>
    /// <param name="budgetMiB">Its memory budget.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The placement, or null when no overflow GPU can take it.</returns>
    internal Task<GpuOverflowPlacement?> TryPlaceAsync(
        PluginConfiguration config,
        GpuTranscodeRequest request,
        int budgetMiB,
        CancellationToken cancellationToken)
        => TryPlaceAsync(config, request, budgetMiB, null, cancellationToken);

    /// <summary>
    /// Returns true when a refused transcode is likely to find room shortly, on a server that is
    /// waking. One that may not run there is not told to wait for it.
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="request">The refused transcode.</param>
    /// <returns>True when the viewer should be told to try again.</returns>
    internal bool IsWaking(PluginConfiguration config, GpuTranscodeRequest request)
        => config is { EnableGpuOverflow: true, WakeOverflowServers: true }
            && _route.IsInstalled
            && ConfiguredGpus(config).Any(gpu => _servers.IsWaking(gpu.StatsAddress?.Trim() ?? string.Empty)
                && OverflowEligibility.ExplainIneligible(request, gpu) == null);

    /// <summary>
    /// Returns true when a refused transcode would be placed if it were tried again now.
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="request">The refused transcode.</param>
    /// <param name="budgetMiB">Its memory budget.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when a GPU has room for it and its client answers. Nothing is reserved.</returns>
    internal async Task<bool> IsReadyAsync(
        PluginConfiguration config,
        GpuTranscodeRequest request,
        int budgetMiB,
        CancellationToken cancellationToken)
    {
        if (!config.EnableGpuOverflow || !_route.IsInstalled)
        {
            return false;
        }

        var eligible = ConfiguredGpus(config).Where(gpu => OverflowEligibility.ExplainIneligible(request, gpu) == null).ToArray();
        return (await FindRoomAsync(config, eligible, budgetMiB, cancellationToken).ConfigureAwait(false)).Placement != null;
    }

    /// <summary>
    /// Puts the codecs an overflow GPU may take in front of the others a player accepts.
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="codecs">The accepted codecs, in the player's order.</param>
    /// <returns>The new order, empty when no GPU may take any of them, or null when nothing has to change.</returns>
    internal string[]? PreferCodecs(PluginConfiguration config, string[] codecs)
    {
        // Not whether the route is installed: that is only known once Jellyfin has built its transcode
        // manager, which the first stream after a restart has yet to make it do.
        if (!config.EnableGpuOverflow || codecs.Length == 0)
        {
            return null;
        }

        var gpus = ConfiguredGpus(config).ToArray();
        var portable = codecs.ToLookup(codec => gpus.Any(gpu => OverflowEligibility.Allows(gpu, codec)));
        if (gpus.Length == 0 || portable[true].FirstOrDefault() == codecs[0])
        {
            return null;
        }

        // None is dropped: the source may be in one of the others, and is then not encoded at all.
        return portable[true].Any() ? portable[true].Concat(portable[false]).ToArray() : Array.Empty<string>();
    }

    /// <summary>
    /// Forgets where a stream ran, because this server runs it from here on.
    /// </summary>
    /// <param name="outputPath">The stream's output path.</param>
    internal void Forget(string? outputPath)
    {
        if (outputPath == null)
        {
            return;
        }

        lock (_stateLock)
        {
            _streams.Remove(outputPath);
        }
    }

    internal async Task<TranscodingJob> LaunchAsync(GpuOverflowPlacement placement, Func<Task<TranscodingJob>> launch)
    {
        TranscodingJob? job = null;
        try
        {
            job = await _route.RunAsync(placement.ClientPath, launch).ConfigureAwait(false);
            return job;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            lock (_stateLock)
            {
                _restingUntilUtc[placement.ClientPath] = _clock() + FailedLaunchRest;
            }

            BestEffort(() => _logger.LogWarning(
                "A transcode sent to overflow GPU {OverflowGpu} did not start ({Reason}); not using that GPU for {RestSeconds} seconds. Jellyfin's FFmpeg log has the details",
                placement.Name,
                ex.Message,
                FailedLaunchRest.TotalSeconds));
            throw;
        }
        finally
        {
            lock (_stateLock)
            {
                placement.Job = job;
                placement.LaunchEndedUtc = _clock();
            }
        }
    }

    private async Task<GpuOverflowPlacement?> TryPlaceAsync(
        PluginConfiguration config,
        GpuTranscodeRequest request,
        int budgetMiB,
        string? onlyClientPath,
        CancellationToken cancellationToken)
    {
        if (!config.EnableGpuOverflow)
        {
            return null;
        }

        try
        {
            var gpus = ConfiguredGpus(config)
                .Where(gpu => onlyClientPath == null || string.Equals(gpu.ClientPath.Trim(), onlyClientPath, StringComparison.Ordinal))
                .ToArray();
            if (gpus.Length == 0)
            {
                return null;
            }

            var ineligible = gpus.ToLookup(gpu => OverflowEligibility.ExplainIneligible(request, gpu));
            var eligible = ineligible[null].ToArray();
            string reason;
            if (!_route.IsInstalled)
            {
                reason = "this Jellyfin version does not allow it";
            }
            else if (eligible.Length == 0)
            {
                reason = string.Join("; ", ineligible.Select(group => group.Key));
            }
            else
            {
                await _placementGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var (placement, full) = await FindRoomAsync(config, eligible, budgetMiB, cancellationToken).ConfigureAwait(false);
                    if (placement != null)
                    {
                        Reserve(placement, request.OutputPath);
                        BestEffort(() => _logger.LogInformation(
                            "Sending the transcode of {ItemName} to overflow GPU {OverflowGpu}",
                            request.ItemName ?? "Unknown",
                            placement.Name));
                        return placement;
                    }

                    reason = full;
                }
                finally
                {
                    _placementGate.Release();
                }
            }

            BestEffort(() => _logger.LogInformation(
                "The transcode of {ItemName} cannot go to an overflow GPU: {Reason}",
                request.ItemName ?? "Unknown",
                reason));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException
            && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // Escaping from here would reach the decorator's fail-open catch, and launch on this
            // server the very job its GPU has no room for.
            BestEffort(() => _logger.LogError(ex, "Looking for an overflow GPU failed; carrying on without one"));
        }

        return null;
    }

    /// <summary>
    /// Picks the least busy GPU with room, and the first listed of equals. Reads every stats address
    /// once: GPUs in one server share it.
    /// </summary>
    private async Task<(GpuOverflowPlacement? Placement, string Full)> FindRoomAsync(
        PluginConfiguration config,
        OverflowGpu[] gpus,
        int budgetMiB,
        CancellationToken cancellationToken)
    {
        var readings = new Dictionary<string, IReadOnlyList<OverflowGpuReading>>(StringComparer.OrdinalIgnoreCase);
        var reasons = new List<string>();
        var withRoom = new List<(string Name, string ClientPath, int Transcodes)>();

        foreach (var gpu in gpus)
        {
            var clientPath = gpu.ClientPath.Trim();
            var name = string.IsNullOrWhiteSpace(gpu.Name) ? clientPath : gpu.Name.Trim();
            if (IsResting(clientPath))
            {
                reasons.Add(name + " failed to start a transcode moments ago");
                continue;
            }

            var address = gpu.StatsAddress?.Trim() ?? string.Empty;
            if (!readings.TryGetValue(address, out var reported))
            {
                reported = await _servers.ReadAsync(config, address, cancellationToken).ConfigureAwait(false);
                readings.Add(address, reported);
            }

            var (transcodes, full) = CheckRoom(gpu, clientPath, reported, budgetMiB);
            if (full == null)
            {
                withRoom.Add((name, clientPath, transcodes));
            }
            else
            {
                reasons.Add(name + " " + full);
            }
        }

        // OrderBy keeps the configured order among equals.
        foreach (var (name, clientPath, _) in withRoom.OrderBy(gpu => gpu.Transcodes))
        {
            // The client is only asked once there is something to send it.
            var reason = await _probe.ExplainUnusableAsync(
                clientPath,
                Math.Max(MinimumProbeTimeoutMilliseconds, config.GpuCheckTimeoutMilliseconds),
                cancellationToken).ConfigureAwait(false);
            if (reason == null)
            {
                return (new GpuOverflowPlacement(this, name, clientPath, budgetMiB), string.Empty);
            }

            reasons.Add(name + " " + reason);
        }

        return (null, string.Join("; ", reasons));
    }

    private static IEnumerable<OverflowGpu> ConfiguredGpus(PluginConfiguration config)
        => (config.OverflowGpus ?? Array.Empty<OverflowGpu>()).Where(gpu => !string.IsNullOrWhiteSpace(gpu?.ClientPath));

    private bool IsResting(string clientPath)
    {
        lock (_stateLock)
        {
            return _restingUntilUtc.TryGetValue(clientPath, out var until) && _clock() < until;
        }
    }

    private (int Transcodes, string? Full) CheckRoom(
        OverflowGpu gpu,
        string clientPath,
        IReadOnlyList<OverflowGpuReading> reported,
        int budgetMiB)
    {
        if (!reported.Any(reading => reading.Index == gpu.GpuIndex))
        {
            return (0, "could not be read");
        }

        var reading = reported.First(candidate => candidate.Index == gpu.GpuIndex);
        int ownTranscodes;
        long startingMiB;
        lock (_stateLock)
        {
            var now = _clock();
            _placements.RemoveAll(placement => !IsLive(placement, now));
            var own = _placements.Where(placement => string.Equals(placement.ClientPath, clientPath, StringComparison.Ordinal)).ToArray();
            ownTranscodes = own.Length;
            startingMiB = own.Where(placement => IsStarting(placement, now)).Sum(placement => (long)placement.BudgetMiB);
        }

        // The server counts everyone's sessions, but only once they have opened; this side knows
        // its own from the moment they are placed. The larger of the two misses neither.
        var transcodes = Math.Max(reading.EncoderSessions, ownTranscodes);
        var maximum = Math.Max(1, gpu.MaxTranscodes);
        if (transcodes >= maximum)
        {
            return (transcodes, string.Format(CultureInfo.InvariantCulture, "is running {0} of at most {1} transcodes", transcodes, maximum));
        }

        var full = reading.FreeMiB < budgetMiB + startingMiB
            ? string.Format(CultureInfo.InvariantCulture, "has {0} MiB free for a {1} MiB job and {2} MiB still starting", reading.FreeMiB, budgetMiB, startingMiB)
            : null;
        return (transcodes, full);
    }

    private void Reserve(GpuOverflowPlacement placement, string? outputPath)
    {
        lock (_stateLock)
        {
            var now = _clock();
            _placements.Add(placement);

            foreach (var expired in _streams.Where(stream => now - stream.Value.PlacedUtc >= StreamMemory).Select(stream => stream.Key).ToList())
            {
                _streams.Remove(expired);
            }

            if (outputPath != null)
            {
                _streams[outputPath] = (placement.ClientPath, now);
            }
        }
    }

    // A launch that failed has no job to watch, and may still have started a process.
    private static bool IsLive(GpuOverflowPlacement placement, DateTimeOffset now)
        => placement.Job == null ? IsStarting(placement, now) : TranscodingJobs.IsRunning(placement.Job);

    private static bool IsStarting(GpuOverflowPlacement placement, DateTimeOffset now)
        => placement.LaunchEndedUtc == null || now - placement.LaunchEndedUtc < AllocationWindow;

    private static void BestEffort(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Logging is diagnostic only. It must not strand a placement or change a decision.
        }
    }
}

/// <summary>
/// One transcode's place on an overflow GPU, held from the decision until its FFmpeg ends.
/// </summary>
internal sealed class GpuOverflowPlacement
{
    private readonly GpuOverflow _owner;

    internal GpuOverflowPlacement(GpuOverflow owner, string name, string clientPath, int budgetMiB)
    {
        _owner = owner;
        Name = name;
        ClientPath = clientPath;
        BudgetMiB = budgetMiB;
    }

    internal string Name { get; }

    internal string ClientPath { get; }

    internal int BudgetMiB { get; }

    /// <summary>
    /// Gets or sets the launched job. Null while launching, and for good when the launch failed.
    /// </summary>
    internal TranscodingJob? Job { get; set; }

    internal DateTimeOffset? LaunchEndedUtc { get; set; }

    /// <summary>
    /// Runs Jellyfin's launch with this GPU's client in FFmpeg's place.
    /// </summary>
    /// <param name="launch">Jellyfin's own launch.</param>
    /// <returns>The launched job.</returns>
    internal Task<TranscodingJob> LaunchAsync(Func<Task<TranscodingJob>> launch) => _owner.LaunchAsync(this, launch);
}
