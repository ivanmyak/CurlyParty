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
        var (command, args) = TelegramCommandParser.SplitCommand(text);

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
        => Assert.Equal(expected, TelegramCommandParser.LooksLikeReference(token));

    [Fact]
    public void ParseFlags_DefaultsToCrossPlatformDelivery()
    {
        var (tokens, personal, currentOnly, voice) = TelegramCommandParser.ParseFlags("привет мир");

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
        var (tokens, personal, currentOnly, voice) = TelegramCommandParser.ParseFlags(args);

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
        var (tokens, personal, currentOnly, voice) = TelegramCommandParser.ParseFlags(args);

        Assert.Equal(expectedTokens, tokens);
        Assert.Equal(expectedPersonal, personal);
        Assert.Equal(expectedCurrentOnly, currentOnly);
    }

    [Theory]
    [InlineData("123456 true")]
    [InlineData("@ivan false")]
    public void ParseFlags_DoesNotTreatReferenceAsFlagTextItself(string args)
    {
        var (tokens, personal, currentOnly, voice) = TelegramCommandParser.ParseFlags(args);

        Assert.Equal(args.Split(' '), tokens);
        Assert.False(personal);
        Assert.True(currentOnly);
        Assert.Null(voice);
    }

    [Fact]
    public void ParseFlags_EmptyArgs_ReturnsDefaults()
    {
        var (tokens, personal, currentOnly, voice) = TelegramCommandParser.ParseFlags("   ");

        Assert.Empty(tokens);
        Assert.False(personal);
        Assert.True(currentOnly);
        Assert.Null(voice);
    }

    [Fact]
    public void ParseFlags_CombinesNamedFlagsAndVoice()
    {
        var (tokens, personal, currentOnly, voice) =
            TelegramCommandParser.ParseFlags("--pm привет --voice=irina мир --cross");

        Assert.Equal(new[] { "привет", "мир" }, tokens);
        Assert.True(personal);
        Assert.False(currentOnly);
        Assert.Equal("irina", voice);
    }

    [Theory]
    [InlineData("привет --voice irina", new[] { "привет" }, "irina")]
    [InlineData("привет мир --voice=dmitri", new[] { "привет", "мир" }, "dmitri")]
    [InlineData("--голос ruslan привет", new[] { "привет" }, "ruslan")]
    [InlineData("привет --voice", new[] { "привет" }, "")]
    public void ParseFlags_ExtractsVoice(string args, string[] expectedTokens, string expectedVoice)
    {
        var (tokens, _, _, voice) = TelegramCommandParser.ParseFlags(args);

        Assert.Equal(expectedTokens, tokens);
        Assert.Equal(expectedVoice, voice);
    }
}
