namespace CurlyBot.Tests.Contracts;

public sealed class AccountQueryTests
{
    [Fact]
    public void Parse_DiscordMentionAndProfileUrl_ReturnsExternalId()
    {
        var mention = AccountQuery.Parse(Platforms.Discord, "<@!123456789>");
        Assert.Equal(Platforms.Discord, mention.Platform);
        Assert.Equal(AccountQueryKind.ExternalId, mention.Kind);
        Assert.Equal("123456789", mention.Value);
        Assert.False(mention.PlatformExplicit);

        var profile = AccountQuery.Parse(Platforms.Discord, "https://discord.com/users/42");
        Assert.Equal(AccountQueryKind.ExternalId, profile.Kind);
        Assert.Equal("42", profile.Value);

        var explicitPlatform = AccountQuery.Parse(Platforms.Telegram, "ds:98765");
        Assert.Equal(Platforms.Discord, explicitPlatform.Platform);
        Assert.Equal(AccountQueryKind.ExternalId, explicitPlatform.Kind);
        Assert.Equal("98765", explicitPlatform.Value);
        Assert.True(explicitPlatform.PlatformExplicit);
    }

    [Fact]
    public void Parse_TelegramLinksAndUsernames_NormalizesValues()
    {
        var deepLink = AccountQuery.Parse(Platforms.Telegram, "tg://user?id=555");
        Assert.Equal(AccountQueryKind.ExternalId, deepLink.Kind);
        Assert.Equal("555", deepLink.Value);

        var profile = AccountQuery.Parse(Platforms.Telegram, "https://t.me/Some_User");
        Assert.Equal(AccountQueryKind.Username, profile.Kind);
        Assert.Equal("some_user", profile.Value);

        var username = AccountQuery.Parse(Platforms.Telegram, "tg:@ПЁТР");
        Assert.Equal(Platforms.Telegram, username.Platform);
        Assert.Equal(AccountQueryKind.Username, username.Kind);
        Assert.Equal("петр", username.Value);
        Assert.True(username.PlatformExplicit);

        var numeric = AccountQuery.Parse(Platforms.Telegram, "777");
        Assert.Equal(AccountQueryKind.ExternalId, numeric.Kind);
        Assert.Equal("777", numeric.Value);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("  @ПЁТР  ", "петр")]
    [InlineData("Ivan", "ivan")]
    public void NormalizeUsername_StripsAtAndYo(string? source, string expected)
        => Assert.Equal(expected, AccountQuery.NormalizeUsername(source));

    [Theory]
    [InlineData("ds:user", "discord")]
    [InlineData("<@123>", "discord")]
    [InlineData("https://discordapp.com/users/42", "discord")]
    [InlineData("tg:user", "telegram")]
    [InlineData("t.me/some_user", "telegram")]
    [InlineData("tg://user?id=42", "telegram")]
    [InlineData("просто_ник", null)]
    public void DetectExplicitPlatform_RecognizesPrefixesAndLinks(string query, string? expected)
        => Assert.Equal(expected, AccountQuery.DetectExplicitPlatform(query));

    [Fact]
    public void ResolvePlatforms_AndReference_UsesExplicitPlatformWhenPresent()
    {
        Assert.Equal(Platforms.Telegram, AccountQuery.ResolveLinkTargetPlatform("tg:user", Platforms.Discord));
        Assert.Equal(Platforms.Telegram, AccountQuery.ResolveLinkTargetPlatform("user", Platforms.Discord));
        Assert.Equal(Platforms.Discord, AccountQuery.ResolveLinkTargetPlatform("user", Platforms.Telegram));

        Assert.Equal(new[] { Platforms.Discord, Platforms.Telegram }, AccountQuery.ResolveSearchPlatforms("user"));
        Assert.Equal(new[] { Platforms.Discord }, AccountQuery.ResolveSearchPlatforms("ds:user"));

        var account = new AccountDto("DS", "42", "user", "User", null, false);
        Assert.Equal("discord:42", AccountQuery.ToReference(account));
    }
}
