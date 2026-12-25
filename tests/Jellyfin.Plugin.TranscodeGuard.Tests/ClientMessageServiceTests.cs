using Jellyfin.Plugin.TranscodeGuard.Messaging;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

public class ClientMessageServiceTests
{
    private static readonly Guid AliceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid BobId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public void SelectSession_MatchesOnDeviceId()
    {
        var target = TestSessions.Create("session-2", "device-2", AliceId);
        var sessions = new List<SessionInfo>
        {
            TestSessions.Create("session-1", "device-1", AliceId),
            target
        };

        Assert.Same(target, ClientMessageService.SelectSession(sessions, "device-2", AliceId, Guid.Empty));
    }

    [Fact]
    public void SelectSession_KeepsParallelSessionsOfOneUserApart()
    {
        var first = TestSessions.Create("session-1", "device-1", AliceId);
        var second = TestSessions.Create("session-2", "device-2", AliceId);
        var sessions = new List<SessionInfo> { first, second };

        Assert.Same(first, ClientMessageService.SelectSession(sessions, "device-1", AliceId, Guid.Empty));
        Assert.Same(second, ClientMessageService.SelectSession(sessions, "device-2", AliceId, Guid.Empty));
    }

    [Fact]
    public void SelectSession_NarrowsASharedDeviceToTheRequestingUser()
    {
        var alice = TestSessions.Create("session-a", "shared-device", AliceId, "alice");
        var bob = TestSessions.Create("session-b", "shared-device", BobId, "bob");
        var sessions = new List<SessionInfo> { alice, bob };

        Assert.Same(bob, ClientMessageService.SelectSession(sessions, "shared-device", BobId, Guid.Empty));
    }

    [Fact]
    public void SelectSession_RefusesAStaleSessionBelongingToAnotherUser()
    {
        // The device's only live session is somebody else's sign-in. Messaging it would show
        // one user's refusal to another, so nothing is sent.
        var sessions = new List<SessionInfo> { TestSessions.Create("session-a", "device-1", AliceId, "alice") };

        Assert.Null(ClientMessageService.SelectSession(sessions, "device-1", BobId, Guid.Empty));
    }

    [Fact]
    public void SelectSession_MatchesOnDeviceIdWhenTheRequestHasNoUser()
    {
        var only = TestSessions.Create("session-a", "device-1", AliceId, "alice");
        var sessions = new List<SessionInfo> { only };

        Assert.Same(only, ClientMessageService.SelectSession(sessions, "device-1", Guid.Empty, Guid.Empty));
    }

    [Fact]
    public void SelectSession_ReturnsNullWhenTheDeviceIsUnknown()
    {
        var sessions = new List<SessionInfo> { TestSessions.Create("session-1", "device-1", AliceId) };

        Assert.Null(ClientMessageService.SelectSession(sessions, "device-9", AliceId, Guid.Empty));
    }

    [Fact]
    public void SelectSession_WithoutADeviceIdUsesAUniqueUserMatch()
    {
        var only = TestSessions.Create("session-1", "device-1", AliceId);
        var sessions = new List<SessionInfo> { only, TestSessions.Create("session-b", "device-b", BobId, "bob") };

        Assert.Same(only, ClientMessageService.SelectSession(sessions, null, AliceId, Guid.Empty));
    }

    [Fact]
    public void SelectSession_WithoutADeviceIdRefusesToGuessBetweenUserSessions()
    {
        var sessions = new List<SessionInfo>
        {
            TestSessions.Create("session-1", "device-1", AliceId),
            TestSessions.Create("session-2", "device-2", AliceId)
        };

        // Messaging either one could warn the wrong playback, so nothing is sent.
        Assert.Null(ClientMessageService.SelectSession(sessions, null, AliceId, Guid.Empty));
    }

    [Fact]
    public void SelectSession_WithoutADeviceIdOrUserReturnsNull()
    {
        var sessions = new List<SessionInfo> { TestSessions.Create("session-1", "device-1", AliceId) };

        Assert.Null(ClientMessageService.SelectSession(sessions, null, Guid.Empty, Guid.Empty));
    }

    [Fact]
    public void SelectSession_HandlesNoSessions()
    {
        Assert.Null(ClientMessageService.SelectSession(null, "device-1", AliceId, Guid.Empty));
        Assert.Null(ClientMessageService.SelectSession(new List<SessionInfo>(), "device-1", AliceId, Guid.Empty));
    }

    [Fact]
    public async Task SendMessageAsync_NormalMessageSendsOnceWithConfiguredTimeout()
    {
        var timeoutValues = new List<int>();
        var delays = new List<TimeSpan>();
        var session = ActiveSession();
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, command, _) =>
            {
                timeoutValues.Add(Convert.ToInt32(command.TimeoutMs));
                return Task.CompletedTask;
            },
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        var sent = await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 9750 },
            false,
            "test",
            "normal delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.True(sent);
        Assert.Equal(new[] { 9750 }, timeoutValues);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task SendMessageAsync_StickyMessageRefreshesTwiceWithoutBlockingInitialDelivery()
    {
        var timeoutValues = new List<int>();
        var scheduledDelays = new List<TimeSpan>();
        var threeSecondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sixSecondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothDelaysScheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSendCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdSendCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = ActiveSession();
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, command, _) =>
            {
                timeoutValues.Add(Convert.ToInt32(command.TimeoutMs));
                if (timeoutValues.Count == 2)
                {
                    secondSendCompleted.TrySetResult();
                }
                else if (timeoutValues.Count == 3)
                {
                    thirdSendCompleted.TrySetResult();
                }

                return Task.CompletedTask;
            },
            (delay, cancellationToken) =>
            {
                scheduledDelays.Add(delay);
                if (scheduledDelays.Count == 2)
                {
                    bothDelaysScheduled.TrySetResult();
                }

                return delay == TimeSpan.FromSeconds(3)
                    ? threeSecondGate.Task.WaitAsync(cancellationToken)
                    : sixSecondGate.Task.WaitAsync(cancellationToken);
            });

        var originalCommand = new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 };
        var initialSend = service.SendMessageAsync(
            session,
            originalCommand,
            true,
            "test",
            "sticky delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None);

        await bothDelaysScheduled.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        var sent = await initialSend.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.True(sent);
        Assert.Equal(new[] { 4000 }, timeoutValues);
        Assert.Equal(new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) }, scheduledDelays);
        Assert.Equal(15000, originalCommand.TimeoutMs);

        threeSecondGate.TrySetResult();
        await secondSendCompleted.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(2, timeoutValues.Count);
        Assert.False(thirdSendCompleted.Task.IsCompleted);

        sixSecondGate.TrySetResult();
        await thirdSendCompleted.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        await service.WaitForPendingMessagesAsync().WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        Assert.Equal(new[] { 4000, 4000, 4000 }, timeoutValues);
        Assert.Equal(10000, MessageDeliveryPolicy.GetEffectiveVisibilityDurationMs(true, 15000));
    }

    [Fact]
    public async Task SendMessageAsync_NewerMessageCancelsOlderStickyRefreshes()
    {
        var sentTexts = new List<string?>();
        var delayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = ActiveSession();
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, command, _) =>
            {
                sentTexts.Add(command.Text);
                return Task.CompletedTask;
            },
            (_, cancellationToken) => delayGate.Task.WaitAsync(cancellationToken));

        Assert.True(await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "old", Text = "old sticky", TimeoutMs = 15000 },
            true,
            "test",
            "old delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None));

        Assert.True(await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "new", Text = "new normal", TimeoutMs = 9000 },
            false,
            "test",
            "new delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None));

        delayGate.TrySetResult();
        await service.WaitForPendingMessagesAsync().WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "old sticky", "new normal" }, sentTexts);
    }

    [Fact]
    public async Task SendMessageAsync_DoesNotRefreshAReplacementSessionWithTheSameId()
    {
        var sendCount = 0;
        var delayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SessionInfo liveSession = ActiveSession();
        var originalSession = liveSession;
        await using var service = new ClientMessageService(
            () => new[] { liveSession },
            (_, _, _) =>
            {
                sendCount++;
                return Task.CompletedTask;
            },
            (_, cancellationToken) => delayGate.Task.WaitAsync(cancellationToken));

        Assert.True(await service.SendMessageAsync(
            originalSession,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 },
            true,
            "test",
            "sticky delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None));

        liveSession = TestSessions.Create("session-1", "device-2", BobId, "bob");
        liveSession.AddController(new ActiveSessionController());
        delayGate.TrySetResult();

        await service.WaitForPendingMessagesAsync().WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(1, sendCount);
    }

    [Fact]
    public async Task SendMessageAsync_FinalRefreshStillRunsAfterTransientSecondSendFailure()
    {
        var sendCount = 0;
        var session = ActiveSession();
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, _, _) =>
            {
                sendCount++;
                return sendCount == 2
                    ? Task.FromException(new System.Net.WebSockets.WebSocketException("transient failure"))
                    : Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask);

        Assert.True(await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 },
            true,
            "test",
            "sticky delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None));

        await service.WaitForPendingMessagesAsync().WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(3, sendCount);
    }

    [Fact]
    public async Task CancelPendingMessages_StopsStickyRefreshesWithMatchingContext()
    {
        var sendCount = 0;
        var delayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = ActiveSession();
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, _, _) =>
            {
                sendCount++;
                return Task.CompletedTask;
            },
            (_, cancellationToken) => delayGate.Task.WaitAsync(cancellationToken));

        Assert.True(await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 },
            true,
            "test",
            "sticky delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None));

        service.CancelPendingMessages(session, "test");
        delayGate.TrySetResult();
        await service.WaitForPendingMessagesAsync().WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        Assert.Equal(1, sendCount);
    }

    [Fact]
    public async Task CancelPendingMessages_DoesNotCancelADifferentMessageContext()
    {
        var sendCount = 0;
        var delayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = ActiveSession();
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, _, _) =>
            {
                sendCount++;
                return Task.CompletedTask;
            },
            (_, cancellationToken) => delayGate.Task.WaitAsync(cancellationToken));

        Assert.True(await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 },
            true,
            "motd",
            "sticky delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None));

        service.CancelPendingMessages(session, "playback nag");
        delayGate.TrySetResult();
        await service.WaitForPendingMessagesAsync().WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        Assert.Equal(3, sendCount);
    }

    [Fact]
    public async Task ApplicationStopping_CancelsPendingStickyRefreshes()
    {
        var sendCount = 0;
        var delayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var applicationStopping = new CancellationTokenSource();
        var session = ActiveSession();
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, _, _) =>
            {
                sendCount++;
                return Task.CompletedTask;
            },
            (_, cancellationToken) => delayGate.Task.WaitAsync(cancellationToken),
            applicationStopping.Token);

        Assert.True(await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 },
            true,
            "test",
            "sticky delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None));

        applicationStopping.Cancel();
        delayGate.TrySetResult();
        await service.WaitForPendingMessagesAsync().WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        Assert.Equal(1, sendCount);
    }

    [Fact]
    public void BuildDisplayMessageCommand_MatchesJellyfinsOwnDisplayMessage()
    {
        var command = ClientMessageService.BuildDisplayMessageCommand(
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 12500 },
            null);

        Assert.Equal(GeneralCommandType.DisplayMessage, command.Name);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["Header"] = "header",
                ["Text"] = "text",
                ["TimeoutMs"] = "12500"
            },
            command.Arguments);
    }

    [Fact]
    public void BuildDisplayMessageCommand_AddsExtrasWithoutReplacingWhatEveryClientShows()
    {
        var command = ClientMessageService.BuildDisplayMessageCommand(
            new MessageCommand { Header = "header", Text = "text" },
            new Dictionary<string, string>
            {
                ["Text"] = "hijacked",
                ["TimeoutMs"] = "1",
                ["TranscodeGuardNag"] = "1"
            });

        Assert.Equal("text", command.Arguments["Text"]);
        Assert.False(command.Arguments.ContainsKey("TimeoutMs"));
        Assert.Equal("1", command.Arguments["TranscodeGuardNag"]);
    }

    [Fact]
    public async Task SendMessageAsync_ExtraArgumentsTravelWithEveryStickySendToTheOneSession()
    {
        var sends = new List<(string SessionId, IReadOnlyDictionary<string, string>? Extras)>();
        var session = ActiveSession();
        var bystander = TestSessions.Create("session-2", "device-2", AliceId);
        bystander.AddController(new ActiveSessionController());
        var extras = new Dictionary<string, string> { ["TranscodeGuardNagId"] = "nag-1" };
        await using var service = new ClientMessageService(
            () => new[] { session, bystander },
            (sessionId, _, extraArguments, _) =>
            {
                lock (sends)
                {
                    sends.Add((sessionId, extraArguments));
                }

                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask);

        Assert.True(await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 },
            extras,
            true,
            "test",
            "sticky delivery with extras",
            false,
            NullLogger.Instance,
            CancellationToken.None));
        await service.WaitForPendingMessagesAsync().WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        Assert.Equal(3, sends.Count);
        Assert.All(sends, send =>
        {
            Assert.Equal("session-1", send.SessionId);
            Assert.Same(extras, send.Extras);
        });
    }

    [Fact]
    public async Task SendMessageAsync_WithoutExtrasPassesNoneToTheSender()
    {
        var received = new List<IReadOnlyDictionary<string, string>?>();
        var session = ActiveSession();
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, _, extraArguments, _) =>
            {
                received.Add(extraArguments);
                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask);

        Assert.True(await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 9000 },
            false,
            "test",
            "plain delivery",
            false,
            NullLogger.Instance,
            CancellationToken.None));

        Assert.Equal(new IReadOnlyDictionary<string, string>?[] { null }, received);
    }

    [Fact]
    public void SelectSession_PrefersTheSessionPlayingTheItemWhenADeviceHasSeveral()
    {
        // A client that reconnected can leave two live sessions on one device.
        var itemId = Guid.NewGuid();
        var stale = TestSessions.Create("session-1", "device-1", AliceId);
        var playing = TestSessions.Create("session-2", "device-1", AliceId);
        playing.NowPlayingItem = new BaseItemDto { Id = itemId };
        var sessions = new List<SessionInfo> { stale, playing };

        Assert.Same(playing, ClientMessageService.SelectSession(sessions, "device-1", AliceId, itemId));
        Assert.Same(stale, ClientMessageService.SelectSession(sessions, "device-1", AliceId, Guid.NewGuid()));
        Assert.Same(stale, ClientMessageService.SelectSession(sessions, "device-1", AliceId, Guid.Empty));
    }

    [Theory]
    [InlineData("ResourceNotFound")]
    [InlineData("ObjectDisposed")]
    [InlineData("InvalidOperation")]
    [InlineData("Argument")]
    [InlineData("Canceled")]
    public async Task SendMessageAsync_ASendJellyfinFails_IsNotReportedDelivered(string failure)
    {
        Exception error = failure switch
        {
            "ResourceNotFound" => new ResourceNotFoundException("session gone"),
            "ObjectDisposed" => new ObjectDisposedException("socket"),
            "InvalidOperation" => new InvalidOperationException("socket closed"),
            "Argument" => new ArgumentException("bad session id"),
            _ => new OperationCanceledException("send timed out")
        };
        var logger = new ListLogger<ClientMessageService>();
        var session = ActiveSession();
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, _, _) => Task.FromException(error),
            (_, _) => Task.CompletedTask);

        var delivered = await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 9000 },
            false,
            "test",
            "failing delivery",
            false,
            logger,
            CancellationToken.None);

        Assert.False(delivered);
        var logged = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Contains("session-1", logged.Message, StringComparison.Ordinal);
    }

    // With logging on, each send says what the client can do, so an admin can tell why a
    // popup never appeared.
    [Fact]
    public async Task SendMessageAsync_WithLogging_WarnsWhenTheClientDoesNotAdvertiseDisplayMessage()
    {
        var logger = new ListLogger<ClientMessageService>();
        var session = ActiveSession();
        await using var service = new ClientMessageService(() => new[] { session }, (_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask);

        Assert.True(await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 9000 },
            false,
            "test",
            "logged delivery",
            true,
            logger,
            CancellationToken.None));

        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Information
            && entry.Message.Contains("SupportedCommands: None", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("does not advertise DisplayMessage", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("Completed test message send", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SendMessageAsync_WithLogging_WarnsWhenNoControllerCanReceiveIt()
    {
        var logger = new ListLogger<ClientMessageService>();
        var session = TestSessions.Create("session-1", "device-1", AliceId);
        var sends = 0;
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, _, _) =>
            {
                sends++;
                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask);

        Assert.False(await service.SendMessageAsync(
            session,
            new MessageCommand { Header = "header", Text = "text", TimeoutMs = 9000 },
            false,
            "test",
            "no controller",
            true,
            logger,
            CancellationToken.None));

        Assert.Equal(0, sends);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("0 controller(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dispose_CancelsStickyRefreshes_AndRefusesLaterMessages()
    {
        var session = ActiveSession();
        var sends = 0;
        var service = new ClientMessageService(
            () => new[] { session },
            (_, _, _) =>
            {
                Interlocked.Increment(ref sends);
                return Task.CompletedTask;
            },
            (delay, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        var command = new MessageCommand { Header = "header", Text = "text", TimeoutMs = 9000 };

        Assert.True(await service.SendMessageAsync(session, command, true, "test", "sticky", false, NullLogger.Instance, CancellationToken.None));
        service.Dispose();
        await service.WaitForPendingMessagesAsync();

        Assert.False(await service.SendMessageAsync(session, command, false, "test", "after dispose", false, NullLogger.Instance, CancellationToken.None));
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task SendMessageAsync_WithLogging_ReportsEachStickyRefresh()
    {
        var logger = new ListLogger<ClientMessageService>();
        var session = ActiveSession();
        session.Capabilities = new ClientCapabilities { SupportedCommands = [GeneralCommandType.DisplayMessage] };
        await using var service = new ClientMessageService(() => new[] { session }, (_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask);

        Assert.True(await service.SendMessageAsync(session, new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 }, true, "test", "sticky", true, logger, CancellationToken.None));
        await service.WaitForPendingMessagesAsync();

        var entries = logger.Entries.ToArray();
        Assert.Contains(entries, entry => entry.Message.Contains("SupportedCommands: DisplayMessage", StringComparison.Ordinal));
        Assert.Contains(entries, entry => entry.Message.Contains("Completed sticky test message refresh 3 of 3", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Level == LogLevel.Warning);
    }

    // A refresh never reaches a session that has gone, or a newer one that reused its ID.
    [Fact]
    public async Task SendMessageAsync_WithLogging_StopsRefreshingASessionThatWentAway()
    {
        var logger = new ListLogger<ClientMessageService>();
        var session = ActiveSession();
        var live = new List<SessionInfo> { session };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        await using var service = new ClientMessageService(
            () => live.ToArray(),
            (_, _, _) =>
            {
                Interlocked.Increment(ref sends);
                return Task.CompletedTask;
            },
            (_, cancellationToken) => gate.Task.WaitAsync(cancellationToken));

        Assert.True(await service.SendMessageAsync(session, new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 }, true, "test", "sticky", true, logger, CancellationToken.None));
        live.Clear();
        gate.SetResult();
        await service.WaitForPendingMessagesAsync();

        Assert.Equal(1, sends);
        Assert.Contains(logger.Entries.ToArray(), entry => entry.Message.Contains("Stopped refreshing sticky test message", StringComparison.Ordinal));
    }

    // A newer message for the session wins: one still being sent is cancelled, which is the
    // newer message working, not a failure to report.
    [Fact]
    public async Task SendMessageAsync_WithLogging_ANewerMessageCancelsOneStillSending()
    {
        var logger = new ListLogger<ClientMessageService>();
        var session = ActiveSession();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var service = new ClientMessageService(
            () => new[] { session },
            async (_, _, cancellationToken) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstStarted.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
            },
            (_, _) => Task.CompletedTask);
        var command = new MessageCommand { Header = "header", Text = "text", TimeoutMs = 9000 };

        var first = service.SendMessageAsync(session, command, false, "test", "first", true, logger, CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = service.SendMessageAsync(session, command, false, "test", "second", true, logger, CancellationToken.None);

        Assert.False(await first);
        Assert.True(await second);
        var entries = logger.Entries.ToArray();
        Assert.Contains(entries, entry => entry.Level == LogLevel.Debug
            && entry.Message.Contains("Canceled superseded test message delivery", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task SendMessageAsync_ASessionWithoutAnId_IsNotSentTo()
    {
        var session = ActiveSession();
        session.Id = null!;
        var sends = 0;
        await using var service = new ClientMessageService(() => new[] { session }, (_, _, _) =>
        {
            sends++;
            return Task.CompletedTask;
        }, (_, _) => Task.CompletedTask);

        Assert.False(await service.SendMessageAsync(session, new MessageCommand { Header = "header", Text = "text", TimeoutMs = 9000 }, false, "test", "no id", false, NullLogger.Instance, CancellationToken.None));
        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task CancelPendingMessages_WithoutAContext_StopsEverythingForTheSession()
    {
        var session = ActiveSession();
        var sends = 0;
        await using var service = new ClientMessageService(
            () => new[] { session },
            (_, _, _) =>
            {
                Interlocked.Increment(ref sends);
                return Task.CompletedTask;
            },
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));

        await service.SendMessageAsync(session, new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 }, true, "test", "sticky", false, NullLogger.Instance, CancellationToken.None);
        service.CancelPendingMessages(session);
        await service.WaitForPendingMessagesAsync();

        Assert.Equal(1, sends);
    }

    // The first send can still succeed after the session it was for has ended. It counts as
    // delivered, and nothing follows it.
    [Fact]
    public async Task SendMessageAsync_ASessionThatEndsDuringTheSend_IsNotRefreshed()
    {
        var session = ActiveSession();
        var sends = 0;
        ClientMessageService? service = null;
        service = new ClientMessageService(
            () => new[] { session },
            (_, _, _) =>
            {
                sends++;
                service!.CancelPendingMessages(session);
                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask);

        Assert.True(await service.SendMessageAsync(session, new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 }, true, "test", "sticky", false, NullLogger.Instance, CancellationToken.None));
        await service.DisposeAsync();

        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task SendMessageAsync_ACancellationCallbackThatThrows_DoesNotStopTheNewerMessage()
    {
        var session = ActiveSession();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var service = new ClientMessageService(
            () => new[] { session },
            async (_, _, cancellationToken) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    await using var registration = cancellationToken.Register(() => throw new InvalidOperationException("broken callback"));
                    firstStarted.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
            },
            (_, _) => Task.CompletedTask);
        var command = new MessageCommand { Header = "header", Text = "text", TimeoutMs = 9000 };

        var first = service.SendMessageAsync(session, command, false, "test", "first", false, NullLogger.Instance, CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = service.SendMessageAsync(session, command, false, "test", "second", false, NullLogger.Instance, CancellationToken.None);

        Assert.False(await first);
        Assert.True(await second);
    }

    [Fact]
    public async Task SendMessageAsync_ASessionWithoutControllers_IsNotReportedDelivered()
    {
        var session = ActiveSession();
        session.SessionControllers = null!;
        await using var service = new ClientMessageService(() => new[] { session }, (_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask);

        Assert.False(await service.SendMessageAsync(session, new MessageCommand { Header = "header", Text = "text", TimeoutMs = 9000 }, false, "test", "no controllers", false, NullLogger.Instance, CancellationToken.None));
    }

    // Stopping cancels the deliveries one after another. A message can get its session's turn
    // in between, before its own cancellation arrives.
    [Fact]
    public async Task Dispose_AMessageWhoseTurnComesMeanwhile_IsNotSent()
    {
        var session = ActiveSession();
        var otherSession = ActiveSession();
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<string>();
        Task<bool>? waiting = null;
        var service = new ClientMessageService(
            () => new[] { session, otherSession },
            async (_, command, cancellationToken) =>
            {
                sent.Add(command.Text);
                if (command.Text == "other")
                {
                    cancellationToken.Register(() =>
                    {
                        finishFirst.SetResult();
                        SpinWait.SpinUntil(() => waiting!.IsCompleted, TimeSpan.FromSeconds(5));
                    });
                }

                // Neither send notices being cancelled, so the first keeps its session's turn.
                await finishFirst.Task;
            },
            (_, _) => Task.CompletedTask);
        Task<bool> Send(SessionInfo to, string text)
            => service.SendMessageAsync(to, new MessageCommand { Header = "header", Text = text, TimeoutMs = 9000 }, false, "test", text, false, NullLogger.Instance, CancellationToken.None);

        var first = Send(session, "first");
        var other = Send(otherSession, "other");
        waiting = Send(session, "waiting");
        service.Dispose();

        Assert.False(await waiting);
        Assert.True(await first);
        Assert.True(await other);
        Assert.Equal(["first", "other"], sent);
    }

    // The first message is the send itself, and nothing follows the third.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void GetStickyRefreshDelay_OnlyKnowsTheRefreshes(int sendNumber)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MessageDeliveryPolicy.GetStickyRefreshDelay(sendNumber));
    }

    [Fact]
    public async Task DisposeAsync_CancelsPendingRefreshesAndWaitsForThem()
    {
        var session = ActiveSession();
        var sends = 0;
        var service = new ClientMessageService(
            () => new[] { session },
            (_, _, _) =>
            {
                Interlocked.Increment(ref sends);
                return Task.CompletedTask;
            },
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));

        await service.SendMessageAsync(session, new MessageCommand { Header = "header", Text = "text", TimeoutMs = 15000 }, true, "test", "sticky", false, NullLogger.Instance, CancellationToken.None);
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(1, sends);
    }

    private static SessionInfo ActiveSession()
    {
        var session = TestSessions.Create("session-1", "device-1", AliceId);
        session.AddController(new ActiveSessionController());
        return session;
    }
}
