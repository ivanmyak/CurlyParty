using System.Text;
using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using CurlyBot.Contracts.Music;
using CurlyBot.DiscordBot.Interfaces;
using CurlyBot.DiscordBot.Services;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Commands;

/// <summary>
///     Команда <c>/play_this</c>: воспроизводит аудио из ссылки YouTube (ролик или плейлист)
///     в голосовом канале отправителя или указанного пользователя.
/// </summary>
public class PlayThisModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly IVoiceQueue _voiceQueue;
    private readonly IdentityServiceClient _identity;
    private readonly IdentityUserResolver _userResolver;
    private readonly YouTubeMusicResolver _musicResolver;
    private readonly ILogger<PlayThisModule> _logger;

    /// <summary>Создаёт модуль команды воспроизведения музыки.</summary>
    /// <param name="voiceQueue">Очередь голосовых задач и музыкального воспроизведения.</param>
    /// <param name="identity">Клиент IdentityService для поиска пользователей.</param>
    /// <param name="userResolver">Общий поиск пользователя по запросу (как в /talk).</param>
    /// <param name="musicResolver">Сервис разбора ссылок YouTube через yt-dlp.</param>
    /// <param name="logger">Журнал бота.</param>
    public PlayThisModule(
        IVoiceQueue voiceQueue,
        IdentityServiceClient identity,
        IdentityUserResolver userResolver,
        YouTubeMusicResolver musicResolver,
        ILogger<PlayThisModule> logger)
    {
        _voiceQueue = voiceQueue;
        _identity = identity;
        _userResolver = userResolver;
        _musicResolver = musicResolver;
        _logger = logger;
    }

    /// <summary>Запускает воспроизведение ссылки YouTube в голосовом канале.</summary>
    /// <param name="audiolink">Ссылка YouTube на видео, аудио или плейлист.</param>
    /// <param name="randomPlay">
    ///     Перемешивать ли треки плейлиста; по умолчанию <c>true</c>.
    /// </param>
    /// <param name="mainUser">
    ///     Пользователь, в чьём голосовом канале играть (как параметр <c>user</c> в <c>/talk</c>);
    ///     если не указан — канал отправителя команды.
    /// </param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("play_this", "Воспроизвести аудио из ссылки YouTube (видео или плейлист) в голосовом канале")]
    public async Task PlayThisAsync(
        [Summary("audiolink", "Ссылка YouTube на видео, аудио или плейлист")]
        string audiolink,
        [Summary("random_play", "Перемешивать треки плейлиста (по умолчанию true)")]
        bool randomPlay = true,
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
                "Поддерживаются только ссылки YouTube (youtube.com, youtu.be, music.youtube.com).",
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
        var channel = targetMember?.VoiceChannel ?? caller.VoiceChannel;
        var targetInVoice = targetMember?.VoiceChannel is not null;

        if (channel is null)
        {
            var message = !string.IsNullOrWhiteSpace(mainUser)
                ? $"Ни вы (**{caller.DisplayName}**), ни **{targetDisplayName ?? mainUser}** не находитесь в голосовом канале. Подключитесь к голосовому каналу и повторите команду."
                : "Вы не находитесь в голосовом канале. Подключитесь к голосовому каналу и повторите команду.";
            await FollowupAsync(message, ephemeral: true);
            return;
        }

        MusicPlaylist playlist;
        try
        {
            playlist = await _musicResolver.ResolveAsync(normalizedLink);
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

        await _voiceQueue.EnqueueMusicAsync(
            channel,
            tracks,
            Context.Channel,
            caller.DisplayName,
            playlist.Title);

        _logger.LogInformation(
            "[PLAYTHIS] Caller={Caller}({CallerId}), Target={Target}, Channel={Channel}, Link={Link}, Playlist={IsPlaylist}, Tracks={Count}, Random={Random}",
            caller.DisplayName,
            caller.Id,
            targetDisplayName ?? caller.DisplayName,
            channel.Name,
            normalizedLink,
            playlist.IsPlaylist,
            tracks.Count,
            randomPlay);

        var response = new StringBuilder();
        response.Append(playlist.IsPlaylist ? "▶ Плейлист " : "▶ Трек ");
        response.Append("**").Append(EscapeMarkdown(playlist.Title)).Append("** поставлен в очередь в канал ");
        response.Append("**").Append(channel.Name).Append("**.");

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
