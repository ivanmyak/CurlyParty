using CurlyBot.Contracts.Tts;

namespace CurlyBot.Tests.Contracts;

public sealed class TtsVoicesTests
{
    [Theory]
    [InlineData("irina", "irina")]
    [InlineData("Ирина", "irina")]
    [InlineData("Наташа", "natasha")]
    [InlineData("ru_RU-natasha-medium.onnx", "natasha")]
    [InlineData("ru_RU-irina-medium.onnx", "irina")]
    [InlineData("ru_RU-irina-medium", "irina")]
    [InlineData("ru_RU-curlyfox-medium.onnx", "ru_RU-curlyfox-medium.onnx")]
    public void NormalizeSelection_RecognizesBuiltInAndTrainedVoices(string value, string expected)
    {
        Assert.Equal(expected, TtsVoices.NormalizeSelection(value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("unknown")]
    [InlineData(".onnx")]
    [InlineData("../ru_RU-denis-medium.onnx")]
    [InlineData("models/ru_RU-curlyfox-medium.onnx")]
    public void NormalizeSelection_RejectsUnknownOrUnsafeValues(string? value)
    {
        Assert.Null(TtsVoices.NormalizeSelection(value));
    }

    [Fact]
    public void ResolveModelFile_AcceptsExplicitTrainedModel()
    {
        Assert.Equal("ru_RU-curlyfox-medium.onnx",
            TtsVoices.ResolveModelFile("ru_RU-curlyfox-medium.onnx"));
        Assert.Equal(TtsVoices.DefaultModelFile, TtsVoices.ResolveModelFile("unknown"));
    }
}
