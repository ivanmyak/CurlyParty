using System.Globalization;
using System.Net;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Отслеживает информационные сообщения о воспроизводимых треках и удаляет их
///     по истечении заданного времени жизни (по умолчанию двое суток).
/// </summary>
public sealed class MusicAnnouncementService : IDisposable
{
    private const int MaxDeleteAttempts = 5;
    private static readonly TimeSpan MissingChannelGrace = TimeSpan.FromDays(7);

    private readonly DiscordSocketClient _client;
    private readonly MusicAnnouncementStore _store;
    private readonly ILogger<MusicAnnouncementService> _logger;
    private readonly TimeSpan _lifetime;
    private readonly TimeSpan _cleanupInterval;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;

    /// <summary>Время жизни информационного сообщения о треке.</summary>
    public TimeSpan Lifetime => _lifetime;

    /// <summary>Создаёт сервис очистки сообщений о музыке.</summary>
    /// <param name="client">Клиент Discord для удаления сообщений.</param>
    /// <param name="configuration">Конфигурация приложения (секция <c>Music</c>).</param>
    /// <param name="logger">Журнал сервиса.</param>
    public MusicAnnouncementService(
        DiscordSocketClient client,
        IConfiguration configuration,
        ILogger<MusicAnnouncementService> logger)
    {
        _client = client;
        _logger = logger;

        var lifetimeHours = ReadPositiveDouble(configuration, "Music:AnnouncementLifetimeHours", 48);
        var intervalSeconds = ReadPositiveDouble(configuration, "Music:AnnouncementCleanupIntervalSeconds", 60);
        _lifetime = TimeSpan.FromHours(lifetimeHours);
        _cleanupInterval = TimeSpan.FromSeconds(intervalSeconds);

        var configuredPath = configuration["Music:AnnouncementStatePath"];
        var statePath = string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine("Data", "music-announcements.json")
            : configuredPath;
        _store = new MusicAnnouncementStore(statePath, logger);
    }

    /// <summary>Запускает фоновую очистку просроченных сообщений.</summary>
    public void Start()
    {
        if (_loopTask is not null)
            return;

        _loopTask = Task.Run(() => RunCleanupLoopAsync(_cts.Token));
        _logger.LogInformation(
            "[MUSIC] Очистка сообщений канала «Музыка» запущена: время жизни {Lifetime}, интервал {Interval}",
            _lifetime,
            _cleanupInterval);
    }

    /// <summary>Регистрирует отправленное сообщение о треке для удаления по истечении времени жизни.</summary>
    /// <param name="channelId">Идентификатор канала.</param>
    /// <param name="messageId">Идентификатор сообщения.</param>
    /// <param name="sentAt">Момент отправки; по умолчанию текущий.</param>
    public void Register(ulong channelId, ulong messageId, DateTimeOffset? sentAt = null)
    {
        var expiresAt = (sentAt ?? DateTimeOffset.UtcNow).Add(_lifetime).UtcDateTime;
        _store.Add(channelId, messageId, expiresAt);
    }

    /// <summary>Удаляет все просроченные сообщения из известных каналов.</summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Количество удалённых сообщений.</returns>
    internal async Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var expired = _store.GetExpired(now.UtcDateTime);
        if (expired.Count == 0)
            return 0;

        var deleted = 0;
        foreach (var record in expired)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var channel = _client.GetChannel(record.ChannelId) as IMessageChannel;
            if (channel is null)
            {
                var expiredAt = new DateTimeOffset(DateTime.SpecifyKind(record.ExpiresAtUtc, DateTimeKind.Utc));
                if (now - expiredAt > MissingChannelGrace)
                {
                    _logger.LogWarning(
                        "[MUSIC] Канал {ChannelId} для устаревшего сообщения {MessageId} недоступен — запись удалена",
                        record.ChannelId,
                        record.MessageId);
                    _store.Remove(record.ChannelId, record.MessageId);
                }

                continue;
            }

            try
            {
                await channel.DeleteMessageAsync(record.MessageId);
                deleted++;
                _store.Remove(record.ChannelId, record.MessageId);
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
            {
                // Сообщение или канал уже удалены вручную.
                _store.Remove(record.ChannelId, record.MessageId);
            }
            catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
            {
                _logger.LogWarning(
                    ex,
                    "[MUSIC] Нет прав удалить устаревшее сообщение {MessageId} из канала {ChannelId}",
                    record.MessageId,
                    record.ChannelId);
                _store.Remove(record.ChannelId, record.MessageId);
            }
            catch (Exception ex)
            {
                var attempts = _store.IncrementAttempts(record.ChannelId, record.MessageId);
                if (attempts >= MaxDeleteAttempts)
                {
                    _logger.LogWarning(
                        ex,
                        "[MUSIC] Не удалось удалить сообщение {MessageId} после {Attempts} попыток — запись удалена",
                        record.MessageId,
                        attempts);
                    _store.Remove(record.ChannelId, record.MessageId);
                }
                else
                {
                    _logger.LogDebug(
                        ex,
                        "[MUSIC] Не удалось удалить устаревшее сообщение {MessageId} (попытка {Attempts})",
                        record.MessageId,
                        attempts);
                }
            }
        }

        if (deleted > 0)
            _logger.LogInformation("[MUSIC] Удалено устаревших сообщений о музыке: {Count}", deleted);

        return deleted;
    }

    private async Task RunCleanupLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await CleanupExpiredAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[MUSIC] Ошибка очистки устаревших сообщений о музыке");
            }

            try
            {
                await Task.Delay(_cleanupInterval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loopTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Остановка по таймауту — допустимо.
        }

        _cts.Dispose();
    }

    private static double ReadPositiveDouble(IConfiguration configuration, string key, double defaultValue)
    {
        var raw = configuration[key];
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0)
            return value;
        return defaultValue;
    }
}
