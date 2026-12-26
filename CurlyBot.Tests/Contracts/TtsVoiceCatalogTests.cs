using CurlyBot.Contracts.Tts;

namespace CurlyBot.Tests.Contracts;

public sealed class TtsVoiceCatalogTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "curlyparty-voice-catalog-tests-" + Guid.NewGuid().ToString("N"));

    public TtsVoiceCatalogTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private void WriteModel(string fileName, bool withConfig = true)
    {
        File.WriteAllBytes(Path.Combine(_root, fileName), [1, 2, 3]);
        if (withConfig)
            File.WriteAllText(Path.Combine(_root, fileName + ".json"), "{}");
    }

    [Fact]
    public void GetVoices_BuildsListFromInstalledModels_AndRemovesDuplicates()
    {
        WriteModel("ru_RU-denis-medium.onnx");
        WriteModel("ru_RU-curlyfox-medium.onnx");
        WriteModel("ru_RU-curlyfox-low.onnx");
        WriteModel("ru_RU-broken-medium.onnx", withConfig: false);
        WriteModel("model.onnx");

        var catalog = new TtsVoiceCatalog(_root);
        var voices = catalog.GetVoices();

        Assert.Equal(["denis", "curlyfox"], voices.Select(voice => voice.Id));
        var curated = Assert.Single(voices, voice => voice.Id == "curlyfox");
        Assert.Equal("ru_RU-curlyfox-medium.onnx", curated.ModelFile);
        Assert.Equal("обученный голос", curated.Description);
    }

    [Fact]
    public void Catalog_ResolvesTrainedVoiceByShortEnumName()
    {
        WriteModel("ru_RU-curlyfox-medium.onnx");
        var catalog = new TtsVoiceCatalog(_root);

        Assert.Equal("curlyfox", catalog.NormalizeSelection("curlyfox"));
        Assert.Equal("curlyfox", catalog.NormalizeSelection("ru_RU-curlyfox-medium.onnx"));
        Assert.Equal("curlyfox", catalog.NormalizeSelection("ru_RU-curlyfox-medium"));
        Assert.Equal("ru_RU-curlyfox-medium.onnx", catalog.ResolveModelFile("curlyfox"));
        Assert.Equal("curlyfox", catalog.VoiceIdFromModel("ru_RU-curlyfox-medium.onnx"));
    }

    [Fact]
    public void GetVoices_WithoutModelsDirectory_FallsBackToBuiltInList()
    {
        var catalog = new TtsVoiceCatalog(Path.Combine(_root, "missing"));

        Assert.Equal(TtsVoices.All, catalog.GetVoices());
        Assert.Equal("irina", catalog.NormalizeSelection("irina"));
    }
}
