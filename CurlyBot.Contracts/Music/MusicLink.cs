namespace CurlyBot.Contracts.Music;

/// <summary>
///     Проверка и нормализация ссылок YouTube и Яндекс.Музыки для команды <c>/play_this</c>.
/// </summary>
public static class MusicLink
{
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
