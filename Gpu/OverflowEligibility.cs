using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TranscodeGuard.Configuration;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Decides whether an FFmpeg command built for this server's GPU can run unchanged on another one.
/// </summary>
/// <remarks>
/// Jellyfin builds one command for one encoder, and that command is not rewritten. The settings say
/// which codecs a GPU takes. Beyond those, what any NVENC GPU from Pascal on can do is allowed, and
/// everything else stays here: a job sent to a GPU that cannot run it fails in front of the viewer,
/// where a refusal would have told them why.
/// </remarks>
internal static class OverflowEligibility
{
    private static readonly string[] KnownCodecs = ["av1", "hevc", "h265", "h264", "vp9", "vp8"];

    /// <summary>
    /// Explains why a transcode has to stay on this server.
    /// </summary>
    /// <param name="request">The pending transcode.</param>
    /// <param name="gpu">The GPU it would go to.</param>
    /// <returns>The reason, or null when it can run there.</returns>
    internal static string? ExplainIneligible(GpuTranscodeRequest request, OverflowGpu gpu)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(gpu);

        var arguments = request.CommandLineArguments ?? string.Empty;
        var features = NvidiaTranscodeDetector.Analyze(arguments);

        // The command names its GPU by index, and each overflow GPU is the only one its
        // ffmpeg-over-ip server can see, so it is always index 0 there.
        if (features.HasConflictingGpuIndices || features.GpuIndex > 0)
        {
            return "the command selects a GPU other than index 0";
        }

        // Every NVENC GPU that encodes AV1 also decodes it.
        if (!gpu.AllowAv1 && string.Equals(request.SourceCodec, "av1", StringComparison.OrdinalIgnoreCase))
        {
            return "the source is AV1";
        }

        var pixelFormat = request.SourcePixelFormat ?? string.Empty;
        if (pixelFormat.Contains("422", StringComparison.Ordinal)
            || pixelFormat.Contains("444", StringComparison.Ordinal))
        {
            return "the source is " + pixelFormat;
        }

        return ExplainIneligible(NvidiaTranscodeDetector.Tokenize(arguments), gpu);
    }

    /// <summary>
    /// Returns true when the settings let a GPU take transcodes to a codec.
    /// </summary>
    /// <param name="gpu">The GPU.</param>
    /// <param name="codec">The codec, as Jellyfin and players name it.</param>
    /// <returns>True when it may go there.</returns>
    internal static bool Allows(OverflowGpu gpu, string codec)
        => codec.ToUpperInvariant() switch
        {
            "H264" => gpu.AllowH264,
            "HEVC" or "H265" => gpu.AllowHevc,
            "AV1" => gpu.AllowAv1,
            _ => false
        };

    /// <summary>
    /// Names the codecs a player sent, for the log. Only known names get there: the rest is whatever
    /// the request contained, and could pass for log lines of its own.
    /// </summary>
    /// <param name="codecs">The codecs, as the player sent them.</param>
    /// <returns>The known ones, separated by commas.</returns>
    internal static string Describe(params string[] codecs)
    {
        var known = KnownCodecs.Where(name => codecs.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray();
        return known.Length == 0 ? "unknown codecs" : string.Join(", ", known);
    }

    private static string? ExplainIneligible(List<string> tokens, OverflowGpu gpu)
    {
        var hasEncoder = false;
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            var value = tokens[i + 1];

            if (tokens[i] == "-i")
            {
                // ffmpeg-over-ip carries files back to this server. Anything else is opened from
                // the other one, where Jellyfin's own addresses and credentials may mean nothing.
                if (!IsLocalFile(value))
                {
                    return "the input is not a file on this server";
                }
            }
            else if (NvidiaTranscodeDetector.IsVideoCodecFlag(tokens[i])
                && !value.EndsWith("_cuvid", StringComparison.OrdinalIgnoreCase))
            {
                const string EncoderSuffix = "_nvenc";
                if (!value.EndsWith(EncoderSuffix, StringComparison.OrdinalIgnoreCase)
                    || !Allows(gpu, value[..^EncoderSuffix.Length]))
                {
                    return "the video codec is " + value;
                }

                hasEncoder = true;
            }
        }

        return hasEncoder ? null : "the command names no video encoder";
    }

    private static bool IsLocalFile(string input)
        => input.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || input.StartsWith('/');
}
