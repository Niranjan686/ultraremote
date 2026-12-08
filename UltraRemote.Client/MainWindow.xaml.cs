using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using UltraRemote.Client.Services;
using UltraRemote.Core.Models;

namespace UltraRemote.Client;

public partial class MainWindow : Window
{
    private readonly DeviceIdentityService _identity = new();
    private readonly SignalingClient _signaling = new();
    private readonly ScreenCaptureService _capture = new();

    private WebRtcPeerService? _hostPeer;
    private ChunkedFileTransferService? _hostFileTransfer;
    private CancellationTokenSource? _streamCts;
    private string? _activeHostSessionId;
    private string? _pendingSessionId;
    private SessionPermissions _hostPermissions = SessionPermissions.All;
    private int _activeMonitorIndex;
    private int _targetFps = 30;
    private int _jpegQuality = 70;
    private bool _passwordVisible;
    private string _currentPassword = "";
    private string _serverBaseUrl = "https://ultraremote.onrender.com";

    public MainWindow()
    {
        InitializeComponent();

        _signaling.StateChanged += OnSignalingStateChanged;
        _signaling.IncomingConnectionRequest += OnIncomingConnectionRequest;
        _signaling.WaitingForApproval += OnWaitingForApproval;
        _signaling.ConnectionApproved += OnConnectionApproved;
        _signaling.ConnectionRejected += OnConnectionRejected;
        _signaling.HostSessionStarted += OnHostSessionStarted;
        _signaling.SessionEnded += OnSessionEnded;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeAndConnectAsync();
    }

    private async Task InitializeAndConnectAsync()
    {
        try
        {
            _serverBaseUrl = ServerUrlBox.Text.Trim();
            var serverUrl = _serverBaseUrl;
            StatusText.Text = "Registering permanent device identity...";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(232, 119, 10));

            var (idInfo, password, recovered) = await _identity.EnsureRegisteredAsync(serverUrl);
            _currentPassword = password;
            MyIdBox.Text = FormatId(idInfo.DeviceId);
            MyPasswordHiddenBox.Password = password;
            MyPasswordVisibleBox.Text = password;

            await _signaling.ConnectAsync(serverUrl, idInfo.DeviceId);
            StatusText.Text = recovered
                ? $"Online (Recovered ID: {FormatId(idInfo.DeviceId)})"
                : $"Online (Permanent ID: {FormatId(idInfo.DeviceId)})";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
        }
        catch (Exception ex)
        {
            OnSignalingStateChanged($"Offline ({ex.Message})");
        }
    }

    private void OnSignalingStateChanged(string state)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = state;
            if (state.StartsWith("Online", StringComparison.Ordinal))
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            }
            else if (state.StartsWith("Connecting", StringComparison.Ordinal) || state.StartsWith("Reconnecting", StringComparison.Ordinal))
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(232, 119, 10));
            }
            else
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            }
        });
    }

    private void OnWaitingForApproval(string sessionId)
    {
        if (sessionId != _pendingSessionId) return;
        Dispatcher.BeginInvoke(() =>
        {
            ConnectStatusText.Text = "Waiting for partner to approve connection...";
        });
    }

    private void OnIncomingConnectionRequest(string sessionId, string controllerDeviceId)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;

            var res = MessageBox.Show(
                this,
                $"Device {FormatId(controllerDeviceId)} is requesting to view and control this computer.\n\nAllow connection?",
                "Incoming Remote Support Request",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            try
            {
                await _signaling.RespondConnectionApprovalAsync(new ConnectionApprovalDto(
                    sessionId,
                    res == MessageBoxResult.Yes,
                    res == MessageBoxResult.Yes ? SessionPermissions.All : SessionPermissions.None,
                    res == MessageBoxResult.Yes ? null : "Declined by user."));
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Approval error: {ex.Message}";
            }
        });
    }

    private async void OnConnectionApproved(string sessionId, string hostDeviceId, SessionPermissions permissions)
    {
        if (sessionId != _pendingSessionId || _identity.Current is null)
        {
            return;
        }

        try
        {
            var iceServers = await _identity.GetIceServersAsync(_serverBaseUrl);
            var peer = new WebRtcPeerService(_signaling, sessionId, hostDeviceId, isOfferer: true);
            await peer.InitializeAsync(iceServers);
            _ = Task.Delay(1200).ContinueWith(_ => peer.StartOfferAsync());

            await Dispatcher.InvokeAsync(() =>
            {
                ConnectButton.IsEnabled = true;
                ConnectStatusText.Text = "";
                var viewer = new ViewerWindow(
                    _signaling,
                    peer,
                    sessionId,
                    _identity.Current.DeviceId,
                    hostDeviceId,
                    permissions)
                { Owner = this };
                viewer.Show();
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                ConnectButton.IsEnabled = true;
                ConnectStatusText.Text = $"WebRTC setup failed: {ex.Message}";
            });
        }
    }

    private void OnConnectionRejected(string sessionId, string error)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ConnectButton.IsEnabled = true;
            ConnectStatusText.Text = error;
        });
    }

    private async void OnHostSessionStarted(string sessionId, string controllerDeviceId, SessionPermissions permissions)
    {
        _activeHostSessionId = sessionId;
        _hostPermissions = permissions;

        try
        {
            var iceServers = await _identity.GetIceServersAsync(_serverBaseUrl);
            _hostPeer = new WebRtcPeerService(_signaling, sessionId, controllerDeviceId, isOfferer: false);
            _hostFileTransfer = new ChunkedFileTransferService((pkt, ct) => _hostPeer.SendFilePacketWithBackpressureAsync(pkt, ct));

            _hostPeer.FilePacketReceived += pkt => _ = _hostFileTransfer.HandleIncomingPacketAsync(pkt);
            _hostPeer.ControlMessageReceived += OnHostControlMessage;
            _hostPeer.Connected += StartAdaptiveHostStream;

            await _hostPeer.InitializeAsync(iceServers);
            await _signaling.SendPeerReadyAsync(sessionId, controllerDeviceId);

            await Dispatcher.InvokeAsync(() =>
            {
                HostSessionBanner.Visibility = Visibility.Visible;
                ViewerPartnerText.Text = $"Connected: {FormatId(controllerDeviceId)}";
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                StatusText.Text = $"Host WebRTC error: {ex.Message}";
            });
        }
    }

    private void OnHostControlMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("type", out var tp)) return;

        switch (tp.GetString())
        {
            case "input":
            {
                if (!_hostPermissions.HasFlag(SessionPermissions.ControlInput)) return;
                var input = JsonSerializer.Deserialize<RemoteInputDto>(doc.RootElement.GetProperty("input").GetRawText());
                if (input is not null) InputInjector.Inject(input);
                break;
            }
            case "special_key":
            {
                if (!_hostPermissions.HasFlag(SessionPermissions.ControlInput)) return;
                var key = doc.RootElement.GetProperty("key").GetString() ?? "";
                InputInjector.InjectSpecialShortcut(key);
                break;
            }
            case "get_monitors":
            {
                var monitors = ScreenCaptureService.GetMonitors().Select(m => m.Info).ToList();
                _hostPeer?.SendControlJson(new { type = "monitors", items = monitors });
                break;
            }
            case "switch_monitor":
            {
                _activeMonitorIndex = doc.RootElement.GetProperty("monitorIndex").GetInt32();
                _capture.ResetDeltaState();
                break;
            }
            case "fm_cmd":
            {
                var cmd = JsonSerializer.Deserialize<FileManagerCommandDto>(doc.RootElement.GetProperty("cmd").GetRawText());
                if (cmd is not null)
                {
                    var result = RemoteFileManagerService.ExecuteLocal(cmd, _hostPermissions);
                    _hostPeer?.SendControlJson(new { type = "fm_result", result });
                }
                break;
            }
            case "remote_restart":
            {
                if (_hostPermissions.HasFlag(SessionPermissions.RemoteRestart))
                {
                    Process.Start(new ProcessStartInfo("shutdown", "/r /t 5") { CreateNoWindow = true, UseShellExecute = false });
                }
                break;
            }
        }
    }

    private void StartAdaptiveHostStream()
    {
        StopHostStream();
        _capture.ResetDeltaState();
        var cts = new CancellationTokenSource();
        _streamCts = cts;

        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && _hostPeer is not null)
            {
                var frameStart = DateTime.UtcNow;

                // Adaptive bitrate & FPS based on WebRTC DataChannel backpressure
                ulong buffered = _hostPeer.VideoBufferedBytes;
                if (buffered > 512 * 1024)
                {
                    _targetFps = Math.Max(10, _targetFps - 5);
                    _jpegQuality = Math.Max(40, _jpegQuality - 10);
                }
                else if (buffered < 64 * 1024)
                {
                    _targetFps = Math.Min(60, _targetFps + 2);
                    _jpegQuality = Math.Min(85, _jpegQuality + 2);
                }

                try
                {
                    var packet = _capture.CaptureDeltaFramePacket(_activeMonitorIndex, _jpegQuality);
                    if (packet is not null)
                    {
                        _hostPeer.TrySendVideoPacket(packet);
                    }
                }
                catch
                {
                }

                int frameBudgetMs = 1000 / Math.Max(5, _targetFps);
                int elapsedMs = (int)(DateTime.UtcNow - frameStart).TotalMilliseconds;
                int sleepMs = Math.Max(8, frameBudgetMs - elapsedMs);
                try
                {
                    await Task.Delay(sleepMs, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, cts.Token);
    }

    private void StopHostStream()
    {
        if (_streamCts is not null)
        {
            _streamCts.Cancel();
            _streamCts.Dispose();
            _streamCts = null;
        }
    }

    private async void OnSessionEnded(string sessionId, string reason)
    {
        if (sessionId != _activeHostSessionId) return;
        _activeHostSessionId = null;
        StopHostStream();
        if (_hostPeer is not null)
        {
            await _hostPeer.DisposeAsync();
            _hostPeer = null;
        }

        await Dispatcher.InvokeAsync(() => HostSessionBanner.Visibility = Visibility.Collapsed);
    }

    private async void ReconnectButton_Click(object sender, RoutedEventArgs e)
    {
        StopHostStream();
        await InitializeAndConnectAsync();
    }

    private void CopyIdButton_Click(object sender, RoutedEventArgs e) =>
        Clipboard.SetText(MyIdBox.Text.Replace(" ", ""));

    private void CopyPasswordButton_Click(object sender, RoutedEventArgs e) =>
        Clipboard.SetText(_currentPassword);

    private void TogglePasswordBtn_Click(object sender, RoutedEventArgs e)
    {
        _passwordVisible = !_passwordVisible;
        MyPasswordVisibleBox.Visibility = _passwordVisible ? Visibility.Visible : Visibility.Collapsed;
        MyPasswordHiddenBox.Visibility = _passwordVisible ? Visibility.Collapsed : Visibility.Visible;
        TogglePasswordBtn.Content = _passwordVisible ? "Hide" : "Show";
    }

    private async void ChangePasswordButton_Click(object sender, RoutedEventArgs e)
    {
        var newPw = DeviceIdentityService.GenerateSecurePassword(10);
        try
        {
            await _identity.ChangePasswordAsync(ServerUrlBox.Text.Trim(), newPw);
            _currentPassword = newPw;
            MyPasswordHiddenBox.Password = newPw;
            MyPasswordVisibleBox.Text = newPw;
            MessageBox.Show(this, $"Permanent password updated and saved securely with DPAPI:\n\n{newPw}", "Password Updated", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not update password: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void TempPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        var tempPw = DeviceIdentityService.GenerateSecurePassword(6);
        try
        {
            await _identity.ChangePasswordAsync(ServerUrlBox.Text.Trim(), tempPw, isTemporary: true, tempMinutes: 30);
            Clipboard.SetText(tempPw);
            MessageBox.Show(this, $"Temporary password (valid 30 min, copied to clipboard):\n\n{tempPw}", "Temporary Password", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not set temporary password: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_identity.Current is null || !_signaling.IsConnected)
        {
            ConnectStatusText.Text = "Not connected to signaling server.";
            return;
        }

        var targetId = PartnerIdBox.Text.Trim().Replace(" ", "");
        var password = PartnerPasswordBox.Password.Trim();
        if (string.IsNullOrWhiteSpace(targetId))
        {
            ConnectStatusText.Text = "Please enter Partner ID.";
            return;
        }

        ConnectButton.IsEnabled = false;
        ConnectStatusText.Text = "Authenticating & requesting session...";
        var sid = Guid.NewGuid().ToString("N");
        _pendingSessionId = sid;

        try
        {
            await _signaling.RequestConnectionAsync(new ConnectionRequestDto(
                sid,
                _identity.Current.DeviceId,
                targetId,
                password));

            _ = Task.Run(async () =>
            {
                await Task.Delay(35_000);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_pendingSessionId == sid && !ConnectButton.IsEnabled)
                    {
                        _pendingSessionId = null;
                        ConnectButton.IsEnabled = true;
                        ConnectStatusText.Text = "Connection request timed out (no response from partner).";
                    }
                });
            });
        }
        catch (Exception ex)
        {
            _pendingSessionId = null;
            ConnectButton.IsEnabled = true;
            ConnectStatusText.Text = $"Connection error: {ex.Message}";
        }
    }

    private async void StopSharingButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeHostSessionId is { } sid)
        {
            await _signaling.EndSessionAsync(sid, "Host ended the session.");
        }
    }

    private void QuickChat_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this, "Connect to a partner to open the live Session Chat panel, or enter Partner ID and click Connect.", "Chat");

    private void QuickFileTransfer_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this, "Once connected, click 'Files' in the session toolbar to open the two-panel File Manager & 1GB+ chunked transfer queue.", "File Transfer");

    private void QuickSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_identity.Current is null) return;
        var res = MessageBox.Show(
            this,
            $"Require explicit connection approval: {_identity.Current.RequireApproval}\nAllow unattended access: {_identity.Current.AllowUnattended}\n\nToggle Require Approval?",
            "Security Settings",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);

        if (res == MessageBoxResult.Yes)
        {
            _identity.SaveLocal(_identity.Current with { RequireApproval = !_identity.Current.RequireApproval });
        }
    }

    private async void QuickHistory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var logs = await _identity.GetAuditLogsAsync(ServerUrlBox.Text.Trim());
            var summary = logs.Count == 0
                ? "No audit events recorded yet."
                : string.Join("\n", logs.Take(10).Select(l => $"{l.TimestampUtc.LocalDateTime:g} | {l.EventType} | {l.Details}"));
            MessageBox.Show(this, summary, "Connection & Audit History", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not fetch history: {ex.Message}", "History Error");
        }
    }

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        StopHostStream();
        if (_hostPeer is not null) await _hostPeer.DisposeAsync();
        await _signaling.DisposeAsync();
    }

    private static string FormatId(string id) =>
        id.Length == 9 ? $"{id[..3]} {id[3..6]} {id[6..9]}" : id;
}
