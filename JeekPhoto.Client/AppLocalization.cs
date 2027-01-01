using System.Globalization;
using Jeek.Avalonia.Localization;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client;

/// <summary>
/// Shared localization bootstrap and helpers for JeekPhoto and JeekPhotoViewer, backed by the
/// embedded <c>Languages.tab</c> in <c>JeekPhoto.Client</c>.
/// </summary>
public static class AppLocalization
{
    public const string AutoCode = "";
    public const string EnglishCode = "en";
    public const string ChineseCode = "zh";

    private static readonly object InitLock = new();
    private static bool _initialized;

    /// <summary>Persisted language setting: "" (Auto), "en", or "zh".</summary>
    public static string SavedLanguage { get; private set; } = AutoCode;

    public static bool IsChinese =>
        Localizer.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string AppName => Localizer.Get(LocKeys.App_Name);

    public static string ViewerAppName => Localizer.Get(LocKeys.App_ViewerName);

    public static string ListSeparator => IsChinese ? "、" : ", ";

    public static string CommaSeparator => IsChinese ? "，" : ", ";

    public static void Initialize(string? savedLanguage = null)
    {
        lock (InitLock)
        {
            if (!_initialized)
            {
                var localizer = new TabLocalizer(
                    () => typeof(LocKeys).Assembly.GetManifestResourceStream("JeekPhoto.Client.Languages.tab")
                        ?? throw new InvalidOperationException("Missing embedded resource 'JeekPhoto.Client.Languages.tab'."))
                {
                    FallbackLanguage = EnglishCode,
                };
                Localizer.SetLocalizer(localizer);
                _initialized = true;
            }
        }

        ApplyLanguage(savedLanguage);
    }

    public static void EnsureInitialized()
    {
        if (!_initialized)
            Initialize(SavedLanguage);
    }

    public static string NormalizeSavedLanguage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return AutoCode;
        var trimmed = value.Trim();
        if (trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return AutoCode;
        if (trimmed.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            return ChineseCode;
        if (trimmed.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return EnglishCode;
        return AutoCode;
    }

    public static string ResolveEffectiveLanguage(string? savedLanguage)
    {
        var normalized = NormalizeSavedLanguage(savedLanguage);
        if (normalized.Length > 0)
            return normalized;
        var ui = CultureInfo.CurrentUICulture.Name;
        if (string.IsNullOrEmpty(ui))
            ui = CultureInfo.CurrentCulture.Name;
        return ui.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? ChineseCode : EnglishCode;
    }

    public static void ApplyLanguage(string? savedLanguage)
    {
        EnsureInitialized();
        SavedLanguage = NormalizeSavedLanguage(savedLanguage);
        var effective = ResolveEffectiveLanguage(SavedLanguage);
        if (!string.Equals(Localizer.Language, effective, StringComparison.OrdinalIgnoreCase))
            Localizer.Language = effective;
    }

    public static int LanguageCodeToIndex(string? savedLanguage) => NormalizeSavedLanguage(savedLanguage) switch
    {
        EnglishCode => 1,
        ChineseCode => 2,
        _ => 0,
    };

    public static string LanguageIndexToCode(int index) => index switch
    {
        1 => EnglishCode,
        2 => ChineseCode,
        _ => AutoCode,
    };

    public static IReadOnlyList<string> BuildLanguageOptions() =>
    [
        Localizer.Get(LocKeys.Lang_Auto),
        "English",
        "中文",
    ];

    public static string SourceDisplayName(string? sourceName)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
            return "";
        return sourceName.Trim().ToLowerInvariant() switch
        {
            "cnb" => Localizer.Get(LocKeys.Update_SourceCnb),
            "github" => "GitHub",
            "paired" => Localizer.Get(LocKeys.Update_SourcePairedServer),
            _ => sourceName,
        };
    }

    public static string AutoUpdateBlockReasonLabel(AutoUpdateBlockReason reason) => reason switch
    {
        AutoUpdateBlockReason.BrowserWindowOpen => Localizer.Get(LocKeys.Update_BlockBrowserOpen),
        AutoUpdateBlockReason.InteractiveWindowOpen => Localizer.Get(LocKeys.Update_BlockInteractiveWindow),
        AutoUpdateBlockReason.Scanning => Localizer.Get(LocKeys.Update_BlockScanning),
        AutoUpdateBlockReason.ImageGenerationActive => Localizer.Get(LocKeys.Update_BlockImageGen),
        AutoUpdateBlockReason.VideoConversionActive => Localizer.Get(LocKeys.Update_BlockVideoConvert),
        AutoUpdateBlockReason.ContentIndexingActive => Localizer.Get(LocKeys.Update_BlockContentIndex),
        AutoUpdateBlockReason.FaceProcessingActive => Localizer.Get(LocKeys.Update_BlockFaceProcess),
        AutoUpdateBlockReason.SyncActive => Localizer.Get(LocKeys.Update_BlockSync),
        AutoUpdateBlockReason.ClientRequestActive => Localizer.Get(LocKeys.Update_BlockClientRequest),
        AutoUpdateBlockReason.ModelInstallActive => Localizer.Get(LocKeys.Update_BlockModelInstall),
        AutoUpdateBlockReason.CompanionApkSyncActive => Localizer.Get(LocKeys.Update_BlockCompanionSync),
        AutoUpdateBlockReason.OfflineDownloadActive => Localizer.Get(LocKeys.Update_BlockOfflineDownload),
        AutoUpdateBlockReason.VideoPlaybackActive => Localizer.Get(LocKeys.Update_BlockVideoPlayback),
        _ => "",
    };

    public static string CategoryLabel(SyncCategory category) => category switch
    {
        SyncCategory.Screenshots => Localizer.Get(LocKeys.Sync_CatScreenshots),
        _ => Localizer.Get(LocKeys.Sync_CatPhotos),
    };

    public static string LocalizeOrganizeValidation(string? rawError)
    {
        if (string.IsNullOrEmpty(rawError))
            return "";
        if (rawError.StartsWith("年份", StringComparison.Ordinal))
            return Localizer.Get(LocKeys.Organize_ErrYear);
        if (rawError == "请输入目录名")
            return Localizer.Get(LocKeys.Organize_ErrFolderEmpty);
        if (rawError.Contains("超过", StringComparison.Ordinal))
            return Localizer.Get(LocKeys.Organize_ErrFolderTooLong, 120);
        if (rawError == "目录名无效")
            return Localizer.Get(LocKeys.Organize_ErrFolderInvalid);
        if (rawError.Contains("开头", StringComparison.Ordinal))
            return Localizer.Get(LocKeys.Organize_ErrFolderPrefix);
        if (rawError.Contains("结尾", StringComparison.Ordinal))
            return Localizer.Get(LocKeys.Organize_ErrFolderSuffix);
        if (rawError.Contains("包含", StringComparison.Ordinal))
            return Localizer.Get(LocKeys.Organize_ErrFolderChars);
        if (rawError.Contains("保留", StringComparison.Ordinal))
            return Localizer.Get(LocKeys.Organize_ErrFolderReserved);
        return rawError;
    }

    public static string FormatOrganizeDaySummary(IEnumerable<string?> takenAtList)
    {
        var days = new List<DateOnly>();
        foreach (var raw in takenAtList)
        {
            if (raw is { Length: >= 10 } && DateOnly.TryParseExact(raw[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                days.Add(d);
        }

        if (days.Count == 0)
            return Localizer.Get(LocKeys.Organize_DateUnknown);

        days.Sort();
        var first = days[0];
        var last = days[^1];
        if (IsChinese)
        {
            if (first == last)
                return $"{first.Year}年{first.Month}月{first.Day}日";
            if (first.Year == last.Year)
                return $"{first.Year}年{first.Month}月{first.Day}日 ~ {last.Month}月{last.Day}日";
            return $"{first.Year}年{first.Month}月{first.Day}日 ~ {last.Year}年{last.Month}月{last.Day}日";
        }

        if (first == last)
            return first.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
        if (first.Year == last.Year)
            return $"{first.ToString("MMM d", CultureInfo.InvariantCulture)} – {last.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}";
        return $"{first.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)} – {last.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}";
    }
}
