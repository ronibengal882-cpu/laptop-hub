package laptophub.app;

import android.content.ContentResolver;
import android.content.ContentUris;
import android.content.ContentValues;
import android.content.Context;
import android.content.res.AssetFileDescriptor;
import android.database.Cursor;
import android.net.Uri;
import android.os.Environment;
import android.provider.MediaStore;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;

/** Pictures and videos can be fetched; files that are sent land in Downloads. Android keeps other apps' files closed. */
final class Files {
    private final ContentResolver cr;
    private final Hub.Channel ch;
    Files(Context c, Hub.Channel ch) { cr = c.getContentResolver(); this.ch = ch; }

    void run() throws IOException {
        while (true) {
            Hub.Msg m = ch.read();
            Hub.In r = m.in();
            if (m.kind == Hub.LIST) list(r.text());
            else if (m.kind == Hub.GET) get(r.text());
            else if (m.kind == Hub.PUT) put(r.text(), r.i64());
            else throw new IOException("unknown request");
        }
    }
    private void error(String t) throws IOException { ch.send(Hub.ERROR, new Hub.Out().text(t).done()); }

    private void list(String path) throws IOException {
        if (path.isEmpty()) {
            ch.send(Hub.LIST_RESULT, new Hub.Out().i32(3).text("תמונות").text("images").bool(true).i64(0).text("סרטונים").text("video").bool(true).i64(0)
                    .text("קבצים שהתקבלו").text("received").bool(true).i64(0).done());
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
        AssetFileDescriptor f;
        try {
            if (!path.startsWith("content://media/external/")) throw new IOException("not a media file");
            f = cr.openAssetFileDescriptor(Uri.parse(path), "r");
            if (f == null || f.getLength() < 0) throw new IOException("no size");
        } catch (IOException | SecurityException e) { error("אי אפשר לפתוח את הקובץ."); return; }
        try (AssetFileDescriptor g = f; InputStream in = g.createInputStream()) {
            long left = g.getLength();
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
    }

    private void put(String name, long size) throws IOException {
        name = name.substring(Math.max(name.lastIndexOf('/'), name.lastIndexOf('\\')) + 1).replaceAll("[\\p{Cntrl}\"<>|:*?]", "_").trim();
        if (name.length() > 80) name = name.substring(0, 50) + name.substring(name.length() - 30);
        if (name.isEmpty() || name.startsWith(".")) name = "file_" + name;
        if (size < 0 || Environment.getExternalStorageDirectory().getUsableSpace() < size + 50L * 1024 * 1024) { error("אין מספיק מקום פנוי בטלפון."); return; }
        ContentValues v = new ContentValues();
        v.put("_display_name", name);
        v.put("relative_path", Environment.DIRECTORY_DOWNLOADS + "/LaptopHub");
        v.put("is_pending", 1);
        Uri u = cr.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, v); // Android picks a free name, nothing is overwritten
        if (u == null) { error("לא הצלחתי לשמור את הקובץ."); return; }
        boolean ok = false;
        try (OutputStream out = cr.openOutputStream(u)) {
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
            ok = true;
        } finally { if (!ok) cr.delete(u, null, null); }
        v = new ContentValues();
        v.put("is_pending", 0);
        cr.update(u, v, null, null);
        ch.send(Hub.OK, new Hub.Out().text("Download/LaptopHub/" + name).done());
    }
}
