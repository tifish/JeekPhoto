using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using JeekPhoto.Core;
using JeekPhoto.Core.Security;
using QRCoder;

namespace JeekPhoto.Views;

/// <summary>Shows a one-time pairing QR code; closing the window invalidates the code.</summary>
public partial class PairingWindow : Window
{
    private readonly PhotoServer? _server;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private PairingOffer? _offer;
    private Bitmap? _qrBitmap;
    private int _pairedCountAtStart;

    public PairingWindow()
    {
        InitializeComponent();
    }

    public PairingWindow(PhotoServer server) : this()
    {
        _server = server;
        _timer.Tick += (_, _) => Tick();
        Opened += (_, _) =>
        {
            Generate();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            QrImage.Source = null;
            _qrBitmap?.Dispose();
            _qrBitmap = null;
            server.Pairing.Cancel();
        };
    }

    /// <summary>Set when a phone paired while this window was open.</summary>
    public bool Paired { get; private set; }

    private void Generate()
    {
        if (_server is null)
            return;
        _offer = _server.CreatePairingOffer();
        _pairedCountAtStart = _server.Devices.List().Count;
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(_offer.Uri, QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(data);
        var png = qr.GetGraphic(8);
        using var stream = new MemoryStream(png);
        var oldBitmap = _qrBitmap;
        _qrBitmap = new Bitmap(stream);
        QrImage.Source = _qrBitmap;
        oldBitmap?.Dispose();
        var hostLines = new List<string>();
        if (_offer.LanHosts is { Count: > 0 } lan)
            hostLines.Add($"内网：{string.Join("，", lan)}");
        if (_offer.PublicHost is { Length: > 0 } pub)
            hostLines.Add($"外网：{pub}");
        HostsText.Text = hostLines.Count > 0 ? string.Join(Environment.NewLine, hostLines) : "（没有可用的网络地址）";
        Tick();
    }

    private void Tick()
    {
        if (_offer is null || _server is null)
            return;
        if (_server.Devices.List().Count > _pairedCountAtStart && !_server.Pairing.HasActiveCode)
        {
            Paired = true;
            ExpiryText.Text = "配对成功！";
            _timer.Stop();
            return;
        }

        var left = _offer.ExpiresAt - DateTimeOffset.Now;
        if (left > TimeSpan.Zero && _server.Pairing.HasActiveCode)
        {
            ExpiryText.Text = $"剩余有效时间 {left:mm\\:ss}";
        }
        else
        {
            ExpiryText.Text = "二维码已失效，请重新生成";
            _timer.Stop();
        }
    }

    /// <summary>Shows a fresh code when the current one has expired or a phone already used it.</summary>
    public void RenewIfUnusable()
    {
        if (_offer is null || _server is null)
            return;
        if (Paired || _offer.ExpiresAt <= DateTimeOffset.Now || !_server.Pairing.HasActiveCode)
        {
            Paired = false;
            Generate();
            _timer.Start();
        }
    }

    private void OnRegenerate(object? sender, RoutedEventArgs e)
    {
        Paired = false;
        Generate();
        _timer.Start();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    /// <summary>The PC client pairs by pasting the same link the QR code holds.</summary>
    private async void OnCopyLink(object? sender, RoutedEventArgs e)
    {
        RenewIfUnusable();
        if (_offer is null || Clipboard is not { } clipboard)
            return;
        try
        {
            await clipboard.SetTextAsync(_offer.Uri);
            CopiedText.Text = "已复制到剪贴板";
            CopyLinkButton.Content = "已复制";
            DispatcherTimer.RunOnce(() =>
            {
                CopiedText.Text = "";
                CopyLinkButton.Content = "复制配对链接";
            }, TimeSpan.FromSeconds(1.8));
        }
        catch (Exception)
        {
        }
    }
}
