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
    private DateTime _lastPingSentUtc;
    private bool _disposed;

    public string ConnectionMode { get; private set; } = "Negotiating";
    public int RttMs { get; private set; }
    public bool IsVideoReady => _videoChannel?.readyState == RTCDataChannelState.open;
    public bool IsControlReady => _controlChannel?.readyState == RTCDataChannelState.open;
    public bool IsFileReady => _fileChannel?.readyState == RTCDataChannelState.open;
    public ulong VideoBufferedBytes => _videoChannel?.bufferedAmount ?? 0;
    public ulong FileBufferedBytes => _fileChannel?.bufferedAmount ?? 0;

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
            DiagnosticsChanged?.Invoke($"{ConnectionMode} • {state}");
            if (state == RTCPeerConnectionState.connected)
            {
                _ = _signaling.UpdateConnectionModeAsync(_sessionId, ConnectionMode);
                Connected?.Invoke();
            }
            else if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.disconnected or RTCPeerConnectionState.closed)
            {
                Disconnected?.Invoke($"WebRTC {state}");
            }
        };

        if (_isOfferer)
        {
            _controlChannel = await _pc.createDataChannel("control", new RTCDataChannelInit { ordered = true });
            _videoChannel = await _pc.createDataChannel("video", new RTCDataChannelInit { ordered = true });
            _fileChannel = await _pc.createDataChannel("files", new RTCDataChannelInit { ordered = true });

            HookControlChannel(_controlChannel);
            HookVideoChannel(_videoChannel);
            HookFileChannel(_fileChannel);

            var offer = _pc.createOffer();
            await _pc.setLocalDescription(offer);
            await _signaling.SendOfferAsync(new SignalingSdpDto(_sessionId, _remoteDeviceId, "offer", offer.sdp));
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

    private void HookControlChannel(RTCDataChannel dc)
    {
        dc.onmessage += (_, protocol, data) =>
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
        };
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
        if (_controlChannel?.readyState == RTCDataChannelState.open)
        {
            _controlChannel.send(text);
        }
    }

    public bool TrySendVideoPacket(byte[] packet, ulong maxBufferedBytes = 1024 * 1024)
    {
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

        _pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = dto.Sdp
        });
    }

    private void OnIceCandidateReceived(SignalingIceDto dto)
    {
        if (_pc is null || dto.SessionId != _sessionId)
        {
            return;
        }

        _pc.addIceCandidate(new RTCIceCandidateInit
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

        try { _controlChannel?.close(); } catch { }
        try { _videoChannel?.close(); } catch { }
        try { _fileChannel?.close(); } catch { }
        try { _pc?.close(); } catch { }
        _pc?.Dispose();
        return ValueTask.CompletedTask;
    }
}
