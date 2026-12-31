using System.Text;
using CurlyBot.Clients;
using CurlyBot.Clients.Media;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using CurlyBot.Contracts.Music;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Параметры запроса воспроизведения музыки из ссылки.
/// </summary>
/// <param name="RandomPlay">Перемешивать ли треки плейлиста.</param>
/// <param name="PlayNow">Воспроизвести сейчас с плавным затуханием текущего звука.</param>
/// <param name="PlayNext">Поставить треки следом за играющим.</param>
/// <param name="MainUser">
///     Пользователь, в чьём голосовом канале играть (как параметр <c>main_user</c> команды <c>/play_this</c>).
/// </param>
public sealed record PlayThisRequestOptions(
    bool RandomPlay = true,
    bool PlayNow = false,
    bool PlayNext = false,
    string? MainUser = null);

/// <summary>
///     Результат обработки запроса воспроизведения музыки из ссылки.
/// </summary>
/// <param name="Ok">Успешно ли поставлены треки в очередь.</param>
/// <param name="Message">Текст ответа пользователю.</param>
public sealed record PlayThisRequestResult(bool Ok, string Message);

/// <summary>
///     Результат попытки обработать ссылку из личного сообщения.
/// </summary>
/// <param name="Handled">
///     <c>true</c>, если сообщение распознано как запрос воспроизведения (в том числе с ошибкой),
///     и его не нужно озвучивать как обычный текст.
/// </param>
/// <param name="Message">Текст ответа пользователю.</param>
public sealed record DirectMessageLinkResult(bool Handled, string Message);

/// <summary>
///     Общая логика воспроизведения ссылки YouTube или Яндекс.Музыки для команды <c>/play_this</c>
///     и ссылок, присланных боту в личные сообщения.
/// </summary>
public sealed class PlayThisRequestService
{
    private const string DefaultMusicChannelName = "Житьё-Бытьё";
    private const string MusicTextChannelName = "Музыка";

    private readonly DiscordSocketClient _client;
    private readonly MusicPlayerService _music;
    private readonly IdentityServiceClient _identity;
    private readonly IdentityUserResolver _userResolver;
    private readonly YouTubeMusicResolver _musicResolver;
    private readonly YandexMusicResolver _yandexMusicResolver;
    private readonly ILogger<PlayThisRequestService> _logger;

    /// <summary>Создаёт сервис обработки запросов воспроизведения по ссылке.</summary>
    /// <param name="client">Клиент Discord для разрешения пользователей и каналов.</param>
    /// <param name="music">Сервис музыкального воспроизведения.</param>
    /// <param name="identity">Клиент IdentityService для поиска пользователей.</param>
    /// <param name="userResolver">Общий поиск пользователя по запросу (как в /talk).</param>
    /// <param name="musicResolver">Сервис разбора ссылок YouTube через yt-dlp.</param>
    /// <param name="yandexMusicResolver">Сервис разбора ссылок Яндекс.Музыки через API.</param>
    /// <param name="logger">Журнал бота.</param>
    public PlayThisRequestService(
        DiscordSocketClient client,
        MusicPlayerService music,
        IdentityServiceClient identity,
        IdentityUserResolver userResolver,
        YouTubeMusicResolver musicResolver,
        YandexMusicResolver yandexMusicResolver,
        ILogger<PlayThisRequestService> logger)
    {
        _client = client;
        _music = music;
        _identity = identity;
        _userResolver = userResolver;
        _musicResolver = musicResolver;
        _yandexMusicResolver = yandexMusicResolver;
        _logger = logger;
    }

    /// <summary>
    ///     Ставит треки из ссылки в музыкальную очередь сервера.
    /// </summary>
    /// <param name="guild">Сервер, на котором выбирается голосовой канал.</param>
    /// <param name="caller">Пользователь, отправивший запрос.</param>
    /// <param name="announceChannel">Текстовый канал для уведомлений о воспроизведении.</param>
    /// <param name="audiolink">Ссылка YouTube или Яндекс.Музыки.</param>
    /// <param name="options">Параметры воспроизведения.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Результат постановки треков в очередь и текст ответа пользователю.</returns>
    public async Task<PlayThisRequestResult> ExecuteAsync(
        SocketGuild guild,
        SocketGuildUser caller,
        IMessageChannel? announceChannel,
        string audiolink,
        PlayThisRequestOptions options,
        CancellationToken cancellationToken = default)
    {
        if (!MusicLink.TryNormalize(audiolink, out var normalizedLink))
        {
            return new PlayThisRequestResult(
                false,
                "Поддерживаются ссылки YouTube (youtube.com, youtu.be, music.youtube.com) и Яндекс.Музыки (music.yandex.ru).");
        }

        SocketGuildUser? targetMember = null;
        string? targetDisplayName = null;

        if (!string.IsNullOrWhiteSpace(options.MainUser))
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
                return new PlayThisRequestResult(
                    false,
                    "Сервис пользователей временно недоступен. Попробуйте позже.");
            }

            var (target, profile, resolveError) = await _userResolver.ResolveAsync(
                options.MainUser,
                guild,
                _client,
                caller,
                callerAccount);

            if (target is null || profile is null)
            {
                return new PlayThisRequestResult(
                    false,
                    resolveError ?? "Не удалось определить пользователя.");
            }

            targetDisplayName = target.DisplayName;

            var discordId = target.Platform == Platforms.Discord
                ? target.ExternalId
                : profile.LinkedAccounts
                    .FirstOrDefault(a => string.Equals(a.Platform, Platforms.Discord, StringComparison.OrdinalIgnoreCase))
                    ?.ExternalId;

            if (ulong.TryParse(discordId, out var id))
            {
                targetMember = guild.GetUser(id)
                               ?? await _client.GetUserAsync(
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
            channel = guild.VoiceChannels.FirstOrDefault(
                c => c.Name.Equals(DefaultMusicChannelName, StringComparison.OrdinalIgnoreCase));

            if (channel is null)
            {
                var message = !string.IsNullOrWhiteSpace(options.MainUser)
                    ? $"Ни вы (**{caller.DisplayName}**), ни **{targetDisplayName ?? options.MainUser}** не находитесь в голосовом канале, а резервный канал «{DefaultMusicChannelName}» не найден. Подключитесь к голосовому каналу и повторите команду."
                    : $"Вы не находитесь в голосовом канале, а резервный канал «{DefaultMusicChannelName}» не найден. Подключитесь к голосовому каналу и повторите команду.";
                return new PlayThisRequestResult(false, message);
            }

            fallbackChannelUsed = true;
        }

        MusicPlaylist playlist;
        try
        {
            playlist = MusicLink.IsYandexMusicUrl(normalizedLink)
                ? await _yandexMusicResolver.ResolveAsync(normalizedLink, cancellationToken)
                : await _musicResolver.ResolveAsync(normalizedLink, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[PLAYTHIS] Не удалось разобрать ссылку {Link}", normalizedLink);
            return new PlayThisRequestResult(
                false,
                $"Не удалось получить информацию по ссылке: {ex.Message}");
        }

        if (playlist.Tracks.Count == 0)
            return new PlayThisRequestResult(false, "По ссылке не найдено ни одного трека.");

        var tracks = playlist.IsPlaylist && options.RandomPlay
            ? MusicPlaylistOrder.Shuffle(playlist.Tracks)
            : playlist.Tracks;

        var mode = options.PlayNow
            ? MusicEnqueueMode.PlayNow
            : options.PlayNext
                ? MusicEnqueueMode.PlayNext
                : MusicEnqueueMode.Append;

        var result = await _music.EnqueueAsync(
            channel,
            tracks,
            ResolveAnnounceChannel(guild, announceChannel),
            caller.DisplayName,
            playlist.Title,
            mode);

        if (!result.Ok)
            return new PlayThisRequestResult(false, result.Message);

        _logger.LogInformation(
            "[PLAYTHIS] Caller={Caller}({CallerId}), Target={Target}, Channel={Channel}, Link={Link}, Playlist={IsPlaylist}, Tracks={Count}, Random={Random}, Mode={Mode}, FallbackChannel={Fallback}",
            caller.DisplayName,
            caller.Id,
            targetDisplayName ?? caller.DisplayName,
            channel.Name,
            normalizedLink,
            playlist.IsPlaylist,
            tracks.Count,
            options.RandomPlay,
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
            response.Append($", порядок: {(options.RandomPlay ? "случайный" : "как в плейлисте")}.");
        }

        if (!string.IsNullOrWhiteSpace(options.MainUser) && targetInVoice)
            response.Append($" Канал выбран по пользователю **{EscapeMarkdown(targetDisplayName ?? options.MainUser)}**.");

        response.Append(" Воспроизводится только аудио.");
        return new PlayThisRequestResult(true, response.ToString());
    }

    /// <summary>
    ///     Пытается обработать ссылку из личного сообщения как запрос воспроизведения музыки.
    ///     Сервер выбирается по голосовому каналу пользователя, а при его отсутствии — по серверу
    ///     с резервным каналом «Житьё-Бытьё».
    /// </summary>
    /// <param name="author">Пользователь, отправивший личное сообщение.</param>
    /// <param name="replyChannel">Личный канал для ответа и уведомлений о воспроизведении.</param>
    /// <param name="content">Текст личного сообщения.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Результат обработки; <c>Handled = false</c> означает обычный текст для озвучки.</returns>
    public async Task<DirectMessageLinkResult> TryHandleDirectMessageLinkAsync(
        SocketUser author,
        IMessageChannel replyChannel,
        string? content,
        CancellationToken cancellationToken = default)
    {
        if (!MusicLink.TryExtractSupportedLink(content, out var link))
        {
            if (MusicLink.IsSingleLinkMessage(content))
            {
                return new DirectMessageLinkResult(
                    true,
                    "Не удалось распознать ссылку. Поддерживаются ссылки YouTube (youtube.com, youtu.be, music.youtube.com) и Яндекс.Музыки (music.yandex.ru).");
            }

            return new DirectMessageLinkResult(false, string.Empty);
        }

        var context = FindGuildContext(author.Id);
        if (context is null)
        {
            return new DirectMessageLinkResult(
                true,
                $"Не удалось найти сервер, где вы находитесь в голосовом канале или есть резервный канал «{DefaultMusicChannelName}». Зайдите в голосовой канал на сервере с ботом и повторите.");
        }

        _logger.LogInformation(
            "[PLAYTHIS] Ссылка из личных сообщений от {Author}({AuthorId}): {Link}",
            author.Username,
            author.Id,
            link);

        var result = await ExecuteAsync(
            context.Value.Guild,
            context.Value.Caller,
            replyChannel,
            link,
            new PlayThisRequestOptions(),
            cancellationToken);
        return new DirectMessageLinkResult(true, result.Message);
    }

    private static IMessageChannel? ResolveAnnounceChannel(SocketGuild guild, IMessageChannel? fallback)
    {
        var musicChannel = guild.TextChannels.FirstOrDefault(
            c => c.Name.Equals(MusicTextChannelName, StringComparison.OrdinalIgnoreCase));
        return musicChannel ?? fallback;
    }

    private (SocketGuild Guild, SocketGuildUser Caller)? FindGuildContext(ulong userId)
    {
        foreach (var guild in _client.Guilds)
        {
            var member = guild.GetUser(userId);
            if (member?.VoiceChannel is not null)
                return (guild, member);
        }

        foreach (var guild in _client.Guilds)
        {
            var member = guild.GetUser(userId);
            if (member is null)
                continue;

            if (guild.VoiceChannels.Any(c =>
                    c.Name.Equals(DefaultMusicChannelName, StringComparison.OrdinalIgnoreCase)))
            {
                return (guild, member);
            }
        }

        return null;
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
