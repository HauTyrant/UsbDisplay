namespace UsbDisplay;

/// <summary>Quyết định màn hình nguồn, độ phân giải, fps, codec, encoder, bitrate cho một phiên.</summary>
public static class Planner
{
    /// <summary>Tự thêm mode còn thiếu vào driver ảo (hiện hộp thoại UAC). Tắt khi chạy kiểm thử không có người.</summary>
    public static bool AutoAddMode = true;
    /// <summary>Mode người dùng đã từ chối cấp quyền trong lần chạy này -> không hỏi lại.</summary>
    static readonly HashSet<(int, int, int)> Declined = new();

    static (int w, int h, int hz) BestExact(IEnumerable<(int w, int h, int hz)> modes, int w, int h, int wantHz)
        => modes.Where(m => m.w == w && m.h == h && m.hz <= wantHz + 1).OrderByDescending(m => m.hz).FirstOrDefault();

    public static StreamPlan Make(DeviceHello h, Settings settings, HashSet<string> encoders, string ffmpeg, Action<string> log)
    {
        var s = settings;
        // Màn hình ảo bị tắt khi phiên trước kết thúc -> bật lại (đúng vị trí + mode cũ) trước khi chọn màn hình
        try { VirtualScreen.Restore(s.Monitor, log); } catch (Exception e) { log("Bật lại màn hình ảo lỗi: " + e.Message); }
        var outputs = Displays.Enumerate();
        if (outputs.Count == 0) throw new Exception("Không tìm thấy màn hình nào qua DXGI");
        // "auto" (mặc định) = luôn xuất ra màn hình ảo (mở rộng), không tự lùi về nhân bản màn hình chính
        OutputInfo mon = s.Monitor == "auto"
            ? outputs.FirstOrDefault(o => o.IsVirtual)
            : outputs.FirstOrDefault(o => o.DeviceName == s.Monitor);
        if (mon == null && s.Monitor == "auto")
            throw new Exception("Chưa có màn hình ảo – hãy cài Virtual Display Driver (Cài đặt → Driver màn hình ảo), hoặc chọn nhân bản một màn hình có sẵn trong Cài đặt → Màn hình");
        if (mon == null) throw new Exception("Màn hình đã chọn không còn tồn tại – bấm Quét lại");

        int devW = s.Portrait ? h.Height : h.Width;
        int devH = s.Portrait ? h.Width : h.Height;
        int wantHz = s.Fps > 0 ? s.Fps : (int)Math.Round(h.Refresh);

        if (s.MatchMode && mon.IsVirtual)
        {
            var modes = Displays.Modes(mon.DeviceName);
            var cand = BestExact(modes, devW, devH, wantHz);

            // Thiếu đúng độ phân giải của thiết bị (hoặc thiếu tần số) -> tự thêm vào driver ảo (1 lần xin quyền admin cho mỗi mode mới)
            bool missingRes = cand == default, missingHz = !missingRes && cand.hz < wantHz - 1;
            if ((missingRes || missingHz) && AutoAddMode && Vdd.IsInstalled && !Declined.Contains((devW, devH, wantHz)))
            {
                log($"Driver ảo chưa có {devW}×{devH} @ {wantHz}Hz – đang thêm (Windows sẽ hỏi quyền quản trị, hãy bấm Yes)…");
                var (ok, msg) = Vdd.AddModeElevated(devW, devH, wantHz);
                log(msg);
                if (ok)
                {
                    // driver vừa khởi động lại: màn hình ảo có thể đổi tên (DISPLAYn) -> tìm lại
                    for (int i = 0; i < 20; i++)
                    {
                        Thread.Sleep(500);
                        outputs = Displays.Enumerate();
                        var v = outputs.FirstOrDefault(o => o.IsVirtual);
                        if (v != null && BestExact(Displays.Modes(v.DeviceName), devW, devH, wantHz) != default) { mon = v; break; }
                    }
                    mon = outputs.FirstOrDefault(o => o.DeviceName == mon.DeviceName) ?? outputs.FirstOrDefault(o => o.IsVirtual) ?? mon;
                    modes = Displays.Modes(mon.DeviceName);
                    cand = BestExact(modes, devW, devH, wantHz);
                }
                else Declined.Add((devW, devH, wantHz)); // không hỏi lại trong lần chạy này
            }

            if (cand == default)
            {
                // Dự phòng: mode có tỉ lệ khung gần nhất (ít viền đen nhất), ưu tiên độ phân giải gần thiết bị và tần số cao
                double ar = (double)devW / devH;
                cand = modes.Where(m => m.hz <= wantHz + 1 && m.hz >= 30)
                            .OrderBy(m => Math.Round(Math.Abs(Math.Log((double)m.w / m.h / ar)), 2))
                            .ThenBy(m => Math.Abs((long)m.w * m.h - (long)devW * devH))
                            .ThenByDescending(m => m.hz)
                            .FirstOrDefault();
                if (cand != default)
                    log($"Driver ảo chưa có {devW}×{devH}: tạm dùng {cand.w}×{cand.h} (tỉ lệ gần nhất) – sẽ có viền đen. Bấm \"Thêm độ phân giải…\" để hiển thị kín màn hình.");
            }

            if (cand != default)
            {
                var cur = Displays.CurrentMode(mon.DeviceName);
                if (cur == null || cur.Value != cand)
                {
                    log($"Đặt {mon.DeviceName} = {cand.w}×{cand.h} @ {cand.hz}Hz");
                    var err = Displays.SetMode(mon.DeviceName, cand.w, cand.h, cand.hz);
                    if (err != null) log("Không đổi được mode: " + err);
                    Thread.Sleep(1500);
                    outputs = Displays.Enumerate();
                    mon = outputs.FirstOrDefault(o => o.DeviceName == mon.DeviceName) ?? mon;
                }
                if (cand.w == devW && cand.h == devH && cand.hz < wantHz - 1)
                    log($"Driver ảo chỉ có tối đa {cand.hz}Hz ở độ phân giải này (thiết bị chạy {wantHz}Hz).");
            }
        }
        else if (!mon.IsVirtual)
        {
            log("Đang NHÂN BẢN màn hình " + mon.DeviceName + " (không phải màn hình ảo).");
        }

        int fps = Math.Max(1, Math.Min(wantHz, Math.Max(mon.RefreshHz, 24)));
        // Kích thước luồng = mode thật của màn hình (pixel vật lý, không bị ảnh hưởng bởi scale DPI)
        var curMode = Displays.CurrentMode(mon.DeviceName);
        int w = curMode?.w ?? mon.Bounds.Width, hgt = curMode?.h ?? mon.Bounds.Height;
        if (mon.Bounds.Width != w || mon.Bounds.Height != hgt)
        {
            log($"Cảnh báo: toạ độ desktop {mon.Bounds.Width}×{mon.Bounds.Height} khác mode {w}×{hgt} (DPI) – hiệu chỉnh vùng cảm ứng.");
            mon.Bounds = new System.Drawing.Rectangle(mon.Bounds.X, mon.Bounds.Y, w, hgt);
        }

        // ----- chọn encoder / codec -----
        string family = s.Encoder;
        if (family == "auto")
        {
            family = mon.VendorId switch { 0x10DE => "nvenc", 0x1002 => "amf", 0x8086 => "qsv", _ => "sw" };
            if (!encoders.Contains($"h264_{family}") && !encoders.Contains($"hevc_{family}")) family = "sw";
        }
        bool Has(string codec) => encoders.Contains(FfmpegEncoder.EncoderName(family, codec));

        string codec = s.Codec;
        if (codec == "auto")
        {
            bool hevcDevOk = h.CodecUsable("hevc");
            bool h264SizeOk = (h.Codecs?["h264"]?["sizeOk"]?.GetValue<bool>() ?? true) && w <= 4096 && hgt <= 4096;
            // HEVC: chất lượng tốt hơn ~30-40% cùng bitrate, hỗ trợ độ phân giải lớn; phần mềm thì H.264 nhanh hơn
            codec = family != "sw" && hevcDevOk && Has("hevc") ? "hevc" : "h264";
            if (codec == "h264" && !h264SizeOk && hevcDevOk && Has("hevc")) codec = "hevc";
        }
        if (!Has(codec))
        {
            string other = codec == "hevc" ? "h264" : "hevc";
            if (Has(other)) { log($"Encoder {family} không hỗ trợ {codec}, dùng {other}."); codec = other; }
            else if (family != "sw") { log($"Encoder {family} không dùng được, chuyển sang CPU."); family = "sw"; codec = "h264"; }
        }

        int kbps = s.BitrateMbps > 0
            ? s.BitrateMbps * 1000
            : (int)Math.Clamp((long)w * hgt * fps * (codec == "hevc" ? 0.06 : 0.09) / 1000.0, 8000, 120000);

        return new StreamPlan
        {
            Output = mon,
            Width = w,
            Height = hgt,
            ShowStats = s.ShowStats,
            Encoder = new EncoderOptions
            {
                FfmpegPath = ffmpeg,
                AdapterIndex = mon.AdapterIndex,
                OutputIndex = mon.OutputIndex,
                Fps = fps,
                Codec = codec,
                Family = family,
                BitrateKbps = kbps,
                DrawMouse = s.Cursor,
            },
        };
    }
}
