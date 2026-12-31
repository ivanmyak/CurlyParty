using CurlyBot.Clients.Media;
using Discord;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Обрабатывает команду <c>/give_me_this</c> в Discord: готовит план скачивания
///     общим ядром <see cref="GiveMeThisService" /> и отправляет готовые файлы в ЛС.
/// </summary>
public sealed class GiveMeThisRequestService
{
    private readonly GiveMeThisService _media;
    private readonly ILogger<GiveMeThisRequestService> _logger;

    /// <summary>Создаёт сервис скачивания материала по ссылке для Discord.</summary>
    /// <param name="media">Общее ядро скачивания материалов.</param>
    /// <param name="logger">Журнал сервиса.</param>
    public GiveMeThisRequestService(
        GiveMeThisService media,
        ILogger<GiveMeThisRequestService> logger)
    {
        _media = media;
        _logger = logger;
    }

    /// <summary>
    ///     Проверяет ссылку, разбирает материал и либо запускает скачивание в фоне,
    ///     либо возвращает пользователю пояснение и запрос недостающего выбора.
    /// </summary>
    /// <param name="caller">Пользователь, вызвавший команду; файлы уйдут ему в личные сообщения.</param>
    /// <param name="link">Ссылка YouTube или Яндекс.Музыки.</param>
    /// <param name="formatValue">Выбранный формат (<c>mp3</c>, <c>m4a</c>, <c>ogg</c>, <c>mp4</c>).</param>
    /// <param name="items">Номера файлов плейлиста (например, <c>1, 3, 5-8</c>); пусто — все.</param>
    /// <param name="merge">Склеивать ли выбранные материалы в один файл.</param>
    /// <param name="archive">Упаковывать ли результат в архив.</param>
    /// <param name="archiveFormatValue">Формат архива (<c>zip</c> или <c>tar_gz</c>).</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Признак запуска фоновой задачи и текст ответа пользователю.</returns>
    public async Task<GiveMeThisStartResult> ExecuteAsync(
        IUser caller,
        string link,
        string? formatValue,
        string? items,
        bool merge,
        bool archive,
        string? archiveFormatValue,
        CancellationToken cancellationToken = default)
    {
        var prepared = await _media.PrepareAsync(
            link,
            formatValue,
            items,
            merge,
            archive,
            archiveFormatValue,
            caller.GlobalName ?? caller.Username,
            DateTime.Now,
            cancellationToken);

        if (!prepared.Ready || prepared.Plan is null)
            return new GiveMeThisStartResult(false, prepared.Message);

        IDMChannel dm;
        try
        {
            dm = await caller.CreateDMChannelAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GIVEMETHIS] Не удалось открыть ЛС с пользователем {User}", caller.Id);
            return new GiveMeThisStartResult(
                false,
                "Не удалось открыть личные сообщения. Разрешите боту писать в ЛС и повторите команду.");
        }

        var plan = prepared.Plan;
        _logger.LogInformation(
            "[GIVEMETHIS] Старт: user={User}({UserId}), link={Link}, format={Format}, selected={Selected}/{Total}, merge={Merge}, archive={Archive}",
            caller.GlobalName ?? caller.Username,
            caller.Id,
            plan.Link,
            plan.Format.DisplayName(),
            plan.Tracks.Count,
            plan.Playlist.Tracks.Count,
            plan.Merge,
            plan.Archive);

        _ = Task.Run(
            () => _media.DownloadAsync(
                plan,
                file => SendFileSafeAsync(dm, file.Path, file.Caption),
                text => SafeSendMessageAsync(dm, text),
                CancellationToken.None),
            CancellationToken.None);

        return new GiveMeThisStartResult(true, prepared.Message);
    }

    private async Task SendFileSafeAsync(IDMChannel dm, string filePath, string caption)
    {
        var name = Path.GetFileName(filePath);
        try
        {
            await dm.SendFileAsync(filePath, string.IsNullOrWhiteSpace(caption) ? name : caption);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GIVEMETHIS] Не удалось отправить файл {File}", name);
            await SafeSendMessageAsync(dm, $"Не удалось отправить файл «{name}»: {ex.Message}");
        }
    }

    private async Task SafeSendMessageAsync(IDMChannel dm, string text)
    {
        try
        {
            var trimmed = text.Length <= 1900 ? text : text[..1900] + "…";
            await dm.SendMessageAsync(trimmed);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[GIVEMETHIS] Не удалось отправить сообщение в ЛС {Channel}", dm.Id);
        }
    }
}
