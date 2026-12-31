using CurlyBot.Clients.Media;

namespace CurlyBot.Tests.Discord;

public sealed class GiveMeThisTests
{
    [Theory]
    [InlineData("mp3", true, GiveMeThisFormat.Mp3)]
    [InlineData(" M4A ", true, GiveMeThisFormat.M4a)]
    [InlineData("ogg", true, GiveMeThisFormat.Ogg)]
    [InlineData("mp4", true, GiveMeThisFormat.Mp4)]
    [InlineData(null, true, null)]
    [InlineData("", true, null)]
    public void TryParseFormat_ValidValues_ReturnsFormat(string? value, bool expectedOk, GiveMeThisFormat? expectedFormat)
    {
        Assert.Equal(expectedOk, GiveMeThisOptions.TryParseFormat(value, out var format));
        Assert.Equal(expectedFormat, format);
    }

    [Theory]
    [InlineData("wav")]
    [InlineData("avi")]
    [InlineData("123")]
    public void TryParseFormat_UnknownValue_ReturnsFalse(string value)
    {
        Assert.False(GiveMeThisOptions.TryParseFormat(value, out var format));
        Assert.Null(format);
    }

    [Theory]
    [InlineData(null, GiveMeThisArchive.None)]
    [InlineData("", GiveMeThisArchive.None)]
    [InlineData("zip", GiveMeThisArchive.Zip)]
    [InlineData("ZIP", GiveMeThisArchive.Zip)]
    [InlineData("tar_gz", GiveMeThisArchive.TarGz)]
    [InlineData("tar.gz", GiveMeThisArchive.TarGz)]
    [InlineData("targz", GiveMeThisArchive.TarGz)]
    [InlineData("rar", GiveMeThisArchive.None)]
    public void ParseArchive_KnownAndUnknownValues(string? value, GiveMeThisArchive expected)
    {
        Assert.Equal(expected, GiveMeThisOptions.ParseArchive(value));
    }

    [Theory]
    [InlineData(GiveMeThisFormat.Mp3, "mp3", true)]
    [InlineData(GiveMeThisFormat.M4a, "m4a", true)]
    [InlineData(GiveMeThisFormat.Ogg, "ogg", true)]
    [InlineData(GiveMeThisFormat.Mp4, "mp4", false)]
    public void FormatExtensions_MapToExpectedValues(GiveMeThisFormat format, string extension, bool isAudio)
    {
        Assert.Equal(extension, format.Extension());
        Assert.Equal(extension.ToUpperInvariant(), format.DisplayName());
        Assert.Equal(isAudio, format.IsAudio());
    }

    [Theory]
    [InlineData(GiveMeThisArchive.Zip, ".zip")]
    [InlineData(GiveMeThisArchive.TarGz, ".tar.gz")]
    [InlineData(GiveMeThisArchive.None, "")]
    public void ArchiveExtensions_MapToExpectedValues(GiveMeThisArchive archive, string expectedExtension)
    {
        Assert.Equal(expectedExtension, archive.ArchiveExtension());
    }

    [Fact]
    public void TrackSelection_EmptySelectsAllTracksInOrder()
    {
        Assert.True(TrackSelection.TrySelect(null, 4, out var indices, out var error));
        Assert.Null(error);
        Assert.Equal(new[] { 0, 1, 2, 3 }, indices);

        Assert.True(TrackSelection.TrySelect("   ", 2, out indices, out error));
        Assert.Equal(new[] { 0, 1 }, indices);
    }

    [Theory]
    [InlineData("1", new[] { 0 })]
    [InlineData("1, 3, 5, 8", new[] { 0, 2, 4, 7 })]
    [InlineData("1-4, 7", new[] { 0, 1, 2, 3, 6 })]
    [InlineData("3, 1-2, 1", new[] { 0, 1, 2 })]
    public void TrackSelection_ValidSpecifications_ReturnsSelectedIndices(string spec, int[] expected)
    {
        Assert.True(TrackSelection.TrySelect(spec, 8, out var indices, out var error));
        Assert.Null(error);
        Assert.Equal(expected, indices);
    }

    [Theory]
    [InlineData("0", 5)]
    [InlineData("6", 5)]
    [InlineData("1-6", 5)]
    [InlineData("4-2", 5)]
    [InlineData("1-2-3", 5)]
    [InlineData("a", 5)]
    [InlineData("1, b", 5)]
    public void TrackSelection_InvalidSpecifications_ReturnError(string spec, int totalCount)
    {
        Assert.False(TrackSelection.TrySelect(spec, totalCount, out var indices, out var error));
        Assert.Empty(indices);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TrackSelection_EmptyTrackList_ReturnsError()
    {
        Assert.False(TrackSelection.TrySelect(null, 0, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void BuildBaseName_UsesSanitizedPlaylistTitle()
    {
        var timestamp = new DateTime(2026, 12, 30, 15, 42, 0);
        var name = GiveMeThisNames.BuildBaseName("Мой: плейлист / 2026?", "curly_fox", timestamp);

        Assert.Equal("Мой плейлист 2026", name);
    }

    [Fact]
    public void BuildBaseName_FallsBackToNicknameAndTimestamp()
    {
        var timestamp = new DateTime(2026, 12, 30, 15, 42, 0);
        var name = GiveMeThisNames.BuildBaseName("   ", "curly:fox", timestamp);

        Assert.Equal("curly fox_15_42_30_12_2026", name);
    }

    [Fact]
    public void BuildBaseName_FallsBackToUserWhenNicknameEmpty()
    {
        var timestamp = new DateTime(2026, 1, 2, 3, 4, 0);
        var name = GiveMeThisNames.BuildBaseName(null, "", timestamp);

        Assert.Equal("user_03_04_02_01_2026", name);
    }
}
