using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Checks that an overflow GPU's client can launch FFmpeg right now.
/// </summary>
public interface IOverflowClientProbe
{
    /// <summary>
    /// Runs the client once, without giving it any work.
    /// </summary>
    /// <param name="clientPath">The client executable.</param>
    /// <param name="timeoutMilliseconds">How long it may take.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Why it cannot be used, or null when it can.</returns>
    Task<string?> ExplainUnusableAsync(string clientPath, int timeoutMilliseconds, CancellationToken cancellationToken);
}
