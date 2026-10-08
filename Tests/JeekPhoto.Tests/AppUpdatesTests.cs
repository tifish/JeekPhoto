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
                 "elements":[{"type":"SINGLE","versionCode":42,"versionName":"1.0.42","outputFile":"app-release.apk"}]}
                """);

            var current = new AppUpdates(directory.FullName).Current();

            Assert.NotNull(current);
            Assert.Equal(new AppRelease("com.tinyfish.jeekphoto", 42, "1.0.42", 3,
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
}
