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

    [Fact]
    public void FormatChoice_MergesLinkedAccountsIntoOneLine()
    {
        var person = new[]
        {
            Account(Platforms.Telegram, "t1", "ivanmyak", "Иван Мяк"),
            Account(Platforms.Discord, "d1", "curly_fox", "Иван Владимирович")
        };

        Assert.Equal(
            "Иваний Владимирович (ДС: \"Иван Владимирович\"@curly_fox | ТГ: \"Иван Мяк\"@ivanmyak)",
            AccountPeople.FormatChoice(person, Platforms.Discord, "Иваний Владимирович"));
    }

    [Fact]
    public void FormatChoice_AppliesOverridesAndAvoidsDoubleAt()
    {
        var person = new[]
        {
            Account(Platforms.Discord, "d1", "@curly_fox", "Серверный ник")
        };
        var overrides = new Dictionary<string, string>
        {
            ["discord:d1"] = "Иван Владимирович"
        };

        Assert.Equal(
            "Иваний Владимирович (ДС: \"Иван Владимирович\"@curly_fox)",
            AccountPeople.FormatChoice(person, Platforms.Discord, "Иваний Владимирович", overrides));
    }

    [Fact]
    public void Matches_IgnoresCaseAndYoAcrossAllNames()
    {
        var person = new[]
        {
            Account(Platforms.Discord, "d1", "curly_fox", "Иван Владимирович"),
            Account(Platforms.Telegram, "t1", "ivanmyak", "Пётр")
        };

        Assert.True(AccountPeople.Matches(person, "CURLY"));
        Assert.True(AccountPeople.Matches(person, "петр"));
        Assert.True(AccountPeople.Matches(person, "ИВАН"));
        Assert.True(AccountPeople.Matches(person, "иваний", new[] { "Иваний Владимирович" }));
        Assert.True(AccountPeople.Matches(person, "d1"));
        Assert.True(AccountPeople.Matches(person, ""));
        Assert.False(AccountPeople.Matches(person, "сидоров"));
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
