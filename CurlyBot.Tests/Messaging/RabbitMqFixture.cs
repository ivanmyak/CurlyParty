using CurlyBot.Messaging;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace CurlyBot.Tests.Messaging;

public sealed class RabbitMqFixture : IAsyncLifetime
{
    private const string UserName = "curlyparty";
    private const string Password = "curlyparty_dev";

    private readonly IContainer _container = new ContainerBuilder("rabbitmq:4-management")
        .WithPortBinding(5672, true)
        .WithEnvironment("RABBITMQ_DEFAULT_USER", UserName)
        .WithEnvironment("RABBITMQ_DEFAULT_PASS", Password)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server startup complete"))
        .Build();

    public RabbitMqOptions CreateOptions() => new()
    {
        Host = "localhost",
        Port = _container.GetMappedPublicPort(5672),
        UserName = UserName,
        Password = Password,
        VirtualHost = "/",
        ReconnectDelaySeconds = 1
    };

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[CollectionDefinition("RabbitMQ")]
public sealed class RabbitMqCollection : ICollectionFixture<RabbitMqFixture>
{
}
