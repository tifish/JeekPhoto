using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace JeekPhoto.Views;

/// <summary>A clean OK/Cancel dialog for destructive actions.</summary>
public static class ConfirmDialog
{
    public static Task<bool> ShowAsync(Window owner, string title, string message, string okText = "确定")
    {
        var result = false;
        var dialog = new Window
        {
            Title = title,
            Width = 410,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = owner.RequestedThemeVariant,
        };
        dialog.Bind(Window.BackgroundProperty, dialog.GetResourceObservable("SurfaceCanvasBrush"));

        var ok = new Button { Content = okText, Name = "ConfirmOkButton", IsDefault = true };
        var isDanger = okText.Contains("删除") || okText.Contains("吊销") || okText.Contains("忘记") || okText.Contains("断开");
        ok.Classes.Add(isDanger ? "danger" : "primary");
        var cancel = new Button { Content = "取消", Name = "ConfirmCancelButton", IsCancel = true };
        ok.Click += (_, _) =>
        {
            result = true;
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Opacity = 0.85, LineHeight = 20 },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 4, 0, 0),
                    Children = { cancel, ok },
                },
            },
        };
        var completion = new TaskCompletionSource<bool>();
        dialog.Closed += (_, _) => completion.TrySetResult(result);
        _ = dialog.ShowDialog(owner);
        return completion.Task;
    }
}
