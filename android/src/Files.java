package laptophub.app;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.ContentResolver;
import android.content.ContentUris;
import android.content.ContentValues;
import android.content.Context;
import android.content.res.AssetFileDescriptor;
import android.database.Cursor;
import android.net.Uri;
import android.os.Build;
import android.os.Environment;
import android.provider.MediaStore;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;

/** Up to Android 9 received files are plain files in Download/LaptopHub; later versions go through MediaStore.
 *  Pictures and videos can be fetched; files that are sent land in Downloads. Android keeps other apps' files closed. */
final class Files {
    private final Context app;
    private final ContentResolver cr;
    private final Hub.Channel ch;
    /** Files the person chose on the phone for the computer to copy. */
    static final List<Uri> picked = new CopyOnWriteArrayList<>();
    private static final boolean OLD = Build.VERSION.SDK_INT < 29;
    private static File folder() { return new File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS), "LaptopHub"); }
    Files(Context c, Hub.Channel ch) { app = c; cr = c.getContentResolver(); this.ch = ch; }

    void run() throws IOException {
        while (true) {
            Hub.Msg m = ch.read();
            Hub.In r = m.in();
            if (m.kind == Hub.LIST) list(r.text());
            else if (m.kind == Hub.GET) get(r.text());
            else if (m.kind == Hub.PUT) put(r.text(), r.i64());
            else if (m.kind == Hub.NOTE) note(r.text());
            else throw new IOException("unknown request");
        }
    }
    /** A message from the computer becomes a normal notification, so Android also shows it on a paired watch. */
    private void note(String text) throws IOException {
        NotificationManager n = app.getSystemService(NotificationManager.class);
        if (Build.VERSION.SDK_INT >= 24 && !n.areNotificationsEnabled()) { error("בטלפון לא אושרו התראות למרכז הלפטופים."); return; }
        if (text.length() > 1000) text = text.substring(0, 1000);
        Notification.Builder b;
        if (Build.VERSION.SDK_INT >= 26) {
            n.createNotificationChannel(new NotificationChannel("note", "הודעות מהמחשב", NotificationManager.IMPORTANCE_HIGH));
            b = new Notification.Builder(app, "note");
        } else b = new Notification.Builder(app).setPriority(Notification.PRIORITY_HIGH).setDefaults(Notification.DEFAULT_ALL);
        n.notify("note", (int) (System.currentTimeMillis() & 0x7FFFFFFF), b.setSmallIcon(android.R.drawable.ic_dialog_email).setContentTitle("הודעה מהמחשב").setContentText(text)
                .setStyle(new Notification.BigTextStyle().bigText(text)).setAutoCancel(true).build());
        ch.send(Hub.OK, new byte[0]);
    }
    private void error(String t) throws IOException { ch.send(Hub.ERROR, new Hub.Out().text(t).done()); }

    private void list(String path) throws IOException {
        if (path.isEmpty()) {
            ch.send(Hub.LIST_RESULT, new Hub.Out().i32(4).text("קבצים שנבחרו בטלפון").text("picked").bool(true).i64(0).text("תמונות").text("images").bool(true).i64(0).text("סרטונים").text("video").bool(true).i64(0)
                    .text("קבצים שהתקבלו").text("received").bool(true).i64(0).done());
            return;
        }
        if (path.equals("picked")) {
            Hub.Out o = new Hub.Out();
            int n = 0;
            for (Uri u : picked) try (Cursor c = cr.query(u, new String[] {"_display_name", "_size"}, null, null, null)) {
                if (c == null || !c.moveToFirst() || c.isNull(0)) continue;
                o.text(c.getString(0)).text("picked:" + u).bool(false).i64(c.getLong(1));
                n++;
            } catch (RuntimeException e) { /* the file is gone */ }
            ch.send(Hub.LIST_RESULT, new Hub.Out().i32(n).raw(o.done()).done());
            return;
        }
        if (OLD && path.equals("received")) {
            File[] l = folder().listFiles();
            Hub.Out o = new Hub.Out().i32(l == null ? 0 : l.length);
            if (l != null) for (File f : l) o.text(f.getName()).text("file:" + f.getName()).bool(false).i64(f.length());
            ch.send(Hub.LIST_RESULT, o.done());
            return;
        }
        Uri u = path.equals("images") ? MediaStore.Images.Media.EXTERNAL_CONTENT_URI : path.equals("video") ? MediaStore.Video.Media.EXTERNAL_CONTENT_URI
                : path.equals("received") ? MediaStore.Downloads.EXTERNAL_CONTENT_URI : null;
        if (u == null) { error("לא נמצא."); return; }
        Hub.Out all = new Hub.Out();
        int n = 0;
        try (Cursor c = cr.query(u, new String[] {"_id", "_display_name", "_size"}, null, null, "date_added DESC")) {
            while (c != null && c.moveToNext() && n < 5000) {
                String name = c.getString(1);
                if (name == null) continue;
                all.text(name).text(ContentUris.withAppendedId(u, c.getLong(0)).toString()).bool(false).i64(c.getLong(2));
                n++;
            }
        } catch (SecurityException e) { error("הטלפון לא אישר גישה לתמונות."); return; }
        ch.send(Hub.LIST_RESULT, new Hub.Out().i32(n).raw(all.done()).done());
    }

    private void get(String path) throws IOException {
        if (OLD && path.startsWith("file:")) {
            File f = new File(folder(), bare(path.substring(5)));
            if (!f.isFile()) { error("לא נמצא."); return; }
            try (InputStream in = new FileInputStream(f)) { stream(in, f.length()); }
            return;
        }
        AssetFileDescriptor f;
        try {
            boolean chosen = path.startsWith("picked:");
            if (chosen) path = path.substring(7);
            if (chosen ? !picked.contains(Uri.parse(path)) : !path.startsWith("content://media/external/")) throw new IOException("not a shared file");
            f = cr.openAssetFileDescriptor(Uri.parse(path), "r");
            if (f == null || f.getLength() < 0) throw new IOException("no size");
        } catch (IOException | SecurityException e) { error("אי אפשר לפתוח את הקובץ."); return; }
        try (AssetFileDescriptor g = f; InputStream in = g.createInputStream()) {
            stream(in, g.getLength());
        }
    }
    private void stream(InputStream in, long left) throws IOException {
        ch.send(Hub.OK, new Hub.Out().i64(left).done());
        byte[] b = new byte[256 * 1024];
        while (left > 0) {
            int n = in.read(b, 0, (int) Math.min(b.length, left));
            if (n < 0) throw new IOException("file changed");
            ch.send(Hub.DATA, b, n);
            left -= n;
        }
        ch.send(Hub.END, new byte[0]);
    }
    private static String bare(String name) { return name.substring(Math.max(name.lastIndexOf('/'), name.lastIndexOf('\\')) + 1); }
    private void receive(OutputStream out, long size) throws IOException {
        ch.send(Hub.OK, new byte[0]);
        long done = 0;
        while (true) {
            Hub.Msg m = ch.read();
            if (m.kind == Hub.END) break;
            done += m.body.length;
            if (m.kind != Hub.DATA || done > size) throw new IOException("bad transfer");
            out.write(m.body);
        }
        if (done != size) throw new IOException("incomplete");
    }

    private void put(String name, long size) throws IOException {
        name = bare(name).replaceAll("[\\p{Cntrl}\"<>|:*?]", "_").trim();
        if (name.length() > 80) name = name.substring(0, 50) + name.substring(name.length() - 30);
        if (name.isEmpty() || name.startsWith(".")) name = "file_" + name;
        if (size < 0 || Environment.getExternalStorageDirectory().getUsableSpace() < size + 50L * 1024 * 1024) { error("אין מספיק מקום פנוי בטלפון."); return; }
        if (OLD) {
            File d = folder(), f = new File(d, name);
            for (int i = 2; f.exists(); i++) f = new File(d, "(" + i + ") " + name); // never overwrite
            boolean whole = false;
            d.mkdirs();
            OutputStream o;
            try { o = new FileOutputStream(f); } catch (IOException e) { error("הטלפון לא אישר לשמור קבצים."); return; }
            try (OutputStream out = o) { receive(out, size); whole = true; } finally { if (!whole) f.delete(); }
            ch.send(Hub.OK, new Hub.Out().text("Download/LaptopHub/" + f.getName()).done());
            return;
        }
        ContentValues v = new ContentValues();
        v.put("_display_name", name);
        v.put("relative_path", Environment.DIRECTORY_DOWNLOADS + "/LaptopHub");
        v.put("is_pending", 1);
        Uri u = cr.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, v); // Android picks a free name, nothing is overwritten
        if (u == null) { error("לא הצלחתי לשמור את הקובץ."); return; }
        boolean ok = false;
        try (OutputStream out = cr.openOutputStream(u)) {
            receive(out, size);
            ok = true;
        } finally { if (!ok) cr.delete(u, null, null); }
        v = new ContentValues();
        v.put("is_pending", 0);
        cr.update(u, v, null, null);
        ch.send(Hub.OK, new Hub.Out().text("Download/LaptopHub/" + name).done());
    }
}
