using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using TaskbarVolumeControl.Core;
using TaskbarVolumeControl.Native;

namespace TaskbarVolumeControl
{
    internal static class Program
    {
        private const string SingleInstanceMutexName = "Local\\TaskbarVolumeControl_SingleInstance_v2";

        [STAThread]
        static void Main(string[] args)
        {
            // Enforce Per-Monitor V2 DPI awareness so mouse hook coordinates and UIA bounding rects match 1:1
            try
            {
                Win32Native.SetProcessDpiAwarenessContext(Win32Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            }
            catch
            {
            }

            if (args.Length > 0 && (args[0].Equals("--self-test", StringComparison.OrdinalIgnoreCase) ||
                                    args[0].Equals("--diagnose", StringComparison.OrdinalIgnoreCase)))
            {
                RunSelfTest();
                return;
            }

            using var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
            {
                return;
            }

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Application.Run(new VolumeControlContext());
        }

        private static void RunSelfTest()
        {
            if (!Console.IsOutputRedirected && !AttachConsole(-1))
                Win32Native.AllocConsole();

            var done = new ManualResetEventSlim(false);
            var t = new Thread(() =>
            {
                try
                {
                    Console.WriteLine("=== TaskbarVolumeControl v2.0 Self-Test (MTA) ===");
                    Console.WriteLine($"OS: {Environment.OSVersion}");

                    using var appResolver = new AppResolverService();
                    using var detector = new TaskbarDetector(appResolver);
                    using var audio = new AudioSessionEngine(appResolver);
                    var inspector = new ProcessInspector();
                    var parentMap = inspector.CaptureParentPidMap();
                    var procCache = new System.Collections.Generic.Dictionary<uint, ProcessMetadata>(128);

                    var sessions = audio.DescribeAllActiveSessions(inspector, parentMap, procCache);
                    Console.WriteLine($"\nActive WASAPI render sessions across ALL devices ({sessions.Count}):");
                    foreach (var line in sessions)
                        Console.WriteLine("  - " + line);

                    // Scan primary and secondary taskbars
                    var taskbarHwnds = new System.Collections.Generic.List<(IntPtr Hwnd, string Class)>();
                    Win32Native.EnumWindows((h, _) =>
                    {
                        string cls = Win32Native.GetWindowClassName(h);
                        if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                            taskbarHwnds.Add((h, cls));
                        return true;
                    }, IntPtr.Zero);

                    Console.WriteLine($"\nFound {taskbarHwnds.Count} taskbar window(s):");
                    foreach (var (hwnd, cls) in taskbarHwnds)
                    {
                        if (!Win32Native.GetWindowRect(hwnd, out var rect)) continue;
                        Console.WriteLine($"  [{cls}] Rect=({rect.Left},{rect.Top})-({rect.Right},{rect.Bottom})");

                        int midY = (rect.Top + rect.Bottom) / 2;
                        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        for (int x = rect.Left + 12; x < rect.Right - 12; x += 24)
                        {
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            var hit = detector.HitTest(new Point(x, midY));
                            sw.Stop();

                            if (hit.Kind != TaskbarHitKind.AppButton) continue;
                            string key = $"{hit.AppId}|{hit.ButtonName}|{hit.Bounds.Left}";
                            if (!seen.Add(key)) continue;

                            var identity = detector.ResolveTargetIdentity(hit, inspector, parentMap, procCache);
                            if (identity != null)
                            {
                                var audioMatch = audio.DiagnoseTargetMatch(identity, inspector, parentMap, procCache);
                                string audioText = audioMatch.MatchedCount > 0
                                    ? $"AUDIO MATCH [{audioMatch.MatchTier}]: {audioMatch.MatchedCount} sess, {(int)Math.Round((audioMatch.Volume ?? 0) * 100)}% on '{audioMatch.DeviceName}'"
                                    : "no active audio";
                                Console.WriteLine(
                                    $"    Button '{identity.DisplayName}' ({hit.Source}, {sw.ElapsedMilliseconds}ms)\n" +
                                    $"      AppId='{hit.AppId}' Rect=({hit.Bounds.Left},{hit.Bounds.Top},{hit.Bounds.Width}x{hit.Bounds.Height})\n" +
                                    $"      Resolve={identity.ResolutionMethod} PIDs=[{string.Join(",", identity.WindowPids)}] -> {audioText}");
                            }
                            else
                            {
                                Console.WriteLine($"    Button UNRESOLVED Name='{hit.ButtonName}' AppId='{hit.AppId}' ({sw.ElapsedMilliseconds}ms)");
                            }
                        }
                    }

                    Console.WriteLine("\n=== Self-Test Complete ===");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("SELF-TEST ERROR: " + ex);
                }
                finally
                {
                    done.Set();
                }
            });
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            done.Wait(TimeSpan.FromSeconds(15));
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);
    }

    internal sealed class VolumeControlContext : ApplicationContext
    {
        private readonly NotifyIcon _trayIcon;
        private readonly Icon? _appIcon;
        private readonly VolumeOSD _volumeOSD;
        private readonly Settings _settings;
        private readonly TaskbarVolumeCoordinator _coordinator;
        private readonly MouseHook _mouseHook;
        private readonly TaskbarRestartWatcher _restartWatcher;
        private readonly SynchronizationContext _uiSyncContext;

        public VolumeControlContext()
        {
            _uiSyncContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _settings = Settings.Load();

            _volumeOSD = new VolumeOSD();
            // Ensure handle exists on UI thread before first background notification
            _ = _volumeOSD.Handle;

            _coordinator = new TaskbarVolumeCoordinator(_settings, OnVolumeAdjustedFromWorker);
            _mouseHook = new MouseHook(_coordinator.IsPointInCachedAppButton);
            _mouseHook.TaskbarMouseWheel += OnTaskbarMouseWheel;
            _mouseHook.Install();

            _restartWatcher = new TaskbarRestartWatcher(() => _coordinator.NotifyTaskbarRecreated());

            _appIcon = LoadEmbeddedAppIcon();
            _trayIcon = new NotifyIcon
            {
                Icon = _appIcon ?? SystemIcons.Application,
                Text = "Taskbar Volume Control",
                Visible = true,
                ContextMenuStrip = CreateContextMenu()
            };

            if (_settings.ShowDebugOutput)
            {
                EnableDebugConsole();
            }
        }

        private void OnTaskbarMouseWheel(object? sender, MouseWheelEventArgs e)
        {
            _coordinator.EnqueueScroll(e.Location, e.Steps);
        }

        private void OnVolumeAdjustedFromWorker(VolumeAdjustmentResult result, Point cursorPoint)
        {
            if (!_settings.ShowOSD)
                return;

            _uiSyncContext.Post(_ =>
            {
                if (!_volumeOSD.IsDisposed)
                {
                    _volumeOSD.ShowVolume(result, cursorPoint);
                }
            }, null);
        }

        private ContextMenuStrip CreateContextMenu()
        {
            var menu = new ContextMenuStrip();

            // Volume step submenu
            var volumeStepMenu = new ToolStripMenuItem("Volume Step");
            foreach (int step in new[] { 1, 2, 3, 5, 10, 15, 20 })
            {
                int capturedStep = step;
                var item = new ToolStripMenuItem($"{capturedStep}%")
                {
                    Checked = _settings.GetVolumeStepPercent() == capturedStep
                };
                item.Click += (_, _) =>
                {
                    _settings.SetVolumeStepPercent(capturedStep);
                    _settings.Save();
                    _coordinator.UpdateSettings(_settings);
                    UpdateMenuChecks(volumeStepMenu, capturedStep);
                };
                volumeStepMenu.DropDownItems.Add(item);
            }
            menu.Items.Add(volumeStepMenu);

            menu.Items.Add(new ToolStripSeparator());

            // Show OSD toggle
            var osdItem = new ToolStripMenuItem("Show Volume Overlay (OSD)")
            {
                Checked = _settings.ShowOSD
            };
            osdItem.Click += (_, _) =>
            {
                _settings.ShowOSD = !_settings.ShowOSD;
                _settings.Save();
                _coordinator.UpdateSettings(_settings);
                osdItem.Checked = _settings.ShowOSD;
            };
            menu.Items.Add(osdItem);

            // Unmute on scroll up toggle
            var unmuteItem = new ToolStripMenuItem("Unmute When Scrolling Up")
            {
                Checked = _settings.UnmuteOnScrollUp
            };
            unmuteItem.Click += (_, _) =>
            {
                _settings.UnmuteOnScrollUp = !_settings.UnmuteOnScrollUp;
                _settings.Save();
                _coordinator.UpdateSettings(_settings);
                unmuteItem.Checked = _settings.UnmuteOnScrollUp;
            };
            menu.Items.Add(unmuteItem);

            // Empty taskbar -> Master Volume toggle
            var masterEmptyItem = new ToolStripMenuItem("Scroll Empty Taskbar / Tray = Master Volume")
            {
                Checked = _settings.ControlMasterOnEmptyTaskbar
            };
            masterEmptyItem.Click += (_, _) =>
            {
                _settings.ControlMasterOnEmptyTaskbar = !_settings.ControlMasterOnEmptyTaskbar;
                _settings.Save();
                _coordinator.UpdateSettings(_settings);
                masterEmptyItem.Checked = _settings.ControlMasterOnEmptyTaskbar;
            };
            menu.Items.Add(masterEmptyItem);

            menu.Items.Add(new ToolStripSeparator());

            // Auto-start with Windows
            var startupItem = new ToolStripMenuItem("Start With Windows")
            {
                Checked = _settings.StartWithWindows
            };
            startupItem.Click += (_, _) =>
            {
                bool target = !_settings.StartWithWindows;
                if (_settings.SetStartupWithWindows(target))
                {
                    _settings.Save();
                    startupItem.Checked = _settings.StartWithWindows;
                }
            };
            menu.Items.Add(startupItem);

            // Debug console toggle
            var debugItem = new ToolStripMenuItem("Show Debug Console")
            {
                Checked = _settings.ShowDebugOutput
            };
            debugItem.Click += (_, _) =>
            {
                _settings.ShowDebugOutput = !_settings.ShowDebugOutput;
                _settings.Save();
                _coordinator.UpdateSettings(_settings);
                debugItem.Checked = _settings.ShowDebugOutput;

                if (_settings.ShowDebugOutput)
                    EnableDebugConsole();
                else
                    Win32Native.FreeConsole();
            };
            menu.Items.Add(debugItem);

            menu.Items.Add(new ToolStripSeparator());

            // About
            menu.Items.Add("About", null, (_, _) =>
            {
                MessageBox.Show(
                    "Taskbar Volume Control v2.0\n\n" +
                    "Adjust per-application volume by scrolling over any taskbar button or hover preview.\n" +
                    "Uses native Windows UI Automation (CUIAutomation8), Shell Application Resolver, and multi-device WASAPI.\n\n" +
                    $"Current settings:\n" +
                    $"- Volume step: {_settings.GetVolumeStepPercent()}%\n" +
                    $"- Unmute on scroll up: {(_settings.UnmuteOnScrollUp ? "On" : "Off")}\n" +
                    $"- Empty taskbar master volume: {(_settings.ControlMasterOnEmptyTaskbar ? "On" : "Off")}\n" +
                    $"- Start with Windows: {(_settings.StartWithWindows ? "On" : "Off")}",
                    "About Taskbar Volume Control",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information
                );
            });

            menu.Items.Add("Exit", null, (_, _) => Application.Exit());
            return menu;
        }

        private void EnableDebugConsole()
        {
            Win32Native.AllocConsole();
            Console.WriteLine("=== Taskbar Volume Control v2.0 (OS-Native Engine) ===");
            Console.WriteLine($"Volume step: {_settings.GetVolumeStepPercent()}%");
            Console.WriteLine($"Empty taskbar master volume: {_settings.ControlMasterOnEmptyTaskbar}");
            Console.WriteLine("Hover any taskbar icon or thumbnail preview and scroll the wheel...");
            Console.WriteLine();
        }

        private static void UpdateMenuChecks(ToolStripMenuItem parentMenu, int selectedStep)
        {
            foreach (ToolStripMenuItem item in parentMenu.DropDownItems)
            {
                item.Checked = item.Text == $"{selectedStep}%";
            }
        }

        private static Icon? LoadEmbeddedAppIcon()
        {
            try
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                    return Icon.ExtractAssociatedIcon(exePath);
            }
            catch
            {
            }
            return null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _mouseHook.Dispose();
                _restartWatcher.Dispose();
                _coordinator.Dispose();
                _volumeOSD.Dispose();
                _trayIcon.Dispose();
                _appIcon?.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// Hidden message-only window that listens for explorer.exe's "TaskbarCreated" broadcast
        /// so UIA caches and AppResolver state reset seamlessly after an Explorer restart.
        /// </summary>
        private sealed class TaskbarRestartWatcher : NativeWindow, IDisposable
        {
            private readonly uint _taskbarCreatedMsg;
            private readonly Action _onRecreated;

            public TaskbarRestartWatcher(Action onRecreated)
            {
                _onRecreated = onRecreated;
                _taskbarCreatedMsg = Win32Native.RegisterWindowMessageW("TaskbarCreated");
                CreateHandle(new CreateParams { Caption = "TaskbarVolumeControl_Watcher" });
            }

            protected override void WndProc(ref Message m)
            {
                if (_taskbarCreatedMsg != 0 && m.Msg == (int)_taskbarCreatedMsg)
                {
                    _onRecreated();
                }
                base.WndProc(ref m);
            }

            public void Dispose()
            {
                if (Handle != IntPtr.Zero)
                {
                    DestroyHandle();
                }
            }
        }
    }
}
