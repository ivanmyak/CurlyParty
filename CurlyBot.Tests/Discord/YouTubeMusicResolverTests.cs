using CurlyBot.DiscordBot.Services;

namespace CurlyBot.Tests.Discord;

public sealed class YouTubeMusicResolverTests
{
    [Fact]
    public void ParseInfo_SingleVideo_ReturnsOneTrack()
    {
        const string json = """
        {
          "_type": "video",
          "id": "abc123",
          "title": "Test song",
          "webpage_url": "https://www.youtube.com/watch?v=abc123",
          "duration": 123.5,
          "uploader": "Test channel"
        }
        """;

        var playlist = YouTubeMusicResolver.ParseInfo(
            "https://www.youtube.com/watch?v=abc123",
            json,
            100);

        Assert.False(playlist.IsPlaylist);
        Assert.Equal("Test song", playlist.Title);
        Assert.Equal(1, playlist.TotalCount);
        var track = Assert.Single(playlist.Tracks);
        Assert.Equal("Test song", track.Title);
        Assert.Equal("https://www.youtube.com/watch?v=abc123", track.Url);
        Assert.Equal(TimeSpan.FromSeconds(123.5), track.Duration);
        Assert.Equal("Test channel", track.Author);
    }

    [Fact]
    public void ParseInfo_Playlist_RespectsLimitAndSkipsBadEntries()
    {
        const string json = """
        {
          "_type": "playlist",
          "title": "My playlist",
          "entries": [
            { "id": "a1", "title": "First", "duration": 10 },
            null,
            { "id": "b2", "title": "Second", "url": "https://www.youtube.com/watch?v=b2" },
            { "id": "c3", "title": "Third", "duration": 30 }
          ]
        }
        """;

        var playlist = YouTubeMusicResolver.ParseInfo(
            "https://www.youtube.com/playlist?list=PL1",
            json,
            2);

        Assert.True(playlist.IsPlaylist);
        Assert.Equal("My playlist", playlist.Title);
        Assert.Equal(3, playlist.TotalCount);
        Assert.Equal(2, playlist.Tracks.Count);
        Assert.Equal("First", playlist.Tracks[0].Title);
        Assert.Equal("https://www.youtube.com/watch?v=a1", playlist.Tracks[0].Url);
        Assert.Equal("Second", playlist.Tracks[1].Title);
        Assert.Equal("https://www.youtube.com/watch?v=b2", playlist.Tracks[1].Url);
        Assert.Equal(TimeSpan.FromSeconds(10), playlist.Tracks[0].Duration);
        Assert.Null(playlist.Tracks[1].Duration);
    }

    [Fact]
    public void ParseInfo_EmptyPlaylist_Throws()
    {
        const string json = """
        {
          "_type": "playlist",
          "title": "Empty",
          "entries": []
        }
        """;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            YouTubeMusicResolver.ParseInfo("https://www.youtube.com/playlist?list=PL1", json, 100));
        Assert.Contains("Empty", ex.Message);
    }
}
