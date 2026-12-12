using System.Numerics.Tensors;
using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using NetVips;
using ZLogger;

namespace JeekPhoto.Core.Content;

/// <summary>
/// Chinese-CLIP ViT-L/14@336 exported by bin\Scripts\ChineseClip.py: images and text map to
/// normalized 768-dimensional vectors whose dot product is their similarity. The image encoder
/// runs on the GPU through DirectML (falling back to the CPU); the text encoder runs on the CPU.
/// </summary>
public sealed class ClipModel : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ClipModel));

    public const int Dimensions = 768;
    private const int ImageSize = 336;
    private const int MaxTokens = 52;
    private static readonly float[] Mean = [0.48145466f, 0.4578275f, 0.40821073f];
    private static readonly float[] Std = [0.26862954f, 0.26130258f, 0.27577711f];

    private readonly string _directory;
    private readonly Lock _textLock = new();
    private BertTokenizer? _tokenizer;
    private InferenceSession? _text;
    private InferenceSession? _visual;

    public ClipModel(string directory) => _directory = directory;

    public static bool IsInstalled(string directory) =>
        File.Exists(Path.Combine(directory, "visual.onnx")) && File.Exists(Path.Combine(directory, "textual.onnx")) && File.Exists(Path.Combine(directory, "vocab.txt"));

    /// <summary>Where the image encoder runs: "DirectML", "CPU", or "" while it is not loaded.</summary>
    public string ImageDevice { get; private set; } = "";

    /// <summary>When the text encoder was last used; it is unloaded after a while.</summary>
    public DateTime TextLastUsed { get; private set; }

    public bool TextLoaded => _text is not null;

    /// <summary>Thumbnail pixels squashed to the model's square input (as in training, no crop), normalized CHW.</summary>
    public static float[] Preprocess(string thumbnailPath)
    {
        using var thumb = Image.Thumbnail(thumbnailPath, ImageSize, height: ImageSize, size: Enums.Size.Force);
        var image = thumb;
        try
        {
            if (image.HasAlpha())
            {
                var next = image.Flatten(background: [255, 255, 255]);
                if (!ReferenceEquals(image, thumb))
                    image.Dispose();
                image = next;
            }
            if (image.Bands == 1)
            {
                var next = image.Bandjoin(image, image);
                if (!ReferenceEquals(image, thumb))
                    image.Dispose();
                image = next;
            }
            var bytes = image.WriteToMemory<byte>();

            const int plane = ImageSize * ImageSize;
            var pixels = new float[3 * plane];
            for (var i = 0; i < plane; i++)
            {
                for (var c = 0; c < 3; c++)
                    pixels[c * plane + i] = (bytes[i * 3 + c] / 255f - Mean[c]) / Std[c];
            }

            return pixels;
        }
        finally
        {
            if (!ReferenceEquals(image, thumb))
                image.Dispose();
        }
    }

    /// <summary>Vectors of preprocessed images; loads the image encoder on first use.</summary>
    public float[][] EncodeImages(IReadOnlyList<float[]> images)
    {
        _visual ??= OpenVisual();
        const int plane = 3 * ImageSize * ImageSize;
        var tensor = new DenseTensor<float>([images.Count, 3, ImageSize, ImageSize]);
        for (var i = 0; i < images.Count; i++)
            images[i].CopyTo(tensor.Buffer.Span.Slice(i * plane, plane));
        using var results = _visual.Run([NamedOnnxValue.CreateFromTensor("pixel_values", tensor)]);
        var output = results[0].AsTensor<float>().ToArray();
        return Enumerable.Range(0, images.Count).Select(i => Normalize(output.AsSpan(i * Dimensions, Dimensions))).ToArray();
    }

    /// <summary>Frees the image encoder (and its video memory) until it is needed again.</summary>
    public void UnloadImages()
    {
        _visual?.Dispose();
        _visual = null;
        ImageDevice = "";
    }

    public float[] EncodeText(string text)
    {
        lock (_textLock)
        {
            _tokenizer ??= BertTokenizer.Create(Path.Combine(_directory, "vocab.txt"), new BertOptions { LowerCaseBeforeTokenization = true });
            if (_text is null)
            {
                using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
                _text = new InferenceSession(Path.Combine(_directory, "textual.onnx"), options);
            }
            TextLastUsed = DateTime.UtcNow;

            var ids = _tokenizer.EncodeToIds(text, addSpecialTokens: true).Select(i => (long)i).ToList();
            if (ids.Count > MaxTokens)
                ids = [.. ids.Take(MaxTokens - 1), _tokenizer.SeparatorTokenId];
            var mask = ids.Select(_ => 1L).ToArray();
            using var results = _text.Run([
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids.ToArray(), [1, ids.Count])),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, [1, mask.Length])),
            ]);
            return Normalize(results[0].AsTensor<float>().ToArray());
        }
    }

    /// <summary>Frees the text encoder; the next search loads it again.</summary>
    public void UnloadText()
    {
        lock (_textLock)
        {
            _text?.Dispose();
            _text = null;
        }
    }

    private InferenceSession OpenVisual()
    {
        var path = Path.Combine(_directory, "visual.onnx");
        try
        {
            using var options = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                // DirectML requires both.
                EnableMemoryPattern = false,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            };
            options.AppendExecutionProvider_DML(0);
            var session = new InferenceSession(path, options);
            ImageDevice = "DirectML";
            return session;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning($"DirectML is unavailable, recognizing images on the CPU: {ex.Message}");
            using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
            var session = new InferenceSession(path, options);
            ImageDevice = "CPU";
            return session;
        }
    }

    private static float[] Normalize(ReadOnlySpan<float> vector)
    {
        var result = vector.ToArray();
        var norm = TensorPrimitives.Norm(result);
        if (norm > 0f && float.IsFinite(norm))
            TensorPrimitives.Divide(result, norm, result);
        return result;
    }

    public void Dispose()
    {
        UnloadImages();
        UnloadText();
    }
}
