using CurlyBot.Contracts.Messaging;
using CurlyBot.TelegramBot.Services;

namespace CurlyBot.Tests.Telegram;

public sealed class TelegramMediaCommandTests
{
    [Fact]
    public void GiveMeThisParser_OnlyLink_UsesDefaults()
    {
        var (args, error) = TelegramGiveMeThisParser.Parse("https://music.yandex.ru/album/1/track/2");

        Assert.Null(error);
        Assert.NotNull(args);
        Assert.Equal("https://music.yandex.ru/album/1/track/2", args!.Link);
        Assert.Null(args.Format);
        Assert.Null(args.Items);
        Assert.False(args.Merge);
        Assert.False(args.Archive);
        Assert.Null(args.ArchiveFormat);
    }

    [Fact]
    public void GiveMeThisParser_AllParameters_Parsed()
    {
        var (args, error) = TelegramGiveMeThisParser.Parse(
            "https://www.youtube.com/playlist?list=PL1 format=m4a items=1,3-5 merge=true archive=true archive_format=tar_gz");

        Assert.Null(error);
        Assert.NotNull(args);
        Assert.Equal("https://www.youtube.com/playlist?list=PL1", args!.Link);
        Assert.Equal("m4a", args.Format);
        Assert.Equal("1,3-5", args.Items);
        Assert.True(args.Merge);
        Assert.True(args.Archive);
        Assert.Equal("tar_gz", args.ArchiveFormat);
    }

    [Fact]
    public void GiveMeThisParser_DoubleDashAndShorthand_Parsed()
    {
        var (args, error) = TelegramGiveMeThisParser.Parse(
            "https://youtu.be/abc --format ogg --archive --merge");

        Assert.Null(error);
        Assert.NotNull(args);
        Assert.Equal("ogg", args!.Format);
        Assert.True(args.Archive);
        Assert.True(args.Merge);

        var (shorthand, shorthandError) = TelegramGiveMeThisParser.Parse("https://youtu.be/abc mp3");
        Assert.Null(shorthandError);
        Assert.Equal("mp3", shorthand!.Format);
    }

    [Theory]
    [InlineData("")]
    [InlineData("format=mp3")]
    [InlineData("https://youtu.be/abc format=wav")]
    [InlineData("https://youtu.be/abc merge=maybe")]
    [InlineData("https://youtu.be/abc unknown=1")]
    public void GiveMeThisParser_Invalid_ReturnsError(string input)
    {
        var (args, error) = TelegramGiveMeThisParser.Parse(input);

        Assert.Null(args);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void PlayThisParser_Defaults_RandomPlayEnabled()
    {
        var (args, error) = TelegramPlayThisParser.Parse("https://youtu.be/abc");

        Assert.Null(error);
        Assert.NotNull(args);
        Assert.Equal("https://youtu.be/abc", args!.Link);
        Assert.True(args.RandomPlay);
        Assert.False(args.PlayNow);
        Assert.False(args.PlayNext);
        Assert.Null(args.MainUser);
    }

    [Fact]
    public void PlayThisParser_Flags_Parsed()
    {
        var (args, error) = TelegramPlayThisParser.Parse(
            "https://music.yandex.ru/album/1 random_play=false play_now=true play_next=true main_user=Nick");

        Assert.Null(error);
        Assert.NotNull(args);
        Assert.False(args.RandomPlay);
        Assert.True(args.PlayNow);
        Assert.True(args.PlayNext);
        Assert.Equal("Nick", args!.MainUser);

        var (shortFlags, shortError) = TelegramPlayThisParser.Parse(
            "https://youtu.be/abc --now --next --main_user Alice");
        Assert.Null(shortError);
        Assert.True(shortFlags!.PlayNow);
        Assert.True(shortFlags.PlayNext);
        Assert.Equal("Alice", shortFlags.MainUser);
    }

    [Theory]
    [InlineData("")]
    [InlineData("random_play=false")]
    [InlineData("https://youtu.be/abc random_play=maybe")]
    [InlineData("https://youtu.be/abc unknown=1")]
    public void PlayThisParser_Invalid_ReturnsError(string input)
    {
        var (args, error) = TelegramPlayThisParser.Parse(input);

        Assert.Null(args);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void RabbitTopology_ActionRoutes_UseExpectedNames()
    {
        Assert.Equal("action.request.discord", RabbitTopology.DiscordActionRequestRoutingKey);
        Assert.Equal("curlybot.action.discord.requests", RabbitTopology.DiscordActionRequestsQueue);
        Assert.Equal("action.result.telegram", RabbitTopology.ActionResultRoutingKey("Telegram"));
        Assert.Equal("curlybot.action.result.telegram", RabbitTopology.ActionResultQueue("telegram"));
    }
}
