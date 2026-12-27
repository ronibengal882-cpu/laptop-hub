using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LaptopHub
{
    /// <summary>Runs on each laptop: answers discovery, checks logins, shares screen and files.</summary>
    public class Agent : IDisposable
    {
        readonly Settings settings;
        readonly X509Certificate2 cert;
        readonly string fingerprint, receiveFolder;
        readonly List<Channel> live = new List<Channel>();
        readonly Dictionary<Channel, string> viewers = new Dictionary<Channel, string>();
        readonly SemaphoreSlim logins = new SemaphoreSlim(8);
        readonly object gate = new object();
        TcpListener listener;
        UdpClient udp;
        volatile bool stopped;
        string code; DateTime codeUntil; int wrong;

        public event Action Changed;
        public event Action<string> Noted; // a short message typed on the main computer
        public int Port;

        public Agent(Settings s, string receiveTo)
        {
            settings = s; receiveFolder = receiveTo;
            cert = s.GetCertificate();
            fingerprint = Crypto.Fingerprint(cert.RawData);
            NewCode();
        }

        public string Id { get { return fingerprint; } }

        public string Code
        {
            get { lock (gate) { if (DateTime.UtcNow > codeUntil) MakeCode(); return code; } }
        }
        public void NewCode() { lock (gate) MakeCode(); Raise(); }
        void MakeCode() { code = Crypto.NewCode(); codeUntil = DateTime.UtcNow.AddMinutes(10); wrong = 0; }

        public string[] Viewers { get { lock (gate) return new List<string>(viewers.Values).ToArray(); } }
        void Raise() { Action c = Changed; if (c != null) c(); }

        public void Start(IPAddress bind, int port, int discoveryPort)
        {
            listener = new TcpListener(bind, port);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Run(AcceptLoop);
            udp = new UdpClient(new IPEndPoint(bind, discoveryPort));
            Run(DiscoveryLoop);
        }

        static void Run(ThreadStart f) { Thread t = new Thread(f); t.IsBackground = true; t.Start(); }

        void DiscoveryLoop()
        {
            byte[] answer = Encoding.UTF8.GetBytes(Net.Reply + "\n" + fingerprint + "\n" + Net.Clean(Environment.MachineName) + "\n" + Port);
            while (!stopped)
            {
                try
                {
                    IPEndPoint from = null;
                    byte[] q = udp.Receive(ref from);
                    if (Encoding.UTF8.GetString(q) == Net.Ask) udp.Send(answer, answer.Length, from);
                }
                catch (SocketException) { if (!stopped) Thread.Sleep(50); }
                catch (ObjectDisposedException) { return; }
            }
        }

        void AcceptLoop()
        {
            while (!stopped)
            {
                TcpClient t;
                try { t = listener.AcceptTcpClient(); }
                catch { if (stopped) return; Thread.Sleep(50); continue; }
                if (!logins.Wait(0)) { t.Close(); continue; }
                Run(delegate { Serve(t); });
            }
        }

        void Serve(TcpClient t)
        {
            Channel ch = null; bool waiting = true;
            try
            {
                string purpose, id, name = "";
                // A peer that stalls during login is cut off, so it cannot hold a login slot forever.
                using (System.Threading.Timer cut = new System.Threading.Timer(delegate { try { t.Close(); } catch { } }, null, 25000, Timeout.Infinite))
                {
                    ch = Channel.Accept(t, cert);
                    if (!Login(ch, out purpose, out id, out name)) return;
                    cut.Change(Timeout.Infinite, Timeout.Infinite);
                }
                logins.Release(); waiting = false;
                ch.LoggedIn();
                lock (gate) { if (stopped) return; live.Add(ch); if (purpose == "screen") viewers[ch] = name; }
                // access may have been revoked between login and registration
                lock (settings.Gate) if (!settings.Controllers.Exists(delegate(SavedPeer p) { return p.Id == id; })) return;
                Raise();
                if (purpose == "screen") new ScreenServer(ch).Run();
                else if (purpose == "files") new FileServer(ch, receiveFolder, delegate(string x) { Action<string> h = Noted; if (h != null) h(name + ": " + x); }).Run();
            }
            catch (Exception) { /* a dropped connection ends this client only */ }
            finally
            {
                if (waiting) logins.Release();
                if (ch != null) { lock (gate) { live.Remove(ch); viewers.Remove(ch); } ch.Dispose(); }
                t.Close();
                Raise();
            }
        }

        bool Login(Channel ch, out string purpose, out string id, out string name)
        {
            BinaryReader r = ch.Expect(Msg.Hello);
            bool pair = r.ReadBoolean(); purpose = r.ReadString(); id = r.ReadString(); name = Net.Clean(r.ReadString());
            byte[] cn = r.ReadBytes(32), sn = Crypto.Random(32), salt = Crypto.Random(16);
            if (cn.Length != 32 || id.Length != 32) return false;
            ch.Send(Msg.Challenge, delegate(BinaryWriter w) { w.Write(sn); w.Write(salt); });
            byte[] tr = Transcript(pair, purpose, id, name, cn, sn, salt, fingerprint);

            byte[] key = null; string used = null; string peerId = id;
            if (pair) { used = Code; key = Crypto.CodeKey(used, salt); }
            else lock (settings.Gate)
            {
                SavedPeer p = settings.Controllers.Find(delegate(SavedPeer x) { return x.Id == peerId; });
                if (p != null) key = Crypto.Unprotect(p.Token);
            }
            byte[] proof = ch.Expect(Msg.Proof).ReadBytes(32);
            bool ok = key != null && Crypto.Same(proof, Crypto.Proof(key, "client", tr));
            if (pair) lock (gate)
            {
                // the code works once, and five wrong guesses replace it
                if (code != used || DateTime.UtcNow > codeUntil) ok = false;
                if (ok || ++wrong >= 5) MakeCode();
            }
            if (!ok)
            {
                if (pair) Raise();
                ch.Send(Msg.Reject, delegate(BinaryWriter w) { w.Write(pair ? "הקוד לא נכון או שפג תוקפו. בדוק את הקוד שמופיע בלפטופ." : "הלפטופ לא מזהה את המחשב הזה. הסר אותו והוסף מחדש עם קוד."); });
                return false;
            }
            byte[] token = new byte[0];
            if (pair)
            {
                token = Crypto.Random(32);
                SavedPeer p = new SavedPeer(); p.Id = id; p.Name = name; p.Token = Crypto.Protect(token);
                lock (settings.Gate) { settings.Controllers.RemoveAll(delegate(SavedPeer x) { return x.Id == peerId; }); settings.Controllers.Add(p); settings.Save(); }
            }
            ch.Send(Msg.Accept, delegate(BinaryWriter w)
            {
                w.Write(Crypto.Proof(key, "server", tr)); w.Write(Net.Clean(Environment.MachineName)); w.Write(token.Length); w.Write(token); w.Write(Net.RemoteAddress());
            });
            return true;
        }

        public static byte[] Transcript(bool pair, string purpose, string id, string name, byte[] cn, byte[] sn, byte[] salt, string fp)
        {
            return Channel.Pack(delegate(BinaryWriter w)
            {
                w.Write("LaptopHub1"); w.Write(pair); w.Write(purpose); w.Write(id); w.Write(name);
                w.Write(cn); w.Write(sn); w.Write(salt); w.Write(fp);
            });
        }

        public void DisconnectAll()
        {
            Channel[] c; lock (gate) c = live.ToArray();
            foreach (Channel x in c) x.Dispose();
        }

        public void ForgetAll()
        {
            lock (settings.Gate) { settings.Controllers.Clear(); settings.Save(); }
            DisconnectAll(); NewCode();
        }

        public void Dispose()
        {
            stopped = true;
            try { if (listener != null) listener.Stop(); } catch { }
            try { if (udp != null) udp.Close(); } catch { }
            DisconnectAll();
        }
    }

    class ScreenServer
    {
        static readonly ImageCodecInfo Jpeg = Array.Find(ImageCodecInfo.GetImageEncoders(), delegate(ImageCodecInfo c) { return c.MimeType == "image/jpeg"; });
        readonly Channel ch;
        readonly AutoResetEvent wanted = new AutoResetEvent(false);
        readonly HashSet<ushort> keysDown = new HashSet<ushort>();
        readonly HashSet<int> buttonsDown = new HashSet<int>();
        volatile int maxWidth = 480, quality = 60;
        volatile bool fresh, closed;
        readonly List<string[]> drops = new List<string[]>();
        bool dropReady; int pressX, pressY;

        public ScreenServer(Channel c) { ch = c; }

        public void Run()
        {
            ch.ReadTimeout = 30000; // the viewer asks for a frame at least every few seconds
            Thread t = new Thread(SendLoop); t.IsBackground = true; t.Start();
            try
            {
                while (true)
                {
                    byte[] b; Msg m = ch.Read(out b);
                    BinaryReader r = Channel.Reader(b);
                    if (m == Msg.FrameRequest)
                    {
                        maxWidth = Math.Max(160, Math.Min(7680, r.ReadInt32()));
                        quality = Math.Max(20, Math.Min(95, r.ReadInt32()));
                        if (r.ReadBoolean()) fresh = true;
                        wanted.Set();
                    }
                    else if (m == Msg.Mouse)
                    {
                        int act = r.ReadInt32(); ushort x = r.ReadUInt16(), y = r.ReadUInt16();
                        Input.Mouse(act, x, y, r.ReadInt32(), buttonsDown);
                        if (!dropReady) continue;
                        if (act == 1) { pressX = x; pressY = y; }
                        else if (act == 2) DropBox.Release();
                        else if (act == 0 && buttonsDown.Contains(1) && Math.Abs(x - pressX) + Math.Abs(y - pressY) > 1500) DropBox.Offer(Took);
                    }
                    else if (m == Msg.DropReady) dropReady = true; // the viewer knows how to fetch dropped files
                    else if (m == Msg.Key) Input.Key(r.ReadUInt16(), r.ReadBoolean(), r.ReadBoolean(), keysDown);
                }
            }
            finally
            {
                closed = true; wanted.Set(); if (dropReady) DropBox.Release();
                Input.ReleaseAll(keysDown, buttonsDown); // never leave a key stuck after a dropped connection
            }
        }

        void Took(string[] paths) { lock (drops) drops.Add(paths); }

        void SendLoop()
        {
            byte[] last = null;
            try
            {
                while (true)
                {
                    wanted.WaitOne();
                    if (closed) return;
                    string[][] d; lock (drops) { d = drops.ToArray(); drops.Clear(); }
                    foreach (string[] p in d) ch.Send(Msg.Dropped, delegate(BinaryWriter w) { FileItem.Write(w, FileItem.Of(p)); });
                    byte[] j;
                    try { j = Grab(maxWidth, quality); }
                    catch (Exception) { ch.Send(Msg.FrameUnavailable, new byte[0]); last = null; continue; }
                    bool full = fresh; fresh = false;
                    if (!full && Crypto.Same(last, j)) ch.Send(Msg.FrameSame, new byte[0]);
                    else { ch.Send(Msg.Frame, j); last = j; }
                }
            }
            catch (Exception) { ch.Dispose(); }
        }

        public static byte[] Grab(int maxW, int q)
        {
            Rectangle b = Screen.PrimaryScreen.Bounds;
            using (Bitmap full = new Bitmap(b.Width, b.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(full))
                {
                    g.CopyFromScreen(b.Location, Point.Empty, b.Size);
                    Input.DrawCursor(g, b.Location);
                }
                if (b.Width <= maxW) return Encode(full, q);
                using (Bitmap small = new Bitmap(maxW, Math.Max(1, b.Height * maxW / b.Width), PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.DrawImage(full, 0, 0, small.Width, small.Height);
                    }
                    return Encode(small, q);
                }
            }
        }

        static byte[] Encode(Bitmap b, int q)
        {
            using (MemoryStream m = new MemoryStream())
            using (EncoderParameters p = new EncoderParameters(1))
            {
                p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)q);
                b.Save(m, Jpeg, p);
                return m.ToArray();
            }
        }
    }

    /// <summary>A box that appears on the laptop while something is dragged from the main computer. Files dropped on it go there.</summary>
    class DropBox : Form
    {
        static readonly object start = new object(); static DropBox box;
        readonly System.Windows.Forms.Timer hide = new System.Windows.Forms.Timer(); Action<string[]> to;

        DropBox()
        {
            FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; ShowInTaskbar = false; AllowDrop = true; BackColor = Color.FromArgb(0, 92, 184); Padding = new Padding(3);
            Label l = new Label(); l.Dock = DockStyle.Fill; l.Text = "שחרר כאן קבצים כדי להעביר למחשב שממנו מתחברים"; l.ForeColor = Color.White; l.Font = new Font("Segoe UI", 13, FontStyle.Bold); l.TextAlign = ContentAlignment.MiddleCenter; l.RightToLeft = RightToLeft.Yes; Controls.Add(l);
            hide.Interval = 700; hide.Tick += delegate { hide.Stop(); to = null; Hide(); };
            DragEnter += delegate(object o, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += delegate(object o, DragEventArgs e) { string[] f = e.Data.GetData(DataFormats.FileDrop) as string[]; if (f != null && to != null) to(f); };
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams { get { CreateParams p = base.CreateParams; p.ExStyle |= 0x08000088; return p; } } // no activation, tool window, topmost
        protected override void OnFormClosing(FormClosingEventArgs e) { if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true; base.OnFormClosing(e); }

        public static Rectangle Area()
        {
            Rectangle w = Screen.PrimaryScreen.WorkingArea; int width = Math.Min(w.Width / 2, 760), height = Math.Max(70, w.Height / 9);
            return new Rectangle(w.X + (w.Width - width) / 2, w.Bottom - height - 12, width, height);
        }

        static DropBox Ready()
        {
            lock (start)
            {
                if (box != null) return box;
                using (ManualResetEvent up = new ManualResetEvent(false))
                {
                    Thread t = new Thread(delegate() { DropBox b = new DropBox(); IntPtr h = b.Handle; box = b; up.Set(); Application.Run(); });
                    t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start(); up.WaitOne(5000);
                }
                return box;
            }
        }
        public static void Offer(Action<string[]> to)
        {
            DropBox b = Ready(); if (b == null) return;
            b.BeginInvoke((Action)delegate { b.hide.Stop(); b.to = to; if (!b.Visible) { b.Bounds = Area(); b.Show(); } });
        }
        public static void Release() { DropBox b = box; if (b != null) b.BeginInvoke((Action)delegate { if (b.Visible) { b.hide.Stop(); b.hide.Start(); } }); }
    }

    public static class Input
    {
        // mouse actions: 0 move, 1/2 left down/up, 3/4 right down/up, 5/6 middle down/up, 7 wheel
        [StructLayout(LayoutKind.Sequential)] struct MI { public int dx, dy, data; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] struct KI { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Explicit)] struct U { [FieldOffset(0)] public MI mi; [FieldOffset(0)] public KI ki; }
        [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public U u; }
        [StructLayout(LayoutKind.Sequential)] struct CI { public int size, flags; public IntPtr cursor; public Point pos; }
        [StructLayout(LayoutKind.Sequential)] struct II { public bool icon; public int x, y; public IntPtr mask, color; }
        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] i, int size);
        [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
        [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CI c);
        [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr h, out II i);
        [DllImport("user32.dll")] static extern bool DrawIcon(IntPtr dc, int x, int y, IntPtr icon);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);

        static readonly uint[] Flags = { 0x8001, 0x2, 0x4, 0x8, 0x10, 0x20, 0x40, 0x800 };

        static void Send(INPUT i) { SendInput(1, new INPUT[] { i }, Marshal.SizeOf(typeof(INPUT))); }

        public static void Mouse(int action, ushort x, ushort y, int wheel, HashSet<int> down)
        {
            if (action < 0 || action > 7) return;
            INPUT i = new INPUT(); // type 0 = mouse
            i.u.mi.dx = x; i.u.mi.dy = y;
            i.u.mi.flags = action == 0 ? Flags[0] : (Flags[action] | Flags[0]);
            if (action == 7) i.u.mi.data = Math.Max(-1200, Math.Min(1200, wheel));
            Send(i);
            if (action == 1 || action == 3 || action == 5) down.Add(action); else if (action == 2 || action == 4 || action == 6) down.Remove(action - 1);
        }

        public static void Key(ushort vk, bool isDown, bool extended, HashSet<ushort> down)
        {
            if (vk == 0 || vk > 254) return;
            INPUT i = new INPUT(); i.type = 1;
            i.u.ki.vk = vk; i.u.ki.scan = (ushort)MapVirtualKey(vk, 0);
            i.u.ki.flags = (isDown ? 0u : 2u) | (extended ? 1u : 0u);
            Send(i);
            if (isDown) down.Add(vk); else down.Remove(vk);
        }

        public static void ReleaseAll(HashSet<ushort> keys, HashSet<int> buttons)
        {
            foreach (ushort k in new List<ushort>(keys)) Key(k, false, false, keys);
            foreach (int b in new List<int>(buttons))
            {
                INPUT i = new INPUT(); i.u.mi.flags = Flags[b + 1]; Send(i);
            }
            buttons.Clear();
        }

        public static void DrawCursor(Graphics g, Point origin)
        {
            CI c = new CI(); c.size = Marshal.SizeOf(typeof(CI));
            II i;
            if (!GetCursorInfo(ref c) || c.flags != 1 || !GetIconInfo(c.cursor, out i)) return;
            IntPtr dc = g.GetHdc();
            try { DrawIcon(dc, c.pos.X - origin.X - i.x, c.pos.Y - origin.Y - i.y, c.cursor); }
            finally { g.ReleaseHdc(dc); if (i.mask != IntPtr.Zero) DeleteObject(i.mask); if (i.color != IntPtr.Zero) DeleteObject(i.color); }
        }
    }

    class FileServer
    {
        readonly Channel ch; readonly string receive; readonly Action<string> note;
        public FileServer(Channel c, string folder, Action<string> noted) { ch = c; receive = folder; note = noted; }

        public void Run()
        {
            ch.ReadTimeout = 0; // an open file window may stay idle
            while (true)
            {
                byte[] b; Msg m = ch.Read(out b);
                BinaryReader r = Channel.Reader(b);
                if (m == Msg.List) List(r.ReadString());
                else if (m == Msg.Get) Get(r.ReadString());
                else if (m == Msg.Put) {
                    string n = r.ReadString(); long size = r.ReadInt64();
                    bool desk = r.BaseStream.Position < r.BaseStream.Length && r.ReadBoolean(); // older main computers do not send this
                    Files.Receive(ch, desk ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : receive, n, size, null, null);
                }
                else if (m == Msg.Note) { string t = r.ReadString(); note(t.Length > 1000 ? t.Substring(0, 1000) : t); ch.Send(Msg.Ok, new byte[0]); }
                else throw new HubException("בקשה לא מוכרת.");
            }
        }

        void Fail(Exception e) { ch.Send(Msg.Error, delegate(BinaryWriter w) { w.Write(e.Message); }); }

        void List(string path)
        {
            List<FileItem> items = new List<FileItem>();
            try
            {
                if (path == "")
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    Add(items, "שולחן העבודה", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
                    Add(items, "מסמכים", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
                    Add(items, "הורדות", Path.Combine(home, "Downloads"));
                    Add(items, "תמונות", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
                    Add(items, "סרטונים", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
                    foreach (DriveInfo d in DriveInfo.GetDrives()) if (d.IsReady) Add(items, "כונן " + d.Name.Substring(0, 1), d.RootDirectory.FullName);
                }
                else
                {
                    DirectoryInfo di = new DirectoryInfo(path);
                    foreach (DirectoryInfo d in di.GetDirectories()) if ((d.Attributes & FileAttributes.Hidden) == 0) Add(items, d.Name, d.FullName);
                    foreach (FileInfo f in di.GetFiles())
                    {
                        if ((f.Attributes & FileAttributes.Hidden) != 0) continue;
                        FileItem i = new FileItem(); i.Name = f.Name; i.Path = f.FullName; i.Size = f.Length; items.Add(i);
                    }
                }
            }
            catch (Exception e) { Fail(e); return; }
            if (items.Count > 20000) items.RemoveRange(20000, items.Count - 20000);
            ch.Send(Msg.ListResult, delegate(BinaryWriter w) { FileItem.Write(w, items); });
        }

        static void Add(List<FileItem> l, string name, string path)
        {
            if (!Directory.Exists(path)) return;
            FileItem i = new FileItem(); i.Name = name; i.Path = path; i.IsFolder = true; l.Add(i);
        }

        void Get(string path)
        {
            FileStream f;
            try { f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); }
            catch (Exception e) { Fail(e); return; }
            using (f) { ch.Send(Msg.Ok, delegate(BinaryWriter w) { w.Write(f.Length); }); Files.Send(ch, f, f.Length, null, null); }
        }
    }

    public class FileItem
    {
        public string Name, Path; public bool IsFolder; public long Size;

        public static List<FileItem> Of(string[] paths)
        {
            List<FileItem> l = new List<FileItem>();
            foreach (string p in paths)
            {
                FileItem i = new FileItem(); i.Path = p; i.Name = System.IO.Path.GetFileName(p); i.IsFolder = Directory.Exists(p);
                try { if (!i.IsFolder) i.Size = new FileInfo(p).Length; } catch (IOException) { continue; }
                l.Add(i); if (l.Count == 1000) break;
            }
            return l;
        }
        public static void Write(BinaryWriter w, List<FileItem> l)
        {
            w.Write(l.Count); foreach (FileItem i in l) { w.Write(i.Name); w.Write(i.Path); w.Write(i.IsFolder); w.Write(i.Size); }
        }
        public static List<FileItem> Read(BinaryReader r)
        {
            List<FileItem> l = new List<FileItem>(); int n = r.ReadInt32();
            for (int i = 0; i < n; i++) { FileItem f = new FileItem(); f.Name = r.ReadString(); f.Path = r.ReadString(); f.IsFolder = r.ReadBoolean(); f.Size = r.ReadInt64(); l.Add(f); }
            return l;
        }
    }

    public static class Files
    {
        const int Chunk = 256 * 1024;

        public static void Send(Channel ch, Stream s, long size, Action<long> progress, Func<bool> cancelled)
        {
            byte[] b = new byte[Chunk]; long done = 0;
            while (done < size)
            {
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                int n = s.Read(b, 0, (int)Math.Min(Chunk, size - done));
                if (n == 0) throw new IOException("הקובץ השתנה בזמן ההעברה.");
                ch.Send(Msg.Data, b, n); done += n;
                if (progress != null) progress(done);
            }
            ch.Send(Msg.End, new byte[0]);
        }

        /// <summary>Only the bare file name is used, so a peer cannot choose another folder.</summary>
        public static string SafeName(string n)
        {
            n = (n ?? "").Replace('/', '\\');
            n = n.Substring(n.LastIndexOf('\\') + 1);
            foreach (char c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
            n = n.Trim().TrimEnd('.');
            if (n.Length > 150) n = n.Substring(0, 100) + n.Substring(n.Length - 50);
            string stem = n.Split('.')[0].Trim().ToUpperInvariant();
            if (n == "" || System.Text.RegularExpressions.Regex.IsMatch(stem, "^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])$")) n = "קובץ_" + n;
            return n;
        }

        static string MoveUnique(string part, string folder, string name)
        {
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int i = 1; ; i++)
            {
                string p = Path.Combine(folder, i == 1 ? name : stem + " (" + i + ")" + ext);
                if (File.Exists(p) || Directory.Exists(p)) continue;
                try { File.Move(part, p); return p; } catch (IOException) { if (!File.Exists(p)) throw; }
            }
        }

        /// <summary>Receiver side of an upload. Never overwrites; a failed transfer leaves nothing behind.</summary>
        public static string Receive(Channel ch, string folder, string name, long size, Action<long> progress, Func<bool> cancelled)
        {
            string part = null, final; FileStream f;
            try
            {
                if (size < 0) throw new HubException("גודל קובץ לא תקין.");
                Directory.CreateDirectory(folder);
                DriveInfo d = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder)));
                if (d.AvailableFreeSpace < size + 50L * 1024 * 1024) throw new HubException("אין מספיק מקום פנוי בלפטופ.");
                part = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".part");
                f = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (Exception e) { ch.Send(Msg.Error, delegate(BinaryWriter w) { w.Write(e.Message); }); return null; }
            try
            {
                using (f) { ch.Send(Msg.Ok, new byte[0]); Pull(ch, f, size, progress, cancelled); }
                final = MoveUnique(part, folder, SafeName(name));
            }
            catch { try { File.Delete(part); } catch { } throw; }
            ch.Send(Msg.Ok, delegate(BinaryWriter w) { w.Write(final); });
            return final;
        }

        public static string Save(Channel ch, string folder, string name, long size, Action<long> progress, Func<bool> cancelled)
        {
            Directory.CreateDirectory(folder);
            string part = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                using (FileStream f = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None)) Pull(ch, f, size, progress, cancelled);
                return MoveUnique(part, folder, SafeName(name));
            }
            catch { try { File.Delete(part); } catch { } throw; }
        }

        public static void Pull(Channel ch, Stream f, long size, Action<long> progress, Func<bool> cancelled)
        {
            long done = 0;
            while (true)
            {
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                byte[] b; Msg m = ch.Read(out b);
                if (m == Msg.End) break;
                if (m != Msg.Data || done + b.Length > size) throw new HubException("ההעברה השתבשה.");
                f.Write(b, 0, b.Length); done += b.Length;
                if (progress != null) progress(done);
            }
            if (done != size) throw new HubException("הקובץ לא הגיע במלואו.");
        }
    }
}
