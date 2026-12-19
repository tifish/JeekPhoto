using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.Remote;

namespace JeekPhoto.Client.Views;

public partial class PairView : UserControl
{
    public PairView()
    {
        InitializeComponent();
    }

    private PairViewModel? Vm => DataContext as PairViewModel;

    private async void OnPasteClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        try
        {
            using var data = await clipboard.TryGetDataAsync();
            if (data is null)
                return;
            if (await data.TryGetBitmapAsync() is { } bitmap)
            {
                using (bitmap)
                    await vm.PairWithPictureAsync(bitmap);
            }
            else if (await data.TryGetTextAsync() is { } text)
            {
                await vm.PairWithAsync(text);
            }
        }
        catch (Exception ex)
        {
            vm.Error = Localizer.Get(LocKeys.Pair_ClipboardFailed, ex.Message);
        }
    }

    private async void OnOpenPictureClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Localizer.Get(LocKeys.Pair_ChooseQrTitle),
                AllowMultiple = false,
                FileTypeFilter = [FilePickerFileTypes.ImageAll],
            });
            if (files.Count == 0)
                return;
            await using var stream = await files[0].OpenReadAsync();
            using var bitmap = new Bitmap(stream);
            await vm.PairWithPictureAsync(bitmap);
        }
        catch (Exception ex)
        {
            vm.Error = Localizer.Get(LocKeys.Pair_ReadImageFailed, ex.Message);
        }
    }
}
