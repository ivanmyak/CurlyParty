using CurlyBot.DiscordBot.Services;
using Discord.Interactions;

namespace CurlyBot.DiscordBot.Commands;

/// <summary>
///     Команда <c>/give_me_this</c>: скачивает материал из ссылки YouTube или Яндекс.Музыки
///     файлом и отправляет его автору команды в личные сообщения.
/// </summary>
public class GiveMeThisModule : InteractionModuleBase<SocketInteractionContext>
{
    private readonly GiveMeThisRequestService _requests;

    /// <summary>Создаёт модуль команды скачивания материала по ссылке.</summary>
    /// <param name="requests">Сервис скачивания материалов.</param>
    public GiveMeThisModule(GiveMeThisRequestService requests)
    {
        _requests = requests;
    }

    /// <summary>Скачивает аудио или видео по ссылке и отправляет файлы в личные сообщения.</summary>
    /// <param name="link">Ссылка YouTube или Яндекс.Музыки на трек, альбом, плейлист или видео.</param>
    /// <param name="format">Формат файла: mp3, m4a, ogg (аудио) или mp4 (видео).</param>
    /// <param name="items">Номера файлов плейлиста: 1, 3, 5 или 1-4, 7 (пусто — все).</param>
    /// <param name="merge">Склеивать ли выбранные материалы в единый файл.</param>
    /// <param name="archive">Упаковывать ли результат в архив.</param>
    /// <param name="archiveFormat">Формат архива: zip (по умолчанию) или tar_gz.</param>
    /// <returns>Задача выполнения команды.</returns>
    [SlashCommand("give_me_this", "Скачать материал из ссылки файлом (аудио или видео) в личные сообщения")]
    public async Task GiveMeThisAsync(
        [Summary("link", "Ссылка YouTube или Яндекс.Музыки на трек, альбом, плейлист или видео")]
        string link,
        [Summary("format", "Формат: mp3/m4a/ogg (аудио) или mp4 (видео); для видео выбор обязателен")]
        [Choice("Аудио MP3", "mp3")]
        [Choice("Аудио M4A", "m4a")]
        [Choice("Аудио OGG", "ogg")]
        [Choice("Видео MP4", "mp4")]
        string? format = null,
        [Summary("items", "Номера файлов плейлиста: 1, 3, 5 или 1-4, 7 (пусто — все по порядку)")]
        string? items = null,
        [Summary("merge", "Склеить выбранные материалы в единый файл (по умолчанию false)")]
        bool merge = false,
        [Summary("archive", "Упаковать результат в единый архив (по умолчанию false)")]
        bool archive = false,
        [Summary("archive_format", "Формат архива (при archive=true): zip по умолчанию или tar_gz")]
        [Choice("ZIP (по умолчанию)", "zip")]
        [Choice("TAR.GZ", "tar_gz")]
        string? archiveFormat = null)
    {
        await DeferAsync(ephemeral: true);

        var result = await _requests.ExecuteAsync(
            Context.User,
            link,
            format,
            items,
            merge,
            archive,
            archiveFormat);

        await FollowupAsync(result.Message, ephemeral: true);
    }
}
