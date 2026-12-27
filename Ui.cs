using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("מרכז הלפטופים")]
[assembly: AssemblyProduct("מרכז הלפטופים")]
[assembly: AssemblyVersion("0.6.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.7.2")]

namespace LaptopHub
{
    public static class Program
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();

        /// <summary>Windows 7 can lack .NET 4.5 (Windows 8 and later include it); say so instead of crashing.</summary>
        static bool NewEnough()
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
                return k != null && Convert.ToInt32(k.GetValue("Release", 0)) >= 378389;
        }

        [STAThread]
        static void Main(string[] args)
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (!NewEnough()) { Ui.Error(null, "במחשב הזה חסר רכיב של Windows.\nצריך להתקין את .NET Framework 4.8 מהאתר של Microsoft, ואז לפתוח שוב את התוכנה."); return; }
            bool agent = Array.IndexOf(args, "--agent") >= 0;
            try
            {
                Settings s = Settings.Load(Settings.DefaultFolder);
                if (!agent)
                {
                    using (StartForm f = new StartForm())
                    {
                        DialogResult r = f.ShowDialog();
                        if (r == DialogResult.Cancel) return;
                        agent = r == DialogResult.No;
                    }
                }
                if (agent) Application.Run(new ShareForm(s, true)); else Application.Run(new MainForm(s));
            }
            catch (Exception e) { Ui.Error(null, "התוכנה נתקלה בבעיה:\n" + e.Message); }
        }
    }

    public static class Ui // look and helpers
    {
        public static readonly Color Back = Color.FromArgb(243, 246, 251), Blue = Color.FromArgb(0, 95, 184), Dark = Color.FromArgb(28, 33, 44), Grey = Color.FromArgb(90, 98, 112);
        static float scale;
        public static int S(int v)
        {
            if (scale == 0) using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            return (int)Math.Round(v * scale);
        }
        public static Font F(float size, bool bold) { return new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular); }

        public static void Setup(Form f, string title, int w, int h)
        {
            f.Text = title; f.AutoScaleMode = AutoScaleMode.None; f.RightToLeft = RightToLeft.Yes;
            f.Font = F(11, false); f.BackColor = Back; f.ForeColor = Dark;
            f.ClientSize = new Size(S(w), S(h)); f.StartPosition = FormStartPosition.CenterScreen; f.Icon = AppIcon;
        }

        public static Button Btn(string text, bool primary, EventHandler click)
        {
            Button b = new Button();
            b.Text = text; b.AutoSize = true; b.AutoSizeMode = AutoSizeMode.GrowAndShrink; b.Padding = new Padding(S(10), S(4), S(10), S(4)); b.Margin = new Padding(S(4));
            b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderColor = primary ? Blue : Color.FromArgb(190, 198, 212);
            b.BackColor = primary ? Blue : Color.White; b.ForeColor = primary ? Color.White : Dark; b.Cursor = Cursors.Hand;
            if (click != null) b.Click += click;
            return b;
        }

        public static Label Lbl(string text, float size, bool bold, Color c)
        {
            Label l = new Label(); l.Text = text; l.Font = F(size, bold); l.ForeColor = c; l.TextAlign = ContentAlignment.MiddleCenter; l.UseMnemonic = false;
            return l;
        }

        public static Label Row(string text, float size, bool bold, Color c, int height)
        {
            Label l = Lbl(text, size, bold, c); l.Dock = DockStyle.Top; l.Height = S(height); return l;
        }

        public static FlowLayoutPanel Bar(DockStyle dock, params Control[] items)
        {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.Dock = dock; p.AutoSize = true; p.AutoSizeMode = AutoSizeMode.GrowAndShrink; p.Padding = new Padding(S(6)); p.BackColor = Color.White;
            p.Controls.AddRange(items); return p;
        }

        /// <summary>Docked controls stack in reverse order of adding; this keeps the reading order.</summary>
        public static void Stack(Control parent, params Control[] topToBottom)
        {
            for (int i = topToBottom.Length - 1; i >= 0; i--) parent.Controls.Add(topToBottom[i]);
        }

        const MessageBoxOptions Rtl = MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign;
        public static void Error(IWin32Window o, string m) { MessageBox.Show(o, m, "מרכז הלפטופים", MessageBoxButtons.OK, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1, Rtl); }
        public static void Info(IWin32Window o, string m) { MessageBox.Show(o, m, "מרכז הלפטופים", MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1, Rtl); }
        public static bool Ask(IWin32Window o, string m) { return MessageBox.Show(o, m, "מרכז הלפטופים", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, Rtl) == DialogResult.Yes; }

        public static string Explain(Exception e)
        {
            if (e is HubException) return e.Message;
            if (e is SocketException || e is EndOfStreamException || (e is IOException && e.InnerException is SocketException)) return "אין חיבור ללפטופ. ודא שהוא דולק, מחובר לאותו Wi-Fi ושהתוכנה פתוחה בו.";
            return e.Message;
        }

        public static void Post(Control c, Action a)
        {
            try { if (c.IsHandleCreated && !c.IsDisposed) c.BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        public static void Work(Control c, Action work, Action<Exception> done)
        {
            Thread t = new Thread(delegate()
            {
                Exception err = null;
                try { work(); } catch (Exception e) { err = e; }
                Post(c, delegate { done(err); });
            });
            t.IsBackground = true; t.Start();
        }

        public static string Size(long n)
        {
            if (n < 1024) return n + " B";
            if (n < 1024 * 1024) return (n / 1024.0).ToString("0") + " KB";
            if (n < 1024L * 1024 * 1024) return (n / 1048576.0).ToString("0.0") + " MB";
            return (n / 1073741824.0).ToString("0.00") + " GB";
        }

        public static string Downloads(string sub)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", sub);
        }

        static Icon icon;
        public static Icon AppIcon
        {
            get
            {
                if (icon != null) return icon;
                using (Bitmap b = new Bitmap(32, 32))
                {
                    using (Graphics g = Graphics.FromImage(b)) using (SolidBrush blue = new SolidBrush(Blue))
                    {
                        g.FillRectangle(blue, 4, 5, 24, 17); g.FillRectangle(Brushes.White, 7, 8, 18, 11); g.FillRectangle(blue, 1, 24, 30, 4);
                    }
                    icon = Icon.FromHandle(b.GetHicon());
                }
                return icon;
            }
        }
    }

    public class StartForm : Form
    {
        public StartForm()
        {
            Ui.Setup(this, "מרכז הלפטופים", 560, 400);
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; Padding = new Padding(Ui.S(30), Ui.S(15), Ui.S(30), Ui.S(15));
            Button main = Big("זה המחשב הראשי\nמכאן אראה את כל הלפטופים ואעבוד בהם", true, DialogResult.Yes);
            Button lap = Big("זה לפטופ שאני רוצה לחבר\nהמחשב הראשי יוכל לראות אותו ולשלוט בו", false, DialogResult.No);
            Panel gap = new Panel(); gap.Dock = DockStyle.Top; gap.Height = Ui.S(16);
            Label credit = Ui.Row("הרעיון והבקשה: Noam Ben Gal   |   נבנה על ידי Claude Code", 10, false, Ui.Grey, 26); credit.Dock = DockStyle.Bottom; Controls.Add(credit);
            Ui.Stack(this, Ui.Row("ברוך הבא!", 22, true, Ui.Blue, 60), Ui.Row("איזה מחשב זה?", 13, false, Ui.Grey, 45), main, gap, lap);
        }
        static Button Big(string t, bool primary, DialogResult r)
        {
            Button b = Ui.Btn(t, primary, null); b.AutoSize = false; b.Dock = DockStyle.Top; b.Height = Ui.S(100); b.Font = Ui.F(13, true); b.DialogResult = r; return b;
        }
    }

    /// <summary>The laptop side: shows the code and who is connected.</summary>
    public class ShareForm : Form
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "LaptopHub";
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint f);
        readonly Agent agent; readonly Label code, who; readonly NotifyIcon tray; readonly System.Windows.Forms.Timer timer;
        bool exit, told;

        public ShareForm(Settings s, bool listen)
        {
            Ui.Setup(this, "מרכז הלפטופים - הלפטופ הזה", 580, 500);
            MinimumSize = Size; MaximizeBox = false;
            agent = new Agent(s, Ui.Downloads("קבצים שהתקבלו"));
            code = Ui.Row("", 38, true, Ui.Blue, 90); code.RightToLeft = RightToLeft.No;
            who = Ui.Row("", 12, true, Ui.Dark, 60);
            string ip = "";
            foreach (IPAddress a in Dns.GetHostAddresses(Dns.GetHostName())) if (a.AddressFamily == AddressFamily.InterNetwork) ip += (ip == "" ? "" : "  ,  ") + a;
            CheckBox auto = new CheckBox(); auto.Text = "להפעיל לבד כשהמחשב נדלק"; auto.AutoSize = true; auto.Margin = new Padding(Ui.S(8)); auto.Checked = StartsWithWindows();
            auto.CheckedChanged += delegate { try { SetStart(auto.Checked); } catch (Exception e) { Ui.Error(this, e.Message); } };
            Ui.Stack(this,
                Ui.Row("הלפטופ מוכן לחיבור", 20, true, Ui.Dark, 60),
                Ui.Row("במחשב הראשי לחץ על +, בחר בלפטופ הזה והקלד את הקוד:", 12, false, Ui.Grey, 35),
                code,
                Ui.Row("הקוד מתחלף כל 10 דקות. מסור אותו רק למי שמותר לו לשלוט במחשב.", 10, false, Ui.Grey, 30),
                Ui.Row("שם הלפטופ: " + Environment.MachineName, 12, true, Ui.Dark, 35),
                Ui.Row("כתובת: " + ip, 10, false, Ui.Grey, 28),
                who);
            Controls.Add(Ui.Bar(DockStyle.Bottom,
                Ui.Btn("קוד חדש", false, delegate { agent.NewCode(); }),
                Ui.Btn("נתק עכשיו ובטל גישה", false, delegate { if (Ui.Ask(this, "לנתק את כל המחשבים ולבטל להם את הגישה?\nכדי להתחבר שוב יצטרכו קוד חדש.")) agent.ForgetAll(); }),
                auto));
            tray = new NotifyIcon(); tray.Icon = Ui.AppIcon; tray.Text = "מרכז הלפטופים";
            tray.DoubleClick += delegate { Back(); };
            ContextMenuStrip menu = new ContextMenuStrip(); menu.RightToLeft = RightToLeft.Yes;
            menu.Items.Add("פתח", null, delegate { Back(); });
            menu.Items.Add("יציאה והפסקת השיתוף", null, delegate { exit = true; Close(); });
            tray.ContextMenuStrip = menu;
            agent.Changed += delegate { Ui.Post(this, Refill); };
            agent.Noted += delegate(string t) { Ui.Post(this, delegate { tray.ShowBalloonTip(15000, "הודעה מהמחשב", t, ToolTipIcon.Info); }); };
            timer = new System.Windows.Forms.Timer(); timer.Interval = 1000; timer.Tick += delegate { Refill(); }; timer.Start();
            Refill();
            if (listen)
            {
                Load += delegate
                {
                    try { agent.Start(IPAddress.Any, Net.Port, Net.DiscoveryPort); tray.Visible = true; SetThreadExecutionState(0x80000003); }
                    catch (SocketException) { Ui.Error(this, "לא הצלחתי להתחיל. אולי התוכנה כבר פתוחה, ליד השעון למטה."); exit = true; Close(); }
                };
            }
        }

        void Refill()
        {
            string c = agent.Code; code.Text = c.Substring(0, 4) + " " + c.Substring(4);
            string[] v = agent.Viewers;
            who.Text = v.Length == 0 ? "אף אחד לא צופה במסך עכשיו" : "● צופה ושולט עכשיו: " + string.Join(", ", v);
            who.ForeColor = v.Length == 0 ? Ui.Grey : Color.Firebrick;
        }
        void Back() { Show(); WindowState = FormWindowState.Normal; Activate(); }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exit && tray.Visible && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true; Hide();
                if (!told) { told = true; tray.ShowBalloonTip(5000, "עדיין פועל", "הלפטופ נשאר זמין לחיבור. ליציאה: קליק ימני על הסמל ליד השעון.", ToolTipIcon.Info); }
                return;
            }
            timer.Stop(); tray.Visible = false; agent.Dispose(); base.OnFormClosing(e);
        }

        static bool StartsWithWindows() { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(RunName) != null; }
        static void SetStart(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --agent"); else k.DeleteValue(RunName, false);
        }
    }

    public class FrameHolder { public readonly object Gate = new object(); public Bitmap Bmp; }

    /// <summary>Paints the newest frame. When it has a link it also sends mouse and keyboard.</summary>
    public class ScreenView : Control
    {
        readonly FrameHolder holder; readonly HashSet<int> keys = new HashSet<int>();
        public string Overlay = "";
        public Action<int, ushort, ushort, int> MouseOut; public Action<ushort, bool, bool> KeyOut;
        DateTime lastMove;

        public ScreenView(FrameHolder h)
        {
            holder = h; BackColor = Color.FromArgb(20, 24, 32); ForeColor = Color.White;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        }

        public static Rectangle Fit(Size img, Size box)
        {
            if (img.Width < 1 || img.Height < 1 || box.Width < 1 || box.Height < 1) return Rectangle.Empty;
            double k = Math.Min((double)box.Width / img.Width, (double)box.Height / img.Height);
            int w = Math.Max(1, (int)(img.Width * k)), h = Math.Max(1, (int)(img.Height * k));
            return new Rectangle((box.Width - w) / 2, (box.Height - h) / 2, w, h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            lock (holder.Gate)
                if (holder.Bmp != null)
                {
                    e.Graphics.InterpolationMode = InterpolationMode.Bilinear; e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
                    e.Graphics.DrawImage(holder.Bmp, Fit(holder.Bmp.Size, ClientSize));
                }
            if (Overlay != "")
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(190, 20, 24, 32))) e.Graphics.FillRectangle(b, ClientRectangle);
                TextRenderer.DrawText(e.Graphics, Overlay, Font, ClientRectangle, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.RightToLeft | TextFormatFlags.NoPrefix);
            }
        }

        void Out(int action, MouseEventArgs e, int wheel)
        {
            if (MouseOut == null || action < 0) return;
            Size s; lock (holder.Gate) { if (holder.Bmp == null) return; s = holder.Bmp.Size; }
            Rectangle r = Fit(s, ClientSize);
            // a press on the black border is ignored, but a release must always arrive
            if (!r.Contains(e.Location) && (action == 1 || action == 3 || action == 5)) return;
            double x = (double)(e.X - r.X) / Math.Max(1, r.Width - 1), y = (double)(e.Y - r.Y) / Math.Max(1, r.Height - 1);
            MouseOut(action, (ushort)(Math.Max(0, Math.Min(1, x)) * 65535), (ushort)(Math.Max(0, Math.Min(1, y)) * 65535), wheel);
        }
        static int Act(MouseButtons b, bool down) { int a = b == MouseButtons.Left ? 1 : b == MouseButtons.Right ? 3 : b == MouseButtons.Middle ? 5 : -9; return down ? a : a + 1; }
        protected override void OnMouseDown(MouseEventArgs e) { if (MouseOut != null) Focus(); Out(Act(e.Button, true), e, 0); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { Out(Act(e.Button, false), e, 0); base.OnMouseUp(e); }
        protected override void OnMouseWheel(MouseEventArgs e) { Out(7, e, e.Delta); }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if ((DateTime.UtcNow - lastMove).TotalMilliseconds < 15) return;
            lastMove = DateTime.UtcNow; Out(0, e, 0);
        }

        public override bool PreProcessMessage(ref Message m) { return KeyOut == null && base.PreProcessMessage(ref m); }
        protected override void WndProc(ref Message m)
        {
            if (KeyOut != null && m.Msg >= 0x100 && m.Msg <= 0x109)
            {
                bool down = m.Msg == 0x100 || m.Msg == 0x104, up = m.Msg == 0x101 || m.Msg == 0x105;
                if (down || up)
                {
                    int vk = (int)(m.WParam.ToInt64() & 0xFF); bool ext = (m.LParam.ToInt64() & 0x1000000) != 0;
                    int id = vk | (ext ? 0x100 : 0);
                    if (down) keys.Add(id); else keys.Remove(id);
                    KeyOut((ushort)vk, down, ext);
                }
                m.Result = IntPtr.Zero; return;
            }
            base.WndProc(ref m);
        }
        protected override void OnLostFocus(EventArgs e)
        {
            if (KeyOut != null) foreach (int k in keys) KeyOut((ushort)(k & 0xFF), false, (k & 0x100) != 0);
            keys.Clear(); base.OnLostFocus(e);
        }
    }

    /// <summary>One laptop on the main screen.</summary>
    public class Tile : Panel
    {
        public readonly ScreenLink Link; public readonly FrameHolder Holder = new FrameHolder(); public ViewerForm Viewer;
        readonly ScreenView view; readonly Label title; readonly Button toggle;
        readonly Settings settings; public Settings Settings { get { return settings; } }
        int pending;
        public event Action<Tile> RemoveAsked; public event Action<Tile> FilesAsked; public event Action Changed; public event Action<Tile, string[]> Dropped;

        public Tile(Settings s, SavedPeer p)
        {
            settings = s; Link = new ScreenLink(s, p);
            Size = new Size(Ui.S(370), Ui.S(300)); Margin = new Padding(Ui.S(10)); BackColor = Color.White; AllowDrop = true;
            title = Ui.Row(p.Name, 12, true, Ui.Dark, 34);
            view = new ScreenView(Holder); view.Dock = DockStyle.Fill; view.Cursor = Cursors.Hand; view.Font = Ui.F(11, false);
            view.Click += delegate { if (Link.State == LinkState.On) OpenViewer(); else if (Link.State == LinkState.Off) Link.Start(); };
            toggle = Ui.Btn("חבר", true, delegate { if (Link.State == LinkState.Off) Link.Start(); else Link.Stop(); });
            FlowLayoutPanel bar = Ui.Bar(DockStyle.Bottom, toggle, Ui.Btn("ראה מסך", false, delegate { OpenViewer(); }),
                Ui.Btn("קבצים", false, delegate { if (FilesAsked != null) FilesAsked(this); }), Ui.Btn("הסר", false, delegate { if (RemoveAsked != null) RemoveAsked(this); }));
            bar.WrapContents = false;
            Controls.Add(view); Controls.Add(bar); Controls.Add(title);
            DragEnter += delegate(object o, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += delegate(object o, DragEventArgs e) { string[] f = (string[])e.Data.GetData(DataFormats.FileDrop); BeginInvoke((Action)delegate { if (Dropped != null) Dropped(this, f); }); };
            Link.Frame += OnFrame;
            Link.StateChanged += delegate { Ui.Post(this, Show_); };
            Show_();
        }

        void OnFrame(ScreenLink l, Bitmap b)
        {
            lock (Holder.Gate) { Bitmap old = Holder.Bmp; Holder.Bmp = b; if (old != null) old.Dispose(); }
            if (Interlocked.Exchange(ref pending, 1) == 1) return; // a repaint is already on its way
            Ui.Post(this, delegate { Interlocked.Exchange(ref pending, 0); view.Invalidate(); if (Viewer != null) Viewer.Redraw(); });
        }

        public void OpenViewer()
        {
            Link.Start();
            if (Viewer == null)
            {
                Viewer = new ViewerForm(this);
                Viewer.FormClosed += delegate { Viewer = null; Link.Big = false; };
                Link.Big = true; Viewer.Show(); Viewer.Full(); // the whole laptop screen at once
            }
            Viewer.Activate(); Show_();
        }
        public void AskFiles() { if (FilesAsked != null) FilesAsked(this); }

        void Show_()
        {
            string o = "";
            if (Link.State == LinkState.Off) o = "לא מחובר\nלחץ כאן כדי להתחבר";
            else if (Link.State == LinkState.Connecting) o = "מתחבר...";
            else if (Link.State == LinkState.Failed) o = Link.Error;
            else if (Link.Unavailable) o = "המכשיר נעול או מבקש אישור מנהל.\nפתח אותו במכשיר עצמו.";
            view.Overlay = o; view.Invalidate();
            title.Text = (Link.State == LinkState.On ? "🟢  " : "⚪  ") + Link.Peer.Name;
            toggle.Text = Link.State == LinkState.Off ? "חבר" : "נתק";
            if (Viewer != null) Viewer.SetOverlay(o);
            if (Changed != null) Changed();
        }

        protected override void Dispose(bool d)
        {
            if (d) { Link.Stop(); if (Viewer != null) Viewer.Close(); lock (Holder.Gate) { if (Holder.Bmp != null) Holder.Bmp.Dispose(); Holder.Bmp = null; } }
            base.Dispose(d);
        }
    }

    public class ViewerForm : Form
    {
        readonly ScreenView view; readonly BlockingCollection<Action> queue = new BlockingCollection<Action>(2000);
        FormWindowState before; bool full; readonly Button fullBtn;
        readonly FlowLayoutPanel bar; readonly System.Windows.Forms.Timer peek = new System.Windows.Forms.Timer(); DateTime barUntil;

        public ViewerForm(Tile t)
        {
            Ui.Setup(this, "עובד עכשיו ב: " + t.Link.Peer.Name, 1100, 700);
            view = new ScreenView(t.Holder); view.Dock = DockStyle.Fill; view.Font = Ui.F(16, false);
            ScreenLink l = t.Link;
            // input is sent from its own thread so a slow network never freezes the window
            view.MouseOut = delegate(int a, ushort x, ushort y, int w) { Q(delegate { l.Mouse(a, x, y, w); }); };
            view.KeyOut = delegate(ushort k, bool d, bool e) { Q(delegate { l.Key(k, d, e); }); };
            Thread th = new Thread(delegate() { foreach (Action a in queue.GetConsumingEnumerable()) a(); }); th.IsBackground = true; th.Start();
            fullBtn = Ui.Btn("מסך מלא", true, delegate { Full(); });
            bar = Ui.Bar(DockStyle.Top, fullBtn,
                Ui.Btn("תפריט התחל", false, delegate { Tap(0x5B); }),
                Ui.Btn("החלף חלון", false, delegate { Tap(0x5B, 0x09); }),
                Ui.Btn("מנהל המשימות", false, delegate { Tap(0x11, 0x10, 0x1B); }),
                Ui.Btn("החלף שפה", false, delegate { Tap(0x5B, 0x20); }),
                Ui.Btn("קבצים", false, delegate { t.AskFiles(); }),
                Ui.Btn("סגור", false, delegate { Close(); }), Hint());
            Controls.Add(view); Controls.Add(bar);
            // files both ways: dropped here they go to the laptop's desktop; dropped on the laptop's box they come to this desktop
            view.AllowDrop = true;
            view.DragEnter += delegate(object o, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            view.DragDrop += delegate(object o, DragEventArgs e) { string[] f = (string[])e.Data.GetData(DataFormats.FileDrop); BeginInvoke((Action)delegate { Transfer.Send(this, t.Settings, new List<SavedPeer> { l.Peer }, f, true); }); };
            Action<ScreenLink, List<FileItem>> dropped = delegate(ScreenLink x, List<FileItem> f) { Ui.Post(this, delegate { Transfer.Fetch(this, t.Settings, l.Peer, f); }); };
            l.FilesDropped += dropped; FormClosed += delegate { l.FilesDropped -= dropped; };
            peek.Interval = 100; peek.Tick += delegate { Peek(); };
            Shown += delegate { view.Focus(); }; Activated += delegate { view.Focus(); };
        }
        static Label Hint() { Label l = Ui.Lbl("הכפתורים מופיעים כשהעכבר למעלה באמצע", 10, false, Ui.Grey); l.AutoSize = true; l.Margin = new Padding(Ui.S(8), Ui.S(12), Ui.S(8), 0); return l; }
        void Q(Action a) { try { queue.TryAdd(a); } catch (InvalidOperationException) { } }
        void Tap(params int[] k)
        {
            foreach (int v in k) view.KeyOut((ushort)v, true, v == 0x5B);
            for (int i = k.Length - 1; i >= 0; i--) view.KeyOut((ushort)k[i], false, k[i] == 0x5B);
            view.Focus();
        }
        public void Full()
        {
            full = !full;
            if (full) { before = WindowState; WindowState = FormWindowState.Normal; FormBorderStyle = FormBorderStyle.None; WindowState = FormWindowState.Maximized; }
            else { FormBorderStyle = FormBorderStyle.Sizable; WindowState = before; }
            fullBtn.Text = full ? "צא ממסך מלא" : "מסך מלא";
            // full screen: the buttons float above the picture and hide, so the laptop's desktop fills everything
            if (full) { bar.Dock = DockStyle.None; bar.MaximumSize = new Size(ClientSize.Width, 0); bar.BringToFront(); barUntil = DateTime.UtcNow.AddSeconds(5); Peek(); }
            else { bar.MaximumSize = Size.Empty; bar.Dock = DockStyle.Top; bar.SendToBack(); bar.Visible = true; }
            peek.Enabled = full; view.Focus();
        }
        /// <summary>Shows the buttons while the mouse is at the middle of the top edge or on them.</summary>
        void Peek()
        {
            Point p = PointToClient(Cursor.Position);
            bool near = p.Y >= 0 && p.Y <= 2 && Math.Abs(p.X - ClientSize.Width / 2) < ClientSize.Width / 6;
            if (ActiveForm == this && (near || (bar.Visible && bar.Bounds.Contains(p)))) { DateTime t = DateTime.UtcNow.AddMilliseconds(700); if (t > barUntil) barUntil = t; }
            bool show = DateTime.UtcNow < barUntil;
            bar.Location = new Point((ClientSize.Width - bar.Width) / 2, 0);
            if (bar.Visible != show) { bar.Visible = show; if (!show) view.Focus(); }
        }
        public bool PictureFillsWindow { get { return view.Bounds == ClientRectangle; } }
        public void Redraw() { view.Invalidate(); }
        public void SetOverlay(string s) { view.Overlay = s; view.Invalidate(); }
        protected override void OnFormClosed(FormClosedEventArgs e) { peek.Dispose(); view.KeyOut = null; view.MouseOut = null; queue.CompleteAdding(); base.OnFormClosed(e); }
    }

    public class MainForm : Form
    {
        readonly Settings settings; readonly FlowLayoutPanel flow; readonly Label empty, status;

        public MainForm(Settings s)
        {
            settings = s; Ui.Setup(this, "מרכז הלפטופים", 1240, 760); MinimumSize = new Size(Ui.S(640), Ui.S(480));
            Button plus = Ui.Btn("+  הוסף מחשב או טלפון", true, delegate { AddLaptop(); }); plus.Font = Ui.F(13, true);
            FlowLayoutPanel bar = Ui.Bar(DockStyle.Top, plus,
                Ui.Btn("חבר את כולם", false, delegate { foreach (Tile t in Tiles()) t.Link.Start(); }),
                Ui.Btn("נתק את כולם", false, delegate { foreach (Tile t in Tiles()) t.Link.Stop(); }),
                Ui.Btn("שלח קובץ לכולם", false, delegate { SendToAll(); }),
                Ui.Btn("מוזיקה ואוזניות", false, delegate { new MusicForm().Show(); }));
            flow = new FlowLayoutPanel(); flow.Dock = DockStyle.Fill; flow.AutoScroll = true; flow.Padding = new Padding(Ui.S(10));
            empty = Ui.Lbl("עדיין אין מכשירים\n\n1. בלפטופ: פתח את התוכנה הזאת ובחר \"זה לפטופ שאני רוצה לחבר\"\nבטלפון או בטאבלט: פתח את האפליקציה והתחל שיתוף\n2. לחץ כאן למעלה על \"+ הוסף מחשב או טלפון\"", 14, false, Ui.Grey); empty.Dock = DockStyle.Fill;
            status = Ui.Lbl("", 10, false, Ui.Grey); status.Dock = DockStyle.Bottom; status.Height = Ui.S(30); status.BackColor = Color.White;
            Controls.Add(flow); Controls.Add(empty); Controls.Add(bar); Controls.Add(status);
            foreach (SavedPeer p in s.Laptops.ToArray()) AddTile(p);
            Update_();
        }

        public Tile[] Tiles() { List<Tile> l = new List<Tile>(); foreach (Control c in flow.Controls) if (c is Tile) l.Add((Tile)c); return l.ToArray(); }

        public Tile AddTile(SavedPeer p)
        {
            Tile t = new Tile(settings, p);
            t.Changed += Update_;
            t.FilesAsked += delegate(Tile x) { new FilesForm(settings, x.Link.Peer).Show(); };
            t.Dropped += delegate(Tile x, string[] f) { Send(new List<SavedPeer> { x.Link.Peer }, f); };
            t.RemoveAsked += delegate(Tile x)
            {
                if (!Ui.Ask(this, "להסיר את " + x.Link.Peer.Name + " מהרשימה?")) return;
                lock (settings.Gate) { settings.Laptops.RemoveAll(delegate(SavedPeer q) { return q.Id == x.Link.Peer.Id; }); settings.Save(); }
                BeginInvoke((Action)delegate { flow.Controls.Remove(x); x.Dispose(); Update_(); });
            };
            flow.Controls.Add(t); Update_(); return t;
        }

        void Update_()
        {
            Tile[] t = Tiles(); int on = 0; foreach (Tile x in t) if (x.Link.State == LinkState.On) on++;
            empty.Visible = t.Length == 0; flow.Visible = t.Length > 0;
            status.Text = t.Length == 0 ? "" : "מחוברים " + on + " מתוך " + t.Length + "   |   לחיצה על מסך מציגה את כולו ומאפשרת לעבוד בו. אפשר גם לגרור קובץ על לפטופ.";
        }

        void AddLaptop()
        {
            using (AddForm f = new AddForm(settings))
            {
                f.ShowDialog(this);
                foreach (SavedPeer p in f.Added)
                {
                    foreach (Tile old in Tiles()) if (old.Link.Peer.Id == p.Id) { flow.Controls.Remove(old); old.Dispose(); }
                    AddTile(p).Link.Start();
                }
            }
        }

        void SendToAll()
        {
            List<SavedPeer> l = new List<SavedPeer>(); foreach (Tile t in Tiles()) if (t.Link.State == LinkState.On) l.Add(t.Link.Peer);
            if (l.Count == 0) { Ui.Info(this, "אין לפטופ מחובר. לחץ קודם על \"חבר את כולם\"."); return; }
            using (OpenFileDialog d = new OpenFileDialog()) { d.Multiselect = true; d.Title = "בחר קבצים לשליחה"; if (d.ShowDialog(this) == DialogResult.OK) Send(l, d.FileNames); }
        }

        void Send(List<SavedPeer> to, string[] files) { Transfer.Send(this, settings, to, files); }
    }

    /// <summary>The + window: laptops on the Wi-Fi, then the code.</summary>
    public class AddForm : Form
    {
        readonly Settings settings; readonly ListView list; readonly Label state; readonly TextBox code, manual; readonly Button connect; bool busy;
        public readonly List<SavedPeer> Added = new List<SavedPeer>();

        public AddForm(Settings s)
        {
            settings = s; Ui.Setup(this, "הוספת מחשב או טלפון", 600, 560); StartPosition = FormStartPosition.CenterParent; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false;
            list = new ListView(); list.Dock = DockStyle.Fill; list.View = View.Details; list.FullRowSelect = true; list.MultiSelect = false; list.HideSelection = false; list.RightToLeftLayout = true; list.Font = Ui.F(13, false);
            list.Columns.Add("לפטופ", Ui.S(230)); list.Columns.Add("כתובת", Ui.S(160)); list.Columns.Add("מצב", Ui.S(150));
            state = Ui.Row("", 11, false, Ui.Grey, 34);
            code = new TextBox(); code.Font = Ui.F(20, true); code.Width = Ui.S(190); code.MaxLength = 11; code.TextAlign = HorizontalAlignment.Center; code.RightToLeft = RightToLeft.No;
            manual = new TextBox(); manual.Width = Ui.S(170); manual.RightToLeft = RightToLeft.No; manual.Margin = new Padding(Ui.S(4), Ui.S(8), Ui.S(4), Ui.S(4));
            connect = Ui.Btn("חבר", true, delegate { Pair(); }); connect.Font = Ui.F(14, true); AcceptButton = connect;
            Label l1 = Ui.Lbl("קוד מהמכשיר:", 13, true, Ui.Dark); l1.AutoSize = true; l1.Margin = new Padding(Ui.S(4), Ui.S(12), Ui.S(4), 0);
            Label l2 = Ui.Lbl("לא מופיע? הקלד את הכתובת שכתובה במכשיר:", 10, false, Ui.Grey); l2.AutoSize = true; l2.Margin = new Padding(Ui.S(4), Ui.S(12), Ui.S(4), 0);
            Controls.Add(list); Controls.Add(state);
            Controls.Add(Ui.Row("בחר מכשיר מהרשימה והקלד את הקוד שמופיע בו", 13, true, Ui.Dark, 45));
            Controls.Add(Ui.Bar(DockStyle.Bottom, l1, code, connect));
            Controls.Add(Ui.Bar(DockStyle.Bottom, l2, manual, Ui.Btn("חפש שוב", false, delegate { Search_(); })));
            Shown += delegate { Search_(); };
        }

        public void Fill(List<Found> f)
        {
            list.Items.Clear();
            foreach (Found x in f)
            {
                bool known = settings.Laptops.Exists(delegate(SavedPeer p) { return p.Id == x.Id; });
                ListViewItem i = new ListViewItem(new string[] { "💻 " + x.Name, x.Address, known ? "כבר ברשימה" : "מוכן לחיבור" }); i.Tag = x; list.Items.Add(i);
            }
            if (list.Items.Count > 0) { list.Items[0].Selected = true; code.Focus(); }
            state.Text = f.Count == 0 ? "לא נמצאו לפטופים. ודא שהתוכנה פתוחה בלפטופ ושהוא באותו Wi-Fi." : "נמצאו " + f.Count + " לפטופים";
        }

        void Search_()
        {
            if (busy) return; busy = true; state.Text = "מחפש לפטופים ב-Wi-Fi..."; List<Found> r = null;
            Ui.Work(this, delegate { r = Net.Discover(2500, Net.Broadcasts(), Net.DiscoveryPort); }, delegate(Exception e) { busy = false; if (e != null) state.Text = "החיפוש נכשל: " + e.Message; else Fill(r); });
        }

        void Pair()
        {
            if (busy) return;
            string host = manual.Text.Trim(); int port = Net.Port;
            if (host == "")
            {
                if (list.SelectedItems.Count == 0) { state.Text = "בחר קודם לפטופ מהרשימה."; return; }
                Found f = (Found)list.SelectedItems[0].Tag; host = f.Address; port = f.Port;
            }
            string c = code.Text.Replace(" ", "").Replace("-", "");
            if (c.Length != 8) { state.Text = "הקוד הוא 8 ספרות."; code.Focus(); return; }
            busy = true; connect.Enabled = false; state.Text = "מתחבר..."; SavedPeer p = null;
            Ui.Work(this, delegate { p = Client.Pair(settings, host, port, c); }, delegate(Exception e)
            {
                busy = false; connect.Enabled = true;
                if (e != null) { state.Text = Ui.Explain(e); code.SelectAll(); code.Focus(); return; }
                Added.Add(p); code.Text = ""; manual.Text = ""; state.Text = p.Name + " נוסף! אפשר להוסיף עוד אחד, או לסגור.";
                foreach (ListViewItem i in list.Items) if (((Found)i.Tag).Id == p.Id) i.SubItems[2].Text = "נוסף ✓";
            });
        }
    }

    /// <summary>Modal progress window for one job.</summary>
    public class TransferForm : Form
    {
        readonly Label what; readonly ProgressBar bar; volatile bool cancel; bool finished; Exception error; DateTime last;
        public bool Cancelled() { return cancel; }

        TransferForm(string title, Action<TransferForm> work)
        {
            Ui.Setup(this, title, 480, 170); StartPosition = FormStartPosition.CenterParent; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
            what = Ui.Row("מתחיל...", 11, false, Ui.Dark, 60); bar = new ProgressBar(); bar.Dock = DockStyle.Top; bar.Height = Ui.S(26); bar.Maximum = 1000; bar.RightToLeftLayout = true;
            Ui.Stack(this, what, bar); Controls.Add(Ui.Bar(DockStyle.Bottom, Ui.Btn("בטל", false, delegate { cancel = true; what.Text = "מבטל..."; })));
            Shown += delegate { Ui.Work(this, delegate { work(this); }, delegate(Exception e) { error = e; finished = true; Close(); }); };
        }
        protected override void OnFormClosing(FormClosingEventArgs e) { if (!finished) { cancel = true; e.Cancel = true; } base.OnFormClosing(e); }

        public void Report(string name, long done, long total)
        {
            if (done < total && (DateTime.UtcNow - last).TotalMilliseconds < 100) return;
            last = DateTime.UtcNow;
            Ui.Post(this, delegate { if (cancel) return; what.Text = name + "\n" + Ui.Size(done) + " מתוך " + Ui.Size(total); bar.Value = total == 0 ? 1000 : (int)(done * 1000 / total); });
        }

        public static bool Run(IWin32Window owner, string title, Action<TransferForm> work)
        {
            using (TransferForm f = new TransferForm(title, work))
            {
                f.ShowDialog(owner);
                if (f.error == null) return true;
                if (!(f.error is OperationCanceledException)) Ui.Error(owner, Ui.Explain(f.error));
                return false;
            }
        }
    }

    public static class Transfer
    {
        public static void Send(IWin32Window owner, Settings s, List<SavedPeer> to, string[] files, bool toDesktop = false)
        {
            List<string> bad = new List<string>(); int sent = 0; string at = "";
            bool ok = TransferForm.Run(owner, "שולח קבצים", delegate(TransferForm t)
            {
                foreach (SavedPeer p in to)
                {
                    try
                    {
                        using (FileLink l = new FileLink(s, p))
                            foreach (string f in files)
                            {
                                if (Directory.Exists(f)) { bad.Add(Path.GetFileName(f) + ": אי אפשר לשלוח תיקייה. כווץ אותה קודם ל-ZIP."); continue; }
                                string label = Path.GetFileName(f) + "  ←  " + p.Name;
                                at = l.Upload(f, delegate(long d, long n) { t.Report(label, d, n); }, t.Cancelled, toDesktop); sent++;
                            }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e) { bad.Add(p.Name + ": " + Ui.Explain(e)); }
                }
            });
            if (!ok) return;
            string m = sent == 0 ? "שום קובץ לא נשלח." : "נשלחו " + sent + " קבצים. " + (toDesktop && !at.Contains("קבצים שהתקבלו") ? "הם על שולחן העבודה של הלפטופ." : "בלפטופ הם בתיקייה: הורדות ← קבצים שהתקבלו.");
            if (bad.Count > 0) Ui.Error(owner, m + "\n\nלא הצליח:\n" + string.Join("\n", bad)); else Ui.Info(owner, m);
        }

        /// <summary>Files dragged on the laptop's screen come to this computer's desktop.</summary>
        public static void Fetch(IWin32Window owner, Settings s, SavedPeer from, List<FileItem> items)
        {
            List<FileItem> l = items.FindAll(delegate(FileItem f) { return !f.IsFolder; });
            string folders = l.Count == items.Count ? "" : "\nתיקיות לא עוברות. כווץ אותן קודם ל-ZIP.";
            if (l.Count == 0) { Ui.Info(owner, "שום קובץ לא הועבר." + folders); return; }
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            bool ok = TransferForm.Run(owner, "מעביר מ-" + from.Name, delegate(TransferForm t)
            {
                using (FileLink k = new FileLink(s, from))
                    foreach (FileItem f in l) { string n = f.Name; k.Download(f.Path, n, desk, delegate(long d, long z) { t.Report(n, d, z); }, t.Cancelled); }
            });
            if (ok) Ui.Info(owner, "הועברו " + l.Count + " קבצים. הם על שולחן העבודה של המחשב הזה." + folders);
        }
    }

    /// <summary>A short message to one device.</summary>
    public class NoteForm : Form
    {
        public NoteForm(Settings s, SavedPeer p)
        {
            Ui.Setup(this, "הודעה אל " + p.Name, 520, 280); StartPosition = FormStartPosition.CenterParent; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false;
            TextBox text = new TextBox(); text.Multiline = true; text.MaxLength = 1000; text.Dock = DockStyle.Fill; text.Font = Ui.F(14, false);
            Label state = Ui.Row("ההודעה תופיע במכשיר. שעון שמחובר לטלפון מציג אותה גם הוא.", 10, false, Ui.Grey, 40);
            Button send = null;
            send = Ui.Btn("שלח", true, delegate
            {
                string t = text.Text.Trim(); if (t == "") { state.Text = "כתוב קודם הודעה."; return; }
                send.Enabled = false; state.Text = "שולח...";
                Ui.Work(this, delegate { using (FileLink l = new FileLink(s, p)) l.Note(t); }, delegate(Exception e) { send.Enabled = true; state.Text = e == null ? "ההודעה נשלחה." : Ui.Explain(e); if (e == null) text.Text = ""; });
            });
            Controls.Add(text); Controls.Add(state); Controls.Add(Ui.Bar(DockStyle.Bottom, send));
            Shown += delegate { text.Focus(); };
        }
    }

    /// <summary>Headphones and speakers connected to this computer, and a way to the music.</summary>
    public class MusicForm : Form
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Caps { public ushort Maker, Product; public uint Driver; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; public uint Formats; public ushort Channels, Reserved; public uint Support; }
        [DllImport("winmm.dll")] static extern uint waveOutGetNumDevs();
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern uint waveOutGetDevCapsW(UIntPtr id, out Caps c, uint size);

        public static List<string> Devices()
        {
            List<string> l = new List<string>();
            for (uint i = 0; i < waveOutGetNumDevs(); i++) { Caps c; if (waveOutGetDevCapsW((UIntPtr)i, out c, (uint)Marshal.SizeOf(typeof(Caps))) == 0) l.Add(c.Name); }
            return l;
        }

        public MusicForm()
        {
            Ui.Setup(this, "מוזיקה ואוזניות", 900, 560); BackColor = Color.FromArgb(14, 18, 28);
            Label list = Ui.Lbl("", 18, true, Color.White); list.Dock = DockStyle.Fill;
            System.Windows.Forms.Timer clock = new System.Windows.Forms.Timer(); clock.Interval = 2000;
            EventHandler show = delegate { List<string> d = Devices(); list.Text = d.Count == 0 ? "אין אוזניות או רמקולים מחוברים" : "🎧  " + string.Join("\n🎧  ", d); };
            clock.Tick += show; clock.Start(); show(null, null); FormClosed += delegate { clock.Dispose(); };
            Controls.Add(list);
            Controls.Add(Ui.Row("האוזניות והרמקולים שמחוברים למחשב הזה", 13, false, Color.Silver, 60));
            Controls.Add(Ui.Bar(DockStyle.Bottom, Ui.Btn("פתח Spotify", true, delegate { Spotify(); }), Ui.Btn("חבר אוזניות Bluetooth", false, delegate { Bluetooth(); })));
        }
        void Open(string what) { try { System.Diagnostics.Process.Start(what); } catch (Exception e) { Ui.Error(this, "לא הצלחתי לפתוח: " + e.Message); } }
        void Spotify() { bool app; using (RegistryKey k = Registry.ClassesRoot.OpenSubKey("spotify")) app = k != null; Open(app ? "spotify:" : "https://open.spotify.com"); }
        void Bluetooth()
        {
            bool modern; using (RegistryKey k = Registry.ClassesRoot.OpenSubKey("ms-settings")) modern = k != null; // Windows 10 and 11
            if (modern) Open("ms-settings:bluetooth"); else try { System.Diagnostics.Process.Start("control.exe", "/name Microsoft.DevicesAndPrinters"); } catch (Exception e) { Ui.Error(this, e.Message); }
        }
    }

    public class FilesForm : Form
    {
        readonly Settings settings; readonly SavedPeer peer; readonly ListView list; readonly Label where; readonly Stack<string> back = new Stack<string>(); string path = ""; bool busy;

        public FilesForm(Settings s, SavedPeer p)
        {
            settings = s; peer = p; Ui.Setup(this, "הקבצים של " + p.Name, 820, 580); AllowDrop = true;
            list = new ListView(); list.Dock = DockStyle.Fill; list.View = View.Details; list.FullRowSelect = true; list.HideSelection = false; list.RightToLeftLayout = true;
            list.Columns.Add("שם", Ui.S(560)); list.Columns.Add("גודל", Ui.S(180));
            list.DoubleClick += delegate { if (list.SelectedItems.Count == 1) { FileItem f = (FileItem)list.SelectedItems[0].Tag; if (f.IsFolder) Go(f.Path, true); else Download(); } };
            where = Ui.Row("", 10, false, Ui.Grey, 30);
            Controls.Add(list); Controls.Add(where);
            Controls.Add(Ui.Bar(DockStyle.Top,
                Ui.Btn("→ חזרה", false, delegate { if (back.Count > 0 && !busy) Go(back.Pop(), false); }),
                Ui.Btn("הורד למחשב הזה", true, delegate { Download(); }),
                Ui.Btn("שלח קובץ ללפטופ", false, delegate { Upload(); }),
                Ui.Btn("העבר ללפטופ אחר", false, delegate { ToOther(); }),
                Ui.Btn("שלח הודעה", false, delegate { using (NoteForm f = new NoteForm(settings, peer)) f.ShowDialog(this); })));
            DragEnter += delegate(object o, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += delegate(object o, DragEventArgs e) { string[] f = (string[])e.Data.GetData(DataFormats.FileDrop); BeginInvoke((Action)delegate { Send(f); }); };
            Shown += delegate { Go("", false); };
        }

        void Go(string p, bool remember)
        {
            if (busy) return; busy = true; where.Text = "טוען..."; List<FileItem> r = null;
            Ui.Work(this, delegate { using (FileLink l = new FileLink(settings, peer)) r = l.List(p); }, delegate(Exception e)
            {
                busy = false;
                if (e != null) { where.Text = "לא הצלחתי לפתוח: " + Ui.Explain(e); return; }
                if (remember) back.Push(path); path = p; Fill(r);
            });
        }

        public void Fill(List<FileItem> r)
        {
            where.Text = path == "" ? "בחר תיקייה בלחיצה כפולה" : path;
            list.BeginUpdate(); list.Items.Clear();
            foreach (FileItem f in r) { ListViewItem i = new ListViewItem(new string[] { (f.IsFolder ? "📁 " : "📄 ") + f.Name, f.IsFolder ? "" : Ui.Size(f.Size) }); i.Tag = f; list.Items.Add(i); }
            list.EndUpdate();
        }

        List<FileItem> Chosen()
        {
            List<FileItem> l = new List<FileItem>(); foreach (ListViewItem i in list.SelectedItems) { FileItem f = (FileItem)i.Tag; if (!f.IsFolder) l.Add(f); }
            if (l.Count == 0) Ui.Info(this, "סמן קודם קובץ אחד או יותר (לא תיקייה).");
            return l;
        }

        List<string> Fetch(TransferForm t, List<FileItem> l, string folder)
        {
            List<string> got = new List<string>();
            using (FileLink k = new FileLink(settings, peer))
                foreach (FileItem f in l) { string n = f.Name; got.Add(k.Download(f.Path, n, folder, delegate(long d, long z) { t.Report(n, d, z); }, t.Cancelled)); }
            return got;
        }

        void Download()
        {
            List<FileItem> l = Chosen(); if (l.Count == 0) return;
            string folder = Ui.Downloads("קבצים מהלפטופים");
            if (TransferForm.Run(this, "מוריד מ-" + peer.Name, delegate(TransferForm t) { Fetch(t, l, folder); })) Ui.Info(this, "הסתיים. הקבצים בתיקייה: הורדות ← קבצים מהלפטופים.");
        }

        void Upload() { using (OpenFileDialog d = new OpenFileDialog()) { d.Multiselect = true; d.Title = "בחר קבצים לשליחה"; if (d.ShowDialog(this) == DialogResult.OK) Send(d.FileNames); } }
        void Send(string[] f) { Transfer.Send(this, settings, new List<SavedPeer> { peer }, f); }

        void ToOther()
        {
            List<FileItem> l = Chosen(); if (l.Count == 0) return;
            List<SavedPeer> others = settings.Laptops.FindAll(delegate(SavedPeer p) { return p.Id != peer.Id; });
            if (others.Count == 0) { Ui.Info(this, "צריך לפחות עוד לפטופ אחד ברשימה."); return; }
            ContextMenuStrip m = new ContextMenuStrip(); m.RightToLeft = RightToLeft.Yes; m.Font = Font;
            foreach (SavedPeer p in others) { SavedPeer to = p; m.Items.Add("העבר אל " + to.Name, null, delegate { Relay(l, to); }); }
            m.Show(Cursor.Position);
        }

        void Relay(List<FileItem> l, SavedPeer to)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "LaptopHub-" + Guid.NewGuid().ToString("N"));
            try
            {
                List<string> got = null;
                if (TransferForm.Run(this, "מעתיק מ-" + peer.Name, delegate(TransferForm t) { got = Fetch(t, l, tmp); })) Transfer.Send(this, settings, new List<SavedPeer> { to }, got.ToArray());
            }
            finally { try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch (IOException) { } }
        }
    }
}
