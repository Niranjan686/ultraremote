using System.ComponentModel.DataAnnotations;
using UltraRemote.Core.Models;

namespace RelayServer.Data;

public sealed class DeviceEntity
{
    [Key, MaxLength(16)]
    public required string DeviceId { get; set; }

    [Required, MaxLength(128)]
    public required string MachineFingerprint { get; set; }

    [Required, MaxLength(128)]
    public required string DeviceSecretHash { get; set; }

    [Required, MaxLength(128)]
    public required string PasswordHash { get; set; }

    [Required, MaxLength(64)]
    public required string PasswordSalt { get; set; }

    [MaxLength(128)]
    public string? TempPasswordHash { get; set; }

    [MaxLength(64)]
    public string? TempPasswordSalt { get; set; }

    public DateTimeOffset? TempPasswordExpiresUtc { get; set; }
    public bool RequireApproval { get; set; } = true;
    public bool AllowUnattended { get; set; }
    public int FailedAttempts { get; set; }
    public DateTimeOffset? LockoutUntilUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class TrustedDeviceEntity
{
    [Key]
    public long Id { get; set; }

    [Required, MaxLength(16)]
    public required string HostDeviceId { get; set; }

    [Required, MaxLength(16)]
    public required string ControllerDeviceId { get; set; }

    public SessionPermissions Permissions { get; set; } = SessionPermissions.All;
    public bool Revoked { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ConnectionSessionEntity
{
    [Key, MaxLength(64)]
    public required string SessionId { get; set; }

    [Required, MaxLength(16)]
    public required string HostDeviceId { get; set; }

    [Required, MaxLength(16)]
    public required string ControllerDeviceId { get; set; }

    [MaxLength(32)]
    public string ConnectionMode { get; set; } = "Negotiating";

    public SessionPermissions GrantedPermissions { get; set; }
    public DateTimeOffset StartedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedUtc { get; set; }
}

public sealed class AuditLogEntity
{
    [Key]
    public long Id { get; set; }

    [Required, MaxLength(16)]
    public required string DeviceId { get; set; }

    [Required, MaxLength(64)]
    public required string EventType { get; set; }

    [Required, MaxLength(16)]
    public required string ActorDeviceId { get; set; }

    [MaxLength(512)]
    public string Details { get; set; } = "";

    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ChatMessageEntity
{
    [Key, MaxLength(64)]
    public required string MessageId { get; set; }

    [Required, MaxLength(64)]
    public required string SessionId { get; set; }

    [Required, MaxLength(16)]
    public required string SenderDeviceId { get; set; }

    [Required, MaxLength(16)]
    public required string ReceiverDeviceId { get; set; }

    [Required]
    public required string Body { get; set; }

    [MaxLength(260)]
    public string? AttachmentName { get; set; }

    public long? AttachmentSize { get; set; }
    public DateTimeOffset SentUtc { get; set; } = DateTimeOffset.UtcNow;
}
