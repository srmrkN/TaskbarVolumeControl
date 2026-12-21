#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod app_resolver;
mod audio_engine;
mod coordinator;
mod mouse_hook;
mod osd;
mod process_inspector;
mod settings;
mod taskbar_detector;

use std::collections::{HashMap, HashSet};
use std::sync::Arc;
use std::time::Instant;
use windows::core::PCWSTR;
use windows::Win32::Foundation::{
    CloseHandle, GetLastError, BOOL, ERROR_ALREADY_EXISTS, HINSTANCE, HWND, LPARAM, LRESULT,
    POINT, RECT, WPARAM,
};
use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_MULTITHREADED};
use windows::Win32::System::Console::{AllocConsole, AttachConsole, FreeConsole, ATTACH_PARENT_PROCESS};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::System::Threading::CreateMutexW;
use windows::Win32::UI::HiDpi::{
    SetProcessDpiAwarenessContext, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2,
};
use windows::Win32::UI::Shell::{
    Shell_NotifyIconW, NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NOTIFYICONDATAW,
};
use windows::Win32::UI::WindowsAndMessaging::{
    AppendMenuW, CreatePopupMenu, CreateWindowExW, DefWindowProcW, DestroyMenu, DestroyWindow,
    DispatchMessageW, EnumWindows, GetCursorPos, GetMessageW, GetWindowLongPtrW, GetWindowRect,
    LoadIconW, MessageBoxW, PostMessageW, PostQuitMessage, RegisterClassW, RegisterWindowMessageW,
    SetForegroundWindow, SetWindowLongPtrW, TrackPopupMenuEx, TranslateMessage, IDI_APPLICATION,
    MB_ICONINFORMATION, MB_OK, MF_CHECKED, MF_POPUP, MF_SEPARATOR, MF_STRING, MF_UNCHECKED, MSG,
    TPM_BOTTOMALIGN, TPM_LEFTALIGN, TPM_RETURNCMD, WM_APP, WM_LBUTTONDBLCLK, WM_RBUTTONUP,
    WNDCLASSW,
};

use crate::app_resolver::AppResolverService;
use crate::audio_engine::{AudioSessionEngine, VolumeAdjustmentResult};
use crate::coordinator::CoordinatorHandle;
use crate::mouse_hook::MouseHook;
use crate::osd::VolumeOsd;
use crate::process_inspector::ProcessInspector;
use crate::settings::{to_wide_null, Settings};
use crate::taskbar_detector::{get_window_class_name, TaskbarDetector, TaskbarHitKind};

const SINGLE_INSTANCE_MUTEX: &str = "Local\\TaskbarVolumeControl_SingleInstance_v2";
const WM_TRAY_ICON: u32 = WM_APP + 1;
const WM_SHOW_OSD: u32 = WM_APP + 2;

const ID_STEP_BASE: u32 = 1000;
const STEP_OPTIONS: &[i32] = &[1, 2, 3, 5, 10, 15, 20];
const ID_TOGGLE_OSD: u32 = 2001;
const ID_TOGGLE_UNMUTE: u32 = 2002;
const ID_TOGGLE_MASTER_EMPTY: u32 = 2003;
const ID_TOGGLE_STARTUP: u32 = 2004;
const ID_TOGGLE_DEBUG: u32 = 2005;
const ID_ABOUT: u32 = 2006;
const ID_EXIT: u32 = 2007;

struct OsdPayload {
    result: VolumeAdjustmentResult,
    cursor: POINT,
}

struct AppUiState {
    settings: Settings,
    coordinator: Arc<CoordinatorHandle>,
    osd: Option<VolumeOsd>,
    taskbar_created_msg: u32,
    nid: NOTIFYICONDATAW,
}

fn main() {
    unsafe {
        let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }

    let args: Vec<String> = std::env::args().collect();
    if args.len() > 1
        && (args[1].eq_ignore_ascii_case("--self-test")
            || args[1].eq_ignore_ascii_case("--diagnose"))
    {
        run_self_test();
        return;
    }

    // Single-instance mutex (shared name with .NET version so both cannot run at once)
    let mutex_name = to_wide_null(SINGLE_INSTANCE_MUTEX);
    let h_mutex = unsafe { CreateMutexW(None, true, PCWSTR(mutex_name.as_ptr())).ok() };
    if let Some(m) = h_mutex {
        if unsafe { GetLastError() } == ERROR_ALREADY_EXISTS {
            unsafe {
                let _ = CloseHandle(m);
            }
            return;
        }
    }

    let settings = Settings::load();
    if settings.show_debug_output {
        enable_debug_console(&settings);
    }

    unsafe {
        let hinst: HINSTANCE = GetModuleHandleW(None).unwrap().into();
        let cls_name = to_wide_null("TVC_NativeTrayWindow");
        let wc = WNDCLASSW {
            lpfnWndProc: Some(tray_wnd_proc),
            hInstance: hinst,
            lpszClassName: PCWSTR(cls_name.as_ptr()),
            ..Default::default()
        };
        RegisterClassW(&wc);

        let hwnd = CreateWindowExW(
            Default::default(),
            PCWSTR(cls_name.as_ptr()),
            PCWSTR::null(),
            Default::default(),
            0,
            0,
            0,
            0,
            HWND::default(),
            None,
            hinst,
            None,
        )
        .expect("failed to create tray window");

        let hwnd_raw = hwnd.0 as isize;
        let coordinator = Arc::new(CoordinatorHandle::start(
            settings.clone(),
            move |result, cursor| {
                let payload = Box::into_raw(Box::new(OsdPayload { result, cursor }));
                let target = HWND(hwnd_raw as *mut _);
                if PostMessageW(target, WM_SHOW_OSD, WPARAM(0), LPARAM(payload as isize)).is_err() {
                    let _ = Box::from_raw(payload);
                }
            },
        ));

        let _mouse_hook = MouseHook::install(Arc::clone(&coordinator));

        let tray_icon = LoadIconW(hinst, PCWSTR(1 as *const u16))
            .or_else(|_| LoadIconW(None, IDI_APPLICATION))
            .unwrap_or_default();

        let mut nid = NOTIFYICONDATAW {
            cbSize: std::mem::size_of::<NOTIFYICONDATAW>() as u32,
            hWnd: hwnd,
            uID: 1,
            uFlags: NIF_ICON | NIF_MESSAGE | NIF_TIP,
            uCallbackMessage: WM_TRAY_ICON,
            hIcon: tray_icon,
            ..Default::default()
        };
        let tip = "Taskbar Volume Control (Native Rust)";
        for (dst, src) in nid.szTip.iter_mut().zip(tip.encode_utf16()) {
            *dst = src;
        }
        let _ = Shell_NotifyIconW(NIM_ADD, &nid);

        let taskbar_msg_name = to_wide_null("TaskbarCreated");
        let taskbar_created_msg = RegisterWindowMessageW(PCWSTR(taskbar_msg_name.as_ptr()));

        let mut ui_state = Box::new(AppUiState {
            settings,
            coordinator: Arc::clone(&coordinator),
            osd: VolumeOsd::new(),
            taskbar_created_msg,
            nid,
        });

        SetWindowLongPtrW(
            hwnd,
            windows::Win32::UI::WindowsAndMessaging::GWLP_USERDATA,
            (&mut *ui_state as *mut AppUiState) as isize,
        );

        let mut msg = MSG::default();
        while GetMessageW(&mut msg, HWND::default(), 0, 0).as_bool() {
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }

        let _ = Shell_NotifyIconW(NIM_DELETE, &ui_state.nid);
        SetWindowLongPtrW(
            hwnd,
            windows::Win32::UI::WindowsAndMessaging::GWLP_USERDATA,
            0,
        );
        let _ = DestroyWindow(hwnd);
        drop(_mouse_hook);
        drop(ui_state);
        drop(coordinator);
    }

    if let Some(m) = h_mutex {
        unsafe {
            let _ = CloseHandle(m);
        }
    }
}

unsafe extern "system" fn tray_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    let ptr =
        GetWindowLongPtrW(hwnd, windows::Win32::UI::WindowsAndMessaging::GWLP_USERDATA) as *mut AppUiState;
    if ptr.is_null() {
        return DefWindowProcW(hwnd, msg, wparam, lparam);
    }
    let state = &mut *ptr;

    if state.taskbar_created_msg != 0 && msg == state.taskbar_created_msg {
        let _ = Shell_NotifyIconW(NIM_ADD, &state.nid);
        state.coordinator.notify_taskbar_recreated();
        return LRESULT(0);
    }

    match msg {
        WM_SHOW_OSD => {
            if lparam.0 != 0 {
                let payload = Box::from_raw(lparam.0 as *mut OsdPayload);
                if state.settings.show_osd {
                    if let Some(ref mut osd) = state.osd {
                        osd.show_volume(&payload.result, payload.cursor);
                    }
                }
            }
            LRESULT(0)
        }
        WM_TRAY_ICON => {
            let evt = lparam.0 as u32;
            if evt == WM_RBUTTONUP || evt == WM_LBUTTONDBLCLK {
                show_tray_menu(hwnd, state);
            }
            LRESULT(0)
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

unsafe fn show_tray_menu(hwnd: HWND, state: &mut AppUiState) {
    let Ok(menu) = CreatePopupMenu() else { return };
    let Ok(step_menu) = CreatePopupMenu() else {
        let _ = DestroyMenu(menu);
        return;
    };

    let current_step = state.settings.volume_step_percent();
    for (idx, &step) in STEP_OPTIONS.iter().enumerate() {
        let label = to_wide_null(&format!("{}%", step));
        let flags = MF_STRING | if current_step == step { MF_CHECKED } else { MF_UNCHECKED };
        let _ = AppendMenuW(
            step_menu,
            flags,
            (ID_STEP_BASE + idx as u32) as usize,
            PCWSTR(label.as_ptr()),
        );
    }

    let step_title = to_wide_null("Volume Step");
    let _ = AppendMenuW(menu, MF_POPUP, step_menu.0 as usize, PCWSTR(step_title.as_ptr()));
    let _ = AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null());

    append_toggle(menu, ID_TOGGLE_OSD, "Show Volume Overlay (OSD)", state.settings.show_osd);
    append_toggle(
        menu,
        ID_TOGGLE_UNMUTE,
        "Unmute When Scrolling Up",
        state.settings.unmute_on_scroll_up,
    );
    append_toggle(
        menu,
        ID_TOGGLE_MASTER_EMPTY,
        "Scroll Empty Taskbar / Tray = Master Volume",
        state.settings.control_master_on_empty_taskbar,
    );
    let _ = AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null());

    append_toggle(
        menu,
        ID_TOGGLE_STARTUP,
        "Start With Windows",
        state.settings.start_with_windows,
    );
    append_toggle(
        menu,
        ID_TOGGLE_DEBUG,
        "Show Debug Console",
        state.settings.show_debug_output,
    );
    let _ = AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null());

    let about_lbl = to_wide_null("About");
    let _ = AppendMenuW(menu, MF_STRING, ID_ABOUT as usize, PCWSTR(about_lbl.as_ptr()));
    let exit_lbl = to_wide_null("Exit");
    let _ = AppendMenuW(menu, MF_STRING, ID_EXIT as usize, PCWSTR(exit_lbl.as_ptr()));

    let mut pt = POINT::default();
    let _ = GetCursorPos(&mut pt);
    let _ = SetForegroundWindow(hwnd);

    let cmd = TrackPopupMenuEx(
        menu,
        (TPM_LEFTALIGN | TPM_BOTTOMALIGN | TPM_RETURNCMD).0,
        pt.x,
        pt.y,
        hwnd,
        None,
    )
    .0 as u32;

    let _ = DestroyMenu(menu);

    if cmd >= ID_STEP_BASE && cmd < ID_STEP_BASE + STEP_OPTIONS.len() as u32 {
        let step = STEP_OPTIONS[(cmd - ID_STEP_BASE) as usize];
        state.settings.set_volume_step_percent(step);
        state.settings.save();
        state.coordinator.update_settings(state.settings.clone());
    } else {
        match cmd {
            ID_TOGGLE_OSD => {
                state.settings.show_osd = !state.settings.show_osd;
                state.settings.save();
                state.coordinator.update_settings(state.settings.clone());
            }
            ID_TOGGLE_UNMUTE => {
                state.settings.unmute_on_scroll_up = !state.settings.unmute_on_scroll_up;
                state.settings.save();
                state.coordinator.update_settings(state.settings.clone());
            }
            ID_TOGGLE_MASTER_EMPTY => {
                state.settings.control_master_on_empty_taskbar =
                    !state.settings.control_master_on_empty_taskbar;
                state.settings.save();
                state.coordinator.update_settings(state.settings.clone());
            }
            ID_TOGGLE_STARTUP => {
                let target = !state.settings.start_with_windows;
                if state.settings.set_startup_with_windows(target) {
                    state.settings.save();
                }
            }
            ID_TOGGLE_DEBUG => {
                state.settings.show_debug_output = !state.settings.show_debug_output;
                state.settings.save();
                state.coordinator.update_settings(state.settings.clone());
                if state.settings.show_debug_output {
                    enable_debug_console(&state.settings);
                } else {
                    let _ = FreeConsole();
                }
            }
            ID_ABOUT => {
                let body = format!(
                    "Taskbar Volume Control v2.0 (Native Rust)\n\n\
                     Adjust per-application volume by scrolling over any taskbar button or hover preview.\n\
                     Uses native Windows UI Automation (CUIAutomation8), Shell Application Resolver, and multi-device WASAPI.\n\n\
                     Current settings:\n\
                     - Volume step: {}%\n\
                     - Unmute on scroll up: {}\n\
                     - Empty taskbar master volume: {}\n\
                     - Start with Windows: {}",
                    state.settings.volume_step_percent(),
                    if state.settings.unmute_on_scroll_up { "On" } else { "Off" },
                    if state.settings.control_master_on_empty_taskbar { "On" } else { "Off" },
                    if state.settings.start_with_windows { "On" } else { "Off" },
                );
                let title = to_wide_null("About Taskbar Volume Control");
                let text = to_wide_null(&body);
                MessageBoxW(
                    hwnd,
                    PCWSTR(text.as_ptr()),
                    PCWSTR(title.as_ptr()),
                    MB_OK | MB_ICONINFORMATION,
                );
            }
            ID_EXIT => {
                PostQuitMessage(0);
            }
            _ => {}
        }
    }
}

unsafe fn append_toggle(
    menu: windows::Win32::UI::WindowsAndMessaging::HMENU,
    id: u32,
    text: &str,
    checked: bool,
) {
    let wide = to_wide_null(text);
    let flags = MF_STRING | if checked { MF_CHECKED } else { MF_UNCHECKED };
    let _ = AppendMenuW(menu, flags, id as usize, PCWSTR(wide.as_ptr()));
}

fn enable_debug_console(settings: &Settings) {
    unsafe {
        let _ = AllocConsole();
    }
    println!("=== Taskbar Volume Control v2.0 (Native Rust Engine) ===");
    println!("Volume step: {}%", settings.volume_step_percent());
    println!(
        "Empty taskbar master volume: {}",
        settings.control_master_on_empty_taskbar
    );
    println!("Hover any taskbar icon or thumbnail preview and scroll the wheel...\n");
}

fn run_self_test() {
    unsafe {
        let _ = AttachConsole(ATTACH_PARENT_PROCESS);
        let _ = CoInitializeEx(None, COINIT_MULTITHREADED);
    }

    println!("=== TaskbarVolumeControl v2.0 Self-Test (Native Rust / MTA) ===");

    let mut app_resolver = AppResolverService::new();
    let mut detector = TaskbarDetector::new();
    let mut audio = AudioSessionEngine::new();
    let inspector = ProcessInspector::new();
    let parent_map = inspector.capture_parent_pid_map();
    let mut proc_cache = HashMap::with_capacity(128);

    let sessions = audio.describe_all_active_sessions(&inspector, &parent_map, &mut proc_cache);
    println!(
        "\nActive WASAPI render sessions across ALL devices ({}):",
        sessions.len()
    );
    for line in &sessions {
        println!("  - {}", line);
    }

    let mut taskbar_hwnds: Vec<(HWND, String)> = Vec::new();
    unsafe extern "system" fn enum_tb(h: HWND, lparam: LPARAM) -> BOOL {
        let list = &mut *(lparam.0 as *mut Vec<(HWND, String)>);
        let cls = get_window_class_name(h);
        if cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" {
            list.push((h, cls));
        }
        BOOL(1)
    }
    unsafe {
        let _ = EnumWindows(Some(enum_tb), LPARAM(&mut taskbar_hwnds as *mut _ as isize));
    }

    println!("\nFound {} taskbar window(s):", taskbar_hwnds.len());
    for (hwnd, cls) in taskbar_hwnds {
        let mut rect = RECT::default();
        if unsafe { GetWindowRect(hwnd, &mut rect) }.is_err() {
            continue;
        }
        println!(
            "  [{}] Rect=({},{})-({},{})",
            cls, rect.left, rect.top, rect.right, rect.bottom
        );

        let mid_y = (rect.top + rect.bottom) / 2;
        let mut seen: HashSet<String> = HashSet::new();
        let mut x = rect.left + 12;
        while x < rect.right - 12 {
            let t0 = Instant::now();
            let hit = detector.hit_test(POINT { x, y: mid_y });
            let ms = t0.elapsed().as_millis();
            x += 24;

            if hit.kind != TaskbarHitKind::AppButton {
                continue;
            }
            let key = format!(
                "{:?}|{:?}|{}",
                hit.app_id, hit.button_name, hit.bounds.left
            );
            if !seen.insert(key) {
                continue;
            }

            if let Some(identity) = detector.resolve_target_identity(
                &hit,
                &mut app_resolver,
                &inspector,
                &parent_map,
                &mut proc_cache,
            ) {
                let (cnt, tier, dev, vol, _mute) = audio.diagnose_target_match(
                    &identity,
                    &app_resolver,
                    &inspector,
                    &parent_map,
                    &mut proc_cache,
                );
                let audio_text = if cnt > 0 {
                    format!(
                        "AUDIO MATCH [{}]: {} sess, {}% on '{}'",
                        tier,
                        cnt,
                        (vol.unwrap_or(0.0) * 100.0).round() as i32,
                        dev.as_deref().unwrap_or("Unknown")
                    )
                } else {
                    "no active audio".to_string()
                };
                println!(
                    "    Button '{}' ({}, {}ms)\n      AppId={:?} Rect=({},{},{}x{})\n      Resolve={} PIDs={:?} -> {}",
                    identity.display_name,
                    hit.source,
                    ms,
                    hit.app_id,
                    hit.bounds.left,
                    hit.bounds.top,
                    hit.bounds.right - hit.bounds.left,
                    hit.bounds.bottom - hit.bounds.top,
                    identity.resolution_method,
                    identity.window_pids,
                    audio_text
                );
            } else {
                println!(
                    "    Button UNRESOLVED Name={:?} AppId={:?} ({}ms)",
                    hit.button_name, hit.app_id, ms
                );
            }
        }
    }

    println!("\n=== Self-Test Complete ===");

    unsafe {
        CoUninitialize();
    }
}
