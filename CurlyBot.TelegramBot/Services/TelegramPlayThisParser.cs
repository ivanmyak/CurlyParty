namespace CurlyBot.TelegramBot.Services;

/// <summary>Разобранные аргументы команды <c>/play_this</c> из Telegram.</summary>
/// <param name="Link">Ссылка YouTube или Яндекс.Музыки.</param>
/// <param name="RandomPlay">Перемешивать ли треки плейлиста.</param>
/// <param name="PlayNow">Воспроизвести сейчас поверх текущего трека.</param>
/// <param name="PlayNext">Поставить треки следующими после текущего.</param>
/// <param name="MainUser">Пользователь, в чьём голосовом канале играть, или null.</param>
public sealed record TelegramPlayThisArguments(
    string Link,
    bool RandomPlay,
    bool PlayNow,
    bool PlayNext,
    string? MainUser);

/// <summary>
///     Разбор аргументов <c>/play_this</c> в Telegram:
///     <c>&lt;ссылка&gt; [random_play=true|false] [play_now=true] [play_next=true] [main_user=пользователь]</c>.
/// </summary>
public static class TelegramPlayThisParser
{
    /// <summary>Разбирает строку аргументов команды.</summary>
    /// <param name="args">Аргументы после команды.</param>
    /// <returns>Разобранные параметры или текст ошибки.</returns>
    public static (TelegramPlayThisArguments? Arguments, string? Error) Parse(string args)
    {
        var tokens = TelegramCommandParser.SplitArgs(args);
        if (tokens.Count == 0)
            return (null, BuildUsage());

        string? link = null;
        var randomPlay = true;
        var playNow = false;
        var playNext = false;
        string? mainUser = null;

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (TrySplitOption(token, out var key, out var value))
            {
                key = key.ToLowerInvariant().Replace('-', '_');
                if (value is null && i + 1 < tokens.Count &&
                    key is "random_play" or "random" or "play_now" or "play_next" or "main_user" or "mainuser")
                {
                    value = tokens[++i];
                }

                switch (key)
                {
                    case "random_play":
                    case "random":
                        if (!TryParseBool(value, out randomPlay))
                            return (null, "Параметр random_play должен быть true или false.");
                        break;
                    case "play_now":
                    case "now":
                        if (!TryParseBoolOptionalFlag(value, out playNow))
                            return (null, "Параметр play_now должен быть true или false.");
                        break;
                    case "play_next":
                    case "next":
                        if (!TryParseBoolOptionalFlag(value, out playNext))
                            return (null, "Параметр play_next должен быть true или false.");
                        break;
                    case "main_user":
                    case "mainuser":
                    case "user":
                        mainUser = value;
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

            return (null, $"Не удалось разобрать аргумент «{token}».\n{BuildUsage()}");
        }

        if (string.IsNullOrWhiteSpace(link))
            return (null, "Укажите ссылку на трек или плейлист.\n" + BuildUsage());

        return (new TelegramPlayThisArguments(link.Trim(), randomPlay, playNow, playNext, mainUser), null);
    }

    /// <summary>Текст подсказки по использованию команды.</summary>
    /// <returns>Строка с форматом вызова и параметрами.</returns>
    public static string BuildUsage()
        => "Использование: /play_this <ссылка> [random_play=true|false] [play_now=true] [play_next=true] [main_user=пользователь].";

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

        if (token.Equals("now", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("play_now", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("next", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("play_next", StringComparison.OrdinalIgnoreCase))
        {
            key = token;
            value = "true";
            return true;
        }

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

    private static bool TryParseBoolOptionalFlag(string? value, out bool result)
    {
        if (value is null)
        {
            result = true;
            return true;
        }

        return TryParseBool(value, out result);
    }
}
