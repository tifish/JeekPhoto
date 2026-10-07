using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using JeekPhoto.ViewModels;

namespace JeekPhoto.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private async void OnBrowsePhotoRoot(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && await PickFolderAsync("选择照片目录", vm.PhotoRoot) is { } path)
            vm.PhotoRoot = path;
    }

    private async void OnBrowseCacheDirectory(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && await PickFolderAsync("选择缓存目录", vm.CacheDirectory) is { } path)
            vm.CacheDirectory = path;
    }

    private async Task<string?> PickFolderAsync(string title, string current)
    {
        var start = Directory.Exists(current)
            ? await StorageProvider.TryGetFolderFromPathAsync(current)
            : null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = start,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}
