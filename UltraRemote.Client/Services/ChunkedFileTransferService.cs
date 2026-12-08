using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UltraRemote.Core.Models;

namespace UltraRemote.Client.Services;

public sealed class TransferJobViewModel : INotifyPropertyChanged
{
    private double _progressPercent;
    private double _speedMbps;
    private string _etaText = "--";
    private string _status = "Queued";

    public required string TransferId { get; init; }
    public required string FileName { get; init; }
    public required string Direction { get; init; } // "Upload" or "Download"
    public long TotalBytes { get; init; }

    public double ProgressPercent
    {
        get => _progressPercent;
        set { _progressPercent = value; OnPropertyChanged(); }
    }

    public double SpeedMbps
    {
        get => _speedMbps;
        set { _speedMbps = value; OnPropertyChanged(); OnPropertyChanged(nameof(SpeedText)); }
    }

    public string SpeedText => $"{SpeedMbps:F2} MB/s";

    public string EtaText
    {
        get => _etaText;
        set { _etaText = value; OnPropertyChanged(); }
    }

    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ChunkedFileTransferService
{
    // Binary file-channel packet types
    private const byte MsgManifest = 0x10;
    private const byte MsgChunk = 0x11;
    private const byte MsgResumeReq = 0x12;
    private const byte MsgComplete = 0x13;
    private const byte MsgCancel = 0x14;

    public sealed class TransferMetaState
    {
        public required FileTransferManifestDto Manifest { get; init; }
        public required string PartFilePath { get; init; }
        public required string FinalFilePath { get; init; }
        public int NextChunkIndex { get; set; }
        public long BytesReceived { get; set; }
    }

    private sealed class OutboundTransferState
    {
        public required FileTransferManifestDto Manifest { get; init; }
        public required string SourcePath { get; init; }
        public required TransferJobViewModel Job { get; init; }
        public CancellationTokenSource Cts { get; set; } = new();
        public ManualResetEventSlim PauseGate { get; } = new(true);
        public int NextChunkToSend { get; set; }
        public bool IsPaused { get; set; }
        public bool IsCancelled { get; set; }
    }

    private sealed class InboundTransferState
    {
        public required TransferMetaState Meta { get; init; }
        public required string MetaPath { get; init; }
        public required TransferJobViewModel Job { get; init; }
        public FileStream? Stream { get; set; }
        public IncrementalHash? Hasher { get; set; }
        public DateTime WindowStartUtc { get; set; } = DateTime.UtcNow;
        public long WindowBytes { get; set; }
    }

    private readonly Func<byte[], CancellationToken, Task> _sendPacketAsync;
    private readonly string _defaultDownloadDir;
    private readonly int _chunkSizeBytes;
    private readonly ConcurrentDictionary<string, OutboundTransferState> _outbound = new();
    private readonly ConcurrentDictionary<string, InboundTransferState> _inbound = new();

    public ObservableCollection<TransferJobViewModel> Jobs { get; } = [];
    public event Action<string>? LogMessage;

    public ChunkedFileTransferService(
        Func<byte[], CancellationToken, Task> sendPacketAsync,
        string? defaultDownloadDir = null,
        int chunkSizeBytes = 64 * 1024)
    {
        _sendPacketAsync = sendPacketAsync;
        _defaultDownloadDir = defaultDownloadDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "SCANiD_Transfers");
        _chunkSizeBytes = Math.Clamp(chunkSizeBytes, 16 * 1024, 256 * 1024);
        Directory.CreateDirectory(_defaultDownloadDir);
    }

    public async Task<string> QueueFileUploadAsync(string sourcePath, string remoteTargetDir = "")
    {
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Source file not found.", sourcePath);
        }

        var info = new FileInfo(sourcePath);
        string transferId = Guid.NewGuid().ToString("N")[..16];
        int totalChunks = Math.Max(1, (int)Math.Ceiling(info.Length / (double)_chunkSizeBytes));
        string sha256 = await ComputeFileSha256Async(sourcePath);

        var manifest = new FileTransferManifestDto(
            transferId,
            info.Name,
            info.Name,
            remoteTargetDir,
            info.Length,
            _chunkSizeBytes,
            totalChunks,
            sha256,
            IsUpload: true);

        var job = new TransferJobViewModel
        {
            TransferId = transferId,
            FileName = info.Name,
            Direction = "Upload",
            TotalBytes = info.Length,
            Status = "Starting"
        };
        Jobs.Add(job);

        var state = new OutboundTransferState
        {
            Manifest = manifest,
            SourcePath = sourcePath,
            Job = job
        };
        _outbound[transferId] = state;

        await SendJsonPacketAsync(MsgManifest, manifest, state.Cts.Token);
        _ = Task.Run(() => RunOutboundStreamAsync(state));
        return transferId;
    }

    public async Task QueueFolderUploadAsync(string folderPath, string remoteBaseDir = "")
    {
        if (!Directory.Exists(folderPath))
        {
            throw new DirectoryNotFoundException(folderPath);
        }

        var folderName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar));
        foreach (var file in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(folderPath, file);
            var targetSubDir = Path.Combine(remoteBaseDir, folderName, Path.GetDirectoryName(rel) ?? "");
            await QueueFileUploadAsync(file, targetSubDir);
        }
    }

    public void PauseTransfer(string transferId)
    {
        if (_outbound.TryGetValue(transferId, out var state))
        {
            state.IsPaused = true;
            state.PauseGate.Reset();
            state.Job.Status = "Paused";
        }
    }

    public void ResumeTransfer(string transferId)
    {
        if (_outbound.TryGetValue(transferId, out var state) && state.IsPaused)
        {
            state.IsPaused = false;
            state.Job.Status = "Resuming";
            state.PauseGate.Set();
        }
    }

    public async Task CancelTransferAsync(string transferId)
    {
        if (_outbound.TryRemove(transferId, out var outState))
        {
            outState.IsCancelled = true;
            outState.PauseGate.Set();
            await outState.Cts.CancelAsync();
            outState.Job.Status = "Cancelled";
            await SendJsonPacketAsync(MsgCancel, new { transferId }, CancellationToken.None);
        }

        if (_inbound.TryRemove(transferId, out var inState))
        {
            await CloseAndCleanupInboundAsync(inState, deletePartFile: true);
            inState.Job.Status = "Cancelled";
        }
    }

    private async Task RunOutboundStreamAsync(OutboundTransferState state)
    {
        var job = state.Job;
        var manifest = state.Manifest;
        var buffer = new byte[manifest.ChunkSizeBytes];
        var swStart = DateTime.UtcNow;
        long bytesSentInWindow = 0;
        var windowStart = DateTime.UtcNow;

        try
        {
            job.Status = "Transferring";
            await using var fs = new FileStream(
                state.SourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: manifest.ChunkSizeBytes,
                useAsync: true);

            if (state.NextChunkToSend > 0)
            {
                fs.Seek((long)state.NextChunkToSend * manifest.ChunkSizeBytes, SeekOrigin.Begin);
            }

            if (manifest.TotalBytes == 0)
            {
                var emptyPkt = BuildChunkPacket(manifest.TransferId, 0, ReadOnlySpan<byte>.Empty);
                await _sendPacketAsync(emptyPkt, state.Cts.Token);
                job.ProgressPercent = 100;
                job.Status = "Verifying";
                return;
            }

            for (int chunkIdx = state.NextChunkToSend; chunkIdx < manifest.TotalChunks; chunkIdx++)
            {
                state.PauseGate.Wait(state.Cts.Token);
                state.Cts.Token.ThrowIfCancellationRequested();

                int read = await fs.ReadAsync(buffer, 0, manifest.ChunkSizeBytes, state.Cts.Token);
                if (read <= 0)
                {
                    break;
                }

                var packet = BuildChunkPacket(manifest.TransferId, chunkIdx, buffer.AsSpan(0, read));
                await _sendPacketAsync(packet, state.Cts.Token);

                state.NextChunkToSend = chunkIdx + 1;
                bytesSentInWindow += read;

                long totalSent = Math.Min(manifest.TotalBytes, (long)state.NextChunkToSend * manifest.ChunkSizeBytes);
                double elapsedWindow = (DateTime.UtcNow - windowStart).TotalSeconds;
                if (elapsedWindow >= 0.4)
                {
                    double mbps = (bytesSentInWindow / (1024.0 * 1024.0)) / elapsedWindow;
                    double remainingBytes = manifest.TotalBytes - totalSent;
                    double etaSec = mbps > 0.01 ? (remainingBytes / (1024.0 * 1024.0)) / mbps : 0;

                    job.SpeedMbps = mbps;
                    job.EtaText = etaSec > 0 ? TimeSpan.FromSeconds(etaSec).ToString(@"mm\:ss") : "00:00";
                    job.ProgressPercent = (totalSent * 100.0) / manifest.TotalBytes;

                    windowStart = DateTime.UtcNow;
                    bytesSentInWindow = 0;
                }
            }

            job.ProgressPercent = 100;
            job.Status = "Verifying SHA-256";
        }
        catch (OperationCanceledException)
        {
            job.Status = "Cancelled";
        }
        catch (Exception ex)
        {
            job.Status = $"Failed: {ex.Message}";
            LogMessage?.Invoke($"Outbound transfer {manifest.FileName} failed: {ex.Message}");
        }
    }

    public async Task HandleIncomingPacketAsync(byte[] packet)
    {
        if (packet.Length < 1)
        {
            return;
        }

        byte type = packet[0];
        switch (type)
        {
            case MsgManifest:
            {
                var manifest = JsonSerializer.Deserialize<FileTransferManifestDto>(packet.AsSpan(1))!;
                await HandleManifestAsync(manifest);
                break;
            }
            case MsgChunk:
            {
                await HandleChunkAsync(packet);
                break;
            }
            case MsgResumeReq:
            {
                var req = JsonSerializer.Deserialize<FileTransferResumeRequestDto>(packet.AsSpan(1))!;
                if (_outbound.TryGetValue(req.TransferId, out var outState))
                {
                    outState.NextChunkToSend = req.NextChunkIndex;
                }
                break;
            }
            case MsgComplete:
            {
                var done = JsonSerializer.Deserialize<FileTransferCompleteDto>(packet.AsSpan(1))!;
                if (_outbound.TryGetValue(done.TransferId, out var outState))
                {
                    outState.Job.Status = done.Success ? "Completed (Verified)" : $"Error: {done.Error}";
                    outState.Job.EtaText = "00:00";
                }
                break;
            }
            case MsgCancel:
            {
                using var doc = JsonDocument.Parse(packet.AsSpan(1).ToArray());
                var tid = doc.RootElement.GetProperty("transferId").GetString() ?? "";
                if (_inbound.TryRemove(tid, out var inState))
                {
                    await CloseAndCleanupInboundAsync(inState, deletePartFile: true);
                    inState.Job.Status = "Cancelled by Partner";
                }
                break;
            }
        }
    }

    private async Task HandleManifestAsync(FileTransferManifestDto manifest)
    {
        string targetDir = string.IsNullOrWhiteSpace(manifest.TargetDirectory)
            ? _defaultDownloadDir
            : Path.Combine(_defaultDownloadDir, manifest.TargetDirectory.TrimStart('\\', '/'));
        Directory.CreateDirectory(targetDir);

        var root = Path.GetPathRoot(targetDir);
        if (!string.IsNullOrEmpty(root))
        {
            var drive = new DriveInfo(root);
            if (drive.AvailableFreeSpace < manifest.TotalBytes)
            {
                await SendJsonPacketAsync(MsgComplete, new FileTransferCompleteDto(
                    manifest.TransferId, false, null, "Insufficient disk space on target drive."), CancellationToken.None);
                return;
            }
        }

        string safeName = Path.GetFileName(manifest.FileName);
        string finalPath = GetUniquePath(Path.Combine(targetDir, safeName));
        string partPath = Path.Combine(targetDir, $".{manifest.TransferId}_{safeName}.part");
        string metaPath = Path.Combine(targetDir, $".{manifest.TransferId}.meta.json");

        int resumeChunk = 0;
        long bytesReceived = 0;
        if (File.Exists(metaPath) && File.Exists(partPath))
        {
            var saved = JsonSerializer.Deserialize<TransferMetaState>(await File.ReadAllTextAsync(metaPath));
            if (saved is not null && saved.Manifest.Sha256Hex == manifest.Sha256Hex)
            {
                resumeChunk = saved.NextChunkIndex;
                bytesReceived = saved.BytesReceived;
            }
        }

        var meta = new TransferMetaState
        {
            Manifest = manifest,
            PartFilePath = partPath,
            FinalFilePath = finalPath,
            NextChunkIndex = resumeChunk,
            BytesReceived = bytesReceived
        };

        var job = new TransferJobViewModel
        {
            TransferId = manifest.TransferId,
            FileName = safeName,
            Direction = "Download",
            TotalBytes = manifest.TotalBytes,
            Status = resumeChunk > 0 ? $"Resuming from chunk {resumeChunk}" : "Receiving"
        };
        Jobs.Add(job);

        var stream = new FileStream(
            partPath,
            resumeChunk > 0 ? FileMode.OpenOrCreate : FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: manifest.ChunkSizeBytes,
            useAsync: true);
        stream.Seek(bytesReceived, SeekOrigin.Begin);

        var inState = new InboundTransferState
        {
            Meta = meta,
            MetaPath = metaPath,
            Job = job,
            Stream = stream,
            Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
        };
        _inbound[manifest.TransferId] = inState;

        if (resumeChunk > 0)
        {
            await SendJsonPacketAsync(MsgResumeReq, new FileTransferResumeRequestDto(manifest.TransferId, resumeChunk), CancellationToken.None);
        }
    }

    private async Task HandleChunkAsync(byte[] packet)
    {
        // [1 byte type][16 bytes utf8 transferId][4 bytes chunkIndex][payload...]
        if (packet.Length < 21)
        {
            return;
        }

        string transferId = Encoding.ASCII.GetString(packet, 1, 16);
        int chunkIndex = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(17, 4));
        var payload = packet.AsMemory(21);

        if (!_inbound.TryGetValue(transferId, out var state) || state.Stream is null)
        {
            return;
        }

        await state.Stream.WriteAsync(payload);
        state.Hasher?.AppendData(payload.Span);
        state.Meta.NextChunkIndex = chunkIndex + 1;
        state.Meta.BytesReceived += payload.Length;
        state.WindowBytes += payload.Length;

        if (state.Meta.NextChunkIndex % 32 == 0)
        {
            await File.WriteAllTextAsync(state.MetaPath, JsonSerializer.Serialize(state.Meta));
        }

        double elapsed = (DateTime.UtcNow - state.WindowStartUtc).TotalSeconds;
        if (elapsed >= 0.4 && state.Meta.Manifest.TotalBytes > 0)
        {
            double mbps = (state.WindowBytes / (1024.0 * 1024.0)) / elapsed;
            double rem = state.Meta.Manifest.TotalBytes - state.Meta.BytesReceived;
            double eta = mbps > 0.01 ? (rem / (1024.0 * 1024.0)) / mbps : 0;

            state.Job.SpeedMbps = mbps;
            state.Job.EtaText = eta > 0 ? TimeSpan.FromSeconds(eta).ToString(@"mm\:ss") : "00:00";
            state.Job.ProgressPercent = Math.Min(100.0, (state.Meta.BytesReceived * 100.0) / state.Meta.Manifest.TotalBytes);

            state.WindowStartUtc = DateTime.UtcNow;
            state.WindowBytes = 0;
        }

        if (state.Meta.NextChunkIndex >= state.Meta.Manifest.TotalChunks)
        {
            await FinalizeInboundAsync(state);
        }
    }

    private async Task FinalizeInboundAsync(InboundTransferState state)
    {
        _inbound.TryRemove(state.Meta.TransferIdSafe(), out _);
        await CloseAndCleanupInboundAsync(state, deletePartFile: false);

        string actualHash = await ComputeFileSha256Async(state.Meta.PartFilePath);
        bool valid = string.Equals(actualHash, state.Meta.Manifest.Sha256Hex, StringComparison.OrdinalIgnoreCase);

        if (!valid)
        {
            File.Delete(state.Meta.PartFilePath);
            if (File.Exists(state.MetaPath)) File.Delete(state.MetaPath);
            state.Job.Status = "SHA-256 Mismatch";
            await SendJsonPacketAsync(MsgComplete, new FileTransferCompleteDto(
                state.Meta.Manifest.TransferId, false, actualHash, "SHA-256 checksum mismatch."), CancellationToken.None);
            return;
        }

        File.Move(state.Meta.PartFilePath, state.Meta.FinalFilePath, overwrite: false);
        if (File.Exists(state.MetaPath)) File.Delete(state.MetaPath);

        state.Job.ProgressPercent = 100;
        state.Job.EtaText = "00:00";
        state.Job.Status = "Completed (Verified)";
        await SendJsonPacketAsync(MsgComplete, new FileTransferCompleteDto(
            state.Meta.Manifest.TransferId, true, actualHash), CancellationToken.None);
    }

    private static async Task CloseAndCleanupInboundAsync(InboundTransferState state, bool deletePartFile)
    {
        if (state.Stream is not null)
        {
            await state.Stream.DisposeAsync();
            state.Stream = null;
        }
        state.Hasher?.Dispose();
        state.Hasher = null;

        if (deletePartFile)
        {
            try { if (File.Exists(state.Meta.PartFilePath)) File.Delete(state.Meta.PartFilePath); } catch { }
            try { if (File.Exists(state.MetaPath)) File.Delete(state.MetaPath); } catch { }
        }
    }

    private Task SendJsonPacketAsync(byte type, object payload, CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] packet = new byte[1 + json.Length];
        packet[0] = type;
        Buffer.BlockCopy(json, 0, packet, 1, json.Length);
        return _sendPacketAsync(packet, ct);
    }

    private static byte[] BuildChunkPacket(string transferId, int chunkIndex, ReadOnlySpan<byte> data)
    {
        byte[] packet = new byte[21 + data.Length];
        packet[0] = MsgChunk;
        Encoding.ASCII.GetBytes(transferId.AsSpan(0, 16), packet.AsSpan(1, 16));
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(17, 4), chunkIndex);
        data.CopyTo(packet.AsSpan(21));
        return packet;
    }

    public static async Task<string> ComputeFileSha256Async(string filePath)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = new byte[256 * 1024];
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, buf.Length, useAsync: true);
        int read;
        while ((read = await fs.ReadAsync(buf)) > 0)
        {
            hasher.AppendData(buf, 0, read);
        }
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static string GetUniquePath(string desiredPath)
    {
        if (!File.Exists(desiredPath))
        {
            return desiredPath;
        }

        string dir = Path.GetDirectoryName(desiredPath)!;
        string name = Path.GetFileNameWithoutExtension(desiredPath);
        string ext = Path.GetExtension(desiredPath);
        int idx = 1;
        while (true)
        {
            string candidate = Path.Combine(dir, $"{name} ({idx}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
            idx++;
        }
    }
}

internal static class TransferMetaExtensions
{
    public static string TransferIdSafe(this ChunkedFileTransferService.TransferMetaState meta) =>
        meta.Manifest.TransferId;
}
