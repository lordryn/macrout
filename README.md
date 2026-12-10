# Macrout 3.1 — Native Windows Automation NLE & Visual Blueprint Engine

> [!NOTE]
> **Looking for the legacy Python / PyQt5 version?** The original Python codebase (v2.x) is preserved on the [`v2-python`](https://github.com/lordryn/macrout/tree/v2-python) branch and [`v2.2`](https://github.com/lordryn/macrout/releases/tag/v2.2) tag.

Macrout is a **Desktop Automation Non-Linear Editor (NLE)** for Windows that treats mouse, keyboard, and sensor-driven conditional workflows as structured, editable timeline and visual graph objects rather than a blind tape recording.

Built natively on **C# / .NET 8 (WPF + Win32 Low-Level Hooks, `SendInput`, & WinRT `Windows.Media.Ocr`)**, Macrout runs with zero external runtime bloat, Per-Monitor V2 DPI accuracy across multi-monitor workspaces, sub-millisecond `Stopwatch` timing, and full backward compatibility with Macrout v1/v2/v3.0 `.json` macro files.

![Macrout Preview](https://github.com/user-attachments/assets/daf2e819-280e-4518-a7e4-a7c8853563f3)

---

## ✨ Key Capabilities

* **Sleek Pro NLE 3-Pane Workspace**
  * Frameless dark chrome with dockable **Macro Library Sidebar**, central **Timeline ↔ Blueprint Stage Switcher**, and context-sensitive **Inspector / Batch NLE / Sensor Suite** drawer.
  * **Multi-Step Undo & Redo (`Ctrl+Z` / `Ctrl+Y`)** across timeline edits, batch transforms, sensors, and Blueprint graph wiring.
  * **Live Drag & Drop Insertion Line**, inline **proportional delay duration bars**, paired `Press ↔ Release` indicators, and **Batch Timing & Humanization** tools (delay scaling, idle-pause clamping, and bulk jitter).
* **Non-Intrusive Overlays for Any Target Application**
  * **Floating Mini-HUD (`WS_EX_NOACTIVATE`)**: Compact transport pill that starts/stops recording and playback without stealing foreground focus from your active application, plus optional **Click-Through Ghost Shield (`WS_EX_TRANSPARENT`)** during playback so Macrout never blocks clicks underneath it.
  * **Spatial Target Reticle & ROI Overlay**: Per-Monitor V2 click-through crosshairs, motion travel vectors, `Pos Jitter` zones, and interactive on-screen coordinate/color & bounding-box region pickers.
* **Sensor Suite & Blueprint Visual Graph Mode**
  * **Screen OCR Sensor**: Built-in Windows 10/11 `Windows.Media.Ocr` region recognition with optional contrast/threshold preprocessing, regex/numeric comparisons, and live ROI preview.
  * **Pixel / Color Match Sensor**: Sub-millisecond screen pixel/region RGB matching with configurable Euclidean tolerance.
  * **Live File & Log Stream Sensor**: Lock-free (`FileShare.ReadWrite`) log tailing with regex variable capture, whole-file text matching, and structured JSON path queries (`workflow.queue[0].count`).
  * **Visual Blueprint Canvas**: Pan/zoom node graph connecting `Flag`-delimited Timeline Sections with `Branch (If / Else)`, `Wait Until Sensor` (`On Match` / `On Timeout`), `Loop N Times`, and pure sensor data wires—while preserving flat `[...]` JSON compatibility for pure linear timelines.

---

## 🏗️ Project Architecture

```text
Macrout.sln
├── src/
│   ├── Macrout.Core/        # Pure .NET 8 domain, timeline NLE, Undo/Redo, Sensor Suite, Blueprint runtime & Win32 interop
│   └── Macrout.App/         # Per-Monitor V2 DPI-aware .NET 8 WPF Pro NLE shell, Mini-HUD, Spatial Overlays & WinRT OCR
└── tests/
    └── Macrout.Tests/       # xUnit suite (JSON compatibility, pairing, Undo/Redo, batch NLE, sensors & Blueprint execution)
```

---

## 🚀 Build, Test & Publish

Requires the **.NET 8 SDK** on Windows 10 (2004+) or Windows 11.

```powershell
# Run unit tests
dotnet test Macrout.sln -c Release

# Run Macrout
dotnet run --project src/Macrout.App/Macrout.App.csproj

# Publish lightweight framework-dependent single-file executable
dotnet publish src/Macrout.App/Macrout.App.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish

# Publish zero-dependency self-contained single-file executable
dotnet publish src/Macrout.App/Macrout.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish_standalone
```

---

## ⌨️ Keyboard Shortcuts

| Action | Default Shortcut | Notes |
| :--- | :--- | :--- |
| **Start / Stop Recording** | `Ctrl+Alt+R` | Configurable via **Settings → Configure Global Hotkeys** |
| **Start / Stop Playback** | `Ctrl+Alt+P` | Runs active Timeline or Blueprint Graph depending on selected mode |
| **Emergency Fail-Safe** | Move cursor to `(0, 0)` | Moving cursor into top-left corner (`<= 5px`) aborts and releases held inputs |
| **Undo / Redo** | `Ctrl+Z` / `Ctrl+Y` | Also supports `Ctrl+Shift+Z` across Timeline and Blueprint edits |
| **Cut / Copy / Paste / Duplicate** | `Ctrl+X` / `C` / `V` / `D` | Honors paired `Press` + `Release` events |
| **Insert Section Flag / Wait** | `Ctrl+G` / `Ctrl+W` | Flags also expose named callable sections to Blueprint nodes |
| **Disconnect Blueprint Pin** | `Alt+Click` on pin | Dragging an `Exec` output pin onto empty canvas opens quick-spawn node menu |
