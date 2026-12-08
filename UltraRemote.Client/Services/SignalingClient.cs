using Microsoft.AspNetCore.SignalR.Client;
using UltraRemote.Core.Models;

namespace UltraRemote.Client.Services;

public sealed class SignalingClient : IAsyncDisposable
{
    private HubConnection? _hub;
    private string? _deviceId;

    public bool IsConnected => _hub?.State == HubConnectionState.Connected;

    public event Action<string>? StateChanged;
    public event Action<string, string>? IncomingConnectionRequest;
    public event Action<string>? WaitingForApproval;
    public event Action<string, string, SessionPermissions>? ConnectionApproved;
    public event Action<string, string>? ConnectionRejected;
    public event Action<string, string, SessionPermissions>? HostSessionStarted;
    public event Action<SignalingSdpDto>? OfferReceived;
    public event Action<SignalingSdpDto>? AnswerReceived;
    public event Action<SignalingIceDto>? IceCandidateReceived;
    public event Action<string>? PeerReadyReceived;
    public event Action<string, string, byte[]>? RelayDataReceived;
    public event Action<ChatMessageDto>? ChatMessageReceived;
    public event Action<string, string>? ChatDeliveryAck;
    public event Action<string, string>? SessionEnded;

    public async Task ConnectAsync(string serverBaseUrl, string deviceId, CancellationToken ct = default)
    {
        await DisconnectAsync();
        _deviceId = deviceId;

        var hubUrl = $"{serverBaseUrl.TrimEnd('/')}/hubs/signaling";
        var hub = new HubConnectionBuilder()
            .WithUrl(hubUrl)
            .WithAutomaticReconnect([TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)])
            .Build();

        hub.Reconnecting += _ =>
        {
            StateChanged?.Invoke("Reconnecting...");
            return Task.CompletedTask;
        };

        hub.Reconnected += async _ =>
        {
            StateChanged?.Invoke("Online");
            if (_deviceId is not null)
            {
                await hub.InvokeAsync("RegisterOnline", _deviceId);
            }
        };

        hub.Closed += ex =>
        {
            StateChanged?.Invoke(ex is null ? "Offline" : $"Offline ({ex.Message})");
            return Task.CompletedTask;
        };

        hub.On<IncomingRequestPayload>("IncomingConnectionRequest", p =>
            IncomingConnectionRequest?.Invoke(p.SessionId, p.ControllerDeviceId));

        hub.On<string>("WaitingForApproval", sid =>
            WaitingForApproval?.Invoke(sid));

        hub.On<ApprovedPayload>("ConnectionApproved", p =>
            ConnectionApproved?.Invoke(p.SessionId, p.HostDeviceId, p.GrantedPermissions));

        hub.On<string, string>("ConnectionRejected", (sid, err) =>
            ConnectionRejected?.Invoke(sid, err));

        hub.On<HostStartedPayload>("HostSessionStarted", p =>
            HostSessionStarted?.Invoke(p.SessionId, p.ControllerDeviceId, p.GrantedPermissions));

        hub.On<SignalingSdpDto>("ReceiveOffer", dto => OfferReceived?.Invoke(dto));
        hub.On<SignalingSdpDto>("ReceiveAnswer", dto => AnswerReceived?.Invoke(dto));
        hub.On<SignalingIceDto>("ReceiveIceCandidate", dto => IceCandidateReceived?.Invoke(dto));
        hub.On<string>("ReceivePeerReady", sid => PeerReadyReceived?.Invoke(sid));
        hub.On<string, string, byte[]>("ReceiveRelayData", (sid, ch, data) => RelayDataReceived?.Invoke(sid, ch, data));
        hub.On<ChatMessageDto>("ReceiveChatMessage", msg => ChatMessageReceived?.Invoke(msg));
        hub.On<string, string>("ChatDeliveryAck", (mid, status) => ChatDeliveryAck?.Invoke(mid, status));
        hub.On<string, string>("SessionEnded", (sid, reason) => SessionEnded?.Invoke(sid, reason));

        _hub = hub;
        StateChanged?.Invoke("Connecting...");
        await hub.StartAsync(ct);
        await hub.InvokeAsync("RegisterOnline", deviceId, ct);
        StateChanged?.Invoke("Online");
    }

    public Task RequestConnectionAsync(ConnectionRequestDto req) =>
        _hub is null ? Task.CompletedTask : _hub.InvokeAsync("RequestConnection", req);

    public Task RespondConnectionApprovalAsync(ConnectionApprovalDto approval) =>
        _hub is null ? Task.CompletedTask : _hub.InvokeAsync("RespondConnectionApproval", approval);

    public Task SendOfferAsync(SignalingSdpDto dto) =>
        _hub is null ? Task.CompletedTask : _hub.InvokeAsync("SendOffer", dto);

    public Task SendAnswerAsync(SignalingSdpDto dto) =>
        _hub is null ? Task.CompletedTask : _hub.InvokeAsync("SendAnswer", dto);

    public Task SendIceCandidateAsync(SignalingIceDto dto) =>
        _hub is null ? Task.CompletedTask : _hub.InvokeAsync("SendIceCandidate", dto);

    public Task SendPeerReadyAsync(string sessionId, string targetDeviceId) =>
        _hub is null ? Task.CompletedTask : _hub.InvokeAsync("SendPeerReady", sessionId, targetDeviceId);

    public Task SendRelayDataAsync(string sessionId, string targetDeviceId, string channel, byte[] data) =>
        _hub is null ? Task.CompletedTask : _hub.InvokeAsync("RelaySessionData", sessionId, targetDeviceId, channel, data);

    public Task UpdateConnectionModeAsync(string sessionId, string mode) =>
        _hub is null ? Task.CompletedTask : _hub.InvokeAsync("UpdateConnectionMode", sessionId, mode);

    public Task SendChatMessageAsync(ChatMessageDto msg) =>
        _hub is null ? Task.CompletedTask : _hub.InvokeAsync("SendChatMessage", msg);

    public Task EndSessionAsync(string sessionId, string reason) =>
        _hub is null ? Task.CompletedTask : _hub.InvokeAsync("EndSession", sessionId, reason);

    public async Task DisconnectAsync()
    {
        if (_hub is not null)
        {
            try
            {
                await _hub.DisposeAsync();
            }
            catch
            {
            }
            _hub = null;
        }
    }

    public ValueTask DisposeAsync() => new(DisconnectAsync());

    private sealed record IncomingRequestPayload(string SessionId, string ControllerDeviceId);
    private sealed record ApprovedPayload(string SessionId, string HostDeviceId, SessionPermissions GrantedPermissions);
    private sealed record HostStartedPayload(string SessionId, string ControllerDeviceId, SessionPermissions GrantedPermissions);
}
