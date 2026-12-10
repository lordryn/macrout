# Macrout 3.0 — Native Windows Automation NLE

> [!NOTE]
> **Looking for the legacy Python / PyQt5 version?** The original Python codebase (v2.x) is preserved on the [`v2-python`](https://github.com/lordryn/macrout/tree/v2-python) branch and [`v2.2`](https://github.com/lordryn/macrout/releases/tag/v2.2) tag.

Macrout is an **Automation Non-Linear Editor (NLE)** for Windows that treats mouse and keyboard input events as discrete, editable timeline objects rather than a flat tape recording.

Ported in **v3.0** from Python/PyQt5 to **native C# / .NET 8 (WPF + Win32 `SetWindowsHookEx` & `SendInput`)**, Macrout runs with zero Python runtime or pip dependencies, Per-Monitor V2 DPI accuracy, sub-millisecond `Stopwatch` timing, and full backward compatibility with Macrout v2/v1 `.json` macro files.

![Macrout Preview](https://github.com/user-attachments/assets/daf2e819-280e-4518-a7e4-a7c8853563f3)

---

## ✨ What's New in v3.0 (Native Port & Cleanup)

* **100% Native Windows Engine (`Macrout.Core`)**
  * Dedicated low-level Win32 hook pump (`WH_MOUSE_LL` & `WH_KEYBOARD_LL`) that ignores synthetic/injected events and OS key-repeat spam so holding a key records a clean atomic `Press` → `Release` pair.
  * Native Win32 playback combining Per-Monitor V2 `SetCursorPos` (avoiding `MOUSEEVENTF_ABSOLUTE` Raw Input delta spikes in games) with `SendInput` mouse buttons and hardware scan codes (`MapVirtualKey`) for multi-monitor and game compatibility.
  * Automatic held-input tracking guarantees any pressed mouse buttons or keys are cleanly released on stop or emergency abort.
* **Fixes & Cleanups Over v2.1**
  * **Full Clipboard Support**: Working **Cut (`Ctrl+X`)**, **Copy (`Ctrl+C`)**, **Paste (`Ctrl+V`)**, and **Duplicate (`Ctrl+D`)** (previously unimplemented stubs in v2.1).
  * **Section Flags (`Ctrl+G`)**: Styled emerald section divider rows that retain their formatting during live execution highlighting.
  * **Paired Coordinate Jitter (`Pos Jitter`)**: Humanization pixel variance now works on recorded `Mouse Press` / `Mouse Release` pairs—keeping stationary click releases aligned with jittered press targets so humanized clicks never turn into accidental drags.
  * **Self-Recording Protection**: Automatically filters out the Record/Stop hotkey chord and clicks inside Macrout's own window.
  * **Safe Drag & Drop + Hide Releases**: Reordering (`Insert Above` / `Insert Below`) and live row highlighting stay properly synchronized even when `Hide Release Events` is enabled.
  * **Restored Playback Telemetry**: Brought back **"Set Start Line (`▶`)"** (begin Loop 1 from any chosen row) and live loop/remaining time countdowns.

---

## 🏗️ Project Architecture

```text
Macrout.sln
├── src/
│   ├── Macrout.Core/        # Pure .NET 8 domain, JSON serializer, timeline NLE logic & Win32 P/Invoke engine
│   └── Macrout.App/         # Per-Monitor V2 DPI-aware .NET 8 WPF dark NLE desktop application
└── tests/
    └── Macrout.Tests/       # xUnit test suite (v1/v2 JSON compatibility, pairing, reordering, playback & fail-safe)
```

---

## 🚀 Build, Test & Publish

Requires the **.NET 8 SDK** on Windows 10/11.

```powershell
# Run unit tests
dotnet test Macrout.sln

# Run Macrout
dotnet run --project src/Macrout.App/Macrout.App.csproj

# Publish standalone single-file native executable
dotnet publish src/Macrout.App/Macrout.App.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

---

## 🎮 Usage & Shortcuts

| Action | Default Shortcut | Notes |
| :--- | :--- | :--- |
| **Start / Stop Recording** | `Ctrl+Alt+R` | Configurable via **Settings → Configure Global Hotkeys** (supports key capture & `<ctrl>+<alt>+r` syntax) |
| **Start / Stop Playback** | `Ctrl+Alt+P` | Configurable global hotkey |
| **Emergency Fail-Safe** | Move cursor to `(0, 0)` | Moving the mouse into the top-left corner (`<= 5px`) immediately aborts playback and releases held inputs |
| **Cut / Copy / Paste / Duplicate** | `Ctrl+X` / `C` / `V` / `D` | Works across single or multi-row selections |
| **Insert Section Flag / Wait** | `Ctrl+G` / `Ctrl+W` | Inserts non-executable comment header or `1.0s` pause |
| **Delete Selected** | `Delete` | Honors **Smart Delete** to remove matching release events automatically |
