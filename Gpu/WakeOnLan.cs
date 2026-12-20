using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Sends Wake-on-LAN packets by UDP.
/// </summary>
/// <remarks>
/// Each goes to the given address, and to the broadcast address of any network this server shares
/// with it. The broadcast is the usual way, but it never leaves a Docker bridge or a VPN container.
/// A packet to an address does, and docs/gpu-overflow.md shows how to have the container's host turn
/// it into a broadcast. The all-ones broadcast is not used: behind a VPN it would go to the provider.
/// </remarks>
public sealed class WakeOnLan : IWakeOnLan
{
    private const int DiscardPort = 9;
    private const int MacLength = 6;

    private readonly ILogger<WakeOnLan> _logger;
    private readonly Func<IEnumerable<(IPAddress Address, int PrefixLength)>> _localAddresses;
    private readonly int _port;

    public WakeOnLan(ILogger<WakeOnLan> logger)
        : this(logger, GetLocalAddresses, DiscardPort)
    {
    }

    internal WakeOnLan(
        ILogger<WakeOnLan> logger,
        Func<IEnumerable<(IPAddress Address, int PrefixLength)>> localAddresses,
        int port)
    {
        _logger = logger;
        _localAddresses = localAddresses;
        _port = port;
    }

    /// <inheritdoc />
    public async Task<int> SendAsync(string host, IReadOnlyList<string> macAddresses, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(macAddresses);

        var sent = 0;
        foreach (var target in await FindTargetsAsync(host, cancellationToken).ConfigureAwait(false))
        {
            foreach (var macAddress in macAddresses)
            {
                if (!TryParseMac(macAddress, out var mac))
                {
                    continue;
                }

                try
                {
                    using var client = new UdpClient(target.AddressFamily) { EnableBroadcast = true };
                    await client.SendAsync(BuildPacket(mac), new IPEndPoint(target, _port), cancellationToken).ConfigureAwait(false);
                    sent++;
                }
                catch (SocketException ex)
                {
                    // One way being blocked, by a kill switch for instance, must not stop the other.
                    _logger.LogDebug(ex, "Could not send a Wake-on-LAN packet to {Target}", target);
                }
            }
        }

        return sent;
    }

    /// <summary>
    /// Reads a MAC address written with colons or dashes.
    /// </summary>
    /// <param name="value">The written address.</param>
    /// <param name="mac">Its six bytes.</param>
    /// <returns>True for a MAC address that can belong to a network card.</returns>
    internal static bool TryParseMac(string? value, out byte[] mac)
    {
        mac = PhysicalAddress.TryParse(value?.Trim().ToUpperInvariant().Replace(':', '-'), out var parsed)
            ? parsed.GetAddressBytes()
            : Array.Empty<byte>();
        return mac.Length == MacLength && mac.Any(part => part != 0);
    }

    internal static IPAddress GetBroadcast(IPAddress address, int prefixLength)
    {
        var bytes = address.GetAddressBytes();
        var bits = BinaryPrimitives.ReadUInt32BigEndian(bytes) | HostMask(prefixLength);
        BinaryPrimitives.WriteUInt32BigEndian(bytes, bits);
        return new IPAddress(bytes);
    }

    private static uint HostMask(int prefixLength) => (uint)(0xFFFFFFFFUL >> prefixLength);

    private static byte[] BuildPacket(byte[] mac)
        => Enumerable.Repeat((byte)0xFF, MacLength)
            .Concat(Enumerable.Repeat(mac, 16).SelectMany(bytes => bytes))
            .ToArray();

    private static IEnumerable<(IPAddress Address, int PrefixLength)> GetLocalAddresses()
        => NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(address => (address.Address, address.PrefixLength));

    private async Task<List<IPAddress>> FindTargetsAsync(string host, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            _logger.LogDebug(ex, "Could not find the address of {Host} to wake it", host);
            return new List<IPAddress>();
        }

        var targets = addresses.ToList();
        foreach (var (local, prefixLength) in _localAddresses())
        {
            // A /31 or /32 has no broadcast address; VPN tunnels are usually one of them.
            if (local.AddressFamily != AddressFamily.InterNetwork || prefixLength > 30)
            {
                continue;
            }

            var broadcast = GetBroadcast(local, prefixLength);
            if (addresses.Any(address => address.AddressFamily == AddressFamily.InterNetwork
                && GetBroadcast(address, prefixLength).Equals(broadcast))
                && !targets.Contains(broadcast))
            {
                targets.Add(broadcast);
            }
        }

        return targets;
    }
}
