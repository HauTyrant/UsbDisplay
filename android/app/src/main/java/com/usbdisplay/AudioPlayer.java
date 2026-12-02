package com.usbdisplay;

import android.media.AudioAttributes;
import android.media.AudioDeviceInfo;
import android.media.AudioFormat;
import android.media.AudioTrack;
import android.os.Build;
import android.os.SystemClock;
import android.util.Log;

import org.json.JSONObject;

/**
 * Phát PCM 16-bit stereo nhận từ PC với bộ đệm chống jitter TỰ THÍCH NGHI.
 *
 * - Loa trong / tai nghe dây: Android dùng đường "fast" (mixer ~5 ms) -> đệm mục tiêu ~25 ms.
 * - Bluetooth (A2DP / LE Audio), USB, HDMI…: bộ mã hoá lấy dữ liệu theo từng mảng lớn, không đều
 *   (20–60 ms) -> đệm mục tiêu lớn hơn (~90 ms, tăng tới 300 ms nếu vẫn bị cạn).
 * - Mỗi lần bị cạn (underrun) -> tăng đệm mục tiêu; ổn định lâu -> giảm dần về mức tối thiểu của đường ra.
 * - Đệm thực tế dư quá nhiều (đồng hồ PC nhanh hơn, sau khi khựng…) -> cắt bớt bằng crossfade ngắn (không lách tách).
 * - Ghi không chặn (WRITE_NON_BLOCKING) trên luồng nhận -> không ảnh hưởng video.
 */
final class AudioPlayer {
    private static final String TAG = "UsbDisplay";
    private static final int CAPACITY_MS = 700;   // dung lượng AudioTrack (không phải độ trễ – độ trễ do đệm mục tiêu quyết định)
    private static final int FADE = 96;           // 2 ms crossfade khi cắt

    private final int rate;
    private AudioTrack track;
    private boolean trackLowLatency;
    private volatile boolean rebuild;
    private long written;          // tổng frame đã ghi
    private boolean playing;
    private int lastUnderruns;

    // đệm thích nghi (ms)
    private volatile boolean slowRoute;   // Bluetooth/USB/HDMI…
    private volatile String routeName = "?";
    private int minTargetMs, targetMs;
    private long lastUnderrunAt, lastRelaxAt;
    private boolean reprime;

    // cắt phần dư
    private long windowStart, windowMin = Long.MAX_VALUE;
    private long trimFrames;
    private byte[] tmp = new byte[0];

    // thống kê
    private double queuedSumMs;
    private int queuedN, drops, underruns, trims;

    AudioPlayer(int rate) {
        this.rate = rate;
        track = createTrack(true);
        updateRoute(null);   // nếu đang ra Bluetooth -> lần feed đầu sẽ tạo lại track chế độ thường
    }

    /**
     * lowLatency = true: đường "fast" (loa trong / tai nghe dây) – Android cho bộ đệm nhỏ, mixer 5 ms.
     * Với Bluetooth Android từ chối chế độ này VÀ thu bộ đệm còn ~46 ms -> không đủ chống jitter của A2DP,
     * nên khi ra Bluetooth/USB/HDMI dùng chế độ thường để có bộ đệm lớn (độ trễ vẫn do đệm mục tiêu quyết định).
     */
    private AudioTrack createTrack(boolean lowLatency) {
        int ch = AudioFormat.CHANNEL_OUT_STEREO, enc = AudioFormat.ENCODING_PCM_16BIT;
        int min = AudioTrack.getMinBufferSize(rate, ch, enc);
        int cap = Math.max(min, rate * 4 * CAPACITY_MS / 1000);
        AudioTrack.Builder b = new AudioTrack.Builder()
                .setAudioAttributes(new AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                        .build())
                .setAudioFormat(new AudioFormat.Builder()
                        .setSampleRate(rate).setEncoding(enc).setChannelMask(ch).build())
                .setTransferMode(AudioTrack.MODE_STREAM)
                .setBufferSizeInBytes(cap);
        if (Build.VERSION.SDK_INT >= 26)
            b.setPerformanceMode(lowLatency ? AudioTrack.PERFORMANCE_MODE_LOW_LATENCY : AudioTrack.PERFORMANCE_MODE_NONE);
        AudioTrack t = b.build();
        try {
            int want = Math.min(rate * CAPACITY_MS / 1000, t.getBufferCapacityInFrames());
            if (t.getBufferSizeInFrames() < want) t.setBufferSizeInFrames(want);
        } catch (Exception ignored) {
        }
        t.addOnRoutingChangedListener((android.media.AudioRouting.OnRoutingChangedListener) r -> {
            if (r == track) updateRoute(r.getRoutedDevice());
        }, null);
        trackLowLatency = lowLatency;
        Log.i(TAG, "audio " + rate + " Hz, " + (lowLatency ? "low-latency" : "normal") + " track, buffer "
                + t.getBufferSizeInFrames() + "/" + t.getBufferCapacityInFrames() + " frames"
                + (Build.VERSION.SDK_INT >= 26 ? ", perf " + t.getPerformanceMode() : ""));
        return t;
    }

    private void rebuildTrack(boolean lowLatency) {
        AudioTrack old = track;
        track = createTrack(lowLatency);
        try {
            old.pause();
            old.flush();
        } catch (Exception ignored) {
        }
        old.release();
        written = 0;
        playing = false;
        lastUnderruns = 0;
        trimFrames = 0;
        windowStart = 0;
    }

    /** Đệm mục tiêu tính bằng frame, không vượt quá 60% dung lượng thực của track. */
    private long targetFrames() {
        return Math.min(ms2f(targetMs), track.getBufferSizeInFrames() * 6L / 10);
    }

    private void updateRoute(AudioDeviceInfo dev) {
        if (dev == null) dev = track.getRoutedDevice();
        int type = dev != null ? dev.getType() : AudioDeviceInfo.TYPE_BUILTIN_SPEAKER;
        boolean slow;
        switch (type) {
            case AudioDeviceInfo.TYPE_BUILTIN_SPEAKER:
            case AudioDeviceInfo.TYPE_BUILTIN_EARPIECE:
            case AudioDeviceInfo.TYPE_WIRED_HEADPHONES:
            case AudioDeviceInfo.TYPE_WIRED_HEADSET:
            case AudioDeviceInfo.TYPE_LINE_ANALOG:
                slow = false;
                break;
            default: // Bluetooth A2DP/SCO/LE Audio, USB, HDMI, hearing aid…
                slow = true;
        }
        String name = dev != null ? dev.getProductName() + " (type " + type + ")" : "speaker";
        boolean changed = slow != slowRoute || minTargetMs == 0;
        slowRoute = slow;
        routeName = name;
        if (changed) {
            synchronized (this) {
                minTargetMs = slow ? 90 : 25;
                targetMs = Math.max(targetMs, minTargetMs);
                if (!slow) targetMs = minTargetMs;
                reprime = true; // chuyển loa <-> Bluetooth: mồi lại đệm theo mục tiêu mới
                if (slow == trackLowLatency) rebuild = true; // cần đổi loại track (fast <-> thường)
            }
            Log.i(TAG, "audio route: " + name + " -> đệm mục tiêu " + targetMs + " ms");
        }
    }

    int sampleRate() {
        return rate;
    }

    private long queued() {
        long head = track.getPlaybackHeadPosition() & 0xFFFFFFFFL;
        return Math.max(0, written - head);
    }

    private long ms2f(int ms) {
        return (long) rate * ms / 1000;
    }

    synchronized void feed(byte[] buf, int off, int len) {
        len &= ~3;
        if (len <= 0) return;
        long now = SystemClock.uptimeMillis();

        if (rebuild) {
            rebuild = false;
            rebuildTrack(!slowRoute);
        }
        if (reprime) {
            reprime = false;
            trimFrames = 0;
            if (playing && queued() < targetFrames() / 2) {
                track.pause();
                playing = false;
            }
        }

        if (playing) {
            int u = track.getUnderrunCount();
            if (u != lastUnderruns) {
                underruns += u - lastUnderruns;
                lastUnderruns = u;
                // Bị cạn: tăng đệm mục tiêu (tối đa 300 ms) và mồi lại trước khi phát tiếp
                targetMs = Math.min(300, targetMs + (slowRoute ? 30 : 10));
                lastUnderrunAt = now;
                if (queued() < targetFrames() / 2) {
                    track.pause();
                    playing = false;
                }
                trimFrames = 0;
            } else if (now - lastUnderrunAt > 15000 && now - lastRelaxAt > 15000 && targetMs > minTargetMs) {
                // ổn định 15 s -> giảm dần độ trễ
                targetMs = Math.max(minTargetMs, targetMs - 10);
                lastRelaxAt = now;
            }
        }

        // Cắt phần dư bằng crossfade (bỏ "skip" frame đầu gói, trộn mượt FADE frame)
        if (trimFrames > 0) {
            int frames = len / 4;
            int skip = (int) Math.min(trimFrames, frames - FADE - 1);
            if (skip > 0) {
                if (tmp.length < len) tmp = new byte[len];
                int outFrames = frames - skip;
                for (int j = 0; j < outFrames; j++) {
                    for (int c = 0; c < 2; c++) {
                        int s;
                        int bi = off + ((skip + j) * 2 + c) * 2;
                        int b = (short) ((buf[bi] & 0xff) | (buf[bi + 1] << 8));
                        if (j < FADE) {
                            int ai = off + (j * 2 + c) * 2;
                            int a = (short) ((buf[ai] & 0xff) | (buf[ai + 1] << 8));
                            s = (a * (FADE - j) + b * j) / FADE;
                        } else s = b;
                        int oi = (j * 2 + c) * 2;
                        tmp[oi] = (byte) s;
                        tmp[oi + 1] = (byte) (s >> 8);
                    }
                }
                trimFrames -= skip;
                trims++;
                buf = tmp;
                off = 0;
                len = outFrames * 4;
            }
        }

        long target = targetFrames();
        long hardMax = Math.min(target * 2 + ms2f(60), track.getBufferSizeInFrames());
        long q = queued();
        if (q + len / 4 > hardMax) {   // dồn quá nhiều (hệ thống khựng lâu) -> bỏ gói
            drops++;
            return;
        }
        int n = track.write(buf, off, len, AudioTrack.WRITE_NON_BLOCKING);
        if (n > 0) written += n / 4;
        if (n < len) drops++;
        q = queued();
        queuedSumMs += q * 1000.0 / rate;
        queuedN++;

        if (!playing && q >= target) {
            if (Build.VERSION.SDK_INT >= 31) {
                try {
                    track.setStartThresholdInFrames((int) Math.max(1, Math.min(target, track.getBufferSizeInFrames())));
                } catch (Exception ignored) {
                }
            }
            track.play();
            playing = true;
            lastUnderruns = track.getUnderrunCount();
            windowStart = 0;
        }

        // Đo mức đệm thấp nhất trong cửa sổ; dư nhiều hơn mục tiêu -> lên lịch cắt
        if (playing) {
            if (windowStart == 0) {
                windowStart = now;
                windowMin = Long.MAX_VALUE;
            }
            windowMin = Math.min(windowMin, Math.max(0, q - Math.max(0, n / 4)));
            long winMs = slowRoute ? 1500 : 1000;
            if (now - windowStart >= winMs) {
                // mức thấp nhất mong muốn ~ 1/3 mục tiêu (phần còn lại là chỗ cho jitter)
                long keep = target / 3 + ms2f(5);
                if (windowMin > keep + ms2f(15) && now - lastUnderrunAt > 3000)
                    trimFrames = Math.min(windowMin - keep, ms2f(slowRoute ? 80 : 40));
                windowStart = now;
                windowMin = Long.MAX_VALUE;
            }
        }
    }

    synchronized void putStats(JSONObject o) throws Exception {
        long q = queued();
        o.put("audioMs", queuedN > 0 ? queuedSumMs / queuedN : q * 1000.0 / rate);
        o.put("audioTargetMs", targetMs);
        o.put("audioUnderruns", underruns);
        o.put("audioDrops", drops);
        o.put("audioTrims", trims);
        o.put("audioRoute", routeName);
        queuedSumMs = 0;
        queuedN = 0;
        underruns = 0;
        drops = 0;
        trims = 0;
    }

    String shortStats(JSONObject o) {
        return String.format(java.util.Locale.US, "  audio %.0f/%d ms%s", o.optDouble("audioMs", 0),
                o.optInt("audioTargetMs"), slowRoute ? " BT" : "");
    }

    void release() {
        try {
            track.pause();
            track.flush();
        } catch (Exception ignored) {
        }
        track.release();
    }
}
