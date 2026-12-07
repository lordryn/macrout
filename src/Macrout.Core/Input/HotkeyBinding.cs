namespace Macrout.Core.Input;

/// <summary>
/// Parses and matches global hotkey combinations.
/// Supports both legacy Python pynput syntax ("&lt;ctrl&gt;+&lt;alt&gt;+r") and Windows syntax ("Ctrl+Alt+R", "F8").
/// </summary>
public sealed class HotkeyBinding : IEquatable<HotkeyBinding>
{
    public HotkeyBinding(bool ctrl, bool alt, bool shift, bool win, ushort virtualKey)
    {
        if (virtualKey == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(virtualKey), "Virtual key must be non-zero.");
        }

        Ctrl = ctrl;
        Alt = alt;
        Shift = shift;
        Win = win;
        VirtualKey = virtualKey;
    }

    public bool Ctrl { get; }
    public bool Alt { get; }
    public bool Shift { get; }
    public bool Win { get; }
    public ushort VirtualKey { get; }

    public static HotkeyBinding DefaultRecord { get; } = new(ctrl: true, alt: true, shift: false, win: false, virtualKey: 'R');
    public static HotkeyBinding DefaultPlay { get; } = new(ctrl: true, alt: true, shift: false, win: false, virtualKey: 'P');

    public static bool TryParse(string? text, out HotkeyBinding? binding)
    {
        binding = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var ctrl = false;
        var alt = false;
        var shift = false;
        var win = false;
        ushort mainVk = 0;

        foreach (var rawPart in parts)
        {
            var token = rawPart.Trim();
            if (token.StartsWith('<') && token.EndsWith('>') && token.Length > 2)
            {
                token = token[1..^1].Trim();
            }

            switch (token.ToLowerInvariant())
            {
                case "ctrl" or "control" or "ctrl_l" or "ctrl_r":
                    ctrl = true;
                    break;
                case "alt" or "alt_l" or "alt_r" or "alt_gr":
                    alt = true;
                    break;
                case "shift" or "shift_l" or "shift_r":
                    shift = true;
                    break;
                case "win" or "cmd" or "super" or "lwin" or "rwin":
                    win = true;
                    break;
                default:
                    if (mainVk != 0 || !KeyMapper.TryGetVirtualKey(token, out mainVk))
                    {
                        return false;
                    }

                    // Disallow modifier-only main key
                    var family = KeyMapper.NormalizeModifierFamily(mainVk);
                    if (family is 0x10 or 0x11 or 0x12 or 0x5B)
                    {
                        return false;
                    }
                    break;
            }
        }

        if (mainVk == 0)
        {
            return false;
        }

        binding = new HotkeyBinding(ctrl, alt, shift, win, mainVk);
        return true;
    }

    public bool Matches(ushort triggerVk, bool ctrlDown, bool altDown, bool shiftDown, bool winDown) =>
        triggerVk == VirtualKey &&
        ctrlDown == Ctrl &&
        altDown == Alt &&
        shiftDown == Shift &&
        winDown == Win;

    public bool UsesVirtualKey(ushort vk)
    {
        if (vk == VirtualKey)
        {
            return true;
        }

        return KeyMapper.NormalizeModifierFamily(vk) switch
        {
            0x11 => Ctrl,
            0x12 => Alt,
            0x10 => Shift,
            0x5B => Win,
            _ => false
        };
    }

    public string ToDisplayString()
    {
        var tokens = new List<string>(5);
        if (Ctrl) tokens.Add("Ctrl");
        if (Alt) tokens.Add("Alt");
        if (Shift) tokens.Add("Shift");
        if (Win) tokens.Add("Win");
        tokens.Add(KeyMapper.FromVirtualKey(VirtualKey).ToUpperInvariant());
        return string.Join("+", tokens);
    }

    public string ToPynputString()
    {
        var tokens = new List<string>(5);
        if (Ctrl) tokens.Add("<ctrl>");
        if (Alt) tokens.Add("<alt>");
        if (Shift) tokens.Add("<shift>");
        if (Win) tokens.Add("<cmd>");
        var keyName = KeyMapper.FromVirtualKey(VirtualKey);
        tokens.Add(keyName.Length == 1 ? keyName : $"<{keyName}>");
        return string.Join("+", tokens);
    }

    public override string ToString() => ToDisplayString();

    public bool Equals(HotkeyBinding? other) =>
        other is not null &&
        Ctrl == other.Ctrl &&
        Alt == other.Alt &&
        Shift == other.Shift &&
        Win == other.Win &&
        VirtualKey == other.VirtualKey;

    public override bool Equals(object? obj) => obj is HotkeyBinding hb && Equals(hb);

    public override int GetHashCode() => HashCode.Combine(Ctrl, Alt, Shift, Win, VirtualKey);
}
