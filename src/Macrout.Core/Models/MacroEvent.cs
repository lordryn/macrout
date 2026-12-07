namespace Macrout.Core.Models;

public enum MacroEventKind
{
    MousePress,
    MouseRelease,
    Click,
    Key,
    Wait,
    Flag
}

public abstract class MacroEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public abstract MacroEventKind Kind { get; }

    public abstract string JsonType { get; }

    public abstract string DisplayType { get; }

    public abstract string DisplayAction { get; }

    public virtual double DelaySeconds { get; set; }

    public virtual double DelayVarianceSeconds { get; set; }

    public virtual bool IsReleaseEvent => false;

    public abstract MacroEvent Clone();

    public double ComputeActualDelaySeconds(Random rng)
    {
        var baseDelay = Math.Max(0.0, DelaySeconds);
        var jitter = Math.Max(0.0, DelayVarianceSeconds);
        if (jitter <= 0.0)
        {
            return baseDelay;
        }

        var delta = (rng.NextDouble() * 2.0 - 1.0) * jitter;
        return Math.Max(0.0, baseDelay + delta);
    }
}

public abstract class MouseMacroEvent : MacroEvent
{
    public int X { get; set; }

    public int Y { get; set; }

    public string Button { get; set; } = "left";

    public int VariancePixels { get; set; }

    public (int X, int Y) ComputeJitteredPoint(Random rng)
    {
        var variance = Math.Max(0, VariancePixels);
        if (variance == 0)
        {
            return (X, Y);
        }

        var dx = rng.Next(-variance, variance + 1);
        var dy = rng.Next(-variance, variance + 1);
        return (X + dx, Y + dy);
    }
}

public sealed class MousePressEvent : MouseMacroEvent
{
    public MousePressEvent()
    {
    }

    public MousePressEvent(int x, int y, string button = "left", double delaySeconds = 0.1, int variancePixels = 0, double delayVarianceSeconds = 0.0)
    {
        X = x;
        Y = y;
        Button = NormalizeButton(button);
        DelaySeconds = Math.Max(0.0, delaySeconds);
        VariancePixels = Math.Max(0, variancePixels);
        DelayVarianceSeconds = Math.Max(0.0, delayVarianceSeconds);
    }

    public override MacroEventKind Kind => MacroEventKind.MousePress;
    public override string JsonType => "mouse_down";
    public override string DisplayType => "Mouse";
    public override string DisplayAction => "Press";

    public override MacroEvent Clone() =>
        new MousePressEvent(X, Y, Button, DelaySeconds, VariancePixels, DelayVarianceSeconds);

    internal static string NormalizeButton(string? button)
    {
        if (string.IsNullOrWhiteSpace(button))
        {
            return "left";
        }

        var cleaned = button.Trim().ToLowerInvariant();
        if (cleaned.Contains('.'))
        {
            cleaned = cleaned.Split('.')[^1];
        }

        return cleaned switch
        {
            "left" or "lbutton" => "left",
            "right" or "rbutton" => "right",
            "middle" or "mbutton" => "middle",
            "x1" or "xbutton1" => "x1",
            "x2" or "xbutton2" => "x2",
            _ => cleaned
        };
    }
}

public sealed class MouseReleaseEvent : MouseMacroEvent
{
    public MouseReleaseEvent()
    {
    }

    public MouseReleaseEvent(int x, int y, string button = "left", double delaySeconds = 0.1, int variancePixels = 0, double delayVarianceSeconds = 0.0)
    {
        X = x;
        Y = y;
        Button = MousePressEvent.NormalizeButton(button);
        DelaySeconds = Math.Max(0.0, delaySeconds);
        VariancePixels = Math.Max(0, variancePixels);
        DelayVarianceSeconds = Math.Max(0.0, delayVarianceSeconds);
    }

    public override MacroEventKind Kind => MacroEventKind.MouseRelease;
    public override string JsonType => "mouse_up";
    public override string DisplayType => "Mouse";
    public override string DisplayAction => "Release";
    public override bool IsReleaseEvent => true;

    public override MacroEvent Clone() =>
        new MouseReleaseEvent(X, Y, Button, DelaySeconds, VariancePixels, DelayVarianceSeconds);
}

public sealed class ClickEvent : MouseMacroEvent
{
    public ClickEvent()
    {
    }

    public ClickEvent(int x, int y, string button = "left", double delaySeconds = 0.1, int variancePixels = 0, double delayVarianceSeconds = 0.0)
    {
        X = x;
        Y = y;
        Button = MousePressEvent.NormalizeButton(button);
        DelaySeconds = Math.Max(0.0, delaySeconds);
        VariancePixels = Math.Max(0, variancePixels);
        DelayVarianceSeconds = Math.Max(0.0, delayVarianceSeconds);
    }

    public override MacroEventKind Kind => MacroEventKind.Click;
    public override string JsonType => "click";
    public override string DisplayType => "Mouse";
    public override string DisplayAction => "Click";

    public override MacroEvent Clone() =>
        new ClickEvent(X, Y, Button, DelaySeconds, VariancePixels, DelayVarianceSeconds);
}

public sealed class KeyMacroEvent : MacroEvent
{
    public KeyMacroEvent()
    {
    }

    public KeyMacroEvent(string keyCode, string action = "press", double delaySeconds = 0.1, double delayVarianceSeconds = 0.0)
    {
        KeyCode = NormalizeKeyCode(keyCode);
        Action = NormalizeAction(action);
        DelaySeconds = Math.Max(0.0, delaySeconds);
        DelayVarianceSeconds = Math.Max(0.0, delayVarianceSeconds);
    }

    public string KeyCode { get; set; } = "space";

    public string Action { get; set; } = "press";

    public override MacroEventKind Kind => MacroEventKind.Key;
    public override string JsonType => "key";
    public override string DisplayType => "Key";
    public override string DisplayAction => Action == "release" ? "Release" : "Press";
    public override bool IsReleaseEvent => Action == "release";

    public override MacroEvent Clone() =>
        new KeyMacroEvent(KeyCode, Action, DelaySeconds, DelayVarianceSeconds);

    public static string NormalizeAction(string? action)
    {
        var normalized = (action ?? "press").Trim().ToLowerInvariant();
        return normalized is "release" or "up" or "keyup" ? "release" : "press";
    }

    public static string NormalizeKeyCode(string? keyCode)
    {
        if (string.IsNullOrWhiteSpace(keyCode))
        {
            return "space";
        }

        var trimmed = keyCode.Trim();
        if (trimmed.StartsWith("Key.", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[4..];
        }

        if (trimmed.Length == 3 && trimmed[0] == '\'' && trimmed[2] == '\'')
        {
            trimmed = trimmed[1].ToString();
        }

        return trimmed.Length == 1 ? trimmed.ToLowerInvariant() : trimmed.ToLowerInvariant();
    }
}

public sealed class WaitEvent : MacroEvent
{
    public WaitEvent()
    {
        DelaySeconds = 1.0;
    }

    public WaitEvent(double durationSeconds = 1.0, double delayVarianceSeconds = 0.0)
    {
        DelaySeconds = Math.Max(0.0, durationSeconds);
        DelayVarianceSeconds = Math.Max(0.0, delayVarianceSeconds);
    }

    public double DurationSeconds
    {
        get => DelaySeconds;
        set => DelaySeconds = Math.Max(0.0, value);
    }

    public override MacroEventKind Kind => MacroEventKind.Wait;
    public override string JsonType => "wait";
    public override string DisplayType => "Wait";
    public override string DisplayAction => "Pause";

    public override MacroEvent Clone() =>
        new WaitEvent(DurationSeconds, DelayVarianceSeconds);
}

public sealed class FlagEvent : MacroEvent
{
    public FlagEvent()
    {
    }

    public FlagEvent(string text = "--- SECTION ---")
    {
        Text = string.IsNullOrWhiteSpace(text) ? "--- SECTION ---" : text;
    }

    public string Text { get; set; } = "--- SECTION ---";

    public override MacroEventKind Kind => MacroEventKind.Flag;
    public override string JsonType => "flag";
    public override string DisplayType => "Flag";
    public override string DisplayAction => "Section";

    public override double DelaySeconds
    {
        get => 0.0;
        set { }
    }

    public override double DelayVarianceSeconds
    {
        get => 0.0;
        set { }
    }

    public override MacroEvent Clone() => new FlagEvent(Text);
}
