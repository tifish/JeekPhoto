using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics.Tensors;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NetVips;

// Face detection (SCRFD-10G), recognition (ArcFace R50) and clustering over the server's preview cache.
//   detect  <modelDir> <imagesDir> <out.faces> [limit] [detSize]
//   crops   <in.faces> <imagesDir> <out.jpg> [count]          aligned 112x112 crops, to check alignment
//   cluster <in.faces> <imagesDir> <outDir> <threshold> <minPoints> [minScore] [minSize]
//   stats   <in.faces>
// modelDir holds detection/model.onnx and recognition/model.onnx (immich-app/buffalo_l).

Console.OutputEncoding = Encoding.UTF8;
if (Environment.GetEnvironmentVariable("VIPS_TUNE") == "1")
{
    Cache.Max = 0;
    NetVips.NetVips.Concurrency = 1;
}
switch (args[0])
{
    case "detect":
        Detect(args[1], args[2], args[3], args.Length > 4 ? int.Parse(args[4]) : int.MaxValue, args.Length > 5 ? int.Parse(args[5]) : 640);
        break;
    case "crops":
        Crops(args[1], args[2], args[3], args.Length > 4 ? int.Parse(args[4]) : 64);
        break;
    case "cluster":
        Cluster(args[1], args[2], args[3], float.Parse(args[4]), int.Parse(args[5]),
            args.Length > 6 ? float.Parse(args[6]) : 0.7f, args.Length > 7 ? float.Parse(args[7]) : 40f);
        break;
    case "bench":
        {
            var files = Directory.EnumerateFiles(args[1], "*.p.webp", SearchOption.AllDirectories).Take(200).ToList();
            var w = Stopwatch.StartNew();
            foreach (var f in files.Take(50))
                Decode(0, f, 640);
            Console.WriteLine($"serial {w.ElapsedMilliseconds / 50.0:F1} ms per image");
            w.Restart();
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 12 }, f => Decode(0, f, 640));
            Console.WriteLine($"parallel {files.Count / w.Elapsed.TotalSeconds:F1}/s");
            w.Restart();
            foreach (var f in files.Take(50))
            {
                using var im = Image.NewFromFile(f, access: Enums.Access.Sequential);
                im.WriteToMemory<byte>();
            }
            Console.WriteLine($"decode only {w.ElapsedMilliseconds / 50.0:F1} ms per image");
        }
        break;
    case "prodcluster":
        {
            // The server's FaceClustering on the same good faces, with the server's thread count.
            var good = Face.Load(args[1]).Where(f => f.Score >= 0.7f && f.Size >= 40f).ToList();
            var matrix = good.SelectMany(f => f.Embedding).ToArray();
            var w = Stopwatch.StartNew();
            var labels = JeekPhoto.Core.People.FaceClustering.Cluster(matrix, good.Count, 512, Environment.ProcessorCount / 2, CancellationToken.None);
            var sizes = labels.Where(l => l >= 0).GroupBy(l => l).Select(g => g.Count()).OrderDescending().ToList();
            Console.WriteLine($"{good.Count} faces, {Environment.ProcessorCount / 2} threads, {w.Elapsed.TotalSeconds:F0}s: {sizes.Count} groups, {sizes.Count(s => s >= 5)} with >= 5 faces; " +
                $"largest {string.Join(" ", sizes.Take(12))}; {labels.Count(l => l < 0)} in no group");
        }
        break;
    case "stats":
        Stats(args[1]);
        break;
}

void Detect(string modelDir, string imagesDir, string output, int limit, int detSize)
{
    var previews = Directory.EnumerateFiles(imagesDir, "*.p.*", SearchOption.AllDirectories)
        .Where(f => f.EndsWith(".p.webp") || f.EndsWith(".p.jpg"))
        .Select(f => (Id: long.Parse(Path.GetFileName(f).Split('.')[0]), Path: f))
        .OrderByDescending(f => f.Id).Take(limit).ToList();
    using var det = Open(Path.Combine(modelDir, "detection", "model.onnx"));
    using var rec = Open(Path.Combine(modelDir, "recognition", "model.onnx"));
    Console.WriteLine($"{previews.Count} previews, detection input {detSize}");

    var queue = new BlockingCollection<Decoded>(32);
    var producer = Task.Run(() =>
    {
        Parallel.ForEach(previews, new ParallelOptions { MaxDegreeOfParallelism = 12 }, p =>
        {
            try
            {
                queue.Add(Decode(p.Id, p.Path, detSize));
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"{p.Path}: {e.Message}");
            }
        });
        queue.CompleteAdding();
    });

    var faces = new List<Face>();
    var watch = Stopwatch.StartNew();
    long detTicks = 0, recTicks = 0;
    var done = 0;
    const int RecBatch = 16;
    var pending = new List<(Face Face, byte[] Aligned)>();
    // A fixed batch size: DirectML recompiles for every new input shape.
    void Recognize()
    {
        var tensor = new DenseTensor<float>([RecBatch, 3, 112, 112]);
        const int plane = 112 * 112;
        var count = Math.Min(RecBatch, pending.Count);
        for (var i = 0; i < count; i++)
            for (var p = 0; p < plane; p++)
                for (var c = 0; c < 3; c++)
                    tensor.Buffer.Span[i * 3 * plane + c * plane + p] = (pending[i].Aligned[p * 3 + c] - 127.5f) / 127.5f;
        using var results = rec.Run([NamedOnnxValue.CreateFromTensor("input.1", tensor)]);
        var vectors = results[0].AsTensor<float>().ToArray();
        for (var i = 0; i < count; i++)
        {
            var embedding = vectors.AsSpan(i * 512, 512).ToArray();
            TensorPrimitives.Divide(embedding, TensorPrimitives.Norm(embedding), embedding);
            pending[i].Face.Embedding = embedding;
            faces.Add(pending[i].Face);
        }
        pending.RemoveRange(0, count);
    }
    foreach (var image in queue.GetConsumingEnumerable())
    {
        var t0 = Stopwatch.GetTimestamp();
        var found = Scrfd.Run(det, image, detSize, 0.5f);
        var t1 = Stopwatch.GetTimestamp();
        detTicks += t1 - t0;
        foreach (var face in found)
        {
            face.MediaId = image.Id;
            face.W = image.Width;
            face.H = image.Height;
            pending.Add((face, Align.Crop(image.Rgb, image.Width, image.Height, face.Kps)));
        }
        if (pending.Count >= RecBatch)
            Recognize();
        recTicks += Stopwatch.GetTimestamp() - t1;
        if (++done % 2000 == 0)
            Console.WriteLine($"  {done}/{previews.Count} {done / watch.Elapsed.TotalSeconds:F0}/s, {faces.Count} faces");
    }
    while (pending.Count > 0)
        Recognize();
    producer.Wait();
    Console.WriteLine($"done {done} in {watch.Elapsed.TotalSeconds:F0}s = {done / watch.Elapsed.TotalSeconds:F1}/s; {faces.Count} faces; " +
        $"detection {Stopwatch.GetElapsedTime(0, detTicks).TotalSeconds:F0}s, recognition {Stopwatch.GetElapsedTime(0, recTicks).TotalSeconds:F0}s");
    Face.Save(output, faces);
}

Decoded Decode(long id, string path, int detSize)
{
    using var file = Image.NewFromFile(path, access: Enums.Access.Sequential);
    var image = file;
    if (image.HasAlpha())
        image = image.Flatten();
    if (image.Bands == 1)
        image = image.Bandjoin(image, image);
    var rgb = image.WriteToMemory<byte>();
    int w = image.Width, h = image.Height;
    var scale = Math.Min((double)detSize / w, (double)detSize / h);
    using var full = Image.NewFromMemory(rgb, w, h, 3, Enums.BandFormat.Uchar);
    using var small = full.Resize(scale);
    var stride = small.Width;
    var sw = Math.Min(stride, detSize);
    var sh = Math.Min(small.Height, detSize);
    var smallBytes = small.WriteToMemory<byte>();
    // Letterbox at the top left; padding is black, as in InsightFace.
    var plane = detSize * detSize;
    var input = new float[3 * plane];
    Array.Fill(input, -127.5f / 128f);
    for (var y = 0; y < sh; y++)
        for (var x = 0; x < sw; x++)
            for (var c = 0; c < 3; c++)
                input[c * plane + y * detSize + x] = (smallBytes[(y * stride + x) * 3 + c] - 127.5f) / 128f;
    return new Decoded(id, path, rgb, w, h, input, (float)scale);
}

void Crops(string input, string imagesDir, string output, int count)
{
    var faces = Face.Load(input).Take(count).ToList();
    var tiles = faces.Select(f =>
    {
        var d = Decode(f.MediaId, PreviewPath(imagesDir, f.MediaId), 640);
        var aligned = Align.Crop(d.Rgb, d.Width, d.Height, f.Kps);
        return Image.NewFromMemory(aligned, 112, 112, 3, Enums.BandFormat.Uchar);
    }).ToArray();
    Image.Arrayjoin(tiles, across: 8, shim: 2).WriteToFile(output);
}

string PreviewPath(string imagesDir, long id)
{
    var dir = Path.Combine(imagesDir, (id % 1000).ToString("D3"));
    var webp = Path.Combine(dir, $"{id}.p.webp");
    return File.Exists(webp) ? webp : Path.Combine(dir, $"{id}.p.jpg");
}

void Stats(string input)
{
    var faces = Face.Load(input);
    var photos = faces.Select(f => f.MediaId).Distinct().Count();
    Console.WriteLine($"{faces.Count} faces in {photos} photos");
    foreach (var minSize in new[] { 0, 20, 30, 40, 60, 80 })
        foreach (var minScore in new[] { 0.5f, 0.6f, 0.7f, 0.8f })
            Console.WriteLine($"  size >= {minSize,3} score >= {minScore}: {faces.Count(f => f.Size >= minSize && f.Score >= minScore)}");
}

void Cluster(string input, string imagesDir, string outDir, float threshold, int minPoints, float minScore, float minSize)
{
    var faces = Face.Load(input).Where(f => f.Score >= minScore && f.Size >= minSize).ToList();
    var n = faces.Count;
    var matrix = new float[n * 512];
    for (var i = 0; i < n; i++)
        faces[i].Embedding.CopyTo(matrix, i * 512);
    Console.WriteLine($"{n} faces (score >= {minScore}, size >= {minSize}), threshold {threshold}, minPoints {minPoints}");

    // DBSCAN: core faces have at least minPoints neighbors at similarity >= threshold (themselves
    // included); connected cores form a cluster; other faces join their most similar core.
    var watch = Stopwatch.StartNew();
    var neighbors = new int[n];
    Parallel.For(0, n, i =>
    {
        var row = matrix.AsSpan(i * 512, 512);
        var count = 0;
        for (var j = 0; j < n; j++)
            if (TensorPrimitives.Dot(row, matrix.AsSpan(j * 512, 512)) >= threshold)
                count++;
        neighbors[i] = count;
    });
    Console.WriteLine($"neighbors in {watch.Elapsed.TotalSeconds:F1}s");
    var core = neighbors.Select(c => c >= minPoints).ToArray();
    var parent = Enumerable.Range(0, n).ToArray();
    int Find(int x)
    {
        while (parent[x] != x)
            x = parent[x] = parent[parent[x]];
        return x;
    }
    var bestCore = new int[n];
    var bestSim = new float[n];
    Array.Fill(bestCore, -1);
    var pairs = new ConcurrentBag<(int, int)>();
    Parallel.For(0, n, i =>
    {
        var row = matrix.AsSpan(i * 512, 512);
        var local = new List<(int, int)>();
        for (var j = 0; j < n; j++)
        {
            if (j == i || !core[j])
                continue;
            var sim = TensorPrimitives.Dot(row, matrix.AsSpan(j * 512, 512));
            if (sim < threshold)
                continue;
            if (core[i] && j > i)
                local.Add((i, j));
            if (!core[i] && sim > bestSim[i])
            {
                bestSim[i] = sim;
                bestCore[i] = j;
            }
        }
        foreach (var p in local)
            pairs.Add(p);
    });
    foreach (var (a, b) in pairs)
        parent[Find(a)] = Find(b);
    var label = new int[n];
    for (var i = 0; i < n; i++)
        label[i] = core[i] ? Find(i) : bestCore[i] >= 0 ? Find(bestCore[i]) : -1;
    Console.WriteLine($"clustered in {watch.Elapsed.TotalSeconds:F1}s");

    var clusters = Enumerable.Range(0, n).Where(i => label[i] >= 0).GroupBy(i => label[i])
        .Select(g => g.ToList()).OrderByDescending(g => g.Count).ToList();
    var clustered = clusters.Sum(c => c.Count);
    Console.WriteLine($"{clusters.Count} clusters, {clustered} faces clustered, {n - clustered} noise; " +
        $"sizes: {string.Join(" ", clusters.Take(40).Select(c => c.Count))}");
    Console.WriteLine($"clusters >= 10: {clusters.Count(c => c.Count >= 10)}, >= 30: {clusters.Count(c => c.Count >= 30)}, >= 100: {clusters.Count(c => c.Count >= 100)}");

    Directory.CreateDirectory(outDir);
    var random = new Random(1);
    if (Environment.GetEnvironmentVariable("CLUSTER_DETAIL") is { } detail)
    {
        foreach (var k in detail.Split(',').Select(int.Parse))
        {
            var members = clusters[k - 1];
            var sample = members.OrderBy(_ => random.Next()).Take(96).OrderBy(i => faces[i].MediaId).ToList();
            var tiles = sample.Select(i => FaceTile(imagesDir, faces[i], 96)).ToArray();
            Image.Arrayjoin(tiles, across: 12, shim: 2).WriteToFile(Path.Combine(outDir, $"cluster{k}_{threshold}_{minPoints}.jpg"), new VOption { { "Q", 85 } });
        }
        return;
    }
    var rows = clusters.Take(30).Select((members, k) =>
    {
        var sample = members.Count <= 15 ? members : members.OrderBy(_ => random.Next()).Take(15).ToList();
        var tiles = new List<Image>();
        var text = Image.Text($"#{k + 1}\nn={members.Count}", dpi: 90);
        tiles.Add(text.Gravity(Enums.CompassDirection.Centre, 72, 72).Bandjoin(text.Gravity(Enums.CompassDirection.Centre, 72, 72), text.Gravity(Enums.CompassDirection.Centre, 72, 72)));
        foreach (var i in sample)
            tiles.Add(FaceTile(imagesDir, faces[i], 72));
        while (tiles.Count < 16)
            tiles.Add(Image.Black(72, 72, bands: 3));
        return Image.Arrayjoin(tiles.ToArray(), across: 16, shim: 2);
    }).ToArray();
    Image.Arrayjoin(rows, across: 1, shim: 6, background: [40]).WriteToFile(Path.Combine(outDir, $"clusters_{threshold}_{minPoints}.jpg"), new VOption { { "Q", 85 } });
    File.WriteAllLines(Path.Combine(outDir, $"clusters_{threshold}_{minPoints}.txt"),
        clusters.Select((members, k) => $"#{k + 1} n={members.Count}: {string.Join(" ", members.Select(i => faces[i].MediaId).Distinct().Take(50))}"));
}

Image FaceTile(string imagesDir, Face face, int size)
{
    using var preview = Image.NewFromFile(PreviewPath(imagesDir, face.MediaId));
    var cx = (face.Box[0] + face.Box[2]) / 2;
    var cy = (face.Box[1] + face.Box[3]) / 2;
    var side = Math.Max(face.Box[2] - face.Box[0], face.Box[3] - face.Box[1]) * 1.3f;
    var left = (int)Math.Clamp(cx - side / 2, 0, preview.Width - 2);
    var top = (int)Math.Clamp(cy - side / 2, 0, preview.Height - 2);
    var width = (int)Math.Min(side, preview.Width - left);
    var height = (int)Math.Min(side, preview.Height - top);
    var crop = preview.Crop(left, top, Math.Max(width, 1), Math.Max(height, 1));
    if (crop.HasAlpha())
        crop = crop.Flatten();
    if (crop.Bands == 1)
        crop = crop.Bandjoin(crop, crop);
    return crop.ThumbnailImage(size, height: size, size: Enums.Size.Force);
}

InferenceSession Open(string path)
{
    var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
    if (Environment.GetEnvironmentVariable("FACE_CPU") != "1")
        options.AppendExecutionProvider_DML(0);
    return new InferenceSession(path, options);
}

sealed record Decoded(long Id, string Path, byte[] Rgb, int Width, int Height, float[] Input, float Scale);

sealed class Face
{
    public long MediaId;
    public int W, H;
    public float Score;
    public float[] Box = new float[4];
    public float[] Kps = new float[10];
    public float[] Embedding = [];

    public float Size => Math.Min(Box[2] - Box[0], Box[3] - Box[1]);

    public static void Save(string path, List<Face> faces)
    {
        using var w = new BinaryWriter(File.Create(path));
        w.Write(faces.Count);
        foreach (var f in faces)
        {
            w.Write(f.MediaId);
            w.Write(f.W);
            w.Write(f.H);
            w.Write(f.Score);
            foreach (var x in f.Box) w.Write(x);
            foreach (var x in f.Kps) w.Write(x);
            foreach (var x in f.Embedding) w.Write(x);
        }
    }

    public static List<Face> Load(string path)
    {
        using var r = new BinaryReader(File.OpenRead(path));
        var count = r.ReadInt32();
        var faces = new List<Face>(count);
        for (var i = 0; i < count; i++)
        {
            var f = new Face { MediaId = r.ReadInt64(), W = r.ReadInt32(), H = r.ReadInt32(), Score = r.ReadSingle() };
            for (var k = 0; k < 4; k++) f.Box[k] = r.ReadSingle();
            for (var k = 0; k < 10; k++) f.Kps[k] = r.ReadSingle();
            f.Embedding = new float[512];
            for (var k = 0; k < 512; k++) f.Embedding[k] = r.ReadSingle();
            faces.Add(f);
        }
        return faces;
    }
}

static class Scrfd
{
    private static readonly int[] Strides = [8, 16, 32];

    /// <summary>Faces in preview pixels: outputs are scores, boxes and keypoints for strides 8, 16 and 32, two anchors per cell.</summary>
    public static List<Face> Run(InferenceSession session, Decoded image, int detSize, float threshold)
    {
        var tensor = new DenseTensor<float>(image.Input, [1, 3, detSize, detSize]);
        using var results = session.Run([NamedOnnxValue.CreateFromTensor("input.1", tensor)]);
        var outputs = results.Select(r => r.AsTensor<float>().ToArray()).ToArray();
        var candidates = new List<Face>();
        for (var k = 0; k < 3; k++)
        {
            var stride = Strides[k];
            var scores = outputs[k];
            var boxes = outputs[k + 3];
            var kps = outputs[k + 6];
            var cols = detSize / stride;
            for (var i = 0; i < scores.Length; i++)
            {
                if (scores[i] < threshold)
                    continue;
                var cell = i / 2;
                float cx = cell % cols * stride, cy = cell / cols * stride;
                var face = new Face { Score = scores[i] };
                face.Box[0] = (cx - boxes[i * 4] * stride) / image.Scale;
                face.Box[1] = (cy - boxes[i * 4 + 1] * stride) / image.Scale;
                face.Box[2] = (cx + boxes[i * 4 + 2] * stride) / image.Scale;
                face.Box[3] = (cy + boxes[i * 4 + 3] * stride) / image.Scale;
                for (var p = 0; p < 5; p++)
                {
                    face.Kps[p * 2] = (cx + kps[i * 10 + p * 2] * stride) / image.Scale;
                    face.Kps[p * 2 + 1] = (cy + kps[i * 10 + p * 2 + 1] * stride) / image.Scale;
                }
                candidates.Add(face);
            }
        }

        var kept = new List<Face>();
        foreach (var face in candidates.OrderByDescending(f => f.Score))
            if (kept.All(k => Iou(k.Box, face.Box) <= 0.4f))
                kept.Add(face);
        return kept;
    }

    private static float Iou(float[] a, float[] b)
    {
        var w = Math.Max(0, Math.Min(a[2], b[2]) - Math.Max(a[0], b[0]));
        var h = Math.Max(0, Math.Min(a[3], b[3]) - Math.Max(a[1], b[1]));
        var inter = w * h;
        return inter / ((a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - inter);
    }
}

static class Align
{
    // ArcFace's 112x112 template: eyes, nose tip, mouth corners.
    private static readonly float[] Template = [38.2946f, 51.6963f, 73.5318f, 51.5014f, 56.0252f, 71.7366f, 41.5493f, 92.3655f, 70.7299f, 92.2041f];

    /// <summary>The 112x112 RGB face: a least-squares similarity transform from the keypoints to the template, sampled bilinearly.</summary>
    public static byte[] Crop(byte[] rgb, int width, int height, float[] kps)
    {
        double msx = 0, msy = 0, mdx = 0, mdy = 0;
        for (var p = 0; p < 5; p++)
        {
            msx += kps[p * 2]; msy += kps[p * 2 + 1];
            mdx += Template[p * 2]; mdy += Template[p * 2 + 1];
        }
        msx /= 5; msy /= 5; mdx /= 5; mdy /= 5;
        double a = 0, b = 0, ss = 0;
        for (var p = 0; p < 5; p++)
        {
            double sx = kps[p * 2] - msx, sy = kps[p * 2 + 1] - msy;
            double dx = Template[p * 2] - mdx, dy = Template[p * 2 + 1] - mdy;
            a += sx * dx + sy * dy;
            b += sx * dy - sy * dx;
            ss += sx * sx + sy * sy;
        }
        // dst = [c -s; s c] src + t
        var c = a / ss;
        var s = b / ss;
        var tx = mdx - (c * msx - s * msy);
        var ty = mdy - (s * msx + c * msy);
        var det = c * c + s * s;

        var output = new byte[112 * 112 * 3];
        for (var v = 0; v < 112; v++)
        {
            for (var u = 0; u < 112; u++)
            {
                double du = u - tx, dv = v - ty;
                var x = (c * du + s * dv) / det;
                var y = (-s * du + c * dv) / det;
                var x0 = (int)Math.Floor(x);
                var y0 = (int)Math.Floor(y);
                var fx = x - x0;
                var fy = y - y0;
                for (var ch = 0; ch < 3; ch++)
                {
                    double Sample(int xx, int yy) => xx < 0 || yy < 0 || xx >= width || yy >= height ? 0 : rgb[(yy * width + xx) * 3 + ch];
                    var value = Sample(x0, y0) * (1 - fx) * (1 - fy) + Sample(x0 + 1, y0) * fx * (1 - fy)
                                + Sample(x0, y0 + 1) * (1 - fx) * fy + Sample(x0 + 1, y0 + 1) * fx * fy;
                    output[(v * 112 + u) * 3 + ch] = (byte)Math.Clamp(value + 0.5, 0, 255);
                }
            }
        }
        return output;
    }
}
