namespace CurlyBot.TelegramBot.Services;

/// <summary>Тип поля в мастере параметров команды Telegram-бота.</summary>
public enum CommandFieldKind
{
    /// <summary>Обычный текст.</summary>
    Text,

    /// <summary>Положительное целое число.</summary>
    Int,

    /// <summary>Выбор одного значения из списка.</summary>
    Choice,

    /// <summary>Переключатель «да/нет».</summary>
    Toggle,

    /// <summary>Пользователь из базы (ввод ссылки или выбор кнопкой).</summary>
    User
}

/// <summary>Вариант выбора для поля типа <see cref="CommandFieldKind.Choice"/>.</summary>
/// <param name="Value">Значение, передаваемое в команду.</param>
/// <param name="Label">Подпись кнопки.</param>
public sealed record CommandFieldOption(string Value, string Label);

/// <summary>Описание одного параметра команды в мастере параметров.</summary>
/// <param name="Key">Ключ параметра.</param>
/// <param name="Label">Подпись параметра для пользователя.</param>
/// <param name="Kind">Тип поля.</param>
/// <param name="Required">Обязательно ли заполнить параметр.</param>
/// <param name="DefaultValue">Значение по умолчанию.</param>
/// <param name="Options">Варианты для поля-выбора.</param>
public sealed record CommandFieldDefinition(
    string Key,
    string Label,
    CommandFieldKind Kind,
    bool Required = false,
    string? DefaultValue = null,
    IReadOnlyList<CommandFieldOption>? Options = null);

/// <summary>Описание команды с параметрами для мастера параметров.</summary>
/// <param name="Command">Каноническое имя команды со слешем.</param>
/// <param name="Title">Заголовок меню.</param>
/// <param name="Description">Пояснение к команде.</param>
/// <param name="Fields">Поля параметров.</param>
/// <param name="BuildArguments">Функция сборки строки аргументов команды.</param>
public sealed record CommandDialogDefinition(
    string Command,
    string Title,
    string Description,
    IReadOnlyList<CommandFieldDefinition> Fields,
    Func<IReadOnlyDictionary<string, string?>, string> BuildArguments);

/// <summary>
///     Каталог команд Telegram-бота с параметрами, которые можно заполнить
///     через пошаговое меню с inline-кнопками (по аналогии с <c>/talk</c>).
/// </summary>
public static class TelegramCommandDialogCatalog
{
    private static readonly IReadOnlyList<CommandDialogDefinition> Definitions = new[]
    {
        new CommandDialogDefinition(
            "/play_this",
            "▶️ Воспроизвести ссылку",
            "Ссылка YouTube или Яндекс.Музыки; треки запланируются в Discord.",
            new[]
            {
                new CommandFieldDefinition("link", "Ссылка", CommandFieldKind.Text, Required: true),
                new CommandFieldDefinition("random_play", "Перемешивать плейлист", CommandFieldKind.Toggle, DefaultValue: "true"),
                new CommandFieldDefinition("play_now", "Играть сейчас", CommandFieldKind.Toggle, DefaultValue: "false"),
                new CommandFieldDefinition("play_next", "Поставить следующими", CommandFieldKind.Toggle, DefaultValue: "false"),
                new CommandFieldDefinition("main_user", "В чьём голосовом канале", CommandFieldKind.User)
            },
            values =>
            {
                var parts = new List<string> { Get(values, "link")! };
                parts.Add($"random_play={(Bool(values, "random_play") ? "true" : "false")}");
                parts.Add($"play_now={(Bool(values, "play_now") ? "true" : "false")}");
                parts.Add($"play_next={(Bool(values, "play_next") ? "true" : "false")}");
                if (Get(values, "main_user") is { } mainUser)
                    parts.Add($"main_user={mainUser}");
                return string.Join(' ', parts);
            }),
        new CommandDialogDefinition(
            "/play_clean",
            "🧹 Очистить очередь",
            "Удаляет все следующие треки; текущий трек можно оставить или остановить.",
            new[]
            {
                new CommandFieldDefinition("clean_current", "Остановить и текущий трек", CommandFieldKind.Toggle, DefaultValue: "false")
            },
            values => Bool(values, "clean_current") ? "true" : "false"),
        new CommandDialogDefinition(
            "/play_queue_swap",
            "🔀 Поменять треки местами",
            "Позиции треков из списка /play_list (текущий трек — позиция 1).",
            new[]
            {
                new CommandFieldDefinition("index_1", "Позиция 1", CommandFieldKind.Int, Required: true),
                new CommandFieldDefinition("index_2", "Позиция 2", CommandFieldKind.Int, Required: true)
            },
            values => $"{Get(values, "index_1")} {Get(values, "index_2")}"),
        new CommandDialogDefinition(
            "/play_queue_remove",
            "🗑 Удалить трек из очереди",
            "Позиция трека из списка /play_list (текущий трек — позиция 1).",
            new[]
            {
                new CommandFieldDefinition("index", "Позиция трека", CommandFieldKind.Int, Required: true)
            },
            values => Get(values, "index")!),
        new CommandDialogDefinition(
            "/give_me_this",
            "📥 Скачать материал из ссылки",
            "Скачает трек, альбом, плейлист или видео и пришлёт файлы в чат.",
            new[]
            {
                new CommandFieldDefinition("link", "Ссылка", CommandFieldKind.Text, Required: true),
                new CommandFieldDefinition(
                    "format",
                    "Формат",
                    CommandFieldKind.Choice,
                    Options: new[]
                    {
                        new CommandFieldOption("mp3", "MP3 (аудио)"),
                        new CommandFieldOption("m4a", "M4A (аудио)"),
                        new CommandFieldOption("ogg", "OGG (аудио)"),
                        new CommandFieldOption("mp4", "MP4 (видео)")
                    }),
                new CommandFieldDefinition("items", "Номера файлов", CommandFieldKind.Text),
                new CommandFieldDefinition("merge", "Склеить в один файл", CommandFieldKind.Toggle, DefaultValue: "false"),
                new CommandFieldDefinition("archive", "Упаковать в архив", CommandFieldKind.Toggle, DefaultValue: "false"),
                new CommandFieldDefinition(
                    "archive_format",
                    "Формат архива",
                    CommandFieldKind.Choice,
                    Options: new[]
                    {
                        new CommandFieldOption("zip", "ZIP"),
                        new CommandFieldOption("tar_gz", "TAR.GZ")
                    })
            },
            values =>
            {
                var parts = new List<string> { Get(values, "link")! };
                if (Get(values, "format") is { } format)
                    parts.Add($"format={format}");
                if (Get(values, "items") is { } items)
                    parts.Add($"items={items.Replace(" ", string.Empty)}");
                if (Bool(values, "merge"))
                    parts.Add("merge=true");
                if (Bool(values, "archive"))
                    parts.Add("archive=true");
                if (Get(values, "archive_format") is { } archiveFormat)
                    parts.Add($"archive_format={archiveFormat}");
                return string.Join(' ', parts);
            }),
        new CommandDialogDefinition(
            "/voice_record",
            "🎙 Запись голоса",
            "Запуск или остановка записи голосовых образцов в Discord.",
            new[]
            {
                new CommandFieldDefinition(
                    "action",
                    "Действие",
                    CommandFieldKind.Choice,
                    DefaultValue: "start",
                    Options: new[]
                    {
                        new CommandFieldOption("start", "Запустить запись"),
                        new CommandFieldOption("stop", "Остановить запись")
                    }),
                new CommandFieldDefinition("record_user", "Кого записывать", CommandFieldKind.User),
                new CommandFieldDefinition("duration_seconds", "Длительность, секунд", CommandFieldKind.Int)
            },
            values =>
            {
                if (Get(values, "action") == "stop")
                    return "stop";

                var recordUser = Get(values, "record_user");
                var duration = Get(values, "duration_seconds");
                var parts = new List<string> { "start" };
                if (recordUser is not null)
                {
                    parts.Add(recordUser);
                    if (duration is not null)
                        parts.Add(duration);
                }
                else if (duration is not null)
                {
                    parts.Add("-");
                    parts.Add(duration);
                }

                return string.Join(' ', parts);
            }),
        new CommandDialogDefinition(
            "/voice_train",
            "🧠 Обучить голос",
            "Запускает обучение голоса по записанным образцам (администратор).",
            new[]
            {
                new CommandFieldDefinition("user", "Пользователь", CommandFieldKind.User, Required: true),
                new CommandFieldDefinition("voice_name", "Имя голоса", CommandFieldKind.Text),
                new CommandFieldDefinition("epochs", "Количество эпох", CommandFieldKind.Int)
            },
            values =>
            {
                var parts = new List<string> { Get(values, "user")! };
                if (Get(values, "voice_name") is { } voiceName)
                    parts.Add(voiceName);
                if (Get(values, "epochs") is { } epochs)
                    parts.Add(epochs);
                return string.Join(' ', parts);
            }),
        new CommandDialogDefinition(
            "/voice_train_cancel",
            "❌ Отменить обучение",
            "Без указания задания отменяет текущее обучение.",
            new[]
            {
                new CommandFieldDefinition("job", "Задание или голос", CommandFieldKind.Text)
            },
            values => Get(values, "job") ?? string.Empty),
        new CommandDialogDefinition(
            "/voice_train_status",
            "📊 Статус обучения",
            "Показывает статус задания или голоса.",
            new[]
            {
                new CommandFieldDefinition("job", "Задание или голос", CommandFieldKind.Text, Required: true)
            },
            values => Get(values, "job")!),
        new CommandDialogDefinition(
            "/voice_train_clear",
            "🧹 Очистить обучения",
            "Очищает завершённые задания; можно указать голос.",
            new[]
            {
                new CommandFieldDefinition("voice", "Голос", CommandFieldKind.Text)
            },
            values => Get(values, "voice") ?? string.Empty),
        new CommandDialogDefinition(
            "/linkme",
            "🔗 Связать аккаунт",
            "Выберите аккаунт в другом сервисе, чтобы связать его с вашим Telegram.",
            new[]
            {
                new CommandFieldDefinition("target", "Аккаунт другого сервиса", CommandFieldKind.User, Required: true)
            },
            values => Get(values, "target")!),
        new CommandDialogDefinition(
            "/linkuser",
            "🔗 Связать пользователей (админ)",
            "Связывает аккаунт пользователя с аккаунтом в другом сервисе.",
            new[]
            {
                new CommandFieldDefinition("source", "Пользователь", CommandFieldKind.User, Required: true),
                new CommandFieldDefinition("target", "Аккаунт другого сервиса", CommandFieldKind.User, Required: true)
            },
            values => $"{Get(values, "source")} {Get(values, "target")}"),
        new CommandDialogDefinition(
            "/unlinkuser",
            "✂️ Разорвать связку пользователя",
            "Разрывает связку указанного пользователя (администратор).",
            new[]
            {
                new CommandFieldDefinition("user", "Пользователь", CommandFieldKind.User, Required: true)
            },
            values => Get(values, "user")!),
        new CommandDialogDefinition(
            "/linkstatus",
            "📋 Связки пользователя",
            "Показывает связки; можно выбрать другого пользователя (администратор).",
            new[]
            {
                new CommandFieldDefinition("user", "Пользователь", CommandFieldKind.User)
            },
            values => Get(values, "user") ?? string.Empty)
    };

    private static readonly Dictionary<string, CommandDialogDefinition> ByCommand =
        Definitions.ToDictionary(x => NormalizeCommand(x.Command), StringComparer.OrdinalIgnoreCase);

    /// <summary>Нормализует команду: нижний регистр и дефисы заменяются на подчёркивания.</summary>
    /// <param name="command">Имя команды со слешем.</param>
    /// <returns>Каноническое имя команды.</returns>
    public static string NormalizeCommand(string command)
        => command.Trim().ToLowerInvariant().Replace('-', '_');

    /// <summary>Ищет описание команды для мастера параметров.</summary>
    /// <param name="command">Имя команды со слешем.</param>
    /// <param name="definition">Найденное описание.</param>
    /// <returns><see langword="true"/>, если у команды есть мастер параметров.</returns>
    public static bool TryGet(string command, out CommandDialogDefinition definition)
        => ByCommand.TryGetValue(NormalizeCommand(command), out definition!);

    /// <summary>Получает непустое значение поля.</summary>
    /// <param name="values">Значения полей.</param>
    /// <param name="key">Ключ поля.</param>
    /// <returns>Обрезанное значение или <see langword="null"/>.</returns>
    public static string? Get(IReadOnlyDictionary<string, string?> values, string key)
        => values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    /// <summary>Получает булево значение поля.</summary>
    /// <param name="values">Значения полей.</param>
    /// <param name="key">Ключ поля.</param>
    /// <returns><see langword="true"/>, если поле равно <c>true</c>.</returns>
    public static bool Bool(IReadOnlyDictionary<string, string?> values, string key)
        => bool.TryParse(Get(values, key), out var parsed) && parsed;
}
