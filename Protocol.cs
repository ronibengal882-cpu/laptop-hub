using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Serialization;

namespace LaptopHub
{
    public class HubException : Exception { public HubException(string m) : base(m) { } }

    public enum Msg : byte
    {
        Hello = 1, Challenge, Proof, Accept, Reject,
        Frame = 20, FrameRequest, FrameSame, FrameUnavailable, Mouse, Key, DropReady, Dropped,
        List = 40, ListResult, Get, Put, Ok, Data, End, Error, Note
    }

    /// <summary>Length-prefixed messages over an encrypted stream.</summary>
    public class Channel : IDisposable
    {
        const int MaxAfterLogin = 32 * 1024 * 1024;
        readonly TcpClient tcp;
        readonly SslStream ssl;
        readonly object writeLock = new object();
        public int MaxMessage = 4096;
        public string PeerFingerprint;

        Channel(TcpClient t, SslStream s) { tcp = t; ssl = s; }

        public static Channel Connect(string host, int port, int timeoutMs)
        {
            TcpClient t = new TcpClient();
            try
            {
                IAsyncResult ar = t.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) throw new HubException("הלפטופ לא עונה. ודא שהוא דולק ושהתוכנה פתוחה בו.");
                t.EndConnect(ar);
                t.NoDelay = true; t.ReceiveTimeout = 20000; t.SendTimeout = 20000;
                string fp = null;
                // The certificate is self-signed: identity is proven by the login step, which signs its fingerprint.
                SslStream s = new SslStream(t.GetStream(), false, delegate(object o, X509Certificate c, X509Chain ch, SslPolicyErrors e)
                {
                    if (c == null) return false;
                    fp = Crypto.Fingerprint(c.GetRawCertData());
                    return true;
                });
                s.AuthenticateAsClient("LaptopHub", null, SslProtocols.Tls12, false);
                Channel r = new Channel(t, s); r.PeerFingerprint = fp; return r;
            }
            catch { t.Close(); throw; }
        }

        public static Channel Accept(TcpClient t, X509Certificate2 cert)
        {
            t.NoDelay = true; t.ReceiveTimeout = 20000; t.SendTimeout = 20000;
            SslStream s = new SslStream(t.GetStream(), false);
            s.AuthenticateAsServer(cert, false, SslProtocols.Tls12, false);
            return new Channel(t, s);
        }

        public void LoggedIn() { MaxMessage = MaxAfterLogin; }
        public int ReadTimeout { set { tcp.ReceiveTimeout = value; } }

        public void Send(Msg type, byte[] body) { Send(type, body, body == null ? 0 : body.Length); }
        public void Send(Msg type, byte[] body, int count)
        {
            byte[] head = new byte[5];
            Buffer.BlockCopy(BitConverter.GetBytes(count), 0, head, 0, 4);
            head[4] = (byte)type;
            lock (writeLock)
            {
                ssl.Write(head, 0, 5);
                if (count > 0) ssl.Write(body, 0, count);
                ssl.Flush();
            }
        }
        public void Send(Msg type, Action<BinaryWriter> fill) { Send(type, Pack(fill)); }

        public static byte[] Pack(Action<BinaryWriter> fill)
        {
            using (MemoryStream m = new MemoryStream())
            {
                BinaryWriter w = new BinaryWriter(m, Encoding.UTF8);
                fill(w); w.Flush();
                return m.ToArray();
            }
        }

        public Msg Read(out byte[] body)
        {
            byte[] head = ReadExact(5);
            int n = BitConverter.ToInt32(head, 0);
            if (n < 0 || n > MaxMessage) throw new HubException("התקבלה הודעה לא תקינה.");
            body = ReadExact(n);
            return (Msg)head[4];
        }

        public BinaryReader Expect(Msg type)
        {
            byte[] b; Msg m = Read(out b);
            if (m == Msg.Error || m == Msg.Reject) throw new HubException(Reader(b).ReadString());
            if (m != type) throw new HubException("התקבלה תשובה לא צפויה.");
            return Reader(b);
        }

        public static BinaryReader Reader(byte[] b) { return new BinaryReader(new MemoryStream(b), Encoding.UTF8); }

        byte[] ReadExact(int n)
        {
            byte[] b = new byte[n]; int at = 0;
            while (at < n)
            {
                int r = ssl.Read(b, at, n - at);
                if (r <= 0) throw new EndOfStreamException("החיבור נסגר.");
                at += r;
            }
            return b;
        }

        public void Dispose() { try { tcp.Close(); } catch { } }
    }

    public static class Crypto
    {
        public const int Iterations = 200000;

        public static byte[] Random(int n)
        {
            byte[] b = new byte[n];
            using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return b;
        }

        public static string NewCode()
        {
            // rejection sampling keeps every 8-digit code equally likely
            while (true)
            {
                uint v = BitConverter.ToUInt32(Random(4), 0);
                if (v < 4200000000u) return (v % 100000000u).ToString("D8");
            }
        }

        public static byte[] CodeKey(string code, byte[] salt)
        {
            return Pbkdf2(code, salt, Iterations);
        }

        /// <summary>PBKDF2-HMAC-SHA256, first 32 bytes. Written out because .NET before 4.7.2 (Windows 8, 8.1) only offers SHA-1.</summary>
        public static byte[] Pbkdf2(string password, byte[] salt, int rounds)
        {
            using (HMACSHA256 h = new HMACSHA256(Encoding.UTF8.GetBytes(password)))
            {
                byte[] first = new byte[salt.Length + 4]; Buffer.BlockCopy(salt, 0, first, 0, salt.Length); first[first.Length - 1] = 1;
                byte[] u = h.ComputeHash(first), r = (byte[])u.Clone();
                for (int i = 1; i < rounds; i++) { u = h.ComputeHash(u); for (int j = 0; j < 32; j++) r[j] ^= u[j]; }
                return r;
            }
        }

        public static byte[] Proof(byte[] key, string role, byte[] transcript)
        {
            using (HMACSHA256 h = new HMACSHA256(key))
            {
                byte[] r = Encoding.ASCII.GetBytes(role + "|");
                byte[] all = new byte[r.Length + transcript.Length];
                Buffer.BlockCopy(r, 0, all, 0, r.Length);
                Buffer.BlockCopy(transcript, 0, all, r.Length, transcript.Length);
                return h.ComputeHash(all);
            }
        }

        public static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int d = 0; for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        public static string Fingerprint(byte[] raw)
        {
            using (SHA256 s = SHA256.Create()) return BitConverter.ToString(s.ComputeHash(raw)).Replace("-", "");
        }

        public static string Protect(byte[] b) { return Convert.ToBase64String(ProtectedData.Protect(b, null, DataProtectionScope.CurrentUser)); }
        public static byte[] Unprotect(string s) { return ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser); }

        public static byte[] NewCertificate()
        {
            // Provider 24 (RSA and AES) can sign with SHA-256, which TLS 1.2 needs. The key container is temporary.
            CspParameters csp = new CspParameters(24, null, "LaptopHub-" + Guid.NewGuid().ToString("N"));
            using (RSACryptoServiceProvider rsa = new RSACryptoServiceProvider(2048, csp))
            {
                try
                {
                    X509Certificate2 c = new X509Certificate2(SelfSigned(rsa));
                    try { c.PrivateKey = rsa; return c.Export(X509ContentType.Pfx, "x"); } finally { c.Reset(); }
                }
                finally { rsa.PersistKeyInCsp = false; }
            }
        }

        // A minimal self-signed X.509 certificate for CN=LaptopHub, built by hand for the same reason as Pbkdf2.
        static byte[] SelfSigned(RSACryptoServiceProvider rsa)
        {
            RSAParameters k = rsa.ExportParameters(false);
            byte[] none = new byte[] { 5, 0 }, sha256Rsa = Der(0x30, Der(6, new byte[] { 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 1, 1, 11 }), none);
            byte[] name = Der(0x30, Der(0x31, Der(0x30, Der(6, new byte[] { 0x55, 4, 3 }), Der(12, Encoding.UTF8.GetBytes("LaptopHub")))));
            byte[] serial = Random(16); serial[0] = (byte)((serial[0] & 0x7F) | 1);
            byte[] key = Der(0x30, Der(0x30, Der(6, new byte[] { 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 1, 1, 1 }), none), Der(3, new byte[] { 0 }, Der(0x30, Unsigned(k.Modulus), Unsigned(k.Exponent))));
            byte[] body = Der(0x30, Der(0xA0, Der(2, new byte[] { 2 })), Der(2, serial), sha256Rsa, name, Der(0x30, Time(DateTime.UtcNow.AddDays(-2)), Time(DateTime.UtcNow.AddYears(20))), name, key);
            using (SHA256 h = SHA256.Create()) return Der(0x30, body, sha256Rsa, Der(3, new byte[] { 0 }, rsa.SignHash(h.ComputeHash(body), CryptoConfig.MapNameToOID("SHA256"))));
        }
        static byte[] Unsigned(byte[] b) { return (b[0] & 0x80) != 0 ? Der(2, new byte[] { 0 }, b) : Der(2, b); }
        static byte[] Time(DateTime t)
        {
            bool late = t.Year >= 2050; // X.509: two-digit years up to 2049, four-digit after
            return Der(late ? 24 : 23, Encoding.ASCII.GetBytes(t.ToString(late ? "yyyyMMddHHmmss" : "yyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + "Z"));
        }
        static byte[] Der(int tag, params byte[][] parts)
        {
            int n = 0; foreach (byte[] p in parts) n += p.Length;
            using (MemoryStream m = new MemoryStream())
            {
                m.WriteByte((byte)tag);
                if (n < 128) m.WriteByte((byte)n);
                else if (n < 256) { m.WriteByte(0x81); m.WriteByte((byte)n); }
                else { m.WriteByte(0x82); m.WriteByte((byte)(n >> 8)); m.WriteByte((byte)n); }
                foreach (byte[] p in parts) m.Write(p, 0, p.Length);
                return m.ToArray();
            }
        }
        public static X509Certificate2 LoadCertificate(byte[] pfx) { return new X509Certificate2(pfx, "x", X509KeyStorageFlags.UserKeySet); }
    }

    public class SavedPeer
    {
        public string Id = "", Name = "", Address = "", Token = "";
        public string Remote = ""; // private-network (Tailscale) address, used away from home
        public int Port = Net.Port;
    }

    public class Settings
    {
        public string MachineId = "";
        public string Certificate = "";
        public bool StartAgent;
        public List<SavedPeer> Laptops = new List<SavedPeer>();     // computers I may view
        public List<SavedPeer> Controllers = new List<SavedPeer>(); // computers allowed to view me

        [XmlIgnore] public string Folder;
        readonly object gate = new object();
        [XmlIgnore] public object Gate { get { return gate; } }

        public static string DefaultFolder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LaptopHub"); }
        }

        public static Settings Load(string folder)
        {
            Directory.CreateDirectory(folder);
            string f = Path.Combine(folder, "settings.xml");
            Settings s = null;
            if (File.Exists(f))
            {
                try { using (FileStream r = File.OpenRead(f)) s = (Settings)new XmlSerializer(typeof(Settings)).Deserialize(r); }
                catch { File.Copy(f, f + ".broken", true); }
            }
            if (s == null) s = new Settings();
            s.Folder = folder;
            if (s.MachineId == "") { s.MachineId = Guid.NewGuid().ToString("N"); s.Save(); }
            return s;
        }

        public void Save()
        {
            lock (gate)
            {
                string f = Path.Combine(Folder, "settings.xml"), t = f + ".tmp";
                using (FileStream w = File.Create(t)) new XmlSerializer(typeof(Settings)).Serialize(w, this);
                if (File.Exists(f)) File.Replace(t, f, null); else File.Move(t, f);
            }
        }

        public X509Certificate2 GetCertificate()
        {
            lock (gate)
            {
                if (Certificate != "")
                {
                    try { return Crypto.LoadCertificate(Crypto.Unprotect(Certificate)); } catch { }
                }
                byte[] pfx = Crypto.NewCertificate();
                Certificate = Crypto.Protect(pfx); Save();
                return Crypto.LoadCertificate(pfx);
            }
        }
    }

    public class Found { public string Id, Name, Address; public int Port; }

    public static class Net
    {
        public const int Port = 47801;
        public const int DiscoveryPort = 47802;
        public const string Ask = "LAPTOPHUB1?";
        public const string Reply = "LAPTOPHUB1!";

        public static string Clean(string s)
        {
            StringBuilder b = new StringBuilder();
            foreach (char c in s ?? "") if (!char.IsControl(c) && b.Length < 40) b.Append(c);
            return b.ToString();
        }

        /// <summary>This computer's Tailscale address (100.64.0.0/10), or "".</summary>
        public static string RemoteAddress()
        {
            try { foreach (IPAddress a in Dns.GetHostAddresses(Dns.GetHostName())) if (IsRemote(a.ToString())) return a.ToString(); } catch (SocketException) { }
            return "";
        }
        public static bool IsRemote(string s)
        {
            IPAddress a;
            if (!IPAddress.TryParse(s, out a) || a.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = a.GetAddressBytes(); return b[0] == 100 && (b[1] & 0xC0) == 64;
        }

        public static List<IPAddress> Broadcasts()
        {
            List<IPAddress> r = new List<IPAddress>();
            r.Add(IPAddress.Broadcast);
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.IPv4Mask == null) continue;
                    byte[] a = u.Address.GetAddressBytes(), m = u.IPv4Mask.GetAddressBytes();
                    for (int i = 0; i < 4; i++) a[i] = (byte)(a[i] | ~m[i]);
                    IPAddress x = new IPAddress(a);
                    if (!r.Contains(x)) r.Add(x);
                }
            }
            return r;
        }

        public static List<Found> Discover(int ms, IEnumerable<IPAddress> targets, int port)
        {
            Dictionary<string, Found> all = new Dictionary<string, Found>();
            using (UdpClient u = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            {
                u.EnableBroadcast = true;
                byte[] q = Encoding.UTF8.GetBytes(Ask);
                DateTime end = DateTime.UtcNow.AddMilliseconds(ms), again = DateTime.MinValue;
                while (DateTime.UtcNow < end && all.Count < 100)
                {
                    if (DateTime.UtcNow >= again)
                    {
                        foreach (IPAddress t in targets) { try { u.Send(q, q.Length, new IPEndPoint(t, port)); } catch (SocketException) { } }
                        again = DateTime.UtcNow.AddMilliseconds(700);
                    }
                    if (u.Available == 0) { System.Threading.Thread.Sleep(20); continue; }
                    try
                    {
                        IPEndPoint from = null;
                        string[] p = Encoding.UTF8.GetString(u.Receive(ref from)).Split('\n');
                        int prt;
                        if (p.Length != 4 || p[0] != Reply || p[1].Length != 64 || !int.TryParse(p[3], out prt) || prt < 1 || prt > 65535) continue;
                        Found f = new Found(); f.Id = p[1]; f.Name = Clean(p[2]); f.Port = prt; f.Address = from.Address.ToString();
                        if (!all.ContainsKey(f.Id)) all[f.Id] = f;
                    }
                    catch (SocketException) { }
                }
            }
            return new List<Found>(all.Values);
        }
    }
}
