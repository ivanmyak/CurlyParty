namespace CurlyBot.TelegramBot.Services;

/// <summary>
///     Разбор текста команд Telegram-бота: команда, аргументы и флаги озвучки.
/// </summary>
public static class TelegramCommandParser
{
    private static readonly HashSet<string> ReferencePrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "@", "tg:", "telegram:", "discord:", "ds:", "http://", "https://", "tg://"
    };

    /// <summary>Разбирает текст сообщения на команду и аргументы.</summary>
    /// <param name="text">Полный текст сообщения.</param>
    /// <returns>Команда в нижнем регистре без упоминания бота и строка аргументов.</returns>
    public static (string Command, string Args) SplitCommand(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('/'))
            return (string.Empty, string.Empty);

        var spaceIndex = trimmed.IndexOf(' ');
        var command = spaceIndex < 0 ? trimmed : trimmed[..spaceIndex];
        var args = spaceIndex < 0 ? string.Empty : trimmed[(spaceIndex + 1)..].Trim();

        var atIndex = command.IndexOf('@');
        if (atIndex > 0)
            command = command[..atIndex];

        return (command.ToLowerInvariant(), args);
    }

    /// <summary>
    ///     Проверяет, похож ли токен на ссылку на получателя (упоминание, идентификатор или URL),
    ///     а не на обычное слово текста.
    /// </summary>
    /// <param name="token">Проверяемый токен.</param>
    /// <returns><c>true</c>, если токен задаёт получателя.</returns>
    public static bool LooksLikeReference(string token)
        => token.Length > 0 &&
           (ReferencePrefixes.Any(prefix => token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
            token.All(char.IsDigit));

    /// <summary>
    ///     Разбирает аргументы команды озвучки: текст, именованные флаги
    ///     (<c>--pm</c>, <c>--personal</c>, <c>--cross</c>, <c>--only</c>, <c>--current-only</c>,
    ///     <c>--voice</c>/<c>--голос</c>) и позиционные булевы флаги в конце.
    /// </summary>
    /// <param name="args">Строка аргументов после команды.</param>
    /// <returns>Оставшиеся токены текста, флаги доставки и выбранный голос.</returns>
    public static (List<string> Tokens, bool Personal, bool CurrentOnly, string? Voice) ParseFlags(string args)
    {
        var tokens = SplitArgs(args);
        var personal = false;
        var currentOnly = true;
        string? voice = null;

        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            var token = tokens[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var parts = token[2..].Split('=', 2);
                var name = parts[0];
                var value = parts.Length > 1 ? parts[1] : null;

                switch (name.ToLowerInvariant())
                {
                    case "pm":
                    case "personal":
                        personal = value is null || !bool.TryParse(value, out var pm) || pm;
                        tokens.RemoveAt(i);
                        continue;
                    case "cross":
                        currentOnly = value is not null && bool.TryParse(value, out var cross) && !cross;
                        tokens.RemoveAt(i);
                        continue;
                    case "only":
                    case "current-only":
                        currentOnly = value is null || !bool.TryParse(value, out var only) || only;
                        tokens.RemoveAt(i);
                        continue;
                    case "voice":
                    case "голос":
                        if (value is null && i + 1 < tokens.Count)
                        {
                            value = tokens[i + 1];
                            tokens.RemoveAt(i + 1);
                        }

                        voice = value ?? string.Empty;
                        tokens.RemoveAt(i);
                        continue;
                }
            }
        }

        // Позиционные флаги в конце: <текст> [personal] [current-only].
        if (tokens.Count >= 3 &&
            bool.TryParse(tokens[^2], out var positionalPersonal) &&
            bool.TryParse(tokens[^1], out var positionalOnly) &&
            IsValidFlagSplit(tokens, 2))
        {
            personal = positionalPersonal;
            currentOnly = positionalOnly;
            tokens.RemoveRange(tokens.Count - 2, 2);
        }
        else if (tokens.Count >= 2 &&
                 bool.TryParse(tokens[^1], out var positionalPersonalOnly) &&
                 IsValidFlagSplit(tokens, 1))
        {
            personal = positionalPersonalOnly;
            tokens.RemoveAt(tokens.Count - 1);
        }

        return (tokens, personal, currentOnly, voice);
    }

    /// <summary>Разбивает строку аргументов на токены по пробелам.</summary>
    /// <param name="args">Строка аргументов.</param>
    /// <returns>Список непустых токенов.</returns>
    public static List<string> SplitArgs(string args)
        => args.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();

    private static bool IsValidFlagSplit(List<string> tokens, int flagsToRemove)
    {
        var remaining = tokens.Count - flagsToRemove;
        if (remaining < 1)
            return false;

        // Если остаётся только ссылка на получателя, это не флаг, а сам текст.
        return remaining >= 2 || !LooksLikeReference(tokens[0]);
    }
}
