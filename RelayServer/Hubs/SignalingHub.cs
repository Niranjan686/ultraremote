using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using RelayServer.Data;
using RelayServer.Security;
using UltraRemote.Core.Models;

namespace RelayServer.Hubs;

public sealed class SignalingHub(AppDataStore store) : Hub
{
    private static readonly ConcurrentDictionary<string, string> DeviceToConnection = new();
    private static readonly ConcurrentDictionary<string, string> ConnectionToDevice = new();
    private static readonly ConcurrentDictionary<string, PendingSession> PendingSessions = new();
    private static readonly ConcurrentDictionary<string, ActiveSessionState> ActiveSessions = new();

    private sealed record PendingSession(
        string SessionId,
        string ControllerDeviceId,
        string HostDeviceId,
        DateTimeOffset CreatedUtc);

    private sealed record ActiveSessionState(
        string SessionId,
        string HostDeviceId,
        string ControllerDeviceId);

    public async Task RegisterOnline(string deviceId)
    {
        DeviceToConnection[deviceId] = Context.ConnectionId;
        ConnectionToDevice[Context.ConnectionId] = deviceId;

        await store.WriteAsync(state =>
        {
            var device = state.Devices.FirstOrDefault(d => d.DeviceId == deviceId);
            if (device is not null)
            {
                device.LastSeenUtc = DateTimeOffset.UtcNow;
            }
        });
    }

    public async Task RequestConnection(ConnectionRequestDto req)
    {
        if (req.ControllerDeviceId == req.HostDeviceId)
        {
            await Clients.Caller.SendAsync("ConnectionRejected", req.SessionId, "Cannot connect to your own Device ID.");
            return;
        }

        if (!DeviceToConnection.TryGetValue(req.HostDeviceId, out var hostConnId))
        {
            await Clients.Caller.SendAsync("ConnectionRejected", req.SessionId, "Partner device is currently offline.");
            return;
        }

        var check = await store.WriteAsync<(bool Allowed, bool NeedsApproval, SessionPermissions Permissions, string? Error)>(state =>
        {
            var host = state.Devices.FirstOrDefault(d => d.DeviceId == req.HostDeviceId);
            if (host is null)
            {
                return (false, false, SessionPermissions.None, "Target Device ID does not exist.");
            }

            if (host.LockoutUntilUtc is { } lockout && lockout > DateTimeOffset.UtcNow)
            {
                return (false, false, SessionPermissions.None, "Too many failed attempts. Try again shortly.");
            }

            bool validPermanent = PasswordHasher.VerifySecret(req.Password, host.PasswordHash, host.PasswordSalt);
            bool validTemp = host.TempPasswordHash is not null
                && host.TempPasswordSalt is not null
                && host.TempPasswordExpiresUtc > DateTimeOffset.UtcNow
                && PasswordHasher.VerifySecret(req.Password, host.TempPasswordHash, host.TempPasswordSalt);

            if (!validPermanent && !validTemp)
            {
                host.FailedAttempts++;
                if (host.FailedAttempts >= 5)
                {
                    host.LockoutUntilUtc = DateTimeOffset.UtcNow.AddMinutes(2);
                    host.FailedAttempts = 0;
                }
                state.AuditLogs.Add(new AuditLogEntity
                {
                    DeviceId = host.DeviceId,
                    EventType = "AuthFailed",
                    ActorDeviceId = req.ControllerDeviceId,
                    Details = "Incorrect password attempt."
                });
                return (false, false, SessionPermissions.None, "Incorrect partner password.");
            }

            host.FailedAttempts = 0;
            host.LockoutUntilUtc = null;

            var trusted = state.TrustedDevices.FirstOrDefault(
                t => t.HostDeviceId == host.DeviceId && t.ControllerDeviceId == req.ControllerDeviceId && !t.Revoked);

            if (trusted is not null && (!host.RequireApproval || host.AllowUnattended || req.IsTrustedReconnect))
            {
                return (true, false, trusted.Permissions, null);
            }

            if (!host.RequireApproval)
            {
                return (true, false, SessionPermissions.All, null);
            }

            return (true, true, SessionPermissions.All, null);
        });

        if (!check.Allowed)
        {
            await Clients.Caller.SendAsync("ConnectionRejected", req.SessionId, check.Error ?? "Connection rejected.");
            return;
        }

        if (!check.NeedsApproval)
        {
            await StartApprovedSessionAsync(req.SessionId, req.HostDeviceId, req.ControllerDeviceId, check.Permissions);
            return;
        }

        PendingSessions[req.SessionId] = new PendingSession(
            req.SessionId,
            req.ControllerDeviceId,
            req.HostDeviceId,
            DateTimeOffset.UtcNow);

        await Clients.Client(hostConnId).SendAsync("IncomingConnectionRequest", new
        {
            req.SessionId,
            req.ControllerDeviceId
        });

        await Clients.Caller.SendAsync("WaitingForApproval", req.SessionId);
    }

    public async Task RespondConnectionApproval(ConnectionApprovalDto approval)
    {
        if (!PendingSessions.TryRemove(approval.SessionId, out var pending))
        {
            return;
        }

        if (!approval.Approved)
        {
            await store.WriteAsync(state =>
            {
                state.AuditLogs.Add(new AuditLogEntity
                {
                    DeviceId = pending.HostDeviceId,
                    EventType = "SessionDenied",
                    ActorDeviceId = pending.ControllerDeviceId,
                    Details = approval.Reason ?? "Host declined incoming connection."
                });
            });

            if (DeviceToConnection.TryGetValue(pending.ControllerDeviceId, out var ctrlConn))
            {
                await Clients.Client(ctrlConn).SendAsync("ConnectionRejected", approval.SessionId, approval.Reason ?? "Partner declined the connection.");
            }
            return;
        }

        await StartApprovedSessionAsync(
            pending.SessionId,
            pending.HostDeviceId,
            pending.ControllerDeviceId,
            approval.GrantedPermissions);
    }

    private async Task StartApprovedSessionAsync(
        string sessionId,
        string hostDeviceId,
        string controllerDeviceId,
        SessionPermissions permissions)
    {
        ActiveSessions[sessionId] = new ActiveSessionState(sessionId, hostDeviceId, controllerDeviceId);

        await store.WriteAsync(state =>
        {
            state.ConnectionSessions.Add(new ConnectionSessionEntity
            {
                SessionId = sessionId,
                HostDeviceId = hostDeviceId,
                ControllerDeviceId = controllerDeviceId,
                ConnectionMode = "Negotiating",
                GrantedPermissions = permissions
            });
            state.AuditLogs.Add(new AuditLogEntity
            {
                DeviceId = hostDeviceId,
                EventType = "SessionStarted",
                ActorDeviceId = controllerDeviceId,
                Details = $"Session {sessionId} approved with {permissions}."
            });
        });

        if (DeviceToConnection.TryGetValue(controllerDeviceId, out var ctrlConn))
        {
            await Clients.Client(ctrlConn).SendAsync("ConnectionApproved", new
            {
                SessionId = sessionId,
                HostDeviceId = hostDeviceId,
                GrantedPermissions = permissions
            });
        }

        if (DeviceToConnection.TryGetValue(hostDeviceId, out var hostConn))
        {
            await Clients.Client(hostConn).SendAsync("HostSessionStarted", new
            {
                SessionId = sessionId,
                ControllerDeviceId = controllerDeviceId,
                GrantedPermissions = permissions
            });
        }
    }

    public async Task SendOffer(SignalingSdpDto dto)
    {
        if (DeviceToConnection.TryGetValue(dto.TargetDeviceId, out var connId))
        {
            await Clients.Client(connId).SendAsync("ReceiveOffer", dto);
        }
    }

    public async Task SendAnswer(SignalingSdpDto dto)
    {
        if (DeviceToConnection.TryGetValue(dto.TargetDeviceId, out var connId))
        {
            await Clients.Client(connId).SendAsync("ReceiveAnswer", dto);
        }
    }

    public async Task SendIceCandidate(SignalingIceDto dto)
    {
        if (DeviceToConnection.TryGetValue(dto.TargetDeviceId, out var connId))
        {
            await Clients.Client(connId).SendAsync("ReceiveIceCandidate", dto);
        }
    }

    public async Task SendPeerReady(string sessionId, string targetDeviceId)
    {
        if (DeviceToConnection.TryGetValue(targetDeviceId, out var connId))
        {
            await Clients.Client(connId).SendAsync("ReceivePeerReady", sessionId);
        }
    }

    public async Task RelaySessionData(string sessionId, string targetDeviceId, string channel, byte[] data)
    {
        if (DeviceToConnection.TryGetValue(targetDeviceId, out var connId))
        {
            await Clients.Client(connId).SendAsync("ReceiveRelayData", sessionId, channel, data);
        }
    }

    public async Task UpdateConnectionMode(string sessionId, string mode)
    {
        await store.WriteAsync(state =>
        {
            var session = state.ConnectionSessions.FirstOrDefault(s => s.SessionId == sessionId);
            if (session is not null)
            {
                session.ConnectionMode = mode;
            }
        });
    }

    public async Task SendChatMessage(ChatMessageDto msg)
    {
        await store.WriteAsync(state =>
        {
            state.ChatMessages.Add(new ChatMessageEntity
            {
                MessageId = msg.MessageId,
                SessionId = msg.SessionId,
                SenderDeviceId = msg.SenderDeviceId,
                ReceiverDeviceId = msg.ReceiverDeviceId,
                Body = msg.Text,
                AttachmentName = msg.AttachmentName,
                AttachmentSize = msg.AttachmentSize,
                SentUtc = msg.SentUtc
            });
        });

        var delivered = msg with { DeliveryStatus = "Delivered" };
        if (DeviceToConnection.TryGetValue(msg.ReceiverDeviceId, out var recvConn))
        {
            await Clients.Client(recvConn).SendAsync("ReceiveChatMessage", delivered);
        }
        await Clients.Caller.SendAsync("ChatDeliveryAck", msg.MessageId, "Delivered");
    }

    public async Task EndSession(string sessionId, string reason)
    {
        if (ActiveSessions.TryRemove(sessionId, out var state))
        {
            await store.WriteAsync(s =>
            {
                var entity = s.ConnectionSessions.FirstOrDefault(x => x.SessionId == sessionId);
                if (entity is not null)
                {
                    entity.EndedUtc = DateTimeOffset.UtcNow;
                }
            });

            if (DeviceToConnection.TryGetValue(state.HostDeviceId, out var hConn))
            {
                await Clients.Client(hConn).SendAsync("SessionEnded", sessionId, reason);
            }
            if (DeviceToConnection.TryGetValue(state.ControllerDeviceId, out var cConn))
            {
                await Clients.Client(cConn).SendAsync("SessionEnded", sessionId, reason);
            }
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (ConnectionToDevice.TryRemove(Context.ConnectionId, out var deviceId))
        {
            DeviceToConnection.TryRemove(deviceId, out _);

            foreach (var kvp in ActiveSessions.Where(s =>
                s.Value.HostDeviceId == deviceId || s.Value.ControllerDeviceId == deviceId).ToList())
            {
                await EndSession(kvp.Key, "Partner went offline.");
            }
        }
        await base.OnDisconnectedAsync(exception);
    }
}
