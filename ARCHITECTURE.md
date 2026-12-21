# Architecture Overview (v2.0 — OS-Native Engine)

## Overview

TaskbarVolumeControl v2 replaces geometric width-division heuristics with Windows' own native OS identity pipeline, completely out-of-process and implemented identically in two editions:

- **`rust/`** — Native Rust (`windows-rs` 0.58, pure Win32 GDI + DWM rounded-corner OSD, ~320 KB standalone `.exe`, ~3–10 MB RAM, lazy MTA COM initialization + idle working-set trim).
- **`dotnet/`** — .NET 8 C# / WinForms (zero third-party NuGet dependencies, direct COM interop).

## Data Flow

```
Mouse Wheel Event (WH_MOUSE_LL, < 0.05 ms, zero heap allocations in Rust)
    ↓  Fast root window class check (Shell_TrayWnd / Shell_SecondaryTrayWnd / Overflow / Thumbnail)
    ↓  High-resolution wheel delta accumulation + 500ms BoundingRectangle cache
Coordinator (Dedicated MTA Worker Thread, lazy-initialized in Rust)
    ↓  Cache hit? Skip UIA completely (< 2 ms total)
TaskbarDetector (CLSID_CUIAutomation8 + IUIAutomation2 timeouts + IUIAutomationCacheRequest)
    ↓  Win11: AutomationId "Appid: <AppID>" / TaskItemThumbnailView
    ↓  Win10 / EP / StartAllBack: MSTaskListWClass / TaskListThumbnailWnd
AppResolverService (CLSID_ApplicationResolver + Fallbacks)
    ↓  GetAppIDForWindow(hwnd) — identical to explorer.exe / Taskbar.dll
    ↓  UWP ApplicationFrameHost -> CoreWindow unwrapping
    ↓  DWMWA_CLOAKED + IVirtualDesktopManager + Never-Combine title/monitor disambiguation
AudioSessionEngine (All Active Render Endpoints, 6-Tier Cascade)
    ↓  Tier 1: Exact Window PID
    ↓  Tier 2: Same-Executable / WebView2 Process Tree (CreationTime-validated against PID reuse)
    ↓  Tier 3: Packaged App Identity (PackageFamilyName / AUMID)
    ↓  Tier 4: Shell AppID Match (GetAppIDForProcess — catches minimized-to-tray apps)
    ↓  Tier 5: Normalized Executable Path (incl. .lnk target & KnownFolder expansion)
    ↓  Tier 6: Shared GroupingParam expansion
ISimpleAudioVolume (All matched sessions across all active devices)
    ↓  Posted to UI thread
VolumeOSD (WS_EX_NOACTIVATE, Per-Monitor V2 DPI, flicker-free fade)
```

## Module Map

| Responsibility | Rust (`rust/src/`) | .NET (`dotnet/`) |
|---|---|---|
| Entrypoint, Tray, `--self-test`, `TaskbarCreated` | `main.rs` | `Program.cs` |
| Non-blocking `WH_MOUSE_LL` + high-res wheel | `mouse_hook.rs` | `MouseHook.cs` |
| Dedicated MTA worker, coalescing, rect cache | `coordinator.rs` | `Core/TaskbarVolumeCoordinator.cs` |
| Native UIA hit-test & window correlation | `taskbar_detector.rs` | `Core/TaskbarDetector.cs` |
| `CLSID_ApplicationResolver` & KnownFolders | `app_resolver.rs` | `Core/AppResolverService.cs` |
| Safe process metadata, tree walk, icon/PE info | `process_inspector.rs` | `Core/ProcessInspector.cs` |
| Multi-device WASAPI 6-tier matcher & Master Vol | `audio_engine.rs` | `Core/AudioSessionEngine.cs` |
| Non-activating multi-monitor OSD | `osd.rs` (GDI + DWM) | `VolumeOSD.cs` (WinForms) |
| Shared JSON settings & auto-start registry | `settings.rs` | `Settings.cs` |
| Direct COM / Win32 interop | `windows` crate + `#[interface]` | `Native/*.cs` |

## Threading & Safety Guarantees

1. **Hook Thread Safety**: `WH_MOUSE_LL` never executes COM, UIA, or WASAPI calls — eliminating `LowLevelHooksTimeout` hook removals and mouse stutter.
2. **COM Apartment Discipline**: All UIA, ApplicationResolver, VirtualDesktopManager, and WASAPI COM instances live exclusively on a single dedicated `COINIT_MULTITHREADED` (MTA) worker thread.
3. **Explorer Restart Resilience**: Listens for `RegisterWindowMessage("TaskbarCreated")` to re-register the tray icon and reset UIA/AppResolver caches cleanly.
4. **Per-Monitor V2 DPI Awareness**: Declared in both manifests (`rust/app.manifest` and `dotnet/TaskbarVolumeControl.csproj`) and reinforced via `SetProcessDpiAwarenessContext`, ensuring mouse coordinates and UIA bounding rectangles align 1:1 on mixed-DPI displays.
