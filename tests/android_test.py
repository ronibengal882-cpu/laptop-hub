# -*- coding: utf-8 -*-
"""Runs the Android app in an emulator and connects to it exactly as the main computer does."""
import hashlib
import os
import re
import socket
import ssl
import subprocess
import sys
import time

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "linux"))
import laptophub_linux as hub

failed, dumped = [], ""


def check(name, ok):
    print(("ok    " if ok else "FAIL  ") + name, flush=True)
    if not ok:
        failed.append(name)


def adb(*a):
    return subprocess.run(["adb", *a], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=90).stdout.decode("utf-8", "replace")


def nodes():
    """(text, middle x, middle y) of everything on the phone's screen."""
    global dumped
    dumped = adb("shell", "rm -f /sdcard/w.xml; uiautomator dump /sdcard/w.xml").strip()
    return [(m[0], (int(m[1]) + int(m[3])) // 2, (int(m[2]) + int(m[4])) // 2)
            for m in re.findall(r'<node[^>]*? text="([^"]*)"[^>]*? bounds="\[(\d+),(\d+)\]\[(\d+),(\d+)\]"', adb("exec-out", "cat", "/sdcard/w.xml"))]


def connect(purpose, pair, key):
    c = ssl.create_default_context()
    c.check_hostname, c.verify_mode = False, ssl.CERT_NONE
    t = c.wrap_socket(socket.create_connection(("127.0.0.1", 47801), 20))
    ch, me, cn = hub.Channel(t), "m" * 32, os.urandom(32)
    ch.limit = 32 * 1024 * 1024
    fp = hashlib.sha256(t.getpeercert(True)).hexdigest().upper()
    ch.send(hub.HELLO, hub.Writer().boolean(pair).text(purpose).text(me).text("test").raw(cn).done())
    r = ch.expect(hub.CHALLENGE)
    sn, salt = r.raw(32), r.raw(16)
    if pair:
        key = hashlib.pbkdf2_hmac("sha256", key.encode(), salt, hub.ITERATIONS, 32)
    tr = hub.transcript(pair, purpose, me, "test", cn, sn, salt, fp)
    ch.send(hub.PROOF, hub.proof(key, "client", tr))
    kind, body = ch.read()
    if kind != hub.ACCEPT:
        return None, None
    r = hub.Reader(body)
    check("the phone proves itself too (%s)" % purpose, r.raw(32) == hub.proof(key, "server", tr))
    r.text()
    return ch, r.raw(r.i32())


def front():
    return " ".join(re.findall(r"ResumedActivity.*", adb("shell", "dumpsys activity activities")))


def main(apk, picture):
    print(adb("install", "-g", apk))
    for s in ("window_animation_scale", "transition_animation_scale", "animator_duration_scale"):
        adb("shell", "settings put global %s 0" % s)
    end = time.time() + 60  # a phone that was just switched on first opens its home screen, over everything else
    while "auncher" not in front() and time.time() < end:
        time.sleep(2)
    time.sleep(5)
    print(adb("shell", "am start -W -n laptophub.app/.MainActivity"))
    code, end, opened = None, time.time() + 150, time.time()
    while not code and time.time() < end:
        where = front()
        if time.time() - opened > 25 and "laptophub" not in where and "MediaProjection" not in where:
            print("the app was not in front, opening it again:", where)
            adb("shell", "am start -W -n laptophub.app/.MainActivity")
            opened = time.time()
        seen = nodes()
        code = next((t for t, _, _ in seen if re.fullmatch(r"\d{4} \d{4}", t)), None)
        for t, x, y in seen:
            if not code and t.lower() in ("התחל שיתוף", "start", "start now", "share screen", "start recording"):
                adb("shell", "input tap %d %d" % (x, y))
                break
        time.sleep(1)
    check("the app shows a code after the phone's owner agrees", bool(code))
    if not code:
        print(seen, dumped, front(), adb("logcat", "-d", "LaptopHub:*", "AndroidRuntime:E", "ActivityManager:W", "*:S")[-5000:])
        with open("fail-" + picture, "wb") as f:
            f.write(subprocess.run(["adb", "exec-out", "screencap", "-p"], stdout=subprocess.PIPE, timeout=60).stdout)
        return
    adb("forward", "tcp:47801", "tcp:47801")
    check("a wrong code is refused", connect("pair", True, "00000000" if code != "0000 0000" else "11111111")[0] is None)
    _, token = connect("pair", True, code.replace(" ", ""))
    check("the right code connects", bool(token))
    check("the code works only once", connect("pair", True, code.replace(" ", ""))[0] is None)
    adb("shell", "settings put secure enabled_accessibility_services laptophub.app/laptophub.app.Touch; settings put secure accessibility_enabled 1")
    time.sleep(4)
    ch, _ = connect("screen", False, token)

    def frame(name):
        ch.send(hub.FRAME_REQUEST, hub.Writer().i32(1920).i32(78).boolean(True).done())
        kind, jpg = ch.read()
        if kind == hub.FRAME:
            with open(name, "wb") as f:
                f.write(jpg)
        return kind, jpg
    kind, app = frame("app-" + picture)
    check("the phone's screen arrives", kind == hub.FRAME and hub.jpeg_width(app) > 300)

    def mouse(action, x, y, wheel=0):
        ch.send(hub.MOUSE, hub.Writer().i32(action).raw(hub.struct.pack("<HH", int(x * 65535), int(y * 65535))).i32(wheel).done())
    check("our app is in front before the test", "laptophub" in front())
    mouse(5, 0.5, 0.5)
    mouse(6, 0.5, 0.5)
    time.sleep(4)
    kind, home = frame("home-" + picture)
    check("home button from the computer, home screen arrives", kind == hub.FRAME and home != app and "laptophub" not in front())
    adb("shell", "am start -W -a android.settings.SETTINGS")
    time.sleep(3)
    before = frame("a.jpg")[1]
    mouse(1, 0.5, 0.75)
    for i in range(10):
        mouse(0, 0.5, 0.75 - i * 0.05)
        time.sleep(0.03)
    mouse(2, 0.5, 0.25)
    time.sleep(3)
    moved = frame("settings-" + picture)[1] != before
    if int(adb("shell", "getprop ro.build.version.sdk").strip()) >= 24:  # Android 6 lets an app show the screen but not touch it
        check("a finger drag from the computer scrolls the phone", moved)

    fs, _ = connect("files", False, token)
    data = os.urandom(700000)
    fs.send(hub.PUT, hub.Writer().text("בדיקה.bin").i64(len(data)).boolean(True).done())
    fs.expect(hub.OK)
    for i in range(0, len(data), hub.CHUNK):
        fs.send(hub.DATA, data[i:i + hub.CHUNK])
    fs.send(hub.END)
    print("saved as", fs.expect(hub.OK).text())
    fs.send(hub.LIST, hub.Writer().text("received").done())
    r = fs.expect(hub.LIST_RESULT)
    items = [(r.text(), r.text(), r.boolean(), r.i64()) for _ in range(r.i32())]
    mine = [i for i in items if i[0] == "בדיקה.bin" and i[3] == len(data)]
    check("a file from the computer is saved and listed", len(mine) == 1)
    fs.send(hub.GET, hub.Writer().text(mine[0][1]).done())
    size, back = fs.expect(hub.OK).i64(), b""
    while True:
        kind, d = fs.read()
        if kind == hub.END:
            break
        back += d
    check("the same file comes back whole", size == len(data) and back == data)
    fs.send(hub.NOTE, hub.Writer().text("hello-watch").done())
    fs.expect(hub.OK)
    time.sleep(1)
    check("a message from the computer becomes a notification", "tag=note" in adb("shell", "dumpsys notification --noredact"))
    crashes = adb("logcat", "-d", "AndroidRuntime:E", "*:S")
    check("the app never crashed", "Process: laptophub.app" not in crashes)
    if "Process: laptophub.app" in crashes:
        print(crashes[-4000:])


main(sys.argv[1], sys.argv[2])
print("failed:", failed)
sys.exit(1 if failed else 0)
