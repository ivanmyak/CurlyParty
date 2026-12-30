using CurlyBot.DiscordBot.Services;
using Discord.Interactions;
using Discord.WebSocket;

namespace CurlyBot.DiscordBot.Commands;

/// <summary>
///     Команда <c>/play_this</c>: воспроизводит аудио из ссылки YouTube или Яндекс.Музыки
///     (ролик/трек, альбом или плейлист) в голосовом канале отправителя или указанного пользователя.
/// </summary>
public class PlayThisModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly PlayThisRequestService _requests;

    /// <summary>Создаёт модуль команды воспроизведения музыки.</summary>
    /// <param name="requests">Сервис обработки запросов воспроизведения по ссылке.</param>
    public PlayThisModule(PlayThisRequestService requests)
    {
        _requests = requests;
    }

    /// <summary>Запускает воспроизведение ссылки YouTube или Яндекс.Музыки в голосовом канале.</summary>
    /// <param name="audiolink">Ссылка YouTube или Яндекс.Музыки на трек, альбом или плейлист.</param>
    /// <param name="randomPlay">
    ///     Перемешивать ли треки плейлиста; по умолчанию <c>true</c>.
    /// </param>
    /// <param name="playNow">
    ///     Воспроизвести сейчас: плавно свести текущий звук в ноль и сразу запустить новый трек.
    /// </param>
    /// <param name="playNext">
    ///     Воспроизвести следом за играющей: поставить трек следующим после текущего.
    /// </param>
    /// <param name="mainUser">
    ///     Пользователь, в чьём голосовом канале играть (как параметр <c>user</c> в <c>/talk</c>);
    ///     если не указан — канал отправителя команды.
    /// </param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_this", "Воспроизвести аудио из ссылки YouTube или Яндекс.Музыки (трек, альбом или плейлист) в голосовом канале")]
    public async Task PlayThisAsync(
        [Summary("audiolink", "Ссылка YouTube или Яндекс.Музыки на трек, альбом или плейлист")]
        string audiolink,
        [Summary("random_play", "Перемешивать треки плейлиста (по умолчанию true)")]
        bool randomPlay = true,
        [Summary("play_now", "Воспроизвести сейчас: плавно свести текущий звук в ноль и запустить новый трек")]
        bool playNow = false,
        [Summary("play_next", "Воспроизвести следом за играющей: поставить трек следующими в очереди")]
        bool playNext = false,
        [Summary("main_user", "Пользователь, в чьём голосовом канале играть (по умолчанию вы)")]
        [Autocomplete(typeof(TalkAutocompleteHandler))]
        string? mainUser = null)
    {
        if (Context.User is not SocketGuildUser caller)
        {
            await RespondAsync("Команда доступна только на сервере.", ephemeral: true);
            return;
        }

        await DeferAsync(ephemeral: true);

        var result = await _requests.ExecuteAsync(
            caller.Guild,
            caller,
            Context.Channel,
            audiolink,
            new PlayThisRequestOptions(randomPlay, playNow, playNext, mainUser));

        await FollowupAsync(result.Message, ephemeral: true);
    }
}
