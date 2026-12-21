namespace CurlyBot.Tests.Contracts;

public sealed class AccountPeopleTests
{
    [Fact]
    public void Group_MergesLinkedAccountsAndKeepsUnlinkedSeparate()
    {
        var accounts = new[]
        {
            Account(Platforms.Telegram, "t1", "ivan", "Иван", "group-1"),
            Account(Platforms.Discord, "d1", "ivan", "Ivan", "GROUP-1"),
            Account(Platforms.Telegram, "t2", "anna", "Анна")
        };

        var people = AccountPeople.Group(accounts);

        Assert.Equal(2, people.Count);
        Assert.Equal(2, people[0].Count);
        Assert.Single(people[1]);
        Assert.Equal("t2", people[1][0].ExternalId);
    }

    [Fact]
    public void Representative_PrefersCurrentPlatformThenNonBlocked()
    {
        var person = new[]
        {
            Account(Platforms.Telegram, "t1", "ivan", "Иван", blocked: true),
            Account(Platforms.Discord, "d1", "ivan", "Ivan")
        };

        Assert.Equal("t1", AccountPeople.Representative(person, Platforms.Telegram).ExternalId);
        Assert.Equal("d1", AccountPeople.Representative(person, Platforms.Discord).ExternalId);
        Assert.Equal("d1", AccountPeople.Representative(person, preferredPlatform: null).ExternalId);
    }

    [Fact]
    public void Representative_FallsBackToFirstWhenAllBlocked()
    {
        var person = new[]
        {
            Account(Platforms.Telegram, "t1", "ivan", "Иван", blocked: true),
            Account(Platforms.Discord, "d1", "ivan", "Ivan", blocked: true)
        };

        Assert.Equal("t1", AccountPeople.Representative(person, preferredPlatform: null).ExternalId);
    }

    [Fact]
    public void Describe_FormatsNameUsernameAndPlatforms()
    {
        var person = new[]
        {
            Account(Platforms.Telegram, "t1", "ivan", "Иван"),
            Account(Platforms.Discord, "d1", "ivan_ds", "Ivan")
        };

        Assert.Equal(
            "Иван (@ivan) — Telegram + Discord",
            AccountPeople.Describe(person, Platforms.Telegram));
    }

    private static AccountDto Account(
        string platform,
        string externalId,
        string username,
        string displayName,
        string? linkGroupId = null,
        bool blocked = false)
        => new(platform, externalId, username, displayName, linkGroupId, blocked);
}
