# -*- coding: utf-8 -*-
"""interop <Tests.exe>: the real Windows client against the Linux agent (pretend desktop), run on Windows.
desktop <png>: the real X11 screen, mouse and keyboard, run under Xvfb on Linux."""
import base64
import ctypes
import os
import socket
import ssl
import subprocess
import sys
import tempfile
import time
import urllib.parse

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "linux"))
import laptophub_linux as hub

failed = 0


def check(name, ok):
    global failed
    print(("PASS " if ok else "FAIL ") + name, flush=True)
    failed += not ok


class Pretend:
    JPG = base64.b64decode(
        "/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////"
        "wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AVN//2Q==")

    def __init__(self):
        self.log, self.offered, self.folder = [], False, ""

    def grab(self, w, q):
        return self.JPG

    def mouse(self, *a):
        self.log.append(("mouse",) + a)

    def key(self, *a):
        self.log.append(("key",) + a)

    def release(self, b):
        self.log.append(("release", b))

    def offer_box(self, take):
        if not self.offered:
            self.offered = True
            take([os.path.join(self.folder, f) for f in os.listdir(self.folder)][:1])

    def release_box(self):
        self.log.append(("box closed",))


def interop(exe):
    root = tempfile.mkdtemp()
    d = Pretend()
    d.folder = os.path.join(root, "in")
    a = hub.Agent(hub.Settings(os.path.join(root, "agent")), d, d.folder)
    a.start("127.0.0.1", 0, 47914)
    r = subprocess.run([exe, os.path.join(root, "win"), "interop", str(a.port), a.code, os.path.join(root, "in")], timeout=90)
    check("Windows client works with the Linux agent", r.returncode == 0)
    time.sleep(0.5)
    check("mouse press arrived", ("mouse", 1, 100, 200, 0) in d.log)
    check("key arrived with its extended flag", ("key", 0x25, True, True) in d.log)
    check("held key and button released on disconnect", ("key", 0x25, False, True) in d.log and ("release", 1) in d.log)
    check("no partial files left", not [f for f in os.listdir(os.path.join(root, "in")) if f.endswith(".part")])
    a.stop()


def desktop(png):
    import gi
    gi.require_version("Gtk", "3.0")
    gi.require_version("Gdk", "3.0")
    from gi.repository import Gdk, Gtk
    d = hub.X11Desktop()
    a = hub.Agent(hub.Settings(tempfile.mkdtemp()), d, tempfile.mkdtemp())
    a.start("127.0.0.1", 0, 47915)
    check("certificate and code created", len(a.id) == 64 and len(a.code) == 8)
    w = hub.build_window(a)
    w.show_all()

    def spin(sec):
        end = time.time() + sec
        while time.time() < end:
            while Gtk.events_pending():
                Gtk.main_iteration()
            time.sleep(0.01)
    spin(1)
    j = d.grab_now(480, 60)
    check("screen captured as a small JPEG", j[:2] == b"\xff\xd8" and len(j) > 1500)
    from gi.repository import GdkPixbuf
    ld = GdkPixbuf.PixbufLoader()
    ld.write(d.grab_now(1920, 78))
    ld.close()
    r0 = Gdk.get_default_root_window()
    check("the whole Linux desktop is captured", (ld.get_pixbuf().get_width(), ld.get_pixbuf().get_height()) == (r0.get_width(), r0.get_height()))
    c = ssl.create_default_context()
    c.check_hostname = False
    c.verify_mode = ssl.CERT_NONE
    c.maximum_version = ssl.TLSVersion.TLSv1_2
    c.set_ciphers("ECDHE-RSA-AES128-SHA256")  # what Windows 7 and 8 offer
    with socket.create_connection(("127.0.0.1", a.port), 5) as raw, c.wrap_socket(raw) as t:
        check("encryption of older Windows versions accepted", t.version() == "TLSv1.2")
    d.mouse(0, 32768, 32768, 0)
    spin(0.3)
    root = Gdk.get_default_root_window()
    _, x, y, _ = root.get_device_position(Gdk.Display.get_default().get_default_seat().get_pointer())
    check("mouse arrives at the right place", abs(x - root.get_width() / 2) < 3 and abs(y - root.get_height() / 2) < 3)
    keymap = (ctypes.c_char * 32)()
    d.x.XQueryKeymap.argtypes = [ctypes.c_void_p, ctypes.c_char * 32]

    def is_down(vk):
        c = d.x.XKeysymToKeycode(d.d, hub.keysym(vk, False))
        d.x.XQueryKeymap(d.d, keymap)
        return bool(keymap.raw[c // 8] >> (c % 8) & 1)
    good = True
    for vk in (0x41, 0x30, 0x10, 0x26, 0xBC):
        d.key(vk, True, False)
        time.sleep(0.05)
        good &= is_down(vk)
        d.key(vk, False, False)
        time.sleep(0.05)
        good &= not is_down(vk)
    check("keys go down and up", good)
    check("unsafe names cleaned", hub.safe_name("..\\..\\a/b.txt") == "b.txt" and hub.safe_name("..") == "קובץ_" and hub.safe_name("a:b") == "a_b")
    # a real drag with the mouse, from another window into the box
    path = os.path.join(tempfile.mkdtemp(), "קובץ לדוגמה.txt")
    with open(path, "w") as f:
        f.write("x")
    src = Gtk.Window(type=Gtk.WindowType.POPUP)
    eb = Gtk.EventBox()
    eb.add(Gtk.Label(label="file"))
    src.add(eb)
    src.set_size_request(120, 60)
    src.move(20, 20)
    eb.drag_source_set(Gdk.ModifierType.BUTTON1_MASK, [], Gdk.DragAction.COPY)
    eb.drag_source_add_uri_targets()
    eb.connect("drag-data-get", lambda _w, _c, data, _i, _t: data.set_uris(["file://" + urllib.parse.quote(path)]))
    src.show_all()
    spin(0.5)
    took = []
    bx, by, bw, bh = d.box_area()
    w0, h0 = root.get_width(), root.get_height()

    def go(action, k):
        x, y = 80 + (bx + bw / 2 - 80) * k, 50 + (by + bh / 2 - 50) * k
        d.mouse(action, round(x * 65535 / (w0 - 1)), round(y * 65535 / (h0 - 1)), 0)
        spin(0.06)
    go(0, 0)
    go(1, 0)
    for i in range(1, 21):
        go(0, i / 20)
        if i == 4:
            d.offer_box(took.append)
    spin(0.5)
    Gdk.pixbuf_get_from_window(root, 0, 0, w0, h0).savev(png, "png", [], [])
    go(2, 1)
    d.release_box()
    spin(1.5)
    check("a file dragged on the Linux desktop reaches the box", took == [[path]])
    check("the box disappears afterwards", not d.box.get_visible())
    src.destroy()
    spin(0.3)
    p = Gdk.pixbuf_get_from_window(root, 0, 0, root.get_width(), root.get_height())
    p.savev(png.replace(".png", "-window.png"), "png", [], [])
    a.stop()


def mac(png):
    d = hub.MacDesktop()
    print("permissions still missing:", d.missing())
    a = hub.Agent(hub.Settings(tempfile.mkdtemp()), d, tempfile.mkdtemp())
    a.start("127.0.0.1", 0, 47915)
    check("certificate and code created", len(a.id) == 64 and len(a.code) == 8)
    b = d.g.CGDisplayBounds(d.g.CGMainDisplayID())
    d.mouse(0, 32768, 32768, 0)
    time.sleep(0.5)
    p = d._at()
    check("mouse arrives at the right place", abs(p.x - b.w / 2) < 3 and abs(p.y - b.h / 2) < 3)
    state = d.g.CGEventSourceKeyState
    state.restype, state.argtypes = ctypes.c_bool, [ctypes.c_int32, ctypes.c_uint16]
    good = True
    for vk, k in ((0x41, 0), (0x10, 56), (0x26, 126)):
        d.key(vk, True, False)
        time.sleep(0.2)
        good &= state(0, k)
        d.key(vk, False, False)
        time.sleep(0.2)
        good &= not state(0, k)
    check("keys go down and up", good)

    # the whole way: login with the code over the encrypted connection, then a picture
    c = ssl.create_default_context()
    c.check_hostname, c.verify_mode = False, ssl.CERT_NONE

    def login(purpose, pair, key):
        t = c.wrap_socket(socket.create_connection(("127.0.0.1", a.port), 20))
        ch = hub.Channel(t)
        ch.limit = 32 * 1024 * 1024
        me, cn = "m" * 32, os.urandom(32)
        ch.send(hub.HELLO, hub.Writer().boolean(pair).text(purpose).text(me).text("test").raw(cn).done())
        r = ch.expect(hub.CHALLENGE)
        sn, salt = r.raw(32), r.raw(16)
        if pair:
            key = hub.hashlib.pbkdf2_hmac("sha256", key.encode(), salt, hub.ITERATIONS, 32)
        ch.send(hub.PROOF, hub.proof(key, "client", hub.transcript(pair, purpose, me, "test", cn, sn, salt, a.id)))
        r = ch.expect(hub.ACCEPT)
        r.raw(32), r.text()
        return ch, r.raw(r.i32())
    _, token = login("pair", True, a.code)
    ch, _ = login("screen", False, token)
    began = time.time()
    ch.send(hub.FRAME_REQUEST, hub.Writer().i32(1920).i32(78).boolean(True).done())
    kind, jpg = ch.read()
    print("picture took %.2f seconds" % (time.time() - began))
    check("the Mac's screen arrives through the connection", kind == hub.FRAME and hub.jpeg_width(jpg) >= min(1920, b.w))
    if kind == hub.FRAME:
        with open(png, "wb") as f:
            f.write(jpg)
    a.stop()


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    {"interop": interop, "desktop": desktop, "mac": mac}[sys.argv[1]](sys.argv[2])
    print("ALL PASSED" if not failed else "%d FAILED" % failed)
    sys.exit(1 if failed else 0)
