package com.usbdisplay;

import org.json.JSONObject;

import java.io.IOException;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.atomic.AtomicLong;

/** Luồng gửi riêng để UI thread (cảm ứng) không bao giờ bị chặn bởi I/O. */
final class Sender extends Thread {
    private final OutputStream out;
    private final LinkedBlockingQueue<byte[]> queue = new LinkedBlockingQueue<>();
    private final AtomicLong pending = new AtomicLong();
    private volatile boolean running = true;

    Sender(OutputStream out) {
        super("sender");
        this.out = out;
        setPriority(Thread.MAX_PRIORITY);
    }

    /** Tạo mảng gói có sẵn 5 byte đầu [type][len]; payload (len byte) ghi từ vị trí 5. */
    static byte[] newPacket(int type, int len) {
        byte[] p = new byte[5 + len];
        p[0] = (byte) type;
        p[1] = (byte) (len >>> 24);
        p[2] = (byte) (len >>> 16);
        p[3] = (byte) (len >>> 8);
        p[4] = (byte) len;
        return p;
    }

    void send(int type, byte[] payload, int len) {
        if (!running) return;
        byte[] p = newPacket(type, len);
        System.arraycopy(payload, 0, p, 5, len);
        sendPacket(p);
    }

    /** Gửi gói đã tạo bằng newPacket (tránh chép thêm lần nữa với gói video lớn). */
    void sendPacket(byte[] full) {
        if (!running) return;
        pending.addAndGet(full.length);
        queue.offer(full);
    }

    /** Số byte đang chờ gửi – PC đọc chậm thì tăng dần. */
    long pendingBytes() {
        return pending.get();
    }

    void sendJson(JSONObject o) {
        byte[] b = o.toString().getBytes(StandardCharsets.UTF_8);
        send(Protocol.D_JSON, b, b.length);
    }

    void close() {
        running = false;
        interrupt();
    }

    @Override
    public void run() {
        try {
            while (running) {
                byte[] p = queue.take();
                out.write(p);
                pending.addAndGet(-p.length);
                // gom các gói đang chờ (vd. nhiều sự kiện cảm ứng) rồi flush một lần
                byte[] more;
                while ((more = queue.poll()) != null) {
                    out.write(more);
                    pending.addAndGet(-more.length);
                }
                out.flush();
            }
        } catch (InterruptedException | IOException ignored) {
        }
    }
}
