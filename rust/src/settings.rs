use serde::{Deserialize, Serialize};
use std::fs;
use std::path::PathBuf;
use windows::core::PCWSTR;
use windows::Win32::System::Registry::{
    RegCloseKey, RegDeleteValueW, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW, HKEY,
    HKEY_CURRENT_USER, KEY_READ, KEY_SET_VALUE, REG_SZ,
};

const RUN_SUBKEY: &str = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
const APP_VALUE_NAME: &str = "TaskbarVolumeControl";

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Settings {
    #[serde(rename = "VolumeStep", default = "default_volume_step")]
    pub volume_step: f32,
    #[serde(rename = "ThrottleMs", default)]
    pub throttle_ms: i32,
    #[serde(rename = "ShowDebugOutput", default)]
    pub show_debug_output: bool,
    #[serde(rename = "ShowOSD", default = "default_true")]
    pub show_osd: bool,
    #[serde(rename = "UnmuteOnScrollUp", default = "default_true")]
    pub unmute_on_scroll_up: bool,
    #[serde(rename = "ControlMasterOnEmptyTaskbar", default)]
    pub control_master_on_empty_taskbar: bool,
    #[serde(rename = "StartWithWindows", default)]
    pub start_with_windows: bool,
}

fn default_volume_step() -> f32 {
    0.02
}

fn default_true() -> bool {
    true
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            volume_step: 0.02,
            throttle_ms: 0,
            show_debug_output: false,
            show_osd: true,
            unmute_on_scroll_up: true,
            control_master_on_empty_taskbar: false,
            start_with_windows: false,
        }
    }
}

impl Settings {
    fn settings_path() -> Option<PathBuf> {
        let appdata = std::env::var_os("APPDATA")?;
        Some(
            PathBuf::from(appdata)
                .join("TaskbarVolumeControl")
                .join("settings.json"),
        )
    }

    pub fn load() -> Self {
        let mut settings = Self::settings_path()
            .and_then(|p| fs::read_to_string(p).ok())
            .and_then(|s| serde_json::from_str::<Settings>(&s).ok())
            .unwrap_or_default();

        settings.volume_step = settings.volume_step.clamp(0.01, 0.25);
        settings.start_with_windows = is_startup_enabled_in_registry();
        settings
    }

    pub fn save(&self) {
        if let Some(path) = Self::settings_path() {
            if let Some(parent) = path.parent() {
                let _ = fs::create_dir_all(parent);
            }
            if let Ok(json) = serde_json::to_string_pretty(self) {
                let _ = fs::write(path, json);
            }
        }
    }

    pub fn volume_step_percent(&self) -> i32 {
        (self.volume_step * 100.0).round() as i32
    }

    pub fn set_volume_step_percent(&mut self, percent: i32) {
        self.volume_step = (percent.clamp(1, 20) as f32) / 100.0;
    }

    pub fn set_startup_with_windows(&mut self, enable: bool) -> bool {
        if set_startup_in_registry(enable) {
            self.start_with_windows = enable;
            true
        } else {
            false
        }
    }
}

pub fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

pub fn is_startup_enabled_in_registry() -> bool {
    unsafe {
        let subkey = to_wide_null(RUN_SUBKEY);
        let value = to_wide_null(APP_VALUE_NAME);
        let mut hkey = HKEY::default();
        if RegOpenKeyExW(
            HKEY_CURRENT_USER,
            PCWSTR(subkey.as_ptr()),
            0,
            KEY_READ,
            &mut hkey,
        )
        .is_err()
        {
            return false;
        }
        let mut size: u32 = 0;
        let exists = RegQueryValueExW(
            hkey,
            PCWSTR(value.as_ptr()),
            None,
            None,
            None,
            Some(&mut size),
        )
        .is_ok()
            && size > 2;
        let _ = RegCloseKey(hkey);
        exists
    }
}

fn set_startup_in_registry(enable: bool) -> bool {
    unsafe {
        let subkey = to_wide_null(RUN_SUBKEY);
        let value = to_wide_null(APP_VALUE_NAME);
        let mut hkey = HKEY::default();
        if RegOpenKeyExW(
            HKEY_CURRENT_USER,
            PCWSTR(subkey.as_ptr()),
            0,
            KEY_SET_VALUE,
            &mut hkey,
        )
        .is_err()
        {
            return false;
        }
        let ok = if enable {
            if let Ok(exe) = std::env::current_exe() {
                let cmd = format!("\"{}\"", exe.display());
                let wide = to_wide_null(&cmd);
                let bytes = std::slice::from_raw_parts(
                    wide.as_ptr() as *const u8,
                    wide.len() * std::mem::size_of::<u16>(),
                );
                RegSetValueExW(hkey, PCWSTR(value.as_ptr()), 0, REG_SZ, Some(bytes)).is_ok()
            } else {
                false
            }
        } else {
            let _ = RegDeleteValueW(hkey, PCWSTR(value.as_ptr()));
            true
        };
        let _ = RegCloseKey(hkey);
        ok
    }
}
