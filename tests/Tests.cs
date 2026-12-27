using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace LaptopHub
{
    /// <summary>Two "laptops" and one main computer in one process, loopback only.</summary>
    static class Tests
    {
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int k);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
        static string At(Point p) { IntPtr h = WindowFromPoint(p); System.Text.StringBuilder a = new System.Text.StringBuilder(200), c = new System.Text.StringBuilder(200); GetWindowText(h, a, 200); GetClassName(h, c, 200); return p + " " + c + " \"" + a + "\""; }
        static int failed;
        static void Check(string n, bool ok) { Console.WriteLine((ok ? "PASS " : "FAIL ") + n); if (!ok) failed++; }
        static bool Throws(Action a) { try { a(); return false; } catch (Exception) { return true; } }
        static bool Until(Func<bool> f, int ms) { DateTime e = DateTime.UtcNow.AddMilliseconds(ms); while (DateTime.UtcNow < e) { if (f()) return true; Application.DoEvents(); Thread.Sleep(20); } return f(); }

        [STAThread]
        static int Main(string[] a)
        {
            Program.SetProcessDPIAware(); Application.EnableVisualStyles();
            string root = a[0]; bool shots = a.Length > 1;
            try { if (a.Length == 5 && a[1] == "interop") Interop(root, int.Parse(a[2]), a[3], a[4]); else Run(root, shots); } catch (Exception e) { Console.WriteLine("FAIL crashed: " + e); failed++; }
            Console.WriteLine(failed == 0 ? "ALL PASSED" : failed + " FAILED"); return failed;
        }

        /// <summary>This client against the Linux agent, started by linux_tests.py.</summary>
        static void Interop(string root, int port, string code, string received)
        {
            Settings main = Settings.Load(root);
            List<Found> f = Net.Discover(600, new IPAddress[] { IPAddress.Loopback }, 47914);
            Check("Linux: discovery", f.Count == 1 && f[0].Port == port);
            Check("Linux: wrong code refused", Throws(delegate { Client.Pair(main, "127.0.0.1", port, code == "00000000" ? "11111111" : "00000000"); }));
            SavedPeer p = Client.Pair(main, "127.0.0.1", port, code);
            Check("Linux: right code pairs", p.Id == f[0].Id);
            Check("Linux: code works only once", Throws(delegate { Client.Pair(main, "127.0.0.1", port, code); }));
            SavedPeer fake = new SavedPeer(); fake.Id = p.Id; fake.Address = p.Address; fake.Port = port; fake.Token = Crypto.Protect(Crypto.Random(32));
            Check("Linux: wrong token refused", Throws(delegate { new FileLink(main, fake); }));
            string src = Path.Combine(root, "בדיקה.bin"); byte[] data = Crypto.Random(9000001); File.WriteAllBytes(src, data);
            using (FileLink l = new FileLink(main, p))
            {
                string r = l.Upload(src, null, null);
                Check("Linux: upload identical", Crypto.Same(data, File.ReadAllBytes(r)));
                Check("Linux: no overwrite", l.Upload(src, null, null) != r);
                Check("Linux: listing", l.List(received).Count == 2 && l.List("").Count > 0);
                Check("Linux: missing folder gives an error", Throws(delegate { l.List(received + "-none"); }));
                Check("Linux: download identical", Crypto.Same(data, File.ReadAllBytes(l.Download(r, "x.bin", Path.Combine(root, "dl"), null, null))));
            }
            using (FileLink l = new FileLink(main, p)) Check("Linux: cancel", Throws(delegate { l.Upload(src, null, delegate { return true; }); }));
            ScreenLink s = new ScreenLink(main, p); int frames = 0; List<FileItem> got = null; s.Big = true; s.FilesDropped += delegate(ScreenLink x, List<FileItem> d) { got = d; }; s.Frame += delegate(ScreenLink x, Bitmap b) { b.Dispose(); frames++; };
            s.Start(); Check("Linux: picture arrives", Until(delegate { return frames > 0; }, 6000));
            s.Mouse(1, 100, 200, 0); s.Mouse(0, 9000, 9000, 0); Check("Linux: files dropped on the box are offered", Until(delegate { return got != null; }, 4000) && got.Count == 1 && got[0].Size == data.Length); s.Key(0x25, true, true); Until(delegate { return false; }, 700); s.Stop();
        }

        static void Run(string root, bool shots)
        {
            Settings main = Settings.Load(Path.Combine(root, "main")), s1 = Settings.Load(Path.Combine(root, "l1")), s2 = Settings.Load(Path.Combine(root, "l2"));
            string in1 = Path.Combine(root, "in1"), in2 = Path.Combine(root, "in2");
            Agent a1 = new Agent(s1, in1), a2 = new Agent(s2, in2);
            a1.Start(IPAddress.Loopback, 0, 47912); a2.Start(IPAddress.Loopback, 0, 47913);

            List<Found> f = Net.Discover(600, new IPAddress[] { IPAddress.Loopback }, 47912);
            Check("code key matches the published PBKDF2 test vector", Crypto.Fingerprint(Crypto.Pbkdf2("password", System.Text.Encoding.ASCII.GetBytes("salt"), 4096)) == Crypto.Fingerprint(Convert.FromBase64String("xeR41ZKIyEGqUw22hFxMjZYok6ABzk4RpJY4c6qYE0o=")));
            using (System.Security.Cryptography.X509Certificates.X509Certificate2 own = Settings.Load(Path.Combine(root, "cert")).GetCertificate())
                Check("own certificate is valid for 20 years, SHA-256, with its key", own.HasPrivateKey && own.SignatureAlgorithm.Value == "1.2.840.113549.1.1.11" && own.NotAfter.Year == DateTime.UtcNow.AddYears(20).Year && own.Subject == "CN=LaptopHub");
            Check("discovery finds the laptop", f.Count == 1 && f[0].Id == a1.Id && f[0].Port == a1.Port);

            string good = a1.Code, wrong = good == "00000000" ? "11111111" : "00000000";
            Check("wrong code refused", Throws(delegate { Client.Pair(main, "127.0.0.1", a1.Port, wrong); }));
            SavedPeer p1 = Client.Pair(main, "127.0.0.1", a1.Port, good);
            Check("right code pairs", main.Laptops.Count == 1 && p1.Id == a1.Id);
            Check("code works only once", Throws(delegate { Client.Pair(main, "127.0.0.1", a1.Port, good); }));
            string c = a1.Code; for (int i = 0; i < 5; i++) try { Client.Pair(main, "127.0.0.1", a1.Port, c == "00000000" ? "11111111" : "00000000"); } catch (Exception) { }
            Check("code replaced after 5 wrong guesses", a1.Code != c);
            SavedPeer p2 = Client.Pair(main, "127.0.0.1", a2.Port, a2.Code); p2.Name = "לפטופ ישן";
            Check("two laptops paired", main.Laptops.Count == 2);
            byte[] tok = Crypto.Unprotect(p1.Token);
            Check("settings reload", Settings.Load(main.Folder).Laptops.Count == 2);
            Check("saved token is not plain text on disk", !File.ReadAllText(Path.Combine(main.Folder, "settings.xml")).Contains(Convert.ToBase64String(tok)));

            SavedPeer fake = new SavedPeer(); fake.Id = p1.Id; fake.Address = "127.0.0.1"; fake.Port = a1.Port; fake.Token = Crypto.Protect(Crypto.Random(32));
            Check("wrong token refused", Throws(delegate { new FileLink(main, fake); }));
            fake.Port = a2.Port; fake.Token = p1.Token;
            Check("impostor machine refused", Throws(delegate { new FileLink(main, fake); }));

            p1.Address = "127.0.0.2"; p1.Remote = "127.0.0.1"; // home address does not answer, private-network address does
            try { using (FileLink l = new FileLink(main, p1)) Check("away from home: falls back to the remote address", l.List("").Count > 0 && p1.Address == "127.0.0.2"); }
            catch (Exception e) { Check("away from home: " + e.Message, false); }
            ScreenLink far = new ScreenLink(main, p1); Size whole = Size.Empty; far.Frame += delegate(ScreenLink x, Bitmap b) { whole = b.Size; b.Dispose(); };
            far.Big = true; far.Start(); Rectangle pc = Screen.PrimaryScreen.Bounds;
            Check("away from home: the whole screen arrives, large", Until(delegate { return whole.Width == Math.Min(1920, pc.Width) && Math.Abs(whole.Height - (double)whole.Width * pc.Height / pc.Width) < 2; }, 8000));
            Point was = Cursor.Position; far.Mouse(0, 16384, 16384, 0);
            Check("away from home: the mouse works", Until(delegate { return Math.Abs(Cursor.Position.X - pc.Width / 4) < 4 && Math.Abs(Cursor.Position.Y - pc.Height / 4) < 4; }, 1500)); Cursor.Position = was;
            far.Stop(); Check("away from home: disconnect is noticed", Until(delegate { return a1.Viewers.Length == 0; }, 5000));
            p1.Address = "127.0.0.1"; p1.Remote = "";
            Check("only private-network addresses count as remote", Net.IsRemote("100.101.1.2") && !Net.IsRemote("100.1.1.2") && !Net.IsRemote("8.8.8.8") && !Net.IsRemote("evil.example"));

            string src = Path.Combine(root, "בדיקה.bin"); byte[] data = Crypto.Random(9000001); File.WriteAllBytes(src, data);
            string empty = Path.Combine(root, "empty.txt"); File.WriteAllBytes(empty, new byte[0]);
            using (FileLink l = new FileLink(main, p1))
            {
                string r = l.Upload(src, null, null);
                Check("upload identical", Crypto.Same(data, File.ReadAllBytes(r)) && Path.GetDirectoryName(r) == in1);
                Check("second upload does not overwrite", l.Upload(src, null, null) != r);
                string noted = null; Action<string> hear = delegate(string x) { noted = x; }; a1.Noted += hear; l.Note("שלום"); a1.Noted -= hear;
                Check("a message arrives", noted != null && noted.EndsWith(": שלום"));
                Check("empty file", new FileInfo(l.Upload(empty, null, null)).Length == 0);
                Check("folder listing", l.List(in1).Count == 3 && l.List("").Count > 0);
                Check("missing folder gives an error", Throws(delegate { l.List(Path.Combine(root, "nope")); }));
                string d = l.Download(r, "x.bin", Path.Combine(root, "dl"), null, null);
                Check("download identical, link survives an error", Crypto.Same(data, File.ReadAllBytes(d)));
                using (FileLink l2 = new FileLink(main, p2)) Check("laptop to laptop", Crypto.Same(data, File.ReadAllBytes(l2.Upload(d, null, null))));
            }
            using (FileLink l = new FileLink(main, p1)) Check("cancel stops the upload", Throws(delegate { l.Upload(src, null, delegate { return true; }); }));
            Check("cancelled upload leaves no partial file", Until(delegate { return Directory.GetFiles(in1, "*.part").Length == 0; }, 3000));
            Check("unsafe names cleaned", Files.SafeName("..\\..\\a/b.txt") == "b.txt" && Files.SafeName("..") == "קובץ_" && Files.SafeName("CON.txt") == "קובץ_CON.txt" && Files.SafeName("a:b") == "a_b");

            MainForm mf = new MainForm(main); mf.StartPosition = FormStartPosition.Manual; mf.Location = new Point(-9000, -9000); mf.ShowInTaskbar = false; mf.Show();
            Tile[] t = mf.Tiles();
            foreach (Tile x in t) x.Link.Start();
            Check("both screens connect at once and show a picture", Until(delegate { return t[0].Holder.Bmp != null && t[1].Holder.Bmp != null; }, 8000));
            Check("laptop knows it is watched", a1.Viewers.Length == 1);
            t[0].Link.Big = true;
            Check("large picture for work", Until(delegate { lock (t[0].Holder.Gate) return t[0].Holder.Bmp.Width > 480; }, 4000));

            t[1].OpenViewer();
            Check("viewing a laptop opens on the full screen", Until(delegate { return t[1].Viewer.FormBorderStyle == FormBorderStyle.None && t[1].Viewer.Width >= Screen.FromControl(t[1].Viewer).Bounds.Width; }, 2000));
            Check("the laptop desktop fills all of it, nothing beside it", t[1].Viewer.PictureFillsWindow);
            t[1].Viewer.Close();

            // only on the throw-away test server: open a real program through the connection, like a user would
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            {
                int had = Process.GetProcessesByName("notepad").Length; ScreenLink far2 = t[0].Link;
                far2.Key(0x5B, true, true); far2.Key(0x52, true, false); far2.Key(0x52, false, false); far2.Key(0x5B, false, true); Until(delegate { return false; }, 2000);
                foreach (char k in "NOTEPAD") { far2.Key(k, true, false); far2.Key(k, false, false); }
                far2.Key(0x0D, true, false); far2.Key(0x0D, false, false);
                Check("a program on the laptop opens from the main computer", Until(delegate { return Process.GetProcessesByName("notepad").Length > had; }, 10000));
                Until(delegate { return false; }, 2500);
                lock (t[0].Holder.Gate) t[0].Holder.Bmp.Save(Path.Combine(root, "desktop.png"), ImageFormat.Png);
                DragFiles(root, main, p1, far2, t[0], data, src);
            }

            Point old = Cursor.Position; Rectangle sb = Screen.PrimaryScreen.Bounds;
            t[0].Link.Mouse(0, 32768, 32768, 0);
            bool moved = Until(delegate { return Math.Abs(Cursor.Position.X - sb.Width / 2) < 4 && Math.Abs(Cursor.Position.Y - sb.Height / 2) < 4; }, 1500); Cursor.Position = old;
            Check("mouse arrives at the right place", moved);
            t[0].Link.Key(0x87, true, false); // F24: a key nothing uses
            Check("key press arrives", Until(delegate { return GetAsyncKeyState(0x87) < 0; }, 1500));
            t[0].Link.Stop();
            Check("held key released on disconnect", Until(delegate { return GetAsyncKeyState(0x87) >= 0; }, 3000));

            // view → coordinates and keys, without touching the real desktop
            FrameHolder h = new FrameHolder(); h.Bmp = new Bitmap(200, 100);
            Rectangle fit = ScreenView.Fit(h.Bmp.Size, new Size(400, 400)); Check("picture keeps its shape", fit == new Rectangle(0, 100, 400, 200));

            if (shots) Shots(root, mf, main, t);
            a1.ForgetAll();
            Check("revoked computer refused", Throws(delegate { new FileLink(main, p1); }));
            Check("other laptop still connected", t[1].Link.State == LinkState.On);
            mf.Dispose(); a1.Dispose(); a2.Dispose();
        }

        /// <summary>A real drag with the mouse, through the connection: from a window on the laptop into the box.</summary>
        static void DragFiles(string root, Settings main, SavedPeer p, ScreenLink link, Tile tile, byte[] data, string file)
        {
            Rectangle s = Screen.PrimaryScreen.Bounds, from = new Rectangle(s.Width - 170, 120, 150, 90); Form source = null; string note = "";
            Thread th = new Thread(delegate()
            {
                source = new Form(); source.FormBorderStyle = FormBorderStyle.None; source.StartPosition = FormStartPosition.Manual; source.Bounds = from; source.TopMost = true; source.BackColor = Color.Gold;
                source.MouseDown += delegate { note += " press;"; note += " drag ended " + source.DoDragDrop(new DataObject(DataFormats.FileDrop, new string[] { file }), DragDropEffects.Copy) + ";"; };
                Application.Run(source);
            });
            th.SetApartmentState(ApartmentState.STA); th.IsBackground = true; th.Start(); Until(delegate { return source != null && source.Visible; }, 5000);
            List<FileItem> got = null; link.FilesDropped += delegate(ScreenLink x, List<FileItem> f) { got = f; };
            Rectangle box = DropBox.Area(); Point a = new Point(from.X + 75, from.Y + 45), z = new Point(box.X + box.Width / 2, box.Y + box.Height / 2);
            Action<int, double> go = delegate(int act, double k)
            {
                link.Mouse(act, (ushort)((a.X + (z.X - a.X) * k) * 65535 / (s.Width - 1)), (ushort)((a.Y + (z.Y - a.Y) * k) * 65535 / (s.Height - 1)), 0); Until(delegate { return false; }, 60);
            };
            Until(delegate { return At(a).Contains("WindowsForms"); }, 5000); go(0, 0); note += " under the mouse " + At(a) + ";"; go(1, 0); for (int i = 1; i <= 20; i++) go(0, i / 20.0);
            Until(delegate { return false; }, 1200); lock (tile.Holder.Gate) tile.Holder.Bmp.Save(Path.Combine(root, "drag.png"), ImageFormat.Png);
            note += " at the box " + At(z) + " cursor " + Cursor.Position + ";"; go(2, 1); Until(delegate { return got != null; }, 5000); Console.WriteLine("drag:" + note);
            Check("a file dragged on the laptop's screen is offered to the main computer", Until(delegate { return got != null; }, 5000) && got.Count == 1 && got[0].Path == file && got[0].Size == data.Length);
            if (got != null) using (FileLink l = new FileLink(main, p)) Check("the dragged file arrives identical", Crypto.Same(data, File.ReadAllBytes(l.Download(got[0].Path, got[0].Name, Path.Combine(root, "dragged"), null, null))));
            string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            using (FileLink l = new FileLink(main, p)) { string r = l.Upload(file, null, null, true); Check("a file dropped on the laptop's window lands on its desktop", Path.GetDirectoryName(r) == desk && Crypto.Same(data, File.ReadAllBytes(r))); File.Delete(r); }
            source.BeginInvoke((Action)delegate { source.Close(); });
        }

        static void Shot(Form f, string file)
        {
            if (!f.Visible) { f.StartPosition = FormStartPosition.Manual; f.Location = new Point(-9000, -9000); f.ShowInTaskbar = false; f.Show(); }
            Until(delegate { return false; }, 400);
            using (Bitmap b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(Point.Empty, f.Size)); b.Save(file, ImageFormat.Png); }
        }

        static Bitmap Fake(Color c)
        {
            Bitmap b = new Bitmap(960, 540);
            using (Graphics g = Graphics.FromImage(b)) using (SolidBrush s = new SolidBrush(c)) { g.FillRectangle(s, 0, 0, 960, 540); g.FillRectangle(Brushes.White, 150, 90, 520, 310); g.FillRectangle(Brushes.Black, 0, 500, 960, 40); }
            return b;
        }

        static void Shots(string root, MainForm mf, Settings main, Tile[] t)
        {
            // pretend screens, so the user's real desktop is not saved in a picture
            foreach (Tile x in t) x.Link.Stop();
            Until(delegate { return false; }, 300);
            lock (t[0].Holder.Gate) t[0].Holder.Bmp = Fake(Color.SteelBlue);
            t[1].Link.Start(); Until(delegate { return t[1].Link.State == LinkState.On && t[1].Holder.Bmp != null; }, 5000);
            t[1].Link.Stop(); Until(delegate { return false; }, 300); lock (t[1].Holder.Gate) t[1].Holder.Bmp = Fake(Color.SeaGreen);
            Shot(mf, Path.Combine(root, "main.png"));
            using (StartForm f = new StartForm()) Shot(f, Path.Combine(root, "start.png"));
            using (ShareForm f = new ShareForm(Settings.Load(Path.Combine(root, "l3")), false)) Shot(f, Path.Combine(root, "share.png"));
            using (MainForm f = new MainForm(Settings.Load(Path.Combine(root, "none")))) Shot(f, Path.Combine(root, "empty.png"));
            using (AddForm f = new AddForm(main))
            {
                f.StartPosition = FormStartPosition.Manual; f.Location = new Point(-9000, -9000); f.Show(); Until(delegate { return false; }, 3200);
                Found a = new Found(); a.Id = "x"; a.Name = "LAPTOP-SALON"; a.Address = "192.168.1.23"; f.Fill(new List<Found> { a }); Shot(f, Path.Combine(root, "add.png"));
            }
            using (FilesForm f = new FilesForm(main, main.Laptops[1])) { f.StartPosition = FormStartPosition.Manual; f.Location = new Point(-9000, -9000); f.Show(); Until(delegate { return false; }, 1500); Shot(f, Path.Combine(root, "files.png")); }
            using (MusicForm f = new MusicForm()) Shot(f, Path.Combine(root, "music.png"));
            using (NoteForm f = new NoteForm(main, main.Laptops[0])) Shot(f, Path.Combine(root, "note.png"));
            ViewerForm v = new ViewerForm(t[0]); v.SetOverlay(""); Shot(v, Path.Combine(root, "viewer.png")); v.Close();
            t[1].Link.Start(); Until(delegate { return t[1].Link.State == LinkState.On; }, 5000);
        }
    }
}
