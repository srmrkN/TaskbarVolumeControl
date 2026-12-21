use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use std::path::Path;
use windows::core::{Interface, GUID, PCWSTR};
use windows::Win32::Media::Audio::Endpoints::IAudioEndpointVolume;
use windows::Win32::Media::Audio::{
    eMultimedia, eRender, AudioSessionState, AudioSessionStateActive, AudioSessionStateExpired,
    IAudioSessionControl2, IAudioSessionManager2, IMMDevice, IMMDeviceEnumerator,
    ISimpleAudioVolume, MMDeviceEnumerator, DEVICE_STATE_ACTIVE,
};
use windows::Win32::System::Com::{
    CoCreateInstance, CoTaskMemFree, CLSCTX_ALL, CLSCTX_INPROC_SERVER, STGM_READ,
};
use windows::Win32::UI::Shell::PropertiesSystem::PROPERTYKEY;
use windows::Win32::UI::Shell::SHLoadIndirectString;

use crate::app_resolver::AppResolverService;
use crate::process_inspector::{
    get_friendly_display_name, ProcessInspector, ProcessMetadata,
};
use crate::settings::to_wide_null;
use crate::taskbar_detector::TargetAppIdentity;

const APP_EVENT_CONTEXT: GUID = GUID::from_u128(0x7e92a4c1_4b2f_4d88_9f1a_62c849a3e51b);

// PKEY_Device_FriendlyName {A45C254E-DF1C-4EFD-8020-67D146A850E0}, pid 14
const PKEY_DEVICE_FRIENDLY_NAME: PROPERTYKEY = PROPERTYKEY {
    fmtid: GUID::from_u128(0xa45c254e_df1c_4efd_8020_67d146a850e0),
    pid: 14,
};

#[derive(Debug, Clone)]
pub struct VolumeAdjustmentResult {
    pub display_name: String,
    pub exe_path: Option<String>,
    pub new_volume: f32,
    pub is_muted: bool,
    pub matched_session_count: usize,
    pub match_tier: &'static str,
    pub device_name: Option<String>,
    pub is_non_default_device: bool,
}

struct CapturedSession {
    simple_volume: ISimpleAudioVolume,
    pid: u32,
    state: AudioSessionState,
    device_id: String,
    device_name: Option<String>,
    is_default_device: bool,
    grouping_param: GUID,
    session_display_name: Option<String>,
    session_id_exe_path: Option<String>,
    session_id_pfn_hint: Option<String>,
    process: ProcessMetadata,
}

pub struct AudioSessionEngine {
    enumerator: Option<IMMDeviceEnumerator>,
}

impl AudioSessionEngine {
    pub fn new() -> Self {
        let enumerator = unsafe {
            CoCreateInstance::<_, IMMDeviceEnumerator>(
                &MMDeviceEnumerator,
                None,
                CLSCTX_INPROC_SERVER,
            )
            .ok()
        };
        Self { enumerator }
    }

    fn ensure_enumerator(&mut self) -> Option<&IMMDeviceEnumerator> {
        if self.enumerator.is_none() {
            self.enumerator = unsafe {
                CoCreateInstance::<_, IMMDeviceEnumerator>(
                    &MMDeviceEnumerator,
                    None,
                    CLSCTX_INPROC_SERVER,
                )
                .ok()
            };
        }
        self.enumerator.as_ref()
    }

    pub fn describe_all_active_sessions(
        &mut self,
        inspector: &ProcessInspector,
        parent_map: &HashMap<u32, u32>,
        proc_cache: &mut HashMap<u32, ProcessMetadata>,
    ) -> Vec<String> {
        let default_id = self.get_default_render_device_id();
        let sessions = self.capture_all_active_render_sessions(
            inspector,
            parent_map,
            proc_cache,
            default_id.as_deref(),
        );

        let mut lines = Vec::with_capacity(sessions.len());
        for s in &sessions {
            let vol = unsafe { s.simple_volume.GetMasterVolume().unwrap_or(0.0) };
            let muted = unsafe { s.simple_volume.GetMute().map(|b| b.as_bool()).unwrap_or(false) };
            let exe = s
                .process
                .exe_name_lower
                .as_deref()
                .or_else(|| {
                    s.session_id_exe_path
                        .as_deref()
                        .and_then(|p| Path::new(p).file_name())
                        .and_then(|f| f.to_str())
                })
                .unwrap_or("unknown");
            let state_str = if s.state == AudioSessionStateActive {
                "Active"
            } else {
                "Inactive"
            };
            lines.push(format!(
                "PID={} (root={}) exe={} state={} vol={}%{} pfn={} dev='{}'{}",
                s.pid,
                s.process.same_exe_root_pid,
                exe,
                state_str,
                (vol * 100.0).round() as i32,
                if muted { " [MUTED]" } else { "" },
                s.process.package_family_name.as_deref().unwrap_or("-"),
                s.device_name.as_deref().unwrap_or("Unknown"),
                if s.is_default_device { " [default]" } else { "" }
            ));
        }
        lines
    }

    pub fn diagnose_target_match(
        &mut self,
        target: &TargetAppIdentity,
        app_resolver: &AppResolverService,
        inspector: &ProcessInspector,
        parent_map: &HashMap<u32, u32>,
        proc_cache: &mut HashMap<u32, ProcessMetadata>,
    ) -> (usize, &'static str, Option<String>, Option<f32>, Option<bool>) {
        let default_id = self.get_default_render_device_id();
        let sessions = self.capture_all_active_render_sessions(
            inspector,
            parent_map,
            proc_cache,
            default_id.as_deref(),
        );
        let (mut indices, tier) = match_sessions_cascade(target, &sessions, app_resolver);
        if indices.is_empty() {
            return (0, "None", None, None, None);
        }
        expand_by_grouping_param(&mut indices, &sessions);
        let primary_idx = pick_primary_index(&indices, &sessions);
        let primary = &sessions[primary_idx];
        let vol = unsafe { primary.simple_volume.GetMasterVolume().ok() };
        let mute = unsafe { primary.simple_volume.GetMute().ok().map(|b| b.as_bool()) };
        (
            indices.len(),
            tier,
            primary.device_name.clone(),
            vol,
            mute,
        )
    }

    pub fn adjust_application_volume(
        &mut self,
        target: &TargetAppIdentity,
        volume_delta: f32,
        unmute_on_scroll_up: bool,
        app_resolver: &AppResolverService,
        inspector: &ProcessInspector,
        parent_map: &HashMap<u32, u32>,
        proc_cache: &mut HashMap<u32, ProcessMetadata>,
    ) -> Option<VolumeAdjustmentResult> {
        let default_id = self.get_default_render_device_id();
        let sessions = self.capture_all_active_render_sessions(
            inspector,
            parent_map,
            proc_cache,
            default_id.as_deref(),
        );
        if sessions.is_empty() {
            return None;
        }

        let (mut indices, tier) = match_sessions_cascade(target, &sessions, app_resolver);
        if indices.is_empty() {
            return None;
        }

        expand_by_grouping_param(&mut indices, &sessions);
        let primary_idx = pick_primary_index(&indices, &sessions);
        let primary = &sessions[primary_idx];

        let current_vol = unsafe { primary.simple_volume.GetMasterVolume().ok()? };
        let current_mute = unsafe { primary.simple_volume.GetMute().ok()?.as_bool() };

        let new_vol = (((current_vol + volume_delta).clamp(0.0, 1.0) * 100.0).round() / 100.0)
            .clamp(0.0, 1.0);
        let new_mute = if unmute_on_scroll_up && volume_delta > 0.0 && current_mute {
            false
        } else {
            current_mute
        };

        for &idx in &indices {
            let s = &sessions[idx];
            unsafe {
                let _ = s.simple_volume.SetMasterVolume(new_vol, &APP_EVENT_CONTEXT);
                if new_mute != current_mute {
                    let _ = s.simple_volume.SetMute(new_mute, &APP_EVENT_CONTEXT);
                }
            }
        }

        let display_name = resolve_best_display_name(target, primary);
        let exe_path = target
            .primary_exe_path
            .clone()
            .or_else(|| primary.process.exe_path.clone())
            .or_else(|| primary.session_id_exe_path.clone());

        Some(VolumeAdjustmentResult {
            display_name,
            exe_path,
            new_volume: new_vol,
            is_muted: new_mute,
            matched_session_count: indices.len(),
            match_tier: tier,
            device_name: primary.device_name.clone(),
            is_non_default_device: !primary.is_default_device,
        })
    }

    pub fn adjust_master_volume(
        &mut self,
        volume_delta: f32,
        unmute_on_scroll_up: bool,
    ) -> Option<VolumeAdjustmentResult> {
        let enumerator = self.ensure_enumerator()?;
        unsafe {
            let device = enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia).ok()?;
            let endpoint_vol: IAudioEndpointVolume = device.Activate(CLSCTX_ALL, None).ok()?;

            let current_vol = endpoint_vol.GetMasterVolumeLevelScalar().ok()?;
            let current_mute = endpoint_vol.GetMute().ok()?.as_bool();

            let new_vol = (((current_vol + volume_delta).clamp(0.0, 1.0) * 100.0).round() / 100.0)
                .clamp(0.0, 1.0);
            let new_mute = if unmute_on_scroll_up && volume_delta > 0.0 && current_mute {
                false
            } else {
                current_mute
            };

            let _ = endpoint_vol.SetMasterVolumeLevelScalar(new_vol, &APP_EVENT_CONTEXT);
            if new_mute != current_mute {
                let _ = endpoint_vol.SetMute(new_mute, &APP_EVENT_CONTEXT);
            }

            let dev_name = get_device_friendly_name(&device);
            Some(VolumeAdjustmentResult {
                display_name: dev_name
                    .clone()
                    .filter(|s| !s.trim().is_empty())
                    .unwrap_or_else(|| "Master Volume".to_string()),
                exe_path: None,
                new_volume: new_vol,
                is_muted: new_mute,
                matched_session_count: 1,
                match_tier: "MasterEndpointVolume",
                device_name: dev_name,
                is_non_default_device: false,
            })
        }
    }

    fn get_default_render_device_id(&mut self) -> Option<String> {
        let enumerator = self.ensure_enumerator()?;
        unsafe {
            let device = enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia).ok()?;
            get_device_id(&device)
        }
    }

    fn capture_all_active_render_sessions(
        &mut self,
        inspector: &ProcessInspector,
        parent_map: &HashMap<u32, u32>,
        proc_cache: &mut HashMap<u32, ProcessMetadata>,
        default_device_id: Option<&str>,
    ) -> Vec<CapturedSession> {
        let mut results = Vec::with_capacity(32);
        let Some(enumerator) = self.ensure_enumerator() else {
            return results;
        };

        unsafe {
            let Ok(collection) = enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE) else {
                return results;
            };
            let count = collection.GetCount().unwrap_or(0);
            for d in 0..count {
                let Ok(device) = collection.Item(d) else {
                    continue;
                };
                let device_id = get_device_id(&device).unwrap_or_else(|| format!("device-{}", d));
                let is_default = default_device_id
                    .map(|def| def.eq_ignore_ascii_case(&device_id))
                    .unwrap_or(false);
                let device_name = get_device_friendly_name(&device);

                let Ok(mgr) = device.Activate::<IAudioSessionManager2>(CLSCTX_ALL, None) else {
                    continue;
                };
                let Ok(session_enum) = mgr.GetSessionEnumerator() else {
                    continue;
                };
                let session_count = session_enum.GetCount().unwrap_or(0);
                for i in 0..session_count {
                    let Ok(ctl) = session_enum.GetSession(i) else {
                        continue;
                    };
                    let Ok(ctl2) = ctl.cast::<IAudioSessionControl2>() else {
                        continue;
                    };
                    let Ok(simple_vol) = ctl.cast::<ISimpleAudioVolume>() else {
                        continue;
                    };

                    let Ok(state) = ctl2.GetState() else {
                        continue;
                    };
                    if state == AudioSessionStateExpired {
                        continue;
                    }
                    // S_OK (0) means system sounds session
                    if ctl2.IsSystemSoundsSession().0 == 0 {
                        continue;
                    }
                    let pid = ctl2.GetProcessId().unwrap_or(0);
                    if pid == 0 {
                        continue;
                    }

                    let session_id = ctl2.GetSessionIdentifier().ok().and_then(|pw| {
                        let s = pw.to_string().ok();
                        CoTaskMemFree(Some(pw.0 as *const c_void));
                        s
                    });
                    let raw_display = ctl2.GetDisplayName().ok().and_then(|pw| {
                        let s = pw.to_string().ok();
                        CoTaskMemFree(Some(pw.0 as *const c_void));
                        s
                    });
                    let grouping_param = ctl2.GetGroupingParam().unwrap_or_default();

                    let proc_meta = inspector.inspect_process(pid, parent_map, proc_cache);
                    let (sid_exe, sid_pfn) = session_id
                        .as_deref()
                        .map(|id| inspector.parse_session_identifier_hints(id))
                        .unwrap_or((None, None));

                    results.push(CapturedSession {
                        simple_volume: simple_vol,
                        pid,
                        state,
                        device_id: device_id.clone(),
                        device_name: device_name.clone(),
                        is_default_device: is_default,
                        grouping_param,
                        session_display_name: raw_display
                            .as_deref()
                            .and_then(expand_indirect_string),
                        session_id_exe_path: sid_exe,
                        session_id_pfn_hint: sid_pfn,
                        process: proc_meta,
                    });
                }
            }
        }

        results
    }
}

fn match_sessions_cascade(
    target: &TargetAppIdentity,
    sessions: &[CapturedSession],
    app_resolver: &AppResolverService,
) -> (Vec<usize>, &'static str) {
    // Tier 1: Exact Window PID
    if !target.window_pids.is_empty() {
        let t1: Vec<usize> = sessions
            .iter()
            .enumerate()
            .filter(|(_, s)| target.window_pids.contains(&s.pid))
            .map(|(i, _)| i)
            .collect();
        if !t1.is_empty() {
            return (t1, "Tier1-ExactPID");
        }
    }

    // Tier 2: Same-Executable / WebView2 Process Tree
    if !target.window_pids.is_empty() || !target.same_exe_root_pids.is_empty() {
        let t2: Vec<usize> = sessions
            .iter()
            .enumerate()
            .filter(|(_, s)| {
                target.window_pids.contains(&s.process.same_exe_root_pid)
                    || target
                        .same_exe_root_pids
                        .contains(&s.process.same_exe_root_pid)
                    || target.same_exe_root_pids.contains(&s.pid)
            })
            .map(|(i, _)| i)
            .collect();
        if !t2.is_empty() {
            return (t2, "Tier2-ProcessTree");
        }
    }

    // Tier 3: Packaged App Identity (UWP / MSIX)
    if !target.package_family_names.is_empty() || !target.aumids.is_empty() {
        let t3: Vec<usize> = sessions
            .iter()
            .enumerate()
            .filter(|(_, s)| {
                s.process
                    .package_family_name
                    .as_deref()
                    .map(|p| target.package_family_names.contains(&p.to_ascii_lowercase()))
                    .unwrap_or(false)
                    || s.session_id_pfn_hint
                        .as_deref()
                        .map(|p| target.package_family_names.contains(&p.to_ascii_lowercase()))
                        .unwrap_or(false)
                    || s.process
                        .aumid
                        .as_deref()
                        .map(|a| target.aumids.contains(&a.to_ascii_lowercase()))
                        .unwrap_or(false)
            })
            .map(|(i, _)| i)
            .collect();
        if !t3.is_empty() {
            return (t3, "Tier3-PackageAUMID");
        }
    }

    // Tier 4: Authoritative Shell AppID via IApplicationResolver::GetAppIDForProcess
    if let Some(ref target_aid) = target.app_id {
        let mut t4 = Vec::new();
        for (i, s) in sessions.iter().enumerate() {
            if let Some(root_aid) =
                app_resolver.get_app_id_for_process(s.process.same_exe_root_pid, Some(&s.process))
            {
                if root_aid.eq_ignore_ascii_case(target_aid) {
                    t4.push(i);
                    continue;
                }
            }
            if s.pid != s.process.same_exe_root_pid {
                if let Some(pid_aid) = app_resolver.get_app_id_for_process(s.pid, Some(&s.process))
                {
                    if pid_aid.eq_ignore_ascii_case(target_aid) {
                        t4.push(i);
                    }
                }
            }
        }
        if !t4.is_empty() {
            return (t4, "Tier4-ProcessAppId");
        }
    }

    // Tier 5: Normalized Executable Path (excluding generic multi-app shared runtimes)
    if !target.exe_paths.is_empty() {
        let eligible: HashSet<&String> = target
            .exe_paths
            .iter()
            .filter(|p| !ProcessInspector::is_generic_host_executable(Some(p.as_str())))
            .collect();
        if !eligible.is_empty() {
            let t5: Vec<usize> = sessions
                .iter()
                .enumerate()
                .filter(|(_, s)| {
                    s.process
                        .exe_path
                        .as_ref()
                        .map(|p| eligible.contains(p))
                        .unwrap_or(false)
                        || s.session_id_exe_path
                            .as_ref()
                            .map(|p| eligible.contains(p))
                            .unwrap_or(false)
                })
                .map(|(i, _)| i)
                .collect();
            if !t5.is_empty() {
                return (t5, "Tier5-ExePath");
            }
        }
    }

    (Vec::new(), "None")
}

fn expand_by_grouping_param(matched: &mut Vec<usize>, sessions: &[CapturedSession]) {
    let mut keys: HashSet<(&str, u128)> = HashSet::new();
    let mut matched_set: HashSet<usize> = matched.iter().copied().collect();

    for &idx in matched.iter() {
        let g = sessions[idx].grouping_param.to_u128();
        if g != 0 {
            keys.insert((sessions[idx].device_id.as_str(), g));
        }
    }
    if keys.is_empty() {
        return;
    }

    for (i, s) in sessions.iter().enumerate() {
        let g = s.grouping_param.to_u128();
        if g != 0 && !matched_set.contains(&i) && keys.contains(&(s.device_id.as_str(), g)) {
            matched.push(i);
            matched_set.insert(i);
        }
    }
}

fn pick_primary_index(indices: &[usize], sessions: &[CapturedSession]) -> usize {
    *indices
        .iter()
        .max_by_key(|&&i| {
            (
                sessions[i].state == AudioSessionStateActive,
                sessions[i].is_default_device,
            )
        })
        .unwrap_or(&indices[0])
}

fn resolve_best_display_name(target: &TargetAppIdentity, primary: &CapturedSession) -> String {
    if !target.display_name.trim().is_empty() && target.display_name != "Application" {
        return target.display_name.clone();
    }
    if let Some(ref sdn) = primary.session_display_name {
        if !sdn.trim().is_empty() {
            return sdn.clone();
        }
    }
    get_friendly_display_name(
        primary
            .process
            .exe_path
            .as_deref()
            .or(primary.session_id_exe_path.as_deref()),
        Some("Application"),
    )
    .unwrap_or_else(|| "Application".to_string())
}

unsafe fn get_device_id(device: &IMMDevice) -> Option<String> {
    let pw = device.GetId().ok()?;
    if pw.is_null() {
        return None;
    }
    let s = pw.to_string().ok();
    CoTaskMemFree(Some(pw.0 as *const c_void));
    s
}

unsafe fn get_device_friendly_name(device: &IMMDevice) -> Option<String> {
    let store = device.OpenPropertyStore(STGM_READ).ok()?;
    let pv = store.GetValue(&PKEY_DEVICE_FRIENDLY_NAME).ok()?;
    let s = pv.to_string();
    if s.trim().is_empty() {
        None
    } else {
        Some(s)
    }
}

fn expand_indirect_string(input: &str) -> Option<String> {
    let trimmed = input.trim();
    if trimmed.is_empty() {
        return None;
    }
    if !trimmed.starts_with('@') {
        return Some(trimmed.to_string());
    }
    unsafe {
        let wide = to_wide_null(trimmed);
        let mut buf = [0u16; 512];
        if SHLoadIndirectString(PCWSTR(wide.as_ptr()), &mut buf, None).is_ok() {
            let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
            if end > 0 {
                return Some(String::from_utf16_lossy(&buf[..end]));
            }
        }
    }
    None
}
