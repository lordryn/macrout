using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Macrout.Core.Interop;

namespace Macrout.Core.Sensors;

/// <summary>
/// Evaluates OCR Region, Pixel Color, and Lock-Free File/Stream sensors.
/// Screen capture and OCR engines are injectable for deterministic unit testing.
/// </summary>
public sealed class CoreSensorEvaluator : ISensorEvaluator
{
    private readonly IOcrTextRecognizer? _ocrRecognizer;
    private readonly Func<ScreenRect, ScreenBgraFrame?> _screenCapturer;

    public CoreSensorEvaluator(
        IOcrTextRecognizer? ocrRecognizer = null,
        Func<ScreenRect, ScreenBgraFrame?>? screenCapturer = null)
    {
        _ocrRecognizer = ocrRecognizer;
        _screenCapturer = screenCapturer ?? (rect =>
            Win32WindowInterop.CaptureScreenRegionBgra(rect.X, rect.Y, rect.Width, rect.Height));
    }

    public async Task<SensorSample> EvaluateAsync(
        SensorDefinition sensor,
        SensorRuntimeContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        ArgumentNullException.ThrowIfNull(context);

        var sw = Stopwatch.StartNew();
        try
        {
            return sensor.Kind switch
            {
                SensorKind.PixelColor => EvaluatePixelSensor(sensor, sw),
                SensorKind.ImageTemplate => EvaluateImageTemplateSensor(sensor, sw),
                SensorKind.OcrRegion => await EvaluateOcrSensorAsync(sensor, context, sw, cancellationToken).ConfigureAwait(false),
                SensorKind.FileStream => await EvaluateFileSensorAsync(sensor, context, sw, cancellationToken).ConfigureAwait(false),
                _ => new SensorSample(false, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds, null, "Unsupported sensor kind.")
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SensorSample(false, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds, null, ex.Message);
        }
    }

    private SensorSample EvaluatePixelSensor(SensorDefinition sensor, Stopwatch sw)
    {
        var frame = _screenCapturer(sensor.Region);
        if (frame is null)
        {
            return new SensorSample(false, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds, null, "Failed to capture screen region.");
        }

        var (r, g, b) = frame.Value.ComputeAverageRgb();
        var sampledHex = $"#{r:X2}{g:X2}{b:X2}";

        if (!SensorDefinition.TryParseHexColor(sensor.TargetHexColor, out var target))
        {
            return new SensorSample(false, false, sampledHex, null, null, sw.Elapsed.TotalMilliseconds, frame, $"Invalid target hex color '{sensor.TargetHexColor}'.");
        }

        var dr = r - target.R;
        var dg = g - target.G;
        var db = b - target.B;
        var distance = Math.Sqrt(dr * dr + dg * dg + db * db);
        var isMatch = distance <= Math.Max(0, sensor.ColorTolerance);

        return new SensorSample(
            Succeeded: true,
            IsMatch: isMatch,
            RawText: $"{sampledHex} (Δ={distance:0.0})",
            NumericValue: Math.Round(distance, 2),
            Captures: null,
            ElapsedMs: sw.Elapsed.TotalMilliseconds,
            CapturedFrame: frame,
            MatchPoint: sensor.Region.Center);
    }

    private SensorSample EvaluateImageTemplateSensor(SensorDefinition sensor, Stopwatch sw)
    {
        var template = sensor.GetDecodedTemplateFrame();
        if (template is null)
        {
            return new SensorSample(false, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds, null, "No template image captured yet — click 'Capture Template Image' first.");
        }

        var haystack = _screenCapturer(sensor.Region);
        if (haystack is null)
        {
            return new SensorSample(false, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds, null, "Failed to capture search region.");
        }

        if (haystack.Value.Width < template.Value.Width || haystack.Value.Height < template.Value.Height)
        {
            return new SensorSample(false, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds, haystack,
                $"Search region ({haystack.Value.Width}×{haystack.Value.Height}) is smaller than template ({template.Value.Width}×{template.Value.Height}).");
        }

        var match = ImageTemplateMatcher.FindBestMatch(haystack.Value, template.Value, sensor.MatchConfidenceThreshold);
        var screenPt = new ScreenPoint(sensor.Region.X + match.MatchCenterX, sensor.Region.Y + match.MatchCenterY);

        return new SensorSample(
            Succeeded: true,
            IsMatch: match.Found,
            RawText: $"{match.Confidence * 100:0.1}% @ ({screenPt.X}, {screenPt.Y})",
            NumericValue: match.Confidence,
            Captures: null,
            ElapsedMs: sw.Elapsed.TotalMilliseconds,
            CapturedFrame: haystack,
            MatchPoint: match.Found ? screenPt : null);
    }

    private async Task<SensorSample> EvaluateOcrSensorAsync(
        SensorDefinition sensor,
        SensorRuntimeContext context,
        Stopwatch sw,
        CancellationToken token)
    {
        if (_ocrRecognizer is null)
        {
            return new SensorSample(false, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds, null, "OCR engine is unavailable.");
        }

        var rawFrame = _screenCapturer(sensor.Region);
        if (rawFrame is null)
        {
            return new SensorSample(false, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds, null, "Failed to capture OCR screen region.");
        }

        var processedFrame = PreprocessOcrFrame(rawFrame.Value, sensor.OcrPreprocess);
        var detailed = await _ocrRecognizer.RecognizeDetailedAsync(processedFrame, token).ConfigureAwait(false);
        var recognized = detailed.FullText?.Trim() ?? string.Empty;

        var screenWords = new List<OcrWordBox>(detailed.LocalWords.Count);
        foreach (var w in detailed.LocalWords)
        {
            screenWords.Add(new OcrWordBox(
                w.Text,
                new ScreenRect(
                    sensor.Region.X + w.Bounds.X,
                    sensor.Region.Y + w.Bounds.Y,
                    w.Bounds.Width,
                    w.Bounds.Height)));
        }

        var eval = ApplyComparison(recognized, sensor.Operator, sensor.ExpectedValue);
        ApplyVariableCaptures(sensor, context, recognized, eval.Captures);

        ScreenPoint? bestPoint = screenWords.Count > 0 ? sensor.Region.Center : null;
        if (!string.IsNullOrWhiteSpace(sensor.ExpectedValue))
        {
            var loc = LocateOcrTextOnScreen(screenWords, sensor.ExpectedValue, sensor.Operator);
            if (loc.Found && loc.TargetPoint.HasValue)
            {
                bestPoint = loc.TargetPoint;
            }
        }

        return new SensorSample(
            Succeeded: true,
            IsMatch: eval.IsMatch,
            RawText: recognized,
            NumericValue: eval.NumericValue,
            Captures: eval.Captures,
            ElapsedMs: sw.Elapsed.TotalMilliseconds,
            CapturedFrame: processedFrame,
            MatchPoint: bestPoint,
            Words: screenWords);
    }

    private static async Task<SensorSample> EvaluateFileSensorAsync(
        SensorDefinition sensor,
        SensorRuntimeContext context,
        Stopwatch sw,
        CancellationToken token)
    {
        if (!SensorDefinition.TryResolveSafeLocalFilePath(sensor.FilePath, out var expandedPath, out var pathError))
        {
            return new SensorSample(false, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds, null, pathError ?? "Blocked unsafe file path.");
        }

        if (!File.Exists(expandedPath))
        {
            return new SensorSample(false, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds, null, $"File not found: '{expandedPath}'.");
        }

        using var fs = new FileStream(
            expandedPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        if (sensor.FileMode == FileSensorReadMode.TailNewLinesRegex)
        {
            var tailKey = SensorRuntimeContext.BuildTailKey(sensor.Id, expandedPath);
            if (!context.TryGetTailOffset(tailKey, out var offset) || offset > fs.Length)
            {
                // If file truncated or uninitialized, start reading from current offset (or 0 if explicitly small/new)
                offset = Math.Min(offset, fs.Length);
            }

            fs.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
            var appended = await reader.ReadToEndAsync(token).ConfigureAwait(false);
            context.SetTailOffset(tailKey, fs.Position);

            if (string.IsNullOrEmpty(appended))
            {
                return new SensorSample(true, false, string.Empty, null, null, sw.Elapsed.TotalMilliseconds);
            }

            var op = sensor.Operator == SensorComparisonOperator.Contains || sensor.Operator == SensorComparisonOperator.MatchesRegex
                ? sensor.Operator
                : SensorComparisonOperator.MatchesRegex;

            var eval = ApplyComparison(appended.Trim(), op, sensor.ExpectedValue);
            ApplyVariableCaptures(sensor, context, appended.Trim(), eval.Captures);

            return new SensorSample(
                Succeeded: true,
                IsMatch: eval.IsMatch,
                RawText: TruncatePreview(appended.Trim(), 180),
                NumericValue: eval.NumericValue,
                Captures: eval.Captures,
                ElapsedMs: sw.Elapsed.TotalMilliseconds);
        }

        // Read up to 2 MB for WholeTextMatch or JsonPathQuery
        const int maxBytes = 2 * 1024 * 1024;
        if (fs.Length > maxBytes)
        {
            fs.Seek(-maxBytes, SeekOrigin.End);
        }

        using var fullReader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var content = await fullReader.ReadToEndAsync(token).ConfigureAwait(false);

        if (sensor.FileMode == FileSensorReadMode.JsonPathQuery)
        {
            var extracted = ExtractJsonPathValue(content, sensor.JsonPath);
            if (extracted is null)
            {
                return new SensorSample(true, false, "<path not found>", null, null, sw.Elapsed.TotalMilliseconds);
            }

            var jsonEval = ApplyComparison(extracted, sensor.Operator, sensor.ExpectedValue);
            ApplyVariableCaptures(sensor, context, extracted, jsonEval.Captures);

            return new SensorSample(
                Succeeded: true,
                IsMatch: jsonEval.IsMatch,
                RawText: extracted,
                NumericValue: jsonEval.NumericValue,
                Captures: jsonEval.Captures,
                ElapsedMs: sw.Elapsed.TotalMilliseconds);
        }

        var textEval = ApplyComparison(content, sensor.Operator, sensor.ExpectedValue);
        ApplyVariableCaptures(sensor, context, TruncatePreview(content.Trim(), 180), textEval.Captures);

        return new SensorSample(
            Succeeded: true,
            IsMatch: textEval.IsMatch,
            RawText: TruncatePreview(content.Trim(), 180),
            NumericValue: textEval.NumericValue,
            Captures: textEval.Captures,
            ElapsedMs: sw.Elapsed.TotalMilliseconds);
    }

    public static ScreenBgraFrame PreprocessOcrFrame(ScreenBgraFrame source, OcrPreprocessMode mode)
    {
        if (mode == OcrPreprocessMode.None || source.BgraPixels.Length < 4)
        {
            return source;
        }

        var copy = new byte[source.BgraPixels.Length];
        for (var i = 0; i <= source.BgraPixels.Length - 4; i += 4)
        {
            var b = source.BgraPixels[i];
            var g = source.BgraPixels[i + 1];
            var r = source.BgraPixels[i + 2];

            var luma = (int)(0.299 * r + 0.587 * g + 0.114 * b);
            byte outVal;

            if (mode == OcrPreprocessMode.ThresholdInvert)
            {
                // Light/glowing UI text on dark background -> crisp black text on white background for OCR
                outVal = luma >= 128 ? (byte)0 : (byte)255;
            }
            else
            {
                // HighContrast stretch around midpoint 128
                var stretched = (int)Math.Round((luma - 128) * 2.1 + 128);
                outVal = (byte)Math.Clamp(stretched, 0, 255);
            }

            copy[i] = outVal;
            copy[i + 1] = outVal;
            copy[i + 2] = outVal;
            copy[i + 3] = 255;
        }

        return new ScreenBgraFrame(source.Width, source.Height, copy);
    }

    public static (bool IsMatch, double? NumericValue, IReadOnlyDictionary<string, string>? Captures) ApplyComparison(
        string actual,
        SensorComparisonOperator op,
        string expected)
    {
        var safeActual = actual ?? string.Empty;
        var safeExpected = expected ?? string.Empty;
        var numericActual = TryExtractFirstNumber(safeActual);

        switch (op)
        {
            case SensorComparisonOperator.Contains:
                return (string.IsNullOrEmpty(safeExpected)
                    ? !string.IsNullOrWhiteSpace(safeActual)
                    : safeActual.Contains(safeExpected, StringComparison.OrdinalIgnoreCase),
                    numericActual, null);

            case SensorComparisonOperator.NotContains:
                return (string.IsNullOrEmpty(safeExpected)
                    ? string.IsNullOrWhiteSpace(safeActual)
                    : !safeActual.Contains(safeExpected, StringComparison.OrdinalIgnoreCase),
                    numericActual, null);

            case SensorComparisonOperator.Equals:
                return (string.Equals(safeActual.Trim(), safeExpected.Trim(), StringComparison.OrdinalIgnoreCase),
                    numericActual, null);

            case SensorComparisonOperator.StartsWith:
                return (string.IsNullOrEmpty(safeExpected)
                    ? !string.IsNullOrWhiteSpace(safeActual)
                    : safeActual.TrimStart().StartsWith(safeExpected, StringComparison.OrdinalIgnoreCase),
                    numericActual, null);

            case SensorComparisonOperator.MatchesRegex:
            {
                if (string.IsNullOrEmpty(safeExpected))
                {
                    return (!string.IsNullOrEmpty(safeActual), numericActual, null);
                }

                var regex = new Regex(safeExpected, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
                var match = regex.Match(safeActual);
                if (!match.Success)
                {
                    return (false, numericActual, null);
                }

                var captures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var groupName in regex.GetGroupNames())
                {
                    if (match.Groups[groupName].Success)
                    {
                        captures[groupName] = match.Groups[groupName].Value;
                    }
                }
                return (true, numericActual, captures);
            }

            case SensorComparisonOperator.NumberGreaterThan:
            {
                var expNum = TryExtractFirstNumber(safeExpected);
                var ok = numericActual.HasValue && expNum.HasValue && numericActual.Value > expNum.Value;
                return (ok, numericActual, null);
            }

            case SensorComparisonOperator.NumberGreaterOrEqual:
            {
                var expNum = TryExtractFirstNumber(safeExpected);
                var ok = numericActual.HasValue && expNum.HasValue && numericActual.Value >= expNum.Value;
                return (ok, numericActual, null);
            }

            case SensorComparisonOperator.NumberLessThan:
            {
                var expNum = TryExtractFirstNumber(safeExpected);
                var ok = numericActual.HasValue && expNum.HasValue && numericActual.Value < expNum.Value;
                return (ok, numericActual, null);
            }

            case SensorComparisonOperator.NumberLessOrEqual:
            {
                var expNum = TryExtractFirstNumber(safeExpected);
                var ok = numericActual.HasValue && expNum.HasValue && numericActual.Value <= expNum.Value;
                return (ok, numericActual, null);
            }

            case SensorComparisonOperator.NumberEquals:
            {
                var expNum = TryExtractFirstNumber(safeExpected);
                var ok = numericActual.HasValue && expNum.HasValue && Math.Abs(numericActual.Value - expNum.Value) < 0.0001;
                return (ok, numericActual, null);
            }

            default:
                return (false, numericActual, null);
        }
    }

    public static string? ExtractJsonPathValue(string json, string? path)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });

        var current = doc.RootElement;
        var cleanedPath = (path ?? string.Empty).Trim().TrimStart('$').TrimStart('.');
        if (!string.IsNullOrEmpty(cleanedPath))
        {
            var segments = cleanedPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
            foreach (var seg in segments)
            {
                var propName = seg;
                int? arrayIdx = null;
                var bracketOpen = seg.IndexOf('[');
                if (bracketOpen >= 0 && seg.EndsWith(']'))
                {
                    propName = seg[..bracketOpen];
                    var idxStr = seg[(bracketOpen + 1)..^1];
                    if (int.TryParse(idxStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIdx))
                    {
                        arrayIdx = parsedIdx;
                    }
                }

                if (!string.IsNullOrEmpty(propName))
                {
                    if (current.ValueKind != JsonValueKind.Object || !TryGetPropertyCaseInsensitive(current, propName, out current))
                    {
                        return null;
                    }
                }

                if (arrayIdx.HasValue)
                {
                    if (current.ValueKind != JsonValueKind.Array || arrayIdx.Value < 0 || arrayIdx.Value >= current.GetArrayLength())
                    {
                        return null;
                    }
                    current = current[arrayIdx.Value];
                }
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => null,
            _ => current.GetRawText()
        };
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static double? TryExtractFirstNumber(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // Remove thousands separators inside digits like "1,432,971" before matching
        var cleaned = Regex.Replace(text, @"(?<=\d),(?=\d{3}\b)", string.Empty);
        var m = Regex.Match(cleaned, @"-?\d+(\.\d+)?");
        if (m.Success && double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
        {
            return num;
        }

        return null;
    }

    private static void ApplyVariableCaptures(
        SensorDefinition sensor,
        SensorRuntimeContext context,
        string primaryValue,
        IReadOnlyDictionary<string, string>? captures)
    {
        if (!string.IsNullOrWhiteSpace(sensor.CaptureVariableName))
        {
            var varName = sensor.CaptureVariableName.Trim();
            if (captures is not null && captures.TryGetValue("1", out var firstGroup))
            {
                context.Variables[varName] = firstGroup;
            }
            else
            {
                context.Variables[varName] = primaryValue;
            }
        }

        if (captures is not null)
        {
            foreach (var kv in captures)
            {
                if (!int.TryParse(kv.Key, out _))
                {
                    context.Variables[kv.Key] = kv.Value;
                }
            }
        }
    }

    public static (bool Found, ScreenPoint? TargetPoint, string MatchedText) LocateOcrTextOnScreen(
        IReadOnlyList<OcrWordBox>? screenWords,
        string? query,
        SensorComparisonOperator op = SensorComparisonOperator.Contains,
        int offsetX = 0,
        int offsetY = 0)
    {
        if (screenWords is null || screenWords.Count == 0 || string.IsNullOrWhiteSpace(query))
        {
            return (false, null, string.Empty);
        }

        var target = query.Trim();

        // 1. Single-word scan (supports exact, startsWith, regex, or substring with proportional X interpolation!)
        foreach (var word in screenWords)
        {
            if (string.IsNullOrWhiteSpace(word.Text)) continue;
            var wt = word.Text.Trim();
            var stripped = wt.Trim(',', '.', ':', ';', '!', '?', '"', '\'', '(', ')', '[', ']');

            if (op == SensorComparisonOperator.Equals)
            {
                if (string.Equals(wt, target, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(stripped, target, StringComparison.OrdinalIgnoreCase))
                {
                    var c = word.Bounds.Center;
                    return (true, new ScreenPoint(c.X + offsetX, c.Y + offsetY), wt);
                }
            }
            else if (op == SensorComparisonOperator.StartsWith)
            {
                if (wt.StartsWith(target, StringComparison.OrdinalIgnoreCase) ||
                    stripped.StartsWith(target, StringComparison.OrdinalIgnoreCase))
                {
                    var c = word.Bounds.Center;
                    return (true, new ScreenPoint(c.X + offsetX, c.Y + offsetY), wt);
                }
            }
            else if (op == SensorComparisonOperator.MatchesRegex)
            {
                var m = Regex.Match(wt, target, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));
                if (m.Success)
                {
                    var centerFrac = wt.Length > 0 ? (m.Index + m.Length / 2.0) / wt.Length : 0.5;
                    var px = word.Bounds.X + (int)Math.Round(word.Bounds.Width * Math.Clamp(centerFrac, 0.05, 0.95));
                    var py = word.Bounds.Y + word.Bounds.Height / 2;
                    return (true, new ScreenPoint(px + offsetX, py + offsetY), m.Value);
                }
            }
            else
            {
                // Contains (default): interpolate horizontal click center onto the matched substring within the word
                var subIdx = wt.IndexOf(target, StringComparison.OrdinalIgnoreCase);
                if (subIdx >= 0)
                {
                    var centerFrac = wt.Length > 0 ? (subIdx + target.Length / 2.0) / wt.Length : 0.5;
                    var px = word.Bounds.X + (int)Math.Round(word.Bounds.Width * Math.Clamp(centerFrac, 0.05, 0.95));
                    var py = word.Bounds.Y + word.Bounds.Height / 2;
                    return (true, new ScreenPoint(px + offsetX, py + offsetY), wt);
                }
            }
        }

        // 2. Multi-word contiguous phrase scan (e.g. "read file" or "Show in File Explorer")
        var queryTokens = target.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (queryTokens.Length > 1 && screenWords.Count >= queryTokens.Length)
        {
            for (var i = 0; i <= screenWords.Count - queryTokens.Length; i++)
            {
                var spanBuilder = new StringBuilder();
                for (var k = 0; k < queryTokens.Length; k++)
                {
                    if (k > 0) spanBuilder.Append(' ');
                    spanBuilder.Append(screenWords[i + k].Text.Trim());
                }

                var spanStr = spanBuilder.ToString();
                var spanMatch = op switch
                {
                    SensorComparisonOperator.Equals => string.Equals(spanStr, target, StringComparison.OrdinalIgnoreCase),
                    SensorComparisonOperator.StartsWith => spanStr.StartsWith(target, StringComparison.OrdinalIgnoreCase),
                    SensorComparisonOperator.MatchesRegex => Regex.IsMatch(spanStr, target, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150)),
                    _ => spanStr.Contains(target, StringComparison.OrdinalIgnoreCase)
                };

                if (spanMatch)
                {
                    int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
                    for (var k = 0; k < queryTokens.Length; k++)
                    {
                        var b = screenWords[i + k].Bounds;
                        if (b.X < minX) minX = b.X;
                        if (b.Y < minY) minY = b.Y;
                        if (b.X + b.Width > maxX) maxX = b.X + b.Width;
                        if (b.Y + b.Height > maxY) maxY = b.Y + b.Height;
                    }

                    var cx = (minX + maxX) / 2;
                    var cy = (minY + maxY) / 2;
                    return (true, new ScreenPoint(cx + offsetX, cy + offsetY), spanStr);
                }
            }
        }

        return (false, null, string.Empty);
    }

    private static string TruncatePreview(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen] + "…";
}
