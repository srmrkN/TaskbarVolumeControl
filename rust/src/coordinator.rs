use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, RecvTimeoutError, SyncSender};
use std::sync::{Arc, RwLock};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};
use windows::Win32::Foundation::{POINT, RECT};
use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_MULTITHREADED};
use windows::Win32::System::Memory::{
    SetProcessWorkingSetSizeEx, SETPROCESSWORKINGSETSIZEEX_FLAGS,
};
use windows::Win32::System::Threading::GetCurrentProcess;

use crate::app_resolver::AppResolverService;
use crate::audio_engine::{AudioSessionEngine, VolumeAdjustmentResult};
use crate::process_inspector::ProcessInspector;
use crate::settings::Settings;
use crate::taskbar_detector::{TargetAppIdentity, TaskbarDetector, TaskbarHitKind, TaskbarHitResult};

const HIT_CACHE_TTL: Duration = Duration::from_millis(500);
const IDLE_TRIM_TIMEOUT: Duration = Duration::from_secs(30);

enum WorkerCommand {
    Scroll { pt: POINT, steps: i32 },
    TaskbarRecreated,
    Shutdown,
}

#[derive(Clone)]
struct CachedHitEntry {
    hit: TaskbarHitResult,
    target: Option<TargetAppIdentity>,
    timestamp: Instant,
}

pub struct CoordinatorHandle {
    sender: SyncSender<WorkerCommand>,
    settings: Arc<RwLock<Settings>>,
    last_hit_cache: Arc<RwLock<Option<CachedHitEntry>>>,
    join: Option<JoinHandle<()>>,
}

impl CoordinatorHandle {
    pub fn start<F>(initial_settings: Settings, on_volume_adjusted: F) -> Self
    where
        F: Fn(VolumeAdjustmentResult, POINT) + Send + 'static,
    {
        let (tx, rx) = mpsc::sync_channel::<WorkerCommand>(64);
        let settings = Arc::new(RwLock::new(initial_settings));
        let last_hit_cache: Arc<RwLock<Option<CachedHitEntry>>> = Arc::new(RwLock::new(None));
        let shutdown_flag = Arc::new(AtomicBool::new(false));

        let worker_settings = Arc::clone(&settings);
        let worker_cache = Arc::clone(&last_hit_cache);
        let worker_shutdown = Arc::clone(&shutdown_flag);

        let join = thread::Builder::new()
            .name("TaskbarVolume-MTA".to_string())
            .spawn(move || {
                unsafe {
                    let _ = CoInitializeEx(None, COINIT_MULTITHREADED);
                }

                // Lazy-initialized on first scroll so idle RAM on startup is minimal (~2-3 MB!)
                let mut engine: Option<MtaEngine> = None;
                let mut trimmed_while_idle = false;

                loop {
                    let first = match rx.recv_timeout(IDLE_TRIM_TIMEOUT) {
                        Ok(cmd) => {
                            trimmed_while_idle = false;
                            cmd
                        }
                        Err(RecvTimeoutError::Timeout) => {
                            if !trimmed_while_idle {
                                trim_working_set();
                                trimmed_while_idle = true;
                            }
                            continue;
                        }
                        Err(RecvTimeoutError::Disconnected) => break,
                    };

                    match first {
                        WorkerCommand::Shutdown => break,
                        WorkerCommand::TaskbarRecreated => {
                            if let Ok(mut guard) = worker_cache.write() {
                                *guard = None;
                            }
                            if let Some(ref mut eng) = engine {
                                eng.on_taskbar_recreated();
                            }
                        }
                        WorkerCommand::Scroll { mut pt, mut steps } => {
                            let eng = engine.get_or_insert_with(MtaEngine::new);

                            // Coalesce bursty wheel events queued at nearly the same cursor position
                            while let Ok(next) = rx.try_recv() {
                                match next {
                                    WorkerCommand::Shutdown => {
                                        worker_shutdown.store(true, Ordering::Relaxed);
                                        break;
                                    }
                                    WorkerCommand::TaskbarRecreated => {
                                        if let Ok(mut guard) = worker_cache.write() {
                                            *guard = None;
                                        }
                                        eng.on_taskbar_recreated();
                                    }
                                    WorkerCommand::Scroll {
                                        pt: next_pt,
                                        steps: next_steps,
                                    } => {
                                        if (next_pt.x - pt.x).abs() <= 12
                                            && (next_pt.y - pt.y).abs() <= 12
                                        {
                                            steps += next_steps;
                                            pt = next_pt;
                                        } else {
                                            if steps != 0 {
                                                let cfg = worker_settings.read().unwrap().clone();
                                                eng.process_scroll(
                                                    pt,
                                                    steps,
                                                    &cfg,
                                                    &worker_cache,
                                                    &on_volume_adjusted,
                                                );
                                            }
                                            pt = next_pt;
                                            steps = next_steps;
                                        }
                                    }
                                }
                            }

                            if worker_shutdown.load(Ordering::Relaxed) {
                                break;
                            }

                            if steps != 0 {
                                let cfg = worker_settings.read().unwrap().clone();
                                eng.process_scroll(
                                    pt,
                                    steps,
                                    &cfg,
                                    &worker_cache,
                                    &on_volume_adjusted,
                                );
                            }
                        }
                    }
                }

                drop(engine);
                unsafe {
                    CoUninitialize();
                }
            })
            .expect("failed to spawn MTA worker thread");

        Self {
            sender: tx,
            settings,
            last_hit_cache,
            join: Some(join),
        }
    }

    pub fn update_settings(&self, new_settings: Settings) {
        if let Ok(mut guard) = self.settings.write() {
            *guard = new_settings;
        }
    }

    pub fn notify_taskbar_recreated(&self) {
        if let Ok(mut guard) = self.last_hit_cache.write() {
            *guard = None;
        }
        let _ = self.sender.try_send(WorkerCommand::TaskbarRecreated);
    }

    pub fn enqueue_scroll(&self, pt: POINT, steps: i32) {
        if steps == 0 {
            return;
        }
        let _ = self.sender.try_send(WorkerCommand::Scroll { pt, steps });
    }

    /// Ultra-fast check callable from WH_MOUSE_LL without blocking.
    pub fn is_point_in_cached_app_button(&self, pt: POINT) -> bool {
        let Ok(guard) = self.last_hit_cache.try_read() else {
            return false;
        };
        let Some(ref entry) = *guard else {
            return false;
        };
        if entry.timestamp.elapsed() > HIT_CACHE_TTL {
            return false;
        }
        (entry.hit.kind == TaskbarHitKind::AppButton
            || entry.hit.kind == TaskbarHitKind::ThumbnailPreview)
            && rect_contains(entry.hit.bounds, pt)
    }
}

impl Drop for CoordinatorHandle {
    fn drop(&mut self) {
        let _ = self.sender.try_send(WorkerCommand::Shutdown);
        if let Some(join) = self.join.take() {
            let _ = join.join();
        }
    }
}

struct MtaEngine {
    app_resolver: AppResolverService,
    detector: TaskbarDetector,
    audio: AudioSessionEngine,
    inspector: ProcessInspector,
}

impl MtaEngine {
    fn new() -> Self {
        Self {
            app_resolver: AppResolverService::new(),
            detector: TaskbarDetector::new(),
            audio: AudioSessionEngine::new(),
            inspector: ProcessInspector::new(),
        }
    }

    fn on_taskbar_recreated(&mut self) {
        self.app_resolver.reset_cache();
        self.detector.on_taskbar_recreated();
        self.inspector.refresh_dos_device_map();
    }

    fn process_scroll<F>(
        &mut self,
        pt: POINT,
        steps: i32,
        settings: &Settings,
        cache: &Arc<RwLock<Option<CachedHitEntry>>>,
        on_volume_adjusted: &F,
    ) where
        F: Fn(VolumeAdjustmentResult, POINT),
    {
        let start = Instant::now();
        let volume_delta = (steps as f32) * settings.volume_step;

        let cached_opt = cache.read().ok().and_then(|g| g.clone());
        let (hit, mut target, cache_hit) = match cached_opt {
            Some(entry)
                if entry.timestamp.elapsed() <= HIT_CACHE_TTL
                    && rect_contains(entry.hit.bounds, pt) =>
            {
                (entry.hit, entry.target, true)
            }
            _ => (self.detector.hit_test(pt), None, false),
        };

        if hit.kind == TaskbarHitKind::AppButton || hit.kind == TaskbarHitKind::ThumbnailPreview {
            let parent_map = self.inspector.capture_parent_pid_map();
            let mut proc_cache = HashMap::with_capacity(64);

            if !cache_hit || target.is_none() {
                target = self.detector.resolve_target_identity(
                    &hit,
                    &mut self.app_resolver,
                    &self.inspector,
                    &parent_map,
                    &mut proc_cache,
                );
                if let Ok(mut guard) = cache.write() {
                    *guard = Some(CachedHitEntry {
                        hit: hit.clone(),
                        target: target.clone(),
                        timestamp: Instant::now(),
                    });
                }
            }

            if let Some(ref identity) = target {
                if let Some(result) = self.audio.adjust_application_volume(
                    identity,
                    volume_delta,
                    settings.unmute_on_scroll_up,
                    &self.app_resolver,
                    &self.inspector,
                    &parent_map,
                    &mut proc_cache,
                ) {
                    if settings.show_debug_output {
                        let dev_suffix = if result.is_non_default_device {
                            format!(
                                " [Device: {}]",
                                result.device_name.as_deref().unwrap_or("Secondary")
                            )
                        } else {
                            String::new()
                        };
                        println!(
                            "[APP VOL] {} -> {}%{}{} | src={}{} id={} audio={} ({} sess) in {}ms",
                            result.display_name,
                            (result.new_volume * 100.0).round() as i32,
                            if result.is_muted { " (Muted)" } else { "" },
                            dev_suffix,
                            hit.source,
                            if cache_hit { "(cached)" } else { "" },
                            identity.resolution_method,
                            result.match_tier,
                            result.matched_session_count,
                            start.elapsed().as_millis()
                        );
                    }
                    on_volume_adjusted(result, pt);
                } else if settings.show_debug_output {
                    println!(
                        "[APP VOL] No active audio session for '{}' (AppId={:?}, PIDs={:?}, {}ms)",
                        identity.display_name,
                        hit.app_id,
                        identity.window_pids,
                        start.elapsed().as_millis()
                    );
                }
            } else if settings.show_debug_output {
                println!(
                    "[DETECT] Unresolved button Name={:?} AppId={:?} ({}ms)",
                    hit.button_name,
                    hit.app_id,
                    start.elapsed().as_millis()
                );
            }
            return;
        }

        if settings.control_master_on_empty_taskbar
            && (hit.kind == TaskbarHitKind::EmptyTaskbar || hit.kind == TaskbarHitKind::SystemTray)
        {
            if let Some(res) = self
                .audio
                .adjust_master_volume(volume_delta, settings.unmute_on_scroll_up)
            {
                if settings.show_debug_output {
                    println!(
                        "[MASTER VOL] {} -> {}%{} ({:?}, {}ms)",
                        res.display_name,
                        (res.new_volume * 100.0).round() as i32,
                        if res.is_muted { " (Muted)" } else { "" },
                        hit.kind,
                        start.elapsed().as_millis()
                    );
                }
                on_volume_adjusted(res, pt);
            }
        } else if settings.show_debug_output && hit.kind != TaskbarHitKind::None {
            println!(
                "[IGNORE] {:?} class={:?} name={:?} ({}ms)",
                hit.kind,
                hit.class_name,
                hit.button_name,
                start.elapsed().as_millis()
            );
        }
    }
}

fn rect_contains(r: RECT, pt: POINT) -> bool {
    r.right > r.left
        && r.bottom > r.top
        && pt.x >= r.left
        && pt.x <= r.right
        && pt.y >= r.top
        && pt.y <= r.bottom
}

fn trim_working_set() {
    unsafe {
        let _ = SetProcessWorkingSetSizeEx(
            GetCurrentProcess(),
            usize::MAX,
            usize::MAX,
            SETPROCESSWORKINGSETSIZEEX_FLAGS(0),
        );
    }
}
