using System.Text;
using System.Text.RegularExpressions;

namespace CurlyBot.Clients.Media;

/// <summary>
///     Формирование безопасных имён файлов для команды <c>/give_me_this</c>.
/// </summary>
internal static class GiveMeThisNames
{
    private static readonly char[] ExtraInvalidChars = { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };

    /// <summary>
    ///     Возвращает основу имени файла: название плейлиста или, если его определить
    ///     не удалось, <c>&lt;ник&gt;_&lt;ЧЧ_мм_дд_ММ_гггг&gt;</c>.
    /// </summary>
    /// <param name="playlistTitle">Название плейлиста или трека.</param>
    /// <param name="nickname">Отображаемое имя пользователя для запасного варианта.</param>
    /// <param name="timestamp">Момент формирования имени.</param>
    /// <returns>Очищенная основа имени файла без расширения.</returns>
    internal static string BuildBaseName(string? playlistTitle, string nickname, DateTime timestamp)
    {
        var title = Sanitize(playlistTitle, maxLength: 100);
        if (!string.IsNullOrWhiteSpace(title))
            return title;

        var user = Sanitize(nickname, maxLength: 40);
        if (string.IsNullOrWhiteSpace(user))
            user = "user";

        return $"{user}_{timestamp:HH_mm_dd_MM_yyyy}";
    }

    /// <summary>
    ///     Убирает из названия символы, недопустимые в имени файла, схлопывает пробелы
    ///     и ограничивает длину.
    /// </summary>
    /// <param name="value">Исходная строка.</param>
    /// <param name="maxLength">Максимальная длина результата.</param>
    /// <returns>Безопасный фрагмент имени файла или пустая строка.</returns>
    internal static string Sanitize(string? value, int maxLength = 100)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var builder = new StringBuilder(value.Length);
        foreach (var symbol in value.Trim())
        {
            if (char.IsControl(symbol))
                continue;

            if (Array.IndexOf(ExtraInvalidChars, symbol) >= 0 ||
                Array.IndexOf(Path.GetInvalidFileNameChars(), symbol) >= 0)
            {
                builder.Append(' ');
                continue;
            }

            builder.Append(symbol);
        }

        var cleaned = Regex.Replace(builder.ToString(), @"\s+", " ").Trim(' ', '.');
        if (cleaned.Length > maxLength)
            cleaned = cleaned[..maxLength].TrimEnd(' ', '.');

        return cleaned;
    }
}
