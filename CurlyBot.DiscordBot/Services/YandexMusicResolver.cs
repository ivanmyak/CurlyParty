using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using CurlyBot.Contracts.Music;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Разбирает ссылки Яндекс.Музыки через публичный API и получает временные
///     ссылки на аудиопоток треков.
/// </summary>
public sealed class YandexMusicResolver
{
    private const string ApiBaseUrl = "https://api.music.yandex.net";
    private const string MusicBaseUrl = "https://music.yandex.ru";
    private const string SignSecret = "XGRlBW9FXlekgbPrRHuSiA";

    private readonly HttpClient _httpClient;
    private readonly string? _token;
    private readonly int _maxPlaylistItems;
    private readonly int _resolveTimeoutSeconds;
    private readonly ILogger<YandexMusicResolver> _logger;
    private int _previewWarningLogged;

    /// <summary>Конструктор сервиса разбора ссылок Яндекс.Музыки.</summary>
    /// <param name="configuration">Конфигурация приложения (секция <c>Music</c>).</param>
    /// <param name="logger">Журнал сервиса.</param>
    public YandexMusicResolver(
        IConfiguration configuration,
        ILogger<YandexMusicResolver> logger)
    {
        _logger = logger;
        var token = configuration["Music:YandexToken"]?.Trim();
        _token = string.IsNullOrWhiteSpace(token) ? null : token;
        _maxPlaylistItems = ReadPositiveInt(configuration, "Music:MaxPlaylistItems", 100);
        _resolveTimeoutSeconds = ReadPositiveInt(configuration, "Music:ResolveTimeoutSeconds", 60);
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(ApiBaseUrl),
            Timeout = TimeSpan.FromSeconds(_resolveTimeoutSeconds)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("CurlyParty/1.0");
        if (_token is not null)
        {
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("OAuth", _token);
        }
        else
        {
            _logger.LogInformation(
                "[MUSIC] Music:YandexToken не задан — Яндекс.Музыка будет отдавать только 30-секундные превью.");
        }
    }

    internal YandexMusicResolver(
        HttpClient httpClient,
        string? token,
        int maxPlaylistItems,
        int resolveTimeoutSeconds,
        ILogger<YandexMusicResolver> logger)
    {
        _httpClient = httpClient;
        _token = string.IsNullOrWhiteSpace(token) ? null : token;
        _maxPlaylistItems = maxPlaylistItems > 0 ? maxPlaylistItems : 100;
        _resolveTimeoutSeconds = resolveTimeoutSeconds > 0 ? resolveTimeoutSeconds : 60;
        _logger = logger;
        if (_httpClient.BaseAddress is null)
            _httpClient.BaseAddress = new Uri(ApiBaseUrl);
        if (_httpClient.Timeout == TimeSpan.FromMilliseconds(100000))
            _httpClient.Timeout = TimeSpan.FromSeconds(_resolveTimeoutSeconds);
        if (_token is not null && _httpClient.DefaultRequestHeaders.Authorization is null)
        {
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("OAuth", _token);
        }
    }

    /// <summary>
    ///     Разбирает ссылку Яндекс.Музыки и возвращает трек, альбом или плейлист.
    /// </summary>
    /// <param name="url">Нормализованная ссылка Яндекс.Музыки.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Разобранный список треков.</returns>
    /// <exception cref="InvalidOperationException">Ссылка не распознана или API вернул ошибку.</exception>
    /// <exception cref="TimeoutException">API Яндекс.Музыки не ответил вовремя.</exception>
    public async Task<MusicPlaylist> ResolveAsync(
        string url,
        CancellationToken cancellationToken = default)
    {
        var target = ParseTarget(url);
        return target.Kind switch
        {
            YandexTargetKind.Track => await ResolveTrackAsync(target.Id, target.AlbumId, cancellationToken),
            YandexTargetKind.Album => await ResolveAlbumAsync(target.Id, cancellationToken),
            YandexTargetKind.Playlist => await ResolvePlaylistAsync(target.Id, cancellationToken),
            YandexTargetKind.UserPlaylist => await ResolveUserPlaylistAsync(
                target.Owner!,
                target.Id,
                cancellationToken),
            _ => throw new InvalidOperationException("Не удалось распознать ссылку Яндекс.Музыки.")
        };
    }

    /// <summary>
    ///     Проверяет, является ли ссылка ссылкой на трек Яндекс.Музыки, и извлекает ID трека.
    /// </summary>
    /// <param name="url">Проверяемая ссылка.</param>
    /// <param name="trackId">ID трека при успехе.</param>
    /// <returns><c>true</c>, если ссылка ведёт на трек Яндекс.Музыки.</returns>
    public static bool TryGetTrackId(string? url, out string trackId)
    {
        trackId = string.Empty;
        if (!MusicLink.IsYandexMusicUrl(url))
            return false;

        var uri = new Uri(url!, UriKind.Absolute);
        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString)
            .ToArray();

        if (segments.Length >= 4 &&
            string.Equals(segments[0], "album", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(segments[2], "track", StringComparison.OrdinalIgnoreCase))
        {
            trackId = segments[3];
            return !string.IsNullOrWhiteSpace(trackId);
        }

        if (segments.Length >= 2 &&
            string.Equals(segments[0], "track", StringComparison.OrdinalIgnoreCase))
        {
            trackId = segments[1];
            return !string.IsNullOrWhiteSpace(trackId);
        }

        return false;
    }

    /// <summary>
    ///     Проверяет, является ли ссылка ссылкой на трек Яндекс.Музыки.
    /// </summary>
    /// <param name="url">Проверяемая ссылка.</param>
    /// <returns><c>true</c>, если ссылка ведёт на трек Яндекс.Музыки.</returns>
    public static bool IsYandexTrackUrl(string? url) => TryGetTrackId(url, out _);

    /// <summary>
    ///     Получает актуальную временную ссылку на аудиопоток трека Яндекс.Музыки.
    ///     Для полного трека нужен токен <c>Music:YandexToken</c>; без него API
    ///     отдаёт 30-секундное превью.
    /// </summary>
    /// <param name="trackUrl">Ссылка на трек Яндекс.Музыки.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Прямая ссылка на MP3-поток.</returns>
    /// <exception cref="InvalidOperationException">Не удалось получить поток трека.</exception>
    /// <exception cref="TimeoutException">API Яндекс.Музыки не ответил вовремя.</exception>
    public async Task<string> ResolveStreamUrlAsync(
        string trackUrl,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetTrackId(trackUrl, out var trackId))
            throw new InvalidOperationException("Ссылка не является ссылкой на трек Яндекс.Музыки.");

        using var document = await GetJsonAsync(
            $"/tracks/{Uri.EscapeDataString(trackId)}/download-info",
            "получении ссылки на трек",
            cancellationToken);

        var root = document.RootElement;
        if (!root.TryGetProperty("result", out var result) ||
            result.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Яндекс.Музыка не вернула информацию о загрузке трека.");
        }

        JsonElement? best = null;
        var bestPreview = true;
        var bestBitrate = -1;
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var downloadInfoUrl = TryGetString(item, "downloadInfoUrl");
            if (string.IsNullOrWhiteSpace(downloadInfoUrl))
                continue;

            var preview = item.TryGetProperty("preview", out var previewElement) &&
                          previewElement.ValueKind == JsonValueKind.True;
            var bitrate = TryGetInt(item, "bitrateInKbps") ?? 0;

            if (best is null ||
                (bestPreview && !preview) ||
                (bestPreview == preview && bitrate > bestBitrate))
            {
                best = item;
                bestPreview = preview;
                bestBitrate = bitrate;
            }
        }

        if (best is null)
            throw new InvalidOperationException("Для трека нет доступного аудиопотока.");

        if (bestPreview && Interlocked.Exchange(ref _previewWarningLogged, 1) == 0)
        {
            _logger.LogWarning(
                _token is null
                    ? "[MUSIC] Яндекс.Музыка отдаёт только 30-секундные превью: задайте Music:YandexToken."
                    : "[MUSIC] Яндекс.Музыка вернула превью: проверьте, что у аккаунта с Music:YandexToken активен Плюс.");
        }

        var downloadInfoUrlValue = TryGetString(best.Value, "downloadInfoUrl")!;
        var xml = await GetStringAsync(
            downloadInfoUrlValue,
            "получении параметров аудиопотока",
            cancellationToken);
        return BuildStreamUrlFromXml(xml, trackId);
    }

    /// <summary>
    ///     Разбирает JSON плейлиста Яндекс.Музыки (UUID-плейлист или плейлист пользователя).
    /// </summary>
    /// <param name="json">JSON-ответ API.</param>
    /// <param name="maxItems">Максимальное число треков.</param>
    /// <returns>Разобранный плейлист.</returns>
    public static MusicPlaylist ParsePlaylistJson(string json, int maxItems)
    {
        using var document = JsonDocument.Parse(json);
        return ParsePlaylistRoot(document.RootElement, maxItems);
    }

    /// <summary>
    ///     Разбирает JSON альбома Яндекс.Музыки.
    /// </summary>
    /// <param name="json">JSON-ответ API <c>/albums/{id}/with-tracks</c>.</param>
    /// <param name="maxItems">Максимальное число треков.</param>
    /// <param name="albumId">ID альбома на случай отсутствия его в JSON.</param>
    /// <returns>Разобранный альбом как плейлист.</returns>
    public static MusicPlaylist ParseAlbumJson(string json, int maxItems, string? albumId = null)
    {
        using var document = JsonDocument.Parse(json);
        return ParseAlbumRoot(document.RootElement, maxItems, albumId);
    }

    /// <summary>
    ///     Разбирает JSON ответа API с одним треком Яндекс.Музыки.
    /// </summary>
    /// <param name="json">JSON-ответ API <c>/tracks/{id}</c>.</param>
    /// <param name="fallbackAlbumId">ID альбома на случай отсутствия его в JSON.</param>
    /// <returns>Разобранный одиночный трек.</returns>
    public static MusicPlaylist ParseTrackJson(string json, string? fallbackAlbumId = null)
    {
        using var document = JsonDocument.Parse(json);
        return ParseTrackRoot(document.RootElement, fallbackAlbumId);
    }

    /// <summary>
    ///     Собирает прямую ссылку на MP3 по XML-ответу <c>downloadInfoUrl</c>.
    /// </summary>
    /// <param name="xml">XML с полями <c>host</c>, <c>path</c>, <c>ts</c>, <c>s</c>.</param>
    /// <param name="trackId">ID трека.</param>
    /// <returns>Прямая ссылка на аудиопоток.</returns>
    public static string BuildStreamUrlFromXml(string xml, string trackId)
    {
        XDocument document;
        try
        {
            document = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new InvalidOperationException("Яндекс.Музыка вернула некорректные параметры аудиопотока.", ex);
        }

        var root = document.Root;
        var host = root?.Element("host")?.Value;
        var path = root?.Element("path")?.Value;
        var ts = root?.Element("ts")?.Value;
        var s = root?.Element("s")?.Value;
        if (string.IsNullOrWhiteSpace(host) ||
            string.IsNullOrWhiteSpace(path) ||
            string.IsNullOrWhiteSpace(ts) ||
            string.IsNullOrWhiteSpace(s))
        {
            throw new InvalidOperationException("Яндекс.Музыка вернула неполные параметры аудиопотока.");
        }

        var pathPart = path.StartsWith('/') ? path[1..] : path;
        var signSource = SignSecret + pathPart + s;
        var hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(signSource)))
            .ToLowerInvariant();
        return $"https://{host}/get-mp3/{hash}/{ts}{path}?track-id={Uri.EscapeDataString(trackId)}";
    }

    private async Task<MusicPlaylist> ResolveTrackAsync(
        string trackId,
        string? albumId,
        CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync(
            $"/tracks/{Uri.EscapeDataString(trackId)}",
            "получении трека",
            cancellationToken);
        return ParseTrackRoot(document.RootElement, albumId);
    }

    private async Task<MusicPlaylist> ResolveAlbumAsync(
        string albumId,
        CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync(
            $"/albums/{Uri.EscapeDataString(albumId)}/with-tracks",
            "получении альбома",
            cancellationToken);
        return ParseAlbumRoot(document.RootElement, _maxPlaylistItems, albumId);
    }

    private async Task<MusicPlaylist> ResolvePlaylistAsync(
        string playlistId,
        CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync(
            $"/playlist/{Uri.EscapeDataString(playlistId)}",
            "получении плейлиста",
            cancellationToken);
        return ParsePlaylistRoot(document.RootElement, _maxPlaylistItems);
    }

    private async Task<MusicPlaylist> ResolveUserPlaylistAsync(
        string owner,
        string kind,
        CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync(
            $"/users/{Uri.EscapeDataString(owner)}/playlists/{Uri.EscapeDataString(kind)}",
            "получении плейлиста пользователя",
            cancellationToken);
        return ParsePlaylistRoot(document.RootElement, _maxPlaylistItems);
    }

    private async Task<JsonDocument> GetJsonAsync(
        string requestUrl,
        string context,
        CancellationToken cancellationToken)
    {
        var body = await GetStringAsync(requestUrl, context, cancellationToken);
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Яндекс.Музыка вернула некорректный ответ.", ex);
        }
    }

    private async Task<string> GetStringAsync(
        string requestUrl,
        string context,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.GetAsync(requestUrl, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                var snippet = body.Length > 300 ? body[..300] : body;
                _logger.LogWarning(
                    "[MUSIC] Яндекс.Музыка: ошибка {StatusCode} при {Context} ({Url}): {Body}",
                    (int)response.StatusCode,
                    context,
                    requestUrl,
                    snippet);
                throw new InvalidOperationException(
                    $"Яндекс.Музыка вернула ошибку {(int)response.StatusCode} при {context}.");
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Яндекс.Музыка не ответила за {_resolveTimeoutSeconds} сек.");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"Не удалось связаться с Яндекс.Музыкой: {ex.Message}",
                ex);
        }
    }

    private static MusicPlaylist ParsePlaylistRoot(JsonElement root, int maxItems)
    {
        var playlist = GetResultElement(root);
        if (playlist.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Яндекс.Музыка вернула некорректный плейлист.");

        var title = TryGetString(playlist, "title") ?? "Плейлист Яндекс.Музыки";
        var allTracks = new List<MusicTrack>();
        if (playlist.TryGetProperty("tracks", out var tracksElement) &&
            tracksElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in tracksElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                var trackElement = entry;
                if (entry.TryGetProperty("track", out var nested))
                {
                    if (nested.ValueKind != JsonValueKind.Object)
                        continue;
                    trackElement = nested;
                }

                var track = TryParseTrack(trackElement, null);
                if (track is not null)
                    allTracks.Add(track);
            }
        }

        if (allTracks.Count == 0)
            throw new InvalidOperationException($"В плейлисте «{title}» нет доступных треков.");

        var totalCount = Math.Max(TryGetInt(playlist, "trackCount") ?? 0, allTracks.Count);
        return new MusicPlaylist(
            title.Trim(),
            LimitTracks(allTracks, maxItems),
            IsPlaylist: true,
            TotalCount: totalCount);
    }

    private static MusicPlaylist ParseAlbumRoot(JsonElement root, int maxItems, string? albumId)
    {
        var album = GetResultElement(root);
        if (album.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Яндекс.Музыка вернула некорректный альбом.");

        var title = TryGetString(album, "title") ?? "Альбом Яндекс.Музыки";
        var artist = ExtractArtists(album, "artists");
        var displayTitle = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} - {title}";
        var resolvedAlbumId = TryGetId(album, "id") ?? albumId;
        var allTracks = new List<MusicTrack>();
        if (album.TryGetProperty("volumes", out var volumes) &&
            volumes.ValueKind == JsonValueKind.Array)
        {
            foreach (var volume in volumes.EnumerateArray())
            {
                if (volume.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var trackElement in volume.EnumerateArray())
                {
                    var track = TryParseTrack(trackElement, resolvedAlbumId);
                    if (track is not null)
                        allTracks.Add(track);
                }
            }
        }

        if (allTracks.Count == 0)
            throw new InvalidOperationException($"В альбоме «{title}» нет доступных треков.");

        return new MusicPlaylist(
            displayTitle.Trim(),
            LimitTracks(allTracks, maxItems),
            IsPlaylist: true,
            TotalCount: allTracks.Count);
    }

    private static MusicPlaylist ParseTrackRoot(JsonElement root, string? fallbackAlbumId)
    {
        var result = GetResultElement(root);
        JsonElement trackElement;
        if (result.ValueKind == JsonValueKind.Array)
        {
            if (result.GetArrayLength() == 0)
                throw new InvalidOperationException("Трек Яндекс.Музыки не найден.");
            trackElement = result[0];
        }
        else
        {
            trackElement = result;
        }

        var track = TryParseTrack(trackElement, fallbackAlbumId);
        if (track is null)
            throw new InvalidOperationException("Трек Яндекс.Музыки недоступен.");

        return new MusicPlaylist(track.Title, new[] { track }, IsPlaylist: false, TotalCount: 1);
    }

    private static MusicTrack? TryParseTrack(JsonElement track, string? fallbackAlbumId)
    {
        if (track.ValueKind != JsonValueKind.Object)
            return null;

        if (track.TryGetProperty("available", out var available) &&
            available.ValueKind == JsonValueKind.False)
        {
            return null;
        }

        var id = TryGetId(track, "id") ?? TryGetId(track, "realId");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var albumId = fallbackAlbumId;
        if (track.TryGetProperty("albums", out var albums) &&
            albums.ValueKind == JsonValueKind.Array)
        {
            foreach (var album in albums.EnumerateArray())
            {
                if (album.ValueKind != JsonValueKind.Object)
                    continue;
                var albumValue = TryGetId(album, "id");
                if (!string.IsNullOrWhiteSpace(albumValue))
                {
                    albumId = albumValue;
                    break;
                }
            }
        }

        var title = TryGetString(track, "title");
        if (string.IsNullOrWhiteSpace(title))
            title = $"Трек {id}";

        var author = ExtractArtists(track, "artists");
        var durationMs = TryGetDouble(track, "durationMs");
        var duration = durationMs is > 0
            ? TimeSpan.FromMilliseconds(durationMs.Value)
            : (TimeSpan?)null;
        var url = string.IsNullOrWhiteSpace(albumId)
            ? $"{MusicBaseUrl}/track/{Uri.EscapeDataString(id)}"
            : $"{MusicBaseUrl}/album/{Uri.EscapeDataString(albumId)}/track/{Uri.EscapeDataString(id)}";

        return new MusicTrack(title.Trim(), url, duration, author);
    }

    private static YandexTarget ParseTarget(string url)
    {
        if (!MusicLink.IsYandexMusicUrl(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("Ссылка не относится к Яндекс.Музыке.");
        }

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString)
            .ToArray();

        if (segments.Length >= 4 &&
            string.Equals(segments[0], "album", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(segments[2], "track", StringComparison.OrdinalIgnoreCase))
        {
            return new YandexTarget(YandexTargetKind.Track, segments[3], segments[1]);
        }

        if (segments.Length >= 2 &&
            string.Equals(segments[0], "album", StringComparison.OrdinalIgnoreCase))
        {
            return new YandexTarget(YandexTargetKind.Album, segments[1]);
        }

        if (segments.Length >= 2 &&
            string.Equals(segments[0], "track", StringComparison.OrdinalIgnoreCase))
        {
            return new YandexTarget(YandexTargetKind.Track, segments[1]);
        }

        if (segments.Length >= 2 &&
            (string.Equals(segments[0], "playlists", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(segments[0], "playlist", StringComparison.OrdinalIgnoreCase)))
        {
            return new YandexTarget(YandexTargetKind.Playlist, segments[1]);
        }

        if (segments.Length >= 4 &&
            string.Equals(segments[0], "users", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(segments[2], "playlists", StringComparison.OrdinalIgnoreCase))
        {
            return new YandexTarget(YandexTargetKind.UserPlaylist, segments[3], Owner: segments[1]);
        }

        throw new InvalidOperationException(
            "Не удалось распознать ссылку Яндекс.Музыки. Поддерживаются ссылки на трек, альбом и плейлист.");
    }

    private static JsonElement GetResultElement(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("result", out var result))
        {
            if (result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("playlist", out var playlist) &&
                playlist.ValueKind == JsonValueKind.Object)
            {
                return playlist;
            }

            return result;
        }

        return root;
    }

    private static string? ExtractArtists(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var artists) ||
            artists.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var names = new List<string>();
        foreach (var artist in artists.EnumerateArray())
        {
            if (artist.ValueKind != JsonValueKind.Object)
                continue;
            var name = TryGetString(artist, "name");
            if (!string.IsNullOrWhiteSpace(name))
                names.Add(name.Trim());
        }

        return names.Count == 0 ? null : string.Join(", ", names);
    }

    private static IReadOnlyList<MusicTrack> LimitTracks(List<MusicTrack> tracks, int maxItems)
    {
        if (maxItems <= 0 || tracks.Count <= maxItems)
            return tracks;
        return tracks.GetRange(0, maxItems);
    }

    private static string? TryGetId(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;

        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static string? TryGetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int? TryGetInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static double? TryGetDouble(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(
                value.GetString(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static int ReadPositiveInt(IConfiguration configuration, string key, int defaultValue)
    {
        var value = configuration.GetValue<int?>(key) ?? defaultValue;
        return value > 0 ? value : defaultValue;
    }

    private enum YandexTargetKind
    {
        Track,
        Album,
        Playlist,
        UserPlaylist
    }

    private sealed record YandexTarget(
        YandexTargetKind Kind,
        string Id,
        string? AlbumId = null,
        string? Owner = null);
}
