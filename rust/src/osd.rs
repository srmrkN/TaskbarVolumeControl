use std::collections::HashMap;
use std::ffi::c_void;
use windows::core::PCWSTR;
use windows::Win32::Foundation::{COLORREF, HINSTANCE, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM};
use windows::Win32::Graphics::Dwm::{
    DwmSetWindowAttribute, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND,
};
use windows::Win32::Graphics::Gdi::{
    BeginPaint, BitBlt, CreateCompatibleBitmap, CreateCompatibleDC, CreateFontW, CreatePen,
    CreateRoundRectRgn, CreateSolidBrush, DeleteDC, DeleteObject, DrawTextW, EndPaint, FillRect,
    GetMonitorInfoW, InvalidateRect, MonitorFromPoint, Polyline, RoundRect, SelectObject,
    SetBkMode, SetTextColor, SetWindowRgn, CLEARTYPE_QUALITY, CLIP_DEFAULT_PRECIS, DEFAULT_CHARSET,
    DEFAULT_PITCH, DT_END_ELLIPSIS, DT_LEFT, DT_NOPREFIX, DT_RIGHT, DT_SINGLELINE, FF_SWISS,
    FW_NORMAL, FW_SEMIBOLD, HFONT, MONITORINFO, MONITOR_DEFAULTTONEAREST, OUT_DEFAULT_PRECIS,
    PAINTSTRUCT, PS_SOLID, SRCCOPY, TRANSPARENT,
};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DestroyIcon, DestroyWindow, DrawIconEx, GetWindowLongPtrW,
    KillTimer, RegisterClassW, SetLayeredWindowAttributes, SetTimer, SetWindowLongPtrW,
    SetWindowPos, ShowWindow, DI_NORMAL, GWLP_USERDATA, HICON, HWND_TOPMOST, LWA_ALPHA,
    SWP_NOACTIVATE, SWP_NOSIZE, SWP_NOZORDER, SW_HIDE, SW_SHOWNOACTIVATE, WM_PAINT, WM_TIMER,
    WNDCLASSW, WS_EX_LAYERED, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_EX_TRANSPARENT,
    WS_POPUP,
};

use crate::audio_engine::VolumeAdjustmentResult;
use crate::process_inspector::extract_safe_hicon;
use crate::settings::to_wide_null;

const OSD_WIDTH: i32 = 340;
const OSD_HEIGHT: i32 = 96;
const MAX_ALPHA: i32 = 240; // ~94%
const TIMER_HIDE_ID: usize = 1;
const TIMER_FADE_ID: usize = 2;
const DISPLAY_DURATION_MS: u32 = 1500;
const FADE_INTERVAL_MS: u32 = 16;

struct OsdState {
    display_name: String,
    subtitle: Option<String>,
    volume_level: f32,
    is_muted: bool,
    current_icon: Option<HICON>,
    icon_cache: HashMap<String, Option<HICON>>,
    current_alpha: i32,
    target_alpha: i32,
    visible: bool,
    font_title: HFONT,
    font_sub: HFONT,
}

impl Drop for OsdState {
    fn drop(&mut self) {
        unsafe {
            for icon in self.icon_cache.values().flatten() {
                let _ = DestroyIcon(*icon);
            }
            if !self.font_title.is_invalid() {
                let _ = DeleteObject(self.font_title);
            }
            if !self.font_sub.is_invalid() {
                let _ = DeleteObject(self.font_sub);
            }
        }
    }
}

/// Pure Win32 GDI + DWM rounded-corner non-activating volume OSD.
/// Loads ZERO extra graphics DLLs (no gdiplus.dll, no Direct2D) for minimal RAM usage.
pub struct VolumeOsd {
    hwnd: HWND,
    state: Box<OsdState>,
}

impl VolumeOsd {
    pub fn new() -> Option<Self> {
        unsafe {
            let hinst: HINSTANCE = GetModuleHandleW(None).ok()?.into();
            let cls_name = to_wide_null("TVC_NativeVolumeOSD");

            let wc = WNDCLASSW {
                lpfnWndProc: Some(osd_wnd_proc),
                hInstance: hinst,
                lpszClassName: PCWSTR(cls_name.as_ptr()),
                ..Default::default()
            };
            RegisterClassW(&wc);

            let ex_style = WS_EX_LAYERED
                | WS_EX_TRANSPARENT
                | WS_EX_TOPMOST
                | WS_EX_TOOLWINDOW
                | WS_EX_NOACTIVATE;

            let hwnd = CreateWindowExW(
                ex_style,
                PCWSTR(cls_name.as_ptr()),
                PCWSTR::null(),
                WS_POPUP,
                0,
                0,
                OSD_WIDTH,
                OSD_HEIGHT,
                HWND::default(),
                None,
                hinst,
                None,
            )
            .ok()?;

            // Native Windows 11 DWM anti-aliased rounded corners & shadow; graceful fallback to round region on Win10
            let corner_pref = DWMWCP_ROUND;
            let dwm_ok = DwmSetWindowAttribute(
                hwnd,
                DWMWA_WINDOW_CORNER_PREFERENCE,
                &corner_pref as *const _ as *const c_void,
                std::mem::size_of_val(&corner_pref) as u32,
            )
            .is_ok();
            if !dwm_ok {
                let rgn = CreateRoundRectRgn(0, 0, OSD_WIDTH + 1, OSD_HEIGHT + 1, 20, 20);
                let _ = SetWindowRgn(hwnd, rgn, false);
            }

            let _ = SetLayeredWindowAttributes(hwnd, COLORREF(0), 0, LWA_ALPHA);

            let font_name = to_wide_null("Segoe UI");
            let font_title = CreateFontW(
                -15,
                0,
                0,
                0,
                FW_SEMIBOLD.0 as i32,
                0,
                0,
                0,
                DEFAULT_CHARSET.0 as u32,
                OUT_DEFAULT_PRECIS.0 as u32,
                CLIP_DEFAULT_PRECIS.0 as u32,
                CLEARTYPE_QUALITY.0 as u32,
                (DEFAULT_PITCH.0 | FF_SWISS.0) as u32,
                PCWSTR(font_name.as_ptr()),
            );
            let font_sub = CreateFontW(
                -12,
                0,
                0,
                0,
                FW_NORMAL.0 as i32,
                0,
                0,
                0,
                DEFAULT_CHARSET.0 as u32,
                OUT_DEFAULT_PRECIS.0 as u32,
                CLIP_DEFAULT_PRECIS.0 as u32,
                CLEARTYPE_QUALITY.0 as u32,
                (DEFAULT_PITCH.0 | FF_SWISS.0) as u32,
                PCWSTR(font_name.as_ptr()),
            );

            let mut state = Box::new(OsdState {
                display_name: String::new(),
                subtitle: None,
                volume_level: 0.0,
                is_muted: false,
                current_icon: None,
                icon_cache: HashMap::new(),
                current_alpha: 0,
                target_alpha: 0,
                visible: false,
                font_title,
                font_sub,
            });

            SetWindowLongPtrW(hwnd, GWLP_USERDATA, (&mut *state as *mut OsdState) as isize);

            Some(Self { hwnd, state })
        }
    }

    pub fn show_volume(&mut self, result: &VolumeAdjustmentResult, cursor_pt: POINT) {
        self.state.display_name = if result.display_name.trim().is_empty() {
            "Application".to_string()
        } else {
            result.display_name.clone()
        };
        self.state.subtitle = if result.is_non_default_device {
            result.device_name.clone()
        } else {
            None
        };
        self.state.volume_level = result.new_volume.clamp(0.0, 1.0);
        self.state.is_muted = result.is_muted;
        self.state.current_icon = self.get_cached_icon(result.exe_path.as_deref());

        unsafe {
            // Position on the exact monitor containing the cursor
            let hmon = MonitorFromPoint(cursor_pt, MONITOR_DEFAULTTONEAREST);
            let mut mi = MONITORINFO {
                cbSize: std::mem::size_of::<MONITORINFO>() as u32,
                ..Default::default()
            };
            if GetMonitorInfoW(hmon, &mut mi).as_bool() {
                let x = mi.rcWork.right - OSD_WIDTH - 20;
                let y = mi.rcWork.bottom - OSD_HEIGHT - 20;
                let _ = SetWindowPos(
                    self.hwnd,
                    HWND_TOPMOST,
                    x,
                    y,
                    0,
                    0,
                    SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER,
                );
            }

            let _ = KillTimer(self.hwnd, TIMER_HIDE_ID);
            if !self.state.visible {
                self.state.current_alpha = 0;
                self.state.visible = true;
                let _ = SetLayeredWindowAttributes(self.hwnd, COLORREF(0), 0, LWA_ALPHA);
                let _ = ShowWindow(self.hwnd, SW_SHOWNOACTIVATE);
            }

            self.state.target_alpha = MAX_ALPHA;
            if self.state.current_alpha < MAX_ALPHA {
                SetTimer(self.hwnd, TIMER_FADE_ID, FADE_INTERVAL_MS, None);
            }

            let _ = InvalidateRect(self.hwnd, None, false);
            SetTimer(self.hwnd, TIMER_HIDE_ID, DISPLAY_DURATION_MS, None);
        }
    }

    fn get_cached_icon(&mut self, exe_path: Option<&str>) -> Option<HICON> {
        let path = exe_path?;
        if path.is_empty() {
            return None;
        }
        let key = path.to_ascii_lowercase();
        if let Some(&cached) = self.state.icon_cache.get(&key) {
            return cached;
        }
        if self.state.icon_cache.len() > 64 {
            unsafe {
                for icon in self.state.icon_cache.values().flatten() {
                    let _ = DestroyIcon(*icon);
                }
            }
            self.state.icon_cache.clear();
        }
        let icon = extract_safe_hicon(path);
        self.state.icon_cache.insert(key, icon);
        icon
    }
}

impl Drop for VolumeOsd {
    fn drop(&mut self) {
        unsafe {
            SetWindowLongPtrW(self.hwnd, GWLP_USERDATA, 0);
            let _ = DestroyWindow(self.hwnd);
        }
    }
}

fn rgb(r: u8, g: u8, b: u8) -> COLORREF {
    COLORREF((r as u32) | ((g as u32) << 8) | ((b as u32) << 16))
}

unsafe extern "system" fn osd_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    let ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *mut OsdState;
    if ptr.is_null() {
        return DefWindowProcW(hwnd, msg, wparam, lparam);
    }

    match msg {
        windows::Win32::UI::WindowsAndMessaging::WM_ERASEBKGND => LRESULT(1),
        WM_TIMER => {
            let state = &mut *ptr;
            if wparam.0 == TIMER_HIDE_ID {
                let _ = KillTimer(hwnd, TIMER_HIDE_ID);
                state.target_alpha = 0;
                SetTimer(hwnd, TIMER_FADE_ID, FADE_INTERVAL_MS, None);
            } else if wparam.0 == TIMER_FADE_ID {
                const STEP: i32 = 24;
                if (state.current_alpha - state.target_alpha).abs() <= STEP {
                    state.current_alpha = state.target_alpha;
                    let _ = KillTimer(hwnd, TIMER_FADE_ID);
                    let _ = SetLayeredWindowAttributes(
                        hwnd,
                        COLORREF(0),
                        state.current_alpha as u8,
                        LWA_ALPHA,
                    );
                    if state.target_alpha == 0 {
                        state.visible = false;
                        let _ = ShowWindow(hwnd, SW_HIDE);
                    }
                } else {
                    if state.current_alpha < state.target_alpha {
                        state.current_alpha += STEP;
                    } else {
                        state.current_alpha -= STEP;
                    }
                    let _ = SetLayeredWindowAttributes(
                        hwnd,
                        COLORREF(0),
                        state.current_alpha as u8,
                        LWA_ALPHA,
                    );
                }
            }
            LRESULT(0)
        }
        WM_PAINT => {
            let mut ps = PAINTSTRUCT::default();
            let hdc = BeginPaint(hwnd, &mut ps);
            paint_osd(hdc, &*ptr);
            let _ = EndPaint(hwnd, &ps);
            LRESULT(0)
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

unsafe fn paint_osd(hdc: windows::Win32::Graphics::Gdi::HDC, state: &OsdState) {
    // Double-buffered offscreen paint for zero flicker
    let mem_dc = CreateCompatibleDC(hdc);
    let mem_bmp = CreateCompatibleBitmap(hdc, OSD_WIDTH, OSD_HEIGHT);
    let old_bmp = SelectObject(mem_dc, mem_bmp);

    // Dark card background
    let full = RECT {
        left: 0,
        top: 0,
        right: OSD_WIDTH,
        bottom: OSD_HEIGHT,
    };
    let bg_brush = CreateSolidBrush(rgb(30, 30, 32));
    FillRect(mem_dc, &full, bg_brush);
    let _ = DeleteObject(bg_brush);

    // Subtle 1px inner border
    let border_pen = CreatePen(PS_SOLID, 1, rgb(68, 68, 74));
    let hollow_brush = CreateSolidBrush(rgb(30, 30, 32));
    let old_pen = SelectObject(mem_dc, border_pen);
    let old_brush = SelectObject(mem_dc, hollow_brush);
    let _ = RoundRect(mem_dc, 0, 0, OSD_WIDTH, OSD_HEIGHT, 16, 16);
    SelectObject(mem_dc, old_pen);
    SelectObject(mem_dc, old_brush);
    let _ = DeleteObject(border_pen);
    let _ = DeleteObject(hollow_brush);

    // App icon
    let mut text_x = 18;
    if let Some(icon) = state.current_icon {
        let _ = DrawIconEx(mem_dc, 18, 18, icon, 32, 32, 0, None, DI_NORMAL);
        text_x += 42;
    }

    SetBkMode(mem_dc, TRANSPARENT);

    // Percentage (right-aligned)
    let percent = (state.volume_level * 100.0).round() as i32;
    let pct_str = if state.is_muted {
        "Muted".to_string()
    } else {
        format!("{}%", percent)
    };
    let mut pct_wide: Vec<u16> = pct_str.encode_utf16().collect();
    let mut pct_rect = RECT {
        left: OSD_WIDTH - 78,
        top: 22,
        right: OSD_WIDTH - 18,
        bottom: 46,
    };
    let old_font = SelectObject(mem_dc, state.font_title);
    SetTextColor(
        mem_dc,
        if state.is_muted {
            rgb(235, 110, 110)
        } else {
            rgb(220, 220, 225)
        },
    );
    if !pct_wide.is_empty() {
        DrawTextW(
            mem_dc,
            &mut pct_wide,
            &mut pct_rect,
            DT_RIGHT | DT_SINGLELINE | DT_NOPREFIX,
        );
    }

    // App display name
    let mut title_wide: Vec<u16> = state.display_name.encode_utf16().collect();
    if !title_wide.is_empty() {
        let mut title_rect = RECT {
            left: text_x,
            top: if state.subtitle.is_some() { 14 } else { 22 },
            right: OSD_WIDTH - 82,
            bottom: 44,
        };
        SetTextColor(mem_dc, rgb(255, 255, 255));
        DrawTextW(
            mem_dc,
            &mut title_wide,
            &mut title_rect,
            DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX,
        );
    }

    // Optional secondary device subtitle
    if let Some(ref sub) = state.subtitle {
        let mut sub_wide: Vec<u16> = sub.encode_utf16().collect();
        if !sub_wide.is_empty() {
            SelectObject(mem_dc, state.font_sub);
            SetTextColor(mem_dc, rgb(165, 165, 172));
            let mut sub_rect = RECT {
                left: text_x,
                top: 36,
                right: OSD_WIDTH - 82,
                bottom: 54,
            };
            DrawTextW(
                mem_dc,
                &mut sub_wide,
                &mut sub_rect,
                DT_LEFT | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX,
            );
        }
    }

    SelectObject(mem_dc, old_font);

    // Volume bar track
    let bar_x = 18;
    let bar_y = 66;
    let bar_w = OSD_WIDTH - 64;
    let bar_h = 7;

    let track_brush = CreateSolidBrush(rgb(62, 62, 68));
    let track_pen = CreatePen(PS_SOLID, 1, rgb(62, 62, 68));
    let p_old = SelectObject(mem_dc, track_pen);
    let b_old = SelectObject(mem_dc, track_brush);
    let _ = RoundRect(mem_dc, bar_x, bar_y, bar_x + bar_w, bar_y + bar_h, 6, 6);
    SelectObject(mem_dc, p_old);
    SelectObject(mem_dc, b_old);
    let _ = DeleteObject(track_brush);
    let _ = DeleteObject(track_pen);

    // Volume bar fill (smooth stepped blue -> teal gradient)
    if !state.is_muted && state.volume_level > 0.001 {
        let fill_w = ((bar_w as f32 * state.volume_level).round() as i32).max(6);
        let segments = 24;
        for s in 0..segments {
            let x0 = bar_x + (fill_w * s) / segments;
            let x1 = bar_x + (fill_w * (s + 1)) / segments;
            if x1 <= x0 {
                continue;
            }
            let t = (x0 - bar_x) as f32 / (bar_w.max(1) as f32);
            let r = (0.0 + t * 16.0) as u8;
            let g = (120.0 + t * 76.0) as u8;
            let b = (212.0 - t * 46.0) as u8;
            let seg_brush = CreateSolidBrush(rgb(r, g, b));
            let seg_rect = RECT {
                left: x0,
                top: bar_y + 1,
                right: x1,
                bottom: bar_y + bar_h - 1,
            };
            FillRect(mem_dc, &seg_rect, seg_brush);
            let _ = DeleteObject(seg_brush);
        }
    }

    // Minimal crisp speaker glyph on right of bar
    let sx = bar_x + bar_w + 12;
    let sy = bar_y - 4;
    let spk_color = if state.is_muted {
        rgb(235, 110, 110)
    } else {
        rgb(230, 230, 235)
    };
    let spk_pen = CreatePen(PS_SOLID, 2, spk_color);
    let old_spk_pen = SelectObject(mem_dc, spk_pen);
    let speaker = [
        POINT { x: sx, y: sy + 5 },
        POINT { x: sx + 4, y: sy + 5 },
        POINT { x: sx + 8, y: sy + 1 },
        POINT { x: sx + 8, y: sy + 13 },
        POINT { x: sx + 4, y: sy + 9 },
        POINT { x: sx, y: sy + 9 },
        POINT { x: sx, y: sy + 5 },
    ];
    let _ = Polyline(mem_dc, &speaker);

    if state.is_muted {
        let x1 = [POINT { x: sx + 12, y: sy + 3 }, POINT { x: sx + 18, y: sy + 11 }];
        let x2 = [POINT { x: sx + 18, y: sy + 3 }, POINT { x: sx + 12, y: sy + 11 }];
        let _ = Polyline(mem_dc, &x1);
        let _ = Polyline(mem_dc, &x2);
    } else {
        if state.volume_level > 0.01 {
            let w1 = [
                POINT { x: sx + 12, y: sy + 4 },
                POINT { x: sx + 14, y: sy + 7 },
                POINT { x: sx + 12, y: sy + 10 },
            ];
            let _ = Polyline(mem_dc, &w1);
        }
        if state.volume_level > 0.50 {
            let w2 = [
                POINT { x: sx + 16, y: sy + 2 },
                POINT { x: sx + 19, y: sy + 7 },
                POINT { x: sx + 16, y: sy + 12 },
            ];
            let _ = Polyline(mem_dc, &w2);
        }
    }
    SelectObject(mem_dc, old_spk_pen);
    let _ = DeleteObject(spk_pen);

    let _ = BitBlt(hdc, 0, 0, OSD_WIDTH, OSD_HEIGHT, mem_dc, 0, 0, SRCCOPY);
    SelectObject(mem_dc, old_bmp);
    let _ = DeleteObject(mem_bmp);
    let _ = DeleteDC(mem_dc);
}
