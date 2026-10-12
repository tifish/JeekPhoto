using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace JeekPhoto.Client.Views;

/// <summary>Small modal dialogs: confirming a destructive action, asking for a name.</summary>
public static class Dialogs
{
    public static async Task<bool> ConfirmAsync(Visual owner, string title, string message, string okText = "确定") =>
        await ShowAsync(owner, title, message, okText, null) is not null;

    /// <summary>A line of text, or null when cancelled.</summary>
    public static Task<string?> PromptAsync(Visual owner, string title, string message, string initial = "", string okText = "确定") =>
        ShowAsync(owner, title, message, okText, initial);

    private static Task<string?> ShowAsync(Visual owner, string title, string message, string okText, string? input)
    {
        string? result = null;
        var dialog = new Window
        {
            Title = title,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var box = input is null ? null : new TextBox { Text = input, Name = "PromptBox" };
        var ok = new Button { Content = okText, Name = "DialogOkButton", IsDefault = true };
        var cancel = new Button { Content = "取消", Name = "DialogCancelButton", IsCancel = true };
        ok.Click += (_, _) =>
        {
            result = box?.Text ?? "";
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        var panel = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 14,
            Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap } },
        };
        if (box is not null)
            panel.Children.Add(box);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
            Children = { ok, cancel },
        });
        dialog.Content = panel;
        dialog.Opened += (_, _) =>
        {
            box?.Focus();
            box?.SelectAll();
        };
        var completion = new TaskCompletionSource<string?>();
        dialog.Closed += (_, _) => completion.TrySetResult(result);
        if (TopLevel.GetTopLevel(owner) is Window window)
            _ = dialog.ShowDialog(window);
        else
            dialog.Show();
        return completion.Task;
    }
}
