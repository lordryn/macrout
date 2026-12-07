using System.Diagnostics;
using System.Runtime.InteropServices;
using Macrout.Core.Input;
using static Macrout.Core.Interop.NativeMethods;

namespace Macrout.Core.Interop;

public readonly record struct MouseHookEventArgs(int X, int Y, string Button, bool IsPressed, bool BelongsToCurrentProcess);

public readonly record struct KeyHookEventArgs(ushort VirtualKey, string KeyCode, bool IsPressed, bool IsRepeat);

/// <summary>
/// Runs low-level Win32 mouse and keyboard hooks on a dedicated message-pump thread.
/// Automatically filters synthetic/injected events, detects global Record/Play hotkeys,
/// and tags clicks belonging to Macrout's own window so self-clicks don't pollute recordings.
/// </summary>
public sealed class Win32GlobalHookService : IDisposable
{
    private readonly uint _currentPid = (uint)Environment.ProcessId;
    private readonly object _stateLock = new();
    private readonly HashSet<ushort> _physicallyDownKeys = [];
    private readonly HashSet<ushort> _suppressedHotkeyReleaseKeys = [];

    private LowLevelHookProc? _mouseProcDelegate;
    private LowLevelHookProc? _keyboardProcDelegate;
    private Thread? _hookThread;
    private uint _hookThreadId;
    private IntPtr _mouseHookHandle;
    private IntPtr _keyboardHookHandle;
    private bool _disposed;

    public HotkeyBinding RecordHotkey { get; set; } = HotkeyBinding.DefaultRecord;

    public HotkeyBinding PlayHotkey { get; set; } = HotkeyBinding.DefaultPlay;

    public bool SuppressHotkeys { get; set; }

    public event Action? RecordHotkeyPressed;

    public event Action? PlayHotkeyPressed;

    public event Action<MouseHookEventArgs>? MouseButtonActivity;

    public event Action<KeyHookEventArgs>? KeyActivity;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hookThread is not null)
        {
            return;
        }

        using var ready = new ManualResetEventSlim(false);
        _mouseProcDelegate = MouseHookCallback;
        _keyboardProcDelegate = KeyboardHookCallback;

        _hookThread = new Thread(() =>
        {
            _hookThreadId = GetCurrentThreadId();
            var moduleHandle = GetModuleHandle(null);

            _mouseHookHandle = SetWindowsHookEx(WH_MOUSE_LL, _mouseProcDelegate!, moduleHandle, 0);
            _keyboardHookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProcDelegate!, moduleHandle, 0);

            ready.Set();

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            if (_mouseHookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHookHandle);
                _mouseHookHandle = IntPtr.Zero;
            }

            if (_keyboardHookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_keyboardHookHandle);
                _keyboardHookHandle = IntPtr.Zero;
            }
        })
        {
            IsBackground = true,
            Name = "Macrout-Win32HookPump",
            Priority = ThreadPriority.Highest
        };

        _hookThread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    public void Stop()
    {
        var thread = _hookThread;
        if (thread is null)
        {
            return;
        }

        if (_hookThreadId != 0)
        {
            PostThreadMessage(_hookThreadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
        }

        thread.Join(TimeSpan.FromSeconds(2));
        _hookThread = null;
        _hookThreadId = 0;

        lock (_stateLock)
        {
            _physicallyDownKeys.Clear();
            _suppressedHotkeyReleaseKeys.Clear();
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            if (TryDecodeMouseButton(msg, lParam, out var pt, out var button, out var isPressed, out var isInjected) && !isInjected)
            {
                var belongsToSelf = IsPointInCurrentProcessWindow(pt);
                var args = new MouseHookEventArgs(pt.X, pt.Y, button, isPressed, belongsToSelf);
                ThreadPool.UnsafeQueueUserWorkItem(static state =>
                {
                    var (svc, evt) = ((Win32GlobalHookService, MouseHookEventArgs))state!;
                    svc.MouseButtonActivity?.Invoke(evt);
                }, (this, args));
            }
        }

        return CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            var isKeyDown = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            var isKeyUp = msg is WM_KEYUP or WM_SYSKEYUP;

            if (isKeyDown || isKeyUp)
            {
                var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                var isInjected = (kb.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0;

                if (!isInjected && kb.vkCode is > 0 and <= ushort.MaxValue)
                {
                    var vk = (ushort)kb.vkCode;
                    ProcessKeyboardEvent(vk, isKeyDown);
                }
            }
        }

        return CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
    }

    private void ProcessKeyboardEvent(ushort vk, bool isPressed)
    {
        bool isRepeat;
        bool fireRecordHotkey = false;
        bool firePlayHotkey = false;
        bool suppressKeyActivity = false;

        lock (_stateLock)
        {
            if (isPressed)
            {
                isRepeat = !_physicallyDownKeys.Add(vk);

                if (!isRepeat && !SuppressHotkeys)
                {
                    var ctrl = IsModifierFamilyDown(0x11);
                    var alt = IsModifierFamilyDown(0x12);
                    var shift = IsModifierFamilyDown(0x10);
                    var win = IsModifierFamilyDown(0x5B);

                    var rec = RecordHotkey;
                    var play = PlayHotkey;

                    if (rec.Matches(vk, ctrl, alt, shift, win))
                    {
                        fireRecordHotkey = true;
                        MarkHotkeyKeysSuppressed(rec);
                        suppressKeyActivity = true;
                    }
                    else if (play.Matches(vk, ctrl, alt, shift, win))
                    {
                        firePlayHotkey = true;
                        MarkHotkeyKeysSuppressed(play);
                        suppressKeyActivity = true;
                    }
                }
                else if (_suppressedHotkeyReleaseKeys.Contains(vk))
                {
                    suppressKeyActivity = true;
                }
            }
            else
            {
                isRepeat = false;
                _physicallyDownKeys.Remove(vk);
                if (_suppressedHotkeyReleaseKeys.Remove(vk))
                {
                    suppressKeyActivity = true;
                }
            }
        }

        if (fireRecordHotkey)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static s => ((Win32GlobalHookService)s!).RecordHotkeyPressed?.Invoke(), this);
            return;
        }

        if (firePlayHotkey)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static s => ((Win32GlobalHookService)s!).PlayHotkeyPressed?.Invoke(), this);
            return;
        }

        if (suppressKeyActivity)
        {
            return;
        }

        var keyCode = KeyMapper.FromVirtualKey(vk);
        var args = new KeyHookEventArgs(vk, keyCode, isPressed, isRepeat);
        ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            var (svc, evt) = ((Win32GlobalHookService, KeyHookEventArgs))state!;
            svc.KeyActivity?.Invoke(evt);
        }, (this, args));
    }

    private bool IsModifierFamilyDown(ushort modifierFamily)
    {
        foreach (var downVk in _physicallyDownKeys)
        {
            if (KeyMapper.NormalizeModifierFamily(downVk) == modifierFamily)
            {
                return true;
            }
        }
        return false;
    }

    private void MarkHotkeyKeysSuppressed(HotkeyBinding binding)
    {
        foreach (var downVk in _physicallyDownKeys)
        {
            if (binding.UsesVirtualKey(downVk))
            {
                _suppressedHotkeyReleaseKeys.Add(downVk);
            }
        }
        _suppressedHotkeyReleaseKeys.Add(binding.VirtualKey);
    }

    private static bool TryDecodeMouseButton(
        int msg,
        IntPtr lParam,
        out POINT pt,
        out string button,
        out bool isPressed,
        out bool isInjected)
    {
        pt = default;
        button = "left";
        isPressed = false;
        isInjected = false;

        switch (msg)
        {
            case WM_LBUTTONDOWN:
                button = "left";
                isPressed = true;
                break;
            case WM_LBUTTONUP:
                button = "left";
                isPressed = false;
                break;
            case WM_RBUTTONDOWN:
                button = "right";
                isPressed = true;
                break;
            case WM_RBUTTONUP:
                button = "right";
                isPressed = false;
                break;
            case WM_MBUTTONDOWN:
                button = "middle";
                isPressed = true;
                break;
            case WM_MBUTTONUP:
                button = "middle";
                isPressed = false;
                break;
            case WM_XBUTTONDOWN:
            case WM_XBUTTONUP:
            {
                var msX = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                pt = msX.pt;
                isInjected = (msX.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0;
                var hiWord = (msX.mouseData >> 16) & 0xFFFF;
                button = hiWord == XBUTTON2 ? "x2" : "x1";
                isPressed = msg == WM_XBUTTONDOWN;
                return true;
            }
            default:
                return false;
        }

        var ms = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        pt = ms.pt;
        isInjected = (ms.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0;
        return true;
    }

    private bool IsPointInCurrentProcessWindow(POINT pt)
    {
        var hwnd = WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == _currentPid;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }
}
