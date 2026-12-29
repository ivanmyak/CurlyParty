using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Music;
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
        private readonly string _ytDlpPath;
        private readonly int _musicStartTimeoutSeconds;
        private readonly int _musicTrackTimeoutSeconds;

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

            var ytDlp = config["Music:YtDlpPath"];
            _ytDlpPath = string.IsNullOrWhiteSpace(ytDlp) ? "yt-dlp" : ytDlp;
            _musicStartTimeoutSeconds = ReadPositiveInt(config, "Music:StreamStartTimeoutSeconds", 60, _logger);
            _musicTrackTimeoutSeconds = ReadPositiveInt(config, "Music:TrackTimeoutSeconds", 1800, _logger);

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
        //  МУЗЫКА YOUTUBE
        // ================================
        public Task EnqueueMusicAsync(
            IVoiceChannel channel,
            IReadOnlyList<MusicTrack> tracks,
            IMessageChannel? announceChannel = null,
            string? requesterName = null,
            string? playlistTitle = null)
        {
            if (tracks.Count == 0)
                return Task.CompletedTask;

            _logger.LogInformation(
                "[VOICEMUSIC] EnqueueMusicAsync: channel={Channel}, tracks={Count}, requester={Requester}, playlist={Playlist}",
                channel.Name,
                tracks.Count,
                requesterName ?? "<unknown>",
                playlistTitle ?? "<unknown>");

            _queue.Enqueue(new VoiceQueueItem
            {
                Channel = channel,
                Text = playlistTitle ?? "Музыка",
                MusicTracks = tracks,
                AnnounceChannel = announceChannel,
                RequesterName = requesterName,
                PlaylistTitle = playlistTitle
            });

            _signal.Release();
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
                    if (item.MusicTracks is { Count: > 0 })
                    {
                        await HandleMusicItemAsync(item);
                        await Task.Delay(_delayBetweenMessagesMs);
                    }
                    else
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

        // ================================
        //  ВОСПРОИЗВЕДЕНИЕ МУЗЫКИ
        // ================================
        private async Task HandleMusicItemAsync(VoiceQueueItem item)
        {
            if (item.Channel is null || item.MusicTracks is not { Count: > 0 } tracks)
                return;

            var channel = item.Channel;

            if (!HasRealListeners(channel))
            {
                await AnnounceMusicAsync(item, "В голосовом канале нет слушателей — воспроизведение отменено.");
                return;
            }

            IAudioClient audioClient;
            try
            {
                audioClient = await GetOrConnectAsync(channel);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[VOICEMUSIC] Не удалось подключиться к каналу {Channel}", channel.Name);
                await AnnounceMusicAsync(item, $"Не удалось подключиться к голосовому каналу **{channel.Name}**.");
                return;
            }

            _logger.LogInformation(
                "[VOICEMUSIC] Начинаем воспроизведение: channel={Channel}, tracks={Count}, requester={Requester}, playlist={Playlist}",
                channel.Name,
                tracks.Count,
                item.RequesterName ?? "<unknown>",
                item.PlaylistTitle ?? "<unknown>");

            for (var i = 0; i < tracks.Count; i++)
            {
                if (!HasRealListeners(channel))
                {
                    await AnnounceMusicAsync(item, "В голосовом канале не осталось слушателей — воспроизведение остановлено.");
                    break;
                }

                var track = tracks[i];
                _logger.LogInformation(
                    "[VOICEMUSIC] Трек {Index}/{Total}: {Title} ({Url})",
                    i + 1,
                    tracks.Count,
                    track.Title,
                    track.Url);

                await AnnounceMusicAsync(item, FormatNowPlaying(i + 1, tracks.Count, track));

                try
                {
                    var completed = await StreamMusicAsync(audioClient, track.Url, channel, CancellationToken.None);
                    if (!completed)
                    {
                        await AnnounceMusicAsync(item, "В голосовом канале не осталось слушателей — воспроизведение остановлено.");
                        break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "[VOICEMUSIC] Ошибка воспроизведения трека {Title} ({Url})",
                        track.Title,
                        track.Url);

                    await AnnounceMusicAsync(
                        item,
                        $"⚠ Не удалось воспроизвести трек **{EscapeMarkdown(track.Title)}**: {EscapeMarkdown(ex.Message)}");

                    if (audioClient.ConnectionState != ConnectionState.Connected)
                    {
                        await DisconnectGuildSafeAsync(channel.GuildId);
                        break;
                    }
                }
            }

            _logger.LogInformation(
                "[VOICEMUSIC] Воспроизведение завершено: channel={Channel}, playlist={Playlist}",
                channel.Name,
                item.PlaylistTitle ?? "<unknown>");
        }

        private async Task<bool> StreamMusicAsync(
            IAudioClient audioClient,
            string trackUrl,
            IVoiceChannel channel,
            CancellationToken cancellationToken)
        {
            // yt-dlp качает аудио в stdout (сам обходит ограничения YouTube), а ffmpeg
            // декодирует поток в PCM для Discord.
            var ytInfo = new ProcessStartInfo
            {
                FileName = _ytDlpPath,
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
            ytInfo.ArgumentList.Add(trackUrl);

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
            Task<string>? ytErrTask = null;
            Task<string>? ffErrTask = null;
            Task? pipeTask = null;
            var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                ytDlp = Process.Start(ytInfo)
                       ?? throw new InvalidOperationException("Не удалось запустить yt-dlp");
                ytErrTask = ytDlp.StandardError.ReadToEndAsync(CancellationToken.None);

                ffmpeg = Process.Start(ffmpegInfo)
                         ?? throw new InvalidOperationException("Не удалось запустить ffmpeg");
                ffErrTask = ffmpeg.StandardError.ReadToEndAsync(CancellationToken.None);

                timeoutCts.CancelAfter(TimeSpan.FromSeconds(_musicStartTimeoutSeconds));

                var ytStdout = ytDlp.StandardOutput.BaseStream;
                var ffStdin = ffmpeg.StandardInput.BaseStream;
                pipeTask = Task.Run(async () =>
                {
                    try
                    {
                        await ytStdout.CopyToAsync(ffStdin, timeoutCts.Token);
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
                        // Таймаут или отмена — обрабатывается основным потоком.
                    }
                    finally
                    {
                        try
                        {
                            ffmpeg.StandardInput.Close();
                        }
                        catch
                        {
                            // ignored
                        }
                    }
                });

                using var output = ffmpeg.StandardOutput.BaseStream;
                using var discord = audioClient.CreatePCMStream(
                    AudioApplication.Music,
                    bufferMillis: _playbackBufferMs);

                var buffer = new byte[16 * 1024];
                var chunks = 0;
                var gotAudio = false;
                while (true)
                {
                    var read = await output.ReadAsync(buffer.AsMemory(0, buffer.Length), timeoutCts.Token);
                    if (read == 0)
                        break;

                    if (!gotAudio)
                    {
                        gotAudio = true;
                        // Поток пошёл — теперь ограничиваем время всего трека, а не только старта.
                        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_musicTrackTimeoutSeconds));
                    }

                    await discord.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token);

                    chunks++;
                    if (chunks % 50 == 0 && !HasRealListeners(channel))
                    {
                        _logger.LogInformation("[VOICEMUSIC] Слушатели покинули канал {Channel}, трек остановлен", channel.Name);
                        return false;
                    }
                }

                await discord.FlushAsync(timeoutCts.Token);
                if (pipeTask is not null)
                    await pipeTask;
                await ytDlp.WaitForExitAsync(CancellationToken.None);
                await ffmpeg.WaitForExitAsync(CancellationToken.None);

                var ytErr = ytErrTask is not null ? await ytErrTask : string.Empty;
                var ffErr = ffErrTask is not null ? await ffErrTask : string.Empty;

                if (ffmpeg.ExitCode != 0 && !string.IsNullOrWhiteSpace(ffErr))
                {
                    var ffLine = ShortenError(ffErr);
                    throw new InvalidOperationException($"ffmpeg: {ffLine}");
                }

                if (ytDlp.ExitCode != 0)
                {
                    _logger.LogWarning(
                        "[VOICEMUSIC] yt-dlp завершился с кодом {ExitCode} для {Url}: {Error}",
                        ytDlp.ExitCode,
                        trackUrl,
                        ytErr.Trim());
                    throw new InvalidOperationException(DescribeYtDlpError(ytErr));
                }

                if (!gotAudio)
                {
                    var detail = !string.IsNullOrWhiteSpace(ffErr) ? ShortenError(ffErr) : "пустой аудиопоток";
                    throw new InvalidOperationException($"Не удалось получить аудио: {detail}");
                }

                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Воспроизведение трека не уложилось в лимит времени (старт {_musicStartTimeoutSeconds} сек., трек {_musicTrackTimeoutSeconds} сек.).");
            }
            finally
            {
                try
                {
                    timeoutCts.Cancel();
                }
                catch
                {
                    // ignored
                }

                KillProcessSafe(ytDlp);
                KillProcessSafe(ffmpeg);
                if (pipeTask is not null)
                {
                    try
                    {
                        await pipeTask;
                    }
                    catch
                    {
                        // ignored
                    }
                }

                if (ytErrTask is not null)
                {
                    try
                    {
                        var stderr = await ytErrTask;
                        if (!string.IsNullOrWhiteSpace(stderr))
                            _logger.LogDebug("[VOICEMUSIC] yt-dlp: {Stderr}", stderr);
                    }
                    catch
                    {
                        // ignored
                    }
                }

                if (ffErrTask is not null)
                {
                    try
                    {
                        var stderr = await ffErrTask;
                        if (!string.IsNullOrWhiteSpace(stderr))
                            _logger.LogDebug("[VOICEMUSIC] ffmpeg: {Stderr}", stderr);
                    }
                    catch
                    {
                        // ignored
                    }
                }

                ytDlp?.Dispose();
                ffmpeg?.Dispose();
                timeoutCts.Dispose();
            }
        }

        private static void KillProcessSafe(Process? process)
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

        private static bool HasRealListeners(IVoiceChannel channel)
            => channel is not SocketVoiceChannel vc || vc.Users.Any(u => !u.IsBot);

        private async Task AnnounceMusicAsync(VoiceQueueItem item, string message)
        {
            if (item.AnnounceChannel is null)
                return;

            try
            {
                await item.AnnounceChannel.SendMessageAsync(message);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[VOICEMUSIC] Не удалось отправить сообщение о музыке");
            }
        }

        private static string FormatNowPlaying(int index, int total, MusicTrack track)
        {
            var title = EscapeMarkdown(track.Title);
            var author = string.IsNullOrWhiteSpace(track.Author) ? string.Empty : $" — {EscapeMarkdown(track.Author)}";
            var duration = track.Duration is { } d
                ? $" [{FormatDuration(d)}]"
                : string.Empty;
            return $"▶ Сейчас играет ({index}/{total}): **{title}**{author}{duration}\n<{track.Url}>";
        }

        private static string FormatDuration(TimeSpan duration)
            => duration.TotalHours >= 1
                ? $"{(int)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}"
                : $"{duration.Minutes}:{duration.Seconds:D2}";

        private static string EscapeMarkdown(string? value)
        {
            var text = string.IsNullOrWhiteSpace(value) ? "Без названия" : value;
            var builder = new StringBuilder(text.Length);
            foreach (var ch in text)
            {
                if (ch is '*' or '_' or '~' or '`' or '|' or '>' or '#' or '[' or ']' or '(' or ')' or '\\')
                    builder.Append('\\');
                builder.Append(ch);
            }

            return builder.ToString();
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
