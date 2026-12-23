using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.TranscodeGuard.Limits;
using Jellyfin.Plugin.TranscodeGuard.Models;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TranscodeGuard.Api;

/// <summary>
/// Lets the settings page show and reset the counts behind the transcode limit. Nothing is counted
/// or stored for this: it reads what the login nag already keeps, and only when asked.
/// </summary>
[ApiController]
[Route("TranscodeGuard/TranscodeCounts")]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TranscodeCountsController : ControllerBase
{
    private readonly TranscodeLimitGuard _guard;

    public TranscodeCountsController(TranscodeLimitGuard guard)
    {
        _guard = guard;
    }

    [HttpGet]
    public Task<TranscodeCounts> GetCounts() => _guard.GetCountsAsync();

    [HttpPost("Reset")]
    public Task<TranscodeCounts> ResetCounts([FromBody] Guid[] userIds) => _guard.ResetCountsAsync(userIds);
}
