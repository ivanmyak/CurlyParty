using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Music;
using CurlyBot.TelegramBot.Options;
using CurlyBot.TelegramBot.Services;
using Microsoft.Extensions.Options;

namespace CurlyBot.TelegramBot.Services;

/// <summary>
///     Long-polling цикл Telegram-бота. Регистрирует каждый контакт в IdentityService
///     и передаёт команды/кнопки в scoped-обработчики.
/// </summary>
public sealed class TelegramBotService(
    ITelegramBotClient bot,
    IServiceScopeFactory scopeFactory,
    IOptions<TelegramOptions> options,
    ILogger<TelegramBotService> logger) : BackgroundService
{
    private readonly TelegramOptions _options = options.Value;

    // Момент запуска сервиса: всё, что отправлено до него, пришло из накопленной
    // очереди Telegram и помечается как отставшее.
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    private static readonly BotCommand[] Commands =
    {
        new() { Command = "talk", Description = "Озвучить текст" },
        new() { Command = "linkme", Description = "Связать аккаунт с другим сервисом" },
        new() { Command = "unlinkme", Description = "Разорвать связку" },
        new() { Command = "linkstatus", Description = "Показать связки аккаунтов" },
        new() { Command = "linkuser", Description = "Связать пользователя (администратор)" },
        new() { Command = "unlinkuser", Description = "Разорвать связку пользователя (администратор)" },
        new() { Command = "play_this", Description = "Воспроизвести ссылку в Discord" },
        new() { Command = "play_list", Description = "Показать музыкальную очередь" },
        new() { Command = "play_pause", Description = "Поставить музыку на паузу" },
        new() { Command = "play_stop", Description = "Остановить музыку" },
        new() { Command = "play_play", Description = "Продолжить воспроизведение" },
        new() { Command = "play_next", Description = "Следующий трек" },
        new() { Command = "play_prev", Description = "Предыдущий трек" },
        new() { Command = "play_clean", Description = "Очистить музыкальную очередь" },
        new() { Command = "play_queue_swap", Description = "Поменять треки в очереди местами" },
        new() { Command = "play_queue_remove", Description = "Удалить трек из очереди" },
        new() { Command = "give_me_this", Description = "Скачать материал из ссылки файлом" },
        new() { Command = "voice_train", Description = "Обучить голос (администратор)" },
        new() { Command = "voice_record", Description = "Записать голосовые образцы (администратор)" },
        new() { Command = "voice_train_cancel", Description = "Отменить обучение голоса (администратор)" },
        new() { Command = "voice_train_status", Description = "Статус обучения голоса (администратор)" },
        new() { Command = "voice_train_refresh", Description = "Обновить историю обучения (администратор)" },
        new() { Command = "voice_train_clear", Description = "Очистить завершённые обучения (администратор)" },
        new() { Command = "voice_train_listjobs", Description = "Список заданий обучения (администратор)" },
        new() { Command = "cancel", Description = "Закрыть меню параметров" },
        new() { Command = "help", Description = "Справка" }
    };

    /// <summary>Запускает long-polling и регистрирует список команд бота.</summary>
    /// <param name="stoppingToken">Токен остановки службы.</param>
    /// <returns>Задача работы бота до остановки приложения.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(_options.Token))
            throw new InvalidOperationException("Telegram:Token не настроен.");

        var me = await bot.GetMe(stoppingToken);
        await bot.SetMyCommands(Commands, cancellationToken: stoppingToken);

        var receiverOptions = new ReceiverOptions
        {
            AllowedUpdates = new[] { UpdateType.Message, UpdateType.CallbackQuery },
            DropPendingUpdates = false
        };

        bot.StartReceiving(
            HandleUpdateAsync,
            HandleErrorAsync,
            receiverOptions,
            stoppingToken);

        logger.LogInformation("Telegram-бот @{Username} запущен", me.Username);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // штатная остановка
        }
    }

    private async Task HandleUpdateAsync(
        ITelegramBotClient botClient,
        Update update,
        CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();

            if (update.CallbackQuery is { } callbackQuery)
            {
                if (callbackQuery.Message is { } callbackMessage)
                {
                    var sentAt = ToUtcOffset(callbackMessage.Date);
                    if (LateMessage.IsLate(sentAt, _startedAt))
                    {
                        logger.LogInformation(
                            "Обрабатывается отставшая кнопка от {SentAt} в чате {ChatId}",
                            LateMessage.FormatTimestamp(sentAt),
                            callbackMessage.Chat.Id);
                        var callbackSender = scope.ServiceProvider.GetRequiredService<TelegramSender>();
                        await callbackSender.TrySendTextAsync(
                            callbackMessage.Chat.Id,
                            LateMessage.Notice(sentAt),
                            cancellationToken: cancellationToken);
                    }
                }

                var callbackCommandDialog = scope.ServiceProvider.GetRequiredService<TelegramCommandDialogHandler>();
                if (await callbackCommandDialog.HandleCallbackAsync(callbackQuery, cancellationToken))
                    return;

                var talkDialog = scope.ServiceProvider.GetRequiredService<TelegramTalkDialogHandler>();
                if (await talkDialog.HandleCallbackAsync(callbackQuery, cancellationToken))
                    return;

                var callbackHandler = scope.ServiceProvider.GetRequiredService<TelegramCallbackHandler>();
                await callbackHandler.HandleAsync(callbackQuery, cancellationToken);
                return;
            }

            if (update.Message is not { From: { } from } message)
                return;

            var sender = scope.ServiceProvider.GetRequiredService<TelegramSender>();

            var messageSentAt = ToUtcOffset(message.Date);
            if (LateMessage.IsLate(messageSentAt, _startedAt))
            {
                logger.LogInformation(
                    "Обрабатывается отставшее сообщение {MessageId} от {SentAt}",
                    message.Id,
                    LateMessage.FormatTimestamp(messageSentAt));
                await sender.TrySendTextAsync(
                    message.Chat.Id,
                    LateMessage.Notice(messageSentAt),
                    cancellationToken: cancellationToken);
            }

            await sender.EnsureAccountAsync(from, cancellationToken);

            // Медиа-ссылка в личке Telegram запускает воспроизведение в Discord
            // так же, как ссылка в личных сообщениях Discord-бота.
            if (message.Chat.Type == ChatType.Private &&
                message.Text is { } mediaText &&
                !mediaText.TrimStart().StartsWith('/') &&
                MusicLink.TryExtractSupportedLink(mediaText, out var mediaLink))
            {
                var actionClient = scope.ServiceProvider.GetRequiredService<TelegramActionClient>();
                var playResult = await actionClient.RequestAsync(
                    from,
                    "play_this",
                    new Dictionary<string, string?> { ["link"] = mediaLink },
                    cancellationToken);
                foreach (var chunk in SplitText(playResult.Message, 4000))
                    await sender.TrySendTextAsync(message.Chat.Id, chunk, cancellationToken: cancellationToken);
                return;
            }

            var dialogs = scope.ServiceProvider.GetRequiredService<TalkDialogState>();
            var talk = scope.ServiceProvider.GetRequiredService<TelegramTalkDialogHandler>();
            var commandDialogs = scope.ServiceProvider.GetRequiredService<CommandDialogState>();
            var commandDialog = scope.ServiceProvider.GetRequiredService<TelegramCommandDialogHandler>();
            var hadTalkDraft = dialogs.Get(message.Chat.Id, from.Id) is not null;
            var hadCommandDraft = commandDialogs.Get(message.Chat.Id, from.Id) is not null;
            var isCommand = message.Text is { } draftText && IsKnownCommand(draftText);

            // Пока мастер открыт, текст (в том числе начинающийся с "/", но не команда)
            // считается ответом на текущий шаг.
            if (hadTalkDraft && !isCommand && await talk.HandleMessageAsync(message, cancellationToken))
                return;
            if (hadCommandDraft && !isCommand && await commandDialog.HandleMessageAsync(message, cancellationToken))
                return;

            if (message.Text is not { } text || !text.StartsWith('/'))
                return;

            var trimmed = text.TrimStart();
            if (trimmed.Equals("/cancel", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("/cancel@", StringComparison.OrdinalIgnoreCase))
            {
                if (!await commandDialog.CancelAsync(message, cancellationToken))
                    await talk.CancelAsync(message, cancellationToken);
                return;
            }

            // Любая другая команда завершает незавершённый сценарий.
            if (hadTalkDraft)
                dialogs.Remove(message.Chat.Id, from.Id);
            if (hadCommandDraft)
                commandDialogs.Remove(message.Chat.Id, from.Id);

            if (TelegramTalkDialogHandler.IsBareTalkCommand(text))
            {
                await talk.StartAsync(message, cancellationToken);
                return;
            }

            if (TelegramCommandDialogHandler.TryMatchStart(text, out var commandDefinition))
            {
                await commandDialog.StartAsync(message, commandDefinition, cancellationToken);
                return;
            }

            var commandHandler = scope.ServiceProvider.GetRequiredService<TelegramCommandHandler>();
            await commandHandler.HandleAsync(message, text, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // штатная остановка
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Необработанная ошибка Telegram update {UpdateId}",
                update.Id);
        }
    }

    private static DateTimeOffset ToUtcOffset(DateTime timestamp)
        => new(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc));

    private static bool IsKnownCommand(string text)
    {
        var name = text.TrimStart().Split(' ', 2)[0].ToLowerInvariant();
        var atIndex = name.IndexOf('@');
        if (atIndex > 0)
            name = name[..atIndex];

        name = name.Replace('-', '_');
        return Commands.Any(x => string.Equals("/" + x.Command, name, StringComparison.Ordinal));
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

    private Task HandleErrorAsync(
        ITelegramBotClient botClient,
        Exception exception,
        CancellationToken cancellationToken)
    {
        logger.LogWarning(exception, "Ошибка long-polling Telegram");
        return Task.CompletedTask;
    }
}
