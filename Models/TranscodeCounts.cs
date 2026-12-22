using System.Collections.Generic;

namespace Jellyfin.Plugin.TranscodeGuard.Models;

/// <summary>
/// What each user has toward the transcode limit.
/// </summary>
/// <param name="TimeWindow">The window they are counted over: week or month.</param>
/// <param name="Users">The users with at least one, the highest count first.</param>
public sealed record TranscodeCounts(string TimeWindow, IReadOnlyList<UserTranscodeCount> Users);

/// <summary>
/// One user's counted transcodes.
/// </summary>
/// <param name="UserId">Their Jellyfin user ID.</param>
/// <param name="UserName">Their name when they last transcoded.</param>
/// <param name="Count">How many count.</param>
public sealed record UserTranscodeCount(string UserId, string UserName, int Count);
