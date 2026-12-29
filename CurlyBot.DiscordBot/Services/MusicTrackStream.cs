using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Поток аудио одного трека: <c>yt-dlp</c> скачивает аудио в stdout,
///     <c>ffmpeg</c> декодирует его в PCM 48 кГц stereo (s16le).
/// </summary>
internal sealed class MusicTrackStream : IAsyncDisposable
{
    private readonly Process _ytDlp;
    private readonly Process _ffmpeg;
    private readonly Task<string> _ytErrTask;
    private readonly Task<string> _ffErrTask;
    private readonly Task _pipeTask;
    private readonly CancellationTokenSource _pipeCts;
    private readonly ILogger _logger;
    private readonly string _url;
    private bool _disposed;

    private MusicTrackStream(
        string url,
        Process ytDlp,
        Process ffmpeg,
        Task<string> ytErrTask,
        Task<string> ffErrTask,
        Task pipeTask,
        CancellationTokenSource pipeCts,
        ILogger logger)
    {
        _url = url;
        _ytDlp = ytDlp;
        _ffmpeg = ffmpeg;
        _ytErrTask = ytErrTask;
        _ffErrTask = ffErrTask;
        _pipeTask = pipeTask;
        _pipeCts = pipeCts;
        _logger = logger;
    }

    /// <summary>Поток PCM-данных из stdout <c>ffmpeg</c>.</summary>
    public Stream Output => _ffmpeg.StandardOutput.BaseStream;

    /// <summary>Были ли получены хотя бы какие-то аудиоданные.</summary>
    public bool GotAudio { get; private set; }

    /// <summary>Отмечает, что из потока уже получены аудиоданные.</summary>
    public void MarkGotAudio()
    {
        GotAudio = true;
    }

    /// <summary>Запускает процессы получения и декодирования аудио.</summary>
    /// <param name="ytDlpPath">Путь к yt-dlp.</param>
    /// <param name="url">Ссылка на трек.</param>
    /// <param name="logger">Журнал сервиса.</param>
    /// <returns>Готовый поток трека.</returns>
    public static MusicTrackStream Start(string ytDlpPath, string url, ILogger logger)
    {
        var ytInfo = new ProcessStartInfo
        {
            FileName = ytDlpPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ytInfo.ArgumentList.Add("--no-playlist");
        ytInfo.ArgumentList.Add("--no-warnings");
        ytInfo.ArgumentList.Add("--no-progress");
        ytInfo.ArgumentList.Add("-f");
        ytInfo.ArgumentList.Add("bestaudio/best");
        ytInfo.ArgumentList.Add("-o");
        ytInfo.ArgumentList.Add("-");
        ytInfo.ArgumentList.Add(url);

        var ffmpegInfo = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ffmpegInfo.ArgumentList.Add("-hide_banner");
        ffmpegInfo.ArgumentList.Add("-loglevel");
        ffmpegInfo.ArgumentList.Add("error");
        ffmpegInfo.ArgumentList.Add("-i");
        ffmpegInfo.ArgumentList.Add("pipe:0");
        ffmpegInfo.ArgumentList.Add("-vn");
        ffmpegInfo.ArgumentList.Add("-ac");
        ffmpegInfo.ArgumentList.Add("2");
        ffmpegInfo.ArgumentList.Add("-f");
        ffmpegInfo.ArgumentList.Add("s16le");
        ffmpegInfo.ArgumentList.Add("-ar");
        ffmpegInfo.ArgumentList.Add("48000");
        ffmpegInfo.ArgumentList.Add("pipe:1");

        Process? ytDlp = null;
        Process? ffmpeg = null;
        try
        {
            ytDlp = Process.Start(ytInfo)
                    ?? throw new InvalidOperationException("Не удалось запустить yt-dlp");
            var ytErrTask = ytDlp.StandardError.ReadToEndAsync(CancellationToken.None);

            ffmpeg = Process.Start(ffmpegInfo)
                     ?? throw new InvalidOperationException("Не удалось запустить ffmpeg");
            var ffErrTask = ffmpeg.StandardError.ReadToEndAsync(CancellationToken.None);

            var pipeCts = new CancellationTokenSource();
            var ytStdout = ytDlp.StandardOutput.BaseStream;
            var ffStdin = ffmpeg.StandardInput.BaseStream;
            var ffmpegLocal = ffmpeg;
            var pipeTask = Task.Run(async () =>
            {
                try
                {
                    await ytStdout.CopyToAsync(ffStdin, pipeCts.Token);
                }
                catch (IOException)
                {
                    // ffmpeg мог завершиться раньше (например, при ошибке входных данных).
                }
                catch (ObjectDisposedException)
                {
                    // Процесс уже остановлен.
                }
                catch (OperationCanceledException)
                {
                    // Отмена при остановке потока.
                }
                finally
                {
                    try
                    {
                        ffmpegLocal.StandardInput.Close();
                    }
                    catch
                    {
                        // ignored
                    }
                }
            });

            return new MusicTrackStream(
                url,
                ytDlp,
                ffmpeg,
                ytErrTask,
                ffErrTask,
                pipeTask,
                pipeCts,
                logger);
        }
        catch
        {
            TryKill(ytDlp);
            TryKill(ffmpeg);
            ytDlp?.Dispose();
            ffmpeg?.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Проверяет, что поток завершился штатно и процессы не вернули ошибку.
    /// </summary>
    /// <param name="cancellationToken">Токен отмены.</param>
    public async Task ValidateCompletionAsync(CancellationToken cancellationToken)
    {
        await _pipeTask.WaitAsync(cancellationToken);
        await _ytDlp.WaitForExitAsync(cancellationToken);
        await _ffmpeg.WaitForExitAsync(cancellationToken);

        var ytErr = await _ytErrTask;
        var ffErr = await _ffErrTask;

        if (_ffmpeg.ExitCode != 0 && !string.IsNullOrWhiteSpace(ffErr))
        {
            var ffLine = ShortenError(ffErr);
            throw new InvalidOperationException($"ffmpeg: {ffLine}");
        }

        if (_ytDlp.ExitCode != 0)
        {
            _logger.LogWarning(
                "[VOICEMUSIC] yt-dlp завершился с кодом {ExitCode} для {Url}: {Error}",
                _ytDlp.ExitCode,
                _url,
                ytErr.Trim());
            throw new InvalidOperationException(DescribeYtDlpError(ytErr));
        }

        if (!GotAudio)
        {
            var detail = !string.IsNullOrWhiteSpace(ffErr) ? ShortenError(ffErr) : "пустой аудиопоток";
            throw new InvalidOperationException($"Не удалось получить аудио: {detail}");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            _pipeCts.Cancel();
        }
        catch
        {
            // ignored
        }

        TryKill(_ytDlp);
        TryKill(_ffmpeg);

        try
        {
            await _pipeTask;
        }
        catch
        {
            // ignored
        }

        try
        {
            var stderr = await _ytErrTask;
            if (!string.IsNullOrWhiteSpace(stderr))
                _logger.LogDebug("[VOICEMUSIC] yt-dlp: {Stderr}", stderr);
        }
        catch
        {
            // ignored
        }

        try
        {
            var stderr = await _ffErrTask;
            if (!string.IsNullOrWhiteSpace(stderr))
                _logger.LogDebug("[VOICEMUSIC] ffmpeg: {Stderr}", stderr);
        }
        catch
        {
            // ignored
        }

        _ytDlp.Dispose();
        _ffmpeg.Dispose();
        _pipeCts.Dispose();
    }

    private static void TryKill(Process? process)
    {
        if (process is null)
            return;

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

    private static string ShortenError(string? error)
    {
        var line = error?
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault() ?? string.Empty;
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    private static string DescribeYtDlpError(string? stderr)
    {
        var text = stderr ?? string.Empty;
        var line = text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
            ?? ShortenError(text);
        if (string.IsNullOrWhiteSpace(line))
            return "yt-dlp не смог получить аудиопоток.";
        return line.Length > 300 ? line[..300] + "…" : line;
    }
}
