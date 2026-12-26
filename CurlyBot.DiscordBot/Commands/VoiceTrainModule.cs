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
    /// <param name="user">ID, упоминание или имя записанного пользователя.</param>
    /// <param name="voice">Идентификатор нового голоса (латиница); пустой — из имени пользователя.</param>
    /// <param name="epochs">Количество эпох обучения; пустое — по умолчанию.</param>
    /// <returns>Задача ответа на команду.</returns>
    [SlashCommand("voice-train", "Обучить новый голос по записям участника (администратор)")]
    public async Task VoiceTrainAsync(
        [Summary("user", "Пользователь: Discord ID, упоминание или имя из записанных сессий")]
        string user,
        [Summary("voice", "Идентификатор голоса (латиница, например curlyfox)")]
        string? voice = null,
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
        var (_, message) = await training.StartAsync(user, voice, epochs, caller.Id);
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
}
