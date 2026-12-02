package com.usbdisplay;

import android.annotation.SuppressLint;
import android.media.AudioFormat;
import android.media.AudioRecord;
import android.media.MediaRecorder;
import android.os.Build;
import android.os.Process;
import android.os.SystemClock;
import android.util.Log;

import org.json.JSONObject;

/**
 * Thu micro của tablet -> PCM 16-bit mono 48 kHz, chia gói 10 ms gửi về PC.
 * source: "voice" (khử vọng + lọc ồn), "raw" (micro gốc), "tone" (sóng sin 1 kHz tổng hợp – để kiểm thử).
 */
final class MicCapture extends Thread {
    interface Sink {
        void onMicData(byte[] pcm, int len);

        void onMicError(String msg);
    }

    static final int RATE = 48000;
    private static final int CHUNK = RATE / 100; // 10 ms

    private final String source;
    private final Sink sink;
    private volatile boolean running = true;
    private AudioRecord rec;

    // thống kê (đọc từ luồng stream-server)
    private volatile int packets, peak;

    MicCapture(String source, Sink sink) {
        super("mic");
        this.source = source == null ? "voice" : source;
        this.sink = sink;
    }

    String source() {
        return source;
    }

    void release() {
        running = false;
        interrupt();
        try {
            join(800);
        } catch (InterruptedException ignored) {
        }
    }

    /** Thêm thống kê 1 giây vào gói stats rồi đặt lại bộ đếm. */
    void putStats(JSONObject st) throws Exception {
        int p = peak;
        st.put("micPkts", packets);
        st.put("micLevel", p <= 0 ? -120.0 : 20 * Math.log10(p / 32768.0));
        st.put("micSource", source);
        // độ trễ trong tablet: từ lúc phần cứng thu mẫu cuối của gói tới lúc app đọc được (AudioRecord.getTimestamp)
        if (lagN > 0) {
            st.put("micLagMs", lagSum / 1e6 / lagN);
            st.put("micLagMaxMs", lagMax / 1e6);
        }
        st.put("micReadGapMaxMs", gapMax / 1e6);
        synchronized (onsetLock) {
            if (onsets.length() > 0) {
                st.put("micOnsets", onsets);
                onsets = new org.json.JSONArray();
            }
        }
        packets = 0;
        peak = 0;
        lagSum = lagMax = gapMax = 0;
        lagN = 0;
    }

    private final Object onsetLock = new Object();
    private org.json.JSONArray onsets = new org.json.JSONArray();
    private volatile long lagSum, lagMax, gapMax;
    private volatile int lagN;
    private long lastRead;

    private void noteRead() {
        long now = System.nanoTime();
        if (lastRead != 0 && now - lastRead > gapMax) gapMax = now - lastRead;
        lastRead = now;
    }

    @SuppressLint("MissingPermission")
    @Override
    public void run() {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO);
        byte[] buf = new byte[CHUNK * 2];
        try {
            if ("tone".equals(source) || "pulse".equals(source)) {
                runTone(buf, "pulse".equals(source));
                return;
            }
            int src = "raw".equals(source) ? MediaRecorder.AudioSource.MIC : MediaRecorder.AudioSource.VOICE_COMMUNICATION;
            int min = AudioRecord.getMinBufferSize(RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT);
            rec = new AudioRecord(src, RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT,
                    Math.max(min, RATE / 10 * 2));
            if (rec.getState() != AudioRecord.STATE_INITIALIZED) throw new IllegalStateException("không mở được micro");
            rec.startRecording();
            android.media.AudioTimestamp ts = new android.media.AudioTimestamp();
            long frames = 0;
            while (running) {
                int n = rec.read(buf, 0, buf.length);
                if (n < 0) throw new IllegalStateException("đọc micro lỗi " + n);
                noteRead();
                frames += n / 2;
                if (Build.VERSION.SDK_INT >= 24 && rec.getTimestamp(ts, android.media.AudioTimestamp.TIMEBASE_MONOTONIC) == AudioRecord.SUCCESS) {
                    long lastFrameNs = ts.nanoTime + (frames - ts.framePosition) * 1_000_000_000L / RATE;
                    long lag = System.nanoTime() - lastFrameNs;
                    if (lag >= 0 && lag < 2_000_000_000L) {
                        lagSum += lag;
                        lagN++;
                        if (lag > lagMax) lagMax = lag;
                    }
                }
                if (n > 0) deliver(buf, n);
            }
        } catch (Exception e) {
            if (running) {
                Log.e("UsbDisplay", "mic", e);
                sink.onMicError(e.getMessage() == null ? e.toString() : e.getMessage());
            }
        } finally {
            if (rec != null) {
                try {
                    rec.stop();
                } catch (Exception ignored) {
                }
                rec.release();
                rec = null;
            }
        }
    }

    /** Sóng 1 kHz liên tục, hoặc (pulse) 50 ms sóng / 450 ms im lặng – để đo độ trễ đầu-cuối. */
    private void runTone(byte[] buf, boolean pulse) throws InterruptedException {
        long t0 = SystemClock.elapsedRealtimeNanos(), sent = 0;
        double ph = 0, dph = 2 * Math.PI * 1000 / RATE;
        while (running) {
            // nhịp thời gian thực như micro thật
            long due = t0 + (sent + CHUNK) * 1_000_000_000L / RATE;
            long wait = due - SystemClock.elapsedRealtimeNanos();
            if (wait > 0) Thread.sleep(wait / 1_000_000, (int) (wait % 1_000_000));
            noteRead();
            if (pulse && (sent % (RATE / 2)) == 0) synchronized (onsetLock) {
                onsets.put(System.nanoTime()); // thời điểm gói chứa đầu xung được gửi đi
            }
            for (int i = 0; i < CHUNK; i++) {
                boolean on = !pulse || ((sent + i) % (RATE / 2)) < RATE / 20;
                short v = on ? (short) Math.round(Math.sin(ph) * 16384) : 0; // -6 dBFS
                ph = on ? ph + dph : 0;
                buf[2 * i] = (byte) v;
                buf[2 * i + 1] = (byte) (v >> 8);
            }
            if (ph > 2 * Math.PI * 1000) ph %= 2 * Math.PI;
            sent += CHUNK;
            deliver(buf, buf.length);
        }
    }

    private void deliver(byte[] buf, int n) {
        int pk = peak;
        for (int i = 0; i + 1 < n; i += 2) {
            int v = (short) ((buf[i] & 0xff) | (buf[i + 1] << 8));
            if (v < 0) v = -v;
            if (v > pk) pk = v;
        }
        peak = pk;
        packets++;
        sink.onMicData(buf, n);
    }
}
