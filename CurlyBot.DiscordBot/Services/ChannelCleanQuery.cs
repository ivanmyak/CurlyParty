using System.Globalization;
using Discord;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Разбор дат и проверка попадания сообщения в диапазон для команды
///     <c>/clean_this_channel</c>.
/// </summary>
internal static class ChannelCleanQuery
{
    private static readonly string[] DateFormats =
    {
        "dd.MM.yyyy",
        "d.M.yyyy",
        "dd.MM.yy",
        "d.M.yy",
        "yyyy-MM-dd",
        "dd/MM/yyyy",
        "d/M/yyyy",
        "dd/MM/yy",
        "d/M/yy",
        "dd-MM-yyyy",
        "d-M-yyyy"
    };

    /// <summary>
    ///     Разбирает дату в одном из поддерживаемых коротких форматов
    ///     (<c>ДД.ММ.ГГГГ</c>, <c>ДД.ММ.ГГ</c>, <c>ГГГГ-ММ-ДД</c> и т. п.).
    /// </summary>
    /// <param name="text">Строка с датой.</param>
    /// <param name="date">Разобранная дата.</param>
    /// <returns><see langword="true"/>, если дата распознана.</returns>
    public static bool TryParseDate(string? text, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        if (!DateTime.TryParseExact(
                trimmed,
                DateFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var parsed))
        {
            return false;
        }

        date = DateOnly.FromDateTime(parsed);
        return true;
    }

    /// <summary>
    ///     Возвращает локальную дату сообщения в заданном часовом поясе.
    /// </summary>
    /// <param name="timestamp">Момент отправки сообщения.</param>
    /// <param name="timeZone">Часовой пояс, в котором трактуются даты пользователя.</param>
    /// <returns>Дата сообщения.</returns>
    public static DateOnly GetLocalDate(DateTimeOffset timestamp, TimeZoneInfo timeZone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, timeZone).DateTime);

    /// <summary>
    ///     Проверяет, попадает ли дата сообщения в заданный диапазон (включительно).
    /// </summary>
    /// <param name="timestamp">Момент отправки сообщения.</param>
    /// <param name="after">Минимальная дата или <c>null</c>.</param>
    /// <param name="before">Максимальная дата или <c>null</c>.</param>
    /// <param name="timeZone">Часовой пояс, в котором трактуются даты пользователя.</param>
    /// <returns><see langword="true"/>, если сообщение нужно очистить по дате.</returns>
    public static bool MatchesDate(
        DateTimeOffset timestamp,
        DateOnly? after,
        DateOnly? before,
        TimeZoneInfo timeZone)
    {
        var localDate = GetLocalDate(timestamp, timeZone);
        return (!after.HasValue || localDate >= after.Value)
               && (!before.HasValue || localDate <= before.Value);
    }

    /// <summary>
    ///     Вычисляет snowflake начала следующих суток после <paramref name="before"/>,
    ///     чтобы начать чтение истории сразу с нужного места.
    /// </summary>
    /// <param name="before">Максимальная дата сообщений.</param>
    /// <param name="timeZone">Часовой пояс, в котором трактуется дата.</param>
    /// <param name="snowflake">Snowflake начала следующих суток (эксклюзивная граница).</param>
    /// <returns><see langword="true"/>, если граница вычислена.</returns>
    public static bool TryGetExclusiveBeforeSnowflake(
        DateOnly before,
        TimeZoneInfo timeZone,
        out ulong snowflake)
    {
        snowflake = 0;
        try
        {
            var localBoundary = before
                .AddDays(1)
                .ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            var utcBoundary = TimeZoneInfo.ConvertTimeToUtc(localBoundary, timeZone);
            snowflake = SnowflakeUtils.ToSnowflake(new DateTimeOffset(utcBoundary));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
