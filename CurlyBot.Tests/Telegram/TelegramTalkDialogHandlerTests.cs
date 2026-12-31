using System.Net;
using CurlyBot.Clients;
using CurlyBot.Contracts.Models;
using CurlyBot.Messaging;
using CurlyBot.TelegramBot.Options;
using CurlyBot.TelegramBot.Services;
using CurlyBot.Tests.Fakes;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace CurlyBot.Tests.Telegram;

public sealed class TelegramTalkDialogHandlerTests
{
    private const long ChatId = 500;
    private const long UserId = 7;

    private sealed class Harness
    {
        public FakeTelegramBotClient Bot { get; } = new();
        public FakeHttpMessageHandler Http { get; }
        public TalkDialogState Dialogs { get; } = new();
        public TelegramTalkDialogHandler Handler { get; }

        public Harness(Func<HttpRequestMessage, string?, HttpResponseMessage>? responder = null)
        {
            Http = new FakeHttpMessageHandler(responder ?? ((request, _) =>
            {
                if (request.RequestUri?.AbsolutePath == "/api/accounts/find")
                    return FakeHttpMessageHandler.Json("""{"accounts":[],"ambiguous":false}""");
                return FakeHttpMessageHandler.Json("[]");
            }));

            var identity = new IdentityServiceClient(
                new HttpClient(Http) { BaseAddress = new Uri("http://identity/") },
                NullLogger<IdentityServiceClient>.Instance);
            var sender = new TelegramSender(Bot, identity, NullLogger<TelegramSender>.Instance);
            var speech = new SpeechSynthesisClient(
                new NoopPublisher(),
                Options.Create(new SpeechClientOptions { ReplyQueue = "reply", TimeoutSeconds = 1 }),
                NullLogger<SpeechSynthesisClient>.Instance);
            var delivery = new CrossPlatformDeliveryClient(new NoopPublisher());
            var options = Options.Create(new TelegramOptions { MaxTextLength = 20 });
            var voices = new CurlyBot.Contracts.Tts.TtsVoiceCatalog();
            var configuration = new Microsoft.Extensions.Configuration.ConfigurationManager();
            var media = new CurlyBot.Clients.Media.GiveMeThisService(
                configuration,
                new CurlyBot.Clients.Media.YouTubeMusicResolver(
                    configuration,
                    NullLogger<CurlyBot.Clients.Media.YouTubeMusicResolver>.Instance),
                new CurlyBot.Clients.Media.YandexMusicResolver(
                    configuration,
                    NullLogger<CurlyBot.Clients.Media.YandexMusicResolver>.Instance),
                NullLogger<CurlyBot.Clients.Media.GiveMeThisService>.Instance);
            var actions = new TelegramActionClient(new NoopPublisher(), NullLogger<TelegramActionClient>.Instance);
            var mediaCommands = new TelegramMediaCommandHandler(
                actions,
                new TelegramGiveMeThisService(
                    media,
                    Bot,
                    NullLogger<TelegramGiveMeThisService>.Instance),
                sender,
                NullLogger<TelegramMediaCommandHandler>.Instance);
            var commands = new TelegramCommandHandler(
                Bot,
                identity,
                speech,
                delivery,
                sender,
                mediaCommands,
                options,
                voices,
                NullLogger<TelegramCommandHandler>.Instance);

            Handler = new TelegramTalkDialogHandler(
                Bot,
                identity,
                Dialogs,
                commands,
                sender,
                options,
                voices,
                NullLogger<TelegramTalkDialogHandler>.Instance);
        }

        public Message UserMessage(string text) => new()
        {
            Id = 11,
            Chat = new Chat { Id = ChatId, Type = ChatType.Private },
            From = new User { Id = UserId, FirstName = "Тест", Username = "tester" },
            Text = text,
            Date = DateTime.UtcNow
        };

        public CallbackQuery Callback(string data)
        {
            return new CallbackQuery
            {
                Id = "cb-1",
                From = new User { Id = UserId, FirstName = "Тест", Username = "tester" },
                Data = data,
                Message = new Message
                {
                    Id = 101,
                    Chat = new Chat { Id = ChatId, Type = ChatType.Private },
                    Date = DateTime.UtcNow
                }
            };
        }
    }

    private sealed class NoopPublisher : IIntegrationEventPublisher
    {
        public Task PublishAsync<TEvent>(string routingKey, TEvent integrationEvent, CancellationToken cancellationToken = default)
            where TEvent : class
            => Task.CompletedTask;
    }

    [Theory]
    [InlineData("/talk", true)]
    [InlineData("/talk@curly_bot", true)]
    [InlineData("  /talk  ", true)]
    [InlineData("/talk привет", false)]
    [InlineData("/talk@curly_bot привет", false)]
    [InlineData("/talkme", false)]
    [InlineData("привет", false)]
    public void IsBareTalkCommand_RecognizesBareTalk(string text, bool expected)
        => Assert.Equal(expected, TelegramTalkDialogHandler.IsBareTalkCommand(text));

    [Fact]
    public async Task StartAsync_SendsMenuWithButtonsAndStoresDraft()
    {
        var harness = new Harness();

        await harness.Handler.StartAsync(harness.UserMessage("/talk"), CancellationToken.None);

        var sent = Assert.Single(harness.Bot.RequestsOfType<SendMessageRequest>());
        Assert.Contains("Озвучить текст", sent.Text);
        var keyboard = Assert.IsType<InlineKeyboardMarkup>(sent.ReplyMarkup);
        var callbacks = keyboard.InlineKeyboard
            .SelectMany(row => row)
            .Select(button => button.CallbackData)
            .ToArray();
        Assert.Contains("talk:field:text", callbacks);
        Assert.Contains("talk:field:target", callbacks);
        Assert.Contains("talk:field:voice", callbacks);
        Assert.Contains("talk:toggle:personal", callbacks);
        Assert.Contains("talk:toggle:current", callbacks);
        Assert.Contains("talk:send", callbacks);
        Assert.Contains("talk:cancel", callbacks);

        var draft = harness.Dialogs.Get(ChatId, UserId);
        Assert.NotNull(draft);
        Assert.Equal(101, draft.MenuMessageId);
    }

    [Fact]
    public async Task HandleMessageAsync_NoDraft_ReturnsFalse()
    {
        var harness = new Harness();

        var handled = await harness.Handler.HandleMessageAsync(harness.UserMessage("привет"), CancellationToken.None);

        Assert.False(handled);
        Assert.Empty(harness.Bot.Requests);
    }

    [Fact]
    public async Task CallbackFieldText_ThenText_UpdatesDraftAndMenu()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/talk"), CancellationToken.None);

        Assert.True(await harness.Handler.HandleCallbackAsync(harness.Callback("talk:field:text"), CancellationToken.None));
        Assert.Equal(TalkDialogStep.Text, harness.Dialogs.Get(ChatId, UserId)!.Step);

        Assert.True(await harness.Handler.HandleMessageAsync(harness.UserMessage("привет"), CancellationToken.None));
        var draft = harness.Dialogs.Get(ChatId, UserId)!;
        Assert.Equal("привет", draft.Text);
        Assert.Equal(TalkDialogStep.Menu, draft.Step);
        Assert.Contains("привет", harness.Bot.LastRequest<EditMessageTextRequest>()!.Text);
    }

    [Fact]
    public async Task HandleMessageAsync_EmptyAndTooLongText_ShowHint()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/talk"), CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(harness.Callback("talk:field:text"), CancellationToken.None);

        await harness.Handler.HandleMessageAsync(harness.UserMessage("   "), CancellationToken.None);
        var draft = harness.Dialogs.Get(ChatId, UserId)!;
        Assert.Null(draft.Text);
        Assert.Contains("пустой", harness.Bot.LastRequest<EditMessageTextRequest>()!.Text);

        await harness.Handler.HandleMessageAsync(harness.UserMessage(new string('а', 30)), CancellationToken.None);
        Assert.Null(draft.Text);
        var tooLong = harness.Bot.LastRequest<EditMessageTextRequest>()!.Text;
        Assert.Contains("слишком длинный", tooLong);
        Assert.Contains("20", tooLong);
    }

    [Fact]
    public async Task Callbacks_ToggleFlagsAndPickVoice()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/talk"), CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(harness.Callback("talk:toggle:personal"), CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(harness.Callback("talk:toggle:current"), CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(harness.Callback("talk:field:voice"), CancellationToken.None);

        var draft = harness.Dialogs.Get(ChatId, UserId)!;
        Assert.True(draft.Personal);
        Assert.False(draft.CurrentOnly);
        var voiceMenu = harness.Bot.LastRequest<EditMessageTextRequest>()!;
        var voiceCallbacks = Assert.IsType<InlineKeyboardMarkup>(voiceMenu.ReplyMarkup)
            .InlineKeyboard
            .SelectMany(row => row)
            .Select(button => button.CallbackData)
            .ToArray();
        Assert.Contains("talk:voice:denis", voiceCallbacks);
        Assert.Contains("talk:voice:irina", voiceCallbacks);

        await harness.Handler.HandleCallbackAsync(harness.Callback("talk:voice:irina"), CancellationToken.None);
        Assert.Equal("irina", draft.VoiceId);
        Assert.Contains("Ирина", harness.Bot.LastRequest<EditMessageTextRequest>()!.Text);
        Assert.Equal("Голос: Ирина", harness.Bot.LastRequest<AnswerCallbackQueryRequest>()!.Text);
    }

    [Fact]
    public async Task CallbackSend_WithoutText_AnswersAndKeepsDraft()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/talk"), CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(harness.Callback("talk:send"), CancellationToken.None);

        Assert.Contains("укажите текст", harness.Bot.LastRequest<AnswerCallbackQueryRequest>()!.Text);
        Assert.NotNull(harness.Dialogs.Get(ChatId, UserId));
        Assert.Empty(harness.Bot.RequestsOfType<EditMessageTextRequest>());
    }

    [Fact]
    public async Task CallbackCancel_RemovesDraftAndEditsMenu()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/talk"), CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(harness.Callback("talk:cancel"), CancellationToken.None);

        Assert.Null(harness.Dialogs.Get(ChatId, UserId));
        Assert.Equal("Отменено.", harness.Bot.LastRequest<EditMessageTextRequest>()!.Text);
        Assert.Equal("Отменено.", harness.Bot.LastRequest<AnswerCallbackQueryRequest>()!.Text);
    }

    [Fact]
    public async Task CallbackStaleDraft_AnswersWithRestartHint()
    {
        var harness = new Harness();

        var handled = await harness.Handler.HandleCallbackAsync(harness.Callback("talk:send"), CancellationToken.None);

        Assert.True(handled);
        Assert.Contains("/talk", harness.Bot.LastRequest<EditMessageTextRequest>()!.Text);
        Assert.Contains("/talk", harness.Bot.LastRequest<AnswerCallbackQueryRequest>()!.Text);
    }

    [Fact]
    public async Task CallbackForeignPrefix_ReturnsFalse()
    {
        var harness = new Harness();
        var callback = harness.Callback("link:accept:1");

        Assert.False(await harness.Handler.HandleCallbackAsync(callback, CancellationToken.None));
    }

    [Fact]
    public async Task TargetInput_SingleMatch_SelectsTarget()
    {
        var harness = new Harness((request, _) =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/accounts/find")
            {
                return FakeHttpMessageHandler.Json(
                    """{"accounts":[{"platform":"telegram","externalId":"42","username":"alice","displayName":"Алиса","linkGroupId":null,"dmBlocked":false}],"ambiguous":false}""");
            }

            return FakeHttpMessageHandler.Json("[]");
        });
        await harness.Handler.StartAsync(harness.UserMessage("/talk"), CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(harness.Callback("talk:field:target"), CancellationToken.None);

        await harness.Handler.HandleMessageAsync(harness.UserMessage("@alice"), CancellationToken.None);

        var draft = harness.Dialogs.Get(ChatId, UserId)!;
        Assert.Equal("telegram:42", draft.TargetQuery);
        Assert.Contains("Алиса", draft.TargetName);
        Assert.Contains("Алиса", harness.Bot.LastRequest<EditMessageTextRequest>()!.Text);
    }

    [Fact]
    public async Task TargetInput_NobodyFound_ShowsHintAndSuggestionList()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/talk"), CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(harness.Callback("talk:field:target"), CancellationToken.None);

        await harness.Handler.HandleMessageAsync(harness.UserMessage("@nobody"), CancellationToken.None);

        var draft = harness.Dialogs.Get(ChatId, UserId)!;
        Assert.Null(draft.TargetQuery);
        Assert.Contains("не найден", harness.Bot.LastRequest<EditMessageTextRequest>()!.Text);
    }

    [Fact]
    public async Task CallbackPick_Target_SelectsAccount()
    {
        var harness = new Harness((request, _) =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/accounts/find")
            {
                return FakeHttpMessageHandler.Json(
                    """{"accounts":[{"platform":"telegram","externalId":"42","username":"alice","displayName":"Алиса","linkGroupId":null,"dmBlocked":false}],"ambiguous":false}""");
            }

            return FakeHttpMessageHandler.Json("[]");
        });
        await harness.Handler.StartAsync(harness.UserMessage("/talk"), CancellationToken.None);

        await harness.Handler.HandleCallbackAsync(harness.Callback("talk:pick:telegram:42"), CancellationToken.None);

        var draft = harness.Dialogs.Get(ChatId, UserId)!;
        Assert.Equal("telegram:42", draft.TargetQuery);
        Assert.Null(harness.Bot.LastRequest<AnswerCallbackQueryRequest>()!.Text);
    }

    [Fact]
    public async Task TalkDialogState_ExpiresDraft()
    {
        var state = new TalkDialogState();
        var message = new Message
        {
            Id = 1,
            Chat = new Chat { Id = ChatId, Type = ChatType.Private },
            Date = DateTime.UtcNow
        };
        var draft = state.Start(ChatId, UserId, message);
        draft.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);

        Assert.Null(state.Get(ChatId, UserId));
    }
}
