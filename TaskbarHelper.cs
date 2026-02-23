using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;

namespace TaskbarVolumeControl
{
    class TaskbarHelper
    {
        private const string TASKBAR_CLASS = "Shell_TrayWnd";
        private readonly Dictionary<IntPtr, WindowInfo> _windowCache = new();
        private readonly TaskbarButtonMapper _mapper = new();
        private readonly Settings _settings;
        private DateTime _lastCacheUpdate = DateTime.MinValue;
        private const int CACHE_DURATION_MS = 500;

        private class WindowInfo
        {
            public int ProcessId { get; set; }
            public string Title { get; set; } = "";
            public string ProcessName { get; set; } = "";
        }

        public TaskbarHelper(Settings settings)
        {
            _settings = settings;
        }

        public int GetProcessIdFromTaskbarButton(Point cursorPos)
        {
            // Check if cursor is over taskbar
            IntPtr taskbarHandle = FindWindow(TASKBAR_CLASS, null);
            if (taskbarHandle == IntPtr.Zero)
            {
                if (_settings.ShowDebugOutput)
                    Console.WriteLine("  [DEBUG] Taskbar not found");
                return 0;
            }

            RECT taskbarRect;
            if (!GetWindowRect(taskbarHandle, out taskbarRect))
                return 0;

            if (!IsPointInRect(cursorPos, taskbarRect))
            {
                if (_settings.ShowDebugOutput)
                    Console.WriteLine($"  [DEBUG] Not over taskbar");
                return 0;
            }

            // Get window under cursor
            IntPtr windowAtPoint = WindowFromPoint(cursorPos);
            if (windowAtPoint == IntPtr.Zero)
                return 0;

            string className = GetClassName(windowAtPoint);

            // Check if it's a taskbar-related window
            if (!IsTaskbarRelatedClass(className))
            {
                // Try parent
                IntPtr parent = GetParent(windowAtPoint);
                if (parent != IntPtr.Zero)
                {
                    className = GetClassName(parent);
                    if (IsTaskbarRelatedClass(className))
                        windowAtPoint = parent;
                    else
                        return 0;
                }
                else
                {
                    return 0;
                }
            }

            // Find the actual application window
            return GetProcessIdFromTaskbarArea(cursorPos);
        }

        private bool IsTaskbarRelatedClass(string className)
        {
            return className.Contains("TaskList") || 
                   className.Contains("MSTaskSwWClass") ||
                   className.Contains("MSTaskListWClass") ||
                   className == "Shell_TrayWnd" ||
                   className == "ReBarWindow32";
        }

        private int GetProcessIdFromTaskbarArea(Point cursorPos)
        {
            UpdateWindowCache();

            if (_settings.ShowDebugOutput)
            {
                Console.WriteLine($"  [DEBUG] Window cache: {_windowCache.Count} entries");
            }

            // Get list of processes with active audio
            var audioProcessIds = GetActiveAudioProcessIds();
            
            if (_settings.ShowDebugOutput)
            {
                Console.WriteLine($"  [DEBUG] Active audio PIDs: {string.Join(", ", audioProcessIds)}");
            }

            if (audioProcessIds.Count == 0)
            {
                if (_settings.ShowDebugOutput)
                    Console.WriteLine("  [DEBUG] No audio sessions found");
                return 0;
            }

            // Build a map of process names to PIDs for both cache and audio
            var cacheProcessNames = _windowCache.Values
                .GroupBy(w => w.ProcessName.ToLower())
                .ToDictionary(g => g.Key, g => g.ToList());

            var audioProcessNames = new Dictionary<string, List<int>>();
            foreach (var pid in audioProcessIds)
            {
                try
                {
                    var proc = Process.GetProcessById(pid);
                    var name = proc.ProcessName.ToLower();
                    if (!audioProcessNames.ContainsKey(name))
                        audioProcessNames[name] = new List<int>();
                    audioProcessNames[name].Add(pid);
                }
                catch { }
            }

            if (_settings.ShowDebugOutput)
            {
                Console.WriteLine($"  [DEBUG] Cache process names: {string.Join(", ", cacheProcessNames.Keys)}");
                Console.WriteLine($"  [DEBUG] Audio process names: {string.Join(", ", audioProcessNames.Keys)}");
            }

            // Find matching process names between cache and audio
            var matchingNames = cacheProcessNames.Keys.Intersect(audioProcessNames.Keys).ToList();
            
            if (_settings.ShowDebugOutput)
            {
                Console.WriteLine($"  [DEBUG] Matching names: {string.Join(", ", matchingNames)}");
            }

            if (matchingNames.Count == 0)
            {
                if (_settings.ShowDebugOutput)
                    Console.WriteLine("  [DEBUG] No matching process names");
                return 0;
            }

            // If only one matching app, use its audio PID
            if (matchingNames.Count == 1)
            {
                var name = matchingNames[0];
                var audioPid = audioProcessNames[name][0];
                if (_settings.ShowDebugOutput)
                    Console.WriteLine($"  [DEBUG] Only one match: {name} -> audio PID {audioPid}");
                return audioPid;
            }

            // Multiple matches - use Z-order (most recently active window)
            // Get foreground window first
            IntPtr foregroundWindow = GetForegroundWindow();
            if (foregroundWindow != IntPtr.Zero)
            {
                var foregroundInfo = _windowCache.Values.FirstOrDefault(w => 
                    _windowCache.Any(kvp => kvp.Key == foregroundWindow && kvp.Value.ProcessId == w.ProcessId));
                
                if (foregroundInfo != null && matchingNames.Contains(foregroundInfo.ProcessName.ToLower()))
                {
                    var processName = foregroundInfo.ProcessName.ToLower();
                    var audioPid = audioProcessNames[processName][0];
                    if (_settings.ShowDebugOutput)
                        Console.WriteLine($"  [DEBUG] Using foreground: {processName} -> audio PID {audioPid}");
                    return audioPid;
                }
            }

            // Fallback: cycle through matching apps based on cursor position hash
            // This gives consistent but different results for different positions
            int positionHash = (cursorPos.X / 50 + cursorPos.Y / 50) % matchingNames.Count;
            var fallbackName = matchingNames[positionHash];
            var fallbackPid = audioProcessNames[fallbackName][0];
            
            if (_settings.ShowDebugOutput)
            {
                Console.WriteLine($"  [DEBUG] Position-based selection: {fallbackName} -> audio PID {fallbackPid}");
            }
            
            return fallbackPid;
        }

        private List<int> GetActiveAudioProcessIds()
        {
            var pids = new List<int>();
            try
            {
                using var deviceEnumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
                var device = deviceEnumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
                var sessionManager = device.AudioSessionManager;
                var sessions = sessionManager.Sessions;

                for (int i = 0; i < sessions.Count; i++)
                {
                    var pid = (int)sessions[i].GetProcessID;
                    pids.Add(pid);
                }
            }
            catch { }
            return pids;
        }

        private void UpdateWindowCache()
        {
            if ((DateTime.Now - _lastCacheUpdate).TotalMilliseconds < CACHE_DURATION_MS)
                return;

            _windowCache.Clear();
            
            EnumWindows((hWnd, lParam) =>
            {
                if (!IsWindowVisible(hWnd))
                    return true;

                GetWindowThreadProcessId(hWnd, out uint processId);
                string title = GetWindowTitle(hWnd);
                
                bool hasButton = HasTaskbarButton(hWnd);
                
                if (hasButton)
                {
                    try
                    {
                        var process = Process.GetProcessById((int)processId);
                        _windowCache[hWnd] = new WindowInfo
                        {
                            ProcessId = (int)processId,
                            Title = title,
                            ProcessName = process.ProcessName
                        };
                    }
                    catch
                    {
                        // Process might have exited
                    }
                }
                
                return true;
            }, IntPtr.Zero);

            _lastCacheUpdate = DateTime.Now;
        }

        private bool HasTaskbarButton(IntPtr hWnd)
        {
            // Check if window should have a taskbar button
            int exStyle = GetWindowLong(hWnd, GWL_EXSTYLE);
            int style = GetWindowLong(hWnd, GWL_STYLE);
            
            // Tool windows don't have taskbar buttons
            if ((exStyle & WS_EX_TOOLWINDOW) != 0)
            {
                return false;
            }

            // Child windows don't have taskbar buttons
            if (GetParent(hWnd) != IntPtr.Zero)
            {
                return false;
            }

            // Must be visible
            if ((style & WS_VISIBLE) == 0)
            {
                return false;
            }

            // Must have WS_CAPTION or be an app window
            if ((style & WS_CAPTION) == 0 && (exStyle & WS_EX_APPWINDOW) == 0)
            {
                return false;
            }

            return true;
        }

        private bool IsPointInRect(Point pt, RECT rect)
        {
            return pt.X >= rect.Left && pt.X <= rect.Right &&
                   pt.Y >= rect.Top && pt.Y <= rect.Bottom;
        }

        private string GetWindowTitle(IntPtr hWnd)
        {
            int length = GetWindowTextLength(hWnd);
            if (length == 0)
                return string.Empty;

            StringBuilder title = new StringBuilder(length + 1);
            GetWindowText(hWnd, title, title.Capacity);
            return title.ToString();
        }

        private const int GWL_EXSTYLE = -20;
        private const int GWL_STYLE = -16;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_APPWINDOW = 0x00040000;
        private const int WS_VISIBLE = 0x10000000;
        private const int WS_CAPTION = 0x00C00000;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        private string GetClassName(IntPtr hWnd)
        {
            StringBuilder className = new StringBuilder(256);
            GetClassName(hWnd, className, className.Capacity);
            return className.ToString();
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }
    }
}
