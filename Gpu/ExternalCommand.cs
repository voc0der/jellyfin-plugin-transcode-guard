using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Runs a short command and collects what it printed.
/// </summary>
internal static class ExternalCommand
{
    /// <summary>
    /// Runs the executable and waits for it, never longer than the timeout. One still running then,
    /// or when the caller gives up, is killed.
    /// </summary>
    /// <param name="executable">The executable to run.</param>
    /// <param name="arguments">Its arguments, passed on without any shell or quoting interpretation.</param>
    /// <param name="timeoutMilliseconds">How long it may take.</param>
    /// <param name="logger">Receives what could not be cleaned up.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What it printed, or why that is not available.</returns>
    internal static async Task<ExternalCommandResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        int timeoutMilliseconds,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(Math.Max(1, timeoutMilliseconds));

        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                return ExternalCommandResult.Failed($"{executable} could not be started");
            }
        }
        catch (Win32Exception ex)
        {
            // Covers "not found" and "permission denied" for the executable itself.
            return ExternalCommandResult.Failed($"{executable} is not available ({ex.Message})");
        }
        catch (InvalidOperationException ex)
        {
            return ExternalCommandResult.Failed($"{executable} could not be started ({ex.Message})");
        }
        catch (PlatformNotSupportedException ex)
        {
            return ExternalCommandResult.Failed($"{executable} cannot be started on this platform ({ex.Message})");
        }

        // Both pipes must be drained or the child can block on a full buffer. They are started
        // before the wait and observed in the finally, so a timeout kill cannot leave a faulted
        // task behind unobserved.
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;

        try
        {
            stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutSource.Token);
            stderrTask = process.StandardError.ReadToEndAsync(timeoutSource.Token);

            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

            if (process.ExitCode != 0)
            {
                return ExternalCommandResult.Failed(
                    $"{executable} exited with code {process.ExitCode}{(stderr.Length == 0 ? string.Empty : ": " + FirstLine(stderr))}");
            }

            return ExternalCommandResult.FromOutput(stdout);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller's request went away. Let this travel past the caching layer: it says
            // nothing about the GPU, and caching it would let the next admission skip its check.
            throw;
        }
        catch (OperationCanceledException)
        {
            // A genuine timeout. The free-memory caller caches this expensive failure; the
            // optional process-calibration caller simply reports it.
            return ExternalCommandResult.Failed($"{executable} did not respond within {timeoutMilliseconds} ms");
        }
        catch (InvalidOperationException ex)
        {
            return ExternalCommandResult.Failed($"{executable} could not be read ({ex.Message})");
        }
        catch (IOException ex)
        {
            return ExternalCommandResult.Failed($"{executable} could not be read ({ex.Message})");
        }
        finally
        {
            TryKill(process, executable, logger);
            Observe(stdoutTask);
            Observe(stderrTask);
        }
    }

    /// <summary>
    /// Swallows the result of an abandoned read so a cancelled or broken pipe cannot surface
    /// as an unobserved task exception.
    /// </summary>
    /// <param name="task">The read task, or null if it was never started.</param>
    private static void Observe(Task? task)
    {
        if (task == null || task.IsCompletedSuccessfully)
        {
            return;
        }

        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void TryKill(Process process, string executable, ILogger logger)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
        catch (NotSupportedException ex)
        {
            BestEffort(() => logger.LogDebug(ex, "Unable to terminate {Executable}", executable));
        }
        catch (Win32Exception ex)
        {
            BestEffort(() => logger.LogDebug(ex, "Unable to terminate {Executable}", executable));
        }
    }

    private static void BestEffort(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Diagnostic logging cannot make an otherwise handled process failure escape.
        }
    }

    private static string FirstLine(string text)
    {
        var end = text.IndexOf('\n', StringComparison.Ordinal);
        return end < 0 ? text : text[..end].Trim();
    }
}

internal readonly record struct ExternalCommandResult(
    bool Success,
    string? StandardOutput,
    string? FailureReason)
{
    internal static ExternalCommandResult FromOutput(string output) => new(true, output, null);

    internal static ExternalCommandResult Failed(string reason) => new(false, null, reason);
}
