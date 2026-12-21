#![allow(non_snake_case)]

use std::collections::HashMap;
use std::ffi::c_void;
use windows::core::{IUnknown, IUnknown_Vtbl, Interface, GUID, HRESULT, PCWSTR, PWSTR};
use windows::Win32::Foundation::{BOOL, HWND};
use windows::Win32::System::Com::{CoCreateInstance, CoTaskMemFree, CLSCTX_INPROC_SERVER};
use windows::Win32::UI::Shell::PropertiesSystem::{
    IPropertyStore, SHGetPropertyStoreForWindow, PROPERTYKEY,
};
use windows::Win32::UI::Shell::{
    BHID_SFUIObject, IShellItem, IShellLinkW, SHGetKnownFolderPath, KNOWN_FOLDER_FLAG,
    SIGDN_FILESYSPATH, SIGDN_NORMALDISPLAY,
};

use crate::process_inspector::{normalize_path, ProcessMetadata};
use crate::settings::to_wide_null;

// CLSID_ApplicationResolver {660b90c8-73a9-4b58-8cae-355b7f55341b}
const CLSID_APPLICATION_RESOLVER: GUID = GUID::from_u128(0x660b90c8_73a9_4b58_8cae_355b7f55341b);

// PKEY_AppUserModel_ID {9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3}, pid 5
const PKEY_APP_USER_MODEL_ID: PROPERTYKEY = PROPERTYKEY {
    fmtid: GUID::from_u128(0x9f4c2855_9f79_4b39_a8d0_e1d42de1d5f3),
    pid: 5,
};

/// Windows Shell Application Resolver COM interface (Windows 8 / 10 / 11).
/// Only safe verified vtable slots 3..9 are declared.
#[windows_core::interface("DE25675A-72DE-44B4-9373-05170450C140")]
unsafe trait IApplicationResolver: IUnknown {
    fn GetAppIDForShortcut(&self, psi: *mut c_void, ppsz_app_id: *mut PWSTR) -> HRESULT;
    fn GetAppIDForShortcutObject(
        &self,
        psl: *mut c_void,
        psi: *mut c_void,
        ppsz_app_id: *mut PWSTR,
    ) -> HRESULT;
    fn GetAppIDForWindow(
        &self,
        hwnd: HWND,
        ppsz_app_id: *mut PWSTR,
        pf_pinning_prevented: *mut BOOL,
        pf_explicit_app_id: *mut BOOL,
        pf_embedded_shortcut_valid: *mut BOOL,
    ) -> HRESULT;
    fn GetAppIDForProcess(
        &self,
        dw_process_id: u32,
        ppsz_app_id: *mut PWSTR,
        pf_pinning_prevented: *mut BOOL,
        pf_explicit_app_id: *mut BOOL,
        pf_embedded_shortcut_valid: *mut BOOL,
    ) -> HRESULT;
    fn GetShortcutForProcess(&self, dw_process_id: u32, ppsi: *mut *mut c_void) -> HRESULT;
    fn GetBestShortcutForAppID(&self, psz_app_id: PCWSTR, ppsi: *mut *mut c_void) -> HRESULT;
    fn GetBestShortcutAndAppIDForAppPath(
        &self,
        psz_app_path: PCWSTR,
        ppsi: *mut *mut c_void,
        ppsz_app_id: *mut PWSTR,
    ) -> HRESULT;
}

const KNOWN_FOLDER_TOKENS: &[(GUID, &str)] = &[
    (
        GUID::from_u128(0x1ac14e77_02e7_4e5d_b744_2eb1ae5198b7),
        "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}",
    ),
    (
        GUID::from_u128(0xd65231b0_b2f1_4857_a4ce_a8e7c6ea7d27),
        "{D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27}",
    ),
    (
        GUID::from_u128(0xf38bf404_1d43_42f2_9305_67de0b28fc23),
        "{F38BF404-1D43-42F2-9305-67DE0B28FC23}",
    ),
    (
        GUID::from_u128(0x6d809377_6af0_444b_8957_a3773f02200e),
        "{6D809377-6AF0-444B-8957-A3773F02200E}",
    ),
    (
        GUID::from_u128(0x7c5a40ef_a0fb_4bfc_874a_c0f2e0b9fa8e),
        "{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}",
    ),
    (
        GUID::from_u128(0x905e63b6_c1bf_494e_b29c_65b732d3d21a),
        "{905E63B6-C1BF-494E-B29C-65B732D3D21A}",
    ),
    (
        GUID::from_u128(0x6365d5a7_0f0d_45e5_87f6_0da56b6a4f7d),
        "{6365D5A7-0F0D-45E5-87F6-0DA56B6A4F7D}",
    ),
    (
        GUID::from_u128(0xde974d24_d9c6_4d3e_bf91_f4455120b917),
        "{DE974D24-D9C6-4D3E-BF91-F4455120B917}",
    ),
    (
        GUID::from_u128(0x5cd7aee2_2219_4a67_b85d_6c9ce15660cb),
        "{5CD7AEE2-2219-4A67-B85D-6C9CE15660CB}",
    ),
];

#[derive(Debug, Clone)]
pub struct ShortcutInfo {
    pub display_name: Option<String>,
    pub target_exe_path: Option<String>,
    #[allow(dead_code)]
    pub shortcut_file_path: Option<String>,
}

pub struct AppResolverService {
    resolver: Option<IApplicationResolver>,
    known_folders: Vec<(String, String)>,
    shortcut_cache: HashMap<String, Option<ShortcutInfo>>,
}

impl AppResolverService {
    pub fn new() -> Self {
        let mut known_folders = Vec::new();
        for &(guid, token) in KNOWN_FOLDER_TOKENS {
            unsafe {
                if let Ok(pw) = SHGetKnownFolderPath(&guid, KNOWN_FOLDER_FLAG(0), None) {
                    if !pw.is_null() {
                        if let Ok(s) = pw.to_string() {
                            let trimmed = s.trim_end_matches('\\').to_string();
                            if !trimmed.is_empty() {
                                known_folders.push((token.to_string(), trimmed));
                            }
                        }
                        CoTaskMemFree(Some(pw.0 as *const c_void));
                    }
                }
            }
        }
        known_folders.sort_by(|a, b| b.1.len().cmp(&a.1.len()));

        let resolver = unsafe {
            CoCreateInstance::<_, IApplicationResolver>(
                &CLSID_APPLICATION_RESOLVER,
                None,
                CLSCTX_INPROC_SERVER,
            )
            .ok()
        };

        Self {
            resolver,
            known_folders,
            shortcut_cache: HashMap::new(),
        }
    }

    pub fn reset_cache(&mut self) {
        self.shortcut_cache.clear();
    }

    pub fn get_app_id_for_window(
        &self,
        hwnd: HWND,
        process_meta: Option<&ProcessMetadata>,
    ) -> Option<String> {
        if let Some(ref resolver) = self.resolver {
            unsafe {
                let mut p_app_id = PWSTR::null();
                let mut pin_prev = BOOL(0);
                let mut explicit = BOOL(0);
                let mut embedded = BOOL(0);
                let hr = resolver.GetAppIDForWindow(
                    hwnd,
                    &mut p_app_id,
                    &mut pin_prev,
                    &mut explicit,
                    &mut embedded,
                );
                if hr.is_ok() && !p_app_id.is_null() {
                    let s = p_app_id.to_string().ok();
                    CoTaskMemFree(Some(p_app_id.0 as *const c_void));
                    if let Some(val) = s {
                        if !val.trim().is_empty() {
                            return Some(val);
                        }
                    }
                }
            }
        }

        if let Some(prop_id) = get_window_property_app_id(hwnd) {
            return Some(prop_id);
        }
        if let Some(meta) = process_meta {
            if let Some(ref aumid) = meta.aumid {
                if !aumid.trim().is_empty() {
                    return Some(aumid.clone());
                }
            }
            if let Some(ref exe) = meta.exe_path {
                return Some(self.synthesize_implicit_app_id(exe));
            }
        }
        None
    }

    pub fn get_app_id_for_process(
        &self,
        pid: u32,
        process_meta: Option<&ProcessMetadata>,
    ) -> Option<String> {
        if let Some(ref resolver) = self.resolver {
            unsafe {
                let mut p_app_id = PWSTR::null();
                let mut pin_prev = BOOL(0);
                let mut explicit = BOOL(0);
                let mut embedded = BOOL(0);
                let hr = resolver.GetAppIDForProcess(
                    pid,
                    &mut p_app_id,
                    &mut pin_prev,
                    &mut explicit,
                    &mut embedded,
                );
                if hr.is_ok() && !p_app_id.is_null() {
                    let s = p_app_id.to_string().ok();
                    CoTaskMemFree(Some(p_app_id.0 as *const c_void));
                    if let Some(val) = s {
                        if !val.trim().is_empty() {
                            return Some(val);
                        }
                    }
                }
            }
        }
        if let Some(meta) = process_meta {
            if let Some(ref aumid) = meta.aumid {
                if !aumid.trim().is_empty() {
                    return Some(aumid.clone());
                }
            }
            if let Some(ref exe) = meta.exe_path {
                return Some(self.synthesize_implicit_app_id(exe));
            }
        }
        None
    }

    pub fn get_best_shortcut_for_app_id(&mut self, app_id: &str) -> Option<ShortcutInfo> {
        if app_id.trim().is_empty() {
            return None;
        }
        let key = app_id.to_ascii_lowercase();
        if let Some(cached) = self.shortcut_cache.get(&key) {
            return cached.clone();
        }

        let mut result: Option<ShortcutInfo> = None;
        if let Some(ref resolver) = self.resolver {
            unsafe {
                let wide = to_wide_null(app_id);
                let mut raw_item: *mut c_void = std::ptr::null_mut();
                if resolver
                    .GetBestShortcutForAppID(PCWSTR(wide.as_ptr()), &mut raw_item)
                    .is_ok()
                    && !raw_item.is_null()
                {
                    let item = IShellItem::from_raw(raw_item);
                    let display_name = get_shell_item_name(&item, SIGDN_NORMALDISPLAY);
                    let shortcut_file_path = get_shell_item_name(&item, SIGDN_FILESYSPATH);
                    let target_exe_path =
                        resolve_shell_item_target_exe(&item).map(|p| normalize_path(&p));
                    result = Some(ShortcutInfo {
                        display_name,
                        target_exe_path,
                        shortcut_file_path,
                    });
                }
            }
        }

        if self.shortcut_cache.len() > 256 {
            self.shortcut_cache.clear();
        }
        self.shortcut_cache.insert(key, result.clone());
        result
    }

    pub fn expand_app_id_to_exe_path(&self, app_id: &str) -> Option<String> {
        let lower = app_id.to_ascii_lowercase();
        for (token, folder) in &self.known_folders {
            let prefix = format!("{}\\", token.to_ascii_lowercase());
            if lower.starts_with(&prefix) {
                let expanded = format!("{}{}", folder, &app_id[token.len()..]);
                return Some(normalize_path(&expanded));
            }
        }
        let bytes = app_id.as_bytes();
        if bytes.len() >= 7
            && bytes[1] == b':'
            && bytes[2] == b'\\'
            && lower.ends_with(".exe")
        {
            return Some(normalize_path(app_id));
        }
        None
    }

    pub fn synthesize_implicit_app_id(&self, exe_path: &str) -> String {
        let lower_exe = exe_path.to_ascii_lowercase();
        for (token, folder) in &self.known_folders {
            let prefix = format!("{}\\", folder.to_ascii_lowercase());
            if lower_exe.starts_with(&prefix) {
                return format!("{}{}", token, &exe_path[folder.len()..]);
            }
        }
        exe_path.to_string()
    }
}

fn get_window_property_app_id(hwnd: HWND) -> Option<String> {
    unsafe {
        let store: IPropertyStore = SHGetPropertyStoreForWindow(hwnd).ok()?;
        let pv = store.GetValue(&PKEY_APP_USER_MODEL_ID).ok()?;
        let s = pv.to_string();
        if s.trim().is_empty() {
            None
        } else {
            Some(s)
        }
    }
}

unsafe fn get_shell_item_name(
    item: &IShellItem,
    sigdn: windows::Win32::UI::Shell::SIGDN,
) -> Option<String> {
    let pw = item.GetDisplayName(sigdn).ok()?;
    if pw.is_null() {
        return None;
    }
    let s = pw.to_string().ok();
    CoTaskMemFree(Some(pw.0 as *const c_void));
    s.filter(|v| !v.trim().is_empty())
}

unsafe fn resolve_shell_item_target_exe(item: &IShellItem) -> Option<String> {
    let link: IShellLinkW = item.BindToHandler(None, &BHID_SFUIObject).ok()?;
    let mut buf = [0u16; 1024];
    if link
        .GetPath(&mut buf, std::ptr::null_mut(), 0)
        .is_ok()
    {
        let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
        if end > 0 {
            return Some(String::from_utf16_lossy(&buf[..end]));
        }
    }
    None
}
