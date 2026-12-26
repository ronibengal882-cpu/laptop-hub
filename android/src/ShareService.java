package laptophub.app;

import android.app.Activity;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.graphics.Bitmap;
import android.graphics.PixelFormat;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.Image;
import android.media.ImageReader;
import android.media.projection.MediaProjection;
import android.media.projection.MediaProjectionManager;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.util.DisplayMetrics;
import android.view.Display;
import java.io.ByteArrayOutputStream;

/** Shares the screen while its notification is showing. */
public final class ShareService extends Service implements Hub.Device {
    static volatile ShareService current;
    static volatile String problem = "";
    volatile Hub hub;
    private MediaProjection projection;
    private VirtualDisplay mirror;
    private ImageReader reader;
    private Bitmap last;
    private int width, height;
    private WifiManager.MulticastLock wifi;

    @Override public IBinder onBind(Intent i) { return null; }

    @Override public int onStartCommand(Intent i, int flags, int startId) {
        if (i == null || "stop".equals(i.getAction())) { stopSelf(); return START_NOT_STICKY; }
        boolean channels = Build.VERSION.SDK_INT >= 26;
        if (channels) getSystemService(NotificationManager.class).createNotificationChannel(new NotificationChannel("share", "שיתוף המסך", NotificationManager.IMPORTANCE_LOW));
        PendingIntent open = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class), PendingIntent.FLAG_IMMUTABLE);
        PendingIntent stop = PendingIntent.getService(this, 1, new Intent(this, ShareService.class).setAction("stop"), PendingIntent.FLAG_IMMUTABLE);
        Notification shown = (channels ? new Notification.Builder(this, "share") : new Notification.Builder(this)).setSmallIcon(android.R.drawable.ic_menu_share).setContentTitle("המסך של הטלפון משותף")
                .setContentText("רק מחשב שחובר עם הקוד יכול לראות אותו").setContentIntent(open).addAction(new Notification.Action.Builder(null, "הפסקת השיתוף", stop).build()).build();
        if (Build.VERSION.SDK_INT >= 29) startForeground(1, shown, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION); else startForeground(1, shown);
        if (current != null) return START_NOT_STICKY;
        current = this;
        problem = "";
        Intent answer = i.getParcelableExtra("data");
        projection = getSystemService(MediaProjectionManager.class).getMediaProjection(i.getIntExtra("code", Activity.RESULT_CANCELED), answer);
        projection.registerCallback(new MediaProjection.Callback() { @Override public void onStop() { stopSelf(); } }, new Handler(Looper.getMainLooper()));
        size();
        mirror = projection.createVirtualDisplay("LaptopHub", width, height, getResources().getDisplayMetrics().densityDpi, DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, reader.getSurface(), null, null);
        wifi = ((WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE)).createMulticastLock("LaptopHub"); // lets the computer's search reach the phone
        wifi.acquire();
        new Thread(() -> { // making the key takes a moment
            try {
                Hub h = new Hub(this, this);
                synchronized (this) {
                    if (current != this) return;
                    hub = h;
                    h.start();
                }
            } catch (Exception e) {
                android.util.Log.e("LaptopHub", "start", e);
                problem = "לא הצלחתי להתחיל: " + e.getMessage();
                stopSelf();
            }
        }).start();
        return START_NOT_STICKY;
    }

    /** Matches the picture to the screen. Returns true when it changed, for example after turning the phone. */
    private boolean size() {
        DisplayMetrics m = new DisplayMetrics();
        getSystemService(DisplayManager.class).getDisplay(Display.DEFAULT_DISPLAY).getRealMetrics(m);
        double k = Math.min(1, 1920.0 / Math.max(m.widthPixels, m.heightPixels));
        int w = (int) (m.widthPixels * k) & ~1, h = (int) (m.heightPixels * k) & ~1;
        if (w == width && h == height) return false;
        width = w;
        height = h;
        reader = ImageReader.newInstance(w, h, PixelFormat.RGBA_8888, 3);
        return true;
    }

    @Override public synchronized byte[] grab(int max, int quality) throws Exception {
        if (mirror == null) throw new IllegalStateException();
        ImageReader old = reader;
        if (size()) {
            mirror.resize(width, height, getResources().getDisplayMetrics().densityDpi);
            mirror.setSurface(reader.getSurface());
            old.close();
            last = null;
        }
        for (int i = 0; i < 40; i++) {
            try (Image im = reader.acquireLatestImage()) {
                if (im != null) {
                    Image.Plane p = im.getPlanes()[0];
                    Bitmap b = Bitmap.createBitmap(p.getRowStride() / p.getPixelStride(), height, Bitmap.Config.ARGB_8888);
                    b.copyPixelsFromBuffer(p.getBuffer());
                    last = b.getWidth() == width ? b : Bitmap.createBitmap(b, 0, 0, width, height);
                }
            }
            if (last != null) break;
            Thread.sleep(50); // a new picture comes only when something on the screen changes
        }
        if (last == null) throw new IllegalStateException();
        Bitmap b = width > max ? Bitmap.createScaledBitmap(last, max, Math.max(1, height * max / width), true) : last;
        ByteArrayOutputStream o = new ByteArrayOutputStream();
        b.compress(Bitmap.CompressFormat.JPEG, quality, o);
        return o.toByteArray();
    }
    @Override public void mouse(int a, double x, double y, int wheel) { Touch t = Touch.current; if (t != null) t.mouse(a, x, y, wheel); }
    @Override public void key(int vk, boolean down) { Touch t = Touch.current; if (t != null) t.key(vk, down); }
    @Override public void release() { Touch t = Touch.current; if (t != null) t.release(); }

    @Override public void onDestroy() {
        synchronized (this) {
            if (current == this) current = null;
            if (hub != null) hub.stop();
            hub = null;
            if (mirror != null) mirror.release();
            mirror = null;
        }
        if (projection != null) projection.stop();
        if (wifi != null && wifi.isHeld()) wifi.release();
        super.onDestroy();
    }
}
