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
            ("Ctrl+1 … Ctrl+5", "切换文件夹、时间、人物、搜索、离线"),
            ("Ctrl+F 或 /", "跳转到搜索框"),
            ("Alt+← 或 Backspace", "返回上一页"),
            ("F5", "刷新当前页面"),
            ("Ctrl+= / Ctrl+-", "放大、缩小缩略图（也支持 Ctrl+滚轮）"),
            ("Ctrl+Shift+F", "只看收藏（文件夹和时间线）"),
            ("Ctrl+A", "全选 / 取消全选（文件夹与人物页）"),
            ("Ctrl+,", "打开设置"),
            ("Tab", "在导航、按钮和内容之间切换焦点"),
            ("F1 或 ?", "显示快捷键列表"),
        ]),
        ("缩略图和卡片",
        [
            ("方向键", "移动光标，自动跨过日期分组与相册"),
            ("Home / End", "跳转到第一项、最后一项"),
            ("PageUp / PageDown", "上下翻一屏"),
            ("Enter", "打开当前项"),
            ("空格 / 勾选角标", "选择或取消选择（支持 Shift+单击连选与拖动多选）"),
            ("菜单键 或 Shift+F10", "打开右键菜单"),
            ("Esc", "取消选择，或返回上一页"),
        ]),
        ("大图查看器",
        [
            ("← / →", "上一张、下一张（放大后为移动画面）"),
            ("PageUp / PageDown", "上一张、下一张"),
            ("Home / End", "第一张、最后一张"),
            ("+ / - / 0", "放大、缩小、适应窗口（双击切换 1:1）"),
            ("方向键", "放大后平移画面"),
            ("O", "加载原图"),
            ("R / Shift+R", "向右、向左无损旋转"),
            ("F", "收藏 / 取消收藏"),
            ("I", "展开或收起详细信息面板"),
            ("F2 / Delete", "重命名文件 / 移入回收站"),
            ("Ctrl+E", "在资源管理器中显示（本机）"),
            ("F11", "切换全屏"),
            ("Esc", "退出全屏，或关闭大图"),
        ]),
        ("视频播放",
        [
            ("Enter 或 空格", "开始播放 / 暂停与继续"),
            ("← / →", "后退、前进 5 秒（按住 Shift 为 30 秒）"),
            ("Ctrl+← / Ctrl+→", "播放时切换上一项、下一项（也可用 PageUp / PageDown）"),
            ("↑ / ↓", "调节音量"),
            ("M", "静音 / 取消静音"),
        ]),
    ];

    public static void Show(Visual owner)
    {
        var panel = new StackPanel { Margin = new Thickness(24, 20), Spacing = 14 };
        panel.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = "键盘快捷键", FontSize = 19, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = "支持全键盘高速浏览与批量管理", Opacity = 0.65, FontSize = 12.5 },
            },
        });

        foreach (var (group, items) in Shortcuts)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("190,*"), RowSpacing = 8, ColumnSpacing = 12 };
            for (var i = 0; i < items.Length; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var keycap = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = items[i].Keys,
                        FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                        FontSize = 12,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x82, 0xB4, 0xFF)),
                    },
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
            Content = "关闭",
            IsDefault = true,
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(18, 7),
        };
        close.Classes.Add("primary");
        panel.Children.Add(close);

        var window = new Window
        {
            Name = "ShortcutsWindow",
            Title = "键盘快捷键",
            Width = 600,
            Height = 740,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = new ScrollViewer { Content = panel },
        };
        window.Bind(Window.BackgroundProperty, window.GetResourceObservable("SurfaceCanvasBrush"));
        close.Click += (_, _) => window.Close();
        if (TopLevel.GetTopLevel(owner) is Window parent)
            window.ShowDialog(parent);
        else
            window.Show();
    }
}
