using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics.Tensors;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using NetVips;

// Compares CLIP-style models for content search over the server's thumbnail cache.
//   info  <modelDir>
//   embed <kind> <modelDir> <imagesDir> <out.emb> [limit] [batch]
//   query <kind> <modelDir> <in.emb> <imagesDir> <sheetDir> <text>...
//   tokens <kind> <modelDir> <text>...
// kind: cnclip (Chinese-CLIP exported by export_cnclip.py) or siglip2 (Immich ONNX export).

Console.OutputEncoding = Encoding.UTF8;
var gpu = Environment.GetEnvironmentVariable("CLIP_CPU") != "1";
switch (args[0])
{
    case "info":
        foreach (var part in new[] { "visual", "textual" })
        {
            using var s = Clip.Open(Path.Combine(args[1], part, "model.onnx"), false);
            foreach (var (name, meta) in s.InputMetadata)
                Console.WriteLine($"{part} in  {name} {meta.ElementDataType} [{string.Join(",", meta.Dimensions)}]");
            foreach (var (name, meta) in s.OutputMetadata)
                Console.WriteLine($"{part} out {name} {meta.ElementDataType} [{string.Join(",", meta.Dimensions)}]");
        }
        break;
    case "tokens":
        {
            using var clip = new Clip(args[1], args[2], gpu, loadVisual: false);
            foreach (var text in args.Skip(3))
                Console.WriteLine($"{text}: {string.Join(",", clip.Tokenize(text).Ids)} -> {string.Join(", ", clip.EncodeText(text).Take(5))}");
        }
        break;
    case "embed":
        Embed(args[1], args[2], args[3], args[4],
            args.Length > 5 ? int.Parse(args[5]) : int.MaxValue,
            args.Length > 6 ? int.Parse(args[6]) : 32);
        break;
    case "compare":
        {
            // Mean and worst cosine between the vectors two runs produced for the same thumbnails.
            var (aIds, a, dim) = Load(args[1]);
            var (bIds, b, _) = Load(args[2]);
            var index = bIds.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
            var cos = aIds.Select((id, i) => TensorPrimitives.Dot(a.AsSpan(i * dim, dim), b.AsSpan(index[id] * dim, dim))).ToList();
            Console.WriteLine($"{cos.Count} pairs, mean {cos.Average():F5}, min {cos.Min():F5}");
        }
        break;
    case "query":
        Query(args[1], args[2], args[3], args[4], args[5], args.Skip(6).ToArray());
        break;
}

void Embed(string kind, string modelDir, string imagesDir, string output, int limit, int batch)
{
    var files = Directory.EnumerateFiles(imagesDir, "*.t.webp", SearchOption.AllDirectories)
        .Select(f => (Id: long.Parse(Path.GetFileName(f).Split('.')[0]), Path: f))
        .OrderByDescending(f => f.Id).Take(limit).ToList();
    using var clip = new Clip(kind, modelDir, gpu, loadVisual: true);
    if (clip.FixedBatch)
        batch = 1;
    Console.WriteLine($"{files.Count} thumbnails, input {clip.Size}px, batch {batch}, gpu {gpu}");

    var queue = new BlockingCollection<(long Id, float[] Pixels)>(batch * 8);
    var decodeTicks = 0L;
    var producer = Task.Run(() =>
    {
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 12 }, f =>
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                queue.Add((f.Id, clip.Preprocess(f.Path)));
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"{f.Path}: {e.Message}");
            }
            Interlocked.Add(ref decodeTicks, Stopwatch.GetTimestamp() - started);
        });
        queue.CompleteAdding();
    });

    var ids = new List<long>();
    var vectors = new List<float[]>();
    var watch = Stopwatch.StartNew();
    var inferTicks = 0L;
    var pending = new List<(long Id, float[] Pixels)>(batch);
    void Flush()
    {
        var started = Stopwatch.GetTimestamp();
        var result = clip.EncodeImages(pending.Select(p => p.Pixels).ToList());
        inferTicks += Stopwatch.GetTimestamp() - started;
        ids.AddRange(pending.Select(p => p.Id));
        vectors.AddRange(result);
        pending.Clear();
        if (ids.Count % 2048 < batch)
            Console.WriteLine($"  {ids.Count}/{files.Count}  {ids.Count / watch.Elapsed.TotalSeconds:F0}/s");
    }
    foreach (var item in queue.GetConsumingEnumerable())
    {
        pending.Add(item);
        if (pending.Count == batch)
            Flush();
    }
    if (pending.Count > 0)
        Flush();
    producer.Wait();
    watch.Stop();

    Console.WriteLine($"done {ids.Count} in {watch.Elapsed.TotalSeconds:F0}s = {ids.Count / watch.Elapsed.TotalSeconds:F1}/s; " +
        $"inference {Stopwatch.GetElapsedTime(0, inferTicks).TotalSeconds:F0}s, decode {Stopwatch.GetElapsedTime(0, decodeTicks).TotalSeconds:F0} thread-s; " +
        $"peak memory {Process.GetCurrentProcess().PeakWorkingSet64 / 1e9:F1} GB");
    using var w = new BinaryWriter(File.Create(output));
    w.Write(ids.Count);
    w.Write(vectors[0].Length);
    foreach (var id in ids)
        w.Write(id);
    foreach (var v in vectors)
        foreach (var x in v)
            w.Write(x);
}

void Query(string kind, string modelDir, string input, string imagesDir, string sheetDir, string[] texts)
{
    var (ids, matrix, dim) = Load(input);
    var count = ids.Length;

    using var clip = new Clip(kind, modelDir, gpu, loadVisual: false);
    Directory.CreateDirectory(sheetDir);
    clip.EncodeText("warm up");
    var scores = new float[count];
    foreach (var text in texts)
    {
        var started = Stopwatch.GetTimestamp();
        var q = clip.EncodeText(text);
        var encoded = Stopwatch.GetElapsedTime(started);
        started = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
            scores[i] = TensorPrimitives.Dot(new ReadOnlySpan<float>(matrix, i * dim, dim), q);
        var order = Enumerable.Range(0, count).OrderByDescending(i => scores[i]).Take(40).ToArray();
        var searched = Stopwatch.GetElapsedTime(started);
        var sorted = scores.OrderByDescending(s => s).ToArray();
        Console.WriteLine($"{text}: top1 {sorted[0]:F3} #10 {sorted[9]:F3} #40 {sorted[39]:F3} #200 {sorted[199]:F3} " +
            $"p99 {sorted[count / 100]:F3} median {sorted[count / 2]:F3}  (text {encoded.TotalMilliseconds:F0} ms, search {searched.TotalMilliseconds:F0} ms)");

        var tiles = order.Select((index, rank) =>
        {
            var id = ids[index];
            var tile = Image.Thumbnail(Path.Combine(imagesDir, (id % 1000).ToString("D3"), $"{id}.t.webp"), 200, height: 200, crop: Enums.Interesting.Centre);
            if (tile.Bands == 1)
                tile = tile.Bandjoin(tile, tile);
            if (tile.HasAlpha())
                tile = tile.Flatten();
            var mask = Image.Text($"{rank + 1} {scores[index]:F3}", dpi: 96);
            var plate = mask.Embed(3, 2, mask.Width + 6, mask.Height + 4);
            var label = plate.Ifthenelse(plate.NewFromImage(255, 255, 255), plate.NewFromImage(0, 0, 0), blend: true);
            return tile.Insert(label, 0, 0);
        }).ToArray();
        var sheet = Image.Arrayjoin(tiles, across: 8, shim: 4, background: [40]);
        sheet.WriteToFile(Path.Combine(sheetDir, $"{kind}_{text}.jpg"), new VOption { { "Q", 80 } });
    }
}

static (long[] Ids, float[] Matrix, int Dim) Load(string path)
{
    using var r = new BinaryReader(File.OpenRead(path));
    var count = r.ReadInt32();
    var dim = r.ReadInt32();
    var ids = new long[count];
    for (var i = 0; i < count; i++)
        ids[i] = r.ReadInt64();
    var matrix = new float[count * dim];
    for (var i = 0; i < matrix.Length; i++)
        matrix[i] = r.ReadSingle();
    return (ids, matrix, dim);
}

sealed partial class Clip : IDisposable
{
    private readonly string _kind;
    private readonly InferenceSession? _visual;
    private readonly InferenceSession _textual;
    private readonly Tokenizer _tokenizer;
    private readonly float[] _mean;
    private readonly float[] _std;

    public Clip(string kind, string dir, bool gpu, bool loadVisual)
    {
        _kind = kind;
        if (loadVisual)
        {
            _visual = Open(Path.Combine(dir, "visual", "model.onnx"), gpu);
            var dims = _visual.InputMetadata.Values.First().Dimensions;
            Size = dims[2];
            FixedBatch = dims[0] == 1;
        }
        // Text is encoded once per search; CPU keeps the GPU free for the indexer.
        _textual = Open(Path.Combine(dir, "textual", "model.onnx"), gpu && Environment.GetEnvironmentVariable("CLIP_TEXT_CPU") != "1");
        if (kind == "cnclip")
        {
            _tokenizer = BertTokenizer.Create(Path.Combine(dir, "vocab.txt"), new BertOptions { LowerCaseBeforeTokenization = true });
            _mean = [0.48145466f, 0.4578275f, 0.40821073f];
            _std = [0.26862954f, 0.26130258f, 0.27577711f];
        }
        else
        {
            using var model = File.OpenRead(Path.Combine(dir, "google", "tokenizer.model"));
            _tokenizer = SentencePieceTokenizer.Create(model, addBeginningOfSentence: false, addEndOfSentence: true);
            _mean = [0.5f, 0.5f, 0.5f];
            _std = [0.5f, 0.5f, 0.5f];
        }
    }

    public int Size { get; }
    public bool FixedBatch { get; }

    public static InferenceSession Open(string path, bool gpu)
    {
        var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        if (gpu)
        {
            options.EnableMemoryPattern = false;
            options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            options.AppendExecutionProvider_DML(0);
        }
        return new InferenceSession(path, options);
    }

    // Both models were trained on images squashed to a square, not center-cropped.
    public float[] Preprocess(string path)
    {
        using var thumb = Image.Thumbnail(path, Size, height: Size, size: Enums.Size.Force);
        var image = thumb;
        if (image.HasAlpha())
            image = image.Flatten(background: [255, 255, 255]);
        if (image.Bands == 1)
            image = image.Bandjoin(image, image);
        var bytes = image.WriteToMemory<byte>();
        var plane = Size * Size;
        var pixels = new float[3 * plane];
        for (var i = 0; i < plane; i++)
            for (var c = 0; c < 3; c++)
                pixels[c * plane + i] = (bytes[i * 3 + c] / 255f - _mean[c]) / _std[c];
        return pixels;
    }

    public List<float[]> EncodeImages(List<float[]> images)
    {
        var plane = 3 * Size * Size;
        var tensor = new DenseTensor<float>([images.Count, 3, Size, Size]);
        var span = tensor.Buffer.Span;
        for (var i = 0; i < images.Count; i++)
            images[i].CopyTo(span.Slice(i * plane, plane));
        using var results = _visual!.Run([NamedOnnxValue.CreateFromTensor(_visual.InputMetadata.Keys.First(), tensor)]);
        var output = results[0].AsTensor<float>();
        var dim = output.Dimensions[1];
        var flat = output.ToArray();
        return Enumerable.Range(0, images.Count).Select(i => Normalize(flat.AsSpan(i * dim, dim))).ToList();
    }

    public (long[] Ids, long[] Mask) Tokenize(string text)
    {
        if (_kind == "cnclip")
        {
            var ids = ((BertTokenizer)_tokenizer).EncodeToIds(text, addSpecialTokens: true).Take(52).Select(i => (long)i).ToArray();
            return (ids, ids.Select(_ => 1L).ToArray());
        }
        // open_clip "canonicalize": lower case, drop ASCII punctuation, collapse whitespace; pad to 64 with <pad> = 0.
        var clean = WhiteSpace().Replace(new string(text.ToLowerInvariant().Where(ch => !(ch < 128 && (char.IsPunctuation(ch) || char.IsSymbol(ch)))).ToArray()), " ").Trim();
        var tokens = _tokenizer.EncodeToIds(clean).Take(64).Select(i => (long)i).ToList();
        var padded = new long[64];
        tokens.CopyTo(padded);
        return (padded, []);
    }

    public float[] EncodeText(string text)
    {
        var (ids, mask) = Tokenize(text);
        var inputs = new List<NamedOnnxValue>();
        var names = _textual.InputMetadata.Keys.ToArray();
        inputs.Add(_textual.InputMetadata[names[0]].ElementDataType == TensorElementType.Int32
            ? NamedOnnxValue.CreateFromTensor(names[0], new DenseTensor<int>(ids.Select(i => (int)i).ToArray(), [1, ids.Length]))
            : NamedOnnxValue.CreateFromTensor(names[0], new DenseTensor<long>(ids, [1, ids.Length])));
        if (names.Length > 1)
            inputs.Add(NamedOnnxValue.CreateFromTensor(names[1], new DenseTensor<long>(mask, [1, mask.Length])));
        using var results = _textual.Run(inputs);
        return Normalize(results[0].AsTensor<float>().ToArray());
    }

    private static float[] Normalize(ReadOnlySpan<float> v)
    {
        var result = v.ToArray();
        TensorPrimitives.Divide(result, TensorPrimitives.Norm(result), result);
        return result;
    }

    public void Dispose()
    {
        _visual?.Dispose();
        _textual.Dispose();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
