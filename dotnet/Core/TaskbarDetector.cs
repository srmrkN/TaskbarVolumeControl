using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using TaskbarVolumeControl.Native;

namespace TaskbarVolumeControl.Core
{
    internal enum TaskbarHitKind
    {
        None = 0,
        AppButton = 1,
        ThumbnailPreview = 2,
        EmptyTaskbar = 3,
        SystemTray = 4,
        SystemButton = 5
    }

    internal sealed class TaskbarHitResult
    {
        public TaskbarHitKind Kind { get; init; }
        public string? AppId { get; init; }
        public string? ButtonName { get; init; }
        public string? ClassName { get; init; }
        public Win32Native.RECT Bounds { get; init; }
        public Point CursorPoint { get; init; }
        public string Source { get; init; } = "";
    }

    internal sealed class TargetAppIdentity
    {
        public string? AppId { get; init; }
        public string DisplayName { get; init; } = "Application";
        public HashSet<uint> WindowPids { get; } = new();
        public HashSet<uint> SameExeRootPids { get; } = new();
        public HashSet<string> PackageFamilyNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Aumids { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ExePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? PrimaryExePath { get; set; }
        public IntPtr PrimaryHwnd { get; set; }
        public string ResolutionMethod { get; set; } = "";
    }

    /// <summary>
    /// Native OS taskbar button detector using CLSID_CUIAutomation8 (on a dedicated MTA thread)
    /// combined with CLSID_ApplicationResolver and DWM/VirtualDesktop window correlation.
    /// Supports Windows 11 (21H2-26H2 XAML primary/secondary/overflow/hover-thumbnails)
    /// and Windows 10 / ExplorerPatcher / StartAllBack (MSTaskListWClass).
    /// </summary>
    internal sealed class TaskbarDetector : IDisposable
    {
        private const string AppIdPrefix = "Appid: ";

        private readonly AppResolverService _appResolver;
        private IUIAutomation? _uia;
        private IUIAutomationTreeWalker? _controlWalker;
        private IUIAutomationCacheRequest? _cacheRequest;
        private IVirtualDesktopManager? _virtualDesktopManager;

        public TaskbarDetector(AppResolverService appResolver)
        {
            _appResolver = appResolver;
            InitializeUia();
            InitializeVirtualDesktopManager();
        }

        private void InitializeUia()
        {
            ReleaseUia();
            try
            {
                var raw = new CUIAutomation8Class();
                _uia = (IUIAutomation)raw;

                if (raw is IUIAutomation2 uia2)
                {
                    uia2.put_ConnectionTimeout(500);
                    uia2.put_TransactionTimeout(800);
                }

                _uia.get_ControlViewWalker(out _controlWalker);

                if (_uia.CreateCacheRequest(out _cacheRequest) == 0 && _cacheRequest != null)
                {
                    _cacheRequest.put_TreeScope(TreeScope.Element);
                    _cacheRequest.put_AutomationElementMode(AutomationElementMode.Full);
                    _cacheRequest.AddProperty(UiaConstants.UIA_AutomationIdPropertyId);
                    _cacheRequest.AddProperty(UiaConstants.UIA_NamePropertyId);
                    _cacheRequest.AddProperty(UiaConstants.UIA_ClassNamePropertyId);
                    _cacheRequest.AddProperty(UiaConstants.UIA_ControlTypePropertyId);
                    _cacheRequest.AddProperty(UiaConstants.UIA_BoundingRectanglePropertyId);
                    _cacheRequest.AddProperty(UiaConstants.UIA_LegacyIAccessibleNamePropertyId);
                }
            }
            catch
            {
                ReleaseUia();
            }
        }

        private void InitializeVirtualDesktopManager()
        {
            try
            {
                _virtualDesktopManager = (IVirtualDesktopManager)new VirtualDesktopManagerClass();
            }
            catch
            {
                _virtualDesktopManager = null;
            }
        }

        public void OnTaskbarRecreated()
        {
            _appResolver.ResetCache();
            InitializeUia();
        }

        /// <summary>
        /// Performs a fast, cached UIA hit-test at physical screen coordinates.
        /// Must be called on the dedicated MTA worker thread.
        /// </summary>
        public TaskbarHitResult HitTest(Point physicalPoint)
        {
            if (_uia == null || _controlWalker == null || _cacheRequest == null)
            {
                InitializeUia();
                if (_uia == null || _controlWalker == null || _cacheRequest == null)
                    return new TaskbarHitResult { Kind = TaskbarHitKind.None, CursorPoint = physicalPoint };
            }

            IUIAutomationElement? current = null;
            try
            {
                var pt = new Win32Native.POINT { X = physicalPoint.X, Y = physicalPoint.Y };
                int hr = _uia.ElementFromPointBuildCache(pt, _cacheRequest, out current);
                if (hr != 0 || current == null)
                {
                    return new TaskbarHitResult { Kind = TaskbarHitKind.None, CursorPoint = physicalPoint };
                }

                // Walk upward (up to 10 hops) inspecting cached properties to find the semantic taskbar element
                CachedUiaNode? candidateClassicButton = null;
                CachedUiaNode? firstNode = null;
                bool sawSystemTray = false;
                bool sawSystemButton = false;
                bool sawTaskbarContainer = false;

                for (int depth = 0; depth < 10 && current != null; depth++)
                {
                    var node = ReadCachedNode(current);
                    firstNode ??= node;

                    // 1. Windows 11 Taskbar App Button (primary, secondary, overflow flyout)
                    if (!string.IsNullOrEmpty(node.AutomationId) &&
                        node.AutomationId.StartsWith(AppIdPrefix, StringComparison.Ordinal))
                    {
                        string appId = node.AutomationId.Substring(AppIdPrefix.Length).Trim();
                        if (!string.IsNullOrEmpty(appId))
                        {
                            return new TaskbarHitResult
                            {
                                Kind = TaskbarHitKind.AppButton,
                                AppId = appId,
                                ButtonName = ChooseBestName(node),
                                ClassName = node.ClassName,
                                Bounds = node.Bounds,
                                CursorPoint = physicalPoint,
                                Source = "Win11-UIA-AppId"
                            };
                        }
                    }

                    // 2. Windows 11 XAML Hover Thumbnail Preview
                    if (string.Equals(node.ClassName, "Taskbar.TaskItemThumbnailView", StringComparison.OrdinalIgnoreCase))
                    {
                        return new TaskbarHitResult
                        {
                            Kind = TaskbarHitKind.ThumbnailPreview,
                            ButtonName = ChooseBestName(node),
                            ClassName = node.ClassName,
                            Bounds = node.Bounds,
                            CursorPoint = physicalPoint,
                            Source = "Win11-UIA-Thumbnail"
                        };
                    }

                    // 3. Windows 11 TaskListButton without Appid prefix (rare fallback)
                    if (string.Equals(node.ClassName, "Taskbar.TaskListButton", StringComparison.OrdinalIgnoreCase))
                    {
                        return new TaskbarHitResult
                        {
                            Kind = TaskbarHitKind.AppButton,
                            AppId = StripAppIdPrefixIfPresent(node.AutomationId),
                            ButtonName = ChooseBestName(node),
                            ClassName = node.ClassName,
                            Bounds = node.Bounds,
                            CursorPoint = physicalPoint,
                            Source = "Win11-UIA-TaskListButton"
                        };
                    }

                    // Track classic Windows 10 / ExplorerPatcher / StartAllBack button candidate
                    if (candidateClassicButton == null &&
                        (node.ControlType == UiaConstants.UIA_ButtonControlTypeId ||
                         node.ControlType == UiaConstants.UIA_ListItemControlTypeId ||
                         node.ControlType == UiaConstants.UIA_MenuItemControlTypeId))
                    {
                        candidateClassicButton = node;
                    }

                    // 4. Classic Win10 / ExplorerPatcher / StartAllBack TaskList container
                    if (string.Equals(node.ClassName, "MSTaskListWClass", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(node.ClassName, "MSTaskSwWClass", StringComparison.OrdinalIgnoreCase))
                    {
                        sawTaskbarContainer = true;
                        if (candidateClassicButton != null && !string.IsNullOrWhiteSpace(ChooseBestName(candidateClassicButton)))
                        {
                            return new TaskbarHitResult
                            {
                                Kind = TaskbarHitKind.AppButton,
                                AppId = StripAppIdPrefixIfPresent(candidateClassicButton.AutomationId),
                                ButtonName = ChooseBestName(candidateClassicButton),
                                ClassName = candidateClassicButton.ClassName,
                                Bounds = candidateClassicButton.Bounds,
                                CursorPoint = physicalPoint,
                                Source = "Win10-UIA-MSTaskList"
                            };
                        }
                        break;
                    }

                    // 5. Classic Win10 / Win11-23H2 Hover Thumbnail Window
                    if (string.Equals(node.ClassName, "TaskListThumbnailWnd", StringComparison.OrdinalIgnoreCase))
                    {
                        if (candidateClassicButton != null && !string.IsNullOrWhiteSpace(ChooseBestName(candidateClassicButton)))
                        {
                            return new TaskbarHitResult
                            {
                                Kind = TaskbarHitKind.ThumbnailPreview,
                                ButtonName = ChooseBestName(candidateClassicButton),
                                ClassName = candidateClassicButton.ClassName,
                                Bounds = candidateClassicButton.Bounds,
                                CursorPoint = physicalPoint,
                                Source = "Win10-UIA-Thumbnail"
                            };
                        }
                        break;
                    }

                    // Detect System Tray / Notification area
                    if (IsSystemTrayNode(node))
                    {
                        sawSystemTray = true;
                    }

                    // Detect Start / Search / Task View / Widgets / Overflow system buttons
                    if (IsSystemTaskbarButton(node))
                    {
                        sawSystemButton = true;
                    }

                    // Stop walking at top-level taskbar boundaries
                    if (IsTaskbarRootBoundary(node))
                    {
                        sawTaskbarContainer = true;
                        break;
                    }

                    IUIAutomationElement? parent = null;
                    int pHr = _controlWalker.GetParentElementBuildCache(current, _cacheRequest, out parent);
                    Marshal.ReleaseComObject(current);
                    current = (pHr == 0) ? parent : null;
                }

                if (sawSystemTray)
                {
                    return new TaskbarHitResult
                    {
                        Kind = TaskbarHitKind.SystemTray,
                        ButtonName = firstNode?.Name,
                        ClassName = firstNode?.ClassName,
                        Bounds = firstNode?.Bounds ?? default,
                        CursorPoint = physicalPoint,
                        Source = "UIA-SystemTray"
                    };
                }

                if (sawSystemButton)
                {
                    return new TaskbarHitResult
                    {
                        Kind = TaskbarHitKind.SystemButton,
                        ButtonName = firstNode?.Name,
                        ClassName = firstNode?.ClassName,
                        Bounds = firstNode?.Bounds ?? default,
                        CursorPoint = physicalPoint,
                        Source = "UIA-SystemButton"
                    };
                }

                if (sawTaskbarContainer)
                {
                    return new TaskbarHitResult
                    {
                        Kind = TaskbarHitKind.EmptyTaskbar,
                        ClassName = firstNode?.ClassName,
                        Bounds = firstNode?.Bounds ?? default,
                        CursorPoint = physicalPoint,
                        Source = "UIA-EmptyTaskbar"
                    };
                }

                return new TaskbarHitResult { Kind = TaskbarHitKind.None, CursorPoint = physicalPoint };
            }
            catch (COMException)
            {
                // Explorer may have restarted or element became unavailable; recover lazily
                InitializeUia();
                return new TaskbarHitResult { Kind = TaskbarHitKind.None, CursorPoint = physicalPoint };
            }
            finally
            {
                if (current != null)
                {
                    try { Marshal.ReleaseComObject(current); } catch { }
                }
            }
        }

        /// <summary>
        /// Correlates a hit taskbar button or hover thumbnail to a rich TargetAppIdentity
        /// (Window PIDs, Same-Exe Root PIDs, AppId, PackageFamilyName, ExePaths, DisplayName).
        /// </summary>
        public TargetAppIdentity? ResolveTargetIdentity(
            TaskbarHitResult hit,
            ProcessInspector inspector,
            Dictionary<uint, uint> parentMap,
            Dictionary<uint, ProcessMetadata> procCache)
        {
            if (hit.Kind != TaskbarHitKind.AppButton && hit.Kind != TaskbarHitKind.ThumbnailPreview)
                return null;

            var windows = EnumerateTaskbarWindows(inspector, parentMap, procCache);

            // Case 1: Hover Thumbnail Preview -> match exact window title
            if (hit.Kind == TaskbarHitKind.ThumbnailPreview)
            {
                var matched = MatchWindowsByTitle(windows, hit.ButtonName, hit.CursorPoint);
                if (matched.Count > 0)
                {
                    return BuildIdentityFromWindows(matched, matched[0].AppId, hit.ButtonName, "ThumbnailTitleMatch");
                }
                return null;
            }

            // Case 2: Authoritative AppId from Windows 11 ("Appid: ...") or Win10 AutomationId
            if (!string.IsNullOrWhiteSpace(hit.AppId))
            {
                string appId = hit.AppId;

                var byAppId = windows
                    .Where(w => string.Equals(w.AppId, appId, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                // Prefer uncloaked windows on current desktop when available
                var visibleCurrent = byAppId.Where(w => !w.IsCloaked && w.IsOnCurrentDesktop).ToList();
                var pool = visibleCurrent.Count > 0 ? visibleCurrent : byAppId;

                // Disambiguate "Never combine" (uncombined) sibling windows by title + monitor affinity
                if (pool.Count > 1 && !string.IsNullOrWhiteSpace(hit.ButtonName))
                {
                    var titleNarrowed = MatchWindowsByTitle(pool, hit.ButtonName, hit.CursorPoint);
                    if (titleNarrowed.Count > 0)
                    {
                        var id = BuildIdentityFromWindows(titleNarrowed, appId, hit.ButtonName, "AppId+UncombinedTitle");
                        EnrichIdentityFromAppId(id, appId);
                        return id;
                    }
                }

                if (pool.Count > 0)
                {
                    var id = BuildIdentityFromWindows(pool, appId, hit.ButtonName, "AppIdWindowMatch");
                    EnrichIdentityFromAppId(id, appId);
                    return id;
                }

                // Zero visible windows (app is pinned & minimized to tray, playing in background, or cloaked UWP):
                // Still build a complete TargetAppIdentity from AppId + Shortcut + KnownFolder + PFN!
                var shortcut = _appResolver.GetBestShortcutForAppId(appId);
                string? expandedExe = _appResolver.ExpandAppIdToExePath(appId);
                string? bestExe = expandedExe ?? shortcut?.TargetExePath;
                string bgDisplayName =
                    shortcut?.DisplayName ??
                    ProcessInspector.GetFriendlyDisplayName(bestExe) ??
                    CleanDisplayNameFromButton(hit.ButtonName) ??
                    Path.GetFileNameWithoutExtension(appId) ??
                    appId;

                var bgIdentity = new TargetAppIdentity
                {
                    AppId = appId,
                    DisplayName = bgDisplayName,
                    ResolutionMethod = "AppIdBackgroundOrTray"
                };
                EnrichIdentityFromAppId(bgIdentity, appId);
                return bgIdentity;
            }

            // Case 3: Windows 10 / ExplorerPatcher / StartAllBack where AutomationId is empty -> match by Name
            if (!string.IsNullOrWhiteSpace(hit.ButtonName))
            {
                // Pass A: Exact / prefix window title match (Never Combine)
                var byTitle = MatchWindowsByTitle(windows, hit.ButtonName, hit.CursorPoint);
                if (byTitle.Count > 0)
                {
                    var id = BuildIdentityFromWindows(byTitle, byTitle[0].AppId, hit.ButtonName, "Win10TitleMatch");
                    if (!string.IsNullOrEmpty(byTitle[0].AppId))
                        EnrichIdentityFromAppId(id, byTitle[0].AppId!);
                    return id;
                }

                // Pass B: Combined button base name (strip localized " - N running windows" suffix)
                string baseName = StripRunningWindowSuffix(hit.ButtonName);
                var byAppName = MatchWindowsByAppDisplayName(windows, baseName);
                if (byAppName.Count > 0)
                {
                    var id = BuildIdentityFromWindows(byAppName, byAppName[0].AppId, baseName, "Win10AppNameMatch");
                    if (!string.IsNullOrEmpty(byAppName[0].AppId))
                        EnrichIdentityFromAppId(id, byAppName[0].AppId!);
                    return id;
                }
            }

            return null;
        }

        private void EnrichIdentityFromAppId(TargetAppIdentity id, string appId)
        {
            id.Aumids.Add(appId);

            string? pfn = ProcessInspector.ExtractPfnFromAumid(appId);
            if (!string.IsNullOrEmpty(pfn))
                id.PackageFamilyNames.Add(pfn);

            string? expandedExe = _appResolver.ExpandAppIdToExePath(appId);
            if (!string.IsNullOrEmpty(expandedExe))
            {
                id.ExePaths.Add(expandedExe);
                id.PrimaryExePath ??= expandedExe;
            }

            var shortcut = _appResolver.GetBestShortcutForAppId(appId);
            if (shortcut != null)
            {
                if (!string.IsNullOrEmpty(shortcut.TargetExePath))
                {
                    id.ExePaths.Add(shortcut.TargetExePath);
                    id.PrimaryExePath ??= shortcut.TargetExePath;
                }
            }
        }

        private TargetAppIdentity BuildIdentityFromWindows(
            List<TaskbarWindowEntry> matchedWindows,
            string? appId,
            string? buttonName,
            string method)
        {
            var first = matchedWindows[0];

            string? friendlyName = null;
            if (!string.IsNullOrEmpty(appId))
            {
                friendlyName = _appResolver.GetBestShortcutForAppId(appId)?.DisplayName;
            }
            if (string.IsNullOrWhiteSpace(friendlyName))
            {
                friendlyName = ProcessInspector.GetFriendlyDisplayName(first.RealProcess.ExePath);
            }
            if (string.IsNullOrWhiteSpace(friendlyName))
            {
                friendlyName = CleanDisplayNameFromButton(buttonName) ?? first.Title;
            }

            var id = new TargetAppIdentity
            {
                AppId = appId ?? first.AppId,
                DisplayName = string.IsNullOrWhiteSpace(friendlyName) ? "Application" : friendlyName!,
                PrimaryExePath = first.RealProcess.ExePath,
                PrimaryHwnd = first.Hwnd,
                ResolutionMethod = method
            };

            foreach (var w in matchedWindows)
            {
                id.WindowPids.Add(w.RealProcess.Pid);
                id.SameExeRootPids.Add(w.RealProcess.SameExeRootPid);

                if (!string.IsNullOrEmpty(w.AppId))
                    id.Aumids.Add(w.AppId);
                if (!string.IsNullOrEmpty(w.RealProcess.Aumid))
                    id.Aumids.Add(w.RealProcess.Aumid);
                if (!string.IsNullOrEmpty(w.RealProcess.PackageFamilyName))
                    id.PackageFamilyNames.Add(w.RealProcess.PackageFamilyName);
                if (!string.IsNullOrEmpty(w.RealProcess.ExePath))
                    id.ExePaths.Add(w.RealProcess.ExePath);
            }

            return id;
        }

        private List<TaskbarWindowEntry> EnumerateTaskbarWindows(
            ProcessInspector inspector,
            Dictionary<uint, uint> parentMap,
            Dictionary<uint, ProcessMetadata> procCache)
        {
            var list = new List<TaskbarWindowEntry>(64);

            Win32Native.EnumWindows((hwnd, _) =>
            {
                if (!Win32Native.IsWindowVisible(hwnd))
                    return true;

                int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
                bool isAppWindow = (exStyle & Win32Native.WS_EX_APPWINDOW) != 0;
                if (!isAppWindow)
                {
                    if ((exStyle & Win32Native.WS_EX_TOOLWINDOW) != 0)
                        return true;
                    if ((exStyle & Win32Native.WS_EX_NOACTIVATE) != 0)
                        return true;
                    if (Win32Native.GetWindow(hwnd, Win32Native.GW_OWNER) != IntPtr.Zero)
                        return true;
                }

                Win32Native.GetWindowThreadProcessId(hwnd, out uint framePid);
                if (framePid == 0)
                    return true;

                string className = Win32Native.GetWindowClassName(hwnd);
                // Skip shell windows themselves
                if (className == "Shell_TrayWnd" || className == "Shell_SecondaryTrayWnd" || className == "Progman" || className == "WorkerW")
                    return true;

                uint realPid = framePid;
                if (string.Equals(className, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
                {
                    uint unwrapped = UnwrapUwpChildPid(hwnd, framePid);
                    if (unwrapped != 0)
                        realPid = unwrapped;
                }

                var procMeta = inspector.InspectProcess(realPid, parentMap, procCache);
                string? appId = _appResolver.GetAppIdForWindow(hwnd, procMeta);
                string title = Win32Native.GetWindowTitle(hwnd);
                bool isCloaked = Win32Native.IsWindowCloaked(hwnd);
                bool onCurrentDesktop = IsOnCurrentVirtualDesktop(hwnd);
                IntPtr hMon = Win32Native.MonitorFromWindow(hwnd, Win32Native.MONITOR_DEFAULTTONEAREST);

                list.Add(new TaskbarWindowEntry
                {
                    Hwnd = hwnd,
                    ClassName = className,
                    Title = title,
                    AppId = appId,
                    RealProcess = procMeta,
                    IsCloaked = isCloaked,
                    IsOnCurrentDesktop = onCurrentDesktop,
                    MonitorHandle = hMon
                });

                return true;
            }, IntPtr.Zero);

            return list;
        }

        private static uint UnwrapUwpChildPid(IntPtr frameHwnd, uint framePid)
        {
            uint childPidFound = 0;
            Win32Native.EnumChildWindows(frameHwnd, (childHwnd, _) =>
            {
                Win32Native.GetWindowThreadProcessId(childHwnd, out uint childPid);
                if (childPid != 0 && childPid != framePid)
                {
                    string childClass = Win32Native.GetWindowClassName(childHwnd);
                    childPidFound = childPid;
                    if (string.Equals(childClass, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
                        return false; // Found exact CoreWindow
                }
                return true;
            }, IntPtr.Zero);
            return childPidFound;
        }

        private bool IsOnCurrentVirtualDesktop(IntPtr hwnd)
        {
            if (_virtualDesktopManager == null)
                return true;
            try
            {
                if (_virtualDesktopManager.IsWindowOnCurrentVirtualDesktop(hwnd, out bool onCurrent) == 0)
                    return onCurrent;
            }
            catch
            {
            }
            return true;
        }

        private static List<TaskbarWindowEntry> MatchWindowsByTitle(
            List<TaskbarWindowEntry> candidates,
            string? rawButtonName,
            Point cursorPoint)
        {
            if (string.IsNullOrWhiteSpace(rawButtonName))
                return new List<TaskbarWindowEntry>();

            string cleanBtn = NormalizeTitle(rawButtonName);
            string baseBtn = NormalizeTitle(StripRunningWindowSuffix(rawButtonName));

            // 1. Exact title match
            var exact = candidates
                .Where(w => !string.IsNullOrEmpty(w.Title) &&
                    (string.Equals(NormalizeTitle(w.Title), cleanBtn, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(NormalizeTitle(w.Title), baseBtn, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (exact.Count > 1)
            {
                // Multi-monitor tie-breaker
                IntPtr hMon = Win32Native.MonitorFromPoint(
                    new Win32Native.POINT { X = cursorPoint.X, Y = cursorPoint.Y },
                    Win32Native.MONITOR_DEFAULTTONEAREST);
                var sameMon = exact.Where(w => w.MonitorHandle == hMon).ToList();
                if (sameMon.Count > 0)
                    return sameMon;
            }

            if (exact.Count > 0)
                return exact;

            // 2. Prefix match (for truncated taskbar labels)
            if (baseBtn.Length >= 4)
            {
                var prefix = candidates
                    .Where(w => !string.IsNullOrEmpty(w.Title) &&
                        NormalizeTitle(w.Title).StartsWith(baseBtn, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (prefix.Count > 0)
                    return prefix;
            }

            return new List<TaskbarWindowEntry>();
        }

        private List<TaskbarWindowEntry> MatchWindowsByAppDisplayName(
            List<TaskbarWindowEntry> candidates,
            string baseName)
        {
            if (string.IsNullOrWhiteSpace(baseName))
                return new List<TaskbarWindowEntry>();

            string norm = NormalizeTitle(baseName);
            var matched = new List<TaskbarWindowEntry>();

            foreach (var w in candidates)
            {
                string? shortcutName = !string.IsNullOrEmpty(w.AppId)
                    ? _appResolver.GetBestShortcutForAppId(w.AppId!)?.DisplayName
                    : null;
                string? fileDesc = ProcessInspector.GetFriendlyDisplayName(w.RealProcess.ExePath);
                string? exeNoExt = !string.IsNullOrEmpty(w.RealProcess.ExePath)
                    ? Path.GetFileNameWithoutExtension(w.RealProcess.ExePath)
                    : null;

                if ((!string.IsNullOrEmpty(shortcutName) && string.Equals(NormalizeTitle(shortcutName), norm, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(fileDesc) && string.Equals(NormalizeTitle(fileDesc), norm, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(exeNoExt) && string.Equals(exeNoExt, norm, StringComparison.OrdinalIgnoreCase)))
                {
                    matched.Add(w);
                }
            }

            return matched;
        }

        private static CachedUiaNode ReadCachedNode(IUIAutomationElement el)
        {
            string? autoId = GetCachedString(el, UiaConstants.UIA_AutomationIdPropertyId);
            string? name = GetCachedString(el, UiaConstants.UIA_NamePropertyId);
            string? legacyName = GetCachedString(el, UiaConstants.UIA_LegacyIAccessibleNamePropertyId);
            string? className = GetCachedString(el, UiaConstants.UIA_ClassNamePropertyId);
            int controlType = GetCachedInt(el, UiaConstants.UIA_ControlTypePropertyId);
            var bounds = GetCachedRect(el);

            return new CachedUiaNode
            {
                AutomationId = autoId,
                Name = name,
                LegacyName = legacyName,
                ClassName = className,
                ControlType = controlType,
                Bounds = bounds
            };
        }

        private static string? GetCachedString(IUIAutomationElement el, int propId)
        {
            if (el.GetCachedPropertyValue(propId, out object? val) == 0 && val is string s)
                return s;
            return null;
        }

        private static int GetCachedInt(IUIAutomationElement el, int propId)
        {
            if (el.GetCachedPropertyValue(propId, out object? val) == 0 && val is int i)
                return i;
            return 0;
        }

        private static Win32Native.RECT GetCachedRect(IUIAutomationElement el)
        {
            if (el.GetCachedPropertyValue(UiaConstants.UIA_BoundingRectanglePropertyId, out object? val) == 0 &&
                val is double[] arr && arr.Length == 4)
            {
                int left = (int)Math.Floor(arr[0]);
                int top = (int)Math.Floor(arr[1]);
                int width = (int)Math.Ceiling(arr[2]);
                int height = (int)Math.Ceiling(arr[3]);
                return new Win32Native.RECT
                {
                    Left = left,
                    Top = top,
                    Right = left + width,
                    Bottom = top + height
                };
            }
            return default;
        }

        private static string? ChooseBestName(CachedUiaNode node)
        {
            if (!string.IsNullOrWhiteSpace(node.Name)) return node.Name;
            if (!string.IsNullOrWhiteSpace(node.LegacyName)) return node.LegacyName;
            return null;
        }

        private static string? StripAppIdPrefixIfPresent(string? autoId)
        {
            if (string.IsNullOrWhiteSpace(autoId)) return null;
            if (autoId.StartsWith(AppIdPrefix, StringComparison.Ordinal))
                return autoId.Substring(AppIdPrefix.Length).Trim();
            return autoId.Trim();
        }

        private static bool IsSystemTrayNode(CachedUiaNode node)
        {
            string cls = node.ClassName ?? "";
            string aid = node.AutomationId ?? "";
            return cls.StartsWith("SystemTray.", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("TrayNotifyWnd", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("TrayClockWClass", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("ToolbarWindow32", StringComparison.OrdinalIgnoreCase) ||
                   aid.Equals("SystemTrayIcon", StringComparison.OrdinalIgnoreCase) ||
                   aid.Equals("NotificationCenterButton", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSystemTaskbarButton(CachedUiaNode node)
        {
            string aid = node.AutomationId ?? "";
            string cls = node.ClassName ?? "";
            return aid.Equals("StartButton", StringComparison.OrdinalIgnoreCase) ||
                   aid.Equals("SearchButton", StringComparison.OrdinalIgnoreCase) ||
                   aid.Equals("TaskViewButton", StringComparison.OrdinalIgnoreCase) ||
                   aid.Equals("WidgetsButton", StringComparison.OrdinalIgnoreCase) ||
                   aid.Equals("OverflowButton", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("Taskbar.ExperienceToggleButton", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("Taskbar.SearchBoxButton", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("Taskbar.AugmentedEntryPointButton", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTaskbarRootBoundary(CachedUiaNode node)
        {
            string cls = node.ClassName ?? "";
            return cls.Equals("Taskbar.TaskbarFrame", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("Taskbar.OverflowFlyoutList", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("#32769", StringComparison.OrdinalIgnoreCase);
        }

        private static string StripRunningWindowSuffix(string name)
        {
            // Handles localized patterns like "App Name - 2 running windows" or "App Name, 1 running window"
            // Only strips trailing " - <digit>..." suffix when a number follows " - "
            int dashIdx = name.LastIndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 0 && dashIdx + 3 < name.Length && char.IsDigit(name[dashIdx + 3]))
            {
                return name.Substring(0, dashIdx).Trim();
            }
            return name.Trim();
        }

        private static string? CleanDisplayNameFromButton(string? buttonName)
        {
            if (string.IsNullOrWhiteSpace(buttonName)) return null;
            return StripRunningWindowSuffix(buttonName);
        }

        private static string NormalizeTitle(string input)
        {
            var sb = new StringBuilder(input.Length);
            foreach (char c in input)
            {
                // Strip invisible Unicode bidi control marks often injected into window/UIA titles
                if (c == '\u200E' || c == '\u200F' || (c >= '\u202A' && c <= '\u202E'))
                    continue;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        private void ReleaseUia()
        {
            if (_cacheRequest != null) { try { Marshal.ReleaseComObject(_cacheRequest); } catch { } _cacheRequest = null; }
            if (_controlWalker != null) { try { Marshal.ReleaseComObject(_controlWalker); } catch { } _controlWalker = null; }
            if (_uia != null) { try { Marshal.ReleaseComObject(_uia); } catch { } _uia = null; }
        }

        public void Dispose()
        {
            ReleaseUia();
            if (_virtualDesktopManager != null)
            {
                try { Marshal.ReleaseComObject(_virtualDesktopManager); } catch { }
                _virtualDesktopManager = null;
            }
        }

        private sealed class CachedUiaNode
        {
            public string? AutomationId { get; init; }
            public string? Name { get; init; }
            public string? LegacyName { get; init; }
            public string? ClassName { get; init; }
            public int ControlType { get; init; }
            public Win32Native.RECT Bounds { get; init; }
        }

        private sealed class TaskbarWindowEntry
        {
            public IntPtr Hwnd { get; init; }
            public string ClassName { get; init; } = "";
            public string Title { get; init; } = "";
            public string? AppId { get; init; }
            public ProcessMetadata RealProcess { get; init; } = null!;
            public bool IsCloaked { get; init; }
            public bool IsOnCurrentDesktop { get; init; }
            public IntPtr MonitorHandle { get; init; }
        }
    }
}
