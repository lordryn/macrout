using System.Globalization;
using Macrout.Core.Interop;

namespace Macrout.Core.Sensors;

public enum SensorKind
{
    OcrRegion,
    PixelColor,
    FileStream,
    ImageTemplate
}

public enum SensorComparisonOperator
{
    Contains,
    NotContains,
    Equals,
    StartsWith,
    MatchesRegex,
    NumberGreaterThan,
    NumberGreaterOrEqual,
    NumberLessThan,
    NumberLessOrEqual,
    NumberEquals
}

public enum OcrPreprocessMode
{
    None,
    HighContrast,
    ThresholdInvert
}

public enum FileSensorReadMode
{
    TailNewLinesRegex,
    WholeTextMatch,
    JsonPathQuery
}

public readonly record struct ScreenPoint(int X, int Y)
{
    public override string ToString() => $"({X}, {Y})";
}

public sealed record ScreenRect(int X, int Y, int Width, int Height)
{
    public static ScreenRect Default => new(100, 100, 240, 60);

    public ScreenPoint Center => new(X + Width / 2, Y + Height / 2);
}

public sealed record OcrWordBox(string Text, ScreenRect Bounds);

public sealed record OcrRecognitionOutput(string FullText, IReadOnlyList<OcrWordBox> LocalWords);

public sealed class SensorDefinition
{
    private string _cachedTemplateBase64 = string.Empty;
    private ScreenBgraFrame? _cachedTemplateFrame;

    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = "New Sensor";

    public SensorKind Kind { get; set; } = SensorKind.OcrRegion;

    // Screen ROI / Search Region (used by OcrRegion, PixelColor & ImageTemplate)
    public ScreenRect Region { get; set; } = ScreenRect.Default;

    // OCR options
    public OcrPreprocessMode OcrPreprocess { get; set; } = OcrPreprocessMode.None;

    // Pixel options
    public string TargetHexColor { get; set; } = "#0EA5E9";

    public int ColorTolerance { get; set; } = 28;

    // Image Template Match options
    public int TemplateWidth { get; set; }

    public int TemplateHeight { get; set; }

    public string TemplateBgraBase64 { get; set; } = string.Empty;

    public double MatchConfidenceThreshold { get; set; } = 0.88;

    // File / Stream options
    public string FilePath { get; set; } = string.Empty;

    public FileSensorReadMode FileMode { get; set; } = FileSensorReadMode.TailNewLinesRegex;

    public string JsonPath { get; set; } = string.Empty;

    // Optional sensor-level evaluation & variable extraction
    public SensorComparisonOperator Operator { get; set; } = SensorComparisonOperator.Contains;

    public string ExpectedValue { get; set; } = string.Empty;

    public string CaptureVariableName { get; set; } = string.Empty;

    public void SetTemplateFrame(ScreenBgraFrame frame)
    {
        TemplateWidth = frame.Width;
        TemplateHeight = frame.Height;
        TemplateBgraBase64 = ImageTemplateMatcher.EncodeTemplateBase64(frame);
        _cachedTemplateBase64 = TemplateBgraBase64;
        _cachedTemplateFrame = frame;
    }

    public ScreenBgraFrame? GetDecodedTemplateFrame()
    {
        if (TemplateWidth <= 0 || TemplateHeight <= 0 || string.IsNullOrWhiteSpace(TemplateBgraBase64))
        {
            return null;
        }

        if (_cachedTemplateFrame.HasValue && _cachedTemplateBase64 == TemplateBgraBase64)
        {
            return _cachedTemplateFrame;
        }

        _cachedTemplateFrame = ImageTemplateMatcher.DecodeTemplateBase64(TemplateWidth, TemplateHeight, TemplateBgraBase64);
        _cachedTemplateBase64 = TemplateBgraBase64;
        return _cachedTemplateFrame;
    }

    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Kind.ToString() : $"{Name} ({Kind})";

    public SensorDefinition Clone() => new()
    {
        Id = Id,
        Name = Name,
        Kind = Kind,
        Region = new ScreenRect(Region.X, Region.Y, Region.Width, Region.Height),
        OcrPreprocess = OcrPreprocess,
        TargetHexColor = TargetHexColor,
        ColorTolerance = ColorTolerance,
        TemplateWidth = TemplateWidth,
        TemplateHeight = TemplateHeight,
        TemplateBgraBase64 = TemplateBgraBase64,
        MatchConfidenceThreshold = MatchConfidenceThreshold,
        FilePath = FilePath,
        FileMode = FileMode,
        JsonPath = JsonPath,
        Operator = Operator,
        ExpectedValue = ExpectedValue,
        CaptureVariableName = CaptureVariableName
    };

    public static bool TryResolveSafeLocalFilePath(
        string? rawPath,
        out string resolvedLocalPath,
        out string? rejectionReason)
    {
        resolvedLocalPath = string.Empty;
        var expanded = Environment.ExpandEnvironmentVariables((rawPath ?? string.Empty).Trim());
        if (string.IsNullOrWhiteSpace(expanded))
        {
            rejectionReason = "File path is empty.";
            return false;
        }

        // Reject UNC, SMB, WebDAV, Win32/NT device namespaces, and URI schemes before any filesystem syscall
        if (expanded.StartsWith(@"\\", StringComparison.Ordinal) ||
            expanded.StartsWith("//", StringComparison.Ordinal) ||
            expanded.StartsWith(@"/\", StringComparison.Ordinal) ||
            expanded.StartsWith(@"\/", StringComparison.Ordinal) ||
            expanded.StartsWith(@"\??\", StringComparison.Ordinal) ||
            expanded.Contains("://", StringComparison.Ordinal) ||
            expanded.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            rejectionReason = "Blocked unsafe UNC, network, or device path in FileStream sensor.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(expanded);
        }
        catch (Exception ex)
        {
            rejectionReason = $"Invalid file path: {ex.Message}";
            return false;
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            fullPath.StartsWith("//", StringComparison.Ordinal) ||
            fullPath.Length < 3 ||
            !char.IsAsciiLetter(fullPath[0]) ||
            fullPath[1] != ':' ||
            (fullPath[2] != '\\' && fullPath[2] != '/'))
        {
            rejectionReason = "Blocked non-local or device file path in FileStream sensor.";
            return false;
        }

        var fileNameNoExt = Path.GetFileNameWithoutExtension(fullPath);
        if (IsReservedDosDeviceName(fileNameNoExt))
        {
            rejectionReason = $"Blocked reserved device name '{fileNameNoExt}' in FileStream sensor.";
            return false;
        }

        try
        {
            var drive = new DriveInfo(fullPath[..2]);
            if (drive.DriveType == DriveType.Network)
            {
                rejectionReason = $"Blocked network-mapped drive '{fullPath[..2]}' in FileStream sensor.";
                return false;
            }
        }
        catch
        {
            // Ignore DriveInfo probe errors on synthetic drive letters
        }

        resolvedLocalPath = fullPath;
        rejectionReason = null;
        return true;
    }

    private static bool IsReservedDosDeviceName(string? stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return false;
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is >= '1' and <= '9')
        {
            return true;
        }

        return false;
    }

    public static bool TryParseHexColor(string? hex, out (byte R, byte G, byte B) rgb)
    {
        rgb = (0, 0, 0);
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        var cleaned = hex.Trim().TrimStart('#');
        if (cleaned.Length == 6 &&
            byte.TryParse(cleaned[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
            byte.TryParse(cleaned[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
            byte.TryParse(cleaned[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            rgb = (r, g, b);
            return true;
        }

        return false;
    }
}

public sealed record SensorSample(
    bool Succeeded,
    bool IsMatch,
    string RawText,
    double? NumericValue,
    IReadOnlyDictionary<string, string>? Captures,
    double ElapsedMs,
    ScreenBgraFrame? CapturedFrame = null,
    string? DiagnosticError = null,
    ScreenPoint? MatchPoint = null,
    IReadOnlyList<OcrWordBox>? Words = null);

public sealed class SensorRuntimeContext
{
    private readonly Dictionary<string, long> _fileTailOffsets = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool TryGetTailOffset(string key, out long offset) => _fileTailOffsets.TryGetValue(key, out offset);

    public void SetTailOffset(string key, long offset) => _fileTailOffsets[key] = Math.Max(0, offset);

    public void PrimeFileTailToCurrentEnd(SensorDefinition sensor)
    {
        if (sensor.Kind != SensorKind.FileStream || sensor.FileMode != FileSensorReadMode.TailNewLinesRegex)
        {
            return;
        }

        if (!SensorDefinition.TryResolveSafeLocalFilePath(sensor.FilePath, out var safeLocalPath, out _))
        {
            return;
        }

        if (File.Exists(safeLocalPath))
        {
            try
            {
                var key = BuildTailKey(sensor.Id, safeLocalPath);
                _fileTailOffsets[key] = new FileInfo(safeLocalPath).Length;
            }
            catch
            {
            }
        }
    }

    public static string BuildTailKey(Guid sensorId, string fullPath) => $"{sensorId:N}:{fullPath}";
}

public interface IOcrTextRecognizer
{
    Task<string> RecognizeTextAsync(ScreenBgraFrame frame, CancellationToken cancellationToken);

    async Task<OcrRecognitionOutput> RecognizeDetailedAsync(ScreenBgraFrame frame, CancellationToken cancellationToken)
    {
        var text = await RecognizeTextAsync(frame, cancellationToken).ConfigureAwait(false) ?? string.Empty;
        // Default token splitter for lightweight test mocks that only implement RecognizeTextAsync
        var words = new List<OcrWordBox>();
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var stepW = Math.Max(10, frame.Width / Math.Max(1, tokens.Length));
        for (var i = 0; i < tokens.Length; i++)
        {
            words.Add(new OcrWordBox(tokens[i], new ScreenRect(i * stepW, 0, stepW, Math.Max(10, frame.Height))));
        }
        return new OcrRecognitionOutput(text, words);
    }
}

public interface ISensorEvaluator
{
    Task<SensorSample> EvaluateAsync(
        SensorDefinition sensor,
        SensorRuntimeContext context,
        CancellationToken cancellationToken = default);
}
