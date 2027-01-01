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

    [Fact]
    public void SwapUpcoming_SwapsTracksByOneBasedPosition()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(new[] { Entry("A"), Entry("B"), Entry("C") }, MusicEnqueueMode.Append);
        queue.AdvanceToNext(); // Current = A, upcoming [B, C]

        Assert.True(queue.SwapUpcoming(1, 2));
        Assert.Equal(new[] { "C", "B" }, queue.Upcoming.Select(e => e.Track.Title));

        Assert.True(queue.SwapUpcoming(2, 1));
        Assert.Equal(new[] { "B", "C" }, queue.Upcoming.Select(e => e.Track.Title));
    }

    [Fact]
    public void SwapUpcoming_OutOfRange_ReturnsFalseAndKeepsOrder()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(new[] { Entry("A"), Entry("B") }, MusicEnqueueMode.Append);
        queue.AdvanceToNext();

        Assert.False(queue.SwapUpcoming(1, 5));
        Assert.False(queue.SwapUpcoming(0, 1));
        Assert.Equal(new[] { "B" }, queue.Upcoming.Select(e => e.Track.Title));
    }

    [Fact]
    public void RemoveUpcoming_RemovesTrackAndShiftsFollowing()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(new[] { Entry("A"), Entry("B"), Entry("C") }, MusicEnqueueMode.Append);
        queue.AdvanceToNext(); // Current = A, upcoming [B, C]

        var removed = queue.RemoveUpcoming(1);

        Assert.Equal("B", removed?.Track.Title);
        Assert.Equal(new[] { "C" }, queue.Upcoming.Select(e => e.Track.Title));
        Assert.Equal(1, queue.UpcomingCount);
        Assert.Null(queue.RemoveUpcoming(2));
        Assert.Equal(new[] { "C" }, queue.Upcoming.Select(e => e.Track.Title));
    }

    [Fact]
    public void AddToHistory_KeepsOnlyLastFiftyTracks()
    {
        var queue = new MusicPlaybackQueue();
        queue.Enqueue(Enumerable.Range(1, 55).Select(i => Entry($"Track{i}")), MusicEnqueueMode.Append);

        for (var i = 0; i < 56; i++)
            queue.AdvanceToNext();

        Assert.Equal(50, queue.HistoryCount);
        Assert.Equal("Track6", queue.History[0].Track.Title);
        Assert.Equal("Track55", queue.History[^1].Track.Title);
    }

    [Fact]
    public void Restore_ReplacesCurrentUpcomingAndHistory()
    {
        var queue = new MusicPlaybackQueue();
        queue.Restore(
            new[] { Entry("H1"), Entry("H2") },
            Entry("Current"),
            new[] { Entry("Next1"), Entry("Next2") });

        Assert.Equal("Current", queue.Current?.Track.Title);
        Assert.Equal(new[] { "Next1", "Next2" }, queue.Upcoming.Select(e => e.Track.Title));
        Assert.Equal(new[] { "H1", "H2" }, queue.History.Select(e => e.Track.Title));

        Assert.True(queue.TryPrevious());
        Assert.Equal("H2", queue.Current?.Track.Title);
        Assert.Equal(new[] { "Current", "Next1", "Next2" }, queue.Upcoming.Select(e => e.Track.Title));
    }

    [Fact]
    public void PositionCount_IncludesCurrentTrackAsFirstPosition()
    {
        var queue = new MusicPlaybackQueue();
        Assert.Equal(0, queue.PositionCount);

        queue.Enqueue(new[] { Entry("A"), Entry("B"), Entry("C") }, MusicEnqueueMode.Append);
        Assert.Equal(3, queue.PositionCount);

        queue.AdvanceToNext(); // Current = A, upcoming [B, C]
        Assert.Equal(3, queue.PositionCount);

        queue.Clean(includeCurrent: false);
        Assert.Equal(1, queue.PositionCount);
    }

    private static MusicQueueEntry Entry(string title)
        => new(new MusicTrack(title, $"https://www.youtube.com/watch?v={title}", TimeSpan.FromSeconds(60)));
}
