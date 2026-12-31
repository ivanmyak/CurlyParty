using CurlyBot.Clients;
using CurlyBot.Clients.Media;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using CurlyBot.Contracts.Messaging;
using CurlyBot.Messaging;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace CurlyBot.DiscordBot.Services;

/// <summary>
///     Выполняет команды, пришедшие от других ботов (например, Telegram):
///     музыку, очередь и обучение голоса. Пользователь Telegram сопоставляется
///     со связанным Discord-аккаунтом через IdentityService.
/// </summary>
public sealed class DiscordActionRequestService
{
    private const string DefaultMusicChannelName = "Житьё-Бытьё";
    private const int ClientReadyTimeoutSeconds = 15;

    private readonly DiscordSocketClient _client;
    private readonly IdentityServiceClient _identity;
    private readonly MusicCommandService _musicCommands;
    private readonly PlayThisRequestService _playRequests;
    private readonly VoiceRecordingService _recording;
    private readonly VoiceRecordingTargetResolver _recordingTargets;
    private readonly VoiceTrainingService _training;
    private readonly IIntegrationEventPublisher _publisher;
    private readonly ILogger<DiscordActionRequestService> _logger;

    /// <summary>Создаёт обработчик удалённых команд для Discord-бота.</summary>
    /// <param name="client">Клиент Discord.</param>
    /// <param name="identity">Клиент IdentityService для поиска связанных аккаунтов.</param>
    /// <param name="musicCommands">Сервис музыкальных команд.</param>
    /// <param name="playRequests">Сервис воспроизведения по ссылке.</param>
    /// <param name="recording">Сервис записи голоса (проверка администратора).</param>
    /// <param name="recordingTargets">Служба поиска пользователя для записи.</param>
    /// <param name="training">Сервис обучения голоса.</param>
    /// <param name="publisher">Публикатор событий RabbitMQ.</param>
    /// <param name="logger">Журнал сервиса.</param>
    public DiscordActionRequestService(
        DiscordSocketClient client,
        IdentityServiceClient identity,
        MusicCommandService musicCommands,
        PlayThisRequestService playRequests,
        VoiceRecordingService recording,
        VoiceRecordingTargetResolver recordingTargets,
        VoiceTrainingService training,
        IIntegrationEventPublisher publisher,
        ILogger<DiscordActionRequestService> logger)
    {
        _client = client;
        _identity = identity;
        _musicCommands = musicCommands;
        _playRequests = playRequests;
        _recording = recording;
        _recordingTargets = recordingTargets;
        _training = training;
        _publisher = publisher;
        _logger = logger;
    }

    /// <summary>Выполняет входящий запрос и публикует ответ инициатору.</summary>
    /// <param name="request">Запрос команды.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Задача обработки и отправки результата.</returns>
    public async Task HandleAsync(DiscordActionRequested request, CancellationToken cancellationToken)
    {
        var success = false;
        var message = "Не удалось выполнить команду.";
        try
        {
            (success, message) = await ExecuteCoreAsync(request, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "[ACTION] Ошибка выполнения команды {Command} от {Platform}:{User}",
                request.Command,
                request.SourcePlatform,
                request.SourceExternalId);
            message = "Не удалось выполнить команду в Discord. Попробуйте позже.";
        }

        try
        {
            await _publisher.PublishAsync(
                RabbitTopology.ActionResultRoutingKey(request.SourcePlatform),
                new DiscordActionCompleted(
                    request.RequestId,
                    request.SourcePlatform,
                    request.SourceExternalId,
                    success,
                    message,
                    DateTimeOffset.UtcNow),
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ACTION] Не удалось опубликовать результат запроса {RequestId}", request.RequestId);
        }
    }

    private async Task<(bool Success, string Message)> ExecuteCoreAsync(
        DiscordActionRequested request,
        CancellationToken cancellationToken)
    {
        var command = request.Command.Trim().TrimStart('/').ToLowerInvariant();
        var args = ParseArguments(request.Arguments);

        if (!await WaitForReadyAsync(cancellationToken))
            return (false, "Discord-бот ещё подключается. Попробуйте через несколько секунд.");

        var caller = await ResolveCallerAsync(request, cancellationToken);
        if (caller.Error is not null)
            return (false, caller.Error);

        var guild = caller.Guild!;
        var member = caller.Member!;

        _logger.LogInformation(
            "[ACTION] Команда {Command} от {Platform}:{User} -> Discord {DiscordUser} (гильдия {Guild})",
            command,
            request.SourcePlatform,
            request.SourceExternalId,
            member.Id,
            guild.Name);

        if (command == "play_this")
            return await HandlePlayThisAsync(guild, member, args, cancellationToken);

        if (command.StartsWith("play_", StringComparison.Ordinal))
        {
            var positional = command switch
            {
                "play_queue_swap" => JoinArgs(args, "index_1", "index_2"),
                "play_queue_remove" => JoinArgs(args, "index"),
                "play_clean" => GetArg(args, "clean_current") ?? string.Empty,
                _ => string.Empty
            };

            var message = await _musicCommands.ExecuteAsync(guild.Id, command, positional);
            var lower = message.ToLowerInvariant();
            var failed = message.StartsWith("Использование:", StringComparison.Ordinal) ||
                         message == "Неизвестная музыкальная команда." ||
                         lower.Contains("не удалось", StringComparison.Ordinal);
            return (!failed, message);
        }

        if (command.StartsWith("voice-train", StringComparison.Ordinal))
        {
            if (!_recording.IsAdmin(member))
                return (false, "Команда доступна только администратору записи голоса.");

            return command switch
            {
                "voice-train" => await HandleVoiceTrainStartAsync(member, args, cancellationToken),
                "voice-train-status" => await _training.GetStatusAsync(GetArg(args, "job") ?? string.Empty),
                "voice-train-cancel" => await _training.CancelAsync(GetArg(args, "job")),
                "voice-train-refresh" => await _training.RefreshAsync(),
                "voice-train-clear" => await _training.ClearAsync(GetArg(args, "voice")),
                "voice-train-listjobs" => await _training.ListJobsAsync(),
                _ => (false, "Неизвестная команда обучения.")
            };
        }

        if (command == "voice-record")
        {
            if (!_recording.IsAdmin(member))
                return (false, "Запись голоса доступна только администратору.");

            var action = (GetArg(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
            if (action == "stop")
                return await _recording.StopAsync();
            if (action != "start")
                return (false, "Неизвестное действие. Используйте start или stop.");

            SocketGuildUser? target = null;
            var recordUser = GetArg(args, "record_user");
            if (!string.IsNullOrWhiteSpace(recordUser))
            {
                var resolved = await _recordingTargets.ResolveRecordUserAsync(guild, recordUser, cancellationToken);
                if (resolved.Member is null)
                    return (false, resolved.Error ?? "Пользователь для записи не найден.");
                target = resolved.Member;
            }

            int? durationSeconds = null;
            var durationValue = GetArg(args, "duration_seconds");
            if (!string.IsNullOrWhiteSpace(durationValue))
            {
                if (!int.TryParse(durationValue, out var parsedDuration))
                    return (false, "Длительность записи должна быть числом секунд.");
                durationSeconds = parsedDuration;
            }

            return await _recording.StartAsync(member, target, durationSeconds);
        }

        return (false, $"Команда /{command} не поддерживается из другого бота.");
    }

    private async Task<(bool Success, string Message)> HandlePlayThisAsync(
        SocketGuild guild,
        SocketGuildUser member,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken)
    {
        var link = GetArg(args, "link");
        if (string.IsNullOrWhiteSpace(link))
            return (false, "Укажите ссылку: /play_this <ссылка>.");

        var randomPlay = !TryGetBool(args, "random_play", out var random) || random;
        var playNow = TryGetBool(args, "play_now", out var now) && now;
        var playNext = TryGetBool(args, "play_next", out var next) && next;
        var mainUser = GetArg(args, "main_user");

        var result = await _playRequests.ExecuteAsync(
            guild,
            member,
            null,
            link,
            new PlayThisRequestOptions(randomPlay, playNow, playNext, mainUser),
            cancellationToken);
        return (result.Ok, result.Message);
    }

    private async Task<(bool Success, string Message)> HandleVoiceTrainStartAsync(
        SocketGuildUser member,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken)
    {
        var user = GetArg(args, "user");
        if (string.IsNullOrWhiteSpace(user))
            return (false, "Использование: /voice-train <пользователь> [voice_name] [epochs].");

        int? epochs = null;
        var epochsValue = GetArg(args, "epochs");
        if (!string.IsNullOrWhiteSpace(epochsValue))
        {
            if (!int.TryParse(epochsValue, out var parsed) || parsed <= 0)
                return (false, "Количество эпох должно быть положительным числом.");
            epochs = parsed;
        }

        return await _training.StartAsync(user, GetArg(args, "voice_name"), epochs, member.Id, cancellationToken);
    }

    private async Task<(SocketGuild? Guild, SocketGuildUser? Member, string? Error)> ResolveCallerAsync(
        DiscordActionRequested request,
        CancellationToken cancellationToken)
    {
        ProfileDto? profile;
        try
        {
            profile = await _identity.GetProfileAsync(
                request.SourcePlatform,
                request.SourceExternalId,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[ACTION] IdentityService недоступен для {Platform}:{Id}",
                request.SourcePlatform,
                request.SourceExternalId);
            return (null, null, "Сервис пользователей временно недоступен. Попробуйте позже.");
        }

        if (profile is null)
            return (null, null, "Профиль не найден. Напишите боту ещё раз и повторите команду.");

        var discordAccount = string.Equals(profile.Account.Platform, Platforms.Discord, StringComparison.OrdinalIgnoreCase)
            ? profile.Account
            : profile.LinkedAccounts.FirstOrDefault(
                account => string.Equals(account.Platform, Platforms.Discord, StringComparison.OrdinalIgnoreCase));

        if (discordAccount is null || !ulong.TryParse(discordAccount.ExternalId, out var discordId))
        {
            return (null, null,
                "Аккаунт Telegram не связан с Discord. Свяжите его командой /linkme <@username или ссылка> и повторите.");
        }

        SocketGuildUser? fallbackMember = null;
        SocketGuild? fallbackGuild = null;

        foreach (var guild in _client.Guilds)
        {
            var member = guild.GetUser(discordId) ?? await TryGetGuildUserAsync(guild, discordId, cancellationToken);
            if (member is null)
                continue;

            if (member.VoiceChannel is not null)
                return (guild, member, null);

            fallbackMember ??= member;
            fallbackGuild ??= guild;

            if (guild.VoiceChannels.Any(c =>
                    c.Name.Equals(DefaultMusicChannelName, StringComparison.OrdinalIgnoreCase)))
            {
                fallbackMember = member;
                fallbackGuild = guild;
            }
        }

        if (fallbackMember is null || fallbackGuild is null)
        {
            return (null, null,
                "Связанный Discord-аккаунт не найден на сервере, где есть бот. Зайдите на сервер Discord и повторите команду.");
        }

        return (fallbackGuild, fallbackMember, null);
    }

    private async Task<SocketGuildUser?> TryGetGuildUserAsync(
        SocketGuild guild,
        ulong userId,
        CancellationToken cancellationToken)
    {
        try
        {
            var user = _client.GetUser(userId)
                       ?? await _client.GetUserAsync(
                           userId,
                           new RequestOptions { RetryMode = RetryMode.AlwaysRetry, CancelToken = cancellationToken });
            return user is SocketGuildUser member && member.Guild.Id == guild.Id ? member : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[ACTION] Не удалось получить участника {UserId} на сервере {Guild}", userId, guild.Name);
            return null;
        }
    }

    private async Task<bool> WaitForReadyAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(ClientReadyTimeoutSeconds);
        while (_client.ConnectionState != ConnectionState.Connected)
        {
            if (DateTimeOffset.UtcNow >= deadline)
                return false;
            await Task.Delay(200, cancellationToken);
        }

        return true;
    }

    private static Dictionary<string, string> ParseArguments(string? raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                if (!result.ContainsKey("value"))
                    result["value"] = line.Trim();
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (key.Length > 0)
                result[key] = value;
        }

        return result;
    }

    private static string? GetArg(IReadOnlyDictionary<string, string> args, string key)
        => args.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static bool TryGetBool(IReadOnlyDictionary<string, string> args, string key, out bool result)
    {
        result = false;
        return args.TryGetValue(key, out var value) && bool.TryParse(value, out result);
    }

    private static string JoinArgs(IReadOnlyDictionary<string, string> args, params string[] keys)
        => string.Join(' ', keys.Select(key => GetArg(args, key) ?? string.Empty).Where(value => value.Length > 0));
}
