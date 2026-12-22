using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Reads free and per-process VRAM by running narrow, machine-readable nvidia-smi queries.
/// </summary>
public sealed class NvidiaSmiGpuMemoryProvider : IGpuMemoryProvider, IGpuProcessMemoryProvider, IDisposable
{
    private const string DefaultExecutable = "nvidia-smi";

    // Only FAILED lookups are ever reused, and only briefly.
    //
    // A successful reading decides whether a transcode launches, so it must always be fresh:
    // reusing one would hand two transcodes arriving close together the same pre-allocation
    // number and admit both - the contention this feature exists to prevent.
    //
    // A failed lookup cannot change any decision (the guard is fail-open either way), and it is
    // the expensive case: without this, a hung nvidia-smi would cost every queued admission the
    // full timeout in turn.
    private static readonly TimeSpan DefaultFailureCacheWindow = TimeSpan.FromSeconds(1);

    private readonly ILogger<NvidiaSmiGpuMemoryProvider> _logger;
    private readonly Func<string> _executablePathAccessor;
    private readonly TimeSpan _failureCacheWindow;
    private readonly SemaphoreSlim _queryLock = new(1, 1);
    private readonly object _cacheLock = new();

    private int _cachedFailureGpuIndex = -1;
    private GpuMemoryQueryResult _cachedFailure;
    private DateTimeOffset _cachedFailureAtUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public NvidiaSmiGpuMemoryProvider(ILogger<NvidiaSmiGpuMemoryProvider> logger)
        : this(logger, () => Plugin.Instance?.Configuration.NvidiaSmiPath ?? string.Empty, DefaultFailureCacheWindow)
    {
    }

    internal NvidiaSmiGpuMemoryProvider(
        ILogger<NvidiaSmiGpuMemoryProvider> logger,
        Func<string> executablePathAccessor,
        TimeSpan failureCacheWindow)
    {
        _logger = logger;
        _executablePathAccessor = executablePathAccessor;
        _failureCacheWindow = failureCacheWindow;
    }

    /// <inheritdoc />
    public async Task<GpuMemoryQueryResult> GetFreeMemoryAsync(
        int gpuIndex,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        if (TryReadCachedFailure(gpuIndex, out var cachedFailure))
        {
            return cachedFailure;
        }

        try
        {
            await _queryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return GpuMemoryQueryResult.Failed("the request was cancelled before the GPU could be queried");
        }
        catch (ObjectDisposedException)
        {
            return GpuMemoryQueryResult.Failed("the plugin is shutting down");
        }

        try
        {
            // Re-check under the lock: a query that failed while this caller was queued spares it
            // from repeating the same doomed (and possibly slow) lookup.
            if (TryReadCachedFailure(gpuIndex, out cachedFailure))
            {
                return cachedFailure;
            }

            // Serialised, so concurrent admissions each take their own reading in turn rather
            // than spawning a process apiece.
            var result = await RunQueryAsync(gpuIndex, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            CacheFailure(gpuIndex, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            return GpuMemoryQueryResult.Failed("the request was cancelled before the GPU could be queried");
        }
        finally
        {
            _queryLock.Release();
        }
    }

    async Task<GpuProcessMemoryQueryResult> IGpuProcessMemoryProvider.GetUsedMemoryAsync(
        int processId,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        if (processId <= 0)
        {
            return GpuProcessMemoryQueryResult.Failed("the process ID is invalid");
        }

        try
        {
            await _queryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return GpuProcessMemoryQueryResult.Failed("the process-memory query was cancelled");
        }
        catch (ObjectDisposedException)
        {
            return GpuProcessMemoryQueryResult.Failed("the plugin is shutting down");
        }

        try
        {
            return await RunProcessQueryAsync(processId, timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return GpuProcessMemoryQueryResult.Failed("the process-memory query was cancelled");
        }
        finally
        {
            _queryLock.Release();
        }
    }

    private bool TryReadCachedFailure(int gpuIndex, out GpuMemoryQueryResult result)
    {
        lock (_cacheLock)
        {
            if (_cachedFailureGpuIndex == gpuIndex
                && _failureCacheWindow > TimeSpan.Zero
                && DateTimeOffset.UtcNow - _cachedFailureAtUtc < _failureCacheWindow)
            {
                result = _cachedFailure;
                return true;
            }
        }

        result = default;
        return false;
    }

    private void CacheFailure(int gpuIndex, GpuMemoryQueryResult result)
    {
        if (result.Success)
        {
            // A successful reading decides whether a transcode launches, so it is never reused.
            return;
        }

        lock (_cacheLock)
        {
            _cachedFailureGpuIndex = gpuIndex;
            _cachedFailure = result;
            _cachedFailureAtUtc = DateTimeOffset.UtcNow;
        }
    }

    private async Task<GpuMemoryQueryResult> RunQueryAsync(
        int gpuIndex,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var configuredPath = _executablePathAccessor();
        var executable = string.IsNullOrWhiteSpace(configuredPath) ? DefaultExecutable : configuredPath.Trim();
        var command = await ExternalCommand.RunAsync(
            executable,
            ["--query-gpu=index,memory.free,memory.used", "--format=csv,noheader,nounits"],
            timeoutMilliseconds,
            _logger,
            cancellationToken).ConfigureAwait(false);

        if (!command.Success)
        {
            return GpuMemoryQueryResult.Failed(command.FailureReason!);
        }

        if (!NvidiaSmiOutputParser.TryGetMemory(command.StandardOutput, gpuIndex, out var freeMiB, out var usedMiB))
        {
            return GpuMemoryQueryResult.Failed($"{executable} did not report a usable value for GPU {gpuIndex}");
        }

        return GpuMemoryQueryResult.FromFreeMiB(freeMiB, usedMiB);
    }

    private async Task<GpuProcessMemoryQueryResult> RunProcessQueryAsync(
        int processId,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var configuredPath = _executablePathAccessor();
        var executable = string.IsNullOrWhiteSpace(configuredPath) ? DefaultExecutable : configuredPath.Trim();
        var command = await ExternalCommand.RunAsync(
            executable,
            ["--query-compute-apps=pid,used_gpu_memory", "--format=csv,noheader,nounits"],
            timeoutMilliseconds,
            _logger,
            cancellationToken).ConfigureAwait(false);

        if (!command.Success)
        {
            return GpuProcessMemoryQueryResult.Failed(command.FailureReason!);
        }

        if (!NvidiaSmiOutputParser.TryGetProcessUsedMiB(command.StandardOutput, processId, out var usedMiB))
        {
            return GpuProcessMemoryQueryResult.Failed(
                $"{executable} did not report usable GPU memory for process {processId}");
        }

        return GpuProcessMemoryQueryResult.FromUsedMiB(usedMiB);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queryLock.Dispose();
    }
}
