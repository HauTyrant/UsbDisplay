namespace UsbDisplay;

/// <summary>Quyết định màn hình nguồn, độ phân giải, fps, codec, encoder, bitrate cho một phiên.</summary>
public static class Planner
{
    public static StreamPlan Make(DeviceHello h, Settings settings, HashSet<string> encoders, string ffmpeg, Action<string> log)
    {
        var s = settings;
        // Màn hình ảo bị tắt khi phiên trước kết thúc -> bật lại (đúng vị trí + mode cũ) trước khi chọn màn hình
        try { VirtualScreen.Restore(s.Monitor, log); } catch (Exception e) { log("Bật lại màn hình ảo lỗi: " + e.Message); }
        var outputs = Displays.Enumerate();
        if (outputs.Count == 0) throw new Exception("Không tìm thấy màn hình nào qua DXGI");
        OutputInfo mon = s.Monitor == "auto"
            ? outputs.FirstOrDefault(o => o.IsVirtual) ?? outputs.FirstOrDefault(o => o.IsPrimary) ?? outputs[0]
            : outputs.FirstOrDefault(o => o.DeviceName == s.Monitor);
        if (mon == null) throw new Exception("Màn hình đã chọn không còn tồn tại – bấm Quét lại");

        int devW = s.Portrait ? h.Height : h.Width;
        int devH = s.Portrait ? h.Width : h.Height;
        int wantHz = s.Fps > 0 ? s.Fps : (int)Math.Round(h.Refresh);

        if (s.MatchMode && mon.IsVirtual)
        {
            var modes = Displays.Modes(mon.DeviceName);
            var cur = Displays.CurrentMode(mon.DeviceName);
            var cand = modes.Where(m => m.w == devW && m.h == devH && m.hz <= wantHz + 1)
                            .OrderByDescending(m => m.hz).FirstOrDefault();
            if (cand == default)
            {
                log($"Driver ảo chưa có mode {devW}×{devH}. Bấm \"Thêm mode của thiết bị vào driver ảo…\" rồi Bắt đầu lại. Tạm dùng {mon.Bounds.Width}×{mon.Bounds.Height}.");
            }
            else
            {
                if (cur == null || cur.Value != cand)
                {
                    log($"Đặt {mon.DeviceName} = {cand.w}×{cand.h} @ {cand.hz}Hz");
                    var err = Displays.SetMode(mon.DeviceName, cand.w, cand.h, cand.hz);
                    if (err != null) log("Không đổi được mode: " + err);
                    Thread.Sleep(1500);
                    outputs = Displays.Enumerate();
                    mon = outputs.FirstOrDefault(o => o.DeviceName == mon.DeviceName) ?? mon;
                }
                if (cand.hz < wantHz - 1)
                    log($"Driver ảo chỉ có tối đa {cand.hz}Hz ở độ phân giải này (thiết bị hỗ trợ {wantHz}Hz) – dùng nút \"Thêm mode…\" để bổ sung.");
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
