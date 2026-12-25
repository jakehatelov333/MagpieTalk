using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MagpieTalk
{
    internal sealed class Indicator : Form
    {
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int left, int top, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        private const uint NoActivate = 0x10, NoOwnerZOrder = 0x200, ShowWindow = 0x40, HideWindow = 0x80;
        private const uint NoMove = 0x02, NoSize = 0x01, NoZOrder = 0x04;
        private static readonly IntPtr TopmostWindow = new IntPtr(-1);

        private static readonly Color Mint = Color.FromArgb(86, 230, 189);
        private static readonly Color Amber = Color.FromArgb(255, 193, 104);
        private readonly float scale;
        private readonly Font label;
        private string message;
        private bool warning;
        private int level;
        private int previousSecond = -1;
        private readonly int[] levels = new int[12];

        internal static Icon AppIcon()
        {
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }

        internal static Icon StatusIcon(Icon sourceIcon, Color status)
        {
            using (var canvas = new Bitmap(32, 32))
            using (var graphics = Graphics.FromImage(canvas))
            using (var circle = new SolidBrush(status))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.DrawIcon(sourceIcon, new Rectangle(0, 0, 32, 32));
                graphics.FillEllipse(Brushes.White, 18, 18, 14, 14);
                graphics.FillEllipse(circle, 20, 20, 10, 10);
                IntPtr icon = canvas.GetHicon();
                try { using (var source = Icon.FromHandle(icon)) return (Icon)source.Clone(); }
                finally { DestroyIcon(icon); }
            }
        }

        internal Indicator()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(25, 32, 39);
            using (var graphics = Graphics.FromHwnd(IntPtr.Zero)) scale = graphics.DpiX / 96f;
            label = new Font("Microsoft YaHei UI", 14 * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle = (parameters.ExStyle & ~0x40000) | 0x08000000 | 0x80 | 0x20;
                return parameters;
            }
        }

        internal bool Presented { get { return IsHandleCreated && IsWindowVisible(Handle); } }

        internal void Dismiss()
        {
            if (Presented) SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, NoActivate | HideWindow | NoMove | NoSize | NoZOrder);
        }

        private int Pixels(int logical) { return (int)Math.Round(logical * scale); }

        internal void Present(string text, bool isWarning, bool recording)
        {
            message = text;
            warning = isWarning;
            level = recording ? 0 : -1;
            previousSecond = -1;
            Array.Clear(levels, 0, levels.Length);
            Rectangle area = Screen.FromHandle(Desktop.GetForegroundWindow()).WorkingArea;
            int width = recording ? Pixels(282) : TextRenderer.MeasureText(text, label).Width + Pixels(61);
            width = Math.Min(area.Width, Math.Max(width, Pixels(158)));
            int height = Pixels(48);
            using (var path = new GraphicsPath())
            {
                int diameter = Pixels(32);
                path.AddArc(0, 0, diameter, diameter, 180, 90);
                path.AddArc(width - diameter, 0, diameter, diameter, 270, 90);
                path.AddArc(width - diameter, height - diameter, diameter, diameter, 0, 90);
                path.AddArc(0, height - diameter, diameter, diameter, 90, 90);
                path.CloseFigure();
                Region = new Region(path);
            }
            if (!SetWindowPos(Handle, TopmostWindow, area.Left + (area.Width - width) / 2,
                area.Bottom - Pixels(108), width, height, NoActivate | NoOwnerZOrder | ShowWindow))
                throw new InvalidOperationException("无法显示听写状态");
            Invalidate();
        }

        internal void Meter(int peak, int seconds)
        {
            if (previousSecond != seconds)
            {
                previousSecond = seconds;
                message = "正在听   " + (seconds / 60) + ":" + (seconds % 60).ToString("D2") +
                    (seconds >= Wave.RecordingSeconds - 10 ? "    5 分钟自动转写" : "    松开转写");
            }
            level = Math.Min(22, (int)(Math.Sqrt(peak / 12000.0) * 22));
            Array.Copy(levels, 1, levels, 0, levels.Length - 1);
            levels[levels.Length - 1] = level;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            var graphics = args.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(warning ? Amber : Mint))
            {
                graphics.FillEllipse(brush, Pixels(18), Pixels(20), Pixels(8), Pixels(8));
                if (level >= 0)
                {
                    for (int index = 0; index < levels.Length; index++)
                    {
                        int height = Pixels(3 + levels[index]);
                        graphics.FillRectangle(brush, Width - Pixels(77 - index * 5), (Height - height) / 2, Pixels(3), height);
                    }
                }
            }
            var textArea = new Rectangle(Pixels(36), 0, Width - Pixels(level >= 0 ? 118 : 49), Height);
            TextRenderer.DrawText(graphics, message, label, textArea, Color.White,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            base.OnPaint(args);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) label.Dispose();
            base.Dispose(disposing);
        }
    }
}
