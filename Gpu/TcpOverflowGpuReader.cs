using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Reads GPU state from a port that answers each connection with one reply and closes.
/// </summary>
/// <remarks>
/// The far end is a systemd socket that runs a script; docs/gpu-overflow.md has both. Nothing is
/// sent to it.
/// </remarks>
public sealed class TcpOverflowGpuReader : IOverflowGpuReader
{
    // A row is under 100 bytes. The cap only stops a wrong address from being read forever.
    private const int MaxReplyBytes = 16 * 1024;

    private readonly ILogger<TcpOverflowGpuReader> _logger;

    // A server that is waking is asked every few seconds. Only the first silence is worth a warning.
    private readonly ConcurrentDictionary<string, bool> _silent = new(StringComparer.OrdinalIgnoreCase);

    public TcpOverflowGpuReader(ILogger<TcpOverflowGpuReader> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<OverflowServerReading> ReadAsync(
        string address,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        if (!TryParseAddress(address, out var host, out var port))
        {
            _logger.LogWarning("Overflow GPU stats address {Address} is not host:port", address);
            return OverflowServerReading.Unreadable;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Math.Max(1, timeoutMilliseconds));

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            var reply = await ReadReplyAsync(client.GetStream(), timeout.Token).ConfigureAwait(false);
            var reading = NvidiaSmiOutputParser.ParseOverflowServer(reply);
            _silent.TryRemove(address, out _);
            if (reading.Gpus.Count == 0)
            {
                _logger.LogWarning("Overflow GPU stats address {Address} answered without any readable GPU", address);
            }

            return reading;
        }
        catch (Exception ex) when (ex is SocketException or IOException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // Asleep, off, or blocked by a firewall: an ordinary state for a second server, and
            // the transcode is simply not sent there.
            _logger.Log(
                _silent.TryAdd(address, true) ? LogLevel.Warning : LogLevel.Debug,
                "Overflow GPU stats address {Address} could not be read ({Reason})",
                address,
                ex is OperationCanceledException ? "timed out" : ex.Message);
            return OverflowServerReading.Unreadable;
        }
    }

    internal static bool TryParseAddress(string? address, out string host, out int port)
    {
        host = string.Empty;
        port = 0;

        var trimmed = address?.Trim() ?? string.Empty;
        var separator = trimmed.LastIndexOf(':');
        if (separator <= 0
            || !int.TryParse(trimmed.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port)
            || port is < 1 or > 65535)
        {
            return false;
        }

        // [::1]:5051 - the brackets belong to the notation, not to the address.
        host = trimmed[..separator].Trim('[', ']');
        return host.Length > 0;
    }

    private static async Task<string> ReadReplyAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxReplyBytes];
        var length = 0;
        int read;
        while (length < buffer.Length
            && (read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            length += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, length);
    }
}
