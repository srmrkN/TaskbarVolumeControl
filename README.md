# Taskbar Volume Control

Windows utility for adjusting individual application volumes by scrolling the mouse wheel over their taskbar buttons or hover thumbnail previews.

## Two Editions (Same OS-Native Engine)

This repository provides **two feature-identical editions** sharing the same `%APPDATA%\TaskbarVolumeControl\settings.json`, single-instance mutex, `--self-test` diagnostics, and 100% OS-native detection algorithm:

| Edition | Directory | Runtime Requirements | Standalone Binary Size | Typical RAM Usage | Best For |
|---|---|---|---|---|---|
| **Native Rust** *(Recommended)* | `rust/` | **None** (zero external dependencies) | **~320 KB** single `.exe` | **~3–10 MB** | Daily use, lowest footprint, portable distribution |
| **.NET 8 (C# / WinForms)** | `dotnet/` | .NET 8 Desktop Runtime (x64) | ~250 KB (+ runtime) | ~35–45 MB | Easy C# modification in Visual Studio / Rider |

## Features

- **100% OS-Native Button Detection (Zero Heuristics)**: Uses native COM UI Automation (`CLSID_CUIAutomation8`) + Windows Shell `IApplicationResolver` (`appresolver.dll`) — the exact same API `explorer.exe` uses to map windows to taskbar buttons.
- **Full Windows 10 & Windows 11 (21H2–26H2) Support**:
  - Windows 11 centered or left-aligned XAML taskbar (`Taskbar.View.dll`)
  - Combined and **"Never combine"** (uncombined with labels) modes
  - Multi-monitor taskbars (`Shell_SecondaryTrayWnd`) with Per-Monitor V2 DPI scaling
  - Taskbar overflow flyout (`...`) and hover thumbnail previews
  - Windows 10, ExplorerPatcher, and StartAllBack (`MSTaskListWClass`)
- **Multi-Device & Multi-Process Audio Matching**:
  - Scans **all active output audio devices** (catches apps routed to headsets, speakers, HDMI, or Windows per-app sound routing)
  - Full support for Chromium browsers (Chrome, Edge, Brave, Opera), Electron apps (Discord dual voice+UI sessions, Spotify, Slack, VS Code), Firefox, WebView2/Teams, UWP/Microsoft Store apps (`ApplicationFrameHost` unwrapping), and apps minimized to tray
- **Non-Focus-Stealing Multi-Monitor OSD**: Clean volume overlay appearing on the active monitor without stealing focus from games or apps.
- **Safe for Anti-Cheat & Antivirus**: Pure out-of-process user-mode OS APIs — no DLL injection into `explorer.exe`, no kernel drivers, no conflicts with Vanguard / EAC / BattlEye.

## Usage

1. Run `TaskbarVolumeControl.exe` (appears in the system tray).
2. Hover your mouse over any application's taskbar icon (or hover preview thumbnail).
3. Scroll the mouse wheel:
   - **Scroll up**: Increase volume (automatically unmutes if muted)
   - **Scroll down**: Decrease volume

## Configuration

Right-click the system tray icon:

- **Volume Step**: 1%, 2%, 3%, 5%, 10%, 15%, or 20% per notch
- **Show Volume Overlay (OSD)**: Toggle on-screen volume display
- **Unmute When Scrolling Up**: Automatically unmute muted sessions on scroll-up
- **Scroll Empty Taskbar / Tray = Master Volume**: Optionally control system master volume over empty taskbar space or the system tray
- **Start With Windows**: Register/unregister auto-start for the current user
- **Show Debug Console**: Inspect live UIA hit-test results, `AppId` resolution, audio match tier, device name, and latency in milliseconds

Settings are stored in `%APPDATA%\TaskbarVolumeControl\settings.json`.

## Diagnostics

Run either edition with `--self-test` to inspect all detected taskbar buttons, resolved AppIDs/PIDs, and matched WASAPI sessions across all audio devices:

```bash
TaskbarVolumeControl.exe --self-test
```

## Build from Source

### Native Rust Edition (`rust/`)

Requires Rust stable (`x86_64-pc-windows-msvc`) and Visual Studio C++ Build Tools:

```bash
cd rust
cargo build --release
```

Output: `rust/target/release/TaskbarVolumeControl.exe` (~320 KB standalone binary).

### .NET 8 C# Edition (`dotnet/`)

Requires .NET 8 SDK (zero external NuGet packages):

```bash
cd dotnet
dotnet build -c Release
```

Output: `dotnet/bin/Release/net8.0-windows/TaskbarVolumeControl.exe`.

## License

MIT License
