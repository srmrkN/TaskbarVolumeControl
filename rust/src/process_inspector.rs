use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use std::path::Path;
use windows::core::{PCWSTR, PWSTR};
use windows::Win32::Foundation::{CloseHandle, ERROR_INSUFFICIENT_BUFFER, FILETIME, HANDLE};
use windows::Win32::Storage::FileSystem::{
    GetFileVersionInfoSizeW, GetFileVersionInfoW, QueryDosDeviceW, VerQueryValueW,
};
use windows::Win32::Storage::Packaging::Appx::{GetApplicationUserModelId, GetPackageFamilyName};
use windows::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows::Win32::System::Threading::{
    GetProcessTimes, OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_FORMAT,
    PROCESS_QUERY_LIMITED_INFORMATION,
};
use windows::Win32::UI::Shell::{SHGetFileInfoW, SHFILEINFOW, SHGFI_ICON, SHGFI_LARGEICON};
use windows::Win32::UI::WindowsAndMessaging::HICON;

use crate::settings::to_wide_null;

const WEB_HELPER_EXECUTABLES: &[&str] = &[
    "msedgewebview2.exe",
    "cefsharp.browsersubprocess.exe",
    "qtwebengineprocess.exe",
    "nw.exe",
];

/// Processes that host many unrelated apps/services, so Tier 5 bare ExePath fallback must skip them.
/// Launchers like steam.exe are intentionally NOT here so scrolling their own taskbar icon still works.
const SHARED_RUNTIME_EXECUTABLES: &[&str] = &[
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
    "pythonw.exe",
];

/// Processes we must never climb INTO when walking upward from a WebView2/CEF helper subprocess.
const PARENT_CLIMB_STOP_EXECUTABLES: &[&str] = &[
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
    "galaxyclient.exe",
];

#[derive(Debug, Clone)]
pub struct ProcessMetadata {
    pub pid: u32,
    pub parent_pid: u32,
    pub creation_time: u64,
    pub exe_path: Option<String>,
    pub exe_name_lower: Option<String>,
    pub aumid: Option<String>,
    pub package_family_name: Option<String>,
    pub same_exe_root_pid: u32,
}

pub struct ProcessInspector {
    nt_prefix_to_drive: Vec<(String, String)>,
}

impl ProcessInspector {
    pub fn new() -> Self {
        let mut inspector = Self {
            nt_prefix_to_drive: Vec::new(),
        };
        inspector.refresh_dos_device_map();
        inspector
    }

    pub fn is_generic_host_executable(exe_path_or_name: Option<&str>) -> bool {
        let Some(p) = exe_path_or_name else {
            return true;
        };
        if p.is_empty() {
            return true;
        }
        let file_name = Path::new(p)
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or(p)
            .to_ascii_lowercase();
        SHARED_RUNTIME_EXECUTABLES.contains(&file_name.as_str())
    }

    fn is_parent_climb_stop_executable(exe_path_or_name: Option<&str>) -> bool {
        let Some(p) = exe_path_or_name else {
            return true;
        };
        let file_name = Path::new(p)
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or(p)
            .to_ascii_lowercase();
        PARENT_CLIMB_STOP_EXECUTABLES.contains(&file_name.as_str())
    }

    pub fn refresh_dos_device_map(&mut self) {
        self.nt_prefix_to_drive.clear();
        let mut buf = [0u16; 512];
        for drive in b'A'..=b'Z' {
            let dos_name = format!("{}:", drive as char);
            let wide = to_wide_null(&dos_name);
            let len = unsafe { QueryDosDeviceW(PCWSTR(wide.as_ptr()), Some(&mut buf)) };
            if len > 0 {
                let end = buf.iter().position(|&c| c == 0).unwrap_or(len as usize);
                let nt_path = String::from_utf16_lossy(&buf[..end]);
                if !nt_path.is_empty() {
                    self.nt_prefix_to_drive.push((nt_path, dos_name));
                }
            }
        }
    }

    pub fn convert_nt_path_to_win32(&self, nt_path: &str) -> String {
        let lower_nt = nt_path.to_ascii_lowercase();
        for (prefix, drive) in &self.nt_prefix_to_drive {
            let lower_prefix = format!("{}\\", prefix.to_ascii_lowercase());
            if lower_nt.starts_with(&lower_prefix) {
                return format!("{}{}", drive, &nt_path[prefix.len()..]);
            }
        }
        nt_path.to_string()
    }

    pub fn capture_parent_pid_map(&self) -> HashMap<u32, u32> {
        let mut map = HashMap::with_capacity(256);
        unsafe {
            let Ok(snap) = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) else {
                return map;
            };
            if snap.is_invalid() {
                return map;
            }
            let mut entry = PROCESSENTRY32W {
                dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32,
                ..Default::default()
            };
            if Process32FirstW(snap, &mut entry).is_ok() {
                loop {
                    map.insert(entry.th32ProcessID, entry.th32ParentProcessID);
                    if Process32NextW(snap, &mut entry).is_err() {
                        break;
                    }
                }
            }
            let _ = CloseHandle(snap);
        }
        map
    }

    pub fn inspect_process(
        &self,
        pid: u32,
        parent_map: &HashMap<u32, u32>,
        cache: &mut HashMap<u32, ProcessMetadata>,
    ) -> ProcessMetadata {
        if let Some(existing) = cache.get(&pid) {
            return existing.clone();
        }

        let parent_pid = parent_map.get(&pid).copied().unwrap_or(0);
        let mut exe_path: Option<String> = None;
        let mut creation_time: u64 = 0;
        let mut aumid: Option<String> = None;
        let mut pfn: Option<String> = None;

        if pid > 4 {
            unsafe {
                if let Ok(h_proc) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) {
                    if !h_proc.is_invalid() {
                        exe_path = query_process_image_path(h_proc);
                        let mut ct = FILETIME::default();
                        let mut et = FILETIME::default();
                        let mut kt = FILETIME::default();
                        let mut ut = FILETIME::default();
                        if GetProcessTimes(h_proc, &mut ct, &mut et, &mut kt, &mut ut).is_ok() {
                            creation_time = ((ct.dwHighDateTime as u64) << 32) | (ct.dwLowDateTime as u64);
                        }
                        aumid = query_process_aumid(h_proc);
                        pfn = query_process_pfn(h_proc);
                        let _ = CloseHandle(h_proc);
                    }
                }
            }
        }

        let norm_exe = exe_path.as_deref().map(normalize_path);
        let exe_name_lower = norm_exe
            .as_deref()
            .and_then(|p| Path::new(p).file_name())
            .and_then(|s| s.to_str())
            .map(|s| s.to_ascii_lowercase());

        let meta = ProcessMetadata {
            pid,
            parent_pid,
            creation_time,
            exe_path: norm_exe,
            exe_name_lower,
            aumid,
            package_family_name: pfn,
            same_exe_root_pid: pid,
        };

        cache.insert(pid, meta.clone());
        let root_pid = self.compute_same_exe_root_pid(&meta, parent_map, cache);
        if let Some(entry) = cache.get_mut(&pid) {
            entry.same_exe_root_pid = root_pid;
            return entry.clone();
        }
        meta
    }

    fn compute_same_exe_root_pid(
        &self,
        start: &ProcessMetadata,
        parent_map: &HashMap<u32, u32>,
        cache: &mut HashMap<u32, ProcessMetadata>,
    ) -> u32 {
        if start.parent_pid <= 4 {
            return start.pid;
        }

        let mut current = start.clone();
        let mut current_pid = start.pid;
        let mut visited = HashSet::new();
        visited.insert(current_pid);
        let mut stepped_out_of_web_helper = false;

        for _ in 0..12 {
            let p_pid = current.parent_pid;
            if p_pid <= 4 || !visited.insert(p_pid) {
                break;
            }

            let parent = self.inspect_process(p_pid, parent_map, cache);

            // Protect against recycled PIDs: parent must have been created <= child
            if current.creation_time != 0
                && parent.creation_time != 0
                && parent.creation_time > current.creation_time
            {
                break;
            }

            let Some(parent_exe) = parent.exe_path.as_deref() else {
                break;
            };

            let same_image = current
                .exe_path
                .as_deref()
                .map(|c| c.eq_ignore_ascii_case(parent_exe))
                .unwrap_or(false);

            if same_image {
                current_pid = parent.pid;
                current = parent;
                continue;
            }

            if !stepped_out_of_web_helper {
                let is_web_helper = current
                    .exe_name_lower
                    .as_deref()
                    .map(|n| WEB_HELPER_EXECUTABLES.contains(&n))
                    .unwrap_or(false);
                if is_web_helper && !Self::is_parent_climb_stop_executable(Some(parent_exe)) {
                    stepped_out_of_web_helper = true;
                    current_pid = parent.pid;
                    current = parent;
                    continue;
                }
            }

            break;
        }

        current_pid
    }

    pub fn parse_session_identifier_hints(&self, session_id: &str) -> (Option<String>, Option<String>) {
        let Some(pipe_idx) = session_id.find('|') else {
            return (None, None);
        };
        let mut payload = &session_id[pipe_idx + 1..];
        if let Some(pct_idx) = payload.to_ascii_lowercase().find("%b") {
            payload = &payload[..pct_idx];
        }
        let payload = payload.trim();
        if payload.len() >= 8 && payload[..8].eq_ignore_ascii_case("\\Device\\") {
            let win32 = self.convert_nt_path_to_win32(payload);
            return (Some(normalize_path(&win32)), None);
        }
        let bytes = payload.as_bytes();
        if bytes.len() >= 3 && bytes[1] == b':' && bytes[2] == b'\\' {
            return (Some(normalize_path(payload)), None);
        }
        if let Some(bang) = payload.find('!') {
            if bang > 0 {
                return (None, Some(payload[..bang].to_string()));
            }
        }
        (None, None)
    }
}

pub fn normalize_path(path: &str) -> String {
    let trimmed = path.trim().trim_matches('"');
    trimmed.to_ascii_lowercase()
}

pub fn extract_pfn_from_aumid(aumid: &str) -> Option<String> {
    let bang = aumid.find('!')?;
    if bang > 0 && aumid[..bang].contains('_') {
        Some(aumid[..bang].to_string())
    } else {
        None
    }
}

pub fn get_friendly_display_name(exe_path: Option<&str>, fallback: Option<&str>) -> Option<String> {
    if let Some(path) = exe_path {
        if Path::new(path).exists() {
            if let Some(desc) = query_pe_version_string(path, "FileDescription")
                .or_else(|| query_pe_version_string(path, "ProductName"))
            {
                let trimmed = desc.trim();
                if !trimmed.is_empty() {
                    return Some(trimmed.to_string());
                }
            }
            if let Some(stem) = Path::new(path).file_stem().and_then(|s| s.to_str()) {
                if !stem.trim().is_empty() {
                    return Some(stem.trim().to_string());
                }
            }
        }
    }
    fallback.map(|s| s.to_string())
}

pub fn extract_safe_hicon(exe_path: &str) -> Option<HICON> {
    if !Path::new(exe_path).exists() {
        return None;
    }
    unsafe {
        let wide = to_wide_null(exe_path);
        let mut shfi = SHFILEINFOW::default();
        let res = SHGetFileInfoW(
            PCWSTR(wide.as_ptr()),
            windows::Win32::Storage::FileSystem::FILE_FLAGS_AND_ATTRIBUTES(0),
            Some(&mut shfi),
            std::mem::size_of::<SHFILEINFOW>() as u32,
            SHGFI_ICON | SHGFI_LARGEICON,
        );
        if res != 0 && !shfi.hIcon.is_invalid() {
            Some(shfi.hIcon)
        } else {
            None
        }
    }
}

unsafe fn query_process_image_path(h_proc: HANDLE) -> Option<String> {
    let mut buf = [0u16; 1024];
    let mut size = buf.len() as u32;
    if QueryFullProcessImageNameW(
        h_proc,
        PROCESS_NAME_FORMAT(0),
        PWSTR(buf.as_mut_ptr()),
        &mut size,
    )
    .is_ok()
        && size > 0
    {
        Some(String::from_utf16_lossy(&buf[..size as usize]))
    } else {
        None
    }
}

unsafe fn query_process_aumid(h_proc: HANDLE) -> Option<String> {
    let mut len: u32 = 0;
    let rc = GetApplicationUserModelId(h_proc, &mut len, PWSTR::null());
    if rc != ERROR_INSUFFICIENT_BUFFER || len == 0 {
        return None;
    }
    let mut buf = vec![0u16; len as usize];
    if GetApplicationUserModelId(h_proc, &mut len, PWSTR(buf.as_mut_ptr())).is_ok() {
        let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
        Some(String::from_utf16_lossy(&buf[..end]))
    } else {
        None
    }
}

unsafe fn query_process_pfn(h_proc: HANDLE) -> Option<String> {
    let mut len: u32 = 0;
    let rc = GetPackageFamilyName(h_proc, &mut len, PWSTR::null());
    if rc != ERROR_INSUFFICIENT_BUFFER || len == 0 {
        return None;
    }
    let mut buf = vec![0u16; len as usize];
    if GetPackageFamilyName(h_proc, &mut len, PWSTR(buf.as_mut_ptr())).is_ok() {
        let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
        Some(String::from_utf16_lossy(&buf[..end]))
    } else {
        None
    }
}

fn query_pe_version_string(path: &str, key: &str) -> Option<String> {
    unsafe {
        let wide_path = to_wide_null(path);
        let mut handle = 0u32;
        let size = GetFileVersionInfoSizeW(PCWSTR(wide_path.as_ptr()), Some(&mut handle));
        if size == 0 {
            return None;
        }
        let mut data = vec![0u8; size as usize];
        if GetFileVersionInfoW(
            PCWSTR(wide_path.as_ptr()),
            handle,
            size,
            data.as_mut_ptr() as *mut c_void,
        )
        .is_err()
        {
            return None;
        }

        // Read translation table (lang, codepage)
        let trans_query = to_wide_null("\\VarFileInfo\\Translation");
        let mut trans_ptr: *mut c_void = std::ptr::null_mut();
        let mut trans_len = 0u32;
        let (lang, cp) = if VerQueryValueW(
            data.as_ptr() as *const c_void,
            PCWSTR(trans_query.as_ptr()),
            &mut trans_ptr,
            &mut trans_len,
        )
        .as_bool()
            && !trans_ptr.is_null()
            && trans_len >= 4
        {
            let pair = std::slice::from_raw_parts(trans_ptr as *const u16, 2);
            (pair[0], pair[1])
        } else {
            (0x0409u16, 0x04B0u16)
        };

        let subblock = to_wide_null(&format!("\\StringFileInfo\\{:04x}{:04x}\\{}", lang, cp, key));
        let mut val_ptr: *mut c_void = std::ptr::null_mut();
        let mut val_len = 0u32;
        if VerQueryValueW(
            data.as_ptr() as *const c_void,
            PCWSTR(subblock.as_ptr()),
            &mut val_ptr,
            &mut val_len,
        )
        .as_bool()
            && !val_ptr.is_null()
            && val_len > 0
        {
            let slice = std::slice::from_raw_parts(val_ptr as *const u16, val_len as usize);
            let end = slice.iter().position(|&c| c == 0).unwrap_or(slice.len());
            let s = String::from_utf16_lossy(&slice[..end]);
            if !s.trim().is_empty() {
                return Some(s);
            }
        }
        None
    }
}
