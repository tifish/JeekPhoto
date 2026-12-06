using JeekPhoto.Core;

namespace JeekPhoto.Tests;

public class AppUpdatesTests
{
    [Fact]
    public void Reads_the_release_from_gradle_output_metadata()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(directory.FullName, "app-release.apk"), [1, 2, 3]);
            File.WriteAllText(Path.Combine(directory.FullName, "output-metadata.json"), """
                {"version":3,"applicationId":"com.tinyfish.jeekphoto","variantName":"release",
                 "elements":[{"type":"SINGLE","versionCode":42,"versionName":"42","outputFile":"app-release.apk"}]}
                """);

            var current = new AppUpdates(directory.FullName).Current();

            Assert.NotNull(current);
            Assert.Equal(new AppRelease("com.tinyfish.jeekphoto", 42, "42", 3,
                "039058C6F2C0CB492C533B0A4D14EF77CC0F78ABCCCED5287D84A1A2011CFB81"), current.Value.Release);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void Offers_nothing_without_a_deployed_apk() =>
        Assert.Null(new AppUpdates(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}")).Current());

    [Fact]
    public void ServerSettings_enables_network_port_by_default_and_persists_manual_disable()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new AppPaths(dir.FullName);
            var fresh = ServerSettings.Load(paths);
            Assert.True(fresh.ServerEnabled);

            fresh.ServerEnabled = false;
            fresh.Save(paths);

            var reloaded = ServerSettings.Load(paths);
            Assert.False(reloaded.ServerEnabled);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Refreshes_when_apk_content_changes()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var apkPath = Path.Combine(directory.FullName, "JeekPhoto-android.apk");
            var metaPath = Path.Combine(directory.FullName, "output-metadata.json");
            File.WriteAllBytes(apkPath, [1, 2, 3]);
            File.WriteAllText(metaPath, """
                {"version":3,"applicationId":"com.tinyfish.jeekphoto","variantName":"release",
                 "elements":[{"type":"SINGLE","versionCode":42,"versionName":"v42","outputFile":"JeekPhoto-android.apk"}]}
                """);

            var updates = new AppUpdates(directory.FullName);
            var first = updates.Current();
            Assert.NotNull(first);
            Assert.Equal(3, first.Value.Release.Size);

            File.WriteAllBytes(apkPath, [1, 2, 3, 4, 5, 6]);
            var second = updates.Current();
            Assert.NotNull(second);
            Assert.Equal(6, second.Value.Release.Size);
            Assert.NotEqual(first.Value.Release.Sha256, second.Value.Release.Sha256);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
