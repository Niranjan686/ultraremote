namespace UltraRemote.Core.Models;

[Flags]
public enum SessionPermissions
{
    None = 0,
    ViewScreen = 1,
    ControlInput = 2,
    Clipboard = 4,
    FileTransfer = 8,
    FileManage = 16,
    RemoteRestart = 32,
    All = ViewScreen | ControlInput | Clipboard | FileTransfer | FileManage | RemoteRestart
}

public sealed record RegisterDeviceRequest(
    string MachineFingerprint,
    string? ExistingDeviceId,
    string Password,
    bool RequireApproval,
    bool AllowUnattended);

public sealed record RegisterDeviceResponse(
    string DeviceId,
    string DeviceSecretToken,
    bool RecoveredExisting);

public sealed record ChangePasswordRequest(
    string DeviceId,
    string DeviceSecretToken,
    string? CurrentPassword,
    string NewPassword,
    bool IsTemporary = false,
    int? TemporaryMinutes = null);

public sealed record ConnectionRequestDto(
    string SessionId,
    string ControllerDeviceId,
    string HostDeviceId,
    string Password,
    bool IsTrustedReconnect = false);

public sealed record ConnectionApprovalDto(
    string SessionId,
    bool Approved,
    SessionPermissions GrantedPermissions,
    string? Reason = null);

public sealed record IceServerDto(
    string Urls,
    string? Username = null,
    string? Credential = null);

public sealed record SignalingSdpDto(
    string SessionId,
    string TargetDeviceId,
    string Type,
    string Sdp);

public sealed record SignalingIceDto(
    string SessionId,
    string TargetDeviceId,
    string Candidate,
    string? SdpMid,
    int SdpMLineIndex);

public sealed record ChatMessageDto(
    string MessageId,
    string SessionId,
    string SenderDeviceId,
    string ReceiverDeviceId,
    string Text,
    string? AttachmentName,
    long? AttachmentSize,
    DateTimeOffset SentUtc,
    string DeliveryStatus = "Sent");

public sealed record MonitorInfoDto(
    int Index,
    string Name,
    int Width,
    int Height,
    bool IsPrimary);

public sealed record RemoteInputDto(
    string Kind,
    double X = 0,
    double Y = 0,
    string? Button = null,
    int Delta = 0,
    int Vk = 0);

public sealed record QualityControlDto(
    int TargetFps,
    int JpegQuality,
    int MonitorIndex = 0,
    double Scale = 1.0);

public sealed record FileEntryDto(
    string Name,
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    DateTimeOffset ModifiedUtc);

public sealed record FileManagerCommandDto(
    string RequestId,
    string Action,
    string Path,
    string? NewPathOrName = null);

public sealed record FileManagerResultDto(
    string RequestId,
    bool Success,
    string? CurrentPath,
    string? Error,
    List<FileEntryDto>? Entries = null);

public sealed record FileTransferManifestDto(
    string TransferId,
    string FileName,
    string RelativePath,
    string TargetDirectory,
    long TotalBytes,
    int ChunkSizeBytes,
    int TotalChunks,
    string Sha256Hex,
    bool IsUpload);

public sealed record FileTransferResumeRequestDto(
    string TransferId,
    int NextChunkIndex);

public sealed record FileTransferCompleteDto(
    string TransferId,
    bool Success,
    string? Sha256Hex,
    string? Error = null);

public sealed record DeviceAuditEntryDto(
    string EventType,
    string ActorDeviceId,
    string Details,
    DateTimeOffset TimestampUtc);

public sealed record TrustedDeviceDto(
    string ControllerDeviceId,
    SessionPermissions Permissions,
    DateTimeOffset CreatedUtc,
    bool Revoked);
