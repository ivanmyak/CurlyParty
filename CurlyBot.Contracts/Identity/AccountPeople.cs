namespace CurlyBot.Contracts.Identity;

/// <summary>
///     Группирует аккаунты по «человеку»: записи с одинаковым
///     <see cref="AccountDto.LinkGroupId"/> считаются одним получателем, даже если
///     они находятся на разных платформах.
/// </summary>
public static class AccountPeople
{
    /// <summary>Разбивает найденные аккаунты на людей с учётом связок.</summary>
    /// <param name="accounts">Аккаунты в порядке выдачи поиска.</param>
    /// <returns>
    ///     Список людей; каждый элемент — один или несколько связанных аккаунтов.
    ///     Несвязанные аккаунты всегда образуют отдельного человека.
    /// </returns>
    public static IReadOnlyList<IReadOnlyList<AccountDto>> Group(IEnumerable<AccountDto> accounts)
    {
        var groups = new List<List<AccountDto>>();
        var indexByLinkGroup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var account in accounts)
        {
            if (string.IsNullOrWhiteSpace(account.LinkGroupId))
            {
                groups.Add(new List<AccountDto> { account });
                continue;
            }

            if (indexByLinkGroup.TryGetValue(account.LinkGroupId, out var index))
            {
                groups[index].Add(account);
                continue;
            }

            indexByLinkGroup[account.LinkGroupId] = groups.Count;
            groups.Add(new List<AccountDto> { account });
        }

        return groups
            .Select(group => (IReadOnlyList<AccountDto>)group)
            .ToArray();
    }

    /// <summary>Выбирает аккаунт, на который нужно доставить сообщение.</summary>
    /// <param name="person">Аккаунты одного человека.</param>
    /// <param name="preferredPlatform">
    ///     Платформа, с которой пришла команда: её аккаунт предпочтителен, чтобы ответ
    ///     ушёл в текущий сервис, а копия на другую платформу управлялась отдельным флагом.
    /// </param>
    /// <returns>Аккаунт текущей платформы, если он есть, иначе первый доступный.</returns>
    public static AccountDto Representative(IReadOnlyList<AccountDto> person, string? preferredPlatform)
    {
        if (!string.IsNullOrWhiteSpace(preferredPlatform))
        {
            var preferred = person.FirstOrDefault(x =>
                string.Equals(x.Platform, Platforms.Normalize(preferredPlatform), StringComparison.OrdinalIgnoreCase));
            if (preferred is not null)
                return preferred;
        }

        return person.FirstOrDefault(x => !x.DmBlocked) ?? person[0];
    }

    /// <summary>Описывает человека для сообщения об ошибке или списка выбора.</summary>
    /// <param name="person">Аккаунты одного человека.</param>
    /// <param name="preferredPlatform">Платформа, чьё имя предпочтительно показать.</param>
    /// <returns>Имя, ник и перечень платформ, например «Иван (@ivan) — Telegram + Discord».</returns>
    public static string Describe(IReadOnlyList<AccountDto> person, string? preferredPlatform = null)
    {
        var representative = Representative(person, preferredPlatform);
        var platforms = string.Join(
            " + ",
            person
                .Select(x => Platforms.DisplayName(x.Platform))
                .Distinct(StringComparer.OrdinalIgnoreCase));

        return $"{representative.DisplayName} (@{representative.Username}) — {platforms}";
    }

    /// <summary>
    ///     Форматирует человека одной строкой для компактного списка выбора:
    ///     основное имя и перечень связанных аккаунтов с платформенными подписями,
    ///     например «Иваний Владимирович (ДС: "Иван"@curly_fox | ТГ: "Иван Мяк"@ivanmyak)».
    /// </summary>
    /// <param name="person">Аккаунты одного человека.</param>
    /// <param name="preferredPlatform">Платформа, чьё имя использовать, если основное имя не задано.</param>
    /// <param name="primaryName">
    ///     Основное имя для начала строки, например ник участника на сервере;
    ///     пустое значение — берётся отображаемое имя представителя.
    /// </param>
    /// <param name="displayNames">
    ///     Необязательные замены отображаемых имён по ключу из <see cref="AccountQuery.ToReference" />,
    ///     например глобальное имя участника Discord вместо серверного ника.
    /// </param>
    /// <returns>Строка выбора с основным именем и всеми связанными аккаунтами.</returns>
    public static string FormatChoice(
        IReadOnlyList<AccountDto> person,
        string? preferredPlatform = null,
        string? primaryName = null,
        IReadOnlyDictionary<string, string>? displayNames = null)
    {
        if (person.Count == 0)
            return string.Empty;

        var representative = Representative(person, preferredPlatform);
        var header = !string.IsNullOrWhiteSpace(primaryName)
            ? primaryName.Trim()
            : representative.DisplayName.Trim();
        if (header.Length == 0)
            header = representative.Username.Trim().TrimStart('@');

        var parts = person
            .OrderBy(account => PlatformOrder(account.Platform))
            .Select(account => FormatAccount(account, displayNames));

        return $"{header} ({string.Join(" | ", parts)})";
    }

    /// <summary>
    ///     Проверяет, подходит ли человек под живой поисковый запрос без учёта регистра.
    ///     Сравнение учитывает отображаемые имена, ники, идентификаторы всех связанных
    ///     аккаунтов, а также дополнительные имена (например, ник и глобальное имя участника сервера).
    /// </summary>
    /// <param name="person">Аккаунты одного человека.</param>
    /// <param name="query">Введённый пользователем текст; пустой запрос подходит всем.</param>
    /// <param name="extraNames">Дополнительные имена для поиска, не входящие в аккаунты.</param>
    /// <returns><see langword="true" />, если хотя бы одно поле содержит запрос.</returns>
    public static bool Matches(
        IReadOnlyList<AccountDto> person,
        string? query,
        IEnumerable<string?>? extraNames = null)
    {
        var normalizedQuery = AccountQuery.NormalizeUsername(query);
        if (normalizedQuery.Length == 0)
            return true;

        foreach (var account in person)
        {
            if (MatchesText(account.DisplayName, normalizedQuery) ||
                MatchesText(account.Username, normalizedQuery) ||
                MatchesText(account.ExternalId, normalizedQuery))
                return true;
        }

        if (extraNames is not null)
        {
            foreach (var name in extraNames)
            {
                if (MatchesText(name, normalizedQuery))
                    return true;
            }
        }

        return false;
    }

    private static string FormatAccount(AccountDto account, IReadOnlyDictionary<string, string>? displayNames)
    {
        var displayName = account.DisplayName;
        if (displayNames is not null &&
            displayNames.TryGetValue(AccountQuery.ToReference(account), out var replacement) &&
            !string.IsNullOrWhiteSpace(replacement))
        {
            displayName = replacement;
        }

        displayName = displayName.Trim();
        var username = account.Username.Trim();
        var usernamePart = username.Length == 0
            ? string.Empty
            : username.StartsWith('@') ? username : "@" + username;
        var displayPart = displayName.Length == 0 ? string.Empty : $"\"{displayName}\"";
        var label = Platforms.ShortDisplayName(account.Platform);

        return $"{label}: {displayPart}{usernamePart}";
    }

    private static int PlatformOrder(string platform)
        => Platforms.Normalize(platform) switch
        {
            Platforms.Discord => 0,
            Platforms.Telegram => 1,
            _ => 2
        };

    private static bool MatchesText(string? value, string normalizedQuery)
        => !string.IsNullOrWhiteSpace(value) &&
           AccountQuery.NormalizeUsername(value).Contains(normalizedQuery, StringComparison.Ordinal);
}
