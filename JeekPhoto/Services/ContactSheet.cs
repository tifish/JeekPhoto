using NetVips;

namespace JeekPhoto.Services;

/// <summary>A grid of labelled thumbnails, for an agent to look at search results in one picture.</summary>
internal static class ContactSheet
{
    /// <summary>Writes the sheet to the temp directory and returns its path.</summary>
    public static string Write(IReadOnlyList<(string Path, string Label)> tiles, string name)
    {
        var images = tiles.Select((tile, index) =>
        {
            var image = File.Exists(tile.Path) ? Image.Thumbnail(tile.Path, 200, height: 200, crop: Enums.Interesting.Centre) : Image.Black(200, 200, bands: 3);
            if (image.Bands == 1)
                image = image.Bandjoin(image, image);
            if (image.HasAlpha())
                image = image.Flatten();
            var mask = Image.Text($"{index + 1} {tile.Label}", dpi: 96);
            var plate = mask.Embed(3, 2, mask.Width + 6, mask.Height + 4);
            var label = plate.Ifthenelse(plate.NewFromImage(255, 255, 255), plate.NewFromImage(0, 0, 0), blend: true);
            return image.Insert(label, 0, 0);
        }).ToArray();
        var safeName = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var path = Path.Combine(Path.GetTempPath(), "JeekPhotoDebug", $"search_{safeName}.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var sheet = Image.Arrayjoin(images, across: 8, shim: 4, background: [40]);
        sheet.WriteToFile(path, new VOption { { "Q", 80 } });
        foreach (var image in images)
            image.Dispose();
        return path;
    }
}
