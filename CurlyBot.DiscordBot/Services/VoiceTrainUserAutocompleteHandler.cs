using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Автодополнение параметра <c>user</c> команды <c>/voice-train</c>.
///     Работает по аналогии с <c>user</c> в <c>/talk</c>: предлагает участников
///     текущего сервера и связанные аккаунты из IdentityService, но оставляет
///     только тех, для кого есть сохранённые сессии записи голоса.
/// </summary>
/// <param name="training">Сервис обучения для чтения записанных сессий.</param>
/// <param name="identity">Клиент IdentityService для поиска связанных аккаунтов.</param>
/// <param name="logger">Журнал бота.</param>
public sealed class VoiceTrainUserAutocompleteHandler(
    VoiceTrainingService training,
    IdentityServiceClient identity,
    ILogger<VoiceTrainUserAutocompleteHandler> logger) : AutocompleteHandler
{
    private const int MaxChoices = 25;
    private const int MaxGuildChoices = 10;
    private const int MaxLabelLength = 100;

    /// <summary>Формирует список подсказок для текущего значения параметра.</summary>
    /// <param name="context">Контекст взаимодействия, из которого берётся сервер.</param>
    /// <param name="autocompleteInteraction">Взаимодействие автодополнения с введённым текстом.</param>
    /// <param name="parameter">Описание параметра, для которого запрошены подсказки.</param>
    /// <param name="services">Провайдер служб приложения.</param>
    /// <returns>Набор подсказок; ошибки базы не прерывают работу команды.</returns>
    public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context,
        IAutocompleteInteraction autocompleteInteraction,
        IParameterInfo parameter,
        IServiceProvider services)
    {
        var query = (autocompleteInteraction.Data.Current.Value?.ToString() ?? string.Empty).Trim();
        var recorded = training.GetRecordedUsers()
            .GroupBy(u => u.UserId)
            .ToDictionary(g => g.Key, g => g.First());
        var choices = new List<AutocompleteResult>(MaxChoices);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (context is SocketInteractionContext { Guild: { } guild })
        {
            var members = guild.Users
                .Where(x => !x.IsBot && recorded.ContainsKey(x.Id) && Matches(x, query))
                .OrderBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Take(MaxGuildChoices);

            foreach (var member in members)
            {
                var sessions = recorded[member.Id].SessionCount;
                choices.Add(new AutocompleteResult(
                    Truncate($"{member.DisplayName} (@{member.Username}) — сервер, сессий: {sessions}"),
                    $"discord:{member.Id}"));
                seen.Add($"{Platforms.Discord}:{member.Id}");
            }
        }

        try
        {
            foreach (var account in await identity.SuggestAccountsAsync(query, MaxChoices))
            {
                if (choices.Count >= MaxChoices)
                    break;

                if (!seen.Add($"{account.Platform}:{account.ExternalId}"))
                    continue;

                var recordedUser = await FindRecordedUserAsync(account, recorded);
                if (recordedUser is null)
                    continue;

                choices.Add(new AutocompleteResult(
                    Describe(account, recordedUser),
                    ValueFor(account)));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "[VOICETRAIN] Не удалось получить подсказки из базы связок по запросу «{Query}»",
                query);
        }

        return AutocompletionResult.FromSuccess(choices);
    }

    private async Task<RecordedVoiceUser?> FindRecordedUserAsync(
        AccountDto account,
        IReadOnlyDictionary<ulong, RecordedVoiceUser> recorded)
    {
        if (string.Equals(Platforms.Normalize(account.Platform), Platforms.Discord, StringComparison.OrdinalIgnoreCase) &&
            ulong.TryParse(account.ExternalId, out var discordId) &&
            recorded.TryGetValue(discordId, out var direct))
        {
            return direct;
        }

        try
        {
            var profile = await identity.GetProfileAsync(account.Platform, account.ExternalId);
            if (profile is null)
                return null;

            var accounts = new List<AccountDto> { profile.Account, account };
            accounts.AddRange(profile.LinkedAccounts);

            foreach (var linked in accounts)
            {
                if (!string.Equals(Platforms.Normalize(linked.Platform), Platforms.Discord, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (ulong.TryParse(linked.ExternalId, out var linkedId) &&
                    recorded.TryGetValue(linkedId, out var matched))
                {
                    return matched;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[VOICETRAIN] Не удалось проверить связки аккаунта {Platform}:{ExternalId}",
                account.Platform,
                account.ExternalId);
        }

        return null;
    }

    private static bool Matches(IGuildUser user, string query)
        => query.Length == 0
           || user.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
           || user.Username.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static string Describe(AccountDto account, RecordedVoiceUser recordedUser)
        => Truncate(
            $"{account.DisplayName} (@{account.Username}) — {Platforms.DisplayName(account.Platform)}, сессий: {recordedUser.SessionCount}");

    private static string ValueFor(AccountDto account)
        => account.Platform == Platforms.Telegram
            ? $"tg:{account.Username}"
            : $"discord:{account.ExternalId}";

    private static string Truncate(string value)
        => value.Length <= MaxLabelLength ? value : value[..MaxLabelLength];
}
