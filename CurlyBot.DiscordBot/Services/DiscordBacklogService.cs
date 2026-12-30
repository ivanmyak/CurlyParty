using System.Text.Json;
using CurlyBot.Contracts;
using CurlyBot.DiscordBot.Interfaces;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Обрабатывает личные сообщения Discord как запросы на озвучку и «догоняет»
///     сообщения, накопившиеся в личных каналах, пока бот был недоступен.
///     Слэш-команды Discord на серверах не хранит, поэтому накопленное ищется
///     только там, где оно реально остаётся — в переписке с ботом.
/// </summary>
public sealed class DiscordBacklogService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly DiscordSocketClient _client;
    private readonly IVoiceQueue _voiceQueue;
    private readonly PlayThisRequestService _playRequests;
    private readonly ILogger<DiscordBacklogService> _logger;
    private readonly string _statePath;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly object _sync = new();

    private BacklogState _state;

    /// <summary>Подписывается на события Discord и загружает сохранённое состояние.</summary>
    /// <param name="client">Клиент Discord.</param>
    /// <param name="voiceQueue">Очередь озвучки.</param>
    /// <param name="playRequests">Сервис воспроизведения музыки по ссылке из ЛС.</param>
    /// <param name="configuration">Конфигурация приложения.</param>
    /// <param name="logger">Журнал службы.</param>
    public DiscordBacklogService(
        DiscordSocketClient client,
        IVoiceQueue voiceQueue,
        PlayThisRequestService playRequests,
        IConfiguration configuration,
        ILogger<DiscordBacklogService> logger)
    {
        _client = client;
        _voiceQueue = voiceQueue;
        _playRequests = playRequests;
        _logger = logger;

        var configuredPath = configuration["Discord:StateFile"];
        _statePath = Path.GetFullPath(string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine("Data", "discord-state.json")
            : configuredPath);

        _state = LoadState();

        _client.Ready += OnReadyAsync;
        _client.MessageReceived += OnMessageReceivedAsync;
    }

    private async Task OnReadyAsync()
    {
        try
        {
            await ProcessBacklogAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[DISCORDBACKLOG] Ошибка обработки накопленных сообщений");
        }
    }

    private async Task ProcessBacklogAsync()
    {
        var lastSeen = _state.LastProcessedUtc;
        if (lastSeen is null)
        {
            // Первый запуск: запоминаем момент сейчас, чтобы не озвучивать всю старую переписку.
            SaveState(new BacklogState
            {
                LastProcessedUtc = DateTimeOffset.UtcNow,
                KnownDmUserIds = _state.KnownDmUserIds
            });
            _logger.LogInformation("[DISCORDBACKLOG] Начальное состояние сохранено, история не сканируется");
            return;
        }

        var since = lastSeen.Value;
        var userFilters = new HashSet<ulong>(_state.KnownDmUserIds);

        var channels = new List<IDMChannel>();
        foreach (var dm in _client.DMChannels)
            channels.Add(dm);

        var knownChannelRecipients = channels
            .OfType<SocketDMChannel>()
            .Select(channel => channel.Recipient?.Id)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .ToHashSet();

        foreach (var userId in userFilters.Where(id => !knownChannelRecipients.Contains(id)))
        {
            try
            {
                var user = _client.GetUser(userId)
                           ?? await _client.GetUserAsync(userId, new RequestOptions { RetryMode = RetryMode.AlwaysRetry });

                if (user is null)
                    continue;

                channels.Add(await user.CreateDMChannelAsync());
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[DISCORDBACKLOG] Не удалось открыть ЛС с пользователем {UserId}", userId);
            }
        }

        var processed = 0;
        foreach (var channel in channels)
        {
            try
            {
                var recent = await channel.GetMessagesAsync(limit: 50).FlattenAsync();
                var pending = recent
                    .Where(message =>
                        !message.Author.IsBot &&
                        message.Timestamp > since &&
                        message.Timestamp < _startedAt &&
                        !string.IsNullOrWhiteSpace(message.Content))
                    .OrderBy(message => message.Timestamp)
                    .ToList();

                foreach (var message in pending)
                {
                    await ProcessLateDmAsync(channel, message);
                    processed++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[DISCORDBACKLOG] Не удалось прочитать ЛС-канал {ChannelId}", channel.Id);
            }
        }

        SaveState(new BacklogState
        {
            LastProcessedUtc = DateTimeOffset.UtcNow,
            KnownDmUserIds = _state.KnownDmUserIds
        });

        if (processed > 0)
            _logger.LogInformation("[DISCORDBACKLOG] Обработано отставших сообщений: {Count}", processed);
    }

    private async Task ProcessLateDmAsync(IDMChannel channel, IMessage message)
    {
        _logger.LogInformation(
            "[DISCORDBACKLOG] Отставшее сообщение от {SentAt} от {Author}: {Text}",
            LateMessage.FormatTimestamp(message.Timestamp),
            message.Author.Username,
            message.Content);

        try
        {
            await channel.SendMessageAsync(LateMessage.Notice(message.Timestamp));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DISCORDBACKLOG] Не удалось отправить пометку отставшего сообщения");
        }

        SocketUser? author = message.Author as SocketUser
            ?? _client.GetUser(message.Author.Id);
        if (author is null)
            author = await _client.GetUserAsync(
                message.Author.Id,
                new RequestOptions { RetryMode = RetryMode.AlwaysRetry }) as SocketUser;

        if (author is not null)
        {
            if (!await TryHandleLinkAsync(channel, author, message.Content))
                await _voiceQueue.EnqueueDirectMessageAsync(author, message.Content, forceDM: true);
        }
        else
        {
            _logger.LogWarning(
                "[DISCORDBACKLOG] Не удалось найти пользователя {UserId} для озвучки",
                message.Author.Id);
        }
    }

    private async Task OnMessageReceivedAsync(SocketMessage message)
    {
        if (message.Author.IsBot || message.Channel is not SocketDMChannel dm)
            return;

        RememberUser(message.Author.Id);

        if (string.IsNullOrWhiteSpace(message.Content))
            return;

        if (LateMessage.IsLate(message.Timestamp, _startedAt))
        {
            await ProcessLateDmAsync(dm, message);
            return;
        }

        if (await TryHandleLinkAsync(dm, message.Author, message.Content))
            return;

        _logger.LogInformation(
            "[DISCORDDM] Озвучка сообщения от {Author}: {Text}",
            message.Author.Username,
            message.Content);

        await _voiceQueue.EnqueueDirectMessageAsync(message.Author, message.Content, forceDM: true);
    }

    private async Task<bool> TryHandleLinkAsync(IMessageChannel channel, SocketUser author, string content)
    {
        DirectMessageLinkResult result;
        try
        {
            result = await _playRequests.TryHandleDirectMessageLinkAsync(author, channel, content);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DISCORDDM] Не удалось обработать ссылку из ЛС от {Author}", author.Username);
            result = new DirectMessageLinkResult(true, "Не удалось обработать ссылку. Попробуйте позже.");
        }

        if (!result.Handled)
            return false;

        try
        {
            await channel.SendMessageAsync(result.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DISCORDDM] Не удалось отправить ответ на ссылку в ЛС");
        }

        return true;
    }

    private void RememberUser(ulong userId)
    {
        lock (_sync)
        {
            if (_state.KnownDmUserIds.Contains(userId))
                return;

            _state = new BacklogState
            {
                LastProcessedUtc = _state.LastProcessedUtc ?? DateTimeOffset.UtcNow,
                KnownDmUserIds = _state.KnownDmUserIds.Append(userId).Distinct().ToArray()
            };
        }

        SaveState(_state);
    }

    private BacklogState LoadState()
    {
        try
        {
            if (!File.Exists(_statePath))
                return new BacklogState();

            var json = File.ReadAllText(_statePath);
            return JsonSerializer.Deserialize<BacklogState>(json) ?? new BacklogState();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DISCORDBACKLOG] Не удалось прочитать состояние {Path}", _statePath);
            return new BacklogState();
        }
    }

    private void SaveState(BacklogState state)
    {
        lock (_sync)
            _state = state;

        try
        {
            var directory = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(_statePath, JsonSerializer.Serialize(state, JsonOptions));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[DISCORDBACKLOG] Не удалось сохранить состояние {Path}", _statePath);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _client.Ready -= OnReadyAsync;
        _client.MessageReceived -= OnMessageReceivedAsync;
    }

    private sealed class BacklogState
    {
        public DateTimeOffset? LastProcessedUtc { get; set; }

        public ulong[] KnownDmUserIds { get; set; } = Array.Empty<ulong>();
    }
}
