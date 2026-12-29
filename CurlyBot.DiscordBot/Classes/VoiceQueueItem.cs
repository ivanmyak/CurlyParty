using Discord;
using Discord.WebSocket;
using System;
using System.Collections.Generic;
using System.Text;
using CurlyBot.Contracts.Music;

namespace CurlyBot.DiscordBot.Classes
{
    internal class VoiceQueueItem
    {
        public IVoiceChannel? Channel { get; set; }
        public string Text { get; set; } = null!;

        // Если задача пришла из лички
        public SocketUser? DmUser { get; set; }

        // По умолчанию - голос, потом личка. Если True - сразу и только в личку
        public bool ForceDM { get; set; } = false;

        // Для логирования/диагностики
        public ulong? GuildId => Channel?.GuildId;

        // Пользователь-отправитель
        public SocketUser? Sender { get; set; }

        // Пользователь-назначение
        public SocketUser? Recipient { get; set; }

        // Выбранный голос TTS (null — голос по умолчанию)
        public string? Voice { get; set; }

        // Треки музыки для последовательного воспроизведения (null — обычная TTS-задача)
        public IReadOnlyList<MusicTrack>? MusicTracks { get; set; }

        // Текстовый канал для уведомлений «сейчас играет» и ошибок воспроизведения
        public IMessageChannel? AnnounceChannel { get; set; }

        // Имя пользователя, запустившего музыку (для логов и уведомлений)
        public string? RequesterName { get; set; }

        // Название плейлиста или ролика
        public string? PlaylistTitle { get; set; }
    }
}
