using System.Text;
using CurlyBot.DiscordBot.Services;
using Discord.Interactions;

namespace CurlyBot.DiscordBot.Commands;

/// <summary>
///     Слэш-команды управления музыкальной очередью Discord-бота:
///     <c>/play_list</c>, <c>/play_pause</c>, <c>/play_stop</c>, <c>/play_play</c>,
///     <c>/play_next</c>, <c>/play_prev</c>, <c>/play_clean</c>,
///     <c>/play_queue_swap</c> и <c>/play_queue_remove</c>.
/// </summary>
public class MusicControlModule : InteractionModuleBase<SocketInteractionContext>
{
    private const int MaxListedUpcoming = 100;
    private const int MaxListedHistory = 50;
    private const int MaxResponseLength = 1900;
    private const int MaxTitleLength = 60;
    private const int MaxAuthorLength = 25;

    private readonly MusicPlayerService _music;

    /// <summary>Создаёт модуль команд управления музыкой.</summary>
    /// <param name="music">Сервис музыкального воспроизведения.</param>
    public MusicControlModule(MusicPlayerService music)
    {
        _music = music;
    }

    /// <summary>Показывает текущий трек, очередь и историю воспроизведения.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_list", "Показать очередь воспроизведения музыки")]
    public async Task PlayListAsync()
    {
        if (Context.Guild is null)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        var snapshot = _music.GetSnapshot(Context.Guild.Id);
        if (!snapshot.HasSession && snapshot.History.Count == 0)
        {
            await RespondAsync("Очередь воспроизведения пуста.", ephemeral: true);
            return;
        }

        // Одно сообщение Discord ограничено 2000 символами. Весь список
        // собирается целиком и при необходимости разбивается на несколько
        // эфемерных сообщений-продолжений.
        var lines = new List<string>();

        var header = new StringBuilder("🎵 **Музыкальная очередь**");
        if (!string.IsNullOrWhiteSpace(snapshot.ChannelName))
            header.Append(" — канал **").Append(EscapeMarkdown(snapshot.ChannelName)).Append("**");
        lines.Add(header.ToString());

        var stateLine = new StringBuilder("Состояние: ").Append(FormatState(snapshot));
        if (snapshot.SuspendedByVoice)
            stateLine.Append(" (временно приостановлена ради озвучки)");
        lines.Add(stateLine.ToString());

        if (snapshot.Current is { } current)
        {
            lines.Add($"Сейчас: {FormatTrackHeading(current, 120)}");
            lines.Add($"<{current.Url}>");
        }
        else
        {
            lines.Add("Сейчас ничего не играет.");
        }

        if (snapshot.Upcoming.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"Следующие треки ({snapshot.Upcoming.Count}): Управление — /play_queue_swap, /play_queue_remove.");

            var limit = Math.Min(snapshot.Upcoming.Count, MaxListedUpcoming);
            for (var i = 0; i < limit; i++)
                lines.Add($"{i + 1}. {FormatTrackHeading(snapshot.Upcoming[i])}");

            if (snapshot.Upcoming.Count > limit)
                lines.Add($"…и ещё {snapshot.Upcoming.Count - limit} трек(ов).");
        }
        else
        {
            lines.Add(string.Empty);
            lines.Add("Очередь следующих треков пуста.");
        }

        if (snapshot.History.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"История ({snapshot.History.Count}):");

            var skip = Math.Max(0, snapshot.History.Count - MaxListedHistory);
            if (skip > 0)
                lines.Add($"…пропущено {skip} более ранних трек(ов).");

            for (var i = skip; i < snapshot.History.Count; i++)
                lines.Add($"• {FormatTrackHeading(snapshot.History[i], 70)}");
        }

        var chunks = SplitIntoChunks(lines, MaxResponseLength);
        await RespondAsync(chunks[0], ephemeral: true);
        for (var i = 1; i < chunks.Count; i++)
            await FollowupAsync(chunks[i], ephemeral: true);
    }

    /// <summary>Ставит воспроизведение музыки на паузу.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_pause", "Поставить воспроизведение музыки на паузу")]
    public Task PlayPauseAsync() => ExecuteAsync(guildId => _music.PauseAsync(guildId));

    /// <summary>Останавливает воспроизведение музыки, сохраняя текущий трек.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_stop", "Остановить воспроизведение музыки")]
    public Task PlayStopAsync() => ExecuteAsync(guildId => _music.StopAsync(guildId));

    /// <summary>Продолжает воспроизведение после паузы или остановки.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_play", "Продолжить воспроизведение музыки после паузы или остановки")]
    public Task PlayPlayAsync() => ExecuteAsync(guildId => _music.ResumeAsync(guildId));

    /// <summary>Переключает воспроизведение на следующий трек очереди.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_next", "Переключить воспроизведение на следующий трек")]
    public Task PlayNextAsync() => ExecuteAsync(guildId => _music.NextAsync(guildId));

    /// <summary>Возвращает воспроизведение к предыдущему треку из истории.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_prev", "Вернуться к предыдущему треку из истории")]
    public Task PlayPrevAsync() => ExecuteAsync(guildId => _music.PreviousAsync(guildId));

    /// <summary>
    ///     Меняет местами два трека в очереди будущих треков.
    /// </summary>
    /// <param name="index1">Позиция первого трека в очереди (с 1).</param>
    /// <param name="index2">Позиция второго трека в очереди (с 1).</param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_queue_swap", "Поменять местами два трека в очереди (позиции из /play_list)")]
    public Task PlayQueueSwapAsync(
        [Summary("index_1", "Позиция первого трека в очереди")]
        [Autocomplete(typeof(MusicQueueIndexAutocompleteHandler))]
        int index1,
        [Summary("index_2", "Позиция второго трека в очереди")]
        [Autocomplete(typeof(MusicQueueIndexAutocompleteHandler))]
        int index2)
        => ExecuteAsync(guildId => _music.SwapQueueAsync(guildId, index1, index2));

    /// <summary>
    ///     Удаляет трек из очереди будущих треков по позиции.
    /// </summary>
    /// <param name="index">Позиция трека в очереди (с 1).</param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_queue_remove", "Удалить трек из очереди по позиции из /play_list")]
    public Task PlayQueueRemoveAsync(
        [Summary("index", "Позиция трека в очереди")]
        [Autocomplete(typeof(MusicQueueIndexAutocompleteHandler))]
        int index)
        => ExecuteAsync(guildId => _music.RemoveFromQueueAsync(guildId, index));

    /// <summary>
    ///     Очищает очередь воспроизведения; по умолчанию текущий трек продолжает играть.
    /// </summary>
    /// <param name="cleanCurrent">
    ///     Очистить ли также текущий трек и остановить воспроизведение.
    /// </param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_clean", "Очистить очередь музыки, оставив текущий трек (или остановить его параметром clean_current)")]
    public Task PlayCleanAsync(
        [Summary("clean_current", "Очистить и текущий трек, остановив воспроизведение (по умолчанию false)")]
        bool cleanCurrent = false)
        => ExecuteAsync(guildId => _music.CleanAsync(guildId, cleanCurrent));

    private async Task ExecuteAsync(Func<ulong, Task<MusicOperationResult>> operation)
    {
        if (Context.Guild is null)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        var result = await operation(Context.Guild.Id);
        await RespondAsync(result.Message, ephemeral: true);
    }

    private static List<string> SplitIntoChunks(IReadOnlyList<string> lines, int maxLength)
    {
        var chunks = new List<string>();
        var builder = new StringBuilder();

        foreach (var rawLine in lines)
        {
            var line = rawLine.Length > maxLength ? rawLine[..maxLength] : rawLine;
            var required = builder.Length == 0 ? line.Length : line.Length + 1;
            if (builder.Length > 0 && builder.Length + required > maxLength)
            {
                chunks.Add(builder.ToString());
                builder.Clear();
            }

            if (builder.Length > 0)
                builder.Append('\n');
            builder.Append(line);
        }

        if (builder.Length > 0)
            chunks.Add(builder.ToString());

        if (chunks.Count == 0)
            chunks.Add("Очередь воспроизведения пуста.");

        return chunks;
    }

    private static string FormatState(MusicQueueSnapshot snapshot)
    {
        return snapshot.State switch
        {
            MusicPlaybackState.Playing => "▶ воспроизводится",
            MusicPlaybackState.Paused => "⏸ пауза",
            MusicPlaybackState.Stopped => "⏹ остановлено",
            _ => "■ не воспроизводится"
        };
    }

    private static string FormatTrackHeading(MusicTrackInfo track, int maxTitleLength = MaxTitleLength)
        => $"**{EscapeMarkdown(Truncate(track.Title, maxTitleLength))}**{FormatTrackMeta(track)}";

    private static string FormatTrackMeta(MusicTrackInfo track)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(track.Author))
            builder.Append(" — ").Append(EscapeMarkdown(Truncate(track.Author, MaxAuthorLength)));

        if (track.Duration is { } duration)
            builder.Append(" [").Append(FormatDuration(duration)).Append(']');

        return builder.ToString();
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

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
}
