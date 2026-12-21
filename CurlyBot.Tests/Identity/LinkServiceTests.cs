using CurlyBot.IdentityService.Options;
using CurlyBot.IdentityService.Services;

namespace CurlyBot.Tests.Identity;

[Collection("Identity")]
public sealed class LinkServiceTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly RecordingPublisher _publisher = new();

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Find_GroupsLinkedAccountsIntoOnePerson()
    {
        var service = CreateService();
        var telegram = await fixture.Store.UpsertAccountAsync(Platforms.Telegram, "t1", "ivan", "Иван", default);
        var discord = await fixture.Store.UpsertAccountAsync(Platforms.Discord, "d1", "ivan", "Иван", default);
        await fixture.Store.ForceLinkAsync(telegram, discord, default);

        var linked = await service.FindAsync("ivan", default);
        Assert.Equal(2, linked.Accounts.Count);
        Assert.False(linked.Ambiguous);

        await fixture.Store.UpsertAccountAsync(Platforms.Discord, "d2", "ivan", "Иван Второй", default);
        var ambiguous = await service.FindAsync("ivan", default);
        Assert.Equal(3, ambiguous.Accounts.Count);
        Assert.True(ambiguous.Ambiguous);
    }

    [Fact]
    public async Task CreateRequest_PublishesConfirmationAndDoesNotDuplicatePending()
    {
        var service = CreateService();
        await fixture.Store.UpsertAccountAsync(Platforms.Telegram, "t1", "ivan", "Иван", default);
        await fixture.Store.UpsertAccountAsync(Platforms.Discord, "d1", "petya", "Пётр", default);

        var first = await service.CreateRequestAsync(
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "@petya"),
            default);
        Assert.Equal(LinkStatuses.Pending, first.Status);
        Assert.NotNull(first.RequestId);
        Assert.Equal("d1", first.Target?.ExternalId);

        var confirmation = Assert.Single(_publisher.OfTypeWithKey<LinkConfirmationRequested>());
        Assert.Equal(RabbitTopology.LinkConfirmationRoutingKey(Platforms.Discord), confirmation.RoutingKey);
        Assert.Equal(first.RequestId, confirmation.Event.RequestId);
        Assert.Equal(Platforms.Telegram, confirmation.Event.SourcePlatform);
        Assert.Equal("t1", confirmation.Event.SourceExternalId);
        Assert.Equal(Platforms.Discord, confirmation.Event.TargetPlatform);
        Assert.Equal("d1", confirmation.Event.TargetExternalId);

        var second = await service.CreateRequestAsync(
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "@petya"),
            default);
        Assert.Equal(LinkStatuses.Pending, second.Status);
        Assert.Equal(first.RequestId, second.RequestId);
        Assert.Single(_publisher.OfType<LinkConfirmationRequested>());
    }

    [Fact]
    public async Task CreateRequest_ValidatesSamePlatformAndBlockedTarget()
    {
        var service = CreateService();
        await fixture.Store.UpsertAccountAsync(Platforms.Telegram, "t1", "ivan", "Иван", default);
        await fixture.Store.UpsertAccountAsync(Platforms.Telegram, "t2", "anna", "Анна", default);
        await fixture.Store.UpsertAccountAsync(Platforms.Discord, "d1", "petya", "Пётр", default);
        await fixture.Store.SetDmBlockedAsync(Platforms.Discord, "d1", true, default);

        var samePlatform = await service.CreateRequestAsync(
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Telegram, "anna"),
            default);
        Assert.Equal(LinkStatuses.SamePlatform, samePlatform.Status);

        var blocked = await service.CreateRequestAsync(
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "petya"),
            default);
        Assert.Equal(LinkStatuses.Blocked, blocked.Status);
        Assert.Null(blocked.RequestId);
        Assert.Empty(_publisher.Published);
    }

    [Fact]
    public async Task Accept_LinksAccountsAndPublishesResultToSourcePlatform()
    {
        var service = CreateService();
        await fixture.Store.UpsertAccountAsync(Platforms.Telegram, "t1", "ivan", "Иван", default);
        await fixture.Store.UpsertAccountAsync(Platforms.Discord, "d1", "petya", "Пётр", default);
        var created = await service.CreateRequestAsync(
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "petya"),
            default);

        var accepted = await service.AcceptAsync(
            created.RequestId!.Value,
            new RespondLinkRequest(Platforms.Discord, "d1"),
            default);

        Assert.Equal(LinkStatuses.Accepted, accepted.Status);
        Assert.NotNull(accepted.Source);
        Assert.NotNull(accepted.Target);
        Assert.NotNull(accepted.Source.LinkGroupId);
        Assert.Equal(accepted.Source.LinkGroupId, accepted.Target.LinkGroupId);

        var result = Assert.Single(_publisher.OfTypeWithKey<LinkResultNotification>());
        Assert.Equal(RabbitTopology.LinkResultRoutingKey(Platforms.Telegram), result.RoutingKey);
        Assert.True(result.Event.Accepted);
        Assert.Equal(created.RequestId, result.Event.RequestId);

        var storedSource = await fixture.Store.GetAccountAsync(Platforms.Telegram, "t1", default);
        var storedTarget = await fixture.Store.GetAccountAsync(Platforms.Discord, "d1", default);
        Assert.NotNull(storedSource);
        Assert.NotNull(storedTarget);
        Assert.NotNull(storedSource.LinkGroupId);
        Assert.Equal(storedSource.LinkGroupId, storedTarget.LinkGroupId);
    }

    [Fact]
    public async Task Accept_ByWrongUser_ReturnsForbidden()
    {
        var service = CreateService();
        await fixture.Store.UpsertAccountAsync(Platforms.Telegram, "t1", "ivan", "Иван", default);
        await fixture.Store.UpsertAccountAsync(Platforms.Discord, "d1", "petya", "Пётр", default);
        var created = await service.CreateRequestAsync(
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "petya"),
            default);

        var result = await service.AcceptAsync(
            created.RequestId!.Value,
            new RespondLinkRequest(Platforms.Discord, "d999"),
            default);

        Assert.Equal("forbidden", result.Status);
        Assert.Empty(_publisher.OfType<LinkResultNotification>());
    }

    [Fact]
    public async Task Decline_SetsCooldownAndPublishesFailure()
    {
        var service = CreateService();
        await fixture.Store.UpsertAccountAsync(Platforms.Telegram, "t1", "ivan", "Иван", default);
        await fixture.Store.UpsertAccountAsync(Platforms.Discord, "d1", "petya", "Пётр", default);
        var created = await service.CreateRequestAsync(
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "petya"),
            default);

        var declined = await service.DeclineAsync(
            created.RequestId!.Value,
            new RespondLinkRequest(Platforms.Discord, "d1"),
            default);

        Assert.Equal(LinkStatuses.Declined, declined.Status);
        var result = Assert.Single(_publisher.OfTypeWithKey<LinkResultNotification>());
        Assert.False(result.Event.Accepted);
        Assert.Contains("отклонил", result.Event.Reason);

        var retry = await service.CreateRequestAsync(
            new CreateLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "petya"),
            default);
        Assert.Equal(LinkStatuses.Cooldown, retry.Status);
        Assert.NotNull(retry.RetryAfter);
        Assert.Single(_publisher.OfType<LinkConfirmationRequested>());
    }

    [Fact]
    public async Task AdminLink_AndUnlink_WorkWithoutRequest()
    {
        var service = CreateService();
        await fixture.Store.UpsertAccountAsync(Platforms.Telegram, "t1", "ivan", "Иван", default);
        await fixture.Store.UpsertAccountAsync(Platforms.Discord, "d1", "petya", "Пётр", default);

        var linked = await service.AdminLinkAsync(
            new AdminLinkRequest(Platforms.Telegram, "t1", Platforms.Discord, "@petya"),
            default);

        Assert.Equal(LinkStatuses.Accepted, linked.Status);
        Assert.NotNull(linked.Source?.LinkGroupId);
        Assert.Equal(linked.Source?.LinkGroupId, linked.Target?.LinkGroupId);

        var unlinked = await service.UnlinkAsync(new UnlinkRequest(Platforms.Telegram, "t1"), default);
        Assert.Equal(LinkStatuses.Ok, unlinked.Status);
        Assert.Null(unlinked.Account?.LinkGroupId);

        var target = await fixture.Store.GetAccountAsync(Platforms.Discord, "d1", default);
        Assert.NotNull(target);
        Assert.Null(target.LinkGroupId);
    }

    private LinkService CreateService()
        => new(
            fixture.Store,
            _publisher,
            Options.Create(new IdentityLinkOptions
            {
                RequestTtlMinutes = 60,
                DeclineCooldownMinutes = 30
            }),
            NullLogger<LinkService>.Instance);
}
