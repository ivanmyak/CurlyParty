using CurlyBot.Clients;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Автодополнение параметра <c>record_user</c> команды <c>/voice-record</c>:
///     показывает только участников сервера, которые сейчас находятся в голосовых каналах.
/// </summary>
/// <param name="identity">Клиент IdentityService для поиска связанных аккаунтов.</param>
/// <param name="client">Клиент Discord для выбора сервера в личных сообщениях.</param>
/// <param name="logger">Журнал службы.</param>
public sealed class VoiceRecordUserAutocompleteHandler(
    IdentityServiceClient identity,
    DiscordSocketClient client,
    ILogger<VoiceRecordUserAutocompleteHandler> logger) : AutocompleteHandler
{
    private const int MaxChoices = 25;
    private const int MaxGuildChoices = 25;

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
        if (guild is null)
        {
            var userId = context.User?.Id;
            guild = client.Guilds.FirstOrDefault(g =>
                        userId is not null && g.GetUser(userId.Value)?.VoiceChannel is not null)
                    ?? client.Guilds.FirstOrDefault(g =>
                        g.Users.Any(member => !member.IsBot && member.VoiceChannel is not null));
        }

        if (guild is null)
            return AutocompletionResult.FromSuccess(Array.Empty<AutocompleteResult>());

        var suggestions = await UserAutocompleteList.BuildAsync(
            guild,
            query,
            identity,
            logger,
            MaxChoices,
            MaxGuildChoices,
            guildMemberFilter: member => !member.IsBot && member.VoiceChannel is not null,
            suffixSelector: (_, member) =>
                member?.VoiceChannel is { } channel ? $" · {channel.Name}" : null);
        var choices = suggestions
            .Select(suggestion => new AutocompleteResult(suggestion.Label, suggestion.Value))
            .ToList();

        return AutocompletionResult.FromSuccess(choices);
    }
}
