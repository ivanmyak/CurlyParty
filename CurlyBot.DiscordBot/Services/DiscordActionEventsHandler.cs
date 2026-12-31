using CurlyBot.Contracts.Messaging;
using CurlyBot.Messaging;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>Принимает события-запросы команд от других ботов и передаёт их сервису Discord-бота.</summary>
public sealed class DiscordActionEventsHandler(
    DiscordActionRequestService requests,
    ILogger<DiscordActionEventsHandler> logger) : IIntegrationEventHandler<DiscordActionRequested>
{
    /// <summary>Обрабатывает запрос команды.</summary>
    /// <param name="integrationEvent">Запрос команды.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Задача обработки.</returns>
    public async Task HandleAsync(DiscordActionRequested integrationEvent, CancellationToken cancellationToken)
    {
        logger.LogDebug(
            "Получен запрос команды {Command} {RequestId} от {Platform}",
            integrationEvent.Command,
            integrationEvent.RequestId,
            integrationEvent.SourcePlatform);
        await requests.HandleAsync(integrationEvent, cancellationToken);
    }
}
