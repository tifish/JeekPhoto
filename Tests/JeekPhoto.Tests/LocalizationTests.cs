using System.Reflection;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Client.Models;
using JeekPhoto.Client.Remote;
using JeekPhoto.Core;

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
    public void ConfigPersistence_PreservesLanguage()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"JeekPhotoLocTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = new AppPaths(tempDir);
            var serverSettings = new ServerSettings { Language = "en" };
            serverSettings.Save(paths);
            var loadedServer = ServerSettings.Load(paths);
            Assert.Equal("en", loadedServer.Language);

            var remotePath = Path.Combine(tempDir, "Remote.json");
            var remote = new RemoteConfig { Language = "zh" };
            remote.Save(remotePath);
            Assert.Equal("zh", RemoteConfig.ReadLanguage(remotePath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
