using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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
            ("Ctrl+1 … Ctrl+6", "切换文件夹、时间、人物、搜索、手机照片、离线"),
            ("Ctrl+F 或 /", "跳转到搜索框（框内按 ↓ 或 Alt+S 进入结果）"),
            ("Alt+← / Alt+A / Backspace", "返回上一页"),
            ("F5 或 Ctrl+R", "刷新当前页面"),
            ("Ctrl+= / - 或 X / Z", "放大、缩小缩略图（也支持 Ctrl+滚轮）"),
            ("Ctrl+Shift+F", "只看收藏（文件夹和时间线）"),
            ("Ctrl+A", "全选 / 取消全选（文件夹与人物页）"),
            ("Ctrl+, 或 Ctrl+S", "打开设置"),
            ("Tab", "在导航、按钮和内容之间切换焦点"),
            ("F1 或 ?", "显示快捷键列表"),
        ]),
        ("缩略图和卡片",
        [
            ("方向键 或 W A S D", "移动光标，自动跨过日期分组与相册"),
            ("Home / End 或 Shift+Q / E", "跳转到第一项、最后一项"),
            ("PageUp / Down 或 Q / E", "上下翻一屏"),
            ("Enter 或 F", "打开当前项"),
            ("空格 / 勾选角标", "选择或取消选择（卡片页打开；支持 Shift+单击连选与拖动多选）"),
            ("菜单键 / Shift+F10 / C", "打开右键菜单（菜单内可用 W S F 操作）"),
            ("Esc", "取消选择，或返回上一页"),
        ]),
        ("大图查看器",
        [
            ("← / → 或 A / D", "上一张、下一张（放大后为移动画面）"),
            ("PageUp / Down 或 Q / E", "上一张、下一张（放大或播放时也可切换）"),
            ("Home / End 或 Shift+Q / E", "第一张、最后一张"),
            ("+ / - / 0 或 X / Z / C", "放大、缩小、适应窗口（双击切换 1:1）"),
            ("方向键 或 W A S D", "放大后平移画面"),
            ("O 或 G", "加载原图"),
            ("R / Shift+R", "向右、向左无损旋转"),
            ("F", "收藏 / 取消收藏"),
            ("I 或 V", "展开或收起详细信息面板"),
            ("F2 / Delete (Ctrl+X)", "重命名文件 / 移入回收站"),
            ("Ctrl+E", "在资源管理器中显示（本机）"),
            ("F11 或 T", "切换全屏"),
            ("Esc", "退出全屏，或关闭大图"),
        ]),
        ("视频播放",
        [
            ("Enter 或 空格", "开始播放 / 暂停与继续"),
            ("← / → 或 A / D", "后退、前进 5 秒（按住 Shift 为 30 秒）"),
            ("Ctrl+← / → 或 Ctrl+A / D", "播放时切换上一项、下一项（也可用 PageUp / Down 或 Q / E）"),
            ("↑ / ↓ 或 W / S", "调节音量"),
            ("M 或 B", "静音 / 取消静音"),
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
                new TextBlock { Text = "支持全键盘与全左手单手高速浏览与批量管理", Opacity = 0.65, FontSize = 12.5 },
            },
        });

        foreach (var (group, items) in Shortcuts)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("225,*"), RowSpacing = 8, ColumnSpacing = 12 };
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

        var scroller = new ScrollViewer { Content = panel };
        var window = new Window
        {
            Name = "ShortcutsWindow",
            Title = "键盘快捷键",
            Width = 660,
            Height = 760,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = scroller,
        };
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
