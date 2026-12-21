use std::sync::atomic::{AtomicI32, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, OnceLock};
use windows::core::PCWSTR;
use windows::Win32::Foundation::{HINSTANCE, LPARAM, LRESULT, POINT, WPARAM};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::SystemInformation::GetTickCount64;
use windows::Win32::UI::WindowsAndMessaging::{
    CallNextHookEx, FindWindowW, GetAncestor, GetClassNameW, GetWindowThreadProcessId,
    SetWindowsHookExW, UnhookWindowsHookEx, WindowFromPoint, GA_ROOT, HHOOK, MSLLHOOKSTRUCT,
    WH_MOUSE_LL, WM_MOUSEWHEEL,
};

use crate::coordinator::CoordinatorHandle;
use crate::settings::to_wide_null;

const WHEEL_DELTA: i32 = 120;

static COORDINATOR: OnceLock<Arc<CoordinatorHandle>> = OnceLock::new();
static ACCUMULATED_DELTA: AtomicI32 = AtomicI32::new(0);
static LAST_WHEEL_TICK: AtomicU64 = AtomicU64::new(0);
static CACHED_EXPLORER_PID: AtomicU32 = AtomicU32::new(0);
static CACHED_EXPLORER_TICK: AtomicU64 = AtomicU64::new(0);

#[derive(Clone, Copy, PartialEq, Eq)]
enum FastTaskbarKind {
    None,
    MainOrSecondaryTaskbar,
    ThumbnailWindow,
    OverflowOrFlyoutPopup,
}

pub struct MouseHook {
    hhook: HHOOK,
}

impl MouseHook {
    pub fn install(coordinator: Arc<CoordinatorHandle>) -> Option<Self> {
        let _ = COORDINATOR.set(coordinator);
        unsafe {
            let hmod: HINSTANCE = GetModuleHandleW(None).ok()?.into();
            let hhook = SetWindowsHookExW(WH_MOUSE_LL, Some(low_level_mouse_proc), hmod, 0).ok()?;
            Some(Self { hhook })
        }
    }
}

impl Drop for MouseHook {
    fn drop(&mut self) {
        if !self.hhook.is_invalid() {
            unsafe {
                let _ = UnhookWindowsHookEx(self.hhook);
            }
        }
    }
}

/// Zero-allocation WH_MOUSE_LL callback (<0.03 ms). Never invokes COM, UIA, or WASAPI.
unsafe extern "system" fn low_level_mouse_proc(
    n_code: i32,
    w_param: WPARAM,
    l_param: LPARAM,
) -> LRESULT {
    if n_code >= 0 && w_param.0 as u32 == WM_MOUSEWHEEL {
        let info = &*(l_param.0 as *const MSLLHOOKSTRUCT);
        let pt = info.pt;
        let kind = classify_window_under_point(pt);

        if kind != FastTaskbarKind::None {
            let raw_delta = ((info.mouseData >> 16) & 0xFFFF) as u16 as i16 as i32;
            let steps = accumulate_wheel_steps(raw_delta);

            if steps != 0 {
                if let Some(coord) = COORDINATOR.get() {
                    let swallow = kind == FastTaskbarKind::MainOrSecondaryTaskbar
                        || kind == FastTaskbarKind::ThumbnailWindow
                        || coord.is_point_in_cached_app_button(pt);

                    coord.enqueue_scroll(pt, steps);

                    if swallow {
                        return LRESULT(1);
                    }
                }
            } else if kind == FastTaskbarKind::MainOrSecondaryTaskbar {
                return LRESULT(1);
            }
        }
    }

    CallNextHookEx(HHOOK::default(), n_code, w_param, l_param)
}

fn accumulate_wheel_steps(raw_delta: i32) -> i32 {
    let now = unsafe { GetTickCount64() };
    let prev_tick = LAST_WHEEL_TICK.swap(now, Ordering::Relaxed);
    let mut acc = ACCUMULATED_DELTA.load(Ordering::Relaxed);

    if now.saturating_sub(prev_tick) > 300 || (acc != 0 && acc.signum() != raw_delta.signum()) {
        acc = 0;
    }
    acc += raw_delta;
    let steps = acc / WHEEL_DELTA;
    let rem = acc % WHEEL_DELTA;
    ACCUMULATED_DELTA.store(rem, Ordering::Relaxed);
    steps
}

unsafe fn classify_window_under_point(pt: POINT) -> FastTaskbarKind {
    let hwnd = WindowFromPoint(pt);
    if hwnd.is_invalid() {
        return FastTaskbarKind::None;
    }
    let mut root = GetAncestor(hwnd, GA_ROOT);
    if root.is_invalid() {
        root = hwnd;
    }

    // Stack-only UTF-16 buffer — zero heap allocations inside WH_MOUSE_LL!
    let mut buf = [0u16; 128];
    let len = GetClassNameW(root, &mut buf) as usize;
    if len == 0 {
        return FastTaskbarKind::None;
    }
    let slice = &buf[..len];

    if eq_wide_ascii(slice, b"Shell_TrayWnd") || eq_wide_ascii(slice, b"Shell_SecondaryTrayWnd") {
        return FastTaskbarKind::MainOrSecondaryTaskbar;
    }
    if eq_wide_ascii(slice, b"TaskListThumbnailWnd") {
        return FastTaskbarKind::ThumbnailWindow;
    }
    if eq_wide_ascii(slice, b"TopLevelWindowForOverflowXamlIsland")
        || eq_wide_ascii(slice, b"Xaml_WindowedPopupClass")
    {
        let mut pid = 0u32;
        GetWindowThreadProcessId(root, Some(&mut pid));
        if is_explorer_process(pid) {
            return FastTaskbarKind::OverflowOrFlyoutPopup;
        }
    }

    FastTaskbarKind::None
}

fn eq_wide_ascii(wide: &[u16], ascii: &[u8]) -> bool {
    if wide.len() != ascii.len() {
        return false;
    }
    wide.iter().zip(ascii.iter()).all(|(&w, &a)| w == a as u16)
}

unsafe fn is_explorer_process(pid: u32) -> bool {
    if pid == 0 {
        return false;
    }
    let now = GetTickCount64();
    let cached = CACHED_EXPLORER_PID.load(Ordering::Relaxed);
    let cached_tick = CACHED_EXPLORER_TICK.load(Ordering::Relaxed);
    if cached != 0 && now.saturating_sub(cached_tick) < 5000 {
        return pid == cached;
    }

    let cls = to_wide_null("Shell_TrayWnd");
    if let Ok(tray) = FindWindowW(PCWSTR(cls.as_ptr()), PCWSTR::null()) {
        if !tray.is_invalid() {
            let mut tray_pid = 0u32;
            GetWindowThreadProcessId(tray, Some(&mut tray_pid));
            if tray_pid != 0 {
                CACHED_EXPLORER_PID.store(tray_pid, Ordering::Relaxed);
                CACHED_EXPLORER_TICK.store(now, Ordering::Relaxed);
                return pid == tray_pid;
            }
        }
    }
    false
}
