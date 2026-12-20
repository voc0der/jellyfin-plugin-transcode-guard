using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.TranscodeGuard.Gpu;

/// <summary>
/// Lets one FFmpeg launch run a different executable from the rest of the server.
/// </summary>
/// <remarks>
/// Jellyfin has one encoder path for everything, and its transcode manager reads that path from
/// <see cref="IMediaEncoder"/> as it starts each process. The manager is given a forwarding encoder
/// whose path can be overridden for the current async flow only, so a routed launch, an ordinary
/// launch beside it, and everything else in Jellyfin each see the path meant for them.
/// </remarks>
public sealed class EncoderRoute
{
    private readonly AsyncLocal<string?> _encoderPath = new();

    /// <summary>
    /// Gets a value indicating whether Jellyfin's transcode manager reads its encoder path through
    /// this route. Until it does, a routed launch would quietly run on this server instead.
    /// </summary>
    internal bool IsInstalled { get; private set; }

    /// <summary>
    /// Wraps the encoder for a transcode manager of the given type.
    /// </summary>
    /// <param name="transcodeManagerType">Jellyfin's transcode manager implementation.</param>
    /// <param name="encoder">Jellyfin's encoder, or null when none is registered.</param>
    /// <returns>The encoder to construct the manager with, or null to construct it untouched.</returns>
    internal IMediaEncoder? TryWrap(Type transcodeManagerType, IMediaEncoder? encoder)
    {
        ArgumentNullException.ThrowIfNull(transcodeManagerType);

        // Handing a constructor an argument it does not take would stop Jellyfin from building its
        // manager at all, which would cost every transcode rather than only the routed ones.
        if (encoder == null
            || !transcodeManagerType.GetConstructors().Any(constructor => constructor.GetParameters()
                .Any(parameter => parameter.ParameterType == typeof(IMediaEncoder))))
        {
            return null;
        }

        var routed = DispatchProxy.Create(typeof(IMediaEncoder), typeof(RoutedMediaEncoder));
        ((RoutedMediaEncoder)routed).Initialize(encoder, () => _encoderPath.Value);
        IsInstalled = true;
        return (IMediaEncoder)routed;
    }

    /// <summary>
    /// Runs a launch with its encoder path overridden. The override ends with the launch, and is
    /// never visible to the caller.
    /// </summary>
    /// <typeparam name="T">What the launch returns.</typeparam>
    /// <param name="encoderPath">The executable this launch must use.</param>
    /// <param name="launch">The launch.</param>
    /// <returns>The launch's result.</returns>
    internal async Task<T> RunAsync<T>(string encoderPath, Func<Task<T>> launch)
    {
        ArgumentNullException.ThrowIfNull(launch);

        _encoderPath.Value = encoderPath;
        return await launch().ConfigureAwait(false);
    }
}

/// <summary>
/// Forwards every <see cref="IMediaEncoder"/> member to Jellyfin's encoder except the path of a
/// routed launch. A proxy rather than a hand-written class, so a member Jellyfin adds to the
/// interface is forwarded too instead of failing to load.
/// </summary>
internal class RoutedMediaEncoder : DispatchProxy
{
    private const string EncoderPathGetter = "get_" + nameof(IMediaEncoder.EncoderPath);

    private IMediaEncoder _inner = null!;
    private Func<string?> _encoderPath = null!;

    internal void Initialize(IMediaEncoder inner, Func<string?> encoderPath)
    {
        _inner = inner;
        _encoderPath = encoderPath;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);

        if (targetMethod.Name == EncoderPathGetter && _encoderPath() is { } routedPath)
        {
            return routedPath;
        }

        // DoNotWrapExceptions: callers catch the encoder's own exception types.
        return targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
    }
}
