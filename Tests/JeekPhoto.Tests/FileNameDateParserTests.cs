using JeekPhoto.Core.Library;

namespace JeekPhoto.Tests;

public class FileNameDateParserTests
{
    [Theory]
    [InlineData("IMG_20230125_201750.HEIC", "2023-01-25 20:17:50")]
    [InlineData("IMG_2012-12-16_15.26.58.jpg", "2012-12-16 15:26:58")]
    [InlineData("20180221-115649.jpg", "2018-02-21 11:56:49")]
    [InlineData("微信图片_20260615163555_118_523.jpg", "2026-06-15 16:35:55")]
    [InlineData("VID_20200101.mp4", "2020-01-01 00:00:00")]
    public void Parses_names_with_dates(string name, string expected) =>
        Assert.Equal(DateTime.Parse(expected), FileNameDateParser.Parse(name));

    [Fact]
    public void Parses_unix_milliseconds_as_local_time() =>
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(1499596314430).LocalDateTime,
            FileNameDateParser.Parse("mmexport1499596314430.jpg"));

    [Theory]
    [InlineData("IMGP0188.PEF")]
    [InlineData("DSC01585.ARW")]
    [InlineData("_SYZ7247.JPG")]
    [InlineData("100_0685.JPG")]
    [InlineData("IMG_20231345_000000.jpg")]
    public void Ignores_names_without_dates(string name) =>
        Assert.Null(FileNameDateParser.Parse(name));
}
