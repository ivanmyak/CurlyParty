using CurlyBot.Contracts.Music;

namespace CurlyBot.Clients.Media;

/// <summary>Формат файла, в котором команда <c>/give_me_this</c> сохраняет материал.</summary>
public enum GiveMeThisFormat
{
    /// <summary>Аудио в формате MP3.</summary>
    Mp3,

    /// <summary>Аудио в контейнере M4A (AAC).</summary>
    M4a,

    /// <summary>Аудио в формате OGG (Vorbis).</summary>
    Ogg,

    /// <summary>Видео в контейнере MP4.</summary>
    Mp4
}

/// <summary>Формат архивации скачанных файлов.</summary>
public enum GiveMeThisArchive
{
    /// <summary>Без архивации: файлы отправляются по отдельности.</summary>
    None,

    /// <summary>Упаковать результат в ZIP-архив.</summary>
    Zip,

    /// <summary>Упаковать результат в TAR.GZ-архив.</summary>
    TarGz
}

/// <summary>Параметры запроса получения материала файлом.</summary>
/// <param name="Link">Ссылка YouTube или Яндекс.Музыки.</param>
/// <param name="Format">Формат файла; <see langword="null" /> — выбрать по умолчанию или запросить у пользователя.</param>
/// <param name="Items">Номера выбранных файлов плейлиста; пусто — все подряд.</param>
/// <param name="Merge">Склеивать ли выбранные материалы в единый файл.</param>
/// <param name="Archive">Формат архивации результата.</param>
public sealed record GiveMeThisRequest(
    string Link,
    GiveMeThisFormat? Format = null,
    string? Items = null,
    bool Merge = false,
    GiveMeThisArchive Archive = GiveMeThisArchive.None);

/// <summary>Результат запуска задачи получения материала.</summary>
/// <param name="Started">Задача запущена в фоне и пришлёт файлы в личные сообщения.</param>
/// <param name="Message">Текст ответа пользователю.</param>
public sealed record GiveMeThisStartResult(bool Started, string Message);

/// <summary>Подготовленный план скачивания материала.</summary>
/// <param name="Link">Нормализованная ссылка.</param>
/// <param name="Playlist">Разобранный материал: трек, альбом или плейлист.</param>
/// <param name="Tracks">Выбранные файлы с их исходными номерами в плейлисте.</param>
/// <param name="Format">Итоговый формат файлов.</param>
/// <param name="Merge">Склеивать ли выбранные материалы в единый файл.</param>
/// <param name="Archive">Формат архивации результата.</param>
/// <param name="IsYandex">Признак источника Яндекс.Музыки.</param>
/// <param name="BaseName">Основа имени итогового файла или архива.</param>
public sealed record GiveMeThisPlan(
    string Link,
    MusicPlaylist Playlist,
    IReadOnlyList<(int Number, MusicTrack Track)> Tracks,
    GiveMeThisFormat Format,
    bool Merge,
    GiveMeThisArchive Archive,
    bool IsYandex,
    string BaseName);

/// <summary>Результат проверки и подготовки запроса скачивания.</summary>
/// <param name="Ready">Можно ли запускать скачивание.</param>
/// <param name="Message">Ответ пользователю: пояснение, ошибка или статус запуска.</param>
/// <param name="Plan">План скачивания, если <paramref name="Ready" /> равно <see langword="true" />.</param>
public sealed record GiveMeThisPrepareResult(bool Ready, string Message, GiveMeThisPlan? Plan = null);

/// <summary>Один готовый файл, который нужно отправить пользователю.</summary>
/// <param name="Path">Путь к временному файлу; после обработки может быть удалён.</param>
/// <param name="Caption">Текст сопровождения к файлу.</param>
public sealed record GiveMeThisFile(string Path, string Caption);

/// <summary>Разбор строковых значений параметров команды <c>/give_me_this</c>.</summary>
public static class GiveMeThisOptions
{
    /// <summary>Разбирает выбранный пользователем формат файла.</summary>
    /// <param name="value">Значение параметра команды.</param>
    /// <param name="format">Разобранный формат или <see langword="null" />, если параметр не задан.</param>
    /// <returns><see langword="false" /> для неизвестного значения.</returns>
    public static bool TryParseFormat(string? value, out GiveMeThisFormat? format)
    {
        format = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;

        switch (value.Trim().ToLowerInvariant())
        {
            case "mp3":
                format = GiveMeThisFormat.Mp3;
                return true;
            case "m4a":
                format = GiveMeThisFormat.M4a;
                return true;
            case "ogg":
                format = GiveMeThisFormat.Ogg;
                return true;
            case "mp4":
                format = GiveMeThisFormat.Mp4;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Разбирает выбранный формат архивации.</summary>
    /// <param name="value">Значение параметра команды; пусто — без архива.</param>
    /// <returns>Формат архивации; неизвестное значение трактуется как отсутствие архива.</returns>
    public static GiveMeThisArchive ParseArchive(string? value)
        => (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "zip" => GiveMeThisArchive.Zip,
            "tar_gz" or "tar.gz" or "targz" => GiveMeThisArchive.TarGz,
            _ => GiveMeThisArchive.None
        };

    /// <summary>Возвращает расширение файла для формата.</summary>
    /// <param name="format">Формат файла.</param>
    /// <returns>Расширение без точки.</returns>
    public static string Extension(this GiveMeThisFormat format)
        => format switch
        {
            GiveMeThisFormat.Mp3 => "mp3",
            GiveMeThisFormat.M4a => "m4a",
            GiveMeThisFormat.Ogg => "ogg",
            GiveMeThisFormat.Mp4 => "mp4",
            _ => "mp3"
        };

    /// <summary>Проверяет, является ли формат аудиоформатом.</summary>
    /// <param name="format">Формат файла.</param>
    /// <returns><see langword="true" /> для MP3, M4A и OGG.</returns>
    public static bool IsAudio(this GiveMeThisFormat format)
        => format is GiveMeThisFormat.Mp3 or GiveMeThisFormat.M4a or GiveMeThisFormat.Ogg;

    /// <summary>Возвращает расширение архива вместе с точкой.</summary>
    /// <param name="archive">Формат архивации.</param>
    /// <returns>Расширение архива или пустая строка.</returns>
    public static string ArchiveExtension(this GiveMeThisArchive archive)
        => archive switch
        {
            GiveMeThisArchive.Zip => ".zip",
            GiveMeThisArchive.TarGz => ".tar.gz",
            _ => string.Empty
        };

    /// <summary>Возвращает короткое название формата для сообщений пользователю.</summary>
    /// <param name="format">Формат файла.</param>
    /// <returns>Название формата в верхнем регистре.</returns>
    public static string DisplayName(this GiveMeThisFormat format)
        => format.Extension().ToUpperInvariant();
}

/// <summary>Разбор списка номеров файлов плейлиста.</summary>
public static class TrackSelection
{
    /// <summary>
    ///     Разбирает выбор номеров вида <c>1</c>, <c>1, 3, 5, 8</c>, <c>1-4, 7</c>.
    ///     Пустая строка выбирает все файлы.
    /// </summary>
    /// <param name="specification">Строка выбора номеров.</param>
    /// <param name="totalCount">Общее число файлов в плейлисте.</param>
    /// <param name="indices">Выбранные индексы с нуля в порядке возрастания.</param>
    /// <param name="error">Текст ошибки при некорректном выборе.</param>
    /// <returns><see langword="true" />, если выбор корректен.</returns>
    public static bool TrySelect(
        string? specification,
        int totalCount,
        out IReadOnlyList<int> indices,
        out string? error)
    {
        indices = Array.Empty<int>();
        error = null;
        if (totalCount <= 0)
        {
            error = "Список файлов пуст.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(specification))
        {
            indices = Enumerable.Range(0, totalCount).ToArray();
            return true;
        }

        var selected = new SortedSet<int>();
        var parts = specification.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim();
            if (part.Length == 0)
                continue;

            var dash = part.IndexOf('-');
            if (dash >= 0)
            {
                if (part.IndexOf('-', dash + 1) >= 0)
                {
                    error = $"Некорректный диапазон «{part}».";
                    return false;
                }

                if (!int.TryParse(part[..dash].Trim(), out var start) ||
                    !int.TryParse(part[(dash + 1)..].Trim(), out var end))
                {
                    error = $"Не удалось разобрать диапазон «{part}».";
                    return false;
                }

                if (start < 1 || end < start)
                {
                    error = $"Некорректный диапазон «{part}».";
                    return false;
                }

                if (end > totalCount)
                {
                    error = $"Номер {end} вне диапазона: в списке {totalCount} файл(ов).";
                    return false;
                }

                for (var number = start; number <= end; number++)
                    selected.Add(number - 1);
                continue;
            }

            if (!int.TryParse(part, out var single))
            {
                error = $"Не удалось разобрать номер «{part}».";
                return false;
            }

            if (single < 1 || single > totalCount)
            {
                error = $"Номер {single} вне диапазона: в списке {totalCount} файл(ов).";
                return false;
            }

            selected.Add(single - 1);
        }

        if (selected.Count == 0)
        {
            error = "Не удалось разобрать номера файлов.";
            return false;
        }

        indices = selected.ToArray();
        return true;
    }
}
