using System.Text.Json;
using Discord.Audio;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Записывает голосовые образцы участников голосового канала Discord.
///     Каждый пользователь пишется в отдельный WAV: входящие потоки Discord уже
///     разделены по пользователям (SSRC → user id), поэтому голоса не смешиваются.
/// </summary>
public sealed class VoiceRecordingService : IAsyncDisposable
{
    private readonly DiscordSocketClient _client;
    private readonly ILogger<VoiceRecordingService> _logger;
    private readonly string _samplesPath;
    private readonly HashSet<string> _adminUsernames;
    private readonly HashSet<ulong> _adminIds;
    private readonly TimeSpan _maxDuration;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private RecordingSession? _session;

    /// <summary>Создаёт службу записи голосовых образцов.</summary>
    /// <param name="client">Клиент Discord.</param>
    /// <param name="configuration">Конфигурация приложения.</param>
    /// <param name="logger">Журнал службы.</param>
    public VoiceRecordingService(
        DiscordSocketClient client,
        IConfiguration configuration,
        ILogger<VoiceRecordingService> logger)
    {
        _client = client;
        _logger = logger;

        var configuredPath = configuration["VoiceTraining:SamplesPath"];
        _samplesPath = Path.GetFullPath(string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine("Data", "voice-samples")
            : configuredPath);

        var admins = configuration.GetSection("VoiceTraining:AdminUsernames").Get<string[]>();
        if (admins is null || admins.Length == 0)
            admins = new[] { "curly_fox" };

        _adminUsernames = admins
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _adminIds = configuration.GetSection("VoiceTraining:AdminUserIds")
            .Get<ulong[]>()?
            .ToHashSet() ?? new HashSet<ulong>();

        var maxMinutes = configuration.GetValue<int?>("VoiceTraining:MaxRecordingMinutes") ?? 60;
        _maxDuration = TimeSpan.FromMinutes(Math.Clamp(maxMinutes, 1, 480));
    }

    /// <summary>Идёт ли сейчас запись.</summary>
    public bool IsRecording => _session is not null;

    /// <summary>Проверяет, разрешена ли пользователю запись голоса.</summary>
    /// <param name="user">Пользователь Discord.</param>
    /// <returns><see langword="true"/>, если пользователь — администратор записи.</returns>
    public bool IsAdmin(SocketUser user)
        => _adminIds.Contains(user.Id) ||
           _adminUsernames.Contains(user.Username) ||
           (!string.IsNullOrWhiteSpace(user.GlobalName) && _adminUsernames.Contains(user.GlobalName));

    /// <summary>Подключается к голосовому каналу пользователя и начинает запись.</summary>
    /// <param name="admin">Пользователь, запустивший запись (должен находиться в голосовом канале).</param>
    /// <returns>Результат запуска с сообщением для пользователя.</returns>
    public async Task<(bool Ok, string Message)> StartAsync(SocketGuildUser admin)
    {
        if (admin.VoiceChannel is not SocketVoiceChannel channel)
            return (false, "Сначала подключитесь к голосовому каналу.");

        await _gate.WaitAsync();
        try
        {
            if (_session is not null)
                return (false, "Запись уже идёт.");

            var startedAt = DateTimeOffset.Now;
            var sessionDirectory = Path.Combine(
                _samplesPath,
                $"session_{startedAt:yyyyMMdd-HHmmss}");

            IAudioClient audioClient;
            try
            {
                audioClient = await channel.ConnectAsync(selfDeaf: false, selfMute: true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[VOICERECORD] Не удалось подключиться к каналу {Channel}", channel.Name);
                return (false, $"Не удалось подключиться к каналу: {ex.Message}");
            }

            var session = new RecordingSession(
                _client,
                channel,
                audioClient,
                sessionDirectory,
                startedAt,
                _logger);

            _session = session;
            session.Start();

            _logger.LogInformation(
                "[VOICERECORD] Запись запущена: канал {Channel}, инициатор {User}, каталог {Directory}",
                channel.Name,
                admin.Username,
                sessionDirectory);

            _ = AutoStopAsync(session, _maxDuration);

            return (true, $"Запись голоса запущена в канале «{channel.Name}». Остановить: /voice-record stop");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Останавливает запись и сохраняет метаданные сессии.</summary>
    /// <returns>Результат остановки с сообщением для пользователя.</returns>
    public async Task<(bool Ok, string Message)> StopAsync()
    {
        RecordingSession? session;
        await _gate.WaitAsync();
        try
        {
            session = _session;
            _session = null;
        }
        finally
        {
            _gate.Release();
        }

        if (session is null)
            return (false, "Запись сейчас не идёт.");

        var summary = await session.StopAsync();
        _logger.LogInformation(
            "[VOICERECORD] Запись остановлена: пользователей {Users}, длительность {Duration}",
            summary.Users,
            summary.Duration);

        return (true, summary.Users == 0
            ? "Запись остановлена, но никто не говорил — файлы не созданы."
            : $"Запись остановлена: пользователей {summary.Users}, длительность {summary.Duration:mm\\:ss}.");
    }

    private async Task AutoStopAsync(RecordingSession session, TimeSpan maxDuration)
    {
        try
        {
            await Task.Delay(maxDuration, session.StoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await _gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_session, session))
                return;

            _session = null;
        }
        finally
        {
            _gate.Release();
        }

        _logger.LogWarning(
            "[VOICERECORD] Достигнута максимальная длительность записи {Minutes} мин — останавливаем",
            maxDuration.TotalMinutes);
        await session.StopAsync();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        RecordingSession? session;
        await _gate.WaitAsync();
        try
        {
            session = _session;
            _session = null;
        }
        finally
        {
            _gate.Release();
        }

        if (session is not null)
            await session.StopAsync();
    }

    private sealed class RecordingSession
    {
        private readonly DiscordSocketClient _client;
        private readonly SocketVoiceChannel _channel;
        private readonly IAudioClient _audioClient;
        private readonly string _directory;
        private readonly DateTimeOffset _startedAt;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _sync = new();
        private readonly Dictionary<ulong, UserRecording> _users = new();
        private readonly List<Task> _tasks = new();
        private bool _stopped;

        public RecordingSession(
            DiscordSocketClient client,
            SocketVoiceChannel channel,
            IAudioClient audioClient,
            string directory,
            DateTimeOffset startedAt,
            ILogger logger)
        {
            _client = client;
            _channel = channel;
            _audioClient = audioClient;
            _directory = directory;
            _startedAt = startedAt;
            _logger = logger;
        }

        public CancellationToken StoppingToken => _cts.Token;

        public void Start()
        {
            _audioClient.StreamCreated += OnStreamCreated;
            _audioClient.StreamDestroyed += OnStreamDestroyed;

            foreach (var pair in _audioClient.GetStreams())
                AttachUser(pair.Key, pair.Value);
        }

        private Task OnStreamCreated(ulong userId, AudioInStream stream)
        {
            AttachUser(userId, stream);
            return Task.CompletedTask;
        }

        private Task OnStreamDestroyed(ulong userId)
        {
            _logger.LogDebug("[VOICERECORD] Поток пользователя {UserId} закрыт", userId);
            return Task.CompletedTask;
        }

        private void AttachUser(ulong userId, AudioInStream stream)
        {
            if (_cts.IsCancellationRequested)
                return;

            // Записываем только реальных участников канала и не смешиваем ботов.
            var member = _channel.Users.FirstOrDefault(user => user.Id == userId);
            if (member is null || member.IsBot)
            {
                _logger.LogDebug(
                    "[VOICERECORD] Пользователь {UserId} не найден в канале или является ботом — пропускаем",
                    userId);
                return;
            }

            lock (_sync)
            {
                if (_users.ContainsKey(userId))
                    return;

                var filePath = Path.Combine(_directory, $"{userId}.wav");
                var recording = new UserRecording(userId, member.Username, member.DisplayName, filePath);
                _users[userId] = recording;

                var task = Task.Run(() => CaptureAsync(recording, stream, _cts.Token));
                _tasks.Add(task);
            }

            _logger.LogInformation(
                "[VOICERECORD] Начата запись пользователя {User} ({UserId})",
                member.Username,
                userId);
        }

        private async Task CaptureAsync(UserRecording recording, AudioInStream stream, CancellationToken token)
        {
            try
            {
                // Discord.Net отдаёт из AudioInStream уже расшифрованный и
                // декодированный PCM: 48 кГц, 2 канала, 16 бит.
                using var writer = new PcmWavWriter(recording.FilePath);

                while (!token.IsCancellationRequested)
                {
                    if (stream.AvailableFrames == 0)
                    {
                        await Task.Delay(20, token);
                        continue;
                    }

                    var frame = await stream.ReadFrameAsync(token);
                    if (frame.Payload is null || frame.Payload.Length == 0)
                        continue;

                    if (recording.AudioBytes == 0)
                    {
                        _logger.LogInformation(
                            "[VOICERECORD] Получен первый аудиокадр от {User} ({UserId}, {Bytes} байт)",
                            recording.Username,
                            recording.UserId,
                            frame.Payload.Length);
                    }

                    writer.Write(frame.Payload, 0, frame.Payload.Length);
                    recording.AddAudioBytes(frame.Payload.Length);
                }
            }
            catch (OperationCanceledException)
            {
                // штатная остановка записи
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "[VOICERECORD] Ошибка записи пользователя {UserId}",
                    recording.UserId);
            }
        }

        public async Task<(int Users, TimeSpan Duration)> StopAsync()
        {
            if (_stopped)
                return (0, TimeSpan.Zero);

            _stopped = true;
            _cts.Cancel();

            _audioClient.StreamCreated -= OnStreamCreated;
            _audioClient.StreamDestroyed -= OnStreamDestroyed;

            Task[] tasks;
            lock (_sync)
                tasks = _tasks.ToArray();

            try
            {
                await Task.WhenAll(tasks);
            }
            catch
            {
                // задачи уже логируют свои ошибки
            }

            try
            {
                await _audioClient.StopAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[VOICERECORD] Ошибка отключения от канала {Channel}", _channel.Name);
            }

            var saved = new List<RecordedUser>();
            lock (_sync)
            {
                foreach (var recording in _users.Values)
                {
                    var bytes = recording.AudioBytes;
                    _logger.LogInformation(
                        "[VOICERECORD] Пользователь {User} ({UserId}): получено {Bytes} байт аудио",
                        recording.Username,
                        recording.UserId,
                        bytes);

                    // Минимальная длина ~1 секунда, чтобы не плодить пустые файлы.
                    if (bytes < 48000 * 4)
                    {
                        if (File.Exists(recording.FilePath))
                        {
                            try { File.Delete(recording.FilePath); } catch { }
                        }

                        continue;
                    }

                    saved.Add(new RecordedUser(
                        recording.UserId,
                        recording.Username,
                        recording.DisplayName,
                        Path.GetFileName(recording.FilePath),
                        recording.AudioBytes));
                }
            }

            var duration = DateTimeOffset.Now - _startedAt;
            if (saved.Count > 0)
            {
                try
                {
                    Directory.CreateDirectory(_directory);
                    var metadata = new SessionMetadata(
                        _startedAt,
                        DateTimeOffset.Now,
                        _channel.Guild.Id,
                        _channel.Id,
                        _channel.Name,
                        saved);

                    await File.WriteAllTextAsync(
                        Path.Combine(_directory, "session.json"),
                        JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }),
                        CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[VOICERECORD] Не удалось сохранить метаданные сессии");
                }
            }
            else if (Directory.Exists(_directory))
            {
                try { Directory.Delete(_directory, recursive: true); } catch { }
            }

            return (saved.Count, duration);
        }
    }

    private sealed class UserRecording(ulong userId, string username, string displayName, string filePath)
    {
        private long _audioBytes;

        public ulong UserId { get; } = userId;
        public string Username { get; } = username;
        public string DisplayName { get; } = displayName;
        public string FilePath { get; } = filePath;

        public long AudioBytes
        {
            get => Interlocked.Read(ref _audioBytes);
        }

        public void AddAudioBytes(int count) => Interlocked.Add(ref _audioBytes, count);
    }

    private sealed record RecordedUser(
        ulong UserId,
        string Username,
        string DisplayName,
        string FileName,
        long AudioBytes);

    private sealed record SessionMetadata(
        DateTimeOffset StartedAt,
        DateTimeOffset StoppedAt,
        ulong GuildId,
        ulong ChannelId,
        string ChannelName,
        List<RecordedUser> Users);
}
