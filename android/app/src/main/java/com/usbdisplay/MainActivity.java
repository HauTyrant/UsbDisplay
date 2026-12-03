package com.usbdisplay;

import android.app.Activity;
import android.content.pm.ActivityInfo;
import android.content.res.Configuration;
import android.graphics.Color;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.util.TypedValue;
import android.view.Display;
import android.view.Gravity;
import android.view.InputDevice;
import android.view.MotionEvent;
import android.view.SurfaceHolder;
import android.view.SurfaceView;
import android.view.View;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;
import android.widget.FrameLayout;
import android.widget.TextView;

import java.nio.ByteBuffer;
import java.util.Locale;

public class MainActivity extends Activity implements SurfaceHolder.Callback, StreamServer.Listener {

    /** SurfaceView giữ đúng tỉ lệ khung hình của luồng video (letterbox nếu khác tỉ lệ). */
    static final class VideoView extends SurfaceView {
        private int vw, vh;

        VideoView(Activity a) {
            super(a);
        }

        void setVideoSize(int w, int h) {
            vw = w;
            vh = h;
            requestLayout();
        }

        @Override
        protected void onMeasure(int ws, int hs) {
            int w = MeasureSpec.getSize(ws), h = MeasureSpec.getSize(hs);
            if (vw > 0 && vh > 0) {
                if ((long) w * vh > (long) h * vw) w = (int) ((long) h * vw / vh);
                else h = (int) ((long) w * vh / vw);
            }
            setMeasuredDimension(w, h);
        }
    }

    private final Handler ui = new Handler(Looper.getMainLooper());
    private VideoView videoView;
    private TextView statsView, banner, micPill;
    private static final int REQ_MIC = 7;
    private CharSequence micPillText;
    /** Android 12+ đã có chấm micro của hệ thống -> ẩn hẳn; máy cũ -> chỉ còn chấm đỏ nhỏ. */
    private final Runnable collapseMicPill = () -> {
        if (Build.VERSION.SDK_INT >= 31) {
            micPill.animate().alpha(0f).setDuration(300).withEndAction(() -> micPill.setVisibility(View.GONE)).start();
        } else {
            android.text.SpannableString dot = new android.text.SpannableString("●");
            dot.setSpan(new android.text.style.ForegroundColorSpan(0xFFFF5A5F), 0, 1, 0);
            micPill.setText(dot);
        }
    };
    private StatusOverlay overlay;
    private StreamServer server;
    private Display.Mode bestMode;
    private int streamW, streamH;
    private float streamFps;
    private boolean live, wantStats;
    private final Runnable hideBanner = () -> banner.animate().alpha(0f).translationY(-banner.getHeight() - 40)
            .setDuration(350).withEndAction(() -> banner.setVisibility(View.GONE)).start();

    private void updateFooter(Display display) {
        if (overlay == null) return;
        int mw = Math.max(bestMode.getPhysicalWidth(), bestMode.getPhysicalHeight());
        int mh = Math.min(bestMode.getPhysicalWidth(), bestMode.getPhysicalHeight());
        float hz = DeviceInfo.effectiveRefresh(display, bestMode);
        String cap = hz < bestMode.getRefreshRate() - 1
                ? String.format(Locale.US, " (máy hỗ trợ %.0f Hz, đang giới hạn trong Cài đặt)", bestMode.getRefreshRate()) : "";
        overlay.setFooter(String.format(Locale.US, "USB Display  ·  %s  ·  %d × %d  @  %.0f Hz%s",
                Build.MODEL, mw, mh, hz, cap));
    }

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        setVolumeControlStream(android.media.AudioManager.STREAM_MUSIC); // phím âm lượng chỉnh âm thanh từ PC
        Window w = getWindow();
        w.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON | WindowManager.LayoutParams.FLAG_FULLSCREEN);

        Display display = Build.VERSION.SDK_INT >= 30 ? getDisplay() : getWindowManager().getDefaultDisplay();
        bestMode = DeviceInfo.pickBestMode(display);

        WindowManager.LayoutParams lp = w.getAttributes();
        // Dùng cả vùng tai thỏ / đục lỗ để tận dụng toàn bộ độ phân giải
        if (Build.VERSION.SDK_INT >= 30) {
            lp.layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS;
        } else if (Build.VERSION.SDK_INT >= 28) {
            lp.layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
        }
        // Yêu cầu mode độ phân giải cao nhất + tần số quét cao nhất
        lp.preferredDisplayModeId = bestMode.getModeId();
        if (Build.VERSION.SDK_INT >= 30) lp.preferredRefreshRate = bestMode.getRefreshRate();
        w.setAttributes(lp);

        FrameLayout root = new FrameLayout(this);
        root.setBackgroundColor(Color.BLACK);
        videoView = new VideoView(this);
        root.addView(videoView, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT, Gravity.CENTER));

        overlay = new StatusOverlay(this);
        root.addView(overlay, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT));

        float d = getResources().getDisplayMetrics().density;
        banner = new TextView(this);
        banner.setTextColor(Color.WHITE);
        banner.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
        banner.setTypeface(android.graphics.Typeface.create("sans-serif-medium", android.graphics.Typeface.NORMAL));
        banner.setPadding((int) (18 * d), (int) (9 * d), (int) (20 * d), (int) (9 * d));
        android.graphics.drawable.GradientDrawable bb = new android.graphics.drawable.GradientDrawable();
        bb.setCornerRadius(40 * d);
        bb.setColor(0xE60F1A30);
        bb.setStroke((int) Math.max(1, d), 0x5534D399);
        banner.setBackground(bb);
        banner.setElevation(8 * d);
        banner.setVisibility(View.GONE);
        FrameLayout.LayoutParams blp = new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.WRAP_CONTENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.TOP | Gravity.CENTER_HORIZONTAL);
        blp.topMargin = (int) (20 * d);
        root.addView(banner, blp);

        // chỉ báo quyền riêng tư: micro đang được PC sử dụng
        micPill = new TextView(this);
        micPill.setTextColor(Color.WHITE);
        micPill.setTextSize(TypedValue.COMPLEX_UNIT_SP, 12);
        micPill.setTypeface(android.graphics.Typeface.create("sans-serif-medium", android.graphics.Typeface.NORMAL));
        android.text.SpannableString ms = new android.text.SpannableString("●  Micro đang bật");
        ms.setSpan(new android.text.style.ForegroundColorSpan(0xFFFF5A5F), 0, 1, 0);
        micPillText = ms;
        micPill.setText(ms);
        micPill.setPadding((int) (12 * d), (int) (5 * d), (int) (14 * d), (int) (5 * d));
        android.graphics.drawable.GradientDrawable mb = new android.graphics.drawable.GradientDrawable();
        mb.setCornerRadius(40 * d);
        mb.setColor(0xCC1A1014);
        mb.setStroke((int) Math.max(1, d), 0x66FF5A5F);
        micPill.setBackground(mb);
        micPill.setElevation(8 * d);
        micPill.setVisibility(View.GONE);
        FrameLayout.LayoutParams mlp = new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.WRAP_CONTENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.TOP | Gravity.END);
        mlp.topMargin = (int) (14 * d);
        mlp.rightMargin = (int) (14 * d);
        root.addView(micPill, mlp);

        statsView = new TextView(this);
        statsView.setTextColor(0xFF00FF66);
        statsView.setBackgroundColor(0x88000000);
        statsView.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11);
        statsView.setPadding(12, 6, 12, 6);
        statsView.setVisibility(View.GONE);
        root.addView(statsView, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.WRAP_CONTENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.TOP | Gravity.START));

        setContentView(root);
        hideSystemUi();

        updateFooter(display);
        // hệ thống đổi mode sau khi nhận preferredDisplayModeId -> cập nhật lại tần số thực tế
        root.postDelayed(() -> updateFooter(display), 1500);

        videoView.getHolder().addCallback(this);
        videoView.setOnTouchListener((v, e) -> {
            onTouch(v, e);
            return true;
        });
        videoView.setOnGenericMotionListener((v, e) -> onGenericMotion(v, e));

        server = new StreamServer(display, bestMode, this);
        server.start();
    }

    @Override
    protected void onDestroy() {
        super.onDestroy();
        if (server != null) server.shutdown();
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (hasFocus) hideSystemUi();
    }

    @Override
    public void onConfigurationChanged(Configuration newConfig) {
        super.onConfigurationChanged(newConfig);
        hideSystemUi();
    }

    @SuppressWarnings("deprecation")
    private void hideSystemUi() {
        if (Build.VERSION.SDK_INT >= 30) {
            WindowInsetsController c = getWindow().getInsetsController();
            if (c != null) {
                c.hide(WindowInsets.Type.systemBars());
                c.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
            }
        } else {
            getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                    | View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                    | View.SYSTEM_UI_FLAG_LAYOUT_STABLE | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                    | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN);
        }
    }

    // ---------------- Surface ----------------

    @Override
    public void surfaceCreated(SurfaceHolder holder) {
        server.setSurface(holder.getSurface());
    }

    @Override
    public void surfaceChanged(SurfaceHolder holder, int format, int width, int height) {
    }

    @Override
    public void surfaceDestroyed(SurfaceHolder holder) {
        server.setSurface(null);
    }

    // ---------------- Input ----------------

    private static float clamp01(float v) {
        return v < 0 ? 0 : (v > 1 ? 1 : v);
    }

    private void onTouch(View v, MotionEvent e) {
        float vw = Math.max(1, v.getWidth()), vh = Math.max(1, v.getHeight());
        if (e.getToolType(0) == MotionEvent.TOOL_TYPE_MOUSE || e.isFromSource(InputDevice.SOURCE_MOUSE)) {
            sendMouse(0, e.getX() / vw, e.getY() / vh, e.getButtonState(), 0, 0);
            return;
        }
        int n = Math.min(e.getPointerCount(), 10);
        ByteBuffer b = ByteBuffer.allocate(3 + n * 13);
        b.put((byte) e.getActionMasked());
        b.put((byte) e.getPointerId(e.getActionIndex()));
        b.put((byte) n);
        for (int i = 0; i < n; i++) {
            b.put((byte) e.getPointerId(i));
            b.putFloat(clamp01(e.getX(i) / vw));
            b.putFloat(clamp01(e.getY(i) / vh));
            b.putFloat(e.getPressure(i));
        }
        server.sendInput(Protocol.D_TOUCH, b.array(), b.position());
    }

    private boolean onGenericMotion(View v, MotionEvent e) {
        if (!e.isFromSource(InputDevice.SOURCE_CLASS_POINTER)) return false;
        float vw = Math.max(1, v.getWidth()), vh = Math.max(1, v.getHeight());
        float x = clamp01(e.getX() / vw), y = clamp01(e.getY() / vh);
        switch (e.getActionMasked()) {
            case MotionEvent.ACTION_SCROLL:
                sendMouse(1, x, y, e.getButtonState(),
                        e.getAxisValue(MotionEvent.AXIS_VSCROLL), e.getAxisValue(MotionEvent.AXIS_HSCROLL));
                return true;
            case MotionEvent.ACTION_HOVER_MOVE:
            case MotionEvent.ACTION_HOVER_ENTER:
            case MotionEvent.ACTION_BUTTON_PRESS:
            case MotionEvent.ACTION_BUTTON_RELEASE:
                sendMouse(0, x, y, e.getButtonState(), 0, 0);
                return true;
            default:
                return true;
        }
    }

    private void sendMouse(int kind, float x, float y, int buttons, float vs, float hs) {
        ByteBuffer b = ByteBuffer.allocate(21);
        b.put((byte) kind).putFloat(clamp01(x)).putFloat(clamp01(y)).putInt(buttons).putFloat(vs).putFloat(hs);
        server.sendInput(Protocol.D_MOUSE, b.array(), b.position());
    }

    // ---------------- StreamServer.Listener (gọi từ luồng nền) ----------------

    @Override
    public void onClientConnected() {
        ui.post(() -> {
            live = false;
            overlay.showConnecting();
        });
    }

    private void showBanner(String text) {
        ui.removeCallbacks(hideBanner);
        android.text.SpannableString s = new android.text.SpannableString("●  " + text);
        s.setSpan(new android.text.style.ForegroundColorSpan(StatusOverlay.GREEN), 0, 1, 0);
        banner.setText(s);
        banner.animate().cancel();
        banner.setVisibility(View.VISIBLE);
        banner.setAlpha(0f);
        banner.setTranslationY(-60 * getResources().getDisplayMetrics().density);
        banner.animate().alpha(1f).translationY(0).setDuration(380)
                .setInterpolator(new android.view.animation.OvershootInterpolator(1.1f)).start();
        ui.postDelayed(hideBanner, 2800);
    }

    @Override
    public void onStreamConfig(int width, int height, float fps, boolean showStats) {
        ui.post(() -> {
            streamW = width;
            streamH = height;
            streamFps = fps;
            setRequestedOrientation(width >= height
                    ? ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
                    : ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT);
            videoView.getHolder().setFixedSize(width, height);
            videoView.setVideoSize(width, height);
            wantStats = showStats;
            statsView.setVisibility(View.GONE); // chỉ hiện khi đã có hình
            statsView.setText("");
        });
    }

    @Override
    public void onFirstFrame() {
        ui.post(() -> {
            live = true;
            overlay.dismiss();
            statsView.setVisibility(wantStats ? View.VISIBLE : View.GONE);
            showBanner(String.format(Locale.US, "Đã kết nối máy tính  ·  %d × %d  @  %.0f Hz", streamW, streamH, streamFps));
        });
    }

    @Override
    public void onMicActive(boolean on) {
        ui.post(() -> {
            ui.removeCallbacks(collapseMicPill);
            micPill.animate().cancel();
            if (on) {
                micPill.setText(micPillText);
                micPill.setVisibility(View.VISIBLE);
                micPill.setAlpha(0f);
                micPill.animate().alpha(1f).setDuration(250).start();
                // không che nút đóng cửa sổ ở góc màn hình mở rộng: báo 3,5 s rồi thu gọn
                ui.postDelayed(collapseMicPill, 3500);
            } else {
                micPill.setVisibility(View.GONE);
            }
        });
    }

    @Override
    public boolean hasMicPermission() {
        return Build.VERSION.SDK_INT < 23
                || checkSelfPermission(android.Manifest.permission.RECORD_AUDIO) == android.content.pm.PackageManager.PERMISSION_GRANTED;
    }

    @Override
    public void requestMicPermission() {
        if (Build.VERSION.SDK_INT >= 23)
            ui.post(() -> requestPermissions(new String[]{android.Manifest.permission.RECORD_AUDIO}, REQ_MIC));
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != REQ_MIC) return;
        boolean ok = grantResults.length > 0 && grantResults[0] == android.content.pm.PackageManager.PERMISSION_GRANTED;
        hideSystemUi();
        if (server != null) new Thread(() -> server.onMicPermissionResult(ok)).start();
    }

    @Override
    public void onStats(String text) {
        ui.post(() -> statsView.setText(text));
    }

    @Override
    public void onClientDisconnected(String reason) {
        ui.post(() -> {
            statsView.setVisibility(View.GONE);
            ui.removeCallbacks(hideBanner);
            banner.animate().cancel();
            banner.setVisibility(View.GONE);
            // Chưa từng có hình (PC chỉ dò thiết bị rồi đi) → quay về màn hình chờ, không báo lỗi
            String why = reason == null ? "" : reason.replace("Mất kết nối", "").replace("null", "").replaceAll("^[:\\s]+", "").trim();
            if (live || overlay.state() == StatusOverlay.State.DISCONNECTED)
                overlay.showDisconnected(why.isEmpty() ? null : "Chi tiết: " + why);
            else overlay.showWaiting();
            live = false;
        });
    }
}
