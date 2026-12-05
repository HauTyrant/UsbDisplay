package com.usbdisplay;

import android.Manifest;
import android.annotation.SuppressLint;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.pm.ServiceInfo;
import android.graphics.Point;
import android.graphics.drawable.Icon;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioPlaybackCaptureConfiguration;
import android.media.AudioRecord;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.media.MediaFormat;
import android.media.projection.MediaProjection;
import android.media.projection.MediaProjectionManager;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.net.LocalSocketAddress;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.IBinder;
import android.os.Process;
import android.os.SystemClock;
import android.util.DisplayMetrics;
import android.util.Log;
import android.util.Range;
import android.view.Display;
import android.view.Surface;

import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;

/**
 * Chiếu màn hình điện thoại lên PC: MediaProjection -> VirtualDisplay -> bộ mã hoá phần cứng (H.264/HEVC) -> USB.
 * Kèm âm thanh hệ thống (Android 10+, AudioPlaybackCapture) dạng PCM 48 kHz stereo – không nén để trễ thấp nhất.
 *
 * Socket Unix trừu tượng "usbdisplay_mirror"; PC: adb forward tcp:27184 localabstract:usbdisplay_mirror
 * Gói: [u8 type][u32 len BE][payload]
 *   thiết bị -> PC: 1 JSON (mirror-hello / mirror-start / mirror-stats / mirror-audio / mirror-error / mirror-denied / mirror-busy)
 *                   2 VIDEO [i64 ptsUs][u8 flags][Annex-B]   flags: 1 = keyframe, 2 = codec config
 *                   3 AUDIO PCM s16le stereo 48 kHz (10 ms/gói)
 *                   4 PONG  [payload PING][i64 System.nanoTime()]
 *   PC -> thiết bị: 1 JSON (mirror-config / keyframe / audio / stop), 3 PING [i64]
 *
 * Mất kết nối USB -> dịch vụ giữ quyền quay màn hình 30 s để PC kết nối lại mà không phải hỏi lại người dùng.
 */
public final class MirrorService extends Service {
    private static final String TAG = "UsbDisplayMirror";
    static final String ACTION_START = "com.usbdisplay.mirror.START";
    static final String ACTION_STOP = "com.usbdisplay.mirror.STOP";
    static final String ACTION_DENIED = "com.usbdisplay.mirror.DENIED";
    static final String EXTRA_CODE = "code", EXTRA_DATA = "data", EXTRA_MSG = "msg";
    static final String SOCKET = "usbdisplay_mirror";

    static final int M_JSON = 1, M_VIDEO = 2, M_AUDIO = 3, M_PONG = 4;
    static final int P_JSON = 1, P_PING = 3;

    private static final int NOTIF_ID = 42;
    private static final String CHANNEL = "mirror";
    private static final int AUDIO_RATE = 48000;
    /** PC đọc chậm (vd. cửa sổ bị treo) -> bỏ khung thường thay vì dồn trễ; đủ nhỏ để không tích trễ, đủ lớn cho keyframe. */
    private static final long BACKLOG_DROP = 6L << 20, BACKLOG_RESUME = 1L << 20;

    private static volatile MirrorService instance;

    static boolean isCapturing() {
        MirrorService s = instance;
        return s != null && s.projection != null && !s.stopped;
    }

    /** Người dùng từ chối -> mở socket ngắn hạn để báo cho PC thay vì để PC chờ hết giờ. */
    static void reportDenied(Context c, String msg) {
        try {
            c.startService(new Intent(c, MirrorService.class).setAction(ACTION_DENIED).putExtra(EXTRA_MSG, msg));
        } catch (Exception ignored) {
        }
    }

    private HandlerThread handlerThread;
    private Handler handler;
    private DisplayManager dm;
    private DisplayManager.DisplayListener displayListener;

    private volatile MediaProjection projection;
    private VirtualDisplay vd;
    private volatile boolean running, stopped;
    private volatile String deniedMsg;
    private LocalServerSocket server;
    private Thread serverThread;
    private volatile Sender sender;
    private volatile LocalSocket client;
    private volatile Thread clientThread;

    private final Object capLock = new Object();
    private Capture cap;
    private JSONObject lastConfig;

    private final Runnable idleStop = this::stopFully;

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    @Override
    public void onCreate() {
        super.onCreate();
        instance = this;
        handlerThread = new HandlerThread("mirror");
        handlerThread.start();
        handler = new Handler(handlerThread.getLooper());
        dm = (DisplayManager) getSystemService(Context.DISPLAY_SERVICE);
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        String a = intent != null ? intent.getAction() : null;
        if (ACTION_STOP.equals(a)) {
            stopFully();
        } else if (ACTION_DENIED.equals(a)) {
            if (projection == null) {
                deniedMsg = intent.getStringExtra(EXTRA_MSG);
                startServer();
                handler.removeCallbacks(idleStop);
                handler.postDelayed(idleStop, 15000);
            }
        } else if (ACTION_START.equals(a)) {
            if (projection == null) start(intent);
        } else if (projection == null) {
            stopSelf();
        }
        return START_NOT_STICKY;
    }

    @Override
    public void onDestroy() {
        stopFully();
        handlerThread.quitSafely();
        if (instance == this) instance = null;
        super.onDestroy();
    }

    // ------------------------------------------------------------------ bắt đầu / dừng

    private void start(Intent intent) {
        startForegroundCompat();
        int code = intent.getIntExtra(EXTRA_CODE, 0);
        Intent data = Build.VERSION.SDK_INT >= 33
                ? intent.getParcelableExtra(EXTRA_DATA, Intent.class)
                : intent.getParcelableExtra(EXTRA_DATA);
        MediaProjectionManager mpm = (MediaProjectionManager) getSystemService(Context.MEDIA_PROJECTION_SERVICE);
        MediaProjection p = null;
        try {
            if (data != null) p = mpm.getMediaProjection(code, data);
        } catch (Exception e) {
            Log.e(TAG, "getMediaProjection", e);
        }
        if (p == null) {
            deniedMsg = "Không lấy được quyền quay màn hình";
            startServer();
            handler.postDelayed(idleStop, 15000);
            return;
        }
        deniedMsg = null;
        stopped = false;
        p.registerCallback(new MediaProjection.Callback() {
            @Override
            public void onStop() {
                // người dùng bấm dừng trong thanh trạng thái / hệ thống thu hồi quyền
                handler.post(MirrorService.this::stopFully);
            }
        }, handler);
        projection = p;

        displayListener = new DisplayManager.DisplayListener() {
            @Override
            public void onDisplayAdded(int id) {
            }

            @Override
            public void onDisplayRemoved(int id) {
            }

            @Override
            public void onDisplayChanged(int id) {
                if (id != Display.DEFAULT_DISPLAY) return;
                synchronized (capLock) {
                    // xoay màn hình / đổi độ phân giải -> khởi động lại bộ mã hoá theo kích thước mới
                    if (cap != null && cap.sourceChanged()) restartCaptureLocked();
                }
            }
        };
        dm.registerDisplayListener(displayListener, handler);
        startServer();
        handler.removeCallbacks(idleStop);
        handler.postDelayed(idleStop, 60000); // PC phải kết nối trong 60 s
    }

    private void startForegroundCompat() {
        NotificationManager nm = (NotificationManager) getSystemService(Context.NOTIFICATION_SERVICE);
        if (Build.VERSION.SDK_INT >= 26) {
            NotificationChannel ch = new NotificationChannel(CHANNEL, "Chiếu màn hình lên máy tính", NotificationManager.IMPORTANCE_LOW);
            nm.createNotificationChannel(ch);
        }
        PendingIntent stop = PendingIntent.getService(this, 0,
                new Intent(this, MirrorService.class).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE);
        Notification.Builder nb = Build.VERSION.SDK_INT >= 26 ? new Notification.Builder(this, CHANNEL) : new Notification.Builder(this);
        nb.setSmallIcon(android.R.drawable.presence_video_online)
                .setContentTitle("Đang chiếu màn hình lên máy tính")
                .setContentText("USB Display – chạm Dừng để kết thúc")
                .setOngoing(true)
                .addAction(new Notification.Action.Builder(
                        Icon.createWithResource(this, android.R.drawable.ic_media_pause), "Dừng", stop).build());
        Notification n = nb.build();
        if (Build.VERSION.SDK_INT >= 29) startForeground(NOTIF_ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION);
        else startForeground(NOTIF_ID, n);
    }

    private synchronized void stopFully() {
        if (stopped && projection == null && !running) return;
        stopped = true;
        running = false;
        handler.removeCallbacks(idleStop);
        synchronized (capLock) {
            if (cap != null) {
                cap.stop();
                cap = null;
            }
        }
        Sender s = sender;
        if (s != null) s.close();
        LocalServerSocket srv = server;
        server = null;
        if (srv != null) {
            try {
                // close() không đánh thức accept() trên Android -> tự kết nối vào
                LocalSocket w = new LocalSocket();
                w.connect(new LocalSocketAddress(SOCKET));
                w.close();
            } catch (IOException ignored) {
            }
            try {
                srv.close();
            } catch (IOException ignored) {
            }
        }
        if (displayListener != null) {
            dm.unregisterDisplayListener(displayListener);
            displayListener = null;
        }
        if (vd != null) {
            vd.release();
            vd = null;
        }
        MediaProjection p = projection;
        projection = null;
        if (p != null) try {
            p.stop();
        } catch (Exception ignored) {
        }
        if (Build.VERSION.SDK_INT >= 24) stopForeground(STOP_FOREGROUND_REMOVE);
        stopSelf();
    }

    // ------------------------------------------------------------------ kết nối PC

    private void startServer() {
        if (serverThread != null && serverThread.isAlive()) return;
        running = true;
        serverThread = new Thread(this::serverLoop, "mirror-server");
        serverThread.start();
    }

    private void serverLoop() {
        try {
            server = new LocalServerSocket(SOCKET);
        } catch (IOException e) {
            Log.e(TAG, "socket", e);
            handler.post(this::stopFully);
            return;
        }
        while (running) {
            LocalSocket s;
            try {
                LocalServerSocket srv = server;
                if (srv == null) break;
                s = srv.accept();
            } catch (IOException e) {
                break;
            }
            if (!running) {
                closeQuietly(s);
                break;
            }
            handler.removeCallbacks(idleStop);
            // chỉ phục vụ một PC: đang có kết nối sống -> báo bận (PC chờ rồi thử lại). Kết nối treo tự hết sau 5 s (soTimeout).
            Thread oldT = clientThread;
            if (client != null && oldT != null && oldT.isAlive()) {
                try {
                    JSONObject b = new JSONObject();
                    b.put("type", "mirror-busy");
                    b.put("message", "Điện thoại đang chiếu cho một cửa sổ USB Display khác");
                    writeJsonNow(s.getOutputStream(), b);
                } catch (Exception ignored) {
                }
                closeQuietly(s);
                continue;
            }
            client = s;
            clientThread = new Thread(() -> {
                try {
                    s.setSoTimeout(5000); // PC ping mỗi 250 ms -> im lặng 5 s là kết nối đã chết
                    handleClient(s);
                } catch (Exception e) {
                    Log.i(TAG, "client end: " + e);
                } finally {
                    synchronized (capLock) {
                        if (cap != null) {
                            cap.stop();
                            cap = null;
                        }
                    }
                    Sender snd = sender;
                    sender = null;
                    if (snd != null) snd.close();
                    closeQuietly(s);
                    if (client == s) {
                        client = null;
                        // giữ quyền một lúc để PC kết nối lại (rút/cắm cáp, adb khởi động lại)
                        if (running) handler.postDelayed(idleStop, projection != null ? 30000 : 1000);
                    }
                }
            }, "mirror-client");
            clientThread.start();
        }
    }

    private static void closeQuietly(LocalSocket s) {
        try {
            s.close();
        } catch (IOException ignored) {
        }
    }

    private static void writeJsonNow(OutputStream out, JSONObject o) throws IOException {
        byte[] b = o.toString().getBytes(StandardCharsets.UTF_8);
        byte[] p = Sender.newPacket(M_JSON, b.length);
        System.arraycopy(b, 0, p, 5, b.length);
        out.write(p);
        out.flush();
    }

    private void handleClient(LocalSocket s) throws Exception {
        s.setSendBufferSize(4 << 20);
        if (projection == null) {
            JSONObject o = new JSONObject();
            o.put("type", "mirror-denied");
            o.put("message", deniedMsg != null ? deniedMsg : "Chưa có quyền quay màn hình");
            writeJsonNow(s.getOutputStream(), o);
            SystemClock.sleep(300);
            if (deniedMsg != null) handler.post(this::stopFully); // đã báo xong
            return;
        }
        DataInputStream in = new DataInputStream(new BufferedInputStream(s.getInputStream(), 1 << 16));
        Sender snd = new Sender(s.getOutputStream());
        snd.start();
        sender = snd;
        snd.sendJson(hello());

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
            } else if (type == P_JSON) {
                handleJson(new JSONObject(new String(buf, 0, len, StandardCharsets.UTF_8)), snd);
            }
        }
    }

    private void handleJson(JSONObject o, Sender snd) throws Exception {
        String t = o.optString("type");
        switch (t) {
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
                handler.post(this::stopFully);
                break;
            default:
                break;
        }
    }

    private void restartCaptureLocked() {
        if (cap != null) {
            cap.stop();
            cap = null;
        }
        Sender snd = sender;
        if (projection == null || snd == null || lastConfig == null) return;
        Capture c = new Capture(lastConfig, snd);
        try {
            c.start();
            cap = c;
        } catch (Exception e) {
            Log.e(TAG, "capture", e);
            c.stop();
            sendError(snd, "Không khởi động được bộ mã hoá: " + e);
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

    // ------------------------------------------------------------------ thông tin thiết bị

    private Display display() {
        return dm.getDisplay(Display.DEFAULT_DISPLAY);
    }

    private JSONObject hello() throws Exception {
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
        o.put("model", Build.MANUFACTURER + " " + Build.MODEL);
        o.put("android", Build.VERSION.RELEASE);
        o.put("sdk", Build.VERSION.SDK_INT);
        o.put("width", p.x);
        o.put("height", p.y);
        o.put("refresh", d.getRefreshRate());
        o.put("maxRefresh", maxHz);
        o.put("dpi", m.densityDpi);
        o.put("audio", Build.VERSION.SDK_INT >= 29
                && checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED);
        JSONObject enc = new JSONObject();
        enc.put("h264", describeEncoder("video/avc", p.x, p.y, d.getRefreshRate()));
        enc.put("hevc", describeEncoder("video/hevc", p.x, p.y, d.getRefreshRate()));
        o.put("encoders", enc);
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

    private static JSONObject describeEncoder(String mime, int w, int h, float fps) throws Exception {
        JSONObject o = new JSONObject();
        MediaCodecInfo info = pickEncoder(mime);
        o.put("present", info != null);
        if (info == null) return o;
        o.put("name", info.getName());
        o.put("hw", DeviceInfo.isHardware(info));
        MediaCodecInfo.VideoCapabilities vc = info.getCapabilitiesForType(mime).getVideoCapabilities();
        o.put("sizeOk", vc.isSizeSupported(w, h) || vc.isSizeSupported(h, w));
        o.put("maxWidth", vc.getSupportedWidths().getUpper());
        o.put("maxHeight", vc.getSupportedHeights().getUpper());
        o.put("maxBitrate", vc.getBitrateRange().getUpper());
        try {
            Range<Double> r = vc.getSupportedFrameRatesFor(w, h);
            o.put("maxFps", r.getUpper());
        } catch (Exception e) {
            o.put("maxFps", 0);
        }
        return o;
    }

    // ------------------------------------------------------------------ một phiên quay + mã hoá

    private final class Capture {
        private final JSONObject cfg;
        private final Sender snd;
        private int srcW, srcH, w, h, fps, bitrate;
        private String mime;
        private MediaCodec enc;
        private Surface surface;
        private Thread outThread, audioThread;
        private volatile boolean active;
        private volatile AudioRecord rec;
        private volatile boolean audioOn;
        private volatile boolean dropping;
        private boolean perfLimited;

        Capture(JSONObject cfg, Sender snd) {
            this.cfg = cfg;
            this.snd = snd;
        }

        boolean sourceChanged() {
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
            mime = hevc ? "video/hevc" : "video/avc";
            float refresh = d.getRefreshRate();
            fps = cfg.optInt("fps", 0);
            if (fps <= 0) fps = Math.round(refresh);

            MediaCodecInfo info = pickEncoder(mime);
            if (info == null) throw new Exception("không có bộ mã hoá " + mime);
            MediaCodecInfo.CodecCapabilities caps = info.getCapabilitiesForType(mime);
            MediaCodecInfo.VideoCapabilities vc = caps.getVideoCapabilities();

            // kích thước: giữ tỉ lệ, giới hạn cạnh dài theo maxSize, bội số 8, lùi dần nếu encoder không hỗ trợ
            int maxSize = cfg.optInt("maxSize", 0);
            double scale = 1.0;
            int longSide = Math.max(srcW, srcH);
            if (maxSize > 0 && longSide > maxSize) scale = (double) maxSize / longSide;
            // "fitW/fitH": màn hình lớn nhất của PC – gửi nhiều điểm ảnh hơn màn PC hiển thị được chỉ tốn sức mã hoá
            int fitW = cfg.optInt("fitW", 0), fitH = cfg.optInt("fitH", 0);
            if (fitW > 0 && fitH > 0) scale = Math.min(scale, Math.min((double) fitW / srcW, (double) fitH / srcH));
            // "perfFit": lùi độ phân giải tới mức bộ mã hoá công bố chạy kịp fps (PerformancePoint, Android 10+)
            java.util.List<MediaCodecInfo.VideoCapabilities.PerformancePoint> pps =
                    Build.VERSION.SDK_INT >= 29 ? vc.getSupportedPerformancePoints() : null;
            boolean perfFit = cfg.optBoolean("perfFit", false) && pps != null && !pps.isEmpty();
            int perfFps = Math.min(fps, cfg.optInt("perfFps", 120));
            perfLimited = false;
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
                // qua USB băng thông dư dả -> ưu tiên chất lượng (fps tính tối đa 90 vì nội dung thực tế hiếm khi đổi nhanh hơn)
                double bpp = cfg.optDouble("bpp", hevc ? 0.12 : 0.18);
                bitrate = (int) Math.max(10e6, Math.min(100e6, (double) w * h * Math.min(fps, 90) * bpp));
            }
            bitrate = Math.min(bitrate, vc.getBitrateRange().getUpper());

            MediaFormat f = MediaFormat.createVideoFormat(mime, w, h);
            f.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
            f.setInteger(MediaFormat.KEY_BIT_RATE, bitrate);
            f.setInteger(MediaFormat.KEY_FRAME_RATE, fps);
            f.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 10); // keyframe khi cần (PC yêu cầu) – qua USB không mất gói
            // màn hình đứng yên vẫn gửi lại khung mỗi 100 ms -> PC/OBS luôn có hình
            f.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000L);
            f.setInteger(MediaFormat.KEY_PRIORITY, 0); // thời gian thực
            // tốc độ vận hành: mặc định không đặt (trên MTK, đặt KEY_OPERATING_RATE làm trễ mã hoá tăng gấp đôi). "opRate": 0 = fps, >0 = giá trị đó
            int opRate = cfg.optInt("opRate", -1);
            if (opRate >= 0) f.setInteger(MediaFormat.KEY_OPERATING_RATE, opRate > 0 ? opRate : fps);
            f.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709);
            f.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED);
            f.setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO);
            if (Build.VERSION.SDK_INT >= 29) {
                f.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0);
                if (fps < refresh - 1) f.setFloat(MediaFormat.KEY_MAX_FPS_TO_ENCODER, fps);
            }
            // tuỳ chọn thêm (có thể bị encoder từ chối -> thử lại không có)
            if (Build.VERSION.SDK_INT >= 30 && cfg.optInt("latency", 1) > 0) f.setInteger(MediaFormat.KEY_LATENCY, cfg.optInt("latency", 1));
            // tham số riêng của hãng do PC truyền (kiểm thử), vd. {"vendor":{"vendor.xxx.low-latency.enable":1}}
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
                Log.w(TAG, "configure với tuỳ chọn mở rộng lỗi, thử lại cơ bản: " + e);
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

            if (vd == null) {
                vd = projection.createVirtualDisplay("UsbDisplay", w, h, m.densityDpi,
                        DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, surface, null, handler);
            } else {
                vd.resize(w, h, m.densityDpi);
                vd.setSurface(surface);
            }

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
            if (pps != null) { org.json.JSONArray pa = new org.json.JSONArray(); for (Object pp : pps) pa.put(String.valueOf(pp)); o.put("perf", pa); }
            if (Build.VERSION.SDK_INT >= 31) {
                try {
                    org.json.JSONArray vp = new org.json.JSONArray();
                    for (String s : enc.getSupportedVendorParameters()) vp.put(s);
                    o.put("vendorParams", vp);
                } catch (Exception ignored) {
                }
            }
            o.put("format", String.valueOf(enc.getInputFormat()));
            snd.sendJson(o);

            active = true;
            outThread = new Thread(this::outputLoop, "mirror-enc");
            outThread.setPriority(Thread.MAX_PRIORITY);
            outThread.start();
            setAudio(cfg.optBoolean("audio", true));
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
                            // PC đọc không kịp: bỏ khung cho tới khi hàng đợi vơi rồi xin keyframe để giải mã lại sạch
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

        @SuppressLint("MissingPermission")
        synchronized void setAudio(boolean on) {
            if (on == audioOn) return;
            audioOn = on;
            if (!on) {
                stopAudio();
                sendAudioState("off", null);
                return;
            }
            if (Build.VERSION.SDK_INT < 29) {
                sendAudioState("unsupported", "Truyền âm thanh cần Android 10 trở lên");
                return;
            }
            if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                sendAudioState("denied", "Chưa có quyền ghi âm (cần để thu âm thanh hệ thống)");
                return;
            }
            try {
                AudioPlaybackCaptureConfiguration c = new AudioPlaybackCaptureConfiguration.Builder(projection)
                        .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                        .addMatchingUsage(AudioAttributes.USAGE_GAME)
                        .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
                        .build();
                AudioFormat fmt = new AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(AUDIO_RATE)
                        .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
                        .build();
                int min = AudioRecord.getMinBufferSize(AUDIO_RATE, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT);
                AudioRecord r = new AudioRecord.Builder()
                        .setAudioFormat(fmt)
                        .setBufferSizeInBytes(Math.max(min, AUDIO_RATE * 4 / 20))
                        .setAudioPlaybackCaptureConfig(c)
                        .build();
                r.startRecording();
                rec = r;
                audioThread = new Thread(() -> audioLoop(r), "mirror-audio");
                audioThread.start();
                sendAudioState("on", null);
            } catch (Exception e) {
                Log.e(TAG, "audio", e);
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
                try {
                    r.stop();
                } catch (Exception ignored) {
                }
                Thread t = audioThread;
                if (t != null) try {
                    t.join(500);
                } catch (InterruptedException ignored) {
                }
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
            // tách surface khỏi màn hình ảo trước khi giải phóng bộ mã hoá
            if (vd != null) try {
                vd.setSurface(null);
            } catch (Exception ignored) {
            }
            Thread t = outThread;
            if (t != null) try {
                t.join(1000);
            } catch (InterruptedException ignored) {
            }
            if (enc != null) {
                try {
                    enc.stop();
                } catch (Exception ignored) {
                }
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
