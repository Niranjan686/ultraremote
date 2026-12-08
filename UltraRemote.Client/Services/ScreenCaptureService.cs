using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using UltraRemote.Core.Media;
using UltraRemote.Core.Models;

namespace UltraRemote.Client.Services;

public sealed class ScreenCaptureService
{
    private const int TileSize = 128;
    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const uint MONITORINFOF_PRIMARY = 1;

    private ulong[]? _previousTileHashes;
    private int _lastWidth;
    private int _lastHeight;
    private int _lastMonitorIndex = -1;
    private int _frameCounter;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
        IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines,
        byte[] lpvBits, ref BITMAPINFO lpbi, uint uUsage);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    public static List<(MonitorInfoDto Info, int Left, int Top)> GetMonitors()
    {
        var list = new List<(MonitorInfoDto, int, int)>();
        int idx = 0;

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                bool isPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0;
                list.Add((new MonitorInfoDto(idx, $"Display {idx + 1} ({w}x{h})", w, h, isPrimary), mi.rcMonitor.Left, mi.rcMonitor.Top));
                idx++;
            }
            return true;
        }, IntPtr.Zero);

        return list;
    }

    public void ResetDeltaState()
    {
        _previousTileHashes = null;
        _frameCounter = 0;
    }

    /// <summary>
    /// Captures the target monitor and encodes only changed 128x128 tiles (or full keyframe when resolution changes).
    /// Returns null when the screen has not changed since the last frame.
    /// </summary>
    public byte[]? CaptureDeltaFramePacket(int monitorIndex = 0, int jpegQuality = 65, bool forceKeyframe = false)
    {
        var monitors = GetMonitors();
        if (monitors.Count == 0)
        {
            return null;
        }

        int safeIdx = Math.Clamp(monitorIndex, 0, monitors.Count - 1);
        var (info, left, top) = monitors[safeIdx];
        int width = info.Width;
        int height = info.Height;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        byte[]? bgra = CaptureMonitorBgra(left, top, width, height);
        if (bgra is null)
        {
            return null;
        }

        int stride = width * 4;
        int cols = (width + TileSize - 1) / TileSize;
        int rows = (height + TileSize - 1) / TileSize;
        int totalTiles = cols * rows;

        bool isKeyframe = forceKeyframe
            || _previousTileHashes is null
            || _previousTileHashes.Length != totalTiles
            || _lastWidth != width
            || _lastHeight != height
            || _lastMonitorIndex != safeIdx
            || (_frameCounter % 180 == 0);

        _frameCounter++;
        _lastWidth = width;
        _lastHeight = height;
        _lastMonitorIndex = safeIdx;

        var newHashes = _previousTileHashes is { Length: var l } && l == totalTiles
            ? _previousTileHashes
            : new ulong[totalTiles];

        var changedTiles = new List<TileDeltaCodec.FrameTile>();
        int quality = Math.Clamp(jpegQuality, 20, 95);

        for (int r = 0; r < rows; r++)
        {
            int y = r * TileSize;
            int h = Math.Min(TileSize, height - y);

            for (int c = 0; c < cols; c++)
            {
                int x = c * TileSize;
                int w = Math.Min(TileSize, width - x);
                int tileIdx = r * cols + c;

                ulong hash = TileDeltaCodec.HashBgraRegion(bgra, stride, x, y, w, h);
                if (!isKeyframe && newHashes[tileIdx] == hash)
                {
                    continue;
                }

                newHashes[tileIdx] = hash;
                byte[] jpeg = EncodeBgraRegionJpeg(bgra, stride, x, y, w, h, quality);
                changedTiles.Add(new TileDeltaCodec.FrameTile((ushort)x, (ushort)y, (ushort)w, (ushort)h, jpeg));
            }
        }

        _previousTileHashes = newHashes;
        if (changedTiles.Count == 0)
        {
            return null;
        }

        return TileDeltaCodec.PackFrame(isKeyframe, safeIdx, width, height, changedTiles);
    }

    private static byte[] EncodeBgraRegionJpeg(
        byte[] fullBgra,
        int fullStride,
        int x,
        int y,
        int w,
        int h,
        int quality)
    {
        int tileStride = w * 4;
        byte[] tileBytes = new byte[tileStride * h];

        for (int row = 0; row < h; row++)
        {
            Buffer.BlockCopy(
                fullBgra,
                (y + row) * fullStride + (x * 4),
                tileBytes,
                row * tileStride,
                tileStride);
        }

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, tileBytes, tileStride);
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(bmp));

        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public static byte[]? CaptureMonitorBgra(int left, int top, int width, int height)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }

        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            memDc = CreateCompatibleDC(screenDc);
            hBitmap = CreateCompatibleBitmap(screenDc, width, height);
            oldBitmap = SelectObject(memDc, hBitmap);

            if (!BitBlt(memDc, 0, 0, width, height, screenDc, left, top, SRCCOPY | CAPTUREBLT))
            {
                return null;
            }

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };

            byte[] pixels = new byte[width * 4 * height];
            int scanLines = GetDIBits(memDc, hBitmap, 0, (uint)height, pixels, ref bmi, DIB_RGB_COLORS);
            return scanLines == 0 ? null : pixels;
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero)
            {
                SelectObject(memDc, oldBitmap);
            }
            if (hBitmap != IntPtr.Zero)
            {
                DeleteObject(hBitmap);
            }
            if (memDc != IntPtr.Zero)
            {
                DeleteDC(memDc);
            }
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
