using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Отслеживает перемещение бота администратором между голосовыми каналами
///     и продолжает воспроизведение музыки уже в новом канале.
///     Собственные переключения бота (приветствия, возврат в канал музыки)
///     отличаются от ручного перемещения через ожидаемый канал подключения.
/// </summary>
internal sealed class BotVoiceMoveHandler
{
    private readonly DiscordSocketClient _client;
    private readonly VoiceConnectionManager _connections;
    private readonly MusicPlayerService _music;
    private readonly ILogger<BotVoiceMoveHandler> _logger;

    /// <summary>Создаёт обработчик ручного перемещения бота.</summary>
    /// <param name="client">Клиент Discord.</param>
    /// <param name="connections">Менеджер голосовых подключений.</param>
    /// <param name="music">Сервис музыкального воспроизведения.</param>
    /// <param name="logger">Журнал бота.</param>
    public BotVoiceMoveHandler(
        DiscordSocketClient client,
        VoiceConnectionManager connections,
        MusicPlayerService music,
        ILogger<BotVoiceMoveHandler> logger)
    {
        _client = client;
        _connections = connections;
        _music = music;
        _logger = logger;

        _client.UserVoiceStateUpdated += OnUserVoiceStateUpdatedAsync;
    }

    private Task OnUserVoiceStateUpdatedAsync(SocketUser user, SocketVoiceState before, SocketVoiceState after)
    {
        if (_client.CurrentUser is null || user.Id != _client.CurrentUser.Id)
            return Task.CompletedTask;

        var newChannel = after.VoiceChannel;
        if (newChannel is null)
            return Task.CompletedTask;

        if (before.VoiceChannel?.Id == newChannel.Id)
            return Task.CompletedTask;

        var guildId = newChannel.Guild.Id;
        if (_connections.IsExpectedChannel(guildId, newChannel.Id))
            return Task.CompletedTask;

        _logger.LogInformation(
            "[VOICEMOVE] Бот перемещён в канал {Channel} ({ChannelId}) сервера {GuildId}",
            newChannel.Name,
            newChannel.Id,
            guildId);

        _music.HandleBotMoved(guildId, newChannel);
        return Task.CompletedTask;
    }
}
