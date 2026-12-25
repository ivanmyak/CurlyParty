using CurlyBot.DiscordBot.Services;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;

namespace CurlyBot.DiscordBot.Commands;

/// <summary>
///     Команда записи голосовых образцов участников голосового канала.
///     Доступна администраторам записи (по умолчанию <c>curly_fox</c>).
/// </summary>
public class VoiceRecordModule(VoiceRecordingService recording) : InteractionModuleBase<SocketInteractionContext>
{
    /// <summary>Запускает или останавливает запись голоса.</summary>
    /// <param name="action">Действие: start или stop.</param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("voice-record", "Записать голосовые образцы участников канала (администратор)")]
    public async Task VoiceRecordAsync(
        [Summary("action", "Действие записи")]
        [Choice("Начать запись", "start")]
        [Choice("Остановить запись", "stop")]
        string action)
    {
        if (Context.User is not SocketGuildUser caller)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        if (!recording.IsAdmin(caller))
        {
            await RespondAsync("Запись голоса доступна только администратору.", ephemeral: true);
            return;
        }

        if (string.Equals(action, "start", StringComparison.OrdinalIgnoreCase))
        {
            var (ok, message) = await recording.StartAsync(caller);
            await RespondAsync(message, ephemeral: true);
            return;
        }

        if (string.Equals(action, "stop", StringComparison.OrdinalIgnoreCase))
        {
            var (_, message) = await recording.StopAsync();
            await RespondAsync(message, ephemeral: true);
            return;
        }

        await RespondAsync("Неизвестное действие. Используйте start или stop.", ephemeral: true);
    }
}
