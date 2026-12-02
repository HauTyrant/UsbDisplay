package com.usbdisplay;

import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.net.LocalSocketAddress;
import android.os.SystemClock;
import android.util.Log;
import android.view.Display;
import android.view.Surface;

import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;

/**
 * Server Unix-socket (abstract namespace "usbdisplay").
 * PC truy cập qua: adb forward tcp:27183 localabstract:usbdisplay
 * Không cần quyền INTERNET và không mở cổng TCP nào trên thiết bị.
 */
final class StreamServer extends Thread implements VideoDecoder.Callback {
    private static final String TAG = "UsbDisplay";

    interface Listener {
        void onClientConnected();

        void onStreamConfig(int width, int height, float fps, boolean showStats);

        void onFirstFrame();

        void onStats(String text);

        void onClientDisconnected(String reason);

        /** Micro bật/tắt – hiện chỉ báo quyền riêng tư trên màn hình. */
        void onMicActive(boolean on);

        boolean hasMicPermission();

        /** Xin quyền micro (tablet hiện hộp thoại); kết quả báo lại qua onMicPermissionResult. */
        void requestMicPermission();
    }

    // ---------------- micro ----------------
    private final Object micLock = new Object();
    private MicCapture mic;
    private String micWanted; // nguồn PC yêu cầu (null = tắt)

    private void sendMicState(String state, String msg) {
        Sender s = sender;
        if (s == null) return;
        try {
            JSONObject o = new JSONObject();
            o.put("type", "mic");
            o.put("state", state);
            o.put("rate", MicCapture.RATE);
            o.put("channels", 1);
            if (msg != null) o.put("message", msg);
            s.sendJson(o);
        } catch (Exception ignored) {
        }
    }

    private void handleMic(JSONObject o) {
        boolean on = o.optBoolean("enabled", false);
        synchronized (micLock) {
            micWanted = on ? o.optString("source", "voice") : null;
            if (mic != null && (!on || !mic.source().equals(micWanted))) {
                mic.release();
                mic = null;
                listener.onMicActive(false);
            }
            if (!on) {
                sendMicState("off", null);
                return;
            }
            if (mic != null) return;
            if (!"tone".equals(micWanted) && !"pulse".equals(micWanted) && !listener.hasMicPermission()) {
                sendMicState("denied", "chưa có quyền micro – hãy bấm Cho phép trên máy tính bảng");
                listener.requestMicPermission();
                return;
            }
            startMicLocked();
        }
    }

    private void startMicLocked() {
        final MicCapture[] self = new MicCapture[1];
        self[0] = new MicCapture(micWanted, new MicCapture.Sink() {
            @Override
            public void onMicData(byte[] pcm, int len) {
                Sender s = sender;
                if (s != null && connected) s.send(Protocol.D_MIC, pcm, len);
            }

            @Override
            public void onMicError(String msg) {
                synchronized (micLock) {
                    if (mic == self[0]) mic = null;
                }
                listener.onMicActive(false);
                sendMicState("error", msg);
            }
        });
        mic = self[0];
        mic.start();
        listener.onMicActive(true);
        sendMicState("on", null);
    }

    /** Gọi từ MainActivity sau khi người dùng trả lời hộp thoại quyền. */
    void onMicPermissionResult(boolean granted) {
        synchronized (micLock) {
            if (micWanted == null || mic != null || !connected) return;
            if (granted) startMicLocked();
            else sendMicState("denied", "người dùng đã từ chối quyền micro trên máy tính bảng");
        }
    }

    private void releaseMic() {
        synchronized (micLock) {
            micWanted = null;
            if (mic != null) {
                mic.release();
                mic = null;
                listener.onMicActive(false);
            }
        }
    }

    private final Listener listener;
    private final Display display;
    private final Display.Mode mode;

    private final Object surfaceLock = new Object();
    private Surface surface;

    private final Object decoderLock = new Object();
    private volatile VideoDecoder decoder;
    private volatile Sender sender;
    private volatile boolean running = true;
    private volatile boolean connected;
    private LocalServerSocket serverSocket;
    private boolean showStats;
    private long lastRestartRequest;
    private String lastCodec;
    private int lastW, lastH;
    private volatile boolean decoderFailed;
    private float lastFps;
    private AudioPlayer audio; // chỉ dùng trên luồng stream-server

    private void releaseAudio() {
        if (audio != null) {
            audio.release();
            audio = null;
        }
    }

    private void handleAudio(JSONObject o) {
        boolean on = o.optBoolean("enabled", true);
        int rate = o.optInt("rate", 48000);
        if (on && audio != null && audio.sampleRate() == rate) return;
        releaseAudio();
        if (!on) return;
        try {
            audio = new AudioPlayer(rate);
        } catch (Exception e) {
            Log.e(TAG, "không mở được AudioTrack", e);
        }
    }

    StreamServer(Display display, Display.Mode mode, Listener listener) {
        super("stream-server");
        this.display = display;
        this.mode = mode;
        this.listener = listener;
    }

    void setSurface(Surface s) {
        synchronized (surfaceLock) {
            surface = s;
            surfaceLock.notifyAll();
        }
        if (s == null) {
            releaseDecoder();
        } else if (connected && lastCodec != null) {
            // Surface mới (vd. quay lại app): cần keyframe mới -> yêu cầu PC khởi động lại encoder
            requestRestart("surface");
        }
    }

    private Surface waitSurface(long timeoutMs) throws InterruptedException {
        long end = SystemClock.uptimeMillis() + timeoutMs;
        synchronized (surfaceLock) {
            while (surface == null || !surface.isValid()) {
                long left = end - SystemClock.uptimeMillis();
                if (left <= 0) return null;
                surfaceLock.wait(left);
            }
            return surface;
        }
    }

    private void releaseDecoder() {
        synchronized (decoderLock) {
            VideoDecoder d = decoder;
            decoder = null;
            if (d != null) d.release();
        }
    }

    void sendInput(int type, byte[] payload, int len) {
        Sender s = sender;
        if (s != null && connected) s.send(type, payload, len);
    }

    private void requestRestart(String reason) {
        long now = SystemClock.uptimeMillis();
        if (now - lastRestartRequest < 1000) return;
        lastRestartRequest = now;
        Sender s = sender;
        if (s == null) return;
        try {
            JSONObject o = new JSONObject();
            o.put("type", "restart");
            o.put("reason", reason);
            s.sendJson(o);
        } catch (Exception ignored) {
        }
    }

    void shutdown() {
        running = false;
        try {
            // đánh thức accept()
            LocalSocket s = new LocalSocket();
            s.connect(new LocalSocketAddress(Protocol.SOCKET_NAME));
            s.close();
        } catch (IOException ignored) {
        }
        try {
            if (serverSocket != null) serverSocket.close();
        } catch (IOException ignored) {
        }
    }

    @Override
    public void run() {
        try {
            serverSocket = new LocalServerSocket(Protocol.SOCKET_NAME);
        } catch (IOException e) {
            listener.onClientDisconnected("Không mở được socket: " + e.getMessage());
            return;
        }
        while (running) {
            LocalSocket s = null;
            String reason = "Mất kết nối";
            try {
                s = serverSocket.accept();
                if (!running) break;
                handle(s);
            } catch (Exception e) {
                reason = "Mất kết nối: " + e.getMessage();
                Log.i(TAG, "session end", e);
            } finally {
                connected = false;
                Sender snd = sender;
                sender = null;
                if (snd != null) snd.close();
                releaseDecoder();
                releaseAudio();
                releaseMic();
                lastCodec = null;
                if (s != null) try {
                    s.close();
                } catch (IOException ignored) {
                }
                if (running) listener.onClientDisconnected(reason);
            }
        }
    }

    private void handle(LocalSocket s) throws Exception {
        s.setReceiveBufferSize(4 * 1024 * 1024);
        DataInputStream in = new DataInputStream(new BufferedInputStream(s.getInputStream(), 1 << 20));
        Sender snd = new Sender(s.getOutputStream());
        snd.start();
        sender = snd;
        connected = true;
        snd.sendJson(DeviceInfo.hello(display, mode));
        listener.onClientConnected();

        byte[] buf = new byte[1 << 20];
        long bytes = 0;
        long statsT = SystemClock.elapsedRealtime();

        while (running) {
            int type = in.readUnsignedByte();
            int len = in.readInt();
            if (len < 0 || len > 128 * 1024 * 1024) throw new IOException("gói không hợp lệ: " + len);
            if (buf.length < len) buf = new byte[Math.max(len, buf.length * 2)];
            in.readFully(buf, 0, len);
            bytes += len + 5;

            switch (type) {
                case Protocol.T_VIDEO: {
                    if (len < 9) break;
                    VideoDecoder d = decoder;
                    if (d != null) d.feed(buf, 9, len - 9, Protocol.readLong(buf, 0), buf[8]);
                    break;
                }
                case Protocol.T_AUDIO:
                    if (audio != null) audio.feed(buf, 0, len);
                    break;
                case Protocol.T_PING: {
                    // trả lại payload + đồng hồ tablet (ns, monotonic) -> PC ước lượng lệch đồng hồ để đo trễ truyền
                    byte[] pong = new byte[len + 8];
                    System.arraycopy(buf, 0, pong, 0, len);
                    long now = System.nanoTime();
                    for (int i = 0; i < 8; i++) pong[len + i] = (byte) (now >>> (56 - 8 * i));
                    snd.send(Protocol.D_PONG, pong, pong.length);
                    break;
                }
                case Protocol.T_JSON:
                    handleJson(new JSONObject(new String(buf, 0, len, StandardCharsets.UTF_8)));
                    break;
                default:
                    break;
            }

            long now = SystemClock.elapsedRealtime();
            if (now - statsT >= 1000) {
                double sec = (now - statsT) / 1000.0;
                VideoDecoder d = decoder;
                if (d != null) {
                    JSONObject st = d.takeStats(sec);
                    st.put("mbps", bytes * 8 / 1e6 / sec);
                    if (audio != null) audio.putStats(st);
                    MicCapture m = mic;
                    if (m != null) m.putStats(st);
                    snd.sendJson(st);
                    if (showStats) {
                        listener.onStats(String.format(java.util.Locale.US,
                                "%s  %.0f fps  %.1f Mbps  decode %.1f ms (max %.1f)  drop %d",
                                lastCodec, st.getDouble("fps"), st.getDouble("mbps"),
                                st.getDouble("decodeMs"), st.getDouble("decodeMaxMs"), st.getInt("dropped"))
                                + (audio != null ? audio.shortStats(st) : ""));
                    }
                }
                bytes = 0;
                statsT = now;
            }
        }
    }

    private void handleJson(JSONObject o) throws Exception {
        String t = o.optString("type");
        if ("audio".equals(t)) {
            handleAudio(o);
            return;
        }
        if ("mic".equals(t)) {
            handleMic(o);
            return;
        }
        if (!"config".equals(t)) return;
        String codec = o.getString("codec");
        int w = o.getInt("width"), h = o.getInt("height");
        float fps = (float) o.optDouble("fps", 60);
        showStats = o.optBoolean("showStats", false);
        String mime = "hevc".equals(codec) ? "video/hevc" : "video/avc";

        // PC khởi động lại encoder (vd. DXGI ACCESS_LOST) với cùng thông số: giữ decoder đang chạy,
        // VPS/SPS/PPS + IDR mới sẽ được nạp thẳng vào -> không phải tạo lại decoder, hình gần như không bị đứng.
        if (decoder != null && !decoderFailed && codec.equals(lastCodec) && w == lastW && h == lastH) {
            listener.onStreamConfig(w, h, fps, showStats);
            return;
        }
        decoderFailed = false;
        releaseDecoder();
        listener.onStreamConfig(w, h, fps, showStats);
        Surface surf = waitSurface(5000);
        if (surf == null) {
            Log.w(TAG, "không có surface");
            return;
        }
        synchronized (decoderLock) {
            decoder = new VideoDecoder(mime, w, h, fps, o.optInt("operatingRate", 0), surf, this);
        }
        lastCodec = codec;
        lastW = w;
        lastH = h;
        lastFps = fps;
    }

    @Override
    public void onFirstFrame() {
        listener.onFirstFrame();
    }

    @Override
    public void onDecoderError(String msg) {
        Log.e(TAG, "decoder error: " + msg);
        decoderFailed = true; // lần config tới sẽ tạo decoder mới
        requestRestart("decoder: " + msg);
    }
}
