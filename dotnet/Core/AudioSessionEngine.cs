using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using TaskbarVolumeControl.Native;

namespace TaskbarVolumeControl.Core
{
    internal sealed class VolumeAdjustmentResult
    {
        public bool Success { get; init; }
        public string DisplayName { get; init; } = "";
        public string? ExePath { get; init; }
        public float NewVolume { get; init; }
        public bool IsMuted { get; init; }
        public int MatchedSessionCount { get; init; }
        public string MatchTier { get; init; } = "";
        public string? DeviceName { get; init; }
        public bool IsNonDefaultDevice { get; init; }
    }

    /// <summary>
    /// Multi-device WASAPI audio session engine (EarTrumpet-grade).
    /// Enumerates ALL active render endpoints and maps a TargetAppIdentity to all of its
    /// audio sessions via a strict 6-tier priority cascade + GroupingParam expansion.
    /// Must run on the dedicated MTA worker thread.
    /// </summary>
    internal sealed class AudioSessionEngine : IDisposable
    {
        private static readonly Guid AppEventContext = new Guid("7E92A4C1-4B2F-4D88-9F1A-62C849A3E51B");

        private readonly AppResolverService _appResolver;
        private IMMDeviceEnumerator? _deviceEnumerator;

        public AudioSessionEngine(AppResolverService appResolver)
        {
            _appResolver = appResolver;
            EnsureEnumerator();
        }

        private void EnsureEnumerator()
        {
            if (_deviceEnumerator != null) return;
            try
            {
                _deviceEnumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
            }
            catch
            {
                _deviceEnumerator = null;
            }
        }

        public (int MatchedCount, string MatchTier, string? DeviceName, float? Volume, bool? Muted) DiagnoseTargetMatch(
            TargetAppIdentity target,
            ProcessInspector inspector,
            Dictionary<uint, uint> parentMap,
            Dictionary<uint, ProcessMetadata> procCache)
        {
            EnsureEnumerator();
            if (_deviceEnumerator == null)
                return (0, "NoEnumerator", null, null, null);

            string? defaultDeviceId = GetDefaultRenderDeviceId();
            var sessions = CaptureAllActiveRenderSessions(inspector, parentMap, procCache, defaultDeviceId);
            try
            {
                var (matched, tierName) = MatchSessionsCascade(target, sessions);
                if (matched.Count == 0)
                    return (0, "None", null, null, null);

                ExpandByGroupingParam(matched, sessions);
                var primary = matched
                    .OrderByDescending(s => s.State == AudioSessionState.Active)
                    .ThenByDescending(s => s.IsDefaultDevice)
                    .First();

                primary.SimpleVolume.GetMasterVolume(out float vol);
                primary.SimpleVolume.GetMute(out bool mute);
                return (matched.Count, tierName, primary.DeviceName, vol, mute);
            }
            finally
            {
                foreach (var s in sessions) s.Dispose();
            }
        }

        public List<string> DescribeAllActiveSessions(
            ProcessInspector inspector,
            Dictionary<uint, uint> parentMap,
            Dictionary<uint, ProcessMetadata> procCache)
        {
            var lines = new List<string>();
            EnsureEnumerator();
            if (_deviceEnumerator == null) return lines;

            string? defaultDeviceId = GetDefaultRenderDeviceId();
            var sessions = CaptureAllActiveRenderSessions(inspector, parentMap, procCache, defaultDeviceId);
            try
            {
                foreach (var s in sessions)
                {
                    s.SimpleVolume.GetMasterVolume(out float vol);
                    s.SimpleVolume.GetMute(out bool mute);
                    string exe = s.Process.ExeNameLower ?? System.IO.Path.GetFileName(s.SessionIdExePath ?? "unknown");
                    lines.Add(
                        $"PID={s.Pid} (root={s.Process.SameExeRootPid}) exe={exe} state={s.State} " +
                        $"vol={(int)Math.Round(vol * 100)}%{(mute ? " [MUTED]" : "")} " +
                        $"pfn={s.Process.PackageFamilyName ?? "-"} dev='{s.DeviceName}'{(s.IsDefaultDevice ? " [default]" : "")}");
                }
            }
            finally
            {
                foreach (var s in sessions) s.Dispose();
            }
            return lines;
        }

        public VolumeAdjustmentResult? AdjustApplicationVolume(
            TargetAppIdentity target,
            float volumeDelta,
            bool unmuteOnScrollUp,
            ProcessInspector inspector,
            Dictionary<uint, uint> parentMap,
            Dictionary<uint, ProcessMetadata> procCache)
        {
            EnsureEnumerator();
            if (_deviceEnumerator == null)
                return null;

            string? defaultDeviceId = GetDefaultRenderDeviceId();
            var sessions = CaptureAllActiveRenderSessions(inspector, parentMap, procCache, defaultDeviceId);

            try
            {
                if (sessions.Count == 0)
                    return null;

                var (matched, tierName) = MatchSessionsCascade(target, sessions);
                if (matched.Count == 0)
                    return null;

                // Expand by shared non-empty GroupingParam on the same device (matches SndVol / EarTrumpet grouping)
                ExpandByGroupingParam(matched, sessions);

                // Pick authoritative reference session for current volume (prefer Active > Inactive, default device > secondary)
                var primary = matched
                    .OrderByDescending(s => s.State == AudioSessionState.Active)
                    .ThenByDescending(s => s.IsDefaultDevice)
                    .First();

                primary.SimpleVolume.GetMasterVolume(out float currentVolume);
                primary.SimpleVolume.GetMute(out bool currentMute);

                // Round to nearest 1% to eliminate floating-point drift (e.g. 0.2999999 -> 0.30)
                float newVolume = (float)Math.Round(Math.Clamp(currentVolume + volumeDelta, 0f, 1f) * 100.0) / 100f;
                bool newMute = currentMute;
                if (unmuteOnScrollUp && volumeDelta > 0f && currentMute)
                {
                    newMute = false;
                }

                Guid ctx = AppEventContext;
                foreach (var s in matched)
                {
                    s.SimpleVolume.SetMasterVolume(newVolume, ref ctx);
                    if (newMute != currentMute)
                    {
                        s.SimpleVolume.SetMute(newMute, ref ctx);
                    }
                }

                string displayName = ResolveBestDisplayName(target, primary);
                string? exePath = target.PrimaryExePath ?? primary.Process.ExePath ?? primary.SessionIdExePath;

                return new VolumeAdjustmentResult
                {
                    Success = true,
                    DisplayName = displayName,
                    ExePath = exePath,
                    NewVolume = newVolume,
                    IsMuted = newMute,
                    MatchedSessionCount = matched.Count,
                    MatchTier = tierName,
                    DeviceName = primary.DeviceName,
                    IsNonDefaultDevice = !primary.IsDefaultDevice
                };
            }
            finally
            {
                foreach (var s in sessions)
                {
                    s.Dispose();
                }
            }
        }

        public VolumeAdjustmentResult? AdjustMasterVolume(float volumeDelta, bool unmuteOnScrollUp)
        {
            EnsureEnumerator();
            if (_deviceEnumerator == null)
                return null;

            IMMDevice? device = null;
            object? endpointObj = null;
            try
            {
                int hr = _deviceEnumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
                if (hr != 0 || device == null)
                    return null;

                Guid iid = WasapiGuids.IID_IAudioEndpointVolume;
                hr = device.Activate(ref iid, WasapiGuids.CLSCTX_ALL, IntPtr.Zero, out endpointObj);
                if (hr != 0 || endpointObj is not IAudioEndpointVolume endpointVol)
                    return null;

                endpointVol.GetMasterVolumeLevelScalar(out float currentVol);
                endpointVol.GetMute(out bool currentMute);

                float newVol = (float)Math.Round(Math.Clamp(currentVol + volumeDelta, 0f, 1f) * 100.0) / 100f;
                bool newMute = currentMute;
                if (unmuteOnScrollUp && volumeDelta > 0f && currentMute)
                {
                    newMute = false;
                }

                Guid ctx = AppEventContext;
                endpointVol.SetMasterVolumeLevelScalar(newVol, ref ctx);
                if (newMute != currentMute)
                {
                    endpointVol.SetMute(newMute, ref ctx);
                }

                string? devName = GetDeviceFriendlyName(device);
                return new VolumeAdjustmentResult
                {
                    Success = true,
                    DisplayName = string.IsNullOrWhiteSpace(devName) ? "Master Volume" : devName!,
                    NewVolume = newVol,
                    IsMuted = newMute,
                    MatchedSessionCount = 1,
                    MatchTier = "MasterEndpointVolume",
                    DeviceName = devName,
                    IsNonDefaultDevice = false
                };
            }
            catch
            {
                return null;
            }
            finally
            {
                if (endpointObj != null) { try { Marshal.ReleaseComObject(endpointObj); } catch { } }
                if (device != null) { try { Marshal.ReleaseComObject(device); } catch { } }
            }
        }

        private (List<CapturedSession> Matched, string TierName) MatchSessionsCascade(
            TargetAppIdentity target,
            List<CapturedSession> sessions)
        {
            // Tier 1: Exact Window PID match (handles Win32 apps, single-process games, Firefox main process, multi-instance separation)
            if (target.WindowPids.Count > 0)
            {
                var t1 = sessions.Where(s => target.WindowPids.Contains(s.Pid)).ToList();
                if (t1.Count > 0)
                    return (t1, "Tier1-ExactPID");
            }

            // Tier 2: Same-Executable / WebView2 Process Tree match
            // (handles Chrome/Edge/Brave/Opera AudioService utility child, Discord BOTH Voice + UI children,
            //  Spotify, Slack, VS Code, Firefox utility child, WebView2 apps — while cleanly separating multi-profile instances!)
            if (target.WindowPids.Count > 0 || target.SameExeRootPids.Count > 0)
            {
                var t2 = sessions.Where(s =>
                    target.WindowPids.Contains(s.Process.SameExeRootPid) ||
                    target.SameExeRootPids.Contains(s.Process.SameExeRootPid) ||
                    target.SameExeRootPids.Contains(s.Pid)).ToList();
                if (t2.Count > 0)
                    return (t2, "Tier2-ProcessTree");
            }

            // Tier 3: Packaged App Identity (UWP / MSIX / Microsoft Store apps, including suspended CoreWindow & new Teams)
            if (target.PackageFamilyNames.Count > 0 || target.Aumids.Count > 0)
            {
                var t3 = sessions.Where(s =>
                    (!string.IsNullOrEmpty(s.Process.PackageFamilyName) && target.PackageFamilyNames.Contains(s.Process.PackageFamilyName)) ||
                    (!string.IsNullOrEmpty(s.SessionIdPfnHint) && target.PackageFamilyNames.Contains(s.SessionIdPfnHint)) ||
                    (!string.IsNullOrEmpty(s.Process.Aumid) && target.Aumids.Contains(s.Process.Aumid))).ToList();
                if (t3.Count > 0)
                    return (t3, "Tier3-PackageAUMID");
            }

            // Tier 4: Authoritative Shell AppID match via IApplicationResolver.GetAppIDForProcess
            // (handles pinned/minimized-to-tray apps & background audio where no visible HWND exists!)
            if (!string.IsNullOrEmpty(target.AppId))
            {
                var t4 = new List<CapturedSession>();
                foreach (var s in sessions)
                {
                    string? rootAppId = _appResolver.GetAppIdForProcess(s.Process.SameExeRootPid, s.Process);
                    if (!string.IsNullOrEmpty(rootAppId) &&
                        string.Equals(rootAppId, target.AppId, StringComparison.OrdinalIgnoreCase))
                    {
                        t4.Add(s);
                        continue;
                    }

                    if (s.Pid != s.Process.SameExeRootPid)
                    {
                        string? pidAppId = _appResolver.GetAppIdForProcess(s.Pid, s.Process);
                        if (!string.IsNullOrEmpty(pidAppId) &&
                            string.Equals(pidAppId, target.AppId, StringComparison.OrdinalIgnoreCase))
                        {
                            t4.Add(s);
                        }
                    }
                }
                if (t4.Count > 0)
                    return (t4, "Tier4-ProcessAppId");
            }

            // Tier 5: Normalized Executable Path match (includes .lnk target & KnownFolder-expanded AppId & SessionIdentifier path)
            // Excludes generic shared host binaries (svchost.exe, ApplicationFrameHost.exe, explorer.exe, etc.)
            if (target.ExePaths.Count > 0)
            {
                var eligibleExePaths = target.ExePaths
                    .Where(p => !ProcessInspector.IsGenericHostExecutable(p))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (eligibleExePaths.Count > 0)
                {
                    var t5 = sessions.Where(s =>
                        (!string.IsNullOrEmpty(s.Process.ExePath) && eligibleExePaths.Contains(s.Process.ExePath)) ||
                        (!string.IsNullOrEmpty(s.SessionIdExePath) && eligibleExePaths.Contains(s.SessionIdExePath))).ToList();
                    if (t5.Count > 0)
                        return (t5, "Tier5-ExePath");
                }
            }

            return (new List<CapturedSession>(), "None");
        }

        private static void ExpandByGroupingParam(List<CapturedSession> matched, List<CapturedSession> allSessions)
        {
            var matchedKeys = new HashSet<(string DeviceId, Guid GroupingParam)>();
            var matchedSet = new HashSet<CapturedSession>(matched);

            foreach (var s in matched)
            {
                if (s.GroupingParam != Guid.Empty)
                {
                    matchedKeys.Add((s.DeviceId, s.GroupingParam));
                }
            }

            if (matchedKeys.Count == 0)
                return;

            foreach (var candidate in allSessions)
            {
                if (candidate.GroupingParam != Guid.Empty &&
                    !matchedSet.Contains(candidate) &&
                    matchedKeys.Contains((candidate.DeviceId, candidate.GroupingParam)))
                {
                    matched.Add(candidate);
                    matchedSet.Add(candidate);
                }
            }
        }

        private List<CapturedSession> CaptureAllActiveRenderSessions(
            ProcessInspector inspector,
            Dictionary<uint, uint> parentMap,
            Dictionary<uint, ProcessMetadata> procCache,
            string? defaultDeviceId)
        {
            var results = new List<CapturedSession>(32);
            if (_deviceEnumerator == null)
                return results;

            IMMDeviceCollection? collection = null;
            try
            {
                if (_deviceEnumerator.EnumAudioEndpoints(EDataFlow.eRender, DeviceState.Active, out collection) != 0 ||
                    collection == null)
                    return results;

                collection.GetCount(out uint deviceCount);
                for (uint d = 0; d < deviceCount; d++)
                {
                    IMMDevice? device = null;
                    object? mgrObj = null;
                    IAudioSessionEnumerator? sessionEnum = null;
                    try
                    {
                        if (collection.Item(d, out device) != 0 || device == null)
                            continue;

                        device.GetId(out string? deviceId);
                        deviceId ??= $"device-{d}";
                        bool isDefault = !string.IsNullOrEmpty(defaultDeviceId) &&
                            string.Equals(deviceId, defaultDeviceId, StringComparison.OrdinalIgnoreCase);
                        string? deviceName = GetDeviceFriendlyName(device);

                        Guid iidMgr = WasapiGuids.IID_IAudioSessionManager2;
                        if (device.Activate(ref iidMgr, WasapiGuids.CLSCTX_ALL, IntPtr.Zero, out mgrObj) != 0 ||
                            mgrObj is not IAudioSessionManager2 sessionMgr)
                            continue;

                        if (sessionMgr.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum == null)
                            continue;

                        sessionEnum.GetCount(out int sessionCount);
                        for (int i = 0; i < sessionCount; i++)
                        {
                            IAudioSessionControl? ctl = null;
                            try
                            {
                                if (sessionEnum.GetSession(i, out ctl) != 0 || ctl == null)
                                    continue;

                                if (ctl is not IAudioSessionControl2 ctl2 || ctl is not ISimpleAudioVolume simpleVol)
                                    continue;

                                if (ctl2.GetState(out AudioSessionState state) != 0 || state == AudioSessionState.Expired)
                                    continue;

                                // Skip system sounds session
                                if (ctl2.IsSystemSoundsSession() == 0)
                                    continue;

                                ctl2.GetProcessId(out uint pid);
                                if (pid == 0)
                                    continue;

                                ctl2.GetSessionIdentifier(out string? sessionId);
                                ctl2.GetDisplayName(out string? rawDisplayName);
                                ctl2.GetGroupingParam(out Guid groupingParam);

                                var procMeta = inspector.InspectProcess(pid, parentMap, procCache);
                                var (sidExe, sidPfn) = inspector.ParseSessionIdentifierHints(sessionId);

                                results.Add(new CapturedSession
                                {
                                    ComControl = ctl,
                                    SimpleVolume = simpleVol,
                                    Pid = pid,
                                    State = state,
                                    DeviceId = deviceId,
                                    DeviceName = deviceName,
                                    IsDefaultDevice = isDefault,
                                    GroupingParam = groupingParam,
                                    SessionDisplayName = ExpandIndirectString(rawDisplayName),
                                    SessionIdExePath = sidExe,
                                    SessionIdPfnHint = sidPfn,
                                    Process = procMeta
                                });

                                // Ownership transferred to CapturedSession
                                ctl = null;
                            }
                            finally
                            {
                                if (ctl != null)
                                {
                                    try { Marshal.ReleaseComObject(ctl); } catch { }
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (sessionEnum != null) { try { Marshal.ReleaseComObject(sessionEnum); } catch { } }
                        if (mgrObj != null) { try { Marshal.ReleaseComObject(mgrObj); } catch { } }
                        if (device != null) { try { Marshal.ReleaseComObject(device); } catch { } }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (collection != null) { try { Marshal.ReleaseComObject(collection); } catch { } }
            }

            return results;
        }

        private string? GetDefaultRenderDeviceId()
        {
            if (_deviceEnumerator == null) return null;
            IMMDevice? def = null;
            try
            {
                if (_deviceEnumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out def) == 0 && def != null)
                {
                    def.GetId(out string? id);
                    return id;
                }
            }
            catch
            {
            }
            finally
            {
                if (def != null) { try { Marshal.ReleaseComObject(def); } catch { } }
            }
            return null;
        }

        private static string? GetDeviceFriendlyName(IMMDevice device)
        {
            IPropertyStore? store = null;
            try
            {
                if (device.OpenPropertyStore(WasapiGuids.STGM_READ, out store) == 0 && store != null)
                {
                    var key = Win32Native.PKEY_Device_FriendlyName;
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
                if (store != null) { try { Marshal.ReleaseComObject(store); } catch { } }
            }
            return null;
        }

        private static string? ExpandIndirectString(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            if (!input.StartsWith("@", StringComparison.Ordinal)) return input.Trim();

            var sb = new System.Text.StringBuilder(512);
            if (Win32Native.SHLoadIndirectString(input, sb, (uint)sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0)
                return sb.ToString();
            return null;
        }

        private static string ResolveBestDisplayName(TargetAppIdentity target, CapturedSession primary)
        {
            if (!string.IsNullOrWhiteSpace(target.DisplayName) && target.DisplayName != "Application")
                return target.DisplayName;
            if (!string.IsNullOrWhiteSpace(primary.SessionDisplayName))
                return primary.SessionDisplayName!;
            return ProcessInspector.GetFriendlyDisplayName(primary.Process.ExePath ?? primary.SessionIdExePath, "Application") ?? "Application";
        }

        public void Dispose()
        {
            if (_deviceEnumerator != null)
            {
                try { Marshal.ReleaseComObject(_deviceEnumerator); } catch { }
                _deviceEnumerator = null;
            }
        }

        private sealed class CapturedSession : IDisposable
        {
            public IAudioSessionControl ComControl { get; init; } = null!;
            public ISimpleAudioVolume SimpleVolume { get; init; } = null!;
            public uint Pid { get; init; }
            public AudioSessionState State { get; init; }
            public string DeviceId { get; init; } = "";
            public string? DeviceName { get; init; }
            public bool IsDefaultDevice { get; init; }
            public Guid GroupingParam { get; init; }
            public string? SessionDisplayName { get; init; }
            public string? SessionIdExePath { get; init; }
            public string? SessionIdPfnHint { get; init; }
            public ProcessMetadata Process { get; init; } = null!;

            public void Dispose()
            {
                try { Marshal.ReleaseComObject(ComControl); } catch { }
            }
        }
    }
}
