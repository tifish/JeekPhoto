using JeekPhoto.Core.Library;

namespace JeekPhoto.Tests;

public class TakenResolutionTests
{
    private static readonly DateTime FileTime = new(2016, 7, 12, 15, 45, 16);

    [Fact]
    public void Prefers_exif_original()
    {
        var info = new MediaInfo { ExifTaken = new DateTime(2016, 1, 13, 16, 48, 17), ExifModified = new DateTime(2017, 1, 1) };
        var (taken, source) = MediaRow.ResolveTaken(info, "IMG_20200101_000000.jpg", PartialDate.None, FileTime);
        Assert.Equal(new DateTime(2016, 1, 13, 16, 48, 17), taken);
        Assert.Equal(TakenSource.ExifOriginal, source);
    }

    [Fact]
    public void Falls_back_to_file_name_before_folder()
    {
        var (taken, source) = MediaRow.ResolveTaken(new MediaInfo(), "IMG_20200101_101010.jpg", new PartialDate(2019, 5, 1, DatePrecision.Day), FileTime);
        Assert.Equal(new DateTime(2020, 1, 1, 10, 10, 10), taken);
        Assert.Equal(TakenSource.FileName, source);
    }

    [Fact]
    public void Uses_folder_date_when_file_time_is_outside_its_day()
    {
        var (taken, source) = MediaRow.ResolveTaken(new MediaInfo(), "DSC0001.jpg", new PartialDate(2005, 10, 2, DatePrecision.Day), FileTime);
        Assert.Equal(new DateTime(2005, 10, 2), taken);
        Assert.Equal(TakenSource.Folder, source);
    }

    [Fact]
    public void Uses_file_time_when_it_falls_in_the_folder_month()
    {
        var (taken, source) = MediaRow.ResolveTaken(new MediaInfo(), "DSC0001.jpg", new PartialDate(2016, 7, 1, DatePrecision.Month), FileTime);
        Assert.Equal(FileTime, taken);
        Assert.Equal(TakenSource.FileTime, source);
    }
}
