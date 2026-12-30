using CurlyBot.DiscordBot.Services;
using Discord;

namespace CurlyBot.Tests.Discord;

public sealed class ChannelCleanQueryTests
{
    [Theory]
    [InlineData("30.12.2026", 2026, 12, 30)]
    [InlineData("5.1.2026", 2026, 1, 5)]
    [InlineData("30.12.26", 2026, 12, 30)]
    [InlineData("2026-12-30", 2026, 12, 30)]
    [InlineData("30/12/2026", 2026, 12, 30)]
    [InlineData("30-12-2026", 2026, 12, 30)]
    public void TryParseDate_AcceptsShortFormats(string text, int year, int month, int day)
    {
        Assert.True(ChannelCleanQuery.TryParseDate(text, out var date));
        Assert.Equal(new DateOnly(year, month, day), date);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("вчера")]
    [InlineData("32.13.2026")]
    [InlineData("2026.12.30")]
    public void TryParseDate_RejectsInvalidValues(string? text)
    {
        Assert.False(ChannelCleanQuery.TryParseDate(text, out _));
    }

    [Fact]
    public void MatchesDate_UsesInclusiveBounds()
    {
        var utc = TimeZoneInfo.Utc;
        var timestamp = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var day = new DateOnly(2026, 12, 30);

        Assert.True(ChannelCleanQuery.MatchesDate(timestamp, day, day, utc));
        Assert.True(ChannelCleanQuery.MatchesDate(timestamp, day, null, utc));
        Assert.True(ChannelCleanQuery.MatchesDate(timestamp, null, day, utc));
        Assert.False(ChannelCleanQuery.MatchesDate(timestamp, day.AddDays(1), null, utc));
        Assert.False(ChannelCleanQuery.MatchesDate(timestamp, null, day.AddDays(-1), utc));
    }

    [Fact]
    public void MatchesDate_UsesLocalTimezoneDate()
    {
        var plusThree = TimeZoneInfo.CreateCustomTimeZone(
            "Test+3",
            TimeSpan.FromHours(3),
            "Test+3",
            "Test+3");
        var timestamp = new DateTimeOffset(2026, 12, 30, 22, 30, 0, TimeSpan.Zero);
        var localDay = new DateOnly(2026, 12, 31);

        Assert.True(ChannelCleanQuery.MatchesDate(timestamp, localDay, localDay, plusThree));
        Assert.False(ChannelCleanQuery.MatchesDate(timestamp, null, new DateOnly(2026, 12, 30), plusThree));
    }

    [Fact]
    public void TryGetExclusiveBeforeSnowflake_PointsToNextLocalDayBoundary()
    {
        var plusThree = TimeZoneInfo.CreateCustomTimeZone(
            "Test+3",
            TimeSpan.FromHours(3),
            "Test+3",
            "Test+3");

        Assert.True(
            ChannelCleanQuery.TryGetExclusiveBeforeSnowflake(
                new DateOnly(2026, 12, 30),
                plusThree,
                out var snowflake));

        // 31.12.2026 00:00 Europe/Minsk (UTC+3) = 30.12.2026 21:00 UTC.
        var boundary = SnowflakeUtils.FromSnowflake(snowflake);
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 21, 0, 0, TimeSpan.Zero), boundary);
    }
}
