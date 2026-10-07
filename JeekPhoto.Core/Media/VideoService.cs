using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Dapper;
using JeekPhoto.Core.Imaging;
using JeekPhoto.Core.Library;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekPhoto.Core.Media;

public enum VideoPlan
{
    /// <summary>Phones play the file as is.</summary>
    Direct,

    /// <summary>Copy the video stream, convert the audio to AAC (PCM or AC3 audio, MPEG-TS or AVI container).</summary>
    Remux,

    /// <summary>Re-encode to H.264 (MJPEG camera clips, interlaced AVCHD).</summary>
    Transcode,
}

public sealed record VideoState(string Status, double Progress);

/// <summary>
/// Makes every video playable on Android: files phones decode are streamed directly; the rest
/// are converted once with ffmpeg into the cache, in the background and on demand.
/// </summary>
public sealed class VideoService : IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(VideoService));

    private static readonly HashSet<string> PlayableVideo = ["h264", "hevc", "mpeg4", "av1", "vp9"];
    private static readonly HashSet<string> PlayableAudio = ["aac", "mp3", "opus", "vorbis", "amr_nb", "amr_wb", "flac"];

    private readonly PhotoLibrary _library;
    private readonly FfmpegTools _ffmpeg;
    private readonly IWorkloadGovernor _governor;
    private readonly ConcurrentDictionary<long, double> _progress = new();
    private readonly ConcurrentDictionary<long, string> _failed = new();
    private readonly ConcurrentQueue<long> _urgent = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly CancellationTokenSource _stop = new();
    private Task _worker = Task.CompletedTask;

    public VideoService(string cacheDirectory, PhotoLibrary library, FfmpegTools ffmpeg, IWorkloadGovernor governor)
    {
        Root = Path.Combine(cacheDirectory, "Videos");
        _library = library;
        _ffmpeg = ffmpeg;
        _governor = governor;
        library.Changed += Wake;
        library.MediaRemoved += DeleteConverted;
    }

    public string Root { get; }

    public bool Paused { get; set; }

    public void Start() => _worker = Task.Run(() => LoopAsync(_stop.Token));

    public void Wake() => _wake.Release();

    public string PathOf(long id) => Path.Combine(Root, (id % 1000).ToString("D3"), $"{id}.mp4");

    public static VideoPlan PlanFor(MediaRecord media)
    {
        var videoOk = media.VideoCodec is { } video && PlayableVideo.Contains(video);
        var audioOk = media.AudioCodec is null || PlayableAudio.Contains(media.AudioCodec);
        var containerOk = media.MediaFormat is MediaFormat.Mp4 or MediaFormat.Mov;
        if (!videoOk || media.MediaFormat == MediaFormat.Mts)
            return VideoPlan.Transcode;
        return containerOk && audioOk ? VideoPlan.Direct : VideoPlan.Remux;
    }

    /// <summary>Whether a converted file exists for the current version of the item.</summary>
    public bool IsReady(MediaRecord media)
    {
        var path = PathOf(media.Id);
        return File.Exists(path) && File.GetLastWriteTimeUtc(path).Ticks >= media.Mtime;
    }

    /// <summary>Puts an item at the front of the conversion queue and reports where it stands.</summary>
    public VideoState Request(MediaRecord media)
    {
        if (_failed.TryGetValue(media.Id, out var error))
            return new VideoState("failed: " + error, 0);
        if (!_progress.ContainsKey(media.Id))
        {
            _urgent.Enqueue(media.Id);
            Wake();
        }

        return new VideoState("converting", _progress.GetValueOrDefault(media.Id));
    }

    public int CountPending()
    {
        using var connection = _library.Database.Open();
        return connection.Query<MediaRecord>($"SELECT {MediaRecord.Columns} FROM media WHERE kind = 1 AND width > 0")
            .Count(m => PlanFor(m) != VideoPlan.Direct && !IsReady(m) && !_failed.ContainsKey(m.Id));
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var next = NextItem(includeBackground: !Paused && _governor.AllowedParallelism(1) > 0);
                if (next is null)
                {
                    await _wake.WaitAsync(TimeSpan.FromMinutes(5), cancellationToken);
                    continue;
                }

                await ConvertAsync(next, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.ZLogError(ex, $"Video conversion loop failed");
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }

    private MediaRecord? NextItem(bool includeBackground)
    {
        while (_urgent.TryDequeue(out var id))
        {
            if (_library.GetMediaRecord(id) is { } media && PlanFor(media) != VideoPlan.Direct && !IsReady(media) && !_failed.ContainsKey(id))
                return media;
        }

        if (!includeBackground)
            return null;
        using var connection = _library.Database.Open();
        return connection.Query<MediaRecord>($"SELECT {MediaRecord.Columns} FROM media WHERE kind = 1 AND width > 0 ORDER BY taken_at DESC")
            .FirstOrDefault(m => PlanFor(m) != VideoPlan.Direct && !IsReady(m) && !_failed.ContainsKey(m.Id));
    }

    private async Task ConvertAsync(MediaRecord media, CancellationToken cancellationToken)
    {
        if (_ffmpeg.FfmpegPath is not { } ffmpeg)
        {
            _failed[media.Id] = "ffmpeg not found";
            return;
        }

        var output = PathOf(media.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temp = output + ".tmp.mp4";
        var plan = PlanFor(media);
        var start = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in Arguments(plan, media, _library.ToFullPath(media.RelPath), temp))
            start.ArgumentList.Add(argument);

        var watch = Stopwatch.StartNew();
        _progress[media.Id] = 0;
        using var process = Process.Start(start)!;
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (InvalidOperationException)
        {
        }

        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros)
                    && media.DurationMs > 0)
                {
                    _progress[media.Id] = Math.Clamp(micros / 1000.0 / media.DurationMs, 0, 1);
                }
            }

            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            File.Delete(temp);
            throw;
        }
        finally
        {
            _progress.TryRemove(media.Id, out _);
        }

        if (process.ExitCode != 0 || !File.Exists(temp))
        {
            var message = (await errors).Trim();
            _failed[media.Id] = message.Length > 300 ? message[^300..] : message;
            Log.ZLogWarning($"Could not convert {media.RelPath} ({plan}): {_failed[media.Id]}");
            File.Delete(temp);
            return;
        }

        File.Move(temp, output, overwrite: true);
        Log.ZLogInformation($"Converted {media.RelPath} ({plan}) in {watch.Elapsed.TotalSeconds:F0} s");
    }

    private static IEnumerable<string> Arguments(VideoPlan plan, MediaRecord media, string input, string output)
    {
        string[] head = ["-hide_banner", "-nostats", "-loglevel", "error", "-y", "-progress", "pipe:1", "-i", input];
        var video = plan == VideoPlan.Remux
            ? new[] { "-c:v", "copy" }
            : media.MediaFormat == MediaFormat.Mts
                // AVCHD camcorders record interlaced; phones show combing unless it is removed.
                ? new[] { "-vf", "yadif=deint=interlaced", "-c:v", "libx264", "-preset", "veryfast", "-crf", "22", "-pix_fmt", "yuv420p" }
                : new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "22", "-pix_fmt", "yuv420p" };
        string[] audio = media.AudioCodec is null ? ["-an"] : ["-c:a", "aac", "-b:a", "160k"];
        string[] tail = ["-map", "0:v:0", "-map", "0:a:0?", "-movflags", "+faststart", output];
        return head.Concat(video).Concat(audio).Concat(tail);
    }

    private void DeleteConverted(IReadOnlyCollection<long> ids)
    {
        foreach (var id in ids)
        {
            try
            {
                File.Delete(PathOf(id));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public void Dispose()
    {
        _library.Changed -= Wake;
        _library.MediaRemoved -= DeleteConverted;
        _stop.Cancel();
        try
        {
            _worker.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }
    }
}
