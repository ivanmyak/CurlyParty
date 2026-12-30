using CurlyBot.DiscordBot.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurlyBot.Tests.Discord;

public sealed class MusicAnnouncementStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(),
        $"curlyparty-announcements-{Guid.NewGuid():N}.json");

    [Fact]
    public void Add_ThenGetExpired_RespectsLifetime_AndPersists()
    {
        var store = new MusicAnnouncementStore(_path, NullLogger.Instance);
        var expiresAt = new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);
        store.Add(10, 20, expiresAt);

        Assert.Empty(store.GetExpired(expiresAt.AddSeconds(-1)));
        var expired = Assert.Single(store.GetExpired(expiresAt));
        Assert.Equal(10UL, expired.ChannelId);
        Assert.Equal(20UL, expired.MessageId);

        var reloaded = new MusicAnnouncementStore(_path, NullLogger.Instance);
        Assert.Single(reloaded.GetExpired(expiresAt));
    }

    [Fact]
    public void Remove_DeletesRecord()
    {
        var store = new MusicAnnouncementStore(_path, NullLogger.Instance);
        var expiresAt = DateTime.UtcNow.AddHours(-1);
        store.Add(10, 20, expiresAt);

        store.Remove(10, 20);

        Assert.Empty(store.GetExpired(DateTime.UtcNow));
    }

    [Fact]
    public void IncrementAttempts_CountsAndPersists()
    {
        var store = new MusicAnnouncementStore(_path, NullLogger.Instance);
        var expiresAt = DateTime.UtcNow.AddHours(-1);
        store.Add(10, 20, expiresAt);

        Assert.Equal(1, store.IncrementAttempts(10, 20));
        Assert.Equal(2, store.IncrementAttempts(10, 20));

        var reloaded = new MusicAnnouncementStore(_path, NullLogger.Instance);
        var record = Assert.Single(reloaded.GetExpired(DateTime.UtcNow));
        Assert.Equal(2, record.Attempts);
    }

    public void Dispose()
    {
        if (File.Exists(_path))
            File.Delete(_path);
    }
}
