using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>Один человек в списке автодополнения пользователей.</summary>
/// <param name="Person">Все связанные аккаунты человека.</param>
/// <param name="Representative">Аккаунт, чьё значение будет передано в команду.</param>
/// <param name="Label">Текст строки для выпадающего списка.</param>
/// <param name="Value">Значение подсказки с префиксом платформы.</param>
internal sealed record UserSuggestion(
    IReadOnlyList<AccountDto> Person,
    AccountDto Representative,
    string Label,
    string Value);

/// <summary>
///     Собирает единый список пользователей для автодополнения Discord-команд:
///     связанные аккаунты одного человека объединяются в одну строку, а поиск
///     идёт без учёта регистра по именам, никам и идентификаторам всех аккаунтов.
/// </summary>
internal static class UserAutocompleteList
{
    /// <summary>Максимальная длина текста подсказки Discord.</summary>
    public const int MaxLabelLength = 100;

    /// <summary>Строит объединённый список людей для текущего запроса.</summary>
    /// <param name="guild">Текущий сервер Discord или null вне сервера.</param>
    /// <param name="query">Введённый пользователем текст для живого поиска.</param>
    /// <param name="identity">Клиент IdentityService для подсказок и профилей.</param>
    /// <param name="logger">Журнал для ошибок IdentityService.</param>
    /// <param name="maxChoices">Максимальное число подсказок.</param>
    /// <param name="maxGuildMembers">Максимальное число участников сервера в подсказках.</param>
    /// <param name="guildMemberFilter">Необязательный фильтр участников сервера до загрузки профилей.</param>
    /// <param name="suffixSelector">
    ///     Необязательная функция, добавляющая суффикс к строке выбора; возврат <see langword="null" />
    ///     исключает человека из списка.
    /// </param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Упорядоченный список уникальных людей без дублей аккаунтов.</returns>
    public static async Task<IReadOnlyList<UserSuggestion>> BuildAsync(
        SocketGuild? guild,
        string query,
        IdentityServiceClient identity,
        ILogger logger,
        int maxChoices,
        int maxGuildMembers,
        Func<SocketGuildUser, bool>? guildMemberFilter = null,
        Func<IReadOnlyList<AccountDto>, SocketGuildUser?, string?>? suffixSelector = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AccountDto> dbAccounts = Array.Empty<AccountDto>();
        try
        {
            dbAccounts = await identity.SuggestAccountsAsync(query, maxChoices, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "[USERS] Не удалось получить подсказки из базы связок по запросу «{Query}»",
                query);
        }

        var dbGroups = AccountPeople.Group(dbAccounts)
            .Select(group => group.ToList())
            .ToList();
        var dbGroupByDiscordId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < dbGroups.Count; index++)
        {
            foreach (var account in dbGroups[index].Where(IsDiscord))
                dbGroupByDiscordId[account.ExternalId] = index;
        }

        var addedDbGroups = new HashSet<int>();
        var seenLinkGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var people = new List<List<AccountDto>>();

        void AddPerson(IEnumerable<AccountDto> accounts)
        {
            var distinct = accounts
                .GroupBy(AccountQuery.ToReference, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            if (distinct.Count == 0)
                return;

            var linkGroup = distinct
                .Select(x => x.LinkGroupId)
                .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            if (linkGroup is not null && !seenLinkGroups.Add(linkGroup))
                return;

            people.Add(distinct);
        }

        var matchedMembers = new List<SocketGuildUser>();
        if (guild is not null)
        {
            matchedMembers = guild.Users
                .Where(x => !x.IsBot && (guildMemberFilter?.Invoke(x) ?? true) && MemberMatches(x, query))
                .OrderBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Take(maxGuildMembers)
                .ToList();
        }

        var membersWithoutDbGroup = matchedMembers
            .Where(member => !dbGroupByDiscordId.ContainsKey(member.Id.ToString()))
            .ToList();
        var loadedProfiles = await Task.WhenAll(membersWithoutDbGroup.Select(async member =>
        {
            try
            {
                var profile = await identity.GetProfileAsync(
                    Platforms.Discord,
                    member.Id.ToString(),
                    cancellationToken);
                return (Member: member, Profile: profile);
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[USERS] Не удалось загрузить профиль участника {MemberId}",
                    member.Id);
                return (Member: member, Profile: (ProfileDto?)null);
            }
        }));

        foreach (var member in matchedMembers)
        {
            if (dbGroupByDiscordId.TryGetValue(member.Id.ToString(), out var groupIndex))
            {
                if (addedDbGroups.Add(groupIndex))
                    AddPerson(dbGroups[groupIndex]);
                continue;
            }

            var profile = loadedProfiles.FirstOrDefault(item => item.Member.Id == member.Id).Profile;
            if (profile is not null)
            {
                var accounts = new List<AccountDto> { profile.Account };
                accounts.AddRange(profile.LinkedAccounts);
                AddPerson(accounts);
            }
            else
            {
                AddPerson(new[]
                {
                    new AccountDto(
                        Platforms.Discord,
                        member.Id.ToString(),
                        member.Username,
                        member.DisplayName,
                        null,
                        false)
                });
            }
        }

        for (var index = 0; index < dbGroups.Count; index++)
        {
            if (addedDbGroups.Add(index))
                AddPerson(dbGroups[index]);
        }

        var choices = new List<UserSuggestion>(maxChoices);
        var seenValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var person in people)
        {
            if (choices.Count >= maxChoices)
                break;

            var member = FindMember(guild, person);
            var extraNames = member is null
                ? null
                : new[] { member.DisplayName, member.GlobalName, member.Username };
            if (!AccountPeople.Matches(person, query, extraNames))
                continue;

            var suffix = suffixSelector?.Invoke(person, member);
            if (suffix is null)
                continue;

            var representative = AccountPeople.Representative(person, Platforms.Discord);
            var value = ValueFor(representative);
            if (!seenValues.Add(value))
                continue;

            Dictionary<string, string>? displayNames = null;
            if (member is not null)
            {
                var discordAccount = person.FirstOrDefault(x =>
                    IsDiscord(x) && string.Equals(x.ExternalId, member.Id.ToString(), StringComparison.Ordinal));
                if (discordAccount is not null)
                {
                    displayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        [AccountQuery.ToReference(discordAccount)] = member.GlobalName ?? member.Username
                    };
                }
            }

            var label = AccountPeople.FormatChoice(
                person,
                Platforms.Discord,
                member?.DisplayName,
                displayNames);
            choices.Add(new UserSuggestion(
                person,
                representative,
                Truncate(label + suffix),
                value));
        }

        return choices;
    }

    private static SocketGuildUser? FindMember(SocketGuild? guild, IReadOnlyList<AccountDto> person)
    {
        if (guild is null)
            return null;

        foreach (var account in person)
        {
            if (!IsDiscord(account) || !ulong.TryParse(account.ExternalId, out var id))
                continue;

            var member = guild.GetUser(id);
            if (member is not null)
                return member;
        }

        return null;
    }

    private static bool MemberMatches(IGuildUser member, string query)
    {
        var normalizedQuery = AccountQuery.NormalizeUsername(query);
        if (normalizedQuery.Length == 0)
            return true;

        return MatchesText(member.DisplayName, normalizedQuery) ||
               MatchesText(member.GlobalName, normalizedQuery) ||
               MatchesText(member.Username, normalizedQuery) ||
               MatchesText(member.Id.ToString(), normalizedQuery);
    }

    private static bool MatchesText(string? value, string normalizedQuery)
        => !string.IsNullOrWhiteSpace(value) &&
           AccountQuery.NormalizeUsername(value).Contains(normalizedQuery, StringComparison.Ordinal);

    private static bool IsDiscord(AccountDto account)
        => string.Equals(
            Platforms.Normalize(account.Platform),
            Platforms.Discord,
            StringComparison.OrdinalIgnoreCase);

    private static string ValueFor(AccountDto account)
    {
        if (string.Equals(
                Platforms.Normalize(account.Platform),
                Platforms.Telegram,
                StringComparison.OrdinalIgnoreCase))
        {
            var username = account.Username.Trim().TrimStart('@');
            return username.Length > 0
                ? $"tg:{username}"
                : $"tg:{account.ExternalId}";
        }

        return $"{Platforms.Normalize(account.Platform)}:{account.ExternalId}";
    }

    private static string Truncate(string value)
        => value.Length <= MaxLabelLength ? value : value[..MaxLabelLength];
}
