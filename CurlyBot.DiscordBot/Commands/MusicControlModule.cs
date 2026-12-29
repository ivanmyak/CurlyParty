using System.Text;
using CurlyBot.DiscordBot.Services;
using Discord.Interactions;

namespace CurlyBot.DiscordBot.Commands;

/// <summary>
///     Слэш-команды управления музыкальной очередью Discord-бота:
///     <c>/play_list</c>, <c>/play_pause</c>, <c>/play_stop</c>, <c>/play_play</c>,
///     <c>/play_next</c>, <c>/play_prev</c> и <c>/play_clean</c>.
/// </summary>
public class MusicControlModule : InteractionModuleBase<SocketInteractionContext>
{
    private const int MaxListedUpcoming = 20;
    private const int MaxListedHistory = 10;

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

        var builder = new StringBuilder();
        builder.Append("🎵 **Музыкальная очередь**");

        if (!string.IsNullOrWhiteSpace(snapshot.ChannelName))
            builder.Append(" — канал **").Append(EscapeMarkdown(snapshot.ChannelName)).Append("**");

        builder.Append('\n');
        builder.Append("Состояние: ").Append(FormatState(snapshot));
        if (snapshot.SuspendedByVoice)
            builder.Append(" (временно приостановлена ради озвучки)");
        builder.Append('\n');

        if (snapshot.Current is { } current)
        {
            builder.Append("Сейчас: **").Append(EscapeMarkdown(current.Title)).Append("**");
            builder.Append(FormatTrackMeta(current));
            builder.Append('\n').Append('<').Append(current.Url).Append(">\n");
        }
        else
        {
            builder.Append("Сейчас ничего не играет.\n");
        }

        if (snapshot.Upcoming.Count > 0)
        {
            builder.Append($"\nСледующие треки ({snapshot.Upcoming.Count}):\n");
            var shown = Math.Min(snapshot.Upcoming.Count, MaxListedUpcoming);
            for (var i = 0; i < shown; i++)
            {
                var track = snapshot.Upcoming[i];
                builder.Append(i + 1).Append(". **").Append(EscapeMarkdown(track.Title)).Append("**");
                builder.Append(FormatTrackMeta(track)).Append('\n');
            }

            if (snapshot.Upcoming.Count > shown)
                builder.Append($"…и ещё {snapshot.Upcoming.Count - shown} трек(ов).\n");
        }
        else
        {
            builder.Append("\nОчередь следующих треков пуста.\n");
        }

        if (snapshot.History.Count > 0)
        {
            builder.Append($"\nИстория ({snapshot.History.Count}):\n");
            var skip = Math.Max(0, snapshot.History.Count - MaxListedHistory);
            if (skip > 0)
                builder.Append($"…пропущено {skip} более ранних трек(ов).\n");

            for (var i = skip; i < snapshot.History.Count; i++)
            {
                var track = snapshot.History[i];
                builder.Append("• ").Append(EscapeMarkdown(track.Title)).Append('\n');
            }
        }

        await RespondAsync(builder.ToString().TrimEnd(), ephemeral: true);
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

    private static string FormatTrackMeta(MusicTrackInfo track)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(track.Author))
            builder.Append(" — ").Append(EscapeMarkdown(track.Author));

        if (track.Duration is { } duration)
            builder.Append(" [").Append(FormatDuration(duration)).Append(']');

        return builder.ToString();
    }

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
