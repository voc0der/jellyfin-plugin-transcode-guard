using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Parses the machine-readable nvidia-smi output the guard asks for:
/// <c>--query-gpu=index,memory.free,memory.used --format=csv,noheader,nounits</c>.
/// Kept separate from process handling so it can be unit tested directly.
/// </summary>
internal static class NvidiaSmiOutputParser
{
    /// <summary>
    /// Finds the memory values for <paramref name="gpuIndex"/> in a csv,noheader,nounits payload.
    /// </summary>
    /// <param name="output">Raw stdout from nvidia-smi.</param>
    /// <param name="gpuIndex">Zero-based GPU index to look for.</param>
    /// <param name="freeMiB">Parsed free memory in MiB.</param>
    /// <param name="usedMiB">Parsed memory in use in MiB, or null when it could not be read.</param>
    /// <returns>True when the requested index was present and its free memory parsed.</returns>
    internal static bool TryGetMemory(string? output, int gpuIndex, out int freeMiB, out int? usedMiB)
    {
        freeMiB = 0;
        usedMiB = null;

        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        var rows = output
            .Split('\n')
            .Select(rawLine => rawLine.Trim())
            .Where(line => line.Contains(',', StringComparison.Ordinal));

        foreach (var row in rows)
        {
            var separator = row.IndexOf(',', StringComparison.Ordinal);

            if (!int.TryParse(
                    row.AsSpan(0, separator).Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsedIndex)
                || parsedIndex != gpuIndex)
            {
                continue;
            }

            // The index matched, so this is our row. A value we cannot read (for example "[N/A]"
            // while the driver reloads) means the lookup failed, not that we keep scanning.
            var columns = row.Split(',');
            usedMiB = columns.Length > 2 && TryParseCount(columns[2], out var used) ? used : null;
            return TryParseFreeMiB(columns[1], out freeMiB);
        }

        return false;
    }

    /// <summary>
    /// Reads an overflow server's reply: one <c>index, memory.free, memory.total,
    /// encoder.stats.sessionCount, name</c> row per GPU, and one <c>mac, address</c> row per network card.
    /// </summary>
    /// <param name="output">The raw reply.</param>
    /// <returns>The GPUs whose state could be read, without any reporting "[N/A]", and the network cards.</returns>
    internal static OverflowServerReading ParseOverflowServer(string? output)
    {
        var readings = new List<OverflowGpuReading>();
        var macAddresses = new List<string>();
        foreach (var columns in (output ?? string.Empty).Split('\n').Select(line => line.Split(',')))
        {
            if (columns.Length >= 4
                && TryParseCount(columns[0], out var index)
                && TryParseCount(columns[1], out var freeMiB)
                && TryParseCount(columns[3], out var encoderSessions))
            {
                readings.Add(new OverflowGpuReading(index, freeMiB, encoderSessions));
            }
            else if (columns.Length == 2
                && columns[0].Trim() == "mac"
                && WakeOnLan.TryParseMac(columns[1], out _))
            {
                macAddresses.Add(columns[1].Trim());
            }
        }

        return new OverflowServerReading(readings, macAddresses);
    }

    /// <summary>
    /// Sums the used-memory rows attributed to one process. A process can appear once per GPU.
    /// </summary>
    internal static bool TryGetProcessUsedMiB(string? output, int processId, out int usedMiB)
    {
        usedMiB = 0;
        if (processId <= 0 || string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        long totalMiB = 0;
        var found = false;
        var rows = output
            .Split('\n')
            .Select(rawLine => rawLine.Trim())
            .Where(line => line.Contains(',', StringComparison.Ordinal));

        foreach (var row in rows)
        {
            var separator = row.IndexOf(',', StringComparison.Ordinal);
            if (!int.TryParse(
                    row.AsSpan(0, separator).Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsedProcessId)
                || parsedProcessId != processId)
            {
                continue;
            }

            if (!TryParseFreeMiB(row.AsSpan(separator + 1), out var processMiB))
            {
                return false;
            }

            found = true;
            totalMiB += processMiB;
        }

        if (!found)
        {
            return false;
        }

        usedMiB = (int)Math.Min(int.MaxValue, totalMiB);
        return true;
    }

    private static bool TryParseFreeMiB(ReadOnlySpan<char> value, out int freeMiB)
    {
        freeMiB = 0;

        var trimmed = value.Trim();

        // A second comma would mean the caller changed the query; only the first two fields are ours.
        var extraSeparator = trimmed.IndexOf(',');
        if (extraSeparator >= 0)
        {
            trimmed = trimmed[..extraSeparator].Trim();
        }

        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 0)
        {
            return false;
        }

        freeMiB = parsed;
        return true;
    }

    private static bool TryParseCount(string value, out int count)
        => int.TryParse(value.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out count);
}
