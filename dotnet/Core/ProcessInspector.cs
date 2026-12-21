using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using TaskbarVolumeControl.Native;

namespace TaskbarVolumeControl.Core
{
    internal sealed class ProcessMetadata
    {
        public uint Pid { get; init; }
        public uint ParentPid { get; init; }
        public ulong CreationTime { get; init; }
        public string? ExePath { get; init; }
        public string? ExeNameLower { get; init; }
        public string? Aumid { get; init; }
        public string? PackageFamilyName { get; init; }
        public uint SameExeRootPid { get; set; }
    }

    internal sealed class ProcessInspector
    {
        private static readonly HashSet<string> WebHelperExecutables = new(StringComparer.OrdinalIgnoreCase)
        {
            "msedgewebview2.exe",
            "cefsharp.browsersubprocess.exe",
            "qtwebengineprocess.exe",
            "nw.exe"
        };

        /// <summary>
        /// Processes that host many unrelated apps/services, so Tier 5 bare ExePath fallback must skip them.
        /// Game launchers (steam.exe, etc.) are intentionally NOT here so scrolling their own taskbar icon still works!
        /// </summary>
        private static readonly HashSet<string> SharedRuntimeExecutables = new(StringComparer.OrdinalIgnoreCase)
        {
            "svchost.exe",
            "services.exe",
            "runtimebroker.exe",
            "applicationframehost.exe",
            "rundll32.exe",
            "dllhost.exe",
            "conhost.exe",
            "backgroundtaskhost.exe",
            "sihost.exe",
            "taskhostw.exe",
            "javaw.exe",
            "java.exe",
            "python.exe",
            "pythonw.exe"
        };

        /// <summary>
        /// Processes we must never climb INTO when walking upward from a WebView2/CEF helper subprocess.
        /// </summary>
        private static readonly HashSet<string> ParentClimbStopExecutables = new(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe",
            "svchost.exe",
            "services.exe",
            "runtimebroker.exe",
            "applicationframehost.exe",
            "rundll32.exe",
            "dllhost.exe",
            "conhost.exe",
            "backgroundtaskhost.exe",
            "sihost.exe",
            "taskhostw.exe",
            "cmd.exe",
            "powershell.exe",
            "pwsh.exe",
            "steam.exe",
            "steamwebhelper.exe",
            "epicgameslauncher.exe",
            "riotclientservices.exe",
            "eadesktop.exe",
            "battle.net.exe",
            "upc.exe",
            "galaxyclient.exe"
        };

        private readonly Dictionary<string, string> _ntPrefixToDrive = new(StringComparer.OrdinalIgnoreCase);

        public ProcessInspector()
        {
            RefreshDosDeviceMap();
        }

        public static bool IsGenericHostExecutable(string? exePathOrName)
        {
            if (string.IsNullOrEmpty(exePathOrName))
                return true;
            string fileName = Path.GetFileName(exePathOrName);
            return SharedRuntimeExecutables.Contains(fileName);
        }

        private static bool IsParentClimbStopExecutable(string? exePathOrName)
        {
            if (string.IsNullOrEmpty(exePathOrName))
                return true;
            string fileName = Path.GetFileName(exePathOrName);
            return ParentClimbStopExecutables.Contains(fileName);
        }

        public void RefreshDosDeviceMap()
        {
            _ntPrefixToDrive.Clear();
            var sb = new StringBuilder(512);
            for (char drive = 'A'; drive <= 'Z'; drive++)
            {
                string dosName = $"{drive}:";
                uint len = Win32Native.QueryDosDeviceW(dosName, sb, (uint)sb.Capacity);
                if (len > 0)
                {
                    string ntPath = sb.ToString();
                    int nulIdx = ntPath.IndexOf('\0');
                    if (nulIdx >= 0) ntPath = ntPath.Substring(0, nulIdx);
                    if (!string.IsNullOrEmpty(ntPath))
                    {
                        _ntPrefixToDrive[ntPath] = dosName;
                    }
                }
            }
        }

        public string? ConvertNtPathToWin32Path(string? ntPath)
        {
            if (string.IsNullOrWhiteSpace(ntPath))
                return null;

            foreach (var kvp in _ntPrefixToDrive)
            {
                if (ntPath.StartsWith(kvp.Key + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return kvp.Value + ntPath.Substring(kvp.Key.Length);
                }
            }
            return ntPath;
        }

        /// <summary>
        /// Builds a fast snapshot of PID -> ParentPID from CreateToolhelp32Snapshot.
        /// </summary>
        public Dictionary<uint, uint> CaptureParentPidMap()
        {
            var map = new Dictionary<uint, uint>(256);
            IntPtr snap = Win32Native.CreateToolhelp32Snapshot(Win32Native.TH32CS_SNAPPROCESS, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1))
                return map;

            try
            {
                var entry = new Win32Native.PROCESSENTRY32W
                {
                    dwSize = (uint)Marshal.SizeOf<Win32Native.PROCESSENTRY32W>()
                };

                if (Win32Native.Process32FirstW(snap, ref entry))
                {
                    do
                    {
                        map[entry.th32ProcessID] = entry.th32ParentProcessID;
                    }
                    while (Win32Native.Process32NextW(snap, ref entry));
                }
            }
            finally
            {
                Win32Native.CloseHandle(snap);
            }

            return map;
        }

        public ProcessMetadata InspectProcess(uint pid, Dictionary<uint, uint>? parentMap, Dictionary<uint, ProcessMetadata> cache)
        {
            if (cache.TryGetValue(pid, out var existing))
                return existing;

            uint parentPid = 0;
            parentMap?.TryGetValue(pid, out parentPid);

            string? exePath = null;
            ulong creationTime = 0;
            string? aumid = null;
            string? pfn = null;

            if (pid > 4)
            {
                IntPtr hProc = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc != IntPtr.Zero)
                {
                    try
                    {
                        exePath = QueryProcessImagePath(hProc);
                        if (Win32Native.GetProcessTimes(hProc, out var createFt, out _, out _, out _))
                        {
                            creationTime = createFt.ToUInt64();
                        }
                        aumid = QueryProcessAumid(hProc);
                        pfn = QueryProcessPackageFamilyName(hProc);
                    }
                    finally
                    {
                        Win32Native.CloseHandle(hProc);
                    }
                }
            }

            var meta = new ProcessMetadata
            {
                Pid = pid,
                ParentPid = parentPid,
                CreationTime = creationTime,
                ExePath = NormalizePath(exePath),
                ExeNameLower = string.IsNullOrEmpty(exePath) ? null : Path.GetFileName(exePath).ToLowerInvariant(),
                Aumid = aumid,
                PackageFamilyName = pfn,
                SameExeRootPid = pid
            };

            cache[pid] = meta;
            meta.SameExeRootPid = ComputeSameExeRootPid(meta, parentMap, cache);
            return meta;
        }

        /// <summary>
        /// Walks upward from a process ONLY while:
        /// 1. Parent creation time <= child creation time (protects against PID recycling), AND
        /// 2. Parent has the exact same executable image (Chrome/Edge/Electron/Discord/Firefox child -> main process),
        ///    OR child is a known WebView2/CEF browser subprocess whose immediate parent is the host app (not a generic shell/launcher).
        /// Never climbs into explorer.exe, steam.exe, svchost.exe, etc.
        /// </summary>
        private uint ComputeSameExeRootPid(
            ProcessMetadata start,
            Dictionary<uint, uint>? parentMap,
            Dictionary<uint, ProcessMetadata> cache)
        {
            if (parentMap == null || start.ParentPid <= 4)
                return start.Pid;

            uint currentPid = start.Pid;
            var current = start;
            var visited = new HashSet<uint> { currentPid };
            bool steppedOutOfWebHelper = false;

            for (int depth = 0; depth < 12; depth++)
            {
                uint pPid = current.ParentPid;
                if (pPid <= 4 || !visited.Add(pPid))
                    break;

                var parent = InspectProcess(pPid, parentMap, cache);

                // Protect against recycled PIDs: true parent must have been created before or at same time as child
                if (current.CreationTime != 0 && parent.CreationTime != 0 && parent.CreationTime > current.CreationTime)
                    break;

                if (string.IsNullOrEmpty(parent.ExePath))
                    break;

                bool sameImage = !string.IsNullOrEmpty(current.ExePath) &&
                    string.Equals(current.ExePath, parent.ExePath, StringComparison.OrdinalIgnoreCase);

                if (sameImage)
                {
                    currentPid = parent.Pid;
                    current = parent;
                    continue;
                }

                // Allow climbing out of WebView2 / CEF helper subprocess into its direct host application
                if (!steppedOutOfWebHelper &&
                    !string.IsNullOrEmpty(current.ExeNameLower) &&
                    WebHelperExecutables.Contains(current.ExeNameLower) &&
                    !IsParentClimbStopExecutable(parent.ExePath))
                {
                    steppedOutOfWebHelper = true;
                    currentPid = parent.Pid;
                    current = parent;
                    continue;
                }

                break;
            }

            return currentPid;
        }

        /// <summary>
        /// Parses an executable path or PackageFamilyName from WASAPI GetSessionIdentifier()
        /// as a fallback when OpenProcess is denied (e.g., elevated or protected game process).
        /// </summary>
        public (string? ExePath, string? PfnHint) ParseSessionIdentifierHints(string? sessionIdentifier)
        {
            if (string.IsNullOrWhiteSpace(sessionIdentifier))
                return (null, null);

            int pipeIdx = sessionIdentifier.IndexOf('|');
            if (pipeIdx < 0 || pipeIdx + 1 >= sessionIdentifier.Length)
                return (null, null);

            string payload = sessionIdentifier.Substring(pipeIdx + 1);
            int percentIdx = payload.IndexOf("%b", StringComparison.OrdinalIgnoreCase);
            if (percentIdx >= 0)
            {
                payload = payload.Substring(0, percentIdx);
            }

            payload = payload.Trim();
            if (payload.StartsWith("\\Device\\", StringComparison.OrdinalIgnoreCase))
            {
                string? win32 = ConvertNtPathToWin32Path(payload);
                return (NormalizePath(win32), null);
            }

            if (payload.Length >= 3 && payload[1] == ':' && payload[2] == '\\')
            {
                return (NormalizePath(payload), null);
            }

            // UWP / MSIX package token often embeds PackageFamilyName or PackageFullName (contains '_' + 13-char publisher id)
            int bangIdx = payload.IndexOf('!');
            if (bangIdx > 0)
            {
                return (null, payload.Substring(0, bangIdx));
            }

            return (null, null);
        }

        public static string? GetFriendlyDisplayName(string? exePath, string? fallbackName = null)
        {
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                try
                {
                    var info = FileVersionInfo.GetVersionInfo(exePath);
                    if (!string.IsNullOrWhiteSpace(info.FileDescription))
                        return info.FileDescription.Trim();
                    if (!string.IsNullOrWhiteSpace(info.ProductName))
                        return info.ProductName.Trim();
                }
                catch
                {
                }

                string fileNoExt = Path.GetFileNameWithoutExtension(exePath);
                if (!string.IsNullOrWhiteSpace(fileNoExt))
                    return fileNoExt;
            }

            return fallbackName;
        }

        public static Icon? ExtractSafeIcon(string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return null;

            try
            {
                var shfi = new Win32Native.SHFILEINFO();
                IntPtr res = Win32Native.SHGetFileInfoW(
                    exePath,
                    0,
                    ref shfi,
                    (uint)Marshal.SizeOf<Win32Native.SHFILEINFO>(),
                    Win32Native.SHGFI_ICON | Win32Native.SHGFI_LARGEICON);

                if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
                {
                    try
                    {
                        using var tempIcon = Icon.FromHandle(shfi.hIcon);
                        return (Icon)tempIcon.Clone();
                    }
                    finally
                    {
                        Win32Native.DestroyIcon(shfi.hIcon);
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        public static string? NormalizePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            try
            {
                return Path.GetFullPath(path.Trim().Trim('"')).ToLowerInvariant();
            }
            catch
            {
                return path.Trim().Trim('"').ToLowerInvariant();
            }
        }

        public static string? ExtractPfnFromAumid(string? aumid)
        {
            if (string.IsNullOrWhiteSpace(aumid))
                return null;

            int bangIdx = aumid.IndexOf('!');
            if (bangIdx > 0 && aumid.IndexOf('_', 0, bangIdx) > 0)
            {
                return aumid.Substring(0, bangIdx);
            }

            return null;
        }

        private static string? QueryProcessImagePath(IntPtr hProcess)
        {
            uint capacity = 1024;
            var sb = new StringBuilder((int)capacity);
            if (Win32Native.QueryFullProcessImageNameW(hProcess, 0, sb, ref capacity) && capacity > 0)
            {
                return sb.ToString(0, (int)capacity);
            }
            return null;
        }

        private static string? QueryProcessAumid(IntPtr hProcess)
        {
            uint length = 0;
            int rc = Win32Native.GetApplicationUserModelId(hProcess, ref length, null);
            if (rc != Win32Native.ERROR_INSUFFICIENT_BUFFER || length == 0)
                return null;

            var sb = new StringBuilder((int)length);
            rc = Win32Native.GetApplicationUserModelId(hProcess, ref length, sb);
            return rc == 0 ? sb.ToString() : null;
        }

        private static string? QueryProcessPackageFamilyName(IntPtr hProcess)
        {
            uint length = 0;
            int rc = Win32Native.GetPackageFamilyName(hProcess, ref length, null);
            if (rc != Win32Native.ERROR_INSUFFICIENT_BUFFER || length == 0)
                return null;

            var sb = new StringBuilder((int)length);
            rc = Win32Native.GetPackageFamilyName(hProcess, ref length, sb);
            return rc == 0 ? sb.ToString() : null;
        }
    }
}
