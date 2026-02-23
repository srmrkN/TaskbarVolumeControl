# Taskbar Volume Control

Windows utility for adjusting individual application volumes by scrolling the mouse wheel over their taskbar buttons.

## Features

- Per-application volume control via taskbar
- Configurable volume step (1-20%)
- Works with multi-process apps (Chrome, Edge, etc.)
- Minimal CPU usage with smart throttling
- System tray integration
- Persistent settings

## Installation

1. Download the latest release or build from source
2. Run `TaskbarVolumeControl.exe`
3. The app will appear in your system tray

## Usage

1. Hover your mouse over any application's taskbar button
2. Scroll the mouse wheel:
   - Scroll up = increase volume
   - Scroll down = decrease volume

## Configuration

Right-click the system tray icon to access settings:

- **Volume Step**: Choose from 1% to 20% per scroll (default: 2%)
- **Show Debug Console**: Enable detailed logging for troubleshooting
- **About**: View current settings

Settings are automatically saved to:
`%APPDATA%\TaskbarVolumeControl\settings.json`

## Build from Source

```bash
dotnet build -c Release
```

The executable will be in `bin/Release/net8.0-windows/`

## Requirements

- Windows 10/11
- .NET 8 Runtime

## Technical Details

- Low-level mouse hooks (WH_MOUSE_LL) for global wheel detection
- Windows Shell API for taskbar button identification
- NAudio for Core Audio API session management
- Process name matching for multi-process applications
- Geometric mapping for button position detection

## Known Limitations

- Requires active audio session for the application
- Position detection is heuristic-based
- Windows 11 centered taskbar may require adjustment

## Troubleshooting

Enable "Show Debug Console" from the tray menu to see detailed logs of:
- Mouse wheel events
- Taskbar button detection
- Audio session matching
- Volume adjustments

## License

MIT License - feel free to use and modify
