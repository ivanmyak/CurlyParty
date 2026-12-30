using CurlyBot.DiscordBot.Interfaces;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Приветствует участников, подключающихся к голосовому каналу или
///     переходящих в другой голосовой канал. Приветствие ставится в общую
///     голосовую очередь, поэтому музыка на время приветствия приостанавливается,
///     а затем продолжает играть в своём канале.
/// </summary>
internal sealed class VoiceJoinGreetingHandler
{
    private readonly DiscordSocketClient _client;
    private readonly IVoiceQueue _voiceQueue;
    private readonly ILogger<VoiceJoinGreetingHandler> _logger;

    /// <summary>Создаёт обработчик приветствий при подключении к голосу.</summary>
    /// <param name="client">Клиент Discord.</param>
    /// <param name="voiceQueue">Очередь озвучки.</param>
    /// <param name="logger">Журнал обработчика.</param>
    public VoiceJoinGreetingHandler(
        DiscordSocketClient client,
        IVoiceQueue voiceQueue,
        ILogger<VoiceJoinGreetingHandler> logger)
    {
        _client = client;
        _voiceQueue = voiceQueue;
        _logger = logger;

        _client.UserVoiceStateUpdated += OnUserVoiceStateUpdatedAsync;
    }

    private async Task OnUserVoiceStateUpdatedAsync(
        SocketUser user,
        SocketVoiceState before,
        SocketVoiceState after)
    {
        if (user.IsBot)
            return;

        var channel = after.VoiceChannel;
        if (channel is null || before.VoiceChannel?.Id == channel.Id)
            return;

        var guildUser = user as SocketGuildUser;
        var userName = guildUser?.Nickname ?? guildUser?.Username ?? user.Username;

        // В момент перемещения пользователя между каналами (в том числе при
        // автоматическом перемещении из-за запущенной игры) передаём текущую
        // игровую активность, чтобы приветствие было с её упоминанием.
        var activity = guildUser?.Activities
            .FirstOrDefault(activity => activity.Type == ActivityType.Playing)
            ?.Name ?? string.Empty;

        _logger.LogInformation(
            "[VOICEJOIN] Пользователь {User} ({UserId}) подключился к каналу {Channel} ({ChannelId}), активность={Activity}",
            userName,
            user.Id,
            channel.Name,
            channel.Id,
            string.IsNullOrEmpty(activity) ? "<нет>" : activity);

        try
        {
            await _voiceQueue.EnqueueJoinAsync(channel, userName, activity);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "[VOICEJOIN] Не удалось поставить приветствие в очередь для {User} ({UserId})",
                userName,
                user.Id);
        }
    }
}
