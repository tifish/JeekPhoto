using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace JeekPhoto.Client.Views;

/// <summary>The keyboard shortcuts, opened with F1 or ?.</summary>
public static class ShortcutsWindow
{
    private static readonly (string Group, (string Keys, string What)[] Items)[] Shortcuts =
    [
        ("浏览",
        [
            ("Ctrl+1 … Ctrl+5", "文件夹、时间、人物、搜索、离线"),
            ("Ctrl+F 或 /", "搜索"),
            ("Alt+← 或 Backspace", "返回"),
            ("F5", "刷新"),
            ("Ctrl+= / Ctrl+-", "放大、缩小缩略图（也可以 Ctrl+滚轮）"),
            ("Ctrl+Shift+F", "只看收藏（文件夹和时间）"),
            ("Ctrl+,", "设置"),
            ("Tab", "在导航、按钮和内容之间切换"),
            ("F1 或 ?", "这个列表"),
        ]),
        ("缩略图和卡片",
        [
            ("方向键", "移动光标，跨过日期和相册"),
            ("Home / End", "第一项、最后一项"),
            ("PageUp / PageDown", "翻一屏"),
            ("Enter", "打开"),
            ("空格", "选择（时间、人物页）"),
            ("菜单键 或 Shift+F10", "右键菜单"),
            ("Esc", "取消选择，或返回"),
        ]),
        ("大图",
        [
            ("← / →", "上一张、下一张（放大后为移动画面）"),
            ("PageUp / PageDown", "上一张、下一张"),
            ("Home / End", "第一张、最后一张"),
            ("+ / - / 0", "放大、缩小、适合窗口"),
            ("方向键", "放大后移动画面"),
            ("O", "加载原图"),
            ("R / Shift+R", "向右、向左旋转"),
            ("F", "收藏"),
            ("I", "信息"),
            ("Ctrl+E", "在资源管理器中显示（本机）"),
            ("F11", "全屏"),
            ("Esc", "退出全屏，或关闭大图"),
        ]),
        ("视频",
        [
            ("Enter", "开始播放"),
            ("空格", "暂停、继续"),
            ("← / →", "后退、前进 5 秒（Shift：30 秒）"),
            ("↑ / ↓", "音量"),
            ("M", "静音"),
        ]),
    ];

    public static void Show(Visual owner)
    {
        var panel = new StackPanel { Margin = new Thickness(24, 16), Spacing = 6 };
        foreach (var (group, items) in Shortcuts)
        {
            panel.Children.Add(new TextBlock { Text = group, FontSize = 16, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("200,*"), RowSpacing = 4 };
            for (var i = 0; i < items.Length; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var keys = new TextBlock { Text = items[i].Keys, FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), Foreground = Brushes.LightSkyBlue };
                var what = new TextBlock { Text = items[i].What, TextWrapping = TextWrapping.Wrap };
                Grid.SetRow(keys, i);
                Grid.SetRow(what, i);
                Grid.SetColumn(what, 1);
                grid.Children.Add(keys);
                grid.Children.Add(what);
            }

            panel.Children.Add(grid);
        }

        var close = new Button { Content = "关闭", IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(close);
        var window = new Window
        {
            Name = "ShortcutsWindow",
            Title = "键盘快捷键",
            Width = 560,
            Height = 720,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = new ScrollViewer { Content = panel },
        };
        close.Click += (_, _) => window.Close();
        if (TopLevel.GetTopLevel(owner) is Window parent)
            window.ShowDialog(parent);
        else
            window.Show();
    }
}
