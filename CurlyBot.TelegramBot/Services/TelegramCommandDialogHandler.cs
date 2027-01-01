using System.Text;
using System.Text.RegularExpressions;
using CurlyBot.Clients;
using CurlyBot.Contracts;
using CurlyBot.Contracts.Identity;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace CurlyBot.TelegramBot.Services;

/// <summary>
///     Пошаговый ввод параметров команд Telegram-бота через inline-кнопки и
///     обычные сообщения — по аналогии с мастером команды <c>/talk</c>.
///     Поддерживает все команды из <see cref="TelegramCommandDialogCatalog" />.
/// </summary>
public sealed class TelegramCommandDialogHandler(
    ITelegramBotClient bot,
    IdentityServiceClient identity,
    CommandDialogState dialogs,
    TelegramCommandHandler commands,
    TelegramSender sender,
    ILogger<TelegramCommandDialogHandler> logger)
{
    private const string CallbackPrefix = "cmd:";
    private const int MaxUserSuggestions = 25;
    private const int MaxUserButtons = 10;
    private const int ButtonTextLimit = 64;

    private static readonly Regex VoiceNamePattern = new(
        "^[a-zA-Z0-9][a-zA-Z0-9_-]{1,31}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Проверяет, что сообщение — вызов команды с мастером параметров без аргументов.</summary>
    /// <param name="text">Текст сообщения.</param>
    /// <param name="definition">Описание команды, если нужно открыть мастер.</param>
    /// <returns><see langword="true"/>, если нужно открыть меню параметров.</returns>
    public static bool TryMatchStart(string text, out CommandDialogDefinition definition)
    {
        definition = null!;
        var (command, args) = TelegramCommandParser.SplitCommand(text);
        if (command.Length == 0 || !string.IsNullOrWhiteSpace(args))
            return false;

        return TelegramCommandDialogCatalog.TryGet(command, out definition);
    }

    /// <summary>Начинает сценарий для команды из текста сообщения, если она поддерживает мастер.</summary>
    /// <param name="message">Сообщение с командой без аргументов.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns><see langword="true"/>, если меню параметров открыто.</returns>
    public async Task<bool> StartAsync(Message message, CancellationToken cancellationToken)
    {
        if (message.Text is null || !TryMatchStart(message.Text, out var definition))
            return false;

        return await StartAsync(message, definition, cancellationToken);
    }

    /// <summary>Начинает сценарий и отправляет меню параметров команды.</summary>
    /// <param name="commandMessage">Сообщение с командой.</param>
    /// <param name="definition">Описание команды.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns><see langword="true"/>, если меню отправлено и черновик сохранён.</returns>
    public async Task<bool> StartAsync(
        Message commandMessage,
        CommandDialogDefinition definition,
        CancellationToken cancellationToken)
    {
        if (commandMessage.From is null)
            return false;

        var draft = dialogs.Start(
            commandMessage.Chat.Id,
            commandMessage.From.Id,
            definition.Command,
            commandMessage);
        foreach (var field in definition.Fields)
            draft.Values[field.Key] = field.DefaultValue;

        var menu = BuildMenu(draft, definition);
        var sent = await sender.TrySendTextMessageAsync(
            commandMessage.Chat.Id,
            menu.Text,
            menu.Keyboard,
            cancellationToken);
        if (sent is null)
        {
            dialogs.Remove(commandMessage.Chat.Id, commandMessage.From.Id);
            return false;
        }

        draft.MenuMessageId = sent.Id;
        logger.LogInformation(
            "[TELEGRAM/CMD] Открыт мастер {Command}: чат {ChatId}, пользователь {UserId}",
            definition.Command,
            commandMessage.Chat.Id,
            commandMessage.From.Id);
        return true;
    }

    /// <summary>Закрывает мастер параметров, если он открыт.</summary>
    /// <param name="message">Сообщение с командой <c>/cancel</c>.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns><see langword="true"/>, если мастер был открыт и закрыт.</returns>
    public async Task<bool> CancelAsync(Message message, CancellationToken cancellationToken)
    {
        if (message.From is null)
            return false;

        var draft = dialogs.Get(message.Chat.Id, message.From.Id);
        if (draft is null)
            return false;

        dialogs.Remove(draft.ChatId, draft.UserId);
        await EditAsync(draft.ChatId, draft.MenuMessageId, "Отменено.", null, cancellationToken);
        await sender.TrySendTextAsync(
            draft.ChatId,
            "Меню параметров закрыто.",
            cancellationToken: cancellationToken);
        return true;
    }

    /// <summary>Обрабатывает ответ пользователя на текущем шаге сценария.</summary>
    /// <param name="message">Сообщение пользователя.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns><see langword="true"/>, если сообщение относилось к сценарию.</returns>
    public async Task<bool> HandleMessageAsync(Message message, CancellationToken cancellationToken)
    {
        if (message.From is null)
            return false;

        var draft = dialogs.Get(message.Chat.Id, message.From.Id);
        if (draft is null)
            return false;

        if (!TelegramCommandDialogCatalog.TryGet(draft.Command, out var definition))
        {
            dialogs.Remove(draft.ChatId, draft.UserId);
            return false;
        }

        dialogs.Touch(draft);

        if (message.Text is null)
        {
            draft.Hint = "Нужно именно текстовое сообщение.";
            await RenderCurrentStepAsync(draft, definition, cancellationToken);
            return true;
        }

        var value = message.Text.Trim();
        if (draft.Step == CommandDialogStep.Input)
        {
            await HandleInputAsync(draft, definition, value, cancellationToken);
            return true;
        }

        if (draft.Step == CommandDialogStep.User)
        {
            await HandleUserInputAsync(draft, definition, value, cancellationToken);
            return true;
        }

        draft.Hint = "Выберите параметр кнопкой под сообщением с меню.";
        await RenderMenuAsync(draft, definition, cancellationToken);
        dialogs.Touch(draft);
        return true;
    }

    /// <summary>Обрабатывает нажатия inline-кнопок мастера параметров.</summary>
    /// <param name="callbackQuery">Данные callback-запроса Telegram.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns><see langword="true"/>, если кнопка относилась к мастеру.</returns>
    public async Task<bool> HandleCallbackAsync(
        CallbackQuery callbackQuery,
        CancellationToken cancellationToken)
    {
        var data = callbackQuery.Data;
        if (string.IsNullOrWhiteSpace(data) ||
            !data.StartsWith(CallbackPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var action = data[CallbackPrefix.Length..];
        var message = callbackQuery.Message;
        var chatId = message?.Chat.Id ?? 0;
        var draft = dialogs.Get(chatId, callbackQuery.From.Id);

        if (draft is null)
        {
            const string finished = "Сценарий завершён. Вызовите команду заново.";
            if (message is not null)
                await EditAsync(chatId, message.Id, finished, null, cancellationToken);
            await AnswerAsync(callbackQuery.Id, finished, cancellationToken);
            return true;
        }

        if (message is null || message.Id != draft.MenuMessageId ||
            !TelegramCommandDialogCatalog.TryGet(draft.Command, out var definition))
        {
            const string outdated = "Это меню устарело. Откройте команду заново.";
            if (message is not null)
                await EditAsync(message.Chat.Id, message.Id, outdated, null, cancellationToken);
            await AnswerAsync(callbackQuery.Id, outdated, cancellationToken);
            return true;
        }

        dialogs.Touch(draft);
        var answered = false;

        if (action.StartsWith("f:", StringComparison.OrdinalIgnoreCase))
        {
            await HandleFieldButtonAsync(draft, definition, action[2..], cancellationToken);
        }
        else if (action.StartsWith("o:", StringComparison.OrdinalIgnoreCase))
        {
            await HandleChoiceButtonAsync(draft, definition, action[2..], callbackQuery, cancellationToken);
            answered = true;
        }
        else if (action.StartsWith("k:", StringComparison.OrdinalIgnoreCase))
        {
            await HandleUserPickAsync(draft, definition, action[2..], callbackQuery, cancellationToken);
            answered = true;
        }
        else
        {
            switch (action)
            {
                case "b":
                    draft.Step = CommandDialogStep.Menu;
                    draft.ActiveFieldKey = null;
                    draft.Hint = null;
                    await RenderMenuAsync(draft, definition, cancellationToken);
                    break;
                case "x":
                    dialogs.Remove(draft.ChatId, draft.UserId);
                    await EditAsync(draft.ChatId, message.Id, "Отменено.", null, cancellationToken);
                    await AnswerAsync(callbackQuery.Id, "Отменено.", cancellationToken);
                    answered = true;
                    break;
                case "z":
                    ClearActiveField(draft, definition);
                    draft.Step = CommandDialogStep.Menu;
                    draft.ActiveFieldKey = null;
                    draft.Hint = null;
                    await RenderMenuAsync(draft, definition, cancellationToken);
                    await AnswerAsync(callbackQuery.Id, "Значение сброшено.", cancellationToken);
                    answered = true;
                    break;
                case "s":
                    answered = true;
                    await ExecuteAsync(draft, definition, callbackQuery, cancellationToken);
                    break;
                default:
                    await AnswerAsync(callbackQuery.Id, "Неизвестная кнопка.", cancellationToken);
                    answered = true;
                    break;
            }
        }

        dialogs.Touch(draft);
        if (!answered)
            await AnswerAsync(callbackQuery.Id, null, cancellationToken);

        return true;
    }

    private async Task HandleFieldButtonAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        string fieldKey,
        CancellationToken cancellationToken)
    {
        var field = FindField(definition, fieldKey);
        if (field is null)
            return;

        draft.Hint = null;
        draft.ActiveFieldKey = field.Key;

        switch (field.Kind)
        {
            case CommandFieldKind.Toggle:
                draft.Values[field.Key] = TelegramCommandDialogCatalog.Bool(draft.Values, field.Key)
                    ? "false"
                    : "true";
                draft.ActiveFieldKey = null;
                draft.Step = CommandDialogStep.Menu;
                await RenderMenuAsync(draft, definition, cancellationToken);
                break;

            case CommandFieldKind.Choice:
                draft.Step = CommandDialogStep.Choices;
                await RenderChoicesAsync(draft, definition, field, cancellationToken);
                break;

            case CommandFieldKind.User:
                draft.Step = CommandDialogStep.User;
                draft.UserOptions.Clear();
                var (preferredPlatform, requiredPlatform) = GetPlatformPreferences(definition, draft, field);
                try
                {
                    var suggestions = await identity.SuggestAccountsAsync(null, MaxUserSuggestions, cancellationToken);
                    FillUserOptions(draft, suggestions, preferredPlatform, requiredPlatform);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "[TELEGRAM/CMD] Не удалось загрузить подсказки пользователей");
                }

                await RenderUserStepAsync(draft, definition, field, null, cancellationToken);
                break;

            default:
                draft.Step = CommandDialogStep.Input;
                await RenderInputAsync(draft, definition, field, cancellationToken);
                break;
        }
    }

    private async Task HandleChoiceButtonAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        string payload,
        CallbackQuery callbackQuery,
        CancellationToken cancellationToken)
    {
        var parts = payload.Split(':', 2);
        if (parts.Length != 2 || !int.TryParse(parts[1], out var optionIndex))
        {
            await AnswerAsync(callbackQuery.Id, "Не удалось выбрать значение.", cancellationToken);
            return;
        }

        var field = FindField(definition, parts[0]);
        if (field?.Options is null || optionIndex < 0 || optionIndex >= field.Options.Count)
        {
            await AnswerAsync(callbackQuery.Id, "Не удалось выбрать значение.", cancellationToken);
            return;
        }

        var option = field.Options[optionIndex];
        draft.Values[field.Key] = option.Value;
        draft.ValueLabels.Remove(field.Key);
        draft.Step = CommandDialogStep.Menu;
        draft.ActiveFieldKey = null;
        draft.Hint = null;
        await RenderMenuAsync(draft, definition, cancellationToken);
        await AnswerAsync(callbackQuery.Id, $"Выбрано: {option.Label}", cancellationToken);
    }

    private async Task HandleUserPickAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        string indexValue,
        CallbackQuery callbackQuery,
        CancellationToken cancellationToken)
    {
        if (!int.TryParse(indexValue, out var optionIndex) ||
            optionIndex < 0 ||
            optionIndex >= draft.UserOptions.Count ||
            draft.ActiveFieldKey is not { } fieldKey ||
            FindField(definition, fieldKey) is not { } field)
        {
            await AnswerAsync(callbackQuery.Id, "Не удалось выбрать пользователя.", cancellationToken);
            return;
        }

        var option = draft.UserOptions[optionIndex];
        draft.Values[field.Key] = option.Reference;
        draft.ValueLabels[field.Key] = option.Label;
        draft.Step = CommandDialogStep.Menu;
        draft.ActiveFieldKey = null;
        draft.Hint = null;
        await RenderMenuAsync(draft, definition, cancellationToken);
        await AnswerAsync(callbackQuery.Id, option.Label, cancellationToken);
    }

    private async Task HandleInputAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        string value,
        CancellationToken cancellationToken)
    {
        var field = draft.ActiveFieldKey is null ? null : FindField(definition, draft.ActiveFieldKey);
        if (field is null)
        {
            draft.Step = CommandDialogStep.Menu;
            await RenderMenuAsync(draft, definition, cancellationToken);
            return;
        }

        if (!TryValidateInput(definition, field, value, out var normalized, out var error))
        {
            draft.Hint = error;
            await RenderInputAsync(draft, definition, field, cancellationToken);
            return;
        }

        draft.Values[field.Key] = normalized.Length == 0 ? null : normalized;
        draft.ValueLabels.Remove(field.Key);
        draft.Step = CommandDialogStep.Menu;
        draft.ActiveFieldKey = null;
        draft.Hint = null;
        await RenderMenuAsync(draft, definition, cancellationToken);
    }

    private async Task HandleUserInputAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        string value,
        CancellationToken cancellationToken)
    {
        var field = draft.ActiveFieldKey is null ? null : FindField(definition, draft.ActiveFieldKey);
        if (field is null)
        {
            draft.Step = CommandDialogStep.Menu;
            await RenderMenuAsync(draft, definition, cancellationToken);
            return;
        }

        if (value.Length == 0)
        {
            draft.Hint = "Отправьте @username, ID или ссылку.";
            await RenderUserStepAsync(draft, definition, field, value, cancellationToken);
            return;
        }

        if (!field.Required && IsClearingValue(value))
        {
            draft.Values[field.Key] = null;
            draft.ValueLabels.Remove(field.Key);
            draft.Step = CommandDialogStep.Menu;
            draft.ActiveFieldKey = null;
            draft.Hint = null;
            await RenderMenuAsync(draft, definition, cancellationToken);
            return;
        }

        try
        {
            var (preferredPlatform, requiredPlatform) = GetPlatformPreferences(definition, draft, field);
            var found = await identity.FindAccountsAsync(value, cancellationToken);
            var people = FilterPeople(AccountPeople.Group(found.Accounts), requiredPlatform);
            if (people.Count == 1)
            {
                var representative = AccountPeople.Representative(people[0], preferredPlatform);
                draft.Values[field.Key] = AccountQuery.ToReference(representative);
                draft.ValueLabels[field.Key] = AccountPeople.Describe(people[0], preferredPlatform);
                draft.Step = CommandDialogStep.Menu;
                draft.ActiveFieldKey = null;
                draft.Hint = null;
                await RenderMenuAsync(draft, definition, cancellationToken);
                return;
            }

            var suggestions = people.Count > 1
                ? found.Accounts
                : await identity.SuggestAccountsAsync(value, MaxUserSuggestions, cancellationToken);
            FillUserOptions(draft, suggestions, preferredPlatform, requiredPlatform);
            draft.Hint = people.Count > 1
                ? "Найдено несколько человек. Выберите нужного кнопкой."
                : draft.UserOptions.Count == 0
                    ? $"«{value}» не найден{(requiredPlatform is null ? string.Empty : $" ({Platforms.DisplayName(requiredPlatform)})")}. Укажите @username, ID или ссылку."
                    : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[TELEGRAM/CMD] Не удалось найти пользователя по запросу {Query}", value);
            draft.Hint = "Сервис пользователей временно недоступен. Попробуйте позже.";
        }

        await RenderUserStepAsync(draft, definition, field, value, cancellationToken);
    }

    private async Task RenderCurrentStepAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        CancellationToken cancellationToken)
    {
        var field = draft.ActiveFieldKey is null ? null : FindField(definition, draft.ActiveFieldKey);
        switch (draft.Step)
        {
            case CommandDialogStep.Input when field is not null:
                await RenderInputAsync(draft, definition, field, cancellationToken);
                break;
            case CommandDialogStep.User when field is not null:
                await RenderUserStepAsync(draft, definition, field, null, cancellationToken);
                break;
            case CommandDialogStep.Choices when field is not null:
                await RenderChoicesAsync(draft, definition, field, cancellationToken);
                break;
            default:
                await RenderMenuAsync(draft, definition, cancellationToken);
                break;
        }
    }

    private async Task RenderMenuAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        CancellationToken cancellationToken)
    {
        var menu = BuildMenu(draft, definition);
        await EditAsync(draft.ChatId, draft.MenuMessageId, menu.Text, menu.Keyboard, cancellationToken);
    }

    private async Task RenderInputAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        CommandFieldDefinition field,
        CancellationToken cancellationToken)
    {
        var current = TelegramCommandDialogCatalog.Get(draft.Values, field.Key);
        var text = new StringBuilder();
        text.Append("✏️ ").Append(field.Label).Append("\n\n");
        text.Append(field.Kind == CommandFieldKind.Int
            ? "Отправьте положительное целое число обычным сообщением."
            : "Отправьте значение обычным сообщением.");
        if (current is not null)
            text.Append("\nТекущее значение: ").Append(current);
        if (!string.IsNullOrWhiteSpace(draft.Hint))
            text.Append("\n\n⚠️ ").Append(draft.Hint);

        var rows = new List<InlineKeyboardButton[]>();
        if (!field.Required)
        {
            rows.Add(new[]
            {
                InlineKeyboardButton.WithCallbackData("✖️ Очистить", $"{CallbackPrefix}z")
            });
        }

        rows.Add(new[]
        {
            InlineKeyboardButton.WithCallbackData("« Назад", $"{CallbackPrefix}b"),
            InlineKeyboardButton.WithCallbackData("❌ Отмена", $"{CallbackPrefix}x")
        });

        await EditAsync(
            draft.ChatId,
            draft.MenuMessageId,
            text.ToString(),
            new InlineKeyboardMarkup(rows),
            cancellationToken);
        draft.Hint = null;
    }

    private async Task RenderChoicesAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        CommandFieldDefinition field,
        CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        text.Append("📋 ").Append(field.Label).Append("\n\n");
        text.Append(string.IsNullOrWhiteSpace(draft.Hint)
            ? "Выберите значение кнопкой."
            : "⚠️ " + draft.Hint);
        if (!string.IsNullOrWhiteSpace(draft.Hint))
            draft.Hint = null;

        var rows = new List<InlineKeyboardButton[]>();
        var current = TelegramCommandDialogCatalog.Get(draft.Values, field.Key);
        if (field.Options is not null)
        {
            for (var i = 0; i < field.Options.Count; i++)
            {
                var option = field.Options[i];
                var selected = string.Equals(current, option.Value, StringComparison.OrdinalIgnoreCase);
                rows.Add(new[]
                {
                    InlineKeyboardButton.WithCallbackData(
                        selected ? $"✅ {option.Label}" : option.Label,
                        $"{CallbackPrefix}o:{field.Key}:{i}")
                });
            }
        }

        rows.Add(new[]
        {
            InlineKeyboardButton.WithCallbackData("« Назад", $"{CallbackPrefix}b"),
            InlineKeyboardButton.WithCallbackData("❌ Отмена", $"{CallbackPrefix}x")
        });

        await EditAsync(
            draft.ChatId,
            draft.MenuMessageId,
            text.ToString(),
            new InlineKeyboardMarkup(rows),
            cancellationToken);
    }

    private async Task RenderUserStepAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        CommandFieldDefinition field,
        string? query,
        CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        text.Append("👤 ").Append(field.Label).Append("\n\n");
        if (draft.UserOptions.Count == 0)
        {
            text.Append(string.IsNullOrWhiteSpace(query)
                ? "В базе пока нет зарегистрированных пользователей. Отправьте @username, ID или ссылку."
                : $"По запросу «{query}» никого не найдено. Отправьте @username, ID или ссылку, чтобы уточнить.");
        }
        else
        {
            text.Append(string.IsNullOrWhiteSpace(query)
                ? "Выберите пользователя из списка или отправьте @username, ID либо ссылку — список отфильтруется по мере ввода."
                : $"Поиск по «{query}». Выберите пользователя кнопкой или продолжите ввод.");
            if (draft.UserOptions.Count >= MaxUserButtons)
                text.Append($"\n\nПоказаны первые {MaxUserButtons}. Уточните запрос, чтобы сузить список.");
        }

        var current = TelegramCommandDialogCatalog.Get(draft.Values, field.Key);
        if (current is not null)
        {
            var currentLabel = draft.ValueLabels.TryGetValue(field.Key, out var label) ? label : current;
            text.Append("\n\nТекущий выбор: ").Append(currentLabel);
        }

        if (!string.IsNullOrWhiteSpace(draft.Hint))
            text.Append("\n\n⚠️ ").Append(draft.Hint);

        var rows = new List<InlineKeyboardButton[]>();
        for (var i = 0; i < draft.UserOptions.Count; i++)
        {
            var option = draft.UserOptions[i];
            var selected = string.Equals(current, option.Reference, StringComparison.OrdinalIgnoreCase);
            rows.Add(new[]
            {
                InlineKeyboardButton.WithCallbackData(
                    Truncate(selected ? $"✅ {option.Label}" : option.Label, ButtonTextLimit),
                    $"{CallbackPrefix}k:{i}")
            });
        }

        if (!field.Required)
        {
            rows.Add(new[]
            {
                InlineKeyboardButton.WithCallbackData("✖️ Очистить выбор", $"{CallbackPrefix}z")
            });
        }

        rows.Add(new[]
        {
            InlineKeyboardButton.WithCallbackData("« Назад", $"{CallbackPrefix}b"),
            InlineKeyboardButton.WithCallbackData("❌ Отмена", $"{CallbackPrefix}x")
        });

        await EditAsync(
            draft.ChatId,
            draft.MenuMessageId,
            text.ToString(),
            new InlineKeyboardMarkup(rows),
            cancellationToken);
        draft.Hint = null;
    }

    private static (string Text, InlineKeyboardMarkup Keyboard) BuildMenu(
        CommandDialogDraft draft,
        CommandDialogDefinition definition)
    {
        var text = new StringBuilder();
        text.Append(definition.Title).Append("\n\n").Append(definition.Description);
        text.Append("\n\nПараметры:");
        foreach (var field in definition.Fields)
        {
            text.Append("\n• ")
                .Append(field.Label)
                .Append(": ")
                .Append(DescribeValue(draft, field));
        }

        var missing = definition.Fields
            .Where(field => field.Required && TelegramCommandDialogCatalog.Get(draft.Values, field.Key) is null)
            .Select(field => field.Label)
            .ToList();
        if (missing.Count > 0)
            text.Append("\n\nЗаполните обязательные параметры: ").Append(string.Join(", ", missing)).Append('.');
        else
            text.Append("\n\nВсё готово — нажмите «Выполнить».");

        if (!string.IsNullOrWhiteSpace(draft.Hint))
            text.Append("\n\n⚠️ ").Append(draft.Hint);

        var rows = new List<InlineKeyboardButton[]>();
        foreach (var field in definition.Fields)
        {
            var prefix = field.Kind switch
            {
                CommandFieldKind.Toggle => TelegramCommandDialogCatalog.Bool(draft.Values, field.Key) ? "☑️" : "⬜",
                CommandFieldKind.Choice => "📋",
                CommandFieldKind.User => "👤",
                CommandFieldKind.Int => "🔢",
                _ => "✏️"
            };
            var buttonText = Truncate($"{prefix} {field.Label}: {DescribeValue(draft, field)}", ButtonTextLimit);
            rows.Add(new[]
            {
                InlineKeyboardButton.WithCallbackData(buttonText, $"{CallbackPrefix}f:{field.Key}")
            });
        }

        rows.Add(new[]
        {
            InlineKeyboardButton.WithCallbackData("▶️ Выполнить", $"{CallbackPrefix}s"),
            InlineKeyboardButton.WithCallbackData("❌ Отмена", $"{CallbackPrefix}x")
        });

        return (text.ToString(), new InlineKeyboardMarkup(rows));
    }

    private static string DescribeValue(CommandDialogDraft draft, CommandFieldDefinition field)
    {
        var value = TelegramCommandDialogCatalog.Get(draft.Values, field.Key);
        if (field.Kind == CommandFieldKind.Toggle)
            return TelegramCommandDialogCatalog.Bool(draft.Values, field.Key) ? "да" : "нет";
        if (string.IsNullOrWhiteSpace(value))
            return field.Kind == CommandFieldKind.Choice ? "не выбран" : "не задано";
        if (field.Kind == CommandFieldKind.Choice)
        {
            var option = field.Options?.FirstOrDefault(x =>
                string.Equals(x.Value, value, StringComparison.OrdinalIgnoreCase));
            return option?.Label ?? value;
        }

        if (draft.ValueLabels.TryGetValue(field.Key, out var label))
            return Shorten(label, 60);
        return Shorten(value, 60);
    }

    private async Task ExecuteAsync(
        CommandDialogDraft draft,
        CommandDialogDefinition definition,
        CallbackQuery callbackQuery,
        CancellationToken cancellationToken)
    {
        var missing = definition.Fields
            .Where(field => field.Required && TelegramCommandDialogCatalog.Get(draft.Values, field.Key) is null)
            .Select(field => field.Label)
            .ToList();
        if (missing.Count > 0)
        {
            draft.Hint = "Сначала заполните: " + string.Join(", ", missing) + ".";
            await RenderMenuAsync(draft, definition, cancellationToken);
            await AnswerAsync(callbackQuery.Id, draft.Hint, cancellationToken);
            return;
        }

        if (definition.Command == "/voice_train" &&
            TelegramCommandDialogCatalog.Get(draft.Values, "epochs") is not null &&
            TelegramCommandDialogCatalog.Get(draft.Values, "voice_name") is null)
        {
            draft.Hint = "Укажите имя голоса, чтобы задать количество эпох.";
            await RenderMenuAsync(draft, definition, cancellationToken);
            await AnswerAsync(callbackQuery.Id, draft.Hint, cancellationToken);
            return;
        }

        if (definition.Command == "/linkuser")
        {
            var source = TelegramCommandDialogCatalog.Get(draft.Values, "source");
            var target = TelegramCommandDialogCatalog.Get(draft.Values, "target");
            var sourcePlatform = source is null ? null : AccountQuery.DetectExplicitPlatform(source);
            var targetPlatform = target is null ? null : AccountQuery.DetectExplicitPlatform(target);
            if (sourcePlatform is not null && sourcePlatform == targetPlatform)
            {
                draft.Hint = "Выберите аккаунты разных платформ (например, Telegram и Discord).";
                await RenderMenuAsync(draft, definition, cancellationToken);
                await AnswerAsync(callbackQuery.Id, draft.Hint, cancellationToken);
                return;
            }
        }

        var args = definition.BuildArguments(draft.Values);
        var commandLine = string.IsNullOrWhiteSpace(args)
            ? draft.Command
            : $"{draft.Command} {args}";
        var commandMessage = draft.CommandMessage;
        dialogs.Remove(draft.ChatId, draft.UserId);
        await EditAsync(draft.ChatId, draft.MenuMessageId, "Выполняем команду…", null, cancellationToken);
        await AnswerAsync(callbackQuery.Id, "Отправляем…", cancellationToken);

        logger.LogInformation(
            "[TELEGRAM/CMD] Выполнение из мастера: чат {ChatId}, пользователь {UserId}, команда {Command}",
            draft.ChatId,
            draft.UserId,
            definition.Command);
        await commands.HandleAsync(commandMessage, commandLine, cancellationToken);
    }

    private static bool TryValidateInput(
        CommandDialogDefinition definition,
        CommandFieldDefinition field,
        string value,
        out string normalized,
        out string? error)
    {
        normalized = value.Trim();
        error = null;
        if (normalized.Length == 0)
        {
            if (field.Required)
                error = "Значение не может быть пустым.";
            return error is null;
        }

        if (normalized.Length > 200)
        {
            error = "Слишком длинное значение (максимум 200 символов).";
            return false;
        }

        if (field.Kind == CommandFieldKind.Int)
        {
            if (!int.TryParse(normalized, out var number) || number <= 0)
            {
                error = "Нужно положительное целое число.";
                return false;
            }

            normalized = number.ToString();
            return true;
        }

        if (field.Key == "link" && normalized.Any(char.IsWhiteSpace))
        {
            error = "Ссылка не должна содержать пробелы.";
            return false;
        }

        if (definition.Command == "/voice_train" &&
            field.Key == "voice_name" &&
            !VoiceNamePattern.IsMatch(normalized))
        {
            error = "Имя голоса: латинские буквы, цифры, «_» и «-», от 2 до 32 символов, начинается с буквы или цифры.";
            return false;
        }

        if (definition.Command == "/voice_train_cancel" &&
            field.Key == "job" &&
            normalized.Any(char.IsWhiteSpace))
        {
            error = "Укажите идентификатор задания или имя голоса без пробелов.";
            return false;
        }

        return true;
    }

    private static void ClearActiveField(CommandDialogDraft draft, CommandDialogDefinition definition)
    {
        if (draft.ActiveFieldKey is not { } key)
            return;

        var field = FindField(definition, key);
        if (field is { Kind: CommandFieldKind.Toggle })
            draft.Values[key] = "false";
        else
            draft.Values[key] = null;
        draft.ValueLabels.Remove(key);
    }

    /// <summary>
    ///     Определяет предпочтительную и обязательную платформы аккаунта для поля
    ///     выбора пользователя: музыка и запись/обучение голоса работают в Discord,
    ///     а связка Telegram требует аккаунт другого сервиса.
    /// </summary>
    /// <param name="definition">Описание команды.</param>
    /// <param name="draft">Текущий черновик с уже выбранными полями.</param>
    /// <param name="field">Поле выбора пользователя.</param>
    /// <returns>Предпочтительная и обязательная платформы либо <see langword="null"/>.</returns>
    private static (string? Preferred, string? Required) GetPlatformPreferences(
        CommandDialogDefinition definition,
        CommandDialogDraft draft,
        CommandFieldDefinition field)
    {
        switch (definition.Command)
        {
            case "/play_this" when field.Key == "main_user":
                return (Platforms.Discord, null);
            case "/voice_record" when field.Key == "record_user":
                return (Platforms.Discord, Platforms.Discord);
            case "/voice_train" when field.Key == "user":
                return (Platforms.Discord, Platforms.Discord);
            case "/linkme" when field.Key == "target":
                return (Platforms.Discord, Platforms.Discord);
            case "/linkuser" when field.Key == "source":
                return (Platforms.Telegram, null);
            case "/linkuser" when field.Key == "target":
            {
                var sourceReference = TelegramCommandDialogCatalog.Get(draft.Values, "source");
                var sourcePlatform = sourceReference is null
                    ? null
                    : AccountQuery.DetectExplicitPlatform(sourceReference);
                if (sourcePlatform is not null)
                {
                    var other = Platforms.Other(sourcePlatform);
                    return (other, other);
                }

                return (Platforms.Discord, null);
            }
            default:
                return (Platforms.Telegram, null);
        }
    }

    private static IReadOnlyList<IReadOnlyList<AccountDto>> FilterPeople(
        IReadOnlyList<IReadOnlyList<AccountDto>> people,
        string? requiredPlatform)
    {
        if (requiredPlatform is null)
            return people;

        return people
            .Where(person => person.Any(account => string.Equals(
                Platforms.Normalize(account.Platform),
                requiredPlatform,
                StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    private static void FillUserOptions(
        CommandDialogDraft draft,
        IReadOnlyList<AccountDto> accounts,
        string? preferredPlatform,
        string? requiredPlatform)
    {
        draft.UserOptions.Clear();
        var people = FilterPeople(AccountPeople.Group(accounts), requiredPlatform);
        foreach (var person in people.Take(MaxUserButtons))
        {
            var pool = requiredPlatform is null
                ? person
                : person.Where(account => string.Equals(
                    Platforms.Normalize(account.Platform),
                    requiredPlatform,
                    StringComparison.OrdinalIgnoreCase)).ToArray();
            if (pool.Count == 0)
                continue;

            var representative = AccountPeople.Representative(pool, preferredPlatform);
            draft.UserOptions.Add(new CommandDialogUserOption(
                AccountQuery.ToReference(representative),
                AccountPeople.Describe(person, preferredPlatform)));
        }
    }

    private static CommandFieldDefinition? FindField(CommandDialogDefinition definition, string key)
        => definition.Fields.FirstOrDefault(field =>
            string.Equals(field.Key, key, StringComparison.OrdinalIgnoreCase));

    private static bool IsClearingValue(string value)
        => value is "-" or "очистить" or "сбросить" or "clear" or "self";

    private static string Shorten(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "…";

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";

    private async Task EditAsync(
        long chatId,
        int messageId,
        string text,
        InlineKeyboardMarkup? keyboard,
        CancellationToken cancellationToken)
    {
        try
        {
            await bot.EditMessageText(
                chatId,
                messageId,
                text,
                replyMarkup: keyboard,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Не удалось обновить сообщение мастера команды {MessageId} в чате {ChatId}",
                messageId,
                chatId);
        }
    }

    private async Task AnswerAsync(
        string callbackQueryId,
        string? text,
        CancellationToken cancellationToken)
    {
        try
        {
            await bot.AnswerCallbackQuery(
                callbackQueryId,
                text,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Не удалось ответить на callback мастера команды {CallbackId}", callbackQueryId);
        }
    }
}
