using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Jeek.Avalonia.Localization;

namespace JeekPhoto.Client.Views;

/// <summary>The keyboard shortcuts, opened with F1 or ?.</summary>
public static class ShortcutsWindow
{
    private static (string Group, (string Keys, string What)[] Items)[] BuildShortcuts()
    {
        var or = Localizer.Get(LocKeys.Shortcuts_KeyOr);
        var arrows = Localizer.Get(LocKeys.Shortcuts_KeyArrows);
        var space = Localizer.Get(LocKeys.Shortcuts_KeySpace);
        return
        [
            (Localizer.Get(LocKeys.Shortcuts_GrpBrowse),
            [
                ("Ctrl+1 … Ctrl+6", Localizer.Get(LocKeys.Shortcuts_BrowseTabs)),
                ($"Ctrl+F{or}/", Localizer.Get(LocKeys.Shortcuts_BrowseSearch)),
                ("Alt+← / Alt+A / Backspace", Localizer.Get(LocKeys.Shortcuts_BrowseBack)),
                ($"F5{or}Ctrl+R", Localizer.Get(LocKeys.Shortcuts_BrowseRefresh)),
                ($"Ctrl+= / -{or}X / Z", Localizer.Get(LocKeys.Shortcuts_BrowseZoom)),
                ("Ctrl+Shift+F", Localizer.Get(LocKeys.Shortcuts_BrowseFav)),
                ("Ctrl+A", Localizer.Get(LocKeys.Shortcuts_BrowseSelectAll)),
                ($"Ctrl+,{or}Ctrl+S", Localizer.Get(LocKeys.Shortcuts_BrowseSettings)),
                ("Tab", Localizer.Get(LocKeys.Shortcuts_BrowseFocus)),
                ($"F1{or}?", Localizer.Get(LocKeys.Shortcuts_BrowseHelp)),
            ]),
            (Localizer.Get(LocKeys.Shortcuts_GrpGrid),
            [
                ($"{arrows}{or}W A S D", Localizer.Get(LocKeys.Shortcuts_GridMove)),
                ($"Home / End{or}Shift+Q / E", Localizer.Get(LocKeys.Shortcuts_GridHomeEnd)),
                ($"PageUp / Down{or}Q / E", Localizer.Get(LocKeys.Shortcuts_GridPage)),
                ($"Enter{or}F", Localizer.Get(LocKeys.Shortcuts_GridOpen)),
                (Localizer.Get(LocKeys.Shortcuts_KeySpaceCheck), Localizer.Get(LocKeys.Shortcuts_GridSelect)),
                ("Ctrl+C", Localizer.Get(LocKeys.Shortcuts_GridCopyImage)),
                ("Ctrl+Shift+C", Localizer.Get(LocKeys.Shortcuts_GridCopyPath)),
                (Localizer.Get(LocKeys.Shortcuts_KeyMenu), Localizer.Get(LocKeys.Shortcuts_GridMenu)),
                ("Esc", Localizer.Get(LocKeys.Shortcuts_GridEsc)),
            ]),
            (Localizer.Get(LocKeys.Shortcuts_GrpViewer),
            [
                ($"← / →{or}A / D", Localizer.Get(LocKeys.Shortcuts_ViewerPrevNext)),
                ($"PageUp / Down{or}Q / E", Localizer.Get(LocKeys.Shortcuts_ViewerPage)),
                ($"Home / End{or}Shift+Q / E", Localizer.Get(LocKeys.Shortcuts_ViewerHomeEnd)),
                ($"+ / - / 0{or}X / Z / C", Localizer.Get(LocKeys.Shortcuts_ViewerZoom)),
                ($"{arrows}{or}W A S D", Localizer.Get(LocKeys.Shortcuts_ViewerPan)),
                ($"O{or}G", Localizer.Get(LocKeys.Shortcuts_ViewerOriginal)),
                ("R / Shift+R", Localizer.Get(LocKeys.Shortcuts_ViewerRotate)),
                ("F", Localizer.Get(LocKeys.Shortcuts_ViewerFav)),
                ($"I{or}V", Localizer.Get(LocKeys.Shortcuts_ViewerInfo)),
                (space, Localizer.Get(LocKeys.Shortcuts_ViewerToolbar)),
                ("F2 / Delete (Ctrl+X)", Localizer.Get(LocKeys.Shortcuts_ViewerFileOps)),
                ("Ctrl+C", Localizer.Get(LocKeys.Shortcuts_ViewerCopyImage)),
                ("Ctrl+Shift+C", Localizer.Get(LocKeys.Shortcuts_ViewerCopyPath)),
                ("Ctrl+E", Localizer.Get(LocKeys.Shortcuts_ViewerExplorer)),
                ($"F11{or}T", Localizer.Get(LocKeys.Shortcuts_ViewerFullScreen)),
                ("Esc", Localizer.Get(LocKeys.Shortcuts_ViewerEsc)),
            ]),
            (Localizer.Get(LocKeys.Shortcuts_GrpVideo),
            [
                ($"Enter{or}{space}", Localizer.Get(LocKeys.Shortcuts_VideoPlay)),
                ($"← / →{or}A / D", Localizer.Get(LocKeys.Shortcuts_VideoSeek)),
                ($"Ctrl+← / →{or}Ctrl+A / D", Localizer.Get(LocKeys.Shortcuts_VideoNav)),
                ($"↑ / ↓{or}W / S", Localizer.Get(LocKeys.Shortcuts_VideoVol)),
                ($"M{or}B", Localizer.Get(LocKeys.Shortcuts_VideoMute)),
            ]),
        ];
    }

    public static void Show(Visual owner)
    {
        var panel = new StackPanel { Margin = new Thickness(24, 20), Spacing = 14 };
        panel.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = Localizer.Get(LocKeys.Shortcuts_Title), FontSize = 19, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = Localizer.Get(LocKeys.Shortcuts_Subtitle), Opacity = 0.65, FontSize = 12.5 },
            },
        });

        foreach (var (group, items) in BuildShortcuts())
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("225,*"), RowSpacing = 8, ColumnSpacing = 12 };
            for (var i = 0; i < items.Length; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var keycapText = new TextBlock
                {
                    Text = items[i].Keys,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                };
                keycapText.Bind(TextBlock.ForegroundProperty, keycapText.GetResourceObservable("AccentTextBrush"));
                var keycap = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = keycapText,
                };
                keycap.Classes.Add("keycap");
                var what = new TextBlock
                {
                    Text = items[i].What,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetRow(keycap, i);
                Grid.SetRow(what, i);
                Grid.SetColumn(what, 1);
                grid.Children.Add(keycap);
                grid.Children.Add(what);
            }

            var card = new Border
            {
                Child = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = group, FontSize = 14.5, FontWeight = FontWeight.SemiBold },
                        grid,
                    },
                },
            };
            card.Classes.Add("card");
            panel.Children.Add(card);
        }

        var close = new Button
        {
            Content = Localizer.Get(LocKeys.Common_Close),
            IsDefault = true,
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(18, 7),
        };
        close.Classes.Add("primary");
        panel.Children.Add(close);

        var scroller = new ScrollViewer { Content = panel };
        var window = new Window
        {
            Name = "ShortcutsWindow",
            Title = Localizer.Get(LocKeys.Shortcuts_Title),
            Width = 660,
            Height = 620,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = scroller,
        };
        WindowPlacement.Attach(window);
        window.KeyDown += (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None)
                return;
            var delta = e.Key switch
            {
                Key.W => -80,
                Key.S => 80,
                Key.Q => -Math.Max(200, scroller.Viewport.Height - 40),
                Key.E => Math.Max(200, scroller.Viewport.Height - 40),
                _ => 0,
            };
            if (delta != 0)
            {
                scroller.Offset = new Vector(scroller.Offset.X, Math.Max(0, scroller.Offset.Y + delta));
                e.Handled = true;
            }
        };
        window.Bind(Window.BackgroundProperty, window.GetResourceObservable("SurfaceCanvasBrush"));
        close.Click += (_, _) => window.Close();
        if (TopLevel.GetTopLevel(owner) is Window parent)
            window.ShowDialog(parent);
        else
            window.Show();
    }
}
