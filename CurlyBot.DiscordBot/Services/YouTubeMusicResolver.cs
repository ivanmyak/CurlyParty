using System.Diagnostics;
using System.Text.Json;
using CurlyBot.Contracts.Music;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Получает метаданные ролика или плейлиста YouTube через <c>yt-dlp</c>.
/// </summary>
public sealed class YouTubeMusicResolver
{
    private readonly string _ytDlpPath;
    private readonly int _maxPlaylistItems;
    private readonly int _resolveTimeoutSeconds;
    private readonly ILogger<YouTubeMusicResolver> _logger;

    /// <summary>Конструктор сервиса разбора ссылок YouTube.</summary>
    /// <param name="configuration">Конфигурация приложения (секция <c>Music</c>).</param>
    /// <param name="logger">Журнал сервиса.</param>
    public YouTubeMusicResolver(
        IConfiguration configuration,
        ILogger<YouTubeMusicResolver> logger)
    {
        _logger = logger;
        var ytDlp = configuration["Music:YtDlpPath"];
        _ytDlpPath = string.IsNullOrWhiteSpace(ytDlp) ? "yt-dlp" : ytDlp;
        _maxPlaylistItems = configuration.GetValue<int?>("Music:MaxPlaylistItems") ?? 100;
        if (_maxPlaylistItems <= 0)
            _maxPlaylistItems = 100;
        _resolveTimeoutSeconds = configuration.GetValue<int?>("Music:ResolveTimeoutSeconds") ?? 60;
        if (_resolveTimeoutSeconds <= 0)
            _resolveTimeoutSeconds = 60;
    }

    /// <summary>
    ///     Разбирает ссылку YouTube и возвращает трек или список треков плейлиста.
    /// </summary>
    /// <param name="url">Нормализованная ссылка YouTube.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Название источника и список треков.</returns>
    /// <exception cref="InvalidOperationException">yt-dlp не смог разобрать ссылку.</exception>
    /// <exception cref="TimeoutException">yt-dlp не ответил за отведённое время.</exception>
    public async Task<MusicPlaylist> ResolveAsync(string url, CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _ytDlpPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--flat-playlist");
        startInfo.ArgumentList.Add("--dump-single-json");
        startInfo.ArgumentList.Add("--no-warnings");
        startInfo.ArgumentList.Add("--no-progress");
        startInfo.ArgumentList.Add("--socket-timeout");
        startInfo.ArgumentList.Add("15");
        startInfo.ArgumentList.Add(url);

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Не удалось запустить yt-dlp. Проверьте установку в контейнере.", ex);
        }

        if (process is null)
            throw new InvalidOperationException("Не удалось запустить yt-dlp.");

        using (process)
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(_resolveTimeoutSeconds));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                throw new TimeoutException($"YouTube не ответил за {_resolveTimeoutSeconds} сек.");
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0)
            {
                _logger.LogWarning(
                    "[MUSIC] yt-dlp завершился с кодом {ExitCode} для {Url}: {Error}",
                    process.ExitCode,
                    url,
                    stderr.Trim());
                throw new InvalidOperationException(DescribeYtDlpError(stderr));
            }

            return ParseInfo(url, stdout, _maxPlaylistItems);
        }
    }

    /// <summary>
    ///     Разбирает JSON-вывод <c>yt-dlp --flat-playlist --dump-single-json</c>.
    ///     Выделен в отдельный метод, чтобы проверять разбор без запуска процесса.
    /// </summary>
    /// <param name="sourceUrl">Исходная ссылка на случай, если JSON не содержит URL ролика.</param>
    /// <param name="json">JSON-вывод yt-dlp.</param>
    /// <param name="maxItems">Максимальное число треков плейлиста.</param>
    /// <returns>Разобранный список треков.</returns>
    public static MusicPlaylist ParseInfo(string sourceUrl, string json, int maxItems)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("yt-dlp вернул неожиданный ответ.");

        var type = TryGetString(root, "_type");
        var isPlaylist = string.Equals(type, "playlist", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(type, "multi_video", StringComparison.OrdinalIgnoreCase);

        if (isPlaylist || root.TryGetProperty("entries", out var entriesElement) &&
            entriesElement.ValueKind == JsonValueKind.Array)
        {
            var allTracks = new List<MusicTrack>();
            if (root.TryGetProperty("entries", out entriesElement) &&
                entriesElement.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var entry in entriesElement.EnumerateArray())
                {
                    index++;
                    if (entry.ValueKind != JsonValueKind.Object)
                        continue;

                    var entryUrl = BuildEntryUrl(entry);
                    if (string.IsNullOrWhiteSpace(entryUrl))
                        continue;

                    allTracks.Add(CreateTrack(entry, entryUrl, $"Трек {index}"));
                }
            }

            var title = TryGetString(root, "title") ?? "Плейлист YouTube";
            if (allTracks.Count == 0)
                throw new InvalidOperationException($"Плейлист «{title}» пуст или недоступен.");

            var limit = maxItems > 0 ? maxItems : allTracks.Count;
            var selected = allTracks.Count > limit
                ? allTracks.GetRange(0, limit)
                : allTracks;

            return new MusicPlaylist(title, selected, IsPlaylist: true, TotalCount: allTracks.Count);
        }

        var url = TryGetString(root, "webpage_url") ?? TryGetString(root, "original_url") ?? sourceUrl;
        var track = CreateTrack(root, url, "Без названия");
        return new MusicPlaylist(track.Title, new[] { track }, IsPlaylist: false, TotalCount: 1);
    }

    private static MusicTrack CreateTrack(JsonElement element, string url, string fallbackTitle)
    {
        var title = TryGetString(element, "title");
        if (string.IsNullOrWhiteSpace(title))
            title = fallbackTitle;

        var author = TryGetString(element, "uploader") ?? TryGetString(element, "channel");
        var duration = TryGetDouble(element, "duration");

        return new MusicTrack(
            title.Trim(),
            url,
            duration is > 0 ? TimeSpan.FromSeconds(duration.Value) : null,
            author);
    }

    private static string? BuildEntryUrl(JsonElement entry)
    {
        var url = TryGetString(entry, "url") ?? TryGetString(entry, "webpage_url");
        if (!string.IsNullOrWhiteSpace(url) &&
            (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            return url;
        }

        var id = TryGetString(entry, "id");
        return string.IsNullOrWhiteSpace(id) ? null : $"https://www.youtube.com/watch?v={id}";
    }

    private static string? TryGetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static double? TryGetDouble(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static string DescribeYtDlpError(string stderr)
    {
        var line = stderr
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
            ?? stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

        if (string.IsNullOrWhiteSpace(line))
            return "yt-dlp не смог обработать ссылку.";

        if (line.Length > 300)
            line = line[..300] + "…";
        return line;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // ignored
        }
    }
}
