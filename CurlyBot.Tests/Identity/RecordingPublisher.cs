using CurlyBot.Messaging;

namespace CurlyBot.Tests.Identity;

public sealed class RecordingPublisher : IIntegrationEventPublisher
{
    private readonly List<(string RoutingKey, object Event)> _published = new();

    public IReadOnlyList<(string RoutingKey, object Event)> Published => _published;

    public Task PublishAsync<TEvent>(
        string routingKey,
        TEvent integrationEvent,
        CancellationToken cancellationToken = default)
        where TEvent : class
    {
        _published.Add((routingKey, integrationEvent));
        return Task.CompletedTask;
    }

    public IReadOnlyList<(string RoutingKey, TEvent Event)> OfTypeWithKey<TEvent>()
        where TEvent : class
        => _published
            .Where(x => x.Event is TEvent)
            .Select(x => (x.RoutingKey, (TEvent)x.Event))
            .ToList();

    public IReadOnlyList<TEvent> OfType<TEvent>()
        where TEvent : class
        => _published
            .Select(x => x.Event)
            .OfType<TEvent>()
            .ToList();
}
