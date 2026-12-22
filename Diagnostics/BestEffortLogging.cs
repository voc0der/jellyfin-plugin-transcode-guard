using System;

namespace Jellyfin.Plugin.TranscodeGuard.Diagnostics;

/// <summary>
/// Keeps logging and notification bookkeeping from changing what happens to a transcode.
/// </summary>
internal static class BestEffortLogging
{
    /// <summary>
    /// Runs something diagnostic. A logger that throws must not reverse a refusal, block playback the
    /// guards would allow, or strand a reservation or placement.
    /// </summary>
    /// <param name="action">What to try.</param>
    internal static void BestEffort(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // There is nowhere left to report it.
        }
    }
}
