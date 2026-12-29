using CurlyBot.Contracts.Music;
using CurlyBot.DiscordBot.Services;

namespace CurlyBot.Tests.Discord;

public sealed class MusicPlaybackQueueTests
{
    [Fact]
    public void EnqueueAppend_ThenAdvanceToNext_PlaysInOrderAndStoresHistory()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(new[] { Entry("A"), Entry("B"), Entry("C") }, MusicEnqueueMode.Append);

        Assert.Null(queue.Current);
        Assert.Equal(3, queue.UpcomingCount);

        var first = queue.AdvanceToNext();
        Assert.Equal("A", first?.Track.Title);
        Assert.Equal("B", queue.PeekNext?.Track.Title);

        var second = queue.AdvanceToNext();
        Assert.Equal("B", second?.Track.Title);
        Assert.Equal(new[] { "A" }, queue.History.Select(e => e.Track.Title));

        var third = queue.AdvanceToNext();
        Assert.Equal("C", third?.Track.Title);
        Assert.Null(queue.AdvanceToNext());
        Assert.Null(queue.Current);
        Assert.Equal(new[] { "A", "B", "C" }, queue.History.Select(e => e.Track.Title));
    }

    [Fact]
    public void EnqueuePlayNext_InsertsBeforeExistingUpcomingAndKeepsOrder()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(new[] { Entry("A"), Entry("B") }, MusicEnqueueMode.Append);
        queue.AdvanceToNext();
        queue.AdvanceToNext(); // Current = B, upcoming пуст

        queue.Enqueue(new[] { Entry("C"), Entry("D") }, MusicEnqueueMode.PlayNext);

        Assert.Equal("B", queue.Current?.Track.Title);
        Assert.Equal(new[] { "C", "D" }, queue.Upcoming.Select(e => e.Track.Title));

        queue.Enqueue(new[] { Entry("E") }, MusicEnqueueMode.Append);
        Assert.Equal(new[] { "C", "D", "E" }, queue.Upcoming.Select(e => e.Track.Title));
    }

    [Fact]
    public void EnqueuePlayNow_InsertsAtFrontInOrder()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(new[] { Entry("A") }, MusicEnqueueMode.Append);
        queue.AdvanceToNext();
        queue.Enqueue(new[] { Entry("Old") }, MusicEnqueueMode.Append);

        queue.Enqueue(new[] { Entry("X"), Entry("Y") }, MusicEnqueueMode.PlayNow);

        Assert.Equal("A", queue.Current?.Track.Title);
        var upcoming = queue.Upcoming.Select(e => e.Track.Title).ToArray();
        Assert.Equal(new[] { "X", "Y", "Old" }, upcoming);
    }

    [Fact]
    public void TryPrevious_RestoresHistoryAndPutsCurrentBackToUpcoming()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(new[] { Entry("A"), Entry("B"), Entry("C") }, MusicEnqueueMode.Append);
        queue.AdvanceToNext(); // A
        queue.AdvanceToNext(); // B, history [A]

        Assert.True(queue.TryPrevious());

        Assert.Equal("A", queue.Current?.Track.Title);
        Assert.Equal(new[] { "B", "C" }, queue.Upcoming.Select(e => e.Track.Title).ToArray());
        Assert.Empty(queue.History);

        var next = queue.AdvanceToNext();
        Assert.Equal("B", next?.Track.Title);
        Assert.Equal("B", queue.Current?.Track.Title);
        Assert.Equal(new[] { "A" }, queue.History.Select(e => e.Track.Title));
    }

    [Fact]
    public void TryPrevious_WhenHistoryEmpty_ReturnsFalse()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(new[] { Entry("A") }, MusicEnqueueMode.Append);
        queue.AdvanceToNext();

        Assert.False(queue.TryPrevious());
        Assert.Equal("A", queue.Current?.Track.Title);
    }

    [Fact]
    public void CleanWithoutCurrent_KeepsCurrentAndRemovesUpcoming()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(new[] { Entry("A"), Entry("B"), Entry("C") }, MusicEnqueueMode.Append);
        queue.AdvanceToNext();

        var removed = queue.Clean(includeCurrent: false);

        Assert.Equal(2, removed);
        Assert.Equal("A", queue.Current?.Track.Title);
        Assert.Equal(0, queue.UpcomingCount);
    }

    [Fact]
    public void CleanWithCurrent_RemovesCurrentAndUpcoming()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(new[] { Entry("A"), Entry("B") }, MusicEnqueueMode.Append);
        queue.AdvanceToNext();

        var removed = queue.Clean(includeCurrent: true);

        Assert.Equal(2, removed);
        Assert.Null(queue.Current);
        Assert.Equal(0, queue.UpcomingCount);
    }

    private static MusicQueueEntry Entry(string title)
        => new(new MusicTrack(title, $"https://www.youtube.com/watch?v={title}", TimeSpan.FromSeconds(60)));
}
