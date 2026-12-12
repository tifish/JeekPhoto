using JeekPhoto.Core.Library;

namespace JeekPhoto.Tests;

public class PathTests
{
    [Theory]
    [InlineData(@"2007\0519", "", true)]
    [InlineData(@"2007\0519", "2007", true)]
    [InlineData("2007", "2007", true)]
    [InlineData(@"20071\x", "2007", false)]
    [InlineData("2006", "2007", false)]
    public void Detects_subtrees(string path, string ancestor, bool expected) =>
        Assert.Equal(expected, PhotoLibrary.IsSameOrBelow(path, ancestor));

    [Fact]
    public void Pairs_raw_files_with_same_named_jpegs()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "IMGP0001.JPG", "IMGP0001.PEF", "IMGP0002.PEF", "IMGP0003.jpg" })
                File.WriteAllText(Path.Combine(directory.FullName, name), "");
            var files = directory.GetFiles()
                .Select(f => (f, MediaTypes.TryGetFormat(f.Name, out var format) ? format : MediaFormat.Jpeg))
                .ToList();

            var items = PhotoLibrary.PairRawWithJpeg(files).Select(i => (i.File.Name, i.Companion)).OrderBy(i => i.Name).ToList();

            Assert.Equal([("IMGP0001.JPG", "IMGP0001.PEF"), ("IMGP0002.PEF", null), ("IMGP0003.jpg", null)], items);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void Keeps_second_raw_file_visible_when_two_raws_share_jpeg_stem()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "IMG_001.JPG", "IMG_001.ARW", "IMG_001.DNG" })
                File.WriteAllText(Path.Combine(directory.FullName, name), "");
            var files = directory.GetFiles()
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Select(f => (f, MediaTypes.TryGetFormat(f.Name, out var format) ? format : MediaFormat.Jpeg))
                .ToList();

            var items = PhotoLibrary.PairRawWithJpeg(files).Select(i => (i.File.Name, i.Companion)).OrderBy(i => i.Name).ToList();

            Assert.Equal([("IMG_001.DNG", null), ("IMG_001.JPG", "IMG_001.ARW")], items);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
