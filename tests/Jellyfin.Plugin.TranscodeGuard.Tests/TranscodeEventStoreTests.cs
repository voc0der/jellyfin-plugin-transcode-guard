using Jellyfin.Plugin.TranscodeGuard.Configuration;
using Jellyfin.Plugin.TranscodeGuard.Data;
using Jellyfin.Plugin.TranscodeGuard.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TranscodeGuard.Tests;

public class TranscodeEventStoreTests
{
    [Fact]
    public async Task GetUserNagStatusAsync_TracksBadTranscodesCreditsAndRecentNags()
    {
        using var harness = new StoreHarness();
        var userId = Guid.NewGuid().ToString();

        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-40), "old-bad"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-3), "bad-1"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.ImprovementCredit, DateTime.UtcNow.AddDays(-2), "credit-1"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.NagSent, DateTime.UtcNow.AddDays(-1), "nag-1"));

        var status = await harness.Store.GetUserNagStatusAsync(userId, 7);
        var events = await harness.Store.GetUserEventsAsync(userId, 30);

        Assert.Equal(1, status.BadTranscodeCount);
        Assert.True(status.HasImprovementCredit);
        Assert.True(status.NaggedRecently);
        Assert.NotNull(status.LastBadTranscodeUtc);
        Assert.NotNull(status.LastNagUtc);
        Assert.Equal(3, events.Count);
        Assert.DoesNotContain(events, e => e.ItemId == "old-bad");
    }

    [Fact]
    public async Task AddEvent_RemovesOlderImprovementCreditAndClearsItAfterAnotherBadTranscode()
    {
        using var harness = new StoreHarness();
        var userId = Guid.NewGuid().ToString();

        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-6), "bad-1"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.ImprovementCredit, DateTime.UtcNow.AddDays(-5), "credit-old"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.ImprovementCredit, DateTime.UtcNow.AddDays(-4), "credit-new"));

        var afterCredits = await harness.Store.GetUserEventsAsync(userId, 30);

        Assert.Single(afterCredits, e => e.Kind == NagEventKind.ImprovementCredit);
        Assert.Contains(afterCredits, e => e.ItemId == "credit-new");
        Assert.DoesNotContain(afterCredits, e => e.ItemId == "credit-old");

        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-1), "bad-2"));

        var status = await harness.Store.GetUserNagStatusAsync(userId, 30);
        var afterRegression = await harness.Store.GetUserEventsAsync(userId, 30);

        Assert.Equal(2, status.BadTranscodeCount);
        Assert.False(status.HasImprovementCredit);
        Assert.DoesNotContain(afterRegression, e => e.Kind == NagEventKind.ImprovementCredit);
    }

    [Fact]
    public async Task RemoveBadTranscodesAsync_KeepsOtherUsersAndOtherEvents()
    {
        using var harness = new StoreHarness();
        var userId = Guid.NewGuid().ToString();
        var otherUserId = Guid.NewGuid().ToString();
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-20), "old-bad"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-1), "bad"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.NagSent, DateTime.UtcNow.AddHours(-1), "nag"));
        await harness.AddEventAsync(CreateEvent(otherUserId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-1), "other"));

        await harness.Store.RemoveBadTranscodesAsync(new HashSet<string> { userId });

        Assert.Equal("nag", Assert.Single(await harness.Store.GetUserEventsAsync(userId, 30)).ItemId);
        Assert.Equal(otherUserId, Assert.Single(await harness.Store.CountBadTranscodesAsync(30, _ => true)).UserId);
    }

    [Fact]
    public async Task GetUserEventsAsync_FiltersByUserAndTimeWindowAndSortsNewestFirst()
    {
        using var harness = new StoreHarness();
        var userId = Guid.NewGuid().ToString();
        var otherUserId = Guid.NewGuid().ToString();

        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-2), "older"));
        await harness.AddEventAsync(CreateEvent(otherUserId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-1), "other-user"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.NagSent, DateTime.UtcNow.AddHours(-2), "newer"));

        var recentEvents = await harness.Store.GetUserEventsAsync(userId, 7);

        Assert.Equal(2, recentEvents.Count);
        Assert.Equal("newer", recentEvents[0].ItemId);
        Assert.Equal("older", recentEvents[1].ItemId);
        Assert.DoesNotContain(recentEvents, e => e.UserId == otherUserId);
    }

    [Fact]
    public async Task GetUserNagStatusAsync_CanFilterHistoryByClientRules()
    {
        using var harness = new StoreHarness();
        var userId = Guid.NewGuid().ToString();
        var config = new PluginConfiguration
        {
            ExcludedClientPatterns = new[] { "android tv" }
        };

        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-3), "android-bad", "Jellyfin Android TV"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-2), "web-bad", "Jellyfin Web"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.ImprovementCredit, DateTime.UtcNow.AddDays(-1), "android-credit", "Jellyfin Android TV"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.NagSent, DateTime.UtcNow.AddHours(-12), "android-nag", "Jellyfin Android TV"));

        var status = await harness.Store.GetUserNagStatusAsync(
            userId,
            7,
            e => TranscodeGuardRules.IsClientAllowed(e.Client, config));
        var events = await harness.Store.GetUserEventsAsync(
            userId,
            7,
            e => TranscodeGuardRules.IsClientAllowed(e.Client, config));

        Assert.Equal(1, status.BadTranscodeCount);
        Assert.False(status.HasImprovementCredit);
        Assert.False(status.NaggedRecently);
        Assert.Single(events);
        Assert.Equal("web-bad", events[0].ItemId);
    }

    [Fact]
    public async Task GetUserNagStatusAsync_CanFilterHistoryByLiveTvSetting()
    {
        using var harness = new StoreHarness();
        var userId = Guid.NewGuid().ToString();
        var config = new PluginConfiguration
        {
            ExcludeLiveTv = true
        };

        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-4), "live-bad", isLiveTv: true));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddDays(-3), "movie-bad"));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.ImprovementCredit, DateTime.UtcNow.AddDays(-2), "live-credit", isLiveTv: true));
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.NagSent, DateTime.UtcNow.AddDays(-1), "live-nag", isLiveTv: true));

        var status = await harness.Store.GetUserNagStatusAsync(
            userId,
            7,
            e => TranscodeGuardRules.IsStoredEventAllowed(e, config));
        var events = await harness.Store.GetUserEventsAsync(
            userId,
            7,
            e => TranscodeGuardRules.IsStoredEventAllowed(e, config));

        Assert.Equal(1, status.BadTranscodeCount);
        Assert.False(status.HasImprovementCredit);
        Assert.False(status.NaggedRecently);
        Assert.Single(events);
        Assert.Equal("movie-bad", events[0].ItemId);
    }

    private static TranscodeEvent CreateEvent(string userId, NagEventKind kind, DateTime timestampUtc, string itemId, string client = "xUnit", bool isLiveTv = false)
    {
        return new TranscodeEvent
        {
            UserId = userId,
            UserName = "Test User",
            ItemId = itemId,
            ItemName = itemId,
            Timestamp = timestampUtc,
            Reasons = kind == NagEventKind.BadTranscode ? MediaBrowser.Model.Session.TranscodeReason.VideoCodecNotSupported : 0,
            Client = client,
            IsLiveTv = isLiveTv,
            Kind = kind
        };
    }

    // Nags read the history and must keep working when it is damaged; the next event starts it
    // afresh rather than every read failing until someone deletes the file.
    [Fact]
    public async Task ACorruptHistory_ReadsAsEmpty_AndIsStartedAfresh()
    {
        using var harness = new StoreHarness();
        var userId = Guid.NewGuid().ToString();
        Directory.CreateDirectory(Path.GetDirectoryName(harness.DataFilePath)!);
        await File.WriteAllTextAsync(harness.DataFilePath, "{ not json", TestContext.Current.CancellationToken);

        var status = await harness.Store.GetUserNagStatusAsync(userId, 7);
        await harness.AddEventAsync(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddHours(-1), "bad-1"));

        Assert.Equal(0, status.BadTranscodeCount);
        Assert.Contains(harness.Logger.Entries, entry => entry.Level == LogLevel.Error
            && entry.Message.Contains("Error loading transcode events", StringComparison.Ordinal));
        Assert.Equal("bad-1", Assert.Single(await harness.Store.GetUserEventsAsync(userId, 7)).ItemId);
    }

    // AddEvent is fire-and-forget (async void), so anything it let escape would reach the
    // process's unhandled exception handler.
    [Fact]
    public async Task AHistoryThatCannotBeWritten_IsLoggedNotThrown()
    {
        using var harness = new StoreHarness();
        var userId = Guid.NewGuid().ToString();
        Directory.CreateDirectory(harness.DataFilePath);

        harness.Store.AddEvent(CreateEvent(userId, NagEventKind.BadTranscode, DateTime.UtcNow.AddHours(-1), "bad-1"));

        await WaitForAsync(() => Task.FromResult(harness.HasLogged("Error saving transcode events")));
        Assert.Empty(await harness.Store.GetUserEventsAsync(userId, 7));
    }

    [Fact]
    public async Task ADataFolderThatCannotBeCreated_IsLoggedNotThrown()
    {
        using var harness = new StoreHarness();
        var dataFolder = Path.GetDirectoryName(harness.DataFilePath)!;
        Directory.CreateDirectory(Path.GetDirectoryName(dataFolder)!);
        await File.WriteAllTextAsync(dataFolder, "a file where the folder belongs", TestContext.Current.CancellationToken);

        harness.Store.AddEvent(CreateEvent(Guid.NewGuid().ToString(), NagEventKind.BadTranscode, DateTime.UtcNow.AddHours(-1), "bad-1"));

        await WaitForAsync(() => Task.FromResult(harness.HasLogged("Error adding transcode event")));
    }

    private sealed class StoreHarness : IDisposable
    {
        private readonly string _rootPath = Path.Combine(Path.GetTempPath(), "transcode-nag-tests", Guid.NewGuid().ToString("N"));

        public StoreHarness()
        {
            Directory.CreateDirectory(_rootPath);
            Store = new TranscodeEventStore(new TestApplicationPaths(_rootPath), Logger);
        }

        public TranscodeEventStore Store { get; }

        public ListLogger<TranscodeEventStore> Logger { get; } = new();

        public string DataFilePath => Path.Combine(_rootPath, "data", "plugins", "data", "TranscodeGuard", "events.json");

        // The store logs from its own continuation, so a poll can overlap a write; the next
        // poll looks again.
        public bool HasLogged(string message)
        {
            try
            {
                return Logger.Entries.ToArray().Any(entry => entry.Level == LogLevel.Error && entry.Message.Contains(message, StringComparison.Ordinal));
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        public async Task AddEventAsync(TranscodeEvent transcodeEvent)
        {
            Store.AddEvent(transcodeEvent);
            await WaitForAsync(async () =>
            {
                var events = await Store.GetUserEventsAsync(transcodeEvent.UserId, 365);
                return transcodeEvent.Timestamp < DateTime.UtcNow.AddDays(-30)
                    ? !events.Any(e => e.ItemId == transcodeEvent.ItemId)
                    : events.Any(e => e.ItemId == transcodeEvent.ItemId);
            });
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
            catch
            {
                // Best-effort temp cleanup for test data.
            }
        }
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.True(await condition(), "Timed out waiting for async event store operation to complete.");
    }
}
