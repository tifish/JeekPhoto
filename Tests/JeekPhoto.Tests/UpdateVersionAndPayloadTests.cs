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
}
