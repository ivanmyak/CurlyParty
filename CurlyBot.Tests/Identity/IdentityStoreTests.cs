using CurlyBot.IdentityService.Data;

namespace CurlyBot.Tests.Identity;

[Collection("Identity")]
public sealed class IdentityStoreTests(PostgresFixture fixture) : IAsyncLifetime
{
    private IdentityStore Store => fixture.Store;

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task UpsertAccount_NormalizesAndUpdatesExisting()
    {
        var created = await Store.UpsertAccountAsync(" Telegram ", "100", " @Petya ", " Пётр ", default);

        Assert.Equal(Platforms.Telegram, created.Platform);
        Assert.Equal("100", created.ExternalId);
        Assert.Equal("@Petya", created.Username);
        Assert.Equal("Пётр", created.DisplayName);
        Assert.False(created.DmBlocked);
        Assert.Equal(0, created.ContactCount);

        await Store.SetDmBlockedAsync(Platforms.Telegram, "100", true, default);
        var blocked = await Store.GetAccountAsync("TELEGRAM", "100", default);
        Assert.NotNull(blocked);
        Assert.True(blocked.DmBlocked);

        var updated = await Store.UpsertAccountAsync(Platforms.Telegram, "100", "petya_new", "Пётр II", default);
        Assert.Equal(created.Id, updated.Id);
        Assert.Equal("petya_new", updated.Username);
        Assert.Equal("Пётр II", updated.DisplayName);
        Assert.False(updated.DmBlocked);
    }

    [Fact]
    public async Task FindAccounts_MatchesUsernameAndDisplayNameIgnoringCaseAndYo()
    {
        await Store.UpsertAccountAsync(Platforms.Telegram, "1", "petr", "Пётр", default);
        await Store.UpsertAccountAsync(Platforms.Telegram, "2", "other", "Мария", default);

        var byUsername = await Store.FindAccountsAsync(
            Platforms.Telegram,
            AccountQuery.Parse(Platforms.Telegram, "PETR"),
            default);
        Assert.Single(byUsername);
        Assert.Equal("1", byUsername[0].ExternalId);

        var byDisplay = await Store.FindAccountsAsync(
            Platforms.Telegram,
            AccountQuery.Parse(Platforms.Telegram, "петр"),
            default);
        Assert.Single(byDisplay);
        Assert.Equal("1", byDisplay[0].ExternalId);

        var byId = await Store.FindAccountsAsync(
            Platforms.Telegram,
            AccountQuery.Parse(Platforms.Telegram, "2"),
            default);
        Assert.Single(byId);
        Assert.Equal("Мария", byId[0].DisplayName);
    }

    [Fact]
    public async Task TouchContact_IncrementsCounterClearsBlockAndSurfacesRecent()
    {
        await Store.UpsertAccountAsync(Platforms.Telegram, "1", "anna", "Анна", default);
        await Store.UpsertAccountAsync(Platforms.Telegram, "2", "boris", "Борис", default);
        await Store.SetDmBlockedAsync(Platforms.Telegram, "2", true, default);
        await Store.TouchContactAsync(Platforms.Telegram, "2", default);

        var boris = await Store.GetAccountAsync(Platforms.Telegram, "2", default);
        Assert.NotNull(boris);
        Assert.Equal(1, boris.ContactCount);
        Assert.NotNull(boris.LastContactAt);
        Assert.False(boris.DmBlocked);

        var recent = await Store.SuggestAccountsAsync(null, 10, default);
        Assert.Equal(2, recent.Count);
        Assert.Equal("boris", recent[0].Username);
        Assert.Equal("anna", recent[1].Username);

        var filtered = await Store.SuggestAccountsAsync("ан", 10, default);
        Assert.Single(filtered);
        Assert.Equal("anna", filtered[0].Username);
    }

    [Fact]
    public async Task SuggestAccounts_IncludesLinkedAccountsForMatchedPerson()
    {
        var telegram = await Store.UpsertAccountAsync(Platforms.Telegram, "t1", "ivanmyak", "Иван Мяк", default);
        var discord = await Store.UpsertAccountAsync(Platforms.Discord, "d1", "curly_fox", "Иван Владимирович", default);
        var force = await Store.ForceLinkAsync(telegram, discord, default);
        Assert.Equal(LinkStatuses.Accepted, force.Status);

        var byTelegramName = await Store.SuggestAccountsAsync("мяк", 10, default);
        Assert.Equal(2, byTelegramName.Count);
        Assert.Contains(byTelegramName, x => x.Platform == Platforms.Telegram && x.ExternalId == "t1");
        Assert.Contains(byTelegramName, x => x.Platform == Platforms.Discord && x.ExternalId == "d1");

        var byDiscordUsername = await Store.SuggestAccountsAsync("CURLY", 10, default);
        Assert.Equal(2, byDiscordUsername.Count);
        Assert.Contains(byDiscordUsername, x => x.Platform == Platforms.Telegram && x.ExternalId == "t1");
        Assert.Contains(byDiscordUsername, x => x.Platform == Platforms.Discord && x.ExternalId == "d1");
    }

    [Fact]
    public async Task GetProfile_ReturnsLinkedAccountsAndUnlinkClearsGroup()
    {
        var telegram = await Store.UpsertAccountAsync(Platforms.Telegram, "t1", "ivan", "Иван", default);
        var discord = await Store.UpsertAccountAsync(Platforms.Discord, "d1", "ivan_ds", "Иван", default);

        var force = await Store.ForceLinkAsync(telegram, discord, default);
        Assert.Equal(LinkStatuses.Accepted, force.Status);

        var profile = await Store.GetProfileAsync(Platforms.Telegram, "t1", default);
        Assert.NotNull(profile);
        var linked = Assert.Single(profile.LinkedAccounts);
        Assert.Equal(Platforms.Discord, linked.Platform);
        Assert.Equal(profile.Account.LinkGroupId, linked.LinkGroupId);

        var unlink = await Store.UnlinkAsync(Platforms.Telegram, "t1", default);
        Assert.Equal(LinkStatuses.Ok, unlink.Status);

        var afterTelegram = await Store.GetAccountAsync(Platforms.Telegram, "t1", default);
        var afterDiscord = await Store.GetAccountAsync(Platforms.Discord, "d1", default);
        Assert.NotNull(afterTelegram);
        Assert.NotNull(afterDiscord);
        Assert.Null(afterTelegram.LinkGroupId);
        Assert.Null(afterDiscord.LinkGroupId);
    }
}
