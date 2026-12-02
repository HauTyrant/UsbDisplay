package com.usbdisplay;

/**
 * Giao thức nhị phân giữa PC và thiết bị (big-endian).
 *
 * Mỗi gói: [u8 type][u32 length][payload(length)]
 *
 * PC -> thiết bị:
 *   JSON  (1): UTF-8 JSON, ví dụ {"type":"config","codec":"hevc","width":2400,"height":1080,"fps":120}
 *   VIDEO (2): [i64 ptsUs][u8 flags][Annex-B NAL units]   flags: 1 = keyframe, 2 = codec config (VPS/SPS/PPS)
 *   PING  (3): [i64 t] -> thiết bị trả PONG với cùng payload
 *   AUDIO (4): PCM 16-bit little-endian stereo xen kẽ, tần số mẫu theo JSON {"type":"audio","enabled":true,"rate":48000,"channels":2}
 *
 * Thiết bị -> PC:
 *   JSON  (1): hello / stats / restart
 *   TOUCH (2): [u8 action][u8 actionPointerId][u8 count] count x ([u8 id][f32 x][f32 y][f32 pressure])
 *              action = MotionEvent.getActionMasked(); x,y chuẩn hoá 0..1
 *   PONG  (3): payload của PING
 *   MOUSE (4): [u8 kind][f32 x][f32 y][i32 buttons][f32 vscroll][f32 hscroll]   kind: 0 = move/buttons, 1 = scroll
 */
final class Protocol {
    private Protocol() {}

    static final String SOCKET_NAME = "usbdisplay";
    static final int PROTOCOL_VERSION = 1;

    // PC -> device
    static final int T_JSON = 1;
    static final int T_VIDEO = 2;
    static final int T_PING = 3;
    static final int T_AUDIO = 4;

    // device -> PC
    static final int D_JSON = 1;
    static final int D_TOUCH = 2;
    static final int D_PONG = 3;
    static final int D_MOUSE = 4;
    /** PCM 16-bit little-endian mono 48 kHz (~10 ms/gói) từ micro tablet, khi PC gửi {"type":"mic","enabled":true,"source":"voice|raw|tone"}. */
    static final int D_MIC = 5;

    static final int FLAG_KEY = 1;
    static final int FLAG_CONFIG = 2;

    static long readLong(byte[] b, int o) {
        return ((long) (b[o] & 0xff) << 56) | ((long) (b[o + 1] & 0xff) << 48)
                | ((long) (b[o + 2] & 0xff) << 40) | ((long) (b[o + 3] & 0xff) << 32)
                | ((long) (b[o + 4] & 0xff) << 24) | ((long) (b[o + 5] & 0xff) << 16)
                | ((long) (b[o + 6] & 0xff) << 8) | ((long) (b[o + 7] & 0xff));
    }
}
