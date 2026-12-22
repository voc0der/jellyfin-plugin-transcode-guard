using System.Linq;
using Jellyfin.Plugin.TranscodeGuard.Data;
using Jellyfin.Plugin.TranscodeGuard.Gpu;
using Jellyfin.Plugin.TranscodeGuard.Messaging;
using Jellyfin.Plugin.TranscodeGuard.Models;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

/// <summary>
/// A canned free-VRAM reading, plus a count of how often it was asked for.
/// </summary>
internal sealed class FakeGpuMemoryProvider : IGpuMemoryProvider
{
    private readonly GpuMemoryQueryResult _result;

    public FakeGpuMemoryProvider(GpuMemoryQueryResult result)
    {
        _result = result;
    }

    public int QueryCount { get; private set; }

    public int? LastGpuIndex { get; private set; }

    public Task<GpuMemoryQueryResult> GetFreeMemoryAsync(
        int gpuIndex,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        QueryCount++;
        LastGpuIndex = gpuIndex;
        return Task.FromResult(_result);
    }

    public static FakeGpuMemoryProvider WithFreeMiB(int freeMiB)
        => new(GpuMemoryQueryResult.FromFreeMiB(freeMiB));

    public static FakeGpuMemoryProvider Failing(string reason)
        => new(GpuMemoryQueryResult.Failed(reason));
}

/// <summary>
/// Records the messages the guard tries to deliver and to which session.
/// </summary>
internal sealed class RecordingClientMessageService : IClientMessageService
{
    private readonly Dictionary<string, SessionInfo> _sessionsByDeviceId = new(StringComparer.Ordinal);

    public List<(SessionInfo Session, MessageCommand Command, bool UseStickyMessages)> SentMessages { get; } = new();

    public List<IReadOnlyDictionary<string, string>?> SentExtraArguments { get; } = new();

    public void AddSession(SessionInfo session)
    {
        _sessionsByDeviceId[session.DeviceId] = session;
    }

    public void RemoveSession(SessionInfo session) => _sessionsByDeviceId.Remove(session.DeviceId);

    public SessionInfo? ResolveSession(string? deviceId, Guid userId, Guid itemId)
    {
        if (deviceId == null)
        {
            return null;
        }

        return _sessionsByDeviceId.TryGetValue(deviceId, out var session) ? session : null;
    }

    public void CancelPendingMessages(SessionInfo session, string? context = null)
    {
    }

    public Task<bool> SendMessageAsync(
        SessionInfo session,
        MessageCommand command,
        bool useStickyMessages,
        string context,
        string detail,
        bool enableLogging,
        ILogger logger,
        CancellationToken cancellationToken)
        => SendMessageAsync(session, command, null, useStickyMessages, context, detail, enableLogging, logger, cancellationToken);

    public Task<bool> SendMessageAsync(
        SessionInfo session,
        MessageCommand command,
        IReadOnlyDictionary<string, string>? extraArguments,
        bool useStickyMessages,
        string context,
        string detail,
        bool enableLogging,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        SentMessages.Add((session, command, useStickyMessages));
        SentExtraArguments.Add(extraArguments);
        return Task.FromResult(true);
    }
}

/// <summary>
/// Returns a scripted sequence of readings, one per call, so concurrent admissions can be shown
/// to each take their own reading rather than sharing one.
/// </summary>
internal sealed class SequencedGpuMemoryProvider : IGpuMemoryProvider
{
    private readonly Queue<GpuMemoryQueryResult> _readings;
    private readonly GpuMemoryQueryResult _exhausted;

    public SequencedGpuMemoryProvider(params int[] freeMiBReadings)
        : this(freeMiBReadings.Select(freeMiB => GpuMemoryQueryResult.FromFreeMiB(freeMiB)).ToArray())
    {
    }

    public SequencedGpuMemoryProvider(params GpuMemoryQueryResult[] readings)
    {
        _readings = new Queue<GpuMemoryQueryResult>(readings);
        _exhausted = GpuMemoryQueryResult.Failed("no scripted reading left");
    }

    public int QueryCount { get; private set; }

    public Task<GpuMemoryQueryResult> GetFreeMemoryAsync(
        int gpuIndex,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        QueryCount++;
        lock (_readings)
        {
            return Task.FromResult(_readings.Count > 0 ? _readings.Dequeue() : _exhausted);
        }
    }
}

/// <summary>
/// Holds the first GPU query open so a second admission can be started while it is in flight.
/// </summary>
internal sealed class BlockingFirstGpuMemoryProvider : IGpuMemoryProvider
{
    private readonly GpuMemoryQueryResult _result;
    private readonly TaskCompletionSource _firstQueryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _releaseFirstQuery = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _queryCount;

    public BlockingFirstGpuMemoryProvider(int freeMiB)
    {
        _result = GpuMemoryQueryResult.FromFreeMiB(freeMiB);
    }

    public int QueryCount => Volatile.Read(ref _queryCount);

    public Task FirstQueryStarted => _firstQueryStarted.Task;

    public void ReleaseFirstQuery() => _releaseFirstQuery.TrySetResult();

    public async Task<GpuMemoryQueryResult> GetFreeMemoryAsync(
        int gpuIndex,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var queryNumber = Interlocked.Increment(ref _queryCount);
        if (queryNumber == 1)
        {
            _firstQueryStarted.TrySetResult();
            await _releaseFirstQuery.Task.WaitAsync(cancellationToken);
        }

        return _result;
    }
}

internal sealed class ObservingGpuMemoryProvider : IGpuMemoryProvider, IGpuProcessMemoryProvider
{
    private readonly Queue<GpuMemoryQueryResult> _freeReadings;
    private readonly GpuProcessMemoryQueryResult _processReading;

    public ObservingGpuMemoryProvider(int processUsedMiB, params int[] freeMiBReadings)
    {
        _freeReadings = new Queue<GpuMemoryQueryResult>(
            freeMiBReadings.Select(freeMiB => GpuMemoryQueryResult.FromFreeMiB(freeMiB)));
        _processReading = GpuProcessMemoryQueryResult.FromUsedMiB(processUsedMiB);
    }

    public Task<GpuMemoryQueryResult> GetFreeMemoryAsync(
        int gpuIndex,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        lock (_freeReadings)
        {
            return Task.FromResult(_freeReadings.Dequeue());
        }
    }

    public Task<GpuProcessMemoryQueryResult> GetUsedMemoryAsync(
        int processId,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(_processReading);
    }
}

internal sealed class DelayedObservingGpuMemoryProvider : IGpuMemoryProvider, IGpuProcessMemoryProvider
{
    private readonly Queue<GpuMemoryQueryResult> _freeReadings;
    private readonly TaskCompletionSource _processQueryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _releaseProcessQuery = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DelayedObservingGpuMemoryProvider(params int[] freeMiBReadings)
    {
        _freeReadings = new Queue<GpuMemoryQueryResult>(
            freeMiBReadings.Select(freeMiB => GpuMemoryQueryResult.FromFreeMiB(freeMiB)));
    }

    public Task ProcessQueryStarted => _processQueryStarted.Task;

    public void ReleaseProcessQuery() => _releaseProcessQuery.TrySetResult();

    public Task<GpuMemoryQueryResult> GetFreeMemoryAsync(
        int gpuIndex,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        lock (_freeReadings)
        {
            return Task.FromResult(_freeReadings.Dequeue());
        }
    }

    public async Task<GpuProcessMemoryQueryResult> GetUsedMemoryAsync(
        int processId,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        _processQueryStarted.TrySetResult();
        await _releaseProcessQuery.Task.WaitAsync(cancellationToken);
        return GpuProcessMemoryQueryResult.FromUsedMiB(323);
    }
}

/// <summary>
/// A logger that violates the usual ILogger contract by throwing, used to prove diagnostic
/// infrastructure cannot change a GPU admission decision.
/// </summary>
internal sealed class ThrowingLogger<T> : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
        => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
        => throw new InvalidOperationException("logger failed");
}

/// <summary>
/// Keeps every formatted log entry so tests can assert on what an admin would see.
/// </summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
        => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
        => Entries.Add((logLevel, formatter(state, exception)));
}

/// <summary>
/// Fails the way Jellyfin's raw WebSocket send path can: with an exception
/// <see cref="ClientMessageService"/> does not catch.
/// </summary>
internal sealed class ThrowingClientMessageService : IClientMessageService
{
    private readonly SessionInfo _session;

    public ThrowingClientMessageService(SessionInfo session)
    {
        _session = session;
    }

    public SessionInfo? ResolveSession(string? deviceId, Guid userId, Guid itemId) => _session;

    public void CancelPendingMessages(SessionInfo session, string? context = null)
    {
    }

    public Task<bool> SendMessageAsync(
        SessionInfo session,
        MessageCommand command,
        bool useStickyMessages,
        string context,
        string detail,
        bool enableLogging,
        ILogger logger,
        CancellationToken cancellationToken)
        => throw new System.Net.WebSockets.WebSocketException("the remote party closed the connection");

    public Task<bool> SendMessageAsync(
        SessionInfo session,
        MessageCommand command,
        IReadOnlyDictionary<string, string>? extraArguments,
        bool useStickyMessages,
        string context,
        string detail,
        bool enableLogging,
        ILogger logger,
        CancellationToken cancellationToken)
        => throw new System.Net.WebSockets.WebSocketException("the remote party closed the connection");
}

internal sealed class ActiveSessionController : ISessionController
{
    public bool IsSessionActive => true;

    public bool SupportsMediaControl => true;

    public Task SendMessage<T>(
        SessionMessageType name,
        Guid messageId,
        T data,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
}

internal static class TestSessions
{
    /// <summary>
    /// Builds a SessionInfo good enough for selection and messaging assertions.
    /// </summary>
    /// <param name="id">Session ID.</param>
    /// <param name="deviceId">Device ID.</param>
    /// <param name="userId">Owning user.</param>
    /// <param name="userName">Display name for logs.</param>
    /// <returns>The session.</returns>
    internal static SessionInfo Create(string id, string deviceId, Guid userId, string userName = "tester")
    {
        return new SessionInfo(null!, NullLogger.Instance)
        {
            Id = id,
            DeviceId = deviceId,
            DeviceName = "device-" + id,
            UserId = userId,
            UserName = userName,
            Client = "Jellyfin Web"
        };
    }
}

/// <summary>
/// A real <see cref="TranscodeEventStore"/> over a throwaway directory, with a seeder that waits
/// for each fire-and-forget write to land before adding the next.
/// </summary>
internal sealed class TestEventStore : IDisposable
{
    private readonly string _rootPath = Path.Combine(
        Path.GetTempPath(),
        "transcode-guard-store",
        Guid.NewGuid().ToString("N"));

    public TestEventStore()
    {
        Directory.CreateDirectory(_rootPath);
        Store = new TranscodeEventStore(new TestApplicationPaths(_rootPath), NullLogger<TranscodeEventStore>.Instance);
    }

    public TranscodeEventStore Store { get; }

    public async Task SeedBadTranscodesAsync(
        Guid userId,
        int count,
        DateTime? timestamp = null,
        string client = "Jellyfin Web",
        bool isLiveTv = false)
    {
        for (var index = 0; index < count; index++)
        {
            var itemId = Guid.NewGuid().ToString("N");
            Store.AddEvent(new TranscodeEvent
            {
                UserId = userId.ToString(),
                UserName = "tester",
                ItemId = itemId,
                ItemName = "Movie",
                Timestamp = timestamp ?? DateTime.UtcNow.AddHours(-1),
                Reasons = TranscodeReason.VideoCodecNotSupported,
                Client = client,
                IsLiveTv = isLiveTv,
                Kind = NagEventKind.BadTranscode
            });

            await WaitForAsync(async () =>
            {
                var events = await Store.GetUserEventsAsync(userId.ToString(), 365);
                return events.Any(storedEvent => storedEvent.ItemId == itemId);
            });
        }
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("The event store did not reach the expected state.");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootPath))
            {
                Directory.Delete(_rootPath, recursive: true);
            }
        }
        catch (IOException)
        {
            // A leftover temp directory is not a test failure.
        }
    }
}

/// <summary>
/// An overflow server whose GPUs are whatever the test says they are.
/// </summary>
internal sealed class FakeOverflowGpuReader(params OverflowGpuReading[] readings) : IOverflowGpuReader
{
    public IReadOnlyList<OverflowGpuReading> Readings { get; set; } = readings;

    public IReadOnlyList<string> MacAddresses { get; set; } = [];

    public Exception? Failure { get; set; }

    public int ReadCount { get; private set; }

    public string? LastAddress { get; private set; }

    public Task<OverflowServerReading> ReadAsync(
        string address,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadCount++;
        LastAddress = address;
        return Failure == null
            ? Task.FromResult(new OverflowServerReading(Readings, MacAddresses))
            : Task.FromException<OverflowServerReading>(Failure);
    }
}

/// <summary>
/// Records who would have been woken.
/// </summary>
internal sealed class FakeWakeOnLan : IWakeOnLan
{
    public List<string> Woken { get; } = new();

    public Func<CancellationToken, Task<int>> Result { get; set; } = _ => Task.FromResult(1);

    public Task<int> SendAsync(string host, IReadOnlyList<string> macAddresses, CancellationToken cancellationToken)
    {
        Woken.Add(host + " " + string.Join(' ', macAddresses));
        return Result(cancellationToken);
    }
}

/// <summary>
/// An <see cref="OverflowServerStore"/> over a directory that goes away with the test.
/// </summary>
internal sealed class TestOverflowServerStore : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("transcode-guard-overflow-").FullName;

    public string DataFile => Path.Combine(new TestApplicationPaths(_root).DataPath, "plugins", "data", "TranscodeGuard", "overflow-servers.json");

    public ListLogger<OverflowServerStore> Logger { get; } = new();

    /// <summary>
    /// A store that has to read everything from disk, as after a restart.
    /// </summary>
    /// <returns>The store.</returns>
    public OverflowServerStore Open() => new(new TestApplicationPaths(_root), Logger);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

/// <summary>
/// Answers for every client, except those a test marks unusable.
/// </summary>
internal sealed class FakeOverflowClientProbe : IOverflowClientProbe
{
    public Dictionary<string, string> Unusable { get; } = new(StringComparer.Ordinal);

    public List<string> Asked { get; } = new();

    public Action OnAsked { get; set; } = () => { };

    public int LastTimeoutMilliseconds { get; private set; }

    public Task<string?> ExplainUnusableAsync(string clientPath, int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        Asked.Add(clientPath);
        OnAsked();
        LastTimeoutMilliseconds = timeoutMilliseconds;
        return Task.FromResult(Unusable.GetValueOrDefault(clientPath));
    }
}
