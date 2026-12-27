using System.Text.RegularExpressions;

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
        new("natasha", "Наташа", "ru_RU-natasha-medium.onnx", "ясный женский"),
        new("ruslan", "Руслан", "ru_RU-ruslan-medium.onnx", "выразительный мужской")
    ];

    private static readonly Regex ModelFilePattern = new(
        @"^[A-Za-z]{2}_[A-Za-z]{2}-(?<id>[a-z0-9][a-z0-9_-]*)-(?<quality>x_low|low|medium|high)\.onnx$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly IReadOnlyDictionary<string, int> QualityRank =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["x_low"] = 0,
            ["low"] = 1,
            ["medium"] = 2,
            ["high"] = 3
        };

    /// <summary>
    ///     Формирует список голосов по реально установленным моделям Piper.
    ///     В список попадают только пары <c>*.onnx</c> и <c>*.onnx.json</c> с именем
    ///     вида <c>ru_RU-имя-quality.onnx</c>; дубликаты по идентификатору голоса
    ///     схлопываются (остаётся модель лучшего качества). Если каталог не задан
    ///     или отсутствует, возвращается встроенный справочник.
    /// </summary>
    /// <param name="modelsDirectory">Каталог с ONNX-моделями и их JSON-конфигами.</param>
    /// <returns>Упорядоченный список доступных голосов.</returns>
    public static IReadOnlyList<TtsVoice> Discover(string? modelsDirectory)
    {
        if (string.IsNullOrWhiteSpace(modelsDirectory) || !Directory.Exists(modelsDirectory))
            return All;

        var found = new Dictionary<string, (int Rank, string FileName)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in Directory.EnumerateFiles(modelsDirectory, "*.onnx", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(path);
                var match = ModelFilePattern.Match(fileName);
                if (!match.Success)
                    continue;
                if (!File.Exists(path + ".json"))
                    continue;

                var id = match.Groups["id"].Value.ToLowerInvariant();
                var quality = match.Groups["quality"].Value.ToLowerInvariant();
                var rank = QualityRank.TryGetValue(quality, out var value) ? value : -1;
                if (!found.TryGetValue(id, out var current) || rank > current.Rank)
                    found[id] = (rank, fileName);
            }
        }
        catch (IOException)
        {
            return All;
        }
        catch (UnauthorizedAccessException)
        {
            return All;
        }

        if (found.Count == 0)
            return [];

        var knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<TtsVoice>();
        foreach (var known in All)
        {
            if (found.TryGetValue(known.Id, out var actual))
            {
                knownIds.Add(known.Id);
                result.Add(known with { ModelFile = actual.FileName });
            }
        }

        foreach (var pair in found
                     .Where(pair => !knownIds.Contains(pair.Key))
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            result.Add(new TtsVoice(pair.Key, pair.Key, pair.Value.FileName, "обученный голос"));
        }

        return result;
    }

    /// <summary>Находит голос по идентификатору, имени файла или названию.</summary>
    /// <param name="value">Идентификатор, имя модели или отображаемое имя.</param>
    /// <param name="catalog">Список голосов; без него используется встроенный справочник.</param>
    /// <returns>Описание голоса или <see langword="null"/>, если совпадений нет.</returns>
    public static TtsVoice? Find(string? value, IReadOnlyList<TtsVoice>? catalog = null)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var normalized = value.Trim();
        return (catalog ?? All).FirstOrDefault(voice =>
            string.Equals(voice.Id, normalized, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(voice.ModelFile, normalized, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileNameWithoutExtension(voice.ModelFile), normalized, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(voice.DisplayName, normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Проверяет, что значение является именем ONNX-файла модели без пути.</summary>
    /// <param name="value">Проверяемое значение.</param>
    /// <returns><see langword="true"/>, если это имя файла <c>*.onnx</c>.</returns>
    public static bool IsModelFile(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        return trimmed.Length > ".onnx".Length &&
               trimmed.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Нормализует выбор голоса из команды: известный голос превращается в его
    ///     идентификатор, а имя файла обученной модели остаётся именем файла.
    /// </summary>
    /// <param name="value">Идентификатор, имя модели, отображаемое имя или файл <c>*.onnx</c>.</param>
    /// <param name="catalog">Список голосов; без него используется встроенный справочник.</param>
    /// <returns>Идентификатор голоса, имя ONNX-файла или <see langword="null"/> для неизвестного значения.</returns>
    public static string? NormalizeSelection(string? value, IReadOnlyList<TtsVoice>? catalog = null)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        var known = Find(trimmed, catalog);
        if (known is not null)
            return known.Id;

        return IsModelFile(trimmed) ? Path.GetFileName(trimmed) : null;
    }

    /// <summary>Возвращает файл модели для указанного голоса или модель по умолчанию.</summary>
    /// <param name="value">Идентификатор, имя модели, отображаемое имя или файл <c>*.onnx</c>.</param>
    /// <param name="catalog">Список голосов; без него используется встроенный справочник.</param>
    /// <returns>Имя файла модели Piper.</returns>
    public static string ResolveModelFile(string? value, IReadOnlyList<TtsVoice>? catalog = null) =>
        Find(value, catalog)?.ModelFile
        ?? (IsModelFile(value) ? Path.GetFileName(value!.Trim()) : DefaultModelFile);

    /// <summary>Возвращает короткое enum-имя голоса для файла модели.</summary>
    /// <param name="modelFile">Имя файла модели Piper.</param>
    /// <param name="catalog">Список голосов; без него используется встроенный справочник.</param>
    /// <returns>Короткий идентификатор голоса, пригодный для имени файла кэша.</returns>
    public static string VoiceIdFromModelFile(string modelFile, IReadOnlyList<TtsVoice>? catalog = null)
    {
        var fileName = Path.GetFileName((modelFile ?? string.Empty).Trim());
        var known = Find(fileName, catalog);
        if (known is not null)
            return known.Id;

        var match = ModelFilePattern.Match(fileName);
        if (match.Success)
            return match.Groups["id"].Value.ToLowerInvariant();

        var stem = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        var cleaned = new string(stem
            .Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_')
            .ToArray())
            .Trim('_');
        return cleaned.Length > 0 ? cleaned : DefaultId;
    }

    /// <summary>Строка для списка голосов в подсказке пользователю.</summary>
    /// <param name="catalog">Список голосов; без него используется встроенный справочник.</param>
    /// <returns>Перечисление коротких имён голосов.</returns>
    public static string DescribeAll(IReadOnlyList<TtsVoice>? catalog = null)
    {
        var voices = catalog ?? All;
        if (voices.Count == 0)
            return "нет установленных моделей";

        return string.Join(", ", voices.Select(voice =>
                   string.Equals(voice.Id, voice.DisplayName, StringComparison.OrdinalIgnoreCase)
                       ? voice.Id
                       : $"{voice.Id} ({voice.DisplayName})")) +
               " или файл обученной модели ru_RU-имя-medium.onnx";
    }
}
