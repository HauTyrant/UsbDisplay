package com.usbdisplay;

import android.Manifest;
import android.app.Activity;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.media.projection.MediaProjectionConfig;
import android.media.projection.MediaProjectionManager;
import android.os.Build;
import android.os.Bundle;
import android.widget.Toast;

import java.util.ArrayList;

/**
 * Màn hình trong suốt chỉ để xin quyền quay màn hình (MediaProjection) khi PC bắt đầu "Chiếu điện thoại lên PC".
 * PC mở bằng: adb shell am start -n com.usbdisplay/.MirrorActivity
 * Người dùng bấm "Bắt đầu" trên điện thoại -> MirrorService (dịch vụ nền) quay + mã hoá + gửi qua USB.
 */
public final class MirrorActivity extends Activity {
    private static final int REQ_PERM = 1, REQ_CAPTURE = 2;

    @Override
    protected void onCreate(Bundle b) {
        super.onCreate(b);
        if (MirrorService.isCapturing()) {
            // đã có quyền từ lần trước (dịch vụ còn chạy) -> PC chỉ cần kết nối lại
            finish();
            return;
        }
        ArrayList<String> need = new ArrayList<>();
        if (Build.VERSION.SDK_INT >= 23) {
            // âm thanh hệ thống (Android 10+) cần quyền ghi âm
            if (Build.VERSION.SDK_INT >= 29 && checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED)
                need.add(Manifest.permission.RECORD_AUDIO);
            if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
                need.add(Manifest.permission.POST_NOTIFICATIONS);
        }
        if (!need.isEmpty()) requestPermissions(need.toArray(new String[0]), REQ_PERM);
        else askCapture();
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        if (requestCode == REQ_PERM) askCapture();
    }

    private void askCapture() {
        MediaProjectionManager mpm = (MediaProjectionManager) getSystemService(Context.MEDIA_PROJECTION_SERVICE);
        Intent i;
        if (Build.VERSION.SDK_INT >= 34) {
            // chỉ cho chọn "toàn màn hình" (không chọn 1 ứng dụng) – PC cần toàn bộ màn hình
            i = mpm.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay());
        } else {
            i = mpm.createScreenCaptureIntent();
        }
        try {
            startActivityForResult(i, REQ_CAPTURE);
        } catch (Exception e) {
            Toast.makeText(this, "Không mở được hộp thoại quay màn hình: " + e.getMessage(), Toast.LENGTH_LONG).show();
            MirrorService.reportDenied(this, "Không mở được hộp thoại quay màn hình");
            finish();
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        if (requestCode != REQ_CAPTURE) return;
        if (resultCode == RESULT_OK && data != null) {
            Intent svc = new Intent(this, MirrorService.class)
                    .setAction(MirrorService.ACTION_START)
                    .putExtra(MirrorService.EXTRA_CODE, resultCode)
                    .putExtra(MirrorService.EXTRA_DATA, data);
            if (Build.VERSION.SDK_INT >= 26) startForegroundService(svc);
            else startService(svc);
        } else {
            MirrorService.reportDenied(this, "Người dùng đã từ chối quay màn hình trên điện thoại");
        }
        finish();
    }
}
