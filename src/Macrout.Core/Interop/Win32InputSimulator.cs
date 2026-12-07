using System.Runtime.InteropServices;
using Macrout.Core.Input;
using static Macrout.Core.Interop.NativeMethods;

namespace Macrout.Core.Interop;

/// <summary>
/// Native Win32 input synthesizer using SendInput with virtual-desktop absolute coordinates
/// and hardware scan codes, plus automatic stuck-input tracking and cleanup.
/// </summary>
public sealed class Win32InputSimulator : IInputSimulator
{
    private readonly object _heldLock = new();
    private readonly HashSet<string> _heldMouseButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<ushort> _heldVirtualKeys = [];

    public (int X, int Y) GetCursorPosition()
    {
        return GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
    }

    public void MoveAndMouseDown(int x, int y, string button)
    {
        MoveCursor(x, y);
        SendMouseButton(button, isDown: true);
    }

    public void MoveAndMouseUp(int x, int y, string button)
    {
        MoveCursor(x, y);
        SendMouseButton(button, isDown: false);
    }

    public void MoveAndClick(int x, int y, string button)
    {
        MoveCursor(x, y);
        SendMouseButton(button, isDown: true);
        SendMouseButton(button, isDown: false);
    }

    public void KeyDown(string keyCode)
    {
        if (!KeyMapper.TryGetVirtualKey(keyCode, out var vk))
        {
            return;
        }

        SendVirtualKey(vk, isDown: true);
    }

    public void KeyUp(string keyCode)
    {
        if (!KeyMapper.TryGetVirtualKey(keyCode, out var vk))
        {
            return;
        }

        SendVirtualKey(vk, isDown: false);
    }

    public void ReleaseAllHeldInputs()
    {
        string[] buttons;
        ushort[] keys;

        lock (_heldLock)
        {
            buttons = [.. _heldMouseButtons];
            keys = [.. _heldVirtualKeys];
            _heldMouseButtons.Clear();
            _heldVirtualKeys.Clear();
        }

        foreach (var btn in buttons)
        {
            SendMouseButton(btn, isDown: false, trackState: false);
        }

        foreach (var vk in keys)
        {
            SendVirtualKey(vk, isDown: false, trackState: false);
        }
    }

    private static void MoveCursor(int x, int y)
    {
        SetCursorPos(x, y);

        var vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var vWidth = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        var vHeight = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        var normX = (int)Math.Round(((x - vLeft) * 65535.0) / Math.Max(1, vWidth - 1));
        var normY = (int)Math.Round(((y - vTop) * 65535.0) / Math.Max(1, vHeight - 1));

        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = Math.Clamp(normX, 0, 65535),
                    dy = Math.Clamp(normY, 0, 65535),
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                }
            }
        };

        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private void SendMouseButton(string button, bool isDown, bool trackState = true)
    {
        var normalized = string.IsNullOrWhiteSpace(button) ? "left" : button.Trim().ToLowerInvariant();
        uint flags;
        uint mouseData = 0;

        switch (normalized)
        {
            case "right":
                flags = isDown ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
                break;
            case "middle":
                flags = isDown ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
                break;
            case "x1":
                flags = isDown ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                mouseData = XBUTTON1;
                break;
            case "x2":
                flags = isDown ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                mouseData = XBUTTON2;
                break;
            default:
                normalized = "left";
                flags = isDown ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
                break;
        }

        if (trackState)
        {
            lock (_heldLock)
            {
                if (isDown) _heldMouseButtons.Add(normalized);
                else _heldMouseButtons.Remove(normalized);
            }
        }

        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dwFlags = flags,
                    mouseData = mouseData
                }
            }
        };

        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private void SendVirtualKey(ushort vk, bool isDown, bool trackState = true)
    {
        if (trackState)
        {
            lock (_heldLock)
            {
                if (isDown) _heldVirtualKeys.Add(vk);
                else _heldVirtualKeys.Remove(vk);
            }
        }

        var scanCode = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        uint flags = isDown ? 0u : KEYEVENTF_KEYUP;
        if (KeyMapper.IsExtendedVirtualKey(vk))
        {
            flags |= KEYEVENTF_EXTENDEDKEY;
        }

        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = scanCode,
                    dwFlags = flags
                }
            }
        };

        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }
}
