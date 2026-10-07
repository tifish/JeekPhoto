using JeekPhoto.Core.Library;

namespace JeekPhoto.Tests;

public class FolderNameParserTests
{
    [Theory]
    [InlineData("2005.10.02.庙湾", null, "2005-10-02", "庙湾")]
    [InlineData("2011.01.26 伙宫殿年饭", null, "2011-01-26", "伙宫殿年饭")]
    [InlineData("2004.08.生活", null, "2004-08", "生活")]
    [InlineData("0808.川西.贡嘎", 2026, "2026-08-08", "川西.贡嘎")]
    [InlineData("20110126伙宫殿年饭", null, "2011-01-26", "伙宫殿年饭")]
    [InlineData("2014-1-22集体合照", null, "2014-01-22", "集体合照")]
    [InlineData("0617", 2007, "2007-06-17", "0617")]
    [InlineData("0620~0624寨子", 2010, "2010-06-20", "寨子")]
    [InlineData("2016合照", null, "2016", "合照")]
    [InlineData("2004", null, "2004", "2004")]
    [InlineData("202608.贡嘎", null, "2026-08", "贡嘎")]
    [InlineData("Camera", null, "", "Camera")]
    [InlineData("100CANON", 2007, "", "100CANON")]
    [InlineData("0230.错误日期", 2007, "", "0230.错误日期")]
    [InlineData("1080p", null, "", "1080p")]
    public void Parses_date_and_title(string name, int? parentYear, string date, string title)
    {
        var (parsedDate, parsedTitle) = FolderNameParser.Parse(name, parentYear);
        Assert.Equal(date, parsedDate.ToString());
        Assert.Equal(title, parsedTitle);
    }

    [Theory]
    [InlineData("2007", 2007)]
    [InlineData("Else", null)]
    [InlineData("20071", null)]
    public void Detects_year_folders(string name, int? year) =>
        Assert.Equal(year, FolderNameParser.YearOf(name));
}
