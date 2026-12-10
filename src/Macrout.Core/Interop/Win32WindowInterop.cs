using System.Runtime.InteropServices;
using static Macrout.Core.Interop.NativeMethods;

namespace Macrout.Core.Interop;

public readonly record struct VirtualScreenBounds(int Left, int Top, int Width, int Height);

public readonly record struct ScreenBgraFrame(int Width, int Height, byte[] BgraPixels)
{
    public (byte R, byte G, byte B) ComputeAverageRgb()
    {
        if (Width <= 0 || Height <= 0 || BgraPixels.Length < 4)
        {
            return (0, 0, 0);
        }

        long sumR = 0;
        long sumG = 0;
        long sumB = 0;
        var count = Math.Min(Width * Height, BgraPixels.Length / 4);
        if (count <= 0)
        {
            return (0, 0, 0);
        }

        for (var i = 0; i < count; i++)
        {
            var offset = i * 4;
            sumB += BgraPixels[offset];
            sumG += BgraPixels[offset + 1];
            sumR += BgraPixels[offset + 2];
        }

        return (
            (byte)Math.Clamp(sumR / count, 0, 255),
            (byte)Math.Clamp(sumG / count, 0, 255),
            (byte)Math.Clamp(sumB / count, 0, 255));
    }
}

/// <summary>
/// Win32 window chrome, non-activating/click-through overlay style helpers, and GDI screen capture utilities.
/// </summary>
public static class Win32WindowInterop
{
    public static VirtualScreenBounds GetVirtualScreenBounds()
    {
        var left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var width = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        var height = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        return new VirtualScreenBounds(left, top, width, height);
    }

    public static void PositionAcrossVirtualScreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var bounds = GetVirtualScreenBounds();
        _ = SetWindowPos(hwnd, HWND_TOPMOST, bounds.Left, bounds.Top, bounds.Width, bounds.Height, SWP_NOACTIVATE);
    }

    public static void ApplyDarkChromeAndRoundedCorners(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var dark = 1;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            var corner = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }
        catch
        {
            // Ignore on older OS builds where attributes are unsupported
        }
    }

    public static void ConfigureNoActivateOverlay(IntPtr hwnd, bool hideFromAltTab = true)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        exStyle |= WS_EX_NOACTIVATE | WS_EX_LAYERED;
        if (hideFromAltTab)
        {
            exStyle |= WS_EX_TOOLWINDOW;
        }
        _ = SetWindowLongPtr(hwnd, GWL_EXSTYLE, exStyle);
    }

    public static void SetClickThrough(IntPtr hwnd, bool enabled)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        if (enabled)
        {
            exStyle |= WS_EX_TRANSPARENT | WS_EX_LAYERED;
        }
        else
        {
            exStyle &= ~WS_EX_TRANSPARENT;
        }

        _ = SetWindowLongPtr(hwnd, GWL_EXSTYLE, exStyle);
    }

    public static IntPtr HandleNoActivateWndProc(int msg, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(MA_NOACTIVATE);
        }

        return IntPtr.Zero;
    }

    public static (byte R, byte G, byte B) SampleScreenPixelRgb(int x, int y)
    {
        var frame = CaptureScreenRegionBgra(x, y, 1, 1);
        return frame?.ComputeAverageRgb() ?? (0, 0, 0);
    }

    /// <summary>
    /// Captures a physical virtual-screen rectangle into a top-down 32-bpp BGRA byte buffer.
    /// Zero external dependencies and compatible with WinRT SoftwareBitmap (Bgra8).
    /// </summary>
    public static ScreenBgraFrame? CaptureScreenRegionBgra(int x, int y, int width, int height)
    {
        var w = Math.Clamp(width, 1, 8192);
        var h = Math.Clamp(height, 1, 8192);

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }

        var memDc = IntPtr.Zero;
        var dib = IntPtr.Zero;
        var oldObj = IntPtr.Zero;

        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
            {
                return null;
            }

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h, // negative height = top-down DIB matching WinRT Bgra8 row order
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB,
                    biSizeImage = (uint)(w * h * 4)
                }
            };

            dib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out var bitsPtr, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
            {
                return null;
            }

            oldObj = SelectObject(memDc, dib);
            if (!BitBlt(memDc, 0, 0, w, h, screenDc, x, y, SRCCOPY))
            {
                return null;
            }

            var buffer = new byte[w * h * 4];
            Marshal.Copy(bitsPtr, buffer, 0, buffer.Length);

            // Ensure opaque alpha byte (0xFF) so WPF WriteableBitmap & WinRT SoftwareBitmap render cleanly
            for (var i = 3; i < buffer.Length; i += 4)
            {
                buffer[i] = 255;
            }

            return new ScreenBgraFrame(w, h, buffer);
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
            {
                SelectObject(memDc, oldObj);
            }
            if (dib != IntPtr.Zero)
            {
                DeleteObject(dib);
            }
            if (memDc != IntPtr.Zero)
            {
                DeleteDC(memDc);
            }
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
