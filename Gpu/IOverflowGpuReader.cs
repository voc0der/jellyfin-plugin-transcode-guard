using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Reads the GPUs of another server.
/// </summary>
public interface IOverflowGpuReader
{
    /// <summary>
    /// Asks one stats address for its GPUs.
    /// </summary>
    /// <param name="address">The address, as host:port.</param>
    /// <param name="timeoutMilliseconds">How long the whole exchange may take.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The reading, without any GPU when the server could not be read.</returns>
    Task<OverflowServerReading> ReadAsync(
        string address,
        int timeoutMilliseconds,
        CancellationToken cancellationToken);
}
