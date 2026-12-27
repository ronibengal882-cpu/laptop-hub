using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace LaptopHub
{
    public static class Client
    {
        static Channel Login(Settings s, string host, int port, string purpose, string code, SavedPeer peer, int timeout, out string name, out byte[] token, out string remote)
        {
            Channel ch = Channel.Connect(host, port, timeout);
            try
            {
                if (peer != null && peer.Id != ch.PeerFingerprint) throw new HubException("בכתובת הזאת עונה מחשב אחר, ולכן החיבור נעצר.");
                bool pair = code != null; string me = Net.Clean(Environment.MachineName);
                byte[] cn = Crypto.Random(32);
                ch.Send(Msg.Hello, delegate(BinaryWriter w) { w.Write(pair); w.Write(purpose); w.Write(s.MachineId); w.Write(me); w.Write(cn); });
                BinaryReader r = ch.Expect(Msg.Challenge);
                byte[] sn = r.ReadBytes(32), salt = r.ReadBytes(16);
                byte[] tr = Agent.Transcript(pair, purpose, s.MachineId, me, cn, sn, salt, ch.PeerFingerprint);
                byte[] key = pair ? Crypto.CodeKey(code, salt) : Crypto.Unprotect(peer.Token);
                ch.Send(Msg.Proof, Crypto.Proof(key, "client", tr));
                r = ch.Expect(Msg.Accept);
                if (!Crypto.Same(r.ReadBytes(32), Crypto.Proof(key, "server", tr))) throw new HubException("הלפטופ לא הוכיח שהוא מכיר את הקוד.");
                name = Net.Clean(r.ReadString()); token = r.ReadBytes(Math.Min(64, r.ReadInt32()));
                remote = r.ReadString(); if (!Net.IsRemote(remote)) remote = "";
                ch.LoggedIn();
                return ch;
            }
            catch { ch.Dispose(); throw; }
        }

        public static SavedPeer Pair(Settings s, string host, int port, string code)
        {
            string name, remote; byte[] token;
            using (Channel ch = Login(s, host, port, "pair", code, null, 8000, out name, out token, out remote))
            {
                if (token.Length != 32) throw new HubException("הלפטופ לא השלים את החיבור.");
                SavedPeer p = new SavedPeer(); p.Id = ch.PeerFingerprint; p.Name = name; p.Address = host; p.Port = port; p.Remote = remote; p.Token = Crypto.Protect(token);
                lock (s.Gate) { s.Laptops.RemoveAll(delegate(SavedPeer x) { return x.Id == p.Id; }); s.Laptops.Add(p); s.Save(); }
                return p;
            }
        }

        /// <summary>Opens a connection; if the laptop got a new address on the network, finds it again.</summary>
        public static Channel Open(Settings s, SavedPeer p, string purpose)
        {
            string n, remote; byte[] t; string away = p.Remote;
            try
            {
                Channel c = Login(s, p.Address, p.Port, purpose, null, p, away == "" ? 5000 : 2500, out n, out t, out remote);
                if (remote != "" && remote != away) lock (s.Gate) { p.Remote = remote; s.Save(); }
                return c;
            }
            catch (Exception first)
            {
                // away from home: same laptop, same checks, through the private network
                if (away != "" && away != p.Address) try { return Login(s, away, p.Port, purpose, null, p, 8000, out n, out t, out remote); } catch (Exception) { }
                Found f = Net.Discover(1500, Net.Broadcasts(), Net.DiscoveryPort).Find(delegate(Found x) { return x.Id == p.Id; });
                if (f == null || (f.Address == p.Address && f.Port == p.Port))
                {
                    if (first is HubException) throw;
                    throw new HubException("הלפטופ לא עונה. ודא שהוא דולק ושהתוכנה פתוחה בו. מחוץ לבית צריך Tailscale בשני המחשבים.");
                }
                Channel ch = Login(s, f.Address, f.Port, purpose, null, p, 5000, out n, out t, out remote);
                lock (s.Gate) { p.Address = f.Address; p.Port = f.Port; s.Save(); }
                return ch;
            }
        }
    }

    public enum LinkState { Off, Connecting, On, Failed }

    /// <summary>A live screen from one laptop. Reconnects by itself until stopped.</summary>
    public class ScreenLink
    {
        readonly Settings settings;
        public readonly SavedPeer Peer;
        Channel channel; volatile bool run; int generation;
        readonly object gate = new object();
        volatile bool big, askFresh;

        public LinkState State = LinkState.Off;
        public string Error = "";
        public bool Unavailable;
        public event Action<ScreenLink> StateChanged;
        public event Action<ScreenLink, Bitmap> Frame; // the handler owns the bitmap
        public event Action<ScreenLink, List<FileItem>> FilesDropped; // files dragged on the laptop's screen into the box

        public ScreenLink(Settings s, SavedPeer p) { settings = s; Peer = p; }

        public bool Big { get { return big; } set { big = value; askFresh = true; } }

        public void Start()
        {
            int g;
            lock (gate) { if (run) return; run = true; g = ++generation; }
            Thread t = new Thread(delegate() { Loop(g); }); t.IsBackground = true; t.Start();
        }

        public void Stop()
        {
            lock (gate) { run = false; generation++; if (channel != null) channel.Dispose(); channel = null; }
            Set(LinkState.Off, "");
        }

        void Set(LinkState s, string e) { State = s; Error = e; Action<ScreenLink> h = StateChanged; if (h != null) h(this); }
        bool Current(int g) { return run && g == generation; }

        void Loop(int g)
        {
            int wait = 2000;
            while (Current(g))
            {
                Channel c = null;
                try
                {
                    Set(LinkState.Connecting, "");
                    c = Client.Open(settings, Peer, "screen");
                    lock (gate) { if (!Current(g)) { c.Dispose(); return; } channel = c; }
                    askFresh = true; wait = 2000; bool told = false;
                    Set(LinkState.On, "");
                    while (Current(g))
                    {
                        DateTime began = DateTime.UtcNow; bool b = big, fr = askFresh; askFresh = false;
                        if (b && !told) { c.Send(Msg.DropReady, new byte[0]); told = true; }
                        c.Send(Msg.FrameRequest, delegate(BinaryWriter w) { w.Write(b ? 1920 : 480); w.Write(b ? 78 : 60); w.Write(fr); });
                        byte[] d; Msg m = c.Read(out d);
                        while (m == Msg.Dropped) { Action<ScreenLink, List<FileItem>> got = FilesDropped; if (got != null) got(this, FileItem.Read(Channel.Reader(d))); m = c.Read(out d); }
                        if (m == Msg.Frame)
                        {
                            Bitmap bmp;
                            using (MemoryStream ms = new MemoryStream(d)) using (Image im = Image.FromStream(ms)) bmp = new Bitmap(im);
                            bool was = Unavailable; Unavailable = false;
                            if (was) Set(LinkState.On, "");
                            Action<ScreenLink, Bitmap> h = Frame;
                            if (h != null) h(this, bmp); else bmp.Dispose();
                        }
                        else if (m == Msg.FrameUnavailable) { if (!Unavailable) { Unavailable = true; Set(LinkState.On, ""); } }
                        int target = m == Msg.FrameUnavailable ? 1000 : (b ? 50 : 700);
                        int left = target - (int)(DateTime.UtcNow - began).TotalMilliseconds;
                        for (; left > 0 && Current(g) && big == b; left -= 50) Thread.Sleep(Math.Min(50, left));
                    }
                }
                catch (Exception e)
                {
                    if (!Current(g)) return;
                    Set(LinkState.Failed, e is HubException ? e.Message : "החיבור נותק. מנסה שוב...");
                }
                finally { if (c != null) c.Dispose(); lock (gate) if (channel == c) channel = null; }
                for (int i = 0; i < wait / 100 && Current(g); i++) Thread.Sleep(100);
                wait = Math.Min(15000, wait * 2);
            }
        }

        void Input(Msg m, Action<BinaryWriter> f)
        {
            Channel c; lock (gate) c = channel;
            if (c == null || State != LinkState.On) return;
            try { c.Send(m, f); } catch (Exception) { }
        }
        public void Mouse(int action, ushort x, ushort y, int wheel) { Input(Msg.Mouse, delegate(BinaryWriter w) { w.Write(action); w.Write(x); w.Write(y); w.Write(wheel); }); }
        public void Key(ushort vk, bool down, bool ext) { Input(Msg.Key, delegate(BinaryWriter w) { w.Write(vk); w.Write(down); w.Write(ext); }); }
    }

    /// <summary>File requests to one laptop. Use from one thread at a time.</summary>
    public class FileLink : IDisposable
    {
        readonly Channel ch;
        public FileLink(Settings s, SavedPeer p) { ch = Client.Open(s, p, "files"); ch.ReadTimeout = 60000; }

        public List<FileItem> List(string path)
        {
            ch.Send(Msg.List, delegate(BinaryWriter w) { w.Write(path); });
            return FileItem.Read(ch.Expect(Msg.ListResult));
        }

        /// <summary>Shows a short message on the device. A phone passes it on to a paired watch like any other notification.</summary>
        public void Note(string text)
        {
            ch.Send(Msg.Note, delegate(BinaryWriter w) { w.Write(text); });
            try { ch.Expect(Msg.Ok); } catch (EndOfStreamException) { throw new HubException("התוכנה במכשיר הזה ישנה ולא מקבלת הודעות. התקן בו את הגרסה החדשה."); }
        }

        public string Upload(string file, Action<long, long> progress, Func<bool> cancelled, bool toDesktop = false)
        {
            using (FileStream f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long size = f.Length;
                ch.Send(Msg.Put, delegate(BinaryWriter w) { w.Write(Path.GetFileName(file)); w.Write(size); w.Write(toDesktop); });
                ch.Expect(Msg.Ok);
                Files.Send(ch, f, size, delegate(long d) { if (progress != null) progress(d, size); }, cancelled);
                return ch.Expect(Msg.Ok).ReadString();
            }
        }

        public string Download(string path, string name, string folder, Action<long, long> progress, Func<bool> cancelled)
        {
            ch.Send(Msg.Get, delegate(BinaryWriter w) { w.Write(path); });
            long size = ch.Expect(Msg.Ok).ReadInt64();
            return Files.Save(ch, folder, name, size, delegate(long d) { if (progress != null) progress(d, size); }, cancelled);
        }

        public void Dispose() { ch.Dispose(); }
    }
}
