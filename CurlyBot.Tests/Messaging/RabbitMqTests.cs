using System.Text;
using System.Text.Json;
using CurlyBot.Messaging;
using RabbitMQ.Client;

namespace CurlyBot.Tests.Messaging;

public sealed record TestIntegrationEvent(Guid Id, string Name, string? Note = null);

[Collection("RabbitMQ")]
public sealed class RabbitMqTests(RabbitMqFixture fixture)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Publisher_PublishesJsonToBoundQueue()
    {
        var options = fixture.CreateOptions();
        await using var connection = new RabbitMqConnection(
            Options.Create(options),
            NullLogger<RabbitMqConnection>.Instance);
        var publisher = new RabbitMqEventPublisher(
            connection,
            Options.Create(options),
            NullLogger<RabbitMqEventPublisher>.Instance);

        var routingKey = "test.publish." + Guid.NewGuid().ToString("N");
        var queue = "curlybot.tests.publish." + Guid.NewGuid().ToString("N");

        await using var channel = await connection.CreateChannelAsync();
        await DeclareExchangeAsync(channel, options.Exchange);
        await channel.QueueDeclareAsync(
            queue,
            durable: false,
            exclusive: true,
            autoDelete: true,
            arguments: null,
            passive: false,
            noWait: false);
        await channel.QueueBindAsync(queue, options.Exchange, routingKey, arguments: null, noWait: false);

        var expected = new TestIntegrationEvent(Guid.NewGuid(), "привет");
        await publisher.PublishAsync(routingKey, expected);

        var message = await GetMessageAsync(channel, queue, TimeSpan.FromSeconds(10));
        Assert.NotNull(message);
        Assert.Equal(routingKey, message.RoutingKey);
        Assert.Equal("application/json", message.BasicProperties.ContentType);
        Assert.Equal("utf-8", message.BasicProperties.ContentEncoding);
        Assert.Equal(nameof(TestIntegrationEvent), message.BasicProperties.Type);
        Assert.True(message.BasicProperties.Persistent);

        var json = Encoding.UTF8.GetString(message.Body.Span);
        using var document = JsonDocument.Parse(json);
        Assert.Equal("привет", document.RootElement.GetProperty("name").GetString());
        Assert.False(document.RootElement.TryGetProperty("note", out _));

        var actual = JsonSerializer.Deserialize<TestIntegrationEvent>(message.Body.Span, JsonOptions);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Consumer_HandlesValidEvent()
    {
        var options = fixture.CreateOptions();
        await using var connection = new RabbitMqConnection(
            Options.Create(options),
            NullLogger<RabbitMqConnection>.Instance);

        var routingKey = "test.handler." + Guid.NewGuid().ToString("N");
        var queue = "curlybot.tests.handler." + Guid.NewGuid().ToString("N");
        var handler = new RecordingHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IIntegrationEventHandler<TestIntegrationEvent>>(handler);
        await using var provider = services.BuildServiceProvider();

        var consumer = new RabbitMqConsumerService<TestIntegrationEvent>(
            connection,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(options),
            NullLogger<RabbitMqConsumerService<TestIntegrationEvent>>.Instance,
            queue,
            routingKey);

        await consumer.StartAsync(CancellationToken.None);
        try
        {
            await WaitForQueueAsync(connection, queue, TimeSpan.FromSeconds(15));

            var publisher = new RabbitMqEventPublisher(
                connection,
                Options.Create(options),
                NullLogger<RabbitMqEventPublisher>.Instance);
            var expected = new TestIntegrationEvent(Guid.NewGuid(), "доставлено");
            await publisher.PublishAsync(routingKey, expected);

            var actual = await handler.Received.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(expected, actual);
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }
    }

    [Fact]
    public async Task Consumer_RoutesFailedMessageToDeadLetterQueue()
    {
        var options = fixture.CreateOptions();
        options.MaxRetries = 0;
        await using var connection = new RabbitMqConnection(
            Options.Create(options),
            NullLogger<RabbitMqConnection>.Instance);

        var routingKey = "test.dlq." + Guid.NewGuid().ToString("N");
        var queue = "curlybot.tests.dlq." + Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddSingleton<IIntegrationEventHandler<TestIntegrationEvent>, FailingHandler>();
        await using var provider = services.BuildServiceProvider();

        var consumer = new RabbitMqConsumerService<TestIntegrationEvent>(
            connection,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(options),
            NullLogger<RabbitMqConsumerService<TestIntegrationEvent>>.Instance,
            queue,
            routingKey);

        await consumer.StartAsync(CancellationToken.None);
        try
        {
            await WaitForQueueAsync(connection, queue, TimeSpan.FromSeconds(15));
            await WaitForQueueAsync(connection, RabbitTopology.DeadLetterQueue, TimeSpan.FromSeconds(15));

            await using var channel = await connection.CreateChannelAsync();
            await channel.QueuePurgeAsync(RabbitTopology.DeadLetterQueue);

            var publisher = new RabbitMqEventPublisher(
                connection,
                Options.Create(options),
                NullLogger<RabbitMqEventPublisher>.Instance);
            var expected = new TestIntegrationEvent(Guid.NewGuid(), "в DLQ");
            await publisher.PublishAsync(routingKey, expected);

            var dead = await GetMessageAsync(channel, RabbitTopology.DeadLetterQueue, TimeSpan.FromSeconds(15));
            Assert.NotNull(dead);
            var actual = JsonSerializer.Deserialize<TestIntegrationEvent>(dead.Body.Span, JsonOptions);
            Assert.Equal(expected, actual);
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }
    }

    [Fact]
    public async Task Consumer_RetriesFailedMessageAndSucceeds()
    {
        var options = fixture.CreateOptions();
        options.MaxRetries = 2;
        options.RetryDelaySeconds = 1;
        await using var connection = new RabbitMqConnection(
            Options.Create(options),
            NullLogger<RabbitMqConnection>.Instance);

        var routingKey = "test.retry.ok." + Guid.NewGuid().ToString("N");
        var queue = "curlybot.tests.retry.ok." + Guid.NewGuid().ToString("N");
        var handler = new FlakyHandler(failuresBeforeSuccess: 1);
        var services = new ServiceCollection();
        services.AddSingleton<IIntegrationEventHandler<TestIntegrationEvent>>(handler);
        await using var provider = services.BuildServiceProvider();

        var consumer = new RabbitMqConsumerService<TestIntegrationEvent>(
            connection,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(options),
            NullLogger<RabbitMqConsumerService<TestIntegrationEvent>>.Instance,
            queue,
            routingKey);

        await consumer.StartAsync(CancellationToken.None);
        try
        {
            await WaitForQueueAsync(connection, queue, TimeSpan.FromSeconds(15));
            await WaitForQueueAsync(connection, RabbitTopology.DeadLetterQueue, TimeSpan.FromSeconds(15));
            await using var channel = await connection.CreateChannelAsync();
            await channel.QueuePurgeAsync(RabbitTopology.DeadLetterQueue);

            var publisher = new RabbitMqEventPublisher(
                connection,
                Options.Create(options),
                NullLogger<RabbitMqEventPublisher>.Instance);
            var expected = new TestIntegrationEvent(Guid.NewGuid(), "повтор");
            await publisher.PublishAsync(routingKey, expected);

            var actual = await handler.Succeeded.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(expected, actual);
            Assert.Equal(2, handler.Attempts);

            var dead = await GetMessageAsync(channel, RabbitTopology.DeadLetterQueue, TimeSpan.FromSeconds(1));
            Assert.Null(dead);
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }
    }

    [Fact]
    public async Task Consumer_ExhaustsRetriesThenDeadLetters()
    {
        var options = fixture.CreateOptions();
        options.MaxRetries = 2;
        options.RetryDelaySeconds = 1;
        await using var connection = new RabbitMqConnection(
            Options.Create(options),
            NullLogger<RabbitMqConnection>.Instance);

        var routingKey = "test.retry.dlq." + Guid.NewGuid().ToString("N");
        var queue = "curlybot.tests.retry.dlq." + Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddSingleton<IIntegrationEventHandler<TestIntegrationEvent>, FailingHandler>();
        await using var provider = services.BuildServiceProvider();

        var consumer = new RabbitMqConsumerService<TestIntegrationEvent>(
            connection,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(options),
            NullLogger<RabbitMqConsumerService<TestIntegrationEvent>>.Instance,
            queue,
            routingKey);

        await consumer.StartAsync(CancellationToken.None);
        try
        {
            await WaitForQueueAsync(connection, queue, TimeSpan.FromSeconds(15));
            await WaitForQueueAsync(connection, RabbitTopology.DeadLetterQueue, TimeSpan.FromSeconds(15));
            await using var channel = await connection.CreateChannelAsync();
            await channel.QueuePurgeAsync(RabbitTopology.DeadLetterQueue);

            var publisher = new RabbitMqEventPublisher(
                connection,
                Options.Create(options),
                NullLogger<RabbitMqEventPublisher>.Instance);
            var expected = new TestIntegrationEvent(Guid.NewGuid(), "после повторов");
            await publisher.PublishAsync(routingKey, expected);

            var dead = await GetMessageAsync(channel, RabbitTopology.DeadLetterQueue, TimeSpan.FromSeconds(20));
            Assert.NotNull(dead);
            var retryHeader = dead.BasicProperties.Headers?["x-retry-count"];
            var retryCount = retryHeader switch
            {
                int value => value,
                long value => (int)value,
                byte[] bytes => int.Parse(Encoding.UTF8.GetString(bytes)),
                string text => int.Parse(text),
                _ => int.TryParse(Convert.ToString(retryHeader), out var parsed) ? parsed : -1
            };
            Assert.Equal(2, retryCount);
            var actual = JsonSerializer.Deserialize<TestIntegrationEvent>(dead.Body.Span, JsonOptions);
            Assert.Equal(expected, actual);
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
            consumer.Dispose();
        }
    }

    private static Task DeclareExchangeAsync(IChannel channel, string exchange)
        => channel.ExchangeDeclareAsync(
            exchange,
            ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            arguments: null,
            passive: false,
            noWait: false);

    private static async Task WaitForQueueAsync(
        CurlyBot.Messaging.IRabbitMqConnection connection,
        string queue,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await using var channel = await connection.CreateChannelAsync();
                await channel.QueueDeclarePassiveAsync(queue);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Очередь {queue} не появилась за {timeout}.");
    }

    private static async Task<BasicGetResult?> GetMessageAsync(IChannel channel, string queue, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var message = await channel.BasicGetAsync(queue, autoAck: true);
            if (message is not null)
                return message;

            await Task.Delay(50);
        }

        return null;
    }

    private sealed class RecordingHandler : IIntegrationEventHandler<TestIntegrationEvent>
    {
        private readonly TaskCompletionSource<TestIntegrationEvent> _received =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TestIntegrationEvent> Received => _received.Task;

        public Task HandleAsync(TestIntegrationEvent integrationEvent, CancellationToken cancellationToken)
        {
            _received.TrySetResult(integrationEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingHandler : IIntegrationEventHandler<TestIntegrationEvent>
    {
        public Task HandleAsync(TestIntegrationEvent integrationEvent, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Тестовая ошибка обработчика");
    }

    private sealed class FlakyHandler(int failuresBeforeSuccess) : IIntegrationEventHandler<TestIntegrationEvent>
    {
        private int _attempts;
        private readonly TaskCompletionSource<TestIntegrationEvent> _succeeded =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Attempts => Volatile.Read(ref _attempts);

        public Task<TestIntegrationEvent> Succeeded => _succeeded.Task;

        public Task HandleAsync(TestIntegrationEvent integrationEvent, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt <= failuresBeforeSuccess)
                throw new InvalidOperationException("Временная ошибка обработчика");

            _succeeded.TrySetResult(integrationEvent);
            return Task.CompletedTask;
        }
    }
}
