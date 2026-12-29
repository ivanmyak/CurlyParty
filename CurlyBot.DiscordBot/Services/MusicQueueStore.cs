using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>Сохранённое состояние музыкальных очередей всех серверов.</summary>
internal sealed class PersistedMusicState
{
    /// <summary>Очереди по серверам Discord.</summary>
    public List<PersistedGuildQueue> Guilds { get; set; } = new();
}

/// <summary>Сохранённая музыкальная очередь одного сервера Discord.</summary>
internal sealed class PersistedGuildQueue
{
    /// <summary>Идентификатор сервера.</summary>
    public ulong GuildId { get; set; }

    /// <summary>Идентификатор голосового канала воспроизведения.</summary>
    public ulong VoiceChannelId { get; set; }

    /// <summary>Название голосового канала на случай смены идентификатора.</summary>
    public string? VoiceChannelName { get; set; }

    /// <summary>Состояние воспроизведения (Playing, Paused, Stopped, Idle).</summary>
    public MusicPlaybackState State { get; set; } = MusicPlaybackState.Idle;

    /// <summary>Текущий трек.</summary>
    public PersistedQueueEntry? Current { get; set; }

    /// <summary>Очередь следующих треков.</summary>
    public List<PersistedQueueEntry> Upcoming { get; set; } = new();

    /// <summary>История воспроизведения (от старых к новым).</summary>
    public List<PersistedQueueEntry> History { get; set; } = new();
}

/// <summary>Сохранённая запись музыкальной очереди.</summary>
internal sealed class PersistedQueueEntry
{
    /// <summary>Название трека.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Ссылка на трек YouTube.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Длительность трека в тиках.</summary>
    public long? DurationTicks { get; set; }

    /// <summary>Автор или канал.</summary>
    public string? Author { get; set; }

    /// <summary>Имя пользователя, добавившего трек.</summary>
    public string? RequesterName { get; set; }

    /// <summary>Название исходного ролика или плейлиста.</summary>
    public string? PlaylistTitle { get; set; }

    /// <summary>Идентификатор текстового канала для уведомлений «сейчас играет».</summary>
    public ulong? AnnounceChannelId { get; set; }
}

/// <summary>
///     Читает и сохраняет музыкальные очереди в JSON-файл, чтобы они переживали
///     перезапуск бота и контейнера. Запись идёт атомарно через временный файл.
/// </summary>
/// <param name="filePath">Путь к файлу состояния.</param>
/// <param name="logger">Журнал сервиса.</param>
internal sealed class MusicQueueStore(string filePath, ILogger logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _fileLock = new();

    /// <summary>Путь к файлу состояния.</summary>
    public string FilePath { get; } = Path.GetFullPath(filePath);

    /// <summary>Загружает сохранённое состояние; при ошибке возвращает пустое.</summary>
    /// <returns>Сохранённое состояние очередей.</returns>
    public PersistedMusicState Load()
    {
        lock (_fileLock)
        {
            try
            {
                if (!File.Exists(FilePath))
                    return new PersistedMusicState();

                var json = File.ReadAllText(FilePath);
                if (string.IsNullOrWhiteSpace(json))
                    return new PersistedMusicState();

                return JsonSerializer.Deserialize<PersistedMusicState>(json, JsonOptions)
                       ?? new PersistedMusicState();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[VOICEMUSIC] Не удалось загрузить сохранённые очереди из {Path}", FilePath);
                return new PersistedMusicState();
            }
        }
    }

    /// <summary>Атомарно сохраняет состояние очередей в файл.</summary>
    /// <param name="state">Состояние для сохранения.</param>
    public void Save(PersistedMusicState state)
    {
        lock (_fileLock)
        {
            try
            {
                var directory = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                var json = JsonSerializer.Serialize(state, JsonOptions);
                var tempPath = FilePath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[VOICEMUSIC] Не удалось сохранить очереди в {Path}", FilePath);
            }
        }
    }
}
