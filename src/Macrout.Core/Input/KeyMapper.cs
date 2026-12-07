namespace Macrout.Core.Input;

/// <summary>
/// Bidirectional mapper between Macrout/pynput-compatible key strings and Win32 Virtual-Key codes.
/// Preserves compatibility with Python Macrout v2 JSON files while supporting native Windows keys.
/// </summary>
public static class KeyMapper
{
    private static readonly Dictionary<string, ushort> NameToVk = new(StringComparer.OrdinalIgnoreCase)
    {
        // Control & whitespace
        ["backspace"] = 0x08,
        ["back"] = 0x08,
        ["tab"] = 0x09,
        ["enter"] = 0x0D,
        ["return"] = 0x0D,
        ["shift"] = 0x10,
        ["shift_l"] = 0xA0,
        ["lshift"] = 0xA0,
        ["leftshift"] = 0xA0,
        ["shift_r"] = 0xA1,
        ["rshift"] = 0xA1,
        ["rightshift"] = 0xA1,
        ["ctrl"] = 0x11,
        ["control"] = 0x11,
        ["ctrl_l"] = 0xA2,
        ["lctrl"] = 0xA2,
        ["leftctrl"] = 0xA2,
        ["ctrl_r"] = 0xA3,
        ["rctrl"] = 0xA3,
        ["rightctrl"] = 0xA3,
        ["alt"] = 0x12,
        ["menu"] = 0x12,
        ["alt_l"] = 0xA4,
        ["lalt"] = 0xA4,
        ["leftalt"] = 0xA4,
        ["alt_r"] = 0xA5,
        ["alt_gr"] = 0xA5,
        ["ralt"] = 0xA5,
        ["rightalt"] = 0xA5,
        ["pause"] = 0x13,
        ["caps_lock"] = 0x14,
        ["capslock"] = 0x14,
        ["esc"] = 0x1B,
        ["escape"] = 0x1B,
        ["space"] = 0x20,
        [" "] = 0x20,

        // Navigation
        ["page_up"] = 0x21,
        ["pageup"] = 0x21,
        ["pgup"] = 0x21,
        ["page_down"] = 0x22,
        ["pagedown"] = 0x22,
        ["pgdn"] = 0x22,
        ["end"] = 0x23,
        ["home"] = 0x24,
        ["left"] = 0x25,
        ["up"] = 0x26,
        ["right"] = 0x27,
        ["down"] = 0x28,
        ["print_screen"] = 0x2C,
        ["printscreen"] = 0x2C,
        ["insert"] = 0x2D,
        ["ins"] = 0x2D,
        ["delete"] = 0x2E,
        ["del"] = 0x2E,

        // Windows / App keys
        ["cmd"] = 0x5B,
        ["cmd_l"] = 0x5B,
        ["win"] = 0x5B,
        ["lwin"] = 0x5B,
        ["cmd_r"] = 0x5C,
        ["rwin"] = 0x5C,
        ["apps"] = 0x5D,

        // Numpad
        ["num_lock"] = 0x90,
        ["numlock"] = 0x90,
        ["scroll_lock"] = 0x91,
        ["scrolllock"] = 0x91,
        ["numpad0"] = 0x60,
        ["numpad1"] = 0x61,
        ["numpad2"] = 0x62,
        ["numpad3"] = 0x63,
        ["numpad4"] = 0x64,
        ["numpad5"] = 0x65,
        ["numpad6"] = 0x66,
        ["numpad7"] = 0x67,
        ["numpad8"] = 0x68,
        ["numpad9"] = 0x69,
        ["multiply"] = 0x6A,
        ["add"] = 0x6B,
        ["subtract"] = 0x6D,
        ["decimal"] = 0x6E,
        ["divide"] = 0x6F,

        // US OEM punctuation
        [";"] = 0xBA,
        ["semicolon"] = 0xBA,
        ["="] = 0xBB,
        ["+"] = 0xBB,
        ["equals"] = 0xBB,
        [","] = 0xBC,
        ["comma"] = 0xBC,
        ["-"] = 0xBD,
        ["_"] = 0xBD,
        ["minus"] = 0xBD,
        ["."] = 0xBE,
        ["period"] = 0xBE,
        ["/"] = 0xBF,
        ["slash"] = 0xBF,
        ["`"] = 0xC0,
        ["~"] = 0xC0,
        ["grave"] = 0xC0,
        ["["] = 0xDB,
        ["lbracket"] = 0xDB,
        ["\\"] = 0xDC,
        ["backslash"] = 0xDC,
        ["]"] = 0xDD,
        ["rbracket"] = 0xDD,
        ["'"] = 0xDE,
        ["quote"] = 0xDE,

        // Media keys
        ["media_volume_mute"] = 0xAD,
        ["media_volume_down"] = 0xAE,
        ["media_volume_up"] = 0xAF,
        ["media_next"] = 0xB0,
        ["media_previous"] = 0xB1,
        ["media_play_pause"] = 0xB3,
    };

    private static readonly Dictionary<ushort, string> VkToCanonicalName;

    static KeyMapper()
    {
        // Function keys F1..F24
        for (var i = 1; i <= 24; i++)
        {
            NameToVk[$"f{i}"] = (ushort)(0x70 + (i - 1));
        }

        // Digits 0..9
        for (var c = '0'; c <= '9'; c++)
        {
            NameToVk[c.ToString()] = c;
            NameToVk[$"d{c}"] = c;
        }

        // Letters a..z
        for (var c = 'a'; c <= 'z'; c++)
        {
            NameToVk[c.ToString()] = (ushort)char.ToUpperInvariant(c);
        }

        VkToCanonicalName = new Dictionary<ushort, string>
        {
            [0x08] = "backspace",
            [0x09] = "tab",
            [0x0D] = "enter",
            [0x10] = "shift",
            [0xA0] = "shift_l",
            [0xA1] = "shift_r",
            [0x11] = "ctrl",
            [0xA2] = "ctrl_l",
            [0xA3] = "ctrl_r",
            [0x12] = "alt",
            [0xA4] = "alt_l",
            [0xA5] = "alt_r",
            [0x13] = "pause",
            [0x14] = "caps_lock",
            [0x1B] = "esc",
            [0x20] = "space",
            [0x21] = "page_up",
            [0x22] = "page_down",
            [0x23] = "end",
            [0x24] = "home",
            [0x25] = "left",
            [0x26] = "up",
            [0x27] = "right",
            [0x28] = "down",
            [0x2C] = "print_screen",
            [0x2D] = "insert",
            [0x2E] = "delete",
            [0x5B] = "cmd",
            [0x5C] = "cmd_r",
            [0x5D] = "apps",
            [0x90] = "num_lock",
            [0x91] = "scroll_lock",
            [0xBA] = ";",
            [0xBB] = "=",
            [0xBC] = ",",
            [0xBD] = "-",
            [0xBE] = ".",
            [0xBF] = "/",
            [0xC0] = "`",
            [0xDB] = "[",
            [0xDC] = "\\",
            [0xDD] = "]",
            [0xDE] = "'",
            [0xAD] = "media_volume_mute",
            [0xAE] = "media_volume_down",
            [0xAF] = "media_volume_up",
            [0xB0] = "media_next",
            [0xB1] = "media_previous",
            [0xB3] = "media_play_pause",
        };

        for (var i = 1; i <= 24; i++)
        {
            VkToCanonicalName[(ushort)(0x70 + (i - 1))] = $"f{i}";
        }

        for (var i = 0; i <= 9; i++)
        {
            VkToCanonicalName[(ushort)('0' + i)] = i.ToString();
            VkToCanonicalName[(ushort)(0x60 + i)] = $"numpad{i}";
        }

        VkToCanonicalName[0x6A] = "multiply";
        VkToCanonicalName[0x6B] = "add";
        VkToCanonicalName[0x6D] = "subtract";
        VkToCanonicalName[0x6E] = "decimal";
        VkToCanonicalName[0x6F] = "divide";

        for (var c = 'A'; c <= 'Z'; c++)
        {
            VkToCanonicalName[c] = char.ToLowerInvariant(c).ToString();
        }
    }

    public static bool TryGetVirtualKey(string? keyCode, out ushort virtualKey)
    {
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(keyCode))
        {
            return false;
        }

        var normalized = keyCode.Trim();
        if (normalized.StartsWith("Key.", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[4..];
        }
        else if (normalized.StartsWith('<') && normalized.EndsWith('>') && normalized.Length > 2)
        {
            normalized = normalized[1..^1];
        }

        if (NameToVk.TryGetValue(normalized, out virtualKey))
        {
            return true;
        }

        if (normalized.StartsWith("vk_", StringComparison.OrdinalIgnoreCase) &&
            ushort.TryParse(normalized[3..], System.Globalization.NumberStyles.HexNumber, null, out virtualKey))
        {
            return virtualKey > 0;
        }

        return false;
    }

    public static string FromVirtualKey(ushort virtualKey)
    {
        if (VkToCanonicalName.TryGetValue(virtualKey, out var name))
        {
            return name;
        }

        return $"vk_{virtualKey:X2}";
    }

    public static bool IsExtendedVirtualKey(ushort vk) =>
        vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28
            or 0x2C or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D
            or 0x6F or 0x90 or 0xA3 or 0xA5;

    public static ushort NormalizeModifierFamily(ushort vk) =>
        vk switch
        {
            0xA0 or 0xA1 => 0x10, // Shift
            0xA2 or 0xA3 => 0x11, // Ctrl
            0xA4 or 0xA5 => 0x12, // Alt
            0x5B or 0x5C => 0x5B, // Win
            _ => vk
        };
}
