using System;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Outcome of a single free-VRAM lookup.
/// </summary>
public readonly struct GpuMemoryQueryResult
{
    private GpuMemoryQueryResult(bool success, int freeMiB, int? usedMiB, string? failureReason)
    {
        Success = success;
        FreeMiB = freeMiB;
        UsedMiB = usedMiB;
        FailureReason = failureReason;
    }

    /// <summary>
    /// Gets a value indicating whether free VRAM could be determined.
    /// </summary>
    public bool Success { get; }

    /// <summary>
    /// Gets the free VRAM in MiB. Only meaningful when <see cref="Success"/> is true.
    /// </summary>
    public int FreeMiB { get; }

    /// <summary>
    /// Gets the VRAM in use in MiB, or null when it was not reported.
    /// </summary>
    public int? UsedMiB { get; }

    /// <summary>
    /// Gets a short, log-safe description of why the query failed.
    /// </summary>
    public string? FailureReason { get; }

    public static GpuMemoryQueryResult FromFreeMiB(int freeMiB, int? usedMiB = null) => new(true, freeMiB, usedMiB, null);

    public static GpuMemoryQueryResult Failed(string reason) => new(false, 0, null, reason);

    /// <summary>
    /// Counts only the memory below a limit as free, as if the GPU had no more than that.
    /// </summary>
    /// <param name="limitMiB">The limit in MiB, or 0 for none.</param>
    /// <returns>The reading within the limit. It never has more free memory than the GPU does.</returns>
    internal GpuMemoryQueryResult LimitedTo(int limitMiB)
        => limitMiB > 0 && UsedMiB is { } usedMiB
            ? FromFreeMiB(Math.Clamp(limitMiB - usedMiB, 0, FreeMiB), usedMiB)
            : this;
}
