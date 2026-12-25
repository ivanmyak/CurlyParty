using System.Collections.Concurrent;
using System.Diagnostics;
using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.DiscordBot.Classes;
using CurlyBot.DiscordBot.Interfaces;
using Discord;
using Discord.Audio;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services
{
    internal class VoiceQueueService : IVoiceQueue
    {
        private readonly SpeechSynthesisClient _speech;
        private readonly IdentityServiceClient _identity;
        private readonly ITranslate _translator;
        private readonly IVoiceTemplate _templates;
        private readonly DiscordSocketClient _client;
        private readonly ILogger<VoiceQueueService> _logger;

        private readonly ConcurrentQueue<VoiceQueueItem> _queue = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly ConcurrentDictionary<ulong, (IAudioClient Client, ulong ChannelId)> _connections = new();

        private readonly int _delayBetweenMessagesMs;
        private readonly int _connectTimeoutSeconds;
        private readonly int _playbackTimeoutSeconds;
        private readonly int _playbackBufferMs;

        public VoiceQueueService(
            IConfiguration config,
            SpeechSynthesisClient speech,
            IdentityServiceClient identity,
            DiscordSocketClient client,
            ITranslate translator,
            IVoiceTemplate templates,
            ILogger<VoiceQueueService> logger)
        {
            _speech = speech;
            _identity = identity;
            _client = client;
            _translator = translator;
            _templates = templates;
            _logger = logger;

            _delayBetweenMessagesMs = ReadPositiveInt(config, "VoiceSettings:DebounceDelayMilliseconds", 200, _logger);
            _connectTimeoutSeconds = ReadPositiveInt(config, "VoiceSettings:ConnectTimeoutSeconds", 20, _logger);
            _playbackTimeoutSeconds = ReadPositiveInt(config, "VoiceSettings:PlaybackTimeoutSeconds", 120, _logger);
            _playbackBufferMs = ReadPositiveInt(config, "VoiceSettings:PlaybackBufferMilliseconds", 1000, _logger);

            Task.Run(ProcessQueueAsync);
        }

        private static int ReadPositiveInt(IConfiguration config, string key, int defaultValue, ILogger logger)
        {
            var raw = config[key];
            if (!int.TryParse(raw, out var value) || value <= 0)
            {
                logger.LogWarning("[VOICEINIT] {Key} отсутствует или некорректен. Используем значение по умолчанию: {Default}", key, defaultValue);
                return defaultValue;
            }

            logger.LogInformation("[VOICEINIT] {Key} загружен из конфигурации: {Value}", key, value);
            return value;
        }

        // ================================
        //  ПРИВЕТСТВИЯ
        // ================================
        public async Task EnqueueJoinAsync(IVoiceChannel channel, string userName, string activity)
        {
            _logger.LogInformation("[VOICEJOIN] EnqueueJoinAsync: channel={Channel}, user={User}, activity={Activity}",
                channel.Name, userName, activity ?? "<null>");

            string text;

            if (string.IsNullOrEmpty(activity))
            {
                text = _templates.FormatSingle(userName);
            }
            else
            {
                var ruAct = await _translator.GetRussianActivityAsync(activity);
                text = _templates.FormatSingleWithActivity(userName, ruAct);
            }

            _queue.Enqueue(new VoiceQueueItem
            {
                Channel = channel,
                Text = text
            });

            _logger.LogInformation("[VOICEJOIN] В очередь добавлен Join: Channel={Channel}, Text=\"{Text}\"",
                channel.Name, text);

            _signal.Release();
        }

        // ================================
        //  /TALK и DM
        // ================================
        public Task EnqueueDirectMessageAsync(
            SocketUser sender,
            string text,
            bool forceDM = false,
            SocketUser? recipient = null,
            string? voice = null)
        {
            _logger.LogInformation(
                "[VOICEDMQUEUE] sender={Sender}({SenderId}), recipient={Recipient}, forceDM={Force}, voice={Voice}, text=\"{Text}\"",
                sender.Username, sender.Id,
                recipient?.Username ?? "<null>",
                forceDM,
                voice ?? "<default>",
                text
            );

            // recipient не указан — отправляем самому себе
            recipient ??= sender;
            bool isSelf = recipient.Id == sender.Id;

            // === 1. Попытка в голосовой канал (если не forceDM) ===
            if (!forceDM && recipient is SocketGuildUser { VoiceChannel: not null } recipientGuildUser)
            {
                // Голосовая озвучка и копия/fallback в личку выполняются после
                // результата воспроизведения в PlayToVoiceChannelAsync.
                _queue.Enqueue(new VoiceQueueItem
                {
                    Channel = recipientGuildUser.VoiceChannel,
                    Text = text,
                    Voice = voice,
                    Sender = sender,
                    Recipient = recipient
                });

                _signal.Release(1);
                return Task.CompletedTask;
            }

            // === 2. Режим DM (forceDM или нет голосового канала) ===
            if (isSelf)
            {
                _queue.Enqueue(new VoiceQueueItem
                {
                    DmUser = sender,
                    Text = text,
                    Voice = voice,
                    ForceDM = true,
                    Sender = sender,
                    Recipient = recipient
                });

                _signal.Release(1);
                return Task.CompletedTask;
            }

            // Не self → два DM: получателю и отправителю
            _queue.Enqueue(new VoiceQueueItem
            {
                DmUser = recipient,
                Text = text,
                Voice = voice,
                ForceDM = true,
                Sender = sender,
                Recipient = recipient
            });

            _queue.Enqueue(new VoiceQueueItem
            {
                DmUser = sender,
                Text = text,
                Voice = voice,
                ForceDM = true,
                Sender = sender,
                Recipient = recipient
            });

            _signal.Release(2);
            return Task.CompletedTask;
        }

        // ================================
        //  ОСНОВНОЙ ОБРАБОТЧИК ОЧЕРЕДИ
        // ================================
        private async Task ProcessQueueAsync()
        {
            _logger.LogInformation("[VOICEPROCQUEUE] Обработчик очереди запущен");

            while (true)
            {
                await _signal.WaitAsync();

                if (!_queue.TryDequeue(out var item))
                    continue;

                _logger.LogInformation(
                    "[VOICEPROCQUEUE] Извлечена задача: Text=\"{Text}\", Channel={Channel}, DM={Dm}, ForceDM={ForceDM}, Sender={Sender}, Recipient={Recipient}",
                    item.Text,
                    item.Channel?.Name ?? "<null>",
                    item.DmUser?.Username ?? "<null>",
                    item.ForceDM,
                    item.Sender?.Username ?? "<null>",
                    item.Recipient?.Username ?? "<null>"
                );

                try
                {
                    if (string.IsNullOrWhiteSpace(item.Text))
                    {
                        _logger.LogInformation("[VOICEPROCQUEUE] Пустой текст в задаче — пропускаем");
                        continue;
                    }

                    if (item.ForceDM && item.DmUser != null)
                    {
                        await HandleDmItemAsync(item);
                        continue;
                    }

                    if (item.Channel == null && item.DmUser != null)
                    {
                        await HandleDmItemAsync(item);
                        continue;
                    }

                    if (item.Channel == null)
                    {
                        _logger.LogWarning("[VOICEPROCQUEUE] Задача без канала и без DM-пользователя — пропускаем");
                        continue;
                    }

                    if (!ChannelHasRealUsers(item.Channel))
                    {
                        _logger.LogInformation("[VOICEPROCQUEUE] Канал {Channel} пуст, отправляем в личку: {Text}",
                            item.Channel.Name, item.Text);
                        await FallbackToDmAsync(item);
                        continue;
                    }

                    await PlayToVoiceChannelAsync(item);

                    await Task.Delay(_delayBetweenMessagesMs);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[VOICEPROCQUEUE] Ошибка при обработке очереди");
                }

                if (_queue.IsEmpty)
                {
                    _logger.LogInformation("[VOICEPROCQUEUE] Очередь пуста — закрываем все голосовые подключения");

                    foreach (var kv in _connections)
                    {
                        try
                        {
                            _logger.LogInformation("[VOICEPROCQUEUE] Отключаемся от GuildId={GuildId}", kv.Key);
                            await kv.Value.Client.StopAsync();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "[VOICEPROCQUEUE] Ошибка при отключении от GuildId={GuildId}", kv.Key);
                        }

                        _connections.TryRemove(kv.Key, out _);
                    }
                }
            }
        }

        // ================================
        //  DM-ОТПРАВКА
        // ================================
        private async Task HandleDmItemAsync(VoiceQueueItem item, SpeechSynthesisResult? speech = null)
        {
            var dmUser = item.DmUser;
            if (dmUser is null)
            {
                _logger.LogWarning("[VOICEDMHANDLER] Задача без DM-пользователя — пропускаем");
                return;
            }

            _logger.LogInformation("[VOICEDMHANDLER] DM → {User}", dmUser.Username);

            try
            {
                speech ??= await _speech.SynthesizeAsync(item.Text, item.Voice);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[VOICEDMHANDLER] Не удалось синтезировать речь для {User}", dmUser.Username);
                return;
            }

            try
            {
                bool isSelf = item.Sender != null &&
                              item.Recipient != null &&
                              item.Sender.Id == item.Recipient.Id &&
                              dmUser.Id == item.Sender.Id;

                if (isSelf)
                {
                    await dmUser.SendMessageAsync(_templates.FormatTalkNotifySelf());
                    await dmUser.SendFileAsync(speech.WavPath);
                    await TouchContactSafeAsync(dmUser);
                    return;
                }

                if (dmUser.Id == item.Sender?.Id && item.Recipient != null)
                {
                    await dmUser.SendMessageAsync(
                        _templates.FormatTalkNotifySender(item.Recipient)
                    );
                    await dmUser.SendFileAsync(speech.WavPath);
                    await TouchContactSafeAsync(dmUser);
                    return;
                }

                if (dmUser.Id == item.Recipient?.Id && item.Sender != null)
                {
                    await dmUser.SendMessageAsync(
                        _templates.FormatTalkNotifyRecipient(item.Sender)
                    );
                    await dmUser.SendFileAsync(speech.WavPath);
                    await TouchContactSafeAsync(dmUser);
                    return;
                }

                await dmUser.SendFileAsync(speech.WavPath, "Вот ваша озвучка:");
                await TouchContactSafeAsync(dmUser);
            }
            catch (Discord.Net.HttpException ex) when (ex.DiscordCode == DiscordErrorCode.CannotSendMessageToUser)
            {
                _logger.LogWarning("[VOICEDMHANDLER] У пользователя {User} закрыты ЛС", dmUser.Username);
                await MarkDmBlockedSafeAsync(dmUser.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[VOICEDMHANDLER] Ошибка отправки DM пользователю {User}", dmUser.Username);

                try
                {
                    await dmUser.SendMessageAsync("Не удалось отправить аудиофайл.");
                }
                catch (Exception ex2)
                {
                    _logger.LogWarning(ex2, "[VOICEDMHANDLER] Ошибка отправки fallback-сообщения");
                }
            }
        }

        // ================================
        //  ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ
        // ================================
        private bool ChannelHasRealUsers(IVoiceChannel channel)
        {
            if (channel is not SocketVoiceChannel vc)
                return true;

            var has = vc.Users.Any(u => !u.IsBot);
            _logger.LogInformation("[VOICECHANNELNONEMPTY] ChannelHasRealUsers: Channel={Channel}, HasRealUsers={Has}",
                vc.Name, has);
            return has;
        }

        private async Task<IAudioClient> GetOrConnectAsync(IVoiceChannel channel)
        {
            if (_connections.TryGetValue(channel.GuildId, out var existing))
            {
                if (existing.Client.ConnectionState == ConnectionState.Connected &&
                    existing.ChannelId == channel.Id)
                {
                    return existing.Client;
                }

                await DisconnectGuildSafeAsync(channel.GuildId);
            }

            _logger.LogInformation(
                "[VOICECONNECT] Подключаемся к каналу {Channel} ({ChannelId}) сервера {GuildId}",
                channel.Name,
                channel.Id,
                channel.GuildId);

            IAudioClient client;
            try
            {
                client = await channel.ConnectAsync(selfDeaf: true)
                    .WaitAsync(TimeSpan.FromSeconds(_connectTimeoutSeconds));
            }
            catch (TimeoutException)
            {
                _logger.LogError(
                    "[VOICECONNECT] Подключение к каналу {Channel} не завершилось за {Timeout} сек.",
                    channel.Name,
                    _connectTimeoutSeconds);
                throw;
            }

            _connections[channel.GuildId] = (client, channel.Id);
            _logger.LogInformation(
                "[VOICECONNECT] Подключение к каналу {Channel} установлено (состояние {State})",
                channel.Name,
                client.ConnectionState);
            return client;
        }

        private async Task DisconnectGuildSafeAsync(ulong guildId)
        {
            if (!_connections.TryRemove(guildId, out var existing))
                return;

            try
            {
                await existing.Client.StopAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[VOICECONNECT] Ошибка отключения от сервера {GuildId}", guildId);
            }
        }

        private async Task PlayToVoiceChannelAsync(VoiceQueueItem item)
        {
            var channel = item.Channel!;

            // Синтез выполняем до подключения: если TTS недоступен, голосовой канал
            // не занимаем и сразу отправляем озвучку в личку (когда получим аудио).
            SpeechSynthesisResult speech;
            try
            {
                speech = await _speech.SynthesizeAsync(item.Text, item.Voice);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "[VOICEPLAY] Ошибка синтеза речи для канала {Channel} ({Text})",
                    channel.Name,
                    item.Text);
                return;
            }

            IAudioClient audioClient;
            try
            {
                audioClient = await GetOrConnectAsync(channel);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[VOICEPLAY] Не удалось подключиться к каналу {Channel}", channel.Name);
                await FallbackToDmAsync(item, speech);
                return;
            }

            try
            {
                await StreamSpeechAsync(audioClient, speech.WavPath);
                _logger.LogInformation(
                    "[VOICEPLAY] Озвучка воспроизведена в канале {Channel} (состояние {State})",
                    channel.Name,
                    audioClient.ConnectionState);

                if (!ChannelHasRealUsers(channel))
                    await DisconnectGuildSafeAsync(channel.GuildId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[VOICEPLAY] Ошибка воспроизведения в канале {Channel}", channel.Name);
                // Сбрасываем сломанное голосовое соединение, чтобы следующая задача
                // начиналась с чистого подключения.
                await DisconnectGuildSafeAsync(channel.GuildId);
                await FallbackToDmAsync(item, speech);
                return;
            }

            // Как в Telegram: после успешной озвучки в канале дублируем её отправителю в ЛС.
            if (item.Sender is { } sender)
            {
                await HandleDmItemAsync(
                    new VoiceQueueItem
                    {
                        DmUser = sender,
                        Text = item.Text,
                        Voice = item.Voice,
                        ForceDM = true,
                        Sender = sender,
                        Recipient = item.Recipient ?? sender
                    },
                    speech);
            }
        }

        private async Task StreamSpeechAsync(IAudioClient audioClient, string wavPath)
        {
            using var ffmpeg = Process.Start(new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = $"-hide_banner -loglevel error -i \"{wavPath}\" -ac 2 -f s16le -ar 48000 pipe:1",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }) ?? throw new InvalidOperationException("Не удалось запустить ffmpeg");

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_playbackTimeoutSeconds));
                using var output = ffmpeg.StandardOutput.BaseStream;

                // bufferMillis=1 приводил к голоданию буфера и зависанию потока
                // при DAVE-шифровании и нескольких слушателях. Используем запас.
                using var discord = audioClient.CreatePCMStream(
                    AudioApplication.Music,
                    bufferMillis: _playbackBufferMs);

                await output.CopyToAsync(discord, timeout.Token);
                await discord.FlushAsync(timeout.Token);

                var stderr = await ffmpeg.StandardError.ReadToEndAsync(CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(stderr))
                    _logger.LogDebug("[VOICEPLAY] ffmpeg: {Stderr}", stderr);
            }
            catch (OperationCanceledException) when (ffmpeg is not null)
            {
                throw new TimeoutException(
                    $"Воспроизведение не завершилось за {_playbackTimeoutSeconds} сек.");
            }
            finally
            {
                try
                {
                    if (!ffmpeg.HasExited)
                        ffmpeg.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignored
                }
            }
        }

        private async Task FallbackToDmAsync(VoiceQueueItem item, SpeechSynthesisResult? speech = null)
        {
            var primary = item.Recipient ?? item.Sender;
            if (primary is null)
            {
                _logger.LogWarning("[VOICEFALLBACK] Некуда отправить fallback: нет получателя и отправителя");
                return;
            }

            if (speech is null)
            {
                try
                {
                    speech = await _speech.SynthesizeAsync(item.Text, item.Voice);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[VOICEFALLBACK] Не удалось синтезировать речь для ЛС");
                    return;
                }
            }

            var sender = item.Sender ?? primary;

            await HandleDmItemAsync(
                new VoiceQueueItem
                {
                    DmUser = primary,
                    Text = item.Text,
                    Voice = item.Voice,
                    ForceDM = true,
                    Sender = sender,
                    Recipient = primary
                },
                speech);

            if (sender.Id != primary.Id)
            {
                await HandleDmItemAsync(
                    new VoiceQueueItem
                    {
                        DmUser = sender,
                        Text = item.Text,
                        Voice = item.Voice,
                        ForceDM = true,
                        Sender = sender,
                        Recipient = primary
                    },
                    speech);
            }
        }

        private async Task TouchContactSafeAsync(SocketUser user)
        {
            try
            {
                await _identity.TouchContactAsync(Platforms.Discord, user.Id.ToString());
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Не удалось обновить контакт {User} в IdentityService", user.Id);
            }
        }

        private async Task MarkDmBlockedSafeAsync(ulong userId)
        {
            try
            {
                await _identity.SetDmBlockedAsync(Platforms.Discord, userId.ToString(), true);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Не удалось отметить закрытые ЛС для {User}", userId);
            }
        }
    }
}
