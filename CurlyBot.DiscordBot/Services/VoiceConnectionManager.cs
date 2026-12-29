using System.Collections.Concurrent;
using Discord;
using Discord.Audio;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Управляет голосовыми подключениями бота по серверам Discord.
///     Хранит текущий <see cref="IAudioClient" /> и канал, к которому он подключён,
///     а также помнит ожидаемый канал, чтобы отличать собственные переключения
///     от ручного перемещения бота администратором.
/// </summary>
public sealed class VoiceConnectionManager
{
    private readonly ConcurrentDictionary<ulong, ConnectionInfo> _connections = new();
    private readonly ConcurrentDictionary<ulong, ulong> _expectedChannels = new();
    private readonly ILogger<VoiceConnectionManager> _logger;
    private readonly int _connectTimeoutSeconds;

    /// <summary>Создаёт менеджер голосовых подключений.</summary>
    /// <param name="config">Конфигурация приложения.</param>
    /// <param name="logger">Журнал сервиса.</param>
    public VoiceConnectionManager(
        IConfiguration config,
        ILogger<VoiceConnectionManager> logger)
    {
        _logger = logger;
        _connectTimeoutSeconds = ReadPositiveInt(config, "VoiceSettings:ConnectTimeoutSeconds", 20, _logger);
    }

    /// <summary>Идентификаторы серверов, для которых есть активное голосовое подключение.</summary>
    public IReadOnlyCollection<ulong> ConnectedGuildIds => _connections.Keys.ToArray();

    /// <summary>Проверяет, подключён ли бот к указанному серверу.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <returns><c>true</c>, если клиент существует и находится в состоянии подключения.</returns>
    public bool IsConnected(ulong guildId)
    {
        return _connections.TryGetValue(guildId, out var info) &&
               info.Client.ConnectionState == ConnectionState.Connected;
    }

    /// <summary>
    ///     Проверяет, совпадает ли канал с ожидаемым каналом собственного подключения бота.
    ///     Нужно, чтобы не принимать плановое переключение канала за ручное перемещение.
    /// </summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <param name="channelId">Идентификатор канала из события Discord.</param>
    /// <returns><c>true</c>, если канал является ожидаемым.</returns>
    public bool IsExpectedChannel(ulong guildId, ulong channelId)
    {
        return _expectedChannels.TryGetValue(guildId, out var expected) && expected == channelId;
    }

    /// <summary>Запоминает ожидаемый канал подключения бота.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <param name="channelId">Идентификатор канала.</param>
    public void MarkExpectedChannel(ulong guildId, ulong channelId)
    {
        _expectedChannels[guildId] = channelId;
    }

    /// <summary>
    ///     Обновляет канал уже существующего подключения без переподключения.
    ///     Используется после ручного перемещения бота администратором в другой канал.
    /// </summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    /// <param name="channel">Новый голосовой канал бота.</param>
    public void UpdateConnectionChannel(ulong guildId, IVoiceChannel channel)
    {
        _expectedChannels[guildId] = channel.Id;
        if (_connections.TryGetValue(guildId, out var existing))
            _connections[guildId] = existing with { ChannelId = channel.Id };
    }

    /// <summary>
    ///     Возвращает существующее подключение к каналу или переподключается к нужному каналу.
    /// </summary>
    /// <param name="channel">Целевой голосовой канал.</param>
    /// <returns>Клиент голосового подключения.</returns>
    public async Task<IAudioClient> GetOrConnectAsync(IVoiceChannel channel)
    {
        if (_connections.TryGetValue(channel.GuildId, out var existing))
        {
            if (existing.Client.ConnectionState == ConnectionState.Connected &&
                existing.ChannelId == channel.Id)
            {
                _expectedChannels[channel.GuildId] = channel.Id;
                return existing.Client;
            }

            await DisconnectGuildSafeAsync(channel.GuildId);
        }

        _logger.LogInformation(
            "[VOICECONNECT] Подключаемся к каналу {Channel} ({ChannelId}) сервера {GuildId}",
            channel.Name,
            channel.Id,
            channel.GuildId);

        _expectedChannels[channel.GuildId] = channel.Id;

        IAudioClient client;
        try
        {
            client = await channel.ConnectAsync(selfDeaf: true)
                .WaitAsync(TimeSpan.FromSeconds(_connectTimeoutSeconds));
        }
        catch (TimeoutException)
        {
            _logger.LogError(
                "[VOICECONNECT] Подключение к каналу {Channel} не завершилось за {Timeout} сек.",
                channel.Name,
                _connectTimeoutSeconds);
            throw;
        }

        _connections[channel.GuildId] = new ConnectionInfo(client, channel.Id);
        _logger.LogInformation(
            "[VOICECONNECT] Подключение к каналу {Channel} установлено (состояние {State})",
            channel.Name,
            client.ConnectionState);
        return client;
    }

    /// <summary>Безопасно отключается от голосового канала сервера.</summary>
    /// <param name="guildId">Идентификатор сервера.</param>
    public async Task DisconnectGuildSafeAsync(ulong guildId)
    {
        if (!_connections.TryRemove(guildId, out var existing))
            return;

        try
        {
            await existing.Client.StopAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[VOICECONNECT] Ошибка отключения от сервера {GuildId}", guildId);
        }
    }

    private static int ReadPositiveInt(IConfiguration config, string key, int defaultValue, ILogger logger)
    {
        var raw = config[key];
        if (!int.TryParse(raw, out var value) || value <= 0)
        {
            logger.LogWarning("[VOICEINIT] {Key} отсутствует или некорректен. Используем значение по умолчанию: {Default}", key, defaultValue);
            return defaultValue;
        }

        logger.LogInformation("[VOICEINIT] {Key} загружен из конфигурации: {Value}", key, value);
        return value;
    }

    private sealed record ConnectionInfo(IAudioClient Client, ulong ChannelId);
}
