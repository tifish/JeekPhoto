using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using JeekPhoto.Core;
using QRCoder;

namespace JeekPhoto.Views;

/// <summary>
/// A new link to the app download page as a QR code: the public one (valid for a day, works
/// anywhere) when a public host is set, otherwise the always-open LAN address.
/// </summary>
public partial class DownloadLinkWindow : Window
{
    private string _url = "";
    private Bitmap? _qrBitmap;

    public DownloadLinkWindow()
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            QrImage.Source = null;
            _qrBitmap?.Dispose();
            _qrBitmap = null;
        };
    }

    public DownloadLinkWindow(PhotoServer server) : this()
    {
        var (link, publicUrl, lanUrls) = server.CreateDownloadLink();
        _url = publicUrl ?? lanUrls.FirstOrDefault() ?? "";

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(_url, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data);
        using var stream = new MemoryStream(qr.GetGraphic(8));
        _qrBitmap = new Bitmap(stream);
        QrImage.Source = _qrBitmap;

        ExpiryText.Text = publicUrl is null
            ? "没有设置对外域名，二维码是局域网地址，只能在家里打开"
            : $"外网链接有效期到 {link.ExpiresAt:MM-dd HH:mm}";
        var lines = new List<string>();
        if (publicUrl is not null)
            lines.Add("外网：" + publicUrl);
        lines.AddRange(lanUrls.Select(url => "局域网：" + url));
        UrlsText.Text = string.Join(Environment.NewLine, lines);
    }

    /// <summary>The link the QR code holds.</summary>
    public string Url => _url;

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is not { } clipboard)
            return;
        try
        {
            await clipboard.SetTextAsync(_url);
            CopyButton.Content = "已复制";
            Avalonia.Threading.DispatcherTimer.RunOnce(() => CopyButton.Content = "复制链接", TimeSpan.FromSeconds(1.8));
        }
        catch (Exception)
        {
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
