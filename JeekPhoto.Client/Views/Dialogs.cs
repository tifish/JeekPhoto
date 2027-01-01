using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Jeek.Avalonia.Localization;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Views;

/// <summary>Chosen destination folder: either an existing folder id or a relative path (may be new).</summary>
public sealed record FolderPickResult(long? FolderId, string? RelativePath);

/// <summary>Chosen Year and FolderName when organizing phone photos into the photo library (matches mobile).</summary>
public sealed record OrganizePickResult(string Year, string FolderName);

/// <summary>Small modal dialogs: confirming a destructive action, asking for a name, choosing a folder.</summary>
public static class Dialogs
{
    public static async Task<bool> ConfirmAsync(Visual owner, string title, string message, string? okText = null) =>
        await ShowAsync(owner, title, message, okText ?? Localizer.Get(LocKeys.Common_Ok), null) is not null;

    /// <summary>Shows a modal dialog with multiple action buttons and returns the chosen button's ID (or null if closed).</summary>
    public static Task<string?> ChooseAsync(
        Visual owner,
        string title,
        string message,
        IReadOnlyList<(string Id, string Label, bool IsPrimary, bool IsDanger)> choices)
    {
        string? result = null;
        var parentWindow = TopLevel.GetTopLevel(owner) as Window;
        var dialog = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = parentWindow is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            RequestedThemeVariant = parentWindow?.RequestedThemeVariant,
        };
        dialog.Bind(Window.BackgroundProperty, dialog.GetResourceObservable("SurfaceCanvasBrush"));
        WindowPlacement.Attach(dialog);

        var buttonRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            ItemSpacing = 8,
            LineSpacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
        };

        foreach (var (id, label, isPrimary, isDanger) in choices)
        {
            var btn = new Button
            {
                Content = label,
                Name = $"DialogChoice_{id}",
                IsDefault = isPrimary,
                IsCancel = string.Equals(id, "cancel", StringComparison.OrdinalIgnoreCase),
            };
            if (isDanger)
                btn.Classes.Add("danger");
            else if (isPrimary)
                btn.Classes.Add("primary");
            var captured = id;
            btn.Click += (_, _) =>
            {
                result = captured;
                dialog.Close();
            };
            buttonRow.Children.Add(btn);
        }

        dialog.Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Opacity = 0.85, LineHeight = 20 },
                    buttonRow,
                },
            },
        };

        var completion = new TaskCompletionSource<string?>();
        dialog.Closed += (_, _) => completion.TrySetResult(result);
        if (parentWindow is { IsVisible: true })
            _ = dialog.ShowDialog(parentWindow);
        else
            dialog.Show();
        return completion.Task;
    }

    /// <summary>Shows a single-button notice dialog (used for remote guidance when an action must happen on the server PC).</summary>
    public static async Task NotifyAsync(Visual owner, string title, string message, string? okText = null) =>
        await ShowAsync(owner, title, message, okText ?? Localizer.Get(LocKeys.Common_GotIt), null, showCancel: false);

    /// <summary>A line of text, or null when cancelled.</summary>
    public static Task<string?> PromptAsync(Visual owner, string title, string message, string initial = "", string? okText = null) =>
        ShowAsync(owner, title, message, okText ?? Localizer.Get(LocKeys.Common_Ok), initial);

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
            Title = Localizer.Get(LocKeys.Organize_Title),
            Width = 500,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 640,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = parentWindow?.RequestedThemeVariant,
        };
        dialog.Bind(Window.BackgroundProperty, dialog.GetResourceObservable("SurfaceCanvasBrush"));
        WindowPlacement.Attach(dialog);

        var daySummary = AppLocalization.FormatOrganizeDaySummary(items.Select(i => i.TakenAt));
        var summaryText = new TextBlock
        {
            Text = Localizer.Get(LocKeys.Organize_Summary, daySummary, items.Count),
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
            PlaceholderText = Localizer.Get(LocKeys.Organize_LocationPlaceholder),
            Text = form.Location,
        };
        var noteBox = new TextBox
        {
            Name = "OrganizeNoteBox",
            PlaceholderText = Localizer.Get(LocKeys.Organize_NotePlaceholder),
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

        var ok = new Button { Content = Localizer.Get(LocKeys.Organize_Title), Name = "DialogOkButton", IsDefault = true };
        ok.Classes.Add("primary");
        var cancel = new Button { Content = Localizer.Get(LocKeys.Common_Cancel), Name = "DialogCancelButton", IsCancel = true };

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
                    ? Localizer.Get(LocKeys.Organize_AutoSelectedMulti, form.ExistingFolders.Count, selected)
                    : Localizer.Get(LocKeys.Organize_AutoSelectedSingle, selected);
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
                    ? Localizer.Get(LocKeys.Organize_ExistingPick)
                    : form.ExistingFolders.Count > 1
                        ? Localizer.Get(LocKeys.Organize_ExistingSwitch)
                        : Localizer.Get(LocKeys.Organize_ExistingSingle);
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
                previewText.Text = AppLocalization.LocalizeOrganizeValidation(validationError);
                previewText.Bind(TextBlock.ForegroundProperty, dialog.GetResourceObservable("DangerTextBrush"));
                ok.IsEnabled = false;
            }
            else
            {
                var suffix = form.MatchesExisting ? Localizer.Get(LocKeys.Organize_TargetJoining) : "";
                previewText.Text = Localizer.Get(LocKeys.Organize_TargetPreview, form.TrimmedYear, form.TrimmedFolder, suffix);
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
        var yearLabel = new TextBlock { Text = Localizer.Get(LocKeys.Organize_Year), FontSize = 12.5, Opacity = 0.78 };
        var folderLabel = new TextBlock { Text = Localizer.Get(LocKeys.Organize_FolderName), FontSize = 12.5, Opacity = 0.78 };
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
            Text = Localizer.Get(LocKeys.Organize_Hint, items.Count),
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
                new TextBlock { Text = Localizer.Get(LocKeys.Organize_Title), FontSize = 16, FontWeight = FontWeight.SemiBold },
                summaryText,
                autoNoticeBanner,
                existingSection,
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = Localizer.Get(LocKeys.Organize_Location), FontSize = 12.5, Opacity = 0.78 },
                        locationBox,
                    },
                },
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = Localizer.Get(LocKeys.Organize_Note), FontSize = 12.5, Opacity = 0.78 },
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
        string? okText = null)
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
        WindowPlacement.Attach(dialog);

        var pathBox = new TextBox
        {
            Text = initialPath,
            PlaceholderText = Localizer.Get(LocKeys.FolderPicker_PathPlaceholder),
            Name = "FolderPathBox",
        };
        var searchBox = new TextBox
        {
            PlaceholderText = Localizer.Get(LocKeys.FolderPicker_SearchPlaceholder),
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

        var ok = new Button { Content = okText ?? Localizer.Get(LocKeys.Common_Move), Name = "DialogOkButton", IsDefault = true };
        ok.Classes.Add("primary");
        var cancel = new Button { Content = Localizer.Get(LocKeys.Common_Cancel), Name = "DialogCancelButton", IsCancel = true };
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
        string.IsNullOrEmpty(folder.RelPath) ? Localizer.Get(LocKeys.Common_RootFolderParen) : folder.RelPath;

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
        WindowPlacement.Attach(dialog);
        var box = input is null ? null : new TextBox { Text = input, Name = "PromptBox" };
        var ok = new Button { Content = okText, Name = "DialogOkButton", IsDefault = true };
        var isDanger = okText.Contains("删除") || okText.Contains("忘记") || okText.Contains("重新配对") || okText.Contains("吊销") || okText.Contains("断开")
            || okText.Contains("Delete", StringComparison.OrdinalIgnoreCase)
            || okText.Contains("Forget", StringComparison.OrdinalIgnoreCase)
            || okText.Contains("Re-pair", StringComparison.OrdinalIgnoreCase)
            || okText.Contains("Revoke", StringComparison.OrdinalIgnoreCase)
            || okText.Contains("Disconnect", StringComparison.OrdinalIgnoreCase);
        ok.Classes.Add(isDanger ? "danger" : "primary");
        var cancel = new Button { Content = Localizer.Get(LocKeys.Common_Cancel), Name = "DialogCancelButton", IsCancel = true };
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
        dialog.Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = panel,
        };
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
