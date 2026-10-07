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
}
