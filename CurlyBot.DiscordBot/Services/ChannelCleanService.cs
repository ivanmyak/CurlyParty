using System.Net;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>Результат разрешения канала для очистки.</summary>
/// <param name="Channel">Найденный текстовый канал или <c>null</c>.</param>
/// <param name="Error">Текст ошибки для пользователя или <c>null</c>.</param>
public sealed record ChannelCleanTarget(SocketTextChannel? Channel, string? Error);

/// <summary>Параметры очистки текстового канала.</summary>
/// <param name="HardClean">Удалять ли закреплённые сообщения.</param>
/// <param name="After">Минимальная дата сообщений (включительно) или <c>null</c>.</param>
/// <param name="Before">Максимальная дата сообщений (включительно) или <c>null</c>.</param>
public sealed record ChannelCleanOptions(bool HardClean, DateOnly? After, DateOnly? Before);

/// <summary>Итог очистки текстового канала.</summary>
/// <param name="Ok">Успешно ли выполнена очистка.</param>
/// <param name="Message">Текст ответа пользователю.</param>
/// <param name="Deleted">Сколько сообщений удалено.</param>
/// <param name="SkippedPinned">Сколько закреплённых сообщений пропущено.</param>
/// <param name="Failed">Сколько сообщений не удалось удалить.</param>
/// <param name="Scanned">Сколько сообщений просмотрено.</param>
public sealed record ChannelCleanResult(
    bool Ok,
    string Message,
    int Deleted,
    int SkippedPinned,
    int Failed,
    int Scanned);

/// <summary>
///     Очищает историю текстовых каналов Discord для команды <c>/clean_this_channel</c>:
///     выбирает целевой канал (в том числе из личных сообщений), проверяет права
///     администратора и удаляет сообщения по фильтру дат и закреплённости.
/// </summary>
public sealed class ChannelCleanService
{
    private const int PageSize = 100;
    private const int BulkDeleteLimit = 100;
    private static readonly TimeSpan BulkDeleteAgeLimit = TimeSpan.FromDays(14);

    private readonly DiscordSocketClient _client;
    private readonly ILogger<ChannelCleanService> _logger;

    /// <summary>Создаёт сервис очистки каналов.</summary>
    /// <param name="client">Клиент Discord для поиска каналов и пользователей.</param>
    /// <param name="logger">Журнал сервиса.</param>
    public ChannelCleanService(DiscordSocketClient client, ILogger<ChannelCleanService> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <summary>
    ///     Возвращает серверы, среди которых нужно выбирать канал: на сервере — только
    ///     текущий сервер, в личных сообщениях — общие серверы пользователя с ботом.
    /// </summary>
    /// <param name="context">Контекст взаимодействия Discord.</param>
    /// <returns>Список серверов для поиска канала.</returns>
    public IReadOnlyList<SocketGuild> GetCandidateGuilds(IInteractionContext context)
    {
        if (context.Guild is { } current)
        {
            var socketGuild = current as SocketGuild ?? _client.GetGuild(current.Id);
            if (socketGuild is not null)
                return new[] { socketGuild };
        }

        var userId = context.User.Id;
        var mutual = _client.Guilds
            .Where(guild => guild.GetUser(userId) is not null)
            .OrderBy(guild => guild.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (mutual.Count > 0)
            return mutual;

        return _client.Guilds
            .OrderBy(guild => guild.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    ///     Находит целевой канал, проверяет права администратора у отправителя и права
    ///     бота на управление сообщениями.
    /// </summary>
    /// <param name="context">Контекст взаимодействия Discord.</param>
    /// <param name="channelName">
    ///     Идентификатор или имя выбранного канала; <c>null</c> — текущий канал на сервере.
    /// </param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Найденный канал или текст ошибки.</returns>
    public async Task<ChannelCleanTarget> ResolveTargetAsync(
        IInteractionContext context,
        string? channelName,
        CancellationToken cancellationToken = default)
    {
        SocketTextChannel? channel;

        if (string.IsNullOrWhiteSpace(channelName))
        {
            if (context.Guild is null)
            {
                return new ChannelCleanTarget(
                    null,
                    "В личных сообщениях обязательно выберите канал сервера в параметре `channel_name`.");
            }

            if (context.Channel is not SocketTextChannel current || current.Guild.Id != context.Guild.Id)
            {
                return new ChannelCleanTarget(
                    null,
                    "Не удалось определить текущий текстовый канал. Укажите `channel_name`.");
            }

            channel = current;
        }
        else
        {
            channel = await FindChannelAsync(context, channelName.Trim(), cancellationToken);
            if (channel is null)
            {
                return new ChannelCleanTarget(
                    null,
                    "Канал не найден. Выберите один из каналов в параметре `channel_name`.");
            }
        }

        var guild = (IGuild)channel.Guild;
        var caller = channel.Guild.GetUser(context.User.Id)
                     ?? await guild.GetUserAsync(context.User.Id);
        cancellationToken.ThrowIfCancellationRequested();
        if (caller is null ||
            (channel.Guild.OwnerId != context.User.Id && !caller.GuildPermissions.Administrator))
        {
            return new ChannelCleanTarget(
                null,
                "Команда доступна только администратору сервера.");
        }

        var bot = channel.Guild.CurrentUser
                  ?? await guild.GetCurrentUserAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (bot is null)
        {
            return new ChannelCleanTarget(
                null,
                "Не удалось определить права бота на сервере.");
        }

        var permissions = bot.GetPermissions(channel);
        if (!permissions.ViewChannel || !permissions.ManageMessages)
        {
            return new ChannelCleanTarget(
                null,
                $"У бота нет прав на просмотр и удаление сообщений в канале {channel.Mention}. " +
                "Нужны права «Просмотр каналов» и «Управление сообщениями».");
        }

        return new ChannelCleanTarget(channel, null);
    }

    /// <summary>
    ///     Удаляет сообщения канала, подходящие под фильтр. Сообщения младше 14 суток
    ///     удаляются пакетно, старые и закреплённые (при <c>hard_clean</c>) — по одному.
    /// </summary>
    /// <param name="channel">Текстовый канал для очистки.</param>
    /// <param name="options">Параметры очистки.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Итог очистки и текст ответа пользователю.</returns>
    public async Task<ChannelCleanResult> CleanAsync(
        SocketTextChannel channel,
        ChannelCleanOptions options,
        CancellationToken cancellationToken = default)
    {
        var timeZone = TimeZoneInfo.Local;
        var now = DateTimeOffset.UtcNow;
        var bulkCutoff = now.Subtract(BulkDeleteAgeLimit).AddMinutes(5);
        var today = ChannelCleanQuery.GetLocalDate(now, timeZone);

        ulong? beforeId = null;
        if (options.Before is { } beforeDate &&
            beforeDate < today &&
            ChannelCleanQuery.TryGetExclusiveBeforeSnowflake(beforeDate, timeZone, out var boundary) &&
            boundary > 0)
        {
            beforeId = boundary;
        }

        var scanned = 0;
        var deleted = 0;
        var skippedPinned = 0;
        var failed = 0;
        string? fatalError = null;
        var stop = false;

        try
        {
            while (!stop && !cancellationToken.IsCancellationRequested)
            {
                var page = beforeId is null
                    ? await channel.GetMessagesAsync(PageSize).FlattenAsync()
                    : await channel.GetMessagesAsync(beforeId.Value, Direction.Before, PageSize).FlattenAsync();

                var ordered = page.OrderByDescending(message => message.Id).ToList();
                if (ordered.Count == 0)
                    break;

                beforeId = ordered[^1].Id;

                var toBulkDelete = new List<IMessage>();
                var toDeleteIndividually = new List<IMessage>();

                foreach (var message in ordered)
                {
                    var localDate = ChannelCleanQuery.GetLocalDate(message.CreatedAt, timeZone);
                    if (options.After is { } after && localDate < after)
                    {
                        // Сообщения идут от новых к старым: дальше подходящих по дате уже не будет.
                        stop = true;
                        break;
                    }

                    if (!ChannelCleanQuery.MatchesDate(message.CreatedAt, options.After, options.Before, timeZone))
                        continue;

                    scanned++;

                    if (message.IsPinned)
                    {
                        if (!options.HardClean)
                        {
                            skippedPinned++;
                            continue;
                        }

                        toDeleteIndividually.Add(message);
                        continue;
                    }

                    if (message.CreatedAt < bulkCutoff)
                        toDeleteIndividually.Add(message);
                    else
                        toBulkDelete.Add(message);
                }

                foreach (var chunk in toBulkDelete.Chunk(BulkDeleteLimit))
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;

                    try
                    {
                        await channel.DeleteMessagesAsync(chunk);
                        deleted += chunk.Length;
                    }
                    catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
                    {
                        fatalError = $"Нет прав удалять сообщения в канале {channel.Mention}.";
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(
                            ex,
                            "[CLEAN] Пакетное удаление в канале {ChannelId} не удалось, удаляю по одному",
                            channel.Id);
                        foreach (var message in chunk)
                        {
                            var outcome = await DeleteSingleAsync(channel, message.Id, cancellationToken);
                            if (outcome == DeleteOutcome.Deleted)
                                deleted++;
                            else if (outcome == DeleteOutcome.Forbidden)
                            {
                                fatalError = $"Нет прав удалять сообщения в канале {channel.Mention}.";
                                break;
                            }
                            else if (outcome == DeleteOutcome.Failed)
                                failed++;
                        }

                        if (fatalError is not null)
                            break;
                    }
                }

                if (fatalError is not null)
                    break;

                foreach (var message in toDeleteIndividually)
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;

                    var outcome = await DeleteSingleAsync(channel, message.Id, cancellationToken);
                    if (outcome == DeleteOutcome.Deleted)
                        deleted++;
                    else if (outcome == DeleteOutcome.Forbidden)
                    {
                        fatalError = $"Нет прав удалять сообщения в канале {channel.Mention}.";
                        break;
                    }
                    else if (outcome == DeleteOutcome.Failed)
                        failed++;
                }

                if (fatalError is not null)
                    break;

                if (ordered.Count < PageSize)
                    break;
            }
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            fatalError = $"Нет доступа к истории канала {channel.Mention}.";
            _logger.LogWarning(
                ex,
                "[CLEAN] Нет доступа к истории канала {ChannelId} на сервере {GuildId}",
                channel.Id,
                channel.Guild.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            fatalError = $"Ошибка очистки канала {channel.Mention}: {ex.Message}";
            _logger.LogError(
                ex,
                "[CLEAN] Ошибка очистки канала {ChannelId} на сервере {GuildId}",
                channel.Id,
                channel.Guild.Id);
        }

        if (fatalError is not null)
        {
            return new ChannelCleanResult(
                false,
                $"{fatalError} Удалено сообщений: {deleted}.",
                deleted,
                skippedPinned,
                failed,
                scanned);
        }

        _logger.LogInformation(
            "[CLEAN] Канал {ChannelId} на сервере {GuildId}: просмотрено={Scanned}, удалено={Deleted}, пропущено закреплённых={SkippedPinned}, ошибок={Failed}, hard_clean={HardClean}, after={After}, before={Before}",
            channel.Id,
            channel.Guild.Id,
            scanned,
            deleted,
            skippedPinned,
            failed,
            options.HardClean,
            options.After?.ToString("yyyy-MM-dd") ?? "-",
            options.Before?.ToString("yyyy-MM-dd") ?? "-");

        return new ChannelCleanResult(
            true,
            BuildSummary(channel, options, deleted, skippedPinned, failed, scanned),
            deleted,
            skippedPinned,
            failed,
            scanned);
    }

    private async Task<SocketTextChannel?> FindChannelAsync(
        IInteractionContext context,
        string query,
        CancellationToken cancellationToken)
    {
        if (ulong.TryParse(query, out var channelId))
        {
            var byId = _client.GetChannel(channelId) as SocketTextChannel;
            if (byId is not null && IsAllowed(context, byId.Guild))
                return byId;
        }

        var name = query.TrimStart('#');
        if (name.Length == 0)
            return null;

        foreach (var guild in GetCandidateGuilds(context))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = guild.TextChannels.FirstOrDefault(
                channel => channel.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }

        return null;
    }

    private static bool IsAllowed(IInteractionContext context, SocketGuild guild)
        => context.Guild is null || guild.Id == context.Guild.Id;

    private async Task<DeleteOutcome> DeleteSingleAsync(
        SocketTextChannel channel,
        ulong messageId,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return DeleteOutcome.Failed;

        try
        {
            await channel.DeleteMessageAsync(messageId);
            return DeleteOutcome.Deleted;
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.NotFound)
        {
            // Сообщение уже удалено вручную или другим способом.
            return DeleteOutcome.NotFound;
        }
        catch (HttpException ex) when (ex.HttpCode == HttpStatusCode.Forbidden)
        {
            _logger.LogWarning(
                ex,
                "[CLEAN] Нет прав удалить сообщение {MessageId} в канале {ChannelId}",
                messageId,
                channel.Id);
            return DeleteOutcome.Forbidden;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[CLEAN] Не удалось удалить сообщение {MessageId} в канале {ChannelId}",
                messageId,
                channel.Id);
            return DeleteOutcome.Failed;
        }
    }

    private static string BuildSummary(
        SocketTextChannel channel,
        ChannelCleanOptions options,
        int deleted,
        int skippedPinned,
        int failed,
        int scanned)
    {
        if (scanned == 0 && skippedPinned == 0)
            return $"В канале {channel.Mention} не найдено сообщений, подходящих под фильтр.";

        var parts = new List<string>
        {
            $"Очистка канала {channel.Mention} завершена. Удалено сообщений: {deleted}."
        };

        if (skippedPinned > 0)
        {
            parts.Add(options.HardClean
                ? $"Не удалось удалить закреплённых: {skippedPinned}."
                : $"Пропущено закреплённых: {skippedPinned} (используйте `hard_clean=true`, чтобы удалить и их).");
        }

        if (failed > 0)
            parts.Add($"Не удалось удалить сообщений: {failed}.");

        if (deleted == 0 && skippedPinned > 0)
            parts.Add("Незакреплённых сообщений для удаления не нашлось.");

        return string.Join(" ", parts);
    }

    private enum DeleteOutcome
    {
        Deleted,
        NotFound,
        Forbidden,
        Failed
    }
}
