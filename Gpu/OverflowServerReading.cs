using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// What an overflow server says about itself.
/// </summary>
/// <param name="Gpus">The GPUs that reported a usable state; empty when the server could not be read.</param>
/// <param name="MacAddresses">Its network cards, for waking it later. Empty when it reports none.</param>
public sealed record OverflowServerReading(
    IReadOnlyList<OverflowGpuReading> Gpus,
    IReadOnlyList<string> MacAddresses)
{
    internal static OverflowServerReading Unreadable { get; } = new(Array.Empty<OverflowGpuReading>(), Array.Empty<string>());
}
