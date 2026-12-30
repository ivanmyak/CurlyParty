using CurlyBot.Clients;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Автодополнение параметра <c>user</c> команд <c>/talk</c> и <c>/play_this</c>.
///     Участники текущего сервера и сохранённые аккаунты из базы связок (Discord и Telegram)
///     объединяются по людям: все связанные аккаунты одного человека показываются одной
///     строкой, а живой поиск без учёта регистра работает по всем его именам и никам.
/// </summary>
/// <param name="identity">Клиент IdentityService для поиска сохранённых аккаунтов.</param>
/// <param name="logger">Журнал бота.</param>
public sealed class TalkAutocompleteHandler(
    IdentityServiceClient identity,
    ILogger<TalkAutocompleteHandler> logger) : AutocompleteHandler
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
        var suggestions = await UserAutocompleteList.BuildAsync(
            guild,
            query,
            identity,
            logger,
            MaxChoices,
            MaxGuildChoices);
        var choices = suggestions
            .Select(suggestion => new AutocompleteResult(suggestion.Label, suggestion.Value))
            .ToList();

        return AutocompletionResult.FromSuccess(choices);
    }
}
