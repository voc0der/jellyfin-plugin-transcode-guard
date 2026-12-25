using Jellyfin.Plugin.TranscodeGuard.Gpu;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

/// <summary>
/// Exercises the real process path against stand-in executables, so the fail-open behaviour is
/// verified rather than assumed.
/// </summary>
public class NvidiaSmiGpuMemoryProviderTests
{
    private static NvidiaSmiGpuMemoryProvider Create(string executablePath, TimeSpan? cacheWindow = null)
    {
        return new NvidiaSmiGpuMemoryProvider(
            NullLogger<NvidiaSmiGpuMemoryProvider>.Instance,
            () => executablePath,
            cacheWindow ?? TimeSpan.Zero);
    }

    [Fact]
    public async Task GetFreeMemoryAsync_MissingExecutableFailsWithoutThrowing()
    {
        using var provider = Create(Path.Combine(Path.GetTempPath(), "definitely-not-nvidia-smi-" + Guid.NewGuid().ToString("N")));

        var result = await provider.GetFreeMemoryAsync(0, 1000, CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.FailureReason));
    }

    [Fact]
    public async Task RunAsync_WithoutAnExecutableFailsWithoutThrowing()
    {
        var result = await ExternalCommand.RunAsync(string.Empty, [], 1000, NullLogger.Instance, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("could not be started", result.FailureReason);
    }

    [Fact]
    public async Task GetFreeMemoryAsync_NonZeroExitFailsWithoutThrowing()
    {
        using var provider = Create("false");

        var result = await provider.GetFreeMemoryAsync(0, 5000, CancellationToken.None);

        // Fail-open holds on every platform. The exit-code wording only applies where the
        // stand-in "false" binary actually exists.
        Assert.False(result.Success);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("exited with code", result.FailureReason);
        }
    }

    [Fact]
    public async Task GetFreeMemoryAsync_UnparseableOutputFails()
    {
        // "true" exits 0 with no output at all - the closest stand-in for a driver that answers
        // successfully but tells us nothing usable.
        using var provider = Create("true");

        var result = await provider.GetFreeMemoryAsync(0, 5000, CancellationToken.None);

        Assert.False(result.Success);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("did not report a usable value", result.FailureReason);
        }
    }

    [Fact]
    public async Task GetFreeMemoryAsync_AlreadyCancelledRequestFailsOpenRatherThanThrowing()
    {
        using var provider = Create("true");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var result = await provider.GetFreeMemoryAsync(0, 5000, cancelled.Token);

        Assert.False(result.Success);
    }

    [Fact]
    public async Task GetFreeMemoryAsync_ReusesAFailureWithinTheWindow()
    {
        // Failures cannot change a decision - the guard is fail-open either way - so reusing one
        // only spares a queued admission from repeating a slow, doomed lookup.
        using var provider = Create("false", TimeSpan.FromMinutes(5));

        var first = await provider.GetFreeMemoryAsync(0, 5000, CancellationToken.None);
        var second = await provider.GetFreeMemoryAsync(0, 5000, CancellationToken.None);
        var otherGpu = await provider.GetFreeMemoryAsync(1, 5000, CancellationToken.None);

        Assert.False(first.Success);
        Assert.Equal(first.FailureReason, second.FailureReason);
        Assert.False(otherGpu.Success);
    }

    // The second caller is queued before the first lookup is let go, so it can only have learned
    // of the failure once its turn came.
    [UnixFact]
    public async Task GetFreeMemoryAsync_ACallerQueuedBehindAFailureReusesIt()
    {
        var script = Script("echo called >> \"$0.calls\"\nwhile [ ! -e \"$0.go\" ]; do sleep 0.05; done\nexit 1");
        try
        {
            using var provider = Create(script, TimeSpan.FromMinutes(5));

            var first = provider.GetFreeMemoryAsync(0, 30000, CancellationToken.None);
            var queued = provider.GetFreeMemoryAsync(0, 30000, CancellationToken.None);
            Assert.False(queued.IsCompleted);
            await File.WriteAllTextAsync(script + ".go", string.Empty, TestContext.Current.CancellationToken);

            Assert.False((await first).Success);
            Assert.Equal((await first).FailureReason, (await queued).FailureReason);
            Assert.Single(await File.ReadAllLinesAsync(script + ".calls", TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(script);
            File.Delete(script + ".calls");
            File.Delete(script + ".go");
        }
    }

    [UnixFact]
    public async Task GetFreeMemoryAsync_NeverServesASuccessfulReadingTwice()
    {
        // A successful reading decides whether a transcode launches. Reusing one would hand two
        // transcodes arriving close together the same pre-allocation number and admit both.
        var script = ScriptedNvidiaSmi("0, 2500");
        try
        {
            using var provider = Create(script, TimeSpan.FromMinutes(5));

            var first = await provider.GetFreeMemoryAsync(0, 5000, CancellationToken.None);
            var second = await provider.GetFreeMemoryAsync(0, 5000, CancellationToken.None);

            Assert.True(first.Success);
            Assert.Equal(2500, first.FreeMiB);
            Assert.True(second.Success);

            // Two invocations of the stand-in binary, i.e. two real lookups.
            Assert.Equal(2, File.ReadAllLines(script + ".calls").Length);
        }
        finally
        {
            File.Delete(script);
            File.Delete(script + ".calls");
        }
    }

    [UnixFact]
    public async Task GetFreeMemoryAsync_AlsoAsksForTheMemoryInUse()
    {
        var script = Script("[ \"$1\" = --query-gpu=index,memory.free,memory.used ] && echo '0, 6175, 14300'");
        try
        {
            using var provider = Create(script);

            var result = await provider.GetFreeMemoryAsync(0, 5000, CancellationToken.None);

            Assert.Equal((true, 6175, 14300), (result.Success, result.FreeMiB, result.UsedMiB));
        }
        finally
        {
            File.Delete(script);
        }
    }

    [UnixFact]
    public async Task GetFreeMemoryAsync_DoesNotCacheACancelledRequestAsAGpuFailure()
    {
        // A cancelled streaming request says nothing about the GPU. If its result were cached,
        // the next admission would be handed a failure, fail open, and launch without ever
        // reading VRAM. The long failure window makes that leak visible if it regresses.
        var script = ScriptedNvidiaSmi("0, 2500", sleepSeconds: 1);
        try
        {
            using var provider = Create(script, TimeSpan.FromMinutes(5));

            using var cancelled = new CancellationTokenSource();
            var inFlight = provider.GetFreeMemoryAsync(0, 30000, cancelled.Token);
            await Task.Delay(150);
            await cancelled.CancelAsync();

            var first = await inFlight;
            Assert.False(first.Success);

            // A different request must still get a real lookup.
            var second = await provider.GetFreeMemoryAsync(0, 30000, CancellationToken.None);

            Assert.True(second.Success);
            Assert.Equal(2500, second.FreeMiB);
            Assert.Equal(2, File.ReadAllLines(script + ".calls").Length);
        }
        finally
        {
            File.Delete(script);
            File.Delete(script + ".calls");
        }
    }

    /// <summary>
    /// Writes an executable stand-in for nvidia-smi that prints fixed csv output and records
    /// each invocation, so "was this a real lookup?" can be asserted.
    /// </summary>
    /// <param name="csvOutput">The line to emit on stdout.</param>
    /// <param name="sleepSeconds">How long to stall before answering, so a query can be cancelled mid-flight.</param>
    /// <returns>Path to the stand-in executable.</returns>
    private static string ScriptedNvidiaSmi(string csvOutput, int sleepSeconds = 0)
    {
        var path = Path.Combine(Path.GetTempPath(), "fake-nvidia-smi-" + Guid.NewGuid().ToString("N") + ".sh");
        var stall = sleepSeconds > 0 ? $"sleep {sleepSeconds}\n" : string.Empty;
        File.WriteAllText(path, $"#!/bin/sh\necho called >> \"{path}.calls\"\n{stall}echo '{csvOutput}'\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private static string Script(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), "fake-nvidia-smi-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    // The failure cache exists for this case: a hung nvidia-smi must cost one admission its
    // timeout, not hold every transcode until it answers.
    [UnixFact]
    public async Task GetFreeMemoryAsync_AHungNvidiaSmiTimesOutAndFailsOpen()
    {
        var script = ScriptedNvidiaSmi("0, 4096", sleepSeconds: 30);
        try
        {
            using var provider = Create(script);
            var started = DateTime.UtcNow;

            var result = await provider.GetFreeMemoryAsync(0, 300, CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("did not respond within 300 ms", result.FailureReason, StringComparison.Ordinal);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        }
        finally
        {
            File.Delete(script);
            File.Delete(script + ".calls");
        }
    }

    [UnixFact]
    public async Task GetFreeMemoryAsync_AFailureNamesTheFirstLineOfWhatNvidiaSmiSaid()
    {
        var script = Script(
            "echo \"NVIDIA-SMI has failed because it couldn't communicate with the NVIDIA driver.\" >&2\n"
            + "echo \"Make sure that the latest NVIDIA driver is installed and running.\" >&2\n"
            + "exit 9");
        try
        {
            using var provider = Create(script);

            var result = await provider.GetFreeMemoryAsync(0, 5000, CancellationToken.None);

            Assert.False(result.Success);
            Assert.EndsWith("exited with code 9: NVIDIA-SMI has failed because it couldn't communicate with the NVIDIA driver.", result.FailureReason, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(script);
        }
    }

    [Fact]
    public async Task GetFreeMemoryAsync_AfterDisposeFailsOpen()
    {
        var provider = Create("true");
        provider.Dispose();
        provider.Dispose();

        var free = await provider.GetFreeMemoryAsync(0, 1000, CancellationToken.None);
        var used = await ((IGpuProcessMemoryProvider)provider).GetUsedMemoryAsync(1234, 1000, CancellationToken.None);

        Assert.Equal("the plugin is shutting down", free.FailureReason);
        Assert.Equal("the plugin is shutting down", used.FailureReason);
    }

    [Fact]
    public async Task TheDefaultConstructor_FailsOpenWithoutAnInstalledNvidiaSmi()
    {
        using var provider = new NvidiaSmiGpuMemoryProvider(NullLogger<NvidiaSmiGpuMemoryProvider>.Instance);

        var result = await provider.GetFreeMemoryAsync(0, 5000, CancellationToken.None);

        // Whatever this machine has, the answer is a reading or a reason, never an exception.
        Assert.True(result.Success || !string.IsNullOrWhiteSpace(result.FailureReason));
    }

    [UnixFact]
    public async Task GetUsedMemoryAsync_ARequestCancelledWhileNvidiaSmiRunsFailsRatherThanThrowing()
    {
        var script = ScriptedNvidiaSmi("1234, 10", sleepSeconds: 30);
        try
        {
            using var provider = Create(script);
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

            var result = await ((IGpuProcessMemoryProvider)provider).GetUsedMemoryAsync(1234, 10000, cancel.Token);

            Assert.False(result.Success);
            Assert.Equal("the process-memory query was cancelled", result.FailureReason);
        }
        finally
        {
            File.Delete(script);
            File.Delete(script + ".calls");
        }
    }

    [Fact]
    public async Task GetUsedMemoryAsync_RefusesAnInvalidProcessId()
    {
        using var provider = Create("true");

        var result = await ((IGpuProcessMemoryProvider)provider).GetUsedMemoryAsync(0, 1000, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("the process ID is invalid", result.FailureReason);
    }

    [Fact]
    public async Task GetUsedMemoryAsync_ACancelledRequestFailsRatherThanThrowing()
    {
        using var provider = Create("true");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var result = await ((IGpuProcessMemoryProvider)provider).GetUsedMemoryAsync(1234, 1000, cancelled.Token);

        Assert.False(result.Success);
        Assert.Contains("cancelled", result.FailureReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetUsedMemoryAsync_MissingExecutableFailsWithoutThrowing()
    {
        using var provider = Create(Path.Combine(Path.GetTempPath(), "definitely-not-nvidia-smi-" + Guid.NewGuid().ToString("N")));

        var result = await ((IGpuProcessMemoryProvider)provider).GetUsedMemoryAsync(1234, 1000, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("is not available", result.FailureReason, StringComparison.Ordinal);
    }

    [UnixFact]
    public async Task GetUsedMemoryAsync_AProcessNvidiaSmiDoesNotListFails()
    {
        var script = ScriptedNvidiaSmi("999, 10");
        try
        {
            using var provider = Create(script);

            var result = await ((IGpuProcessMemoryProvider)provider).GetUsedMemoryAsync(1234, 5000, CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("did not report usable GPU memory for process 1234", result.FailureReason, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(script);
            File.Delete(script + ".calls");
        }
    }

    [Fact]
    public async Task GetFreeMemoryAsync_ConcurrentCallsDoNotDeadlock()
    {
        using var provider = Create("true", TimeSpan.FromSeconds(1));

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => provider.GetFreeMemoryAsync(0, 5000, CancellationToken.None)));

        Assert.All(results, result => Assert.False(result.Success));
    }

    [UnixFact]
    public async Task GetUsedMemoryAsync_AttributesTheRequestedFfmpegProcess()
    {
        var script = ScriptedNvidiaSmi("2378147, 1339");
        try
        {
            using var provider = Create(script);

            var result = await ((IGpuProcessMemoryProvider)provider).GetUsedMemoryAsync(
                2378147,
                5000,
                CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal(1339, result.UsedMiB);
        }
        finally
        {
            File.Delete(script);
            File.Delete(script + ".calls");
        }
    }
}
