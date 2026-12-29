using CurlyBot.Contracts.Music;
using Discord;
using Discord.WebSocket;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CurlyBot.DiscordBot.Interfaces
{
    /// <summary>
    ///     Контракт очереди голосовых задач.
    ///     Реализация обеспечивает строгое последовательное воспроизведение TTS,
    ///     корректное подключение/отключение бота к голосовым каналам,
    ///     обработку пустых каналов и fallback в личные сообщения.
    /// </summary>
    public interface IVoiceQueue
    {
        /// <summary>
        ///     Ставит в очередь задачу на озвучивание приветствия пользователя,
        ///     который вошёл в голосовой канал или сменил игровую активность.
        ///     Текст формируется через шаблоны и переводчик активности.
        /// </summary>
        /// <param name="channel">
        ///     Голосовой канал, в котором нужно воспроизвести озвучку.
        ///     Не может быть null. Если канал пустой — задача будет пропущена.
        /// </param>
        /// <param name="userName">
        ///     Имя пользователя (Nickname или Username), которое будет озвучено.
        /// </param>
        /// <param name="activity">
        ///     Название игры или активности. Может быть пустым.
        ///     Если не пустое — будет переведено и включено в шаблон.
        /// </param>
        Task EnqueueJoinAsync(IVoiceChannel channel, string userName, string activity);

        /// <summary>
        ///     Ставит в очередь задачу на озвучивание текста, присланного пользователем
        ///     через команду /talk или личное сообщение.
        ///     Если пользователь находится в голосовом канале — озвучка будет
        ///     воспроизведена там. Если нет — TTS-файл будет отправлен в личку.
        /// </summary>
        /// <param name="sender">
        ///     Пользователь, инициировавший озвучку.
        ///     Используется для определения голосового канала или отправки DM.
        /// </param>
        /// <param name="text">
        ///     Текст, который нужно озвучить. Форматируется через шаблон TalkCommand.
        /// </param>
        /// <param name="forceDM">По умолчанию - голосой канал, потом личка. Если True - сразу и только в личку</param>
        /// <param name="recipient">кому отправляем</param>
        /// <param name="voice">выбранный голос TTS (null — голос по умолчанию)</param>
        Task EnqueueDirectMessageAsync(SocketUser sender, string text, bool forceDM = false,
    SocketUser? recipient = null, string? voice = null);

        /// <summary>
        ///     Ставит в очередь воспроизведение музыкальных треков YouTube в голосовом канале.
        ///     Треки играют последовательно в общем голосовом потоке бота.
        /// </summary>
        /// <param name="channel">Голосовой канал, в котором нужно играть музыку.</param>
        /// <param name="tracks">Упорядоченный список треков (уже с учётом перемешивания).</param>
        /// <param name="announceChannel">Текстовый канал для уведомлений «сейчас играет»; может быть null.</param>
        /// <param name="requesterName">Имя пользователя, запустившего воспроизведение.</param>
        /// <param name="playlistTitle">Название ролика или плейлиста.</param>
        Task EnqueueMusicAsync(
            IVoiceChannel channel,
            IReadOnlyList<MusicTrack> tracks,
            IMessageChannel? announceChannel = null,
            string? requesterName = null,
            string? playlistTitle = null);
    }
}
