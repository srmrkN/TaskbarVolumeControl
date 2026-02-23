# Architecture Overview

## Component Design

### 1. MouseHook (Low-Level Input Capture)
- Implements WH_MOUSE_LL hook for global mouse wheel events
- Captures WM_MOUSEWHEEL messages system-wide
- Extracts cursor position and scroll delta
- Minimal overhead, event-driven architecture

### 2. TaskbarButtonDetector (Window Identification)
- Primary: UI Automation API for accurate button detection
- Walks automation tree to find taskbar button elements
- Matches button names to window titles
- Fallback: Window enumeration with heuristics

### 3. TaskbarHelper (Legacy Detection)
- Alternative detection using Shell API
- Window class name matching (MSTaskListWClass, etc.)
- Window style filtering (WS_EX_TOOLWINDOW, etc.)
- Caching mechanism for performance

### 4. VolumeController (Audio Session Management)
- NAudio wrapper for Core Audio API
- Enumerates audio sessions via MMDeviceEnumerator
- Matches sessions by process ID
- Throttling to prevent excessive API calls (50ms)
- 2% volume steps for smooth control

## Data Flow

```
Mouse Wheel Event
    ↓
MouseHook (WH_MOUSE_LL)
    ↓
Extract cursor position + delta
    ↓
TaskbarButtonDetector.GetProcessIdAtPoint()
    ↓
UI Automation tree walk / Window enumeration
    ↓
Process ID identified
    ↓
VolumeController.AdjustVolume(processId, increase)
    ↓
Core Audio API session lookup
    ↓
SimpleAudioVolume.Volume adjustment
```

## Performance Considerations

1. Hook overhead: ~0.1ms per event (negligible)
2. Throttling: 50ms minimum between adjustments per process
3. Window cache: 1-second TTL to reduce enumeration
4. UI Automation: Lazy evaluation, only when over taskbar

## Windows API Usage

### User32.dll
- SetWindowsHookEx: Install low-level mouse hook
- WindowFromPoint: Get window handle at cursor
- EnumWindows: Enumerate top-level windows
- GetWindowThreadProcessId: Map window to process

### UIAutomationClient
- AutomationElement.FromPoint: Get UI element at position
- TreeWalker: Navigate automation tree
- ClassName/Name properties: Identify taskbar buttons

### Core Audio (via NAudio)
- MMDeviceEnumerator: Access audio devices
- AudioSessionManager: Enumerate active sessions
- SimpleAudioVolume: Per-session volume control

## Error Handling

- Silent failure for missing audio sessions
- Graceful degradation if UI Automation unavailable
- Exception catching in all P/Invoke calls
- Debug output for troubleshooting

## Thread Safety

- All operations on UI thread (WinForms message pump)
- Hook callback marshaled to UI thread
- No explicit locking required
- Dictionary access single-threaded

## Future Enhancements

1. Visual feedback (OSD overlay showing volume level)
2. Configuration UI (adjust step size, throttle duration)
3. Per-application settings persistence
4. Support for Windows 11 centered taskbar
5. Multi-monitor taskbar support
6. Keyboard shortcuts for volume control
