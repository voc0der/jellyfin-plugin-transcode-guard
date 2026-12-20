using System;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.TranscodeGuard;

/// <summary>
/// Reads the state of Jellyfin's transcoding jobs.
/// </summary>
internal static class TranscodingJobs
{
    /// <summary>
    /// Returns true while a launched job's FFmpeg process is still running.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <returns>True when the process has not ended.</returns>
    internal static bool IsRunning(TranscodingJob job)
    {
        if (job.HasExited)
        {
            return false;
        }

        try
        {
            return job.Process?.HasExited != true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A disposed Process throws here. It is gone either way, and a place that could never
            // be given back would be held until the server restarts.
            return false;
        }
    }
}
