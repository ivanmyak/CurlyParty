using CurlyBot.Contracts.Tts;
using Discord;
using Discord.Interactions;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Автодополнение параметра <c>voice</c> команды <c>/talk</c>: предлагает
///     короткий enum-список реально установленных голосов Piper.
/// </summary>
/// <param name="voices">Каталог доступных голосов.</param>
public sealed class TalkVoiceAutocompleteHandler(TtsVoiceCatalog voices) : AutocompleteHandler
{
    private const int MaxChoices = 25;
    private const int MaxLabelLength = 100;

    /// <summary>Формирует подсказки голосов с учётом введённого текста.</summary>
    /// <param name="context">Контекст взаимодействия.</param>
    /// <param name="autocompleteInteraction">Взаимодействие автодополнения.</param>
    /// <param name="parameter">Описание параметра.</param>
    /// <param name="services">Провайдер служб приложения.</param>
    /// <returns>Список подсказок для выбора голоса.</returns>
    public override Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context,
        IAutocompleteInteraction autocompleteInteraction,
        IParameterInfo parameter,
        IServiceProvider services)
    {
        var query = (autocompleteInteraction.Data.Current.Value?.ToString() ?? string.Empty).Trim();
        var choices = voices.GetVoices()
            .Where(voice => Matches(voice, query))
            .Take(MaxChoices)
            .Select(voice => new AutocompleteResult(
                Truncate($"{voice.Id} — {voice.DisplayName}: {voice.Description}"),
                voice.Id))
            .ToList();

        return Task.FromResult(AutocompletionResult.FromSuccess(choices));
    }

    private static bool Matches(TtsVoice voice, string query)
        => query.Length == 0
           || voice.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
           || voice.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
           || voice.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private static string Truncate(string value)
        => value.Length <= MaxLabelLength ? value : value[..MaxLabelLength];
}
