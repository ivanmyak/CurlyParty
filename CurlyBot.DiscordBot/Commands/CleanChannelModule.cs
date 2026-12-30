using CurlyBot.DiscordBot.Services;
using Discord;
using Discord.Interactions;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Commands;

/// <summary>
///     Слэш-команда <c>/clean_this_channel</c>: очищает историю текстового канала
///     (только администратор). Работает на сервере и в личных сообщениях с ботом;
///     в личных сообщениях канал сервера нужно выбрать явно.
/// </summary>
public sealed class CleanChannelModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly ChannelCleanService _cleaner;
    private readonly ILogger<LoggingService> _logger;

    /// <summary>Создаёт модуль команды очистки канала.</summary>
    /// <param name="cleaner">Сервис очистки каналов.</param>
    /// <param name="logger">Журнал бота.</param>
    public CleanChannelModule(ChannelCleanService cleaner, ILogger<LoggingService> logger)
    {
        _cleaner = cleaner;
        _logger = logger;
    }

    /// <summary>
    ///     Очищает историю выбранного текстового канала, при необходимости удаляя
    ///     закреплённые сообщения и ограничивая выборку диапазоном дат.
    /// </summary>
    /// <param name="hardClean">
    ///     Удалять ли закреплённые сообщения; по умолчанию <see langword="false"/>.
    /// </param>
    /// <param name="channelName">
    ///     Выбранный канал (ID из автодополнения или имя). По умолчанию — текущий канал
    ///     на сервере; в личных сообщениях параметр обязателен.
    /// </param>
    /// <param name="cleanAfter">
    ///     Дата в формате <c>ДД.ММ.ГГГГ</c>: удалять сообщения начиная с неё включительно.
    /// </param>
    /// <param name="cleanBefore">
    ///     Дата в формате <c>ДД.ММ.ГГГГ</c>: удалять сообщения по неё включительно.
    /// </param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("clean_this_channel", "Очистить историю канала (только администратор)")]
    [CommandContextType(InteractionContextType.Guild, InteractionContextType.BotDm)]
    [DefaultMemberPermissions(GuildPermission.Administrator)]
    public async Task CleanThisChannelAsync(
        [Summary("hard_clean", "Удалять даже закреплённые сообщения (по умолчанию false)")]
        bool hardClean = false,
        [Summary("channel_name", "Канал для очистки (в ЛС обязательно выберите канал сервера)")]
        [Autocomplete(typeof(ChannelCleanAutocompleteHandler))]
        string? channelName = null,
        [Summary("clean_after", "Удалить сообщения начиная с даты (включительно), формат ДД.ММ.ГГГГ")]
        string? cleanAfter = null,
        [Summary("clean_before", "Удалить сообщения по дату (включительно), формат ДД.ММ.ГГГГ")]
        string? cleanBefore = null)
    {
        var ephemeral = Context.Guild is not null;
        await DeferAsync(ephemeral: ephemeral);

        DateOnly? after = null;
        DateOnly? before = null;

        if (!string.IsNullOrWhiteSpace(cleanAfter))
        {
            if (!ChannelCleanQuery.TryParseDate(cleanAfter, out var parsedAfter))
            {
                await FollowupAsync(
                    "Не удалось разобрать дату `clean_after`. Используйте формат `ДД.ММ.ГГГГ`, например `30.12.2026`.",
                    ephemeral: ephemeral);
                return;
            }

            after = parsedAfter;
        }

        if (!string.IsNullOrWhiteSpace(cleanBefore))
        {
            if (!ChannelCleanQuery.TryParseDate(cleanBefore, out var parsedBefore))
            {
                await FollowupAsync(
                    "Не удалось разобрать дату `clean_before`. Используйте формат `ДД.ММ.ГГГГ`, например `30.12.2026`.",
                    ephemeral: ephemeral);
                return;
            }

            before = parsedBefore;
        }

        if (after.HasValue && before.HasValue && after.Value > before.Value)
        {
            await FollowupAsync(
                $"Дата `clean_after` ({after.Value:dd.MM.yyyy}) позже `clean_before` ({before.Value:dd.MM.yyyy}). " +
                "Укажите корректный диапазон.",
                ephemeral: ephemeral);
            return;
        }

        var target = await _cleaner.ResolveTargetAsync(Context, channelName);
        if (target.Channel is null)
        {
            await FollowupAsync(target.Error ?? "Не удалось выбрать канал.", ephemeral: ephemeral);
            return;
        }

        _logger.LogInformation(
            "[CLEAN] Пользователь {User} ({UserId}) очищает канал #{Channel} ({ChannelId}) на сервере {Guild} ({GuildId})",
            Context.User.Username,
            Context.User.Id,
            target.Channel.Name,
            target.Channel.Id,
            target.Channel.Guild.Name,
            target.Channel.Guild.Id);

        var result = await _cleaner.CleanAsync(
            target.Channel,
            new ChannelCleanOptions(hardClean, after, before));

        await FollowupAsync(result.Message, ephemeral: ephemeral);
    }
}
