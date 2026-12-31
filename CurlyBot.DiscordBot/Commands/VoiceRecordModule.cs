using CurlyBot.DiscordBot.Services;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;

namespace CurlyBot.DiscordBot.Commands;

/// <summary>
///     Команда записи голосовых образцов участника голосового канала.
///     Доступна администраторам записи (по умолчанию <c>curly_fox</c>).
/// </summary>
public class VoiceRecordModule(
    VoiceRecordingService recording,
    VoiceRecordingTargetResolver targets) : InteractionModuleBase<SocketInteractionContext>
{
    /// <summary>
    ///     Запускает или останавливает запись голоса. По умолчанию записывается
    ///     только вызвавший команду администратор; параметр <c>record_user</c>
    ///     позволяет выбрать другого участника в голосовом канале.
    /// </summary>
    /// <param name="action">Действие: start или stop.</param>
    /// <param name="recordUser">
    ///     Кого записывать (значение автодополнения, ID, упоминание или имя);
    ///     пустое — сам администратор.
    /// </param>
    /// <param name="durationSeconds">
    ///     Сколько секунд вести запись; пустое — значение по умолчанию из настроек.
    /// </param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("voice-record", "Записать голосовые образцы участника голосового канала (администратор)")]
    public async Task VoiceRecordAsync(
        [Summary("action", "Действие записи")]
        [Choice("Начать запись", "start")]
        [Choice("Остановить запись", "stop")]
        string action,
        [Summary("record_user", "Кого записывать (по умолчанию вы); список — участники в голосовых каналах")]
        [Autocomplete(typeof(VoiceRecordUserAutocompleteHandler))]
        string? recordUser = null,
        [Summary("duration_seconds", "Сколько секунд вести запись (по умолчанию 3600 — 60 минут)")]
        int? durationSeconds = null)
    {
        if (!recording.IsAdmin(Context.User))
        {
            await RespondAsync("Запись голоса доступна только администратору.", ephemeral: true);
            return;
        }

        if (string.Equals(action, "stop", StringComparison.OrdinalIgnoreCase))
        {
            var (_, stopMessage) = await recording.StopAsync();
            await RespondAsync(stopMessage, ephemeral: true);
            return;
        }

        if (!string.Equals(action, "start", StringComparison.OrdinalIgnoreCase))
        {
            await RespondAsync("Неизвестное действие. Используйте start или stop.", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);
        var caller = targets.ResolveCaller(Context.User.Id, Context.Guild);
        if (caller is null)
        {
            await FollowupAsync(
                "Не удалось найти ваш Discord-аккаунт на сервере с ботом. Зайдите на сервер и повторите команду.",
                ephemeral: true);
            return;
        }

        SocketGuildUser? target = null;
        if (!string.IsNullOrWhiteSpace(recordUser))
        {
            var resolved = await targets.ResolveRecordUserAsync(Context.Guild ?? caller.Guild, recordUser);
            if (resolved.Member is null)
            {
                await FollowupAsync(resolved.Error ?? "Пользователь для записи не найден.", ephemeral: true);
                return;
            }

            target = resolved.Member;
        }

        var (_, message) = await recording.StartAsync(caller, target, durationSeconds);
        await FollowupAsync(message, ephemeral: true);
    }
}
