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
        long? excludeSubtreeId = null)
    {
        FolderPickResult? result = null;
        var excluded = CollectExcluded(folders, excludeSubtreeId);
        var available = folders.Where(f => !excluded.Contains(f.Id)).ToList();

        var dialog = new Window
        {
            Title = title,
            Width = 480,
            Height = 480,
            CanResize = true,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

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

        var ok = new Button { Content = "移动", Name = "DialogOkButton", IsDefault = true };
        var cancel = new Button { Content = "取消", Name = "DialogCancelButton", IsCancel = true };
        ok.Click += (_, _) => Confirm();
        cancel.Click += (_, _) => dialog.Close();

        var root = new DockPanel { Margin = new Thickness(18), LastChildFill = true };
        var top = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 0, 0, 10),
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                pathBox,
                searchBox,
            },
        };
        DockPanel.SetDock(top, Dock.Top);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Thickness(0, 12, 0, 0),
            Children = { ok, cancel },
        };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(top);
        root.Children.Add(buttons);
        root.Children.Add(list);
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
