using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using RelayServer.Data;
using RelayServer.Security;
using UltraRemote.Core.Models;

namespace RelayServer.Controllers;

[ApiController]
[Route("api/devices")]
public sealed class DevicesController(AppDataStore store, IConfiguration config) : ControllerBase
{
    [HttpPost("register")]
    public async Task<ActionResult<RegisterDeviceResponse>> Register([FromBody] RegisterDeviceRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.MachineFingerprint) || string.IsNullOrWhiteSpace(req.Password))
        {
            return BadRequest("MachineFingerprint and Password are required.");
        }

        var response = await store.WriteAsync(state =>
        {
            var existing = state.Devices.FirstOrDefault(d => d.MachineFingerprint == req.MachineFingerprint);
            if (existing is not null)
            {
                var (pwHash, pwSalt) = PasswordHasher.HashSecret(req.Password);
                var newSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                existing.DeviceSecretHash = PasswordHasher.Sha256Hex(newSecret);
                existing.PasswordHash = pwHash;
                existing.PasswordSalt = pwSalt;
                existing.RequireApproval = req.RequireApproval;
                existing.AllowUnattended = req.AllowUnattended;
                existing.LastSeenUtc = DateTimeOffset.UtcNow;

                state.AuditLogs.Add(new AuditLogEntity
                {
                    DeviceId = existing.DeviceId,
                    EventType = "DeviceRecovered",
                    ActorDeviceId = existing.DeviceId,
                    Details = "Permanent Device ID recovered by machine fingerprint."
                });

                return new RegisterDeviceResponse(existing.DeviceId, newSecret, RecoveredExisting: true);
            }

            string deviceId = GenerateUniqueDeviceId(state);
            var (hash, salt) = PasswordHasher.HashSecret(req.Password);
            var secretToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

            state.Devices.Add(new DeviceEntity
            {
                DeviceId = deviceId,
                MachineFingerprint = req.MachineFingerprint,
                DeviceSecretHash = PasswordHasher.Sha256Hex(secretToken),
                PasswordHash = hash,
                PasswordSalt = salt,
                RequireApproval = req.RequireApproval,
                AllowUnattended = req.AllowUnattended
            });

            state.AuditLogs.Add(new AuditLogEntity
            {
                DeviceId = deviceId,
                EventType = "DeviceRegistered",
                ActorDeviceId = deviceId,
                Details = "Permanent Device ID created."
            });

            return new RegisterDeviceResponse(deviceId, secretToken, RecoveredExisting: false);
        });

        return Ok(response);
    }

    [HttpPost("{deviceId}/password")]
    public async Task<IActionResult> ChangePassword(string deviceId, [FromBody] ChangePasswordRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.NewPassword) || req.NewPassword.Length < 4)
        {
            return BadRequest("Password must be at least 4 characters.");
        }

        var status = await store.WriteAsync(state =>
        {
            var device = state.Devices.FirstOrDefault(d => d.DeviceId == deviceId);
            if (device is null) return 404;

            if (!string.Equals(device.DeviceSecretHash, PasswordHasher.Sha256Hex(req.DeviceSecretToken), StringComparison.Ordinal))
            {
                return 401;
            }

            var (hash, salt) = PasswordHasher.HashSecret(req.NewPassword);
            if (req.IsTemporary)
            {
                device.TempPasswordHash = hash;
                device.TempPasswordSalt = salt;
                device.TempPasswordExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(req.TemporaryMinutes ?? 30, 1, 1440));
                state.AuditLogs.Add(new AuditLogEntity
                {
                    DeviceId = deviceId,
                    EventType = "TempPasswordSet",
                    ActorDeviceId = deviceId,
                    Details = $"Temporary password set until {device.TempPasswordExpiresUtc:O}."
                });
            }
            else
            {
                device.PasswordHash = hash;
                device.PasswordSalt = salt;
                state.AuditLogs.Add(new AuditLogEntity
                {
                    DeviceId = deviceId,
                    EventType = "PasswordChanged",
                    ActorDeviceId = deviceId,
                    Details = "Permanent password updated."
                });
            }

            return 200;
        });

        return status switch
        {
            404 => NotFound("Device not found."),
            401 => Unauthorized("Invalid device secret."),
            _ => Ok()
        };
    }

    [HttpGet("{deviceId}/history")]
    public async Task<ActionResult<List<ConnectionSessionEntity>>> GetHistory(string deviceId)
    {
        var list = await store.ReadAsync(state => state.ConnectionSessions
            .Where(s => s.HostDeviceId == deviceId || s.ControllerDeviceId == deviceId)
            .OrderByDescending(s => s.StartedUtc)
            .Take(50)
            .ToList());
        return Ok(list);
    }

    [HttpGet("{deviceId}/audit")]
    public async Task<ActionResult<List<DeviceAuditEntryDto>>> GetAudit(string deviceId)
    {
        var list = await store.ReadAsync(state => state.AuditLogs
            .Where(a => a.DeviceId == deviceId)
            .OrderByDescending(a => a.TimestampUtc)
            .Take(100)
            .Select(a => new DeviceAuditEntryDto(a.EventType, a.ActorDeviceId, a.Details, a.TimestampUtc))
            .ToList());
        return Ok(list);
    }

    [HttpGet("{deviceId}/trusted")]
    public async Task<ActionResult<List<TrustedDeviceDto>>> GetTrusted(string deviceId)
    {
        var list = await store.ReadAsync(state => state.TrustedDevices
            .Where(t => t.HostDeviceId == deviceId)
            .OrderByDescending(t => t.CreatedUtc)
            .Select(t => new TrustedDeviceDto(t.ControllerDeviceId, t.Permissions, t.CreatedUtc, t.Revoked))
            .ToList());
        return Ok(list);
    }

    [HttpPost("{deviceId}/trusted/grant")]
    public async Task<IActionResult> GrantTrusted(
        string deviceId,
        [FromQuery] string controllerDeviceId,
        [FromQuery] SessionPermissions permissions)
    {
        await store.WriteAsync(state =>
        {
            var existing = state.TrustedDevices.FirstOrDefault(
                t => t.HostDeviceId == deviceId && t.ControllerDeviceId == controllerDeviceId);

            if (existing is null)
            {
                state.TrustedDevices.Add(new TrustedDeviceEntity
                {
                    HostDeviceId = deviceId,
                    ControllerDeviceId = controllerDeviceId,
                    Permissions = permissions,
                    Revoked = false
                });
            }
            else
            {
                existing.Permissions = permissions;
                existing.Revoked = false;
            }

            state.AuditLogs.Add(new AuditLogEntity
            {
                DeviceId = deviceId,
                EventType = "TrustedDeviceGranted",
                ActorDeviceId = deviceId,
                Details = $"Trusted {controllerDeviceId} with {permissions}."
            });
        });

        return Ok();
    }

    [HttpPost("{deviceId}/trusted/revoke")]
    public async Task<IActionResult> RevokeTrusted(string deviceId, [FromQuery] string controllerDeviceId)
    {
        await store.WriteAsync(state =>
        {
            var existing = state.TrustedDevices.FirstOrDefault(
                t => t.HostDeviceId == deviceId && t.ControllerDeviceId == controllerDeviceId);
            if (existing is not null)
            {
                existing.Revoked = true;
                state.AuditLogs.Add(new AuditLogEntity
                {
                    DeviceId = deviceId,
                    EventType = "TrustedDeviceRevoked",
                    ActorDeviceId = deviceId,
                    Details = $"Revoked trust for {controllerDeviceId}."
                });
            }
        });
        return Ok();
    }

    [HttpGet("{deviceId}/chat/{partnerId}")]
    public async Task<ActionResult<List<ChatMessageDto>>> GetChatHistory(string deviceId, string partnerId)
    {
        var messages = await store.ReadAsync(state => state.ChatMessages
            .Where(m => (m.SenderDeviceId == deviceId && m.ReceiverDeviceId == partnerId)
                     || (m.SenderDeviceId == partnerId && m.ReceiverDeviceId == deviceId))
            .OrderByDescending(m => m.SentUtc)
            .Take(100)
            .OrderBy(m => m.SentUtc)
            .Select(m => new ChatMessageDto(
                m.MessageId,
                m.SessionId,
                m.SenderDeviceId,
                m.ReceiverDeviceId,
                m.Body,
                m.AttachmentName,
                m.AttachmentSize,
                m.SentUtc,
                "Delivered"))
            .ToList());
        return Ok(messages);
    }

    [HttpGet("/api/ice-servers")]
    public ActionResult<List<IceServerDto>> GetIceServers()
    {
        var servers = config.GetSection("IceServers").Get<List<IceServerDto>>() ?? [];
        return Ok(servers);
    }

    private static string GenerateUniqueDeviceId(StoreState state)
    {
        while (true)
        {
            var candidate = RandomNumberGenerator.GetInt32(100_000_000, 1_000_000_000).ToString();
            if (state.Devices.All(d => d.DeviceId != candidate))
            {
                return candidate;
            }
        }
    }
}
