using JeekPhoto.Core;
using JeekTools.Update;

namespace JeekPhoto.Tests;

public class UpdateVersionAndPayloadTests
{
    [Theory]
    [InlineData("JeekPhoto.exe", true)]
    [InlineData("JeekPhoto.Core.dll", true)]
    [InlineData("Scripts/Firewall.ps1", true)]
    [InlineData("Scripts\\ChineseClip.py", true)]
    [InlineData("runtimes/win-x64/native/e_sqlite3.dll", true)]
    [InlineData("Data/Settings.json", false)]
    [InlineData("data\\Devices.json", false)]
    [InlineData("Cache/index.db", false)]
    [InlineData("Models/chinese-clip/model.onnx", false)]
    [InlineData("Logs/app.log", false)]
    [InlineData("Android/app-release.apk", false)]
    [InlineData("Windows/JeekPhotoViewer.zip", false)]
    public void Payload_filter_preserves_runtime_data_and_replaces_app_files(string path, bool expected) =>
        Assert.Equal(expected, UpdateChannels.IsDesktopPayloadFile(path));

    [Fact]
    public void FormatVersionDisplay_includes_timestamp_only_for_dev_builds()
    {
        var buildTime = new DateTimeOffset(2026, 12, 6, 14, 30, 45, TimeSpan.Zero);
        var devText = UpdateVersion.FormatVersionDisplay(0, buildTime);
        Assert.StartsWith("dev (", devText);
        Assert.Contains(UpdateVersion.FormatBuildTime(buildTime)!, devText);

        Assert.Equal("v350", UpdateVersion.FormatVersionDisplay(350, buildTime));
    }

    [Fact]
    public void Companion_resolver_builds_cnb_and_github_sources_and_encodes_qr_png()
    {
        var sources = UpdateSources.ForGitHubAndCnb(
            githubRepo: UpdateChannels.GitHubRepo,
            cnbRepo: UpdateChannels.CnbRepo,
            releaseTag: UpdateChannels.ReleaseTag,
            manifestFileName: UpdateChannels.AndroidManifestFile,
            packageFileName: UpdateChannels.AndroidPackageFile);

        Assert.Equal(2, sources.Count);
        Assert.Equal("https://cnb.cool/tifish-dev/JeekPhoto/-/releases/download/latest/JeekPhoto-android.apk", sources[0].PackageUrl);
        Assert.Equal("https://github.com/tifish/JeekPhoto/releases/download/latest/JeekPhoto-android.apk", sources[1].PackageUrl);

        var png = CompanionDownloadResolver.EncodeQrPng(sources[0].PackageUrl);
        Assert.True(png.Length > 100);
        // PNG magic header
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], png[..4]);
    }

    [Fact]
    public void ServerSettings_UpdatePreferences_NormalizeMapAndPersist()
    {
        Assert.Equal(6, ServerSettings.NormalizeUpdateCheckIntervalHours(6));
        Assert.Equal(24, ServerSettings.NormalizeUpdateCheckIntervalHours(24));
        Assert.Equal(168, ServerSettings.NormalizeUpdateCheckIntervalHours(168));
        Assert.Equal(0, ServerSettings.NormalizeUpdateCheckIntervalHours(0));
        Assert.Equal(0, ServerSettings.NormalizeUpdateCheckIntervalHours(-5));
        Assert.Equal(6, ServerSettings.NormalizeUpdateCheckIntervalHours(10));
        Assert.Equal(24, ServerSettings.NormalizeUpdateCheckIntervalHours(48));
        Assert.Equal(168, ServerSettings.NormalizeUpdateCheckIntervalHours(300));

        for (var i = 0; i < ServerSettings.SupportedUpdateCheckIntervalsHours.Length; i++)
        {
            var hours = ServerSettings.UpdateIntervalIndexToHours(i);
            Assert.Equal(i, ServerSettings.UpdateIntervalHoursToIndex(hours));
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"JeekPhotoUpdateSettings_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = new AppPaths(tempDir);
            // Legacy JSON without update fields should default to 6h and mirror enabled.
            Directory.CreateDirectory(paths.DataDirectory);
            File.WriteAllText(paths.SettingsFile, """{"PhotoRoot":"D:\\Photo"}""");
            var legacyLoaded = ServerSettings.Load(paths);
            Assert.Equal(ServerSettings.DefaultUpdateCheckIntervalHours, legacyLoaded.UpdateCheckIntervalHours);
            Assert.True(legacyLoaded.AutoDownloadUpdates);
            Assert.False(legacyLoaded.DisableUpdateMirror);

            legacyLoaded.UpdateCheckIntervalHours = 24;
            legacyLoaded.AutoDownloadUpdates = false;
            legacyLoaded.DisableUpdateMirror = true;
            legacyLoaded.Save(paths);

            var reloaded = ServerSettings.Load(paths);
            Assert.Equal(24, reloaded.UpdateCheckIntervalHours);
            Assert.False(reloaded.AutoDownloadUpdates);
            Assert.True(reloaded.DisableUpdateMirror);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void UpdateSources_DisableMirror_SelectsGitHubOnly()
    {
        var all = UpdateSources.ForGitHubAndCnb(
            githubRepo: UpdateChannels.GitHubRepo,
            cnbRepo: UpdateChannels.CnbRepo,
            releaseTag: UpdateChannels.ReleaseTag,
            manifestFileName: UpdateChannels.DesktopManifestFile,
            packageFileName: UpdateChannels.DesktopPackageFile);

        Assert.Equal(2, all.Count);
        var githubOnly = all.Where(s => string.Equals(s.Name, UpdateSources.GitHubName, StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Single(githubOnly);
        Assert.Equal(UpdateSources.GitHubName, githubOnly[0].Name);
    }
}
