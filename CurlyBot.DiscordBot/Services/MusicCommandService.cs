using System.Text;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Текстовые операции музыкальных команд Discord-бота (<c>/play_list</c>,
///     <c>/play_pause</c>, <c>/play_stop</c>, <c>/play_play</c>, <c>/play_next</c>,
///     <c>/play_prev</c>, <c>/play_clean</c>, <c>/play_queue_swap</c>,
///     <c>/play_queue_remove</c>). Используется и слэш-командами, и запросами из Telegram.
/// </summary>
public sealed class MusicCommandService
{
    private const int MaxListedUpcoming = 100;
    private const int MaxListedHistory = 50;
    private const int MaxTitleLength = 60;
    private const int MaxAuthorLength = 25;

    private readonly MusicPlayerService _music;

    /// <summary>Создаёт сервис текстовых операций с музыкальной очередью.</summary>
    /// <param name="music">Сервис музыкального воспроизведения.</param>
    public MusicCommandService(MusicPlayerService music)
    {
        _music = music;
    }

    /// <summary>Собирает строки ответа для списка текущего трека, очереди и истории.</summary>
    /// <param name="guildId">Идентификатор сервера Discord.</param>
    /// <returns>Строки сообщения; при пустой очереди одна строка-уведомление.</returns>
    public IReadOnlyList<string> BuildListLines(ulong guildId)
    {
        var snapshot = _music.GetSnapshot(guildId);
        if (!snapshot.HasSession && snapshot.History.Count == 0)
            return new[] { "Очередь воспроизведения пуста." };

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
            lines.Add($"▶ Сейчас (позиция 1): {FormatTrackHeading(current, 120)}");
            lines.Add($"<{current.Url}>");
        }
        else
        {
            lines.Add("Сейчас ничего не играет.");
        }

        var upcomingStart = snapshot.Current is not null ? 2 : 1;
        if (snapshot.Upcoming.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"Далее ({snapshot.Upcoming.Count}): нумерация для /play_queue_swap и /play_queue_remove.");

            var limit = Math.Min(snapshot.Upcoming.Count, MaxListedUpcoming);
            for (var i = 0; i < limit; i++)
                lines.Add($"{upcomingStart + i}. {FormatTrackHeading(snapshot.Upcoming[i])}");

            if (snapshot.Upcoming.Count > limit)
                lines.Add($"…и ещё {snapshot.Upcoming.Count - limit} трек(ов).");
        }
        else
        {
            lines.Add(string.Empty);
            lines.Add(snapshot.Current is not null
                ? "Далее треков нет — после текущего воспроизведение остановится. " +
                  "Снять текущий трек: /play_queue_remove 1 или /play_clean true."
                : "Очередь воспроизведения пуста.");
        }

        if (snapshot.History.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"История — уже сыграно ({snapshot.History.Count}, от старых к новым):");

            var skip = Math.Max(0, snapshot.History.Count - MaxListedHistory);
            if (skip > 0)
                lines.Add($"…пропущено {skip} более ранних трек(ов).");

            for (var i = skip; i < snapshot.History.Count; i++)
                lines.Add($"• {FormatTrackHeading(snapshot.History[i], 70)}");
        }

        return lines;
    }

    /// <summary>
    ///     Выполняет музыкальную команду управления по её имени и строке аргументов.
    /// </summary>
    /// <param name="guildId">Идентификатор сервера Discord.</param>
    /// <param name="command">Имя команды без слеша.</param>
    /// <param name="arguments">Строка аргументов команды.</param>
    /// <returns>Текст ответа пользователю.</returns>
    public async Task<string> ExecuteAsync(ulong guildId, string command, string arguments)
    {
        switch (command)
        {
            case "play_list":
                return string.Join('\n', BuildListLines(guildId));
            case "play_pause":
                return (await _music.PauseAsync(guildId)).Message;
            case "play_stop":
                return (await _music.StopAsync(guildId)).Message;
            case "play_play":
                return (await _music.ResumeAsync(guildId)).Message;
            case "play_next":
                return (await _music.NextAsync(guildId)).Message;
            case "play_prev":
                return (await _music.PreviousAsync(guildId)).Message;
            case "play_clean":
            {
                var cleanCurrent = TryParseBool(arguments, out var value) && value;
                return (await _music.CleanAsync(guildId, cleanCurrent)).Message;
            }
            case "play_queue_swap":
            {
                var tokens = SplitArguments(arguments);
                if (tokens.Count != 2 ||
                    !int.TryParse(tokens[0], out var first) ||
                    !int.TryParse(tokens[1], out var second))
                {
                    return "Использование: /play_queue_swap <позиция 1> <позиция 2>.";
                }

                return (await _music.SwapQueueAsync(guildId, first, second)).Message;
            }
            case "play_queue_remove":
            {
                var tokens = SplitArguments(arguments);
                if (tokens.Count != 1 || !int.TryParse(tokens[0], out var index))
                    return "Использование: /play_queue_remove <позиция>.";

                return (await _music.RemoveFromQueueAsync(guildId, index)).Message;
            }
            default:
                return "Неизвестная музыкальная команда.";
        }
    }

    private static List<string> SplitArguments(string arguments)
        => arguments.Split(new[] { ' ', ',', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();

    private static bool TryParseBool(string value, out bool result)
    {
        result = false;
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
            return false;

        if (bool.TryParse(trimmed, out result))
            return true;

        if (trimmed.Equals("1", StringComparison.Ordinal) ||
            trimmed.Equals("да", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            result = true;
            return true;
        }

        if (trimmed.Equals("0", StringComparison.Ordinal) ||
            trimmed.Equals("нет", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            result = false;
            return true;
        }

        return false;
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
