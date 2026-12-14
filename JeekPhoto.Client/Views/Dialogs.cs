using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Views;

/// <summary>Chosen destination folder: either an existing folder id or a relative path (may be new).</summary>
public sealed record FolderPickResult(long? FolderId, string? RelativePath);

/// <summary>Small modal dialogs: confirming a destructive action, asking for a name, choosing a folder.</summary>
public static class Dialogs
{
    public static async Task<bool> ConfirmAsync(Visual owner, string title, string message, string okText = "确定") =>
        await ShowAsync(owner, title, message, okText, null) is not null;

    /// <summary>A line of text, or null when cancelled.</summary>
    public static Task<string?> PromptAsync(Visual owner, string title, string message, string initial = "", string okText = "确定") =>
        ShowAsync(owner, title, message, okText, initial);

    /// <summary>Lets the user pick an existing folder or type a relative path (e.g. "2026/0808.旅行").</summary>
    public static Task<FolderPickResult?> PickFolderAsync(
        Visual owner,
        string title,
        string message,
        IReadOnlyList<FolderOption> folders,
        string initialPath = "",
        long? excludeSubtreeId = null,
        string okText = "移动")
    {
        FolderPickResult? result = null;
        var excluded = CollectExcluded(folders, excludeSubtreeId);
        var available = folders.Where(f => !excluded.Contains(f.Id)).ToList();

        var parentWindow = TopLevel.GetTopLevel(owner) as Window;
        var dialog = new Window
        {
            Title = title,
            Width = 500,
            Height = 500,
            MinWidth = 380,
            MinHeight = 360,
            CanResize = true,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = parentWindow?.RequestedThemeVariant,
        };
        dialog.Bind(Window.BackgroundProperty, dialog.GetResourceObservable("SurfaceCanvasBrush"));

        var pathBox = new TextBox
        {
            Text = initialPath,
            PlaceholderText = "输入目标路径（留空为根目录，如 2026/0808.旅行）或从下方选择",
            Name = "FolderPathBox",
        };
        var searchBox = new TextBox
        {
            PlaceholderText = "筛选已有文件夹…",
            Name = "FolderSearchBox",
        };
        var list = new ListBox
        {
            Name = "FolderListBox",
            ItemsSource = available.Select(DisplayFolder).ToList(),
            CornerRadius = new CornerRadius(8),
        };
        var visible = available.ToList();

        void ApplyFilter()
        {
            var q = searchBox.Text?.Trim() ?? "";
            visible = string.IsNullOrEmpty(q)
                ? available.ToList()
                : available.Where(f =>
                    f.RelPath.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || f.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || f.Title.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            list.ItemsSource = visible.Select(DisplayFolder).ToList();
        }

        searchBox.TextChanged += (_, _) => ApplyFilter();
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex >= 0 && list.SelectedIndex < visible.Count)
                pathBox.Text = visible[list.SelectedIndex].RelPath;
        };

        void Confirm()
        {
            var text = (pathBox.Text ?? "").Trim().Replace('\\', '/').Trim('/');
            var exact = available.FirstOrDefault(f => string.Equals(f.RelPath, text, StringComparison.OrdinalIgnoreCase));
            result = exact is not null
                ? new FolderPickResult(exact.Id, null)
                : new FolderPickResult(null, text);
            dialog.Close();
        }

        list.DoubleTapped += (_, _) =>
        {
            if (list.SelectedIndex >= 0 && list.SelectedIndex < visible.Count)
                Confirm();
        };

        var ok = new Button { Content = okText, Name = "DialogOkButton", IsDefault = true };
        ok.Classes.Add("primary");
        var cancel = new Button { Content = "取消", Name = "DialogCancelButton", IsCancel = true };
        ok.Click += (_, _) => Confirm();
        cancel.Click += (_, _) => dialog.Close();

        var root = new DockPanel { Margin = new Thickness(22), LastChildFill = true };
        var top = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(0, 0, 0, 12),
            Children =
            {
                new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 },
                pathBox,
                searchBox,
            },
        };
        DockPanel.SetDock(top, Dock.Top);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 14, 0, 0),
            Children = { cancel, ok },
        };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var listCard = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(4), Child = list };
        listCard.Classes.Add("card");
        root.Children.Add(top);
        root.Children.Add(buttons);
        root.Children.Add(listCard);
        dialog.Content = root;

        dialog.Opened += (_, _) =>
        {
            pathBox.Focus();
            pathBox.SelectAll();
        };
        var completion = new TaskCompletionSource<FolderPickResult?>();
        dialog.Closed += (_, _) => completion.TrySetResult(result);
        if (TopLevel.GetTopLevel(owner) is Window window)
            _ = dialog.ShowDialog(window);
        else
            dialog.Show();
        return completion.Task;
    }

    private static string DisplayFolder(FolderOption folder) =>
        string.IsNullOrEmpty(folder.RelPath) ? "（根目录）" : folder.RelPath;

    private static HashSet<long> CollectExcluded(IReadOnlyList<FolderOption> folders, long? excludeSubtreeId)
    {
        var excluded = new HashSet<long>();
        if (excludeSubtreeId is not { } rootId)
            return excluded;
        var byParent = folders.Where(f => f.ParentId is not null).ToLookup(f => f.ParentId!.Value, f => f.Id);
        var stack = new Stack<long>();
        stack.Push(rootId);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!excluded.Add(id))
                continue;
            foreach (var child in byParent[id])
                stack.Push(child);
        }

        return excluded;
    }

    private static Task<string?> ShowAsync(Visual owner, string title, string message, string okText, string? input)
    {
        string? result = null;
        var parentWindow = TopLevel.GetTopLevel(owner) as Window;
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = parentWindow?.RequestedThemeVariant,
        };
        dialog.Bind(Window.BackgroundProperty, dialog.GetResourceObservable("SurfaceCanvasBrush"));
        var box = input is null ? null : new TextBox { Text = input, Name = "PromptBox" };
        var ok = new Button { Content = okText, Name = "DialogOkButton", IsDefault = true };
        var isDanger = okText.Contains("删除") || okText.Contains("忘记") || okText.Contains("重新配对") || okText.Contains("吊销") || okText.Contains("断开");
        ok.Classes.Add(isDanger ? "danger" : "primary");
        var cancel = new Button { Content = "取消", Name = "DialogCancelButton", IsCancel = true };
        ok.Click += (_, _) =>
        {
            result = box?.Text ?? "";
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        var panel = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Opacity = 0.85, LineHeight = 20 },
            },
        };
        if (box is not null)
            panel.Children.Add(box);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 4, 0, 0),
            Children = { cancel, ok },
        });
        dialog.Content = panel;
        dialog.Opened += (_, _) =>
        {
            box?.Focus();
            box?.SelectAll();
        };
        var completion = new TaskCompletionSource<string?>();
        dialog.Closed += (_, _) => completion.TrySetResult(result);
        if (parentWindow is not null)
            _ = dialog.ShowDialog(parentWindow);
        else
            dialog.Show();
        return completion.Task;
    }
}
