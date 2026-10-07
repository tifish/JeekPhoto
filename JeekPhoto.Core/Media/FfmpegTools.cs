namespace JeekPhoto.Core;

/// <summary>Locates ffmpeg and ffprobe: next to the app first, then on PATH.</summary>
public sealed class FfmpegTools
{
    public FfmpegTools(string appDirectory)
    {
        FfmpegPath = Find("ffmpeg.exe", appDirectory);
        FfprobePath = Find("ffprobe.exe", appDirectory);
    }

    public string? FfmpegPath { get; }

    public string? FfprobePath { get; }

    private static string? Find(string fileName, string appDirectory)
    {
        foreach (var candidate in new[] { Path.Combine(appDirectory, "ffmpeg", fileName), Path.Combine(appDirectory, fileName) })
        {
            if (File.Exists(candidate))
                return candidate;
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException)
            {
            }
        }

        return null;
    }
}
