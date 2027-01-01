using System.Buffers.Binary;
using System.Text;
using CurlyBot.Clients.Media;
using CurlyBot.Contracts.Music;
using Discord;
using Discord.Audio;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Проигрыватель музыки из YouTube и Яндекс.Музыки для голосовых каналов Discord.
///     Хранит очередь, историю, текущий трек и состояние для каждого сервера,
///     поддерживает паузу, остановку, переключение треков и плавное затухание.
/// </summary>
public sealed class MusicPlayerService
{
    private readonly VoiceConnectionManager _connections;
    private readonly DiscordSocketClient _client;
    private readonly MusicQueueStore _store;
    private readonly YandexMusicResolver _yandexMusic;
    private readonly MusicAnnouncementService _announcements;
    private readonly ILogger<MusicPlayerService> _logger;
    private readonly string _ytDlpPath;
    private readonly int _musicStartTimeoutSeconds;
    private readonly int _musicTrackTimeoutSeconds;
    private readonly int _fadeOutMilliseconds;
    private readonly int _playbackBufferMilliseconds;
    private readonly int _suspendTimeoutSeconds;

    private readonly object _sessionsLock = new();
    private readonly Dictionary<ulong, GuildMusicSession> _sessions = new();
    private readonly object _restoreLock = new();
    private bool _restored;
    private bool _restoring;

    /// <summary>Создаёт сервис музыкального воспроизведения.</summary>
    /// <param name="config">Конфигурация приложения.</param>
    /// <param name="connections">Менеджер голосовых подключений Discord.</param>
    /// <param name="client">Клиент Discord для поиска каналов при восстановлении очередей.</param>
    /// <param name="yandexMusic">Сервис получения аудиопотока Яндекс.Музыки.</param>
    /// <param name="announcements">Сервис учёта и очистки сообщений о воспроизводимых треках.</param>
    /// <param name="logger">Журнал сервиса.</param>
    public MusicPlayerService(
        IConfiguration config,
        VoiceConnectionManager connections,
        DiscordSocketClient client,
        YandexMusicResolver yandexMusic,
        MusicAnnouncementService announcements,
        ILogger<MusicPlayerService> logger)
    {
        _connections = connections;
        _client = client;
        _yandexMusic = yandexMusic;
        _announcements = announcements;
        _logger = logger;

        var ytDlp = config["Music:YtDlpPath"];
        _ytDlpPath = string.IsNullOrWhiteSpace(ytDlp) ? "yt-dlp" : ytDlp;
        _musicStartTimeoutSeconds = ReadPositiveInt(config, "Music:StreamStartTimeoutSeconds", 60);
        _musicTrackTimeoutSeconds = ReadPositiveInt(config, "Music:TrackTimeoutSeconds", 1800);
        _fadeOutMilliseconds = ReadPositiveInt(config, "Music:FadeOutMilliseconds", 1500);
        _playbackBufferMilliseconds = ReadPositiveInt(config, "VoiceSettings:PlaybackBufferMilliseconds", 1000);
        _suspendTimeoutSeconds = ReadPositiveInt(config, "Music:SuspendTimeoutSeconds", 10);

        var statePath = config["Music:StatePath"];
        if (string.IsNullOrWhiteSpace(statePath))
            statePath = Path.Combine("Data", "music-queue.json");
        _store = new MusicQueueStore(statePath, logger);
    }

    /// <summary>
    ///     Добавляет треки в музыкальную очередь сервера.
    /// </summary>
    /// <param name="channel">Голосовой канал воспроизведения.</param>
    /// <param name="tracks">Треки в нужном порядке.</param>
    /// <param name="announceChannel">Текстовый канал для уведомлений.</param>
    /// <param name="requesterName">Имя пользователя, добавившего треки.</param>
    /// <param name="playlistTitle">Название ролика или плейлиста.</param>
    /// <param name="mode">Режим добавления в очередь.</param>
    /// <returns>Результат постановки в очередь.</returns>
    public async Task<MusicOperationResult> EnqueueAsync(
        IVoiceChannel channel,
        IReadOnlyList<MusicTrack> tracks,
        IMessageChannel? announceChannel,
        string? requesterName,
        string? playlistTitle,
        MusicEnqueueMode mode)
    {
        if (tracks.Count == 0)
            return new MusicOperationResult(false, "По ссылке не найдено ни одного трека.");

        var entries = tracks
            .Select(track => new MusicQueueEntry(track, requesterName, playlistTitle, announceChannel))
            .ToList();

        var session = GetOrCreateSession(channel.GuildId);
        MusicTrackStream? prefetchToDispose = null;

        lock (session.Sync)
        {
            session.Channel = channel;
            session.Queue.Enqueue(entries, mode);

            if (mode == MusicEnqueueMode.PlayNow)
            {
                if (session.State == MusicPlaybackState.Playing && session.Queue.Current is not null)
                {
                    // Текущий трек плавно затухает; новый начнётся после нуля громкости.
                    session.FadeOutRequested = true;
                    prefetchToDispose = TakePrefetchedLocked(session);
                    session.Signal();
                }
                else
                {
                    prefetchToDispose = TakePrefetchedLocked(session);
                    var next = session.Queue.AdvanceToNext();
                    session.State = next is not null ? MusicPlaybackState.Playing : MusicPlaybackState.Idle;
                    session.FadeOutRequested = false;
                    session.NeedsDisconnect = next is null;
                    session.TrackVersion++;
                    CancelActiveLocked(session);
                    session.Signal();
                }
            }
            else
            {
                if (mode == MusicEnqueueMode.PlayNext)
                    prefetchToDispose = TakePrefetchedLocked(session);

                if (session.State == MusicPlaybackState.Idle)
                {
                    if (session.Queue.Current is null)
                        session.Queue.SetCurrent(session.Queue.PopNext());

                    if (session.Queue.Current is not null)
                    {
                        session.State = MusicPlaybackState.Playing;
                        session.TrackVersion++;
                        session.NeedsDisconnect = false;
                        session.Signal();
                    }
                }
                else if (session.State == MusicPlaybackState.Playing)
                {
                    if (session.Queue.Current is null)
                    {
                        session.Queue.SetCurrent(session.Queue.PopNext());
                        if (session.Queue.Current is not null)
                        {
                            session.TrackVersion++;
                            session.Signal();
                        }
                    }

                    session.NeedsDisconnect = false;
                }
            }
        }

        if (prefetchToDispose is not null)
            await prefetchToDispose.DisposeAsync();

        _logger.LogInformation(
            "[VOICEMUSIC] EnqueueAsync: guild={GuildId}, channel={Channel}, mode={Mode}, tracks={Count}, requester={Requester}, playlist={Playlist}",
            channel.GuildId,
            channel.Name,
            mode,
            tracks.Count,
            requesterName ?? "<unknown>",
            playlistTitle ?? "<unknown>");

        PersistState();
        return new MusicOperationResult(true, string.Empty);
    }

    /// <summary>Ставит воспроизведение на паузу.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <returns>Результат операции.</returns>
    public Task<MusicOperationResult> PauseAsync(ulong guildId)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return Task.FromResult(new MusicOperationResult(false, "Сейчас ничего не воспроизводится."));

        lock (session.Sync)
        {
            if (session.State == MusicPlaybackState.Paused)
                return Task.FromResult(new MusicOperationResult(true, "⏸ Воспроизведение уже на паузе."));

            if (session.State != MusicPlaybackState.Playing)
                return Task.FromResult(new MusicOperationResult(false, "Сейчас ничего не воспроизводится."));

            session.State = MusicPlaybackState.Paused;
            session.Signal();
        }

        PersistState();
        return Task.FromResult(new MusicOperationResult(true, "⏸ Воспроизведение поставлено на паузу."));
    }

    /// <summary>Останавливает воспроизведение, сохраняя текущий трек и очередь.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <returns>Результат операции.</returns>
    public async Task<MusicOperationResult> StopAsync(ulong guildId)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return new MusicOperationResult(false, "Сейчас ничего не воспроизводится.");

        MusicTrackStream? prefetch;
        lock (session.Sync)
        {
            if (session.State is not (MusicPlaybackState.Playing or MusicPlaybackState.Paused))
                return new MusicOperationResult(false, "Сейчас ничего не воспроизводится.");

            session.State = MusicPlaybackState.Stopped;
            session.FadeOutRequested = false;
            session.TrackVersion++;
            prefetch = TakePrefetchedLocked(session);
            CancelActiveLocked(session);
            session.Signal();
        }

        if (prefetch is not null)
            await prefetch.DisposeAsync();

        PersistState();
        return new MusicOperationResult(true, "⏹ Воспроизведение остановлено. Команда /play_play запустит текущий трек заново.");
    }

    /// <summary>Продолжает воспроизведение после паузы или остановки.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <returns>Результат операции.</returns>
    public Task<MusicOperationResult> ResumeAsync(ulong guildId)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return Task.FromResult(new MusicOperationResult(false, "Очередь воспроизведения пуста."));

        MusicOperationResult result;
        lock (session.Sync)
        {
            if (session.State == MusicPlaybackState.Playing)
                return Task.FromResult(new MusicOperationResult(true, "▶ Воспроизведение уже идёт."));

            if (session.State == MusicPlaybackState.Paused)
            {
                session.State = MusicPlaybackState.Playing;
                session.NeedsDisconnect = false;
                session.Signal();
                result = new MusicOperationResult(true, "▶ Воспроизведение продолжено.");
            }
            else
            {
                if (session.Queue.Current is null)
                    session.Queue.SetCurrent(session.Queue.PopNext());

                if (session.Queue.Current is null)
                    return Task.FromResult(new MusicOperationResult(false, "Очередь воспроизведения пуста."));

                session.State = MusicPlaybackState.Playing;
                session.FadeOutRequested = false;
                session.NeedsDisconnect = false;
                session.TrackVersion++;
                CancelActiveLocked(session);
                session.Signal();
                result = new MusicOperationResult(true, "▶ Воспроизведение запущено.");
            }
        }

        PersistState();
        return Task.FromResult(result);
    }

    /// <summary>Переключает воспроизведение на следующий трек.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <returns>Результат операции.</returns>
    public async Task<MusicOperationResult> NextAsync(ulong guildId)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return new MusicOperationResult(false, "Очередь воспроизведения пуста.");

        MusicQueueEntry? next;
        MusicTrackStream? prefetch;
        lock (session.Sync)
        {
            if (session.Queue.Current is null && session.Queue.UpcomingCount == 0)
                return new MusicOperationResult(false, "Очередь воспроизведения пуста.");

            session.FadeOutRequested = false;
            prefetch = TakePrefetchedLocked(session);
            next = session.Queue.Current is null
                ? session.Queue.PopNext()
                : session.Queue.AdvanceToNext();
            session.Queue.SetCurrent(next);

            session.TrackVersion++;
            session.State = next is not null ? MusicPlaybackState.Playing : MusicPlaybackState.Idle;
            session.NeedsDisconnect = next is null;
            CancelActiveLocked(session);
            session.Signal();
        }

        if (prefetch is not null)
            await prefetch.DisposeAsync();

        PersistState();
        return next is not null
            ? new MusicOperationResult(true, $"⏭ Следующий трек: **{EscapeMarkdown(next.Track.Title)}**.")
            : new MusicOperationResult(true, "Очередь закончилась — следующих треков нет.");
    }

    /// <summary>Возвращает воспроизведение к предыдущему треку из истории.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <returns>Результат операции.</returns>
    public async Task<MusicOperationResult> PreviousAsync(ulong guildId)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return new MusicOperationResult(false, "История воспроизведения пуста.");

        MusicTrackStream? prefetch;
        string title;
        lock (session.Sync)
        {
            if (!session.Queue.TryPrevious())
                return new MusicOperationResult(false, "История воспроизведения пуста — предыдущего трека нет.");

            session.FadeOutRequested = false;
            prefetch = TakePrefetchedLocked(session);
            session.State = MusicPlaybackState.Playing;
            session.NeedsDisconnect = false;
            session.TrackVersion++;
            CancelActiveLocked(session);
            session.Signal();
            title = session.Queue.Current?.Track.Title ?? "Без названия";
        }

        if (prefetch is not null)
            await prefetch.DisposeAsync();

        PersistState();
        return new MusicOperationResult(true, $"⏮ Предыдущий трек: **{EscapeMarkdown(title)}**.");
    }

    /// <summary>
    ///     Очищает очередь будущих треков; при необходимости останавливает и удаляет текущий.
    /// </summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <param name="cleanCurrent">Очистить ли также текущий трек и остановить воспроизведение.</param>
    /// <returns>Результат операции.</returns>
    public async Task<MusicOperationResult> CleanAsync(ulong guildId, bool cleanCurrent)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return new MusicOperationResult(false, "Очередь воспроизведения уже пуста.");

        int removed;
        bool hadCurrent;
        MusicTrackStream? prefetch;
        lock (session.Sync)
        {
            removed = session.Queue.Clean(cleanCurrent);
            hadCurrent = session.Queue.Current is not null;
            session.FadeOutRequested = false;
            prefetch = TakePrefetchedLocked(session);

            if (cleanCurrent)
            {
                session.State = MusicPlaybackState.Idle;
                session.TrackVersion++;
                session.NeedsDisconnect = true;
                CancelActiveLocked(session);
            }

            session.Signal();
        }

        if (prefetch is not null)
            await prefetch.DisposeAsync();

        PersistState();
        if (removed == 0)
        {
            return new MusicOperationResult(
                true,
                hadCurrent
                    ? "Очередь следующих треков уже пуста; текущий трек продолжает играть."
                    : "Очередь воспроизведения уже пуста.");
        }

        return cleanCurrent
            ? new MusicOperationResult(true, "🧹 Очередь и текущее воспроизведение очищены.")
            : new MusicOperationResult(true, "🧹 Очередь очищена, текущий трек продолжает играть.");
    }

    /// <summary>
    ///     Меняет местами два трека в очереди будущих треков.
    /// </summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <param name="firstIndex">Позиция первого трека (с 1).</param>
    /// <param name="secondIndex">Позиция второго трека (с 1).</param>
    /// <returns>Результат операции.</returns>
    public async Task<MusicOperationResult> SwapQueueAsync(ulong guildId, int firstIndex, int secondIndex)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return new MusicOperationResult(false, "Очередь воспроизведения пуста.");

        string firstTitle;
        string secondTitle;
        MusicTrackStream? prefetch;
        lock (session.Sync)
        {
            var count = session.Queue.PositionCount;
            if (count == 0)
                return new MusicOperationResult(false, "Очередь воспроизведения пуста.");

            var hasCurrent = session.Queue.Current is not null;
            if (hasCurrent && count == 1)
                return new MusicOperationResult(false, "Очередь следующих треков пуста: сейчас играет только текущий трек.");

            if (hasCurrent && (firstIndex == 1 || secondIndex == 1))
            {
                return new MusicOperationResult(
                    false,
                    $"Текущий трек (позиция 1) не переставляется. Укажите позиции следующих треков: 2–{count}.");
            }

            if (firstIndex < 1 || firstIndex > count || secondIndex < 1 || secondIndex > count)
                return new MusicOperationResult(false, $"Укажите позиции треков от 1 до {count}.");

            var offset = hasCurrent ? 1 : 0;
            var upcomingFirst = firstIndex - offset;
            var upcomingSecond = secondIndex - offset;
            if (firstIndex == secondIndex)
            {
                var title = session.Queue.Upcoming[upcomingFirst - 1].Track.Title;
                return new MusicOperationResult(
                    true,
                    $"Позиции совпадают — трек **{EscapeMarkdown(title)}** остался на месте.");
            }

            firstTitle = session.Queue.Upcoming[upcomingFirst - 1].Track.Title;
            secondTitle = session.Queue.Upcoming[upcomingSecond - 1].Track.Title;
            session.Queue.SwapUpcoming(upcomingFirst, upcomingSecond);
            prefetch = TakeInvalidPrefetchedLocked(session);
            session.Signal();
        }

        if (prefetch is not null)
            await prefetch.DisposeAsync();

        PersistState();
        return new MusicOperationResult(
            true,
            $"🔀 Треки переставлены: **{firstIndex}.** {EscapeMarkdown(firstTitle)} ↔ **{secondIndex}.** {EscapeMarkdown(secondTitle)}.");
    }

    /// <summary>
    ///     Удаляет трек из очереди будущих треков по позиции.
    /// </summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <param name="index">Позиция трека (с 1).</param>
    /// <returns>Результат операции.</returns>
    public async Task<MusicOperationResult> RemoveFromQueueAsync(ulong guildId, int index)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return new MusicOperationResult(false, "Очередь воспроизведения пуста.");

        string message;
        MusicTrackStream? prefetch;
        lock (session.Sync)
        {
            var count = session.Queue.PositionCount;
            if (count == 0)
                return new MusicOperationResult(false, "Очередь воспроизведения пуста.");

            if (index < 1 || index > count)
                return new MusicOperationResult(false, $"Укажите позицию трека от 1 до {count}.");

            if (session.Queue.Current is not null && index == 1)
            {
                var currentTitle = session.Queue.Current.Track.Title;
                var next = session.Queue.PopNext();
                session.Queue.SetCurrent(next);
                session.FadeOutRequested = false;
                prefetch = TakePrefetchedLocked(session);
                session.TrackVersion++;
                session.State = next is not null ? MusicPlaybackState.Playing : MusicPlaybackState.Idle;
                session.NeedsDisconnect = next is null;
                CancelActiveLocked(session);
                session.Signal();

                message = next is not null
                    ? $"🗑 Текущий трек **{EscapeMarkdown(currentTitle)}** удалён; сейчас играет **{EscapeMarkdown(next.Track.Title)}**."
                    : $"🗑 Трек **{EscapeMarkdown(currentTitle)}** удалён; очередь закончилась — воспроизведение остановлено.";
            }
            else
            {
                var upcomingIndex = session.Queue.Current is not null ? index - 1 : index;
                var removed = session.Queue.RemoveUpcoming(upcomingIndex);
                if (removed is null)
                    return new MusicOperationResult(false, $"Укажите позицию трека от 1 до {count}.");

                var remaining = session.Queue.UpcomingCount;
                prefetch = TakeInvalidPrefetchedLocked(session);
                session.Signal();
                message = $"🗑 Трек **{EscapeMarkdown(removed.Track.Title)}** удалён из очереди. Следующих треков осталось: {remaining}.";
            }
        }

        if (prefetch is not null)
            await prefetch.DisposeAsync();

        PersistState();
        return new MusicOperationResult(true, message);
    }

    /// <summary>Возвращает снимок музыкальной очереди сервера.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <returns>Снимок состояния очереди.</returns>
    public MusicQueueSnapshot GetSnapshot(ulong guildId)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
        {
            return new MusicQueueSnapshot(
                false,
                MusicPlaybackState.Idle,
                null,
                null,
                Array.Empty<MusicTrackInfo>(),
                Array.Empty<MusicTrackInfo>(),
                false);
        }

        lock (session.Sync)
        {
            var hasSession = session.Queue.Current is not null || session.Queue.UpcomingCount > 0;
            return new MusicQueueSnapshot(
                hasSession,
                session.State,
                session.Channel?.Name,
                session.Queue.Current is { } current ? ToInfo(current) : null,
                session.Queue.Upcoming.Select(ToInfo).ToArray(),
                session.Queue.History.Select(ToInfo).ToArray(),
                session.SuspendedByVoice);
        }
    }

    /// <summary>Проверяет, есть ли в сервере активная или непустая музыкальная сессия.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <returns><c>true</c>, если сессия содержит текущий или будущие треки.</returns>
    public bool IsActiveInGuild(ulong guildId)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return false;

        lock (session.Sync)
        {
            return session.Queue.Current is not null || session.Queue.UpcomingCount > 0;
        }
    }

    /// <summary>
    ///     Обрабатывает ручное перемещение бота администратором в другой голосовой канал.
    ///     Продолжает воспроизведение уже в новом канале, не меняя канал по умолчанию.
    /// </summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <param name="newChannel">Канал, в который перемещён бот.</param>
    public void HandleBotMoved(ulong guildId, IVoiceChannel newChannel)
    {
        _connections.UpdateConnectionChannel(guildId, newChannel);

        if (!_sessions.TryGetValue(guildId, out var session))
            return;

        lock (session.Sync)
        {
            if (session.Channel?.Id == newChannel.Id)
                return;

            session.Channel = newChannel;
            session.Signal();
        }

        _logger.LogInformation(
            "[VOICEMUSIC] Бот перемещён администратором в канал {Channel} ({ChannelId}) сервера {GuildId} — продолжаем воспроизведение там",
            newChannel.Name,
            newChannel.Id,
            guildId);
        PersistState();
    }

    /// <summary>
    ///     Восстанавливает сохранённые очереди после подключения бота к Discord.
    ///     Вызывается из события <c>Ready</c>; повторные вызовы игнорируются.
    /// </summary>
    public void RestorePersistedState()
    {
        lock (_restoreLock)
        {
            if (_restored || _restoring)
                return;

            _restoring = true;
        }

        try
        {
            var saved = _store.Load();
            var restored = 0;
            foreach (var guildState in saved.Guilds)
            {
                try
                {
                    if (RestoreGuildQueue(guildState))
                        restored++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "[VOICEMUSIC] Ошибка восстановления очереди сервера {GuildId}",
                        guildState.GuildId);
                }
            }

            _logger.LogInformation(
                "[VOICEMUSIC] Восстановлено музыкальных очередей из {Path}: {Count}",
                _store.FilePath,
                restored);

            lock (_restoreLock)
                _restored = true;

            PersistState();
        }
        finally
        {
            lock (_restoreLock)
                _restoring = false;
        }
    }

    private bool RestoreGuildQueue(PersistedGuildQueue saved)
    {
        var guild = _client.GetGuild(saved.GuildId);
        if (guild is null)
        {
            _logger.LogWarning(
                "[VOICEMUSIC] Не удалось восстановить очередь: сервер {GuildId} не найден",
                saved.GuildId);
            return false;
        }

        IVoiceChannel? channel = null;
        if (saved.VoiceChannelId != 0)
            channel = guild.GetChannel(saved.VoiceChannelId) as IVoiceChannel;

        if (channel is null && !string.IsNullOrWhiteSpace(saved.VoiceChannelName))
        {
            channel = guild.VoiceChannels.FirstOrDefault(
                c => c.Name.Equals(saved.VoiceChannelName, StringComparison.OrdinalIgnoreCase));
        }

        channel ??= guild.VoiceChannels.FirstOrDefault(
            c => c.Name.Equals("Житьё-Бытьё", StringComparison.OrdinalIgnoreCase));

        if (channel is null)
        {
            _logger.LogWarning(
                "[VOICEMUSIC] Не удалось восстановить очередь сервера {GuildId}: голосовой канал недоступен",
                saved.GuildId);
            return false;
        }

        var current = FromPersisted(saved.Current);
        var upcoming = saved.Upcoming
            .Select(FromPersisted)
            .Where(entry => entry is not null)
            .Select(entry => entry!)
            .ToList();
        var history = saved.History
            .Select(FromPersisted)
            .Where(entry => entry is not null)
            .Select(entry => entry!)
            .ToList();

        if (current is null && upcoming.Count == 0)
            return false;

        var session = GetOrCreateSession(saved.GuildId);
        lock (session.Sync)
        {
            session.Queue.Restore(history, current, upcoming);
            session.Channel = channel;
            session.FadeOutRequested = false;
            session.NeedsDisconnect = false;

            var state = saved.State;
            if (state == MusicPlaybackState.Playing && session.Queue.Current is null)
                session.Queue.SetCurrent(session.Queue.PopNext());

            if (session.Queue.Current is null &&
                state is MusicPlaybackState.Playing or MusicPlaybackState.Paused)
            {
                state = MusicPlaybackState.Idle;
            }

            session.State = state;
            session.TrackVersion++;
            session.Signal();
        }

        _logger.LogInformation(
            "[VOICEMUSIC] Очередь сервера {GuildId} восстановлена: состояние={State}, впереди={Upcoming}, история={History}, канал={Channel}",
            saved.GuildId,
            session.State,
            session.Queue.UpcomingCount,
            session.Queue.HistoryCount,
            channel.Name);
        return true;
    }

    /// <summary>
    ///     Временно приостанавливает музыкальный поток на сервере, чтобы озвучить
    ///     приветствие или команду /talk в другом канале.
    /// </summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <returns>Дескриптор приостановки для последующего возобновления.</returns>
    internal async Task<MusicVoiceSuspension> SuspendForVoiceAsync(ulong guildId)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return new MusicVoiceSuspension(guildId, false);

        TaskCompletionSource? wait = null;
        lock (session.Sync)
        {
            if (session.SuspendDepth > 0)
                return new MusicVoiceSuspension(guildId, false);

            session.SuspendDepth = 1;
            session.SuspendedByVoice = true;
            if (session.PlaybackRunning)
            {
                wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                session.SuspensionReady = wait;
            }

            session.Signal();
        }

        if (wait is not null)
        {
            try
            {
                await wait.Task.WaitAsync(TimeSpan.FromSeconds(_suspendTimeoutSeconds));
            }
            catch (TimeoutException)
            {
                _logger.LogWarning(
                    "[VOICEMUSIC] Музыка в сервере {GuildId} не остановилась за {Timeout} сек. — прерываем текущий трек",
                    guildId,
                    _suspendTimeoutSeconds);
                lock (session.Sync)
                {
                    CancelActiveLocked(session);
                }

                try
                {
                    await wait.Task.WaitAsync(TimeSpan.FromSeconds(_suspendTimeoutSeconds));
                }
                catch (TimeoutException)
                {
                    _logger.LogWarning(
                        "[VOICEMUSIC] Не удалось дождаться освобождения голосового потока в сервере {GuildId}",
                        guildId);
                }
            }
        }

        return new MusicVoiceSuspension(guildId, true);
    }

    /// <summary>Возобновляет музыкальный поток после озвучки.</summary>
    /// <param name="suspension">Дескриптор, полученный при приостановке.</param>
    internal Task ResumeAfterVoiceAsync(MusicVoiceSuspension suspension)
    {
        if (!suspension.Suspended)
            return Task.CompletedTask;

        if (!_sessions.TryGetValue(suspension.GuildId, out var session))
            return Task.CompletedTask;

        lock (session.Sync)
        {
            session.SuspendDepth = Math.Max(0, session.SuspendDepth - 1);
            if (session.SuspendDepth == 0)
            {
                session.SuspendedByVoice = false;
                session.SuspensionReady = null;
                session.Signal();
            }
        }

        return Task.CompletedTask;
    }

    private GuildMusicSession GetOrCreateSession(ulong guildId)
    {
        lock (_sessionsLock)
        {
            if (_sessions.TryGetValue(guildId, out var existing))
                return existing;

            var session = new GuildMusicSession(guildId);
            _sessions[guildId] = session;
            session.Worker = Task.Run(() => RunSessionAsync(session));
            return session;
        }
    }

    private async Task RunSessionAsync(GuildMusicSession session)
    {
        var ct = session.ShutdownCts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                MusicQueueEntry? entry = null;
                long version = 0;
                var shouldDisconnect = false;

                lock (session.Sync)
                {
                    if (session.NeedsDisconnect &&
                        !session.SuspendedByVoice &&
                        session.State == MusicPlaybackState.Idle &&
                        session.Queue.Current is null &&
                        session.Queue.UpcomingCount == 0)
                    {
                        session.NeedsDisconnect = false;
                        shouldDisconnect = true;
                    }
                    else if (session.State == MusicPlaybackState.Playing &&
                             !session.SuspendedByVoice &&
                             session.Queue.Current is not null &&
                             session.Channel is not null)
                    {
                        entry = session.Queue.Current;
                        version = session.TrackVersion;
                    }
                }

                if (shouldDisconnect)
                {
                    await _connections.DisconnectGuildSafeAsync(session.GuildId);
                    continue;
                }

                if (entry is null)
                {
                    await session.Wake.WaitAsync(ct);
                    continue;
                }

                await PlayTrackAsync(session, entry, version, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Остановка сервиса.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[VOICEMUSIC] Непредвиденная ошибка музыкального проигрывателя сервера {GuildId}", session.GuildId);
        }
    }

    private async Task PlayTrackAsync(
        GuildMusicSession session,
        MusicQueueEntry entry,
        long version,
        CancellationToken shutdownToken)
    {
        var announce = false;
        lock (session.Sync)
        {
            if (session.TrackVersion != version ||
                session.State != MusicPlaybackState.Playing ||
                session.SuspendedByVoice ||
                !ReferenceEquals(session.Queue.Current, entry))
            {
                return;
            }

            if (session.LastAnnouncedVersion != version)
            {
                session.LastAnnouncedVersion = version;
                announce = true;
            }

            session.PlaybackRunning = true;
        }

        if (announce)
            await AnnounceNowPlayingAsync(entry);

        MusicTrackStream? stream = null;
        DiscordOutput? output = null;
        CancellationTokenSource? activeCts = null;
        CancellationTokenSource? timeoutCts = null;
        var completedNormally = false;

        try
        {
            activeCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(activeCts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(_musicStartTimeoutSeconds));

            lock (session.Sync)
            {
                if (session.TrackVersion != version)
                    return;
                session.ActiveTrackCts = activeCts;
            }

            stream = await GetOrStartStreamAsync(session, entry, activeCts.Token);

            var buffer = new byte[16 * 1024];
            long fadeProcessed = 0;
            long fadeTotal = 0;
            var gotAudio = false;

            while (true)
            {
                if (shutdownToken.IsCancellationRequested)
                    return;

                bool paused;
                bool suspended;
                bool fadeActive;
                bool versionChanged;
                IVoiceChannel? desiredChannel;
                lock (session.Sync)
                {
                    versionChanged = session.TrackVersion != version;
                    paused = session.State == MusicPlaybackState.Paused;
                    suspended = session.SuspendedByVoice;
                    fadeActive = session.FadeOutRequested;
                    desiredChannel = session.Channel;
                }

                if (versionChanged)
                    return;

                if (paused || suspended)
                {
                    DisposeOutput(ref output);
                    if (suspended)
                        AcknowledgeSuspended(session);

                    await session.Wake.WaitAsync(activeCts.Token);
                    continue;
                }

                if (desiredChannel is null)
                    return;

                if (output is not null && output.ChannelId != desiredChannel.Id)
                {
                    DisposeOutput(ref output);
                    continue;
                }

                if (output is null)
                {
                    var client = await _connections.GetOrConnectAsync(desiredChannel);

                    var skipCreate = false;
                    lock (session.Sync)
                    {
                        if (session.TrackVersion != version)
                            return;
                        skipCreate = session.State != MusicPlaybackState.Playing || session.SuspendedByVoice;
                    }

                    if (skipCreate)
                        continue;

                    output = new DiscordOutput(client, desiredChannel.Id, _playbackBufferMilliseconds);
                }

                if (fadeActive)
                {
                    if (fadeTotal <= 0)
                        fadeTotal = Math.Max(1L, (long)_fadeOutMilliseconds * 192L);
                    await EnsurePrefetchedNextAsync(session, activeCts.Token);
                }

                int read;
                try
                {
                    read = await stream.Output.ReadAsync(buffer.AsMemory(0, buffer.Length), timeoutCts.Token);
                }
                catch (OperationCanceledException) when (!shutdownToken.IsCancellationRequested && activeCts.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException) when (!shutdownToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Воспроизведение трека не уложилось в лимит времени (старт {_musicStartTimeoutSeconds} сек., трек {_musicTrackTimeoutSeconds} сек.).");
                }

                if (read == 0)
                {
                    await stream.ValidateCompletionAsync(activeCts.Token);
                    await output.Stream.FlushAsync(activeCts.Token);
                    CompleteTrack(session, version);
                    completedNormally = true;
                    return;
                }

                if (!gotAudio)
                {
                    gotAudio = true;
                    stream.MarkGotAudio();
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(_musicTrackTimeoutSeconds));
                }

                var fadeFinished = false;
                if (fadeActive && fadeTotal > 0)
                    fadeFinished = ApplyFade(buffer, read, ref fadeProcessed, fadeTotal);

                await output.Stream.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token);

                if (fadeFinished)
                {
                    await output.Stream.FlushAsync(activeCts.Token);
                    CompleteFadeOut(session, version);
                    completedNormally = true;
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            // Сервис остановлен.
        }
        catch (OperationCanceledException) when (activeCts?.IsCancellationRequested == true)
        {
            // Трек прерван командой управления или принудительной приостановкой.
        }
        catch (OperationCanceledException)
        {
            await HandleTrackErrorAsync(
                session,
                entry,
                version,
                new TimeoutException(
                    $"Воспроизведение трека не уложилось в лимит времени (старт {_musicStartTimeoutSeconds} сек., трек {_musicTrackTimeoutSeconds} сек.)"));
        }
        catch (Exception ex)
        {
            await HandleTrackErrorAsync(session, entry, version, ex);
        }
        finally
        {
            DisposeOutput(ref output);
            AcknowledgeSuspended(session);

            lock (session.Sync)
            {
                if (ReferenceEquals(session.ActiveTrackCts, activeCts))
                    session.ActiveTrackCts = null;
                session.PlaybackRunning = false;
            }

            try
            {
                activeCts?.Cancel();
            }
            catch
            {
                // ignored
            }

            timeoutCts?.Dispose();
            activeCts?.Dispose();

            if (stream is not null)
                await stream.DisposeAsync();

            if (!completedNormally && shutdownToken.IsCancellationRequested)
                _logger.LogDebug("[VOICEMUSIC] Воспроизведение прервано остановкой сервиса");
        }
    }

    private async Task<MusicTrackStream> GetOrStartStreamAsync(
        GuildMusicSession session,
        MusicQueueEntry entry,
        CancellationToken cancellationToken)
    {
        MusicTrackStream? prefetched = null;
        MusicTrackStream? stale = null;
        lock (session.Sync)
        {
            if (session.PrefetchedStream is not null)
            {
                if (string.Equals(session.PrefetchedUrl, entry.Track.Url, StringComparison.Ordinal))
                    prefetched = session.PrefetchedStream;
                else
                    stale = session.PrefetchedStream;

                session.PrefetchedStream = null;
                session.PrefetchedUrl = null;
            }
        }

        if (stale is not null)
            await stale.DisposeAsync();

        if (prefetched is not null)
            return prefetched;

        var streamUrl = await ResolveStreamUrlAsync(entry.Track.Url, cancellationToken);
        return MusicTrackStream.Start(_ytDlpPath, streamUrl, _logger);
    }

    private async Task EnsurePrefetchedNextAsync(
        GuildMusicSession session,
        CancellationToken cancellationToken)
    {
        MusicQueueEntry? next;
        MusicTrackStream? stale = null;
        lock (session.Sync)
        {
            if (!session.FadeOutRequested)
                return;

            next = session.Queue.PeekNext;
            if (next is null)
                return;

            if (session.PrefetchedStream is not null &&
                string.Equals(session.PrefetchedUrl, next.Track.Url, StringComparison.Ordinal))
            {
                return;
            }

            if (session.PrefetchedStream is not null)
            {
                stale = session.PrefetchedStream;
                session.PrefetchedStream = null;
                session.PrefetchedUrl = null;
            }
        }

        if (stale is not null)
            await stale.DisposeAsync();

        MusicTrackStream started;
        try
        {
            var streamUrl = await ResolveStreamUrlAsync(next.Track.Url, cancellationToken);
            started = MusicTrackStream.Start(_ytDlpPath, streamUrl, _logger);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[VOICEMUSIC] Не удалось заранее подготовить следующий трек {Url}", next.Track.Url);
            return;
        }

        var stored = false;
        lock (session.Sync)
        {
            if (session.FadeOutRequested &&
                string.Equals(session.Queue.PeekNext?.Track.Url, next.Track.Url, StringComparison.Ordinal) &&
                session.PrefetchedStream is null)
            {
                session.PrefetchedStream = started;
                session.PrefetchedUrl = next.Track.Url;
                stored = true;
            }
        }

        if (!stored)
            await started.DisposeAsync();
    }

    private void CompleteTrack(GuildMusicSession session, long version)
    {
        lock (session.Sync)
        {
            if (session.TrackVersion != version)
                return;

            session.FadeOutRequested = false;
            var next = session.Queue.AdvanceToNext();
            session.TrackVersion++;
            session.State = next is not null ? MusicPlaybackState.Playing : MusicPlaybackState.Idle;
            if (next is null)
                session.NeedsDisconnect = true;
            session.Signal();
        }

        PersistState();
    }

    private void CompleteFadeOut(GuildMusicSession session, long version)
    {
        lock (session.Sync)
        {
            if (session.TrackVersion != version)
                return;

            session.FadeOutRequested = false;
            var next = session.Queue.AdvanceToNext();
            session.TrackVersion++;
            session.State = next is not null ? MusicPlaybackState.Playing : MusicPlaybackState.Idle;
            if (next is null)
                session.NeedsDisconnect = true;
            session.Signal();
        }

        PersistState();
    }

    private async Task HandleTrackErrorAsync(
        GuildMusicSession session,
        MusicQueueEntry entry,
        long version,
        Exception error)
    {
        _logger.LogWarning(
            error,
            "[VOICEMUSIC] Ошибка воспроизведения трека {Title} ({Url})",
            entry.Track.Title,
            entry.Track.Url);

        await SendAnnounceAsync(
            entry.AnnounceChannel,
            $"⚠ Не удалось воспроизвести трек **{EscapeMarkdown(entry.Track.Title)}**: {EscapeMarkdown(error.Message)}");

        lock (session.Sync)
        {
            if (session.TrackVersion != version)
                return;

            session.FadeOutRequested = false;
            var next = session.Queue.AdvanceToNext();
            session.TrackVersion++;
            session.State = next is not null ? MusicPlaybackState.Playing : MusicPlaybackState.Idle;
            if (next is null)
                session.NeedsDisconnect = true;
            session.Signal();
        }

        PersistState();
        if (!_connections.IsConnected(session.GuildId))
            await _connections.DisconnectGuildSafeAsync(session.GuildId);
    }

    private async Task AnnounceNowPlayingAsync(MusicQueueEntry entry)
    {
        if (entry.AnnounceChannel is null)
            return;

        var title = EscapeMarkdown(entry.Track.Title);
        var author = string.IsNullOrWhiteSpace(entry.Track.Author)
            ? string.Empty
            : $" — {EscapeMarkdown(entry.Track.Author)}";
        var duration = entry.Track.Duration is { } length
            ? $" [{FormatDuration(length)}]"
            : string.Empty;

        await SendAnnounceAsync(
            entry.AnnounceChannel,
            $"▶ Сейчас играет: **{title}**{author}{duration}\n<{entry.Track.Url}>");
    }

    private async Task SendAnnounceAsync(IMessageChannel? channel, string message)
    {
        if (channel is null)
            return;

        var target = ResolveAnnounceChannel(channel);
        try
        {
            var sent = await target.SendMessageAsync(message);
            if (target is IGuildChannel)
                _announcements.Register(target.Id, sent.Id);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[VOICEMUSIC] Не удалось отправить сообщение о музыке");
        }
    }

    private static IMessageChannel ResolveAnnounceChannel(IMessageChannel channel)
    {
        if (channel is SocketGuildChannel guildChannel)
        {
            var musicChannel = guildChannel.Guild.TextChannels.FirstOrDefault(
                c => c.Name.Equals("Музыка", StringComparison.OrdinalIgnoreCase));
            if (musicChannel is not null)
                return musicChannel;
        }

        return channel;
    }

    private static bool ApplyFade(byte[] buffer, int count, ref long processedBytes, long totalBytes)
    {
        for (var i = 0; i + 1 < count; i += 2)
        {
            var position = processedBytes + i;
            var gain = position >= totalBytes ? 0d : 1d - (double)position / totalBytes;
            var sample = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i, 2));
            var scaled = (int)Math.Round(sample * gain);
            if (scaled > short.MaxValue)
                scaled = short.MaxValue;
            if (scaled < short.MinValue)
                scaled = short.MinValue;
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i, 2), (short)scaled);
        }

        processedBytes += count;
        return processedBytes >= totalBytes;
    }

    private static void DisposeOutput(ref DiscordOutput? output)
    {
        var current = output;
        if (current is null)
            return;

        output = null;
        current.Dispose();
    }

    private static void AcknowledgeSuspended(GuildMusicSession session)
    {
        TaskCompletionSource? ready = null;
        lock (session.Sync)
        {
            if (session.SuspendedByVoice && session.SuspensionReady is not null)
            {
                ready = session.SuspensionReady;
                session.SuspensionReady = null;
            }
        }

        ready?.TrySetResult();
    }

    private async Task<string> ResolveStreamUrlAsync(
        string trackUrl,
        CancellationToken cancellationToken)
    {
        if (!YandexMusicResolver.IsYandexTrackUrl(trackUrl))
            return trackUrl;

        return await _yandexMusic.ResolveStreamUrlAsync(trackUrl, cancellationToken);
    }

    private static MusicTrackStream? TakePrefetchedLocked(GuildMusicSession session)
    {
        var stream = session.PrefetchedStream;
        session.PrefetchedStream = null;
        session.PrefetchedUrl = null;
        return stream;
    }

    private static MusicTrackStream? TakeInvalidPrefetchedLocked(GuildMusicSession session)
    {
        if (session.PrefetchedStream is null)
            return null;

        var nextUrl = session.Queue.PeekNext?.Track.Url;
        if (string.Equals(session.PrefetchedUrl, nextUrl, StringComparison.Ordinal))
            return null;

        return TakePrefetchedLocked(session);
    }

    private void PersistState()
    {
        lock (_restoreLock)
        {
            if (!_restored)
                return;
        }

        List<GuildMusicSession> sessions;
        lock (_sessionsLock)
            sessions = _sessions.Values.ToList();

        var snapshot = new PersistedMusicState();
        foreach (var session in sessions)
        {
            lock (session.Sync)
            {
                var current = session.Queue.Current;
                var upcoming = session.Queue.Upcoming;
                if (current is null && upcoming.Count == 0)
                    continue;

                snapshot.Guilds.Add(new PersistedGuildQueue
                {
                    GuildId = session.GuildId,
                    VoiceChannelId = session.Channel?.Id ?? 0,
                    VoiceChannelName = session.Channel?.Name,
                    State = session.State,
                    Current = ToPersisted(current),
                    Upcoming = upcoming
                        .Select(ToPersisted)
                        .Where(entry => entry is not null)
                        .Select(entry => entry!)
                        .ToList(),
                    History = session.Queue.History
                        .Select(ToPersisted)
                        .Where(entry => entry is not null)
                        .Select(entry => entry!)
                        .ToList()
                });
            }
        }

        _store.Save(snapshot);
    }

    private static PersistedQueueEntry? ToPersisted(MusicQueueEntry? entry)
    {
        if (entry is null)
            return null;

        return new PersistedQueueEntry
        {
            Title = entry.Track.Title,
            Url = entry.Track.Url,
            DurationTicks = entry.Track.Duration?.Ticks,
            Author = entry.Track.Author,
            RequesterName = entry.RequesterName,
            PlaylistTitle = entry.PlaylistTitle,
            AnnounceChannelId = entry.AnnounceChannel?.Id
        };
    }

    private MusicQueueEntry? FromPersisted(PersistedQueueEntry? entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.Url))
            return null;

        IMessageChannel? announceChannel = null;
        if (entry.AnnounceChannelId is { } channelId)
            announceChannel = _client.GetChannel(channelId) as IMessageChannel;

        var title = string.IsNullOrWhiteSpace(entry.Title) ? entry.Url : entry.Title;
        var track = new MusicTrack(
            title,
            entry.Url,
            entry.DurationTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null,
            entry.Author);

        return new MusicQueueEntry(
            track,
            entry.RequesterName,
            entry.PlaylistTitle,
            announceChannel);
    }

    private static void CancelActiveLocked(GuildMusicSession session)
    {
        try
        {
            session.ActiveTrackCts?.Cancel();
        }
        catch
        {
            // ignored
        }
    }

    private static MusicTrackInfo ToInfo(MusicQueueEntry entry)
        => new(entry.Track.Title, entry.Track.Url, entry.Track.Duration, entry.Track.Author);

    private static string FormatDuration(TimeSpan duration)
        => duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}"
            : $"{duration.Minutes}:{duration.Seconds:D2}";

    private static string EscapeMarkdown(string? value)
    {
        var text = string.IsNullOrWhiteSpace(value) ? "Без названия" : value;
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '*' or '_' or '~' or '`' or '|' or '>' or '#' or '[' or ']' or '(' or ')' or '\\')
                builder.Append('\\');
            builder.Append(ch);
        }

        return builder.ToString();
    }

    private int ReadPositiveInt(IConfiguration config, string key, int defaultValue)
    {
        var raw = config[key];
        if (!int.TryParse(raw, out var value) || value <= 0)
        {
            _logger.LogWarning(
                "[VOICEINIT] {Key} отсутствует или некорректен. Используем значение по умолчанию: {Default}",
                key,
                defaultValue);
            return defaultValue;
        }

        _logger.LogInformation("[VOICEINIT] {Key} загружен из конфигурации: {Value}", key, value);
        return value;
    }

    private sealed class DiscordOutput : IDisposable
    {
        private readonly AudioOutStream _stream;

        public DiscordOutput(IAudioClient client, ulong channelId, int bufferMillis)
        {
            ChannelId = channelId;
            _stream = client.CreatePCMStream(AudioApplication.Music, bufferMillis: bufferMillis);
        }

        public ulong ChannelId { get; }

        public AudioOutStream Stream => _stream;

        public void Dispose()
        {
            try
            {
                _stream.Dispose();
            }
            catch
            {
                // ignored
            }
        }
    }

    private sealed class GuildMusicSession
    {
        public GuildMusicSession(ulong guildId)
        {
            GuildId = guildId;
        }

        public ulong GuildId { get; }
        public object Sync { get; } = new();
        public MusicPlaybackQueue Queue { get; } = new();
        public SemaphoreSlim Wake { get; } = new(0, int.MaxValue);
        public CancellationTokenSource ShutdownCts { get; } = new();

        public IVoiceChannel? Channel;
        public MusicPlaybackState State = MusicPlaybackState.Idle;
        public long TrackVersion;
        public long LastAnnouncedVersion = -1;
        public bool FadeOutRequested;
        public bool NeedsDisconnect;
        public bool SuspendedByVoice;
        public int SuspendDepth;
        public bool PlaybackRunning;
        public TaskCompletionSource? SuspensionReady;
        public CancellationTokenSource? ActiveTrackCts;
        public MusicTrackStream? PrefetchedStream;
        public string? PrefetchedUrl;
        public Task? Worker;

        public void Signal()
        {
            try
            {
                Wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // Всего лишь лишний сигнал пробуждения.
            }
            catch (ObjectDisposedException)
            {
                // Сессия уже остановлена.
            }
        }
    }
}

/// <summary>Дескриптор временной приостановки музыки ради голосовой озвучки.</summary>
/// <param name="GuildId">Идентификатор сервера.</param>
/// <param name="Suspended">Была ли приостановка выполнена.</param>
internal sealed record MusicVoiceSuspension(ulong GuildId, bool Suspended);
