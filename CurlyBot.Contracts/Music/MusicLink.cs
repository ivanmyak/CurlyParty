using System.Text.RegularExpressions;

namespace CurlyBot.Contracts.Music;

/// <summary>
///     Проверка и нормализация ссылок YouTube и Яндекс.Музыки для команды <c>/play_this</c>.
/// </summary>
public static class MusicLink
{
    private static readonly Regex HttpUrlRegex = new(
        @"https?://[^\s<>""']+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly char[] LinkEdgeChars =
    {
        ' ', '\t', '\r', '\n', '"', '\'', '<', '>', '(', ')', '[', ']', '{', '}',
        ',', '.', ';', ':', '!', '?', '«', '»'
    };

    private static readonly HashSet<string> YouTubeHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "youtube.com",
        "www.youtube.com",
        "m.youtube.com",
        "music.youtube.com",
        "youtube-nocookie.com",
        "www.youtube-nocookie.com",
        "youtu.be"
    };

    private static readonly HashSet<string> YandexMusicHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "music.yandex.ru",
        "music.yandex.com",
        "music.yandex.kz",
        "music.yandex.ua",
        "music.yandex.by"
    };

    /// <summary>
    ///     Проверяет, что ссылка ведёт на поддерживаемый музыкальный сервис, и приводит её к абсолютному URL.
    ///     Ссылку без схемы (<c>youtu.be/...</c>) дополняет <c>https://</c>.
    /// </summary>
    /// <param name="raw">Введённая пользователем ссылка.</param>
    /// <param name="normalized">Нормализованный абсолютный URL при успехе.</param>
    /// <returns><c>true</c>, если ссылка поддерживается.</returns>
    public static bool TryNormalize(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var value = raw.Trim();
        if (!value.Contains("://", StringComparison.Ordinal))
            value = "https://" + value;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (YandexMusicHosts.Contains(uri.Host))
        {
            if (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/")
                return false;

            normalized = uri.AbsoluteUri;
            return true;
        }

        if (!YouTubeHosts.Contains(uri.Host))
            return false;

        if (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/")
        {
            // Корень youtube.com без параметров не является ни видео, ни плейлистом.
            if (string.IsNullOrEmpty(uri.Query))
                return false;
        }

        normalized = uri.AbsoluteUri;
        return true;
    }

    /// <summary>
    ///     Проверяет, относится ли абсолютная ссылка к Яндекс.Музыке.
    /// </summary>
    /// <param name="url">Ссылка для проверки.</param>
    /// <returns><c>true</c>, если ссылка ведёт на Яндекс.Музыку.</returns>
    public static bool IsYandexMusicUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        return YandexMusicHosts.Contains(uri.Host);
    }

    /// <summary>
    ///     Проверяет, относится ли ссылка к музыкальному разделу YouTube (<c>music.youtube.com</c>),
    ///     который считается чисто аудиоматериалом.
    /// </summary>
    /// <param name="url">Ссылка для проверки.</param>
    /// <returns><c>true</c>, если ссылка ведёт на YouTube Music.</returns>
    public static bool IsYouTubeMusicUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        return string.Equals(uri.Host, "music.youtube.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Ищет в тексте первую ссылку поддерживаемого музыкального сервиса.
    /// </summary>
    /// <param name="text">Текст сообщения или строка со ссылкой.</param>
    /// <param name="link">Нормализованная ссылка при успехе.</param>
    /// <returns><c>true</c>, если найдена поддерживаемая ссылка.</returns>
    public static bool TryExtractSupportedLink(string? text, out string link)
    {
        link = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        foreach (Match match in HttpUrlRegex.Matches(text))
        {
            var candidate = TrimLinkEdges(match.Value);
            if (TryNormalize(candidate, out var normalized))
            {
                link = normalized;
                return true;
            }
        }

        foreach (var token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Contains("://", StringComparison.Ordinal))
                continue;

            var candidate = TrimLinkEdges(token);
            if (!LooksLikeWebLink(candidate))
                continue;

            if (TryNormalize(candidate, out var normalized))
            {
                link = normalized;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Проверяет, что всё сообщение целиком является одной веб-ссылкой.
    /// </summary>
    /// <param name="text">Текст сообщения.</param>
    /// <returns><c>true</c>, если сообщение состоит только из одной ссылки.</returns>
    public static bool IsSingleLinkMessage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        if (trimmed.Any(char.IsWhiteSpace))
            return false;

        var candidate = TrimLinkEdges(trimmed);
        if (!LooksLikeWebLink(candidate))
            return false;

        var value = candidate.Contains("://", StringComparison.Ordinal)
            ? candidate
            : "https://" + candidate;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;

        return (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
               !string.IsNullOrEmpty(uri.Host);
    }

    private static string TrimLinkEdges(string value)
        => value.Trim(LinkEdgeChars);

    private static bool LooksLikeWebLink(string token)
    {
        if (string.IsNullOrEmpty(token))
            return false;

        if (token.Contains("://", StringComparison.Ordinal))
            return true;

        var slash = token.IndexOf('/');
        var host = slash >= 0 ? token[..slash] : token;
        if (host.Length < 3 || host.Contains('@'))
            return false;

        return host.Contains('.') && !host.StartsWith('.') && !host.EndsWith('.');
    }
}

/// <summary>
///     Перемешивание порядка треков плейлиста.
/// </summary>
public static class MusicPlaylistOrder
{
    /// <summary>
    ///     Возвращает перемешанную копию списка треков (алгоритм Фишера — Йетса).
    /// </summary>
    /// <typeparam name="T">Тип элементов списка.</typeparam>
    /// <param name="items">Исходный список; не изменяется.</param>
    /// <param name="random">Генератор случайных чисел; по умолчанию общий.</param>
    /// <returns>Новый список в случайном порядке.</returns>
    public static IReadOnlyList<T> Shuffle<T>(IReadOnlyList<T> items, Random? random = null)
    {
        random ??= Random.Shared;
        var copy = new List<T>(items);
        for (var i = copy.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (copy[i], copy[j]) = (copy[j], copy[i]);
        }

        return copy;
    }
}
