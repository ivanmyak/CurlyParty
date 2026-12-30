namespace CurlyBot.Contracts.Music;

/// <summary>
///     Один трек, полученный из ссылки YouTube или Яндекс.Музыки и готовый к воспроизведению.
/// </summary>
/// <param name="Title">Название трека для отображения пользователю.</param>
/// <param name="Url">Ссылка на страницу трека поддерживаемого сервиса.</param>
/// <param name="Duration">Длительность трека, если она известна.</param>
/// <param name="Author">Автор или название канала, если они известны.</param>
public sealed record MusicTrack(string Title, string Url, TimeSpan? Duration = null, string? Author = null);

/// <summary>
///     Результат разбора ссылки музыкального сервиса: одиночный трек или плейлист.
/// </summary>
/// <param name="Title">Название ролика или плейлиста.</param>
/// <param name="Tracks">Упорядоченный список треков (до применения перемешивания).</param>
/// <param name="IsPlaylist">Признак того, что ссылка ведёт на плейлист.</param>
/// <param name="TotalCount">Общее количество треков в источнике до ограничения выборки.</param>
public sealed record MusicPlaylist(
    string Title,
    IReadOnlyList<MusicTrack> Tracks,
    bool IsPlaylist,
    int TotalCount);
