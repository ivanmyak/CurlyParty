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
    private const int MaxResponseLength = 1900;

    private readonly MusicCommandService _commands;

    /// <summary>Создаёт модуль команд управления музыкой.</summary>
    /// <param name="commands">Сервис текстовых операций с музыкальной очередью.</param>
    public MusicControlModule(MusicCommandService commands)
    {
        _commands = commands;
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

        var lines = _commands.BuildListLines(Context.Guild.Id);
        var chunks = SplitIntoChunks(lines, MaxResponseLength);
        await RespondAsync(chunks[0], ephemeral: true);
        for (var i = 1; i < chunks.Count; i++)
            await FollowupAsync(chunks[i], ephemeral: true);
    }

    /// <summary>Ставит воспроизведение музыки на паузу.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_pause", "Поставить воспроизведение музыки на паузу")]
    public Task PlayPauseAsync() => ExecuteAsync("play_pause");

    /// <summary>Останавливает воспроизведение музыки, сохраняя текущий трек.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_stop", "Остановить воспроизведение музыки")]
    public Task PlayStopAsync() => ExecuteAsync("play_stop");

    /// <summary>Продолжает воспроизведение после паузы или остановки.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_play", "Продолжить воспроизведение музыки после паузы или остановки")]
    public Task PlayPlayAsync() => ExecuteAsync("play_play");

    /// <summary>Переключает воспроизведение на следующий трек очереди.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_next", "Переключить воспроизведение на следующий трек")]
    public Task PlayNextAsync() => ExecuteAsync("play_next");

    /// <summary>Возвращает воспроизведение к предыдущему треку из истории.</summary>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_prev", "Вернуться к предыдущему треку из истории")]
    public Task PlayPrevAsync() => ExecuteAsync("play_prev");

    /// <summary>
    ///     Меняет местами два трека в очереди будущих треков.
    /// </summary>
    /// <param name="index1">Позиция первого трека из /play_list (текущий — 1).</param>
    /// <param name="index2">Позиция второго трека из /play_list (текущий — 1).</param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_queue_swap", "Поменять местами два трека из списка /play_list (позиции 2+)")]
    public Task PlayQueueSwapAsync(
        [Summary("index_1", "Позиция первого трека в очереди")]
        [Autocomplete(typeof(MusicQueueIndexAutocompleteHandler))]
        int index1,
        [Summary("index_2", "Позиция второго трека в очереди")]
        [Autocomplete(typeof(MusicQueueIndexAutocompleteHandler))]
        int index2)
        => ExecuteAsync("play_queue_swap", $"{index1} {index2}");

    /// <summary>
    ///     Удаляет трек из очереди будущих треков по позиции.
    /// </summary>
    /// <param name="index">Позиция трека из /play_list (текущий — 1).</param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_queue_remove", "Удалить трек по позиции из /play_list (1 — текущий, 2+ — далее)")]
    public Task PlayQueueRemoveAsync(
        [Summary("index", "Позиция трека в очереди")]
        [Autocomplete(typeof(MusicQueueIndexAutocompleteHandler))]
        int index)
        => ExecuteAsync("play_queue_remove", index.ToString());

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
        => ExecuteAsync("play_clean", cleanCurrent ? "true" : "false");

    private async Task ExecuteAsync(string command, string arguments = "")
    {
        if (Context.Guild is null)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        var message = await _commands.ExecuteAsync(Context.Guild.Id, command, arguments);
        await RespondAsync(message, ephemeral: true);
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
}
