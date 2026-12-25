using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MagpieTalk
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main(string[] args)
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool first;
            using (var instance = new Mutex(true, @"Local\MagpieTalk.Dictation", out first))
            {
                if (!first)
                {
                    MessageBox.Show("已经在运行。双击托盘喜鹊图标可打开试写框。", "MagpieTalk");
                    return;
                }
                using (var tray = new Tray(Array.IndexOf(args, "--f8") >= 0))
                {
                    if (Array.IndexOf(args, "--show") >= 0) tray.OpenPad();
                    Application.Run(tray);
                }
            }
        }
    }

    internal sealed class Tray : ApplicationContext
    {
        private readonly Dictation session;
        private readonly Func<Keys, bool> keyDown;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 20 };
        private readonly Icon icon = Indicator.AppIcon();
        private readonly NotifyIcon trayIcon;
        private readonly System.Windows.Forms.Timer heartbeat = new System.Windows.Forms.Timer { Interval = 10000 };
        private readonly Magpie monitor = new Magpie();
        private readonly ToolStripMenuItem refresh = new ToolStripMenuItem();
        private readonly Color[] colors = { Color.DarkGoldenrod, Color.SeaGreen, Color.Firebrick, Color.Chocolate };
        private readonly string[] states = { "检测中", "已连接", "未连接", "转写异常" };
        private readonly Icon[] badges = new Icon[4];
        private string model = "读取中…", shortcutHint;
        private bool? online;
        private bool failed, checking, stopped;
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly ToolStripMenuItem pause = new ToolStripMenuItem("暂停听写");
        private readonly ToolStripMenuItem rightCtrl = new ToolStripMenuItem("右 Ctrl");
        private readonly ToolStripMenuItem alternate = new ToolStripMenuItem("F8");
        private WritingPad pad;
        private Keys shortcut;
        private readonly SpeechKey speechKey = new SpeechKey();
        private readonly bool real;
        private readonly ToolStripMenuItem copy = new ToolStripMenuItem("仅复制到剪贴板（所有窗口）") { CheckOnClick = true };
        private readonly ToolStripMenuItem smart = new ToolStripMenuItem("智能兼容：未识别时复制") { CheckOnClick = true };
        private readonly ToolStripMenuItem terminal = new ToolStripMenuItem("允许自动回填 Windows Terminal（含 Shell）") { CheckOnClick = true };
        private static readonly string Settings = Path.Combine(Application.StartupPath, "MagpieTalk.ini");

        internal Tray(bool useF8) : this(useF8,
            new Dictation(new Magpie(), () => new Microphone(), new Indicator()), Desktop.Down, true) { }

        internal Tray(bool useF8, Dictation dictation, Func<Keys, bool> readKey, bool production = false)
        {
            session = dictation;
            keyDown = readKey;
            real = production;
            session.OnHold = delegate { speechKey.Consumed = true; };
            terminal.Checked = session.Terminal = true;
            Keys initial = Keys.RControlKey;
            if (real && File.Exists(Settings))
            {
                try {
                    string[] lines = File.ReadAllLines(Settings);
                    if (lines.Length >= 2) {
                        initial = WritingPad.ParseKey(lines[0]);
                        copy.Checked = session.CopyOnly = lines[1] == "copy";
                        smart.Checked = session.Smart = lines[1] == "smart";
                        terminal.Checked = session.Terminal = lines[1] == "terminal" || session.Smart;
                    }
                } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            menu.Items.Add("设置与试写", null, delegate { OpenPad(); });
            var keys = new ToolStripMenuItem("按住说话");
            keys.DropDownItems.AddRange(new ToolStripItem[] { rightCtrl, alternate });
            keys.DropDownItems.Add("自定义…", null, delegate { OpenPad(); Bind(); });
            rightCtrl.Click += delegate { SetKey(Keys.RControlKey); };
            alternate.Click += delegate { SetKey(Keys.F8); };
            menu.Items.Add(keys);
            pause.Click += delegate { pause.Checked = !pause.Checked; RefreshState(); };
            menu.Items.Add(pause);
            copy.Click += delegate {
                smart.Checked = session.Smart = false;
                if (copy.Checked) terminal.Checked = session.Terminal = false;
                session.CopyOnly = copy.Checked;
                Save();
                RefreshState();
            };
            terminal.Click += delegate {
                smart.Checked = session.Smart = false;
                if (terminal.Checked) copy.Checked = session.CopyOnly = false;
                session.Terminal = terminal.Checked;
                Save();
                RefreshState();
            };
            menu.Items.Add(copy);
            menu.Items.Add(terminal);
            menu.Items.Add(refresh);
            menu.Items.Add(smart);
            smart.Click += delegate {
                session.Smart = smart.Checked;
                if (session.Smart) {
                    copy.Checked = session.CopyOnly = false;
                    terminal.Checked = session.Terminal = true;
                }
                Save(); RefreshState();
            };
            refresh.Click += delegate { CheckConnection(true); };
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出 MagpieTalk", null, delegate { ExitThread(); });
            trayIcon = new NotifyIcon { Icon = icon, ContextMenuStrip = menu };
            trayIcon.DoubleClick += delegate { OpenPad(); };
            timer.Tick += OnTick;
            SetKey(useF8 ? Keys.F8 : initial, false);
            trayIcon.Visible = true;
            session.OnTranscription = delegate(bool success) {
                failed = !success;
                if (success) online = true;
                RenderStatus();
                if (!success && real) CheckConnection(false);
            };
            if (real) {
                heartbeat.Tick += delegate { CheckConnection(false); };
                heartbeat.Start();
                CheckConnection(true);
            }
        }

        internal static int StatusIndex(bool? connected, bool error)
        {
            return !connected.HasValue ? 0 : !connected.Value ? 2 : error ? 3 : 1;
        }

        private async void CheckConnection(bool manual)
        {
            if (checking || stopped) return;
            checking = true;
            if (manual) { online = null; RenderStatus(); }
            try {
                await monitor.CheckAsync(CancellationToken.None);
                online = true;
            }
            catch (Exception) { online = false; }
            if (stopped) return;
            try { model = await System.Threading.Tasks.Task.Run((Func<string>)Magpie.SpeechModel); }
            catch (Exception) { model = "未读取到配置"; }
            checking = false;
            if (!stopped) RenderStatus();
        }

        private void RenderStatus()
        {
            if (stopped) return;
            int index = StatusIndex(online, failed);
            string label = "Magpie " + states[index];
            if (badges[index] == null) badges[index] = Indicator.StatusIcon(icon, colors[index]);
            trayIcon.Icon = badges[index];
            string tip = "MagpieTalk · " + label + " · " + shortcutHint;
            trayIcon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            refresh.Text = label + "  ·  刷新";
            if (pad == null || pad.IsDisposed) return;
            pad.Connection.Text = "●  " + label + "  ↻";
            pad.Connection.ForeColor = Color.FromArgb(colors[index].R * 3 / 4, colors[index].G * 3 / 4, colors[index].B * 3 / 4);
            pad.Connection.BackColor = Color.FromArgb(222 + colors[index].R / 8, 222 + colors[index].G / 8, 222 + colors[index].B / 8);
            pad.Model.Text = "语音模型   " + model;
        }

        internal ContextMenuStrip Menu { get { return menu; } }
        internal WritingPad Pad { get { return pad; } }

        internal void OpenPad()
        {
            if (pad == null || pad.IsDisposed)
            {
                pad = new WritingPad(icon);
                pad.Connection.Click += delegate { CheckConnection(true); pad.Editor.Focus(); };
                pad.SelectKey.Click += delegate { Bind(); };
                pad.Output.SelectionChangeCommitted += delegate {
                    copy.Checked = session.CopyOnly = pad.Output.SelectedIndex == 2;
                    smart.Checked = session.Smart = pad.Output.SelectedIndex == 3;
                    terminal.Checked = session.Terminal = pad.Output.SelectedIndex == 0 || session.Smart;
                    Save(); RefreshState(); pad.Editor.Focus();
                };
                pad.Quit.Click += delegate { ExitThread(); };
            }
            RefreshState();
            pad.Show();
            pad.WindowState = FormWindowState.Normal;
            pad.Activate();
            pad.Editor.Focus();
        }

        private void Bind()
        {
            timer.Stop();
            session.Cancel();
            speechKey.Dispose();
            using (var picker = new BindingDialog())
            {
                if (picker.ShowDialog(pad) == DialogResult.OK) SetKey(picker.Binding);
                else RefreshState();
            }
        }

        private void Save()
        {
            if (!real) return;
            try {
                File.WriteAllLines(Settings, new[] { shortcut.ToString(), session.Smart ? "smart" : session.CopyOnly ? "copy" : session.Terminal ? "terminal" : "edit" });
                return;
            } catch (IOException) { } catch (UnauthorizedAccessException) { }
            MessageBox.Show("无法保存设置，本次运行仍然有效。", "MagpieTalk");
        }

        private void SetKey(Keys key, bool save = true)
        {
            shortcut = key;
            rightCtrl.Checked = key == Keys.RControlKey;
            alternate.Checked = key == Keys.F8;
            RefreshState();
            if (save) Save();
            if (pad != null && !pad.IsDisposed && pad.Visible) pad.Editor.Focus();
        }

        private void RefreshState()
        {
            session.Cancel();
            if (real && !speechKey.Configure(pause.Checked ? Keys.None : shortcut))
            {
                shortcut = Keys.RControlKey;
                rightCtrl.Checked = true;
                alternate.Checked = false;
                session.Notify("快捷键不可用，已改用右 Ctrl", true);
            }
            string name = shortcut == Keys.RControlKey ? "右 Ctrl" : new KeysConverter().ConvertToString(shortcut);
            pause.Text = pause.Checked ? "恢复听写" : "暂停听写";
            shortcutHint = pause.Checked ? "已暂停" : "按住 " + name + (session.CopyOnly ? " 只复制" : " 说话");
            RenderStatus();
            if (pad != null && !pad.IsDisposed) {
                pad.Output.SelectedIndex = session.Smart ? 3 : session.CopyOnly ? 2 : session.Terminal ? 0 : 1;
                pad.UpdateKey(name, pause.Checked);
            }
            timer.Enabled = !pause.Checked;
        }

        private void OnTick(object sender, EventArgs args)
        {
            bool down = real && shortcut != Keys.RControlKey ? speechKey.Down : keyDown(shortcut);
            bool escape = keyDown(Keys.Escape);
            bool chord = (shortcut & Keys.Modifiers) != 0;
            if (down && chord && !SpeechKey.Matches(shortcut, keyDown)) speechKey.Down = down = false;
            bool conflict = chord ? keyDown(Keys.LButton) || keyDown(Keys.RButton) || keyDown(Keys.Return) || keyDown(Keys.Tab) : Desktop.ShortcutConflict(shortcut, keyDown);
            session.Tick(down, (down && conflict) || menu.Visible, escape);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                stopped = true;
                heartbeat.Dispose();
                monitor.Dispose();
                speechKey.Dispose();
                trayIcon.Visible = false;
                session.Dispose();
                if (pad != null) pad.Dispose();
                trayIcon.Dispose();
                foreach (var badge in badges) if (badge != null) badge.Dispose();
                menu.Dispose();
                icon.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class BindingDialog : Form
    {
        internal Keys Binding;
        private readonly Label prompt = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            Text = "请按单键或组合键，例如 Ctrl + Shift + J\n松开主键保存，Esc 取消" };
        internal BindingDialog()
        {
            Text = "录入听写快捷键";
            Font = new Font("Microsoft YaHei UI", 11);
            ClientSize = new Size(440, 130);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = false;
            Controls.Add(prompt);
        }
        protected override bool ProcessCmdKey(ref Message message, Keys data)
        {
            Keys main = data & Keys.KeyCode;
            if (main == Keys.Escape) { DialogResult = DialogResult.Cancel; return true; }
            if (Binding != Keys.None) return true;
            if (main == Keys.ControlKey || main == Keys.Menu || main == Keys.ShiftKey) return true;
            if (!SpeechKey.Allowed(data) || Desktop.Down(Keys.LWin) || Desktop.Down(Keys.RWin))
                prompt.Text = "此键不可用，请换一个。Esc 取消";
            else {
                Binding = data;
                prompt.Text = new KeysConverter().ConvertToString(data) + "   ·   松开主键保存";
            }
            return true;
        }
        protected override void OnKeyUp(KeyEventArgs args)
        {
            if (Binding != Keys.None && args.KeyCode == (Binding & Keys.KeyCode)) DialogResult = DialogResult.OK;
            base.OnKeyUp(args);
        }
    }

    internal sealed class TrialEditor : TextBox
    {
        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            if (message.Msg != 15 || TextLength != 0) return;
            using (var canvas = CreateGraphics())
            {
                float scale = canvas.DpiX / 96f;
                WritingPad.Waveform(canvas, ClientSize.Width / 2, ClientSize.Height / 2 - 15 * scale, scale, Color.FromArgb(130, 201, 174));
                TextRenderer.DrawText(canvas, "按住快捷键，试说一句话", Parent.Font,
                    new Rectangle(0, ClientSize.Height / 2 + (int)(15 * scale), ClientSize.Width, (int)(28 * scale)),
                    Color.FromArgb(99, 112, 110), TextFormatFlags.HorizontalCenter);
            }
        }
        protected override void OnTextChanged(EventArgs args)
        {
            base.OnTextChanged(args);
            Invalidate();
        }
    }

    internal sealed class WritingPad : Form
    {
        internal readonly TextBox Editor = new TrialEditor();
        private static readonly Color Accent = Color.FromArgb(0, 89, 72);
        private static readonly Color Muted = Color.FromArgb(86, 99, 98);
        internal static void Waveform(Graphics canvas, float center, float middle, float scale, Color color)
        {
            int[] heights = { 4, 12, 22, 10, 33, 17, 40, 24, 30, 14, 5 };
            canvas.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var pen = new Pen(color, 2.4f * scale))
            {
                pen.StartCap = pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                for (int index = 0; index < heights.Length; index++) {
                    float left = center + (index - 5) * 6 * scale;
                    float radius = heights[index] * scale / 2;
                    canvas.DrawLine(pen, left, middle - radius, left, middle + radius);
                }
            }
        }

        private static void Round(Control control, int diameter)
        {
            using (var path = new System.Drawing.Drawing2D.GraphicsPath()) {
                path.AddArc(0,0,diameter,diameter,180,90);
                path.AddArc(control.Width-diameter,0,diameter,diameter,270,90);
                path.AddArc(control.Width-diameter,control.Height-diameter,diameter,diameter,0,90);
                path.AddArc(0,control.Height-diameter,diameter,diameter,90,90);
                path.CloseFigure();
                control.Region = new Region(path);
            }
        }
        internal readonly Button Quit = new Button();
        private readonly Label title = new Label();
        internal readonly Button Connection = new Button { FlatStyle = FlatStyle.Flat, ForeColor = Color.White, Cursor = Cursors.Hand, AccessibleName = "刷新 Magpie 连接" };
        internal readonly Label Model = new Label { AutoEllipsis = true, UseMnemonic = false, ForeColor = Color.FromArgb(196,235,225) };
        internal readonly Button SelectKey = new Button { AccessibleName = "录入听写键" };
        internal readonly ComboBox Output = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "输出方式" };

        internal static Keys ParseKey(string name)
        {
            Keys key;
            if (Enum.TryParse(name, out key) && SpeechKey.Allowed(key)) return key;
            return Keys.RControlKey;
        }

        internal WritingPad(Icon icon)
        {
            Text = "MagpieTalk  ·  设置与试写";
            Icon = icon;
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            BackColor = Color.FromArgb(248, 249, 250);
            ForeColor = Color.FromArgb(29, 37, 36);
            ClientSize = new Size(736, 482);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            var logo = new Panel();
            logo.SetBounds(24,20,46,46);
            logo.Paint += delegate(object sender, PaintEventArgs args) {
                args.Graphics.DrawIcon(icon, logo.ClientRectangle);
            };
            title.SetBounds(80, 14, 380, 34);
            Connection.SetBounds(538, 26, 174, 34);
            Connection.FlatAppearance.BorderSize = 0;
            Model.SetBounds(81, 48, 447, 24);
            Model.ForeColor = Muted;
            Model.Font = new Font(Font.FontFamily, 9);
            Controls.AddRange(new Control[] { Connection, Model, logo });
            title.Font = new Font("Segoe UI", 16, FontStyle.Bold);
            var heading = new Font(Font, FontStyle.Bold);
            var keyLabel = new Label { Text = "听写快捷键", Font = heading };
            var modeLabel = new Label { Text = "输出方式", Font = heading };
            keyLabel.SetBounds(21,101,202,24);
            modeLabel.SetBounds(270,101,300,24);
            SelectKey.SetBounds(24,128,210,34);
            SelectKey.FlatStyle = FlatStyle.Flat;
            SelectKey.FlatAppearance.BorderSize = 0;
            SelectKey.Cursor = Cursors.Hand;
            SelectKey.AutoEllipsis = true;
            SelectKey.Padding = new Padding(25,0,25,0);
            SelectKey.Paint += delegate(object sender, PaintEventArgs args) {
                using (var glyph = new Font("Segoe MDL2 Assets", 12)) {
                    int inset = SelectKey.Height / 6;
                    TextRenderer.DrawText(args.Graphics,"\uE765",glyph,new Point(inset,inset),Muted);
                    TextRenderer.DrawText(args.Graphics,"\uE70F",glyph,new Point(SelectKey.Width-SelectKey.Height,inset),Muted);
                }
            };
            Output.SetBounds(273,131,439,30);
            Output.FlatStyle = FlatStyle.Flat;
            Output.Items.AddRange(new object[] { "自动回填 · 输入框 + Windows Terminal", "自动回填 · 仅普通输入框", "仅复制 · 手动粘贴" });
            Output.Items.Add("智能兼容 · 自动回填，未识别时复制");
            var hint = new Label { ForeColor = Muted, Font = Model.Font };
            hint.SetBounds(270,165,445,24);
            Output.SelectedIndexChanged += delegate {
                if (Output.SelectedIndex == 3) { hint.Text = "含 Windows Terminal。未识别时覆盖剪贴板，请手动粘贴。"; return; }
                hint.Text = Output.SelectedIndex == 2 ? "所有窗口只复制，会覆盖剪贴板。请自行粘贴。" : Output.SelectedIndex == 1 ? "只写入可编辑输入框，不写入终端。" : "终端包含普通命令行。请确认目标程序正在等待文本输入。";
            };
            var caption = new Label { Text = "试写区", Font = heading };
            caption.SetBounds(21,202,140,25);
            var guide = new Label { Text = "松开转写  ·  Esc 取消", ForeColor = Muted, TextAlign = ContentAlignment.TopRight, Font = Model.Font };
            guide.SetBounds(486,203,229,24);
            var frame = new Panel { BackColor = Color.White };
            frame.SetBounds(24,231,688,165);
            frame.Paint += delegate(object sender, PaintEventArgs args) {
                ControlPaint.DrawBorder(args.Graphics,frame.ClientRectangle,Editor.Focused ? Accent : Color.Silver,ButtonBorderStyle.Solid);
            };
            Editor.GotFocus += delegate { frame.Invalidate(); };
            Editor.LostFocus += delegate { frame.Invalidate(); };
            frame.Click += delegate { Editor.Focus(); };
            Editor.AccessibleName = "听写试写区";
            Editor.Multiline = true;
            Editor.SetBounds(12, 10, 664, 145);
            frame.Controls.Add(Editor);
            Editor.Font = new Font(Font.FontFamily, 12);
            Editor.BorderStyle = BorderStyle.None;
            Editor.TabIndex = 0;
            var note = new Label {
                Text = "✓   设置自动保存",
                ForeColor = Color.FromArgb(76, 97, 97), Font = new Font(Font.FontFamily, 9)
            };
            note.SetBounds(22, 439, 280, 26);
            Quit.SetBounds(476, 429, 98, 36);
            Quit.Text = "退出程序";
            var close = new Button { Text = "收起到托盘", BackColor = Color.FromArgb(16, 102, 89), ForeColor = Color.White };
            close.SetBounds(584, 429, 128, 36);
            close.BackColor = Accent;
            Load += delegate { Round(logo,logo.Width/4); Round(Connection,Connection.Height); Round(close,close.Height/3); };
            foreach (int top in new[] { 84, 412 }) Controls.Add(new Panel { BackColor = Color.Gainsboro, Bounds = new Rectangle(24, top, 688, 1) });
            Controls.Add(new Panel { BackColor = Color.Gainsboro, Bounds = new Rectangle(250, 103, 1, 80) });
            foreach (var button in new[] { Quit, close })
            {
                button.FlatStyle = FlatStyle.Flat;
                button.FlatAppearance.BorderSize = 0;
                button.Cursor = Cursors.Hand;
            }
            close.Click += delegate { Close(); };
            Controls.AddRange(new Control[] { frame, title, hint, note, Quit, close, SelectKey, Output, keyLabel, modeLabel, caption, guide });
            ActiveControl = Editor;
        }

        internal void UpdateKey(string name, bool paused)
        {
            title.Text = paused ? "MagpieTalk · 已暂停" : "MagpieTalk";
            SelectKey.Text = name;
        }
    }
}
