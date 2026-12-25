using System.Net;
using CurlyBot.Clients;
using CurlyBot.Contracts.Models;
using CurlyBot.TelegramBot.Services;
using CurlyBot.Tests.Fakes;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Requests;

namespace CurlyBot.Tests.Telegram;

public sealed class TelegramSenderTests
{
    private static (TelegramSender Sender, FakeTelegramBotClient Bot, FakeHttpMessageHandler Http) Create()
    {
        var bot = new FakeTelegramBotClient();
        var http = new FakeHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));
        var identity = new IdentityServiceClient(
            new HttpClient(http) { BaseAddress = new Uri("http://identity/") },
            NullLogger<IdentityServiceClient>.Instance);
        var sender = new TelegramSender(bot, identity, NullLogger<TelegramSender>.Instance);
        return (sender, bot, http);
    }

    [Theory]
    [InlineData(403, "Forbidden: bot was blocked by the user", true)]
    [InlineData(403, "Forbidden: bot can't initiate conversation with a user", true)]
    [InlineData(400, "Bad Request: chat not found", true)]
    [InlineData(400, "Bad Request: message is too long", false)]
    [InlineData(429, "Too Many Requests", false)]
    public void IsUnreachable_ClassifiesApiErrors(int errorCode, string message, bool expected)
    {
        var ex = new ApiRequestException(message, errorCode);

        Assert.Equal(expected, TelegramSender.IsUnreachable(ex));
    }

    [Fact]
    public async Task TrySendTextAsync_OnSuccess_TouchesContact()
    {
        var (sender, bot, http) = Create();

        var sent = await sender.TrySendTextAsync(42, "привет");

        Assert.True(sent);
        var request = Assert.Single(bot.RequestsOfType<SendMessageRequest>());
        Assert.Equal("привет", request.Text);
        Assert.Equal(42, request.ChatId?.Identifier);
        var touch = Assert.Single(http.Requests);
        Assert.Equal("/api/accounts/touch", touch.Path);
        Assert.Contains("telegram", touch.Body);
    }

    [Fact]
    public async Task TrySendTextMessageAsync_Blocked_MarksBlockedAndReturnsNull()
    {
        var (sender, bot, http) = Create();
        bot.ExceptionFactory = _ => new ApiRequestException("Forbidden: bot was blocked by the user", 403);

        var result = await sender.TrySendTextMessageAsync(42, "привет");

        Assert.Null(result);
        var request = Assert.Single(http.Requests);
        Assert.Equal("/api/accounts/blocked", request.Path);
        Assert.Contains("\"blocked\":true", request.Body);
    }

    [Fact]
    public async Task TrySendTextMessageAsync_ChatNotFound_DoesNotMarkBlocked()
    {
        var (sender, bot, http) = Create();
        bot.ExceptionFactory = _ => new ApiRequestException("Bad Request: chat not found", 400);

        var result = await sender.TrySendTextMessageAsync(42, "привет");

        Assert.Null(result);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task TrySendTextAsync_NonUnreachableError_Propagates()
    {
        var (sender, bot, _) = Create();
        bot.ExceptionFactory = _ => new ApiRequestException("Bad Request: message is too long", 400);

        await Assert.ThrowsAsync<ApiRequestException>(() => sender.TrySendTextAsync(42, "привет"));
    }

    [Fact]
    public async Task TrySendVoiceAsync_MissingFile_Throws()
    {
        var (sender, _, _) = Create();
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.wav");

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            sender.TrySendVoiceAsync(42, missing, null, null));
    }

    [Fact]
    public async Task TrySendVoiceAsync_ExistingFile_SendsVoiceAndTouches()
    {
        var (sender, bot, http) = Create();
        var path = Path.Combine(Path.GetTempPath(), $"curly-{Guid.NewGuid():N}.ogg");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3 });
        try
        {
            var sent = await sender.TrySendVoiceAsync(42, path + ".wav", path, new string('x', 1200));

            Assert.True(sent);
            var request = Assert.Single(bot.RequestsOfType<SendVoiceRequest>());
            Assert.Equal(42, request.ChatId?.Identifier);
            Assert.NotNull(request.Caption);
            Assert.Equal(1000, request.Caption!.Length);
            Assert.Equal("/api/accounts/touch", Assert.Single(http.Requests).Path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task EnsureAccountAsync_UsesUsernameOrIdAndDisplayName()
    {
        var http = new FakeHttpMessageHandler((_, _) => FakeHttpMessageHandler.Json(
            """{"platform":"telegram","externalId":"7","username":"tester","displayName":"Тест","linkGroupId":null,"dmBlocked":false}"""));
        var identity = new IdentityServiceClient(
            new HttpClient(http) { BaseAddress = new Uri("http://identity/") },
            NullLogger<IdentityServiceClient>.Instance);
        var sender = new TelegramSender(new FakeTelegramBotClient(), identity, NullLogger<TelegramSender>.Instance);

        var account = await sender.EnsureAccountAsync(new User { Id = 7, FirstName = "Тест" }, CancellationToken.None);

        Assert.Equal("tester", account.Username);
        Assert.Equal("/api/accounts/upsert", Assert.Single(http.Requests).Path);
        Assert.Contains("\"username\":\"7\"", http.Requests[0].Body);
    }

    [Fact]
    public void ToPlatformUser_JoinsFirstAndLastName()
    {
        var (sender, _, _) = Create();

        var platformUser = sender.ToPlatformUser(new User { Id = 7, FirstName = "Иван", LastName = "Петров", Username = "ivan" });

        Assert.Equal(Platforms.Telegram, platformUser.Platform);
        Assert.Equal("7", platformUser.UserId);
        Assert.Equal("ivan", platformUser.Username);
        Assert.Equal("Иван Петров", platformUser.DisplayName);
    }
}
