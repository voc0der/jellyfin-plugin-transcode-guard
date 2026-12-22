using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Gpu;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

public sealed class OverflowCodecFilterTests : IDisposable
{
    private const string Master = "/videos/1/master.m3u8";

    private readonly PluginConfiguration _config = new()
    {
        EnableGpuResourceGuard = true,
        EnableGpuOverflow = true,
        OverflowGpus = [new OverflowGpu { ClientPath = "/foip/ffmpeg", StatsAddress = "gpu.example:5051" }]
    };

    private readonly TestOverflowServerStore _store = new();
    private readonly ListLogger<GpuResourceGuard> _guardLogger = new();
    private readonly ListLogger<OverflowCodecFilter> _logger = new();

    public void Dispose() => _store.Dispose();

    private GpuResourceGuard Guard(IGpuMemoryProvider memory, bool withOverflow = true)
    {
        var servers = new OverflowServers(new FakeOverflowGpuReader(), new FakeWakeOnLan(), _store.Open(), NullLogger<OverflowServers>.Instance);
        var overflow = new GpuOverflow(servers, new FakeOverflowClientProbe(), new EncoderRoute(), NullLogger<GpuOverflow>.Instance);
        return new GpuResourceGuard(memory, new RecordingClientMessageService(), _guardLogger, () => _config, withOverflow ? overflow : null);
    }

    private async Task<HttpRequest> RunAsync(GpuResourceGuard guard, string query, string path = Master)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);

        // Jellyfin's own query feature keeps what it read first, whatever happens to the query string.
        context.Features.Set<IQueryFeature>(new QueryFeature(context.Request.Query));
        var executing = new ResourceExecutingContext(new ActionContext(context, new RouteData(), new ActionDescriptor()), [], []);
        var continued = false;

        await new OverflowCodecFilter(guard, _logger).OnResourceExecutionAsync(executing, () =>
        {
            continued = true;
            return Task.FromResult(new ResourceExecutedContext(executing, []));
        });

        Assert.True(continued);
        return context.Request;
    }

    // Jellyfin binds its parameters from the query, and copies the query string into the playlist.
    [Fact]
    public async Task AStreamThatStartsWhileTheGpuIsFullGetsACodecAnOverflowGpuTakes()
    {
        var request = await RunAsync(Guard(FakeGpuMemoryProvider.WithFreeMiB(1407)), "?videoCodec=av1,hevc,h264&av1-profile=main&Tag=a%26b");

        Assert.Equal("hevc,h264,av1", request.Query["VideoCodec"]);
        var copied = new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.QueryString.Value));
        Assert.Equal(["hevc,h264,av1", "main", "a&b"], new[] { "VideoCodec", "av1-profile", "Tag" }.Select(name => copied[name].ToString()));
        Assert.Contains(_guardLogger.Entries, entry => entry.Message.Contains("preferring hevc over av1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AGpuThatReachedItsVramLimitCountsAsFull()
    {
        _config.GpuMemoryLimitMiB = 15000;
        var memory = new FakeGpuMemoryProvider(GpuMemoryQueryResult.FromFreeMiB(6175, 14300));

        var request = await RunAsync(Guard(memory), "?VideoCodec=av1,hevc");

        Assert.Equal("hevc,av1", request.Query["VideoCodec"]);
    }

    [Theory]
    [InlineData(1408, "av1,hevc", Master)]
    [InlineData(100, "av1,hevc", "/videos/1/main.m3u8")]
    [InlineData(100, "hevc,av1", Master)]
    [InlineData(100, "av1", Master)]
    public async Task OtherwiseTheStreamIsLeftAlone(int freeMiB, string codecs, string path)
    {
        var query = "?VideoCodec=" + codecs;

        var request = await RunAsync(Guard(FakeGpuMemoryProvider.WithFreeMiB(freeMiB)), query, path);

        Assert.Equal(query, request.QueryString.Value);
        Assert.Equal(codecs, request.Query["VideoCodec"]);
        Assert.Equal(codecs == "av1", _guardLogger.Entries.Any(entry => entry.Message.EndsWith("the codecs this player accepts: av1", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithoutTheGuardOrAnOverflowTheGpuIsNotAsked(bool guardEnabled, bool withOverflow)
    {
        _config.EnableGpuResourceGuard = guardEnabled;
        var memory = FakeGpuMemoryProvider.WithFreeMiB(100);

        Assert.Null(await Guard(memory, withOverflow).PreferOverflowCodecsAsync("av1,hevc", CancellationToken.None));
        Assert.Equal(0, memory.QueryCount);
    }

    // Choosing a codec must never cost anyone their playlist.
    [Fact]
    public async Task AFailureLeavesTheStreamAlone()
    {
        var request = await RunAsync(Guard(new FailingGpuMemoryProvider()), "?VideoCodec=av1,hevc");

        Assert.Equal("av1,hevc", request.Query["VideoCodec"]);
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public void TheFilterIsAddedToJellyfinsRequests()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, null!);

        using var provider = services.BuildServiceProvider();
        var filter = Assert.IsType<ServiceFilterAttribute>(Assert.Single(provider.GetRequiredService<IOptions<MvcOptions>>().Value.Filters));

        Assert.Equal(typeof(OverflowCodecFilter), filter.ServiceType);
    }

    private sealed class FailingGpuMemoryProvider : IGpuMemoryProvider
    {
        public Task<GpuMemoryQueryResult> GetFreeMemoryAsync(int gpuIndex, int timeoutMilliseconds, CancellationToken cancellationToken)
            => throw new InvalidOperationException("boom");

        public Task<GpuProcessMemoryQueryResult> GetProcessMemoryAsync(int processId, int timeoutMilliseconds, CancellationToken cancellationToken)
            => throw new InvalidOperationException("boom");
    }
}
