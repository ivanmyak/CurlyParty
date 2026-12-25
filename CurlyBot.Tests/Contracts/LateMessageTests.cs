using CurlyBot.Contracts;

namespace CurlyBot.Tests.Contracts;

public sealed class LateMessageTests
{
    [Fact]
    public void IsLate_ReturnsTrueForMessagesOlderThanThreshold()
    {
        var processedAt = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

        Assert.True(LateMessage.IsLate(processedAt.AddMinutes(-5), processedAt));
        Assert.False(LateMessage.IsLate(processedAt.AddSeconds(-10), processedAt));
        Assert.False(LateMessage.IsLate(processedAt.AddMinutes(5), processedAt));
    }

    [Fact]
    public void FormatTimestamp_UsesShortDateTimeFormat()
    {
        var timestamp = new DateTimeOffset(2026, 3, 7, 9, 5, 0, TimeSpan.Zero);

        var formatted = LateMessage.FormatTimestamp(timestamp);

        Assert.Matches(@"^\d{2}\.\d{2}\.\d{4} \d{2}:\d{2}$", formatted);
    }

    [Fact]
    public void Notice_ContainsTimestamp()
    {
        var timestamp = new DateTimeOffset(2026, 3, 7, 9, 5, 0, TimeSpan.Zero);

        var notice = LateMessage.Notice(timestamp);

        Assert.Contains("отставшее", notice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(LateMessage.FormatTimestamp(timestamp), notice);
    }
}
