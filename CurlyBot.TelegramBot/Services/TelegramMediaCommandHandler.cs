using Telegram.Bot.Types;

namespace CurlyBot.TelegramBot.Services;

/// <summary>
///     Обрабатывает команды Telegram-бота, связанные с музыкой, файлами и обучением:
///     <c>/play_this</c> и управление очередью, <c>/give_me_this</c>, <c>/voice_train*</c>.
///     Команды Discord-бота отправляются через <see cref="TelegramActionClient" />;
///     права администратора обучения проверяет Discord-бот по связанному аккаунту.
/// </summary>
public sealed class TelegramMediaCommandHandler(
    TelegramActionClient actions,
    TelegramGiveMeThisService giveMeThis,
    TelegramSender sender,
    ILogger<TelegramMediaCommandHandler> logger)
{
    private static readonly HashSet<string> SupportedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "/play_this",
        "/play_list", "/play_pause", "/play_stop", "/play_play",
        "/play_next", "/play_prev", "/play_clean",
        "/play_queue_swap", "/play_queue_remove",
        "/give_me_this",
        "/voice_train", "/voice-train",
        "/voice_record", "/voice-record",
        "/voice_train_cancel", "/voice-train-cancel",
        "/voice_train_status", "/voice-train-status",
        "/voice_train_refresh", "/voice-train-refresh",
        "/voice_train_clear", "/voice-train-clear",
        "/voice_train_listjobs", "/voice-train-listjobs"
    };

    /// <summary>Проверяет, обслуживает ли обработчик команду.</summary>
    /// <param name="command">Команда в нижнем регистре со слешем.</param>
    /// <returns><see langword="true" />, если команда относится к обработчику.</returns>
    public bool CanHandle(string command) => SupportedCommands.Contains(command);

    /// <summary>Выполняет команду и отвечает в чат.</summary>
    /// <param name="message">Сообщение-источник.</param>
    /// <param name="command">Команда со слешем.</param>
    /// <param name="args">Аргументы после команды.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Задача выполнения.</returns>
    public async Task HandleAsync(
        Message message,
        string command,
        string args,
        CancellationToken cancellationToken)
    {
        if (message.From is null)
            return;

        var normalized = command.ToLowerInvariant();

        if (normalized == "/give_me_this")
        {
            var startResult = await giveMeThis.ExecuteAsync(message.Chat.Id, message.From, args, cancellationToken);
            await ReplyAsync(message, startResult.Message, cancellationToken);
            return;
        }

        TelegramActionResult result;
        if (normalized == "/play_this")
            result = await HandlePlayThisAsync(message, args, cancellationToken);
        else if (normalized.StartsWith("/play_", StringComparison.Ordinal))
            result = await HandleMusicControlAsync(message, normalized, args, cancellationToken);
        else
            result = await HandleVoiceTrainAsync(message, normalized, args, cancellationToken);

        await ReplyAsync(message, result.Message, cancellationToken);
    }

    private async Task<TelegramActionResult> HandlePlayThisAsync(
        Message message,
        string args,
        CancellationToken cancellationToken)
    {
        var (parsed, error) = TelegramPlayThisParser.Parse(args);
        if (parsed is null)
            return new TelegramActionResult(false, error ?? TelegramPlayThisParser.BuildUsage());

        var requestArgs = new Dictionary<string, string?>
        {
            ["link"] = parsed.Link,
            ["random_play"] = parsed.RandomPlay ? "true" : "false",
            ["play_now"] = parsed.PlayNow ? "true" : "false",
            ["play_next"] = parsed.PlayNext ? "true" : "false",
            ["main_user"] = parsed.MainUser
        };

        return await actions.RequestAsync(message.From!, "play_this", requestArgs, cancellationToken);
    }

    private async Task<TelegramActionResult> HandleMusicControlAsync(
        Message message,
        string command,
        string args,
        CancellationToken cancellationToken)
    {
        if (command == "/play_list")
            return await actions.RequestAsync(message.From!, "play_list", new Dictionary<string, string?>(), cancellationToken);

        if (command == "/play_queue_swap")
        {
            var tokens = TelegramCommandParser.SplitArgs(args);
            if (tokens.Count != 2 || !int.TryParse(tokens[0], out var first) || !int.TryParse(tokens[1], out var second))
                return new TelegramActionResult(false, "Использование: /play_queue_swap <позиция 1> <позиция 2>.");

            return await actions.RequestAsync(
                message.From!,
                "play_queue_swap",
                new Dictionary<string, string?>
                {
                    ["index_1"] = first.ToString(),
                    ["index_2"] = second.ToString()
                },
                cancellationToken);
        }

        if (command == "/play_queue_remove")
        {
            var tokens = TelegramCommandParser.SplitArgs(args);
            if (tokens.Count != 1 || !int.TryParse(tokens[0], out var index))
                return new TelegramActionResult(false, "Использование: /play_queue_remove <позиция>.");

            return await actions.RequestAsync(
                message.From!,
                "play_queue_remove",
                new Dictionary<string, string?> { ["index"] = index.ToString() },
                cancellationToken);
        }

        if (command == "/play_clean")
        {
            var cleanCurrent = false;
            var trimmed = args.Trim();
            if (trimmed.Length > 0 && !bool.TryParse(trimmed, out cleanCurrent))
                return new TelegramActionResult(false, "Использование: /play_clean [true|false].");

            return await actions.RequestAsync(
                message.From!,
                "play_clean",
                new Dictionary<string, string?> { ["clean_current"] = cleanCurrent ? "true" : "false" },
                cancellationToken);
        }

        return await actions.RequestAsync(
            message.From!,
            command.TrimStart('/'),
            new Dictionary<string, string?>(),
            cancellationToken);
    }

    private async Task<TelegramActionResult> HandleVoiceTrainAsync(
        Message message,
        string command,
        string args,
        CancellationToken cancellationToken)
    {
        var tokens = TelegramCommandParser.SplitArgs(args);
        var arguments = new Dictionary<string, string?>();

        switch (command)
        {
            case "/voice_train":
            case "/voice-train":
            {
                if (tokens.Count == 0)
                    return new TelegramActionResult(
                        false,
                        "Использование: /voice_train <пользователь> [voice_name] [epochs].");

                arguments["user"] = tokens[0];
                if (tokens.Count >= 2)
                    arguments["voice_name"] = tokens[1];
                if (tokens.Count >= 3)
                    arguments["epochs"] = tokens[2];
                break;
            }
            case "/voice_train_status":
            case "/voice-train-status":
                if (tokens.Count == 0)
                    return new TelegramActionResult(false, "Использование: /voice_train_status <job или голос>.");
                arguments["job"] = string.Join(' ', tokens);
                break;
            case "/voice_train_cancel":
            case "/voice-train-cancel":
                if (tokens.Count > 1)
                    return new TelegramActionResult(false, "Использование: /voice_train_cancel [job_id|голос].");
                if (tokens.Count == 1)
                    arguments["job"] = tokens[0];
                break;
            case "/voice_train_clear":
            case "/voice-train-clear":
                if (tokens.Count > 0)
                    arguments["voice"] = tokens[0];
                break;
            case "/voice_train_refresh":
            case "/voice-train-refresh":
                break;
            case "/voice_train_listjobs":
            case "/voice-train-listjobs":
                break;
            case "/voice_record":
            case "/voice-record":
            {
                if (tokens.Count == 0)
                    return new TelegramActionResult(
                        false,
                        "Использование: /voice_record start [record_user] [duration_seconds] | stop.");

                var action = tokens[0].ToLowerInvariant();
                if (action == "stop")
                {
                    if (tokens.Count > 1)
                        return new TelegramActionResult(false, "Использование: /voice_record stop.");
                    arguments["action"] = "stop";
                    break;
                }

                if (action != "start")
                {
                    return new TelegramActionResult(
                        false,
                        "Использование: /voice_record start [record_user] [duration_seconds] | stop.");
                }

                if (tokens.Count > 3)
                {
                    return new TelegramActionResult(
                        false,
                        "Использование: /voice_record start [record_user] [duration_seconds] | stop.");
                }

                arguments["action"] = "start";
                // Прочерк вместо пользователя означает запись инициатора с заданной длительностью.
                if (tokens.Count >= 2 && tokens[1] != "-")
                    arguments["record_user"] = tokens[1];
                if (tokens.Count == 3)
                {
                    if (!int.TryParse(tokens[2], out var durationSeconds))
                        return new TelegramActionResult(false, "Длительность записи должна быть числом секунд.");
                    arguments["duration_seconds"] = durationSeconds.ToString();
                }

                break;
            }
            default:
                return new TelegramActionResult(false, "Неизвестная команда обучения.");
        }

        var remoteCommand = command.StartsWith("/voice_record", StringComparison.Ordinal) ||
                            command.StartsWith("/voice-record", StringComparison.Ordinal)
            ? "voice-record"
            : "voice-train" + command[12..].Replace('_', '-');

        return await actions.RequestAsync(message.From!, remoteCommand, arguments, cancellationToken);
    }

    private async Task ReplyAsync(Message message, string text, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var chunk in SplitText(text, 4000))
                await sender.TrySendTextAsync(message.Chat.Id, chunk, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Не удалось отправить ответ на команду в Telegram {ChatId}", message.Chat.Id);
        }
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
