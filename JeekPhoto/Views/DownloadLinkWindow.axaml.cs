using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Client.Views;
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
        WindowPlacement.Attach(this);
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
            ? Localizer.Get(LocKeys.DownloadLink_LanOnly)
            : Localizer.Get(LocKeys.DownloadLink_PublicExpiry, $"{link.ExpiresAt:MM-dd HH:mm}");
        var lines = new List<string>();
        if (publicUrl is not null)
            lines.Add(Localizer.Get(LocKeys.DownloadLink_PublicPrefix, publicUrl));
        lines.AddRange(lanUrls.Select(url => Localizer.Get(LocKeys.DownloadLink_LanPrefix, url)));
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
            CopyButton.Content = Localizer.Get(LocKeys.Common_Copied);
            Avalonia.Threading.DispatcherTimer.RunOnce(() => CopyButton.Content = Localizer.Get(LocKeys.Common_CopyLink), TimeSpan.FromSeconds(1.8));
        }
        catch (Exception)
        {
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
