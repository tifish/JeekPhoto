using Avalonia.Controls;
using Avalonia.Interactivity;
using JeekPhoto.Client.Remote;

namespace JeekPhoto.Client.Views;

public partial class RemoteSettingsView : UserControl
{
    public RemoteSettingsView()
    {
        InitializeComponent();
    }

    private async void OnSwitchMeshServerClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string deviceId } && DataContext is RemoteSettingsViewModel vm)
            await vm.SwitchToMeshServerAsync(deviceId);
    }
}
