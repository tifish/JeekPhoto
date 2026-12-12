using NetVips;

namespace JeekPhoto.Services;

/// <summary>A grid of labelled thumbnails, for an agent to look at search results in one picture.</summary>
internal static class ContactSheet
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private static string SanitizeName(string name) =>
        string.Concat(name.Select(c => Array.IndexOf(InvalidFileNameChars, c) >= 0 ? '_' : c));

    /// <summary>Writes the sheet to the temp directory and returns its path.</summary>
    public static string Write(IReadOnlyList<(string Path, string Label)> tiles, string name)
    {
        var images = new List<Image>(tiles.Count);
        try
        {
            for (var index = 0; index < tiles.Count; index++)
            {
                var tile = tiles[index];
                var image = File.Exists(tile.Path) ? Image.Thumbnail(tile.Path, 200, height: 200, crop: Enums.Interesting.Centre) : Image.Black(200, 200, bands: 3);
                try
                {
                    if (image.Bands == 1)
                    {
                        var next = image.Bandjoin(image, image);
                        image.Dispose();
                        image = next;
                    }
                    if (image.HasAlpha())
                    {
                        var next = image.Flatten();
                        image.Dispose();
                        image = next;
                    }
                    using var mask = Image.Text($"{index + 1} {tile.Label}", dpi: 96);
                    using var plate = mask.Embed(3, 2, mask.Width + 6, mask.Height + 4);
                    using var white = plate.NewFromImage(255, 255, 255);
                    using var black = plate.NewFromImage(0, 0, 0);
                    using var label = plate.Ifthenelse(white, black, blend: true);
                    images.Add(image.Insert(label, 0, 0));
                }
                finally
                {
                    image.Dispose();
                }
            }

            var path = Path.Combine(Path.GetTempPath(), "JeekPhotoDebug", $"search_{SanitizeName(name)}.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var sheet = Image.Arrayjoin(images.ToArray(), across: 8, shim: 4, background: [40]);
            sheet.WriteToFile(path, new VOption { { "Q", 80 } });
            return path;
        }
        finally
        {
            foreach (var image in images)
                image.Dispose();
        }
    }

    /// <summary>A grid of faces cut out of previews (boxes relative to the picture); returns the sheet's path.</summary>
    public static string WriteFaces(IReadOnlyList<(string Preview, float X, float Y, float W, float H)> faces, string name)
    {
        var images = new List<Image>(faces.Count);
        try
        {
            foreach (var face in faces)
            {
                if (!File.Exists(face.Preview))
                {
                    images.Add(Image.Black(96, 96, bands: 3));
                    continue;
                }

                using var preview = Image.NewFromFile(face.Preview);
                int width = preview.Width, height = preview.Height;
                var side = Math.Min(Math.Max(face.W * width, face.H * height) * 1.3f, Math.Min(width, height));
                var cropSide = Math.Clamp((int)side, 1, Math.Min(width, height));
                var left = Math.Clamp((int)((face.X + face.W / 2) * width - cropSide / 2f), 0, width - cropSide);
                var top = Math.Clamp((int)((face.Y + face.H / 2) * height - cropSide / 2f), 0, height - cropSide);
                using var crop = preview.Crop(left, top, cropSide, cropSide);
                var tile = crop.ThumbnailImage(96, height: 96, size: Enums.Size.Force);
                if (tile.Bands == 1)
                {
                    using (tile)
                        images.Add(tile.Bandjoin(tile, tile));
                }
                else
                {
                    images.Add(tile);
                }
            }

            var path = Path.Combine(Path.GetTempPath(), "JeekPhotoDebug", $"faces_{SanitizeName(name)}.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var sheet = Image.Arrayjoin(images.ToArray(), across: 12, shim: 2, background: [40]);
            sheet.WriteToFile(path, new VOption { { "Q", 85 } });
            return path;
        }
        finally
        {
            foreach (var image in images)
                image.Dispose();
        }
    }
}
