using CurlyBot.Contracts.Music;

namespace CurlyBot.Tests.Contracts;

public sealed class MusicLinkTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "https://youtu.be/dQw4w9WgXcQ")]
    [InlineData("youtube.com/playlist?list=PL123", "https://youtube.com/playlist?list=PL123")]
    [InlineData("https://music.youtube.com/watch?v=abc", "https://music.youtube.com/watch?v=abc")]
    [InlineData("  https://m.youtube.com/watch?v=abc  ", "https://m.youtube.com/watch?v=abc")]
    [InlineData("https://music.yandex.ru/playlists/ps.37d1129e-85eb-4c2e-94b3-dc8d3db8c66f?utm_source=desktop&utm_medium=copy_link", "https://music.yandex.ru/playlists/ps.37d1129e-85eb-4c2e-94b3-dc8d3db8c66f?utm_source=desktop&utm_medium=copy_link")]
    [InlineData("music.yandex.ru/album/32789283/track/129883993", "https://music.yandex.ru/album/32789283/track/129883993")]
    [InlineData("https://music.yandex.com/album/123", "https://music.yandex.com/album/123")]
    public void TryNormalize_ValidSupportedLinks_ReturnsTrueAndNormalizedUrl(string input, string expected)
    {
        Assert.True(MusicLink.TryNormalize(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://example.com/watch?v=abc")]
    [InlineData("ftp://youtube.com/watch?v=abc")]
    [InlineData("not a url")]
    [InlineData("https://www.youtube.com/")]
    [InlineData("https://music.yandex.ru/")]
    [InlineData("https://music.yandex.ru/?utm_source=desktop")]
    [InlineData("javascript:alert(1)")]
    public void TryNormalize_UnsupportedLinks_ReturnsFalse(string? input)
    {
        Assert.False(MusicLink.TryNormalize(input, out var normalized));
        Assert.Equal(string.Empty, normalized);
    }

    [Theory]
    [InlineData("https://music.yandex.ru/playlists/ps.37d1129e-85eb-4c2e-94b3-dc8d3db8c66f", true)]
    [InlineData("https://music.yandex.com/album/123/track/456", true)]
    [InlineData("https://www.youtube.com/watch?v=abc", false)]
    [InlineData("not a url", false)]
    public void IsYandexMusicUrl_DetectsYandexHosts(string input, bool expected)
    {
        Assert.Equal(expected, MusicLink.IsYandexMusicUrl(input));
    }

    [Theory]
    [InlineData("https://music.youtube.com/watch?v=abc", true)]
    [InlineData("https://music.youtube.com/playlist?list=PL123", true)]
    [InlineData("https://www.youtube.com/watch?v=abc", false)]
    [InlineData("https://youtu.be/abc", false)]
    [InlineData("https://music.yandex.ru/album/123", false)]
    [InlineData("not a url", false)]
    [InlineData(null, false)]
    public void IsYouTubeMusicUrl_DetectsYouTubeMusicHost(string? input, bool expected)
    {
        Assert.Equal(expected, MusicLink.IsYouTubeMusicUrl(input));
    }

    [Theory]
    [InlineData("https://music.yandex.ru/playlists/ps.37d1129e-85eb-4c2e-94b3-dc8d3db8c66f?utm_source=desktop", "https://music.yandex.ru/playlists/ps.37d1129e-85eb-4c2e-94b3-dc8d3db8c66f?utm_source=desktop")]
    [InlineData("вот трек https://youtu.be/dQw4w9WgXcQ.", "https://youtu.be/dQw4w9WgXcQ")]
    [InlineData("(https://music.yandex.com/album/123/track/456)", "https://music.yandex.com/album/123/track/456")]
    [InlineData("music.yandex.ru/album/32789283/track/129883993", "https://music.yandex.ru/album/32789283/track/129883993")]
    [InlineData("youtube.com/watch?v=abc123", "https://youtube.com/watch?v=abc123")]
    public void TryExtractSupportedLink_FindsNormalizedLink(string input, string expected)
    {
        Assert.True(MusicLink.TryExtractSupportedLink(input, out var link));
        Assert.Equal(expected, link);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("просто текст без ссылок")]
    [InlineData("https://example.com/song")]
    [InlineData("spotify:track:123")]
    public void TryExtractSupportedLink_ReturnsFalseForUnsupportedText(string? input)
    {
        Assert.False(MusicLink.TryExtractSupportedLink(input, out var link));
        Assert.Equal(string.Empty, link);
    }

    [Theory]
    [InlineData("https://example.com/song", true)]
    [InlineData("example.com/song", true)]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", true)]
    [InlineData("https://example.com/song текст", false)]
    [InlineData("просто текст", false)]
    [InlineData(null, false)]
    public void IsSingleLinkMessage_DetectsSingleUrlToken(string? input, bool expected)
    {
        Assert.Equal(expected, MusicLink.IsSingleLinkMessage(input));
    }

    [Fact]
    public void Shuffle_ReturnsPermutationWithoutChangingSource()
    {
        var source = Enumerable.Range(1, 50).ToArray();
        var original = source.ToArray();

        var shuffled = MusicPlaylistOrder.Shuffle(source, new Random(1234));

        Assert.Equal(original, source);
        Assert.Equal(source.Length, shuffled.Count);
        Assert.Equal(source.OrderBy(x => x), shuffled.OrderBy(x => x));
        Assert.NotEqual(source, shuffled);
    }

    [Fact]
    public void Shuffle_EmptyOrSingleList_ReturnsSameItems()
    {
        Assert.Empty(MusicPlaylistOrder.Shuffle(Array.Empty<int>()));
        Assert.Equal(new[] { 42 }, MusicPlaylistOrder.Shuffle(new[] { 42 }));
    }
}
