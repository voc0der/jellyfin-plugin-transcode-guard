using System;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.TranscodeGuard.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    private static readonly string[] DefaultAlertReasons =
    {
        nameof(TranscodeReason.ContainerNotSupported),
        nameof(TranscodeReason.VideoCodecNotSupported),
        nameof(TranscodeReason.AudioCodecNotSupported),
        nameof(TranscodeReason.SubtitleCodecNotSupported),
        nameof(TranscodeReason.VideoProfileNotSupported),
        nameof(TranscodeReason.VideoLevelNotSupported),
        nameof(TranscodeReason.VideoResolutionNotSupported),
        nameof(TranscodeReason.VideoBitDepthNotSupported),
        nameof(TranscodeReason.VideoFramerateNotSupported),
        nameof(TranscodeReason.RefFramesNotSupported),
        nameof(TranscodeReason.AnamorphicVideoNotSupported),
        nameof(TranscodeReason.InterlacedVideoNotSupported),
        nameof(TranscodeReason.AudioChannelsNotSupported),
        nameof(TranscodeReason.AudioProfileNotSupported),
        nameof(TranscodeReason.AudioSampleRateNotSupported),
        nameof(TranscodeReason.SecondaryAudioNotSupported),
        nameof(TranscodeReason.VideoRangeTypeNotSupported),
        nameof(TranscodeReason.DirectPlayError)
    };

    public static string[] GetDefaultAlertTranscodeReasons()
    {
        return (string[])DefaultAlertReasons.Clone();
    }

    public string NagHeader { get; set; } = "Transcoding Detected";

    public string NagMessage { get; set; } = "Your client is transcoding because it doesn't support the video format. Consider using a client that supports direct play (like mpv, VLC, or Jellyfin Media Player) to reduce server load and improve quality!";

    public bool UseStickyPlaybackMessages { get; set; } = false;

    public int MessageTimeoutMs { get; set; } = 10000;

    public bool EnableLogging { get; set; } = true;

    public int DelaySeconds { get; set; } = 5;

    public bool EnableLoginNag { get; set; } = true;

    public int LoginNagThreshold { get; set; } = 5;

    public bool ExcludeLiveTv { get; set; } = false;

    public string LoginNagTimeWindow { get; set; } = "Week";

    public string LoginNagHeader { get; set; } = "Transcoding Alert";

    public string LoginNagMessage { get; set; } = "You've transcoded {{transcodes}} videos in the last {{timewindow}} due to unsupported formats. Consider switching to mpv, VLC, or Jellyfin Media Player to improve quality and reduce server load!";

    public bool UseStickyLoginNagMessages { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether a user who is over
    /// <see cref="TranscodeLimitThreshold"/> has further transcodes refused instead of only being
    /// nagged. Defaults to off so upgrading the plugin cannot start failing anyone's playback.
    /// </summary>
    public bool EnableTranscodeLimit { get; set; } = false;

    /// <summary>
    /// Gets or sets how many counted transcodes a user may accumulate in
    /// <see cref="LoginNagTimeWindow"/> before the next one is refused. Counted the same way the
    /// login nag counts, so this is normally set higher than <see cref="LoginNagThreshold"/>.
    /// A value below 1 disables the refusal rather than blocking everything.
    /// </summary>
    public int TranscodeLimitThreshold { get; set; } = 10;

    /// <summary>
    /// Gets or sets the popup title shown to a client whose transcode was refused for being
    /// over the limit.
    /// </summary>
    public string TranscodeLimitHeader { get; set; } = "Transcode limit reached";

    /// <summary>
    /// Gets or sets the popup body shown to a client whose transcode was refused for being over
    /// the limit. Supports <c>{{transcodes}}</c>, <c>{{timewindow}}</c>, and <c>{{limit}}</c>.
    /// </summary>
    public string TranscodeLimitMessage { get; set; } = "You've transcoded {{transcodes}} videos in the last {{timewindow}} due to unsupported formats, which is over this server's limit of {{limit}}. Switch to a client that can direct play (mpv, VLC, or Jellyfin Media Player) to keep watching.";

    /// <summary>
    /// Gets or sets the server video file to play as the entire queue after a transcode limit refusal.
    /// An empty path uses the blocked message.
    /// </summary>
    public string TranscodeLimitClipPath { get; set; } = string.Empty;

    public bool UseStickyTranscodeLimitMessages { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether the number of video transcodes one user can run at
    /// the same time is capped. Defaults to off so upgrading the plugin cannot start failing
    /// anyone's playback, and even when on nothing is capped until a maximum is set.
    /// </summary>
    public bool EnableConcurrentTranscodeLimit { get; set; } = false;

    /// <summary>
    /// Gets or sets how many video transcodes every user may run at once, counted per device.
    /// A value below 1 means no global maximum. A user's own entry in
    /// <see cref="UserConcurrentTranscodeLimits"/> wins over this, higher or lower.
    /// </summary>
    public int MaxConcurrentTranscodes { get; set; } = 0;

    /// <summary>
    /// Gets or sets the per-user maximums. A user without an entry, or with one below 1, falls
    /// back to <see cref="MaxConcurrentTranscodes"/>.
    /// </summary>
    public UserConcurrentTranscodeLimit[] UserConcurrentTranscodeLimits { get; set; } = Array.Empty<UserConcurrentTranscodeLimit>();

    /// <summary>
    /// Gets or sets the popup title shown to a client whose transcode was refused for being one
    /// too many at once.
    /// </summary>
    public string ConcurrentTranscodeLimitHeader { get; set; } = "Too many transcodes at once";

    /// <summary>
    /// Gets or sets the popup body shown to a client whose transcode was refused for being one too
    /// many at once. Supports <c>{{active}}</c> and <c>{{limit}}</c>.
    /// </summary>
    public string ConcurrentTranscodeLimitMessage { get; set; } = "You're already transcoding {{active}} video(s) on other devices, and this server allows {{limit}} at a time. Stop one, or switch to a client that can direct play (mpv, VLC, or Jellyfin Media Player), to watch this.";

    public bool UseStickyConcurrentTranscodeLimitMessages { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether Jellyfin Web browser sessions get the install
    /// warning modal on top of the playback nag. Needs the JavaScript Injector plugin; without it
    /// browsers keep getting the normal popup. Off by default so upgrading changes nothing.
    /// </summary>
    public bool EnableBrowserInstallNag { get; set; } = false;

    /// <summary>
    /// Gets or sets the link behind the modal's install button. Only absolute http and https URLs
    /// are used; anything else leaves the button out rather than rendering a broken or unsafe link.
    /// </summary>
    public string BrowserInstallUrl { get; set; } = string.Empty;

    public string BrowserNagTitle { get; set; } = "Transcoding detected";

    public string BrowserNagMessage { get; set; } = "Your browser is causing this stream to be transcoded. For improved playback, install the recommended client.";

    /// <summary>
    /// Gets or sets how insistent the warning is: Subtle, Friendly, Standard or Aggressive.
    /// Anything else counts as Standard.
    /// </summary>
    public string BrowserNagStyle { get; set; } = "Standard";

    /// <summary>
    /// Gets or sets where on the screen the warning is placed: Center, or an edge or corner such as
    /// CenterLeft or BottomRight. Anything else counts as Center.
    /// </summary>
    public string BrowserNagPosition { get; set; } = "Center";

    /// <summary>
    /// Gets or sets how long the modal stays up before closing itself, clamped to 5-180 seconds.
    /// </summary>
    public int BrowserNagAutoCloseSeconds { get; set; } = 60;

    /// <summary>
    /// Gets or sets a value indicating whether Jellyfin Web selects the viewer's own MPV Shim as the
    /// cast device when both have the same address. Needs the JavaScript Injector plugin, and does
    /// not depend on the install warning. Off by default so upgrading changes nothing.
    /// </summary>
    public bool EnableMpvShimAutoSelect { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether videos from <see cref="PrerollFolder"/> are offered
    /// as intros before playback. Off by default so upgrading the plugin changes nothing.
    /// </summary>
    public bool EnablePrerolls { get; set; } = false;

    /// <summary>
    /// Gets or sets the server folder the pre-rolls are read from. Files play in file-name order,
    /// and the folder is re-read on every playback, so added or removed files take effect at once.
    /// </summary>
    public string PrerollFolder { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the chance, 0-100, that a playback gets pre-rolls at all.
    /// </summary>
    public int PrerollChancePercent { get; set; } = 100;

    /// <summary>
    /// Gets or sets how many times one session gets pre-rolls. Below 1 means no limit.
    /// </summary>
    public int PrerollSessionLimit { get; set; } = 1;

    /// <summary>
    /// Gets or sets a value indicating whether a pre-roll stops playing for a user once they have
    /// seen it, meaning they started it at least once.
    /// </summary>
    public bool PrerollOncePerUser { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether every eligible pre-roll plays back to back, in
    /// file-name order, instead of just one.
    /// </summary>
    public bool PrerollPlayAll { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether the pre-roll is picked at random (or, with
    /// <see cref="PrerollPlayAll"/>, the order is shuffled) instead of following file-name order.
    /// </summary>
    public bool PrerollRandom { get; set; } = false;

    public string[] PrerollIncludedClientPatterns { get; set; } = Array.Empty<string>();

    public string[] PrerollExcludedClientPatterns { get; set; } = Array.Empty<string>();

    public string[] PrerollExcludedUserIds { get; set; } = Array.Empty<string>();

    public string[] AlertTranscodeReasons { get; set; } = GetDefaultAlertTranscodeReasons();

    public ReasonMessageOverride[] ReasonMessageOverrides { get; set; } = Array.Empty<ReasonMessageOverride>();

    /// <summary>
    /// Gets or sets a value indicating whether a bitrate reason's override message is used only when
    /// no other selected reason is active. Off by default, so the first override in the reason list
    /// still wins, bitrate or not.
    /// </summary>
    public bool BitrateOverridesOnlyWhenAlone { get; set; } = false;

    public string[] IncludedClientPatterns { get; set; } = Array.Empty<string>();

    public string[] ExcludedClientPatterns { get; set; } = Array.Empty<string>();

    public string[] ExcludedUserIds { get; set; } = Array.Empty<string>();

    public bool EnableMotd { get; set; } = false;

    public string MotdHeader { get; set; } = "Message of the Day";

    public string MotdMessage { get; set; } = "Welcome back! Check the announcements channel for server news and planned maintenance.";

    public bool UseStickyMotdMessages { get; set; } = false;

    public string[] MotdExcludedUserIds { get; set; } = Array.Empty<string>();

    public string[] MotdIncludedClientPatterns { get; set; } = Array.Empty<string>();

    public string[] MotdExcludedClientPatterns { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Gets or sets a value indicating whether GPU-backed video transcodes are refused when free VRAM is low.
    /// Defaults to off so upgrading the plugin cannot change playback behaviour on its own.
    /// </summary>
    public bool EnableGpuResourceGuard { get; set; } = false;

    /// <summary>
    /// Gets or sets the fallback zero-based NVIDIA GPU index. An explicit FFmpeg selection wins.
    /// </summary>
    public int GpuIndex { get; set; } = 0;

    /// <summary>
    /// Gets or sets how much of the GPU's memory may be in use, in MiB, for a transcode to start.
    /// Everything on the GPU counts. 0 means all the memory it has.
    /// </summary>
    public int GpuMemoryLimitMiB { get; set; } = 0;

    /// <summary>
    /// Gets or sets how long the nvidia-smi query may run before it is abandoned.
    /// </summary>
    public int GpuCheckTimeoutMilliseconds { get; set; } = 1000;

    /// <summary>
    /// Gets or sets an explicit nvidia-smi path. Empty means resolve "nvidia-smi" from PATH.
    /// </summary>
    public string NvidiaSmiPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the popup title shown to a client whose transcode was refused.
    /// </summary>
    public string GpuGuardDeniedHeader { get; set; } = "Transcoding unavailable";

    /// <summary>
    /// Gets or sets the popup body shown to a client whose transcode was refused.
    /// Deliberately free of VRAM figures, encoder names, and other server-side detail.
    /// </summary>
    public string GpuGuardDeniedMessage { get; set; } = "GPU resources are currently busy. Please try again later or use Direct Play.";

    public bool UseStickyGpuGuardMessages { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether a transcode the GPU guard would refuse is offered to
    /// <see cref="OverflowGpus"/> first. Needs the GPU guard: without it nothing is ever refused.
    /// </summary>
    public bool EnableGpuOverflow { get; set; } = false;

    /// <summary>
    /// Gets or sets the GPUs of another server that can take those transcodes. The one running
    /// the fewest takes the next, and the first listed of equals.
    /// </summary>
    public OverflowGpu[] OverflowGpus { get; set; } = Array.Empty<OverflowGpu>();

    /// <summary>
    /// Gets or sets a value indicating whether an overflow server that does not answer is sent a
    /// Wake-on-LAN packet. Needs its MAC address, entered on the GPU or reported by the server.
    /// </summary>
    public bool WakeOverflowServers { get; set; } = true;

    /// <summary>
    /// Gets or sets the popup title shown instead of <see cref="GpuGuardDeniedHeader"/> while an
    /// overflow server that could take the transcode is waking.
    /// </summary>
    public string OverflowWakingHeader { get; set; } = "Almost ready";

    /// <summary>
    /// Gets or sets the popup body shown instead of <see cref="GpuGuardDeniedMessage"/> while an
    /// overflow server that could take the transcode is waking.
    /// </summary>
    public string OverflowWakingMessage { get; set; } = "Additional resources are waking up for this video. Please try it again in a minute.";

    /// <summary>
    /// Gets or sets the title of the popup sent after the waking one, once an overflow GPU can take
    /// the transcode.
    /// </summary>
    public string OverflowReadyHeader { get; set; } = "Ready to play";

    /// <summary>
    /// Gets or sets the body of the popup sent after the waking one, once an overflow GPU can take
    /// the transcode.
    /// </summary>
    public string OverflowReadyMessage { get; set; } = "The additional resources are awake. You can play the video now.";

    /// <summary>
    /// Gets or sets the title of the popup sent after the waking one, when no overflow GPU could take
    /// the transcode within three minutes.
    /// </summary>
    public string OverflowFailedHeader { get; set; } = "Not available";

    /// <summary>
    /// Gets or sets the body of the popup sent after the waking one, when no overflow GPU could take
    /// the transcode within three minutes.
    /// </summary>
    public string OverflowFailedMessage { get; set; } = "The additional resources did not wake up in time. Please try again later or use Direct Play.";

    /// <summary>
    /// Gets or sets a value indicating whether transcodes left paused past
    /// <see cref="PausedTranscodeTimeoutMinutes"/> are stopped. Defaults to off so upgrading the
    /// plugin cannot start ending anyone's playback on its own.
    /// </summary>
    public bool EnablePausedTranscodeReaper { get; set; } = false;

    /// <summary>
    /// Gets or sets how many minutes a transcode may stay paused before it is stopped.
    /// </summary>
    public int PausedTranscodeTimeoutMinutes { get; set; } = 25;

    /// <summary>
    /// Gets or sets how many minutes before the deadline the warning is sent. 0 sends no warning.
    /// </summary>
    public int PausedTranscodeWarningMinutes { get; set; } = 2;

    /// <summary>
    /// Gets or sets the popup title shown before a paused transcode is stopped.
    /// </summary>
    public string PausedTranscodeWarningHeader { get; set; } = "Still there?";

    /// <summary>
    /// Gets or sets the popup body shown before a paused transcode is stopped.
    /// Supports <c>{{minutes}}</c>.
    /// </summary>
    public string PausedTranscodeWarningMessage { get; set; } = "Your paused video will be stopped in {{minutes}} minute(s) to free up server resources. Press play to keep watching.";

    public bool UseStickyPausedTranscodeMessages { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether paused direct play is stopped on the same timeout.
    /// Off by default: direct play holds an open file handle and a stream slot rather than VRAM or
    /// an encoder session, and a client that ignores the stop cannot be ended server-side.
    /// </summary>
    public bool ReapPausedDirectPlay { get; set; } = false;

    /// <summary>
    /// Gets or sets the users whose paused transcodes are left alone. Separate from every other
    /// exclusion list.
    /// </summary>
    public string[] PausedTranscodeExcludedUserIds { get; set; } = Array.Empty<string>();
}

public class ReasonMessageOverride
{
    public string ReasonName { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// One GPU of another server, reached through an ffmpeg-over-ip client.
/// </summary>
public class OverflowGpu
{
    /// <summary>
    /// Gets or sets the name used in the log.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the ffmpeg-over-ip client to launch instead of FFmpeg. Its own configuration,
    /// next to it, says which server and GPU it leads to, so every GPU needs a copy of its own.
    /// </summary>
    public string ClientPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets where that server reports its GPUs, as host:port.
    /// </summary>
    public string StatsAddress { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the GPU's index in that report.
    /// </summary>
    public int GpuIndex { get; set; } = 0;

    /// <summary>
    /// Gets or sets how many transcodes the GPU may run at once. An encoder runs out of speed well
    /// before its memory is full, and then every stream on it stutters.
    /// </summary>
    public int MaxTranscodes { get; set; } = 3;

    /// <summary>
    /// Gets or sets the MAC address of the network card that wakes this GPU's server. When empty, the
    /// ones the server reported while it was awake are used.
    /// </summary>
    public string MacAddress { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets where the Wake-on-LAN packet is sent, when not to the server's own address. Needed
    /// when the network card that wakes the server is not the one it is reached through.
    /// </summary>
    public string WakeAddress { get; set; } = string.Empty;

    /// Gets or sets a value indicating whether transcodes to H.264 may go to this GPU.
    /// </summary>
    public bool AllowH264 { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether transcodes to HEVC may go to this GPU.
    /// </summary>
    public bool AllowHevc { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether transcodes to and from AV1 may go to this GPU. Off by
    /// default: NVIDIA cards encode it from the RTX 40 series on.
    /// </summary>
    public bool AllowAv1 { get; set; } = false;
}

public class UserConcurrentTranscodeLimit
{
    public string UserId { get; set; } = string.Empty;

    public int MaxTranscodes { get; set; }
}
