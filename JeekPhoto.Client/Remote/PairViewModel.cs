using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace JeekPhoto.Client.Remote;

/// <summary>
/// Pairing this computer with a server: paste the pairing link the server's management window
/// copies, or a picture of its QR code (a screenshot someone forwarded), from a file or the
/// clipboard. The one-time code is used once and never shown.
/// </summary>
public sealed partial class PairViewModel(Func<RemoteConfig, Task> onPaired) : ObservableObject
{
    [ObservableProperty]
    private string _link = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PairCommand))]
    private bool _busy;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string? _status;

    /// <summary>The name the server lists this computer under.</summary>
    public static string DeviceName => $"电脑 {Environment.MachineName}";

    private bool CanPair => !Busy;

    [RelayCommand(CanExecute = nameof(CanPair))]
    public Task PairAsync() => PairWithAsync(Link);

    /// <summary>Pairs with a link found in a text (pasted, or passed on the command line).</summary>
    public async Task PairWithAsync(string text)
    {
        if (PairingLink.Find(text) is not { } link)
        {
            Error = "这不是 JeekPhoto 的配对链接。在电脑的管理窗口“设备 → 配对新手机…”里复制配对链接。";
            return;
        }

        Busy = true;
        Error = null;
        Status = $"正在连接 {(link.ServerName.Length > 0 ? link.ServerName : link.Hosts[0])}…";
        try
        {
            var config = await Pairing.PairAsync(link, DeviceName);
            Status = "配对成功。";
            await onPaired(config);
        }
        catch (Exception ex)
        {
            Status = null;
            Error = ex.Message;
        }
        finally
        {
            Busy = false;
            // The pasted code is spent either way.
            Link = "";
        }
    }

    /// <summary>Pairs with the QR code in a picture.</summary>
    public async Task PairWithPictureAsync(Bitmap bitmap)
    {
        Busy = true;
        Error = null;
        Status = "正在识别二维码…";
        string? text;
        try
        {
            text = await Task.Run(() => QrDecoder.Decode(bitmap));
        }
        finally
        {
            Busy = false;
        }

        if (text is null)
        {
            Status = null;
            Error = "图片里没有找到二维码。";
            return;
        }

        await PairWithAsync(text);
    }
}
