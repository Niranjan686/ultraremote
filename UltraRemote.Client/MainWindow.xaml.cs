using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using UltraRemote.Client.Services;

namespace UltraRemote.Client;

public partial class MainWindow : Window
{
    private readonly RelayClient _relay = new();
    private readonly ScreenCaptureService _capture = new();
    private ClipboardSyncService? _hostClipboardSync;
    private CancellationTokenSource? _streamCts;
    private int _targetFps = 15;
    private int _jpegQuality = 65;

    public MainWindow()
    {
        InitializeComponent();
        MyPasswordBox.Text = GeneratePassword();

        _relay.ConnectionStateChanged += OnConnectionStateChanged;
        _relay.Registered += OnRegistered;
        _relay.ConnectResult += OnConnectResult;
        _relay.ViewerConnected += OnViewerConnected;
        _relay.SessionEnded += OnSessionEnded;
        _relay.InputReceived += OnInputReceived;
        _relay.QualityRequested += OnQualityRequested;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _hostClipboardSync = new ClipboardSyncService(this, _relay);
        _hostClipboardSync.StatusChanged += msg =>
            Dispatcher.BeginInvoke(() => ViewerPartnerText.Text = msg);
        await ConnectToRelayAsync();
    }

    private async Task ConnectToRelayAsync()
    {
        try
        {
            MyIdBox.Text = "Connecting...";
            await _relay.ConnectToRelayAsync(RelayUrlBox.Text.Trim(), MyPasswordBox.Text.Trim());
        }
        catch (Exception ex)
        {
            OnConnectionStateChanged($"Offline ({ex.Message})");
            MyIdBox.Text = "Offline";
        }
    }

    private void OnConnectionStateChanged(string state)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = state;
            if (state == "Online")
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            }
            else if (state.StartsWith("Connecting", StringComparison.Ordinal))
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(232, 119, 10));
            }
            else
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            }
        });
    }

    private void OnRegistered(string id)
    {
        Dispatcher.BeginInvoke(() =>
        {
            MyIdBox.Text = FormatId(id);
            StatusText.Text = $"Ready to connect (ID: {FormatId(id)})";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
        });
    }

    private void OnConnectResult(bool success, string? partnerId, string? error)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ConnectButton.IsEnabled = true;
            if (!success || partnerId is null)
            {
                ConnectStatusText.Text = error ?? "Connection failed.";
                return;
            }

            ConnectStatusText.Text = "";
            var viewer = new ViewerWindow(_relay, partnerId) { Owner = this };
            viewer.Show();
        });
    }

    private void OnViewerConnected(string partnerId)
    {
        Dispatcher.BeginInvoke(() =>
        {
            HostSessionBanner.Visibility = Visibility.Visible;
            ViewerPartnerText.Text = $"Partner {FormatId(partnerId)} is viewing your screen";
        });
        _hostClipboardSync?.Start();
        StartScreenStream();
    }

    private void OnSessionEnded(string reason)
    {
        _hostClipboardSync?.Stop();
        StopScreenStream();
        Dispatcher.BeginInvoke(() =>
        {
            HostSessionBanner.Visibility = Visibility.Collapsed;
        });
    }

    private void OnInputReceived(RemoteInputEvent ev)
    {
        InputInjector.Inject(ev);
    }

    private void OnQualityRequested(int fps, int jpegQuality)
    {
        _targetFps = Math.Clamp(fps, 5, 30);
        _jpegQuality = Math.Clamp(jpegQuality, 20, 95);
    }

    private void StartScreenStream()
    {
        StopScreenStream();
        var cts = new CancellationTokenSource();
        _streamCts = cts;

        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && _relay.IsConnected)
            {
                var frameStart = DateTime.UtcNow;
                try
                {
                    var packet = _capture.CaptureFramePacket(_jpegQuality);
                    if (packet is not null)
                    {
                        await _relay.SendFrameAsync(packet, cts.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                }

                int delayMs = Math.Max(15, (1000 / Math.Max(1, _targetFps)) - (int)(DateTime.UtcNow - frameStart).TotalMilliseconds);
                try
                {
                    await Task.Delay(delayMs, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, cts.Token);
    }

    private void StopScreenStream()
    {
        if (_streamCts is not null)
        {
            _streamCts.Cancel();
            _streamCts.Dispose();
            _streamCts = null;
        }
    }

    private async void ReconnectButton_Click(object sender, RoutedEventArgs e)
    {
        StopScreenStream();
        HostSessionBanner.Visibility = Visibility.Collapsed;
        await ConnectToRelayAsync();
    }

    private void CopyIdButton_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(MyIdBox.Text.Replace(" ", ""));
    }

    private void CopyPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(MyPasswordBox.Text);
    }

    private async void NewPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        MyPasswordBox.Text = GeneratePassword();
        await _relay.UpdatePasswordAsync(MyPasswordBox.Text.Trim());
    }

    private async void MyPasswordBox_LostFocus(object sender, RoutedEventArgs e)
    {
        await _relay.UpdatePasswordAsync(MyPasswordBox.Text.Trim());
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        var targetId = PartnerIdBox.Text.Trim().Replace(" ", "");
        var password = PartnerPasswordBox.Password.Trim();

        if (string.IsNullOrWhiteSpace(targetId))
        {
            ConnectStatusText.Text = "Please enter a Partner ID.";
            return;
        }

        if (!_relay.IsConnected)
        {
            ConnectStatusText.Text = "Not connected to Relay Server.";
            return;
        }

        ConnectButton.IsEnabled = false;
        ConnectStatusText.Text = "Connecting to partner...";
        try
        {
            await _relay.ConnectToPartnerAsync(targetId, password);
        }
        catch (Exception ex)
        {
            ConnectButton.IsEnabled = true;
            ConnectStatusText.Text = $"Connection error: {ex.Message}";
        }
    }

    private async void StopSharingButton_Click(object sender, RoutedEventArgs e)
    {
        _hostClipboardSync?.Stop();
        StopScreenStream();
        HostSessionBanner.Visibility = Visibility.Collapsed;
        await _relay.DisconnectSessionAsync();
    }

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _hostClipboardSync?.Dispose();
        StopScreenStream();
        await _relay.DisposeAsync();
    }

    private static string GeneratePassword() =>
        RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

    private static string FormatId(string id) =>
        id.Length == 9 ? $"{id[..3]} {id[3..6]} {id[6..9]}" : id;
}
