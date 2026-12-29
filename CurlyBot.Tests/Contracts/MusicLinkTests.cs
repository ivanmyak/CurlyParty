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
    public void TryNormalize_ValidYouTubeLinks_ReturnsTrueAndNormalizedUrl(string input, string expected)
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
    [InlineData("javascript:alert(1)")]
    public void TryNormalize_UnsupportedLinks_ReturnsFalse(string? input)
    {
        Assert.False(MusicLink.TryNormalize(input, out var normalized));
        Assert.Equal(string.Empty, normalized);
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
