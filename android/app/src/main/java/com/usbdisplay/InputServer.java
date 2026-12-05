package com.usbdisplay;

import android.content.ClipData;
import android.os.IBinder;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Base64;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.lang.reflect.Method;
import java.nio.charset.StandardCharsets;

/**
 * Điều khiển điện thoại từ cửa sổ PC (chuột + bàn phím).
 * <p>
 * Chạy bằng quyền shell của adb (có INJECT_EVENTS), không cần quyền trợ năng:
 * {@code adb shell CLASSPATH=<base.apk> app_process / com.usbdisplay.InputServer}
 * <p>
 * Lệnh dạng dòng chữ qua stdin (toạ độ là điểm ảnh màn hình thật của điện thoại):
 * <pre>
 *   t &lt;0 down|1 up|2 move&gt; &lt;x&gt; &lt;y&gt;      chạm một ngón
 *   s &lt;x&gt; &lt;y&gt; &lt;dy&gt; &lt;dx&gt;                  cuộn (bánh xe chuột)
 *   k &lt;0 down|1 up&gt; &lt;keycode&gt; &lt;meta&gt;  phím
 *   x &lt;base64 utf-8&gt;                      gõ chữ (chữ không có trên bàn phím ảo -> dán qua clipboard)
 *   c &lt;base64 utf-8&gt;                      chỉ đặt clipboard
 * </pre>
 * In "ready" khi sẵn sàng, "err ..." khi lỗi.
 */
public final class InputServer {
    private static Object im;
    private static Method inject;
    private static long touchDown;
    private static KeyCharacterMap kcm;
    private static boolean clipLogged;

    public static void main(String[] args) throws Exception {
        Looper.prepareMainLooper();
        init();
        System.out.println("ready");
        System.out.flush();
        loop();
    }

    /** Lấy hàm tiêm sự kiện của hệ thống (cần quyền shell). */
    static void init() throws Exception {
        try {
            Class<?> g = Class.forName("android.hardware.input.InputManagerGlobal"); // Android 14+
            im = g.getMethod("getInstance").invoke(null);
            inject = g.getMethod("injectInputEvent", InputEvent.class, int.class);
        } catch (Exception e) {
            Class<?> c = Class.forName("android.hardware.input.InputManager");
            im = c.getDeclaredMethod("getInstance").invoke(null);
            inject = c.getMethod("injectInputEvent", InputEvent.class, int.class);
        }
        kcm = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD);
    }

    private static void loop() throws Exception {
        BufferedReader in = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8));
        String line;
        while ((line = in.readLine()) != null) {
            line = line.trim();
            if (line.isEmpty()) continue;
            try {
                handle(line);
            } catch (Exception e) {
                System.out.println("err " + line.charAt(0) + ": " + e);
                System.out.flush();
            }
        }
    }

    /** Một lệnh dạng dòng chữ (xem đầu tệp). */
    static void handle(String line) throws Exception {
        String[] p = line.trim().split(" ");
        long now = SystemClock.uptimeMillis();
        switch (p[0]) {
            case "t": {
                int a = Integer.parseInt(p[1]);
                float x = Float.parseFloat(p[2]), y = Float.parseFloat(p[3]);
                int action = a == 0 ? MotionEvent.ACTION_DOWN : a == 1 ? MotionEvent.ACTION_UP : MotionEvent.ACTION_MOVE;
                if (a == 0) touchDown = now;
                MotionEvent ev = MotionEvent.obtain(touchDown, now, action, x, y, 0);
                ev.setSource(InputDevice.SOURCE_TOUCHSCREEN);
                send(ev);
                ev.recycle();
                break;
            }
            case "s": {
                float x = Float.parseFloat(p[1]), y = Float.parseFloat(p[2]);
                MotionEvent.PointerProperties[] pp = {new MotionEvent.PointerProperties()};
                pp[0].id = 0;
                pp[0].toolType = MotionEvent.TOOL_TYPE_MOUSE;
                MotionEvent.PointerCoords[] pc = {new MotionEvent.PointerCoords()};
                pc[0].x = x;
                pc[0].y = y;
                pc[0].setAxisValue(MotionEvent.AXIS_VSCROLL, Float.parseFloat(p[3]));
                pc[0].setAxisValue(MotionEvent.AXIS_HSCROLL, p.length > 4 ? Float.parseFloat(p[4]) : 0);
                MotionEvent ev = MotionEvent.obtain(now, now, MotionEvent.ACTION_SCROLL, 1, pp, pc, 0, 0,
                        1f, 1f, 0, 0, InputDevice.SOURCE_MOUSE, 0);
                send(ev);
                ev.recycle();
                break;
            }
            case "k": {
                int a = Integer.parseInt(p[1]);
                int code = Integer.parseInt(p[2]);
                int meta = p.length > 3 ? Integer.parseInt(p[3]) : 0;
                send(new KeyEvent(now, now, a == 0 ? KeyEvent.ACTION_DOWN : KeyEvent.ACTION_UP, code, 0, meta,
                        KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD));
                break;
            }
            case "x":
                typeText(decode(p[1]));
                break;
            case "c":
                setClipboard(decode(p[1]));
                break;
        }
    }

    private static String decode(String b64) {
        return new String(Base64.decode(b64, Base64.DEFAULT), StandardCharsets.UTF_8);
    }

    private static void send(InputEvent ev) throws Exception {
        inject.invoke(im, ev, 0); // 0 = INJECT_INPUT_EVENT_MODE_ASYNC: không chờ ứng dụng xử lý -> trễ thấp
    }

    /** Ký tự có trên bàn phím ảo -> phím thật; chữ có dấu / emoji -> clipboard + dán. */
    private static void typeText(String s) throws Exception {
        StringBuilder rest = new StringBuilder();
        boolean ascii = true;
        for (int i = 0; i < s.length(); i++) if (s.charAt(i) > 126 || (s.charAt(i) < 32 && s.charAt(i) != '\n')) ascii = false;
        KeyEvent[] evs = ascii ? kcm.getEvents(s.toCharArray()) : null;
        if (evs != null) {
            for (KeyEvent e : evs) {
                long now = SystemClock.uptimeMillis();
                send(KeyEvent.changeTimeRepeat(e, now, 0));
            }
            return;
        }
        rest.append(s);
        if (setClipboard(rest.toString())) {
            long now = SystemClock.uptimeMillis();
            send(new KeyEvent(now, now, KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_PASTE, 0, 0,
                    KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD));
            send(new KeyEvent(now, now, KeyEvent.ACTION_UP, KeyEvent.KEYCODE_PASTE, 0, 0,
                    KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD));
        }
    }

    /** Đặt clipboard qua dịch vụ hệ thống (tham số khác nhau theo phiên bản Android -> điền theo kiểu). */
    private static boolean setClipboard(String text) {
        try {
            Class<?> sm = Class.forName("android.os.ServiceManager");
            IBinder b = (IBinder) sm.getMethod("getService", String.class).invoke(null, "clipboard");
            Class<?> stub = Class.forName("android.content.IClipboard$Stub");
            Object cb = stub.getMethod("asInterface", IBinder.class).invoke(null, b);
            ClipData clip = ClipData.newPlainText("USB Display", text);
            Exception last = null;
            for (Method m : cb.getClass().getMethods()) {
                if (!m.getName().equals("setPrimaryClip")) continue;
                Class<?>[] t = m.getParameterTypes();
                Object[] a = new Object[t.length];
                int strings = 0;
                for (int i = 0; i < t.length; i++) {
                    if (t[i] == ClipData.class) a[i] = clip;
                    else if (t[i] == String.class) a[i] = strings++ == 0 ? "com.android.shell" : null;
                    else if (t[i] == int.class) a[i] = 0;
                    else if (t[i] == boolean.class) a[i] = false;
                    else if (t[i] == long.class) a[i] = 0L;
                    else a[i] = null;
                }
                try {
                    m.invoke(cb, a);
                    if (!clipLogged) { clipLogged = true; System.out.println("clip ok: " + java.util.Arrays.toString(t)); System.out.flush(); }
                    return true;
                } catch (Exception e) {
                    last = e;
                }
            }
            System.out.println("err clipboard: " + last);
        } catch (Exception e) {
            System.out.println("err clipboard: " + e);
        }
        System.out.flush();
        return false;
    }
}
