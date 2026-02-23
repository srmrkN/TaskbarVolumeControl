using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Diagnostics;

namespace TaskbarVolumeControl
{
    class VolumeOSD : Form
    {
        private const int DISPLAY_DURATION_MS = 1500;
        private const int FADE_DURATION_MS = 200;
        
        private Timer _hideTimer;
        private Timer _fadeTimer;
        private float _targetOpacity = 0.95f;
        private string _processName = "";
        private float _volumeLevel = 0f;
        private Icon? _processIcon;
        private bool _isMuted = false;

        public VolumeOSD()
        {
            // Window setup
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(30, 30, 30);
            
            Width = 320;
            Height = 100;
            
            // Position at bottom-right
            var screen = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(screen.Right - Width - 20, screen.Bottom - Height - 20);

            // Enable double buffering
            DoubleBuffered = true;
            
            // Make window click-through
            int exStyle = GetWindowLong(Handle, GWL_EXSTYLE);
            SetWindowLong(Handle, GWL_EXSTYLE, exStyle | WS_EX_LAYERED | WS_EX_TRANSPARENT);
            
            // Timers
            _hideTimer = new Timer { Interval = DISPLAY_DURATION_MS };
            _hideTimer.Tick += (s, e) => {
                _hideTimer.Stop();
                StartFadeOut();
            };
            
            _fadeTimer = new Timer { Interval = 16 }; // ~60fps
            _fadeTimer.Tick += FadeTimer_Tick;
            
            Opacity = 0;
        }

        public void ShowVolume(string processName, float volumeLevel, bool isMuted = false)
        {
            _processName = processName;
            _volumeLevel = Math.Clamp(volumeLevel, 0f, 1f);
            _isMuted = isMuted;
            
            // Try to get process icon
            try
            {
                var processes = Process.GetProcessesByName(processName);
                if (processes.Length > 0)
                {
                    var process = processes[0];
                    _processIcon = Icon.ExtractAssociatedIcon(process.MainModule?.FileName ?? "");
                }
            }
            catch
            {
                _processIcon = null;
            }

            // Reset and show
            _hideTimer.Stop();
            _fadeTimer.Stop();
            
            Opacity = 0;
            Show();
            
            _targetOpacity = 0.95f;
            _fadeTimer.Start();
            
            Invalidate();
            
            _hideTimer.Start();
        }

        private void StartFadeOut()
        {
            _targetOpacity = 0f;
            _fadeTimer.Start();
        }

        private void FadeTimer_Tick(object? sender, EventArgs e)
        {
            double step = 0.05;
            
            if (Math.Abs(Opacity - _targetOpacity) < step)
            {
                Opacity = _targetOpacity;
                _fadeTimer.Stop();
                
                if (_targetOpacity == 0)
                {
                    Hide();
                }
            }
            else
            {
                Opacity += (Opacity < _targetOpacity) ? step : -step;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            // Background with rounded corners
            using (var path = GetRoundedRect(ClientRectangle, 12))
            using (var brush = new SolidBrush(Color.FromArgb(240, 30, 30, 30)))
            {
                g.FillPath(brush, path);
            }

            // Border
            using (var path = GetRoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 12))
            using (var pen = new Pen(Color.FromArgb(100, 255, 255, 255), 1))
            {
                g.DrawPath(pen, path);
            }

            int leftMargin = 20;
            int currentX = leftMargin;

            // Draw icon
            if (_processIcon != null)
            {
                g.DrawIcon(_processIcon, new Rectangle(currentX, 20, 32, 32));
                currentX += 42;
            }

            // Draw process name
            using (var font = new Font("Segoe UI", 11f, FontStyle.Regular))
            using (var brush = new SolidBrush(Color.White))
            {
                g.DrawString(_processName, font, brush, currentX, 22);
            }

            // Draw volume percentage
            string volumeText = _isMuted ? "Muted" : $"{(int)(_volumeLevel * 100)}%";
            using (var font = new Font("Segoe UI", 10f, FontStyle.Regular))
            using (var brush = new SolidBrush(Color.FromArgb(200, 200, 200)))
            {
                var size = g.MeasureString(volumeText, font);
                g.DrawString(volumeText, font, brush, Width - size.Width - 20, 24);
            }

            // Draw volume bar
            int barY = 60;
            int barHeight = 6;
            int barWidth = Width - 40;
            int barX = 20;

            // Background bar
            using (var path = GetRoundedRect(new Rectangle(barX, barY, barWidth, barHeight), 3))
            using (var brush = new SolidBrush(Color.FromArgb(60, 60, 60)))
            {
                g.FillPath(brush, path);
            }

            // Volume bar
            if (!_isMuted && _volumeLevel > 0)
            {
                int fillWidth = (int)(barWidth * _volumeLevel);
                if (fillWidth > 0)
                {
                    using (var path = GetRoundedRect(new Rectangle(barX, barY, fillWidth, barHeight), 3))
                    {
                        // Gradient from blue to green
                        Color startColor = Color.FromArgb(0, 120, 215); // Windows blue
                        Color endColor = Color.FromArgb(16, 196, 166);  // Teal
                        
                        using (var brush = new LinearGradientBrush(
                            new Rectangle(barX, barY, barWidth, barHeight),
                            startColor,
                            endColor,
                            LinearGradientMode.Horizontal))
                        {
                            g.FillPath(brush, path);
                        }
                    }
                }
            }

            // Volume icon
            DrawVolumeIcon(g, barX + barWidth + 10, barY - 8, _volumeLevel, _isMuted);
        }

        private void DrawVolumeIcon(Graphics g, int x, int y, float volume, bool muted)
        {
            using (var pen = new Pen(Color.White, 2))
            {
                // Speaker
                Point[] speaker = new Point[]
                {
                    new Point(x, y + 8),
                    new Point(x + 4, y + 8),
                    new Point(x + 8, y + 4),
                    new Point(x + 8, y + 16),
                    new Point(x + 4, y + 12),
                    new Point(x, y + 12)
                };
                g.DrawPolygon(pen, speaker);

                if (muted)
                {
                    // X for muted
                    g.DrawLine(pen, x + 10, y + 6, x + 16, y + 14);
                    g.DrawLine(pen, x + 16, y + 6, x + 10, y + 14);
                }
                else
                {
                    // Sound waves
                    if (volume > 0.33f)
                    {
                        g.DrawArc(pen, x + 10, y + 6, 8, 8, -45, 90);
                    }
                    if (volume > 0.66f)
                    {
                        g.DrawArc(pen, x + 12, y + 4, 12, 12, -45, 90);
                    }
                }
            }
        }

        private GraphicsPath GetRoundedRect(Rectangle bounds, int radius)
        {
            int diameter = radius * 2;
            GraphicsPath path = new GraphicsPath();
            
            path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            
            return path;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_LAYERED = 0x80000;
        private const int WS_EX_TRANSPARENT = 0x20;
        private const int WS_EX_TOPMOST = 0x8;
        private const int WS_EX_TOOLWINDOW = 0x80;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hideTimer?.Dispose();
                _fadeTimer?.Dispose();
                _processIcon?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
