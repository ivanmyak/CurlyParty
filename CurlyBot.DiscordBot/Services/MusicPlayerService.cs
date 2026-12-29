using System.Buffers.Binary;
using System.Text;
using CurlyBot.Contracts.Music;
using Discord;
using Discord.Audio;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Проигрыватель YouTube-музыки для голосовых каналов Discord.
///     Хранит очередь, историю, текущий трек и состояние для каждого сервера,
///     поддерживает паузу, остановку, переключение треков и плавное затухание.
/// </summary>
public sealed class MusicPlayerService
{
    private readonly VoiceConnectionManager _connections;
    private readonly ILogger<MusicPlayerService> _logger;
    private readonly string _ytDlpPath;
    private readonly int _musicStartTimeoutSeconds;
    private readonly int _musicTrackTimeoutSeconds;
    private readonly int _fadeOutMilliseconds;
    private readonly int _playbackBufferMilliseconds;
    private readonly int _suspendTimeoutSeconds;

    private readonly object _sessionsLock = new();
    private readonly Dictionary<ulong, GuildMusicSession> _sessions = new();

    /// <summary>Создаёт сервис музыкального воспроизведения.</summary>
    /// <param name="config">Конфигурация приложения.</param>
    /// <param name="connections">Менеджер голосовых подключений Discord.</param>
    /// <param name="logger">Журнал сервиса.</param>
    public MusicPlayerService(
        IConfiguration config,
        VoiceConnectionManager connections,
        ILogger<MusicPlayerService> logger)
    {
        _connections = connections;
        _logger = logger;

        var ytDlp = config["Music:YtDlpPath"];
        _ytDlpPath = string.IsNullOrWhiteSpace(ytDlp) ? "yt-dlp" : ytDlp;
        _musicStartTimeoutSeconds = ReadPositiveInt(config, "Music:StreamStartTimeoutSeconds", 60);
        _musicTrackTimeoutSeconds = ReadPositiveInt(config, "Music:TrackTimeoutSeconds", 1800);
        _fadeOutMilliseconds = ReadPositiveInt(config, "Music:FadeOutMilliseconds", 1500);
        _playbackBufferMilliseconds = ReadPositiveInt(config, "VoiceSettings:PlaybackBufferMilliseconds", 1000);
        _suspendTimeoutSeconds = ReadPositiveInt(config, "Music:SuspendTimeoutSeconds", 10);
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

        return new MusicOperationResult(true, "⏹ Воспроизведение остановлено. Команда /play_play запустит текущий трек заново.");
    }

    /// <summary>Продолжает воспроизведение после паузы или остановки.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <returns>Результат операции.</returns>
    public Task<MusicOperationResult> ResumeAsync(ulong guildId)
    {
        if (!_sessions.TryGetValue(guildId, out var session))
            return Task.FromResult(new MusicOperationResult(false, "Очередь воспроизведения пуста."));

        bool cancelled = false;
        lock (session.Sync)
        {
            if (session.State == MusicPlaybackState.Playing)
                return Task.FromResult(new MusicOperationResult(true, "▶ Воспроизведение уже идёт."));

            if (session.State == MusicPlaybackState.Paused)
            {
                session.State = MusicPlaybackState.Playing;
                session.NeedsDisconnect = false;
                session.Signal();
                return Task.FromResult(new MusicOperationResult(true, "▶ Воспроизведение продолжено."));
            }

            if (session.Queue.Current is null)
                session.Queue.SetCurrent(session.Queue.PopNext());

            if (session.Queue.Current is null)
                return Task.FromResult(new MusicOperationResult(false, "Очередь воспроизведения пуста."));

            session.State = MusicPlaybackState.Playing;
            session.FadeOutRequested = false;
            session.NeedsDisconnect = false;
            session.TrackVersion++;
            CancelActiveLocked(session);
            cancelled = true;
            session.Signal();
        }

        return Task.FromResult(new MusicOperationResult(
            true,
            cancelled ? "▶ Воспроизведение запущено." : "▶ Воспроизведение продолжено."));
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
        MusicTrackStream? prefetch;
        lock (session.Sync)
        {
            removed = session.Queue.Clean(cleanCurrent);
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

        if (removed == 0)
            return new MusicOperationResult(true, "Очередь уже пуста.");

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
            var count = session.Queue.UpcomingCount;
            if (count == 0)
                return new MusicOperationResult(false, "Очередь следующих треков пуста.");

            if (firstIndex < 1 || firstIndex > count || secondIndex < 1 || secondIndex > count)
                return new MusicOperationResult(false, $"Укажите позиции треков от 1 до {count}.");

            if (firstIndex == secondIndex)
            {
                var title = session.Queue.Upcoming[firstIndex - 1].Track.Title;
                return new MusicOperationResult(
                    true,
                    $"Позиции совпадают — трек **{EscapeMarkdown(title)}** остался на месте.");
            }

            firstTitle = session.Queue.Upcoming[firstIndex - 1].Track.Title;
            secondTitle = session.Queue.Upcoming[secondIndex - 1].Track.Title;
            session.Queue.SwapUpcoming(firstIndex, secondIndex);
            prefetch = TakeInvalidPrefetchedLocked(session);
            session.Signal();
        }

        if (prefetch is not null)
            await prefetch.DisposeAsync();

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

        string title;
        int remaining;
        MusicTrackStream? prefetch;
        lock (session.Sync)
        {
            var count = session.Queue.UpcomingCount;
            if (count == 0)
                return new MusicOperationResult(false, "Очередь следующих треков пуста.");

            if (index < 1 || index > count)
                return new MusicOperationResult(false, $"Укажите позицию трека от 1 до {count}.");

            var removed = session.Queue.RemoveUpcoming(index);
            if (removed is null)
                return new MusicOperationResult(false, $"Укажите позицию трека от 1 до {count}.");

            title = removed.Track.Title;
            remaining = session.Queue.UpcomingCount;
            prefetch = TakeInvalidPrefetchedLocked(session);
            session.Signal();
        }

        if (prefetch is not null)
            await prefetch.DisposeAsync();

        return new MusicOperationResult(
            true,
            $"🗑 Трек **{EscapeMarkdown(title)}** удалён из очереди. Осталось треков: {remaining}.");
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

            stream = await GetOrStartStreamAsync(session, entry);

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
                    await EnsurePrefetchedNextAsync(session);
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

    private async Task<MusicTrackStream> GetOrStartStreamAsync(GuildMusicSession session, MusicQueueEntry entry)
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

        return MusicTrackStream.Start(_ytDlpPath, entry.Track.Url, _logger);
    }

    private async Task EnsurePrefetchedNextAsync(GuildMusicSession session)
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
            started = MusicTrackStream.Start(_ytDlpPath, next.Track.Url, _logger);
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

    private static void CompleteTrack(GuildMusicSession session, long version)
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
    }

    private static void CompleteFadeOut(GuildMusicSession session, long version)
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

        try
        {
            await channel.SendMessageAsync(message);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[VOICEMUSIC] Не удалось отправить сообщение о музыке");
        }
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
