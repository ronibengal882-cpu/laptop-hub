package laptophub.app;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.media.projection.MediaProjectionConfig;
import android.media.projection.MediaProjectionManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import android.view.Gravity;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import java.util.List;

public final class MainActivity extends Activity {
    private final Handler clock = new Handler(Looper.getMainLooper());
    private TextView title, code, note, who;
    private Button share, fresh, drop, control, pick;

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        LinearLayout l = new LinearLayout(this);
        l.setOrientation(LinearLayout.VERTICAL);
        l.setGravity(Gravity.CENTER_HORIZONTAL);
        l.setLayoutDirection(View.LAYOUT_DIRECTION_RTL);
        int p = dp(24);
        l.setPadding(p, dp(56), p, p);
        title = text(l, 24, 0xFF14213D);
        code = text(l, 44, 0xFF0A4DA2);
        code.setTextDirection(View.TEXT_DIRECTION_LTR);
        note = text(l, 16, 0xFF4A566E);
        who = text(l, 17, 0xFFB22222);
        share = button(l, "", v -> {
            if (ShareService.current == null) ask(); else startService(new Intent(this, ShareService.class).setAction("stop"));
        });
        control = button(l, "לאפשר שליטה מהמחשב", v -> startActivity(new Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS)));
        pick = button(l, "", v -> {
            try {
                startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*").putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true), 3);
            } catch (android.content.ActivityNotFoundException e) { ShareService.problem = "במכשיר הזה אין בחירת קבצים."; }
        });
        fresh = button(l, "קוד חדש", v -> { Hub h = hub(); if (h != null) h.newCode(); refresh(); });
        drop = button(l, "נתק עכשיו ובטל גישה", v -> new AlertDialog.Builder(this).setMessage("לנתק את כל המחשבים ולבטל להם את הגישה?").setNegativeButton("לא", null)
                .setPositiveButton("כן", (d, w) -> { Hub h = hub(); if (h != null) new Thread(h::forgetAll).start(); }).show());
        ScrollView s = new ScrollView(this);
        s.setBackgroundColor(0xFFF1F5FB);
        s.addView(l);
        setContentView(s);
    }
    private int dp(int v) { return (int) (v * getResources().getDisplayMetrics().density); }
    private TextView text(LinearLayout l, int size, int color) {
        TextView t = new TextView(this);
        t.setTextSize(size);
        t.setTextColor(color);
        t.setGravity(Gravity.CENTER);
        t.setPadding(0, dp(8), 0, dp(8));
        l.addView(t, new LinearLayout.LayoutParams(-1, -2));
        return t;
    }
    private Button button(LinearLayout l, String t, View.OnClickListener c) {
        Button b = new Button(this);
        b.setText(t);
        b.setTextSize(18);
        b.setOnClickListener(c);
        LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(-1, dp(60));
        p.topMargin = dp(10);
        l.addView(b, p);
        return b;
    }
    private static Hub hub() { ShareService s = ShareService.current; return s == null ? null : s.hub; }

    private void ask() {
        requestPermissions(Build.VERSION.SDK_INT >= 33 ? new String[] {Manifest.permission.POST_NOTIFICATIONS, Manifest.permission.READ_MEDIA_IMAGES, Manifest.permission.READ_MEDIA_VIDEO}
                : new String[] {Manifest.permission.READ_EXTERNAL_STORAGE, Manifest.permission.WRITE_EXTERNAL_STORAGE}, 1); // the answer, yes or no, leads to the screen question
    }
    @Override public void onRequestPermissionsResult(int r, String[] p, int[] g) {
        if (r != 1) return;
        MediaProjectionManager m = getSystemService(MediaProjectionManager.class);
        startActivityForResult(Build.VERSION.SDK_INT >= 34 ? m.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay()) : m.createScreenCaptureIntent(), 2);
    }
    @Override protected void onActivityResult(int r, int result, Intent data) {
        if (r == 3 && result == RESULT_OK && data != null) {
            android.content.ClipData c = data.getClipData();
            if (c == null) keep(data.getData()); else for (int i = 0; i < c.getItemCount(); i++) keep(c.getItemAt(i).getUri());
            return;
        }
        if (r != 2 || result != RESULT_OK || data == null) return;
        Intent i = new Intent(this, ShareService.class).putExtra("code", result).putExtra("data", data);
        if (Build.VERSION.SDK_INT >= 26) startForegroundService(i); else startService(i);
    }

    private void keep(android.net.Uri u) {
        if (u == null || Files.picked.contains(u)) return;
        try { getContentResolver().takePersistableUriPermission(u, Intent.FLAG_GRANT_READ_URI_PERMISSION); } catch (SecurityException e) { /* open until the app closes */ }
        Files.picked.add(u);
    }
    @Override protected void onResume() { super.onResume(); tick(); }
    @Override protected void onPause() { clock.removeCallbacksAndMessages(null); super.onPause(); }
    private void tick() { refresh(); clock.postDelayed(this::tick, 1000); }
    private void refresh() {
        Hub h = hub();
        boolean on = ShareService.current != null;
        String c = h == null ? "" : h.code();
        title.setText(h != null ? "הטלפון מוכן לחיבור" : on ? "מתחיל..." : "מרכז הלפטופים");
        code.setText(h == null ? "" : c.substring(0, 4) + " " + c.substring(4));
        note.setText(h == null ? "כדי לראות את מסך הטלפון במחשב, לחצו על \"התחל שיתוף\" ואשרו את שיתוף כל המסך.\n" + ShareService.problem
                : "במחשב הראשי לוחצים על +, בוחרים את הטלפון ומקלידים את הקוד. הקוד מתחלף כל 10 דקות.\nשם: " + Hub.name() + "\nכתובת: " + android.text.TextUtils.join(" , ", Hub.addresses())
                + (Touch.current == null ? "\n\nכרגע המחשב רק רואה את המסך." : "\n\nהמחשב יכול גם לשלוט בטלפון."));
        List<String> v = h == null ? null : h.viewers();
        who.setText(v == null || v.isEmpty() ? "" : "● צופה עכשיו: " + android.text.TextUtils.join(", ", v));
        share.setText(on ? "הפסק שיתוף" : "התחל שיתוף");
        pick.setText("בחר קבצים להעתקה למחשב" + (Files.picked.isEmpty() ? "" : " (" + Files.picked.size() + ")"));
        pick.setVisibility(h == null ? View.GONE : View.VISIBLE);
        fresh.setVisibility(h == null ? View.GONE : View.VISIBLE);
        drop.setVisibility(h == null ? View.GONE : View.VISIBLE);
        control.setVisibility(Touch.current == null && Build.VERSION.SDK_INT >= 24 ? View.VISIBLE : View.GONE);
    }
}
