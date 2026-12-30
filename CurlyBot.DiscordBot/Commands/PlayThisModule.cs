using System.Text;
using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using CurlyBot.Contracts.Music;
using CurlyBot.DiscordBot.Services;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Commands;

/// <summary>
///     Команда <c>/play_this</c>: воспроизводит аудио из ссылки YouTube или Яндекс.Музыки
///     (ролик/трек, альбом или плейлист) в голосовом канале отправителя или указанного пользователя.
/// </summary>
public class PlayThisModule : InteractionModuleBase<SocketInteractionContext>
{
    private const string DefaultMusicChannelName = "Житьё-Бытьё";

    private readonly MusicPlayerService _music;
    private readonly IdentityServiceClient _identity;
    private readonly IdentityUserResolver _userResolver;
    private readonly YouTubeMusicResolver _musicResolver;
    private readonly YandexMusicResolver _yandexMusicResolver;
    private readonly ILogger<PlayThisModule> _logger;

    /// <summary>Создаёт модуль команды воспроизведения музыки.</summary>
    /// <param name="music">Сервис музыкального воспроизведения.</param>
    /// <param name="identity">Клиент IdentityService для поиска пользователей.</param>
    /// <param name="userResolver">Общий поиск пользователя по запросу (как в /talk).</param>
    /// <param name="musicResolver">Сервис разбора ссылок YouTube через yt-dlp.</param>
    /// <param name="yandexMusicResolver">Сервис разбора ссылок Яндекс.Музыки через API.</param>
    /// <param name="logger">Журнал бота.</param>
    public PlayThisModule(
        MusicPlayerService music,
        IdentityServiceClient identity,
        IdentityUserResolver userResolver,
        YouTubeMusicResolver musicResolver,
        YandexMusicResolver yandexMusicResolver,
        ILogger<PlayThisModule> logger)
    {
        _music = music;
        _identity = identity;
        _userResolver = userResolver;
        _musicResolver = musicResolver;
        _yandexMusicResolver = yandexMusicResolver;
        _logger = logger;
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

        if (!MusicLink.TryNormalize(audiolink, out var normalizedLink))
        {
            await FollowupAsync(
                "Поддерживаются ссылки YouTube (youtube.com, youtu.be, music.youtube.com) и Яндекс.Музыки (music.yandex.ru).",
                ephemeral: true);
            return;
        }

        SocketGuildUser? targetMember = null;
        string? targetDisplayName = null;

        if (!string.IsNullOrWhiteSpace(mainUser))
        {
            AccountDto callerAccount;
            try
            {
                callerAccount = await _identity.UpsertAccountAsync(
                    Platforms.Discord,
                    caller.Id.ToString(),
                    caller.Username,
                    caller.DisplayName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[PLAYTHIS] IdentityService недоступен для пользователя {User}", caller.Id);
                await FollowupAsync("Сервис пользователей временно недоступен. Попробуйте позже.", ephemeral: true);
                return;
            }

            var (target, profile, resolveError) = await _userResolver.ResolveAsync(
                mainUser,
                Context.Guild,
                Context.Client,
                caller,
                callerAccount);

            if (target is null || profile is null)
            {
                await FollowupAsync(resolveError ?? "Не удалось определить пользователя.", ephemeral: true);
                return;
            }

            targetDisplayName = target.DisplayName;

            var discordId = target.Platform == Platforms.Discord
                ? target.ExternalId
                : profile.LinkedAccounts
                    .FirstOrDefault(a => string.Equals(a.Platform, Platforms.Discord, StringComparison.OrdinalIgnoreCase))
                    ?.ExternalId;

            if (ulong.TryParse(discordId, out var id))
            {
                targetMember = Context.Guild.GetUser(id)
                               ?? await Context.Client.GetUserAsync(
                                   id,
                                   new RequestOptions { RetryMode = RetryMode.AlwaysRetry }) as SocketGuildUser;
            }
        }

        // Приоритет — голосовой канал указанного пользователя, затем канал отправителя.
        // Если никого из них нет в голосе, используется канал по умолчанию «Житьё-Бытьё».
        var channel = targetMember?.VoiceChannel ?? caller.VoiceChannel;
        var targetInVoice = targetMember?.VoiceChannel is not null;
        var fallbackChannelUsed = false;

        if (channel is null)
        {
            channel = Context.Guild.VoiceChannels.FirstOrDefault(
                c => c.Name.Equals(DefaultMusicChannelName, StringComparison.OrdinalIgnoreCase));

            if (channel is null)
            {
                var message = !string.IsNullOrWhiteSpace(mainUser)
                    ? $"Ни вы (**{caller.DisplayName}**), ни **{targetDisplayName ?? mainUser}** не находитесь в голосовом канале, а резервный канал «{DefaultMusicChannelName}» не найден. Подключитесь к голосовому каналу и повторите команду."
                    : $"Вы не находитесь в голосовом канале, а резервный канал «{DefaultMusicChannelName}» не найден. Подключитесь к голосовому каналу и повторите команду.";
                await FollowupAsync(message, ephemeral: true);
                return;
            }

            fallbackChannelUsed = true;
        }

        MusicPlaylist playlist;
        try
        {
            playlist = MusicLink.IsYandexMusicUrl(normalizedLink)
                ? await _yandexMusicResolver.ResolveAsync(normalizedLink)
                : await _musicResolver.ResolveAsync(normalizedLink);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[PLAYTHIS] Не удалось разобрать ссылку {Link}", normalizedLink);
            await FollowupAsync($"Не удалось получить информацию по ссылке: {ex.Message}", ephemeral: true);
            return;
        }

        if (playlist.Tracks.Count == 0)
        {
            await FollowupAsync("По ссылке не найдено ни одного трека.", ephemeral: true);
            return;
        }

        var tracks = playlist.IsPlaylist && randomPlay
            ? MusicPlaylistOrder.Shuffle(playlist.Tracks)
            : playlist.Tracks;

        var mode = playNow
            ? MusicEnqueueMode.PlayNow
            : playNext
                ? MusicEnqueueMode.PlayNext
                : MusicEnqueueMode.Append;

        var result = await _music.EnqueueAsync(
            channel,
            tracks,
            Context.Channel,
            caller.DisplayName,
            playlist.Title,
            mode);

        if (!result.Ok)
        {
            await FollowupAsync(result.Message, ephemeral: true);
            return;
        }

        _logger.LogInformation(
            "[PLAYTHIS] Caller={Caller}({CallerId}), Target={Target}, Channel={Channel}, Link={Link}, Playlist={IsPlaylist}, Tracks={Count}, Random={Random}, Mode={Mode}, FallbackChannel={Fallback}",
            caller.DisplayName,
            caller.Id,
            targetDisplayName ?? caller.DisplayName,
            channel.Name,
            normalizedLink,
            playlist.IsPlaylist,
            tracks.Count,
            randomPlay,
            mode,
            fallbackChannelUsed);

        var response = new StringBuilder();
        response.Append(playlist.IsPlaylist ? "▶ Плейлист " : "▶ Трек ");
        response.Append("**").Append(EscapeMarkdown(playlist.Title)).Append("** ");
        response.Append(mode switch
        {
            MusicEnqueueMode.PlayNow => "запускается сейчас (плавное затухание текущего звука)",
            MusicEnqueueMode.PlayNext => "поставлен следом за текущим треком",
            _ => "поставлен в очередь"
        });
        response.Append(" в канал **").Append(channel.Name).Append("**");

        if (fallbackChannelUsed)
            response.Append(" (канал по умолчанию: вы и указанный пользователь не в голосовом канале)");

        response.Append('.');

        if (playlist.IsPlaylist)
        {
            response.Append($" Треков: {tracks.Count}");
            if (playlist.TotalCount > tracks.Count)
                response.Append($" из {playlist.TotalCount} (сработал лимит)");
            response.Append($", порядок: {(randomPlay ? "случайный" : "как в плейлисте")}.");
        }

        if (!string.IsNullOrWhiteSpace(mainUser) && targetInVoice)
            response.Append($" Канал выбран по пользователю **{EscapeMarkdown(targetDisplayName ?? mainUser)}**.");

        response.Append(" Воспроизводится только аудио.");
        await FollowupAsync(response.ToString(), ephemeral: true);
    }

    private static string EscapeMarkdown(string? value)
    {
        var text = string.IsNullOrWhiteSpace(value) ? "Без названия" : value;
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '*' or '_' or '~' or '`' or '|' or '>' or '#' or '[' or ']' or '(' or ')' or '\\')
                builder.Append('\\');
            builder.Append(ch);
        }

        return builder.ToString();
    }
}
