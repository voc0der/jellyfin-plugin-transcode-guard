using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Asks the client for FFmpeg's version, which the FFmpeg on the other server answers.
/// </summary>
/// <remarks>
/// The answer covers the network, the shared secret and the remote FFmpeg at once. It is worth its
/// fraction of a second: after a launch that failed, Jellyfin leaves the next request for the same
/// segment waiting forever, so the viewer is stuck where a refusal would have been an error.
/// </remarks>
public sealed class OverflowClientProbe : IOverflowClientProbe
{
    private readonly ILogger<OverflowClientProbe> _logger;

    public OverflowClientProbe(ILogger<OverflowClientProbe> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<string?> ExplainUnusableAsync(
        string clientPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var command = await ExternalCommand.RunAsync(
            clientPath,
            ["-version"],
            timeoutMilliseconds,
            _logger,
            cancellationToken).ConfigureAwait(false);

        return command.FailureReason;
    }
}
