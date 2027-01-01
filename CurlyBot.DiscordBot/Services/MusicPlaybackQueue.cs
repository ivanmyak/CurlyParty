using CurlyBot.Contracts.Music;
using Discord;

namespace CurlyBot.DiscordBot.Services;

/// <summary>Режим добавления треков в музыкальную очередь.</summary>
public enum MusicEnqueueMode
{
    /// <summary>Добавить треки в конец очереди.</summary>
    Append,

    /// <summary>Поставить треки следующими после текущего трека.</summary>
    PlayNext,

    /// <summary>Воспроизвести треки сейчас, после плавного затухания текущего.</summary>
    PlayNow
}

/// <summary>Состояние музыкального проигрывателя.</summary>
public enum MusicPlaybackState
{
    /// <summary>Воспроизведение не запущено.</summary>
    Idle,

    /// <summary>Идёт воспроизведение.</summary>
    Playing,

    /// <summary>Воспроизведение поставлено на паузу.</summary>
    Paused,

    /// <summary>Воспроизведение остановлено, текущий трек можно запустить заново.</summary>
    Stopped
}

/// <summary>Запись музыкальной очереди вместе с данными источника и канала уведомлений.</summary>
/// <param name="Track">Трек YouTube.</param>
/// <param name="RequesterName">Имя пользователя, добавившего трек.</param>
/// <param name="PlaylistTitle">Название исходного ролика или плейлиста.</param>
/// <param name="AnnounceChannel">Текстовый канал для уведомлений «сейчас играет».</param>
public sealed record MusicQueueEntry(
    MusicTrack Track,
    string? RequesterName = null,
    string? PlaylistTitle = null,
    IMessageChannel? AnnounceChannel = null);

/// <summary>Краткая информация о треке для отображения в командах.</summary>
/// <param name="Title">Название трека.</param>
/// <param name="Url">Ссылка на трек.</param>
/// <param name="Duration">Длительность трека.</param>
/// <param name="Author">Автор или канал.</param>
public sealed record MusicTrackInfo(string Title, string Url, TimeSpan? Duration, string? Author);

/// <summary>Снимок музыкальной очереди для команды <c>/play_list</c>.</summary>
/// <param name="HasSession">Есть ли активная или непустая музыкальная сессия.</param>
/// <param name="State">Текущее состояние воспроизведения.</param>
/// <param name="ChannelName">Название канала воспроизведения.</param>
/// <param name="Current">Текущий трек.</param>
/// <param name="Upcoming">Очередь следующих треков.</param>
/// <param name="History">История воспроизведения.</param>
/// <param name="SuspendedByVoice">Приостановлено ли воспроизведение ради озвучки.</param>
public sealed record MusicQueueSnapshot(
    bool HasSession,
    MusicPlaybackState State,
    string? ChannelName,
    MusicTrackInfo? Current,
    IReadOnlyList<MusicTrackInfo> Upcoming,
    IReadOnlyList<MusicTrackInfo> History,
    bool SuspendedByVoice);

/// <summary>Результат команды управления воспроизведением.</summary>
/// <param name="Ok">Успешно ли выполнена операция.</param>
/// <param name="Message">Сообщение для пользователя.</param>
public sealed record MusicOperationResult(bool Ok, string Message);

/// <summary>
///     Чистая модель очереди воспроизведения: текущий трек, будущие треки и история.
///     Не зависит от Discord и процессов, поэтому легко проверяется тестами.
/// </summary>
public sealed class MusicPlaybackQueue
{
    private const int MaxHistoryItems = 50;

    private readonly LinkedList<MusicQueueEntry> _upcoming = new();
    private readonly List<MusicQueueEntry> _history = new();

    /// <summary>Текущий трек.</summary>
    public MusicQueueEntry? Current { get; private set; }

    /// <summary>Количество треков в очереди после текущего.</summary>
    public int UpcomingCount => _upcoming.Count;

    /// <summary>
    ///     Общее число позиций очереди для команд /play_list, /play_queue_swap и
    ///     /play_queue_remove: текущий трек занимает позицию 1, если он есть.
    /// </summary>
    public int PositionCount => (Current is not null ? 1 : 0) + _upcoming.Count;

    /// <summary>Количество треков в истории.</summary>
    public int HistoryCount => _history.Count;

    /// <summary>Треки, которые будут воспроизведены после текущего.</summary>
    public IReadOnlyList<MusicQueueEntry> Upcoming => _upcoming.ToArray();

    /// <summary>История воспроизведённых треков (от старых к новым).</summary>
    public IReadOnlyList<MusicQueueEntry> History => _history.ToArray();

    /// <summary>Первый трек очереди после текущего, если он есть.</summary>
    public MusicQueueEntry? PeekNext => _upcoming.First?.Value;

    /// <summary>
    ///     Добавляет треки в очередь согласно режиму.
    /// </summary>
    /// <param name="entries">Добавляемые записи в исходном порядке.</param>
    /// <param name="mode">Режим добавления.</param>
    public void Enqueue(IEnumerable<MusicQueueEntry> entries, MusicEnqueueMode mode)
    {
        var list = entries.ToList();
        if (list.Count == 0)
            return;

        if (mode == MusicEnqueueMode.Append)
        {
            foreach (var entry in list)
                _upcoming.AddLast(entry);
            return;
        }

        for (var i = list.Count - 1; i >= 0; i--)
            _upcoming.AddFirst(list[i]);
    }

    /// <summary>Извлекает первый трек из очереди после текущего.</summary>
    /// <returns>Извлечённая запись или <see langword="null" />, если очередь пуста.</returns>
    public MusicQueueEntry? PopNext()
    {
        var first = _upcoming.First;
        if (first is null)
            return null;

        _upcoming.RemoveFirst();
        return first.Value;
    }

    /// <summary>
    ///     Переводит текущий трек в историю и берёт следующий из очереди.
    /// </summary>
    /// <returns>Новый текущий трек или <see langword="null" />, если очередь закончилась.</returns>
    public MusicQueueEntry? AdvanceToNext()
    {
        if (Current is not null)
            AddToHistory(Current);

        Current = PopNext();
        return Current;
    }

    /// <summary>
    ///     Возвращает предыдущий трек из истории, поставив текущий первым в очередь.
    /// </summary>
    /// <returns><c>true</c>, если предыдущий трек найден.</returns>
    public bool TryPrevious()
    {
        if (_history.Count == 0)
            return false;

        var index = _history.Count - 1;
        var previous = _history[index];
        _history.RemoveAt(index);

        if (Current is not null)
            _upcoming.AddFirst(Current);

        Current = previous;
        return true;
    }

    /// <summary>
    ///     Меняет местами два трека в очереди будущих треков.
    /// </summary>
    /// <param name="firstIndex">Позиция первого трека (с 1).</param>
    /// <param name="secondIndex">Позиция второго трека (с 1).</param>
    /// <returns><c>true</c>, если обе позиции существуют.</returns>
    public bool SwapUpcoming(int firstIndex, int secondIndex)
    {
        var first = NodeAt(firstIndex);
        var second = NodeAt(secondIndex);
        if (first is null || second is null)
            return false;

        (first.Value, second.Value) = (second.Value, first.Value);
        return true;
    }

    /// <summary>
    ///     Удаляет трек из очереди будущих треков по позиции.
    /// </summary>
    /// <param name="index">Позиция трека (с 1).</param>
    /// <returns>Удалённая запись или <see langword="null" />, если позиция вне очереди.</returns>
    public MusicQueueEntry? RemoveUpcoming(int index)
    {
        var node = NodeAt(index);
        if (node is null)
            return null;

        _upcoming.Remove(node);
        return node.Value;
    }

    /// <summary>
    ///     Очищает очередь будущих треков; при необходимости удаляет и текущий трек.
    /// </summary>
    /// <param name="includeCurrent">Удалить ли также текущий трек.</param>
    /// <returns>Количество удалённых записей.</returns>
    public int Clean(bool includeCurrent)
    {
        var removed = _upcoming.Count;
        _upcoming.Clear();

        if (includeCurrent && Current is not null)
        {
            Current = null;
            removed++;
        }

        return removed;
    }

    /// <summary>Устанавливает текущий трек напрямую (например, первый трек из очереди).</summary>
    /// <param name="entry">Трек или <see langword="null" />, чтобы сбросить текущий.</param>
    public void SetCurrent(MusicQueueEntry? entry)
    {
        Current = entry;
    }

    /// <summary>
    ///     Восстанавливает состояние очереди из сохранённых данных.
    /// </summary>
    /// <param name="history">История воспроизведения (от старых к новым).</param>
    /// <param name="current">Текущий трек.</param>
    /// <param name="upcoming">Очередь следующих треков.</param>
    public void Restore(
        IEnumerable<MusicQueueEntry> history,
        MusicQueueEntry? current,
        IEnumerable<MusicQueueEntry> upcoming)
    {
        _history.Clear();
        foreach (var entry in history)
            AddToHistory(entry);

        Current = current;

        _upcoming.Clear();
        foreach (var entry in upcoming)
            _upcoming.AddLast(entry);
    }

    private void AddToHistory(MusicQueueEntry entry)
    {
        _history.Add(entry);
        if (_history.Count > MaxHistoryItems)
            _history.RemoveAt(0);
    }

    private LinkedListNode<MusicQueueEntry>? NodeAt(int index)
    {
        if (index < 1 || index > _upcoming.Count)
            return null;

        var node = _upcoming.First;
        for (var i = 1; i < index && node is not null; i++)
            node = node.Next;

        return node;
    }
}
