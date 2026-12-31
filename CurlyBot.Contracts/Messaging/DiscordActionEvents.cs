namespace CurlyBot.Contracts.Messaging;

/// <summary>
///     Запрос к Discord-боту на выполнение команды, которой управляет Discord
///     (воспроизведение музыки, очередь и обучение голоса). Отправляется из других
///     ботов, например Telegram, чтобы команды работали и там.
/// </summary>
/// <param name="RequestId">Идентификатор запроса для сопоставления с ответом.</param>
/// <param name="Command">Имя команды без слеша (например, <c>play_this</c> или <c>voice-train</c>).</param>
/// <param name="Arguments">Строка аргументов команды.</param>
/// <param name="SourcePlatform">Платформа инициатора (<c>telegram</c>).</param>
/// <param name="SourceExternalId">Идентификатор пользователя-инициатора на его платформе.</param>
/// <param name="SourceDisplayName">Отображаемое имя инициатора для уведомлений.</param>
/// <param name="RequestedAt">Момент отправки запроса.</param>
public sealed record DiscordActionRequested(
    Guid RequestId,
    string Command,
    string Arguments,
    string SourcePlatform,
    string SourceExternalId,
    string SourceDisplayName,
    DateTimeOffset RequestedAt);

/// <summary>
///     Результат выполнения команды Discord-ботом: текст для пользователя-инициатора
///     на исходной платформе.
/// </summary>
/// <param name="RequestId">Идентификатор запроса.</param>
/// <param name="TargetPlatform">Платформа получателя ответа.</param>
/// <param name="TargetExternalId">Идентификатор получателя на его платформе.</param>
/// <param name="Success">Признак успешного выполнения команды.</param>
/// <param name="Message">Текст ответа пользователю.</param>
/// <param name="CompletedAt">Момент завершения обработки.</param>
public sealed record DiscordActionCompleted(
    Guid RequestId,
    string TargetPlatform,
    string TargetExternalId,
    bool Success,
    string Message,
    DateTimeOffset CompletedAt);
