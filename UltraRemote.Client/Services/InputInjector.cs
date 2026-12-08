using System.Runtime.InteropServices;
using UltraRemote.Core.Models;

namespace UltraRemote.Client.Services;

public static class InputInjector
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("sas.dll", SetLastError = true)]
    private static extern void SendSAS(bool asUser);

    public static void InjectSpecialShortcut(string name)
    {
        switch (name)
        {
            case "ctrl_alt_del":
                try { SendSAS(true); } catch { }
                break;
            case "task_mgr":
                SendCombo(0x11, 0x10, 0x1B); // Ctrl+Shift+Esc
                break;
            case "win_key":
                SendKey(0x5B, false);
                SendKey(0x5B, true);
                break;
            case "alt_tab":
                SendCombo(0x12, 0x09);
                break;
        }
    }

    private static void SendCombo(params ushort[] vks)
    {
        foreach (var vk in vks) SendKey(vk, false);
        for (int i = vks.Length - 1; i >= 0; i--) SendKey(vks[i], true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    public static void Inject(RemoteInputDto ev) =>
        Inject(new RemoteInputEvent(ev.Kind, ev.X, ev.Y, ev.Button, ev.Delta, ev.Vk));

    public static void Inject(RemoteInputEvent ev)
    {
        int absX = (int)Math.Clamp(ev.X * 65535.0, 0, 65535);
        int absY = (int)Math.Clamp(ev.Y * 65535.0, 0, 65535);

        switch (ev.Kind)
        {
            case "mouse_move":
                SendMouse(absX, absY, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE);
                break;

            case "mouse_down":
                SendMouse(absX, absY, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | GetDownFlag(ev.Button));
                break;

            case "mouse_up":
                SendMouse(absX, absY, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | GetUpFlag(ev.Button));
                break;

            case "mouse_wheel":
                SendMouse(absX, absY, unchecked((uint)ev.Delta), MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_WHEEL);
                break;

            case "key_down":
                SendKey((ushort)ev.Vk, isKeyUp: false);
                break;

            case "key_up":
                SendKey((ushort)ev.Vk, isKeyUp: true);
                break;
        }
    }

    private static uint GetDownFlag(string? button) => button switch
    {
        "right" => MOUSEEVENTF_RIGHTDOWN,
        "middle" => MOUSEEVENTF_MIDDLEDOWN,
        _ => MOUSEEVENTF_LEFTDOWN
    };

    private static uint GetUpFlag(string? button) => button switch
    {
        "right" => MOUSEEVENTF_RIGHTUP,
        "middle" => MOUSEEVENTF_MIDDLEUP,
        _ => MOUSEEVENTF_LEFTUP
    };

    private static void SendMouse(int dx, int dy, uint mouseData, uint flags)
    {
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT
                    {
                        dx = dx,
                        dy = dy,
                        mouseData = mouseData,
                        dwFlags = flags
                    }
                }
            }
        };
        SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendKey(ushort vk, bool isKeyUp)
    {
        uint flags = isKeyUp ? KEYEVENTF_KEYUP : 0;
        if (IsExtendedKey(vk))
        {
            flags |= KEYEVENTF_EXTENDEDKEY;
        }

        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = (ushort)MapVirtualKey(vk, 0),
                        dwFlags = flags
                    }
                }
            }
        };
        SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }

    private static bool IsExtendedKey(ushort vk) =>
        vk is >= 0x21 and <= 0x2E // PageUp, PageDown, End, Home, Arrows, Insert, Delete
        or 0x5B or 0x5C           // Left/Right Win
        or 0x6F or 0x90 or 0x91   // Divide, NumLock, ScrollLock
        or 0xA3 or 0xA5;          // Right Ctrl, Right Alt
}
