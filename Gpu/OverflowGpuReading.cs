namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// One GPU's state, as its own server reports it.
/// </summary>
/// <param name="Index">Zero-based index on that server.</param>
/// <param name="FreeMiB">Free video memory in MiB.</param>
/// <param name="EncoderSessions">Encoder sessions open right now, whoever opened them.</param>
public readonly record struct OverflowGpuReading(int Index, int FreeMiB, int EncoderSessions);
