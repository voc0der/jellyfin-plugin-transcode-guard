using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Wakes a sleeping server over the network.
/// </summary>
public interface IWakeOnLan
{
    /// <summary>
    /// Sends the server's network cards a Wake-on-LAN packet. Nothing tells whether it arrived.
    /// </summary>
    /// <param name="host">The name or address to send it to.</param>
    /// <param name="macAddresses">Its network cards.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>How many packets left this server.</returns>
    Task<int> SendAsync(string host, IReadOnlyList<string> macAddresses, CancellationToken cancellationToken);
}
