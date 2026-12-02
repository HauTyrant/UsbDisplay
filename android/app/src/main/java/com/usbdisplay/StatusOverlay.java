package com.usbdisplay;

import android.animation.ValueAnimator;
import android.content.Context;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.LinearGradient;
import android.graphics.Paint;
import android.graphics.RadialGradient;
import android.graphics.RectF;
import android.graphics.Shader;
import android.graphics.Typeface;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.GradientDrawable;
import android.os.SystemClock;
import android.text.SpannableString;
import android.text.Spanned;
import android.text.style.ForegroundColorSpan;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.view.animation.DecelerateInterpolator;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;

/**
 * Màn hình trạng thái phủ lên video: chờ kết nối / đang khởi tạo / mất kết nối.
 * Nền đục nên che luôn khung hình cuối bị "đứng" khi PC ngắt kết nối.
 */
final class StatusOverlay extends FrameLayout {

    enum State { WAITING, CONNECTING, DISCONNECTED }

    static final int ACCENT = 0xFF3B82F6, CYAN = 0xFF22D3EE, GREEN = 0xFF34D399, AMBER = 0xFFF5B83D;

    private final PulseView pulse;
    private final TextView chip, title, subtitle, detail, footer;
    private final LinearLayout steps, content;
    private State state = State.WAITING;

    StatusOverlay(Context c) {
        super(c);
        GradientDrawable bg = new GradientDrawable(GradientDrawable.Orientation.TL_BR,
                new int[]{0xFF070B16, 0xFF0B1630, 0xFF0E2350});
        setBackground(bg);
        setClickable(true); // chặn chạm xuống video phía sau khi chưa có hình

        content = new LinearLayout(c);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setGravity(Gravity.CENTER_HORIZONTAL);
        content.setPadding(dp(32), dp(24), dp(32), dp(24));

        pulse = new PulseView(c);
        content.addView(pulse, new LinearLayout.LayoutParams(dp(220), dp(220)));

        chip = new TextView(c);
        chip.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
        chip.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        chip.setPadding(dp(16), dp(7), dp(16), dp(7));
        LinearLayout.LayoutParams chipLp = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        chipLp.topMargin = dp(4);
        content.addView(chip, chipLp);

        title = new TextView(c);
        title.setTextColor(Color.WHITE);
        title.setTextSize(TypedValue.COMPLEX_UNIT_SP, 32);
        title.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        title.setGravity(Gravity.CENTER);
        LinearLayout.LayoutParams tLp = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        tLp.topMargin = dp(18);
        content.addView(title, tLp);

        subtitle = new TextView(c);
        subtitle.setTextColor(0xFFB4C2DC);
        subtitle.setTextSize(TypedValue.COMPLEX_UNIT_SP, 17);
        subtitle.setGravity(Gravity.CENTER);
        subtitle.setLineSpacing(0, 1.25f);
        subtitle.setMaxWidth(dp(640));
        LinearLayout.LayoutParams sLp = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        sLp.topMargin = dp(10);
        content.addView(subtitle, sLp);

        steps = new LinearLayout(c);
        steps.setGravity(Gravity.CENTER);
        steps.addView(step(c, "1", "Cắm cáp USB vào máy tính"));
        steps.addView(step(c, "2", "Bật “Gỡ lỗi USB” trong Tuỳ chọn nhà phát triển"));
        steps.addView(step(c, "3", "Mở USB Display trên máy tính và bấm Bắt đầu"));
        LinearLayout.LayoutParams stLp = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        stLp.topMargin = dp(36);
        content.addView(steps, stLp);

        detail = new TextView(c);
        detail.setTextColor(0xFF6F7C96);
        detail.setTextSize(TypedValue.COMPLEX_UNIT_SP, 12);
        detail.setGravity(Gravity.CENTER);
        detail.setMaxWidth(dp(640));
        LinearLayout.LayoutParams dLp = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        dLp.topMargin = dp(14);
        content.addView(detail, dLp);

        addView(content, new LayoutParams(LayoutParams.WRAP_CONTENT, LayoutParams.WRAP_CONTENT, Gravity.CENTER));

        footer = new TextView(c);
        footer.setTextColor(0xFF5E6A82);
        footer.setTextSize(TypedValue.COMPLEX_UNIT_SP, 13);
        LayoutParams fLp = new LayoutParams(LayoutParams.WRAP_CONTENT, LayoutParams.WRAP_CONTENT, Gravity.BOTTOM | Gravity.CENTER_HORIZONTAL);
        fLp.bottomMargin = dp(20);
        addView(footer, fLp);

        showWaiting();
    }

    private int dp(float v) {
        return Math.round(TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, getResources().getDisplayMetrics()));
    }

    private View step(Context c, String num, String text) {
        LinearLayout card = new LinearLayout(c);
        card.setOrientation(LinearLayout.HORIZONTAL);
        card.setGravity(Gravity.CENTER_VERTICAL);
        card.setPadding(dp(14), dp(12), dp(18), dp(12));
        GradientDrawable cb = new GradientDrawable();
        cb.setCornerRadius(dp(14));
        cb.setColor(0x14FFFFFF);
        cb.setStroke(dp(1), 0x22FFFFFF);
        card.setBackground(cb);

        TextView n = new TextView(c);
        n.setText(num);
        n.setTextColor(Color.WHITE);
        n.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
        n.setTypeface(Typeface.DEFAULT_BOLD);
        n.setGravity(Gravity.CENTER);
        GradientDrawable nb = new GradientDrawable();
        nb.setShape(GradientDrawable.OVAL);
        nb.setColor(ACCENT);
        n.setBackground(nb);
        card.addView(n, new LinearLayout.LayoutParams(dp(28), dp(28)));

        TextView t = new TextView(c);
        t.setText(text);
        t.setTextColor(0xFFDCE4F2);
        t.setTextSize(TypedValue.COMPLEX_UNIT_SP, 14);
        t.setMaxWidth(dp(200));
        LinearLayout.LayoutParams tl = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        tl.leftMargin = dp(12);
        card.addView(t, tl);

        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        lp.setMargins(dp(6), dp(6), dp(6), dp(6));
        card.setLayoutParams(lp);
        return card;
    }

    @Override
    protected void onSizeChanged(int w, int h, int ow, int oh) {
        super.onSizeChanged(w, h, ow, oh);
        // ngang: 3 bước nằm một hàng; dọc: xếp chồng
        steps.setOrientation(w > h * 1.1f ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
    }

    void setFooter(String text) {
        footer.setText(text);
    }

    private void setChip(String text, int color) {
        SpannableString s = new SpannableString("●  " + text);
        s.setSpan(new ForegroundColorSpan(color), 0, 1, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE);
        chip.setText(s);
        chip.setTextColor(0xFFE6ECF7);
        GradientDrawable b = new GradientDrawable();
        b.setCornerRadius(dp(40));
        b.setColor((color & 0x00FFFFFF) | 0x26000000);
        b.setStroke(dp(1), (color & 0x00FFFFFF) | 0x55000000);
        chip.setBackground(b);
    }

    void showWaiting() {
        state = State.WAITING;
        setChip("Đang chờ kết nối", CYAN);
        title.setText("Sẵn sàng làm màn hình phụ");
        subtitle.setText("Cắm máy tính bảng vào máy tính bằng cáp USB, hình sẽ hiện ra ngay khi máy tính bắt đầu kết nối.");
        steps.setVisibility(VISIBLE);
        detail.setVisibility(GONE);
        pulse.setMode(PulseView.MODE_PULSE, ACCENT, CYAN);
        appear();
    }

    void showConnecting() {
        state = State.CONNECTING;
        setChip("Đã kết nối với máy tính", GREEN);
        title.setText("Đang khởi tạo hình ảnh…");
        subtitle.setText("Chỉ mất một chút thôi.");
        steps.setVisibility(GONE);
        detail.setVisibility(GONE);
        pulse.setMode(PulseView.MODE_SPIN, GREEN, CYAN);
        appear();
    }

    void showDisconnected(String reason) {
        state = State.DISCONNECTED;
        setChip("Đang chờ kết nối lại", AMBER);
        title.setText("Đã ngắt kết nối với máy tính");
        subtitle.setText("Máy tính đã dừng, cáp bị rút hoặc app trên máy tính đã đóng.\nMàn hình sẽ tự hiển thị lại khi máy tính kết nối lại.");
        steps.setVisibility(GONE);
        detail.setText(reason == null ? "" : reason);
        detail.setVisibility(reason == null || reason.isEmpty() ? GONE : VISIBLE);
        pulse.setMode(PulseView.MODE_PULSE, AMBER, 0xFFFB923C);
        appear();
    }

    State state() {
        return state;
    }

    /** Hiện lớp phủ (mờ dần vào) + nội dung trượt nhẹ lên. */
    private void appear() {
        boolean wasHidden = getVisibility() != VISIBLE || getAlpha() < 1f;
        setVisibility(VISIBLE);
        animate().cancel();
        if (wasHidden) {
            setAlpha(0f);
            animate().alpha(1f).setDuration(280).start();
        }
        content.setAlpha(0f);
        content.setTranslationY(dp(14));
        content.animate().alpha(1f).translationY(0).setDuration(380).setInterpolator(new DecelerateInterpolator(1.6f)).start();
    }

    /** Ẩn lớp phủ (mờ dần ra) khi đã có hình. */
    void dismiss() {
        if (getVisibility() != VISIBLE) return;
        animate().cancel();
        animate().alpha(0f).setDuration(320).withEndAction(() -> setVisibility(GONE)).start();
    }

    // ------------------------------------------------------------------

    /** Logo ở giữa + vòng sóng lan toả (chờ) hoặc vòng cung xoay (đang khởi tạo). */
    static final class PulseView extends View {
        static final int MODE_PULSE = 0, MODE_SPIN = 1;
        private int mode = MODE_PULSE, c1 = ACCENT, c2 = CYAN;
        private final Paint ring = new Paint(Paint.ANTI_ALIAS_FLAG), glow = new Paint(Paint.ANTI_ALIAS_FLAG),
                disc = new Paint(Paint.ANTI_ALIAS_FLAG), arc = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Drawable logo;
        private final long t0 = SystemClock.uptimeMillis();
        private float colorMix = 1f;
        private ValueAnimator colorAnim;

        PulseView(Context c) {
            super(c);
            ring.setStyle(Paint.Style.STROKE);
            arc.setStyle(Paint.Style.STROKE);
            arc.setStrokeCap(Paint.Cap.ROUND);
            disc.setColor(0xFF111C36);
            logo = c.getDrawable(R.mipmap.ic_launcher);
        }

        void setMode(int m, int a, int b) {
            mode = m;
            c1 = a;
            c2 = b;
            if (colorAnim != null) colorAnim.cancel();
            colorAnim = ValueAnimator.ofFloat(0f, 1f).setDuration(400);
            colorAnim.addUpdateListener(v -> colorMix = (float) v.getAnimatedValue());
            colorAnim.start();
            invalidate();
        }

        private float dpf(float v) {
            return v * getResources().getDisplayMetrics().density;
        }

        @Override
        protected void onDraw(Canvas cv) {
            float cx = getWidth() / 2f, cy = getHeight() / 2f, r = Math.min(cx, cy);
            float t = (SystemClock.uptimeMillis() - t0) / 1000f;
            float core = dpf(52);

            // quầng sáng mềm phía sau
            glow.setShader(new RadialGradient(cx, cy, r, new int[]{(c1 & 0x00FFFFFF) | 0x55000000, 0x00000000}, null, Shader.TileMode.CLAMP));
            cv.drawCircle(cx, cy, r, glow);

            if (mode == MODE_PULSE) {
                // 3 vòng sóng lan ra từ logo, mờ dần
                for (int i = 0; i < 3; i++) {
                    float p = ((t / 2.4f) + i / 3f) % 1f;
                    float rr = core + (r - core - dpf(4)) * p;
                    int alpha = (int) (200 * (1 - p) * colorMix);
                    ring.setStrokeWidth(dpf(2.2f) * (1.3f - p));
                    ring.setColor((i % 2 == 0 ? c1 : c2) & 0x00FFFFFF | (alpha << 24));
                    cv.drawCircle(cx, cy, rr, ring);
                }
            } else {
                // vòng cung xoay quanh logo
                float rr = core + dpf(18);
                RectF box = new RectF(cx - rr, cy - rr, cx + rr, cy + rr);
                ring.setStrokeWidth(dpf(4));
                ring.setColor(0x22FFFFFF);
                cv.drawCircle(cx, cy, rr, ring);
                arc.setStrokeWidth(dpf(4));
                arc.setShader(new LinearGradient(cx - rr, cy, cx + rr, cy, c1, c2, Shader.TileMode.CLAMP));
                float sweep = 70 + 60 * (float) Math.sin(t * 2.2f);
                cv.drawArc(box, (t * 300) % 360, sweep, false, arc);
            }

            // đĩa nền + logo
            cv.drawCircle(cx, cy, core + dpf(6), disc);
            if (logo != null) {
                int s = (int) core;
                logo.setBounds((int) cx - s, (int) cy - s, (int) cx + s, (int) cy + s);
                logo.draw(cv);
            }
            if (isShown()) postInvalidateOnAnimation();
        }
    }
}
