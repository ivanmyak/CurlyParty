using CurlyBot.DiscordBot.Services;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Автодополнение параметров-позиций музыкальной очереди
///     (<c>index</c>, <c>index_1</c>, <c>index_2</c>).
///     Предлагает треки из очереди команды <c>/play_list</c> в формате
///     «позиция. название — автор»; текущий трек занимает позицию 1.
/// </summary>
/// <param name="music">Сервис музыкального воспроизведения.</param>
public sealed class MusicQueueIndexAutocompleteHandler(MusicPlayerService music) : AutocompleteHandler
{
    private const int MaxChoices = 25;
    private const int MaxTitleLength = 80;
    private const int MaxLabelLength = 100;

    /// <summary>Формирует подсказки позиций очереди с учётом введённого текста.</summary>
    /// <param name="context">Контекст взаимодействия.</param>
    /// <param name="autocompleteInteraction">Взаимодействие автодополнения.</param>
    /// <param name="parameter">Описание параметра.</param>
    /// <param name="services">Провайдер служб приложения.</param>
    /// <returns>Список подсказок для выбора позиции трека.</returns>
    public override Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context,
        IAutocompleteInteraction autocompleteInteraction,
        IParameterInfo parameter,
        IServiceProvider services)
    {
        if (context is not SocketInteractionContext { Guild: { } guild })
            return Task.FromResult(AutocompletionResult.FromSuccess(Array.Empty<AutocompleteResult>()));

        var query = (autocompleteInteraction.Data.Current.Value?.ToString() ?? string.Empty).Trim();
        var snapshot = music.GetSnapshot(guild.Id);
        var choices = new List<AutocompleteResult>(MaxChoices);
        var position = 1;

        if (snapshot.Current is { } current)
        {
            if (Matches(position, current, query))
            {
                choices.Add(new AutocompleteResult(
                    Truncate($"{position}. ▶ {Describe(current)}"),
                    position.ToString()));
            }

            position++;
        }

        for (var i = 0; i < snapshot.Upcoming.Count && choices.Count < MaxChoices; i++, position++)
        {
            var track = snapshot.Upcoming[i];
            if (!Matches(position, track, query))
                continue;

            choices.Add(new AutocompleteResult(
                Truncate($"{position}. {Describe(track)}"),
                position.ToString()));
        }

        return Task.FromResult(AutocompletionResult.FromSuccess(choices));
    }

    private static bool Matches(int position, MusicTrackInfo track, string query)
    {
        if (query.Length == 0)
            return true;

        return position.ToString().Contains(query, StringComparison.Ordinal)
               || track.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
               || (track.Author?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false);
    }

    private static string Describe(MusicTrackInfo track)
    {
        var title = track.Title.Length <= MaxTitleLength
            ? track.Title
            : track.Title[..MaxTitleLength];

        if (string.IsNullOrWhiteSpace(track.Author))
            return title;

        var author = track.Author.Length <= 30
            ? track.Author
            : track.Author[..30];

        return $"{title} — {author}";
    }

    private static string Truncate(string value)
        => value.Length <= MaxLabelLength ? value : value[..MaxLabelLength];
}
