using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using UltraRemote.Client.Services;

namespace UltraRemote.Client;

public partial class ViewerWindow : Window
{
    private readonly RelayClient _relay;
    private readonly string _partnerId;
    private readonly ClipboardSyncService _clipboardSync;
    private bool _isClosingFromRemote;
    private DateTime _lastMouseMoveUtc = DateTime.MinValue;
    private int _frameCount;
    private DateTime _fpsWindowStart = DateTime.UtcNow;
    private int _currentFps;

    public ViewerWindow(RelayClient relay, string partnerId)
    {
        InitializeComponent();
        _relay = relay;
        _partnerId = partnerId;
        PartnerLabel.Text = $"Connected to {FormatId(partnerId)}";
        Title = $"SCANiD Remote - {FormatId(partnerId)}";

        _relay.FrameReceived += OnFrameReceived;
        _relay.SessionEnded += OnSessionEnded;

        _clipboardSync = new ClipboardSyncService(this, _relay);
        _clipboardSync.StatusChanged += msg =>
            Dispatcher.BeginInvoke(() => ClipboardStatusLabel.Text = $"•  {msg}");
        Loaded += (_, _) => _clipboardSync.Start();
        Activated += (_, _) => _clipboardSync.SyncNow();
        Deactivated += (_, _) => ReleaseModifierKeys();
    }

    private void ReleaseModifierKeys()
    {
        int[] modifiers = [0xA2, 0xA3, 0xA4, 0xA5, 0xA0, 0xA1, 0x5B, 0x5C];
        foreach (int vk in modifiers)
        {
            _ = _relay.SendInputAsync(new RemoteInputEvent("key_up", Vk: vk));
        }
    }

    private void OnFrameReceived(byte[] packet)
    {
        if (packet.Length <= 8)
        {
            return;
        }

        int width = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(0, 4));
        int height = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(4, 4));

        var bitmap = new BitmapImage();
        using (var ms = new MemoryStream(packet, 8, packet.Length - 8, writable: false))
        {
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = ms;
            bitmap.EndInit();
        }
        bitmap.Freeze();

        Dispatcher.BeginInvoke(() =>
        {
            WaitingOverlay.Visibility = Visibility.Collapsed;
            RemoteScreenImage.Source = bitmap;

            _frameCount++;
            var now = DateTime.UtcNow;
            var elapsed = (now - _fpsWindowStart).TotalSeconds;
            if (elapsed >= 1.0)
            {
                _currentFps = (int)Math.Round(_frameCount / elapsed);
                _frameCount = 0;
                _fpsWindowStart = now;
            }
            StatsLabel.Text = $"  •  {width}×{height}  •  {_currentFps} FPS";
        });
    }

    private void OnSessionEnded(string reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _isClosingFromRemote = true;
            MessageBox.Show(this, reason, "Session Ended", MessageBoxButton.OK, MessageBoxImage.Information);
            Close();
        });
    }

    private (double x, double y)? GetNormalizedPoint(MouseEventArgs e)
    {
        double w = RemoteScreenImage.ActualWidth;
        double h = RemoteScreenImage.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            return null;
        }

        var pos = e.GetPosition(RemoteScreenImage);
        double nx = Math.Clamp(pos.X / w, 0.0, 1.0);
        double ny = Math.Clamp(pos.Y / h, 0.0, 1.0);
        return (nx, ny);
    }

    private void RemoteScreenImage_MouseMove(object sender, MouseEventArgs e)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastMouseMoveUtc).TotalMilliseconds < 25)
        {
            return;
        }
        _lastMouseMoveUtc = now;

        if (GetNormalizedPoint(e) is { } pt)
        {
            _ = _relay.SendInputAsync(new RemoteInputEvent("mouse_move", pt.x, pt.y));
        }
    }

    private void RemoteScreenImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (GetNormalizedPoint(e) is { } pt)
        {
            _ = _relay.SendInputAsync(new RemoteInputEvent("mouse_down", pt.x, pt.y, ToButtonName(e.ChangedButton)));
        }
    }

    private void RemoteScreenImage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (GetNormalizedPoint(e) is { } pt)
        {
            _ = _relay.SendInputAsync(new RemoteInputEvent("mouse_up", pt.x, pt.y, ToButtonName(e.ChangedButton)));
        }
    }

    private void RemoteScreenImage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (GetNormalizedPoint(e) is { } pt)
        {
            _ = _relay.SendInputAsync(new RemoteInputEvent("mouse_wheel", pt.x, pt.y, Delta: e.Delta));
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk != 0)
        {
            _ = _relay.SendInputAsync(new RemoteInputEvent("key_down", Vk: vk));
            e.Handled = true;
        }
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk != 0)
        {
            _ = _relay.SendInputAsync(new RemoteInputEvent("key_up", Vk: vk));
            e.Handled = true;
        }
    }

    private void QualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || QualityCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag)
        {
            return;
        }

        var parts = tag.Split(',');
        if (parts.Length == 2 && int.TryParse(parts[0], out int fps) && int.TryParse(parts[1], out int jq))
        {
            _ = _relay.SendQualityAsync(fps, jq);
        }
    }

    private void DisconnectButton_Click(object sender, RoutedEventArgs e) => Close();

    private void SendFileButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select file(s) to send to partner",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            _ = _clipboardSync.SendFilesDirectAsync(dlg.FileNames);
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _clipboardSync.Dispose();
        _relay.FrameReceived -= OnFrameReceived;
        _relay.SessionEnded -= OnSessionEnded;

        if (!_isClosingFromRemote)
        {
            _ = _relay.DisconnectSessionAsync();
        }
    }

    private static string ToButtonName(MouseButton btn) => btn switch
    {
        MouseButton.Right => "right",
        MouseButton.Middle => "middle",
        _ => "left"
    };

    private static string FormatId(string id) =>
        id.Length == 9 ? $"{id[..3]} {id[3..6]} {id[6..9]}" : id;
}
