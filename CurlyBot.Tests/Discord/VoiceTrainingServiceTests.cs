using System.Net;
using System.Text;
using System.Text.Json;
using CurlyBot.Clients;
using CurlyBot.Contracts.Identity;
using CurlyBot.DiscordBot.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurlyBot.Tests.Discord;

public sealed class VoiceTrainingServiceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "curlyparty-voice-training-tests-" + Guid.NewGuid().ToString("N"));

    private string SamplesPath => Path.Combine(_root, "voice-samples");

    private string TrainingPath => Path.Combine(_root, "voice-training");

    private string ModelsPath => Path.Combine(_root, "models");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private VoiceTrainingService CreateService(
        int defaultEpochs = 50,
        int maxEpochs = 500,
        IdentityServiceClient? identity = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["VoiceTraining:SamplesPath"] = SamplesPath,
                ["VoiceTraining:TrainingPath"] = TrainingPath,
                ["VoiceTraining:DefaultEpochs"] = defaultEpochs.ToString(),
                ["VoiceTraining:MaxEpochs"] = maxEpochs.ToString(),
                ["Tts:ModelsPath"] = ModelsPath
            })
            .Build();

        return new VoiceTrainingService(configuration, NullLogger<VoiceTrainingService>.Instance, identity);
    }

    private void WriteSession(
        string sessionName,
        params (ulong Id, string Username, string DisplayName, string FileName)[] users)
    {
        var sessionDir = Path.Combine(SamplesPath, sessionName);
        Directory.CreateDirectory(sessionDir);

        var metadata = new
        {
            StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
            StoppedAt = DateTimeOffset.UtcNow,
            GuildId = 1UL,
            ChannelId = 2UL,
            ChannelName = "voice",
            Users = users.Select(user =>
            {
                if (!string.IsNullOrEmpty(user.FileName))
                    File.WriteAllBytes(Path.Combine(sessionDir, user.FileName), new byte[64]);

                return new
                {
                    UserId = user.Id,
                    user.Username,
                    user.DisplayName,
                    user.FileName,
                    AudioBytes = 64L
                };
            }).ToArray()
        };

        File.WriteAllText(
            Path.Combine(sessionDir, "session.json"),
            JsonSerializer.Serialize(metadata));
    }

    private string[] ReadJobFiles() =>
        Directory.Exists(Path.Combine(TrainingPath, "jobs"))
            ? Directory.GetFiles(Path.Combine(TrainingPath, "jobs"), "*.json")
            : [];

    [Fact]
    public void GetRecordedUsers_AggregatesSessions_AndSkipsMissingAudio()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"),
            (222UL, "Bob", "Боб", "222.wav"));
        WriteSession(
            "session_20261226-110000",
            (111UL, "Alice", "Алиса", "111.wav"));
        File.Delete(Path.Combine(SamplesPath, "session_20261226-100000", "222.wav"));
        var service = CreateService();

        var users = service.GetRecordedUsers();

        var alice = Assert.Single(users);
        Assert.Equal(111UL, alice.UserId);
        Assert.Equal("Alice", alice.Username);
        Assert.Equal(2, alice.SessionCount);
    }

    [Fact]
    public async Task StartAsync_AcceptsAutocompleteDiscordReference()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        var service = CreateService();

        var (ok, message) = await service.StartAsync("discord:111", "autovoice", 5, 1UL);

        Assert.True(ok, message);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Assert.Single(ReadJobFiles())));
        Assert.Equal("111", document.RootElement.GetProperty("userId").GetString());
    }

    [Fact]
    public async Task StartAsync_ResolvesLinkedTelegramAccountToRecordedDiscordUser()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        var telegram = new AccountDto("telegram", "tg-1", "tg_alice", "Телеграм-Алиса", "link-1", false);
        var discord = new AccountDto("discord", "111", "Alice", "Алиса", "link-1", false);
        var identity = new IdentityServiceClient(
            new HttpClient(new StubHttpMessageHandler(request =>
            {
                var path = request.RequestUri?.PathAndQuery ?? string.Empty;
                if (path.StartsWith("/api/accounts/find", StringComparison.Ordinal))
                    return JsonResponse(new FindAccountsResponse([telegram], false));
                if (path.StartsWith("/api/accounts/profile", StringComparison.Ordinal))
                    return JsonResponse(new ProfileDto(telegram, [discord]));
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            {
                BaseAddress = new Uri("http://identity.test/")
            },
            NullLogger<IdentityServiceClient>.Instance);
        var service = CreateService(identity: identity);

        var (ok, message) = await service.StartAsync("tg:tg_alice", "tgvoice", 10, 1UL);

        Assert.True(ok, message);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Assert.Single(ReadJobFiles())));
        Assert.Equal("111", document.RootElement.GetProperty("userId").GetString());
    }

    [Fact]
    public async Task RefreshAsync_RemovesStaleCompletedRecords_AndKeepsActiveAndExistingModels()
    {
        var statusDir = Path.Combine(TrainingPath, "status");
        var jobsDir = Path.Combine(TrainingPath, "jobs");
        var workDir = Path.Combine(TrainingPath, "work");
        Directory.CreateDirectory(statusDir);
        Directory.CreateDirectory(jobsDir);
        Directory.CreateDirectory(ModelsPath);
        await File.WriteAllBytesAsync(Path.Combine(ModelsPath, "ru_RU-keep-medium.onnx"), new byte[8]);
        await File.WriteAllTextAsync(Path.Combine(ModelsPath, "ru_RU-keep-medium.onnx.json"), "{}");

        await WriteStatusAsync(statusDir, "stale-1", "stale", "completed", "ru_RU-stale-medium.onnx");
        await WriteStatusAsync(statusDir, "keep-1", "keep", "completed", "ru_RU-keep-medium.onnx");
        await WriteStatusAsync(statusDir, "failed-1", "failed", "failed");
        await WriteStatusAsync(statusDir, "active-1", "active", "preparing");
        await WriteJobAsync(jobsDir, "stale-1", "stale");
        await WriteJobAsync(jobsDir, "failed-1", "failed");
        await WriteJobAsync(jobsDir, "active-1", "active");
        await WriteJobAsync(jobsDir, "pending-1", "pending");
        Directory.CreateDirectory(Path.Combine(workDir, "stale-1"));
        Directory.CreateDirectory(Path.Combine(workDir, "active-1"));
        var service = CreateService();

        var (ok, message) = await service.RefreshAsync();

        Assert.True(ok, message);
        Assert.False(File.Exists(Path.Combine(statusDir, "stale-1.json")));
        Assert.True(File.Exists(Path.Combine(statusDir, "keep-1.json")));
        Assert.True(File.Exists(Path.Combine(statusDir, "failed-1.json")));
        Assert.True(File.Exists(Path.Combine(statusDir, "active-1.json")));
        Assert.False(File.Exists(Path.Combine(jobsDir, "stale-1.json")));
        Assert.False(File.Exists(Path.Combine(jobsDir, "failed-1.json")));
        Assert.True(File.Exists(Path.Combine(jobsDir, "active-1.json")));
        Assert.True(File.Exists(Path.Combine(jobsDir, "pending-1.json")));
        Assert.False(Directory.Exists(Path.Combine(workDir, "stale-1")));
        Assert.True(Directory.Exists(Path.Combine(workDir, "active-1")));
        Assert.Contains("Удалено устаревших статусов: 1", message);
    }

    [Fact]
    public async Task ClearAsync_FiltersByVoice_AndPreservesActiveAndOtherVoices()
    {
        var statusDir = Path.Combine(TrainingPath, "status");
        var jobsDir = Path.Combine(TrainingPath, "jobs");
        var workDir = Path.Combine(TrainingPath, "work");
        Directory.CreateDirectory(statusDir);
        Directory.CreateDirectory(jobsDir);
        await WriteStatusAsync(statusDir, "varvara-old", "varvara", "completed", "ru_RU-varvara-medium.onnx");
        await WriteStatusAsync(statusDir, "varvara-active", "varvara", "preparing");
        await WriteStatusAsync(statusDir, "roma-old", "roma", "completed", "ru_RU-roma-medium.onnx");
        await WriteJobAsync(jobsDir, "varvara-old", "varvara");
        await WriteJobAsync(jobsDir, "varvara-active", "varvara");
        Directory.CreateDirectory(Path.Combine(workDir, "varvara-old"));
        Directory.CreateDirectory(Path.Combine(workDir, "varvara-active"));
        var service = CreateService();

        var (ok, message) = await service.ClearAsync("varvara");

        Assert.True(ok, message);
        Assert.False(File.Exists(Path.Combine(statusDir, "varvara-old.json")));
        Assert.False(File.Exists(Path.Combine(jobsDir, "varvara-old.json")));
        Assert.False(Directory.Exists(Path.Combine(workDir, "varvara-old")));
        Assert.True(File.Exists(Path.Combine(statusDir, "varvara-active.json")));
        Assert.True(File.Exists(Path.Combine(jobsDir, "varvara-active.json")));
        Assert.True(Directory.Exists(Path.Combine(workDir, "varvara-active")));
        Assert.True(File.Exists(Path.Combine(statusDir, "roma-old.json")));
        Assert.Contains("Активные и ожидающие задания не тронуты: 1", message);

        var (okAll, messageAll) = await service.ClearAsync();

        Assert.True(okAll, messageAll);
        Assert.False(File.Exists(Path.Combine(statusDir, "roma-old.json")));
        Assert.True(File.Exists(Path.Combine(statusDir, "varvara-active.json")));
        Assert.Contains("Активные и ожидающие задания не тронуты: 1", messageAll);
    }

    [Fact]
    public async Task CancelAsync_WithoutArgument_CancelsRunningJobAndWritesMarker()
    {
        var statusDir = Path.Combine(TrainingPath, "status");
        var jobsDir = Path.Combine(TrainingPath, "jobs");
        var workDir = Path.Combine(TrainingPath, "work");
        Directory.CreateDirectory(statusDir);
        Directory.CreateDirectory(jobsDir);
        await WriteStatusAsync(statusDir, "varvara-1", "varvara", "training");
        await WriteJobAsync(jobsDir, "varvara-1", "varvara");
        Directory.CreateDirectory(Path.Combine(workDir, "varvara-1"));
        var service = CreateService();

        var (ok, message) = await service.CancelAsync();

        Assert.True(ok, message);
        Assert.Contains("varvara-1", message);
        Assert.True(File.Exists(Path.Combine(TrainingPath, "cancel", "varvara-1.cancel")));
        Assert.False(File.Exists(Path.Combine(jobsDir, "varvara-1.json")));
        Assert.True(Directory.Exists(Path.Combine(workDir, "varvara-1")));
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(statusDir, "varvara-1.json")));
        Assert.Equal("cancelled", status.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task CancelAsync_WithJobId_CancelsQueuedJobOnly()
    {
        var statusDir = Path.Combine(TrainingPath, "status");
        var jobsDir = Path.Combine(TrainingPath, "jobs");
        Directory.CreateDirectory(statusDir);
        Directory.CreateDirectory(jobsDir);
        await WriteStatusAsync(statusDir, "active-1", "active", "training");
        await WriteJobAsync(jobsDir, "active-1", "active");
        await WriteJobAsync(jobsDir, "queued-1", "roma");
        var service = CreateService();

        var (ok, message) = await service.CancelAsync("queued-1");

        Assert.True(ok, message);
        Assert.Contains("удалено из очереди", message);
        Assert.False(File.Exists(Path.Combine(jobsDir, "queued-1.json")));
        Assert.True(File.Exists(Path.Combine(jobsDir, "active-1.json")));
        Assert.True(File.Exists(Path.Combine(statusDir, "active-1.json")));
        Assert.True(File.Exists(Path.Combine(TrainingPath, "cancel", "queued-1.cancel")));
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(statusDir, "queued-1.json")));
        Assert.Equal("cancelled", status.RootElement.GetProperty("state").GetString());
        Assert.Equal("roma", status.RootElement.GetProperty("voiceId").GetString());
    }

    [Fact]
    public async Task CancelAsync_WithoutArgument_PicksFirstQueuedJob_WhenNothingRunning()
    {
        var statusDir = Path.Combine(TrainingPath, "status");
        var jobsDir = Path.Combine(TrainingPath, "jobs");
        Directory.CreateDirectory(statusDir);
        Directory.CreateDirectory(jobsDir);
        await WriteJobAsync(jobsDir, "queued-2", "second", new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
        await WriteJobAsync(jobsDir, "queued-1", "first", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await WriteStatusAsync(statusDir, "done-1", "done", "completed");
        var service = CreateService();

        var (ok, message) = await service.CancelAsync();

        Assert.True(ok, message);
        Assert.Contains("queued-1", message);
        Assert.False(File.Exists(Path.Combine(jobsDir, "queued-1.json")));
        Assert.True(File.Exists(Path.Combine(jobsDir, "queued-2.json")));
    }

    [Fact]
    public async Task CancelAsync_TerminalJob_ReturnsErrorWithoutChanges()
    {
        var statusDir = Path.Combine(TrainingPath, "status");
        Directory.CreateDirectory(statusDir);
        await WriteStatusAsync(statusDir, "done-1", "done", "completed");
        var service = CreateService();

        var (ok, message) = await service.CancelAsync("done-1");

        Assert.False(ok);
        Assert.Contains("уже завершено", message);
        Assert.False(File.Exists(Path.Combine(TrainingPath, "cancel", "done-1.cancel")));
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(statusDir, "done-1.json")));
        Assert.Equal("completed", status.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task CancelAsync_NoJobs_ReturnsError()
    {
        var service = CreateService();

        var (ok, message) = await service.CancelAsync();

        Assert.False(ok);
        Assert.Contains("нет", message, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WriteStatusAsync(
        string directory,
        string id,
        string voiceId,
        string state,
        string? modelFile = null)
    {
        await File.WriteAllTextAsync(
            Path.Combine(directory, id + ".json"),
            JsonSerializer.Serialize(new
            {
                id,
                voiceId,
                state,
                modelFile,
                updatedAt = DateTimeOffset.UtcNow
            }));
    }

    private static async Task WriteJobAsync(
        string directory,
        string id,
        string voiceId,
        DateTimeOffset? createdAt = null)
    {
        await File.WriteAllTextAsync(
            Path.Combine(directory, id + ".json"),
            JsonSerializer.Serialize(new
            {
                id,
                voiceId,
                createdAt = createdAt ?? DateTimeOffset.UtcNow
            }));
    }

    private static HttpResponseMessage JsonResponse<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    [Fact]
    public async Task StartAsync_FindsUserAcrossSessions_AndWritesJob()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        WriteSession(
            "session_20261226-110000",
            (111UL, "Alice", "Алиса", "111.wav"),
            (222UL, "Bob", "Боб", "222.wav"));
        var service = CreateService();

        var (ok, message) = await service.StartAsync("<@111>", "NewVoice", 12, 999UL);

        Assert.True(ok, message);
        var jobFile = Assert.Single(ReadJobFiles());
        Assert.StartsWith("newvoice-", Path.GetFileName(jobFile));
        Assert.Equal(
            Path.Combine(TrainingPath, "jobs"),
            Path.GetDirectoryName(jobFile));
    }

    [Fact]
    public async Task StartAsync_WritesExpectedJobPayload_WithAllMatchingSessions()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        WriteSession(
            "session_20261226-110000",
            (111UL, "Alice", "Алиса", "111.wav"));
        var service = CreateService();

        var (ok, message) = await service.StartAsync("<@111>", "NewVoice", 12, 999UL);

        Assert.True(ok, message);
        Assert.Contains("ru_RU-newvoice-medium.onnx", message);
        Assert.Contains("использованы все найденные сессии: 2", message);
        var jobFile = Assert.Single(ReadJobFiles());
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(jobFile));
        var root = document.RootElement;
        Assert.Equal("newvoice", root.GetProperty("voiceId").GetString());
        Assert.Equal("111", root.GetProperty("userId").GetString());
        Assert.Equal("Alice", root.GetProperty("username").GetString());
        Assert.Equal("Алиса", root.GetProperty("displayName").GetString());
        Assert.Equal(12, root.GetProperty("epochs").GetInt32());
        Assert.Equal("999", root.GetProperty("requestedBy").GetString());
        var sessions = root.GetProperty("sessions")
            .EnumerateArray()
            .Select(item => item.GetString()!)
            .ToArray();
        Assert.Equal(
            ["session_20261226-100000", "session_20261226-110000"],
            sessions);
    }

    [Fact]
    public async Task StartAsync_AmbiguousUsername_AsksForId_AndIdResolvesUser()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "alice", "Алиса", "111.wav"));
        WriteSession(
            "session_20261226-110000",
            (222UL, "alice", "Алиса 2", "222.wav"));
        var service = CreateService();

        var (ambiguousOk, ambiguousMessage) = await service.StartAsync("alice", null, null, 1UL);

        Assert.False(ambiguousOk);
        Assert.Contains("111", ambiguousMessage);
        Assert.Contains("222", ambiguousMessage);
        Assert.Empty(ReadJobFiles());

        var (ok, message) = await service.StartAsync("222", null, null, 1UL);

        Assert.True(ok, message);
        var jobFile = Assert.Single(ReadJobFiles());
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(jobFile));
        Assert.Equal("222", document.RootElement.GetProperty("userId").GetString());
        Assert.Equal("alice", document.RootElement.GetProperty("voiceId").GetString());
        Assert.Equal(50, document.RootElement.GetProperty("epochs").GetInt32());
    }

    [Fact]
    public async Task StartAsync_CyrillicUsername_DerivesSafeVoiceId()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Иван", "Иван", "111.wav"));
        var service = CreateService();

        var (ok, message) = await service.StartAsync("111", null, null, 1UL);

        Assert.True(ok, message);
        var jobFile = Assert.Single(ReadJobFiles());
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(jobFile));
        Assert.Equal("voice111", document.RootElement.GetProperty("voiceId").GetString());
    }

    [Fact]
    public async Task StartAsync_ValidatesInput()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        var service = CreateService();

        Assert.Contains("Укажите пользователя",
            (await service.StartAsync("  ", null, null, 1UL)).Message);
        Assert.Contains("Имя голоса (voice_name)",
            (await service.StartAsync("111", "Плохой голос", null, 1UL)).Message);
        Assert.Contains("от 1 до 500",
            (await service.StartAsync("111", "voice", 0, 1UL)).Message);
        Assert.Contains("от 1 до 500",
            (await service.StartAsync("111", "voice", 501, 1UL)).Message);
        Assert.Empty(ReadJobFiles());
    }

    [Fact]
    public async Task StartAsync_WithoutSessions_PointsToVoiceRecord()
    {
        var service = CreateService();

        var (ok, message) = await service.StartAsync("111", null, null, 1UL);

        Assert.False(ok);
        Assert.Contains("/voice-record", message);
    }

    [Fact]
    public async Task StartAsync_IgnoresSessionsWithMissingAudioFile()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        File.Delete(Path.Combine(SamplesPath, "session_20261226-100000", "111.wav"));
        var service = CreateService();

        var (ok, message) = await service.StartAsync("111", null, null, 1UL);

        Assert.False(ok);
        Assert.Contains("Сохранённых сессий", message);
    }

    [Fact]
    public async Task GetStatusAsync_ReadsQueuedJobAndCompletedStatus()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        var service = CreateService();
        var (ok, message) = await service.StartAsync("111", "curlyfox", 10, 1UL);
        Assert.True(ok, message);
        var jobId = Path.GetFileNameWithoutExtension(Assert.Single(ReadJobFiles()));

        var (queuedOk, queuedMessage) = await service.GetStatusAsync(jobId);

        Assert.True(queuedOk);
        Assert.Contains("в очереди", queuedMessage);

        var statusDir = Path.Combine(TrainingPath, "status");
        Directory.CreateDirectory(statusDir);
        await File.WriteAllTextAsync(
            Path.Combine(statusDir, jobId + ".json"),
            JsonSerializer.Serialize(new
            {
                id = jobId,
                voiceId = "curlyfox",
                state = "completed",
                message = "Голос обучен",
                progress = 1.0,
                modelFile = "ru_RU-curlyfox-medium.onnx",
                updatedAt = DateTimeOffset.UtcNow
            }));

        var (statusOk, statusMessage) = await service.GetStatusAsync(jobId);
        var (byVoiceOk, byVoiceMessage) = await service.GetStatusAsync("curlyfox");
        var (missingOk, _) = await service.GetStatusAsync("missing-voice");

        Assert.True(statusOk);
        Assert.Contains("готово", statusMessage);
        Assert.Contains("100%", statusMessage);
        Assert.Contains("ru_RU-curlyfox-medium.onnx", statusMessage);
        Assert.Contains("`curlyfox`", statusMessage);
        Assert.True(byVoiceOk);
        Assert.Equal(statusMessage, byVoiceMessage);
        Assert.False(missingOk);
    }

    [Fact]
    public async Task GetStatusAsync_FailedStatusIncludesLogTail()
    {
        var service = CreateService();
        var statusDir = Path.Combine(TrainingPath, "status");
        Directory.CreateDirectory(statusDir);
        await File.WriteAllTextAsync(
            Path.Combine(statusDir, "job-1.json"),
            JsonSerializer.Serialize(new
            {
                id = "job-1",
                voiceId = "broken",
                state = "failed",
                message = "Ошибка обучения",
                error = "boom",
                logTail = "Traceback: boom",
                updatedAt = DateTimeOffset.UtcNow
            }));

        var (ok, message) = await service.GetStatusAsync("job-1");

        Assert.True(ok);
        Assert.Contains("ошибка", message);
        Assert.Contains("Traceback: boom", message);
    }

    [Fact]
    public async Task ListJobsAsync_ShowsQueuedJobsAndCompletedStatuses()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        var service = CreateService();
        var (ok, message) = await service.StartAsync("111", "roma", 10, 1UL);
        Assert.True(ok, message);
        var jobId = Path.GetFileNameWithoutExtension(Assert.Single(ReadJobFiles()));

        var statusDir = Path.Combine(TrainingPath, "status");
        Directory.CreateDirectory(statusDir);
        await File.WriteAllTextAsync(
            Path.Combine(statusDir, "varvara-old.json"),
            JsonSerializer.Serialize(new
            {
                id = "varvara-old",
                voiceId = "varvara",
                state = "completed",
                message = "Голос обучен",
                progress = 1.0,
                updatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            }));

        var (listOk, listMessage) = await service.ListJobsAsync();

        Assert.True(listOk);
        Assert.Contains(jobId, listMessage);
        Assert.Contains("в очереди", listMessage);
        Assert.Contains("varvara-old", listMessage);
        Assert.Contains("готово", listMessage);
    }

    [Fact]
    public async Task ListJobsAsync_MarksCustomVoiceCanUpdate_WhenNewSessionExists()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        WriteSession(
            "session_20261227-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        Directory.CreateDirectory(ModelsPath);
        await File.WriteAllBytesAsync(
            Path.Combine(ModelsPath, "ru_RU-varvara-medium.onnx"),
            new byte[8]);
        await File.WriteAllTextAsync(
            Path.Combine(ModelsPath, "ru_RU-varvara-medium.onnx.json"),
            "{}");

        var statusDir = Path.Combine(TrainingPath, "status");
        Directory.CreateDirectory(statusDir);
        await File.WriteAllTextAsync(
            Path.Combine(statusDir, "varvara-1.json"),
            JsonSerializer.Serialize(new
            {
                id = "varvara-1",
                voiceId = "varvara",
                state = "completed",
                userId = "111",
                displayName = "Алиса",
                sessions = new[] { "session_20261226-100000" },
                updatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            }));

        var service = CreateService();
        var (_, message) = await service.ListJobsAsync();

        Assert.Contains("`varvara`", message);
        Assert.Contains("можно обновить", message);
        Assert.Contains("новых сессий 1", message);
        Assert.Contains("session_20261227-100000", message);
    }

    [Fact]
    public async Task ListJobsAsync_MarksCustomVoiceUpToDate_WhenAllSessionsUsed()
    {
        WriteSession(
            "session_20261226-100000",
            (111UL, "Alice", "Алиса", "111.wav"));
        Directory.CreateDirectory(ModelsPath);
        await File.WriteAllBytesAsync(
            Path.Combine(ModelsPath, "ru_RU-vanya-medium.onnx"),
            new byte[8]);
        await File.WriteAllTextAsync(
            Path.Combine(ModelsPath, "ru_RU-vanya-medium.onnx.json"),
            "{}");

        var statusDir = Path.Combine(TrainingPath, "status");
        Directory.CreateDirectory(statusDir);
        await File.WriteAllTextAsync(
            Path.Combine(statusDir, "vanya-1.json"),
            JsonSerializer.Serialize(new
            {
                id = "vanya-1",
                voiceId = "vanya",
                state = "completed",
                userId = "111",
                sessions = new[] { "session_20261226-100000" },
                updatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            }));

        var service = CreateService();
        var (_, message) = await service.ListJobsAsync();

        Assert.Contains("`vanya`", message);
        Assert.Contains("актуален", message);
        Assert.DoesNotContain("можно обновить", message);
    }

    [Fact]
    public async Task ListJobsAsync_ToleratesLegacyDotNetDateInCreatedAt()
    {
        var jobsDir = Path.Combine(TrainingPath, "jobs");
        var statusDir = Path.Combine(TrainingPath, "status");
        Directory.CreateDirectory(jobsDir);
        Directory.CreateDirectory(statusDir);
        await File.WriteAllTextAsync(
            Path.Combine(jobsDir, "001-varvara.json"),
            """
            {
              "id": "varvara-1",
              "voiceId": "varvara",
              "userId": "111",
              "sessions": ["session_20261226-100000"],
              "epochs": 10,
              "createdAt": "/Date(1798397724499)/"
            }
            """);
        await File.WriteAllTextAsync(
            Path.Combine(statusDir, "varvara-1.json"),
            """
            {
              "id": "varvara-1",
              "voiceId": "varvara",
              "state": "transcribing",
              "progress": 0.42,
              "message": "Распознаю речь",
              "createdAt": "/Date(1798397724499)/",
              "updatedAt": "2026-12-27T19:18:11.841628+00:00"
            }
            """);

        var service = CreateService();
        var (ok, message) = await service.ListJobsAsync();

        Assert.True(ok);
        Assert.Contains("varvara-1", message);
        Assert.Contains("распознавание речи", message);
        Assert.Contains("42%", message);
    }
}
