using System.Numerics.Tensors;
using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NetVips;
using ZLogger;

namespace JeekPhoto.Core.People;

/// <summary>A preview decoded for face detection: full-size RGB for alignment, and the letterboxed detector input.</summary>
public sealed record FacePreview(byte[] Rgb, int Width, int Height, float[] DetectorInput, float Scale);

/// <summary>A detected face; the box is relative to the preview (0..1), keypoints are in preview pixels.</summary>
public sealed class DetectedFace
{
    public float Score { get; init; }
    public float X { get; init; }
    public float Y { get; init; }
    public float W { get; init; }
    public float H { get; init; }

    /// <summary>Short side of the box in preview pixels.</summary>
    public float Size { get; init; }

    public float[] Keypoints { get; init; } = [];
    public float[] Embedding { get; set; } = [];
}

/// <summary>
/// InsightFace buffalo_l, downloaded by bin\Scripts\Faces.py: SCRFD-10G finds faces and five
/// keypoints, ArcFace R50 turns each aligned 112x112 face into a normalized 512-dimensional vector
/// (same person: cosine similarity around 0.6 and above). Both run on DirectML, falling back to the CPU.
/// </summary>
public sealed class FaceModel : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(FaceModel));

    public const int Dimensions = 512;
    private const int DetectorSize = 640;
    private const float DetectorThreshold = 0.5f;
    private const float NmsThreshold = 0.4f;
    private const int FaceSize = 112;

    /// <summary>Fixed, because DirectML compiles again for every new input shape.</summary>
    public const int RecognitionBatch = 16;

    private static readonly int[] Strides = [8, 16, 32];

    // ArcFace's 112x112 template: eyes, nose tip, mouth corners.
    private static readonly float[] Template = [38.2946f, 51.6963f, 73.5318f, 51.5014f, 56.0252f, 71.7366f, 41.5493f, 92.3655f, 70.7299f, 92.2041f];

    private readonly string _directory;
    private InferenceSession? _detector;
    private InferenceSession? _recognizer;

    public FaceModel(string directory) => _directory = directory;

    public static bool IsInstalled(string directory) =>
        File.Exists(Path.Combine(directory, "detection.onnx")) && File.Exists(Path.Combine(directory, "recognition.onnx"));

    /// <summary>"DirectML", "CPU", or "" while the models are not loaded.</summary>
    public string Device { get; private set; } = "";

    public static FacePreview Decode(string previewPath)
    {
        using var file = Image.NewFromFile(previewPath, access: Enums.Access.Sequential);
        var image = file;
        int width, height;
        byte[] rgb;
        try
        {
            if (image.HasAlpha())
            {
                var next = image.Flatten();
                if (!ReferenceEquals(image, file))
                    image.Dispose();
                image = next;
            }
            if (image.Bands == 1)
            {
                var next = image.Bandjoin(image, image);
                if (!ReferenceEquals(image, file))
                    image.Dispose();
                image = next;
            }
            width = image.Width;
            height = image.Height;
            rgb = image.WriteToMemory<byte>();
        }
        finally
        {
            if (!ReferenceEquals(image, file))
                image.Dispose();
        }

        var scale = Math.Min((double)DetectorSize / width, (double)DetectorSize / height);
        using var full = Image.NewFromMemory(rgb, width, height, 3, Enums.BandFormat.Uchar);
        using var small = full.Resize(scale);
        // NetVips properties are calls into native code: read them once, not in the loop.
        var stride = small.Width;
        var smallWidth = Math.Min(stride, DetectorSize);
        var smallHeight = Math.Min(small.Height, DetectorSize);
        var pixels = small.WriteToMemory<byte>();

        // Letterboxed at the top left; the padding is black, as in InsightFace.
        const int plane = DetectorSize * DetectorSize;
        var input = new float[3 * plane];
        Array.Fill(input, -127.5f / 128f);
        for (var y = 0; y < smallHeight; y++)
        {
            for (var x = 0; x < smallWidth; x++)
            {
                for (var c = 0; c < 3; c++)
                    input[c * plane + y * DetectorSize + x] = (pixels[(y * stride + x) * 3 + c] - 127.5f) / 128f;
            }
        }

        return new FacePreview(rgb, width, height, input, (float)scale);
    }

    public List<DetectedFace> Detect(FacePreview preview)
    {
        Load();
        var tensor = new DenseTensor<float>(preview.DetectorInput, [1, 3, DetectorSize, DetectorSize]);
        using var results = _detector!.Run([NamedOnnxValue.CreateFromTensor("input.1", tensor)]);
        // Outputs: scores, boxes and keypoints for strides 8, 16 and 32; two anchors per cell.
        var outputs = results.Select(r => r.AsTensor<float>().ToArray()).ToArray();
        var candidates = new List<(float Score, float[] Box, float[] Keypoints)>();
        for (var k = 0; k < Strides.Length; k++)
        {
            var stride = Strides[k];
            var scores = outputs[k];
            var boxes = outputs[k + 3];
            var keypoints = outputs[k + 6];
            var columns = DetectorSize / stride;
            for (var i = 0; i < scores.Length; i++)
            {
                if (scores[i] < DetectorThreshold)
                    continue;
                var cell = i / 2;
                float cx = cell % columns * stride, cy = cell / columns * stride;
                var box = new[]
                {
                    (cx - boxes[i * 4] * stride) / preview.Scale, (cy - boxes[i * 4 + 1] * stride) / preview.Scale,
                    (cx + boxes[i * 4 + 2] * stride) / preview.Scale, (cy + boxes[i * 4 + 3] * stride) / preview.Scale,
                };
                var points = new float[10];
                for (var p = 0; p < 5; p++)
                {
                    points[p * 2] = (cx + keypoints[i * 10 + p * 2] * stride) / preview.Scale;
                    points[p * 2 + 1] = (cy + keypoints[i * 10 + p * 2 + 1] * stride) / preview.Scale;
                }

                candidates.Add((scores[i], box, points));
            }
        }

        var kept = new List<(float Score, float[] Box, float[] Keypoints)>();
        foreach (var candidate in candidates.OrderByDescending(c => c.Score))
        {
            if (kept.All(k => Iou(k.Box, candidate.Box) <= NmsThreshold))
                kept.Add(candidate);
        }

        return kept.Select(k =>
        {
            var left = Math.Clamp(k.Box[0], 0, preview.Width);
            var top = Math.Clamp(k.Box[1], 0, preview.Height);
            var right = Math.Clamp(k.Box[2], 0, preview.Width);
            var bottom = Math.Clamp(k.Box[3], 0, preview.Height);
            return new DetectedFace
            {
                Score = k.Score,
                X = left / preview.Width,
                Y = top / preview.Height,
                W = (right - left) / preview.Width,
                H = (bottom - top) / preview.Height,
                Size = Math.Min(right - left, bottom - top),
                Keypoints = k.Keypoints,
            };
        }).ToList();
    }

    /// <summary>Normalized vectors of up to <see cref="RecognitionBatch"/> aligned faces (from <see cref="Align"/>).</summary>
    public float[][] Embed(IReadOnlyList<byte[]> alignedFaces)
    {
        if (alignedFaces.Count > RecognitionBatch)
            throw new ArgumentOutOfRangeException(nameof(alignedFaces), $"At most {RecognitionBatch} faces can be embedded at once.");
        Load();
        const int plane = FaceSize * FaceSize;
        var tensor = new DenseTensor<float>([RecognitionBatch, 3, FaceSize, FaceSize]);
        var span = tensor.Buffer.Span;
        for (var i = 0; i < alignedFaces.Count; i++)
        {
            var face = alignedFaces[i];
            for (var p = 0; p < plane; p++)
            {
                for (var c = 0; c < 3; c++)
                    span[i * 3 * plane + c * plane + p] = (face[p * 3 + c] - 127.5f) / 127.5f;
            }
        }

        using var results = _recognizer!.Run([NamedOnnxValue.CreateFromTensor("input.1", tensor)]);
        var output = results[0].AsTensor<float>().ToArray();
        return Enumerable.Range(0, alignedFaces.Count).Select(i =>
        {
            var vector = output.AsSpan(i * Dimensions, Dimensions).ToArray();
            var norm = TensorPrimitives.Norm(vector);
            if (norm > 0f && float.IsFinite(norm))
                TensorPrimitives.Divide(vector, norm, vector);
            return vector;
        }).ToArray();
    }

    /// <summary>The 112x112 RGB face: a least-squares similarity transform from the keypoints to ArcFace's template, sampled bilinearly.</summary>
    public static byte[] Align(FacePreview preview, float[] keypoints)
    {
        double msx = 0, msy = 0, mdx = 0, mdy = 0;
        for (var p = 0; p < 5; p++)
        {
            msx += keypoints[p * 2];
            msy += keypoints[p * 2 + 1];
            mdx += Template[p * 2];
            mdy += Template[p * 2 + 1];
        }

        msx /= 5;
        msy /= 5;
        mdx /= 5;
        mdy /= 5;
        double a = 0, b = 0, norm = 0;
        for (var p = 0; p < 5; p++)
        {
            double sx = keypoints[p * 2] - msx, sy = keypoints[p * 2 + 1] - msy;
            double dx = Template[p * 2] - mdx, dy = Template[p * 2 + 1] - mdy;
            a += sx * dx + sy * dy;
            b += sx * dy - sy * dx;
            norm += sx * sx + sy * sy;
        }

        // template = [c -s; s c] * keypoint + t; sample the preview through the inverse.
        var output = new byte[FaceSize * FaceSize * 3];
        if (norm <= 1e-12)
            return output;
        var c = a / norm;
        var s = b / norm;
        var tx = mdx - (c * msx - s * msy);
        var ty = mdy - (s * msx + c * msy);
        var det = c * c + s * s;
        if (det <= 1e-12)
            return output;
        int width = preview.Width, height = preview.Height;
        var rgb = preview.Rgb;
        for (var v = 0; v < FaceSize; v++)
        {
            for (var u = 0; u < FaceSize; u++)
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
                    var value = Sample(x0, y0, ch) * (1 - fx) * (1 - fy) + Sample(x0 + 1, y0, ch) * fx * (1 - fy)
                                + Sample(x0, y0 + 1, ch) * (1 - fx) * fy + Sample(x0 + 1, y0 + 1, ch) * fx * fy;
                    output[(v * FaceSize + u) * 3 + ch] = (byte)Math.Clamp(value + 0.5, 0, 255);
                }
            }
        }

        return output;

        double Sample(int x, int y, int channel) =>
            x < 0 || y < 0 || x >= width || y >= height ? 0 : rgb[(y * width + x) * 3 + channel];
    }

    private void Load()
    {
        if (_detector is not null)
            return;
        try
        {
            _detector = Open("detection.onnx", gpu: true);
            _recognizer = Open("recognition.onnx", gpu: true);
            Device = "DirectML";
        }
        catch (Exception ex)
        {
            Log.ZLogWarning($"DirectML is unavailable, detecting faces on the CPU: {ex.Message}");
            Unload();
            try
            {
                _detector = Open("detection.onnx", gpu: false);
                _recognizer = Open("recognition.onnx", gpu: false);
                Device = "CPU";
            }
            catch
            {
                Unload();
                throw;
            }
        }
    }

    private InferenceSession Open(string name, bool gpu)
    {
        using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        if (gpu)
        {
            // DirectML requires both.
            options.EnableMemoryPattern = false;
            options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            options.AppendExecutionProvider_DML(0);
        }

        return new InferenceSession(Path.Combine(_directory, name), options);
    }

    private static float Iou(float[] a, float[] b)
    {
        var w = Math.Max(0, Math.Min(a[2], b[2]) - Math.Max(a[0], b[0]));
        var h = Math.Max(0, Math.Min(a[3], b[3]) - Math.Max(a[1], b[1]));
        var intersection = w * h;
        var union = (a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - intersection;
        return union > 0f ? intersection / union : 0f;
    }

    /// <summary>Frees both models (and their video memory) until faces need detecting again.</summary>
    public void Unload()
    {
        _detector?.Dispose();
        _detector = null;
        _recognizer?.Dispose();
        _recognizer = null;
        Device = "";
    }

    public void Dispose() => Unload();
}
