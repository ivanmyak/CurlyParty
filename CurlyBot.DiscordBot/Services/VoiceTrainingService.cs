using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Ставит задания на обучение нового голоса Piper по записям участников
///     и читает статусы, которые пишет сервис <c>voice-trainer</c>.
/// </summary>
public sealed class VoiceTrainingService
{
    private static readonly JsonSerializerOptions JobJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _samplesPath;
    private readonly string _jobsPath;
    private readonly string _statusPath;
    private readonly int _defaultEpochs;
    private readonly int _maxEpochs;
    private readonly ILogger<VoiceTrainingService> _logger;

    /// <summary>Создаёт сервис обучения голосов.</summary>
    /// <param name="configuration">Конфигурация приложения.</param>
    /// <param name="logger">Журнал сервиса.</param>
    public VoiceTrainingService(
        IConfiguration configuration,
        ILogger<VoiceTrainingService> logger)
    {
        _logger = logger;
        var samples = configuration["VoiceTraining:SamplesPath"];
        _samplesPath = Path.GetFullPath(string.IsNullOrWhiteSpace(samples)
            ? Path.Combine("Data", "voice-samples")
            : samples);

        var training = configuration["VoiceTraining:TrainingPath"];
        var trainingPath = Path.GetFullPath(string.IsNullOrWhiteSpace(training)
            ? Path.Combine("Data", "voice-training")
            : training);
        _jobsPath = Path.Combine(trainingPath, "jobs");
        _statusPath = Path.Combine(trainingPath, "status");

        _defaultEpochs = configuration.GetValue<int?>("VoiceTraining:DefaultEpochs") ?? 50;
        _maxEpochs = configuration.GetValue<int?>("VoiceTraining:MaxEpochs") ?? 500;
    }

    /// <summary>Создаёт файл задания для сервиса voice-trainer.</summary>
    /// <param name="userQuery">ID, упоминание или имя пользователя из сохранённых записей.</param>
    /// <param name="voiceName">
    ///     Имя готовой модели голоса (под ним она появится в <c>/talk</c>);
    ///     пустое — выводится из имени пользователя.
    /// </param>
    /// <param name="epochs">Количество эпох обучения; пустое — значение по умолчанию.</param>
    /// <param name="requestedBy">ID администратора, запросившего обучение.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Признак успеха и сообщение для пользователя.</returns>
    public async Task<(bool Ok, string Message)> StartAsync(
        string userQuery,
        string? voiceName,
        int? epochs,
        ulong requestedBy,
        CancellationToken cancellationToken = default)
    {
        var query = userQuery.Trim();
        if (query.Length == 0)
            return (false, "Укажите пользователя: ID, упоминание или имя из записанных сессий.");

        var sessions = ReadSessions();
        if (sessions.Count == 0)
            return (false, "Сохранённых сессий записи голоса нет. Сначала выполните /voice-record start … stop.");

        var matches = ResolveUsers(sessions, query);
        if (matches.Count == 0)
            return (false, $"Пользователь «{query}» не найден в сохранённых сессиях записи.");
        if (matches.Count > 1)
        {
            var variants = string.Join(", ", matches.Select(m => $"{m.Username} ({m.UserId})"));
            return (false, $"Найдено несколько пользователей: {variants}. Укажите Discord ID.");
        }

        var selectedUser = matches[0];
        var matchedSessions = sessions
            .Where(s => s.User.UserId == selectedUser.UserId)
            .GroupBy(s => s.SessionName)
            .Select(g => g.First())
            .OrderBy(s => s.SessionName, StringComparer.Ordinal)
            .ToList();

        var usedEpochs = epochs ?? _defaultEpochs;
        if (usedEpochs < 1 || usedEpochs > _maxEpochs)
            return (false, $"Количество эпох должно быть от 1 до {_maxEpochs}.");

        var voiceId = string.IsNullOrWhiteSpace(voiceName)
            ? DeriveVoiceId(selectedUser)
            : voiceName.Trim().ToLowerInvariant();
        if (!Regex.IsMatch(voiceId, "^[a-z0-9][a-z0-9_-]{1,31}$"))
        {
            return (false,
                "Имя голоса (voice_name): латинские буквы, цифры, «_» и «-», от 2 до 32 символов, начинается с буквы или цифры.");
        }

        var jobId = CreateJobId(voiceId);
        var job = new
        {
            id = jobId,
            voiceId,
            userId = selectedUser.UserId.ToString(),
            username = selectedUser.Username,
            displayName = selectedUser.DisplayName,
            sessions = matchedSessions.Select(s => s.SessionName).ToArray(),
            epochs = usedEpochs,
            requestedBy = requestedBy.ToString(),
            createdAt = DateTimeOffset.UtcNow
        };

        try
        {
            Directory.CreateDirectory(_jobsPath);
            var path = Path.Combine(_jobsPath, jobId + ".json");
            var tempPath = path + ".tmp";
            await File.WriteAllTextAsync(
                tempPath,
                JsonSerializer.Serialize(job, JobJsonOptions),
                cancellationToken);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Не удалось создать задание обучения голосу {VoiceId}", voiceId);
            return (false, $"Не удалось создать задание обучения: {ex.Message}");
        }

        _logger.LogInformation(
            "Создано задание обучения голосу {JobId}: user={UserId}, sessions={Sessions}, epochs={Epochs}",
            jobId,
            selectedUser.UserId,
            matchedSessions.Count,
            usedEpochs);

        return (true,
            $"Задание обучения поставлено в очередь: `{jobId}`.\n" +
            $"Обучаем модель голоса «{voiceId}» по записям пользователя " +
            $"{selectedUser.DisplayName} ({selectedUser.UserId}); использованы все найденные сессии: " +
            $"{matchedSessions.Count}, эпох: {usedEpochs}.\n" +
            $"`voice_name` — это имя готовой модели: после обучения она появится в `/talk` как `{voiceId}` " +
            $"(файл `ru_RU-{voiceId}-medium.onnx`).\n" +
            $"Проверить статус: `/voice-train-status job` с аргументом `{jobId}`. " +
            "Нужен запущенный сервис voice-trainer (`scripts\\compose-up.ps1 -WithTraining`).");
    }

    /// <summary>Возвращает статус задания обучения по его ID или идентификатору голоса.</summary>
    /// <param name="query">ID задания или идентификатор голоса.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Признак успеха и текст статуса для пользователя.</returns>
    public async Task<(bool Ok, string Message)> GetStatusAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var key = query.Trim();
        if (key.StartsWith("job:", StringComparison.OrdinalIgnoreCase))
            key = key[4..].Trim();
        if (key.Length == 0)
            return (false, "Укажите ID задания или идентификатор голоса.");

        var statuses = new List<VoiceTrainingStatusDto>();
        if (Directory.Exists(_statusPath))
        {
            foreach (var file in Directory.EnumerateFiles(_statusPath, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var status = JsonSerializer.Deserialize<VoiceTrainingStatusDto>(
                        await File.ReadAllTextAsync(file, cancellationToken),
                        ReadJsonOptions);
                    if (status is not null)
                        statuses.Add(status);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Не удалось прочитать статус обучения {File}", file);
                }
            }
        }

        var matchedStatus = statuses
            .Where(s => string.Equals(s.Id, key, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(s.VoiceId, key, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.UpdatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();

        if (matchedStatus is not null)
            return (true, FormatStatus(matchedStatus));

        if (Directory.Exists(_jobsPath))
        {
            foreach (var file in Directory.EnumerateFiles(_jobsPath, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var job = JsonSerializer.Deserialize<VoiceTrainingJobDto>(
                        await File.ReadAllTextAsync(file, cancellationToken),
                        ReadJsonOptions);
                    if (job is not null &&
                        (string.Equals(job.Id, key, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(job.VoiceId, key, StringComparison.OrdinalIgnoreCase)))
                    {
                        return (true,
                            $"Задание {job.Id} (голос {job.VoiceId}) в очереди: ждёт сервис voice-trainer.");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Не удалось прочитать задание обучения {File}", file);
                }
            }
        }

        return (false, $"Задание обучения «{key}» не найдено.");
    }

    private static string FormatStatus(VoiceTrainingStatusDto status)
    {
        var stateText = status.State?.ToLowerInvariant() switch
        {
            "queued" => "в очереди",
            "preparing" => "подготовка записей",
            "transcribing" => "распознавание речи",
            "training" => "обучение",
            "exporting" => "экспорт модели",
            "completed" => "готово",
            "failed" => "ошибка",
            _ => status.State ?? "неизвестно"
        };

        var builder = new StringBuilder();
        builder.Append($"Задание {status.Id} (голос {status.VoiceId}): {stateText}");
        if (status.Progress is not null)
            builder.Append($" ({status.Progress.Value * 100:0}%)");
        if (!string.IsNullOrWhiteSpace(status.Message))
            builder.Append($" — {status.Message}");
        if (!string.IsNullOrWhiteSpace(status.ModelFile))
            builder.Append($". Модель: {status.ModelFile}");
        if (string.Equals(status.State, "completed", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(status.VoiceId))
        {
            builder.Append($". Голос доступен в `/talk` как `{status.VoiceId}`");
        }
        if (!string.IsNullOrWhiteSpace(status.LogTail) &&
            string.Equals(status.State, "failed", StringComparison.OrdinalIgnoreCase))
        {
            var tail = status.LogTail.Length > 700 ? status.LogTail[^700..] : status.LogTail;
            builder.Append($". Последние строки лога: {tail}");
        }

        return builder.ToString();
    }

    private static string DeriveVoiceId(SessionUser user)
    {
        var source = !string.IsNullOrWhiteSpace(user.Username)
            ? user.Username
            : !string.IsNullOrWhiteSpace(user.DisplayName)
                ? user.DisplayName
                : "voice" + user.UserId;
        var cleaned = Regex.Replace(source.Trim().ToLowerInvariant(), "[^a-z0-9_-]", string.Empty)
            .TrimStart('-', '_');
        if (cleaned.Length < 2)
            cleaned = "voice" + user.UserId;
        return cleaned.Length > 24 ? cleaned[..24] : cleaned;
    }

    private string CreateJobId(string voiceId)
    {
        var baseId = $"{voiceId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        var candidate = baseId;
        var suffix = 2;
        while (File.Exists(Path.Combine(_jobsPath, candidate + ".json")) ||
               File.Exists(Path.Combine(_statusPath, candidate + ".json")))
        {
            candidate = $"{baseId}-{suffix++}";
        }

        return candidate;
    }

    private static List<SessionUser> ResolveUsers(
        List<RecordedSession> sessions,
        string query)
    {
        var idQuery = ExtractUserId(query);
        if (idQuery is not null)
        {
            return sessions
                .Where(s => s.User.UserId.ToString() == idQuery)
                .Select(s => s.User)
                .DistinctBy(u => u.UserId)
                .ToList();
        }

        var name = query.TrimStart('@');
        var byUsername = sessions
            .Where(s => string.Equals(s.User.Username, name, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.User)
            .DistinctBy(u => u.UserId)
            .ToList();
        if (byUsername.Count > 0)
            return byUsername;

        return sessions
            .Where(s => string.Equals(s.User.DisplayName, name, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.User)
            .DistinctBy(u => u.UserId)
            .ToList();
    }

    private static string? ExtractUserId(string query)
    {
        var match = Regex.Match(query, @"^<@!?(\d+)>$");
        if (match.Success)
            return match.Groups[1].Value;

        var trimmed = query.Trim();
        return trimmed.All(char.IsDigit) && trimmed.Length > 0 ? trimmed : null;
    }

    private List<RecordedSession> ReadSessions()
    {
        var result = new List<RecordedSession>();
        if (!Directory.Exists(_samplesPath))
            return result;

        foreach (var directory in Directory.EnumerateDirectories(_samplesPath, "session_*"))
        {
            var metadataPath = Path.Combine(directory, "session.json");
            if (!File.Exists(metadataPath))
                continue;

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
                var root = document.RootElement;
                if (!TryGetProperty(root, "Users", out var users) || users.ValueKind != JsonValueKind.Array)
                    continue;

                var sessionName = Path.GetFileName(directory);
                foreach (var entry in users.EnumerateArray())
                {
                    var userIdText = GetPropertyText(entry, "UserId");
                    if (!ulong.TryParse(userIdText, out var userId))
                        continue;

                    var username = GetPropertyText(entry, "Username") ?? string.Empty;
                    var displayName = GetPropertyText(entry, "DisplayName") ?? username;
                    var fileName = GetPropertyText(entry, "FileName");
                    if (string.IsNullOrWhiteSpace(fileName))
                        continue;

                    var safeFileName = Path.GetFileName(fileName.Trim());
                    if (!string.Equals(safeFileName, fileName.Trim(), StringComparison.Ordinal))
                        continue;

                    var audioPath = Path.Combine(directory, safeFileName);
                    if (!File.Exists(audioPath))
                        continue;

                    result.Add(new RecordedSession(
                        sessionName,
                        new SessionUser(userId, username, displayName)));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Не удалось прочитать метаданные сессии {Path}", metadataPath);
            }
        }

        return result;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
            return true;

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetPropertyText(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private sealed record SessionUser(ulong UserId, string Username, string DisplayName);

    private sealed record RecordedSession(string SessionName, SessionUser User);

    private sealed class VoiceTrainingStatusDto
    {
        public string? Id { get; set; }
        public string? VoiceId { get; set; }
        public string? State { get; set; }
        public string? Message { get; set; }
        public double? Progress { get; set; }
        public string? ModelFile { get; set; }
        public string? Error { get; set; }
        public string? LogTail { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    private sealed class VoiceTrainingJobDto
    {
        public string? Id { get; set; }
        public string? VoiceId { get; set; }
    }
}
