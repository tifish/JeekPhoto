using JeekPhoto.Core.Content;
using JeekPhoto.Core.Library;

namespace JeekPhoto.Tests;

public class SearchTermTests
{
    [Theory]
    [InlineData("2007", "2007")]
    [InlineData("2007.5", "2007-05")]
    [InlineData("2007-05-19", "2007-05-19")]
    [InlineData("2007年5月", "2007-05")]
    [InlineData("2007.13", null)]
    [InlineData("贡嘎", null)]
    [InlineData("K100D", null)]
    public void Normalizes_date_terms(string term, string? expected) =>
        Assert.Equal(expected, PhotoLibrary.NormalizeDateTerm(term));

    [Theory]
    [InlineData("猫", "猫", "")]
    [InlineData("小孩在沙滩上玩", "小孩在沙滩上玩", "")]
    [InlineData("海边 2015", "海边", "2015")]
    [InlineData("2015.7 海边 日落", "海边 日落", "2015-07")]
    [InlineData("K100D", "", "")]
    [InlineData("IMGP0188.JPG 猫", "猫", "")]
    [InlineData("2007", "", "2007")]
    [InlineData("red cat", "red cat", "")]
    [InlineData("iPhone", "iPhone", "")]
    public void Splits_content_queries(string query, string text, string dates)
    {
        var parsed = ContentSearch.ParseQuery(query);
        Assert.Equal(text, parsed.Text);
        Assert.Equal(dates, string.Join(",", parsed.Dates));
    }
}
