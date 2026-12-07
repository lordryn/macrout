using Macrout.Core.Input;
using Macrout.Core.Models;
using Macrout.Core.Serialization;

namespace Macrout.Tests;

public class SerializationAndHotkeyTests
{
    [Fact]
    public void Deserialize_PythonV2Json_LoadsAllEventTypesWithDefaults()
    {
        const string pythonV2Json = """
        [
            {
                "type": "flag",
                "text": "--- BOSS PHASE ---"
            },
            {
                "type": "mouse_down",
                "x": 640,
                "y": 480,
                "button": "left",
                "delay": 0.15,
                "delay_variance": 0.02
            },
            {
                "type": "mouse_up",
                "x": 640,
                "y": 480,
                "button": "left",
                "delay": 0.08
            },
            {
                "type": "key",
                "key_code": "Key.shift",
                "action": "press",
                "delay": 0.05
            },
            {
                "type": "wait",
                "duration": 1.25,
                "delay_variance": 0.1
            },
            {
                "type": "click",
                "x": 100,
                "y": 200,
                "button": "right",
                "delay": 0.2,
                "variance": 4,
                "delay_variance": 0.05
            }
        ]
        """;

        var events = MacroSerializer.Deserialize(pythonV2Json);

        Assert.Equal(6, events.Count);

        var flag = Assert.IsType<FlagEvent>(events[0]);
        Assert.Equal("--- BOSS PHASE ---", flag.Text);

        var down = Assert.IsType<MousePressEvent>(events[1]);
        Assert.Equal(640, down.X);
        Assert.Equal(480, down.Y);
        Assert.Equal("left", down.Button);
        Assert.Equal(0.15, down.DelaySeconds, 3);
        Assert.Equal(0, down.VariancePixels);
        Assert.Equal(0.02, down.DelayVarianceSeconds, 3);

        var up = Assert.IsType<MouseReleaseEvent>(events[2]);
        Assert.True(up.IsReleaseEvent);

        var key = Assert.IsType<KeyMacroEvent>(events[3]);
        Assert.Equal("shift", key.KeyCode);
        Assert.Equal("press", key.Action);

        var wait = Assert.IsType<WaitEvent>(events[4]);
        Assert.Equal(1.25, wait.DurationSeconds, 3);
        Assert.Equal(0.1, wait.DelayVarianceSeconds, 3);

        var click = Assert.IsType<ClickEvent>(events[5]);
        Assert.Equal("right", click.Button);
        Assert.Equal(4, click.VariancePixels);
    }

    [Fact]
    public void Deserialize_LegacyV1Json_ConvertsStringNumbersAndMouseActions()
    {
        const string legacyV1Json = """
        [
            {
                "type": "Mouse",
                "action": "press",
                "x": "320.0",
                "y": "240.0",
                "button_key": "left",
                "delay": "0.1250"
            },
            {
                "type": "Key",
                "action": "release",
                "x": "",
                "y": "",
                "button_key": "space",
                "delay": "0.0500"
            }
        ]
        """;

        var events = MacroSerializer.Deserialize(legacyV1Json);
        Assert.Equal(2, events.Count);

        var press = Assert.IsType<MousePressEvent>(events[0]);
        Assert.Equal(320, press.X);
        Assert.Equal(240, press.Y);
        Assert.Equal(0.125, press.DelaySeconds, 4);

        var keyRel = Assert.IsType<KeyMacroEvent>(events[1]);
        Assert.Equal("space", keyRel.KeyCode);
        Assert.Equal("release", keyRel.Action);
    }

    [Fact]
    public void SerializeAndDeserialize_PreservesMousePressVariance()
    {
        var original = new List<MacroEvent>
        {
            new FlagEvent("--- INTRO ---"),
            new MousePressEvent(500, 300, "left", 0.12, variancePixels: 6, delayVarianceSeconds: 0.03),
            new MouseReleaseEvent(500, 300, "left", 0.05, variancePixels: 0, delayVarianceSeconds: 0.01)
        };

        var json = MacroSerializer.Serialize(original);
        var loaded = MacroSerializer.Deserialize(json);

        Assert.Equal(3, loaded.Count);
        var loadedPress = Assert.IsType<MousePressEvent>(loaded[1]);
        Assert.Equal(6, loadedPress.VariancePixels);
        Assert.Equal(0.03, loadedPress.DelayVarianceSeconds, 4);
    }

    [Theory]
    [InlineData("<ctrl>+<alt>+r", true, true, false, 'R', "Ctrl+Alt+R")]
    [InlineData("Ctrl+Alt+P", true, true, false, 'P', "Ctrl+Alt+P")]
    [InlineData("<ctrl>+<shift>+f8", true, false, true, 0x77, "Ctrl+Shift+F8")]
    [InlineData("F6", false, false, false, 0x75, "F6")]
    public void HotkeyBinding_ParsesLegacyPynputAndWindowsFormats(
        string raw,
        bool expectedCtrl,
        bool expectedAlt,
        bool expectedShift,
        int expectedVk,
        string expectedDisplay)
    {
        var ok = HotkeyBinding.TryParse(raw, out var binding);

        Assert.True(ok);
        Assert.NotNull(binding);
        Assert.Equal(expectedCtrl, binding!.Ctrl);
        Assert.Equal(expectedAlt, binding.Alt);
        Assert.Equal(expectedShift, binding.Shift);
        Assert.Equal((ushort)expectedVk, binding.VirtualKey);
        Assert.Equal(expectedDisplay, binding.ToDisplayString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+Alt")]
    [InlineData("<shift>")]
    [InlineData("Ctrl+UnknownKeyXYZ")]
    public void HotkeyBinding_RejectsInvalidOrModifierOnlyStrings(string raw)
    {
        Assert.False(HotkeyBinding.TryParse(raw, out _));
    }
}
