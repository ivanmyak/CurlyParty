using System.Text;
using System.Text.Json;
using CurlyBot.Contracts.Messaging;
using RabbitMQ.Client.Events;

namespace CurlyBot.Messaging;

/// <summary>
///     Универсальный consumer: объявляет exchange/очередь/binding, читает JSON,
///     вызывает scoped-обработчик и подтверждает сообщение.
///     При ошибке сообщение уходит в DLQ, чтобы не терять данные и не блокировать очередь.
/// </summary>
/// <typeparam name="TEvent">Тип обрабатываемого события.</typeparam>
public sealed class RabbitMqConsumerService<TEvent> : BackgroundService
    where TEvent : class
{
    private readonly IRabbitMqConnection _connection;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RabbitMqOptions _options;
    private readonly ILogger<RabbitMqConsumerService<TEvent>> _logger;
    private readonly string _queueName;
    private readonly string _routingKey;

    /// <summary>Создаёт consumer для указанной очереди и routing key.</summary>
    /// <param name="connection">Подключение к RabbitMQ.</param>
    /// <param name="scopeFactory">Фабрика scoped-контейнеров для обработчиков.</param>
    /// <param name="options">Настройки RabbitMQ.</param>
    /// <param name="logger">Журнал consumer'а.</param>
    /// <param name="queueName">Имя очереди.</param>
    /// <param name="routingKey">Ключ маршрутизации.</param>
    public RabbitMqConsumerService(
        IRabbitMqConnection connection,
        IServiceScopeFactory scopeFactory,
        IOptions<RabbitMqOptions> options,
        ILogger<RabbitMqConsumerService<TEvent>> logger,
        string queueName,
        string routingKey)
    {
        _connection = connection;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
        _queueName = queueName;
        _routingKey = routingKey;
    }

    /// <summary>Запускает цикл чтения очереди с переподключением при сбоях.</summary>
    /// <param name="stoppingToken">Токен остановки службы.</param>
    /// <returns>Задача работы consumer'а до остановки приложения.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "RabbitMQ consumer {Queue} упал. Переподключение через {Delay} сек.",
                    _queueName,
                    _options.ReconnectDelaySeconds);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(_options.ReconnectDelaySeconds), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task ConsumeAsync(CancellationToken cancellationToken)
    {
        await using var channel = await _connection.CreateChannelAsync(cancellationToken);

        await DeclareTopologyAsync(channel, cancellationToken);

        await channel.BasicQosAsync(
            prefetchSize: 0,
            prefetchCount: _options.PrefetchCount,
            global: false,
            cancellationToken: cancellationToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, args) =>
        {
            try
            {
                var integrationEvent = JsonSerializer.Deserialize<TEvent>(
                    args.Body.Span,
                    IntegrationEventJson.Options);

                if (integrationEvent is null)
                    throw new InvalidOperationException($"Не удалось разобрать {typeof(TEvent).Name}");

                using var scope = _scopeFactory.CreateScope();
                var handler = scope.ServiceProvider.GetRequiredService<IIntegrationEventHandler<TEvent>>();

                await handler.HandleAsync(integrationEvent, cancellationToken);
                await channel.BasicAckAsync(args.DeliveryTag, multiple: false, cancellationToken);
            }
            catch (Exception ex)
            {
                var retryCount = ReadRetryCount(args.BasicProperties.Headers);
                if (cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await channel.BasicNackAsync(
                            deliveryTag: args.DeliveryTag,
                            multiple: false,
                            requeue: true,
                            cancellationToken: CancellationToken.None);
                    }
                    catch (Exception nackEx)
                    {
                        _logger.LogDebug(nackEx, "Не удалось вернуть сообщение в очередь при остановке");
                    }

                    return;
                }

                if (retryCount < _options.MaxRetries)
                {
                    try
                    {
                        var retryProperties = new BasicProperties(args.BasicProperties)
                        {
                            Persistent = true,
                            Headers = BuildRetryHeaders(args.BasicProperties.Headers, retryCount + 1)
                        };

                        await channel.BasicPublishAsync(
                            exchange: string.Empty,
                            routingKey: RetryQueueName,
                            mandatory: false,
                            basicProperties: retryProperties,
                            body: args.Body,
                            cancellationToken: cancellationToken);
                        await channel.BasicAckAsync(args.DeliveryTag, multiple: false, cancellationToken);

                        _logger.LogWarning(
                            ex,
                            "Ошибка обработки {EventType} из очереди {Queue}. Повтор {Attempt}/{MaxRetries} через {Delay} сек.",
                            typeof(TEvent).Name,
                            _queueName,
                            retryCount + 1,
                            _options.MaxRetries,
                            Math.Max(1, _options.RetryDelaySeconds));
                        return;
                    }
                    catch (Exception retryEx)
                    {
                        _logger.LogWarning(
                            retryEx,
                            "Не удалось отложить повтор {EventType} из очереди {Queue}, отправляем в DLQ",
                            typeof(TEvent).Name,
                            _queueName);
                    }
                }

                _logger.LogError(
                    ex,
                    "Ошибка обработки {EventType} из очереди {Queue} после {Attempts} попыток. Сообщение будет отправлено в DLQ.",
                    typeof(TEvent).Name,
                    _queueName,
                    retryCount + 1);

                try
                {
                    await channel.BasicNackAsync(
                        deliveryTag: args.DeliveryTag,
                        multiple: false,
                        requeue: false,
                        cancellationToken: cancellationToken);
                }
                catch (Exception nackEx)
                {
                    _logger.LogWarning(nackEx, "Не удалось отправить сообщение в DLQ");
                }
            }
        };

        await channel.BasicConsumeAsync(
            queue: _queueName,
            autoAck: false,
            consumer: consumer,
            cancellationToken: cancellationToken);

        _logger.LogInformation(
            "RabbitMQ consumer запущен: queue={Queue}, exchange={Exchange}, routingKey={RoutingKey}",
            _queueName,
            _options.Exchange,
            _routingKey);

        // Держим consumer живым, пока канал открыт. Если RabbitMQ перезапустился —
        // выходим из метода и переподключаемся во внешнем цикле.
        while (channel.IsOpen && !cancellationToken.IsCancellationRequested)
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
    }

    private async Task DeclareTopologyAsync(IChannel channel, CancellationToken cancellationToken)
    {
        await channel.ExchangeDeclareAsync(
            _options.Exchange,
            ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            arguments: null,
            passive: false,
            noWait: false,
            cancellationToken: cancellationToken);

        await channel.ExchangeDeclareAsync(
            RabbitTopology.DeadLetterExchange,
            ExchangeType.Fanout,
            durable: true,
            autoDelete: false,
            arguments: null,
            passive: false,
            noWait: false,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            RabbitTopology.DeadLetterQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            passive: false,
            noWait: false,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            RabbitTopology.DeadLetterQueue,
            RabbitTopology.DeadLetterExchange,
            routingKey: string.Empty,
            arguments: null,
            noWait: false,
            cancellationToken: cancellationToken);

        var queueArguments = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = RabbitTopology.DeadLetterExchange
        };

        await channel.QueueDeclareAsync(
            _queueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: queueArguments,
            passive: false,
            noWait: false,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            _queueName,
            _options.Exchange,
            _routingKey,
            arguments: null,
            noWait: false,
            cancellationToken: cancellationToken);

        if (_options.MaxRetries > 0)
        {
            var retryArguments = new Dictionary<string, object?>
            {
                ["x-message-ttl"] = Math.Max(1, _options.RetryDelaySeconds) * 1000,
                ["x-dead-letter-exchange"] = _options.Exchange,
                ["x-dead-letter-routing-key"] = _routingKey
            };

            await channel.QueueDeclareAsync(
                RetryQueueName,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: retryArguments,
                passive: false,
                noWait: false,
                cancellationToken: cancellationToken);
        }
    }

    private const string RetryCountHeader = "x-retry-count";

    private string RetryQueueName => _queueName + ".retry";

    private static int ReadRetryCount(IDictionary<string, object?>? headers)
    {
        if (headers is null || !headers.TryGetValue(RetryCountHeader, out var value))
            return 0;

        return value switch
        {
            int count => count,
            long count => (int)count,
            short count => count,
            byte count => count,
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), out var parsed) => parsed,
            string text when int.TryParse(text, out var parsed) => parsed,
            _ => 0
        };
    }

    private static Dictionary<string, object?> BuildRetryHeaders(
        IDictionary<string, object?>? headers,
        int retryCount)
    {
        var result = headers is null
            ? new Dictionary<string, object?>()
            : new Dictionary<string, object?>(headers);
        result[RetryCountHeader] = retryCount;
        return result;
    }
}
