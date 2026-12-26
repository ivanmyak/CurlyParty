namespace CurlyBot.Contracts.Tts;

/// <summary>
///     Каталог доступных голосов, который строится по реально установленным
///     моделям Piper в каталоге моделей. Если каталог не задан или отсутствует,
///     используется встроенный справочник <see cref="TtsVoices.All"/>.
/// </summary>
public sealed class TtsVoiceCatalog
{
    private readonly string? _modelsDirectory;

    /// <summary>Создаёт каталог голосов.</summary>
    /// <param name="modelsDirectory">Каталог ONNX-моделей Piper; пустой — встроенный справочник.</param>
    public TtsVoiceCatalog(string? modelsDirectory = null)
    {
        _modelsDirectory = string.IsNullOrWhiteSpace(modelsDirectory)
            ? null
            : modelsDirectory.Trim();
    }

    /// <summary>Каталог моделей, по которому строится список голосов.</summary>
    public string? ModelsDirectory => _modelsDirectory;

    /// <summary>Возвращает актуальный список установленных голосов.</summary>
    /// <returns>Голоса в порядке встроенного справочника, затем обученные по алфавиту.</returns>
    public IReadOnlyList<TtsVoice> GetVoices() => TtsVoices.Discover(_modelsDirectory);

    /// <summary>Находит голос среди установленных моделей.</summary>
    /// <param name="value">Идентификатор, имя файла модели или отображаемое имя.</param>
    /// <returns>Описание голоса или <see langword="null"/>.</returns>
    public TtsVoice? Find(string? value) => TtsVoices.Find(value, GetVoices());

    /// <summary>Нормализует выбор голоса, используя установленные модели.</summary>
    /// <param name="value">Идентификатор, имя модели или файл <c>*.onnx</c>.</param>
    /// <returns>Короткий идентификатор, имя файла модели или <see langword="null"/>.</returns>
    public string? NormalizeSelection(string? value) => TtsVoices.NormalizeSelection(value, GetVoices());

    /// <summary>Возвращает файл модели для выбранного голоса.</summary>
    /// <param name="value">Идентификатор, имя модели или файл <c>*.onnx</c>.</param>
    /// <returns>Имя файла модели Piper.</returns>
    public string ResolveModelFile(string? value) => TtsVoices.ResolveModelFile(value, GetVoices());

    /// <summary>Возвращает короткое enum-имя голоса для файла модели.</summary>
    /// <param name="modelFile">Имя файла модели Piper.</param>
    /// <returns>Короткий идентификатор голоса.</returns>
    public string VoiceIdFromModel(string modelFile) => TtsVoices.VoiceIdFromModelFile(modelFile, GetVoices());

    /// <summary>Строка со списком голосов для подсказки пользователю.</summary>
    /// <returns>Короткие имена доступных голосов.</returns>
    public string DescribeAll() => TtsVoices.DescribeAll(GetVoices());
}
