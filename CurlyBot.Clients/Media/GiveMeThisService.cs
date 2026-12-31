using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using CurlyBot.Contracts.Music;

namespace CurlyBot.Clients.Media;

/// <summary>
///     Общее ядро команды <c>/give_me_this</c> для Discord- и Telegram-ботов:
///     определяет тип материала по ссылке, скачивает аудио или видео через
///     Яндекс.Музыку / <c>yt-dlp</c>, при необходимости склеивает файлы <c>ffmpeg</c>
///     и упаковывает результат в архив. Отправку файлов выполняет платформа.
/// </summary>
public sealed class GiveMeThisService
{
    private const string SupportedFormatsList = "mp3, m4a, ogg (аудио) или mp4 (видео)";
    private readonly YouTubeMusicResolver _youtube;
    private readonly YandexMusicResolver _yandex;
    private readonly ILogger<GiveMeThisService> _logger;
    private readonly HttpClient _httpClient;
    private readonly string _ytDlpPath;
    private readonly string _ffmpegPath;
    private readonly int _downloadTimeoutSeconds;

    /// <summary>Создаёт сервис скачивания материала по ссылке.</summary>
    /// <param name="configuration">Конфигурация приложения (секции <c>Music</c> и <c>GiveMeThis</c>).</param>
    /// <param name="youtube">Сервис разбора ссылок YouTube через yt-dlp.</param>
    /// <param name="yandex">Сервис разбора и получения аудиопотока Яндекс.Музыки.</param>
    /// <param name="logger">Журнал сервиса.</param>
    public GiveMeThisService(
        IConfiguration configuration,
        YouTubeMusicResolver youtube,
        YandexMusicResolver yandex,
        ILogger<GiveMeThisService> logger)
    {
        _youtube = youtube;
        _yandex = yandex;
        _logger = logger;

        var ytDlp = configuration["Music:YtDlpPath"];
        _ytDlpPath = string.IsNullOrWhiteSpace(ytDlp) ? "yt-dlp" : ytDlp;
        var ffmpeg = configuration["Music:FfmpegPath"];
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpeg) ? "ffmpeg" : ffmpeg;

        var timeout = configuration.GetValue<int?>("GiveMeThis:DownloadTimeoutSeconds") ?? 900;
        _downloadTimeoutSeconds = timeout > 0 ? timeout : 900;

        _httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    ///     Проверяет ссылку, разбирает материал и формирует план скачивания либо
    ///     возвращает пользователю пояснение с недостающим выбором формата.
    /// </summary>
    /// <param name="link">Ссылка YouTube или Яндекс.Музыки.</param>
    /// <param name="formatValue">Выбранный формат (<c>mp3</c>, <c>m4a</c>, <c>ogg</c>, <c>mp4</c>).</param>
    /// <param name="items">Номера файлов плейлиста (например, <c>1, 3, 5-8</c>); пусто — все.</param>
    /// <param name="merge">Склеивать ли выбранные материалы в один файл.</param>
    /// <param name="archive">Упаковывать ли результат в архив.</param>
    /// <param name="archiveFormatValue">Формат архива (<c>zip</c> или <c>tar_gz</c>).</param>
    /// <param name="displayName">Имя пользователя для запасного имени файла.</param>
    /// <param name="timestamp">Момент запроса для запасного имени файла.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Готовый план и ответ пользователю.</returns>
    public async Task<GiveMeThisPrepareResult> PrepareAsync(
        string link,
        string? formatValue,
        string? items,
        bool merge,
        bool archive,
        string? archiveFormatValue,
        string displayName,
        DateTime timestamp,
        CancellationToken cancellationToken = default)
    {
        if (!MusicLink.TryNormalize(link, out var normalizedLink))
        {
            return new GiveMeThisPrepareResult(
                false,
                "Поддерживаются ссылки YouTube (youtube.com, youtu.be, music.youtube.com) и Яндекс.Музыки (music.yandex.ru).");
        }

        if (!GiveMeThisOptions.TryParseFormat(formatValue, out var requestedFormat))
        {
            return new GiveMeThisPrepareResult(
                false,
                $"Неизвестный формат. Доступны: {SupportedFormatsList}.");
        }

        var isYandex = MusicLink.IsYandexMusicUrl(normalizedLink);
        var isAudioOnly = isYandex || MusicLink.IsYouTubeMusicUrl(normalizedLink);

        if (isAudioOnly && requestedFormat == GiveMeThisFormat.Mp4)
        {
            return new GiveMeThisPrepareResult(
                false,
                "По ссылке аудиоматериал — видео из него скачать нельзя. Доступные форматы: mp3, m4a, ogg.");
        }

        MusicPlaylist playlist;
        try
        {
            playlist = isYandex
                ? await _yandex.ResolveAsync(normalizedLink, cancellationToken)
                : await _youtube.ResolveAsync(normalizedLink, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GIVEMETHIS] Не удалось разобрать ссылку {Link}", normalizedLink);
            return new GiveMeThisPrepareResult(
                false,
                $"Не удалось получить информацию по ссылке: {ex.Message}");
        }

        if (playlist.Tracks.Count == 0)
            return new GiveMeThisPrepareResult(false, "По ссылке не найдено ни одного материала.");

        if (!isAudioOnly && requestedFormat is null)
        {
            var info = new StringBuilder();
            info.Append("По ссылке видеоматериал «").Append(playlist.Title).Append('»');
            var duration = TotalDuration(playlist.Tracks);
            if (duration is not null)
                info.Append(" (длительность ").Append(FormatDuration(duration.Value)).Append(')');
            if (playlist.IsPlaylist)
                info.Append(", файлов: ").Append(playlist.Tracks.Count);
            info.Append(". Укажите, как его скачать: **mp4** — видео, либо **mp3**, **m4a**, **ogg** — только аудио. ");
            info.Append("Повторите команду с параметром format (например, format: mp3).");
            return new GiveMeThisPrepareResult(false, info.ToString());
        }

        var format = requestedFormat ?? GiveMeThisFormat.Mp3;

        if (!TrackSelection.TrySelect(items, playlist.Tracks.Count, out var indices, out var selectionError))
            return new GiveMeThisPrepareResult(false, selectionError ?? "Не удалось разобрать номера файлов.");

        var archiveMode = archive
            ? GiveMeThisOptions.ParseArchive(archiveFormatValue ?? "zip")
            : GiveMeThisArchive.None;
        if (archive && archiveMode == GiveMeThisArchive.None)
            archiveMode = GiveMeThisArchive.Zip;

        var selectedTracks = indices
            .Select(index => (Number: index + 1, Track: playlist.Tracks[index]))
            .ToList();
        var baseName = GiveMeThisNames.BuildBaseName(playlist.Title, displayName, timestamp);

        var plan = new GiveMeThisPlan(
            normalizedLink,
            playlist,
            selectedTracks,
            format,
            merge,
            archiveMode,
            isYandex,
            baseName);

        var response = new StringBuilder();
        response.Append(isAudioOnly ? "Аудиоматериал " : "Материал ");
        response.Append("«").Append(playlist.Title).Append("»: ");
        response.Append(selectedTracks.Count).Append(" файл(ов), формат ").Append(format.DisplayName()).Append(". ");
        if (merge)
            response.Append("Склею выбранное в один файл. ");
        if (archiveMode != GiveMeThisArchive.None)
            response.Append("Упакую результат в архив ").Append(archiveMode.ArchiveExtension().TrimStart('.')).Append(". ");

        if (playlist.IsPlaylist || playlist.Tracks.Count > 1)
        {
            response.Append("Номера для параметра items:\n");
            response.Append(BuildTrackListPreview(playlist.Tracks));
            response.Append('\n');
            if (playlist.TotalCount > playlist.Tracks.Count)
                response.Append("Показаны первые ").Append(playlist.Tracks.Count).Append(" из ").Append(playlist.TotalCount).Append(".\n");
        }

        response.Append(merge || archiveMode != GiveMeThisArchive.None
            ? "Готовый результат придёт отдельным сообщением."
            : "Файлы будут приходить по мере готовности.");

        return new GiveMeThisPrepareResult(true, response.ToString(), plan);
    }

    /// <summary>
    ///     Скачивает материал по подготовленному плану и передаёт готовые файлы
    ///     через <paramref name="deliverAsync" />. Временные файлы удаляются автоматически.
    /// </summary>
    /// <param name="plan">План скачивания из <see cref="PrepareAsync" />.</param>
    /// <param name="deliverAsync">Обработчик отправки готового файла пользователю.</param>
    /// <param name="reportErrorAsync">Необязательный обработчик текстовых сообщений об ошибках.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Задача скачивания и отправки.</returns>
    public async Task DownloadAsync(
        GiveMeThisPlan plan,
        Func<GiveMeThisFile, Task> deliverAsync,
        Func<string, Task>? reportErrorAsync = null,
        CancellationToken cancellationToken = default)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "curlybot-givemethis", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(workDir);
            var numbered = plan.Playlist.IsPlaylist || plan.Tracks.Count > 1;
            var streaming = !plan.Merge && plan.Archive == GiveMeThisArchive.None;
            var files = new List<string>();

            foreach (var (number, track) in plan.Tracks)
            {
                string produced;
                try
                {
                    produced = await ProduceTrackAsync(
                        workDir,
                        number,
                        track,
                        plan.Format,
                        plan.IsYandex,
                        numbered,
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[GIVEMETHIS] Не удалось получить трек {Track} ({Url})", track.Title, track.Url);
                    if (reportErrorAsync is not null)
                        await reportErrorAsync($"Не удалось подготовить «{track.Title}»: {ex.Message}");
                    continue;
                }

                if (streaming)
                {
                    await deliverAsync(new GiveMeThisFile(produced, $"«{track.Title}»"));
                    TryDelete(produced);
                }
                else
                {
                    files.Add(produced);
                }
            }

            if (files.Count == 0)
            {
                if (!streaming && reportErrorAsync is not null)
                    await reportErrorAsync("Не удалось подготовить ни одного файла.");
                return;
            }

            if (plan.Merge)
            {
                var merged = await MergeAsync(workDir, plan.BaseName, files, plan.Format, cancellationToken);
                foreach (var file in files)
                    TryDelete(file);
                files.Clear();
                files.Add(merged);
            }

            if (plan.Archive != GiveMeThisArchive.None)
            {
                var archivePath = Path.Combine(workDir, plan.BaseName + plan.Archive.ArchiveExtension());
                CreateArchive(files, archivePath, plan.Archive);
                var caption = plan.Merge
                    ? $"«{plan.Playlist.Title}» — объединённый файл в архиве"
                    : $"«{plan.Playlist.Title}» — архив ({files.Count} файл(ов))";
                await deliverAsync(new GiveMeThisFile(archivePath, caption));
                TryDelete(archivePath);
                return;
            }

            if (plan.Merge)
            {
                await deliverAsync(new GiveMeThisFile(
                    files[0],
                    $"«{plan.Playlist.Title}» — объединённый файл"));
            }

            _logger.LogInformation(
                "[GIVEMETHIS] Завершено: link={Link}, title={Title}",
                plan.Link,
                plan.Playlist.Title);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[GIVEMETHIS] Ошибка обработки ссылки {Link}", plan.Link);
            if (reportErrorAsync is not null)
                await reportErrorAsync($"Не удалось подготовить материал: {ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                    Directory.Delete(workDir, recursive: true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[GIVEMETHIS] Не удалось удалить временную папку {Dir}", workDir);
            }
        }
    }

    private async Task<string> ProduceTrackAsync(
        string workDir,
        int number,
        MusicTrack track,
        GiveMeThisFormat format,
        bool isYandex,
        bool numbered,
        CancellationToken cancellationToken)
    {
        var safeTitle = GiveMeThisNames.Sanitize(track.Title, maxLength: 80);
        if (string.IsNullOrWhiteSpace(safeTitle))
            safeTitle = $"track_{number}";
        var stem = numbered ? $"{number:D2} - {safeTitle}" : safeTitle;
        var outputPath = Path.Combine(workDir, stem + "." + format.Extension());

        _logger.LogInformation(
            "[GIVEMETHIS] Получение трека {Number}: {Title} в {Format} ({Url})",
            number,
            track.Title,
            format.DisplayName(),
            track.Url);

        if (isYandex)
        {
            if (format == GiveMeThisFormat.Mp4)
                throw new InvalidOperationException("Для Яндекс.Музыки доступно только аудио.");

            var streamUrl = await _yandex.ResolveStreamUrlAsync(track.Url, cancellationToken);
            var sourcePath = Path.Combine(workDir, stem + ".source.mp3");
            try
            {
                await DownloadToFileAsync(streamUrl, sourcePath, cancellationToken);
                if (format == GiveMeThisFormat.Mp3)
                    File.Move(sourcePath, outputPath, overwrite: true);
                else
                    await TranscodeAsync(sourcePath, outputPath, format, cancellationToken);
            }
            finally
            {
                TryDelete(sourcePath);
            }

            return outputPath;
        }

        var template = Path.Combine(workDir, stem + ".%(ext)s");
        var args = new List<string>
        {
            "--no-playlist",
            "--no-warnings",
            "--no-progress",
            "--socket-timeout", "15"
        };

        if (format == GiveMeThisFormat.Mp4)
        {
            // H.264/AAC в MP4 — универсальный вариант для встроенного проигрывателя
            // Telegram и Discord; при отсутствии avc1/m4a берём лучший MP4-поток.
            args.AddRange(new[]
            {
                "-f",
                "bv*[ext=mp4][vcodec^=avc1]+ba[ext=m4a]/b[ext=mp4][vcodec^=avc1]/" +
                "bv*[ext=mp4]+ba[ext=m4a]/b[ext=mp4]/bv*+ba/b",
                "--merge-output-format", "mp4",
                "--remux-video", "mp4"
            });
        }
        else
        {
            args.AddRange(new[]
            {
                "-x",
                "--audio-format", format.Extension(),
                "--audio-quality", "0"
            });
        }

        args.AddRange(new[] { "-o", template, track.Url });
        await RunProcessAsync(_ytDlpPath, args, cancellationToken);

        if (!File.Exists(outputPath))
        {
            var found = Directory.EnumerateFiles(workDir)
                .FirstOrDefault(file =>
                {
                    var name = Path.GetFileName(file);
                    return name.StartsWith(stem + ".", StringComparison.Ordinal) &&
                           !name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                           !name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) &&
                           !name.EndsWith(".source.mp3", StringComparison.OrdinalIgnoreCase);
                });
            if (found is null)
                throw new InvalidOperationException($"yt-dlp не создал файл для «{track.Title}».");
            File.Move(found, outputPath, overwrite: true);
        }

        if (format == GiveMeThisFormat.Mp4)
            await EnsureFastStartAsync(outputPath, cancellationToken);

        return outputPath;
    }

    /// <summary>
    ///     Перепаковывает MP4 без перекодирования, чтобы атом <c>moov</c> оказался в начале
    ///     файла: без этого Telegram и Discord не могут проигрывать видео по мере загрузки.
    /// </summary>
    /// <param name="path">Путь к MP4-файлу.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    private async Task EnsureFastStartAsync(string path, CancellationToken cancellationToken)
    {
        var fastStartPath = path + ".faststart.mp4";
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", path,
            "-map", "0",
            "-c", "copy",
            "-movflags", "+faststart",
            fastStartPath
        };
        try
        {
            await RunProcessAsync(_ffmpegPath, args, cancellationToken);
            File.Move(fastStartPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GIVEMETHIS] Не удалось перепаковать MP4 для быстрого воспроизведения: {Path}", path);
            TryDelete(fastStartPath);
        }
    }

    private async Task DownloadToFileAsync(string url, string destinationPath, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_downloadTimeoutSeconds));
        try
        {
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            await using var output = File.Create(destinationPath);
            await input.CopyToAsync(output, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Загрузка файла не завершилась за {_downloadTimeoutSeconds} сек.");
        }
    }

    private async Task TranscodeAsync(
        string inputPath,
        string outputPath,
        GiveMeThisFormat format,
        CancellationToken cancellationToken)
    {
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", inputPath,
            "-vn"
        };
        AddAudioCodecArgs(args, format);
        args.Add(outputPath);
        await RunProcessAsync(_ffmpegPath, args, cancellationToken);
    }

    private async Task<string> MergeAsync(
        string workDir,
        string baseName,
        IReadOnlyList<string> files,
        GiveMeThisFormat format,
        CancellationToken cancellationToken)
    {
        var outputPath = Path.Combine(workDir, baseName + "." + format.Extension());
        if (files.Count == 1)
        {
            if (!string.Equals(Path.GetFullPath(files[0]), Path.GetFullPath(outputPath), StringComparison.Ordinal))
                File.Move(files[0], outputPath, overwrite: true);
            return outputPath;
        }

        var listPath = Path.Combine(workDir, "concat-list.txt");
        var listBuilder = new StringBuilder();
        foreach (var file in files)
        {
            var fullPath = Path.GetFullPath(file).Replace("'", "'\\''");
            listBuilder.Append("file '").Append(fullPath).Append("'\n");
        }

        await File.WriteAllTextAsync(listPath, listBuilder.ToString(), cancellationToken);

        if (format.IsAudio())
        {
            var args = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "concat", "-safe", "0",
                "-i", listPath,
                "-vn"
            };
            AddAudioCodecArgs(args, format);
            args.Add(outputPath);
            await RunProcessAsync(_ffmpegPath, args, cancellationToken);
        }
        else
        {
            try
            {
                var copyArgs = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-f", "concat", "-safe", "0",
                    "-i", listPath,
                    "-c", "copy",
                    "-movflags", "+faststart",
                    outputPath
                };
                await RunProcessAsync(_ffmpegPath, copyArgs, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[GIVEMETHIS] Не удалось склеить видео без перекодирования, перекодирую");
                var encodeArgs = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-f", "concat", "-safe", "0",
                    "-i", listPath,
                    "-c:v", "libx264", "-preset", "veryfast", "-crf", "23",
                    "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-b:a", "192k",
                    "-movflags", "+faststart",
                    outputPath
                };
                await RunProcessAsync(_ffmpegPath, encodeArgs, cancellationToken);
            }
        }

        return outputPath;
    }

    private static void AddAudioCodecArgs(List<string> args, GiveMeThisFormat format)
    {
        switch (format)
        {
            case GiveMeThisFormat.M4a:
                args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart" });
                break;
            case GiveMeThisFormat.Ogg:
                args.AddRange(new[] { "-c:a", "libvorbis", "-q:a", "5" });
                break;
            default:
                args.AddRange(new[] { "-c:a", "libmp3lame", "-b:a", "192k" });
                break;
        }
    }

    private static void CreateArchive(IReadOnlyList<string> files, string archivePath, GiveMeThisArchive archive)
    {
        if (archive == GiveMeThisArchive.Zip)
        {
            using var stream = File.Create(archivePath);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
            foreach (var file in files)
                zip.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
            return;
        }

        if (archive == GiveMeThisArchive.TarGz)
        {
            using var stream = File.Create(archivePath);
            using var gzip = new GZipStream(stream, CompressionLevel.Optimal);
            using var writer = new TarWriter(gzip, TarEntryFormat.Pax);
            foreach (var file in files)
                writer.WriteEntry(file, Path.GetFileName(file));
        }
    }

    private async Task RunProcessAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Не удалось запустить {fileName}: {ex.Message}", ex);
        }

        if (process is null)
            throw new InvalidOperationException($"Не удалось запустить {fileName}.");

        using (process)
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(_downloadTimeoutSeconds));

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                throw new TimeoutException($"{Path.GetFileName(fileName)} не завершился за {_downloadTimeoutSeconds} сек.");
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }

            var stderr = await stderrTask;
            _ = await stdoutTask;
            if (process.ExitCode != 0)
            {
                _logger.LogWarning(
                    "[GIVEMETHIS] {Tool} завершился с кодом {ExitCode}: {Error}",
                    Path.GetFileName(fileName),
                    process.ExitCode,
                    stderr.Trim());
                var detail = Shorten(stderr.Trim(), 400);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(detail)
                        ? $"{Path.GetFileName(fileName)} завершился с кодом {process.ExitCode}."
                        : $"{Path.GetFileName(fileName)}: {detail}");
            }
        }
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
            // Процесс уже завершился.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Временный файл удалится вместе с папкой.
        }
    }

    private static string Shorten(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "…";

    private static TimeSpan? TotalDuration(IReadOnlyList<MusicTrack> tracks)
    {
        if (tracks.All(track => track.Duration is null))
            return null;

        var total = TimeSpan.Zero;
        foreach (var track in tracks)
            total += track.Duration ?? TimeSpan.Zero;
        return total;
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}";
        return $"{duration.Minutes}:{duration.Seconds:00}";
    }

    private static string BuildTrackListPreview(IReadOnlyList<MusicTrack> tracks, int maxChars = 1200)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < tracks.Count; i++)
        {
            var title = tracks[i].Title.Length > 100
                ? tracks[i].Title[..100] + "…"
                : tracks[i].Title;
            var line = $"{i + 1}. {title}";
            if (builder.Length + line.Length + 1 > maxChars)
            {
                builder.Append("\n… и ещё ").Append(tracks.Count - i);
                break;
            }

            if (builder.Length > 0)
                builder.Append('\n');
            builder.Append(line);
        }

        return builder.ToString();
    }
}
