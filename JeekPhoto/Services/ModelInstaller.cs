using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Core;
using JeekPhoto.Core.Content;
using JeekPhoto.Core.People;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;
using AppPaths = JeekPhoto.Core.AppPaths;

namespace JeekPhoto.Services;

/// <summary>
/// Installs the models that are not version-controlled by running the scripts in bin\Scripts
/// through uv. uv brings the Python version and packages each script declares, so the machine
/// needs no Python; uv itself is taken from PATH or downloaded once to a fixed per-user path.
/// </summary>
public sealed class ModelInstaller(AppPaths paths, PhotoServer server)
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ModelInstaller));

    /// <summary>Shared by all worktrees and deployments, like the MCP adapter.</summary>
    public static string UvPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JeekPhoto", "uv", "uv.exe");

    private sealed record Model(string Name, string Script, string Directory, Func<string, bool> IsInstalled);

    // Faces first: a few hundred MB, while Chinese-CLIP needs PyTorch and about 2 GB of downloads.
    private IEnumerable<Model> Models =>
    [
        new(Localizer.Get(LocKeys.Model_FaceName), "Faces.py", paths.FaceModelDirectory, FaceModel.IsInstalled),
        new(Localizer.Get(LocKeys.Model_ContentName), "ChineseClip.py", paths.ContentModelDirectory, ClipModel.IsInstalled),
    ];

    private readonly Lock _gate = new();
    private CancellationTokenSource? _cancellation;
    private volatile string _message = "";
    private volatile bool _running;

    public bool Running => _running;

    /// <summary>Progress while running, then the outcome; "" before the first run.</summary>
    public string Message => _message;

    /// <summary>Starts installing the missing models unless already running; returns at once.</summary>
    public bool Start()
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_running)
                return false;
            _running = true;
            _cancellation?.Dispose();
            _cancellation = cts = new CancellationTokenSource();
        }

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                _message = await InstallAsync(token);
            }
            catch (OperationCanceledException)
            {
                _message = Localizer.Get(LocKeys.Model_Cancelled);
            }
            catch (Exception ex)
            {
                Log.ZLogError(ex, $"Installing models failed");
                _message = Localizer.Get(LocKeys.Model_Failed, ex.Message);
            }
            finally
            {
                lock (_gate)
                {
                    _running = false;
                    if (ReferenceEquals(_cancellation, cts))
                        _cancellation = null;
                }
                cts.Dispose();
            }
        });
        return true;
    }

    public void Cancel()
    {
        lock (_gate)
            _cancellation?.Cancel();
    }

    private async Task<string> InstallAsync(CancellationToken token)
    {
        var missing = Models.Where(m => !m.IsInstalled(m.Directory)).ToList();
        if (missing.Count == 0)
            return Localizer.Get(LocKeys.Model_AlreadyInstalled);
        var uv = await FindOrDownloadUvAsync(token);
        foreach (var model in missing)
        {
            var error = await RunScriptAsync(uv, model, token);
            if (error is not null)
                return Localizer.Get(LocKeys.Model_SingleFailed, model.Name, error);
            server.ReloadModels();
        }

        return Localizer.Get(LocKeys.Model_Installed, string.Join(AppLocalization.ListSeparator, missing.Select(m => m.Name)));
    }

    private async Task<string> FindOrDownloadUvAsync(CancellationToken token)
    {
        var onPath = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir.Trim('"'), "uv.exe"))
            .FirstOrDefault(File.Exists);
        if (onPath is not null)
            return onPath;
        if (!File.Exists(UvPath))
        {
            _message = Localizer.Get(LocKeys.Model_DownloadingUv);
            await DownloadUvAsync(token);
        }

        return UvPath;
    }

    /// <summary>Downloads the standalone uv.exe from its GitHub release.</summary>
    public async Task DownloadUvAsync(CancellationToken token = default)
    {
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
        var url = $"https://github.com/astral-sh/uv/releases/latest/download/uv-{arch}-pc-windows-msvc.zip";
        Log.ZLogInformation($"Downloading {url}");
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        var bytes = await client.GetByteArrayAsync(url, token);
        using var zip = new ZipArchive(new MemoryStream(bytes));
        var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals("uv.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException(Localizer.Get(LocKeys.Model_UvMissingExe));
        Directory.CreateDirectory(Path.GetDirectoryName(UvPath)!);
        var partial = UvPath + ".partial";
        entry.ExtractToFile(partial, overwrite: true);
        File.Move(partial, UvPath, overwrite: true);
        Log.ZLogInformation($"Installed uv to {UvPath}");
    }

    /// <summary>
    /// Runs one script into a ".partial" directory and moves it into place only when it succeeds,
    /// so an interrupted install never leaves files the server would take for a model.
    /// </summary>
    private async Task<string?> RunScriptAsync(string uv, Model model, CancellationToken token)
    {
        _message = Localizer.Get(LocKeys.Model_PreparingPython, model.Name);
        var partial = model.Directory + ".partial";
        if (Directory.Exists(partial))
            Directory.Delete(partial, recursive: true);
        try
        {
            return await RunScriptAsync(uv, model, partial, token);
        }
        finally
        {
            // Left behind only when the script failed or was cancelled.
            if (Directory.Exists(partial))
            {
                try
                {
                    Directory.Delete(partial, recursive: true);
                }
                catch (IOException ex)
                {
                    Log.ZLogWarning($"Could not delete {partial}: {ex.Message}");
                }
            }
        }
    }

    private async Task<string?> RunScriptAsync(string uv, Model model, string partial, CancellationToken token)
    {
        var start = new ProcessStartInfo(uv)
        {
            WorkingDirectory = paths.AppDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "run", "--script", Path.Combine(paths.ScriptsDirectory, model.Script), partial })
            start.ArgumentList.Add(arg);
        start.Environment["PYTHONUNBUFFERED"] = "1";
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment["UV_NO_PROGRESS"] = "1";

        Log.ZLogInformation($"Running {uv} {string.Join(' ', start.ArgumentList)}");
        using var process = Process.Start(start) ?? throw new InvalidOperationException(Localizer.Get(LocKeys.Model_CannotStartUv));
        var tail = new Queue<string>();
        void OnLine(string line, bool complete)
        {
            _message = Localizer.Get(LocKeys.Model_LineProgress, model.Name, line);
            if (!complete)
                return;
            Log.ZLogInformation($"{model.Script}: {line}");
            lock (tail)
            {
                tail.Enqueue(line);
                if (tail.Count > 5)
                    tail.Dequeue();
            }
        }

        var pumps = Task.WhenAll(PumpAsync(process.StandardOutput, OnLine), PumpAsync(process.StandardError, OnLine));
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            process.WaitForExit(TimeSpan.FromSeconds(10));
            try { await pumps.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            throw;
        }

        await pumps;
        if (process.ExitCode != 0)
        {
            Log.ZLogWarning($"{model.Script} exited with {process.ExitCode}");
            lock (tail)
                return tail.Count > 0 ? tail.Last() : Localizer.Get(LocKeys.Model_ExitCode, process.ExitCode);
        }

        if (!model.IsInstalled(partial))
            return Localizer.Get(LocKeys.Model_NoOutput);
        if (Directory.Exists(model.Directory))
            Directory.Delete(model.Directory, recursive: true);
        Directory.Move(partial, model.Directory);
        Log.ZLogInformation($"Installed {model.Script} to {model.Directory}");
        return null;
    }

    /// <summary>
    /// Splits output on '\r' too: download progress bars rewrite one line with '\r', and each
    /// rewrite is shown as progress (complete is false) but not logged.
    /// </summary>
    private static async Task PumpAsync(StreamReader reader, Action<string, bool> onLine)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        var afterReturn = false;
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                switch (buffer[i])
                {
                    case '\n':
                        Emit(true);
                        line.Clear();
                        afterReturn = false;
                        break;
                    case '\r':
                        Emit(false);
                        afterReturn = true;
                        break;
                    case var c:
                        if (afterReturn)
                            line.Clear();
                        afterReturn = false;
                        line.Append(c);
                        break;
                }
            }
        }

        Emit(true);

        void Emit(bool complete)
        {
            if (line.ToString().Trim() is { Length: > 0 } text)
                onLine(text, complete);
        }
    }
}
