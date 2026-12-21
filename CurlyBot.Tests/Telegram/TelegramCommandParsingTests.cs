using CurlyBot.TelegramBot.Services;

namespace CurlyBot.Tests.Telegram;

public sealed class TelegramCommandParsingTests
{
    [Theory]
    [InlineData("/talk привет", "/talk", "привет")]
    [InlineData("  /TALK@CurlyBot привет  мир ", "/talk", "привет  мир")]
    [InlineData("/talk", "/talk", "")]
    [InlineData("/talk@CurlyBot", "/talk", "")]
    [InlineData("/help   ", "/help", "")]
    [InlineData("обычный текст", "", "")]
    public void SplitCommand_ParsesCommandAndArguments(string text, string expectedCommand, string expectedArgs)
    {
        var (command, args) = TelegramCommandHandler.SplitCommand(text);

        Assert.Equal(expectedCommand, command);
        Assert.Equal(expectedArgs, args);
    }

    [Theory]
    [InlineData("@ivan", true)]
    [InlineData("123456", true)]
    [InlineData("https://t.me/user", true)]
    [InlineData("tg:123", true)]
    [InlineData("ds:user", true)]
    [InlineData("иван", false)]
    [InlineData("", false)]
    public void LooksLikeReference_RecognizesLinksAndNumericIds(string token, bool expected)
        => Assert.Equal(expected, TelegramCommandHandler.LooksLikeReference(token));

    [Fact]
    public void ParseFlags_DefaultsToCrossPlatformDelivery()
    {
        var (tokens, personal, currentOnly) = TelegramCommandHandler.ParseFlags("привет мир");

        Assert.Equal(new[] { "привет", "мир" }, tokens);
        Assert.False(personal);
        Assert.True(currentOnly);
    }

    [Theory]
    [InlineData("привет --pm", true, true)]
    [InlineData("привет --pm=false", false, true)]
    [InlineData("привет --personal=true", true, true)]
    [InlineData("привет --cross", false, false)]
    [InlineData("привет --cross=true", false, false)]
    [InlineData("привет --only=false", false, false)]
    [InlineData("привет --current-only=false", false, false)]
    [InlineData("привет --only=true", false, true)]
    [InlineData("--pm привет --cross=false", true, true)]
    public void ParseFlags_HandlesNamedFlags(string args, bool expectedPersonal, bool expectedCurrentOnly)
    {
        var (tokens, personal, currentOnly) = TelegramCommandHandler.ParseFlags(args);

        Assert.Equal(new[] { "привет" }, tokens);
        Assert.Equal(expectedPersonal, personal);
        Assert.Equal(expectedCurrentOnly, currentOnly);
    }

    [Theory]
    [InlineData("привет true false", new[] { "привет" }, true, false)]
    [InlineData("привет false", new[] { "привет" }, false, true)]
    [InlineData("привет мир true", new[] { "привет", "мир" }, true, true)]
    public void ParseFlags_HandlesPositionalFlagsAtEnd(
        string args,
        string[] expectedTokens,
        bool expectedPersonal,
        bool expectedCurrentOnly)
    {
        var (tokens, personal, currentOnly) = TelegramCommandHandler.ParseFlags(args);

        Assert.Equal(expectedTokens, tokens);
        Assert.Equal(expectedPersonal, personal);
        Assert.Equal(expectedCurrentOnly, currentOnly);
    }

    [Theory]
    [InlineData("123456 true")]
    [InlineData("@ivan false")]
    public void ParseFlags_DoesNotTreatReferenceAsFlagTextItself(string args)
    {
        var (tokens, personal, currentOnly) = TelegramCommandHandler.ParseFlags(args);

        Assert.Equal(args.Split(' '), tokens);
        Assert.False(personal);
        Assert.True(currentOnly);
    }
}
