using System.Runtime.InteropServices;
using Macrout.Core.Input;
using static Macrout.Core.Interop.NativeMethods;

namespace Macrout.Core.Interop;

/// <summary>
/// Native Win32 input synthesizer using Per-Monitor V2 SetCursorPos for Raw-Input-safe
/// cursor positioning plus SendInput for mouse buttons and hardware scan-code keystrokes,
/// with automatic stuck-input tracking and cleanup.
/// </summary>
public sealed class Win32InputSimulator : IInputSimulator
{
    private readonly object _heldLock = new();
    private readonly HashSet<string> _heldMouseButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<ushort> _heldVirtualKeys = [];

    /// <summary>
    /// Brief settle pause (ms) after moving the cursor to a new coordinate before pressing/releasing
    /// a mouse button so game UIs (e.g. CryEngine/StarEngine, Unreal, Unity) can update hover state
    /// on the next frame before the click arrives.
    /// </summary>
    public int CursorSettleDelayMs { get; set; } = 25;

    /// <summary>
    /// Minimum press duration (ms) for composite single-step ClickEvent actions so frame-polled
    /// games do not miss sub-millisecond button pulses.
    /// </summary>
    public int ClickHoldDurationMs { get; set; } = 25;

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
        if (ClickHoldDurationMs > 0)
        {
            Thread.Sleep(ClickHoldDurationMs);
        }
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

    private void MoveCursor(int x, int y)
    {
        // IMPORTANT: Use SetCursorPos ONLY — do NOT inject MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE
        // via SendInput. SendInput with MOUSEEVENTF_ABSOLUTE emits a WM_INPUT (RAWMOUSE) packet whose
        // lLastX/lLastY hold 0..65535 normalized coordinates; Raw Input games that do not check
        // MOUSE_MOVE_ABSOLUTE (e.g. CryEngine/StarEngine in Star Citizen) interpret those values as
        // massive relative mouse deltas and fling the in-game cursor/camera wildly.
        var hadPos = GetCursorPos(out var before);
        SetCursorPos(x, y);

        var moved = !hadPos || Math.Abs(before.X - x) > 1 || Math.Abs(before.Y - y) > 1;
        if (moved && CursorSettleDelayMs > 0)
        {
            Thread.Sleep(CursorSettleDelayMs);
        }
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
