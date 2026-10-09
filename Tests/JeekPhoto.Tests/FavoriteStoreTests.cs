using JeekPhoto.Core.Library;

namespace JeekPhoto.Tests;

public class FavoriteStoreTests
{
    [Fact]
    public void Favorites_survive_a_restart_and_ignore_case()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(directory.FullName, "Favorites.json");
            var store = new FavoriteStore(file);
            Assert.True(store.Set(@"2026\0812.成都\IMG_1.jpg", true));
            Assert.True(store.Set(@"2005\a.jpg", true));
            Assert.False(store.Set(@"2026\0812.成都\img_1.JPG", true));

            var reloaded = new FavoriteStore(file);
            Assert.Equal([@"2005\a.jpg", @"2026\0812.成都\IMG_1.jpg"], reloaded.Paths());
            Assert.Contains("成都", File.ReadAllText(file));

            Assert.True(reloaded.Set(@"2005\A.JPG", false));
            Assert.False(reloaded.Set(@"2005\a.jpg", false));
            Assert.Equal([@"2026\0812.成都\IMG_1.jpg"], new FavoriteStore(file).Paths());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void An_unreadable_file_is_kept_aside_before_it_is_overwritten()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(directory.FullName, "Favorites.json");
            File.WriteAllText(file, "not json");
            var store = new FavoriteStore(file);
            Assert.Empty(store.Paths());
            store.Set(@"a.jpg", true);
            Assert.Equal("not json", File.ReadAllText(file + ".bad"));
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
