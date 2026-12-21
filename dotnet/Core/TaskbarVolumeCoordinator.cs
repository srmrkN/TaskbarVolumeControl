using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using TaskbarVolumeControl.Native;

namespace TaskbarVolumeControl.Core
{
    /// <summary>
    /// Coordinates lock-free input from MouseHook onto a dedicated MTA background thread
    /// that owns all COM objects (CUIAutomation8, IApplicationResolver, MMDeviceEnumerator).
    /// </summary>
    internal sealed class TaskbarVolumeCoordinator : IDisposable
    {
        private const int HitCacheTtlMs = 500;

        private readonly BlockingCollection<ScrollRequest> _queue = new(boundedCapacity: 64);
        private readonly Thread _workerThread;
        private readonly CancellationTokenSource _cts = new();
        private readonly Action<VolumeAdjustmentResult, Point> _onVolumeAdjusted;
        private volatile Settings _settings;
        private volatile CachedHitEntry? _lastHitCache;
        private int _taskbarRecreatedFlag;

        public TaskbarVolumeCoordinator(Settings settings, Action<VolumeAdjustmentResult, Point> onVolumeAdjusted)
        {
            _settings = settings;
            _onVolumeAdjusted = onVolumeAdjusted;

            _workerThread = new Thread(WorkerLoop)
            {
                Name = "TaskbarVolume-MTA-Worker",
                IsBackground = true
            };
            _workerThread.SetApartmentState(ApartmentState.MTA);
            _workerThread.Start();
        }

        public void UpdateSettings(Settings settings)
        {
            _settings = settings;
        }

        public void NotifyTaskbarRecreated()
        {
            _lastHitCache = null;
            Interlocked.Exchange(ref _taskbarRecreatedFlag, 1);
        }

        /// <summary>
        /// Ultra-fast lock-free check callable from WH_MOUSE_LL to test whether cursor is
        /// inside the most recently resolved taskbar app button bounds.
        /// </summary>
        public bool IsPointInCachedAppButton(Point pt)
        {
            var entry = _lastHitCache;
            if (entry == null) return false;
            if (Environment.TickCount64 - entry.TimestampMs > HitCacheTtlMs) return false;
            return (entry.Hit.Kind == TaskbarHitKind.AppButton || entry.Hit.Kind == TaskbarHitKind.ThumbnailPreview) &&
                   entry.Hit.Bounds.Width > 0 &&
                   entry.Hit.Bounds.Contains(pt.X, pt.Y);
        }

        /// <summary>
        /// Non-blocking enqueue called from WH_MOUSE_LL (<0.01 ms).
        /// </summary>
        public void EnqueueScroll(Point physicalPoint, int steps)
        {
            if (steps == 0 || _cts.IsCancellationRequested)
                return;

            var req = new ScrollRequest(physicalPoint, steps);
            if (!_queue.TryAdd(req))
            {
                // Drop oldest if queue ever saturates during extreme spin
                _queue.TryTake(out _);
                _queue.TryAdd(req);
            }
        }

        private void WorkerLoop()
        {
            using var appResolver = new AppResolverService();
            using var detector = new TaskbarDetector(appResolver);
            using var audioEngine = new AudioSessionEngine(appResolver);
            var processInspector = new ProcessInspector();

            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    ScrollRequest req;
                    try
                    {
                        req = _queue.Take(_cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    // Coalesce any immediately queued scroll ticks at nearly the same position
                    int totalSteps = req.Steps;
                    Point latestPoint = req.Point;
                    while (_queue.TryTake(out var next))
                    {
                        if (Math.Abs(next.Point.X - latestPoint.X) <= 12 &&
                            Math.Abs(next.Point.Y - latestPoint.Y) <= 12)
                        {
                            totalSteps += next.Steps;
                            latestPoint = next.Point;
                        }
                        else
                        {
                            // Process current batch first, then re-process moved cursor
                            ProcessScroll(latestPoint, totalSteps, detector, audioEngine, processInspector);
                            totalSteps = next.Steps;
                            latestPoint = next.Point;
                        }
                    }

                    if (totalSteps != 0)
                    {
                        ProcessScroll(latestPoint, totalSteps, detector, audioEngine, processInspector);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_settings.ShowDebugOutput)
                {
                    Console.WriteLine($"[WORKER ERROR] {ex}");
                }
            }
        }

        private void ProcessScroll(
            Point pt,
            int steps,
            TaskbarDetector detector,
            AudioSessionEngine audioEngine,
            ProcessInspector processInspector)
        {
            var settings = _settings;
            var sw = Stopwatch.StartNew();

            if (Interlocked.Exchange(ref _taskbarRecreatedFlag, 0) == 1)
            {
                detector.OnTaskbarRecreated();
                processInspector.RefreshDosDeviceMap();
                if (settings.ShowDebugOutput)
                    Console.WriteLine("[TASKBAR] Explorer taskbar recreated -> caches reset");
            }

            float volumeDelta = steps * settings.VolumeStep;
            var nowMs = Environment.TickCount64;

            TaskbarHitResult hit;
            TargetAppIdentity? target = null;
            bool cacheHit = false;

            // Fast-path: reuse cached UIA button + identity if cursor remained inside same button rect within TTL
            var cached = _lastHitCache;
            if (cached != null &&
                nowMs - cached.TimestampMs <= HitCacheTtlMs &&
                cached.Hit.Bounds.Width > 0 &&
                cached.Hit.Bounds.Contains(pt.X, pt.Y))
            {
                hit = cached.Hit;
                target = cached.Target;
                cacheHit = true;
            }
            else
            {
                hit = detector.HitTest(pt);
            }

            if (hit.Kind == TaskbarHitKind.AppButton || hit.Kind == TaskbarHitKind.ThumbnailPreview)
            {
                var parentMap = processInspector.CaptureParentPidMap();
                var procCache = new Dictionary<uint, ProcessMetadata>(64);

                if (!cacheHit || target == null)
                {
                    target = detector.ResolveTargetIdentity(hit, processInspector, parentMap, procCache);
                    _lastHitCache = new CachedHitEntry(hit, target, nowMs);
                }

                if (target != null)
                {
                    var result = audioEngine.AdjustApplicationVolume(
                        target,
                        volumeDelta,
                        settings.UnmuteOnScrollUp,
                        processInspector,
                        parentMap,
                        procCache);

                    sw.Stop();
                    if (result != null && result.Success)
                    {
                        if (settings.ShowDebugOutput)
                        {
                            string devSuffix = result.IsNonDefaultDevice ? $" [Device: {result.DeviceName}]" : "";
                            Console.WriteLine(
                                $"[APP VOL] {result.DisplayName} -> {(int)Math.Round(result.NewVolume * 100)}%" +
                                $"{(result.IsMuted ? " (Muted)" : "")}{devSuffix} | " +
                                $"src={hit.Source}{(cacheHit ? "(cached)" : "")} id={target.ResolutionMethod} " +
                                $"audio={result.MatchTier} ({result.MatchedSessionCount} sess) in {sw.ElapsedMilliseconds}ms");
                        }

                        _onVolumeAdjusted(result, pt);
                    }
                    else if (settings.ShowDebugOutput)
                    {
                        Console.WriteLine(
                            $"[APP VOL] No active audio session for '{target.DisplayName}' " +
                            $"(AppId='{hit.AppId}', PIDs=[{string.Join(",", target.WindowPids)}], {sw.ElapsedMilliseconds}ms)");
                    }
                }
                else if (settings.ShowDebugOutput)
                {
                    Console.WriteLine($"[DETECT] Could not resolve button Name='{hit.ButtonName}' AppId='{hit.AppId}' ({sw.ElapsedMilliseconds}ms)");
                }
                return;
            }

            // Optional Master Volume control over empty taskbar or system tray
            if (settings.ControlMasterOnEmptyTaskbar &&
                (hit.Kind == TaskbarHitKind.EmptyTaskbar || hit.Kind == TaskbarHitKind.SystemTray))
            {
                var masterResult = audioEngine.AdjustMasterVolume(volumeDelta, settings.UnmuteOnScrollUp);
                sw.Stop();
                if (masterResult != null && masterResult.Success)
                {
                    if (settings.ShowDebugOutput)
                    {
                        Console.WriteLine(
                            $"[MASTER VOL] {masterResult.DisplayName} -> {(int)Math.Round(masterResult.NewVolume * 100)}%" +
                            $"{(masterResult.IsMuted ? " (Muted)" : "")} ({hit.Kind}, {sw.ElapsedMilliseconds}ms)");
                    }
                    _onVolumeAdjusted(masterResult, pt);
                }
            }
            else if (settings.ShowDebugOutput && hit.Kind != TaskbarHitKind.None)
            {
                Console.WriteLine($"[IGNORE] {hit.Kind} class='{hit.ClassName}' name='{hit.ButtonName}' ({sw.ElapsedMilliseconds}ms)");
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _queue.CompleteAdding();
            try
            {
                if (_workerThread.IsAlive)
                    _workerThread.Join(1000);
            }
            catch
            {
            }
            _cts.Dispose();
            _queue.Dispose();
        }

        private readonly record struct ScrollRequest(Point Point, int Steps);

        private sealed class CachedHitEntry
        {
            public TaskbarHitResult Hit { get; }
            public TargetAppIdentity? Target { get; }
            public long TimestampMs { get; }

            public CachedHitEntry(TaskbarHitResult hit, TargetAppIdentity? target, long timestampMs)
            {
                Hit = hit;
                Target = target;
                TimestampMs = timestampMs;
            }
        }
    }
}
