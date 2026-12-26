package laptophub.app;

import android.accessibilityservice.AccessibilityService;
import android.accessibilityservice.GestureDescription;
import android.graphics.Path;
import android.graphics.Point;
import android.os.Build;
import android.os.Bundle;
import android.os.SystemClock;
import android.view.WindowManager;
import android.view.accessibility.AccessibilityEvent;
import android.view.accessibility.AccessibilityNodeInfo;

/** Turns the computer's mouse and keyboard into touches. The person switches it on in the phone's settings. */
public final class Touch extends AccessibilityService {
    static volatile Touch current;
    private Path path;
    private long began;
    private float lastX, lastY;
    private boolean shift;

    @Override protected void onServiceConnected() { current = this; }
    @Override public boolean onUnbind(android.content.Intent i) { current = null; return super.onUnbind(i); }
    @Override public void onAccessibilityEvent(AccessibilityEvent e) { }
    @Override public void onInterrupt() { }

    /** Left button = finger, right = back, middle = home, wheel = scroll. */
    synchronized void mouse(int action, double fx, double fy, int wheel) {
        Point s = new Point();
        ((WindowManager) getSystemService(WINDOW_SERVICE)).getDefaultDisplay().getRealSize(s);
        float x = (float) Math.min(s.x - 1, fx * s.x), y = (float) Math.min(s.y - 1, fy * s.y);
        if (action == 1) { path = new Path(); path.moveTo(x, y); began = SystemClock.uptimeMillis(); lastX = x; lastY = y; }
        else if (action == 0 && path != null) line(x, y);
        else if (action == 2 && path != null) {
            line(x, y);
            send(path, Math.max(50, Math.min(5000, SystemClock.uptimeMillis() - began)));
            path = null;
        }
        else if (action == 3) performGlobalAction(GLOBAL_ACTION_BACK);
        else if (action == 5) performGlobalAction(GLOBAL_ACTION_HOME);
        else if (action == 7 && wheel != 0) {
            Path p = new Path();
            p.moveTo(x, y);
            p.lineTo(x, Math.max(1, Math.min(s.y - 1, y + Math.signum(wheel) * s.y / 5f)));
            send(p, 150);
        }
    }
    private void line(float x, float y) { if (Math.abs(x - lastX) + Math.abs(y - lastY) > 6) { path.lineTo(x, y); lastX = x; lastY = y; } }
    private void send(Path p, long ms) { if (Build.VERSION.SDK_INT >= 24) dispatchGesture(new GestureDescription.Builder().addStroke(new GestureDescription.StrokeDescription(p, 0, ms)).build(), null, null); }
    synchronized void release() { path = null; shift = false; }

    synchronized void key(int vk, boolean down) {
        if (vk == 0x10 || vk == 0xA0 || vk == 0xA1) { shift = down; return; }
        if (!down) return;
        if (vk == 0x1B) { performGlobalAction(GLOBAL_ACTION_BACK); return; }
        if (vk == 0x5B || vk == 0x5C) { performGlobalAction(GLOBAL_ACTION_HOME); return; }
        AccessibilityNodeInfo root = getRootInActiveWindow(), n = root == null ? null : root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT);
        if (n == null || !n.isEditable()) return;
        if (vk == 0x0D) { if (Build.VERSION.SDK_INT >= 30) n.performAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_IME_ENTER.getId()); return; }
        String t = n.getText() == null || Build.VERSION.SDK_INT >= 26 && n.isShowingHintText() ? "" : n.getText().toString();
        if (vk == 0x08) {
            if (t.isEmpty()) return;
            t = t.substring(0, t.length() - 1);
        } else {
            char c = letter(vk);
            if (c == 0) return;
            t += c;
        }
        Bundle b = new Bundle();
        b.putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, t);
        n.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, b);
    }
    private char letter(int vk) {
        if (vk >= 'A' && vk <= 'Z') return (char) (shift ? vk : vk + 32);
        if (vk >= '0' && vk <= '9') return shift ? ")!@#$%^&*(".charAt(vk - '0') : (char) vk;
        if (vk >= 0x60 && vk <= 0x69) return (char) (vk - 0x30);
        int i = new String(new char[] {0x20, 0xBA, 0xBB, 0xBC, 0xBD, 0xBE, 0xBF, 0xDE}).indexOf(vk);
        return i < 0 ? 0 : (shift ? " :+<_>?\"" : " ;=,-./'").charAt(i);
    }
}
