using System.Globalization;

namespace JeekPhoto.Core.Api;

/// <summary>Default target Year, date prefix and summary derived from the photos being organized (matches mobile).</summary>
public sealed record OrganizeFolderDefaults(
    string Year,
    string DatePrefix,
    string DaySummary);

/// <summary>Pure form state for the organize-to-library dialog, mirroring mobile's MoveFolderFormState.</summary>
public sealed record OrganizeFolderFormState(
    string DatePrefix,
    string Year,
    string Location,
    string Note,
    string FolderName,
    bool LocationEdited,
    bool NoteEdited,
    bool FolderEdited,
    IReadOnlyList<string> ExistingFolders,
    string? AutoSelectedFolder)
{
    public static OrganizeFolderFormState Create(OrganizeFolderDefaults defaults) => new(
        DatePrefix: defaults.DatePrefix,
        Year: defaults.Year,
        Location: "",
        Note: "",
        FolderName: PhoneOrganizeNaming.BuildFolderName(defaults.DatePrefix, "", ""),
        LocationEdited: false,
        NoteEdited: false,
        FolderEdited: false,
        ExistingFolders: [],
        AutoSelectedFolder: null);

    public string TrimmedYear => Year.Trim();

    public string TrimmedFolder => FolderName.Trim();

    /// <summary>Four-digit MMDD prefix used when querying existing folders under the chosen year.</summary>
    public string? QueryPrefix =>
        DatePrefix.Length >= 4 && DatePrefix[..4].All(char.IsAsciiDigit)
            ? DatePrefix[..4]
            : null;

    public bool MatchesExisting =>
        ExistingFolders.Any(f => string.Equals(f, TrimmedFolder, StringComparison.OrdinalIgnoreCase));

    public OrganizeFolderFormState OnExistingFoldersLoaded(IReadOnlyList<string> folders)
    {
        if (!LocationEdited && !NoteEdited && !FolderEdited)
        {
            var preferred = PhoneOrganizeNaming.SelectAutoExistingFolder(DatePrefix, folders);
            return this with
            {
                ExistingFolders = folders,
                AutoSelectedFolder = preferred,
                FolderName = preferred ?? PhoneOrganizeNaming.BuildFolderName(DatePrefix, Location, Note),
            };
        }

        var keptAuto = AutoSelectedFolder is { } auto &&
                       folders.Any(f => string.Equals(f, auto, StringComparison.OrdinalIgnoreCase))
            ? auto
            : null;
        return this with
        {
            ExistingFolders = folders,
            AutoSelectedFolder = keptAuto,
        };
    }

    public OrganizeFolderFormState OnLocationChanged(string value) => this with
    {
        Location = value,
        LocationEdited = true,
        AutoSelectedFolder = null,
        FolderName = PhoneOrganizeNaming.BuildFolderName(DatePrefix, value, Note),
    };

    public OrganizeFolderFormState OnNoteChanged(string value) => this with
    {
        Note = value,
        NoteEdited = true,
        AutoSelectedFolder = null,
        FolderName = PhoneOrganizeNaming.BuildFolderName(DatePrefix, Location, value),
    };

    public OrganizeFolderFormState OnYearChanged(string value) =>
        value.Length <= 4 ? this with { Year = value } : this;

    public OrganizeFolderFormState OnFolderNameChanged(string value) => this with
    {
        FolderName = value,
        FolderEdited = true,
        AutoSelectedFolder = null,
    };

    public OrganizeFolderFormState OnExistingFolderClicked(string existing) => this with
    {
        FolderName = existing,
        FolderEdited = true,
        AutoSelectedFolder = AutoSelectedFolder is { } auto &&
                             string.Equals(auto, existing, StringComparison.OrdinalIgnoreCase)
            ? auto
            : null,
    };
}

/// <summary>
/// Shared naming, date grouping, existing-folder matching and validation rules for organizing phone photos
/// into the photo library's Year/MMDD[.Location][.Note] convention (consistent with Android mobile).
/// </summary>
public static class PhoneOrganizeNaming
{
    private const int MaxFolderNameLength = 120;

    private static readonly HashSet<char> InvalidPathChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Derives default Year, MMDD / MMDD~MMDD date prefix, and display summary from taken timestamps or yyyy-MM-dd day strings.</summary>
    public static OrganizeFolderDefaults ComputeDefaults(IEnumerable<string?> takenAtOrDays, DateOnly? today = null)
    {
        var effectiveToday = today ?? DateOnly.FromDateTime(DateTime.Now);
        var dates = new SortedSet<DateOnly>();
        foreach (var raw in takenAtOrDays)
        {
            if (TryParseDatePrefix(raw, out var d))
                dates.Add(d);
        }

        if (dates.Count == 0)
        {
            return new OrganizeFolderDefaults(
                Year: effectiveToday.Year.ToString("D4", CultureInfo.InvariantCulture),
                DatePrefix: "",
                DaySummary: "日期未知");
        }

        var first = dates.Min;
        var last = dates.Max;
        var year = last.Year.ToString("D4", CultureInfo.InvariantCulture);

        if (first == last)
        {
            var mmdd = $"{first.Month:D2}{first.Day:D2}";
            return new OrganizeFolderDefaults(year, mmdd, $"{first.Year}年{first.Month}月{first.Day}日");
        }

        if (first.Year == last.Year)
        {
            var prefix = $"{first.Month:D2}{first.Day:D2}~{last.Month:D2}{last.Day:D2}";
            var summary = $"{first.Year}年{first.Month}月{first.Day}日 ~ {last.Month}月{last.Day}日";
            return new OrganizeFolderDefaults(year, prefix, summary);
        }

        var lastMmdd = $"{last.Month:D2}{last.Day:D2}";
        var crossSummary = $"{first.Year}年{first.Month}月{first.Day}日 ~ {last.Year}年{last.Month}月{last.Day}日";
        return new OrganizeFolderDefaults(year, lastMmdd, crossSummary);
    }

    public static bool TryParseDatePrefix(string? raw, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length < 10)
            return false;
        return DateOnly.TryParseExact(raw.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    public static string SanitizeFolderPart(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        var chars = raw.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (InvalidPathChars.Contains(chars[i]) || chars[i] < 0x20)
                chars[i] = ' ';
        }

        // Collapse runs of whitespace to a single space.
        var collapsed = new System.Text.StringBuilder(chars.Length);
        var prevSpace = false;
        foreach (var ch in chars)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                    collapsed.Append(' ');
                prevSpace = true;
            }
            else
            {
                collapsed.Append(ch);
                prevSpace = false;
            }
        }

        return collapsed.ToString().Trim(' ', '.');
    }

    /// <summary>Builds the folder name following MMDD[.地点][.说明].</summary>
    public static string BuildFolderName(string datePrefix, string location, string note)
    {
        var parts = new List<string>(3);
        var p1 = SanitizeFolderPart(datePrefix);
        var p2 = SanitizeFolderPart(location);
        var p3 = SanitizeFolderPart(note);
        if (p1.Length > 0) parts.Add(p1);
        if (p2.Length > 0) parts.Add(p2);
        if (p3.Length > 0) parts.Add(p3);
        return string.Join('.', parts);
    }

    /// <summary>
    /// Picks the existing library folder to auto-select for <paramref name="datePrefix"/>:
    /// - Empty/invalid prefix: never auto-select.
    /// - Multi-day range (MMDD~MMDD): auto-select only an existing folder starting with that exact range.
    /// - Single-day (MMDD): prefer a non-range folder over a range folder (MMDD~...).
    /// </summary>
    public static string? SelectAutoExistingFolder(string datePrefix, IReadOnlyList<string> existingFolders)
    {
        var trimmed = datePrefix.Trim();
        if (trimmed.Length < 4 || !trimmed[..4].All(char.IsAsciiDigit) || existingFolders.Count == 0)
            return null;

        if (trimmed.Contains('~'))
        {
            return existingFolders.FirstOrDefault(folder =>
                folder.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase) &&
                (folder.Length == trimmed.Length || !char.IsAsciiDigit(folder[trimmed.Length])));
        }

        var rangeStart = trimmed + "~";
        return existingFolders.FirstOrDefault(f => !f.StartsWith(rangeStart, StringComparison.OrdinalIgnoreCase))
            ?? existingFolders[0];
    }

    public static string? ValidateYear(string? year)
    {
        var trimmed = year?.Trim() ?? "";
        if (trimmed.Length != 4 || !int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 1900 || parsed > 2100)
            return "年份需为 1900–2100 的四位数字";
        return null;
    }

    public static string? ValidateFolderName(string? folderName)
    {
        var trimmed = folderName?.Trim() ?? "";
        if (trimmed.Length == 0)
            return "请输入目录名";
        if (trimmed.Length > MaxFolderNameLength)
            return $"目录名不能超过 {MaxFolderNameLength} 个字符";
        if (trimmed is "." or "..")
            return "目录名无效";
        if (trimmed.StartsWith('.') || trimmed.StartsWith('$') || trimmed.StartsWith('@') ||
            string.Equals(trimmed, "System Volume Information", StringComparison.OrdinalIgnoreCase))
            return "目录名不能以 .、$、@ 开头";
        if (trimmed.EndsWith('.') || trimmed.EndsWith(' '))
            return "目录名不能以点或空格结尾";
        if (trimmed.Any(ch => InvalidPathChars.Contains(ch) || ch < 0x20))
            return "目录名不能包含 / \\ : * ? \" < > |";
        var dot = trimmed.IndexOf('.');
        var baseName = dot >= 0 ? trimmed[..dot] : trimmed;
        if (ReservedWindowsNames.Contains(baseName))
            return "目录名不能使用系统保留名称";
        return null;
    }
}
