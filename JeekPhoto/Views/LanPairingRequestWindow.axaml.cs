using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client;
using JeekPhoto.Client.Views;
using JeekPhoto.Core;
using JeekPhoto.Core.Security;
using JeekTools.Sync;

namespace JeekPhoto.Views;

/// <summary>
/// Prompts the desktop user to confirm an incoming LAN pairing request by picking the 2-digit
/// number shown on the requesting phone out of 3 distinct choices.
/// </summary>
public partial class LanPairingRequestWindow : Window
{
    private readonly PhotoServer? _server;
    private readonly Action<PairedDevice>? _onApproved;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _decided;

    public LanPairingRequestWindow()
    {
        InitializeComponent();
        WindowPlacement.Attach(this);
    }

    public LanPairingRequestWindow(
        PhotoServer server,
        LanPairingSessionSnapshot session,
        Action<PairedDevice> onApproved) : this()
    {
        _server = server;
        _onApproved = onApproved;
        Session = session;
        DisplayedChoices = session.Choices;

        DeviceNameText.Text = session.DeviceName;
        AddressText.Text = Localizer.Get(LocKeys.LanPair_SourceAddress, session.RemoteAddress);
        SetChoiceButton(ChoiceButton0, session.Choices.Count > 0 ? session.Choices[0] : "");
        SetChoiceButton(ChoiceButton1, session.Choices.Count > 1 ? session.Choices[1] : "");
        SetChoiceButton(ChoiceButton2, session.Choices.Count > 2 ? session.Choices[2] : "");
        UpdateExpiryText();

        _timer.Tick += (_, _) => OnTimerTick();
        server.LanPairing.SessionUpdated += OnSessionUpdated;
        Opened += (_, _) => _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            server.LanPairing.SessionUpdated -= OnSessionUpdated;
            if (!_decided)
            {
                _decided = true;
                server.LanPairing.Reject(session.SessionId);
            }
        };
    }

    public LanPairingSessionSnapshot Session { get; } = null!;

    public IReadOnlyList<string> DisplayedChoices { get; } = [];

    public string CurrentStatusText => StatusText.Text ?? "";

    private static void SetChoiceButton(Button button, string code)
    {
        button.Content = code;
        button.Tag = code;
        button.IsEnabled = !string.IsNullOrEmpty(code);
    }

    private void OnChoiceClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string code })
            SelectChoice(code);
    }

    /// <summary>Handles choosing one of the 3 two-digit codes (used by button clicks and Debug MCP).</summary>
    public LanPairDecisionResult SelectChoice(string code)
    {
        if (_server is null || _decided)
            return new LanPairDecisionResult(false, LanPairingService.StatusExpired, "already_decided");

        var result = _server.LanPairing.SelectChoice(Session.SessionId, code);
        _decided = true;
        _timer.Stop();

        if (result.Approved && result.Device is { } device)
        {
            Close();
            _onApproved?.Invoke(device);
            return result;
        }

        DisableChoices();
        StatusText.Text = result.Reason == LanPairingService.ReasonWrongCode
            ? Localizer.Get(LocKeys.LanPair_WrongCode)
            : result.Status == LanPairingService.StatusExpired
                ? Localizer.Get(LocKeys.LanPair_Expired)
                : Localizer.Get(LocKeys.LanPair_Cancelled);
        StatusText.IsVisible = true;
        RejectButton.IsVisible = false;
        CloseButton.IsVisible = true;
        return result;
    }

    public void RejectRequest()
    {
        if (_server is null || _decided)
        {
            Close();
            return;
        }

        _decided = true;
        _timer.Stop();
        _server.LanPairing.Reject(Session.SessionId);
        Close();
    }

    private void OnRejectClicked(object? sender, RoutedEventArgs e) => RejectRequest();

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    private void OnTimerTick()
    {
        if (_decided)
        {
            _timer.Stop();
            return;
        }

        var remaining = Session.ExpiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _decided = true;
            _timer.Stop();
            DisableChoices();
            ExpiryText.Text = Localizer.Get(LocKeys.LanPair_ExpiredBadge);
            StatusText.Text = Localizer.Get(LocKeys.LanPair_ExpiredTimeout);
            StatusText.IsVisible = true;
            RejectButton.IsVisible = false;
            CloseButton.IsVisible = true;
            return;
        }

        UpdateExpiryText();
    }

    private void UpdateExpiryText()
    {
        var seconds = Math.Max(0, (int)Math.Ceiling((Session.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds));
        ExpiryText.Text = Localizer.Get(LocKeys.LanPair_RemainingSec, seconds);
    }

    private void OnSessionUpdated(LanPairingSessionSnapshot updated)
    {
        if (!string.Equals(updated.SessionId, Session.SessionId, StringComparison.Ordinal))
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_decided)
                return;

            if (updated.Status == LanPairingService.StatusCancelled)
            {
                _decided = true;
                _timer.Stop();
                Close();
            }
            else if (updated.Status == LanPairingService.StatusExpired)
            {
                _decided = true;
                _timer.Stop();
                DisableChoices();
                ExpiryText.Text = Localizer.Get(LocKeys.LanPair_ExpiredBadge);
                StatusText.Text = Localizer.Get(LocKeys.LanPair_ExpiredTimeout);
                StatusText.IsVisible = true;
                RejectButton.IsVisible = false;
                CloseButton.IsVisible = true;
            }
        });
    }

    private void DisableChoices()
    {
        ChoiceButton0.IsEnabled = false;
        ChoiceButton1.IsEnabled = false;
        ChoiceButton2.IsEnabled = false;
    }
}
