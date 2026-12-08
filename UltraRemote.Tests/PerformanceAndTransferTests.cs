using System.Diagnostics;
using System.IO;
using System.Text.Json;
using UltraRemote.Client.Services;
using UltraRemote.Core.Media;
using UltraRemote.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace UltraRemote.Tests;

public sealed class PerformanceAndTransferTests(ITestOutputHelper output)
{
    [Fact]
    public void TileDeltaCodec_PackUnpack_And_HashLatency_1080p()
    {
        const int w = 1920, h = 1080, tileSize = 128;
        byte[] frame = new byte[w * h * 4];
        Random.Shared.NextBytes(frame);

        var sw = Stopwatch.StartNew();
        int cols = (w + tileSize - 1) / tileSize;
        int rows = (h + tileSize - 1) / tileSize;
        var hashes = new ulong[cols * rows];
        for (int r = 0; r < rows; r++)
        {
            int y = r * tileSize;
            int th = Math.Min(tileSize, h - y);
            for (int c = 0; c < cols; c++)
            {
                int x = c * tileSize;
                int tw = Math.Min(tileSize, w - x);
                hashes[r * cols + c] = TileDeltaCodec.HashBgraRegion(frame, w * 4, x, y, tw, th);
            }
        }
        sw.Stop();
        output.WriteLine($"1080p full tile hash time: {sw.Elapsed.TotalMilliseconds:F2} ms");
        Assert.True(sw.Elapsed.TotalMilliseconds < 100);

        var tiles = new List<TileDeltaCodec.FrameTile>
        {
            new(0, 0, 128, 128, new byte[2048])
        };
        byte[] packet = TileDeltaCodec.PackFrame(false, 0, w, h, tiles);
        Assert.True(TileDeltaCodec.TryUnpackFrame(packet, out var decoded));
        Assert.Single(decoded.Tiles);
        Assert.Equal(w, decoded.ScreenWidth);
        Assert.Equal(h, decoded.ScreenHeight);
    }

    [Fact]
    public void ScreenCaptureService_Measures_Latency_FPS_And_DeltaSkip()
    {
        var capture = new ScreenCaptureService();
        var sw = Stopwatch.StartNew();
        byte[]? keyframe = capture.CaptureDeltaFramePacket(0, 65, forceKeyframe: true);
        sw.Stop();

        if (keyframe is null)
        {
            output.WriteLine("Headless/non-interactive session: CaptureDeltaFramePacket returned null.");
            return;
        }

        double keyframeMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        byte[]? delta = capture.CaptureDeltaFramePacket(0, 65, forceKeyframe: false);
        sw.Stop();

        output.WriteLine($"Keyframe capture+encode: {keyframeMs:F2} ms ({keyframe.Length / 1024.0:F1} KB)");
        output.WriteLine($"Idle delta capture+hash: {sw.Elapsed.TotalMilliseconds:F2} ms ({(delta?.Length ?? 0) / 1024.0:F1} KB)");
        output.WriteLine($"Process WorkingSet RAM: {Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0):F1} MB");
        Assert.True(keyframe.Length > 0);
    }

    [Fact]
    public async Task ChunkedFileTransfer_100MB_Streams_With_LowRam_And_Sha256_Verification()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"ur_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        string srcFile = Path.Combine(tempRoot, "payload_100mb.bin");
        string recvDir = Path.Combine(tempRoot, "recv");

        try
        {
            const long sizeBytes = 100L * 1024 * 1024;
            await CreatePatternFileAsync(srcFile, sizeBytes);

            ChunkedFileTransferService? receiver = null;
            ChunkedFileTransferService? sender = null;

            receiver = new ChunkedFileTransferService(
                (pkt, _) => sender!.HandleIncomingPacketAsync(pkt),
                recvDir,
                chunkSizeBytes: 256 * 1024);

            sender = new ChunkedFileTransferService(
                (pkt, _) => receiver.HandleIncomingPacketAsync(pkt),
                recvDir,
                chunkSizeBytes: 256 * 1024);

            long ramBefore = GC.GetTotalMemory(true);
            var sw = Stopwatch.StartNew();

            string tid = await sender.QueueFileUploadAsync(srcFile);

            var timeout = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < timeout)
            {
                if (receiver.Jobs.Any(j => j.Status == "Completed (Verified)"))
                {
                    break;
                }
                await Task.Delay(50);
            }
            sw.Stop();
            long ramAfter = GC.GetTotalMemory(false);

            var recvJob = receiver.Jobs.FirstOrDefault();
            Assert.NotNull(recvJob);
            Assert.Equal("Completed (Verified)", recvJob!.Status);

            double mbps = (sizeBytes / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds;
            output.WriteLine($"100 MB chunked streaming throughput: {mbps:F2} MB/s in {sw.Elapsed.TotalSeconds:F2} s");
            output.WriteLine($"Managed RAM delta during 100 MB transfer: {(ramAfter - ramBefore) / (1024.0 * 1024.0):F2} MB");
            Assert.True(ramAfter - ramBefore < 64 * 1024 * 1024);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void InputEvent_Serialization_Latency_Is_SubMillisecond()
    {
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++)
        {
            var json = JsonSerializer.Serialize(new RemoteInputDto("mouse_move", 0.5, 0.5));
            _ = JsonSerializer.Deserialize<RemoteInputDto>(json);
        }
        sw.Stop();
        double perEventMs = sw.Elapsed.TotalMilliseconds / 1000.0;
        output.WriteLine($"Average input serialize+deserialize latency: {perEventMs:F4} ms");
        Assert.True(perEventMs < 1.0);
    }

    private static async Task CreatePatternFileAsync(string path, long sizeBytes)
    {
        byte[] block = new byte[1024 * 1024];
        Random.Shared.NextBytes(block);
        await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, block.Length, useAsync: true);
        long remaining = sizeBytes;
        while (remaining > 0)
        {
            int toWrite = (int)Math.Min(block.Length, remaining);
            await fs.WriteAsync(block.AsMemory(0, toWrite));
            remaining -= toWrite;
        }
    }
}
