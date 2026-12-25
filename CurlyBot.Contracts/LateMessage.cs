using System.Globalization;

namespace CurlyBot.Contracts;

/// <summary>Помощники для распознавания и пометки «отставших» сообщений.</summary>
public static class LateMessage
{
    /// <summary>Сообщение считается отставшим, если оно старше этого порога к моменту обработки.</summary>
    public static readonly TimeSpan Threshold = TimeSpan.FromMinutes(1);

    /// <summary>Формат даты-времени для пометки отставшего сообщения.</summary>
    public const string TimestampFormat = "dd.MM.yyyy HH:mm";

    /// <summary>Форматирует момент отправки сообщения для пометки.</summary>
    /// <param name="sentAt">Момент отправки сообщения.</param>
    /// <returns>Строка вида <c>дд.мм.гггг чч:мм</c> в локальном времени процесса.</returns>
    public static string FormatTimestamp(DateTimeOffset sentAt)
        => sentAt.ToLocalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);

    /// <summary>Проверяет, является ли сообщение отставшим к моменту обработки.</summary>
    /// <param name="sentAt">Момент отправки сообщения.</param>
    /// <param name="processedAt">Момент обработки сообщения.</param>
    /// <returns><see langword="true"/>, если сообщение пришло из накопленной очереди.</returns>
    public static bool IsLate(DateTimeOffset sentAt, DateTimeOffset processedAt)
        => sentAt < processedAt - Threshold;

    /// <summary>Текст пометки отставшего сообщения.</summary>
    /// <param name="sentAt">Момент отправки сообщения.</param>
    /// <returns>Человекочитаемая пометка с датой-временем.</returns>
    public static string Describe(DateTimeOffset sentAt)
        => $"⏰ Отставшее сообщение от {FormatTimestamp(sentAt)}";

    /// <summary>Текст уведомления перед выполнением отставшего сообщения.</summary>
    /// <param name="sentAt">Момент отправки сообщения.</param>
    /// <returns>Уведомление пользователю.</returns>
    public static string Notice(DateTimeOffset sentAt)
        => $"{Describe(sentAt)} — выполняю.";
}
