using CurlyBot.Clients;
using CurlyBot.Contracts.Messaging;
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

public sealed class TelegramCommandDialogHandlerTests
{
    private const long ChatId = 500;
    private const long UserId = 7;

    private sealed class Harness
    {
        public FakeTelegramBotClient Bot { get; } = new();
        public FakeHttpMessageHandler Http { get; }
        public CommandDialogState Dialogs { get; } = new();
        public CapturePublisher Publisher { get; } = new();
        public TelegramActionClient Actions { get; }
        public TelegramCommandDialogHandler Handler { get; }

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
            Actions = new TelegramActionClient(Publisher, NullLogger<TelegramActionClient>.Instance);
            Publisher.OnPublish = async (_, integrationEvent) =>
            {
                if (integrationEvent is DiscordActionRequested request)
                {
                    await Actions.HandleAsync(
                        new DiscordActionCompleted(
                            request.RequestId,
                            request.SourcePlatform,
                            request.SourceExternalId,
                            true,
                            "Готово",
                            DateTimeOffset.UtcNow),
                        CancellationToken.None);
                }
            };
            var mediaCommands = new TelegramMediaCommandHandler(
                Actions,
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

            Handler = new TelegramCommandDialogHandler(
                Bot,
                identity,
                Dialogs,
                commands,
                sender,
                NullLogger<TelegramCommandDialogHandler>.Instance);
        }

        public Message UserMessage(string text) => new()
        {
            Id = 11,
            Chat = new Chat { Id = ChatId, Type = ChatType.Private },
            From = new User { Id = UserId, FirstName = "Тест", Username = "tester" },
            Text = text,
            Date = DateTime.UtcNow
        };

        public CallbackQuery Callback(int messageId, string data) => new()
        {
            Id = "cb-" + Guid.NewGuid().ToString("N"),
            From = new User { Id = UserId, FirstName = "Тест", Username = "tester" },
            Data = data,
            Message = new Message
            {
                Id = messageId,
                Chat = new Chat { Id = ChatId, Type = ChatType.Private },
                Date = DateTime.UtcNow
            }
        };

        public DiscordActionRequested SingleActionRequest()
            => Assert.Single(Publisher.Published.Select(x => x.Event).OfType<DiscordActionRequested>());
    }

    private sealed class NoopPublisher : IIntegrationEventPublisher
    {
        public Task PublishAsync<TEvent>(string routingKey, TEvent integrationEvent, CancellationToken cancellationToken = default)
            where TEvent : class
            => Task.CompletedTask;
    }

    private sealed class CapturePublisher : IIntegrationEventPublisher
    {
        public List<(string RoutingKey, object? Event)> Published { get; } = new();

        public Func<string, object?, Task>? OnPublish { get; set; }

        public async Task PublishAsync<TEvent>(
            string routingKey,
            TEvent integrationEvent,
            CancellationToken cancellationToken = default)
            where TEvent : class
        {
            Published.Add((routingKey, integrationEvent));
            if (OnPublish is not null)
                await OnPublish(routingKey, integrationEvent);
        }
    }

    private static CommandDialogDraft Draft(Harness harness)
        => harness.Dialogs.Get(ChatId, UserId)!;

    [Theory]
    [InlineData("/play_this", true)]
    [InlineData("/play_clean", true)]
    [InlineData("/play_queue_remove", true)]
    [InlineData("/give_me_this", true)]
    [InlineData("/voice_record", true)]
    [InlineData("/voice-record", true)]
    [InlineData("/voice_train_status", true)]
    [InlineData("/linkme", true)]
    [InlineData("/linkstatus", true)]
    [InlineData("/play_this https://youtu.be/abc", false)]
    [InlineData("/play_clean true", false)]
    [InlineData("/play_pause", false)]
    [InlineData("/talk", false)]
    [InlineData("привет", false)]
    public void TryMatchStart_RecognizesBareCommandsWithDialog(string text, bool expected)
        => Assert.Equal(expected, TelegramCommandDialogHandler.TryMatchStart(text, out _));

    [Fact]
    public void Catalog_BuildsArgumentsForCommands()
    {
        Assert.True(TelegramCommandDialogCatalog.TryGet("/play_this", out var playThis));
        Assert.Equal(
            "https://youtu.be/abc random_play=false play_now=true play_next=false main_user=discord:7",
            playThis.BuildArguments(new Dictionary<string, string?>
            {
                ["link"] = "https://youtu.be/abc",
                ["random_play"] = "false",
                ["play_now"] = "true",
                ["play_next"] = "false",
                ["main_user"] = "discord:7"
            }));

        Assert.True(TelegramCommandDialogCatalog.TryGet("/give_me_this", out var giveMeThis));
        var giveMeThisArgs = giveMeThis.BuildArguments(new Dictionary<string, string?>
        {
            ["link"] = "https://youtu.be/abc",
            ["format"] = "mp4",
            ["items"] = "1, 3-5",
            ["merge"] = "true",
            ["archive"] = "true",
            ["archive_format"] = "tar_gz"
        });
        var (parsed, error) = TelegramGiveMeThisParser.Parse(giveMeThisArgs);
        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal("mp4", parsed!.Format);
        Assert.Equal("1,3-5", parsed.Items);
        Assert.True(parsed.Merge);
        Assert.True(parsed.Archive);
        Assert.Equal("tar_gz", parsed.ArchiveFormat);

        Assert.True(TelegramCommandDialogCatalog.TryGet("/voice_record", out var voiceRecord));
        Assert.Equal(
            "start - 30",
            voiceRecord.BuildArguments(new Dictionary<string, string?>
            {
                ["action"] = "start",
                ["duration_seconds"] = "30"
            }));
        Assert.Equal(
            "stop",
            voiceRecord.BuildArguments(new Dictionary<string, string?>
            {
                ["action"] = "stop",
                ["record_user"] = "discord:7",
                ["duration_seconds"] = "30"
            }));

        Assert.True(TelegramCommandDialogCatalog.TryGet("/voice_train", out var voiceTrain));
        Assert.Equal(
            "discord:7 my_voice 5",
            voiceTrain.BuildArguments(new Dictionary<string, string?>
            {
                ["user"] = "discord:7",
                ["voice_name"] = "my_voice",
                ["epochs"] = "5"
            }));
    }

    [Fact]
    public async Task StartAsync_PlayThis_ShowsMenuWithButtonsAndDefaults()
    {
        var harness = new Harness();

        await harness.Handler.StartAsync(harness.UserMessage("/play_this"), CancellationToken.None);

        var sent = Assert.Single(harness.Bot.RequestsOfType<SendMessageRequest>());
        Assert.Contains("Воспроизвести ссылку", sent.Text);
        var callbacks = Assert.IsType<InlineKeyboardMarkup>(sent.ReplyMarkup)
            .InlineKeyboard
            .SelectMany(row => row)
            .Select(button => button.CallbackData)
            .ToArray();
        Assert.Contains("cmd:f:link", callbacks);
        Assert.Contains("cmd:f:random_play", callbacks);
        Assert.Contains("cmd:f:main_user", callbacks);
        Assert.Contains("cmd:s", callbacks);
        Assert.Contains("cmd:x", callbacks);

        var draft = Draft(harness);
        Assert.Equal(CommandDialogStep.Menu, draft.Step);
        Assert.Equal("true", draft.Values["random_play"]);
        Assert.Equal("false", draft.Values["play_now"]);
        Assert.Equal("false", draft.Values["play_next"]);
        Assert.Equal(101, draft.MenuMessageId);
    }

    [Fact]
    public async Task PlayThisFlow_InputAndToggle_ExecutesCommand()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/play_this"), CancellationToken.None);
        var draft = Draft(harness);
        var menuId = draft.MenuMessageId;

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:f:link"), CancellationToken.None);
        Assert.Equal(CommandDialogStep.Input, draft.Step);
        await harness.Handler.HandleMessageAsync(harness.UserMessage("https://youtu.be/abc"), CancellationToken.None);
        Assert.Equal("https://youtu.be/abc", draft.Values["link"]);
        Assert.Equal(CommandDialogStep.Menu, draft.Step);

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:f:random_play"), CancellationToken.None);
        Assert.Equal("false", draft.Values["random_play"]);

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:s"), CancellationToken.None);

        var request = harness.SingleActionRequest();
        Assert.Equal("play_this", request.Command);
        Assert.Contains("link=https://youtu.be/abc", request.Arguments);
        Assert.Contains("random_play=false", request.Arguments);
        Assert.Contains("play_now=false", request.Arguments);
        Assert.Contains("play_next=false", request.Arguments);
        Assert.Null(harness.Dialogs.Get(ChatId, UserId));
    }

    [Fact]
    public async Task CallbackSend_WithoutRequiredField_ShowsHintAndKeepsDraft()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/play_this"), CancellationToken.None);
        var draft = Draft(harness);

        await harness.Handler.HandleCallbackAsync(harness.Callback(draft.MenuMessageId, "cmd:s"), CancellationToken.None);

        Assert.Contains("Ссылка", harness.Bot.LastRequest<AnswerCallbackQueryRequest>()!.Text);
        Assert.NotNull(harness.Dialogs.Get(ChatId, UserId));
        Assert.Empty(harness.Publisher.Published);
    }

    [Fact]
    public async Task CallbackCancel_RemovesDraftAndEditsMenu()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/play_clean"), CancellationToken.None);
        var draft = Draft(harness);

        await harness.Handler.HandleCallbackAsync(harness.Callback(draft.MenuMessageId, "cmd:x"), CancellationToken.None);

        Assert.Null(harness.Dialogs.Get(ChatId, UserId));
        Assert.Equal("Отменено.", harness.Bot.LastRequest<EditMessageTextRequest>()!.Text);
        Assert.Equal("Отменено.", harness.Bot.LastRequest<AnswerCallbackQueryRequest>()!.Text);
    }

    [Fact]
    public async Task CallbackStaleMenu_AnswersWithOutdatedHintAndKeepsDraft()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/play_clean"), CancellationToken.None);
        var draft = Draft(harness);

        var handled = await harness.Handler.HandleCallbackAsync(
            harness.Callback(draft.MenuMessageId + 10, "cmd:s"),
            CancellationToken.None);

        Assert.True(handled);
        Assert.Contains("устарело", harness.Bot.LastRequest<EditMessageTextRequest>()!.Text);
        Assert.Contains("устарело", harness.Bot.LastRequest<AnswerCallbackQueryRequest>()!.Text);
        Assert.NotNull(harness.Dialogs.Get(ChatId, UserId));
    }

    [Fact]
    public async Task DurationInput_InvalidAndValid_UpdatesDraft()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/play_queue_remove"), CancellationToken.None);
        var draft = Draft(harness);
        var menuId = draft.MenuMessageId;

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:f:index"), CancellationToken.None);
        await harness.Handler.HandleMessageAsync(harness.UserMessage("abc"), CancellationToken.None);
        Assert.Null(TelegramCommandDialogCatalog.Get(draft.Values, "index"));
        Assert.Equal(CommandDialogStep.Input, draft.Step);
        Assert.Contains("положительное целое", harness.Bot.LastRequest<EditMessageTextRequest>()!.Text);

        await harness.Handler.HandleMessageAsync(harness.UserMessage("2"), CancellationToken.None);
        Assert.Equal("2", draft.Values["index"]);
        Assert.Equal(CommandDialogStep.Menu, draft.Step);

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:s"), CancellationToken.None);
        var request = harness.SingleActionRequest();
        Assert.Equal("play_queue_remove", request.Command);
        Assert.Contains("index=2", request.Arguments);
    }

    [Fact]
    public async Task VoiceRecordFlow_ChoicesAndDurationWithoutUser_ExecutesCommand()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/voice_record"), CancellationToken.None);
        var draft = Draft(harness);
        var menuId = draft.MenuMessageId;

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:f:action"), CancellationToken.None);
        Assert.Equal(CommandDialogStep.Choices, draft.Step);
        var choiceCallbacks = Assert.IsType<InlineKeyboardMarkup>(
                harness.Bot.LastRequest<EditMessageTextRequest>()!.ReplyMarkup)
            .InlineKeyboard
            .SelectMany(row => row)
            .Select(button => button.CallbackData)
            .ToArray();
        Assert.Contains("cmd:o:action:0", choiceCallbacks);
        Assert.Contains("cmd:o:action:1", choiceCallbacks);

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:o:action:0"), CancellationToken.None);
        Assert.Equal("start", draft.Values["action"]);
        Assert.Equal(CommandDialogStep.Menu, draft.Step);

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:f:duration_seconds"), CancellationToken.None);
        await harness.Handler.HandleMessageAsync(harness.UserMessage("30"), CancellationToken.None);
        Assert.Equal("30", draft.Values["duration_seconds"]);

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:s"), CancellationToken.None);
        var request = harness.SingleActionRequest();
        Assert.Equal("voice-record", request.Command);
        Assert.Contains("action=start", request.Arguments);
        Assert.Contains("duration_seconds=30", request.Arguments);
        Assert.DoesNotContain("record_user=", request.Arguments);
    }

    [Fact]
    public async Task VoiceRecordStopAction_ExecutesStop()
    {
        var harness = new Harness();
        await harness.Handler.StartAsync(harness.UserMessage("/voice_record"), CancellationToken.None);
        var draft = Draft(harness);
        var menuId = draft.MenuMessageId;

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:f:action"), CancellationToken.None);
        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:o:action:1"), CancellationToken.None);
        Assert.Equal("stop", draft.Values["action"]);

        await harness.Handler.HandleCallbackAsync(harness.Callback(menuId, "cmd:s"), CancellationToken.None);
        var request = harness.SingleActionRequest();
        Assert.Equal("voice-record", request.Command);
        Assert.Equal("action=stop", request.Arguments);
    }

    [Fact]
    public async Task UserPicker_FiltersToPreferredPlatformAndPicksReference()
    {
        var harness = new Harness((request, _) =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/accounts/suggest")
            {
                return FakeHttpMessageHandler.Json(
                    """
                    [
                      {"platform":"telegram","externalId":"10","username":"tguser","displayName":"TG","linkGroupId":"g1","dmBlocked":false},
                      {"platform":"discord","externalId":"777","username":"dcuser","displayName":"DC","linkGroupId":"g1","dmBlocked":false},
                      {"platform":"telegram","externalId":"20","username":"onlytg","displayName":"Only","linkGroupId":null,"dmBlocked":false}
                    ]
                    """);
            }

            return FakeHttpMessageHandler.Json("[]");
        });
        await harness.Handler.StartAsync(harness.UserMessage("/voice_record"), CancellationToken.None);
        var draft = Draft(harness);

        await harness.Handler.HandleCallbackAsync(
            harness.Callback(draft.MenuMessageId, "cmd:f:record_user"),
            CancellationToken.None);

        Assert.Equal(CommandDialogStep.User, draft.Step);
        var option = Assert.Single(draft.UserOptions);
        Assert.Equal("discord:777", option.Reference);

        await harness.Handler.HandleCallbackAsync(
            harness.Callback(draft.MenuMessageId, "cmd:k:0"),
            CancellationToken.None);
        Assert.Equal("discord:777", draft.Values["record_user"]);
        Assert.False(string.IsNullOrWhiteSpace(draft.ValueLabels["record_user"]));
        Assert.Equal(CommandDialogStep.Menu, draft.Step);
    }

    [Fact]
    public async Task UserInput_LinkedPerson_SelectsDiscordReference()
    {
        var harness = new Harness((request, _) =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/accounts/find")
            {
                return FakeHttpMessageHandler.Json(
                    """
                    {"accounts":[
                      {"platform":"telegram","externalId":"10","username":"tguser","displayName":"TG","linkGroupId":"g1","dmBlocked":false},
                      {"platform":"discord","externalId":"777","username":"dcuser","displayName":"DC","linkGroupId":"g1","dmBlocked":false}
                    ],"ambiguous":false}
                    """);
            }

            return FakeHttpMessageHandler.Json("[]");
        });
        await harness.Handler.StartAsync(harness.UserMessage("/voice_train"), CancellationToken.None);
        var draft = Draft(harness);

        await harness.Handler.HandleCallbackAsync(
            harness.Callback(draft.MenuMessageId, "cmd:f:user"),
            CancellationToken.None);
        await harness.Handler.HandleMessageAsync(harness.UserMessage("@dcuser"), CancellationToken.None);

        Assert.Equal("discord:777", draft.Values["user"]);
        Assert.Equal(CommandDialogStep.Menu, draft.Step);
    }

    [Fact]
    public async Task LinkMeTargetPicker_OffersOnlyOtherPlatform()
    {
        var harness = new Harness((request, _) =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/accounts/suggest")
            {
                return FakeHttpMessageHandler.Json(
                    """
                    [
                      {"platform":"telegram","externalId":"20","username":"onlytg","displayName":"Only","linkGroupId":null,"dmBlocked":false},
                      {"platform":"discord","externalId":"777","username":"dcuser","displayName":"DC","linkGroupId":null,"dmBlocked":false}
                    ]
                    """);
            }

            return FakeHttpMessageHandler.Json("[]");
        });
        await harness.Handler.StartAsync(harness.UserMessage("/linkme"), CancellationToken.None);
        var draft = Draft(harness);

        await harness.Handler.HandleCallbackAsync(
            harness.Callback(draft.MenuMessageId, "cmd:f:target"),
            CancellationToken.None);

        var option = Assert.Single(draft.UserOptions);
        Assert.Equal("discord:777", option.Reference);
    }

    [Fact]
    public async Task CommandDialogState_ExpiresDraft()
    {
        var state = new CommandDialogState();
        var message = new Message
        {
            Id = 1,
            Chat = new Chat { Id = ChatId, Type = ChatType.Private },
            Date = DateTime.UtcNow
        };
        var draft = state.Start(ChatId, UserId, "/play_clean", message);
        draft.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);

        Assert.Null(state.Get(ChatId, UserId));
    }
}
