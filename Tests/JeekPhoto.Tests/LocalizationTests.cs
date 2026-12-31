using System.Reflection;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Client.Models;
using JeekPhoto.Client.Remote;
using JeekPhoto.Core;
using JeekPhoto.Services;
using JeekPhoto.ViewModels;
using JeekTools.Update;

namespace JeekPhoto.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void AllLocKeys_ResolveInEnglishAndChinese_WithoutMissingKeys()
    {
        AppLocalization.Initialize("en");

        var keys = typeof(LocKeys)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        Assert.True(keys.Count > 200, $"Expected >200 localization keys, got {keys.Count}");

        foreach (var lang in new[] { "en", "zh" })
        {
            AppLocalization.ApplyLanguage(lang);
            Assert.Equal(lang, Localizer.Language);

            foreach (var key in keys)
            {
                Assert.True(Localizer.TryGet(key, out var value), $"Missing translation for '{key}' in '{lang}'");
                Assert.False(string.IsNullOrEmpty(value), $"Empty translation for '{key}' in '{lang}'");
                Assert.DoesNotContain($"{lang}:{key}", value, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void FormatDates_SwitchBetweenEnglishAndChinese()
    {
        AppLocalization.Initialize("en");
        Assert.Equal("Aug 8, 2026 10:11", Format.Taken("2026-08-08T10:11:12"));
        Assert.Equal("Aug 2026", Format.Month("2026-08"));
        Assert.Equal("2025", Format.FolderDate("2025"));

        AppLocalization.ApplyLanguage("zh");
        Assert.Equal("2026年8月8日 10:11", Format.Taken("2026-08-08T10:11:12"));
        Assert.Equal("2026年8月", Format.Month("2026-08"));
        Assert.Equal("2025年", Format.FolderDate("2025"));
    }

    [Fact]
    public void LanguageSettings_NormalizeAndMapIndices()
    {
        Assert.Equal("", AppLocalization.NormalizeSavedLanguage(null));
        Assert.Equal("", AppLocalization.NormalizeSavedLanguage(""));
        Assert.Equal("", AppLocalization.NormalizeSavedLanguage("auto"));
        Assert.Equal("en", AppLocalization.NormalizeSavedLanguage("en-US"));
        Assert.Equal("zh", AppLocalization.NormalizeSavedLanguage("zh-CN"));

        Assert.Equal(0, AppLocalization.LanguageCodeToIndex(""));
        Assert.Equal(1, AppLocalization.LanguageCodeToIndex("en"));
        Assert.Equal(2, AppLocalization.LanguageCodeToIndex("zh"));

        Assert.Equal("", AppLocalization.LanguageIndexToCode(0));
        Assert.Equal("en", AppLocalization.LanguageIndexToCode(1));
        Assert.Equal("zh", AppLocalization.LanguageIndexToCode(2));
    }

    [Fact]
    public void ThemeSettings_NormalizeAndMapIndices()
    {
        Assert.Equal("", AppTheme.NormalizeSavedTheme(null));
        Assert.Equal("", AppTheme.NormalizeSavedTheme(""));
        Assert.Equal("", AppTheme.NormalizeSavedTheme("system"));
        Assert.Equal("light", AppTheme.NormalizeSavedTheme("Light"));
        Assert.Equal("dark", AppTheme.NormalizeSavedTheme("DARK"));

        Assert.Equal(0, AppTheme.ThemeCodeToIndex(""));
        Assert.Equal(1, AppTheme.ThemeCodeToIndex("light"));
        Assert.Equal(2, AppTheme.ThemeCodeToIndex("dark"));

        Assert.Equal("", AppTheme.ThemeIndexToCode(0));
        Assert.Equal("light", AppTheme.ThemeIndexToCode(1));
        Assert.Equal("dark", AppTheme.ThemeIndexToCode(2));
    }

    [Fact]
    public void DesktopFonts_PreferYaHeiForChineseOnly()
    {
        var fallbacks = AppTheme.CreateFontOptions().FontFallbacks;
        Assert.NotNull(fallbacks);
        Assert.Equal(["Microsoft YaHei UI", "Microsoft YaHei"], fallbacks.Select(f => f.FontFamily.Name));
        foreach (var fallback in fallbacks)
        {
            foreach (var character in "照片，文件夹。〇（圖）𠀀".EnumerateRunes())
                Assert.True(fallback.UnicodeRange.IsInRange(character.Value));
            foreach (var character in "ABC123:/📷".EnumerateRunes())
                Assert.False(fallback.UnicodeRange.IsInRange(character.Value));
        }
    }

    [Fact]
    public void ConfigPersistence_PreservesLanguageAndTheme()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"JeekPhotoLocTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = new AppPaths(tempDir);
            var serverSettings = new ServerSettings { Language = "en", Theme = "light" };
            serverSettings.Save(paths);
            var loadedServer = ServerSettings.Load(paths);
            Assert.Equal("en", loadedServer.Language);
            Assert.Equal("light", loadedServer.Theme);

            var remotePath = Path.Combine(tempDir, "Remote.json");
            var remote = new RemoteConfig { Language = "zh", Theme = "dark" };
            remote.Save(remotePath);
            Assert.Equal("zh", RemoteConfig.ReadLanguage(remotePath));
            Assert.Equal("dark", RemoteConfig.ReadTheme(remotePath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void UpdateErrorStatus_DistinguishesDownloadErrorFromCheckError()
    {
        AppLocalization.Initialize("zh");
        var companion = new CompanionSyncResult(
            new CompanionPackageRelease("com.tinyfish.jeekphoto", 154, "v154", 1024, "abc", "", "app.apk"),
            Downloaded: false,
            SourceName: null);

        var downloadSnapshot = new DesktopUpdateSnapshot(
            DesktopUpdateState.Error,
            Available: null,
            LastCompanionSync: companion,
            LastError: "network timeout",
            DownloadProgress: null,
            LastCheckedAt: DateTimeOffset.UtcNow,
            DisableMirror: false,
            LastErrorKind: DesktopUpdateErrorKind.Download);

        var downloadText = MainWindowViewModel.FormatErrorStatus(downloadSnapshot);
        Assert.Equal(Localizer.Get(LocKeys.About_UpdateFailed, "network timeout"), downloadText);
        Assert.DoesNotContain("检查更新失败", downloadText);

        var checkSnapshot = downloadSnapshot with { LastErrorKind = DesktopUpdateErrorKind.Check };
        var checkText = MainWindowViewModel.FormatErrorStatus(checkSnapshot);
        Assert.Contains("检查更新失败", checkText);
        Assert.Contains("v154", checkText);
    }

    [Fact]
    public void BrandNames_UseChineseInZhAndEnglishInEn()
    {
        AppLocalization.Initialize("en");
        Assert.Equal("JeekPhoto", AppLocalization.AppName);
        Assert.Equal("JeekPhotoViewer", AppLocalization.ViewerAppName);
        Assert.StartsWith("JeekPhoto", AppVersion.FormatTrayBrandText(AppLocalization.AppName));
        Assert.Equal("JeekPhoto Server", Localizer.Get(LocKeys.Main_WindowTitle));
        Assert.Equal("JeekPhoto · Browse Photos", Localizer.Get(LocKeys.Browser_WindowTitle));
        Assert.Equal("About JeekPhoto…", Localizer.Get(LocKeys.Tray_About));

        AppLocalization.ApplyLanguage("zh");
        Assert.Equal("极客相册", AppLocalization.AppName);
        Assert.Equal("极客相册浏览端", AppLocalization.ViewerAppName);
        Assert.StartsWith("极客相册", AppVersion.FormatTrayBrandText(AppLocalization.AppName));
        Assert.Equal("极客相册 照片服务", Localizer.Get(LocKeys.Main_WindowTitle));
        Assert.Equal("极客相册 服务控制中心", Localizer.Get(LocKeys.Main_HeroTitle));
        Assert.Equal("极客相册 · 浏览照片", Localizer.Get(LocKeys.Browser_WindowTitle));
        Assert.Equal("极客相册 · 远程浏览", Localizer.Get(LocKeys.Browser_RemoteWindowTitle));
        Assert.Equal("极客相册浏览端 · 配对", Localizer.Get(LocKeys.Pair_WindowTitle));
        Assert.Equal("关于极客相册…", Localizer.Get(LocKeys.Tray_About));
    }
}
