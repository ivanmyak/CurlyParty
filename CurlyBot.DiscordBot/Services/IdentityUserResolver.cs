using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Разрешение пользователя по строковому запросу так же, как в команде <c>/talk</c>:
///     поиск в IdentityService, группировка связанных аккаунтов и fallback на участника
///     текущего Discord-сервера (упоминание, @username или Discord ID).
/// </summary>
/// <param name="identity">Клиент IdentityService.</param>
/// <param name="logger">Журнал сервиса.</param>
public sealed class IdentityUserResolver(
    IdentityServiceClient identity,
    ILogger<IdentityUserResolver> logger)
{
    /// <summary>
    ///     Находит целевого пользователя по запросу или возвращает самого отправителя.
    /// </summary>
    /// <param name="query">Строка поиска из параметра команды; пустая — сам отправитель.</param>
    /// <param name="guild">Текущий Discord-сервер.</param>
    /// <param name="client">Клиент Discord для запросов некэшированных пользователей.</param>
    /// <param name="caller">Пользователь, вызвавший команду.</param>
    /// <param name="callerAccount">Аккаунт отправителя в IdentityService.</param>
    /// <returns>Найденный аккаунт, его профиль и текст ошибки при неудаче.</returns>
    public async Task<(AccountDto? Target, ProfileDto? Profile, string? Error)> ResolveAsync(
        string? query,
        SocketGuild guild,
        DiscordSocketClient client,
        SocketGuildUser caller,
        AccountDto callerAccount)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            var selfProfile = await identity.GetProfileAsync(
                callerAccount.Platform,
                callerAccount.ExternalId);

            return (callerAccount, selfProfile ?? new ProfileDto(callerAccount, Array.Empty<AccountDto>()), null);
        }

        FindAccountsResponse found;
        try
        {
            found = await identity.FindAccountsAsync(query);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[TALK] Ошибка поиска пользователя по запросу {Query}", query);
            return (null, null, "Сервис пользователей временно недоступен. Попробуйте позже.");
        }

        // Явно указанную платформу (telegram:, упоминание, ссылка) не подменяем
        // предпочтением текущего сервиса.
        var explicitPlatform = AccountQuery.DetectExplicitPlatform(query);
        var candidates = explicitPlatform is null
            ? found.Accounts
            : found.Accounts
                .Where(x => string.Equals(x.Platform, explicitPlatform, StringComparison.OrdinalIgnoreCase))
                .ToArray();

        var people = AccountPeople.Group(candidates);

        if (people.Count == 0)
        {
            var fallback = await ResolveGuildMemberAsync(query, guild, client);
            if (fallback.Error != null)
                return (null, null, fallback.Error);

            if (fallback.Account != null)
            {
                var fallbackProfile = await identity.GetProfileAsync(
                    fallback.Account.Platform,
                    fallback.Account.ExternalId);

                return (fallback.Account, fallbackProfile ?? new ProfileDto(fallback.Account, Array.Empty<AccountDto>()), null);
            }

            return (null, null,
                $"Пользователь «{query}» не найден. Укажите @username из базы, упоминание Discord или @telegram-аккаунт.");
        }

        if (people.Count > 1)
        {
            var variants = string.Join(", ", people.Select(person => AccountPeople.Describe(person)));
            return (null, null, $"Найдено несколько человек: {variants}. Уточните платформу или укажите ID/ссылку.");
        }

        // Связанные аккаунты считаются одним человеком: отвечаем в текущий сервис.
        var target = AccountPeople.Representative(people[0], explicitPlatform ?? Platforms.Discord);
        var profile = await identity.GetProfileAsync(target.Platform, target.ExternalId)
                      ?? new ProfileDto(target, Array.Empty<AccountDto>());

        return (target, profile, null);
    }

    private async Task<(AccountDto? Account, string? Error)> ResolveGuildMemberAsync(
        string query,
        SocketGuild guild,
        DiscordSocketClient client)
    {
        var parsed = AccountQuery.Parse(Platforms.Discord, query);

        // Значение из автодополнения: discord:<id>. Участник мог ещё не писать боту,
        // поэтому регистрируем его в IdentityService по данным Discord.
        if (parsed.Platform == Platforms.Discord &&
            parsed.Kind == AccountQueryKind.ExternalId &&
            ulong.TryParse(parsed.Value, out var userId))
        {
            var byId = guild.GetUser(userId)
                       ?? await client.GetUserAsync(
                           userId,
                           new RequestOptions { RetryMode = RetryMode.AlwaysRetry }) as SocketUser;

            if (byId is null)
                return (null, null);

            var byIdAccount = await identity.UpsertAccountAsync(
                Platforms.Discord,
                byId.Id.ToString(),
                byId.Username,
                (byId as IGuildUser)?.DisplayName ?? byId.GlobalName ?? byId.Username);

            return (byIdAccount, null);
        }

        var normalized = AccountQuery.NormalizeUsername(query);

        var matches = guild.Users
            .Where(x =>
                string.Equals(x.Username.ToLowerInvariant(), normalized, StringComparison.Ordinal) ||
                string.Equals(x.DisplayName.ToLowerInvariant(), normalized, StringComparison.Ordinal))
            .ToList();

        if (matches.Count == 0)
            return (null, null);

        if (matches.Count > 1)
        {
            var variants = string.Join(", ", matches.Select(x => $"{x.DisplayName} ({x.Username})"));
            return (null, $"Найдено несколько участников сервера: {variants}. Укажите @username точнее.");
        }

        var member = matches[0];
        var account = await identity.UpsertAccountAsync(
            Platforms.Discord,
            member.Id.ToString(),
            member.Username,
            member.DisplayName);

        return (account, null);
    }
}
