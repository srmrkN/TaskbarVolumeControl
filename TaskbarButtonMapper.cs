using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Linq;

namespace TaskbarVolumeControl
{
    /// <summary>
    /// Maps taskbar button positions to window handles using geometric heuristics
    /// </summary>
    class TaskbarButtonMapper
    {
        public int GetProcessIdAtTaskbarPosition(Point cursorPos, List<IntPtr> taskbarWindows)
        {
            if (taskbarWindows.Count == 0)
                return 0;

            // Get taskbar bounds
            IntPtr taskbarHandle = FindWindow("Shell_TrayWnd", null);
            if (taskbarHandle == IntPtr.Zero)
                return 0;

            RECT taskbarRect;
            if (!GetWindowRect(taskbarHandle, out taskbarRect))
                return 0;

            // Determine taskbar orientation
            bool isHorizontal = (taskbarRect.Right - taskbarRect.Left) > (taskbarRect.Bottom - taskbarRect.Top);
            
            Console.WriteLine($"  [MAPPER] Taskbar: {taskbarRect.Left},{taskbarRect.Top} to {taskbarRect.Right},{taskbarRect.Bottom}");
            Console.WriteLine($"  [MAPPER] Orientation: {(isHorizontal ? "Horizontal" : "Vertical")}");
            Console.WriteLine($"  [MAPPER] Cursor: {cursorPos.X},{cursorPos.Y}");
            Console.WriteLine($"  [MAPPER] Available windows: {taskbarWindows.Count}");

            // Find MSTaskListWClass or MSTaskSwWClass (the actual button container)
            IntPtr taskListWnd = FindTaskListWindow(taskbarHandle);
            if (taskListWnd != IntPtr.Zero)
            {
                RECT taskListRect;
                if (GetWindowRect(taskListWnd, out taskListRect))
                {
                    Console.WriteLine($"  [MAPPER] TaskList area: {taskListRect.Left},{taskListRect.Top} to {taskListRect.Right},{taskListRect.Bottom}");
                    
                    // Calculate relative position within task list
                    if (isHorizontal)
                    {
                        int totalWidth = taskListRect.Right - taskListRect.Left;
                        int cursorOffset = cursorPos.X - taskListRect.Left;
                        float relativePos = (float)cursorOffset / totalWidth;
                        
                        Console.WriteLine($"  [MAPPER] Relative position: {relativePos:P0}");
                        
                        // Map to window index
                        int index = (int)(relativePos * taskbarWindows.Count);
                        index = Math.Max(0, Math.Min(taskbarWindows.Count - 1, index));
                        
                        Console.WriteLine($"  [MAPPER] Estimated index: {index}");
                        
                        IntPtr targetWindow = taskbarWindows[index];
                        GetWindowThreadProcessId(targetWindow, out uint processId);
                        
                        return (int)processId;
                    }
                    else
                    {
                        // Vertical taskbar
                        int totalHeight = taskListRect.Bottom - taskListRect.Top;
                        int cursorOffset = cursorPos.Y - taskListRect.Top;
                        float relativePos = (float)cursorOffset / totalHeight;
                        
                        Console.WriteLine($"  [MAPPER] Relative position: {relativePos:P0}");
                        
                        int index = (int)(relativePos * taskbarWindows.Count);
                        index = Math.Max(0, Math.Min(taskbarWindows.Count - 1, index));
                        
                        Console.WriteLine($"  [MAPPER] Estimated index: {index}");
                        
                        IntPtr targetWindow = taskbarWindows[index];
                        GetWindowThreadProcessId(targetWindow, out uint processId);
                        
                        return (int)processId;
                    }
                }
            }

            // Fallback: return first window with audio
            Console.WriteLine("  [MAPPER] Using fallback");
            return 0;
        }

        private IntPtr FindTaskListWindow(IntPtr taskbarHandle)
        {
            IntPtr result = IntPtr.Zero;
            
            // Try to find MSTaskListWClass or MSTaskSwWClass
            EnumChildWindows(taskbarHandle, (hWnd, lParam) =>
            {
                string className = GetClassName(hWnd);
                if (className.Contains("MSTaskList") || className.Contains("MSTaskSw"))
                {
                    result = hWnd;
                    return false; // Stop enumeration
                }
                return true;
            }, IntPtr.Zero);

            return result;
        }

        private string GetClassName(IntPtr hWnd)
        {
            System.Text.StringBuilder className = new System.Text.StringBuilder(256);
            GetClassName(hWnd, className, className.Capacity);
            return className.ToString();
        }

        private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }
    }
}
