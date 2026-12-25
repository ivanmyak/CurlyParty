namespace CurlyBot.Contracts.Tts;

/// <summary>Описание доступного голоса синтеза речи.</summary>
/// <param name="Id">Короткий идентификатор голоса для команд и конфигурации.</param>
/// <param name="DisplayName">Отображаемое имя голоса.</param>
/// <param name="ModelFile">Имя файла модели Piper в каталоге голосов.</param>
/// <param name="Description">Краткое описание тембра или назначения.</param>
public sealed record TtsVoice(string Id, string DisplayName, string ModelFile, string Description);

/// <summary>Справочник голосов, доступных в контейнере TTS.</summary>
public static class TtsVoices
{
    /// <summary>Идентификатор голоса по умолчанию.</summary>
    public const string DefaultId = "denis";

    /// <summary>Файл модели голоса по умолчанию.</summary>
    public const string DefaultModelFile = "ru_RU-denis-medium.onnx";

    /// <summary>Все поддерживаемые голоса.</summary>
    public static readonly IReadOnlyList<TtsVoice> All =
    [
        new("denis", "Денис", "ru_RU-denis-medium.onnx", "спокойный мужской"),
        new("dmitri", "Дмитрий", "ru_RU-dmitri-medium.onnx", "низкий мужской"),
        new("irina", "Ирина", "ru_RU-irina-medium.onnx", "мягкий женский"),
        new("ruslan", "Руслан", "ru_RU-ruslan-medium.onnx", "выразительный мужской")
    ];

    /// <summary>Находит голос по идентификатору, имени файла или названию.</summary>
    /// <param name="value">Идентификатор, имя модели или отображаемое имя.</param>
    /// <returns>Описание голоса или <see langword="null"/>, если совпадений нет.</returns>
    public static TtsVoice? Find(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var normalized = value.Trim();
        return All.FirstOrDefault(voice =>
            string.Equals(voice.Id, normalized, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(voice.ModelFile, normalized, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileNameWithoutExtension(voice.ModelFile), normalized, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(voice.DisplayName, normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Возвращает файл модели для указанного голоса или модель по умолчанию.</summary>
    /// <param name="value">Идентификатор, имя модели или отображаемое имя.</param>
    /// <returns>Имя файла модели Piper.</returns>
    public static string ResolveModelFile(string? value) =>
        Find(value)?.ModelFile ?? DefaultModelFile;

    /// <summary>Строка для списка голосов в подсказке пользователю.</summary>
    public static string DescribeAll() =>
        string.Join(", ", All.Select(voice => $"{voice.Id} ({voice.DisplayName})"));
}
