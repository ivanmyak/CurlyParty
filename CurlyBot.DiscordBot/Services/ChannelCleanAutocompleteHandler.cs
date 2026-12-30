using Discord;
using Discord.Interactions;
using Discord.WebSocket;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Автодополнение параметра <c>channel_name</c> команды <c>/clean_this_channel</c>:
///     предлагает текстовые каналы текущего сервера, а в личных сообщениях — каналы
///     общих серверов пользователя с ботом.
/// </summary>
/// <param name="cleaner">Сервис очистки каналов.</param>
public sealed class ChannelCleanAutocompleteHandler(ChannelCleanService cleaner) : AutocompleteHandler
{
    private const int MaxChoices = 25;
    private const int MaxLabelLength = 100;

    /// <summary>Формирует список каналов с учётом введённого пользователем запроса.</summary>
    /// <param name="context">Контекст взаимодействия.</param>
    /// <param name="autocompleteInteraction">Запрос автодополнения.</param>
    /// <param name="parameter">Описание параметра.</param>
    /// <param name="services">Сервисы приложения.</param>
    /// <returns>Список вариантов выбора канала.</returns>
    public override Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context,
        IAutocompleteInteraction autocompleteInteraction,
        IParameterInfo parameter,
        IServiceProvider services)
    {
        var query = (autocompleteInteraction.Data.Current.Value?.ToString() ?? string.Empty)
            .Trim()
            .TrimStart('#');
        var inDirectMessage = context.Guild is null;
        var choices = new List<AutocompleteResult>(MaxChoices);

        foreach (var guild in cleaner.GetCandidateGuilds(context))
        {
            foreach (var channel in guild.TextChannels.OrderBy(channel => channel.Position))
            {
                if (choices.Count >= MaxChoices)
                    return Task.FromResult(AutocompletionResult.FromSuccess(choices));

                if (!Matches(channel, guild, query, inDirectMessage))
                    continue;

                var label = inDirectMessage
                    ? $"{guild.Name} / #{channel.Name}"
                    : $"#{channel.Name}";

                choices.Add(new AutocompleteResult(
                    Truncate(label),
                    channel.Id.ToString()));
            }
        }

        return Task.FromResult(AutocompletionResult.FromSuccess(choices));
    }

    private static bool Matches(
        SocketTextChannel channel,
        SocketGuild guild,
        string query,
        bool includeGuildName)
    {
        if (query.Length == 0)
            return true;

        return channel.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
               || channel.Id.ToString().StartsWith(query, StringComparison.Ordinal)
               || (includeGuildName &&
                   guild.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase));
    }

    private static string Truncate(string value)
        => value.Length <= MaxLabelLength ? value : value[..MaxLabelLength];
}
