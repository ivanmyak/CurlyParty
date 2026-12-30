using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>Сохранённый список сообщений о музыке с временем их удаления.</summary>
internal sealed class PersistedAnnouncementState
{
    /// <summary>Отслеживаемые сообщения.</summary>
    public List<PersistedAnnouncement> Messages { get; set; } = new();
}

/// <summary>Отслеживаемое сообщение о воспроизводимом треке.</summary>
internal sealed class PersistedAnnouncement
{
    /// <summary>Идентификатор канала, в котором отправлено сообщение.</summary>
    public ulong ChannelId { get; set; }

    /// <summary>Идентификатор сообщения.</summary>
    public ulong MessageId { get; set; }

    /// <summary>Момент, когда сообщение должно быть удалено (UTC).</summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>Число неудачных попыток удаления.</summary>
    public int Attempts { get; set; }
}

/// <summary>
///     Хранит сообщения о музыке и время их удаления в JSON-файле, чтобы очистка
///     переживала перезапуск бота и контейнера. Запись идёт атомарно через временный файл.
/// </summary>
internal sealed class MusicAnnouncementStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _fileLock = new();
    private readonly ILogger _logger;
    private PersistedAnnouncementState _state;

    /// <summary>Создаёт хранилище и загружает сохранённое состояние.</summary>
    /// <param name="filePath">Путь к файлу состояния.</param>
    /// <param name="logger">Журнал сервиса.</param>
    public MusicAnnouncementStore(string filePath, ILogger logger)
    {
        FilePath = Path.GetFullPath(filePath);
        _logger = logger;
        _state = Load();
    }

    /// <summary>Путь к файлу состояния.</summary>
    public string FilePath { get; }

    /// <summary>Добавляет сообщение с временем удаления или обновляет существующую запись.</summary>
    /// <param name="channelId">Идентификатор канала.</param>
    /// <param name="messageId">Идентификатор сообщения.</param>
    /// <param name="expiresAtUtc">Момент удаления в UTC.</param>
    public void Add(ulong channelId, ulong messageId, DateTime expiresAtUtc)
    {
        lock (_fileLock)
        {
            _state.Messages.RemoveAll(m => m.ChannelId == channelId && m.MessageId == messageId);
            _state.Messages.Add(new PersistedAnnouncement
            {
                ChannelId = channelId,
                MessageId = messageId,
                ExpiresAtUtc = DateTime.SpecifyKind(expiresAtUtc, DateTimeKind.Utc)
            });
            SaveLocked();
        }
    }

    /// <summary>Возвращает сообщения, срок жизни которых истёк к указанному моменту.</summary>
    /// <param name="utcNow">Текущий момент в UTC.</param>
    /// <returns>Копии просроченных записей.</returns>
    public List<PersistedAnnouncement> GetExpired(DateTime utcNow)
    {
        lock (_fileLock)
        {
            var moment = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
            return _state.Messages
                .Where(m => m.ExpiresAtUtc <= moment)
                .Select(Clone)
                .ToList();
        }
    }

    /// <summary>Удаляет запись о сообщении.</summary>
    /// <param name="channelId">Идентификатор канала.</param>
    /// <param name="messageId">Идентификатор сообщения.</param>
    public void Remove(ulong channelId, ulong messageId)
    {
        lock (_fileLock)
        {
            if (_state.Messages.RemoveAll(m => m.ChannelId == channelId && m.MessageId == messageId) > 0)
                SaveLocked();
        }
    }

    /// <summary>Увеличивает счётчик неудачных попыток удаления сообщения.</summary>
    /// <param name="channelId">Идентификатор канала.</param>
    /// <param name="messageId">Идентификатор сообщения.</param>
    /// <returns>Новое число попыток.</returns>
    public int IncrementAttempts(ulong channelId, ulong messageId)
    {
        lock (_fileLock)
        {
            var record = _state.Messages.FirstOrDefault(
                m => m.ChannelId == channelId && m.MessageId == messageId);
            if (record is null)
                return 0;

            record.Attempts++;
            SaveLocked();
            return record.Attempts;
        }
    }

    private PersistedAnnouncementState Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return new PersistedAnnouncementState();

            var json = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(json))
                return new PersistedAnnouncementState();

            return JsonSerializer.Deserialize<PersistedAnnouncementState>(json, JsonOptions)
                   ?? new PersistedAnnouncementState();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[MUSIC] Не удалось загрузить список сообщений для очистки из {Path}",
                FilePath);
            return new PersistedAnnouncementState();
        }
    }

    private void SaveLocked()
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var json = JsonSerializer.Serialize(_state, JsonOptions);
            var tempPath = FilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[MUSIC] Не удалось сохранить список сообщений для очистки в {Path}",
                FilePath);
        }
    }

    private static PersistedAnnouncement Clone(PersistedAnnouncement source)
        => new()
        {
            ChannelId = source.ChannelId,
            MessageId = source.MessageId,
            ExpiresAtUtc = source.ExpiresAtUtc,
            Attempts = source.Attempts
        };
}
