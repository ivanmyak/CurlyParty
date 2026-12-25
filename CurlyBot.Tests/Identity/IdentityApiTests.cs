using System.Net;
using System.Net.Http.Json;
using CurlyBot.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CurlyBot.Tests.Identity;

[Collection("Identity")]
public sealed class IdentityApiTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IdentityApiFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        Environment.SetEnvironmentVariable("IdentityService__ApiKey", "test-internal-key");
        _factory = new IdentityApiFactory();
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Add("X-Api-Key", "test-internal-key");
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        Environment.SetEnvironmentVariable("IdentityService__ApiKey", null);
    }

    private sealed class IdentityApiFactory : WebApplicationFactory<IdentityApiMarker>
    {
        public RecordingPublisher Publisher { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IIntegrationEventPublisher>();
                services.AddSingleton<IIntegrationEventPublisher>(Publisher);
            });
        }
    }

    private async Task<AccountDto> UpsertAsync(
        string platform,
        string externalId,
        string username,
        string displayName)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/accounts/upsert",
            new UpsertAccountRequest(platform, externalId, username, displayName));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AccountDto>())!;
    }

    [Fact]
    public async Task Health_ReturnsOk()
    {
        var response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"ok\"", body);
        Assert.Contains("identity", body);
    }

    [Fact]
    public async Task Api_RequiresMatchingApiKey_ButHealthIsOpen()
    {
        _client.DefaultRequestHeaders.Remove("X-Api-Key");

        var health = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var missing = await _client.GetAsync("/api/accounts/suggest?query=");
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);

        _client.DefaultRequestHeaders.Add("X-Api-Key", "wrong-key");
        var wrong = await _client.GetAsync("/api/accounts/suggest?query=");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        _client.DefaultRequestHeaders.Remove("X-Api-Key");
        _client.DefaultRequestHeaders.Add("X-Api-Key", "test-internal-key");
        var valid = await _client.GetAsync("/api/accounts/suggest?query=");
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
    }

    [Fact]
    public async Task Upsert_EmptyExternalId_ReturnsBadRequest()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/accounts/upsert",
            new UpsertAccountRequest(Platforms.Telegram, " ", "nick", "Имя"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Upsert_Profile_And_NotFound()
    {
        var account = await UpsertAsync("Telegram", "100", "petya", "Петя");

        Assert.Equal(Platforms.Telegram, account.Platform);
        Assert.Equal("100", account.ExternalId);
        Assert.Equal("petya", account.Username);
        Assert.Equal("Петя", account.DisplayName);

        var profile = await _client.GetFromJsonAsync<ProfileDto>(
            "/api/accounts/profile?platform=telegram&externalId=100");
        Assert.NotNull(profile);
        Assert.Equal("Петя", profile.Account.DisplayName);
        Assert.Empty(profile.LinkedAccounts);

        var missing = await _client.GetAsync("/api/accounts/profile?platform=telegram&externalId=999");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Touch_And_Blocked_ChangeAccountState()
    {
        await UpsertAsync(Platforms.Telegram, "100", "petya", "Петя");

        var touch = await _client.PostAsJsonAsync(
            "/api/accounts/touch",
            new TouchContactRequest(Platforms.Telegram, "100"));
        Assert.Equal(HttpStatusCode.NoContent, touch.StatusCode);

        var touchAgain = await _client.PostAsJsonAsync(
            "/api/accounts/touch",
            new TouchContactRequest(Platforms.Telegram, "100"));
        Assert.Equal(HttpStatusCode.NoContent, touchAgain.StatusCode);

        var blocked = await _client.PostAsJsonAsync(
            "/api/accounts/blocked",
            new SetDmBlockedRequest(Platforms.Telegram, "100", true));
        Assert.Equal(HttpStatusCode.NoContent, blocked.StatusCode);

        var profile = await fixture.Store.GetAccountAsync(Platforms.Telegram, "100", default);
        Assert.NotNull(profile);
        Assert.True(profile.DmBlocked);
        Assert.Equal(2, profile.ContactCount);
    }

    [Fact]
    public async Task Suggest_ReturnsMatchingAndRecentAccounts()
    {
        await UpsertAsync(Platforms.Telegram, "1", "ivan", "Иван");
        await UpsertAsync(Platforms.Discord, "2", "petya", "Петя");
        await _client.PostAsJsonAsync("/api/accounts/touch", new TouchContactRequest(Platforms.Telegram, "1"));

        var recent = await _client.GetFromJsonAsync<AccountDto[]>("/api/accounts/suggest?query=");
        Assert.NotNull(recent);
        Assert.Equal(2, recent.Length);
        Assert.Equal("1", recent[0].ExternalId);

        var filtered = await _client.GetFromJsonAsync<AccountDto[]>("/api/accounts/suggest?query=pet");
        Assert.NotNull(filtered);
        var single = Assert.Single(filtered);
        Assert.Equal("petya", single.Username);

        var limited = await _client.GetFromJsonAsync<AccountDto[]>("/api/accounts/suggest?query=&limit=1");
        Assert.NotNull(limited);
        Assert.Single(limited);
    }

    [Fact]
    public async Task Find_EmptyQuery_ReturnsEmptyResponse()
    {
        var response = await _client.GetFromJsonAsync<FindAccountsResponse>("/api/accounts/find?query=");

        Assert.NotNull(response);
        Assert.Empty(response.Accounts);
        Assert.False(response.Ambiguous);
    }

    [Fact]
    public async Task Find_ReturnsLinkedAccountsAsOnePerson()
    {
        await UpsertAsync(Platforms.Telegram, "t1", "ivan", "Иван");
        await UpsertAsync(Platforms.Discord, "d1", "ivan", "Иван");
        var admin = await _client.PostAsJsonAsync(
            "/api/admin/link",
            new AdminLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "ivan"));
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);

        var found = await _client.GetFromJsonAsync<FindAccountsResponse>("/api/accounts/find?query=ivan");

        Assert.NotNull(found);
        Assert.False(found.Ambiguous);
        Assert.Equal(2, found.Accounts.Count);
    }

    [Fact]
    public async Task LinkRequest_Accept_PublishesConfirmationAndLinks()
    {
        await UpsertAsync(Platforms.Telegram, "t1", "ivan", "Иван");
        await UpsertAsync(Platforms.Discord, "d1", "petya", "Петя");

        var created = await _client.PostAsJsonAsync(
            "/api/links/request",
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "@petya"));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var result = (await created.Content.ReadFromJsonAsync<CreateLinkResult>())!;
        Assert.Equal(LinkStatuses.Pending, result.Status);
        Assert.NotNull(result.RequestId);
        Assert.Single(_factory.Publisher.OfTypeWithKey<LinkConfirmationRequested>());

        var accepted = await _client.PostAsJsonAsync(
            $"/api/links/{result.RequestId:D}/accept",
            new RespondLinkRequest(Platforms.Discord, "d1"));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var respond = (await accepted.Content.ReadFromJsonAsync<RespondLinkResult>())!;
        Assert.Equal(LinkStatuses.Accepted, respond.Status);
        Assert.Single(_factory.Publisher.OfTypeWithKey<LinkResultNotification>());

        var profile = await _client.GetFromJsonAsync<ProfileDto>(
            "/api/accounts/profile?platform=telegram&externalId=t1");
        Assert.NotNull(profile);
        Assert.Single(profile.LinkedAccounts);
        Assert.Equal("d1", profile.LinkedAccounts[0].ExternalId);
    }

    [Fact]
    public async Task LinkRequest_Decline_ReturnsDeclined()
    {
        await UpsertAsync(Platforms.Telegram, "t1", "ivan", "Иван");
        await UpsertAsync(Platforms.Discord, "d1", "petya", "Петя");
        var created = await _client.PostAsJsonAsync(
            "/api/links/request",
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "@petya"));
        var result = (await created.Content.ReadFromJsonAsync<CreateLinkResult>())!;

        var declined = await _client.PostAsJsonAsync(
            $"/api/links/{result.RequestId:D}/decline",
            new RespondLinkRequest(Platforms.Discord, "d1"));

        Assert.Equal(HttpStatusCode.OK, declined.StatusCode);
        var respond = (await declined.Content.ReadFromJsonAsync<RespondLinkResult>())!;
        Assert.Equal(LinkStatuses.Declined, respond.Status);
        Assert.Single(_factory.Publisher.OfTypeWithKey<LinkResultNotification>());
    }

    [Fact]
    public async Task LinkRequest_NotificationFailed_ReturnsNoContent()
    {
        await UpsertAsync(Platforms.Telegram, "t1", "ivan", "Иван");
        await UpsertAsync(Platforms.Discord, "d1", "petya", "Петя");
        var created = await _client.PostAsJsonAsync(
            "/api/links/request",
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "@petya"));
        var result = (await created.Content.ReadFromJsonAsync<CreateLinkResult>())!;

        var failed = await _client.PostAsJsonAsync(
            $"/api/links/{result.RequestId:D}/notification-failed",
            new ReasonRequest("blocked"));

        Assert.Equal(HttpStatusCode.NoContent, failed.StatusCode);
        Assert.Single(_factory.Publisher.OfType<LinkResultNotification>());
    }

    [Fact]
    public async Task AdminLink_And_Unlink_Work()
    {
        await UpsertAsync(Platforms.Telegram, "t1", "ivan", "Иван");
        await UpsertAsync(Platforms.Discord, "d1", "petya", "Петя");

        var linked = await _client.PostAsJsonAsync(
            "/api/admin/link",
            new AdminLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "@petya"));
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        var linkResult = (await linked.Content.ReadFromJsonAsync<RespondLinkResult>())!;
        Assert.Equal(LinkStatuses.Accepted, linkResult.Status);

        var unlinked = await _client.PostAsJsonAsync(
            "/api/admin/unlink",
            new UnlinkRequest(Platforms.Telegram, "t1"));
        Assert.Equal(HttpStatusCode.OK, unlinked.StatusCode);
        var unlinkResult = (await unlinked.Content.ReadFromJsonAsync<UnlinkResult>())!;
        Assert.Equal(LinkStatuses.Ok, unlinkResult.Status);

        var profile = await _client.GetFromJsonAsync<ProfileDto>(
            "/api/accounts/profile?platform=telegram&externalId=t1");
        Assert.NotNull(profile);
        Assert.Empty(profile.LinkedAccounts);
    }

    [Fact]
    public async Task Accept_UnknownRequest_ReturnsNotFoundStatus()
    {
        var response = await _client.PostAsJsonAsync(
            $"/api/links/{Guid.NewGuid():D}/accept",
            new RespondLinkRequest(Platforms.Discord, "d1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<RespondLinkResult>())!;
        Assert.Equal(LinkStatuses.NotFound, result.Status);
    }
}
