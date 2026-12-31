using CurlyBot.DiscordBot.Services;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;

namespace CurlyBot.DiscordBot.Commands;

/// <summary>
///     Команды обучения нового голоса Piper по записям участников канала.
///     Доступны только администраторам записи голоса.
/// </summary>
public class VoiceTrainModule(
    VoiceRecordingService recording,
    VoiceTrainingService training) : InteractionModuleBase<SocketInteractionContext>
{
    /// <summary>Ставит задание обучения нового голоса.</summary>
    /// <param name="user">
    ///     Чьи записи использовать: участник сервера или связанный аккаунт из записанных сессий
    ///     (также принимает Discord ID, упоминание или имя).
    /// </param>
    /// <param name="voiceName">
    ///     Имя готовой модели голоса (латиница) — под ним модель появится в <c>/talk</c>;
    ///     пустое — выводится из имени пользователя.
    /// </param>
    /// <param name="epochs">Количество эпох обучения; пустое — по умолчанию.</param>
    /// <returns>Задача ответа на команду.</returns>
    [SlashCommand("voice-train", "Обучить новый голос по записям участника (администратор)")]
    public async Task VoiceTrainAsync(
        [Summary("user", "Чьи записи взять: участник сервера или связанный аккаунт с сессиями записи")]
        [Autocomplete(typeof(VoiceTrainUserAutocompleteHandler))]
        string user,
        [Summary("voice_name", "Имя готовой модели для /talk (латиница, например varvara)")]
        string? voiceName = null,
        [Summary("epochs", "Эпох обучения (по умолчанию из настроек)")]
        int? epochs = null)
    {
        if (Context.User is not SocketGuildUser caller)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        if (!recording.IsAdmin(caller))
        {
            await RespondAsync("Команда доступна только администратору записи голоса.", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var (_, message) = await training.StartAsync(user, voiceName, epochs, caller.Id);
        await FollowupAsync(message, ephemeral: true);
    }

    /// <summary>Показывает статус задания обучения.</summary>
    /// <param name="job">ID задания или идентификатор голоса.</param>
    /// <returns>Задача ответа на команду.</returns>
    [SlashCommand("voice-train-status", "Показать статус обучения голоса (администратор)")]
    public async Task VoiceTrainStatusAsync(
        [Summary("job", "ID задания или идентификатор голоса")]
        string job)
    {
        if (Context.User is not SocketGuildUser caller)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        if (!recording.IsAdmin(caller))
        {
            await RespondAsync("Команда доступна только администратору записи голоса.", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var (_, message) = await training.GetStatusAsync(job);
        await FollowupAsync(message, ephemeral: true);
    }

    /// <summary>
    ///     Перепроверяет историю обучения и убирает завершённые записи,
    ///     для которых удалены модели, а также осиротевшие файлы заданий.
    /// </summary>
    /// <returns>Задача ответа на команду.</returns>
    [SlashCommand("voice-train-refresh", "Перепроверить историю обучения и убрать записи удалённых моделей (администратор)")]
    public async Task VoiceTrainRefreshAsync()
    {
        if (Context.User is not SocketGuildUser caller)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        if (!recording.IsAdmin(caller))
        {
            await RespondAsync("Команда доступна только администратору записи голоса.", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var (_, message) = await training.RefreshAsync();
        await FollowupAsync(message, ephemeral: true);
    }

    /// <summary>
    ///     Очищает завершённые записи обучения для указанного голоса или для всех голосов.
    ///     Активные и ожидающие задания сохраняются.
    /// </summary>
    /// <param name="voice">Идентификатор голоса; пустое — очистить все голоса.</param>
    /// <returns>Задача ответа на команду.</returns>
    [SlashCommand("voice-train-clear", "Очистить завершённые записи обучения (администратор)")]
    public async Task VoiceTrainClearAsync(
        [Summary("voice", "Идентификатор голоса (пусто — все голоса)")]
        string? voice = null)
    {
        if (Context.User is not SocketGuildUser caller)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        if (!recording.IsAdmin(caller))
        {
            await RespondAsync("Команда доступна только администратору записи голоса.", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var (_, message) = await training.ClearAsync(voice);
        await FollowupAsync(message, ephemeral: true);
    }

    /// <summary>
    ///     Показывает все задания обучения и установленные кастомные голоса,
    ///     помечая те, для владельцев которых записаны новые сессии.
    /// </summary>
    /// <returns>Задача ответа на команду.</returns>
    [SlashCommand("voice-train-listjobs", "Показать задания обучения и кастомные голоса (администратор)")]
    public async Task VoiceTrainListJobsAsync()
    {
        if (Context.User is not SocketGuildUser caller)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        if (!recording.IsAdmin(caller))
        {
            await RespondAsync("Команда доступна только администратору записи голоса.", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var (_, message) = await training.ListJobsAsync();
        await FollowupAsync(message, ephemeral: true);
    }

    /// <summary>
    ///     Отменяет текущее обучение или указанное задание из очереди.
    ///     Без параметра отменяется запущенное задание, а при его отсутствии —
    ///     первое ожидающее в очереди.
    /// </summary>
    /// <param name="job">ID задания или идентификатор голоса; пустое — текущее задание.</param>
    /// <returns>Задача ответа на команду.</returns>
    [SlashCommand("voice-train-cancel", "Отменить текущее или указанное задание обучения (администратор)")]
    public async Task VoiceTrainCancelAsync(
        [Summary("job", "ID задания или идентификатор голоса (пусто — текущее задание)")]
        string? job = null)
    {
        if (Context.User is not SocketGuildUser caller)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        if (!recording.IsAdmin(caller))
        {
            await RespondAsync("Команда доступна только администратору записи голоса.", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var (_, message) = await training.CancelAsync(job);
        await FollowupAsync(message, ephemeral: true);
    }
}
