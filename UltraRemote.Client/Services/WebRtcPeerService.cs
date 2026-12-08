using System.Text;
using System.Text.Json;
using SIPSorcery.Net;
using UltraRemote.Core.Models;

namespace UltraRemote.Client.Services;

public sealed class WebRtcPeerService : IAsyncDisposable
{
    private readonly SignalingClient _signaling;
    private readonly string _sessionId;
    private readonly string _remoteDeviceId;
    private readonly bool _isOfferer;

    private RTCPeerConnection? _pc;
    private RTCDataChannel? _controlChannel;
    private RTCDataChannel? _videoChannel;
    private RTCDataChannel? _fileChannel;
    private readonly List<SignalingIceDto> _pendingIce = [];
    private bool _remoteDescSet;
    private bool _offerSent;
    private bool _useRelayFallback;
    private bool _connectedInvoked;
    private DateTime _lastPingSentUtc;
    private bool _disposed;

    public string ConnectionMode { get; private set; } = "Negotiating";
    public int RttMs { get; private set; }
    public bool IsVideoReady => _useRelayFallback || _videoChannel?.readyState == RTCDataChannelState.open;
    public bool IsControlReady => _useRelayFallback || _controlChannel?.readyState == RTCDataChannelState.open;
    public bool IsFileReady => _useRelayFallback || _fileChannel?.readyState == RTCDataChannelState.open;
    public ulong VideoBufferedBytes => _useRelayFallback ? 0 : (_videoChannel?.bufferedAmount ?? 0);
    public ulong FileBufferedBytes => _useRelayFallback ? 0 : (_fileChannel?.bufferedAmount ?? 0);

    public event Action<string>? DiagnosticsChanged;
    public event Action<byte[]>? VideoPacketReceived;
    public event Action<byte[]>? FilePacketReceived;
    public event Action<string>? ControlMessageReceived;
    public event Action? Connected;
    public event Action<string>? Disconnected;

    public WebRtcPeerService(
        SignalingClient signaling,
        string sessionId,
        string remoteDeviceId,
        bool isOfferer)
    {
        _signaling = signaling;
        _sessionId = sessionId;
        _remoteDeviceId = remoteDeviceId;
        _isOfferer = isOfferer;

        _signaling.OfferReceived += OnOfferReceived;
        _signaling.AnswerReceived += OnAnswerReceived;
        _signaling.IceCandidateReceived += OnIceCandidateReceived;
        _signaling.PeerReadyReceived += OnPeerReadyReceived;
        _signaling.RelayDataReceived += OnRelayDataReceived;
    }

    private void OnPeerReadyReceived(string sessionId)
    {
        if (sessionId == _sessionId && _isOfferer)
        {
            _ = StartOfferAsync();
        }
    }

    private void OnRelayDataReceived(string sessionId, string channel, byte[] data)
    {
        if (sessionId != _sessionId) return;
        if (!_useRelayFallback && !_connectedInvoked)
        {
            ActivateRelayFallback();
        }

        switch (channel)
        {
            case "control":
                HandleControlBytes(data);
                break;
            case "video":
                VideoPacketReceived?.Invoke(data);
                break;
            case "files":
                FilePacketReceived?.Invoke(data);
                break;
        }
    }

    private void ActivateRelayFallback()
    {
        if (_disposed || _useRelayFallback) return;
        _useRelayFallback = true;
        ConnectionMode = "Relay (NAT Fallback)";
        DiagnosticsChanged?.Invoke(ConnectionMode);
        _ = _signaling.UpdateConnectionModeAsync(_sessionId, ConnectionMode);
        if (!_connectedInvoked)
        {
            _connectedInvoked = true;
            Connected?.Invoke();
        }
    }

    public async Task InitializeAsync(List<IceServerDto> iceServers)
    {
        var rtcIce = iceServers.Select(s => new RTCIceServer
        {
            urls = s.Urls,
            username = s.Username,
            credential = s.Credential
        }).ToList();

        var config = new RTCConfiguration
        {
            iceServers = rtcIce
        };

        _pc = new RTCPeerConnection(config);

        _pc.onicecandidate += candidate =>
        {
            if (candidate is null || string.IsNullOrWhiteSpace(candidate.candidate))
            {
                return;
            }

            if (candidate.candidate.Contains("typ relay", StringComparison.OrdinalIgnoreCase))
            {
                ConnectionMode = "TURN Relay";
            }
            else if (candidate.candidate.Contains("typ srflx", StringComparison.OrdinalIgnoreCase) && ConnectionMode == "Negotiating")
            {
                ConnectionMode = "P2P (STUN)";
            }
            else if (candidate.candidate.Contains("typ host", StringComparison.OrdinalIgnoreCase) && ConnectionMode == "Negotiating")
            {
                ConnectionMode = "P2P (Direct)";
            }

            DiagnosticsChanged?.Invoke(ConnectionMode);
            _ = _signaling.SendIceCandidateAsync(new SignalingIceDto(
                _sessionId,
                _remoteDeviceId,
                candidate.candidate,
                candidate.sdpMid,
                candidate.sdpMLineIndex));
        };

        _pc.onconnectionstatechange += state =>
        {
            if (_useRelayFallback) return;
            DiagnosticsChanged?.Invoke($"{ConnectionMode} • {state}");
            if (state == RTCPeerConnectionState.connected)
            {
                _connectedInvoked = true;
                _ = _signaling.UpdateConnectionModeAsync(_sessionId, ConnectionMode);
                Connected?.Invoke();
            }
            else if (state is RTCPeerConnectionState.failed)
            {
                ActivateRelayFallback();
            }
            else if (state is RTCPeerConnectionState.disconnected or RTCPeerConnectionState.closed)
            {
                Disconnected?.Invoke($"WebRTC {state}");
            }
        };

        // Fallback to Relay if WebRTC P2P cannot punch through symmetric NAT within 6 seconds
        _ = Task.Run(async () =>
        {
            await Task.Delay(6000);
            if (!_disposed && !_connectedInvoked && !IsVideoReady)
            {
                ActivateRelayFallback();
            }
        });

        if (_isOfferer)
        {
            _controlChannel = await _pc.createDataChannel("control", new RTCDataChannelInit { ordered = true });
            _videoChannel = await _pc.createDataChannel("video", new RTCDataChannelInit { ordered = true });
            _fileChannel = await _pc.createDataChannel("files", new RTCDataChannelInit { ordered = true });

            HookControlChannel(_controlChannel);
            HookVideoChannel(_videoChannel);
            HookFileChannel(_fileChannel);
        }
        else
        {
            _pc.ondatachannel += dc =>
            {
                switch (dc.label)
                {
                    case "control":
                        _controlChannel = dc;
                        HookControlChannel(dc);
                        break;
                    case "video":
                        _videoChannel = dc;
                        HookVideoChannel(dc);
                        break;
                    case "files":
                        _fileChannel = dc;
                        HookFileChannel(dc);
                        break;
                }
            };
        }
    }

    public async Task StartOfferAsync()
    {
        if (!_isOfferer || _pc is null || _offerSent)
        {
            return;
        }
        _offerSent = true;
        var offer = _pc.createOffer();
        await _pc.setLocalDescription(offer);
        await _signaling.SendOfferAsync(new SignalingSdpDto(_sessionId, _remoteDeviceId, "offer", offer.sdp));
    }

    private void HookControlChannel(RTCDataChannel dc)
    {
        dc.onmessage += (_, protocol, data) => HandleControlBytes(data);
    }

    private void HandleControlBytes(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);
        if (text == "__ping__")
        {
            SendControlText("__pong__");
            return;
        }
        if (text == "__pong__")
        {
            RttMs = Math.Max(1, (int)(DateTime.UtcNow - _lastPingSentUtc).TotalMilliseconds);
            DiagnosticsChanged?.Invoke($"{ConnectionMode} • {RttMs} ms");
            return;
        }
        ControlMessageReceived?.Invoke(text);
    }

    private void HookVideoChannel(RTCDataChannel dc)
    {
        dc.onmessage += (_, _, data) => VideoPacketReceived?.Invoke(data);
    }

    private void HookFileChannel(RTCDataChannel dc)
    {
        dc.onmessage += (_, _, data) => FilePacketReceived?.Invoke(data);
    }

    public void SendPing()
    {
        if (IsControlReady)
        {
            _lastPingSentUtc = DateTime.UtcNow;
            SendControlText("__ping__");
        }
    }

    public void SendControlJson(object payload)
    {
        SendControlText(JsonSerializer.Serialize(payload));
    }

    public void SendControlText(string text)
    {
        if (_useRelayFallback)
        {
            _ = _signaling.SendRelayDataAsync(_sessionId, _remoteDeviceId, "control", Encoding.UTF8.GetBytes(text));
            return;
        }
        if (_controlChannel?.readyState == RTCDataChannelState.open)
        {
            _controlChannel.send(text);
        }
    }

    public bool TrySendVideoPacket(byte[] packet, ulong maxBufferedBytes = 1024 * 1024)
    {
        if (_useRelayFallback)
        {
            _ = _signaling.SendRelayDataAsync(_sessionId, _remoteDeviceId, "video", packet);
            return true;
        }
        if (_videoChannel?.readyState != RTCDataChannelState.open)
        {
            return false;
        }
        if (_videoChannel.bufferedAmount > maxBufferedBytes)
        {
            return false;
        }
        _videoChannel.send(packet);
        return true;
    }

    public async Task SendFilePacketWithBackpressureAsync(byte[] packet, CancellationToken ct)
    {
        if (_useRelayFallback)
        {
            await _signaling.SendRelayDataAsync(_sessionId, _remoteDeviceId, "files", packet);
            return;
        }
        if (_fileChannel?.readyState != RTCDataChannelState.open)
        {
            throw new InvalidOperationException("WebRTC file channel is not open.");
        }

        while (_fileChannel.bufferedAmount > 4 * 1024 * 1024)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(10, ct);
        }

        _fileChannel.send(packet);
    }

    private async void OnOfferReceived(SignalingSdpDto dto)
    {
        if (_pc is null || dto.SessionId != _sessionId)
        {
            return;
        }

        var result = _pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.offer,
            sdp = dto.Sdp
        });

        if (result == SetDescriptionResultEnum.OK)
        {
            _remoteDescSet = true;
            FlushPendingIce();
            var answer = _pc.createAnswer();
            await _pc.setLocalDescription(answer);
            await _signaling.SendAnswerAsync(new SignalingSdpDto(_sessionId, _remoteDeviceId, "answer", answer.sdp));
        }
    }

    private void OnAnswerReceived(SignalingSdpDto dto)
    {
        if (_pc is null || dto.SessionId != _sessionId)
        {
            return;
        }

        var res = _pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = dto.Sdp
        });
        if (res == SetDescriptionResultEnum.OK)
        {
            _remoteDescSet = true;
            FlushPendingIce();
        }
    }

    private void OnIceCandidateReceived(SignalingIceDto dto)
    {
        if (_pc is null || dto.SessionId != _sessionId)
        {
            return;
        }

        if (!_remoteDescSet)
        {
            lock (_pendingIce) _pendingIce.Add(dto);
            return;
        }

        AddIce(dto);
    }

    private void FlushPendingIce()
    {
        List<SignalingIceDto> copy;
        lock (_pendingIce)
        {
            copy = [.. _pendingIce];
            _pendingIce.Clear();
        }
        foreach (var dto in copy) AddIce(dto);
    }

    private void AddIce(SignalingIceDto dto)
    {
        _pc?.addIceCandidate(new RTCIceCandidateInit
        {
            candidate = dto.Candidate,
            sdpMid = dto.SdpMid,
            sdpMLineIndex = (ushort)dto.SdpMLineIndex
        });
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }
        _disposed = true;

        _signaling.OfferReceived -= OnOfferReceived;
        _signaling.AnswerReceived -= OnAnswerReceived;
        _signaling.IceCandidateReceived -= OnIceCandidateReceived;
        _signaling.PeerReadyReceived -= OnPeerReadyReceived;
        _signaling.RelayDataReceived -= OnRelayDataReceived;

        try { _controlChannel?.close(); } catch { }
        try { _videoChannel?.close(); } catch { }
        try { _fileChannel?.close(); } catch { }
        try { _pc?.close(); } catch { }
        _pc?.Dispose();
        return ValueTask.CompletedTask;
    }
}
