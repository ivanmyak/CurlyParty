using System.Collections.Concurrent;
using Telegram.Bot.Types;

namespace CurlyBot.TelegramBot.Services;

/// <summary>Шаг универсального мастера параметров команды Telegram-бота.</summary>
public enum CommandDialogStep
{
    /// <summary>Просмотр меню параметров.</summary>
    Menu,

    /// <summary>Ввод текстового или числового значения поля.</summary>
    Input,

    /// <summary>Выбор значения поля из списка вариантов.</summary>
    Choices,

    /// <summary>Выбор пользователя из подсказок или вводом ссылки.</summary>
    User
}

/// <summary>Вариант выбора пользователя в мастере параметров.</summary>
/// <param name="Reference">Ссылка на аккаунт вида <c>platform:id</c>.</param>
/// <param name="Label">Отображаемое имя пользователя.</param>
public sealed record CommandDialogUserOption(string Reference, string Label);

/// <summary>Черновик команды, заполняемый пользователем по шагам через кнопки.</summary>
public sealed class CommandDialogDraft
{
    /// <summary>Идентификатор чата, в котором начат сценарий.</summary>
    public long ChatId { get; init; }

    /// <summary>Идентификатор пользователя, начавшего сценарий.</summary>
    public long UserId { get; init; }

    /// <summary>Идентификатор сообщения с меню параметров.</summary>
    public int MenuMessageId { get; set; }

    /// <summary>Исходное сообщение с командой.</summary>
    public Message CommandMessage { get; init; } = null!;

    /// <summary>Каноническое имя команды со слешем (например, <c>/play_this</c>).</summary>
    public string Command { get; init; } = string.Empty;

    /// <summary>Текущий шаг сценария.</summary>
    public CommandDialogStep Step { get; set; } = CommandDialogStep.Menu;

    /// <summary>Ключ поля, для которого сейчас вводится значение.</summary>
    public string? ActiveFieldKey { get; set; }

    /// <summary>Значения полей команды.</summary>
    public Dictionary<string, string?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Отображаемые имена выбранных пользователей по ключу поля.</summary>
    public Dictionary<string, string> ValueLabels { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Варианты пользователей, показанные на шаге выбора.</summary>
    public List<CommandDialogUserOption> UserOptions { get; } = new();

    /// <summary>Подсказка или ошибка, показываемая на текущем шаге.</summary>
    public string? Hint { get; set; }

    /// <summary>Момент, после которого черновик считается просроченным.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>
///     Хранит незавершённые мастера параметров команд в памяти процесса. Ключ включает
///     чат и пользователя, чтобы в группах черновики разных людей не пересекались.
/// </summary>
public sealed class CommandDialogState
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<CommandDialogKey, CommandDialogDraft> _drafts = new();

    /// <summary>Возвращает актуальный черновик пользователя или <see langword="null"/>.</summary>
    /// <param name="chatId">Идентификатор чата.</param>
    /// <param name="userId">Идентификатор пользователя.</param>
    /// <returns>Черновик либо <see langword="null"/>, если сценария нет или он просрочен.</returns>
    public CommandDialogDraft? Get(long chatId, long userId)
    {
        var key = new CommandDialogKey(chatId, userId);
        if (!_drafts.TryGetValue(key, out var draft))
            return null;

        if (draft.ExpiresAt > DateTimeOffset.UtcNow)
            return draft;

        _drafts.TryRemove(key, out _);
        return null;
    }

    /// <summary>Создаёт или заменяет черновик пользователя.</summary>
    /// <param name="chatId">Идентификатор чата.</param>
    /// <param name="userId">Идентификатор пользователя.</param>
    /// <param name="command">Каноническое имя команды со слешем.</param>
    /// <param name="commandMessage">Сообщение с командой.</param>
    /// <returns>Созданный черновик.</returns>
    public CommandDialogDraft Start(long chatId, long userId, string command, Message commandMessage)
    {
        RemoveExpired();

        var draft = new CommandDialogDraft
        {
            ChatId = chatId,
            UserId = userId,
            Command = command,
            CommandMessage = commandMessage,
            ExpiresAt = DateTimeOffset.UtcNow.Add(Lifetime)
        };

        _drafts[new CommandDialogKey(chatId, userId)] = draft;
        return draft;
    }

    /// <summary>Продлевает срок жизни черновика после действия пользователя.</summary>
    /// <param name="draft">Черновик сценария.</param>
    public void Touch(CommandDialogDraft draft)
        => draft.ExpiresAt = DateTimeOffset.UtcNow.Add(Lifetime);

    /// <summary>Удаляет черновик пользователя.</summary>
    /// <param name="chatId">Идентификатор чата.</param>
    /// <param name="userId">Идентификатор пользователя.</param>
    public void Remove(long chatId, long userId)
        => _drafts.TryRemove(new CommandDialogKey(chatId, userId), out _);

    private void RemoveExpired()
    {
        if (_drafts.IsEmpty)
            return;

        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _drafts)
        {
            if (pair.Value.ExpiresAt <= now)
                _drafts.TryRemove(pair.Key, out _);
        }
    }

    private readonly record struct CommandDialogKey(long ChatId, long UserId);
}
