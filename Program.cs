using System;
using System.Windows.Forms;

namespace TaskbarVolumeControl
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            
            Application.Run(new VolumeControlContext());
        }
    }

    class VolumeControlContext : ApplicationContext
    {
        private readonly NotifyIcon _trayIcon;
        private readonly MouseHook _mouseHook;
        private readonly TaskbarHelper _taskbarHelper;
        private readonly VolumeController _volumeController;
        private readonly VolumeOSD _volumeOSD;
        private readonly Settings _settings;

        public VolumeControlContext()
        {
            _settings = Settings.Load();
            
            _trayIcon = new NotifyIcon
            {
                Icon = System.Drawing.SystemIcons.Application,
                Text = "Taskbar Volume Control",
                Visible = true,
                ContextMenuStrip = CreateContextMenu()
            };

            _volumeOSD = new VolumeOSD();
            _volumeController = new VolumeController(_settings);
            _volumeController.SetOSD(_volumeOSD);
            _taskbarHelper = new TaskbarHelper(_settings);
            _mouseHook = new MouseHook();
            _mouseHook.MouseWheel += OnMouseWheel;
            _mouseHook.Install();
            
            if (_settings.ShowDebugOutput)
            {
                AllocConsole();
                Console.WriteLine("=== Taskbar Volume Control Started ===");
                Console.WriteLine($"Volume step: {_settings.GetVolumeStepPercent()}%");
                Console.WriteLine($"Throttle: {_settings.ThrottleMs}ms");
                Console.WriteLine();
            }
        }

        private ContextMenuStrip CreateContextMenu()
        {
            var menu = new ContextMenuStrip();
            
            // Volume step submenu
            var volumeStepMenu = new ToolStripMenuItem("Volume Step");
            foreach (int step in new[] { 1, 2, 3, 5, 10, 15, 20 })
            {
                var item = new ToolStripMenuItem($"{step}%");
                item.Checked = (_settings.GetVolumeStepPercent() == step);
                item.Click += (s, e) => {
                    _settings.SetVolumeStepPercent(step);
                    _settings.Save();
                    _volumeController.UpdateSettings(_settings);
                    UpdateMenuChecks(volumeStepMenu, step);
                    _trayIcon.ShowBalloonTip(1000, "Settings Updated", 
                        $"Volume step set to {step}%", ToolTipIcon.Info);
                };
                volumeStepMenu.DropDownItems.Add(item);
            }
            menu.Items.Add(volumeStepMenu);
            
            menu.Items.Add(new ToolStripSeparator());
            
            // Debug output toggle
            var debugItem = new ToolStripMenuItem("Show Debug Console");
            debugItem.Checked = _settings.ShowDebugOutput;
            debugItem.Click += (s, e) => {
                _settings.ShowDebugOutput = !_settings.ShowDebugOutput;
                _settings.Save();
                debugItem.Checked = _settings.ShowDebugOutput;
                
                if (_settings.ShowDebugOutput)
                {
                    AllocConsole();
                    Console.WriteLine("Debug console enabled");
                }
                else
                {
                    FreeConsole();
                }
            };
            menu.Items.Add(debugItem);
            
            menu.Items.Add(new ToolStripSeparator());
            
            // About
            menu.Items.Add("About", null, (s, e) => {
                MessageBox.Show(
                    $"Taskbar Volume Control\n\n" +
                    $"Adjust application volume by scrolling over taskbar buttons.\n\n" +
                    $"Current settings:\n" +
                    $"- Volume step: {_settings.GetVolumeStepPercent()}%\n" +
                    $"- Throttle: {_settings.ThrottleMs}ms",
                    "About",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information
                );
            });
            
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (s, e) => Application.Exit());
            
            return menu;
        }

        private void UpdateMenuChecks(ToolStripMenuItem parentMenu, int selectedStep)
        {
            foreach (ToolStripMenuItem item in parentMenu.DropDownItems)
            {
                item.Checked = item.Text == $"{selectedStep}%";
            }
        }

        private void OnMouseWheel(object? sender, MouseWheelEventArgs e)
        {
            var processId = _taskbarHelper.GetProcessIdFromTaskbarButton(e.Location);
            if (processId > 0)
            {
                _volumeController.AdjustVolume(processId, e.Delta > 0);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _mouseHook?.Dispose();
                _volumeController?.Dispose();
                _volumeOSD?.Dispose();
                _trayIcon?.Dispose();
            }
            base.Dispose(disposing);
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool AllocConsole();

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool FreeConsole();
    }
}
