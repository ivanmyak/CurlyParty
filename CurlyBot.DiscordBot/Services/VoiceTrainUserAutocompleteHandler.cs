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
///     Работает по аналогии с <c>user</c> в <c>/talk</c>: объединяет участников
///     текущего сервера и связанные аккаунты из IdentityService в одну строку на человека,
///     но оставляет только тех, для кого есть сохранённые сессии записи голоса.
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
        var guild = (context as SocketInteractionContext)?.Guild;
        var recorded = training.GetRecordedUsers()
            .GroupBy(u => u.UserId)
            .ToDictionary(g => g.Key, g => g.First());

        var suggestions = await UserAutocompleteList.BuildAsync(
            guild,
            query,
            identity,
            logger,
            MaxChoices,
            MaxGuildChoices,
            guildMemberFilter: member => recorded.ContainsKey(member.Id),
            suffixSelector: (person, _) =>
            {
                var recordedUser = FindRecordedUser(person, recorded);
                return recordedUser is null ? null : $" · сессий: {recordedUser.SessionCount}";
            });
        var choices = suggestions
            .Select(suggestion => new AutocompleteResult(suggestion.Label, suggestion.Value))
            .ToList();

        return AutocompletionResult.FromSuccess(choices);
    }

    private static RecordedVoiceUser? FindRecordedUser(
        IReadOnlyList<AccountDto> person,
        IReadOnlyDictionary<ulong, RecordedVoiceUser> recorded)
    {
        foreach (var account in person)
        {
            if (!string.Equals(
                    Platforms.Normalize(account.Platform),
                    Platforms.Discord,
                    StringComparison.OrdinalIgnoreCase))
                continue;

            if (ulong.TryParse(account.ExternalId, out var discordId) &&
                recorded.TryGetValue(discordId, out var recordedUser))
                return recordedUser;
        }

        return null;
    }
}
