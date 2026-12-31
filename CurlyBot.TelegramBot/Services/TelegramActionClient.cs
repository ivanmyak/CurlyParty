using System.Collections.Concurrent;
using System.Text;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Messaging;
using CurlyBot.Messaging;
using Telegram.Bot.Types;

namespace CurlyBot.TelegramBot.Services;

/// <summary>Результат удалённой команды, выполненной Discord-ботом.</summary>
/// <param name="Ok">Успешно ли выполнена команда.</param>
/// <param name="Message">Текст ответа для пользователя Telegram.</param>
public sealed record TelegramActionResult(bool Ok, string Message);

/// <summary>
///     Отправляет команды Discord-боту через RabbitMQ и ждёт ответ по идентификатору
///     запроса. Используется для команд воспроизведения, очереди и обучения голоса.
/// </summary>
public sealed class TelegramActionClient(
    IIntegrationEventPublisher publisher,
    ILogger<TelegramActionClient> logger) : IIntegrationEventHandler<DiscordActionCompleted>
{
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(180);

    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<DiscordActionCompleted>> _pending = new();

    /// <summary>
    ///     Отправляет команду Discord-боту и дожидается текстового результата.
    /// </summary>
    /// <param name="user">Пользователь Telegram, отправивший команду.</param>
    /// <param name="command">Имя команды без слеша.</param>
    /// <param name="arguments">Параметры команды в виде ключ-значение.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Результат выполнения команды.</returns>
    public async Task<TelegramActionResult> RequestAsync(
        User user,
        string command,
        IReadOnlyDictionary<string, string?> arguments,
        CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid();
        var completion = new TaskCompletionSource<DiscordActionCompleted>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = completion;

        var username = string.IsNullOrWhiteSpace(user.Username) ? user.Id.ToString() : user.Username;
        var displayName = string.Join(
            " ",
            new[] { user.FirstName, user.LastName }.Where(part => !string.IsNullOrWhiteSpace(part)));
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = username;

        var request = new DiscordActionRequested(
            requestId,
            command,
            SerializeArguments(arguments),
            Platforms.Telegram,
            user.Id.ToString(),
            displayName,
            DateTimeOffset.UtcNow);

        try
        {
            await publisher.PublishAsync(
                RabbitTopology.DiscordActionRequestRoutingKey,
                request,
                cancellationToken);

            var completed = await completion.Task.WaitAsync(ResponseTimeout, cancellationToken);
            return new TelegramActionResult(completed.Success, CleanForTelegram(completed.Message));
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Discord-бот не ответил на команду {Command} за {Timeout} сек.", command, ResponseTimeout.TotalSeconds);
            return new TelegramActionResult(
                false,
                "Discord-бот не ответил вовремя. Проверьте, что он запущен, и повторите команду.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Не удалось отправить команду {Command} Discord-боту", command);
            return new TelegramActionResult(
                false,
                "Не удалось отправить команду Discord-боту. Попробуйте позже.");
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    /// <summary>Завершает ожидающий запрос результатом из события.</summary>
    /// <param name="integrationEvent">Событие результата команды.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Задача обработки.</returns>
    public Task HandleAsync(DiscordActionCompleted integrationEvent, CancellationToken cancellationToken)
    {
        if (_pending.TryGetValue(integrationEvent.RequestId, out var completion))
            completion.TrySetResult(integrationEvent);
        return Task.CompletedTask;
    }

    private static string SerializeArguments(IReadOnlyDictionary<string, string?> arguments)
    {
        var builder = new StringBuilder();
        foreach (var (key, value) in arguments)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;

            if (builder.Length > 0)
                builder.Append('\n');
            var singleLine = value.Replace("\r", " ").Replace("\n", " ").Trim();
            builder.Append(key).Append('=').Append(singleLine);
        }

        return builder.ToString();
    }

    private static string CleanForTelegram(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "Команда выполнена.";

        return message.Replace("**", string.Empty, StringComparison.Ordinal);
    }
}
