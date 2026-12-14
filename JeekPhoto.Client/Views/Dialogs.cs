using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Views;

/// <summary>Chosen destination folder: either an existing folder id or a relative path (may be new).</summary>
public sealed record FolderPickResult(long? FolderId, string? RelativePath);

/// <summary>Chosen Year and FolderName when organizing phone photos into the photo library (matches mobile).</summary>
public sealed record OrganizePickResult(string Year, string FolderName);

/// <summary>Small modal dialogs: confirming a destructive action, asking for a name, choosing a folder.</summary>
public static class Dialogs
{
    public static async Task<bool> ConfirmAsync(Visual owner, string title, string message, string okText = "确定") =>
        await ShowAsync(owner, title, message, okText, null) is not null;

    /// <summary>Shows a single-button notice dialog (used for remote guidance when an action must happen on the server PC).</summary>
    public static async Task NotifyAsync(Visual owner, string title, string message, string okText = "知道了") =>
        await ShowAsync(owner, title, message, okText, null, showCancel: false);

    /// <summary>A line of text, or null when cancelled.</summary>
    public static Task<string?> PromptAsync(Visual owner, string title, string message, string initial = "", string okText = "确定") =>
        ShowAsync(owner, title, message, okText, initial);

    /// <summary>
    /// Mobile-consistent dialog for organizing synced phone photos into the server's photo directory
    /// under Year/MMDD[.Location][.Note], auto-matching existing same-day folders.
    /// </summary>
    public static Task<OrganizePickResult?> PickOrganizeTargetAsync(
        Visual owner,
        IReadOnlyList<MediaItem> items,
        Func<string, string?, Task<ImportFoldersResponse>> queryExistingFolders)
    {
        OrganizePickResult? result = null;
        var defaults = PhoneOrganizeNaming.ComputeDefaults(items.Select(i => i.TakenAt));
        var form = OrganizeFolderFormState.Create(defaults);
        var syncingInputs = false;
        var queryVersion = 0;

        var parentWindow = TopLevel.GetTopLevel(owner) as Window;
        var dialog = new Window
        {
            Title = "整理到照片库",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 640,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = parentWindow?.RequestedThemeVariant,
        };
        dialog.Bind(Window.BackgroundProperty, dialog.GetResourceObservable("SurfaceCanvasBrush"));

        var summaryText = new TextBlock
        {
            Text = $"{defaults.DaySummary} · {items.Count} 项",
            Opacity = 0.78,
            FontSize = 13,
        };

        var autoNoticeText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            LineHeight = 18,
        };
        autoNoticeText.Bind(TextBlock.ForegroundProperty, dialog.GetResourceObservable("AccentTextBrush"));
        var autoNoticeBanner = new Border
        {
            Name = "OrganizeAutoSelectedNotice",
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8),
            BorderThickness = new Thickness(1),
            IsVisible = false,
            Child = autoNoticeText,
        };
        autoNoticeBanner.Bind(Border.BackgroundProperty, dialog.GetResourceObservable("AccentSoftBrush"));
        autoNoticeBanner.Bind(Border.BorderBrushProperty, dialog.GetResourceObservable("AccentBorderBrush"));

        var existingHeader = new TextBlock { FontSize = 12.5, Opacity = 0.78 };
        var existingChips = new WrapPanel { Orientation = Orientation.Horizontal };
        var existingSection = new StackPanel
        {
            Name = "OrganizeExistingFoldersPanel",
            Spacing = 6,
            IsVisible = false,
            Children = { existingHeader, existingChips },
        };

        var locationBox = new TextBox
        {
            Name = "OrganizeLocationBox",
            PlaceholderText = "可选，例如 成都",
            Text = form.Location,
        };
        var noteBox = new TextBox
        {
            Name = "OrganizeNoteBox",
            PlaceholderText = "可选，例如 博物馆、爬山",
            Text = form.Note,
        };
        var yearBox = new TextBox
        {
            Name = "OrganizeYearBox",
            MaxLength = 4,
            Text = form.Year,
        };
        var folderBox = new TextBox
        {
            Name = "OrganizeFolderNameBox",
            Text = form.FolderName,
        };

        var previewText = new TextBlock
        {
            Name = "OrganizeTargetPreview",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
        };

        var ok = new Button { Content = "整理到照片库", Name = "DialogOkButton", IsDefault = true };
        ok.Classes.Add("primary");
        var cancel = new Button { Content = "取消", Name = "DialogCancelButton", IsCancel = true };

        void SyncUi()
        {
            syncingInputs = true;
            try
            {
                if (locationBox.Text != form.Location) locationBox.Text = form.Location;
                if (noteBox.Text != form.Note) noteBox.Text = form.Note;
                if (yearBox.Text != form.Year) yearBox.Text = form.Year;
                if (folderBox.Text != form.FolderName) folderBox.Text = form.FolderName;
            }
            finally
            {
                syncingInputs = false;
            }

            if (form.AutoSelectedFolder is { } selected)
            {
                autoNoticeBanner.IsVisible = true;
                autoNoticeText.Text = form.ExistingFolders.Count > 1
                    ? $"照片库已有 {form.ExistingFolders.Count} 个该日期目录，已自动选择「{selected}」，可点选切换或自行修改。"
                    : $"照片库已有该日期目录，已自动选择「{selected}」，也可自行修改。";
            }
            else
            {
                autoNoticeBanner.IsVisible = false;
            }

            existingChips.Children.Clear();
            existingSection.IsVisible = form.ExistingFolders.Count > 0;
            if (form.ExistingFolders.Count > 0)
            {
                existingHeader.Text = !form.MatchesExisting
                    ? "照片库已有同日目录（点击选用）"
                    : form.ExistingFolders.Count > 1
                        ? "照片库已有同日目录（点击切换）"
                        : "照片库已有同日目录";
                foreach (var existing in form.ExistingFolders)
                {
                    var isSelected = string.Equals(existing, form.TrimmedFolder, StringComparison.OrdinalIgnoreCase);
                    var chip = new Button
                    {
                        Content = isSelected ? $"✓ {existing}" : existing,
                        FontSize = 12,
                        Padding = new Thickness(10, 4),
                        Margin = new Thickness(0, 0, 6, 6),
                        CornerRadius = new CornerRadius(12),
                    };
                    if (isSelected)
                        chip.Classes.Add("primary");
                    var captured = existing;
                    chip.Click += (_, _) =>
                    {
                        form = form.OnExistingFolderClicked(captured);
                        SyncUi();
                    };
                    existingChips.Children.Add(chip);
                }
            }

            var yearErr = PhoneOrganizeNaming.ValidateYear(form.Year);
            var folderErr = PhoneOrganizeNaming.ValidateFolderName(form.FolderName);
            var validationError = yearErr ?? folderErr;
            if (validationError is not null)
            {
                previewText.Text = validationError;
                previewText.Bind(TextBlock.ForegroundProperty, dialog.GetResourceObservable("DangerTextBrush"));
                ok.IsEnabled = false;
            }
            else
            {
                var suffix = form.MatchesExisting ? "（将加入已有目录）" : "";
                previewText.Text = $"目标目录：{form.TrimmedYear}/{form.TrimmedFolder}{suffix}";
                previewText.Bind(TextBlock.ForegroundProperty, dialog.GetResourceObservable("AccentTextBrush"));
                ok.IsEnabled = items.Count > 0;
            }
        }

        async Task QueryExistingAsync()
        {
            var ver = ++queryVersion;
            var validYear = form.TrimmedYear;
            var prefix = form.QueryPrefix;
            if (PhoneOrganizeNaming.ValidateYear(validYear) is not null || prefix is null)
            {
                form = form.OnExistingFoldersLoaded([]);
                SyncUi();
                return;
            }

            IReadOnlyList<string> fetched;
            try
            {
                var resp = await queryExistingFolders(validYear, prefix);
                fetched = resp.ExistingFolders ?? [];
            }
            catch (Exception)
            {
                fetched = [];
            }

            if (ver != queryVersion)
                return;
            form = form.OnExistingFoldersLoaded(fetched);
            SyncUi();
        }

        locationBox.TextChanged += (_, _) =>
        {
            if (syncingInputs) return;
            form = form.OnLocationChanged(locationBox.Text ?? "");
            SyncUi();
        };
        noteBox.TextChanged += (_, _) =>
        {
            if (syncingInputs) return;
            form = form.OnNoteChanged(noteBox.Text ?? "");
            SyncUi();
        };
        yearBox.TextChanged += (_, _) =>
        {
            if (syncingInputs) return;
            form = form.OnYearChanged(yearBox.Text ?? "");
            SyncUi();
            _ = QueryExistingAsync();
        };
        folderBox.TextChanged += (_, _) =>
        {
            if (syncingInputs) return;
            form = form.OnFolderNameChanged(folderBox.Text ?? "");
            SyncUi();
        };

        ok.Click += (_, _) =>
        {
            if (PhoneOrganizeNaming.ValidateYear(form.Year) is not null ||
                PhoneOrganizeNaming.ValidateFolderName(form.FolderName) is not null)
                return;
            result = new OrganizePickResult(form.TrimmedYear, form.TrimmedFolder);
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();

        var yearFolderGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("96,*"),
            ColumnSpacing = 10,
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            RowSpacing = 4,
        };
        var yearLabel = new TextBlock { Text = "年份", FontSize = 12.5, Opacity = 0.78 };
        var folderLabel = new TextBlock { Text = "最终目录名", FontSize = 12.5, Opacity = 0.78 };
        Grid.SetRow(yearLabel, 0); Grid.SetColumn(yearLabel, 0);
        Grid.SetRow(folderLabel, 0); Grid.SetColumn(folderLabel, 1);
        Grid.SetRow(yearBox, 1); Grid.SetColumn(yearBox, 0);
        Grid.SetRow(folderBox, 1); Grid.SetColumn(folderBox, 1);
        yearFolderGrid.Children.Add(yearLabel);
        yearFolderGrid.Children.Add(folderLabel);
        yearFolderGrid.Children.Add(yearBox);
        yearFolderGrid.Children.Add(folderBox);

        var hintText = new TextBlock
        {
            Text = $"确认后将把这 {items.Count} 项移动到照片库对应目录，并自动迁移已有缩略图与 AI 识别/人物信息（同名相同文件自动去重，不同内容自动重命名）。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.72,
            LineHeight = 18,
        };

        var panel = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "整理到照片库", FontSize = 16, FontWeight = FontWeight.SemiBold },
                summaryText,
                autoNoticeBanner,
                existingSection,
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = "地点", FontSize = 12.5, Opacity = 0.78 },
                        locationBox,
                    },
                },
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = "说明", FontSize = 12.5, Opacity = 0.78 },
                        noteBox,
                    },
                },
                yearFolderGrid,
                previewText,
                hintText,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 6, 0, 0),
                    Children = { cancel, ok },
                },
            },
        };

        dialog.Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = panel,
        };

        SyncUi();
        dialog.Opened += (_, _) =>
        {
            _ = QueryExistingAsync();
            locationBox.Focus();
        };

        var completion = new TaskCompletionSource<OrganizePickResult?>();
        dialog.Closed += (_, _) => completion.TrySetResult(result);
        if (parentWindow is not null)
            _ = dialog.ShowDialog(parentWindow);
        else
            dialog.Show();
        return completion.Task;
    }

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

    private static Task<string?> ShowAsync(Visual owner, string title, string message, string okText, string? input, bool showCancel = true)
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
        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 4, 0, 0),
        };
        if (showCancel)
            buttonRow.Children.Add(cancel);
        buttonRow.Children.Add(ok);
        panel.Children.Add(buttonRow);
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
