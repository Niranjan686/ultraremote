using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using UltraRemote.Client.Services;
using UltraRemote.Core.Media;
using UltraRemote.Core.Models;

namespace UltraRemote.Client;

public partial class ViewerWindow : Window
{
    public sealed record ChatBubble(
        string MessageId,
        string SenderLabel,
        string Text,
        string TimeAndStatus);

    private readonly SignalingClient _signaling;
    private readonly WebRtcPeerService _peer;
    private readonly ChunkedFileTransferService _fileTransfer;
    private readonly string _myDeviceId;
    private readonly string _partnerDeviceId;
    private readonly string _sessionId;
    private readonly SessionPermissions _permissions;

    private WriteableBitmap? _canvasBitmap;
    private DateTime _lastMouseMoveUtc = DateTime.MinValue;
    private int _frameCount;
    private DateTime _fpsWindowStart = DateTime.UtcNow;
    private int _currentFps;
    private bool _isFullScreen;
    private bool _isClosingFromRemote;
    private int _unreadChat;

    public ObservableCollection<ChatBubble> ChatMessages { get; } = [];

    public ViewerWindow(
        SignalingClient signaling,
        WebRtcPeerService peer,
        string sessionId,
        string myDeviceId,
        string partnerDeviceId,
        SessionPermissions permissions)
    {
        InitializeComponent();
        _signaling = signaling;
        _peer = peer;
        _sessionId = sessionId;
        _myDeviceId = myDeviceId;
        _partnerDeviceId = partnerDeviceId;
        _permissions = permissions;

        PartnerLabel.Text = $"Connected to {FormatId(partnerDeviceId)}";
        Title = $"SCANiD Remote - {FormatId(partnerDeviceId)}";
        ChatListBox.ItemsSource = ChatMessages;

        _fileTransfer = new ChunkedFileTransferService((pkt, ct) => _peer.SendFilePacketWithBackpressureAsync(pkt, ct));
        TransfersGrid.ItemsSource = _fileTransfer.Jobs;

        _peer.DiagnosticsChanged += diag => Dispatcher.BeginInvoke(() => DiagnosticsLabel.Text = $"  •  {diag}");
        _peer.VideoPacketReceived += OnVideoPacketReceived;
        _peer.FilePacketReceived += pkt => _ = _fileTransfer.HandleIncomingPacketAsync(pkt);
        _peer.ControlMessageReceived += OnControlMessageReceived;
        _peer.Connected += OnPeerConnected;
        _peer.Disconnected += reason => Dispatcher.BeginInvoke(() => DiagnosticsLabel.Text = $"  •  {reason}");

        _signaling.ChatMessageReceived += OnChatReceived;
        _signaling.SessionEnded += OnSessionEnded;

        Deactivated += (_, _) => ReleaseModifierKeys();
        LoadLocalDirectory("");
    }

    private void OnPeerConnected()
    {
        _peer.SendPing();
        _peer.SendControlJson(new { type = "get_monitors" });
        _peer.SendControlJson(new { type = "fm_cmd", cmd = new FileManagerCommandDto(Guid.NewGuid().ToString("N"), "list", "") });
    }

    private void OnVideoPacketReceived(byte[] packet)
    {
        if (!TileDeltaCodec.TryUnpackFrame(packet, out var frame))
        {
            return;
        }

        var decodedTiles = new List<(int X, int Y, int W, int H, byte[] Pixels, int Stride)>(frame.Tiles.Count);
        foreach (var tile in frame.Tiles)
        {
            using var ms = new MemoryStream(tile.Payload, writable: false);
            var decoder = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var src = decoder.Frames[0];
            int stride = src.PixelWidth * 4;
            byte[] pixels = new byte[stride * src.PixelHeight];
            src.CopyPixels(pixels, stride, 0);
            decodedTiles.Add((tile.X, tile.Y, src.PixelWidth, src.PixelHeight, pixels, stride));
        }

        Dispatcher.BeginInvoke(() =>
        {
            WaitingOverlay.Visibility = Visibility.Collapsed;
            if (_canvasBitmap is null || _canvasBitmap.PixelWidth != frame.ScreenWidth || _canvasBitmap.PixelHeight != frame.ScreenHeight)
            {
                _canvasBitmap = new WriteableBitmap(frame.ScreenWidth, frame.ScreenHeight, 96, 96, PixelFormats.Bgr32, null);
                RemoteScreenImage.Source = _canvasBitmap;
            }

            foreach (var t in decodedTiles)
            {
                _canvasBitmap.WritePixels(new Int32Rect(t.X, t.Y, t.W, t.H), t.Pixels, t.Stride, 0);
            }

            _frameCount++;
            double elapsed = (DateTime.UtcNow - _fpsWindowStart).TotalSeconds;
            if (elapsed >= 1.0)
            {
                _currentFps = (int)Math.Round(_frameCount / elapsed);
                _frameCount = 0;
                _fpsWindowStart = DateTime.UtcNow;
                _peer.SendPing();
            }
            StatsLabel.Text = $"  •  {frame.ScreenWidth}×{frame.ScreenHeight}  •  {_currentFps} FPS";
        });
    }

    private void OnControlMessageReceived(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("type", out var tp))
        {
            return;
        }

        switch (tp.GetString())
        {
            case "monitors":
            {
                var monitors = JsonSerializer.Deserialize<List<MonitorInfoDto>>(doc.RootElement.GetProperty("items").GetRawText()) ?? [];
                Dispatcher.BeginInvoke(() =>
                {
                    MonitorCombo.ItemsSource = monitors;
                    MonitorCombo.DisplayMemberPath = "Name";
                    if (monitors.Count > 0) MonitorCombo.SelectedIndex = 0;
                });
                break;
            }
            case "fm_result":
            {
                var res = JsonSerializer.Deserialize<FileManagerResultDto>(doc.RootElement.GetProperty("result").GetRawText());
                if (res is not null)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (res.Success && res.Entries is not null)
                        {
                            RemotePathBox.Text = res.CurrentPath ?? "";
                            RemoteFilesGrid.ItemsSource = res.Entries;
                        }
                        else if (!res.Success)
                        {
                            MessageBox.Show(this, res.Error ?? "Remote file operation failed.", "File Manager");
                        }
                    });
                }
                break;
            }
        }
    }

    private void OnChatReceived(ChatMessageDto msg)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ChatMessages.Add(new ChatBubble(
                msg.MessageId,
                msg.SenderDeviceId == _myDeviceId ? "You" : FormatId(msg.SenderDeviceId),
                msg.Text,
                $"{msg.SentUtc.LocalDateTime:HH:mm} • {msg.DeliveryStatus}"));

            if (ChatColumn.Width.Value == 0)
            {
                _unreadChat++;
                ChatToggleBtn.Content = $"Chat ({_unreadChat})";
            }
        });
    }

    private void OnSessionEnded(string sessionId, string reason)
    {
        if (sessionId != _sessionId) return;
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
        if (w <= 0 || h <= 0) return null;
        var pos = e.GetPosition(RemoteScreenImage);
        return (Math.Clamp(pos.X / w, 0.0, 1.0), Math.Clamp(pos.Y / h, 0.0, 1.0));
    }

    private void RemoteScreenImage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_permissions.HasFlag(SessionPermissions.ControlInput)) return;
        var now = DateTime.UtcNow;
        if ((now - _lastMouseMoveUtc).TotalMilliseconds < 12) return;
        _lastMouseMoveUtc = now;

        if (GetNormalizedPoint(e) is { } pt)
        {
            _peer.SendControlJson(new { type = "input", input = new RemoteInputDto("mouse_move", pt.x, pt.y) });
        }
    }

    private void RemoteScreenImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_permissions.HasFlag(SessionPermissions.ControlInput)) return;
        if (GetNormalizedPoint(e) is { } pt)
        {
            _peer.SendControlJson(new { type = "input", input = new RemoteInputDto("mouse_down", pt.x, pt.y, e.ChangedButton.ToString().ToLowerInvariant()) });
        }
    }

    private void RemoteScreenImage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_permissions.HasFlag(SessionPermissions.ControlInput)) return;
        if (GetNormalizedPoint(e) is { } pt)
        {
            _peer.SendControlJson(new { type = "input", input = new RemoteInputDto("mouse_up", pt.x, pt.y, e.ChangedButton.ToString().ToLowerInvariant()) });
        }
    }

    private void RemoteScreenImage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_permissions.HasFlag(SessionPermissions.ControlInput)) return;
        if (GetNormalizedPoint(e) is { } pt)
        {
            _peer.SendControlJson(new { type = "input", input = new RemoteInputDto("mouse_wheel", pt.x, pt.y, Delta: e.Delta) });
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ChatInputBox.IsFocused) return;
        if (e.Key == Key.F11)
        {
            FullScreenButton_Click(sender, e);
            e.Handled = true;
            return;
        }
        if (!_permissions.HasFlag(SessionPermissions.ControlInput)) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk != 0)
        {
            _peer.SendControlJson(new { type = "input", input = new RemoteInputDto("key_down", Vk: vk) });
            e.Handled = true;
        }
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (ChatInputBox.IsFocused || !_permissions.HasFlag(SessionPermissions.ControlInput)) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk != 0)
        {
            _peer.SendControlJson(new { type = "input", input = new RemoteInputDto("key_up", Vk: vk) });
            e.Handled = true;
        }
    }

    private void ReleaseModifierKeys()
    {
        int[] modifiers = [0xA2, 0xA3, 0xA4, 0xA5, 0xA0, 0xA1, 0x5B, 0x5C];
        foreach (int vk in modifiers)
        {
            _peer.SendControlJson(new { type = "input", input = new RemoteInputDto("key_up", Vk: vk) });
        }
    }

    private void MonitorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MonitorCombo.SelectedItem is MonitorInfoDto mon)
        {
            _peer.SendControlJson(new { type = "switch_monitor", monitorIndex = mon.Index });
        }
    }

    private void SpecialKeysCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpecialKeysCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            if (tag == "remote_restart")
            {
                if (MessageBox.Show(this, "Restart the remote computer?", "Confirm Remote Restart", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                {
                    _peer.SendControlJson(new { type = "remote_restart" });
                }
            }
            else
            {
                _peer.SendControlJson(new { type = "special_key", key = tag });
            }
            SpecialKeysCombo.SelectedIndex = 0;
        }
    }

    private void FullScreenButton_Click(object sender, RoutedEventArgs e)
    {
        _isFullScreen = !_isFullScreen;
        WindowStyle = _isFullScreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        WindowState = _isFullScreen ? WindowState.Maximized : WindowState.Normal;
    }

    private void ChatToggle_Click(object sender, RoutedEventArgs e)
    {
        bool open = ChatColumn.Width.Value == 0;
        ChatColumn.Width = open ? new GridLength(290) : new GridLength(0);
        if (open)
        {
            _unreadChat = 0;
            ChatToggleBtn.Content = "Chat";
        }
    }

    private void FileManagerToggle_Click(object sender, RoutedEventArgs e)
    {
        bool open = FileManagerRow.Height.Value == 0;
        FileManagerRow.Height = open ? new GridLength(290) : new GridLength(0);
    }

    private async void SendChatButton_Click(object sender, RoutedEventArgs e)
    {
        var text = ChatInputBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        ChatInputBox.Clear();

        var msg = new ChatMessageDto(
            Guid.NewGuid().ToString("N"),
            _sessionId,
            _myDeviceId,
            _partnerDeviceId,
            text,
            null,
            null,
            DateTimeOffset.UtcNow);
        ChatMessages.Add(new ChatBubble(msg.MessageId, "You", text, $"{msg.SentUtc.LocalDateTime:HH:mm} • Sent"));
        await _signaling.SendChatMessageAsync(msg);
    }

    private void ChatInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SendChatButton_Click(sender, e);
    }

    private async void ShareFileInChat_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true };
        if (dlg.ShowDialog(this) == true)
        {
            foreach (var file in dlg.FileNames)
            {
                await _fileTransfer.QueueFileUploadAsync(file, RemotePathBox.Text);
                var msg = new ChatMessageDto(
                    Guid.NewGuid().ToString("N"),
                    _sessionId,
                    _myDeviceId,
                    _partnerDeviceId,
                    $"Shared file: {Path.GetFileName(file)}",
                    Path.GetFileName(file),
                    new FileInfo(file).Length,
                    DateTimeOffset.UtcNow);
                await _signaling.SendChatMessageAsync(msg);
            }
        }
    }

    private async void RemoteCanvas_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] items)
        {
            FileManagerRow.Height = new GridLength(290);
            foreach (var path in items)
            {
                if (Directory.Exists(path))
                {
                    await _fileTransfer.QueueFolderUploadAsync(path, RemotePathBox.Text);
                }
                else if (File.Exists(path))
                {
                    await _fileTransfer.QueueFileUploadAsync(path, RemotePathBox.Text);
                }
            }
        }
    }

    private void LoadLocalDirectory(string path)
    {
        var res = RemoteFileManagerService.ExecuteLocal(
            new FileManagerCommandDto(Guid.NewGuid().ToString("N"), "list", path),
            SessionPermissions.All);
        if (res.Success && res.Entries is not null)
        {
            LocalPathBox.Text = res.CurrentPath ?? "";
            LocalFilesGrid.ItemsSource = res.Entries;
        }
    }

    private void LocalFilesGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LocalFilesGrid.SelectedItem is FileEntryDto entry && entry.IsDirectory)
        {
            LoadLocalDirectory(entry.FullPath);
        }
    }

    private void LocalUp_Click(object sender, RoutedEventArgs e)
    {
        var parent = Directory.GetParent(LocalPathBox.Text)?.FullName ?? "";
        LoadLocalDirectory(parent);
    }

    private async void UploadSelected_Click(object sender, RoutedEventArgs e)
    {
        if (LocalFilesGrid.SelectedItem is FileEntryDto entry)
        {
            if (entry.IsDirectory)
            {
                await _fileTransfer.QueueFolderUploadAsync(entry.FullPath, RemotePathBox.Text);
            }
            else
            {
                await _fileTransfer.QueueFileUploadAsync(entry.FullPath, RemotePathBox.Text);
            }
        }
    }

    private void RemoteFilesGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RemoteFilesGrid.SelectedItem is FileEntryDto entry && entry.IsDirectory)
        {
            _peer.SendControlJson(new { type = "fm_cmd", cmd = new FileManagerCommandDto(Guid.NewGuid().ToString("N"), "list", entry.FullPath) });
        }
    }

    private void RemoteUp_Click(object sender, RoutedEventArgs e)
    {
        var parent = string.IsNullOrEmpty(RemotePathBox.Text) ? "" : Path.GetDirectoryName(RemotePathBox.Text) ?? "";
        _peer.SendControlJson(new { type = "fm_cmd", cmd = new FileManagerCommandDto(Guid.NewGuid().ToString("N"), "list", parent) });
    }

    private void RemoteMkdir_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(RemotePathBox.Text)) return;
        _peer.SendControlJson(new
        {
            type = "fm_cmd",
            cmd = new FileManagerCommandDto(Guid.NewGuid().ToString("N"), "mkdir", RemotePathBox.Text, $"NewFolder_{DateTime.Now:HHmmss}")
        });
        _peer.SendControlJson(new { type = "fm_cmd", cmd = new FileManagerCommandDto(Guid.NewGuid().ToString("N"), "list", RemotePathBox.Text) });
    }

    private void RemoteDelete_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteFilesGrid.SelectedItem is FileEntryDto entry)
        {
            if (MessageBox.Show(this, $"Delete remote item '{entry.Name}'?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            {
                _peer.SendControlJson(new { type = "fm_cmd", cmd = new FileManagerCommandDto(Guid.NewGuid().ToString("N"), "delete", entry.FullPath) });
                _peer.SendControlJson(new { type = "fm_cmd", cmd = new FileManagerCommandDto(Guid.NewGuid().ToString("N"), "list", RemotePathBox.Text) });
            }
        }
    }

    private void PauseTransfer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id) _fileTransfer.PauseTransfer(id);
    }

    private void ResumeTransfer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id) _fileTransfer.ResumeTransfer(id);
    }

    private async void CancelTransfer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string id) await _fileTransfer.CancelTransferAsync(id);
    }

    private void DisconnectButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _signaling.ChatMessageReceived -= OnChatReceived;
        _signaling.SessionEnded -= OnSessionEnded;
        await _peer.DisposeAsync();
        if (!_isClosingFromRemote)
        {
            await _signaling.EndSessionAsync(_sessionId, "Controller disconnected.");
        }
    }

    private static string FormatId(string id) =>
        id.Length == 9 ? $"{id[..3]} {id[3..6]} {id[6..9]}" : id;
}
