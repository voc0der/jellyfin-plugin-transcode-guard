using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Lets the GPU guard reorder the codecs a player accepts, at the request that starts its stream.
/// </summary>
/// <remarks>
/// Only the master playlist is touched. Jellyfin copies its query into every URL below it, so the
/// stream keeps one codec for as long as it plays. A resource filter runs after authorization and
/// before the query is bound to the action's parameters.
/// </remarks>
public sealed class OverflowCodecFilter : IAsyncResourceFilter
{
    private const string CodecParameter = "VideoCodec";

    private readonly GpuResourceGuard _guard;
    private readonly ILogger<OverflowCodecFilter> _logger;

    public OverflowCodecFilter(GpuResourceGuard guard, ILogger<OverflowCodecFilter> logger)
    {
        _guard = guard;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var request = context.HttpContext.Request;
        if (request.Path.Value?.EndsWith("/master.m3u8", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                await ReorderCodecsAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The playlist is worth more than the codec. A request that was cancelled says so itself.
                _logger.LogError(ex, "Choosing a codec for the overflow GPUs failed; leaving the player's own order");
            }
        }

        await next().ConfigureAwait(false);
    }

    private async Task ReorderCodecsAsync(HttpRequest request)
    {
        var codecs = request.Query[CodecParameter].ToString();
        if (await _guard.PreferOverflowCodecsAsync(codecs, request.HttpContext.RequestAborted).ConfigureAwait(false) is not { } preferred)
        {
            return;
        }

        var query = QueryHelpers.ParseQuery(request.QueryString.Value);
        query[CodecParameter] = preferred;

        // Jellyfin replaces ASP.NET's query feature with one that does not follow the query string.
        request.QueryString = QueryString.Create(query);
        request.Query = new QueryCollection(query);
    }
}
