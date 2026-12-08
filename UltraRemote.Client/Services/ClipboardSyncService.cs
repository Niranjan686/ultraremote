using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace UltraRemote.Client.Services;

public sealed class ClipboardSyncService : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int ChunkSizeBytes = 128 * 1024;
    private const long MaxFileSizeBytes = 100 * 1024 * 1024;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private readonly Window _window;
    private readonly RelayClient _relay;
    private readonly string _receiveRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "SCANiD_Received");
    private readonly ConcurrentDictionary<string, List<string>> _incomingBatches = new();

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _isActive;
    private bool _isApplyingRemote;
    private DateTime _ignoreLocalUntilUtc = DateTime.MinValue;
    private string? _lastRemoteText;
    private string? _lastSentText;
    private string? _lastSentFilesKey;
    private bool _disposed;

    public event Action<string>? StatusChanged;

    public ClipboardSyncService(Window window, RelayClient relay)
    {
        _window = window;
        _relay = relay;

        _relay.ClipboardTextReceived += OnClipboardTextReceived;
        _relay.ClipboardFilesBeginReceived += OnClipboardFilesBeginReceived;
        _relay.ClipboardFileChunkReceived += OnClipboardFileChunkReceived;
        _relay.ClipboardFilesEndReceived += OnClipboardFilesEndReceived;
    }

    public void Start()
    {
        if (_isActive || _disposed)
        {
            return;
        }

        _window.Dispatcher.Invoke(() =>
        {
            _hwnd = new WindowInteropHelper(_window).EnsureHandle();
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WndProc);
            AddClipboardFormatListener(_hwnd);
            _isActive = true;
            SyncNow();
        });
    }

    public void SyncNow()
    {
        if (!_isActive || _disposed)
        {
            return;
        }

        _window.Dispatcher.BeginInvoke(HandleLocalClipboardChanged);
    }

    public void Stop()
    {
        if (!_isActive)
        {
            return;
        }

        _isActive = false;
        _window.Dispatcher.Invoke(() =>
        {
            if (_hwnd != IntPtr.Zero)
            {
                RemoveClipboardFormatListener(_hwnd);
            }
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;
        });
    }

    public Task SendFilesDirectAsync(IEnumerable<string> filePaths)
    {
        var valid = filePaths.Where(File.Exists).ToList();
        if (valid.Count == 0)
        {
            StatusChanged?.Invoke("No valid files selected.");
            return Task.CompletedTask;
        }

        var oversized = valid.FirstOrDefault(f => new FileInfo(f).Length > MaxFileSizeBytes);
        if (oversized is not null)
        {
            StatusChanged?.Invoke($"File too large (max 100 MB): {Path.GetFileName(oversized)}");
            return Task.CompletedTask;
        }

        return SendFilesAsync(valid);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE && _isActive)
        {
            HandleLocalClipboardChanged();
        }
        return IntPtr.Zero;
    }

    private void HandleLocalClipboardChanged()
    {
        if (_isApplyingRemote || DateTime.UtcNow < _ignoreLocalUntilUtc || !_relay.IsConnected)
        {
            return;
        }

        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var dropList = Clipboard.GetFileDropList();
                var files = new List<string>();
                foreach (string? path in dropList)
                {
                    if (string.IsNullOrWhiteSpace(path))
                    {
                        continue;
                    }

                    if (Directory.Exists(path))
                    {
                        StatusChanged?.Invoke("Folders cannot be copy-pasted directly; select files.");
                        continue;
                    }

                    if (File.Exists(path))
                    {
                        var info = new FileInfo(path);
                        if (info.Length > MaxFileSizeBytes)
                        {
                            StatusChanged?.Invoke($"Skipped {Path.GetFileName(path)} (>100 MB)");
                            continue;
                        }
                        files.Add(path);
                    }
                }

                if (files.Count > 0)
                {
                    var key = string.Join("|", files.Select(f => $"{f}:{new FileInfo(f).Length}"));
                    if (key == _lastSentFilesKey)
                    {
                        return;
                    }
                    _lastSentFilesKey = key;
                    _ = SendFilesAsync(files);
                    return;
                }
            }

            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (!string.IsNullOrEmpty(text) && text != _lastRemoteText && text != _lastSentText)
                {
                    _lastSentText = text;
                    _ = _relay.SendClipboardTextAsync(text);
                    StatusChanged?.Invoke("Text synced to clipboard");
                }
            }
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Clipboard read retry: {ex.Message}");
        }
    }

    private async Task SendFilesAsync(List<string> files)
    {
        try
        {
            var batchId = Guid.NewGuid().ToString("N")[..12];
            StatusChanged?.Invoke($"Sending {files.Count} file(s)...");
            await _relay.SendClipboardFilesBeginAsync(batchId, files.Count);

            var buffer = new byte[ChunkSizeBytes];
            for (int fileIdx = 0; fileIdx < files.Count; fileIdx++)
            {
                var path = files[fileIdx];
                var fileName = Path.GetFileName(path);
                await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int totalChunks = Math.Max(1, (int)Math.Ceiling(fs.Length / (double)ChunkSizeBytes));

                if (fs.Length == 0)
                {
                    await _relay.SendClipboardFileChunkAsync(batchId, fileName, fileIdx, 0, 1, "");
                    continue;
                }

                int chunkIdx = 0;
                int bytesRead;
                while ((bytesRead = await fs.ReadAsync(buffer)) > 0)
                {
                    var b64 = Convert.ToBase64String(buffer, 0, bytesRead);
                    await _relay.SendClipboardFileChunkAsync(batchId, fileName, fileIdx, chunkIdx, totalChunks, b64);
                    chunkIdx++;
                }
            }

            await _relay.SendClipboardFilesEndAsync(batchId);
            StatusChanged?.Invoke($"Sent {files.Count} file(s) — ready to Ctrl+V");
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"File send failed: {ex.Message}");
        }
    }

    private void OnClipboardTextReceived(string text)
    {
        if (!_isActive)
        {
            return;
        }

        _window.Dispatcher.BeginInvoke(async () =>
        {
            _isApplyingRemote = true;
            _ignoreLocalUntilUtc = DateTime.UtcNow.AddMilliseconds(600);
            _lastRemoteText = text;
            try
            {
                await RetryClipboardAsync(() => Clipboard.SetText(text));
                StatusChanged?.Invoke("Received text to clipboard");
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"Clipboard text error: {ex.Message}");
            }
            finally
            {
                _isApplyingRemote = false;
            }
        });
    }

    private void OnClipboardFilesBeginReceived(string batchId, int count)
    {
        if (!_isActive)
        {
            return;
        }

        var dir = Path.Combine(_receiveRoot, batchId);
        Directory.CreateDirectory(dir);
        _incomingBatches[batchId] = new List<string>();
        StatusChanged?.Invoke($"Receiving {count} file(s)...");
    }

    private void OnClipboardFileChunkReceived(
        string batchId,
        string fileName,
        int fileIndex,
        int chunkIndex,
        int totalChunks,
        string base64Data)
    {
        if (!_isActive)
        {
            return;
        }

        var dir = Path.Combine(_receiveRoot, batchId);
        Directory.CreateDirectory(dir);
        var safeName = Path.GetFileName(fileName);
        var destPath = Path.Combine(dir, safeName);

        var bytes = string.IsNullOrEmpty(base64Data)
            ? Array.Empty<byte>()
            : Convert.FromBase64String(base64Data);

        var mode = chunkIndex == 0 ? FileMode.Create : FileMode.Append;
        using (var fs = new FileStream(destPath, mode, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
        }

        if (_incomingBatches.TryGetValue(batchId, out var list) && !list.Contains(destPath))
        {
            list.Add(destPath);
        }
    }

    private void OnClipboardFilesEndReceived(string batchId)
    {
        if (!_isActive || !_incomingBatches.TryRemove(batchId, out var paths) || paths.Count == 0)
        {
            return;
        }

        _window.Dispatcher.BeginInvoke(async () =>
        {
            _isApplyingRemote = true;
            _ignoreLocalUntilUtc = DateTime.UtcNow.AddMilliseconds(800);
            try
            {
                var dropList = new StringCollection();
                foreach (var p in paths)
                {
                    if (File.Exists(p))
                    {
                        dropList.Add(p);
                    }
                }

                if (dropList.Count > 0)
                {
                    _lastSentFilesKey = string.Join("|", paths.Where(File.Exists).Select(f => $"{f}:{new FileInfo(f).Length}"));
                    await RetryClipboardAsync(() => Clipboard.SetFileDropList(dropList));
                    StatusChanged?.Invoke($"Received {dropList.Count} file(s) (ready to paste & saved in Downloads\\SCANiD_Received)");
                }
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"Clipboard file error: {ex.Message}");
            }
            finally
            {
                _isApplyingRemote = false;
            }
        });
    }

    private static async Task RetryClipboardAsync(Action action)
    {
        Exception? last = null;
        for (int i = 0; i < 6; i++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(40);
            }
        }
        if (last is not null)
        {
            throw last;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Stop();

        _relay.ClipboardTextReceived -= OnClipboardTextReceived;
        _relay.ClipboardFilesBeginReceived -= OnClipboardFilesBeginReceived;
        _relay.ClipboardFileChunkReceived -= OnClipboardFileChunkReceived;
        _relay.ClipboardFilesEndReceived -= OnClipboardFilesEndReceived;
    }
}
