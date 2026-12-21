using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using TaskbarVolumeControl.Core;
using TaskbarVolumeControl.Native;

namespace TaskbarVolumeControl
{
    /// <summary>
    /// Non-activating, click-through, multi-monitor volume OSD overlay.
    /// Never steals window focus and smoothly updates without flickering during rapid scroll.
    /// </summary>
    internal sealed class VolumeOSD : Form
    {
        private const int DisplayDurationMs = 1500;
        private const double MaxOpacity = 0.94;

        private readonly Timer _hideTimer;
        private readonly Timer _fadeTimer;
        private readonly Dictionary<string, Icon?> _iconCache = new(StringComparer.OrdinalIgnoreCase);

        private double _targetOpacity;
        private string _displayName = "";
        private string? _subtitle;
        private float _volumeLevel;
        private Icon? _currentIcon;
        private bool _isMuted;

        public VolumeOSD()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(28, 28, 28);
            Width = 340;
            Height = 96;
            DoubleBuffered = true;

            _fadeTimer = new Timer { Interval = 16 };
            _fadeTimer.Tick += FadeTimer_Tick;

            _hideTimer = new Timer { Interval = DisplayDurationMs };
            _hideTimer.Tick += (_, _) =>
            {
                _hideTimer.Stop();
                _targetOpacity = 0.0;
                _fadeTimer.Start();
            };

            Opacity = 0;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Win32Native.WS_EX_LAYERED |
                              Win32Native.WS_EX_TRANSPARENT |
                              Win32Native.WS_EX_TOPMOST |
                              Win32Native.WS_EX_TOOLWINDOW |
                              Win32Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public void ShowVolume(VolumeAdjustmentResult result, Point cursorPoint)
        {
            _displayName = string.IsNullOrWhiteSpace(result.DisplayName) ? "Application" : result.DisplayName;
            _subtitle = result.IsNonDefaultDevice && !string.IsNullOrWhiteSpace(result.DeviceName)
                ? result.DeviceName
                : null;
            _volumeLevel = Math.Clamp(result.NewVolume, 0f, 1f);
            _isMuted = result.IsMuted;
            _currentIcon = GetCachedIcon(result.ExePath);

            // Position on the exact monitor where the user is scrolling
            var screen = Screen.FromPoint(cursorPoint);
            var area = screen.WorkingArea;
            int x = area.Right - Width - 20;
            int y = area.Bottom - Height - 20;
            if (Location.X != x || Location.Y != y)
            {
                Location = new Point(x, y);
            }

            _hideTimer.Stop();

            if (!Visible)
            {
                Opacity = 0;
                Win32Native.ShowWindow(Handle, Win32Native.SW_SHOWNOACTIVATE);
            }

            _targetOpacity = MaxOpacity;
            if (Opacity < MaxOpacity - 0.01)
            {
                _fadeTimer.Start();
            }

            Invalidate();
            _hideTimer.Start();
        }

        private Icon? GetCachedIcon(string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath))
                return null;

            if (_iconCache.TryGetValue(exePath, out var cached))
                return cached;

            if (_iconCache.Count > 64)
            {
                foreach (var ic in _iconCache.Values)
                    ic?.Dispose();
                _iconCache.Clear();
            }

            var extracted = ProcessInspector.ExtractSafeIcon(exePath);
            _iconCache[exePath] = extracted;
            return extracted;
        }

        private void FadeTimer_Tick(object? sender, EventArgs e)
        {
            const double step = 0.09;
            if (Math.Abs(Opacity - _targetOpacity) <= step)
            {
                Opacity = _targetOpacity;
                _fadeTimer.Stop();
                if (_targetOpacity <= 0.0)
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

            // Card background
            using (var path = GetRoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 12))
            using (var bgBrush = new SolidBrush(Color.FromArgb(245, 32, 32, 32)))
            using (var borderPen = new Pen(Color.FromArgb(75, 255, 255, 255), 1))
            {
                g.FillPath(bgBrush, path);
                g.DrawPath(borderPen, path);
            }

            int leftMargin = 18;
            int textX = leftMargin;

            // App icon
            if (_currentIcon != null)
            {
                g.DrawIcon(_currentIcon, new Rectangle(leftMargin, 18, 32, 32));
                textX += 42;
            }

            // Percentage text (right-aligned)
            int percent = (int)Math.Round(_volumeLevel * 100);
            string volumeText = _isMuted ? "Muted" : $"{percent}%";
            float pctWidth;
            using (var pctFont = new Font("Segoe UI Semibold", 10.5f, FontStyle.Regular))
            using (var pctBrush = new SolidBrush(_isMuted ? Color.FromArgb(235, 110, 110) : Color.FromArgb(220, 220, 220)))
            {
                var size = g.MeasureString(volumeText, pctFont);
                pctWidth = size.Width;
                g.DrawString(volumeText, pctFont, pctBrush, Width - size.Width - 18, 22);
            }

            // App display name (ellipsis-trimmed so it never overlaps percentage)
            float maxTitleWidth = Math.Max(40, Width - textX - pctWidth - 28);
            var titleRect = new RectangleF(textX, _subtitle != null ? 14 : 21, maxTitleWidth, 24);
            using (var titleFont = new Font("Segoe UI Semibold", 10.5f, FontStyle.Regular))
            using (var titleBrush = new SolidBrush(Color.White))
            using (var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(_displayName, titleFont, titleBrush, titleRect, fmt);
            }

            if (_subtitle != null)
            {
                var subRect = new RectangleF(textX, 36, maxTitleWidth, 18);
                using (var subFont = new Font("Segoe UI", 8.25f, FontStyle.Regular))
                using (var subBrush = new SolidBrush(Color.FromArgb(165, 165, 165)))
                using (var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                {
                    g.DrawString(_subtitle, subFont, subBrush, subRect, fmt);
                }
            }

            // Progress bar
            int barX = 18;
            int barY = 66;
            int barHeight = 6;
            int barWidth = Width - 62;

            using (var trackPath = GetRoundedRect(new Rectangle(barX, barY, barWidth, barHeight), 3))
            using (var trackBrush = new SolidBrush(Color.FromArgb(64, 64, 64)))
            {
                g.FillPath(trackBrush, trackPath);
            }

            if (!_isMuted && _volumeLevel > 0.001f)
            {
                int fillWidth = Math.Max(6, (int)Math.Round(barWidth * _volumeLevel));
                using (var fillPath = GetRoundedRect(new Rectangle(barX, barY, fillWidth, barHeight), 3))
                using (var gradBrush = new LinearGradientBrush(
                    new Rectangle(barX, barY, Math.Max(barWidth, 1), barHeight),
                    Color.FromArgb(0, 120, 212),
                    Color.FromArgb(16, 196, 166),
                    LinearGradientMode.Horizontal))
                {
                    g.FillPath(gradBrush, fillPath);
                }
            }

            DrawVolumeIcon(g, barX + barWidth + 10, barY - 7, _volumeLevel, _isMuted);
        }

        private static void DrawVolumeIcon(Graphics g, int x, int y, float volume, bool muted)
        {
            using var pen = new Pen(muted ? Color.FromArgb(235, 110, 110) : Color.White, 1.8f);
            Point[] speaker =
            {
                new Point(x, y + 7),
                new Point(x + 4, y + 7),
                new Point(x + 8, y + 3),
                new Point(x + 8, y + 15),
                new Point(x + 4, y + 11),
                new Point(x, y + 11)
            };
            g.DrawPolygon(pen, speaker);

            if (muted)
            {
                g.DrawLine(pen, x + 11, y + 5, x + 17, y + 13);
                g.DrawLine(pen, x + 17, y + 5, x + 11, y + 13);
            }
            else
            {
                if (volume > 0.01f)
                    g.DrawArc(pen, x + 9, y + 5, 7, 8, -45, 90);
                if (volume > 0.50f)
                    g.DrawArc(pen, x + 11, y + 2, 11, 14, -45, 90);
            }
        }

        private static GraphicsPath GetRoundedRect(Rectangle bounds, int radius)
        {
            int d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            var path = new GraphicsPath();
            if (d <= 0)
            {
                path.AddRectangle(bounds);
                return path;
            }

            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hideTimer.Dispose();
                _fadeTimer.Dispose();
                foreach (var ic in _iconCache.Values)
                    ic?.Dispose();
                _iconCache.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
