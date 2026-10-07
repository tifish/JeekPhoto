using System.Diagnostics;
using System.Windows.Media.Imaging;
using ImageMagick;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using NetVips;
using System.IO;
using Directory = System.IO.Directory;

var outDir = Path.Combine(Path.GetTempPath(), "jpprobe");
Directory.CreateDirectory(outDir);

var mode = args.Length > 0 ? args[0] : "samples";
if (mode == "batch")
{
    Batch(args[1], int.Parse(args[2]), int.Parse(args[3]));
    return;
}

foreach (var path in args.Skip(1))
{
    var ext = Path.GetExtension(path).ToLowerInvariant();
    Console.WriteLine($"== {path}");
    Meta(path);
    switch (ext)
    {
        case ".jpg" or ".jpeg":
            Vips(path);
            break;
        case ".heic":
            Vips(path);
            Wic(path, 0);
            Wic(path, 1920);
            Magick(path);
            break;
        case ".pef" or ".arw" or ".cr2":
            Raw(path);
            Wic(path, 1920);
            break;
    }
}

void Meta(string path)
{
    var sw = Stopwatch.StartNew();
    try
    {
        var dirs = ImageMetadataReader.ReadMetadata(path);
        var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
        var sub = dirs.OfType<ExifSubIfdDirectory>().FirstOrDefault();
        var gps = dirs.OfType<GpsDirectory>().FirstOrDefault();
        DateTime date = default;
        sub?.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out date);
        int orient = 0;
        ifd0?.TryGetInt32(ExifDirectoryBase.TagOrientation, out orient);
        var geo = gps?.GetGeoLocation();
        Console.WriteLine($"  meta {sw.ElapsedMilliseconds}ms make={ifd0?.GetDescription(ExifDirectoryBase.TagMake)} model={ifd0?.GetDescription(ExifDirectoryBase.TagModel)} date={date:yyyy-MM-dd HH:mm:ss} orient={orient} gps={geo?.Latitude:F4},{geo?.Longitude:F4} lens={sub?.GetDescription(ExifDirectoryBase.TagLensModel)}");
    }
    catch (Exception e)
    {
        Console.WriteLine($"  meta ERR {e.Message}");
    }
}

void Vips(string path)
{
    try
    {
        var sw = Stopwatch.StartNew();
        using var stream = NetVips.Image.Thumbnail(path, 1920, height: 1920);
        using var preview = stream.CopyMemory();
        var webp = preview.WebpsaveBuffer(q: 80);
        var t1 = sw.ElapsedMilliseconds;
        using var thumb = preview.ThumbnailImage(1080, height: 360, size: Enums.Size.Down);
        var jpg = preview.JpegsaveBuffer(q: 82);
        Console.WriteLine($"  vips preview {preview.Width}x{preview.Height} {t1}ms webp={webp.Length / 1024}KB jpg={jpg.Length / 1024}KB thumb={thumb.Width}x{thumb.Height}");
    }
    catch (Exception e)
    {
        Console.WriteLine($"  vips ERR {e}");
    }
}

void Wic(string path, int decodeWidth)
{
    try
    {
        var sw = Stopwatch.StartNew();
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.UriSource = new Uri(path);
        bi.CacheOption = BitmapCacheOption.OnLoad;
        if (decodeWidth > 0)
            bi.DecodePixelWidth = decodeWidth;
        bi.EndInit();
        bi.Freeze();
        Console.WriteLine($"  wic decodeWidth={decodeWidth} {bi.PixelWidth}x{bi.PixelHeight} {sw.ElapsedMilliseconds}ms");
    }
    catch (Exception e)
    {
        Console.WriteLine($"  wic ERR {e.Message}");
    }
}

void Magick(string path)
{
    try
    {
        var sw = Stopwatch.StartNew();
        using var img = new MagickImage(path);
        var t1 = sw.ElapsedMilliseconds;
        var exif = img.GetExifProfile();
        Console.WriteLine($"  magick exif date={exif?.GetValue(ExifTag.DateTimeOriginal)?.Value} model={exif?.GetValue(ExifTag.Model)?.Value} orient={exif?.GetValue(ExifTag.Orientation)?.Value} gps={exif?.GetValue(ExifTag.GPSLatitude) != null}");
        img.AutoOrient();
        img.Resize(new MagickGeometry(1920, 1920));
        var bytes = img.ToByteArray(MagickFormat.Jpeg);
        Console.WriteLine($"  magick decode {t1}ms total {sw.ElapsedMilliseconds}ms out={img.Width}x{img.Height} {bytes.Length / 1024}KB");
    }
    catch (Exception e)
    {
        Console.WriteLine($"  magick ERR {e.Message}");
    }
}

void Raw(string path)
{
    var sw = Stopwatch.StartNew();
    var jpeg = RawPreview.Extract(path);
    if (jpeg == null)
    {
        Console.WriteLine("  raw preview NONE");
        return;
    }
    using var img = NetVips.Image.NewFromBuffer(jpeg);
    var t1 = sw.ElapsedMilliseconds;
    using var preview = NetVips.Image.ThumbnailBuffer(jpeg, 1920, height: 1920);
    Console.WriteLine($"  raw preview {img.Width}x{img.Height} {jpeg.Length / 1024}KB extract {t1}ms, thumb {preview.Width}x{preview.Height} {sw.ElapsedMilliseconds}ms");
}

void Batch(string listFile, int count, int parallel)
{
    var files = File.ReadAllLines(listFile).Take(count).ToArray();
    NetVips.Cache.Max = 0;
    NetVips.NetVips.Concurrency = 1;
    var proc = Process.GetCurrentProcess();
    long peak = 0;
    using var timer = new System.Threading.Timer(_ =>
    {
        proc.Refresh();
        peak = Math.Max(peak, proc.WorkingSet64);
    }, null, 0, 100);
    var sw = Stopwatch.StartNew();
    long bytesOut = 0;
    Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = parallel }, f =>
    {
        using var preview = NetVips.Image.Thumbnail(f, 1920, height: 1920);
        using var mem = preview.CopyMemory();
        var p = mem.WebpsaveBuffer(q: 80);
        using var thumb = mem.ThumbnailImage(1080, height: 360, size: Enums.Size.Down);
        var t = thumb.WebpsaveBuffer(q: 75);
        Interlocked.Add(ref bytesOut, p.Length + t.Length);
    });
    var s = sw.Elapsed.TotalSeconds;
    Console.WriteLine($"batch n={files.Length} parallel={parallel}: {s:F1}s, {files.Length / s:F1} img/s, peak WS {peak / 1024 / 1024}MB, avg out {bytesOut / files.Length / 1024}KB");
}

static class RawPreview
{
    // Walks TIFF IFDs (chain, SubIFDs) and returns the largest embedded JPEG.
    public static byte[]? Extract(string path)
    {
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        var order = br.ReadUInt16();
        var le = order == 0x4949;
        if (!le && order != 0x4D4D)
            return null;
        ushort U16() { var v = br.ReadUInt16(); return le ? v : (ushort)((v >> 8) | (v << 8)); }
        uint U32() { var v = br.ReadUInt32(); return le ? v : System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(v); }
        U16();
        var queue = new Queue<uint>([U32()]);
        var seen = new HashSet<uint>();
        var candidates = new List<(uint off, uint len)>();
        while (queue.Count > 0)
        {
            var ifd = queue.Dequeue();
            if (ifd == 0 || ifd >= fs.Length || !seen.Add(ifd) || seen.Count > 32)
                continue;
            fs.Position = ifd;
            int n = U16();
            uint jOff = 0, jLen = 0, sOff = 0, sLen = 0, comp = 0, stripCount = 0;
            for (var i = 0; i < n; i++)
            {
                var tag = U16();
                var type = U16();
                var cnt = U32();
                var valPos = fs.Position;
                uint val = type == 3 && cnt == 1 ? U16() : U32();
                fs.Position = valPos + 4;
                switch (tag)
                {
                    case 0x0201: jOff = val; break;
                    case 0x0202: jLen = val; break;
                    case 0x0111: sOff = val; stripCount = cnt; break;
                    case 0x0117: sLen = val; break;
                    case 0x0103: comp = val; break;
                    case 0x014A:
                        if (cnt == 1)
                            queue.Enqueue(val);
                        else
                        {
                            var back = fs.Position;
                            fs.Position = val;
                            for (var k = 0; k < cnt; k++)
                                queue.Enqueue(U32());
                            fs.Position = back;
                        }
                        break;
                }
            }
            var next = U32();
            queue.Enqueue(next);
            if (jLen > 0)
                candidates.Add((jOff, jLen));
            if ((comp == 6 || comp == 7) && stripCount == 1 && sLen > 0)
                candidates.Add((sOff, sLen));
        }
        foreach (var (off, len) in candidates.OrderByDescending(c => c.len))
        {
            if (off + len > fs.Length)
                continue;
            fs.Position = off;
            var buf = br.ReadBytes((int)len);
            if (IsDisplayableJpeg(buf))
                return buf;
        }
        return null;
    }

    // Accepts baseline/extended/progressive JPEG; rejects lossless (SOF3) raw data.
    static bool IsDisplayableJpeg(byte[] b)
    {
        if (b.Length < 4 || b[0] != 0xFF || b[1] != 0xD8)
            return false;
        var i = 2;
        while (i + 4 <= b.Length && b[i] == 0xFF)
        {
            var m = b[i + 1];
            if (m is 0xC0 or 0xC1 or 0xC2)
                return true;
            if (m is 0xC3 or (>= 0xC5 and <= 0xCF and not 0xC8 and not 0xCC))
                return false;
            i += 2 + (b[i + 2] << 8 | b[i + 3]);
        }
        return false;
    }
}
