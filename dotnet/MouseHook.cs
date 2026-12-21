using System;
using System.Drawing;
using System.Runtime.InteropServices;
using TaskbarVolumeControl.Native;

namespace TaskbarVolumeControl
{
    internal sealed class MouseWheelEventArgs : EventArgs
    {
        public Point Location { get; init; }
        public int Steps { get; init; }
        public bool Swallow { get; set; }
    }

    /// <summary>
    /// Ultra-fast low-level mouse hook (WH_MOUSE_LL).
    /// Performs ONLY lightweight taskbar-window hit-checks (<0.05 ms) on the hook thread
    /// to avoid LowLevelHooksTimeout; all UIA/COM/WASAPI work is dispatched asynchronously.
    /// Supports both standard notched scroll wheels and high-resolution/precision touchpads.
    /// </summary>
    internal sealed class MouseHook : IDisposable
    {
        private const int WH_MOUSE_LL = 14;
        private const int WM_MOUSEWHEEL = 0x020A;
        private const int WHEEL_DELTA = 120;

        private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        private readonly LowLevelMouseProc _proc;
        private readonly Func<Point, bool> _isInCachedAppButton;
        private IntPtr _hookId = IntPtr.Zero;
        private int _accumulatedDelta;
        private long _lastWheelTickMs;

        public event EventHandler<MouseWheelEventArgs>? TaskbarMouseWheel;

        public MouseHook(Func<Point, bool> isInCachedAppButton)
        {
            _proc = HookCallback;
            _isInCachedAppButton = isInCachedAppButton;
        }

        public bool Install()
        {
            if (_hookId != IntPtr.Zero)
                return true;

            _hookId = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
            return _hookId != IntPtr.Zero;
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && wParam == (IntPtr)WM_MOUSEWHEEL)
            {
                var hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                var pt = new Point(hookStruct.pt.X, hookStruct.pt.Y);

                var taskbarKind = ClassifyWindowUnderPoint(pt);
                if (taskbarKind != FastTaskbarKind.None)
                {
                    int rawDelta = (short)((hookStruct.mouseData >> 16) & 0xFFFF);
                    int steps = AccumulateWheelSteps(rawDelta);

                    if (steps != 0)
                    {
                        bool shouldSwallow = taskbarKind == FastTaskbarKind.MainOrSecondaryTaskbar ||
                                             taskbarKind == FastTaskbarKind.ThumbnailWindow ||
                                             _isInCachedAppButton(pt);

                        var args = new MouseWheelEventArgs
                        {
                            Location = pt,
                            Steps = steps,
                            Swallow = shouldSwallow
                        };

                        TaskbarMouseWheel?.Invoke(this, args);

                        if (args.Swallow)
                        {
                            return (IntPtr)1;
                        }
                    }
                    else if (taskbarKind == FastTaskbarKind.MainOrSecondaryTaskbar)
                    {
                        // Swallow sub-notch high-res wheel micro-ticks over the taskbar
                        return (IntPtr)1;
                    }
                }
            }

            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private int AccumulateWheelSteps(int rawDelta)
        {
            long now = Environment.TickCount64;
            if (now - _lastWheelTickMs > 300 || Math.Sign(rawDelta) != Math.Sign(_accumulatedDelta))
            {
                _accumulatedDelta = 0;
            }
            _lastWheelTickMs = now;

            _accumulatedDelta += rawDelta;
            int steps = _accumulatedDelta / WHEEL_DELTA;
            _accumulatedDelta %= WHEEL_DELTA;
            return steps;
        }

        private static FastTaskbarKind ClassifyWindowUnderPoint(Point pt)
        {
            IntPtr hwnd = Win32Native.WindowFromPoint(new Win32Native.POINT { X = pt.X, Y = pt.Y });
            if (hwnd == IntPtr.Zero)
                return FastTaskbarKind.None;

            IntPtr root = Win32Native.GetAncestor(hwnd, Win32Native.GA_ROOT);
            if (root == IntPtr.Zero) root = hwnd;

            string rootClass = Win32Native.GetWindowClassName(root);
            if (rootClass == "Shell_TrayWnd" || rootClass == "Shell_SecondaryTrayWnd")
                return FastTaskbarKind.MainOrSecondaryTaskbar;

            if (rootClass == "TaskListThumbnailWnd")
                return FastTaskbarKind.ThumbnailWindow;

            if (rootClass == "TopLevelWindowForOverflowXamlIsland" ||
                rootClass == "Xaml_WindowedPopupClass")
            {
                // Verify this popup belongs to explorer.exe so we never intercept unrelated XAML apps
                Win32Native.GetWindowThreadProcessId(root, out uint pid);
                if (IsExplorerProcess(pid))
                    return FastTaskbarKind.OverflowOrFlyoutPopup;
            }

            return FastTaskbarKind.None;
        }

        private static uint _cachedExplorerPid;
        private static long _cachedExplorerPidTick;

        private static bool IsExplorerProcess(uint pid)
        {
            if (pid == 0) return false;
            long now = Environment.TickCount64;
            if (_cachedExplorerPid == pid && now - _cachedExplorerPidTick < 5000)
                return true;

            IntPtr tray = FindWindowW("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero)
            {
                Win32Native.GetWindowThreadProcessId(tray, out uint trayPid);
                _cachedExplorerPid = trayPid;
                _cachedExplorerPidTick = now;
                return pid == trayPid;
            }
            return false;
        }

        public void Dispose()
        {
            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
        }

        private enum FastTaskbarKind
        {
            None = 0,
            MainOrSecondaryTaskbar = 1,
            ThumbnailWindow = 2,
            OverflowOrFlyoutPopup = 3
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public Win32Native.POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);
    }
}
