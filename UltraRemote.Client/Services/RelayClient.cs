using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace UltraRemote.Client.Services;

public sealed record RemoteInputEvent(
    string Kind,
    double X = 0,
    double Y = 0,
    string? Button = null,
    int Delta = 0,
    int Vk = 0);

public sealed class RelayClient : IAsyncDisposable
{
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public bool IsConnected => _socket?.State == WebSocketState.Open;
    public string? MyId { get; private set; }

    public event Action<string>? Registered;
    public event Action<bool, string?, string?>? ConnectResult;
    public event Action<string>? ViewerConnected;
    public event Action<string>? SessionEnded;
    public event Action<byte[]>? FrameReceived;
    public event Action<RemoteInputEvent>? InputReceived;
    public event Action<int, int>? QualityRequested;
    public event Action<string>? ClipboardTextReceived;
    public event Action<string, int>? ClipboardFilesBeginReceived;
    public event Action<string, string, int, int, int, string>? ClipboardFileChunkReceived;
    public event Action<string>? ClipboardFilesEndReceived;
    public event Action<string>? ConnectionStateChanged;

    public async Task ConnectToRelayAsync(string relayUrl, string password)
    {
        await DisconnectFromRelayAsync();

        var socket = new ClientWebSocket();
        var cts = new CancellationTokenSource();
        _socket = socket;
        _cts = cts;

        ConnectionStateChanged?.Invoke("Connecting to relay...");
        await socket.ConnectAsync(new Uri(relayUrl), cts.Token);
        ConnectionStateChanged?.Invoke("Online");

        _ = Task.Run(() => ReceiveLoopAsync(socket, cts.Token));

        await SendJsonAsync(new { type = "register", password });
    }

    public Task UpdatePasswordAsync(string password) =>
        SendJsonAsync(new { type = "update_password", password });

    public Task ConnectToPartnerAsync(string targetId, string password) =>
        SendJsonAsync(new { type = "connect", targetId, password });

    public Task DisconnectSessionAsync() =>
        SendJsonAsync(new { type = "disconnect" });

    public Task SendInputAsync(RemoteInputEvent input) =>
        SendJsonAsync(new
        {
            type = "input",
            kind = input.Kind,
            x = input.X,
            y = input.Y,
            button = input.Button,
            delta = input.Delta,
            vk = input.Vk
        });

    public Task SendQualityAsync(int fps, int jpegQuality) =>
        SendJsonAsync(new { type = "quality", fps, jpegQuality });

    public Task SendClipboardTextAsync(string text) =>
        SendJsonAsync(new { type = "clipboard_text", text });

    public Task SendClipboardFilesBeginAsync(string batchId, int count) =>
        SendJsonAsync(new { type = "clipboard_files_begin", batchId, count });

    public Task SendClipboardFileChunkAsync(
        string batchId,
        string fileName,
        int fileIndex,
        int chunkIndex,
        int totalChunks,
        string base64Data) =>
        SendJsonAsync(new
        {
            type = "clipboard_file_chunk",
            batchId,
            fileName,
            fileIndex,
            chunkIndex,
            totalChunks,
            data = base64Data
        });

    public Task SendClipboardFilesEndAsync(string batchId) =>
        SendJsonAsync(new { type = "clipboard_files_end", batchId });

    public async Task SendFrameAsync(byte[] framePacket, CancellationToken ct = default)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            return;
        }

        await _sendLock.WaitAsync(ct);
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(framePacket, WebSocketMessageType.Binary, true, ct);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task SendJsonAsync(object payload)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await _sendLock.WaitAsync();
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[1024 * 512];
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        ConnectionStateChanged?.Invoke("Offline");
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var data = ms.ToArray();
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    FrameReceived?.Invoke(data);
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    HandleTextMessage(Encoding.UTF8.GetString(data));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ConnectionStateChanged?.Invoke($"Disconnected ({ex.Message})");
        }
    }

    private void HandleTextMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeProp))
        {
            return;
        }

        switch (typeProp.GetString())
        {
            case "registered":
                MyId = root.GetProperty("id").GetString();
                if (MyId is not null)
                {
                    Registered?.Invoke(MyId);
                }
                break;

            case "connect_result":
            {
                var success = root.GetProperty("success").GetBoolean();
                var partnerId = root.TryGetProperty("partnerId", out var p) ? p.GetString() : null;
                var error = root.TryGetProperty("error", out var e) ? e.GetString() : null;
                ConnectResult?.Invoke(success, partnerId, error);
                break;
            }

            case "viewer_connected":
            {
                var partnerId = root.GetProperty("partnerId").GetString() ?? "Unknown";
                ViewerConnected?.Invoke(partnerId);
                break;
            }

            case "session_ended":
            {
                var reason = root.TryGetProperty("reason", out var r) ? r.GetString() ?? "Session ended." : "Session ended.";
                SessionEnded?.Invoke(reason);
                break;
            }

            case "input":
            {
                var kind = root.GetProperty("kind").GetString() ?? "";
                var x = root.TryGetProperty("x", out var xp) ? xp.GetDouble() : 0;
                var y = root.TryGetProperty("y", out var yp) ? yp.GetDouble() : 0;
                var button = root.TryGetProperty("button", out var bp) ? bp.GetString() : null;
                var delta = root.TryGetProperty("delta", out var dp) ? dp.GetInt32() : 0;
                var vk = root.TryGetProperty("vk", out var vp) ? vp.GetInt32() : 0;
                InputReceived?.Invoke(new RemoteInputEvent(kind, x, y, button, delta, vk));
                break;
            }

            case "quality":
            {
                var fps = root.TryGetProperty("fps", out var fp) ? fp.GetInt32() : 15;
                var jq = root.TryGetProperty("jpegQuality", out var qp) ? qp.GetInt32() : 65;
                QualityRequested?.Invoke(fps, jq);
                break;
            }

            case "clipboard_text":
            {
                var text = root.TryGetProperty("text", out var tp) ? tp.GetString() : null;
                if (text is not null)
                {
                    ClipboardTextReceived?.Invoke(text);
                }
                break;
            }

            case "clipboard_files_begin":
            {
                var batchId = root.GetProperty("batchId").GetString() ?? "";
                var count = root.GetProperty("count").GetInt32();
                ClipboardFilesBeginReceived?.Invoke(batchId, count);
                break;
            }

            case "clipboard_file_chunk":
            {
                var batchId = root.GetProperty("batchId").GetString() ?? "";
                var fileName = root.GetProperty("fileName").GetString() ?? "file";
                var fileIndex = root.GetProperty("fileIndex").GetInt32();
                var chunkIndex = root.GetProperty("chunkIndex").GetInt32();
                var totalChunks = root.GetProperty("totalChunks").GetInt32();
                var data = root.GetProperty("data").GetString() ?? "";
                ClipboardFileChunkReceived?.Invoke(batchId, fileName, fileIndex, chunkIndex, totalChunks, data);
                break;
            }

            case "clipboard_files_end":
            {
                var batchId = root.GetProperty("batchId").GetString() ?? "";
                ClipboardFilesEndReceived?.Invoke(batchId);
                break;
            }
        }
    }

    public async Task DisconnectFromRelayAsync()
    {
        MyId = null;
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
            _cts = null;
        }

        if (_socket is not null)
        {
            try
            {
                if (_socket.State == WebSocketState.Open)
                {
                    await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
                }
            }
            catch
            {
            }
            _socket.Dispose();
            _socket = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectFromRelayAsync();
        _sendLock.Dispose();
    }
}
