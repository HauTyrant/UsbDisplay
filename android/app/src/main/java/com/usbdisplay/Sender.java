package com.usbdisplay;

import org.json.JSONObject;

import java.io.IOException;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.LinkedBlockingQueue;

/** Luồng gửi riêng để UI thread (cảm ứng) không bao giờ bị chặn bởi I/O. */
final class Sender extends Thread {
    private final OutputStream out;
    private final LinkedBlockingQueue<byte[]> queue = new LinkedBlockingQueue<>();
    private volatile boolean running = true;

    Sender(OutputStream out) {
        super("sender");
        this.out = out;
        setPriority(Thread.MAX_PRIORITY);
    }

    void send(int type, byte[] payload, int len) {
        if (!running) return;
        byte[] p = new byte[5 + len];
        p[0] = (byte) type;
        p[1] = (byte) (len >>> 24);
        p[2] = (byte) (len >>> 16);
        p[3] = (byte) (len >>> 8);
        p[4] = (byte) len;
        System.arraycopy(payload, 0, p, 5, len);
        queue.offer(p);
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
                // gom các gói đang chờ (vd. nhiều sự kiện cảm ứng) rồi flush một lần
                byte[] more;
                while ((more = queue.poll()) != null) out.write(more);
                out.flush();
            }
        } catch (InterruptedException | IOException ignored) {
        }
    }
}
