using CurlyBot.Clients;
using CurlyBot.Contracts.Messaging;
using CurlyBot.Messaging;
using Microsoft.Extensions.Options;

namespace CurlyBot.Tests.Clients;

public sealed class SpeechClientTests
{
    private sealed class RecordingPublisher : IIntegrationEventPublisher
    {
        private readonly List<(string RoutingKey, object Event)> _published = new();

        public Func<string, object, Task>? OnPublish { get; set; }

        public IReadOnlyList<(string RoutingKey, object Event)> Published => _published;

        public async Task PublishAsync<TEvent>(
            string routingKey,
            TEvent integrationEvent,
            CancellationToken cancellationToken = default)
            where TEvent : class
        {
            _published.Add((routingKey, integrationEvent));
            if (OnPublish is not null)
                await OnPublish(routingKey, integrationEvent);
        }
    }

    [Fact]
    public async Task SynthesizeAsync_PublishesRequest_AndReturnsCompletedAudio()
    {
        var publisher = new RecordingPublisher();
        var client = new SpeechSynthesisClient(
            publisher,
            Options.Create(new SpeechClientOptions { ReplyQueue = "reply.test", TimeoutSeconds = 5 }),
            NullLogger<SpeechSynthesisClient>.Instance);

        publisher.OnPublish = async (_, integrationEvent) =>
        {
            var request = Assert.IsType<SpeechRequested>(integrationEvent);
            await client.HandleAsync(
                new SpeechCompleted(
                    request.RequestId,
                    Success: true,
                    WavPath: "/data/test.wav",
                    OggPath: "/data/test.ogg",
                    SizeBytes: 1234,
                    Error: null,
                    CompletedAt: DateTimeOffset.UtcNow),
                CancellationToken.None);
        };

        var result = await client.SynthesizeAsync("Привет мир", "irina");

        Assert.Equal("/data/test.wav", result.WavPath);
        Assert.Equal("/data/test.ogg", result.OggPath);
        Assert.Equal(1234, result.SizeBytes);

        var published = Assert.Single(publisher.Published);
        Assert.Equal(RabbitTopology.SpeechRequestRoutingKey, published.RoutingKey);
        var requested = Assert.IsType<SpeechRequested>(published.Event);
        Assert.NotEqual(Guid.Empty, requested.RequestId);
        Assert.Equal("Привет мир", requested.Text);
        Assert.Equal("irina", requested.Voice);
        Assert.Equal("reply.test", requested.ReplyTo);
    }

    [Fact]
    public async Task SynthesizeAsync_CompletedWithError_ThrowsSpeechSynthesisException()
    {
        var publisher = new RecordingPublisher();
        var client = new SpeechSynthesisClient(
            publisher,
            Options.Create(new SpeechClientOptions { ReplyQueue = "reply.test", TimeoutSeconds = 5 }),
            NullLogger<SpeechSynthesisClient>.Instance);

        publisher.OnPublish = async (_, integrationEvent) =>
        {
            var request = Assert.IsType<SpeechRequested>(integrationEvent);
            await client.HandleAsync(
                new SpeechCompleted(
                    request.RequestId,
                    Success: false,
                    WavPath: null,
                    OggPath: null,
                    SizeBytes: 0,
                    Error: "piper упал",
                    CompletedAt: DateTimeOffset.UtcNow),
                CancellationToken.None);
        };

        var ex = await Assert.ThrowsAsync<SpeechSynthesisException>(() =>
            client.SynthesizeAsync("Привет"));

        Assert.Contains("piper упал", ex.Message);
    }

    [Fact]
    public async Task SynthesizeAsync_NoResponse_ThrowsTimeoutException()
    {
        var publisher = new RecordingPublisher();
        var client = new SpeechSynthesisClient(
            publisher,
            Options.Create(new SpeechClientOptions { ReplyQueue = "reply.test", TimeoutSeconds = 0 }),
            NullLogger<SpeechSynthesisClient>.Instance);

        await Assert.ThrowsAsync<TimeoutException>(() => client.SynthesizeAsync("Привет"));
        Assert.Single(publisher.Published);
    }

    [Fact]
    public async Task HandleAsync_UnknownRequest_IsIgnored()
    {
        var client = new SpeechSynthesisClient(
            new RecordingPublisher(),
            Options.Create(new SpeechClientOptions { ReplyQueue = "reply.test" }),
            NullLogger<SpeechSynthesisClient>.Instance);

        await client.HandleAsync(
            new SpeechCompleted(
                Guid.NewGuid(),
                Success: true,
                WavPath: "/data/unknown.wav",
                OggPath: null,
                SizeBytes: 10,
                Error: null,
                CompletedAt: DateTimeOffset.UtcNow),
            CancellationToken.None);
    }

    [Fact]
    public void Constructor_WithoutReplyQueue_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new SpeechSynthesisClient(
                new RecordingPublisher(),
                Options.Create(new SpeechClientOptions { ReplyQueue = " " }),
                NullLogger<SpeechSynthesisClient>.Instance));
    }

    [Fact]
    public async Task DeliverAsync_PublishesDeliveryToNormalizedPlatformQueue()
    {
        var publisher = new RecordingPublisher();
        var client = new CrossPlatformDeliveryClient(publisher);

        await client.DeliverAsync(
            "Discord",
            "d-42",
            "Петя",
            "Иван",
            "привет от Ивана",
            new SpeechSynthesisResult("/data/voice.wav", "/data/voice.ogg", 2048));

        var published = Assert.Single(publisher.Published);
        Assert.Equal("delivery.discord", published.RoutingKey);
        var delivery = Assert.IsType<SpeechDeliveryRequested>(published.Event);
        Assert.NotEqual(Guid.Empty, delivery.DeliveryId);
        Assert.Equal("Discord", delivery.TargetPlatform);
        Assert.Equal("d-42", delivery.TargetExternalId);
        Assert.Equal("Петя", delivery.TargetDisplayName);
        Assert.Equal("Иван", delivery.SourceDisplayName);
        Assert.Equal("привет от Ивана", delivery.NotificationText);
        Assert.Equal("/data/voice.wav", delivery.WavPath);
        Assert.Equal("/data/voice.ogg", delivery.OggPath);
    }
}
