using System.Net;
using System.Net.Http;
using CurlyBot.SpeechService.Options;
using CurlyBot.SpeechService.Services;
using CurlyBot.Tests.Fakes;
using Microsoft.Extensions.Options;

namespace CurlyBot.Tests.Speech;

public sealed class SpeechSynthesisServiceTests : IDisposable
{
    private readonly string _outputPath =
        Path.Combine(Path.GetTempPath(), "curlyparty-tts-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_outputPath))
            Directory.Delete(_outputPath, recursive: true);
    }

    private SpeechSynthesisService CreateService(
        FakeHttpMessageHandler handler,
        string? voiceModel = null,
        string? modelsPath = null)
    {
        var options = Options.Create(new SpeechOptions
        {
            OutputPath = _outputPath,
            VoiceModel = voiceModel ?? "ru_RU-denis-medium.onnx",
            ModelsPath = modelsPath ?? Path.Combine(_outputPath, "missing-models"),
            FfmpegPath = "curlyparty-missing-ffmpeg",
            TimeoutSeconds = 5
        });

        return new SpeechSynthesisService(
            new FakeHttpClientFactory(handler),
            options,
            NullLogger<SpeechSynthesisService>.Instance);
    }

    [Fact]
    public async Task SynthesizeAsync_UsesSelectedVoiceAndCachesByModelAndText()
    {
        var queries = new List<string>();
        var wavBytes = new byte[] { 1, 2, 3, 4 };
        var handler = new FakeHttpMessageHandler((request, _) =>
        {
            queries.Add(request.RequestUri!.Query);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(wavBytes)
            };
        });
        var service = CreateService(handler);

        var first = await service.SynthesizeAsync("Привет", "irina", CancellationToken.None);

        Assert.True(File.Exists(first.WavPath));
        Assert.EndsWith("_irina.wav", first.WavPath);
        Assert.Equal(wavBytes, await File.ReadAllBytesAsync(first.WavPath));
        Assert.Equal(wavBytes.Length, first.SizeBytes);
        Assert.Null(first.OggPath);
        var query = Assert.Single(queries);
        Assert.Contains("text=" + Uri.EscapeDataString("Привет"), query);
        Assert.Contains("voice=ru_RU-irina-medium.onnx", query);

        var second = await service.SynthesizeAsync("Привет", "irina", CancellationToken.None);

        Assert.Equal(first.WavPath, second.WavPath);
        Assert.Single(queries);

        var defaultVoice = await service.SynthesizeAsync("Привет", null, CancellationToken.None);

        Assert.NotEqual(first.WavPath, defaultVoice.WavPath);
        Assert.EndsWith("_denis.wav", defaultVoice.WavPath);
        Assert.Equal(2, queries.Count);
        Assert.Contains("voice=ru_RU-denis-medium.onnx", queries[1]);
    }

    [Fact]
    public async Task SynthesizeAsync_TrainedVoiceId_ResolvesModelAndUsesEnumNameInCacheFile()
    {
        var modelsPath = Path.Combine(_outputPath, "models");
        Directory.CreateDirectory(modelsPath);
        await File.WriteAllBytesAsync(
            Path.Combine(modelsPath, "ru_RU-curlyfox-medium.onnx"),
            [1, 2, 3]);
        await File.WriteAllTextAsync(
            Path.Combine(modelsPath, "ru_RU-curlyfox-medium.onnx.json"),
            "{}");
        var queries = new List<string>();
        var handler = new FakeHttpMessageHandler((request, _) =>
        {
            queries.Add(request.RequestUri!.Query);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([4, 5, 6])
            };
        });
        var service = CreateService(handler, modelsPath: modelsPath);

        var result = await service.SynthesizeAsync("Привет", "curlyfox", CancellationToken.None);

        Assert.EndsWith("_curlyfox.wav", result.WavPath);
        Assert.Contains("voice=ru_RU-curlyfox-medium.onnx", Assert.Single(queries));
    }

    [Fact]
    public async Task SynthesizeAsync_UnknownVoice_ThrowsWithoutHttpCall()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP не должен вызываться"));
        var service = CreateService(handler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SynthesizeAsync("Привет", "unknown-voice", CancellationToken.None));
    }

    [Fact]
    public async Task SynthesizeAsync_EmptyText_Throws()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP не должен вызываться"));
        var service = CreateService(handler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SynthesizeAsync("   ", "denis", CancellationToken.None));
    }

    [Fact]
    public async Task SynthesizeAsync_HttpError_Throws()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("engine down")
            });
        var service = CreateService(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.SynthesizeAsync("Привет", "denis", CancellationToken.None));
        Assert.False(Directory.Exists(_outputPath) &&
                     Directory.EnumerateFiles(_outputPath, "*.tmp").Any());
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
            => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://tts/") };
    }
}
