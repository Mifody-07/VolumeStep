using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace VolumeStep
{
    static class Program
    {
        delegate bool WindowVisitor(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumWindows(WindowVisitor callback, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder title, int size);

        static bool LegacyRunning()
        {
            string prefix = Path.Combine(Application.StartupPath, "volume_step.ahk") + " - AutoHotkey";
            bool found = false;
            var title = new StringBuilder(1024);
            EnumWindows(delegate(IntPtr window, IntPtr data) {
                if (GetWindowText(window, title, title.Capacity) > 0 &&
                    title.ToString().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) found = true;
                return !found;
            }, IntPtr.Zero);
            return found;
        }

        [STAThread]
        static void Main(string[] args)
        {
            bool restart = false;
            bool recovery = false;
            using (var single = new Mutex(false, @"Local\VolumeStep.CSharp.68cb3b2f"))
            {
                try { if (!single.WaitOne(0)) return; }
                catch (AbandonedMutexException) { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e) { Log.Error(e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e) {
                    Log.Write(e.ExceptionObject.ToString());
                };
                try
                {
                    if (LegacyRunning()) throw new InvalidOperationException("Сначала закройте VolumeStep на AutoHotkey через меню в трее.");
                    var settings = Settings.Load(Settings.StateFile);
                    using (var remote = new Remote())
                    using (var window = new Tray(settings, remote, Array.IndexOf(args, "--recovered") >= 0))
                    {
                        window.Start(Array.IndexOf(args, "--use-live") >= 0);
                        Application.Run();
                        restart = window.RestartRequested;
                        recovery = window.RecoveryRequested;
                    }
                }
                catch (Exception e)
                {
                    Log.Error(e);
                    MessageBox.Show(e.Message, "VolumeStep", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally { single.ReleaseMutex(); }
            }
            if (restart) Process.Start(Application.ExecutablePath, recovery ? "--recovered --use-live" : "");
        }
    }

    sealed class Tray : Form
    {
        [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint flags, uint key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
        readonly Settings settings;
        readonly Controller controller;
        readonly NotifyIcon icon;
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly Osd osd = new Osd();
        readonly ToolStripMenuItem startup, hardware;
        bool closed;
        public bool RestartRequested { get; private set; }
        public bool RecoveryRequested { get; private set; }

        public Tray(Settings settings, IMixer remote, bool recovered)
        {
            this.settings = settings;
            Text = "VolumeStep";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            menu.Font = SystemFonts.MenuFont;
            menu.Renderer = new CheckRenderer();
            menu.ShowCheckMargin = true;
            menu.ShowImageMargin = false;
            var show = Add("Показать громкость", ShowLevel);
            show.Font = new Font(menu.Font, FontStyle.Bold);
            hardware = Add("Аппаратный максимум", HardwareDialog);
            startup = Add("Запускать при входе в Windows", Startup.Toggle);
            menu.Items.Add(new ToolStripSeparator());
            Add("Перезапустить аудиодвижок", delegate { controller.Restart(); });
            Add("Перезапустить VolumeStep", delegate { RestartRequested = true; Application.ExitThread(); });
            Add("Выход", Application.ExitThread);
            menu.Opening += delegate {
                hardware.Text = "Аппаратный максимум: " + settings.Hardware + "%...";
                hardware.Enabled = !controller.ChangingHardware;
                try { startup.Checked = Startup.Enabled; }
                catch (Exception e) { Log.Error(e); startup.Checked = false; }
            };
            icon = new NotifyIcon {
                Icon = this.Icon,
                Text = "VolumeStep", ContextMenuStrip = menu
            };
            icon.MouseClick += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left) ShowLevel();
            };
            // One fresh process preserves the SDK's single Login/Logout rule.
            // Never start a chain of automatic relaunches if the driver stays broken.
            controller = new Controller(Handle, remote, settings, ShowLevel, SetStatus, delegate {
                if (recovered || RestartRequested) return;
                Log.Write("Repeated mixer API failures; reopening VolumeStep with a fresh Remote session");
                RecoveryRequested = RestartRequested = true;
                Application.ExitThread();
            });
        }

        ToolStripMenuItem Add(string text, Action action)
        {
            var item = new ToolStripMenuItem(text) { Padding = new Padding(0, menu.Font.Height / 4, 0, menu.Font.Height / 4) };
            item.Click += delegate {
                try { action(); }
                catch (Exception e)
                {
                    Log.Error(e);
                    icon.ShowBalloonTip(4000, "VolumeStep", e.Message, ToolTipIcon.Warning);
                }
            };
            menu.Items.Add(item);
            return item;
        }

        public void Start(bool useLive)
        {
            if (!RegisterHotKey(Handle, 1, 0, (uint)Keys.VolumeUp) ||
                !RegisterHotKey(Handle, 2, 0, (uint)Keys.VolumeDown))
                throw new InvalidOperationException("Клавиши громкости уже заняты другой программой.");
            controller.Start(useLive);
            icon.Visible = true;
            Log.Write("Started: volume=" + settings.Volume + ", mute=" + settings.Mute + ", hardware=" + settings.Hardware);
        }

        void SetStatus(string message)
        {
            string text = "VolumeStep - " + message;
            if (icon.Text != text) { icon.Text = text; Log.Write(message); }
        }

        protected override void WndProc(ref Message m)
        {
            if (!closed && controller != null)
            {
                if (m.Msg == 0x312) { controller.Key(m.WParam.ToInt32() == 1 ? 1 : -1); return; }
                if (m.Msg >= Notifications.Devices && m.Msg <= Notifications.Headphones)
                { controller.Notify(m.Msg); return; }
                if (m.Msg == 0x218 && m.WParam.ToInt32() == 18) controller.Resume();
                if (m.Msg == 0x16 && m.WParam != IntPtr.Zero) Shutdown();
            }
            base.WndProc(ref m);
        }

        void ShowLevel() { osd.Display(settings.Mute ? "Без звука" : "Громкость: " + settings.Volume); }

        void HardwareDialog()
        {
            using (var dialog = new Form {
                Text = "VolumeStep - UGREEN", Icon = this.Icon, FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false, MaximizeBox = false, TopMost = true,
                Font = SystemFonts.MessageBoxFont, StartPosition = FormStartPosition.Manual
            })
            {
                int unit = dialog.Font.Height;
                int width = unit * 27;
                dialog.ClientSize = new Size(width, unit * 12);
                var title = new Label { Text = "Громкость наушников при 100% в Windows:", AutoSize = true, Left = unit, Top = unit };
                var value = new Label { TextAlign = ContentAlignment.MiddleCenter, Top = unit * 2, Width = width, Height = unit * 2 };
                var bar = new TrackBar { Minimum = 6, Maximum = 100, TickFrequency = 10, Left = unit,
                    Top = unit * 4, Width = width - 2 * unit, Value = settings.Hardware };
                value.Text = bar.Value + "%";
                bar.ValueChanged += delegate { value.Text = bar.Value + "%"; };
                var hint = new Label { Text = "При применении звук плавно приглушится и вернётся.",
                    Left = unit, Width = width - 2 * unit, Top = 7 * unit, Height = 2 * unit };
                var apply = new Button { Text = "Применить", Top = 9 * unit, Left = width - 18 * unit,
                    Width = 8 * unit, Height = 2 * unit, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Отмена", Top = 9 * unit, Left = width - 9 * unit,
                    Width = 8 * unit, Height = 2 * unit, DialogResult = DialogResult.Cancel };
                dialog.Controls.AddRange(new Control[] { title, value, bar, hint, apply, cancel });
                dialog.AcceptButton = apply;
                dialog.CancelButton = cancel;
                var p = Cursor.Position;
                var area = Screen.FromPoint(p).WorkingArea;
                dialog.Location = new Point(Math.Max(area.Left, Math.Min(area.Right - dialog.Width, p.X)),
                    Math.Max(area.Top, Math.Min(area.Bottom - dialog.Height, p.Y - dialog.Height / 2)));
                if (dialog.ShowDialog() == DialogResult.OK) controller.ChangeHardware(bar.Value);
            }
        }

        void Shutdown()
        {
            if (closed) return;
            closed = true;
            if (IsHandleCreated) { UnregisterHotKey(Handle, 1); UnregisterHotKey(Handle, 2); }
            icon.Dispose();
            controller.Dispose();
            menu.Dispose();
            osd.Dispose();
            Log.Write("Stopped");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Shutdown();
            base.Dispose(disposing);
        }
    }

    sealed class Osd : Form
    {
        readonly System.Windows.Forms.Timer hide = new System.Windows.Forms.Timer { Interval = 1200 };
        readonly Label label;
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { var p = base.CreateParams; p.ExStyle |= 0x08000020; return p; }
        }
        public Osd()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Color.FromArgb(32,32,32);
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 14);
            label = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
            Controls.Add(label);
            ClientSize = new Size(Font.Height * 9, Font.Height * 2);
            hide.Tick += delegate { hide.Stop(); Hide(); };
        }
        public void Display(string value)
        {
            label.Text = value;
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Bottom - Height - Font.Height * 3);
            if (!Visible) Show();
            hide.Stop();
            hide.Start();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) hide.Dispose();
            base.Dispose(disposing);
        }
    }

    sealed class CheckRenderer : ToolStripSystemRenderer
    {
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            float s = Math.Min(e.Item.Height * .6f, e.Item.Font.GetHeight(e.Graphics));
            float x = Math.Max(3, e.ImageRectangle.Left + (e.ImageRectangle.Width - s) / 2);
            float y = e.ImageRectangle.Top + (e.ImageRectangle.Height - s) / 2;
            var state = e.Graphics.Save();
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(e.Item.Selected ? SystemColors.HighlightText : SystemColors.Highlight, s * .16f))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                e.Graphics.DrawLines(pen, new[] { new PointF(x + s * .12f, y + s * .52f),
                    new PointF(x + s * .39f, y + s * .78f), new PointF(x + s * .89f, y + s * .2f) });
            }
            e.Graphics.Restore(state);
        }
    }
}
