using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using CurlyBot.Contracts.Tts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>Пользователь Discord, для которого есть сохранённые сессии записи голоса.</summary>
/// <param name="UserId">Идентификатор пользователя Discord.</param>
/// <param name="Username">Имя пользователя Discord.</param>
/// <param name="DisplayName">Отображаемое имя пользователя Discord.</param>
/// <param name="SessionCount">Количество сессий с записями пользователя.</param>
public sealed record RecordedVoiceUser(ulong UserId, string Username, string DisplayName, int SessionCount);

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

    private const int DiscordMessageLimit = 1900;

    private static readonly HashSet<string> BuiltInVoiceIds = new(
        TtsVoices.All.Select(v => v.Id),
        StringComparer.OrdinalIgnoreCase);

    private readonly string _samplesPath;
    private readonly string _jobsPath;
    private readonly string _statusPath;
    private readonly string _workPath;
    private readonly string _cancelPath;
    private readonly string _modelsPath;
    private readonly int _defaultEpochs;
    private readonly int _maxEpochs;
    private readonly ILogger<VoiceTrainingService> _logger;
    private readonly IdentityServiceClient? _identity;

    /// <summary>Создаёт сервис обучения голосов.</summary>
    /// <param name="configuration">Конфигурация приложения.</param>
    /// <param name="logger">Журнал сервиса.</param>
    /// <param name="identity">Клиент IdentityService для разрешения связанных аккаунтов; может отсутствовать в тестах.</param>
    public VoiceTrainingService(
        IConfiguration configuration,
        ILogger<VoiceTrainingService> logger,
        IdentityServiceClient? identity = null)
    {
        _logger = logger;
        _identity = identity;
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
        _workPath = Path.Combine(trainingPath, "work");
        _cancelPath = Path.Combine(trainingPath, "cancel");

        var models = configuration["Tts:ModelsPath"];
        _modelsPath = Path.GetFullPath(string.IsNullOrWhiteSpace(models)
            ? Path.Combine("models", "tts-models")
            : models);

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

        var (selectedUser, resolveError) = await ResolveRecordedUserAsync(sessions, query, cancellationToken);
        if (selectedUser is null)
            return (false, resolveError ?? $"Пользователь «{query}» не найден в сохранённых сессиях записи.");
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

    /// <summary>
    ///     Возвращает пользователей, для которых есть сохранённые сессии записи голоса.
    ///     Используется автодополнением параметра <c>user</c> команды <c>/voice-train</c>.
    /// </summary>
    /// <returns>Список записанных пользователей с количеством сессий.</returns>
    public IReadOnlyList<RecordedVoiceUser> GetRecordedUsers()
    {
        return ReadSessions()
            .GroupBy(s => s.User.UserId)
            .Select(group =>
            {
                var latest = group
                    .OrderBy(s => s.SessionName, StringComparer.Ordinal)
                    .Last()
                    .User;
                var sessionCount = group
                    .Select(s => s.SessionName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                return new RecordedVoiceUser(latest.UserId, latest.Username, latest.DisplayName, sessionCount);
            })
            .OrderBy(u => u.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    ///     Перепроверяет историю обучения: удаляет завершённые записи, чьи модели
    ///     больше не лежат в каталоге моделей, и осиротевшие файлы заданий,
    ///     для которых уже есть терминальный статус. Активные задания не трогает.
    /// </summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Признак успеха и сообщение для пользователя.</returns>
    public async Task<(bool Ok, string Message)> RefreshAsync(
        CancellationToken cancellationToken = default)
    {
        var statusFiles = await ReadStatusFilesAsync(cancellationToken);
        var jobFiles = await ReadJobFilesAsync(cancellationToken);

        var activeStatusIds = statusFiles
            .Where(entry => IsActiveState(entry.Status.State))
            .Select(entry => entry.Status.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var terminalStatusIds = statusFiles
            .Where(entry => !IsActiveState(entry.Status.State))
            .Select(entry => entry.Status.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var removedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removedVoices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removedStatuses = 0;
        var keptActiveStatuses = 0;

        foreach (var (path, status) in statusFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsActiveState(status.State))
            {
                keptActiveStatuses++;
                continue;
            }

            if (!string.Equals(status.State, "completed", StringComparison.OrdinalIgnoreCase))
                continue;

            if (IsVoiceModelPresent(status.VoiceId, status.ModelFile))
                continue;

            if (!TryDeleteFile(path))
                continue;

            removedStatuses++;
            if (!string.IsNullOrWhiteSpace(status.Id))
                removedIds.Add(status.Id);
            if (!string.IsNullOrWhiteSpace(status.VoiceId))
                removedVoices.Add(status.VoiceId);
        }

        var removedJobs = 0;
        foreach (var (path, job) in jobFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(job.Id))
                continue;

            if (!removedIds.Contains(job.Id) && !terminalStatusIds.Contains(job.Id))
                continue;

            if (TryDeleteFile(path))
                removedJobs++;
        }

        var removedWorkDirs = 0;
        foreach (var id in removedIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryDeleteWorkDirectory(id))
                removedWorkDirs++;
        }

        var customVoices = new TtsVoiceCatalog(_modelsPath).GetVoices()
            .Count(v => !BuiltInVoiceIds.Contains(v.Id));
        var pendingJobs = jobFiles.Count(entry =>
            !string.IsNullOrWhiteSpace(entry.Job.Id) &&
            !activeStatusIds.Contains(entry.Job.Id!) &&
            !terminalStatusIds.Contains(entry.Job.Id!));

        var summary = new StringBuilder("🔄 **Перепроверка обучения**");
        summary.Append($"\nЗаписей статусов: {statusFiles.Count}, заданий в очереди: {jobFiles.Count}.");
        if (removedStatuses == 0 && removedJobs == 0)
        {
            summary.Append("\nУстаревших завершённых записей без моделей не найдено.");
        }
        else
        {
            summary.Append($"\nУдалено устаревших статусов: {removedStatuses}, " +
                           $"файлов заданий: {removedJobs}, рабочих каталогов: {removedWorkDirs}.");
            if (removedVoices.Count > 0)
            {
                var voices = string.Join(", ", removedVoices.OrderBy(v => v, StringComparer.OrdinalIgnoreCase));
                summary.Append($" Затронутые голоса: {voices}.");
            }
        }

        summary.Append($"\nАктивных заданий: {keptActiveStatuses + pendingJobs}, " +
                       $"доступных кастомных моделей: {customVoices}.");

        return (true, summary.ToString());
    }

    /// <summary>
    ///     Очищает завершённые записи обучения (статусы, оставшиеся файлы заданий
    ///     и рабочие каталоги) для указанного голоса или для всех голосов.
    ///     Активные и ожидающие задания не удаляются.
    /// </summary>
    /// <param name="voice">Идентификатор голоса для фильтра; пустое — все голоса.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Признак успеха и сообщение для пользователя.</returns>
    public async Task<(bool Ok, string Message)> ClearAsync(
        string? voice = null,
        CancellationToken cancellationToken = default)
    {
        var filter = string.IsNullOrWhiteSpace(voice) ? null : voice.Trim();
        var statusFiles = await ReadStatusFilesAsync(cancellationToken);
        var jobFiles = await ReadJobFilesAsync(cancellationToken);

        var activeStatusIds = statusFiles
            .Where(entry => IsActiveState(entry.Status.State))
            .Select(entry => entry.Status.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var removedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removedVoices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removedStatuses = 0;
        var keptActiveStatuses = 0;

        foreach (var (path, status) in statusFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!MatchesVoiceFilter(filter, status.VoiceId))
                continue;

            if (IsActiveState(status.State))
            {
                keptActiveStatuses++;
                continue;
            }

            if (!TryDeleteFile(path))
                continue;

            removedStatuses++;
            if (!string.IsNullOrWhiteSpace(status.Id))
                removedIds.Add(status.Id);
            if (!string.IsNullOrWhiteSpace(status.VoiceId))
                removedVoices.Add(status.VoiceId);
        }

        var removedJobs = 0;
        foreach (var (path, job) in jobFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(job.Id) || !removedIds.Contains(job.Id))
                continue;

            if (MatchesVoiceFilter(filter, job.VoiceId) && TryDeleteFile(path))
                removedJobs++;
        }

        var removedWorkDirs = 0;
        foreach (var id in removedIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryDeleteWorkDirectory(id))
                removedWorkDirs++;
        }

        var keptActiveJobs = jobFiles.Count(entry =>
            !string.IsNullOrWhiteSpace(entry.Job.Id) &&
            !activeStatusIds.Contains(entry.Job.Id!) &&
            !removedIds.Contains(entry.Job.Id!) &&
            MatchesVoiceFilter(filter, entry.Job.VoiceId));
        var keptActive = keptActiveStatuses + keptActiveJobs;

        var summary = new StringBuilder("🧹 **Очистка памяти обучения**");
        if (filter is not null)
            summary.Append($" (голос `{filter}`)");
        summary.Append('.');

        if (removedStatuses == 0 && removedJobs == 0)
        {
            summary.Append("\nЗавершённых записей для очистки не найдено.");
        }
        else
        {
            summary.Append($"\nУдалено статусов: {removedStatuses}, файлов заданий: {removedJobs}, " +
                           $"рабочих каталогов: {removedWorkDirs}.");
            if (removedVoices.Count > 0)
            {
                var voices = string.Join(", ", removedVoices.OrderBy(v => v, StringComparer.OrdinalIgnoreCase));
                summary.Append($" Затронутые голоса: {voices}.");
            }
        }

        if (keptActive > 0)
            summary.Append($"\nАктивные и ожидающие задания не тронуты: {keptActive}.");

        return (true, summary.ToString());
    }

    /// <summary>
    ///     Отменяет текущее или указанное задание обучения: создаёт файл-маркер отмены
    ///     для сервиса <c>voice-trainer</c>, переводит статус в <c>cancelled</c>
    ///     и убирает задание из очереди. Запущенный процесс обучения завершается
    ///     сервисом <c>voice-trainer</c> при обнаружении маркера.
    /// </summary>
    /// <param name="jobId">ID задания или идентификатор голоса; пустое — текущее или первое в очереди задание.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Признак успеха и сообщение для пользователя.</returns>
    public async Task<(bool Ok, string Message)> CancelAsync(
        string? jobId = null,
        CancellationToken cancellationToken = default)
    {
        var key = string.IsNullOrWhiteSpace(jobId) ? null : jobId.Trim();
        if (key is not null && key.StartsWith("job:", StringComparison.OrdinalIgnoreCase))
            key = key[4..].Trim();
        if (key is { Length: 0 })
            key = null;

        var statusFiles = await ReadStatusFilesAsync(cancellationToken);
        var jobFiles = await ReadJobFilesAsync(cancellationToken);

        var activeStatuses = statusFiles
            .Where(entry => IsActiveState(entry.Status.State))
            .ToList();
        var activeStatusIds = activeStatuses
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Status.Id))
            .Select(entry => entry.Status.Id!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string? targetStatusPath = null;
        VoiceTrainingStatusDto? targetStatus = null;
        string? targetJobPath = null;
        VoiceTrainingJobDto? targetJob = null;

        if (key is null)
        {
            var active = activeStatuses
                .Where(entry => IsRunningState(entry.Status.State))
                .OrderByDescending(entry => entry.Status.UpdatedAt ?? DateTimeOffset.MinValue)
                .FirstOrDefault();
            if (active.Status is null)
            {
                active = activeStatuses
                    .OrderByDescending(entry => entry.Status.UpdatedAt ?? DateTimeOffset.MinValue)
                    .FirstOrDefault();
            }

            if (active.Status is not null)
            {
                targetStatus = active.Status;
                targetStatusPath = active.Path;
            }
            else
            {
                var terminalStatusIds = statusFiles
                    .Where(entry => !IsActiveState(entry.Status.State))
                    .Select(entry => entry.Status.Id)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var pending = jobFiles
                    .Where(entry => !string.IsNullOrWhiteSpace(entry.Job.Id) &&
                                    !activeStatusIds.Contains(entry.Job.Id!) &&
                                    !terminalStatusIds.Contains(entry.Job.Id!))
                    .OrderBy(entry => entry.Job.CreatedAt ?? string.Empty, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (pending.Job is null)
                    return (false, "Активных и ожидающих заданий обучения нет.");
                targetJob = pending.Job;
                targetJobPath = pending.Path;
            }
        }
        else
        {
            var activeById = activeStatuses.FirstOrDefault(entry =>
                string.Equals(entry.Status.Id, key, StringComparison.OrdinalIgnoreCase));
            if (activeById.Status is not null)
            {
                targetStatus = activeById.Status;
                targetStatusPath = activeById.Path;
            }
            else
            {
                var pendingById = jobFiles.FirstOrDefault(entry =>
                    string.Equals(entry.Job.Id, key, StringComparison.OrdinalIgnoreCase));
                if (pendingById.Job is not null && !activeStatusIds.Contains(pendingById.Job.Id!))
                {
                    var knownStatus = statusFiles
                        .Where(entry => string.Equals(entry.Status.Id, pendingById.Job.Id, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(entry => entry.Status.UpdatedAt ?? DateTimeOffset.MinValue)
                        .FirstOrDefault();
                    if (knownStatus.Status is null || IsActiveState(knownStatus.Status.State))
                    {
                        targetJob = pendingById.Job;
                        targetJobPath = pendingById.Path;
                    }
                    else
                    {
                        return (false,
                            $"Задание обучения «{key}» уже завершено ({FormatState(knownStatus.Status.State)}).");
                    }
                }
            }

            if (targetStatus is null && targetJob is null)
            {
                var byVoiceStatus = activeStatuses
                    .Where(entry => string.Equals(entry.Status.VoiceId, key, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(entry => entry.Status.UpdatedAt ?? DateTimeOffset.MinValue)
                    .FirstOrDefault();
                if (byVoiceStatus.Status is not null)
                {
                    targetStatus = byVoiceStatus.Status;
                    targetStatusPath = byVoiceStatus.Path;
                }
                else
                {
                    var byVoiceJob = jobFiles
                        .Where(entry => string.Equals(entry.Job.VoiceId, key, StringComparison.OrdinalIgnoreCase) &&
                                        !string.IsNullOrWhiteSpace(entry.Job.Id) &&
                                        !activeStatusIds.Contains(entry.Job.Id!))
                        .OrderBy(entry => entry.Job.CreatedAt ?? string.Empty, StringComparer.Ordinal)
                        .FirstOrDefault();
                    if (byVoiceJob.Job is not null)
                    {
                        var knownStatus = statusFiles
                            .Where(entry => string.Equals(entry.Status.Id, byVoiceJob.Job.Id, StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(entry => entry.Status.UpdatedAt ?? DateTimeOffset.MinValue)
                            .FirstOrDefault();
                        if (knownStatus.Status is null || IsActiveState(knownStatus.Status.State))
                        {
                            targetJob = byVoiceJob.Job;
                            targetJobPath = byVoiceJob.Path;
                        }
                    }
                }
            }

            if (targetStatus is null && targetJob is null)
            {
                var finished = statusFiles
                    .Where(entry => string.Equals(entry.Status.Id, key, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(entry.Status.VoiceId, key, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(entry => entry.Status.UpdatedAt ?? DateTimeOffset.MinValue)
                    .FirstOrDefault();
                if (finished.Status is not null)
                {
                    return (false,
                        $"Задание обучения «{key}» уже завершено ({FormatState(finished.Status.State)}).");
                }

                return (false, $"Задание обучения «{key}» не найдено.");
            }
        }

        var id = (targetStatus?.Id ?? targetJob?.Id)?.Trim();
        var voiceId = targetStatus?.VoiceId ?? targetJob?.VoiceId;
        if (string.IsNullOrWhiteSpace(id))
            return (false, "Не удалось определить задание для отмены.");
        if (!string.Equals(id, Path.GetFileName(id), StringComparison.Ordinal))
            return (false, "Некорректный идентификатор задания.");

        var wasActive = targetStatus is not null;
        var previousState = targetStatus?.State;
        var jobFile = jobFiles.FirstOrDefault(entry =>
            string.Equals(entry.Job.Id, id, StringComparison.OrdinalIgnoreCase));
        var jobFilePath = targetJobPath ?? jobFile.Path;

        try
        {
            Directory.CreateDirectory(_cancelPath);
            await File.WriteAllTextAsync(
                Path.Combine(_cancelPath, id + ".cancel"),
                DateTimeOffset.UtcNow.ToString("O"),
                cancellationToken);

            var status = targetStatus ?? new VoiceTrainingStatusDto
            {
                Id = id,
                VoiceId = targetJob?.VoiceId ?? string.Empty,
                UserId = targetJob?.UserId,
                Username = targetJob?.Username,
                DisplayName = targetJob?.DisplayName,
                Sessions = targetJob?.Sessions,
                Epochs = targetJob?.Epochs,
                RequestedBy = targetJob?.RequestedBy,
                CreatedAt = targetJob?.CreatedAt,
                Progress = 0.0
            };
            status.Id = id;
            status.State = "cancelled";
            status.Message = wasActive
                ? "Обучение отменено пользователем."
                : "Задание отменено до начала обучения.";
            status.Error = null;
            status.UpdatedAt = DateTimeOffset.UtcNow;

            Directory.CreateDirectory(_statusPath);
            var statusPath = targetStatusPath ?? Path.Combine(_statusPath, id + ".json");
            var tempPath = statusPath + ".tmp";
            await File.WriteAllTextAsync(
                tempPath,
                JsonSerializer.Serialize(status, JobJsonOptions),
                cancellationToken);
            File.Move(tempPath, statusPath, overwrite: true);

            if (!string.IsNullOrEmpty(jobFilePath))
                TryDeleteFile(jobFilePath);

            if (!wasActive)
                TryDeleteWorkDirectory(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Не удалось отменить задание обучения {JobId}", id);
            return (false, $"Не удалось отменить задание обучения: {ex.Message}");
        }

        _logger.LogInformation(
            "Отменено задание обучения {JobId}: voice={VoiceId}, active={WasActive}",
            id, voiceId, wasActive);

        return wasActive
            ? (true, $"Отмена задания `{id}` (голос `{voiceId ?? "?"}`) запрошена: " +
                     $"текущее обучение ({FormatState(previousState)}) будет остановлено.")
            : (true, $"Задание `{id}` (голос `{voiceId ?? "?"}`) отменено и удалено из очереди.");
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

        var statuses = await ReadStatusesAsync(cancellationToken);
        var matchedStatus = statuses
            .Where(s => string.Equals(s.Id, key, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(s.VoiceId, key, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.UpdatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();

        if (matchedStatus is not null)
            return (true, FormatStatus(matchedStatus));

        var jobs = await ReadJobsAsync(cancellationToken);
        var matchedJob = jobs.FirstOrDefault(job =>
            string.Equals(job.Id, key, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(job.VoiceId, key, StringComparison.OrdinalIgnoreCase));
        if (matchedJob is not null)
        {
            return (true,
                $"Задание {matchedJob.Id} (голос {matchedJob.VoiceId}) в очереди: ждёт сервис voice-trainer.");
        }

        return (false, $"Задание обучения «{key}» не найдено.");
    }

    /// <summary>
    ///     Показывает все задания обучения (очередь, ход выполнения и последние
    ///     результаты) и установленные обученные голоса. Для обученного голоса
    ///     проверяет, появились ли у его владельца новые сессии записи, которых не
    ///     было в последнем обучении, и помечает такой голос «можно обновить».
    /// </summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Признак успеха и готовый текст списка для Discord.</returns>
    public async Task<(bool Ok, string Message)> ListJobsAsync(
        CancellationToken cancellationToken = default)
    {
        var jobs = await ReadJobsAsync(cancellationToken);
        var statuses = await ReadStatusesAsync(cancellationToken);
        var sessions = ReadSessions();

        var latestStatuses = statuses
            .Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .GroupBy(s => s.Id!, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(s => s.UpdatedAt ?? DateTimeOffset.MinValue).First())
            .ToList();
        var statusIds = latestStatuses
            .Select(s => s.Id!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pendingJobs = jobs
            .Where(j => !string.IsNullOrWhiteSpace(j.Id) && !statusIds.Contains(j.Id!))
            .OrderBy(j => j.CreatedAt ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        var builder = new StringBuilder();
        builder.AppendLine("**Задания обучения голосов**");

        var activeStatuses = latestStatuses
            .Where(s => IsActiveState(s.State))
            .OrderByDescending(s => s.UpdatedAt ?? DateTimeOffset.MinValue)
            .ToList();
        var finishedStatuses = latestStatuses
            .Where(s => !IsActiveState(s.State))
            .OrderByDescending(s => s.UpdatedAt ?? DateTimeOffset.MinValue)
            .ToList();

        var jobLines = new List<string>();
        jobLines.AddRange(activeStatuses.Select(s => FormatJobLine(s, null)));
        jobLines.AddRange(pendingJobs.Select(j => FormatJobLine(null, j)));
        jobLines.AddRange(finishedStatuses.Select(s => FormatJobLine(s, null)));

        if (jobLines.Count == 0)
        {
            builder.AppendLine("Заданий пока нет.");
        }
        else
        {
            const int maxJobLines = 15;
            foreach (var line in jobLines.Take(maxJobLines))
                builder.AppendLine(line);
            if (jobLines.Count > maxJobLines)
                builder.AppendLine($"… и ещё {jobLines.Count - maxJobLines} заданий (не показаны).");
        }

        builder.AppendLine();
        builder.AppendLine("**Кастомные голоса**");
        var customVoices = new TtsVoiceCatalog(_modelsPath).GetVoices()
            .Where(v => !BuiltInVoiceIds.Contains(v.Id))
            .OrderBy(v => v.Id, StringComparer.Ordinal)
            .ToList();
        if (customVoices.Count == 0)
        {
            builder.AppendLine("Обученных голосов пока нет.");
        }
        else
        {
            foreach (var voice in customVoices)
            {
                cancellationToken.ThrowIfCancellationRequested();
                builder.AppendLine(FormatCustomVoiceLine(voice, latestStatuses, jobs, sessions));
            }
        }

        var message = builder.ToString().TrimEnd();
        if (message.Length > DiscordMessageLimit)
        {
            message = message[..(DiscordMessageLimit - 20)].TrimEnd() + "\n… список обрезан";
        }

        return (true, message);
    }

    private static string FormatJobLine(VoiceTrainingStatusDto? status, VoiceTrainingJobDto? job)
    {
        var id = status?.Id ?? job?.Id ?? "?";
        var voiceId = status?.VoiceId ?? job?.VoiceId ?? "?";
        if (status is null)
        {
            var queued = $"• `{id}` — голос `{voiceId}`: в очереди (ждёт voice-trainer)";
            if (!string.IsNullOrWhiteSpace(job?.UserId))
                queued += $", пользователь {job!.UserId}";
            return queued;
        }

        var line = new StringBuilder($"• `{id}` — голос `{voiceId}`: {FormatState(status.State)}");
        if (status.Progress is not null)
            line.Append($" ({status.Progress.Value * 100:0}%)");
        if (!string.IsNullOrWhiteSpace(status.Message))
            line.Append($" — {Truncate(status.Message, 120)}");
        if (!string.IsNullOrWhiteSpace(status.Error) &&
            !string.Equals(status.State, "failed", StringComparison.OrdinalIgnoreCase))
        {
            line.Append($" — ошибка: {Truncate(status.Error, 120)}");
        }

        return line.ToString();
    }

    private static string FormatCustomVoiceLine(
        TtsVoice voice,
        IReadOnlyList<VoiceTrainingStatusDto> statuses,
        IReadOnlyList<VoiceTrainingJobDto> jobs,
        IReadOnlyList<RecordedSession> sessions)
    {
        var line = new StringBuilder($"• `{voice.Id}` (`{voice.ModelFile}`)");

        var activeStatus = statuses
            .Where(s => string.Equals(s.VoiceId, voice.Id, StringComparison.OrdinalIgnoreCase) &&
                        IsActiveState(s.State))
            .OrderByDescending(s => s.UpdatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
        if (activeStatus is not null)
        {
            line.Append($" — обновляется: `{activeStatus.Id}` ({FormatState(activeStatus.State)})");
            return line.ToString();
        }

        var activeJob = jobs
            .Where(j => string.Equals(j.VoiceId, voice.Id, StringComparison.OrdinalIgnoreCase))
            .OrderBy(j => j.CreatedAt ?? string.Empty, StringComparer.Ordinal)
            .FirstOrDefault();
        if (activeJob is not null)
        {
            line.Append($" — обновляется: `{activeJob.Id}` (в очереди)");
            return line.ToString();
        }

        var ownerStatus = statuses
            .Where(s => string.Equals(s.VoiceId, voice.Id, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(s.UserId))
            .OrderByDescending(s => s.UpdatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
        if (ownerStatus?.UserId is null || !ulong.TryParse(ownerStatus.UserId, out var ownerId))
        {
            line.Append(" — владелец неизвестен (нет данных о пользователе в статусе обучения)");
            return line.ToString();
        }

        var usedSessions = new HashSet<string>(
            ownerStatus.Sessions ?? [],
            StringComparer.OrdinalIgnoreCase);
        var currentSessions = sessions
            .Where(s => s.User.UserId == ownerId)
            .Select(s => s.SessionName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();
        var newSessions = currentSessions
            .Where(s => !usedSessions.Contains(s))
            .ToList();

        var ownerLabel = string.IsNullOrWhiteSpace(ownerStatus.DisplayName)
            ? ownerId.ToString()
            : $"{ownerStatus.DisplayName} ({ownerId})";
        line.Append($" — владелец: {ownerLabel}");
        if (newSessions.Count > 0)
        {
            var sample = string.Join(", ", newSessions.Take(3));
            if (newSessions.Count > 3)
                sample += $" и ещё {newSessions.Count - 3}";
            line.Append($" — **можно обновить**: новых сессий {newSessions.Count} ({sample})");
        }
        else
        {
            line.Append($" — актуален (учтено сессий: {currentSessions.Count})");
        }

        return line.ToString();
    }

    private static bool IsActiveState(string? state) =>
        state?.ToLowerInvariant() is "queued" or "preparing" or "transcribing" or "training" or "exporting";

    private static bool IsRunningState(string? state) =>
        state?.ToLowerInvariant() is "preparing" or "transcribing" or "training" or "exporting";

    private static string FormatState(string? state) => state?.ToLowerInvariant() switch
    {
        "queued" => "в очереди",
        "preparing" => "подготовка записей",
        "transcribing" => "распознавание речи",
        "training" => "обучение",
        "exporting" => "экспорт модели",
        "completed" => "готово",
        "failed" => "ошибка",
        "cancelled" => "отменено",
        _ => state ?? "неизвестно"
    };

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";

    private static string FormatStatus(VoiceTrainingStatusDto status)
    {
        var stateText = FormatState(status.State);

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

    private async Task<(SessionUser? User, string? Error)> ResolveRecordedUserAsync(
        List<RecordedSession> sessions,
        string query,
        CancellationToken cancellationToken)
    {
        var parsed = AccountQuery.Parse(Platforms.Discord, query);
        if (parsed.Platform == Platforms.Discord)
        {
            var localMatches = ResolveUsers(sessions, parsed);
            if (localMatches.Count == 1)
                return (localMatches[0], null);
            if (localMatches.Count > 1)
            {
                var variants = string.Join(", ", localMatches.Select(m => $"{m.Username} ({m.UserId})"));
                return (null, $"Найдено несколько пользователей: {variants}. Укажите Discord ID.");
            }
        }

        if (parsed.Platform == Platforms.Telegram || !parsed.PlatformExplicit)
            return await ResolveViaIdentityAsync(sessions, query, cancellationToken);

        return (null, $"Пользователь «{query}» не найден в сохранённых сессиях записи.");
    }

    private async Task<(SessionUser? User, string? Error)> ResolveViaIdentityAsync(
        List<RecordedSession> sessions,
        string query,
        CancellationToken cancellationToken)
    {
        if (_identity is null)
            return (null, $"Пользователь «{query}» не найден в сохранённых сессиях записи.");

        FindAccountsResponse found;
        try
        {
            found = await _identity.FindAccountsAsync(query, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка поиска пользователя обучения {Query} в IdentityService", query);
            return (null, "Сервис пользователей временно недоступен. Попробуйте позже.");
        }

        var explicitPlatform = AccountQuery.DetectExplicitPlatform(query);
        var candidates = explicitPlatform is null
            ? found.Accounts
            : found.Accounts
                .Where(a => string.Equals(a.Platform, explicitPlatform, StringComparison.OrdinalIgnoreCase))
                .ToArray();

        var people = AccountPeople.Group(candidates);
        if (people.Count == 0)
            return (null, $"Пользователь «{query}» не найден в сохранённых сессиях записи.");
        if (people.Count > 1)
        {
            var variants = string.Join(", ", people.Select(person => AccountPeople.Describe(person)));
            return (null, $"Найдено несколько пользователей: {variants}. Укажите точнее.");
        }

        var accounts = new List<AccountDto>(people[0]);
        var representative = AccountPeople.Representative(people[0], Platforms.Discord);
        try
        {
            var profile = await _identity.GetProfileAsync(
                representative.Platform,
                representative.ExternalId,
                cancellationToken);
            if (profile is not null)
            {
                accounts.Add(profile.Account);
                accounts.AddRange(profile.LinkedAccounts);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось загрузить профиль пользователя обучения {Query}", query);
        }

        var recordedById = sessions
            .Select(s => s.User)
            .GroupBy(u => u.UserId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(u => u.Username, StringComparer.Ordinal).First());
        var matchedIds = accounts
            .Where(a => string.Equals(Platforms.Normalize(a.Platform), Platforms.Discord, StringComparison.OrdinalIgnoreCase))
            .Select(a => ulong.TryParse(a.ExternalId, out var id) ? id : 0UL)
            .Where(id => id != 0 && recordedById.ContainsKey(id))
            .Distinct()
            .ToList();

        if (matchedIds.Count == 0)
            return (null, $"У пользователя «{query}» нет сохранённых сессий записи.");
        if (matchedIds.Count > 1)
        {
            var variants = string.Join(", ", matchedIds.Select(id => $"{recordedById[id].Username} ({id})"));
            return (null, $"Найдено несколько пользователей с записями: {variants}. Укажите Discord ID.");
        }

        return (recordedById[matchedIds[0]], null);
    }

    private static List<SessionUser> ResolveUsers(
        List<RecordedSession> sessions,
        ParsedAccountQuery query)
    {
        if (query.Kind == AccountQueryKind.ExternalId)
        {
            return sessions
                .Where(s => s.User.UserId.ToString() == query.Value)
                .Select(s => s.User)
                .DistinctBy(u => u.UserId)
                .ToList();
        }

        var normalized = AccountQuery.NormalizeUsername(query.Value);
        var byUsername = sessions
            .Where(s => string.Equals(
                AccountQuery.NormalizeUsername(s.User.Username),
                normalized,
                StringComparison.Ordinal))
            .Select(s => s.User)
            .DistinctBy(u => u.UserId)
            .ToList();
        if (byUsername.Count > 0)
            return byUsername;

        return sessions
            .Where(s => string.Equals(
                AccountQuery.NormalizeUsername(s.User.DisplayName),
                normalized,
                StringComparison.Ordinal))
            .Select(s => s.User)
            .DistinctBy(u => u.UserId)
            .ToList();
    }

    private async Task<List<VoiceTrainingStatusDto>> ReadStatusesAsync(CancellationToken cancellationToken)
        => (await ReadStatusFilesAsync(cancellationToken))
            .Select(entry => entry.Status)
            .ToList();

    private async Task<List<VoiceTrainingJobDto>> ReadJobsAsync(CancellationToken cancellationToken)
        => (await ReadJobFilesAsync(cancellationToken))
            .Select(entry => entry.Job)
            .ToList();

    private async Task<List<(string Path, VoiceTrainingStatusDto Status)>> ReadStatusFilesAsync(
        CancellationToken cancellationToken)
    {
        var statuses = new List<(string Path, VoiceTrainingStatusDto Status)>();
        if (!Directory.Exists(_statusPath))
            return statuses;

        foreach (var file in Directory.EnumerateFiles(_statusPath, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var status = JsonSerializer.Deserialize<VoiceTrainingStatusDto>(
                    await File.ReadAllTextAsync(file, cancellationToken),
                    ReadJsonOptions);
                if (status is not null)
                    statuses.Add((file, status));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Не удалось прочитать статус обучения {File}", file);
            }
        }

        return statuses;
    }

    private async Task<List<(string Path, VoiceTrainingJobDto Job)>> ReadJobFilesAsync(
        CancellationToken cancellationToken)
    {
        var jobs = new List<(string Path, VoiceTrainingJobDto Job)>();
        if (!Directory.Exists(_jobsPath))
            return jobs;

        foreach (var file in Directory.EnumerateFiles(_jobsPath, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var job = JsonSerializer.Deserialize<VoiceTrainingJobDto>(
                    await File.ReadAllTextAsync(file, cancellationToken),
                    ReadJsonOptions);
                if (job is not null)
                    jobs.Add((file, job));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Не удалось прочитать задание обучения {File}", file);
            }
        }

        return jobs;
    }

    private bool IsVoiceModelPresent(string? voiceId, string? modelFile)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(modelFile))
            candidates.Add(Path.GetFileName(modelFile.Trim()));
        if (!string.IsNullOrWhiteSpace(voiceId))
            candidates.Add($"ru_RU-{voiceId.Trim().ToLowerInvariant()}-medium.onnx");

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            var path = Path.Combine(_modelsPath, candidate);
            if (File.Exists(path) && File.Exists(path + ".json"))
                return true;
        }

        return false;
    }

    private static bool MatchesVoiceFilter(string? filter, string? voiceId)
        => string.IsNullOrWhiteSpace(filter) ||
           string.Equals(filter, voiceId, StringComparison.OrdinalIgnoreCase);

    private bool TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return true;

            File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось удалить файл обучения {File}", path);
            return false;
        }
    }

    private bool TryDeleteWorkDirectory(string id)
    {
        if (string.IsNullOrWhiteSpace(id) ||
            !string.Equals(id, Path.GetFileName(id), StringComparison.Ordinal))
        {
            return false;
        }

        var path = Path.Combine(_workPath, id);
        if (!Directory.Exists(path))
            return false;

        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось удалить рабочий каталог обучения {Path}", path);
            return false;
        }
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
        public string? RequestedBy { get; set; }
        public string? UserId { get; set; }
        public string? Username { get; set; }
        public string? DisplayName { get; set; }
        public string[]? Sessions { get; set; }
        public int? Epochs { get; set; }
        public string? CreatedAt { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    private sealed class VoiceTrainingJobDto
    {
        public string? Id { get; set; }
        public string? VoiceId { get; set; }
        public string? UserId { get; set; }
        public string? Username { get; set; }
        public string? DisplayName { get; set; }
        public string[]? Sessions { get; set; }
        public int? Epochs { get; set; }
        public string? RequestedBy { get; set; }
        public string? CreatedAt { get; set; }
    }
}
