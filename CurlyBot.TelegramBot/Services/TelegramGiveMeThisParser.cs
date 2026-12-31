using CurlyBot.Clients.Media;

namespace CurlyBot.TelegramBot.Services;

/// <summary>Разобранные аргументы команды <c>/give_me_this</c> из Telegram.</summary>
/// <param name="Link">Ссылка на материал.</param>
/// <param name="Format">Формат файла (<c>mp3</c>, <c>m4a</c>, <c>ogg</c>, <c>mp4</c>) или null.</param>
/// <param name="Items">Выбранные номера файлов плейлиста или null.</param>
/// <param name="Merge">Склеивать ли выбранные материалы в один файл.</param>
/// <param name="Archive">Упаковывать ли результат в архив.</param>
/// <param name="ArchiveFormat">Формат архива (<c>zip</c>, <c>tar_gz</c>) или null.</param>
public sealed record TelegramGiveMeThisArguments(
    string Link,
    string? Format,
    string? Items,
    bool Merge,
    bool Archive,
    string? ArchiveFormat);

/// <summary>
///     Разбор текстовых аргументов <c>/give_me_this</c> в Telegram:
///     <c>&lt;ссылка&gt; [format=mp3] [items=1,3-5] [merge=true] [archive=true] [archive_format=zip]</c>,
///     также поддерживаются формы <c>--format mp3</c> и <c>--format=mp3</c>.
/// </summary>
public static class TelegramGiveMeThisParser
{
    /// <summary>Разбирает строку аргументов команды.</summary>
    /// <param name="args">Аргументы после команды.</param>
    /// <returns>Разобранные параметры или текст ошибки.</returns>
    public static (TelegramGiveMeThisArguments? Arguments, string? Error) Parse(string args)
    {
        var tokens = TelegramCommandParser.SplitArgs(args);
        if (tokens.Count == 0)
            return (null, BuildUsage());

        string? link = null;
        string? format = null;
        string? items = null;
        string? archiveFormat = null;
        var merge = false;
        var archive = false;

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (TrySplitOption(token, out var key, out var value))
            {
                key = key.ToLowerInvariant().Replace('-', '_');
                if (value is null && i + 1 < tokens.Count &&
                    key is "format" or "items" or "archive_format")
                {
                    value = tokens[++i];
                }
                else if (value is null && i + 1 < tokens.Count &&
                         key is "merge" or "archive" &&
                         TryParseBool(tokens[i + 1], out _))
                {
                    value = tokens[++i];
                }

                switch (key)
                {
                    case "link":
                    case "url":
                        link ??= value;
                        break;
                    case "format":
                        format = value;
                        break;
                    case "items":
                        items = value;
                        break;
                    case "merge":
                        if (value is null)
                        {
                            merge = true;
                            break;
                        }

                        if (!TryParseBool(value, out merge))
                            return (null, "Параметр merge должен быть true или false.");
                        break;
                    case "archive":
                        if (value is null)
                        {
                            archive = true;
                            break;
                        }

                        if (!TryParseBool(value, out archive))
                            return (null, "Параметр archive должен быть true или false.");
                        break;
                    case "archive_format":
                    case "archiveformat":
                        archiveFormat = value;
                        break;
                    default:
                        return (null, $"Неизвестный параметр «{key}».\n{BuildUsage()}");
                }

                continue;
            }

            if (link is null)
            {
                link = token;
                continue;
            }

            if (format is null && TryRecognizeFormat(token, out var recognized))
            {
                format = recognized;
                continue;
            }

            return (null, $"Не удалось разобрать аргумент «{token}».\n{BuildUsage()}");
        }

        if (string.IsNullOrWhiteSpace(link))
            return (null, "Укажите ссылку на материал.\n" + BuildUsage());
        if (string.IsNullOrWhiteSpace(format))
            format = null;
        if (!string.IsNullOrWhiteSpace(format) && !GiveMeThisOptions.TryParseFormat(format, out _))
            return (null, "Неизвестный формат. Доступны: mp3, m4a, ogg (аудио) или mp4 (видео).");

        return (new TelegramGiveMeThisArguments(
            link.Trim(),
            format?.Trim(),
            string.IsNullOrWhiteSpace(items) ? null : items.Trim(),
            merge,
            archive,
            string.IsNullOrWhiteSpace(archiveFormat) ? null : archiveFormat.Trim()), null);
    }

    /// <summary>Текст подсказки по использованию команды.</summary>
    /// <returns>Строка с форматом вызова и параметрами.</returns>
    public static string BuildUsage()
        => "Использование: /give_me_this <ссылка> [format=mp3|m4a|ogg|mp4] [items=1,3-5] " +
           "[merge=true] [archive=true] [archive_format=zip|tar_gz].";

    private static bool TrySplitOption(string token, out string key, out string? value)
    {
        key = string.Empty;
        value = null;
        if (token.StartsWith("--", StringComparison.Ordinal))
        {
            var body = token[2..];
            if (body.Length == 0)
                return false;
            var eq = body.IndexOf('=');
            if (eq >= 0)
            {
                key = body[..eq];
                value = body[(eq + 1)..];
            }
            else
            {
                key = body;
            }

            return key.Length > 0;
        }

        var separator = token.IndexOf('=');
        if (separator > 0 && separator < token.Length - 1)
        {
            key = token[..separator];
            value = token[(separator + 1)..];
            return key.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-');
        }

        // Булевы одиночные флаги: merge, archive.
        if (token.Equals("merge", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("archive", StringComparison.OrdinalIgnoreCase))
        {
            key = token;
            value = "true";
            return true;
        }

        return false;
    }

    private static bool TryRecognizeFormat(string token, out string format)
    {
        if (GiveMeThisOptions.TryParseFormat(token, out var parsed) && parsed is not null)
        {
            format = parsed.Value.Extension();
            return true;
        }

        format = string.Empty;
        return false;
    }

    private static bool TryParseBool(string? value, out bool result)
    {
        result = false;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (bool.TryParse(value, out result))
            return true;
        if (value is "1" or "да" or "yes")
        {
            result = true;
            return true;
        }

        if (value is "0" or "нет" or "no")
        {
            result = false;
            return true;
        }

        return false;
    }
}
