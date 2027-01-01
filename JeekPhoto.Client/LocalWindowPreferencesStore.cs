using JeekTools;

namespace JeekPhoto.Client;

/// <summary>
/// Machine-local window preferences stored under <c>%LocalAppData%\&lt;App&gt;\Config\settings.json</c>.
/// Used by standalone <c>JeekPhotoViewer</c>, which does not reference <c>JeekPhoto.Core</c>.
/// </summary>
public sealed class LocalWindowPreferences
{
    /// <summary>Whether the photo browser window was last maximized.</summary>
    public bool BrowserWindowMaximized { get; set; }
}

/// <summary>
/// Persists machine-local window preferences using cross-process locking, three-way merge,
/// and atomic file replacement.
/// </summary>
public sealed class LocalWindowPreferencesStore
{
    private readonly Lock _gate = new();
    private readonly string _settingsPath;
    private LocalWindowPreferences _current;
    private LocalWindowPreferences _baseline;

    public LocalWindowPreferencesStore(string settingsPath)
    {
        _settingsPath = settingsPath;
        JsonSettingsFile.TryLoad(settingsPath, ClientJsonContext.Default.LocalWindowPreferences, out LocalWindowPreferences loaded);
        _current = loaded;
        _baseline = Clone(loaded);
    }

    public string SettingsPath => _settingsPath;

    public bool BrowserWindowMaximized
    {
        get
        {
            lock (_gate)
                return _current.BrowserWindowMaximized;
        }
    }

    public void SetBrowserWindowMaximized(bool maximized) => Update(p => p.BrowserWindowMaximized = maximized);

    public LocalWindowPreferences Update(Action<LocalWindowPreferences> mutate)
    {
        lock (_gate)
        {
            var candidate = Clone(_current);
            mutate(candidate);
            if (candidate.BrowserWindowMaximized == _current.BrowserWindowMaximized && File.Exists(_settingsPath))
                return Clone(_current);

            var dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            if (JsonSettingsFile.TryMergeAndWrite(
                _settingsPath,
                _baseline,
                candidate,
                static _ => { },
                forceAllLocal: false,
                ClientJsonContext.Default.LocalWindowPreferences,
                out var merged))
            {
                _current = merged;
                _baseline = Clone(merged);
            }
            else
            {
                _current = candidate;
            }

            return Clone(_current);
        }
    }

    private static LocalWindowPreferences Clone(LocalWindowPreferences value) =>
        JsonSettingsFile.Clone(value, ClientJsonContext.Default.LocalWindowPreferences);
}
