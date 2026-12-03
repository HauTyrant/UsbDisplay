package com.usbdisplay;

import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.os.Build;
import android.util.DisplayMetrics;
import android.util.Range;
import android.view.Display;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/** Thông tin màn hình + khả năng giải mã gửi cho PC khi kết nối. */
final class DeviceInfo {
    private DeviceInfo() {}

    /** Chọn mode có nhiều điểm ảnh nhất, sau đó tần số quét cao nhất. */
    static Display.Mode pickBestMode(Display d) {
        Display.Mode best = d.getMode();
        for (Display.Mode m : d.getSupportedModes()) {
            long px = (long) m.getPhysicalWidth() * m.getPhysicalHeight();
            long bpx = (long) best.getPhysicalWidth() * best.getPhysicalHeight();
            if (px > bpx || (px == bpx && m.getRefreshRate() > best.getRefreshRate() + 0.01f)) best = m;
        }
        return best;
    }

    /**
     * Tần số quét thực sự đang dùng: mode hệ thống đang chạy sau khi app đã xin mode tốt nhất.
     * Nhiều hãng (vivo/iQOO, Xiaomi, Samsung…) có cài đặt giới hạn tần số quét (vd. panel 144 Hz nhưng người dùng chọn 120 Hz)
     * nên mode tốt nhất trong danh sách chưa chắc được cấp. Chỉ lấy mode đang chạy khi cùng độ phân giải vật lý.
     */
    static float effectiveRefresh(Display display, Display.Mode best) {
        Display.Mode cur = display.getMode();
        if (cur.getPhysicalWidth() == best.getPhysicalWidth() && cur.getPhysicalHeight() == best.getPhysicalHeight()
                && cur.getRefreshRate() >= 47f) {
            return Math.min(cur.getRefreshRate(), best.getRefreshRate());
        }
        return best.getRefreshRate();
    }

    static JSONObject hello(Display display, Display.Mode mode) throws JSONException {
        int pw = mode.getPhysicalWidth(), ph = mode.getPhysicalHeight();
        int w = Math.max(pw, ph), h = Math.min(pw, ph); // hướng ngang mặc định
        float hz = effectiveRefresh(display, mode);

        JSONObject o = new JSONObject();
        o.put("type", "hello");
        o.put("protocol", Protocol.PROTOCOL_VERSION);
        o.put("model", Build.MANUFACTURER + " " + Build.MODEL);
        o.put("android", Build.VERSION.RELEASE);
        o.put("sdk", Build.VERSION.SDK_INT);
        o.put("width", w);
        o.put("height", h);
        o.put("refresh", hz);
        o.put("maxRefresh", mode.getRefreshRate());
        o.put("activeRefresh", display.getMode().getRefreshRate());

        DisplayMetrics dm = new DisplayMetrics();
        display.getRealMetrics(dm);
        o.put("dpi", dm.densityDpi);

        JSONArray modes = new JSONArray();
        for (Display.Mode m : display.getSupportedModes()) {
            JSONObject jm = new JSONObject();
            jm.put("w", Math.max(m.getPhysicalWidth(), m.getPhysicalHeight()));
            jm.put("h", Math.min(m.getPhysicalWidth(), m.getPhysicalHeight()));
            jm.put("hz", m.getRefreshRate());
            modes.put(jm);
        }
        o.put("modes", modes);

        JSONObject codecs = new JSONObject();
        codecs.put("hevc", describe("video/hevc", w, h, hz));
        codecs.put("h264", describe("video/avc", w, h, hz));
        o.put("codecs", codecs);
        return o;
    }

    static boolean isHardware(MediaCodecInfo info) {
        if (Build.VERSION.SDK_INT >= 29) return info.isHardwareAccelerated();
        String n = info.getName().toLowerCase();
        return !(n.startsWith("omx.google.") || n.startsWith("c2.android.") || n.contains(".sw.") || n.contains("ffmpeg"));
    }

    private static int score(MediaCodecInfo info, String mime, int w, int h, float fps) {
        try {
            MediaCodecInfo.CodecCapabilities caps = info.getCapabilitiesForType(mime);
            MediaCodecInfo.VideoCapabilities vc = caps.getVideoCapabilities();
            int s = 0;
            if (isHardware(info)) s += 1000;
            if (vc != null && (vc.isSizeSupported(w, h) || vc.isSizeSupported(h, w))) s += 100;
            if (vc != null && vc.areSizeAndRateSupported(w, h, fps)) s += 10;
            if (Build.VERSION.SDK_INT >= 30
                    && caps.isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency)) s += 5;
            return s;
        } catch (Exception e) {
            return -1;
        }
    }

    /** Tên decoder tốt nhất cho mime (ưu tiên phần cứng, hỗ trợ kích thước, low-latency). */
    static String bestDecoder(String mime, int w, int h, float fps) {
        String best = null;
        int bestScore = -1;
        for (MediaCodecInfo info : new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
            if (info.isEncoder()) continue;
            for (String t : info.getSupportedTypes()) {
                if (!t.equalsIgnoreCase(mime)) continue;
                int s = score(info, mime, w, h, fps);
                if (s > bestScore) {
                    bestScore = s;
                    best = info.getName();
                }
            }
        }
        return best;
    }

    private static JSONObject describe(String mime, int w, int h, float fps) throws JSONException {
        JSONObject o = new JSONObject();
        String name = bestDecoder(mime, w, h, fps);
        o.put("present", name != null);
        if (name == null) return o;
        o.put("name", name);
        for (MediaCodecInfo info : new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
            if (!info.getName().equals(name)) continue;
            MediaCodecInfo.CodecCapabilities caps = info.getCapabilitiesForType(mime);
            MediaCodecInfo.VideoCapabilities vc = caps.getVideoCapabilities();
            o.put("hw", isHardware(info));
            boolean sizeOk = vc.isSizeSupported(w, h);
            o.put("sizeOk", sizeOk);
            o.put("rateOk", vc.areSizeAndRateSupported(w, h, fps));
            double maxFps = 0;
            if (sizeOk) {
                try {
                    Range<Double> r = vc.getSupportedFrameRatesFor(w, h);
                    maxFps = r.getUpper();
                } catch (Exception ignored) {
                }
            }
            o.put("maxFps", maxFps);
            o.put("maxWidth", vc.getSupportedWidths().getUpper());
            o.put("maxHeight", vc.getSupportedHeights().getUpper());
            o.put("lowLatency", Build.VERSION.SDK_INT >= 30
                    && caps.isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency));
            break;
        }
        return o;
    }
}
