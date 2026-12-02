package com.usbdisplay;

import android.media.MediaCodec;
import android.media.MediaFormat;
import android.os.Build;
import android.os.Process;
import android.util.Log;
import android.view.Surface;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.IOException;
import java.nio.ByteBuffer;

/**
 * Giải mã phần cứng độ trễ thấp, render thẳng lên Surface.
 *
 * - Bật mọi cờ low-latency đã biết (chuẩn Android 11+ và của các hãng chip).
 * - Luồng output riêng; nếu có nhiều frame đã giải mã đang chờ thì bỏ frame cũ,
 *   chỉ hiển thị frame mới nhất (không bao giờ tích luỹ độ trễ).
 */
final class VideoDecoder {
    private static final String TAG = "UsbDisplay";

    interface Callback {
        void onFirstFrame();

        void onDecoderError(String msg);
    }

    private final Object lock = new Object();
    private final MediaCodec codec;
    private final Callback cb;
    private final Thread outThread;
    private volatile boolean running = true;
    final String codecName;

    // thống kê
    private static final int RING = 512;
    private final long[] ringPts = new long[RING];
    private final long[] ringT = new long[RING];
    private int ringPos;
    private int rendered, dropped, latCount;
    private long latSumNs, latMaxNs;
    // nhịp hiển thị: khoảng cách giữa 2 frame được render (giật = khoảng > 2 nhịp nhưng < 250 ms, tức không phải màn hình đứng yên)
    private long lastRenderNs, gapMaxNs;
    private int hitches;
    private long frameNs = 16_666_667;
    private final long[] jit = new long[1024];
    private int jitN;
    private long jitBase = Long.MAX_VALUE; // mức trễ thấp nhất gần đây (cập nhật chậm để theo trôi đồng hồ)
    private boolean firstFrame = true;

    final String configNote;

    /**
     * opRate: 0 = mặc định (Short.MAX_VALUE: buộc decoder chạy xung nhịp tối đa – đo trên Dimensity 8300
     * giảm thời gian giải mã 2560x1440 từ ~14 ms xuống ~8 ms), -1 = không đặt, >0 = giá trị cụ thể.
     */
    VideoDecoder(String mime, int width, int height, float fps, int opRate, Surface surface, Callback cb) throws IOException {
        this.cb = cb;
        if (fps > 0) frameNs = (long) (1e9 / fps);
        String name = DeviceInfo.bestDecoder(mime, width, height, fps);
        // Lần lượt: đầy đủ cờ + operating rate tối đa -> đầy đủ cờ + operating rate = fps -> cấu hình tối thiểu
        int first = opRate == 0 ? Short.MAX_VALUE : opRate;
        int[] rates = {first, Math.round(fps), -2};
        MediaCodec c = null;
        Exception last = null;
        String note = "?";
        for (int i = 0; i < rates.length && c == null; i++) {
            if (i == 1 && first == Math.round(fps)) continue;
            boolean full = rates[i] != -2;
            MediaCodec tmp = name != null ? MediaCodec.createByCodecName(name) : MediaCodec.createDecoderByType(mime);
            try {
                tmp.configure(buildFormat(mime, width, height, fps, rates[i], tmp.getName(), full), surface, null, 0);
                note = full ? "full op=" + rates[i] : "minimal";
                c = tmp;
            } catch (Exception e) {
                last = e;
                tmp.release();
            }
        }
        if (c == null) throw new IOException("Không cấu hình được decoder: " + last);
        codec = c;
        codecName = codec.getName();
        configNote = note;
        codec.start();

        if (Build.VERSION.SDK_INT >= 30) {
            try {
                surface.setFrameRate(fps, Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE);
            } catch (Exception ignored) {
            }
        }

        outThread = new Thread(this::outputLoop, "decoder-out");
        outThread.start();
        Log.i(TAG, "decoder " + codecName + " " + width + "x" + height + "@" + fps);
    }

    private static MediaFormat buildFormat(String mime, int w, int h, float fps, int opRate, String name, boolean full) {
        MediaFormat f = MediaFormat.createVideoFormat(mime, w, h);
        f.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, Math.max(w * h * 2, 2 * 1024 * 1024));
        if (!full) return f;
        f.setInteger(MediaFormat.KEY_PRIORITY, 0); // realtime
        if (opRate > 0) f.setInteger(MediaFormat.KEY_OPERATING_RATE, opRate);
        if (Build.VERSION.SDK_INT >= 30) f.setInteger(MediaFormat.KEY_LOW_LATENCY, 1);
        String n = name.toLowerCase();
        f.setInteger("vendor.low-latency.enable", 1);
        if (n.contains("qcom") || n.contains("qti")) {
            f.setInteger("vendor.qti-ext-dec-picture-order.enable", 1);
            f.setInteger("vendor.qti-ext-dec-low-latency.enable", 1);
        } else if (n.contains("exynos")) {
            f.setInteger("vendor.rtc-ext-dec-low-latency.enable", 1);
        } else if (n.contains("hisi")) {
            f.setInteger("vendor.hisi-ext-low-latency-video-dec.video-scene-for-low-latency-req", 1);
            f.setInteger("vendor.hisi-ext-low-latency-video-dec.video-scene-for-low-latency-rdy", -1);
        } else if (n.contains("amlogic")) {
            f.setInteger("vdec-lowlatency", 1);
        }
        return f;
    }

    /** Gọi từ luồng mạng. */
    void feed(byte[] data, int off, int len, long ptsUs, int flags) {
        synchronized (lock) {
            if (!running) return;
            try {
                int idx;
                while ((idx = codec.dequeueInputBuffer(5000)) < 0) {
                    if (!running) return;
                }
                ByteBuffer ib = codec.getInputBuffer(idx);
                if (ib == null || ib.capacity() < len) {
                    codec.queueInputBuffer(idx, 0, 0, ptsUs, 0);
                    Log.w(TAG, "input buffer quá nhỏ: " + len);
                    return;
                }
                ib.clear();
                ib.put(data, off, len);
                int f = 0;
                if ((flags & Protocol.FLAG_CONFIG) != 0) {
                    f = MediaCodec.BUFFER_FLAG_CODEC_CONFIG;
                } else {
                    if ((flags & Protocol.FLAG_KEY) != 0) f = MediaCodec.BUFFER_FLAG_KEY_FRAME;
                    synchronized (ringPts) {
                        ringPts[ringPos] = ptsUs;
                        ringT[ringPos] = System.nanoTime();
                        ringPos = (ringPos + 1) % RING;
                    }
                }
                codec.queueInputBuffer(idx, 0, len, ptsUs, f);
            } catch (Exception e) {
                if (running) cb.onDecoderError("input: " + e);
            }
        }
    }

    private void outputLoop() {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_DISPLAY);
        MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
        try {
            while (running) {
                int idx = codec.dequeueOutputBuffer(info, 10000);
                if (idx < 0) continue;
                long pts = info.presentationTimeUs;
                // Bỏ qua các frame cũ hơn nếu decoder đã có frame mới hơn
                for (; ; ) {
                    int next = codec.dequeueOutputBuffer(info, 0);
                    if (next >= 0) {
                        codec.releaseOutputBuffer(idx, false);
                        synchronized (ringPts) {
                            dropped++;
                        }
                        idx = next;
                        pts = info.presentationTimeUs;
                    } else if (next == MediaCodec.INFO_TRY_AGAIN_LATER) {
                        break;
                    }
                }
                codec.releaseOutputBuffer(idx, true);
                long now = System.nanoTime();
                synchronized (ringPts) {
                    rendered++;
                    if (lastRenderNs != 0) {
                        long g = now - lastRenderNs;
                        if (g < 250_000_000L) {
                            if (g > gapMaxNs) gapMaxNs = g;
                            if (g > frameNs * 2) hitches++;
                        }
                    }
                    lastRenderNs = now;
                    // lệch nhịp phía tablet: (lúc hiển thị − lúc nhận gói) so với frame nhanh nhất trong cửa sổ.
                    // (PTS của ddagrab bị lượng tử 1/288 s và dao động 7–21 ms nên không dùng làm mốc.)
                    for (int i = 0; i < RING; i++) {
                        if (ringPts[i] == pts && ringT[i] != 0) {
                            long d = now - ringT[i];
                            if (jitN < jit.length) jit[jitN++] = d;
                            latSumNs += d;
                            latCount++;
                            if (d > latMaxNs) latMaxNs = d;
                            ringT[i] = 0;
                            break;
                        }
                    }
                }
                if (firstFrame) {
                    firstFrame = false;
                    cb.onFirstFrame();
                }
            }
        } catch (Exception e) {
            if (running) cb.onDecoderError("output: " + e);
        }
    }

    /** Thống kê từ lần gọi trước; reset bộ đếm. */
    JSONObject takeStats(double seconds) throws JSONException {
        JSONObject o = new JSONObject();
        synchronized (ringPts) {
            o.put("type", "stats");
            o.put("fps", rendered / seconds);
            o.put("dropped", dropped);
            o.put("decodeMs", latCount > 0 ? latSumNs / 1e6 / latCount : 0);
            o.put("decodeMaxMs", latMaxNs / 1e6);
            o.put("decoder", codecName + " [" + configNote + "]");
            if (jitN > 0) {
                long mn = Long.MAX_VALUE;
                for (int i = 0; i < jitN; i++) mn = Math.min(mn, jit[i]);
                jitBase = mn; // mức nền = frame nhanh nhất trong cửa sổ 1 giây (miễn nhiễm trôi đồng hồ giữa 2 máy)
                long[] dev = new long[jitN];
                int late = 0;
                for (int i = 0; i < jitN; i++) {
                    dev[i] = jit[i] - jitBase;
                    if (dev[i] > frameNs) late++;
                }
                java.util.Arrays.sort(dev);
                o.put("jitterP95Ms", dev[Math.max(0, (int) (jitN * 0.95) - 1)] / 1e6);
                o.put("jitterMaxMs", dev[jitN - 1] / 1e6);
                o.put("lateFrames", late);
                jitN = 0;
            }
            o.put("frameGapMaxMs", gapMaxNs / 1e6);
            o.put("hitches", hitches);
            rendered = dropped = latCount = hitches = 0;
            latSumNs = latMaxNs = gapMaxNs = 0;
        }
        return o;
    }

    void release() {
        running = false;
        try {
            outThread.join(500);
        } catch (InterruptedException ignored) {
        }
        synchronized (lock) {
            try {
                codec.stop();
            } catch (Exception ignored) {
            }
            try {
                codec.release();
            } catch (Exception ignored) {
            }
        }
    }
}
