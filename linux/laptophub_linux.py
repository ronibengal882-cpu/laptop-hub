#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""LaptopHub for Linux and Mac: lets the main Windows computer see and control this laptop.

Mac: runs in Terminal with the python3 of Apple's command line tools; asks for Screen Recording and Accessibility.
Linux:

Needs python3, GTK 3 (python3-gi, gir1.2-gtk-3.0), libXtst and openssl.
Works in an X11 ("Xorg") session; Wayland does not allow one program to view or control the desktop.
"""
import ctypes
import hashlib
import hmac
import io
import json
import os
import re
import secrets
import shutil
import socket
import ssl
import struct
import subprocess
import sys
import tempfile
import threading
import time
import unicodedata
import uuid

PORT, DISCOVERY_PORT = 47801, 47802
ASK, REPLY = b"LAPTOPHUB1?", "LAPTOPHUB1!"
HELLO, CHALLENGE, PROOF, ACCEPT, REJECT = 1, 2, 3, 4, 5
FRAME, FRAME_REQUEST, FRAME_SAME, FRAME_UNAVAILABLE, MOUSE, KEY, DROP_READY, DROPPED = 20, 21, 22, 23, 24, 25, 26, 27
LIST, LIST_RESULT, GET, PUT, OK, DATA, END, ERROR, NOTE = 40, 41, 42, 43, 44, 45, 46, 47, 48
ITERATIONS, CHUNK = 200000, 256 * 1024


class Writer:
    """Same byte layout as .NET BinaryWriter."""

    def __init__(self):
        self.b = io.BytesIO()

    def raw(self, v):
        self.b.write(v)
        return self

    def boolean(self, v):
        return self.raw(b"\1" if v else b"\0")

    def i32(self, v):
        return self.raw(struct.pack("<i", v))

    def i64(self, v):
        return self.raw(struct.pack("<q", v))

    def text(self, s):
        d = s.encode("utf-8", "replace")
        n = len(d)
        while n >= 0x80:
            self.raw(bytes([n & 0x7F | 0x80]))
            n >>= 7
        return self.raw(bytes([n]) + d)

    def done(self):
        return self.b.getvalue()


class Reader:
    def __init__(self, d):
        self.d, self.at = d, 0

    def raw(self, n):
        if n < 0 or self.at + n > len(self.d):
            raise ValueError("short message")
        r = self.d[self.at:self.at + n]
        self.at += n
        return r

    def boolean(self):
        return self.raw(1) != b"\0"

    def u16(self):
        return struct.unpack("<H", self.raw(2))[0]

    def i32(self):
        return struct.unpack("<i", self.raw(4))[0]

    def i64(self):
        return struct.unpack("<q", self.raw(8))[0]

    def text(self):
        n = shift = 0
        while True:
            c = self.raw(1)[0]
            n |= (c & 0x7F) << shift
            shift += 7
            if c < 0x80:
                break
            if shift > 28:
                raise ValueError("bad text")
        return self.raw(n).decode("utf-8")


class Channel:
    def __init__(self, sock):
        self.s, self.limit = sock, 4096

    def send(self, kind, body=b""):
        self.s.sendall(struct.pack("<iB", len(body), kind) + body)

    def _exact(self, n):
        out = bytearray()
        while len(out) < n:
            d = self.s.recv(min(65536, n - len(out)))
            if not d:
                raise EOFError("closed")
            out += d
        return bytes(out)

    def read(self):
        n, kind = struct.unpack("<iB", self._exact(5))
        if n < 0 or n > self.limit:
            raise ValueError("bad length")
        return kind, self._exact(n)

    def expect(self, kind):
        k, b = self.read()
        if k != kind:
            raise ValueError("unexpected message")
        return Reader(b)


def clean(s):
    return "".join(c for c in s if unicodedata.category(c) != "Cc")[:40]


def safe_name(n):
    """Only the bare file name is used, so a peer cannot choose another folder."""
    n = re.sub(r'[\x00-\x1f"<>|:*?]', "_", n.replace("\\", "/").split("/")[-1]).strip().rstrip(".")
    if len(n) > 80:  # Hebrew letters take two bytes and Linux allows 255 bytes in a name
        n = n[:50] + n[-30:]
    return n or "קובץ_"


def transcript(pair, purpose, mid, name, cn, sn, salt, fp):
    return Writer().text("LaptopHub1").boolean(pair).text(purpose).text(mid).text(name).raw(cn).raw(sn).raw(salt).text(fp).done()


def proof(key, role, tr):
    return hmac.new(key, role.encode() + b"|" + tr, hashlib.sha256).digest()


class Settings:
    def __init__(self, folder):
        self.folder, self.lock = folder, threading.RLock()
        os.makedirs(folder, mode=0o700, exist_ok=True)
        self.file = os.path.join(folder, "settings.json")
        self.controllers = {}
        if os.path.exists(self.file):
            try:
                with open(self.file, encoding="utf-8") as f:
                    self.controllers = json.load(f)["controllers"]
            except (ValueError, KeyError):
                shutil.copy(self.file, self.file + ".broken")
        self.cert, self.key = os.path.join(folder, "cert.pem"), os.path.join(folder, "key.pem")
        if not (os.path.exists(self.cert) and os.path.exists(self.key)):
            old = os.umask(0o077)
            try:
                subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-sha256", "-days", "7300",
                                "-subj", "/CN=LaptopHub", "-keyout", self.key, "-out", self.cert],
                               check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            finally:
                os.umask(old)

    def save(self):
        with self.lock:
            tmp = self.file + ".tmp"
            with os.fdopen(os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), "w", encoding="utf-8") as f:
                json.dump({"controllers": self.controllers}, f)
            os.replace(tmp, self.file)


class Agent:
    def __init__(self, settings, desktop, receive_to):
        self.settings, self.desktop, self.receive_to = settings, desktop, receive_to
        with open(settings.cert) as f:
            self.id = hashlib.sha256(ssl.PEM_cert_to_DER_cert(f.read())).hexdigest().upper()
        self.ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        self.ctx.minimum_version = ssl.TLSVersion.TLSv1_2
        self.ctx.load_cert_chain(settings.cert, settings.key)
        self.lock, self.logins = threading.RLock(), threading.Semaphore(8)
        self.live, self.stopped = {}, False
        self.new_code()

    def new_code(self):
        with self.lock:
            self._code, self._until, self._wrong = "%08d" % secrets.randbelow(10 ** 8), time.monotonic() + 600, 0

    @property
    def code(self):
        with self.lock:
            if time.monotonic() > self._until:
                self.new_code()
            return self._code

    @property
    def viewers(self):
        with self.lock:
            return [n for n in self.live.values() if n]

    def start(self, host="0.0.0.0", port=PORT, discovery=DISCOVERY_PORT):
        self.tcp = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        if os.name == "posix":
            self.tcp.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.tcp.bind((host, port))
        self.tcp.listen(16)
        self.port = self.tcp.getsockname()[1]
        self.udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.udp.bind((host, discovery))
        for f in (self._accept, self._discovery):
            threading.Thread(target=f, daemon=True).start()

    def _discovery(self):
        answer = "\n".join([REPLY, self.id, clean(socket.gethostname()), str(self.port)]).encode()
        while not self.stopped:
            try:
                q, who = self.udp.recvfrom(256)
                if q == ASK:
                    self.udp.sendto(answer, who)
            except OSError:
                time.sleep(0.05)

    def _accept(self):
        while not self.stopped:
            try:
                s, _ = self.tcp.accept()
            except OSError:
                time.sleep(0.05)
                continue
            if self.logins.acquire(blocking=False):
                threading.Thread(target=self._serve, args=(s,), daemon=True).start()
            else:
                s.close()

    @staticmethod
    def _kill(s):
        try:
            s.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass

    def _serve(self, s):
        waiting, tls = True, None
        # a peer that stalls during login is cut off, so it cannot hold a login slot forever
        cut = threading.Timer(25, self._kill, [s])
        cut.daemon = True
        cut.start()
        try:
            s.settimeout(20)
            s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            tls = self.ctx.wrap_socket(s, server_side=True)
            ch = Channel(tls)
            who = self._login(ch)
            if not who:
                return
            cut.cancel()
            self.logins.release()
            waiting = False
            purpose, mid, name = who
            ch.limit = 32 * 1024 * 1024
            with self.lock:
                if self.stopped:
                    return
                self.live[tls] = name if purpose == "screen" else ""
            with self.settings.lock:  # access may have been revoked in between
                if mid not in self.settings.controllers:
                    return
            if purpose == "screen":
                self._screen(ch)
            elif purpose == "files":
                self._files(ch)
        except Exception:  # a dropped connection ends this client only
            pass
        finally:
            cut.cancel()
            if waiting:
                self.logins.release()
            with self.lock:
                self.live.pop(tls, None)
            (tls or s).close()

    def _login(self, ch):
        r = ch.expect(HELLO)
        pair, purpose, mid, name, cn = r.boolean(), r.text(), r.text(), r.text(), r.raw(32)
        if len(mid) != 32:
            return None
        sn, salt = secrets.token_bytes(32), secrets.token_bytes(16)
        ch.send(CHALLENGE, sn + salt)
        tr = transcript(pair, purpose, mid, name, cn, sn, salt, self.id)
        key = used = None
        if pair:
            used = self.code
            key = hashlib.pbkdf2_hmac("sha256", used.encode(), salt, ITERATIONS, 32)
        else:
            with self.settings.lock:
                c = self.settings.controllers.get(mid)
            if c:
                key = bytes.fromhex(c["token"])
        ok = hmac.compare_digest(ch.expect(PROOF).raw(32), proof(key or secrets.token_bytes(32), "client", tr))
        if pair:
            with self.lock:  # the code works once, and five wrong guesses replace it
                if self._code != used or time.monotonic() > self._until:
                    ok = False
                self._wrong += 1
                if ok or self._wrong >= 5:
                    self.new_code()
        if not ok:
            ch.send(REJECT, Writer().text("הקוד לא נכון או שפג תוקפו. בדוק את הקוד שמופיע בלפטופ." if pair
                                          else "הלפטופ לא מזהה את המחשב הזה. הסר אותו והוסף מחדש עם קוד.").done())
            return None
        token = b""
        if pair:
            token = secrets.token_bytes(32)
            with self.settings.lock:
                self.settings.controllers[mid] = {"name": clean(name), "token": token.hex()}
                self.settings.save()
        ch.send(ACCEPT, Writer().raw(proof(key, "server", tr)).text(clean(socket.gethostname())).i32(len(token)).raw(token).text(remote_address()).done())
        return purpose, mid, clean(name) or "?"

    def _screen(self, ch):
        ch.s.settimeout(30)  # the viewer asks for a frame at least every few seconds
        last, keys, buttons = None, set(), set()
        drops, ready, press = [], False, (0, 0)
        try:
            while True:
                kind, body = ch.read()
                r = Reader(body)
                if kind == FRAME_REQUEST:
                    while drops:
                        ch.send(DROPPED, self._items(drops.pop(0)))
                    width, quality, fresh = max(160, min(7680, r.i32())), max(20, min(95, r.i32())), r.boolean()
                    try:
                        jpg = self.desktop.grab(width, quality)
                    except Exception:
                        last = None
                        ch.send(FRAME_UNAVAILABLE)
                        continue
                    if jpg == last and not fresh:
                        ch.send(FRAME_SAME)
                    else:
                        ch.send(FRAME, jpg)
                        last = jpg
                elif kind == MOUSE:
                    action, x, y, wheel = r.i32(), r.u16(), r.u16(), r.i32()
                    if 0 <= action <= 7:
                        self.desktop.mouse(action, x, y, max(-1200, min(1200, wheel)))
                        if action in (1, 3, 5):
                            buttons.add(action)
                        elif action in (2, 4, 6):
                            buttons.discard(action - 1)
                        if ready and action == 1:
                            press = (x, y)
                        elif ready and action == 2:
                            self.desktop.release_box()
                        elif ready and action == 0 and 1 in buttons and abs(x - press[0]) + abs(y - press[1]) > 1500:
                            self.desktop.offer_box(drops.append)
                elif kind == DROP_READY:  # the viewer knows how to fetch dropped files
                    ready = True
                elif kind == KEY:
                    k = (r.u16(), None)
                    down, ext = r.boolean(), r.boolean()
                    k = (k[0], ext)
                    self.desktop.key(k[0], down, ext)
                    (keys.add if down else keys.discard)(k)
        finally:  # never leave a key stuck after a dropped connection
            for vk, ext in keys:
                self.desktop.key(vk, False, ext)
            for b in buttons:
                self.desktop.release(b)
            if ready:
                self.desktop.release_box()

    @staticmethod
    def _items(paths):
        found = [p for p in paths if os.path.isdir(p) or os.path.isfile(p)][:1000]
        w = Writer().i32(len(found))
        for p in found:
            w.text(os.path.basename(p.rstrip("/"))).text(p).boolean(os.path.isdir(p)).i64(0 if os.path.isdir(p) else os.path.getsize(p))
        return w.done()

    def _files(self, ch):
        ch.s.settimeout(None)  # an open file window may stay idle
        while True:
            kind, body = ch.read()
            r = Reader(body)
            if kind == LIST:
                self._list(ch, r.text())
            elif kind == GET:
                self._get(ch, r.text())
            elif kind == PUT:
                name, size = r.text(), r.i64()
                desk = r.at < len(r.d) and r.boolean()  # older main computers do not send this
                self._put(ch, name, size, user_dir("DESKTOP", "Desktop") if desk else self.receive_to)
            elif kind == NOTE:
                self._note(ch, r.text()[:1000])
            else:
                raise ValueError("unknown request")

    @staticmethod
    def _note(ch, text):
        """A short message from the main computer, shown as a notification."""
        if sys.platform == "darwin":  # the text is passed as an argument, never as part of the script
            command = ["osascript", "-e", "on run a", "-e", 'display notification (item 1 of a) with title "LaptopHub"', "-e", "end run", text]
        else:
            command = ["notify-send", "--", "LaptopHub", text.replace("&", "&amp;").replace("<", "&lt;")]
        try:
            subprocess.run(command, check=True, timeout=10, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        except (OSError, subprocess.SubprocessError):
            return ch.send(ERROR, Writer().text("המחשב הזה לא הצליח להציג את ההודעה.").done())
        ch.send(OK)

    @staticmethod
    def _error(ch, e):
        t = {FileNotFoundError: "לא נמצא.", PermissionError: "אין הרשאה לפתוח את זה."}.get(type(e), str(e))
        ch.send(ERROR, Writer().text(t).done())

    def _list(self, ch, path):
        items = []
        try:
            if path == "":
                home = os.path.expanduser("~")
                for label, key, fallback in (("שולחן העבודה", "DESKTOP", "Desktop"), ("מסמכים", "DOCUMENTS", "Documents"), ("הורדות", "DOWNLOAD", "Downloads"),
                                             ("תמונות", "PICTURES", "Pictures"), ("סרטונים", "VIDEOS", "Videos")):
                    p = user_dir(key, fallback)
                    if os.path.isdir(p) and p != home:
                        items.append((label, p, True, 0))
                items += [("תיקיית הבית", home, True, 0), ("כל המחשב", os.path.abspath(os.sep), True, 0)]
            else:
                for e in sorted(os.scandir(path), key=lambda e: (not e.is_dir(), e.name.lower())):
                    if e.name.startswith("."):
                        continue
                    try:
                        folder = e.is_dir()
                        if folder or e.is_file():
                            items.append((e.name, e.path, folder, 0 if folder else e.stat().st_size))
                    except OSError:
                        pass
        except OSError as e:
            return self._error(ch, e)
        w = Writer().i32(len(items[:20000]))
        for name, p, folder, size in items[:20000]:
            w.text(name).text(p).boolean(folder).i64(size)
        ch.send(LIST_RESULT, w.done())

    def _get(self, ch, path):
        try:
            if not os.path.isfile(path):  # a pipe or a device would block forever
                raise FileNotFoundError()
            f = open(path, "rb")
        except OSError as e:
            return self._error(ch, e)
        with f:
            size = left = os.fstat(f.fileno()).st_size
            ch.send(OK, struct.pack("<q", size))
            while left:
                d = f.read(min(CHUNK, left))
                if not d:
                    raise IOError("file changed")
                ch.send(DATA, d)
                left -= len(d)
            ch.send(END)

    def _put(self, ch, name, size, folder):
        part = os.path.join(folder, uuid.uuid4().hex + ".part")
        try:
            os.makedirs(folder, exist_ok=True)
            if size < 0 or shutil.disk_usage(folder).free < size + 50 * 1024 * 1024:
                raise OSError("אין מספיק מקום פנוי בלפטופ.")
            f = open(part, "xb")
        except OSError as e:
            return self._error(ch, e)
        try:
            with f:
                ch.send(OK)
                done = 0
                while True:
                    kind, d = ch.read()
                    if kind == END:
                        break
                    done += len(d)
                    if kind != DATA or done > size:
                        raise ValueError("bad transfer")
                    f.write(d)
                if done != size:
                    raise ValueError("incomplete")
            stem, ext = os.path.splitext(safe_name(name))
            with self.lock:  # choose a free name, never overwrite
                i, final = 1, os.path.join(folder, stem + ext)
                while os.path.lexists(final):
                    i += 1
                    final = os.path.join(folder, "%s (%d)%s" % (stem, i, ext))
                os.rename(part, final)
        except BaseException:
            if os.path.exists(part):
                os.remove(part)
            raise
        ch.send(OK, Writer().text(final).done())

    def forget_all(self):
        with self.settings.lock:
            self.settings.controllers.clear()
            self.settings.save()
        self.disconnect_all()
        self.new_code()

    def disconnect_all(self):
        with self.lock:
            live = list(self.live)
        for s in live:
            self._kill(s)

    def stop(self):
        self.stopped = True
        self.tcp.close()
        self.udp.close()
        self.disconnect_all()


def user_dir(key, fallback):
    try:
        p = subprocess.run(["xdg-user-dir", key], stdout=subprocess.PIPE, timeout=5).stdout.decode().strip()
        if p:
            return p
    except (OSError, subprocess.SubprocessError):
        pass
    return os.path.join(os.path.expanduser("~"), fallback)


KEYSYMS = {0x08: 0xFF08, 0x09: 0xFF09, 0x0D: 0xFF0D, 0x10: 0xFFE1, 0x11: 0xFFE3, 0x12: 0xFFE9, 0x13: 0xFF13, 0x14: 0xFFE5, 0x1B: 0xFF1B, 0x20: 0x20,
           0x21: 0xFF55, 0x22: 0xFF56, 0x23: 0xFF57, 0x24: 0xFF50, 0x25: 0xFF51, 0x26: 0xFF52, 0x27: 0xFF53, 0x28: 0xFF54, 0x2C: 0xFF61, 0x2D: 0xFF63, 0x2E: 0xFFFF,
           0x5B: 0xFFEB, 0x5C: 0xFFEC, 0x5D: 0xFF67, 0x6A: 0xFFAA, 0x6B: 0xFFAB, 0x6D: 0xFFAD, 0x6E: 0xFFAE, 0x6F: 0xFFAF, 0x90: 0xFF7F, 0x91: 0xFF14,
           0xA0: 0xFFE1, 0xA1: 0xFFE2, 0xA2: 0xFFE3, 0xA3: 0xFFE4, 0xA4: 0xFFE9, 0xA5: 0xFFEA,
           0xBA: 0x3B, 0xBB: 0x3D, 0xBC: 0x2C, 0xBD: 0x2D, 0xBE: 0x2E, 0xBF: 0x2F, 0xC0: 0x60, 0xDB: 0x5B, 0xDC: 0x5C, 0xDD: 0x5D, 0xDE: 0x27}
EXTENDED = {0x0D: 0xFF8D, 0x11: 0xFFE4, 0x12: 0xFFEA}


def keysym(vk, ext):
    """Windows virtual key -> X11 keysym (0 when there is none)."""
    if ext and vk in EXTENDED:
        return EXTENDED[vk]
    if 0x30 <= vk <= 0x39:
        return vk
    if 0x41 <= vk <= 0x5A:
        return vk + 32
    if 0x60 <= vk <= 0x69:
        return 0xFFB0 + vk - 0x60
    if 0x70 <= vk <= 0x87:
        return 0xFFBE + vk - 0x70
    return KEYSYMS.get(vk, 0)


class X11Desktop:
    """Screen through GTK (on its own thread), mouse and keyboard through XTest."""

    def __init__(self):
        if os.environ.get("XDG_SESSION_TYPE") == "wayland":
            raise RuntimeError("wayland")
        self.x, self.t = ctypes.CDLL("libX11.so.6"), ctypes.CDLL("libXtst.so.6")
        P, U, I, L = ctypes.c_void_p, ctypes.c_uint, ctypes.c_int, ctypes.c_ulong
        for f, res, args in ((self.x.XOpenDisplay, P, [ctypes.c_char_p]), (self.x.XKeysymToKeycode, ctypes.c_ubyte, [P, L]), (self.x.XFlush, I, [P]),
                             (self.x.XDefaultScreen, I, [P]), (self.x.XDisplayWidth, I, [P, I]), (self.x.XDisplayHeight, I, [P, I]),
                             (self.t.XTestFakeMotionEvent, I, [P, I, I, I, L]), (self.t.XTestFakeButtonEvent, I, [P, U, I, L]), (self.t.XTestFakeKeyEvent, I, [P, U, I, L])):
            f.restype, f.argtypes = res, args
        self.d = self.x.XOpenDisplay(None)
        if not self.d:
            raise RuntimeError("no display")
        self.lock = threading.Lock()
        self.box = self.take = self.hiding = None

    def offer_box(self, take):
        """Shows a box on the screen while something is dragged; dropped file paths go to take()."""
        from gi.repository import GLib
        GLib.idle_add(self._show_box, take)

    def release_box(self):
        from gi.repository import GLib
        GLib.idle_add(self._hide_box)

    def _show_box(self, take):
        from gi.repository import Gdk, Gio, GLib, Gtk
        self.take = take
        if self.hiding:
            GLib.source_remove(self.hiding)
            self.hiding = None
        if not self.box:
            self.box = Gtk.Window(type=Gtk.WindowType.POPUP)
            l = Gtk.Label()
            l.set_markup('<span size="15000" weight="bold" foreground="white">שחרר כאן קבצים כדי להעביר למחשב שממנו מתחברים</span>')
            self.box.add(l)
            l.show()
            css = Gtk.CssProvider()
            css.load_from_data(b"window { background-color: #005cb8; }")
            self.box.get_style_context().add_provider(css, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION)
            self.box.drag_dest_set(Gtk.DestDefaults.ALL, [], Gdk.DragAction.COPY)
            self.box.drag_dest_add_uri_targets()

            def received(_w, _c, _x, _y, data, _i, _t):
                paths = [p for p in (Gio.File.new_for_uri(u).get_path() for u in data.get_uris() or []) if p]
                if paths and self.take:
                    self.take(paths)
            self.box.connect("drag-data-received", received)
        if not self.box.get_visible():
            x, y, w, h = self.box_area()
            self.box.set_size_request(w, h)
            self.box.move(x, y)
            self.box.show()
        return False

    def _hide_box(self):
        from gi.repository import GLib
        if self.box and self.box.get_visible() and not self.hiding:
            def gone():
                self.hiding = self.take = None
                self.box.hide()
                return False
            self.hiding = GLib.timeout_add(700, gone)
        return False

    def box_area(self):
        s = self.x.XDefaultScreen(self.d)
        w, h = self.x.XDisplayWidth(self.d, s), self.x.XDisplayHeight(self.d, s)
        bw, bh = min(w // 2, 760), max(70, h // 9)
        return (w - bw) // 2, h - bh - 70, bw, bh

    def grab(self, width, quality):
        from gi.repository import GLib
        box, ready = [], threading.Event()

        def work():
            try:
                box.append(self.grab_now(width, quality))
            except Exception as e:
                box.append(e)
            ready.set()
            return False
        GLib.idle_add(work)
        if not ready.wait(10):
            raise RuntimeError("busy")
        if isinstance(box[0], Exception):
            raise box[0]
        return box[0]

    @staticmethod
    def grab_now(width, quality):
        from gi.repository import Gdk, GdkPixbuf
        root = Gdk.get_default_root_window()
        p = Gdk.pixbuf_get_from_window(root, 0, 0, root.get_width(), root.get_height())
        if p is None:
            raise RuntimeError("no picture")
        if p.get_width() > width:
            p = p.scale_simple(width, max(1, p.get_height() * width // p.get_width()), GdkPixbuf.InterpType.BILINEAR)
        ok, data = p.save_to_bufferv("jpeg", ["quality"], [str(quality)])
        return bytes(data)

    def mouse(self, action, x, y, wheel):
        with self.lock:
            s = self.x.XDefaultScreen(self.d)
            self.t.XTestFakeMotionEvent(self.d, -1, round(x * (self.x.XDisplayWidth(self.d, s) - 1) / 65535), round(y * (self.x.XDisplayHeight(self.d, s) - 1) / 65535), 0)
            if 1 <= action <= 6:
                self.t.XTestFakeButtonEvent(self.d, {1: 1, 2: 1, 3: 3, 4: 3, 5: 2, 6: 2}[action], action % 2, 0)
            elif action == 7 and wheel:
                for _ in range(max(1, abs(wheel) // 120)):
                    for down in (1, 0):
                        self.t.XTestFakeButtonEvent(self.d, 4 if wheel > 0 else 5, down, 0)
            self.x.XFlush(self.d)

    def release(self, action):
        with self.lock:
            self.t.XTestFakeButtonEvent(self.d, {1: 1, 3: 3, 5: 2}[action], 0, 0)
            self.x.XFlush(self.d)

    def key(self, vk, down, ext):
        with self.lock:
            code = self.x.XKeysymToKeycode(self.d, keysym(vk, ext)) if keysym(vk, ext) else 0
            if code:
                self.t.XTestFakeKeyEvent(self.d, code, 1 if down else 0, 0)
                self.x.XFlush(self.d)


# Windows virtual key -> Mac key. Ctrl acts as Command, so Ctrl+C and Ctrl+V work as people expect; the right Ctrl is the Mac's Control.
MAC_KEYS = {ord(c): k for c, k in zip("ASDFHGZXCVBQWERYTOUIPLJKNM1234657908", [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 12, 13, 14, 15, 16, 17, 31, 32, 34, 35, 37, 38, 40, 45, 46,
                                                                              18, 19, 20, 21, 22, 23, 26, 25, 29, 28])}
MAC_KEYS.update({0x08: 51, 0x09: 48, 0x0D: 36, 0x10: 56, 0x11: 55, 0x12: 58, 0x14: 57, 0x1B: 53, 0x20: 49, 0x21: 116, 0x22: 121, 0x23: 119, 0x24: 115, 0x25: 123, 0x26: 126,
                 0x27: 124, 0x28: 125, 0x2E: 117, 0x5B: 55, 0x5C: 55, 0x6A: 67, 0x6B: 69, 0x6D: 78, 0x6E: 65, 0x6F: 75, 0xA0: 56, 0xA1: 60, 0xA2: 55, 0xA3: 59, 0xA4: 58, 0xA5: 61,
                 0xBA: 41, 0xBB: 24, 0xBC: 43, 0xBD: 27, 0xBE: 47, 0xBF: 44, 0xC0: 50, 0xDB: 33, 0xDC: 42, 0xDD: 30, 0xDE: 39})
MAC_KEYS.update(zip(range(0x60, 0x6A), [82, 83, 84, 85, 86, 87, 88, 89, 91, 92]))
MAC_KEYS.update(zip(range(0x70, 0x7C), [122, 120, 99, 118, 96, 97, 98, 100, 101, 109, 103, 111]))
MAC_FLAGS = {56: 0x20000, 60: 0x20000, 59: 0x40000, 58: 0x80000, 61: 0x80000, 55: 0x100000}


class Point(ctypes.Structure):
    _fields_ = [("x", ctypes.c_double), ("y", ctypes.c_double)]


class Rect(ctypes.Structure):
    _fields_ = [("at", Point), ("w", ctypes.c_double), ("h", ctypes.c_double)]


def jpeg_width(d):
    i = 2
    while i + 9 < len(d):
        kind, size = d[i + 1], struct.unpack(">H", d[i + 2:i + 4])[0]
        if 0xC0 <= kind <= 0xCF and kind not in (0xC4, 0xC8, 0xCC):
            return struct.unpack(">H", d[i + 7:i + 9])[0]
        i += 2 + size
    raise ValueError("not a picture")


class MacDesktop:
    """Screen through the Mac's own screencapture, mouse and keyboard through CoreGraphics."""

    def __init__(self):
        self.g = ctypes.CDLL("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices")
        P, I, U, B = ctypes.c_void_p, ctypes.c_int32, ctypes.c_uint32, ctypes.c_bool
        for name, res, args in (("CGMainDisplayID", U, []), ("CGDisplayBounds", Rect, [U]), ("CGEventCreate", P, [P]), ("CGEventGetLocation", Point, [P]),
                                ("CGEventCreateMouseEvent", P, [P, U, Point, U]), ("CGEventCreateKeyboardEvent", P, [P, ctypes.c_uint16, B]),
                                ("CGEventCreateScrollWheelEvent2", P, [P, U, U, I, I, I]), ("CGEventSetFlags", None, [P, ctypes.c_uint64]),
                                ("CGEventSetIntegerValueField", None, [P, U, ctypes.c_int64]), ("CGEventPost", None, [U, P]), ("CFRelease", None, [P]),
                                ("CGPreflightScreenCaptureAccess", B, []), ("CGRequestScreenCaptureAccess", B, []),
                                ("CGPreflightPostEventAccess", B, []), ("CGRequestPostEventAccess", B, [])):
            f = getattr(self.g, name, None)  # older versions of macOS lack some of these
            if f:
                f.restype, f.argtypes = res, args
        self.wheel2 = getattr(self.g, "CGEventCreateScrollWheelEvent2", None)
        self.wheel1 = self.g.CGEventCreateScrollWheelEvent
        self.wheel1.restype, self.wheel1.argtypes = P, [P, U, U, I]
        self.g.AXIsProcessTrusted.restype = B
        self.lock, self.held, self.flags, self.last, self.clicks = threading.Lock(), None, 0, (0, 0, 0, 0), 1

    def may_see(self):
        f = getattr(self.g, "CGPreflightScreenCaptureAccess", None)
        return f() if f else True  # before macOS 10.15 there was no such permission

    def missing(self):
        """Names of the permissions the person still has to give in System Settings."""
        m = []
        if not self.may_see():
            m.append("הקלטת מסך")
        if not (getattr(self.g, "CGPreflightPostEventAccess", None) or self.g.AXIsProcessTrusted)():
            m.append("נגישות")
        return m

    def ask(self):
        for name in ("CGRequestScreenCaptureAccess", "CGRequestPostEventAccess"):
            f = getattr(self.g, name, None)
            if f:
                f()

    def grab(self, width, quality):
        if not self.may_see():
            raise RuntimeError("no permission")  # the Mac would give a picture without any windows
        with tempfile.TemporaryDirectory() as folder:
            f = os.path.join(folder, "s.jpg")
            subprocess.run(["screencapture", "-x", "-C", "-m", "-t", "jpg", f], check=True, timeout=10, stderr=subprocess.DEVNULL)
            with open(f, "rb") as r:
                d = r.read()
            size = ["--resampleWidth", str(width)] if jpeg_width(d) > width else []
            subprocess.run(["sips", *size, "-s", "format", "jpeg", "-s", "formatOptions", str(quality), f, "--out", f + ".out.jpg"],
                           check=True, timeout=10, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            with open(f + ".out.jpg", "rb") as r:
                return r.read()

    def _post(self, e):
        self.g.CGEventSetFlags(e, self.flags)
        self.g.CGEventPost(0, e)
        self.g.CFRelease(e)

    def _at(self):
        e = self.g.CGEventCreate(None)
        p = self.g.CGEventGetLocation(e)
        self.g.CFRelease(e)
        return p

    def mouse(self, action, x, y, wheel):
        with self.lock:
            b = self.g.CGDisplayBounds(self.g.CGMainDisplayID())
            p = Point(b.at.x + x * (b.w - 1) / 65535, b.at.y + y * (b.h - 1) / 65535)
            if action == 7:
                if wheel:
                    n = round(wheel / 40)
                    self._post(self.wheel2(None, 1, 1, n, 0, 0) if self.wheel2 else self.wheel1(None, 1, 1, n))
                return
            if action in (1, 3, 5):
                t, lx, ly, a = self.last
                self.clicks = self.clicks % 3 + 1 if a == action and time.monotonic() - t < 0.5 and abs(p.x - lx) + abs(p.y - ly) < 8 else 1
                self.last, self.held = (time.monotonic(), p.x, p.y, action), action
            self._button(action, p)
            if action in (2, 4, 6):
                self.held = None

    def _button(self, action, p):
        if action == 0:
            kind, button = {None: (5, 0), 1: (6, 0), 3: (7, 1), 5: (27, 2)}[self.held]
        else:
            kind, button = {1: (1, 0), 2: (2, 0), 3: (3, 1), 4: (4, 1), 5: (25, 2), 6: (26, 2)}[action]
        e = self.g.CGEventCreateMouseEvent(None, kind, p, button)
        if action:
            self.g.CGEventSetIntegerValueField(e, 1, self.clicks)  # a second quick click makes a double click
        self._post(e)

    def release(self, action):
        with self.lock:
            self._button(action + 1, self._at())
            self.held = None

    def key(self, vk, down, ext):
        k = {0x11: 59, 0x12: 61, 0x0D: 76}.get(vk) if ext else None
        k = MAC_KEYS.get(vk) if k is None else k
        if k is None:
            return
        with self.lock:
            f = MAC_FLAGS.get(k, 0)
            self.flags = self.flags | f if down else self.flags & ~f
            self._post(self.g.CGEventCreateKeyboardEvent(None, k, down))

    def offer_box(self, take):
        pass  # dragging out of the Mac's desktop is not ready yet; the files window works

    def release_box(self):
        pass


def mac_main():
    """On the Mac the program runs in the Terminal window."""
    desktop = MacDesktop()
    if desktop.missing():
        desktop.ask()
        print("\nצריך לאשר ל-Terminal שתי הרשאות, פעם אחת:\nSystem Settings > Privacy & Security > Screen Recording\nSystem Settings > Privacy & Security > Accessibility\n"
              "אחר כך סוגרים את Terminal, פותחים אותו ומפעילים שוב.\nחסר עכשיו: " + ", ".join(desktop.missing()) + "\n")
    home = os.path.expanduser("~")
    agent = Agent(Settings(os.path.join(home, ".config", "laptophub")), desktop, os.path.join(home, "Downloads", "קבצים שהתקבלו"))
    try:
        agent.start()
    except OSError:
        sys.exit("לא הצלחתי להתחיל. אולי התוכנה כבר פתוחה.")
    awake = subprocess.Popen(["caffeinate", "-di", "-w", str(os.getpid())])
    print("מרכז הלפטופים - ה-Mac מוכן לחיבור\nשם: %s\nכתובת: %s\n\n1 = קוד חדש, 2 = נתק עכשיו ובטל גישה, 3 = יציאה (ואז Enter)\n" % (socket.gethostname(), local_ips()))

    def show():
        last = None
        while not agent.stopped:
            now = (agent.code, tuple(agent.viewers))
            if now != last:
                print("קוד חיבור: %s %s   |   %s" % (now[0][:4], now[0][4:], "צופה ושולט עכשיו: " + ", ".join(now[1]) if now[1] else "אף אחד לא צופה"), flush=True)
                last = now
            time.sleep(1)
    threading.Thread(target=show, daemon=True).start()
    try:
        while True:
            c = input().strip()
            if c == "1":
                agent.new_code()
            elif c == "2":
                agent.forget_all()
                print("כל המחשבים נותקו והגישה שלהם בוטלה.")
            elif c == "3":
                break
    except (EOFError, KeyboardInterrupt):
        pass
    finally:
        agent.stop()
        awake.terminate()

def local_ips():
    try:
        if sys.platform == "darwin":  # the Mac has no "hostname -I"
            out = subprocess.run(["ifconfig"], stdout=subprocess.PIPE, timeout=5).stdout.decode()
            return "  ,  ".join(a for a in re.findall(r"\binet (\d+\.\d+\.\d+\.\d+)", out) if not a.startswith("127."))
        return "  ,  ".join(a for a in subprocess.run(["hostname", "-I"], stdout=subprocess.PIPE, timeout=5).stdout.decode().split() if ":" not in a)
    except (OSError, subprocess.SubprocessError):
        return ""


def remote_address():
    """This computer's Tailscale address (100.64.0.0/10), or ""."""
    for a in local_ips().replace(",", " ").split():
        p = a.split(".")
        if len(p) == 4 and p[0] == "100" and int(p[1]) & 0xC0 == 64:
            return a
    return ""


def build_window(agent):
    from gi.repository import GLib, Gtk
    Gtk.Widget.set_default_direction(Gtk.TextDirection.RTL)
    win = Gtk.Window(title="מרכז הלפטופים - הלפטופ הזה")
    win.set_default_size(560, 460)
    box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=12, margin=24)
    win.add(box)

    def label(size, text="", bold=False):
        l = Gtk.Label(wrap=True, justify=Gtk.Justification.CENTER)
        l.show_text = lambda t: l.set_markup('<span size="%d" weight="%s">%s</span>' % (size * 1024, "bold" if bold else "normal", GLib.markup_escape_text(t)))
        l.show_text(text)
        box.pack_start(l, False, False, 0)
        return l
    label(20, "הלפטופ מוכן לחיבור", True)
    label(12, "במחשב הראשי לחץ על +, בחר בלפטופ הזה והקלד את הקוד:")
    code = label(38, "", True)
    label(10, "הקוד מתחלף כל 10 דקות. מסור אותו רק למי שמותר לו לשלוט במחשב.")
    label(12, "שם הלפטופ: " + socket.gethostname(), True)
    label(10, "כתובת: " + local_ips())
    who = label(12, "", True)

    def refresh():
        code.show_text(agent.code[:4] + " " + agent.code[4:])
        v = agent.viewers
        who.show_text("● צופה ושולט עכשיו: " + ", ".join(v) if v else "אף אחד לא צופה במסך עכשיו")
        return True

    def ask(text):
        d = Gtk.MessageDialog(transient_for=win, modal=True, message_type=Gtk.MessageType.QUESTION, buttons=Gtk.ButtonsType.YES_NO, text=text)
        r = d.run()
        d.destroy()
        return r == Gtk.ResponseType.YES
    row = Gtk.Box(spacing=10, halign=Gtk.Align.CENTER)
    new, drop = Gtk.Button(label="קוד חדש"), Gtk.Button(label="נתק עכשיו ובטל גישה")
    new.connect("clicked", lambda *_: (agent.new_code(), refresh()))
    drop.connect("clicked", lambda *_: ask("לנתק את כל המחשבים ולבטל להם את הגישה?") and (agent.forget_all(), refresh()))
    row.pack_start(new, False, False, 0)
    row.pack_start(drop, False, False, 0)
    box.pack_end(row, False, False, 0)
    win.connect("delete-event", lambda *_: not ask("לסגור ולהפסיק את השיתוף? אפשר גם רק למזער את החלון."))
    win.connect("destroy", lambda *_: Gtk.main_quit())
    refresh()
    GLib.timeout_add_seconds(1, refresh)
    return win


def message(text):
    from gi.repository import Gtk
    d = Gtk.MessageDialog(message_type=Gtk.MessageType.WARNING, buttons=Gtk.ButtonsType.OK, text=text)
    d.run()
    d.destroy()


def main():
    if sys.platform == "darwin":
        return mac_main()
    try:
        import gi
        gi.require_version("Gtk", "3.0")
        gi.require_version("Gdk", "3.0")
        from gi.repository import Gtk
    except (ImportError, ValueError):
        sys.exit("חסרים רכיבים. ב-Ubuntu או Mint מריצים:\nsudo apt install python3-gi gir1.2-gtk-3.0 libxtst6 openssl")
    try:
        desktop = X11Desktop()
    except RuntimeError:
        return message("המחשב עובד במצב Wayland, שלא מאפשר שליטה מרחוק.\nהתנתק, ובמסך הכניסה בחר דרך גלגל השיניים מצב \"Xorg\" או \"X11\".")
    except OSError:
        return message("חסר הרכיב libXtst.\nב-Ubuntu או Mint מריצים: sudo apt install libxtst6")
    agent = Agent(Settings(os.path.join(os.path.expanduser("~"), ".config", "laptophub")), desktop, os.path.join(user_dir("DOWNLOAD", "Downloads"), "קבצים שהתקבלו"))
    try:
        agent.start()
    except OSError:
        return message("לא הצלחתי להתחיל. אולי התוכנה כבר פתוחה.")
    build_window(agent).show_all()
    awake = None
    if shutil.which("systemd-inhibit"):  # stay awake while sharing
        awake = subprocess.Popen(["systemd-inhibit", "--what=idle:sleep", "--who=LaptopHub", "--why=Sharing", "sleep", "infinity"])
    try:
        Gtk.main()
    finally:
        agent.stop()
        if awake:
            awake.terminate()


if __name__ == "__main__":
    main()
