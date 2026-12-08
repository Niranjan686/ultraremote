using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RelayServer.Data;
using RelayServer.Hubs;

var builder = WebApplication.CreateBuilder(args);

var port = Environment.GetEnvironmentVariable("PORT") ?? "5050";
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddSingleton<AppDataStore>();
builder.Services.AddControllers();
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = true;
    options.MaximumReceiveMessageSize = 8 * 1024 * 1024;
});

var app = builder.Build();

// Ensure AppDataStore initializes on startup
_ = app.Services.GetRequiredService<AppDataStore>();

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(20)
});

var relay = new RelayHub();

var downloadUrl = Environment.GetEnvironmentVariable("DOWNLOAD_EXE_URL")
    ?? "https://github.com/Niranjan686/ultraremote/releases/latest/download/UltraRemote.Client.exe";
var downloadPath = Environment.GetEnvironmentVariable("DOWNLOAD_EXE_PATH")
    ?? Path.Combine(AppContext.BaseDirectory, "downloads", "UltraRemote.Client.exe");

app.MapGet("/health", () => Results.Ok(new
{
    service = "UltraRemote Signaling & API Server",
    storage = "Application JSON File Store",
    status = "running",
    signalRHub = "/hubs/signaling",
    webSocketRelay = "/ws",
    downloadUrl = "/download",
    activeLegacyClients = relay.ClientCount,
    activeLegacySessions = relay.SessionCount
}));

app.MapGet("/", (HttpContext ctx) =>
{
    var accept = ctx.Request.Headers.Accept.ToString();
    if (!accept.Contains("text/html", StringComparison.OrdinalIgnoreCase))
    {
        return Results.Ok(new
        {
            service = "UltraRemote Signaling & API Server",
            storage = "Application JSON File Store",
            status = "running",
            signalRHub = "/hubs/signaling",
            webSocketRelay = "/ws",
            downloadUrl = "/download"
        });
    }

    const string html = """
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>SCANiD Remote Support - Download</title>
  <style>
    body { margin:0; font-family: Segoe UI, Arial, sans-serif; background:#FAF5F9; color:#3B0D2C; display:flex; min-height:100vh; align-items:center; justify-content:center; }
    .card { background:#fff; border:1px solid #E6D2DF; border-top:4px solid #9E1B73; border-radius:12px; padding:36px; max-width:460px; width:90%; text-align:center; box-shadow:0 8px 24px rgba(59,13,44,0.08); }
    h1 { margin:0 0 8px; font-size:24px; color:#9E1B73; }
    p { margin:0 0 24px; color:#6B4C62; font-size:14px; line-height:1.5; }
    .btn { display:inline-block; background:#9E1B73; color:#fff; text-decoration:none; font-weight:600; padding:14px 26px; border-radius:8px; font-size:15px; }
    .btn:hover { background:#7D145A; }
    .tag { display:inline-block; background:#FFF4E8; color:#C45D00; border:1px solid #E8770A; border-radius:12px; padding:4px 12px; font-size:12px; font-weight:600; margin-bottom:14px; }
    .foot { margin-top:20px; font-size:12px; color:#8C6D82; }
  </style>
</head>
<body>
  <div class="card">
    <div class="tag">SCANiD SYSTEMS PVT. LTD.</div>
    <h1>SCANiD Remote Support</h1>
    <p>Download the standalone Windows (64-bit) client to share your screen or connect to a partner.</p>
    <a class="btn" href="/download">Download for Windows (.exe)</a>
    <div class="foot">Relay Server Status: Online</div>
  </div>
</body>
</html>
""";
    return Results.Content(html, "text/html");
});

app.MapGet("/download", () =>
{
    if (File.Exists(downloadPath))
    {
        return Results.File(downloadPath, "application/octet-stream", "SCANiD-Remote-Support.exe");
    }
    return Results.Redirect(downloadUrl, permanent: false);
});

app.MapControllers();
app.MapHub<SignalingHub>("/hubs/signaling");

app.Map("/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync("WebSocket connection required.");
        return;
    }

    using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
    await relay.HandleConnectionAsync(webSocket, context.RequestAborted);
});

app.Run();

sealed class ClientSession
{
    public required string Id { get; init; }
    public required WebSocket Socket { get; init; }
    public string Password { get; set; } = "";
    public string? PeerId { get; set; }
    public bool IsHostInSession { get; set; }
    public SemaphoreSlim SendLock { get; } = new(1, 1);
}

sealed class RelayHub
{
    private readonly ConcurrentDictionary<string, ClientSession> _clients = new();

    public int ClientCount => _clients.Count;
    public int SessionCount => _clients.Values.Count(c => c.PeerId is not null) / 2;

    public async Task HandleConnectionAsync(WebSocket socket, CancellationToken ct)
    {
        ClientSession? session = null;
        var buffer = new byte[1024 * 256];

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
                        await CleanupAsync(session);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var payload = ms.ToArray();

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    if (session?.PeerId is { } peerId && _clients.TryGetValue(peerId, out var peer))
                    {
                        await SendBinaryAsync(peer, payload, ct);
                    }
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var json = Encoding.UTF8.GetString(payload);
                    session = await HandleTextMessageAsync(socket, session, json, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            await CleanupAsync(session);
        }
    }

    private async Task<ClientSession?> HandleTextMessageAsync(
        WebSocket socket,
        ClientSession? session,
        string json,
        CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var type = root.GetProperty("type").GetString();

        switch (type)
        {
            case "register":
            {
                var password = root.TryGetProperty("password", out var pwProp) ? pwProp.GetString() ?? "" : "";
                if (session is not null)
                {
                    session.Password = password;
                    await SendJsonAsync(session, new { type = "registered", id = session.Id }, ct);
                    return session;
                }

                var id = GenerateUniqueId();
                var created = new ClientSession
                {
                    Id = id,
                    Socket = socket,
                    Password = password
                };
                _clients[id] = created;
                await SendJsonAsync(created, new { type = "registered", id }, ct);
                return created;
            }

            case "update_password":
            {
                if (session is not null && root.TryGetProperty("password", out var pwProp))
                {
                    session.Password = pwProp.GetString() ?? "";
                }
                return session;
            }

            case "connect":
            {
                if (session is null)
                {
                    return null;
                }

                var targetId = (root.TryGetProperty("targetId", out var idProp) ? idProp.GetString() ?? "" : "")
                    .Replace(" ", "");
                var password = root.TryGetProperty("password", out var pwProp) ? pwProp.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(targetId) || !_clients.TryGetValue(targetId, out var target))
                {
                    await SendJsonAsync(session, new
                    {
                        type = "connect_result",
                        success = false,
                        error = "Partner ID not found or offline."
                    }, ct);
                    return session;
                }

                if (target.Id == session.Id)
                {
                    await SendJsonAsync(session, new
                    {
                        type = "connect_result",
                        success = false,
                        error = "Cannot connect to your own ID."
                    }, ct);
                    return session;
                }

                if (!string.Equals(target.Password, password, StringComparison.Ordinal))
                {
                    await SendJsonAsync(session, new
                    {
                        type = "connect_result",
                        success = false,
                        error = "Incorrect partner password."
                    }, ct);
                    return session;
                }

                if (target.PeerId is not null || session.PeerId is not null)
                {
                    await SendJsonAsync(session, new
                    {
                        type = "connect_result",
                        success = false,
                        error = "One of the endpoints is already in an active session."
                    }, ct);
                    return session;
                }

                session.PeerId = target.Id;
                session.IsHostInSession = false;
                target.PeerId = session.Id;
                target.IsHostInSession = true;

                await SendJsonAsync(session, new
                {
                    type = "connect_result",
                    success = true,
                    partnerId = target.Id
                }, ct);

                await SendJsonAsync(target, new
                {
                    type = "viewer_connected",
                    partnerId = session.Id
                }, ct);

                return session;
            }

            case "disconnect":
            {
                if (session is not null)
                {
                    await EndPeerSessionAsync(session, "Partner ended the session.");
                }
                return session;
            }

            default:
            {
                if (session?.PeerId is { } peerId && _clients.TryGetValue(peerId, out var peer))
                {
                    await SendTextAsync(peer, json, ct);
                }
                return session;
            }
        }
    }

    private string GenerateUniqueId()
    {
        while (true)
        {
            var value = RandomNumberGenerator.GetInt32(100_000_000, 1_000_000_000).ToString();
            if (!_clients.ContainsKey(value))
            {
                return value;
            }
        }
    }

    private async Task EndPeerSessionAsync(ClientSession session, string reason)
    {
        if (session.PeerId is { } peerId)
        {
            session.PeerId = null;
            session.IsHostInSession = false;

            if (_clients.TryGetValue(peerId, out var peer))
            {
                peer.PeerId = null;
                peer.IsHostInSession = false;
                await SendJsonAsync(peer, new { type = "session_ended", reason }, CancellationToken.None);
            }
        }
    }

    private async Task CleanupAsync(ClientSession? session)
    {
        if (session is null)
        {
            return;
        }

        _clients.TryRemove(session.Id, out _);
        await EndPeerSessionAsync(session, "Partner went offline.");

        if (session.Socket.State == WebSocketState.Open)
        {
            try
            {
                await session.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None);
            }
            catch
            {
            }
        }
    }

    private static Task SendJsonAsync(ClientSession client, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload);
        return SendTextAsync(client, json, ct);
    }

    private static async Task SendTextAsync(ClientSession client, string text, CancellationToken ct)
    {
        if (client.Socket.State != WebSocketState.Open)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        await client.SendLock.WaitAsync(ct);
        try
        {
            if (client.Socket.State == WebSocketState.Open)
            {
                await client.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            }
        }
        finally
        {
            client.SendLock.Release();
        }
    }

    private static async Task SendBinaryAsync(ClientSession client, byte[] data, CancellationToken ct)
    {
        if (client.Socket.State != WebSocketState.Open)
        {
            return;
        }

        await client.SendLock.WaitAsync(ct);
        try
        {
            if (client.Socket.State == WebSocketState.Open)
            {
                await client.Socket.SendAsync(data, WebSocketMessageType.Binary, true, ct);
            }
        }
        finally
        {
            client.SendLock.Release();
        }
    }
}
