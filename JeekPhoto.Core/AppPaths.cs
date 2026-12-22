namespace JeekPhoto.Core;

/// <summary>
/// Files that belong to one deployment. Everything lives next to the executable, so a Debug
/// build in a worktree's bin\ never shares state with another worktree or the installed copy.
/// </summary>
public sealed class AppPaths(string appDirectory)
{
    public string AppDirectory { get; } = Path.GetFullPath(appDirectory);

    /// <summary>State that cannot be rebuilt: settings, server certificate, paired devices.</summary>
    public string DataDirectory => Path.Combine(AppDirectory, "Data");

    public string SettingsFile => Path.Combine(DataDirectory, "Settings.json");

    public string CertificateFile => Path.Combine(DataDirectory, "Server.pfx");

    public string DevicesFile => Path.Combine(DataDirectory, "Devices.json");

    /// <summary>Decentralized peer-to-peer mesh identity, DPAPI-protected mesh keys, peer directory, and revocations.</summary>
    public string MeshFile => Path.Combine(DataDirectory, "Mesh.json");

    /// <summary>LWW metadata journal timestamps for peer-to-peer Favorites and People mesh sync.</summary>
    public string MeshJournalFile => Path.Combine(DataDirectory, "MeshJournal.json");

    /// <summary>Hashes and expiry times of the app download links.</summary>
    public string DownloadLinksFile => Path.Combine(DataDirectory, "DownloadLinks.json");

    /// <summary>Favorite items by path relative to the photo root; outlives the index in the cache.</summary>
    public string FavoritesFile => Path.Combine(DataDirectory, "Favorites.json");

    public string DefaultCacheDirectory => Path.Combine(AppDirectory, "Cache");

    /// <summary>Named people and their faces by path; outlives the index in the cache.</summary>
    public string PeopleFile => Path.Combine(DataDirectory, "People.json");

    /// <summary>Persisted last-sync summaries per paired device.</summary>
    public string SyncStateFile => Path.Combine(DataDirectory, "SyncState.json");

    /// <summary>Persisted per-folder sync revision and delta caches so PC restarts keep incremental sync state.</summary>
    public string SyncIndexDirectory => Path.Combine(DataDirectory, "SyncIndex");

    /// <summary>Persisted revision and delta cache for peer-to-peer PhotoRoot directory sync.</summary>
    public string RootSyncIndexDirectory => Path.Combine(DataDirectory, "RootSyncIndex");

    /// <summary>Persisted per-peer sync baselines for peer-to-peer PhotoRoot file sync.</summary>
    public string MeshRootBaselinesFile => Path.Combine(DataDirectory, "MeshRootBaselines.json");

    /// <summary>Persisted per-peer sync baselines for peer-to-peer shared phone directory sync.</summary>
    public string MeshPhoneBaselinesFile => Path.Combine(DataDirectory, "MeshPhoneBaselines.json");

    /// <summary>Face models downloaded by Scripts\Faces.py; not version-controlled (non-commercial license).</summary>
    public string FaceModelDirectory => Path.Combine(AppDirectory, "Models", "Faces");

    /// <summary>Content search model exported by Scripts\ChineseClip.py; not version-controlled.</summary>
    public string ContentModelDirectory => Path.Combine(AppDirectory, "Models", "ChineseClip");

    /// <summary>Python scripts that download and prepare the models, run through uv.</summary>
    public string ScriptsDirectory => Path.Combine(AppDirectory, "Scripts");

    /// <summary>The Android release APK offered to phones for self-update (put there by Build.cmd).</summary>
    public string AndroidDirectory => Path.Combine(AppDirectory, "Android");

    /// <summary>The standalone PC client offered to other computers (Build.cmd fills it).</summary>
    public string WindowsDirectory => Path.Combine(AppDirectory, "Windows");

    /// <summary>Index database and generated images; everything here can be rebuilt.</summary>
    public string ResolveCacheDirectory(ServerSettings settings) =>
        string.IsNullOrWhiteSpace(settings.CacheDirectory)
            ? DefaultCacheDirectory
            : Path.GetFullPath(settings.CacheDirectory);
}
