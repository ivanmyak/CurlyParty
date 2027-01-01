using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using CurlyBot.Contracts.Tts;
using CurlyBot.TelegramBot.Options;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace CurlyBot.TelegramBot.Services;

/// <summary>
///     Обрабатывает текстовые команды Telegram-бота: /talk, /linkme, /linkuser,
///     /unlinkme, /unlinkuser, /linkstatus, /start, /help, а также команды музыки,
///     файлов и обучения голоса через <see cref="TelegramMediaCommandHandler" />.
/// </summary>
public sealed class TelegramCommandHandler(
    ITelegramBotClient bot,
    IdentityServiceClient identity,
    SpeechSynthesisClient speech,
    CrossPlatformDeliveryClient delivery,
    TelegramSender sender,
    TelegramMediaCommandHandler media,
    IOptions<TelegramOptions> options,
    TtsVoiceCatalog voices,
    ILogger<TelegramCommandHandler> logger)
{
    private readonly TelegramOptions _options = options.Value;

    /// <summary>Разбирает и выполняет команду Telegram-бота.</summary>
    /// <param name="message">Сообщение с командой.</param>
    /// <param name="text">Полный текст сообщения.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Задача обработки команды.</returns>
    public async Task HandleAsync(Message message, string text, CancellationToken cancellationToken)
    {
        if (message.From is null)
            return;

        var (command, args) = TelegramCommandParser.SplitCommand(text);
        if (command.Length == 0)
            return;

        try
        {
            switch (command)
            {
                case "/start":
                    await HandleStartAsync(message, cancellationToken);
                    break;
                case "/help":
                    await HandleHelpAsync(message, cancellationToken);
                    break;
                case "/talk":
                    await ExecuteTalkAsync(message, args, cancellationToken);
                    break;
                case "/linkme":
                    await HandleLinkMeAsync(message, args, cancellationToken);
                    break;
                case "/unlinkme":
                    await HandleUnlinkMeAsync(message, cancellationToken);
                    break;
                case "/linkuser":
                    await HandleLinkUserAsync(message, args, cancellationToken);
                    break;
                case "/unlinkuser":
                    await HandleUnlinkUserAsync(message, args, cancellationToken);
                    break;
                case "/linkstatus":
                    await HandleLinkStatusAsync(message, args, cancellationToken);
                    break;
                default:
                    if (media.CanHandle(command))
                    {
                        await media.HandleAsync(message, command, args, cancellationToken);
                        break;
                    }

                    if (message.Chat.Type == ChatType.Private)
                        await ReplyAsync(message, "Неизвестная команда. Используйте /help.", cancellationToken);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Ошибка обработки команды {Command} от {UserId}", command, message.From.Id);
            await ReplyAsync(message, "Не удалось выполнить команду. Попробуйте позже.", cancellationToken);
        }
    }

    private async Task HandleStartAsync(Message message, CancellationToken cancellationToken)
    {
        if (message.From is { } user)
            await sender.EnsureAccountAsync(user, cancellationToken);

        var text =
            "Привет! Я CurlyBot — озвучиваю текст голосом.\n\n" +
            "Команды:\n" +
            "/talk <текст> — озвучить себе (в группе — в этот чат)\n" +
            "/talk <@username|ссылка|ID> <текст> [true|false] [true|false] — озвучить другому пользователю\n" +
            "/talk <текст> --voice irina — озвучить выбранным голосом (" + voices.DescribeAll() + ")\n" +
            "/linkme <@username|ссылка|ID> — связать ваш Telegram с аккаунтом в другом сервисе\n" +
            "/unlinkme — разорвать связку\n" +
            "/linkstatus — показать текущие связки\n" +
            "/cancel — закрыть меню параметров\n\n" +
            "Музыка в Discord (нужна связка Telegram с Discord через /linkme):\n" +
            "/play_this <ссылка> [random_play=true|false] [play_now=true] [play_next=true] [main_user=пользователь] — включить трек или плейлист\n" +
            "Ссылка на YouTube или Яндекс.Музыку, отправленная боту в личку, тоже запускает воспроизведение в Discord.\n" +
            "/play_list — очередь воспроизведения; /play_pause, /play_stop, /play_play, /play_next, /play_prev\n" +
            "/play_queue_swap <позиция 1> <позиция 2>, /play_queue_remove <позиция>, /play_clean [true|false]\n\n" +
            "Файлы из ссылки:\n" +
            "/give_me_this <ссылка> [format=mp3|m4a|ogg|mp4] [items=1,3-5] [merge=true] [archive=true] [archive_format=zip|tar_gz] — скачать файлом\n\n" +
            "Обучение голоса (администратор записи голоса):\n" +
            "/voice_record start [record_user] [duration_seconds] | stop — запись голосовых образцов участника в голосовом канале Discord (по умолчанию — вы, 3600 секунд)\n" +
            "/voice_train <пользователь> [voice_name] [epochs] — запустить обучение\n" +
            "/voice_train_cancel [job_id или голос] — отменить текущее или указанное задание обучения\n" +
            "/voice_train_status <job или голос>, /voice_train_refresh, /voice_train_clear [голос], /voice_train_listjobs\n\n" +
            "Просто /talk (без текста) открывает меню: заполните параметры кнопками и обычными сообщениями,\n" +
            "готовую команду бот отправит сам, когда будет задан текст.\n" +
            "Команды с параметрами (/play_this, /give_me_this, /play_clean, /play_queue_swap, /play_queue_remove,\n" +
            "/voice_record, /voice_train*, /linkme, /linkuser, /unlinkuser, /linkstatus) без аргументов тоже\n" +
            "открывают такое меню с кнопками; параметры можно задать и текстом после команды.\n" +
            "Получателя можно выбрать из списка зарегистрированных пользователей или найти по нику.\n" +
            "Готовую озвучку бот всегда дублирует вам в личные сообщения (как в Discord).\n\n" +
            "У /talk последние два флага: личное сообщение (true/false) и «только текущий сервис» (true/false).\n" +
            "Например: /talk @nick Привет false false — озвучить в Telegram и отправить копию в Discord.";

        await ReplyAsync(message, text, cancellationToken);
    }

    private Task HandleHelpAsync(Message message, CancellationToken cancellationToken)
        => HandleStartAsync(message, cancellationToken);

    /// <summary>Выполняет команду <c>/talk</c> с готовой строкой аргументов.</summary>
    /// <param name="message">Сообщение-источник (задаёт чат и пользователя).</param>
    /// <param name="args">Аргументы команды включая текст и флаги.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Задача озвучки и доставки.</returns>
    public async Task ExecuteTalkAsync(Message message, string args, CancellationToken cancellationToken)
    {
        var (tokens, personal, currentOnly, voiceArg) = TelegramCommandParser.ParseFlags(args);

        if (tokens.Count == 0)
        {
            await ReplyAsync(
                message,
                "Использование: /talk <текст> или /talk <@username|ссылка|ID> <текст> [личное] [только-текущий-сервис] [--voice голос]",
                cancellationToken);
            return;
        }

        var voiceId = TtsVoices.DefaultId;
        if (voiceArg is not null)
        {
            var normalizedVoice = voices.NormalizeSelection(voiceArg);
            if (normalizedVoice is null)
            {
                await ReplyAsync(
                    message,
                    $"Неизвестный голос «{voiceArg}». Доступны: {voices.DescribeAll()}.",
                    cancellationToken);
                return;
            }

            voiceId = normalizedVoice;
        }

        AccountDto? target = null;

        if (TelegramCommandParser.LooksLikeReference(tokens[0]))
        {
            var resolved = await ResolveSingleAsync(tokens[0], cancellationToken);
            if (resolved.Error is not null)
            {
                await ReplyAsync(message, resolved.Error, cancellationToken);
                return;
            }

            target = resolved.Account;
            tokens.RemoveAt(0);
        }
        else if (tokens.Count > 1)
        {
            // Если первый токен — известный ник из базы, считаем его получателем.
            // Связанные аккаунты Discord и Telegram — один человек, а не неоднозначность.
            var found = await identity.FindAccountsAsync(tokens[0], cancellationToken);
            var people = AccountPeople.Group(found.Accounts);
            if (people.Count == 1)
            {
                target = AccountPeople.Representative(people[0], Platforms.Telegram);
                tokens.RemoveAt(0);
            }
        }

        await DeliverTalkAsync(
            message,
            target,
            string.Join(" ", tokens).Trim(),
            personal,
            currentOnly,
            cancellationToken,
            voiceId);
    }

    /// <summary>
    ///     Выполняет <c>/talk</c> с уже разобранными параметрами. Мастер параметров
    ///     передаёт текст как есть, поэтому он не может быть принят за флаг или получателя.
    /// </summary>
    /// <param name="message">Сообщение-источник (задаёт чат и пользователя).</param>
    /// <param name="targetReference">Ссылка на получателя или <see langword="null"/> для отправки себе.</param>
    /// <param name="text">Текст озвучки как есть.</param>
    /// <param name="personal">Признак личного сообщения.</param>
    /// <param name="currentOnly">Признак отправки только в текущий сервис.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <param name="voice">Идентификатор голоса TTS (null — голос по умолчанию).</param>
    /// <returns>Задача озвучки и доставки.</returns>
    public async Task ExecuteTalkAsync(
        Message message,
        string? targetReference,
        string text,
        bool personal,
        bool currentOnly,
        CancellationToken cancellationToken,
        string? voice = null)
    {
        AccountDto? target = null;
        if (!string.IsNullOrWhiteSpace(targetReference))
        {
            var resolved = await ResolveSingleAsync(targetReference, cancellationToken);
            if (resolved.Error is not null)
            {
                await ReplyAsync(message, resolved.Error, cancellationToken);
                return;
            }

            target = resolved.Account;
        }

        await DeliverTalkAsync(message, target, text.Trim(), personal, currentOnly, cancellationToken, voice);
    }

    private async Task DeliverTalkAsync(
        Message message,
        AccountDto? target,
        string text,
        bool personal,
        bool currentOnly,
        CancellationToken cancellationToken,
        string? voice = null)
    {
        var callerUser = message.From!;
        var caller = await sender.EnsureAccountAsync(callerUser, cancellationToken);
        var callerPlatformUser = sender.ToPlatformUser(callerUser);

        if (text.Length == 0)
        {
            await ReplyAsync(message, "Текст пустой. Укажите, что озвучить.", cancellationToken);
            return;
        }

        if (text.Length > _options.MaxTextLength)
        {
            await ReplyAsync(
                message,
                $"Текст слишком длинный (максимум {_options.MaxTextLength} символов, а в сообщении {text.Length}).",
                cancellationToken);
            return;
        }

        ProfileDto profile;
        try
        {
            profile = target is null
                ? await identity.GetProfileAsync(Platforms.Telegram, caller.ExternalId, cancellationToken)
                  ?? new ProfileDto(caller, Array.Empty<AccountDto>())
                : await identity.GetProfileAsync(target.Platform, target.ExternalId, cancellationToken)
                  ?? new ProfileDto(target, Array.Empty<AccountDto>());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Не удалось получить профиль получателя {Target}", target?.ExternalId);
            await ReplyAsync(message, "Сервис пользователей временно недоступен. Попробуйте позже.", cancellationToken);
            return;
        }

        var effectiveTarget = target ?? caller;
        var isSelf = effectiveTarget.Platform == Platforms.Telegram &&
                     effectiveTarget.ExternalId == caller.ExternalId;

        var voiceSpec = voices.NormalizeSelection(voice) ?? TtsVoices.DefaultId;

        logger.LogInformation(
            "[TELEGRAM/TALK] Caller={Caller}({CallerId}), Target={TargetPlatform}/{TargetId} ({TargetName}), PM={PM}, CurrentOnly={CurrentOnly}, Voice={Voice}, Text=\"{Text}\"",
            caller.DisplayName,
            caller.ExternalId,
            effectiveTarget.Platform,
            effectiveTarget.ExternalId,
            effectiveTarget.DisplayName,
            personal,
            currentOnly,
            voiceSpec,
            text);

        var messages = new List<string>();
        SpeechSynthesisResult speechResult;

        try
        {
            speechResult = await speech.SynthesizeAsync(text, voiceSpec, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Не удалось синтезировать речь для Telegram");
            await ReplyAsync(message, "Сервис озвучки временно недоступен. Попробуйте позже.", cancellationToken);
            return;
        }

        var notification = isSelf
            ? "Вы отправили сообщение самому себе:"
            : $"{callerPlatformUser.DisplayName} сказал вам:";

        var targetDelivered = await DeliverToAccountAsync(
            message.Chat,
            effectiveTarget,
            speechResult,
            isSelf,
            personal,
            notification,
            callerPlatformUser,
            cancellationToken);

        messages.Add(targetDelivered
            ? isSelf
                ? "Озвучка отправлена в этот чат."
                : $"Озвучка отправлена пользователю {effectiveTarget.DisplayName}."
            : "Не удалось доставить озвучку получателю.");

        if (!currentOnly)
        {
            var linked = profile.LinkedAccounts.FirstOrDefault(x =>
                (!string.Equals(x.Platform, effectiveTarget.Platform, StringComparison.OrdinalIgnoreCase) ||
                 x.ExternalId != effectiveTarget.ExternalId) &&
                // Копию самому отправителю отправляем отдельно, ниже.
                (!string.Equals(x.Platform, caller.Platform, StringComparison.OrdinalIgnoreCase) ||
                 x.ExternalId != caller.ExternalId));

            if (linked is null)
            {
                messages.Add("Связанный аккаунт на другой платформе не найден.");
            }
            else
            {
                var linkedDelivered = await DeliverToAccountAsync(
                    message.Chat,
                    linked,
                    speechResult,
                    isSelf,
                    personal,
                    notification,
                    callerPlatformUser,
                    cancellationToken);

                messages.Add(linkedDelivered
                    ? $"Копия отправлена связанному аккаунту {linked.DisplayName} в {Platforms.DisplayName(linked.Platform)}."
                    : $"Не удалось отправить копию в {Platforms.DisplayName(linked.Platform)}.");
            }
        }

        // Как в Discord: готовую озвучку всегда дублируем отправителю в личные сообщения.
        // Если озвучка и так ушла в его же чат (себе в приват или в личку), копия не нужна.
        var primaryInCallerChat = isSelf &&
                                  (personal || message.Chat.Type == ChatType.Private);
        if (!primaryInCallerChat)
        {
            var senderCaption = isSelf
                ? "Вы отправили сообщение самому себе:"
                : $"Вы отправили пользователю {effectiveTarget.DisplayName} сообщение:";

            var senderCopyDelivered = await sender.TrySendVoiceAsync(
                callerUser.Id,
                speechResult.WavPath,
                speechResult.OggPath,
                senderCaption,
                cancellationToken);

            messages.Add(senderCopyDelivered
                ? "Копия озвучки отправлена вам в личные сообщения."
                : "Не удалось отправить копию в личные сообщения: откройте чат с ботом и нажмите /start.");
        }

        await ReplyAsync(message, string.Join("\n", messages), cancellationToken);
    }

    private async Task<bool> DeliverToAccountAsync(
        Chat commandChat,
        AccountDto target,
        SpeechSynthesisResult speechResult,
        bool isSelf,
        bool personal,
        string notification,
        Contracts.Models.PlatformUser caller,
        CancellationToken cancellationToken)
    {
        try
        {
            if (target.Platform == Platforms.Telegram)
            {
                if (!long.TryParse(target.ExternalId, out var targetChatId))
                    return false;

                var chatId = targetChatId;
                if (isSelf && !personal && commandChat.Type is ChatType.Group or ChatType.Supergroup)
                    chatId = commandChat.Id;

                var caption = isSelf && chatId == targetChatId && commandChat.Type == ChatType.Private
                    ? null
                    : notification;

                return await sender.TrySendVoiceAsync(
                    chatId,
                    speechResult.WavPath,
                    speechResult.OggPath,
                    caption,
                    cancellationToken);
            }

            await delivery.DeliverAsync(
                target.Platform,
                target.ExternalId,
                target.DisplayName,
                caller.DisplayName,
                isSelf ? "Вы отправили сообщение самому себе:" : $"{caller.DisplayName} сказал вам:",
                speechResult,
                cancellationToken);

            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Не удалось доставить озвучку в {Platform} пользователю {TargetId}",
                target.Platform,
                target.ExternalId);
            return false;
        }
    }

    private async Task HandleLinkMeAsync(Message message, string args, CancellationToken cancellationToken)
    {
        var user = message.From!;
        if (string.IsNullOrWhiteSpace(args))
        {
            await ReplyAsync(
                message,
                "Использование: /linkme <@username, ссылка на профиль или ID аккаунта в другом сервисе>",
                cancellationToken);
            return;
        }

        await sender.EnsureAccountAsync(user, cancellationToken);

        var targetPlatform = AccountQuery.ResolveLinkTargetPlatform(args, Platforms.Telegram);
        var result = await identity.CreateLinkRequestAsync(
            Platforms.Telegram,
            user.Id.ToString(),
            targetPlatform,
            args,
            cancellationToken);

        await ReplyAsync(message, result.Message, cancellationToken);
    }

    private async Task HandleUnlinkMeAsync(Message message, CancellationToken cancellationToken)
    {
        var user = message.From!;
        var result = await identity.UnlinkAsync(Platforms.Telegram, user.Id.ToString(), cancellationToken);
        await ReplyAsync(message, result.Message, cancellationToken);
    }

    private async Task HandleLinkUserAsync(Message message, string args, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(message, cancellationToken))
        {
            await ReplyAsync(message, "Команда доступна только администратору.", cancellationToken);
            return;
        }

        var tokens = TelegramCommandParser.SplitArgs(args);
        if (tokens.Count < 2)
        {
            await ReplyAsync(
                message,
                "Использование: /linkuser <пользователь> <@username|ссылка|ID другого сервиса>\n" +
                "Например: /linkuser @telegram_user @discord_user",
                cancellationToken);
            return;
        }

        var sourceQuery = tokens[0];
        var targetQuery = string.Join(" ", tokens.Skip(1));
        var source = await ResolveSourceAccountAsync(sourceQuery, cancellationToken);
        if (source.Error is not null)
        {
            await ReplyAsync(message, source.Error, cancellationToken);
            return;
        }

        var targetPlatform = AccountQuery.ResolveLinkTargetPlatform(targetQuery, source.Account!.Platform);
        var result = await identity.AdminLinkAsync(
            source.Account.Platform,
            source.Account.ExternalId,
            targetPlatform,
            targetQuery,
            cancellationToken);

        logger.LogInformation(
            "[TELEGRAM/LINK] Администратор {Admin} связал {Source} с {Target} ({Status})",
            message.From!.Id,
            source.Account.ExternalId,
            targetQuery,
            result.Status);

        await ReplyAsync(message, result.Message, cancellationToken);
    }

    private async Task HandleUnlinkUserAsync(Message message, string args, CancellationToken cancellationToken)
    {
        if (!await IsAdminAsync(message, cancellationToken))
        {
            await ReplyAsync(message, "Команда доступна только администратору.", cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(args))
        {
            await ReplyAsync(message, "Использование: /unlinkuser <@username|ссылка|ID>", cancellationToken);
            return;
        }

        var resolved = await ResolveSingleAsync(args.Trim(), cancellationToken);
        if (resolved.Error is not null)
        {
            await ReplyAsync(message, resolved.Error, cancellationToken);
            return;
        }

        var result = await identity.UnlinkAsync(
            resolved.Account!.Platform,
            resolved.Account.ExternalId,
            cancellationToken);

        await ReplyAsync(message, result.Message, cancellationToken);
    }

    private async Task HandleLinkStatusAsync(Message message, string args, CancellationToken cancellationToken)
    {
        var user = message.From!;
        var isAdmin = await IsAdminAsync(message, cancellationToken);

        AccountDto account;
        if (string.IsNullOrWhiteSpace(args))
        {
            account = await sender.EnsureAccountAsync(user, cancellationToken);
        }
        else
        {
            if (!isAdmin)
            {
                await ReplyAsync(
                    message,
                    "Просматривать чужие связки может только администратор.",
                    cancellationToken);
                return;
            }

            var resolved = await ResolveSingleAsync(args.Trim(), cancellationToken);
            if (resolved.Error is not null)
            {
                await ReplyAsync(message, resolved.Error, cancellationToken);
                return;
            }

            account = resolved.Account!;
        }

        var profile = await identity.GetProfileAsync(account.Platform, account.ExternalId, cancellationToken);
        if (profile is null)
        {
            await ReplyAsync(message, "Профиль не найден в базе.", cancellationToken);
            return;
        }

        if (profile.LinkedAccounts.Count == 0)
        {
            await ReplyAsync(
                message,
                $"{account.DisplayName}: связанных аккаунтов нет.\n" +
                "Используйте /linkme <@username или ссылка>, чтобы создать связку.",
                cancellationToken);
            return;
        }

        var own = profile.Account;
        var lines = new List<string>
        {
            $"- {Platforms.DisplayName(own.Platform)}: {own.DisplayName} (@{own.Username}) — текущий аккаунт" +
            (own.DmBlocked ? " — недоступен" : string.Empty)
        };
        lines.AddRange(profile.LinkedAccounts.Select(x =>
            $"- {Platforms.DisplayName(x.Platform)}: {x.DisplayName} (@{x.Username})" +
            (x.DmBlocked ? " — недоступен" : string.Empty)));

        await ReplyAsync(
            message,
            $"Связки {account.DisplayName}:\n{string.Join("\n", lines)}",
            cancellationToken);
    }

    private async Task<(AccountDto? Account, string? Error)> ResolveSourceAccountAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var explicitPlatform = AccountQuery.DetectExplicitPlatform(query);
        var found = await identity.FindAccountsAsync(query, cancellationToken);
        var candidates = found.Accounts
            .Where(x => explicitPlatform is null ||
                        string.Equals(x.Platform, explicitPlatform, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (candidates.Count == 0 && explicitPlatform is null && found.Accounts.Count == 1)
            candidates = found.Accounts.ToList();

        if (candidates.Count == 0)
            return (null, $"Аккаунт «{query}» не найден. Пользователь должен сначала написать боту.");

        if (candidates.Count > 1)
        {
            var variants = string.Join(", ", candidates.Select(x =>
                $"{Platforms.DisplayName(x.Platform)}: @{x.Username} ({x.DisplayName})"));
            return (null, $"Найдено несколько аккаунтов: {variants}. Укажите платформу или ID.");
        }

        return (candidates[0], null);
    }

    private async Task<(AccountDto? Account, string? Error)> ResolveSingleAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var found = await identity.FindAccountsAsync(query, cancellationToken);

        // Явно указанная платформа (discord:, tg:, ссылка) важнее предпочтения
        // текущего сервиса: пользователь уже выбрал, кого именно имеет в виду.
        var explicitPlatform = AccountQuery.DetectExplicitPlatform(query);
        var candidates = explicitPlatform is null
            ? found.Accounts
            : found.Accounts
                .Where(x => string.Equals(x.Platform, explicitPlatform, StringComparison.OrdinalIgnoreCase))
                .ToArray();

        // Связанные аккаунты разных платформ относятся к одному человеку.
        var people = AccountPeople.Group(candidates);
        if (people.Count == 0)
            return (null, $"Пользователь «{query}» не найден. Укажите @username из базы, ссылку или ID.");

        if (people.Count > 1)
        {
            var variants = string.Join(", ", people.Select(person => AccountPeople.Describe(person)));
            return (null, $"Найдено несколько человек: {variants}. Уточните платформу или укажите ссылку/ID.");
        }

        return (
            AccountPeople.Representative(people[0], explicitPlatform ?? Platforms.Telegram),
            null);
    }

    private async Task<bool> IsAdminAsync(Message message, CancellationToken cancellationToken)
    {
        if (message.From is null)
            return false;

        if (_options.AdminUserIds.Any(x =>
                string.Equals(x, message.From.Id.ToString(), StringComparison.Ordinal)))
            return true;

        if (message.Chat.Type is not (ChatType.Group or ChatType.Supergroup))
            return false;

        try
        {
            var member = await bot.GetChatMember(
                message.Chat.Id,
                message.From.Id,
                cancellationToken);

            return member is ChatMemberOwner or ChatMemberAdministrator;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Не удалось проверить права администратора Telegram {UserId}", message.From.Id);
            return false;
        }
    }

    private Task ReplyAsync(Message message, string text, CancellationToken cancellationToken)
        => sender.TrySendTextAsync(message.Chat.Id, text, cancellationToken: cancellationToken);
}
