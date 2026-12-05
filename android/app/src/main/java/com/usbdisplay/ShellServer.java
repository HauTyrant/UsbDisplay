package com.usbdisplay;

import android.annotation.SuppressLint;
import android.app.Application;
import android.content.AttributionSource;
import android.content.Context;
import android.content.ContextWrapper;
import android.content.pm.ApplicationInfo;
import android.graphics.Point;
import android.graphics.Rect;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.AudioFormat;
import android.media.AudioRecord;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.media.MediaFormat;
import android.media.MediaRecorder;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.Build;
import android.os.Bundle;
import android.os.IBinder;
import android.os.Looper;
import android.os.Process;
import android.os.SystemClock;
import android.util.DisplayMetrics;
import android.view.Display;
import android.view.Surface;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;

/**
 * Chiếu màn hình kiểu scrcpy: chạy bằng quyền shell của adb
 * ({@code adb shell CLASSPATH=<base.apk> app_process / com.usbdisplay.ShellServer}).
 * <ul>
 * <li>Hình: tự tạo màn hình ảo sao chép màn hình chính (API ẩn của hệ thống) – không qua MediaProjection nên
 * hệ thống không che bàn phím / thanh trạng thái như khi "chia sẻ màn hình", và không có hộp thoại xin phép.</li>
 * <li>Âm thanh: thu đầu ra âm thanh (REMOTE_SUBMIX, Android 12+).</li>
 * <li>Điều khiển: gói P_CTL chứa lệnh dạng dòng của {@link InputServer}.</li>
 * </ul>
 * Cùng giao thức với {@link MirrorService} (socket "usbdisplay_shell"); phục vụ đúng một phiên rồi thoát.
 */
public final class ShellServer {
    static final String SOCKET = "usbdisplay_shell";
    static final int M_JSON = 1, M_VIDEO = 2, M_AUDIO = 3, M_PONG = 4;
    static final int P_JSON = 1, P_PING = 3, P_CTL = 5;
    private static final int AUDIO_RATE = 48000;
    private static final long BACKLOG_DROP = 6L << 20, BACKLOG_RESUME = 1L << 20;
    private static final String SHELL_PKG = "com.android.shell";

    private static Object activityThread;
    private static Class<?> atClass;
    private static volatile boolean running = true;
    private static final Object capLock = new Object();
    private static Capture cap;
    private static JSONObject lastConfig;
    private static Sender sender;

    public static void main(String[] args) throws Exception {
        Looper.prepareMainLooper();
        applyWorkarounds();
        try {
            InputServer.init();
        } catch (Exception e) {
            log("err input: " + e);
        }
        LocalServerSocket server;
        try {
            server = new LocalServerSocket(SOCKET);
        } catch (IOException e) {
            log("busy"); // một phiên khác đang chạy
            return;
        }
        log("listening");
        LocalSocket s = server.accept();
        try {
            handleClient(s);
        } catch (Exception e) {
            log("client end: " + e);
        } finally {
            running = false;
            synchronized (capLock) {
                if (cap != null) cap.stop();
                cap = null;
            }
            if (sender != null) sender.close();
            try { s.close(); } catch (IOException ignored) { }
            try { server.close(); } catch (IOException ignored) { }
        }
        log("exit");
        System.exit(0);
    }

    static void log(String s) {
        System.out.println(s);
        System.out.flush();
    }

    // ------------------------------------------------------------------ môi trường app giả cho tiến trình shell (như scrcpy)

    private static void applyWorkarounds() {
        try {
            atClass = Class.forName("android.app.ActivityThread");
            Constructor<?> c = atClass.getDeclaredConstructor();
            c.setAccessible(true);
            activityThread = c.newInstance();
            Field f = atClass.getDeclaredField("sCurrentActivityThread");
            f.setAccessible(true);
            f.set(null, activityThread);
        } catch (Throwable e) {
            log("warn activityThread: " + e);
            return;
        }
        if (Build.VERSION.SDK_INT >= 31) {
            try {
                Class<?> cc = Class.forName("android.app.ConfigurationController");
                Class<?> internal = Class.forName("android.app.ActivityThreadInternal");
                Constructor<?> ctor = cc.getDeclaredConstructor(internal);
                ctor.setAccessible(true);
                Field f = atClass.getDeclaredField("mConfigurationController");
                f.setAccessible(true);
                f.set(activityThread, ctor.newInstance(activityThread));
            } catch (Throwable e) {
                log("warn configController: " + e);
            }
        }
        try {
            Class<?> bind = Class.forName("android.app.ActivityThread$AppBindData");
            Constructor<?> c = bind.getDeclaredConstructor();
            c.setAccessible(true);
            Object data = c.newInstance();
            ApplicationInfo ai = new ApplicationInfo();
            ai.packageName = SHELL_PKG;
            Field fi = bind.getDeclaredField("appInfo");
            fi.setAccessible(true);
            fi.set(data, ai);
            Field fb = atClass.getDeclaredField("mBoundApplication");
            fb.setAccessible(true);
            fb.set(activityThread, data);
        } catch (Throwable e) {
            log("warn appInfo: " + e);
        }
        try {
            Application app = new Application();
            Field base = ContextWrapper.class.getDeclaredField("mBase");
            base.setAccessible(true);
            base.set(app, FakeContext.get());
            Field fi = atClass.getDeclaredField("mInitialApplication");
            fi.setAccessible(true);
            fi.set(activityThread, app);
        } catch (Throwable e) {
            log("warn appContext: " + e);
        }
    }

    static Context systemContext() {
        try {
            Method m = atClass.getDeclaredMethod("getSystemContext");
            return (Context) m.invoke(activityThread);
        } catch (Throwable e) {
            return null;
        }
    }

    /** Context mang danh tính com.android.shell (để AudioRecord / hệ thống chấp nhận quyền của shell). */
    static final class FakeContext extends ContextWrapper {
        private static FakeContext inst;

        static synchronized FakeContext get() {
            if (inst == null) inst = new FakeContext();
            return inst;
        }

        private FakeContext() {
            super(systemContext());
        }

        @Override
        public String getPackageName() {
            return SHELL_PKG;
        }

        @Override
        public String getOpPackageName() {
            return SHELL_PKG;
        }

        @SuppressLint("NewApi")
        @Override
        public AttributionSource getAttributionSource() {
            return new AttributionSource.Builder(2000 /* SHELL_UID */).setPackageName(SHELL_PKG).build();
        }

        @Override
        public Context getApplicationContext() {
            return this;
        }
    }

    // ------------------------------------------------------------------ màn hình

    static Display display() throws Exception {
        Class<?> g = Class.forName("android.hardware.display.DisplayManagerGlobal");
        Object dmg = g.getMethod("getInstance").invoke(null);
        return (Display) g.getMethod("getRealDisplay", int.class).invoke(dmg, 0);
    }

    static int layerStack() {
        try {
            Class<?> g = Class.forName("android.hardware.display.DisplayManagerGlobal");
            Object dmg = g.getMethod("getInstance").invoke(null);
            Object di = g.getMethod("getDisplayInfo", int.class).invoke(dmg, 0);
            Field f = di.getClass().getDeclaredField("layerStack");
            f.setAccessible(true);
            return f.getInt(di);
        } catch (Throwable e) {
            return 0;
        }
    }

    // ------------------------------------------------------------------ kết nối PC

    private static void handleClient(LocalSocket s) throws Exception {
        s.setSendBufferSize(4 << 20);
        s.setSoTimeout(5000); // PC ping mỗi 250 ms
        DataInputStream in = new DataInputStream(new BufferedInputStream(s.getInputStream(), 1 << 16));
        Sender snd = new Sender(s.getOutputStream());
        snd.start();
        sender = snd;
        snd.sendJson(hello());

        // xoay màn hình -> khởi động lại bộ mã hoá theo kích thước mới
        Thread watch = new Thread(() -> {
            while (running) {
                SystemClock.sleep(300);
                synchronized (capLock) {
                    try {
                        if (cap != null && cap.sourceChanged()) restartCaptureLocked();
                    } catch (Exception ignored) {
                    }
                }
            }
        }, "mirror-rotation");
        watch.setDaemon(true);
        watch.start();

        byte[] buf = new byte[1 << 16];
        while (running) {
            int type = in.readUnsignedByte();
            int len = in.readInt();
            if (len < 0 || len > (1 << 20)) throw new IOException("gói không hợp lệ: " + len);
            if (buf.length < len) buf = new byte[len];
            in.readFully(buf, 0, len);
            if (type == P_PING) {
                byte[] p = Sender.newPacket(M_PONG, len + 8);
                System.arraycopy(buf, 0, p, 5, len);
                long now = System.nanoTime();
                for (int i = 0; i < 8; i++) p[5 + len + i] = (byte) (now >>> (56 - 8 * i));
                snd.sendPacket(p);
            } else if (type == P_CTL) {
                try {
                    InputServer.handle(new String(buf, 0, len, StandardCharsets.UTF_8));
                } catch (Exception e) {
                    log("err ctl: " + e);
                }
            } else if (type == P_JSON) {
                handleJson(new JSONObject(new String(buf, 0, len, StandardCharsets.UTF_8)));
            }
        }
    }

    private static void handleJson(JSONObject o) throws Exception {
        switch (o.optString("type")) {
            case "mirror-config":
                synchronized (capLock) {
                    lastConfig = o;
                    restartCaptureLocked();
                }
                break;
            case "keyframe":
                synchronized (capLock) {
                    if (cap != null) cap.requestSync();
                }
                break;
            case "audio":
                synchronized (capLock) {
                    if (lastConfig != null) lastConfig.put("audio", o.optBoolean("enabled", true));
                    if (cap != null) cap.setAudio(o.optBoolean("enabled", true));
                }
                break;
            case "stop":
                running = false;
                throw new IOException("PC yêu cầu dừng");
            default:
                break;
        }
    }

    private static void restartCaptureLocked() {
        if (cap != null) {
            cap.stop();
            cap = null;
        }
        if (sender == null || lastConfig == null) return;
        Capture c = new Capture(lastConfig, sender);
        try {
            c.start();
            cap = c;
        } catch (Exception e) {
            log("capture: " + e);
            c.stop();
            sendError(sender, "Không khởi động được bộ mã hoá: " + e);
        }
    }

    private static void sendError(Sender snd, String msg) {
        try {
            JSONObject o = new JSONObject();
            o.put("type", "mirror-error");
            o.put("message", msg);
            snd.sendJson(o);
        } catch (Exception ignored) {
        }
    }

    private static JSONObject hello() throws Exception {
        Display d = display();
        Point p = new Point();
        d.getRealSize(p);
        DisplayMetrics m = new DisplayMetrics();
        d.getRealMetrics(m);
        float maxHz = d.getRefreshRate();
        for (Display.Mode md : d.getSupportedModes()) maxHz = Math.max(maxHz, md.getRefreshRate());
        JSONObject o = new JSONObject();
        o.put("type", "mirror-hello");
        o.put("protocol", 1);
        o.put("shell", true);
        o.put("model", Build.MANUFACTURER + " " + Build.MODEL);
        o.put("android", Build.VERSION.RELEASE);
        o.put("sdk", Build.VERSION.SDK_INT);
        o.put("width", p.x);
        o.put("height", p.y);
        o.put("refresh", d.getRefreshRate());
        o.put("maxRefresh", maxHz);
        o.put("dpi", m.densityDpi);
        o.put("audio", Build.VERSION.SDK_INT >= 31);
        o.put("control", true);
        return o;
    }

    private static MediaCodecInfo pickEncoder(String mime) {
        MediaCodecInfo best = null;
        for (MediaCodecInfo info : new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
            if (!info.isEncoder()) continue;
            boolean match = false;
            for (String t : info.getSupportedTypes()) if (t.equalsIgnoreCase(mime)) match = true;
            if (!match) continue;
            if (best == null || (DeviceInfo.isHardware(info) && !DeviceInfo.isHardware(best))) best = info;
        }
        return best;
    }

    // ------------------------------------------------------------------ một phiên quay + mã hoá

    private static final class Capture {
        private final JSONObject cfg;
        private final Sender snd;
        private int srcW, srcH, w, h, fps, bitrate;
        private MediaCodec enc;
        private Surface surface;
        private VirtualDisplay vd;
        private IBinder scDisplay;
        private Thread outThread, audioThread;
        private volatile boolean active, dropping, audioOn;
        private volatile AudioRecord rec;

        Capture(JSONObject cfg, Sender snd) {
            this.cfg = cfg;
            this.snd = snd;
        }

        boolean sourceChanged() throws Exception {
            Point p = new Point();
            display().getRealSize(p);
            return p.x != srcW || p.y != srcH;
        }

        void start() throws Exception {
            Display d = display();
            Point p = new Point();
            d.getRealSize(p);
            srcW = p.x;
            srcH = p.y;
            DisplayMetrics m = new DisplayMetrics();
            d.getRealMetrics(m);
            boolean hevc = "hevc".equals(cfg.optString("codec", "h264"));
            String mime = hevc ? "video/hevc" : "video/avc";
            float refresh = d.getRefreshRate();
            fps = cfg.optInt("fps", 0);
            if (fps <= 0) fps = Math.round(refresh);

            MediaCodecInfo info = pickEncoder(mime);
            if (info == null) throw new Exception("không có bộ mã hoá " + mime);
            MediaCodecInfo.CodecCapabilities caps = info.getCapabilitiesForType(mime);
            MediaCodecInfo.VideoCapabilities vc = caps.getVideoCapabilities();

            // kích thước: giữ tỉ lệ; giới hạn theo maxSize / màn PC (fitW, fitH) / sức bộ mã hoá (perfFit)
            int maxSize = cfg.optInt("maxSize", 0);
            double scale = 1.0;
            int longSide = Math.max(srcW, srcH);
            if (maxSize > 0 && longSide > maxSize) scale = (double) maxSize / longSide;
            int fitW = cfg.optInt("fitW", 0), fitH = cfg.optInt("fitH", 0);
            if (fitW > 0 && fitH > 0) scale = Math.min(scale, Math.min((double) fitW / srcW, (double) fitH / srcH));
            java.util.List<MediaCodecInfo.VideoCapabilities.PerformancePoint> pps =
                    Build.VERSION.SDK_INT >= 29 ? vc.getSupportedPerformancePoints() : null;
            boolean perfFit = cfg.optBoolean("perfFit", false) && pps != null && !pps.isEmpty();
            int perfFps = Math.min(fps, cfg.optInt("perfFps", 120));
            boolean perfLimited = false;
            while (true) {
                w = Math.max(16, ((int) Math.round(srcW * scale)) & ~7);
                h = Math.max(16, ((int) Math.round(srcH * scale)) & ~7);
                boolean ok = vc.isSizeSupported(w, h);
                if (ok && perfFit) {
                    boolean covered = false;
                    MediaCodecInfo.VideoCapabilities.PerformancePoint want =
                            new MediaCodecInfo.VideoCapabilities.PerformancePoint(w, h, perfFps);
                    for (MediaCodecInfo.VideoCapabilities.PerformancePoint pp : pps) if (pp.covers(want)) { covered = true; break; }
                    if (!covered) { ok = false; perfLimited = true; }
                }
                if (ok || scale < 0.3) break;
                scale *= 0.95;
            }

            bitrate = cfg.optInt("bitrate", 0);
            if (bitrate <= 0) {
                double bpp = cfg.optDouble("bpp", hevc ? 0.12 : 0.18);
                bitrate = (int) Math.max(10e6, Math.min(100e6, (double) w * h * Math.min(fps, 90) * bpp));
            }
            bitrate = Math.min(bitrate, vc.getBitrateRange().getUpper());

            MediaFormat f = MediaFormat.createVideoFormat(mime, w, h);
            f.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
            f.setInteger(MediaFormat.KEY_BIT_RATE, bitrate);
            f.setInteger(MediaFormat.KEY_FRAME_RATE, fps);
            f.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 10);
            f.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000L);
            f.setInteger(MediaFormat.KEY_PRIORITY, 0);
            int opRate = cfg.optInt("opRate", -1);
            if (opRate >= 0) f.setInteger(MediaFormat.KEY_OPERATING_RATE, opRate > 0 ? opRate : fps);
            f.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709);
            f.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED);
            f.setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO);
            if (Build.VERSION.SDK_INT >= 29) {
                f.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0);
                if (fps < refresh - 1) f.setFloat(MediaFormat.KEY_MAX_FPS_TO_ENCODER, fps);
            }
            if (Build.VERSION.SDK_INT >= 30 && cfg.optInt("latency", 1) > 0) f.setInteger(MediaFormat.KEY_LATENCY, cfg.optInt("latency", 1));
            JSONObject vend = cfg.optJSONObject("vendor");
            if (vend != null) for (java.util.Iterator<String> it = vend.keys(); it.hasNext(); ) {
                String k = it.next();
                f.setInteger(k, vend.optInt(k));
            }
            f.setInteger("vendor.qti-ext-enc-low-latency.enable", 1);
            if (!hevc) {
                int level = 0;
                for (MediaCodecInfo.CodecProfileLevel pl : caps.profileLevels)
                    if (pl.profile == MediaCodecInfo.CodecProfileLevel.AVCProfileHigh) level = Math.max(level, pl.level);
                if (level > 0) {
                    f.setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileHigh);
                    f.setInteger(MediaFormat.KEY_LEVEL, level);
                }
            }

            enc = MediaCodec.createByCodecName(info.getName());
            try {
                enc.configure(f, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            } catch (Exception e) {
                enc.release();
                for (String k : new String[]{MediaFormat.KEY_PROFILE, MediaFormat.KEY_LEVEL, "latency",
                        "vendor.qti-ext-enc-low-latency.enable"}) {
                    if (f.containsKey(k)) f.removeKey(k);
                }
                if (vend != null) for (java.util.Iterator<String> it = vend.keys(); it.hasNext(); ) {
                    String k = it.next();
                    if (f.containsKey(k)) f.removeKey(k);
                }
                enc = MediaCodec.createByCodecName(info.getName());
                enc.configure(f, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            }
            surface = enc.createInputSurface();
            enc.start();
            String method = createDisplay(m.densityDpi);

            JSONObject o = new JSONObject();
            o.put("type", "mirror-start");
            o.put("codec", hevc ? "hevc" : "h264");
            o.put("width", w);
            o.put("height", h);
            o.put("srcWidth", srcW);
            o.put("srcHeight", srcH);
            o.put("fps", fps);
            o.put("refresh", refresh);
            o.put("bitrate", bitrate);
            o.put("encoder", info.getName());
            o.put("perfLimited", perfLimited);
            o.put("capture", method);
            if (pps != null) {
                JSONArray pa = new JSONArray();
                for (Object pp : pps) pa.put(String.valueOf(pp));
                o.put("perf", pa);
            }
            snd.sendJson(o);

            active = true;
            outThread = new Thread(this::outputLoop, "mirror-enc");
            outThread.setPriority(Thread.MAX_PRIORITY);
            outThread.start();
            setAudio(cfg.optBoolean("audio", true));
        }

        /** Màn hình ảo sao chép màn hình chính. Android 14+: DisplayManager (ẩn); cũ hơn: SurfaceControl. */
        private String createDisplay(int dpi) throws Exception {
            try {
                Method mt = DisplayManager.class.getMethod("createVirtualDisplay",
                        String.class, int.class, int.class, int.class, Surface.class);
                vd = (VirtualDisplay) mt.invoke(null, "UsbDisplay", w, h, 0, surface);
                if (vd != null) return "displaymanager";
            } catch (Throwable e) {
                log("info: DisplayManager.createVirtualDisplay không dùng được (" + e + "), chuyển sang SurfaceControl");
            }
            Class<?> sc = Class.forName("android.view.SurfaceControl");
            boolean secure = Build.VERSION.SDK_INT < 30 || (Build.VERSION.SDK_INT == 30 && !"S".equals(Build.VERSION.CODENAME));
            scDisplay = (IBinder) sc.getMethod("createDisplay", String.class, boolean.class).invoke(null, "UsbDisplay", secure);
            sc.getMethod("openTransaction").invoke(null);
            try {
                sc.getMethod("setDisplaySurface", IBinder.class, Surface.class).invoke(null, scDisplay, surface);
                sc.getMethod("setDisplayProjection", IBinder.class, int.class, Rect.class, Rect.class)
                        .invoke(null, scDisplay, 0, new Rect(0, 0, srcW, srcH), new Rect(0, 0, w, h));
                sc.getMethod("setDisplayLayerStack", IBinder.class, int.class).invoke(null, scDisplay, layerStack());
            } finally {
                sc.getMethod("closeTransaction").invoke(null);
            }
            return "surfacecontrol";
        }

        private void releaseDisplay() {
            if (vd != null) {
                try { vd.release(); } catch (Exception ignored) { }
                vd = null;
            }
            if (scDisplay != null) {
                try {
                    Class.forName("android.view.SurfaceControl").getMethod("destroyDisplay", IBinder.class).invoke(null, scDisplay);
                } catch (Throwable ignored) {
                }
                scDisplay = null;
            }
        }

        void requestSync() {
            MediaCodec e = enc;
            if (e == null || !active) return;
            try {
                Bundle b = new Bundle();
                b.putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0);
                e.setParameters(b);
            } catch (Exception ignored) {
            }
        }

        private void outputLoop() {
            MediaCodec.BufferInfo bi = new MediaCodec.BufferInfo();
            long statT = SystemClock.elapsedRealtime();
            int frames = 0, dropped = 0;
            long bytes = 0;
            double latSum = 0, latMax = 0;
            while (active) {
                int idx;
                try {
                    idx = enc.dequeueOutputBuffer(bi, 50_000);
                } catch (Exception e) {
                    if (active) sendError(snd, "Bộ mã hoá dừng: " + e);
                    break;
                }
                if (idx >= 0) {
                    ByteBuffer bb = enc.getOutputBuffer(idx);
                    int n = bi.size;
                    boolean config = (bi.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0;
                    boolean key = (bi.flags & MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0;
                    if (n > 0 && bb != null) {
                        long backlog = snd.pendingBytes();
                        if (!config && !dropping && backlog > BACKLOG_DROP) dropping = true;
                        if (dropping && !config) {
                            if (key && backlog < BACKLOG_RESUME) dropping = false;
                            else {
                                dropped++;
                                if (backlog < BACKLOG_RESUME) requestSync();
                            }
                        }
                        if (config || !dropping) {
                            byte[] p = Sender.newPacket(M_VIDEO, 9 + n);
                            long pts = bi.presentationTimeUs;
                            for (int i = 0; i < 8; i++) p[5 + i] = (byte) (pts >>> (56 - 8 * i));
                            p[13] = (byte) ((key ? 1 : 0) | (config ? 2 : 0));
                            bb.position(bi.offset);
                            bb.limit(bi.offset + n);
                            bb.get(p, 14, n);
                            snd.sendPacket(p);
                            bytes += n;
                            if (!config) {
                                frames++;
                                double lat = (System.nanoTime() / 1000 - pts) / 1000.0;
                                if (lat >= 0 && lat < 1000) {
                                    latSum += lat;
                                    latMax = Math.max(latMax, lat);
                                }
                            }
                        }
                    }
                    try {
                        enc.releaseOutputBuffer(idx, false);
                    } catch (Exception ignored) {
                    }
                    if ((bi.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) break;
                }
                long now = SystemClock.elapsedRealtime();
                if (now - statT >= 1000) {
                    double sec = (now - statT) / 1000.0;
                    try {
                        JSONObject o = new JSONObject();
                        o.put("type", "mirror-stats");
                        o.put("fps", frames / sec);
                        o.put("mbps", bytes * 8 / 1e6 / sec);
                        o.put("encodeMs", frames > 0 ? latSum / frames : 0);
                        o.put("encodeMaxMs", latMax);
                        o.put("dropped", dropped);
                        o.put("backlogKb", snd.pendingBytes() / 1024);
                        o.put("audio", rec != null);
                        snd.sendJson(o);
                    } catch (Exception ignored) {
                    }
                    frames = dropped = 0;
                    bytes = 0;
                    latSum = latMax = 0;
                    statT = now;
                }
            }
        }

        /** Âm thanh: thu toàn bộ đầu ra (REMOTE_SUBMIX) bằng quyền shell – Android 12+. */
        @SuppressLint({"MissingPermission", "NewApi"})
        synchronized void setAudio(boolean on) {
            if (on == audioOn) return;
            audioOn = on;
            if (!on) {
                stopAudio();
                sendAudioState("off", null);
                return;
            }
            if (Build.VERSION.SDK_INT < 31) {
                sendAudioState("unsupported", "Thu âm thanh kiểu này cần Android 12 trở lên");
                return;
            }
            try {
                AudioFormat fmt = new AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(AUDIO_RATE)
                        .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
                        .build();
                int min = AudioRecord.getMinBufferSize(AUDIO_RATE, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT);
                AudioRecord r = new AudioRecord.Builder()
                        .setContext(FakeContext.get())
                        .setAudioSource(MediaRecorder.AudioSource.REMOTE_SUBMIX)
                        .setAudioFormat(fmt)
                        .setBufferSizeInBytes(Math.max(min, AUDIO_RATE * 4 / 20))
                        .build();
                r.startRecording();
                rec = r;
                audioThread = new Thread(() -> audioLoop(r), "mirror-audio");
                audioThread.start();
                sendAudioState("on", null);
            } catch (Throwable e) {
                log("audio: " + e);
                audioOn = false;
                sendAudioState("error", "Không thu được âm thanh: " + e.getMessage());
            }
        }

        private void audioLoop(AudioRecord r) {
            Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO);
            int chunk = AUDIO_RATE / 100 * 4; // 10 ms stereo 16-bit
            byte[] b = new byte[chunk];
            while (active && rec == r) {
                int n = r.read(b, 0, chunk);
                if (n <= 0) {
                    if (n < 0) break;
                    continue;
                }
                byte[] p = Sender.newPacket(M_AUDIO, n);
                System.arraycopy(b, 0, p, 5, n);
                snd.sendPacket(p);
            }
        }

        private void stopAudio() {
            AudioRecord r = rec;
            rec = null;
            if (r != null) {
                try { r.stop(); } catch (Exception ignored) { }
                Thread t = audioThread;
                if (t != null) try { t.join(500); } catch (InterruptedException ignored) { }
                r.release();
            }
        }

        private void sendAudioState(String state, String msg) {
            try {
                JSONObject o = new JSONObject();
                o.put("type", "mirror-audio");
                o.put("state", state);
                o.put("rate", AUDIO_RATE);
                o.put("channels", 2);
                if (msg != null) o.put("message", msg);
                snd.sendJson(o);
            } catch (Exception ignored) {
            }
        }

        void stop() {
            active = false;
            audioOn = false;
            stopAudio();
            releaseDisplay();
            Thread t = outThread;
            if (t != null) try { t.join(1000); } catch (InterruptedException ignored) { }
            if (enc != null) {
                try { enc.stop(); } catch (Exception ignored) { }
                enc.release();
                enc = null;
            }
            if (surface != null) {
                surface.release();
                surface = null;
            }
        }
    }
}
