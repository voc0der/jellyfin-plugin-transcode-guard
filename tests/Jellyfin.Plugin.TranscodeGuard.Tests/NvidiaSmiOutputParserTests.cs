using Jellyfin.Plugin.TranscodeGuard.Gpu;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

public class NvidiaSmiOutputParserTests
{
    private const string TwoGpuOutput = "0, 2318\n1, 20044\n";

    [Fact]
    public void TryGetMemory_ReadsTheRequestedGpu()
    {
        Assert.True(NvidiaSmiOutputParser.TryGetMemory(TwoGpuOutput, 0, out var gpu0, out _));
        Assert.Equal(2318, gpu0);

        Assert.True(NvidiaSmiOutputParser.TryGetMemory(TwoGpuOutput, 1, out var gpu1, out _));
        Assert.Equal(20044, gpu1);
    }

    [Fact]
    public void TryGetMemory_ToleratesCarriageReturnsAndPadding()
    {
        Assert.True(NvidiaSmiOutputParser.TryGetMemory("  0 ,  2318  \r\n", 0, out var free, out _));
        Assert.Equal(2318, free);
    }

    [Fact]
    public void TryGetMemory_ReturnsFalseForAnAbsentGpuIndex()
    {
        Assert.False(NvidiaSmiOutputParser.TryGetMemory(TwoGpuOutput, 3, out _, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n  \n")]
    [InlineData("Failed to initialize NVML: Driver/library version mismatch")]
    [InlineData("0, [N/A]")]
    [InlineData("0, -5")]
    [InlineData("not-a-number, 2318")]
    public void TryGetMemory_ReturnsFalseForUnusableOutput(string? output)
    {
        Assert.False(NvidiaSmiOutputParser.TryGetMemory(output, 0, out var free, out _));
        Assert.Equal(0, free);
    }

    // Only a limit needs the memory in use. The guard still works from free memory without it.
    [Theory]
    [InlineData("1, 20044, 0\n0, 2318, 17641\n", 17641)]
    [InlineData("0, 2318, 17641, 20475", 17641)]
    [InlineData("0, 2318", null)]
    [InlineData("0, 2318, [N/A]", null)]
    public void TryGetMemory_ReadsTheMemoryInUseWhenItIsThere(string output, int? expectedUsed)
    {
        Assert.True(NvidiaSmiOutputParser.TryGetMemory(output, 0, out var free, out var used));
        Assert.Equal((2318, expectedUsed), (free, used));
    }

    [Fact]
    public void TryGetProcessUsedMiB_ReadsAndSumsTheRequestedProcess()
    {
        const string Output = "2378147, 1339\n3230507, 160\n2378147, 12\n";

        Assert.True(NvidiaSmiOutputParser.TryGetProcessUsedMiB(Output, 2378147, out var usedMiB));
        Assert.Equal(1351, usedMiB);
    }

    [Fact]
    public void TryGetProcessUsedMiB_IgnoresColumnsAfterTheMemory()
    {
        Assert.True(NvidiaSmiOutputParser.TryGetProcessUsedMiB("2378147, 1339, ffmpeg\n", 2378147, out var usedMiB));
        Assert.Equal(1339, usedMiB);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2378147, [N/A]")]
    [InlineData("2378147, -1")]
    [InlineData("other, 1339")]
    public void TryGetProcessUsedMiB_ReturnsFalseForUnusableOutput(string? output)
    {
        Assert.False(NvidiaSmiOutputParser.TryGetProcessUsedMiB(output, 2378147, out var usedMiB));
        Assert.Equal(0, usedMiB);
    }
}
