using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using TaskbarVolumeControl.Native;

namespace TaskbarVolumeControl.Core
{
    internal sealed class ShortcutInfo
    {
        public string? DisplayName { get; init; }
        public string? TargetExePath { get; init; }
        public string? ShortcutFilePath { get; init; }
    }

    /// <summary>
    /// Resolves authoritative Windows Shell AppIDs (matching the exact strings Windows 11
    /// places in TaskListButton AutomationId "Appid: ...") using CLSID_ApplicationResolver
    /// with a complete public Win32 fallback chain.
    /// </summary>
    internal sealed class AppResolverService : IDisposable
    {
        private static readonly (Guid FolderId, string GuidToken)[] KnownFolderTokens =
        {
            (new Guid("1AC14E77-02E7-4E5D-B744-2EB1AE5198B7"), "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}"), // System32
            (new Guid("D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27"), "{D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27}"), // SysWOW64
            (new Guid("F38BF404-1D43-42F2-9305-67DE0B28FC23"), "{F38BF404-1D43-42F2-9305-67DE0B28FC23}"), // Windows
            (new Guid("6D809377-6AF0-444B-8957-A3773F02200E"), "{6D809377-6AF0-444B-8957-A3773F02200E}"), // ProgramFilesX64
            (new Guid("7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E"), "{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}"), // ProgramFilesX86
            (new Guid("905E63B6-C1BF-494E-B29C-65B732D3D21A"), "{905E63B6-C1BF-494E-B29C-65B732D3D21A}"), // ProgramFiles
            (new Guid("6365D5A7-0F0D-45E5-87F6-0DA56B6A4F7D"), "{6365D5A7-0F0D-45E5-87F6-0DA56B6A4F7D}"), // ProgramFilesCommonX64
            (new Guid("DE974D24-D9C6-4D3E-BF91-F4455120B917"), "{DE974D24-D9C6-4D3E-BF91-F4455120B917}"), // ProgramFilesCommonX86
            (new Guid("5CD7AEE2-2219-4A67-B85D-6C9CE15660CB"), "{5CD7AEE2-2219-4A67-B85D-6C9CE15660CB}"), // UserProgramFiles
        };

        private IApplicationResolver? _resolver;
        private readonly List<(string GuidToken, string FolderPath)> _knownFolders = new();
        private readonly Dictionary<string, ShortcutInfo?> _shortcutCache = new(StringComparer.OrdinalIgnoreCase);

        public AppResolverService()
        {
            InitializeKnownFolders();
            EnsureResolver();
        }

        private void EnsureResolver()
        {
            if (_resolver != null) return;
            try
            {
                _resolver = (IApplicationResolver)new ApplicationResolverClass();
            }
            catch
            {
                _resolver = null;
            }
        }

        private void InitializeKnownFolders()
        {
            foreach (var (guid, token) in KnownFolderTokens)
            {
                Guid id = guid;
                if (Win32Native.SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out IntPtr pPath) == 0 && pPath != IntPtr.Zero)
                {
                    try
                    {
                        string? folderPath = Marshal.PtrToStringUni(pPath);
                        if (!string.IsNullOrWhiteSpace(folderPath))
                        {
                            _knownFolders.Add((token, folderPath.TrimEnd('\\')));
                        }
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(pPath);
                    }
                }
            }

            // Sort longest path first so System32 matches before Windows, ProgramFilesCommon before ProgramFiles
            _knownFolders.Sort((a, b) => b.FolderPath.Length.CompareTo(a.FolderPath.Length));
        }

        /// <summary>
        /// Gets the authoritative Windows taskbar AppID for a window handle.
        /// Matches explorer.exe / Taskbar.dll's exact AppID string.
        /// </summary>
        public string? GetAppIdForWindow(IntPtr hwnd, ProcessMetadata? processMeta = null)
        {
            EnsureResolver();
            if (_resolver != null)
            {
                try
                {
                    int hr = _resolver.GetAppIDForWindow(hwnd, out IntPtr pAppId, out _, out _, out _);
                    if (hr == 0 && pAppId != IntPtr.Zero)
                    {
                        try
                        {
                            string? appId = Marshal.PtrToStringUni(pAppId);
                            if (!string.IsNullOrWhiteSpace(appId))
                                return appId;
                        }
                        finally
                        {
                            Marshal.FreeCoTaskMem(pAppId);
                        }
                    }
                }
                catch
                {
                }
            }

            // Fallback 1: Explicit PKEY_AppUserModel_ID on HWND
            string? propAppId = GetWindowPropertyAppId(hwnd);
            if (!string.IsNullOrWhiteSpace(propAppId))
                return propAppId;

            // Fallback 2: Process AUMID (packaged UWP/MSIX)
            if (!string.IsNullOrWhiteSpace(processMeta?.Aumid))
                return processMeta.Aumid;

            // Fallback 3: KnownFolder-normalized executable path
            if (!string.IsNullOrWhiteSpace(processMeta?.ExePath))
                return SynthesizeImplicitAppId(processMeta.ExePath);

            return null;
        }

        /// <summary>
        /// Gets the authoritative Windows Shell AppID for a running process ID.
        /// </summary>
        public string? GetAppIdForProcess(uint pid, ProcessMetadata? processMeta = null)
        {
            EnsureResolver();
            if (_resolver != null)
            {
                try
                {
                    int hr = _resolver.GetAppIDForProcess(pid, out IntPtr pAppId, out _, out _, out _);
                    if (hr == 0 && pAppId != IntPtr.Zero)
                    {
                        try
                        {
                            string? appId = Marshal.PtrToStringUni(pAppId);
                            if (!string.IsNullOrWhiteSpace(appId))
                                return appId;
                        }
                        finally
                        {
                            Marshal.FreeCoTaskMem(pAppId);
                        }
                    }
                }
                catch
                {
                }
            }

            if (!string.IsNullOrWhiteSpace(processMeta?.Aumid))
                return processMeta.Aumid;

            if (!string.IsNullOrWhiteSpace(processMeta?.ExePath))
                return SynthesizeImplicitAppId(processMeta.ExePath);

            return null;
        }

        /// <summary>
        /// Reverse-looks up the Start Menu / Shell shortcut for a given AppID to discover
        /// its friendly display name and target executable path (crucial for pinned/tray apps and Win10 matching).
        /// </summary>
        public ShortcutInfo? GetBestShortcutForAppId(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId))
                return null;

            if (_shortcutCache.TryGetValue(appId, out var cached))
                return cached;

            ShortcutInfo? result = null;
            EnsureResolver();
            if (_resolver != null)
            {
                IShellItem? shellItem = null;
                try
                {
                    int hr = _resolver.GetBestShortcutForAppID(appId, out shellItem);
                    if (hr == 0 && shellItem != null)
                    {
                        string? displayName = GetShellItemDisplayName(shellItem, SIGDN.SIGDN_NORMALDISPLAY);
                        string? shortcutPath = GetShellItemDisplayName(shellItem, SIGDN.SIGDN_FILESYSPATH);
                        string? targetExe = ResolveShellItemTargetExe(shellItem);

                        result = new ShortcutInfo
                        {
                            DisplayName = displayName,
                            ShortcutFilePath = shortcutPath,
                            TargetExePath = ProcessInspector.NormalizePath(targetExe)
                        };
                    }
                }
                catch
                {
                }
                finally
                {
                    if (shellItem != null) Marshal.ReleaseComObject(shellItem);
                }
            }

            if (_shortcutCache.Count > 256)
                _shortcutCache.Clear();
            _shortcutCache[appId] = result;
            return result;
        }

        /// <summary>
        /// Expands a KnownFolder-tokenized AppID (e.g. "{6D809377-...}\App\app.exe") or direct path back to a filesystem path.
        /// </summary>
        public string? ExpandAppIdToExePath(string? appId)
        {
            if (string.IsNullOrWhiteSpace(appId))
                return null;

            foreach (var (token, folderPath) in _knownFolders)
            {
                if (appId.StartsWith(token + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    string expanded = folderPath + appId.Substring(token.Length);
                    return ProcessInspector.NormalizePath(expanded);
                }
            }

            if (appId.Length >= 3 && appId[1] == ':' && appId[2] == '\\' &&
                appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return ProcessInspector.NormalizePath(appId);
            }

            return null;
        }

        public string SynthesizeImplicitAppId(string exePath)
        {
            foreach (var (token, folderPath) in _knownFolders)
            {
                if (exePath.StartsWith(folderPath + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return token + exePath.Substring(folderPath.Length);
                }
            }
            return exePath;
        }

        public static string? GetWindowPropertyAppId(IntPtr hwnd)
        {
            IPropertyStore? store = null;
            try
            {
                Guid iid = Win32Native.IID_IPropertyStore;
                int hr = Win32Native.SHGetPropertyStoreForWindow(hwnd, ref iid, out store);
                if (hr == 0 && store != null)
                {
                    var key = Win32Native.PKEY_AppUserModel_ID;
                    if (store.GetValue(ref key, out var pv) == 0)
                    {
                        return Win32Native.ReadPropVariantString(ref pv);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (store != null) Marshal.ReleaseComObject(store);
            }
            return null;
        }

        private static string? GetShellItemDisplayName(IShellItem item, SIGDN sigdn)
        {
            if (item.GetDisplayName(sigdn, out IntPtr pName) == 0 && pName != IntPtr.Zero)
            {
                try
                {
                    return Marshal.PtrToStringUni(pName);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pName);
                }
            }
            return null;
        }

        private static string? ResolveShellItemTargetExe(IShellItem item)
        {
            object? obj = null;
            try
            {
                Guid bhid = Win32Native.BHID_SFUIObject;
                Guid iid = Win32Native.IID_IShellLinkW;
                if (item.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out obj) == 0 && obj is IShellLinkW link)
                {
                    var sb = new StringBuilder(1024);
                    if (link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0) == 0 && sb.Length > 0)
                    {
                        return sb.ToString();
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (obj != null) Marshal.ReleaseComObject(obj);
            }
            return null;
        }

        public void ResetCache()
        {
            _shortcutCache.Clear();
        }

        public void Dispose()
        {
            if (_resolver != null)
            {
                try { Marshal.ReleaseComObject(_resolver); } catch { }
                _resolver = null;
            }
        }
    }
}
