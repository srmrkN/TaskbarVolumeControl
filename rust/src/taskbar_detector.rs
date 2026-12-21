use std::collections::{HashMap, HashSet};
use std::path::Path;
use windows::core::Interface;
use windows::Win32::Foundation::{BOOL, HWND, LPARAM, POINT, RECT};
use windows::Win32::Graphics::Dwm::{DwmGetWindowAttribute, DWMWA_CLOAKED};
use windows::Win32::Graphics::Gdi::{
    MonitorFromPoint, MonitorFromWindow, HMONITOR, MONITOR_DEFAULTTONEAREST,
};
use windows::Win32::System::Com::{CoCreateInstance, CLSCTX_INPROC_SERVER};
use windows::Win32::UI::Accessibility::{
    AutomationElementMode_Full, CUIAutomation8, IUIAutomation, IUIAutomation2,
    IUIAutomationCacheRequest, IUIAutomationElement, IUIAutomationTreeWalker, TreeScope_Element,
    UIA_AutomationIdPropertyId, UIA_BoundingRectanglePropertyId, UIA_ButtonControlTypeId,
    UIA_ClassNamePropertyId, UIA_ControlTypePropertyId, UIA_LegacyIAccessibleNamePropertyId,
    UIA_ListItemControlTypeId, UIA_MenuItemControlTypeId, UIA_NamePropertyId,
};
use windows::Win32::UI::Shell::{IVirtualDesktopManager, VirtualDesktopManager};
use windows::Win32::UI::WindowsAndMessaging::{
    EnumChildWindows, EnumWindows, GetClassNameW, GetWindow, GetWindowLongW, GetWindowTextLengthW,
    GetWindowTextW, GetWindowThreadProcessId, IsWindowVisible, GWL_EXSTYLE, GW_OWNER,
    WS_EX_APPWINDOW, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW,
};

use crate::app_resolver::AppResolverService;
use crate::process_inspector::{
    extract_pfn_from_aumid, get_friendly_display_name, ProcessInspector, ProcessMetadata,
};

const APPID_PREFIX: &str = "Appid: ";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TaskbarHitKind {
    None,
    AppButton,
    ThumbnailPreview,
    EmptyTaskbar,
    SystemTray,
    SystemButton,
}

#[derive(Debug, Clone)]
pub struct TaskbarHitResult {
    pub kind: TaskbarHitKind,
    pub app_id: Option<String>,
    pub button_name: Option<String>,
    pub class_name: Option<String>,
    pub bounds: RECT,
    pub cursor_point: POINT,
    pub source: &'static str,
}

#[derive(Debug, Clone)]
pub struct TargetAppIdentity {
    pub app_id: Option<String>,
    pub display_name: String,
    pub window_pids: HashSet<u32>,
    pub same_exe_root_pids: HashSet<u32>,
    pub package_family_names: HashSet<String>,
    pub aumids: HashSet<String>,
    pub exe_paths: HashSet<String>,
    pub primary_exe_path: Option<String>,
    pub resolution_method: &'static str,
}

struct CachedUiaNode {
    automation_id: String,
    name: String,
    legacy_name: String,
    class_name: String,
    control_type: i32,
    bounds: RECT,
}

struct TaskbarWindowEntry {
    title: String,
    app_id: Option<String>,
    real_process: ProcessMetadata,
    is_cloaked: bool,
    is_on_current_desktop: bool,
    monitor: HMONITOR,
}

pub struct TaskbarDetector {
    uia: Option<IUIAutomation>,
    walker: Option<IUIAutomationTreeWalker>,
    cache_request: Option<IUIAutomationCacheRequest>,
    vdm: Option<IVirtualDesktopManager>,
}

impl TaskbarDetector {
    pub fn new() -> Self {
        let mut detector = Self {
            uia: None,
            walker: None,
            cache_request: None,
            vdm: unsafe {
                CoCreateInstance(&VirtualDesktopManager, None, CLSCTX_INPROC_SERVER).ok()
            },
        };
        detector.init_uia();
        detector
    }

    pub fn on_taskbar_recreated(&mut self) {
        self.init_uia();
    }

    fn init_uia(&mut self) {
        self.cache_request = None;
        self.walker = None;
        self.uia = None;

        unsafe {
            let Ok(uia) =
                CoCreateInstance::<_, IUIAutomation>(&CUIAutomation8, None, CLSCTX_INPROC_SERVER)
            else {
                return;
            };

            if let Ok(uia2) = uia.cast::<IUIAutomation2>() {
                let _ = uia2.SetConnectionTimeout(500);
                let _ = uia2.SetTransactionTimeout(800);
            }

            let Ok(walker) = uia.ControlViewWalker() else {
                return;
            };

            let Ok(req) = uia.CreateCacheRequest() else {
                return;
            };

            let _ = req.SetTreeScope(TreeScope_Element);
            let _ = req.SetAutomationElementMode(AutomationElementMode_Full);
            let _ = req.AddProperty(UIA_AutomationIdPropertyId);
            let _ = req.AddProperty(UIA_NamePropertyId);
            let _ = req.AddProperty(UIA_ClassNamePropertyId);
            let _ = req.AddProperty(UIA_ControlTypePropertyId);
            let _ = req.AddProperty(UIA_BoundingRectanglePropertyId);
            let _ = req.AddProperty(UIA_LegacyIAccessibleNamePropertyId);

            self.uia = Some(uia);
            self.walker = Some(walker);
            self.cache_request = Some(req);
        }
    }

    pub fn hit_test(&mut self, pt: POINT) -> TaskbarHitResult {
        if self.uia.is_none() || self.walker.is_none() || self.cache_request.is_none() {
            self.init_uia();
        }
        let (Some(ref uia), Some(ref walker), Some(ref req)) =
            (&self.uia, &self.walker, &self.cache_request)
        else {
            return empty_hit(pt);
        };

        let first_el = unsafe { uia.ElementFromPointBuildCache(pt, req) };
        let Ok(mut current) = first_el else {
            self.init_uia();
            return empty_hit(pt);
        };

        let mut candidate_classic_btn: Option<CachedUiaNode> = None;
        let mut first_node: Option<CachedUiaNode> = None;
        let mut saw_system_tray = false;
        let mut saw_system_btn = false;
        let mut saw_taskbar_container = false;

        for _ in 0..10 {
            let node = read_cached_node(&current);
            if first_node.is_none() {
                first_node = Some(CachedUiaNode {
                    automation_id: node.automation_id.clone(),
                    name: node.name.clone(),
                    legacy_name: node.legacy_name.clone(),
                    class_name: node.class_name.clone(),
                    control_type: node.control_type,
                    bounds: node.bounds,
                });
            }

            // 1. Windows 11 App Button (primary, secondary, overflow)
            if let Some(rest) = node.automation_id.strip_prefix(APPID_PREFIX) {
                let app_id = rest.trim();
                if !app_id.is_empty() {
                    return TaskbarHitResult {
                        kind: TaskbarHitKind::AppButton,
                        app_id: Some(app_id.to_string()),
                        button_name: choose_best_name(&node),
                        class_name: Some(node.class_name),
                        bounds: node.bounds,
                        cursor_point: pt,
                        source: "Win11-UIA-AppId",
                    };
                }
            }

            // 2. Windows 11 Hover Thumbnail Preview
            if node
                .class_name
                .eq_ignore_ascii_case("Taskbar.TaskItemThumbnailView")
            {
                return TaskbarHitResult {
                    kind: TaskbarHitKind::ThumbnailPreview,
                    app_id: None,
                    button_name: choose_best_name(&node),
                    class_name: Some(node.class_name),
                    bounds: node.bounds,
                    cursor_point: pt,
                    source: "Win11-UIA-Thumbnail",
                };
            }

            // 3. Windows 11 TaskListButton without prefix
            if node
                .class_name
                .eq_ignore_ascii_case("Taskbar.TaskListButton")
            {
                return TaskbarHitResult {
                    kind: TaskbarHitKind::AppButton,
                    app_id: strip_appid_prefix(&node.automation_id),
                    button_name: choose_best_name(&node),
                    class_name: Some(node.class_name),
                    bounds: node.bounds,
                    cursor_point: pt,
                    source: "Win11-UIA-TaskListButton",
                };
            }

            if candidate_classic_btn.is_none()
                && (node.control_type == UIA_ButtonControlTypeId.0
                    || node.control_type == UIA_ListItemControlTypeId.0
                    || node.control_type == UIA_MenuItemControlTypeId.0)
            {
                candidate_classic_btn = Some(CachedUiaNode {
                    automation_id: node.automation_id.clone(),
                    name: node.name.clone(),
                    legacy_name: node.legacy_name.clone(),
                    class_name: node.class_name.clone(),
                    control_type: node.control_type,
                    bounds: node.bounds,
                });
            }

            // 4. Classic Windows 10 / ExplorerPatcher / StartAllBack TaskList
            if node.class_name.eq_ignore_ascii_case("MSTaskListWClass")
                || node.class_name.eq_ignore_ascii_case("MSTaskSwWClass")
            {
                saw_taskbar_container = true;
                if let Some(ref btn) = candidate_classic_btn {
                    if let Some(btn_name) = choose_best_name(btn) {
                        return TaskbarHitResult {
                            kind: TaskbarHitKind::AppButton,
                            app_id: strip_appid_prefix(&btn.automation_id),
                            button_name: Some(btn_name),
                            class_name: Some(btn.class_name.clone()),
                            bounds: btn.bounds,
                            cursor_point: pt,
                            source: "Win10-UIA-MSTaskList",
                        };
                    }
                }
                break;
            }

            // 5. Classic Hover Thumbnail Window
            if node.class_name.eq_ignore_ascii_case("TaskListThumbnailWnd") {
                if let Some(ref btn) = candidate_classic_btn {
                    if let Some(btn_name) = choose_best_name(btn) {
                        return TaskbarHitResult {
                            kind: TaskbarHitKind::ThumbnailPreview,
                            app_id: None,
                            button_name: Some(btn_name),
                            class_name: Some(btn.class_name.clone()),
                            bounds: btn.bounds,
                            cursor_point: pt,
                            source: "Win10-UIA-Thumbnail",
                        };
                    }
                }
                break;
            }

            if is_system_tray_node(&node) {
                saw_system_tray = true;
            }
            if is_system_taskbar_button(&node) {
                saw_system_btn = true;
            }
            if is_taskbar_root_boundary(&node) {
                saw_taskbar_container = true;
                break;
            }

            match unsafe { walker.GetParentElementBuildCache(&current, req) } {
                Ok(parent) => current = parent,
                Err(_) => break,
            }
        }

        if saw_system_tray {
            return TaskbarHitResult {
                kind: TaskbarHitKind::SystemTray,
                app_id: None,
                button_name: first_node.as_ref().and_then(choose_best_name),
                class_name: first_node.as_ref().map(|n| n.class_name.clone()),
                bounds: first_node.map(|n| n.bounds).unwrap_or_default(),
                cursor_point: pt,
                source: "UIA-SystemTray",
            };
        }

        if saw_system_btn {
            return TaskbarHitResult {
                kind: TaskbarHitKind::SystemButton,
                app_id: None,
                button_name: first_node.as_ref().and_then(choose_best_name),
                class_name: first_node.as_ref().map(|n| n.class_name.clone()),
                bounds: first_node.map(|n| n.bounds).unwrap_or_default(),
                cursor_point: pt,
                source: "UIA-SystemButton",
            };
        }

        if saw_taskbar_container {
            return TaskbarHitResult {
                kind: TaskbarHitKind::EmptyTaskbar,
                app_id: None,
                button_name: None,
                class_name: first_node.as_ref().map(|n| n.class_name.clone()),
                bounds: first_node.map(|n| n.bounds).unwrap_or_default(),
                cursor_point: pt,
                source: "UIA-EmptyTaskbar",
            };
        }

        empty_hit(pt)
    }

    pub fn resolve_target_identity(
        &self,
        hit: &TaskbarHitResult,
        app_resolver: &mut AppResolverService,
        inspector: &ProcessInspector,
        parent_map: &HashMap<u32, u32>,
        proc_cache: &mut HashMap<u32, ProcessMetadata>,
    ) -> Option<TargetAppIdentity> {
        if hit.kind != TaskbarHitKind::AppButton && hit.kind != TaskbarHitKind::ThumbnailPreview {
            return None;
        }

        let windows = self.enumerate_taskbar_windows(app_resolver, inspector, parent_map, proc_cache);

        // Case 1: Hover Thumbnail Preview -> match exact window title
        if hit.kind == TaskbarHitKind::ThumbnailPreview {
            let matched = match_windows_by_title(
                &windows,
                hit.button_name.as_deref(),
                hit.cursor_point,
            );
            if !matched.is_empty() {
                let first_app_id = matched[0].app_id.clone();
                let mut id = build_identity_from_windows(
                    &matched,
                    first_app_id.as_deref(),
                    hit.button_name.as_deref(),
                    "ThumbnailTitleMatch",
                    app_resolver,
                );
                if let Some(ref aid) = first_app_id {
                    enrich_identity_from_app_id(&mut id, aid, app_resolver);
                }
                return Some(id);
            }
            return None;
        }

        // Case 2: Authoritative AppId (Windows 11 "Appid: ..." or Win10 with AutomationId)
        if let Some(ref app_id) = hit.app_id {
            if !app_id.trim().is_empty() {
                let by_app_id: Vec<&TaskbarWindowEntry> = windows
                    .iter()
                    .filter(|w| {
                        w.app_id
                            .as_deref()
                            .map(|a| a.eq_ignore_ascii_case(app_id))
                            .unwrap_or(false)
                    })
                    .collect();

                let visible_current: Vec<&TaskbarWindowEntry> = by_app_id
                    .iter()
                    .copied()
                    .filter(|w| !w.is_cloaked && w.is_on_current_desktop)
                    .collect();

                let pool = if !visible_current.is_empty() {
                    visible_current
                } else {
                    by_app_id
                };

                // Disambiguate "Never combine" sibling windows by title + monitor affinity
                if pool.len() > 1 && hit.button_name.is_some() {
                    let narrowed = match_window_refs_by_title(
                        &pool,
                        hit.button_name.as_deref(),
                        hit.cursor_point,
                    );
                    if !narrowed.is_empty() {
                        let mut id = build_identity_from_windows(
                            &narrowed,
                            Some(app_id),
                            hit.button_name.as_deref(),
                            "AppId+UncombinedTitle",
                            app_resolver,
                        );
                        enrich_identity_from_app_id(&mut id, app_id, app_resolver);
                        return Some(id);
                    }
                }

                if !pool.is_empty() {
                    let mut id = build_identity_from_windows(
                        &pool,
                        Some(app_id),
                        hit.button_name.as_deref(),
                        "AppIdWindowMatch",
                        app_resolver,
                    );
                    enrich_identity_from_app_id(&mut id, app_id, app_resolver);
                    return Some(id);
                }

                // Zero visible windows (pinned & minimized to tray / background audio / cloaked UWP)
                let shortcut = app_resolver.get_best_shortcut_for_app_id(app_id);
                let expanded_exe = app_resolver.expand_app_id_to_exe_path(app_id);
                let best_exe = expanded_exe
                    .as_deref()
                    .or_else(|| shortcut.as_ref().and_then(|s| s.target_exe_path.as_deref()));

                let bg_display_name = shortcut
                    .as_ref()
                    .and_then(|s| s.display_name.clone())
                    .or_else(|| get_friendly_display_name(best_exe, None))
                    .or_else(|| clean_display_name_from_button(hit.button_name.as_deref()))
                    .or_else(|| {
                        Path::new(app_id)
                            .file_stem()
                            .and_then(|s| s.to_str())
                            .map(|s| s.to_string())
                    })
                    .unwrap_or_else(|| app_id.clone());

                let mut bg_id = TargetAppIdentity {
                    app_id: Some(app_id.clone()),
                    display_name: bg_display_name,
                    window_pids: HashSet::new(),
                    same_exe_root_pids: HashSet::new(),
                    package_family_names: HashSet::new(),
                    aumids: HashSet::new(),
                    exe_paths: HashSet::new(),
                    primary_exe_path: None,
                    resolution_method: "AppIdBackgroundOrTray",
                };
                enrich_identity_from_app_id(&mut bg_id, app_id, app_resolver);
                return Some(bg_id);
            }
        }

        // Case 3: Classic Windows 10 / ExplorerPatcher / StartAllBack without AutomationId
        if let Some(ref btn_name) = hit.button_name {
            let by_title = match_windows_by_title(&windows, Some(btn_name), hit.cursor_point);
            if !by_title.is_empty() {
                let first_aid = by_title[0].app_id.clone();
                let mut id = build_identity_from_windows(
                    &by_title,
                    first_aid.as_deref(),
                    Some(btn_name),
                    "Win10TitleMatch",
                    app_resolver,
                );
                if let Some(ref aid) = first_aid {
                    enrich_identity_from_app_id(&mut id, aid, app_resolver);
                }
                return Some(id);
            }

            let base_name = strip_running_window_suffix(btn_name);
            let by_app = match_windows_by_app_display_name(&windows, &base_name, app_resolver);
            if !by_app.is_empty() {
                let first_aid = by_app[0].app_id.clone();
                let mut id = build_identity_from_windows(
                    &by_app,
                    first_aid.as_deref(),
                    Some(&base_name),
                    "Win10AppNameMatch",
                    app_resolver,
                );
                if let Some(ref aid) = first_aid {
                    enrich_identity_from_app_id(&mut id, aid, app_resolver);
                }
                return Some(id);
            }
        }

        None
    }

    fn enumerate_taskbar_windows(
        &self,
        app_resolver: &AppResolverService,
        inspector: &ProcessInspector,
        parent_map: &HashMap<u32, u32>,
        proc_cache: &mut HashMap<u32, ProcessMetadata>,
    ) -> Vec<TaskbarWindowEntry> {
        let mut raw_hwnds: Vec<HWND> = Vec::with_capacity(64);

        unsafe extern "system" fn enum_proc(hwnd: HWND, lparam: LPARAM) -> BOOL {
            let vec = &mut *(lparam.0 as *mut Vec<HWND>);
            if !IsWindowVisible(hwnd).as_bool() {
                return BOOL(1);
            }
            let ex_style = GetWindowLongW(hwnd, GWL_EXSTYLE) as u32;
            let is_app_window = (ex_style & WS_EX_APPWINDOW.0) != 0;
            if !is_app_window {
                if (ex_style & WS_EX_TOOLWINDOW.0) != 0 || (ex_style & WS_EX_NOACTIVATE.0) != 0 {
                    return BOOL(1);
                }
                if let Ok(owner) = GetWindow(hwnd, GW_OWNER) {
                    if !owner.is_invalid() {
                        return BOOL(1);
                    }
                }
            }
            vec.push(hwnd);
            BOOL(1)
        }

        unsafe {
            let _ = EnumWindows(Some(enum_proc), LPARAM(&mut raw_hwnds as *mut _ as isize));
        }

        let mut entries = Vec::with_capacity(raw_hwnds.len());
        for hwnd in raw_hwnds {
            let mut frame_pid = 0u32;
            unsafe {
                GetWindowThreadProcessId(hwnd, Some(&mut frame_pid));
            }
            if frame_pid == 0 {
                continue;
            }
            let cls = get_window_class_name(hwnd);
            if cls == "Shell_TrayWnd"
                || cls == "Shell_SecondaryTrayWnd"
                || cls == "Progman"
                || cls == "WorkerW"
            {
                continue;
            }

            let mut real_pid = frame_pid;
            if cls.eq_ignore_ascii_case("ApplicationFrameWindow") {
                if let Some(unwrapped) = unwrap_uwp_child_pid(hwnd, frame_pid) {
                    real_pid = unwrapped;
                }
            }

            let proc_meta = inspector.inspect_process(real_pid, parent_map, proc_cache);
            let app_id = app_resolver.get_app_id_for_window(hwnd, Some(&proc_meta));
            let title = get_window_title(hwnd);
            let is_cloaked = is_window_cloaked(hwnd);
            let is_on_current_desktop = self.is_on_current_desktop(hwnd);
            let monitor = unsafe { MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) };

            entries.push(TaskbarWindowEntry {
                title,
                app_id,
                real_process: proc_meta,
                is_cloaked,
                is_on_current_desktop,
                monitor,
            });
        }

        entries
    }

    fn is_on_current_desktop(&self, hwnd: HWND) -> bool {
        if let Some(ref vdm) = self.vdm {
            unsafe {
                if let Ok(on_current) = vdm.IsWindowOnCurrentVirtualDesktop(hwnd) {
                    return on_current.as_bool();
                }
            }
        }
        true
    }
}

fn enrich_identity_from_app_id(
    id: &mut TargetAppIdentity,
    app_id: &str,
    app_resolver: &mut AppResolverService,
) {
    id.aumids.insert(app_id.to_ascii_lowercase());
    if let Some(pfn) = extract_pfn_from_aumid(app_id) {
        id.package_family_names.insert(pfn.to_ascii_lowercase());
    }
    if let Some(expanded) = app_resolver.expand_app_id_to_exe_path(app_id) {
        if id.primary_exe_path.is_none() {
            id.primary_exe_path = Some(expanded.clone());
        }
        id.exe_paths.insert(expanded);
    }
    if let Some(sc) = app_resolver.get_best_shortcut_for_app_id(app_id) {
        if let Some(target_exe) = sc.target_exe_path {
            if id.primary_exe_path.is_none() {
                id.primary_exe_path = Some(target_exe.clone());
            }
            id.exe_paths.insert(target_exe);
        }
    }
}

fn build_identity_from_windows(
    matched: &[&TaskbarWindowEntry],
    app_id: Option<&str>,
    button_name: Option<&str>,
    method: &'static str,
    app_resolver: &mut AppResolverService,
) -> TargetAppIdentity {
    let first = matched[0];
    let shortcut_name = app_id
        .and_then(|aid| app_resolver.get_best_shortcut_for_app_id(aid))
        .and_then(|sc| sc.display_name);

    let friendly = shortcut_name
        .or_else(|| get_friendly_display_name(first.real_process.exe_path.as_deref(), None))
        .or_else(|| clean_display_name_from_button(button_name))
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| {
            if !first.title.is_empty() {
                first.title.clone()
            } else {
                "Application".to_string()
            }
        });

    let mut id = TargetAppIdentity {
        app_id: app_id.map(|s| s.to_string()).or_else(|| first.app_id.clone()),
        display_name: friendly,
        window_pids: HashSet::new(),
        same_exe_root_pids: HashSet::new(),
        package_family_names: HashSet::new(),
        aumids: HashSet::new(),
        exe_paths: HashSet::new(),
        primary_exe_path: first.real_process.exe_path.clone(),
        resolution_method: method,
    };

    for w in matched {
        id.window_pids.insert(w.real_process.pid);
        id.same_exe_root_pids.insert(w.real_process.same_exe_root_pid);
        if let Some(ref aid) = w.app_id {
            id.aumids.insert(aid.to_ascii_lowercase());
        }
        if let Some(ref aumid) = w.real_process.aumid {
            id.aumids.insert(aumid.to_ascii_lowercase());
        }
        if let Some(ref pfn) = w.real_process.package_family_name {
            id.package_family_names.insert(pfn.to_ascii_lowercase());
        }
        if let Some(ref exe) = w.real_process.exe_path {
            id.exe_paths.insert(exe.clone());
        }
    }

    id
}

fn match_windows_by_title<'a>(
    windows: &'a [TaskbarWindowEntry],
    raw_name: Option<&str>,
    cursor: POINT,
) -> Vec<&'a TaskbarWindowEntry> {
    let refs: Vec<&TaskbarWindowEntry> = windows.iter().collect();
    match_window_refs_by_title(&refs, raw_name, cursor)
}

fn match_window_refs_by_title<'a>(
    candidates: &[&'a TaskbarWindowEntry],
    raw_name: Option<&str>,
    cursor: POINT,
) -> Vec<&'a TaskbarWindowEntry> {
    let Some(raw) = raw_name else {
        return Vec::new();
    };
    if raw.trim().is_empty() {
        return Vec::new();
    }

    let clean_btn = normalize_title(raw);
    let base_btn = normalize_title(&strip_running_window_suffix(raw));

    let exact: Vec<&TaskbarWindowEntry> = candidates
        .iter()
        .copied()
        .filter(|w| {
            if w.title.is_empty() {
                return false;
            }
            let wt = normalize_title(&w.title);
            wt.eq_ignore_ascii_case(&clean_btn) || wt.eq_ignore_ascii_case(&base_btn)
        })
        .collect();

    if exact.len() > 1 {
        let h_mon = unsafe { MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST) };
        let same_mon: Vec<&TaskbarWindowEntry> =
            exact.iter().copied().filter(|w| w.monitor == h_mon).collect();
        if !same_mon.is_empty() {
            return same_mon;
        }
    }
    if !exact.is_empty() {
        return exact;
    }

    if base_btn.chars().count() >= 4 {
        let base_lower = base_btn.to_lowercase();
        let prefix: Vec<&TaskbarWindowEntry> = candidates
            .iter()
            .copied()
            .filter(|w| {
                !w.title.is_empty() && normalize_title(&w.title).to_lowercase().starts_with(&base_lower)
            })
            .collect();
        if !prefix.is_empty() {
            return prefix;
        }
    }

    Vec::new()
}

fn match_windows_by_app_display_name<'a>(
    candidates: &'a [TaskbarWindowEntry],
    base_name: &str,
    app_resolver: &mut AppResolverService,
) -> Vec<&'a TaskbarWindowEntry> {
    let norm = normalize_title(base_name);
    if norm.is_empty() {
        return Vec::new();
    }
    let mut matched = Vec::new();
    for w in candidates {
        let sc_name = w
            .app_id
            .as_deref()
            .and_then(|aid| app_resolver.get_best_shortcut_for_app_id(aid))
            .and_then(|sc| sc.display_name);
        let file_desc = get_friendly_display_name(w.real_process.exe_path.as_deref(), None);
        let exe_stem = w
            .real_process
            .exe_path
            .as_deref()
            .and_then(|p| Path::new(p).file_stem())
            .and_then(|s| s.to_str());

        let is_match = sc_name
            .as_deref()
            .map(|s| normalize_title(s).eq_ignore_ascii_case(&norm))
            .unwrap_or(false)
            || file_desc
                .as_deref()
                .map(|s| normalize_title(s).eq_ignore_ascii_case(&norm))
                .unwrap_or(false)
            || exe_stem
                .map(|s| s.eq_ignore_ascii_case(&norm))
                .unwrap_or(false);

        if is_match {
            matched.push(w);
        }
    }
    matched
}

fn unwrap_uwp_child_pid(frame_hwnd: HWND, frame_pid: u32) -> Option<u32> {
    struct Ctx {
        frame_pid: u32,
        found_pid: u32,
    }
    unsafe extern "system" fn child_proc(child: HWND, lparam: LPARAM) -> BOOL {
        let ctx = &mut *(lparam.0 as *mut Ctx);
        let mut child_pid = 0u32;
        GetWindowThreadProcessId(child, Some(&mut child_pid));
        if child_pid != 0 && child_pid != ctx.frame_pid {
            ctx.found_pid = child_pid;
            if get_window_class_name(child).eq_ignore_ascii_case("Windows.UI.Core.CoreWindow") {
                return BOOL(0);
            }
        }
        BOOL(1)
    }

    let mut ctx = Ctx {
        frame_pid,
        found_pid: 0,
    };
    unsafe {
        let _ = EnumChildWindows(frame_hwnd, Some(child_proc), LPARAM(&mut ctx as *mut _ as isize));
    }
    if ctx.found_pid != 0 {
        Some(ctx.found_pid)
    } else {
        None
    }
}

fn read_cached_node(el: &IUIAutomationElement) -> CachedUiaNode {
    unsafe {
        let automation_id = el
            .CachedAutomationId()
            .map(|b| b.to_string())
            .unwrap_or_default();
        let name = el.CachedName().map(|b| b.to_string()).unwrap_or_default();
        let class_name = el
            .CachedClassName()
            .map(|b| b.to_string())
            .unwrap_or_default();
        let control_type = el.CachedControlType().map(|c| c.0).unwrap_or(0);
        let bounds = el.CachedBoundingRectangle().unwrap_or_default();
        let legacy_name = el
            .GetCachedPropertyValue(UIA_LegacyIAccessibleNamePropertyId)
            .ok()
            .map(|v| v.to_string())
            .unwrap_or_default();

        CachedUiaNode {
            automation_id,
            name,
            legacy_name,
            class_name,
            control_type,
            bounds,
        }
    }
}

fn choose_best_name(node: &CachedUiaNode) -> Option<String> {
    if !node.name.trim().is_empty() {
        Some(node.name.clone())
    } else if !node.legacy_name.trim().is_empty() {
        Some(node.legacy_name.clone())
    } else {
        None
    }
}

fn strip_appid_prefix(aid: &str) -> Option<String> {
    let trimmed = aid.trim();
    if trimmed.is_empty() {
        return None;
    }
    if let Some(rest) = trimmed.strip_prefix(APPID_PREFIX) {
        let r = rest.trim();
        if !r.is_empty() {
            return Some(r.to_string());
        }
    }
    Some(trimmed.to_string())
}

fn is_system_tray_node(node: &CachedUiaNode) -> bool {
    let cls = node.class_name.as_str();
    let aid = node.automation_id.as_str();
    cls.len() >= 11 && cls[..11].eq_ignore_ascii_case("SystemTray.")
        || cls.eq_ignore_ascii_case("TrayNotifyWnd")
        || cls.eq_ignore_ascii_case("TrayClockWClass")
        || cls.eq_ignore_ascii_case("ToolbarWindow32")
        || aid.eq_ignore_ascii_case("SystemTrayIcon")
        || aid.eq_ignore_ascii_case("NotificationCenterButton")
}

fn is_system_taskbar_button(node: &CachedUiaNode) -> bool {
    let aid = node.automation_id.as_str();
    let cls = node.class_name.as_str();
    aid.eq_ignore_ascii_case("StartButton")
        || aid.eq_ignore_ascii_case("SearchButton")
        || aid.eq_ignore_ascii_case("TaskViewButton")
        || aid.eq_ignore_ascii_case("WidgetsButton")
        || aid.eq_ignore_ascii_case("OverflowButton")
        || cls.eq_ignore_ascii_case("Taskbar.ExperienceToggleButton")
        || cls.eq_ignore_ascii_case("Taskbar.SearchBoxButton")
        || cls.eq_ignore_ascii_case("Taskbar.AugmentedEntryPointButton")
}

fn is_taskbar_root_boundary(node: &CachedUiaNode) -> bool {
    let cls = node.class_name.as_str();
    cls.eq_ignore_ascii_case("Taskbar.TaskbarFrame")
        || cls.eq_ignore_ascii_case("Shell_TrayWnd")
        || cls.eq_ignore_ascii_case("Shell_SecondaryTrayWnd")
        || cls.eq_ignore_ascii_case("TopLevelWindowForOverflowXamlIsland")
        || cls.eq_ignore_ascii_case("Taskbar.OverflowFlyoutList")
        || cls == "#32769"
}

fn strip_running_window_suffix(name: &str) -> String {
    if let Some(dash_idx) = name.rfind(" - ") {
        let after = &name[dash_idx + 3..];
        if after.chars().next().map(|c| c.is_ascii_digit()).unwrap_or(false) {
            return name[..dash_idx].trim().to_string();
        }
    }
    name.trim().to_string()
}

fn clean_display_name_from_button(name: Option<&str>) -> Option<String> {
    let s = name?.trim();
    if s.is_empty() {
        None
    } else {
        Some(strip_running_window_suffix(s))
    }
}

fn normalize_title(input: &str) -> String {
    input
        .chars()
        .filter(|&c| c != '\u{200E}' && c != '\u{200F}' && !(c >= '\u{202A}' && c <= '\u{202E}'))
        .collect::<String>()
        .trim()
        .to_string()
}

fn empty_hit(pt: POINT) -> TaskbarHitResult {
    TaskbarHitResult {
        kind: TaskbarHitKind::None,
        app_id: None,
        button_name: None,
        class_name: None,
        bounds: RECT::default(),
        cursor_point: pt,
        source: "",
    }
}

pub fn get_window_class_name(hwnd: HWND) -> String {
    let mut buf = [0u16; 256];
    let len = unsafe { GetClassNameW(hwnd, &mut buf) };
    if len > 0 {
        String::from_utf16_lossy(&buf[..len as usize])
    } else {
        String::new()
    }
}

pub fn get_window_title(hwnd: HWND) -> String {
    unsafe {
        let len = GetWindowTextLengthW(hwnd);
        if len <= 0 {
            return String::new();
        }
        let mut buf = vec![0u16; (len + 1) as usize];
        let actual = GetWindowTextW(hwnd, &mut buf);
        if actual > 0 {
            String::from_utf16_lossy(&buf[..actual as usize])
        } else {
            String::new()
        }
    }
}

fn is_window_cloaked(hwnd: HWND) -> bool {
    let mut cloaked: i32 = 0;
    unsafe {
        DwmGetWindowAttribute(
            hwnd,
            DWMWA_CLOAKED,
            &mut cloaked as *mut _ as *mut _,
            std::mem::size_of::<i32>() as u32,
        )
        .is_ok()
            && cloaked != 0
    }
}
