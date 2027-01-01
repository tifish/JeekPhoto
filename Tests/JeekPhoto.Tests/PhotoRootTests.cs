using JeekPhoto.Client;
using JeekPhoto.Core;
using JeekPhoto.Core.Api;
using JeekPhoto.Core.Library;
using JeekPhoto.Services;
using JeekPhoto.ViewModels;
using Microsoft.Data.Sqlite;

namespace JeekPhoto.Tests;

public sealed class PhotoRootTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("JeekPhotoRoot_");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Delete(recursive: true);
    }

    private AppHost OpenHost(AppPaths paths)
    {
        AppLocalization.EnsureInitialized();
        return new AppHost(paths, new AppPreferencesStore(
            Path.Combine(_temp.FullName, "Local"), Path.Combine(_temp.FullName, "Roaming"), paths.AppDirectory, paths));
    }

    [Fact]
    public async Task Failed_clear_restores_the_root_and_shows_an_error_then_allows_retry()
    {
        var paths = new AppPaths(_temp.FullName);
        var root = Path.Combine(_temp.FullName, "library");
        new ServerSettings { PhotoRoot = root, ServerEnabled = false }.Save(paths);
        var host = OpenHost(paths);
        try
        {
            using var vm = new MainWindowViewModel(host);
            using (File.OpenRead(paths.SettingsFile)) // Block atomic replacement on Windows.
                await vm.ClearPhotoRootCommand.ExecuteAsync(null);
            Assert.NotEmpty(vm.PhotoRootMessage);
            Assert.True(vm.PhotoRootMessageIsError);
            Assert.Equal(root, vm.PhotoRoot);
            Assert.Equal(root, ServerSettings.Load(paths).PhotoRoot);

            await Task.WhenAll(vm.ClearPhotoRootCommand.ExecuteAsync(null),
                host.UpdateSettingsAsync(s => s.PhoneSyncEnabled = false));
            Assert.False(vm.PhotoRootMessageIsError);
            Assert.NotEmpty(vm.PhotoRootMessage);
            var saved = ServerSettings.Load(paths);
            Assert.Empty(saved.PhotoRoot);
            Assert.False(saved.PhoneSyncEnabled);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Clear_button_persists_only_the_root_across_reopen_roaming_reload_and_restart()
    {
        var paths = new AppPaths(_temp.FullName);
        Assert.Equal(@"D:\Photo", ServerSettings.Load(paths).PhotoRoot);
        var root = Path.Combine(_temp.FullName, "library");
        var phone = Path.Combine(_temp.FullName, "phone");
        new ServerSettings
        {
            PhotoRoot = root,
            ServerEnabled = false,
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "dev1", PhotosDirectory = phone }],
        }.Save(paths);
        var host = OpenHost(paths);
        try
        {
            host.Server.Devices.AddOrAuthorize("dev1", "Pixel 10", role: "phone");
            using (var vm = new MainWindowViewModel(host))
            {
                Assert.Equal(root, vm.PhotoRoot);
                vm.Port = "invalid";
                vm.PhoneSyncDeviceFolders[0].PhotosDirectory = "unsaved";
                await vm.ClearPhotoRootCommand.ExecuteAsync(null);
                Assert.False(vm.PhotoRootMessageIsError);
                Assert.Empty(vm.PhotoRoot);
                Assert.Equal("unsaved", vm.PhoneSyncDeviceFolders[0].PhotosDirectory);
            }
            using var reopened = new MainWindowViewModel(host);
            Assert.Empty(reopened.PhotoRoot);
            Assert.Equal(phone, reopened.PhoneSyncDeviceFolders[0].PhotosDirectory);
            Assert.Empty(ServerSettings.Load(paths).PhotoRoot);

            var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Server.SettingsChanged += () => applied.TrySetResult();
            File.WriteAllText(host.Preferences.ActiveRoamingSettingsPath, """{"Theme":"dark"}""");
            Assert.True(host.Preferences.ReloadRoamingIfChanged());
            await applied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("dark", host.Server.Settings.Theme);
            Assert.Empty(host.Server.Settings.PhotoRoot);
        }
        finally
        {
            await host.StopAsync();
        }

        var restarted = OpenHost(paths);
        try
        {
            await restarted.Server.StartAsync();
            using var vm = new MainWindowViewModel(restarted);
            Assert.Empty(vm.PhotoRoot);
            Assert.False(vm.HasPhotoRoot);
            Assert.True(vm.PhoneSyncEnabled);
            Assert.Equal(phone, restarted.Server.Settings.ResolvePhoneSyncDirectory("dev1", SyncCategory.Photos));
            Assert.Empty(restarted.Server.Settings.ResolvePhoneSyncDirectory("dev1", SyncCategory.Screenshots));
            Assert.False(restarted.Server.IsPhotoRootConfigured);
            Assert.False(Directory.Exists(root));
        }
        finally
        {
            await restarted.StopAsync();
        }
    }

    [Fact]
    public async Task Startup_and_settings_switch_create_and_index_missing_roots()
    {
        var paths = new AppPaths(_temp.FullName);
        var first = Path.Combine(_temp.FullName, "first", "library");
        var settings = new ServerSettings { PhotoRoot = first, ServerEnabled = false };
        await using var server = new PhotoServer(paths, settings, 0);
        await server.StartAsync();
        Assert.True(Directory.Exists(first));
        await server.RescanAsync();
        Assert.Null(server.Library!.State.LastError);
        Assert.True(server.GetStatus().PhotoRootConfigured);

        var next = settings.Clone();
        next.PhotoRoot = Path.Combine(_temp.FullName, "second", "library");
        await server.ApplySettingsAsync(next);
        await server.RescanAsync();
        Assert.True(Directory.Exists(next.PhotoRoot));
        Assert.Equal(next.PhotoRoot, ServerSettings.Load(paths).PhotoRoot);
        Assert.Equal(next.PhotoRoot, server.Library!.Root);
        Assert.Null(server.Library.State.LastError);
        Assert.False(Directory.Exists(ServerSettings.GetDefaultPhonePhotosDirectory(next.PhotoRoot)));
    }

    [Fact]
    public async Task Applying_and_committing_photo_root_saves_immediately_without_clobbering_other_drafts()
    {
        var paths = new AppPaths(_temp.FullName);
        var initial = Path.Combine(_temp.FullName, "initial");
        var picked = Path.Combine(_temp.FullName, "picked");
        var typed = Path.Combine(_temp.FullName, "typed");
        var phone = Path.Combine(_temp.FullName, "phone");
        new ServerSettings
        {
            PhotoRoot = initial,
            ServerEnabled = false,
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "dev1", PhotosDirectory = phone }],
        }.Save(paths);

        var host = OpenHost(paths);
        try
        {
            host.Server.Devices.AddOrAuthorize("dev1", "Pixel 10", role: "phone");
            using (var vm = new MainWindowViewModel(host))
            {
                vm.Port = "invalid";
                vm.PhoneSyncDeviceFolders[0].PhotosDirectory = "unsaved";

                // Folder picker selection persists immediately without saving unrelated drafts.
                await vm.ApplyPhotoRootAsync(picked);
                Assert.False(vm.PhotoRootMessageIsError);
                Assert.NotEmpty(vm.PhotoRootMessage);
                Assert.Equal(picked, vm.PhotoRoot);
                Assert.Equal(picked, ServerSettings.Load(paths).PhotoRoot);
                Assert.Equal(0, ServerSettings.Load(paths).Port);
                Assert.Equal("unsaved", vm.PhoneSyncDeviceFolders[0].PhotosDirectory);
                Assert.Equal(phone, ServerSettings.Load(paths).ResolvePhoneSyncDirectory("dev1", SyncCategory.Photos));

                // Manual invalid edit reports an error and keeps the previous persisted root.
                await vm.CommitPhotoRootAsync("relative");
                Assert.True(vm.PhotoRootMessageIsError);
                Assert.NotEmpty(vm.PhotoRootMessage);
                Assert.Equal("relative", vm.PhotoRoot);
                Assert.Equal(picked, ServerSettings.Load(paths).PhotoRoot);

                // Manual valid edit (with trailing separator) normalizes and saves immediately.
                await vm.CommitPhotoRootAsync(typed + Path.DirectorySeparatorChar);
                Assert.False(vm.PhotoRootMessageIsError);
                Assert.NotEmpty(vm.PhotoRootMessage);
                Assert.Equal(typed, vm.PhotoRoot);
                Assert.Equal(typed, ServerSettings.Load(paths).PhotoRoot);
                Assert.True(Directory.Exists(typed));

                // Commit unchanged path is a no-op and does not overwrite a cleared message.
                vm.PhotoRootMessage = "";
                await vm.CommitPhotoRootAsync(typed);
                Assert.Empty(vm.PhotoRootMessage);

                // Failed pick rolls back to the saved root and shows an error.
                var blocked = Path.Combine(_temp.FullName, "blocked");
                File.WriteAllText(blocked, "not a dir");
                await vm.ApplyPhotoRootAsync(blocked);
                Assert.True(vm.PhotoRootMessageIsError);
                Assert.NotEmpty(vm.PhotoRootMessage);
                Assert.Equal(typed, vm.PhotoRoot);
                Assert.Equal(typed, ServerSettings.Load(paths).PhotoRoot);

                // Failed manual commit keeps the draft so the user can fix it without losing input.
                await vm.CommitPhotoRootAsync(blocked);
                Assert.True(vm.PhotoRootMessageIsError);
                Assert.NotEmpty(vm.PhotoRootMessage);
                Assert.Equal(blocked, vm.PhotoRoot);
                Assert.Equal(typed, ServerSettings.Load(paths).PhotoRoot);

                // Clearing manually persists empty string.
                await vm.CommitPhotoRootAsync("");
                Assert.False(vm.PhotoRootMessageIsError);
                Assert.Empty(vm.PhotoRoot);
                Assert.Empty(ServerSettings.Load(paths).PhotoRoot);
            }

            // Reopening the ViewModel sees the persisted empty root, then setting a valid root survives restart.
            using (var reopened = new MainWindowViewModel(host))
            {
                Assert.Empty(reopened.PhotoRoot);
                await reopened.CommitPhotoRootAsync(picked);
                Assert.Equal(picked, ServerSettings.Load(paths).PhotoRoot);
            }
        }
        finally
        {
            await host.StopAsync();
        }

        var restarted = OpenHost(paths);
        try
        {
            await restarted.Server.StartAsync();
            using var vm = new MainWindowViewModel(restarted);
            Assert.Equal(picked, vm.PhotoRoot);
            Assert.True(vm.HasPhotoRoot);
            Assert.Equal(phone, restarted.Server.Settings.ResolvePhoneSyncDirectory("dev1", SyncCategory.Photos));
        }
        finally
        {
            await restarted.StopAsync();
        }
    }

    [Fact]
    public async Task Failed_startup_reports_the_problem_and_allows_repairing_the_same_path()
    {
        var root = Path.Combine(_temp.FullName, "blocked");
        File.WriteAllText(root, "existing");
        var settings = new ServerSettings { PhotoRoot = root, ServerEnabled = false };
        await using var server = new PhotoServer(new AppPaths(_temp.FullName), settings, 0);
        await server.StartAsync();
        await server.RescanAsync();
        Assert.False(server.IsPhotoRootConfigured);
        Assert.Contains(root, server.Library!.State.LastError);
        File.Delete(root);
        await server.ApplySettingsAsync(settings);
        await server.RescanAsync();
        Assert.True(server.IsPhotoRootConfigured);
        Assert.Null(server.Library!.State.LastError);
    }

    [Fact]
    public async Task Invalid_root_or_creation_failure_keeps_current_settings_and_library()
    {
        var paths = new AppPaths(_temp.FullName);
        var settings = new ServerSettings { PhotoRoot = Path.Combine(_temp.FullName, "library"), ServerEnabled = false };
        settings.Save(paths);
        await using var server = new PhotoServer(paths, settings, 0);
        await server.StartAsync();
        var library = server.Library;
        var next = settings.Clone();
        foreach (var invalid in new[] { ".", @"D:relative", "relative", Path.Combine(_temp.FullName, "bad*name"), @"C:\NUL" })
        {
            next.PhotoRoot = invalid;
            await Assert.ThrowsAsync<ArgumentException>(() => server.ApplySettingsAsync(next));
            Assert.Empty(ServerSettings.GetDefaultPhonePhotosDirectory(next.PhotoRoot));
            Assert.Throws<DirectoryNotFoundException>(() => PhotoImporter.ResolvePathInsideRoot(invalid, "2026"));
        }

        next.PhotoRoot = Path.Combine(_temp.FullName, "file");
        File.WriteAllText(next.PhotoRoot, "existing");
        await Assert.ThrowsAnyAsync<IOException>(() => server.ApplySettingsAsync(next));
        Assert.Equal("existing", File.ReadAllText(next.PhotoRoot));
        Assert.Same(library, server.Library);
        Assert.Equal(settings.PhotoRoot, server.Settings.PhotoRoot);
        Assert.Equal(settings.PhotoRoot, ServerSettings.Load(paths).PhotoRoot);
    }

#if DEBUG
    [Fact]
    public async Task Saving_from_a_window_opened_before_a_test_override_keeps_the_cache_isolated()
    {
        var paths = new AppPaths(_temp.FullName);
        var settings = new ServerSettings { PhotoRoot = Path.Combine(_temp.FullName, "original"), ServerEnabled = false };
        settings.Save(paths);
        await using var server = new PhotoServer(paths, settings, 0);
        await server.StartAsync();
        var pending = server.Settings.Clone();
        await server.SetPhotoRootForTestingAsync(Path.Combine(_temp.FullName, "temporary"));
        var isolatedCache = server.CacheDirectory;
        try
        {
            pending.PhotoRoot = Path.Combine(_temp.FullName, "new");
            await server.ApplySettingsAsync(pending);
            Assert.Equal(pending.PhotoRoot, server.Library!.Root);
            Assert.NotEqual(paths.DefaultCacheDirectory, isolatedCache);
            Assert.Equal(isolatedCache, server.CacheDirectory);
            Assert.Equal(settings.PhotoRoot, ServerSettings.Load(paths).PhotoRoot);
        }
        finally
        {
            await server.ResetPhotoRootTestAsync();
        }
        Assert.Equal(paths.DefaultCacheDirectory, server.CacheDirectory);
        Assert.Equal(settings.PhotoRoot, server.Library!.Root);
    }
#endif

    [Fact]
    public async Task Empty_photo_root_is_allowed_for_phone_sync_only_mode_without_scan_errors()
    {
        var paths = new AppPaths(_temp.FullName);
        var phoneCam = Path.Combine(_temp.FullName, "StandalonePhoneCam");
        Directory.CreateDirectory(phoneCam);
        var settings = new ServerSettings
        {
            PhotoRoot = "",
            PhoneSyncEnabled = true,
            DeviceSyncFolders = [new DeviceSyncConfig { DeviceId = "phone-only", PhotosDirectory = phoneCam }],
            ServerEnabled = false,
        };
        await using var server = new PhotoServer(paths, settings, 0);
        var (phone, _) = server.Devices.AddOrAuthorize("phone-only", "Pixel Solo", role: "phone");
        await server.StartAsync();
        await server.RescanAsync();

        Assert.False(server.IsPhotoRootConfigured);
        Assert.False(server.GetStatus().PhotoRootConfigured);
        Assert.True(server.GetStatus().PhoneSyncEnabled);
        Assert.Null(server.Library!.State.LastError);
        Assert.Equal(Path.GetFullPath(phoneCam), server.Sync.ResolveDirectory(phone.Id, phone.Name, SyncCategory.Photos));

        // Clearing PhotoRoot from a configured root succeeds cleanly without error.
        var configured = settings.Clone();
        configured.PhotoRoot = Path.Combine(_temp.FullName, "TempRoot");
        await server.ApplySettingsAsync(configured);
        Assert.True(server.IsPhotoRootConfigured);

        var cleared = server.Settings.Clone();
        cleared.PhotoRoot = "";
        await server.ApplySettingsAsync(cleared);
        await server.RescanAsync();
        Assert.False(server.IsPhotoRootConfigured);
        Assert.Equal("", ServerSettings.Load(paths).PhotoRoot);
        Assert.Null(server.Library!.State.LastError);
        Assert.Equal(Path.GetFullPath(phoneCam), server.Sync.ResolveDirectory(phone.Id, phone.Name, SyncCategory.Photos));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData(@"C:\bad?name")]
    public async Task Invalid_startup_root_does_not_use_working_directory(string root)
    {
        var settings = new ServerSettings { PhotoRoot = root, ServerEnabled = false };
        await using var server = new PhotoServer(new AppPaths(_temp.FullName), settings, 0);
        await server.StartAsync();
        await server.RescanAsync();
        Assert.False(server.IsPhotoRootConfigured);
        Assert.NotNull(server.Library!.State.LastError);
        Assert.Null(server.Sync.ResolveDirectory("device", "phone", SyncCategory.Photos, createFallbackIfRootExists: true));
        Assert.Throws<DirectoryNotFoundException>(() => server.Api.GetImportFolders("2026", null));
    }

    [Fact]
    public async Task Import_creates_missing_root_only_after_validating_the_target()
    {
        var root = Path.Combine(_temp.FullName, "new", "library");
        using var bytes = new MemoryStream([1, 2, 3]);
        await Assert.ThrowsAsync<ArgumentException>(() => PhotoImporter.SavePhotoAsync(
            root, "2026", @"..\outside", "photo.jpg", bytes, null, null, default));
        Assert.False(Directory.Exists(root));
        await PhotoImporter.SavePhotoAsync(root, "2026", "1221", "photo.jpg", bytes, null, null, default);
        Assert.True(File.Exists(Path.Combine(root, "2026", "1221", "photo.jpg")));
    }
}
