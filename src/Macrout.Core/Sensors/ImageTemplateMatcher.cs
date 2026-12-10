using System.IO.Compression;
using Macrout.Core.Interop;

namespace Macrout.Core.Sensors;

/// <summary>
/// Fast zero-dependency coarse-to-fine template matcher operating directly on 32-bpp BGRA frames,
/// plus GZip+Base64 template codec for compact JSON persistence.
/// </summary>
public static class ImageTemplateMatcher
{
    public readonly record struct TemplateMatchResult(
        bool Found,
        int MatchLeft,
        int MatchTop,
        int MatchCenterX,
        int MatchCenterY,
        double Confidence);

    public const int MaxTemplateDimension = 4096;
    public const int MaxDecompressedTemplateBytes = 16 * 1024 * 1024;

    public static string EncodeTemplateBase64(ScreenBgraFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.BgraPixels.Length == 0)
        {
            return string.Empty;
        }

        ValidateTemplateDimensions(frame.Width, frame.Height, out var expectedBytes);
        if (frame.BgraPixels.Length < expectedBytes)
        {
            throw new InvalidDataException($"Template pixel buffer ({frame.BgraPixels.Length} bytes) is smaller than {frame.Width}x{frame.Height}x4 ({expectedBytes} bytes).");
        }

        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gz.Write(frame.BgraPixels, 0, expectedBytes);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    public static int ValidateTemplateDimensions(int width, int height, out int expectedBytes)
    {
        if (width <= 0 || width > MaxTemplateDimension || height <= 0 || height > MaxTemplateDimension)
        {
            throw new InvalidDataException($"Template dimensions {width}x{height} are out of allowed bounds (1..{MaxTemplateDimension}).");
        }

        try
        {
            expectedBytes = checked(width * height * 4);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"Template dimensions {width}x{height} overflow byte size.", ex);
        }

        return Math.Min(expectedBytes, MaxDecompressedTemplateBytes);
    }

    public static ScreenBgraFrame? DecodeTemplateBase64(int width, int height, string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            return null;
        }

        var maxAllowedBytes = ValidateTemplateDimensions(width, height, out var expectedBytes);
        if (expectedBytes > maxAllowedBytes)
        {
            throw new InvalidDataException($"Template size {expectedBytes} bytes exceeds maximum allowed {MaxDecompressedTemplateBytes} bytes.");
        }

        byte[] compressed;
        try
        {
            compressed = Convert.FromBase64String(base64);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("Invalid Base64 in template image payload.", ex);
        }

        try
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            var output = new byte[expectedBytes];
            var totalRead = 0;

            while (totalRead < expectedBytes)
            {
                var read = gz.Read(output, totalRead, expectedBytes - totalRead);
                if (read == 0)
                {
                    break;
                }
                totalRead += read;
            }

            if (totalRead < expectedBytes)
            {
                throw new InvalidDataException($"Truncated GZip template stream ({totalRead} < {expectedBytes} bytes).");
            }

            // Probe 1 extra byte to detect GZip bombs that expand past Math.Min(expectedBytes, 16 MB)!
            Span<byte> extraProbe = stackalloc byte[1];
            if (gz.Read(extraProbe) > 0)
            {
                throw new InvalidDataException($"Decompressed template exceeds safety cap of {maxAllowedBytes} bytes (GZip bomb blocked).");
            }

            return new ScreenBgraFrame(width, height, output);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException("Corrupt GZip template image payload.", ex);
        }
    }

    /// <summary>
    /// Locates the best match of <paramref name="template"/> inside <paramref name="haystack"/>
    /// using a 2-stage coarse-to-fine SAD search with early-abandon pruning.
    /// Coordinates returned are local to <paramref name="haystack"/>.
    /// </summary>
    public static TemplateMatchResult FindBestMatch(
        ScreenBgraFrame haystack,
        ScreenBgraFrame template,
        double minConfidence = 0.88)
    {
        int hw = haystack.Width, hh = haystack.Height;
        int tw = template.Width, th = template.Height;

        if (tw <= 0 || th <= 0 || hw < tw || hh < th ||
            haystack.BgraPixels.Length < hw * hh * 4 ||
            template.BgraPixels.Length < tw * th * 4)
        {
            return new TemplateMatchResult(false, 0, 0, 0, 0, 0.0);
        }

        var maxRangeX = hw - tw;
        var maxRangeY = hh - th;

        // Build sparse sample grid (~64-100 interior sample points) for fast coarse pruning
        var sampleStepX = Math.Max(1, tw / 9);
        var sampleStepY = Math.Max(1, th / 9);
        var samplePoints = new List<(int dx, int dy, byte b, byte g, byte r)>(100);

        for (var sy = 0; sy < th; sy += sampleStepY)
        {
            for (var sx = 0; sx < tw; sx += sampleStepX)
            {
                var tIdx = (sy * tw + sx) * 4;
                samplePoints.Add((
                    sx,
                    sy,
                    template.BgraPixels[tIdx],
                    template.BgraPixels[tIdx + 1],
                    template.BgraPixels[tIdx + 2]));
            }
        }

        var sampleArr = samplePoints.ToArray();
        var sampleChannelCount = Math.Max(1, sampleArr.Length * 3);
        var coarseStride = (maxRangeX * maxRangeY) > 40_000 ? 3 : 1;

        var hBytes = haystack.BgraPixels;
        var tBytes = template.BgraPixels;

        long bestCoarseDiff = long.MaxValue;
        int bestCoarseX = 0;
        int bestCoarseY = 0;

        // Allow generous coarse slack so sub-stride offsets aren't pruned prematurely
        long maxAllowedCoarseDiff = (long)Math.Ceiling((1.0 - Math.Max(0.35, minConfidence - 0.22)) * 255.0 * sampleChannelCount);

        for (var y = 0; y <= maxRangeY; y += coarseStride)
        {
            for (var x = 0; x <= maxRangeX; x += coarseStride)
            {
                long diffSum = 0;
                var cutoff = Math.Min(bestCoarseDiff + sampleChannelCount * 18L, maxAllowedCoarseDiff);

                for (var s = 0; s < sampleArr.Length; s++)
                {
                    var sp = sampleArr[s];
                    var hIdx = ((y + sp.dy) * hw + (x + sp.dx)) * 4;
                    diffSum += Math.Abs(hBytes[hIdx] - sp.b)
                             + Math.Abs(hBytes[hIdx + 1] - sp.g)
                             + Math.Abs(hBytes[hIdx + 2] - sp.r);

                    if (diffSum > cutoff)
                    {
                        break;
                    }
                }

                if (diffSum < bestCoarseDiff)
                {
                    bestCoarseDiff = diffSum;
                    bestCoarseX = x;
                    bestCoarseY = y;
                }
            }
        }

        // Stage 2: Fine 1-pixel refinement around best coarse location
        var radius = coarseStride + 2;
        var fineMinX = Math.Max(0, bestCoarseX - radius);
        var fineMaxX = Math.Min(maxRangeX, bestCoarseX + radius);
        var fineMinY = Math.Max(0, bestCoarseY - radius);
        var fineMaxY = Math.Min(maxRangeY, bestCoarseY + radius);

        // Dense verification stride (1px for small templates, 2px for large templates)
        var denseStepX = tw > 96 ? 2 : 1;
        var denseStepY = th > 96 ? 2 : 1;

        double bestConfidence = 0.0;
        int bestX = bestCoarseX;
        int bestY = bestCoarseY;

        for (var fy = fineMinY; fy <= fineMaxY; fy++)
        {
            for (var fx = fineMinX; fx <= fineMaxX; fx++)
            {
                long denseDiff = 0;
                long channels = 0;

                for (var ty = 0; ty < th; ty += denseStepY)
                {
                    var hRowBase = ((fy + ty) * hw + fx) * 4;
                    var tRowBase = (ty * tw) * 4;

                    for (var tx = 0; tx < tw; tx += denseStepX)
                    {
                        var ho = hRowBase + tx * 4;
                        var to = tRowBase + tx * 4;
                        denseDiff += Math.Abs(hBytes[ho] - tBytes[to])
                                   + Math.Abs(hBytes[ho + 1] - tBytes[to + 1])
                                   + Math.Abs(hBytes[ho + 2] - tBytes[to + 2]);
                        channels += 3;
                    }
                }

                if (channels > 0)
                {
                    var conf = Math.Clamp(1.0 - (denseDiff / (255.0 * channels)), 0.0, 1.0);
                    if (conf > bestConfidence)
                    {
                        bestConfidence = conf;
                        bestX = fx;
                        bestY = fy;
                    }
                }
            }
        }

        var found = bestConfidence >= Math.Clamp(minConfidence, 0.1, 1.0);
        return new TemplateMatchResult(
            Found: found,
            MatchLeft: bestX,
            MatchTop: bestY,
            MatchCenterX: bestX + tw / 2,
            MatchCenterY: bestY + th / 2,
            Confidence: Math.Round(bestConfidence, 4));
    }
}
