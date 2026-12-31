using CurlyBot.Clients.Media;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;

namespace CurlyBot.TelegramBot.Services;

/// <summary>
///     Обрабатывает <c>/give_me_this</c> в Telegram: готовит план скачивания общим
///     ядром <see cref="GiveMeThisService" /> и отправляет готовые файлы в тот же чат
///     по мере готовности. Видео MP4 отправляется как видео (с воспроизведением
///     и скачиванием внутри Telegram), остальные файлы — документами.
/// </summary>
public sealed class TelegramGiveMeThisService(
    GiveMeThisService media,
    ITelegramBotClient bot,
    ILogger<TelegramGiveMeThisService> logger)
{
    /// <summary>Проверяет ссылку и запускает скачивание в фоне.</summary>
    /// <param name="chatId">Чат, куда придут файлы.</param>
    /// <param name="from">Пользователь, вызвавший команду.</param>
    /// <param name="args">Аргументы команды после <c>/give_me_this</c>.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Признак запуска и текст первого ответа.</returns>
    public async Task<GiveMeThisStartResult> ExecuteAsync(
        long chatId,
        User from,
        string args,
        CancellationToken cancellationToken = default)
    {
        var (parsed, parseError) = TelegramGiveMeThisParser.Parse(args);
        if (parsed is null)
        {
            return new GiveMeThisStartResult(
                false,
                parseError ?? TelegramGiveMeThisParser.BuildUsage());
        }

        var displayName = BuildDisplayName(from);
        var prepared = await media.PrepareAsync(
            parsed.Link,
            parsed.Format,
            parsed.Items,
            parsed.Merge,
            parsed.Archive,
            parsed.ArchiveFormat,
            displayName,
            DateTime.Now,
            cancellationToken);

        if (!prepared.Ready || prepared.Plan is null)
            return new GiveMeThisStartResult(false, prepared.Message);

        var plan = prepared.Plan;
        logger.LogInformation(
            "[TELEGRAM/GIVEMETHIS] Старт: chat={ChatId}, link={Link}, format={Format}, selected={Selected}/{Total}, merge={Merge}, archive={Archive}",
            chatId,
            plan.Link,
            plan.Format.DisplayName(),
            plan.Tracks.Count,
            plan.Playlist.Tracks.Count,
            plan.Merge,
            plan.Archive);

        _ = Task.Run(
            () => media.DownloadAsync(
                plan,
                file => SendDocumentSafeAsync(chatId, file),
                text => SendTextSafeAsync(chatId, text),
                CancellationToken.None),
            CancellationToken.None);

        return new GiveMeThisStartResult(true, prepared.Message);
    }

    private async Task SendDocumentSafeAsync(long chatId, GiveMeThisFile file)
    {
        var name = Path.GetFileName(file.Path);
        var caption = string.IsNullOrWhiteSpace(file.Caption) ? name : file.Caption;
        if (caption.Length > 1000)
            caption = caption[..1000];

        var isVideo = string.Equals(Path.GetExtension(file.Path), ".mp4", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (isVideo)
            {
                await using var videoStream = File.OpenRead(file.Path);
                await bot.SendVideo(
                    chatId,
                    InputFile.FromStream(videoStream, name),
                    caption: caption,
                    supportsStreaming: true,
                    cancellationToken: CancellationToken.None);
                return;
            }

            await using var stream = File.OpenRead(file.Path);
            await bot.SendDocument(
                chatId,
                InputFile.FromStream(stream, name),
                caption: caption,
                cancellationToken: CancellationToken.None);
        }
        catch (ApiRequestException ex)
        {
            logger.LogWarning(ex, "[TELEGRAM/GIVEMETHIS] Telegram не принял файл {File} в чат {ChatId}", name, chatId);
            if (isVideo && !ex.Message.Contains("too large", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await using var fallbackStream = File.OpenRead(file.Path);
                    await bot.SendDocument(
                        chatId,
                        InputFile.FromStream(fallbackStream, name),
                        caption: caption,
                        cancellationToken: CancellationToken.None);
                    return;
                }
                catch (Exception fallbackEx)
                {
                    logger.LogWarning(
                        fallbackEx,
                        "[TELEGRAM/GIVEMETHIS] Не удалось отправить видео {File} документом в чат {ChatId}",
                        name,
                        chatId);
                }
            }

            var reason = ex.Message.Contains("too large", StringComparison.OrdinalIgnoreCase)
                ? "файл превышает ограничение Telegram по размеру"
                : ex.Message;
            await SendTextSafeAsync(chatId, $"Не удалось отправить файл «{name}»: {reason}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[TELEGRAM/GIVEMETHIS] Не удалось отправить файл {File} в чат {ChatId}", name, chatId);
            await SendTextSafeAsync(chatId, $"Не удалось отправить файл «{name}»: {ex.Message}");
        }
    }

    private async Task SendTextSafeAsync(long chatId, string text)
    {
        try
        {
            foreach (var chunk in SplitText(text, 4000))
                await bot.SendMessage(chatId, chunk, cancellationToken: CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[TELEGRAM/GIVEMETHIS] Не удалось отправить сообщение в чат {ChatId}", chatId);
        }
    }

    private static string BuildDisplayName(User user)
    {
        var fullName = string.Join(
            " ",
            new[] { user.FirstName, user.LastName }.Where(part => !string.IsNullOrWhiteSpace(part)));
        if (!string.IsNullOrWhiteSpace(fullName))
            return fullName;
        return string.IsNullOrWhiteSpace(user.Username) ? user.Id.ToString() : user.Username;
    }

    private static IEnumerable<string> SplitText(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield return "Готово.";
            yield break;
        }

        for (var offset = 0; offset < text.Length; offset += maxLength)
            yield return text.Substring(offset, Math.Min(maxLength, text.Length - offset));
    }
}
