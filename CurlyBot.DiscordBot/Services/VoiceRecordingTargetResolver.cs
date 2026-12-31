using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Находит участника сервера для команды <c>/voice-record</c>: отправителя
///     в личных сообщениях или выбранного пользователя по ID, упоминанию, имени
///     либо связанному аккаунту. Предпочтение отдаётся участникам в голосовых каналах.
/// </summary>
/// <param name="client">Клиент Discord для поиска участников по серверам.</param>
/// <param name="identity">Клиент IdentityService для поиска связанных аккаунтов.</param>
/// <param name="logger">Журнал службы.</param>
public sealed class VoiceRecordingTargetResolver(
    DiscordSocketClient client,
    IdentityServiceClient identity,
    ILogger<VoiceRecordingTargetResolver> logger)
{
    /// <summary>Находит участника по его Discord ID, предпочитая тех, кто в голосовом канале.</summary>
    /// <param name="userId">Идентификатор пользователя Discord.</param>
    /// <param name="preferredGuild">Сервер, на котором вызвана команда; может отсутствовать в личных сообщениях.</param>
    /// <returns>Участник сервера или <see langword="null"/>, если он не найден.</returns>
    public SocketGuildUser? ResolveCaller(ulong userId, SocketGuild? preferredGuild = null)
        => FindMemberById(userId, preferredGuild);

    /// <summary>
    ///     Находит пользователя для параметра <c>record_user</c> по строковому запросу
    ///     (значение автодополнения, упоминание, ID, имя или связанный аккаунт).
    /// </summary>
    /// <param name="preferredGuild">Текущий сервер или <see langword="null"/>.</param>
    /// <param name="query">Запрос пользователя.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Найденный участник и текст ошибки при неудаче.</returns>
    public async Task<(SocketGuildUser? Member, string? Error)> ResolveRecordUserAsync(
        SocketGuild? preferredGuild,
        string query,
        CancellationToken cancellationToken = default)
    {
        var trimmed = query.Trim();
        if (trimmed.Length == 0)
            return (null, "Укажите пользователя для записи.");

        var parsed = AccountQuery.Parse(Platforms.Discord, trimmed);
        if (parsed.Platform == Platforms.Discord)
        {
            var local = FindDiscordMember(preferredGuild, parsed);
            if (local.Member is not null)
                return (local.Member, null);
            if (local.Error is not null)
                return (null, local.Error);
        }

        FindAccountsResponse found;
        try
        {
            found = await identity.FindAccountsAsync(trimmed, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "[VOICERECORD] Не удалось найти пользователя {Query} в IdentityService",
                trimmed);
            return (null, "Сервис пользователей временно недоступен. Попробуйте позже.");
        }

        var explicitPlatform = AccountQuery.DetectExplicitPlatform(trimmed);
        var accounts = explicitPlatform is null
            ? found.Accounts
            : found.Accounts
                .Where(account => string.Equals(account.Platform, explicitPlatform, StringComparison.OrdinalIgnoreCase))
                .ToArray();

        var matches = new List<SocketGuildUser>();
        foreach (var person in AccountPeople.Group(accounts))
        {
            foreach (var account in person)
            {
                if (!string.Equals(
                        Platforms.Normalize(account.Platform),
                        Platforms.Discord,
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!ulong.TryParse(account.ExternalId, out var id))
                    continue;

                var member = FindMemberById(id, preferredGuild);
                if (member is not null)
                    matches.Add(member);
            }
        }

        var distinct = Deduplicate(matches);
        if (distinct.Count == 0)
            return (null, $"Пользователь «{trimmed}» не найден среди участников сервера.");

        return SelectCandidate(distinct, trimmed);
    }

    private (SocketGuildUser? Member, string? Error) FindDiscordMember(
        SocketGuild? preferredGuild,
        ParsedAccountQuery parsed)
    {
        if (parsed.Kind == AccountQueryKind.ExternalId)
        {
            if (!ulong.TryParse(parsed.Value, out var id))
                return (null, null);
            return (FindMemberById(id, preferredGuild), null);
        }

        var normalized = parsed.Value;
        var matches = new List<SocketGuildUser>();
        foreach (var guild in OrderGuilds(preferredGuild))
        {
            foreach (var member in guild.Users)
            {
                if (member.IsBot || !MatchesName(member, normalized))
                    continue;
                matches.Add(member);
            }
        }

        var distinct = Deduplicate(matches);
        if (distinct.Count == 0)
            return (null, null);
        return SelectCandidate(distinct, parsed.Value);
    }

    private SocketGuildUser? FindMemberById(ulong userId, SocketGuild? preferredGuild)
    {
        SocketGuildUser? fallback = null;
        foreach (var guild in OrderGuilds(preferredGuild))
        {
            var member = guild.GetUser(userId);
            if (member is null)
                continue;
            if (member.VoiceChannel is not null)
                return member;
            fallback ??= member;
        }

        return fallback;
    }

    private IEnumerable<SocketGuild> OrderGuilds(SocketGuild? preferredGuild)
    {
        if (preferredGuild is not null)
            yield return preferredGuild;

        foreach (var guild in client.Guilds)
        {
            if (preferredGuild is null || guild.Id != preferredGuild.Id)
                yield return guild;
        }
    }

    private static bool MatchesName(SocketGuildUser member, string normalizedQuery)
    {
        return string.Equals(AccountQuery.NormalizeUsername(member.Username), normalizedQuery, StringComparison.Ordinal) ||
               string.Equals(AccountQuery.NormalizeUsername(member.DisplayName), normalizedQuery, StringComparison.Ordinal) ||
               string.Equals(AccountQuery.NormalizeUsername(member.GlobalName), normalizedQuery, StringComparison.Ordinal);
    }

    private static List<SocketGuildUser> Deduplicate(IEnumerable<SocketGuildUser> members)
        => members
            .GroupBy(member => member.Id)
            .Select(group => group.FirstOrDefault(member => member.VoiceChannel is not null) ?? group.First())
            .ToList();

    private static (SocketGuildUser? Member, string? Error) SelectCandidate(
        List<SocketGuildUser> matches,
        string query)
    {
        var inVoice = matches.Where(member => member.VoiceChannel is not null).ToList();
        if (inVoice.Count == 1)
            return (inVoice[0], null);
        if (inVoice.Count > 1)
        {
            return (null,
                $"Найдено несколько пользователей в голосовых каналах: {Describe(inVoice)}. Укажите Discord ID.");
        }

        if (matches.Count == 1)
            return (matches[0], null);

        return (null,
            $"Найдено несколько пользователей: {Describe(matches)}. Укажите Discord ID или упоминание.");
    }

    private static string Describe(IEnumerable<SocketGuildUser> members)
        => string.Join(", ", members.Take(5).Select(member => $"{member.DisplayName} ({member.Id})"));
}
