package laptophub.app;

import android.content.Context;
import android.content.SharedPreferences;
import android.os.Build;
import android.os.SystemClock;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.math.BigInteger;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.NetworkInterface;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.KeyPairGenerator;
import java.security.KeyStore;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collections;
import java.util.Date;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.Semaphore;
import javax.crypto.Mac;
import javax.crypto.SecretKeyFactory;
import javax.crypto.spec.PBEKeySpec;
import javax.crypto.spec.SecretKeySpec;
import javax.net.ssl.KeyManagerFactory;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocket;
import javax.security.auth.x500.X500Principal;

/** The same protocol as the Windows and Linux programs: login with a one-time code, screen, files. */
final class Hub {
    static final int PORT = 47801, DISCOVERY = 47802;
    static final int HELLO = 1, CHALLENGE = 2, PROOF = 3, ACCEPT = 4, REJECT = 5, FRAME = 20, FRAME_REQUEST = 21, FRAME_SAME = 22, FRAME_UNAVAILABLE = 23, MOUSE = 24, KEY = 25,
            LIST = 40, LIST_RESULT = 41, GET = 42, PUT = 43, OK = 44, DATA = 45, END = 46, ERROR = 47, NOTE = 48;

    interface Device {
        byte[] grab(int width, int quality) throws Exception;
        void mouse(int action, double x, double y, int wheel);
        void key(int vk, boolean down);
        void release();
    }

    static final class Out {
        final ByteArrayOutputStream b = new ByteArrayOutputStream();
        Out raw(byte[] v) { b.write(v, 0, v.length); return this; }
        Out bool(boolean v) { b.write(v ? 1 : 0); return this; }
        Out i32(int v) { return raw(ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN).putInt(v).array()); }
        Out i64(long v) { return raw(ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN).putLong(v).array()); }
        Out text(String s) {
            byte[] d = s.getBytes(StandardCharsets.UTF_8);
            int n = d.length;
            for (; n >= 0x80; n >>>= 7) b.write(n & 0x7F | 0x80);
            b.write(n);
            return raw(d);
        }
        byte[] done() { return b.toByteArray(); }
    }

    static final class In {
        final ByteBuffer b;
        In(byte[] d) { b = ByteBuffer.wrap(d).order(ByteOrder.LITTLE_ENDIAN); }
        byte[] raw(int n) throws IOException {
            if (n < 0 || n > b.remaining()) throw new IOException("short message");
            byte[] r = new byte[n];
            b.get(r);
            return r;
        }
        boolean bool() throws IOException { return raw(1)[0] != 0; }
        int u16() throws IOException { byte[] r = raw(2); return r[0] & 255 | (r[1] & 255) << 8; }
        int i32() throws IOException { return ByteBuffer.wrap(raw(4)).order(ByteOrder.LITTLE_ENDIAN).getInt(); }
        long i64() throws IOException { return ByteBuffer.wrap(raw(8)).order(ByteOrder.LITTLE_ENDIAN).getLong(); }
        String text() throws IOException {
            int n = 0;
            for (int shift = 0; ; shift += 7) {
                if (shift > 28) throw new IOException("bad text");
                int c = raw(1)[0];
                n |= (c & 0x7F) << shift;
                if ((c & 0x80) == 0) break;
            }
            return new String(raw(n), StandardCharsets.UTF_8);
        }
    }

    static final class Msg {
        final int kind;
        final byte[] body;
        Msg(int k, byte[] b) { kind = k; body = b; }
        In in() { return new In(body); }
    }

    static final class Channel {
        final Socket s;
        final DataInputStream in;
        final OutputStream out;
        int limit = 4096;
        Channel(Socket s) throws IOException { this.s = s; in = new DataInputStream(s.getInputStream()); out = s.getOutputStream(); }
        void send(int kind, byte[] b) throws IOException { send(kind, b, b.length); }
        void send(int kind, byte[] b, int n) throws IOException {
            byte[] all = new byte[5 + n];
            ByteBuffer.wrap(all).order(ByteOrder.LITTLE_ENDIAN).putInt(n).put((byte) kind).put(b, 0, n);
            out.write(all);
            out.flush();
        }
        Msg read() throws IOException {
            byte[] h = new byte[5];
            in.readFully(h);
            int n = ByteBuffer.wrap(h).order(ByteOrder.LITTLE_ENDIAN).getInt();
            if (n < 0 || n > limit) throw new IOException("bad length");
            byte[] b = new byte[n];
            in.readFully(b);
            return new Msg(h[4], b);
        }
        In expect(int kind) throws IOException {
            Msg m = read();
            if (m.kind != kind) throw new IOException("unexpected message");
            return m.in();
        }
    }

    private final Context app;
    private final Device device;
    private final SharedPreferences saved;
    private final SecureRandom random = new SecureRandom();
    private final SSLContext tls;
    private final Map<Socket, String> live = new LinkedHashMap<>();
    private final Semaphore logins = new Semaphore(8);
    final String id;
    private ServerSocket tcp;
    private DatagramSocket udp;
    private volatile boolean stopped;
    private String code;
    private long until;
    private int wrong;

    Hub(Context c, Device d) throws Exception {
        app = c.getApplicationContext();
        device = d;
        saved = app.getSharedPreferences("controllers", Context.MODE_PRIVATE);
        KeyStore ks = KeyStore.getInstance("AndroidKeyStore");
        ks.load(null);
        if (!ks.containsAlias("hub")) { // the private key is made inside the phone's key store and never leaves it
            KeyPairGenerator g = KeyPairGenerator.getInstance("RSA", "AndroidKeyStore");
            long now = System.currentTimeMillis(), day = 86400000L;
            g.initialize(new KeyGenParameterSpec.Builder("hub", KeyProperties.PURPOSE_SIGN | KeyProperties.PURPOSE_VERIFY).setKeySize(2048)
                    .setDigests(KeyProperties.DIGEST_NONE, KeyProperties.DIGEST_SHA256, KeyProperties.DIGEST_SHA384, KeyProperties.DIGEST_SHA512)
                    .setSignaturePaddings(KeyProperties.SIGNATURE_PADDING_RSA_PKCS1, KeyProperties.SIGNATURE_PADDING_RSA_PSS)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE) // Android's TLS does the PSS padding itself
                    .setCertificateSubject(new X500Principal("CN=LaptopHub")).setCertificateSerialNumber(new BigInteger(64, random).add(BigInteger.ONE))
                    .setCertificateNotBefore(new Date(now - 2 * day)).setCertificateNotAfter(new Date(now + 7300 * day)).build());
            g.generateKeyPair();
        }
        id = hex(MessageDigest.getInstance("SHA-256").digest(ks.getCertificate("hub").getEncoded())).toUpperCase(Locale.ROOT);
        KeyManagerFactory f = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm());
        f.init(ks, null);
        tls = SSLContext.getInstance("TLS");
        tls.init(f.getKeyManagers(), null, null);
        newCode();
    }

    synchronized void newCode() {
        code = String.format(Locale.ROOT, "%08d", random.nextInt(100000000));
        until = SystemClock.elapsedRealtime() + 600000;
        wrong = 0;
    }
    synchronized String code() {
        if (SystemClock.elapsedRealtime() > until) newCode();
        return code;
    }
    List<String> viewers() {
        List<String> l = new ArrayList<>();
        synchronized (live) { for (String n : live.values()) if (!n.isEmpty()) l.add(n); }
        return l;
    }
    static String name() { String n = Build.MODEL == null ? "Android" : Build.MODEL; return n.length() > 40 ? n.substring(0, 40) : n; }

    void start() throws IOException {
        tcp = new ServerSocket(PORT, 16);
        udp = new DatagramSocket(DISCOVERY);
        run(this::accept);
        run(this::discovery);
    }
    private static void run(Runnable r) { Thread t = new Thread(r); t.setDaemon(true); t.start(); }
    private static void pause() { try { Thread.sleep(50); } catch (InterruptedException e) { Thread.currentThread().interrupt(); } }

    private void discovery() {
        byte[] answer = ("LAPTOPHUB1!\n" + id + "\n" + name() + "\n" + PORT).getBytes(StandardCharsets.UTF_8);
        while (!stopped) {
            try {
                DatagramPacket p = new DatagramPacket(new byte[256], 256);
                udp.receive(p);
                if ("LAPTOPHUB1?".equals(new String(p.getData(), 0, p.getLength(), StandardCharsets.UTF_8))) udp.send(new DatagramPacket(answer, answer.length, p.getSocketAddress()));
            } catch (IOException e) { pause(); }
        }
    }

    private void accept() {
        while (!stopped) {
            try {
                Socket s = tcp.accept();
                if (logins.tryAcquire()) run(() -> serve(s)); else s.close();
            } catch (IOException e) { pause(); }
        }
    }

    private void serve(Socket s) {
        boolean waiting = true;
        // a peer that stalls during login is cut off, so it cannot hold a login slot forever
        Thread cut = new Thread(() -> { try { Thread.sleep(25000); s.close(); } catch (InterruptedException | IOException e) { /* logged in or gone */ } });
        cut.setDaemon(true);
        cut.start();
        try {
            s.setSoTimeout(20000);
            s.setTcpNoDelay(true);
            SSLSocket t = (SSLSocket) tls.getSocketFactory().createSocket(s, "", 0, true);
            t.setUseClientMode(false);
            t.setEnabledProtocols(new String[] {"TLSv1.2"});
            t.startHandshake();
            Channel ch = new Channel(t);
            String[] who = login(ch);
            if (who == null) return;
            cut.interrupt();
            logins.release();
            waiting = false;
            ch.limit = 32 * 1024 * 1024;
            synchronized (live) { if (stopped) return; live.put(s, who[0].equals("screen") ? who[2] : ""); }
            if (!saved.contains(who[1])) return; // access may have been revoked in between
            if (who[0].equals("screen")) screen(ch);
            else if (who[0].equals("files")) { t.setSoTimeout(0); new Files(app, ch).run(); }
        } catch (Exception e) { // a dropped connection ends this client only
            android.util.Log.i("LaptopHub", "connection ended", e);
        } finally {
            cut.interrupt();
            if (waiting) logins.release();
            synchronized (live) { live.remove(s); }
            try { s.close(); } catch (IOException e) { /* already closed */ }
        }
    }

    private String[] login(Channel ch) throws Exception {
        In r = ch.expect(HELLO);
        boolean pair = r.bool();
        String purpose = r.text(), mid = r.text(), name = r.text();
        byte[] cn = r.raw(32), sn = new byte[32], salt = new byte[16];
        if (mid.length() != 32) return null;
        random.nextBytes(sn);
        random.nextBytes(salt);
        ch.send(CHALLENGE, new Out().raw(sn).raw(salt).done());
        byte[] tr = new Out().text("LaptopHub1").bool(pair).text(purpose).text(mid).text(name).raw(cn).raw(sn).raw(salt).text(id).done();
        byte[] key = new byte[32];
        random.nextBytes(key); // an unknown computer is checked against a random key, and always fails
        String used = null, entry = null;
        if (pair) {
            used = code();
            key = derive(used, salt);
        } else {
            entry = saved.getString(mid, null);
            if (entry != null) key = unhex(entry);
        }
        boolean ok = MessageDigest.isEqual(ch.expect(PROOF).raw(32), proof(key, "client", tr)) && (pair || entry != null);
        if (pair) synchronized (this) { // the code works once, and five wrong guesses replace it
            if (!used.equals(code) || SystemClock.elapsedRealtime() > until) ok = false;
            if (ok || ++wrong >= 5) newCode();
        }
        if (!ok) {
            ch.send(REJECT, new Out().text(pair ? "הקוד לא נכון או שפג תוקפו. בדוק את הקוד שמופיע בטלפון." : "הטלפון לא מזהה את המחשב הזה. הסר אותו והוסף מחדש עם קוד.").done());
            return null;
        }
        byte[] token = new byte[pair ? 32 : 0];
        if (pair) {
            random.nextBytes(token);
            saved.edit().putString(mid, hex(token)).commit();
        }
        String remote = ""; // the Tailscale address, 100.64.0.0/10
        for (String a : addresses()) {
            String[] p = a.split("\\.");
            if (p[0].equals("100") && (Integer.parseInt(p[1]) & 0xC0) == 64) remote = a;
        }
        ch.send(ACCEPT, new Out().raw(proof(key, "server", tr)).text(name()).i32(token.length).raw(token).text(remote).done());
        name = name.replaceAll("\\p{Cntrl}", "");
        return new String[] {purpose, mid, name.isEmpty() ? "?" : name.substring(0, Math.min(40, name.length()))};
    }

    private static byte[] derive(String code, byte[] salt) throws Exception {
        if (Build.VERSION.SDK_INT >= 26) return SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(new PBEKeySpec(code.toCharArray(), salt, 200000, 256)).getEncoded();
        Mac m = Mac.getInstance("HmacSHA256"); // older phones have no PBKDF2 with SHA-256, so the same steps are done here
        m.init(new SecretKeySpec(code.getBytes(StandardCharsets.US_ASCII), "HmacSHA256"));
        m.update(salt);
        byte[] u = m.doFinal(new byte[] {0, 0, 0, 1}), t = u.clone();
        for (int i = 1; i < 200000; i++) {
            u = m.doFinal(u);
            for (int j = 0; j < 32; j++) t[j] ^= u[j];
        }
        return t;
    }

    private static byte[] proof(byte[] key, String role, byte[] tr) throws Exception {
        Mac m = Mac.getInstance("HmacSHA256");
        m.init(new SecretKeySpec(key, "HmacSHA256"));
        m.update((role + "|").getBytes(StandardCharsets.US_ASCII));
        return m.doFinal(tr);
    }

    private void screen(Channel ch) throws Exception {
        ch.s.setSoTimeout(30000); // the viewer asks for a picture at least every few seconds
        byte[] last = null;
        try {
            while (true) {
                Msg m = ch.read();
                In r = m.in();
                if (m.kind == FRAME_REQUEST) {
                    int w = Math.max(160, Math.min(7680, r.i32())), q = Math.max(20, Math.min(95, r.i32()));
                    boolean fresh = r.bool();
                    byte[] j;
                    try { j = device.grab(w, q); } catch (Exception e) { last = null; ch.send(FRAME_UNAVAILABLE, new byte[0]); continue; }
                    if (!fresh && Arrays.equals(j, last)) ch.send(FRAME_SAME, new byte[0]);
                    else { ch.send(FRAME, j); last = j; }
                } else if (m.kind == MOUSE) {
                    int a = r.i32();
                    double x = r.u16() / 65535.0, y = r.u16() / 65535.0;
                    if (a >= 0 && a <= 7) device.mouse(a, x, y, r.i32());
                } else if (m.kind == KEY) { int vk = r.u16(); device.key(vk, r.bool()); }
            }
        } finally { device.release(); }
    }

    void forgetAll() { saved.edit().clear().commit(); disconnectAll(); newCode(); }
    private void disconnectAll() {
        List<Socket> l;
        synchronized (live) { l = new ArrayList<>(live.keySet()); }
        for (Socket s : l) try { s.close(); } catch (IOException e) { /* already closed */ }
    }
    void stop() {
        synchronized (live) { stopped = true; }
        try { if (tcp != null) tcp.close(); } catch (IOException e) { /* already closed */ }
        if (udp != null) udp.close();
        disconnectAll();
    }

    static List<String> addresses() {
        List<String> l = new ArrayList<>();
        try {
            for (NetworkInterface n : Collections.list(NetworkInterface.getNetworkInterfaces()))
                for (InetAddress a : Collections.list(n.getInetAddresses())) if (a instanceof Inet4Address && !a.isLoopbackAddress()) l.add(a.getHostAddress());
        } catch (IOException | NullPointerException e) { /* no network */ }
        return l;
    }
    static String hex(byte[] b) { StringBuilder s = new StringBuilder(); for (byte x : b) s.append(String.format("%02x", x)); return s.toString(); }
    static byte[] unhex(String s) { byte[] b = new byte[s.length() / 2]; for (int i = 0; i < b.length; i++) b[i] = (byte) Integer.parseInt(s.substring(i * 2, i * 2 + 2), 16); return b; }
}
