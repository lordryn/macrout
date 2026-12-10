using System.Runtime.InteropServices.WindowsRuntime;
using Macrout.Core.Interop;
using Macrout.Core.Sensors;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Macrout.App.Sensors;

/// <summary>
/// Built-in Windows 10/11 WinRT OCR adapter with automatic 2x/3x bilinear upscaling,
/// quiet-zone border padding, and dark-UI dynamic-range normalization so small 96-DPI
/// desktop UI fonts (10-13px muted gray on dark backgrounds) recognize reliably with
/// exact 1x local per-word bounding boxes.
/// </summary>
public sealed class WinRtOcrRecognizer : IOcrTextRecognizer
{
    private readonly Lazy<OcrEngine?> _engine = new(CreateEngine);

    public async Task<string> RecognizeTextAsync(ScreenBgraFrame frame, CancellationToken cancellationToken)
    {
        var detailed = await RecognizeDetailedAsync(frame, cancellationToken).ConfigureAwait(false);
        return detailed.FullText;
    }

    public async Task<OcrRecognitionOutput> RecognizeDetailedAsync(ScreenBgraFrame frame, CancellationToken cancellationToken)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.BgraPixels.Length < frame.Width * frame.Height * 4)
        {
            return new OcrRecognitionOutput(string.Empty, []);
        }

        var engine = _engine.Value;
        if (engine is null)
        {
            throw new InvalidOperationException("Windows OCR engine is not available for the current user language profile.");
        }

        var (enhancedFrame, scale, pad) = EnhanceAndUpscaleForScreenUi(frame);

        using var softwareBitmap = SoftwareBitmap.CreateCopyFromBuffer(
            enhancedFrame.BgraPixels.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            enhancedFrame.Width,
            enhancedFrame.Height,
            BitmapAlphaMode.Ignore);

        var result = await engine.RecognizeAsync(softwareBitmap).AsTask(cancellationToken).ConfigureAwait(false);

        // Fallback pass on raw un-inverted upscaled frame if stylized background confused polarity
        if (result is null || string.IsNullOrWhiteSpace(result.Text))
        {
            var (rawUpscaled, rawScale, rawPad) = UpscaleRawWithPadding(frame);
            using var rawBitmap = SoftwareBitmap.CreateCopyFromBuffer(
                rawUpscaled.BgraPixels.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                rawUpscaled.Width,
                rawUpscaled.Height,
                BitmapAlphaMode.Ignore);

            var fallbackResult = await engine.RecognizeAsync(rawBitmap).AsTask(cancellationToken).ConfigureAwait(false);
            if (fallbackResult is not null && !string.IsNullOrWhiteSpace(fallbackResult.Text))
            {
                return MapResultToLocalCoordinates(fallbackResult, frame.Width, frame.Height, rawScale, rawPad);
            }
        }

        if (result is null)
        {
            return new OcrRecognitionOutput(string.Empty, []);
        }

        return MapResultToLocalCoordinates(result, frame.Width, frame.Height, scale, pad);
    }

    private static OcrRecognitionOutput MapResultToLocalCoordinates(
        OcrResult result,
        int originalWidth,
        int originalHeight,
        int scale,
        int pad)
    {
        var words = new List<OcrWordBox>();
        foreach (var line in result.Lines)
        {
            foreach (var word in line.Words)
            {
                var r = word.BoundingRect;
                var lx = (int)Math.Round((r.X - pad) / scale);
                var ly = (int)Math.Round((r.Y - pad) / scale);
                var lw = Math.Max(1, (int)Math.Round(r.Width / scale));
                var lh = Math.Max(1, (int)Math.Round(r.Height / scale));

                lx = Math.Clamp(lx, 0, Math.Max(0, originalWidth - 1));
                ly = Math.Clamp(ly, 0, Math.Max(0, originalHeight - 1));

                words.Add(new OcrWordBox(word.Text, new ScreenRect(lx, ly, lw, lh)));
            }
        }

        return new OcrRecognitionOutput(result.Text ?? string.Empty, words);
    }

    /// <summary>
    /// Normalizes contrast to crisp dark-on-white glyphs, adds a 16px white quiet zone,
    /// and bilinearly upscales small UI crops (3x when height &lt; 80px, 2x when &lt; 180px)
    /// so WinRT OcrEngine's document line detector never drops 10-13px desktop UI fonts.
    /// </summary>
    internal static (ScreenBgraFrame Frame, int Scale, int Pad) EnhanceAndUpscaleForScreenUi(ScreenBgraFrame src)
    {
        int sw = src.Width;
        int sh = src.Height;
        var sp = src.BgraPixels;
        int count = sw * sh;

        int minL = 255;
        int maxL = 0;
        long sumL = 0;
        var luma = new byte[count];

        for (var i = 0; i < count; i++)
        {
            var o = i * 4;
            var l = (299 * sp[o + 2] + 587 * sp[o + 1] + 114 * sp[o]) / 1000;
            luma[i] = (byte)l;
            if (l < minL) minL = l;
            if (l > maxL) maxL = l;
            sumL += l;
        }

        var isDarkBackground = (sumL / Math.Max(1, count)) < 128;
        var range = Math.Max(20, maxL - minL);

        var normalized = new byte[count];
        for (var i = 0; i < count; i++)
        {
            var stretched = Math.Clamp(((luma[i] - minL) * 255) / range, 0, 255);
            normalized[i] = (byte)(isDarkBackground ? (255 - stretched) : stretched);
        }

        var scale = (sh < 80 || sw < 140) ? 3 : (sh < 180 ? 2 : 1);
        const int pad = 16;
        var dw = sw * scale + pad * 2;
        var dh = sh * scale + pad * 2;

        // Avoid excessive memory on huge full-monitor OCR regions
        if ((long)dw * dh > 4_000_000)
        {
            scale = 1;
            dw = sw + pad * 2;
            dh = sh + pad * 2;
        }

        var dst = new byte[dw * dh * 4];
        Array.Fill(dst, (byte)255);

        for (var dy = 0; dy < sh * scale; dy++)
        {
            var fy = (dy + 0.5) / scale - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(fy), 0, sh - 1);
            var y1 = Math.Clamp(y0 + 1, 0, sh - 1);
            var wy = fy < 0 ? 0.0 : fy - Math.Floor(fy);

            for (var dx = 0; dx < sw * scale; dx++)
            {
                var fx = (dx + 0.5) / scale - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(fx), 0, sw - 1);
                var x1 = Math.Clamp(x0 + 1, 0, sw - 1);
                var wx = fx < 0 ? 0.0 : fx - Math.Floor(fx);

                var v00 = normalized[y0 * sw + x0];
                var v10 = normalized[y0 * sw + x1];
                var v01 = normalized[y1 * sw + x0];
                var v11 = normalized[y1 * sw + x1];

                var top = v00 + (v10 - v00) * wx;
                var bot = v01 + (v11 - v01) * wx;
                var val = (byte)Math.Clamp((int)Math.Round(top + (bot - top) * wy), 0, 255);

                var outIdx = ((dy + pad) * dw + (dx + pad)) * 4;
                dst[outIdx] = val;
                dst[outIdx + 1] = val;
                dst[outIdx + 2] = val;
                dst[outIdx + 3] = 255;
            }
        }

        return (new ScreenBgraFrame(dw, dh, dst), scale, pad);
    }

    private static (ScreenBgraFrame Frame, int Scale, int Pad) UpscaleRawWithPadding(ScreenBgraFrame src)
    {
        int sw = src.Width, sh = src.Height;
        var sp = src.BgraPixels;
        var scale = (sh < 80 || sw < 140) ? 3 : (sh < 180 ? 2 : 1);
        const int pad = 16;
        var dw = sw * scale + pad * 2;
        var dh = sh * scale + pad * 2;
        if ((long)dw * dh > 4_000_000)
        {
            scale = 1;
            dw = sw + pad * 2;
            dh = sh + pad * 2;
        }

        var dst = new byte[dw * dh * 4];
        var (avgR, avgG, avgB) = src.ComputeAverageRgb();
        for (var i = 0; i < dst.Length; i += 4)
        {
            dst[i] = avgB;
            dst[i + 1] = avgG;
            dst[i + 2] = avgR;
            dst[i + 3] = 255;
        }

        for (var dy = 0; dy < sh * scale; dy++)
        {
            var sy = Math.Clamp(dy / scale, 0, sh - 1);
            for (var dx = 0; dx < sw * scale; dx++)
            {
                var sx = Math.Clamp(dx / scale, 0, sw - 1);
                var sIdx = (sy * sw + sx) * 4;
                var dIdx = ((dy + pad) * dw + (dx + pad)) * 4;
                dst[dIdx] = sp[sIdx];
                dst[dIdx + 1] = sp[sIdx + 1];
                dst[dIdx + 2] = sp[sIdx + 2];
                dst[dIdx + 3] = 255;
            }
        }

        return (new ScreenBgraFrame(dw, dh, dst), scale, pad);
    }

    private static OcrEngine? CreateEngine()
    {
        var profileEngine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (profileEngine is not null)
        {
            return profileEngine;
        }

        try
        {
            return OcrEngine.TryCreateFromLanguage(new Language("en-US"));
        }
        catch
        {
            return null;
        }
    }
}
