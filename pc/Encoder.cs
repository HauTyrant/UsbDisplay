using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace UsbDisplay;

public sealed class EncoderOptions
{
    public string FfmpegPath;
    public int AdapterIndex;
    public int OutputIndex;
    public int Fps;
    public string Codec = "h264";      // h264 | hevc
    public string Family = "nvenc";    // nvenc | amf | qsv | sw
    public int BitrateKbps = 30000;
    public bool DrawMouse = true;
}

/// <summary>
/// Chụp màn hình bằng ffmpeg ddagrab (Desktop Duplication, frame nằm trên GPU) và mã hoá bằng
/// encoder phần cứng (NVENC / AMF / QuickSync) – không copy về RAM.
/// Đầu ra FLV qua stdout được tách thành từng access unit (Annex-B) ngay khi encoder trả gói,
/// nên không phải chờ frame kế tiếp để biết ranh giới frame (tránh +1 frame trễ).
/// </summary>
public sealed class FfmpegEncoder : IDisposable
{
    public delegate void PacketHandler(byte[] annexB, long ptsUs, bool key, bool config);

    public event PacketHandler Packet;
    public event Action<string> Log;
    public event Action<int> Exited;

    readonly EncoderOptions _o;
    Process _p;
    volatile bool _disposed;
    int _nalLengthSize = 4;

    public FfmpegEncoder(EncoderOptions o) => _o = o;

    public static string FindFfmpeg()
    {
        var c = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin", "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            if (dir.Length > 0) c.Add(Path.Combine(dir.Trim('"'), "ffmpeg.exe"));
        return c.FirstOrDefault(File.Exists);
    }

    public static string EncoderName(string family, string codec) => family switch
    {
        "sw" => codec == "hevc" ? "libx265" : "libx264",
        _ => $"{codec}_{family}",
    };

    public static string BuildArgs(EncoderOptions o)
    {
        int fps = Math.Max(o.Fps, 1);
        // ddagrab ngủ theo bộ hẹn giờ 15,6 ms của Windows nên ở framerate = Hz nó lỡ nhịp (144 -> ~80 fps).
        // Đặt trần 2x + dup_frames=0: frame được lấy NGAY khi DWM vẽ xong, tối đa = tần số quét thật.
        double mult = double.TryParse(Environment.GetEnvironmentVariable("USBDISPLAY_CAPMULT"),
            System.Globalization.NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? m : 2.0;
        int capFps = (int)Math.Round(fps * mult);
        // Encoder chia ngân sách bit theo capFps -> nhân bitrate tương ứng để bitrate thực ≈ BitrateKbps
        long br = (long)o.BitrateKbps * capFps / fps;
        // VBV nhỏ (~3 frame thật) => kích thước frame đều, không có "cục" dữ liệu lớn gây trễ đường truyền
        long buf = Math.Max((long)o.BitrateKbps * 3 / fps, 500);
        var a = new StringBuilder();
        a.Append("-hide_banner -loglevel warning -nostdin -nostats ");
        a.Append($"-init_hw_device d3d11va=cap:{o.AdapterIndex} ");
        if (o.Family == "qsv") a.Append("-init_hw_device qsv=qs@cap ");
        a.Append("-filter_hw_device cap ");

        var f = new StringBuilder();
        f.Append($"ddagrab=output_idx={o.OutputIndex}:framerate={capFps}:dup_frames=0:draw_mouse={(o.DrawMouse ? 1 : 0)}");
        // Chặn trần ~fps/0.85: bỏ frame đến quá sớm (vd. con trỏ chuột cập nhật 1000 Hz) để decoder thiết bị
        // không bị dồn. select quyết định ngay trên từng frame (không giữ lại frame nào) => không thêm độ trễ.
        double minGap = 0.85 / fps;
        f.Append($",select='isnan(prev_selected_t)+gte(t-prev_selected_t,{minGap.ToString("0.######", CultureInfo.InvariantCulture)})'");
        if (o.Family == "qsv") f.Append(",hwmap=derive_device=qsv,format=qsv,vpp_qsv=format=nv12");
        if (o.Family == "sw") f.Append(",hwdownload,format=bgra");
        a.Append($"-filter_complex \"{f}[v]\" -map \"[v]\" -an -sn -fps_mode passthrough ");

        string enc = EncoderName(o.Family, o.Codec);
        a.Append($"-c:v {enc} ");
        string rc = $"-b:v {br}k -maxrate {br}k -bufsize {buf}k -g 999999 ";
        switch (o.Family)
        {
            case "nvenc":
                a.Append("-preset p1 -tune ull -zerolatency 1 -delay 0 -rc cbr -rc-lookahead 0 -no-scenecut 1 -bf 0 -forced-idr 1 ");
                break;
            case "amf":
                a.Append("-usage ultralowlatency -quality speed -rc cbr ");
                if (o.Codec == "h264") a.Append("-bf 0 ");
                break;
            case "qsv":
                a.Append("-preset veryfast -async_depth 1 -look_ahead 0 -bf 0 -low_delay_brc 1 ");
                break;
            default:
                if (o.Codec == "hevc")
                    a.Append("-preset ultrafast -tune zerolatency -pix_fmt yuv420p -x265-params bframes=0 ");
                else
                    a.Append("-preset ultrafast -tune zerolatency -pix_fmt yuv420p -bf 0 ");
                break;
        }
        a.Append(rc);
        a.Append("-f flv -flvflags no_duration_filesize -flush_packets 1 pipe:1");
        return a.ToString();
    }

    public void Start()
    {
        string args = BuildArgs(_o);
        Log?.Invoke("ffmpeg " + args);
        var psi = new ProcessStartInfo(_o.FfmpegPath, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true,
        };
        _p = Process.Start(psi)!;
        try { _p.PriorityClass = ProcessPriorityClass.High; } catch { }

        var err = new Thread(() =>
        {
            try
            {
                string line;
                while ((line = _p.StandardError.ReadLine()) != null)
                    if (line.Trim().Length > 0) Log?.Invoke("[ffmpeg] " + line);
            }
            catch { }
        }) { IsBackground = true, Name = "ffmpeg-stderr" };
        err.Start();

        var rd = new Thread(ReadLoop) { IsBackground = true, Name = "ffmpeg-flv", Priority = ThreadPriority.Highest };
        rd.Start();
    }

    void ReadLoop()
    {
        int exitCode = -1;
        try
        {
            var s = _p.StandardOutput.BaseStream;
            var hdr = new byte[9];
            s.ReadExactly(hdr);
            if (hdr[0] != 'F' || hdr[1] != 'L' || hdr[2] != 'V') throw new InvalidDataException("Không phải FLV");
            int dataOffset = BE32(hdr, 5);
            Skip(s, dataOffset - 9 + 4); // + PreviousTagSize0

            var th = new byte[11];
            var tail = new byte[4];
            byte[] data = new byte[1 << 20];
            while (!_disposed)
            {
                s.ReadExactly(th);
                int type = th[0] & 0x1F;
                int size = (th[1] << 16) | (th[2] << 8) | th[3];
                long ts = (uint)((th[7] << 24) | (th[4] << 16) | (th[5] << 8) | th[6]);
                if (data.Length < size) data = new byte[Math.Max(size, data.Length * 2)];
                s.ReadExactly(data, 0, size);
                s.ReadExactly(tail);
                if (type == 9 && size > 0) HandleVideoTag(data, size, ts);
            }
        }
        catch (EndOfStreamException) { }
        catch (Exception e) { if (!_disposed) Log?.Invoke("Lỗi đọc luồng ffmpeg: " + e.Message); }
        try { _p.WaitForExit(2000); exitCode = _p.HasExited ? _p.ExitCode : -1; } catch { }
        if (!_disposed) Exited?.Invoke(exitCode);
    }

    static void Skip(Stream s, int n)
    {
        if (n <= 0) return;
        var b = new byte[n];
        s.ReadExactly(b);
    }

    static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

    void HandleVideoTag(byte[] d, int size, long tsMs)
    {
        int b0 = d[0];
        int frameType = (b0 >> 4) & 0x07;
        bool key = frameType == 1;
        int off;
        bool isConfig;
        bool isHevc;
        if ((b0 & 0x80) != 0)
        {
            // Enhanced FLV (ffmpeg >= 6.1 dùng cho HEVC/AV1): [hdr][FourCC]...
            int pktType = b0 & 0x0F;
            string fourcc = Encoding.ASCII.GetString(d, 1, 4);
            isHevc = fourcc == "hvc1";
            off = 5;
            if (pktType == 0) isConfig = true;            // SequenceStart
            else if (pktType == 1) { isConfig = false; off += 3; } // CodedFrames (+CTS)
            else if (pktType == 3) isConfig = false;      // CodedFramesX
            else return;
        }
        else
        {
            int codecId = b0 & 0x0F; // 7 = AVC, 12 = HEVC (mở rộng không chuẩn)
            isHevc = codecId == 12;
            int avcPacketType = d[1];
            off = 5; // + 3 byte composition time
            if (avcPacketType == 0) isConfig = true;
            else if (avcPacketType == 1) isConfig = false;
            else return;
        }

        if (isConfig)
        {
            var annexB = isHevc ? HvccToAnnexB(d, off, size - off) : AvccToAnnexB(d, off, size - off);
            if (annexB.Length > 0) Packet?.Invoke(annexB, tsMs * 1000, false, true);
        }
        else
        {
            var annexB = LengthPrefixedToAnnexB(d, off, size - off);
            if (annexB.Length > 0) Packet?.Invoke(annexB, tsMs * 1000, key, false);
        }
    }

    static readonly byte[] StartCode = { 0, 0, 0, 1 };

    byte[] LengthPrefixedToAnnexB(byte[] d, int off, int len)
    {
        int end = off + len;
        // tính trước kích thước (start code 4 byte thay cho độ dài n byte)
        int total = 0, p = off;
        while (p + _nalLengthSize <= end)
        {
            int n = ReadN(d, p, _nalLengthSize);
            p += _nalLengthSize;
            if (n <= 0 || p + n > end) break;
            total += 4 + n;
            p += n;
        }
        var outBuf = new byte[total];
        int w = 0;
        p = off;
        while (p + _nalLengthSize <= end && w < total)
        {
            int n = ReadN(d, p, _nalLengthSize);
            p += _nalLengthSize;
            if (n <= 0 || p + n > end) break;
            Buffer.BlockCopy(StartCode, 0, outBuf, w, 4);
            Buffer.BlockCopy(d, p, outBuf, w + 4, n);
            w += 4 + n;
            p += n;
        }
        return outBuf;
    }

    static int ReadN(byte[] d, int p, int n)
    {
        int v = 0;
        for (int i = 0; i < n; i++) v = (v << 8) | d[p + i];
        return v;
    }

    byte[] AvccToAnnexB(byte[] d, int off, int len)
    {
        // AVCDecoderConfigurationRecord
        if (len < 7) return Array.Empty<byte>();
        var ms = new MemoryStream();
        _nalLengthSize = (d[off + 4] & 0x03) + 1;
        int p = off + 5;
        int numSps = d[p++] & 0x1F;
        for (int i = 0; i < numSps; i++)
        {
            int n = (d[p] << 8) | d[p + 1]; p += 2;
            ms.Write(StartCode); ms.Write(d, p, n); p += n;
        }
        int numPps = d[p++];
        for (int i = 0; i < numPps; i++)
        {
            int n = (d[p] << 8) | d[p + 1]; p += 2;
            ms.Write(StartCode); ms.Write(d, p, n); p += n;
        }
        return ms.ToArray();
    }

    byte[] HvccToAnnexB(byte[] d, int off, int len)
    {
        // HEVCDecoderConfigurationRecord
        if (len < 23) return Array.Empty<byte>();
        var ms = new MemoryStream();
        _nalLengthSize = (d[off + 21] & 0x03) + 1;
        int numArrays = d[off + 22];
        int p = off + 23;
        for (int a = 0; a < numArrays; a++)
        {
            p++; // array_completeness + NAL type
            int count = (d[p] << 8) | d[p + 1]; p += 2;
            for (int i = 0; i < count; i++)
            {
                int n = (d[p] << 8) | d[p + 1]; p += 2;
                ms.Write(StartCode); ms.Write(d, p, n); p += n;
            }
        }
        return ms.ToArray();
    }

    public void Dispose()
    {
        _disposed = true;
        try { if (_p != null && !_p.HasExited) _p.Kill(true); } catch { }
        try { _p?.Dispose(); } catch { }
    }

    // ---------------- Dò encoder ----------------

    /// <summary>Thử mã hoá 1 frame với từng encoder để biết encoder nào dùng được trên máy này.</summary>
    public static HashSet<string> ProbeEncoders(string ffmpeg, Action<string> log)
    {
        var ok = new HashSet<string>();
        var names = new[] { "h264_nvenc", "hevc_nvenc", "h264_amf", "hevc_amf", "h264_qsv", "hevc_qsv", "libx264", "libx265" };
        string list = RunCapture(ffmpeg, "-hide_banner -encoders", 15000);
        string filters = RunCapture(ffmpeg, "-hide_banner -filters", 15000);
        if (!filters.Contains("ddagrab"))
            log?.Invoke("CẢNH BÁO: bản ffmpeg này không có filter ddagrab (cần ffmpeg >= 6.0 build cho Windows).");
        Parallel.ForEach(names, n =>
        {
            if (!list.Contains(" " + n + " ")) return;
            string fmt = n.Contains("qsv") ? "-pix_fmt nv12 " : "";
            var r = RunCode(ffmpeg, $"-hide_banner -loglevel error -f lavfi -i color=c=black:s=1280x720:r=30 -frames:v 2 {fmt}-c:v {n} -f null -", 20000);
            if (r == 0) lock (ok) ok.Add(n);
        });
        return ok;
    }

    static string RunCapture(string exe, string args, int timeout)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
            var errTask = p.StandardError.ReadToEndAsync();
            string s = p.StandardOutput.ReadToEnd();
            p.WaitForExit(timeout);
            return s + errTask.Result;
        }
        catch { return ""; }
    }

    static int RunCode(string exe, string args, int timeout)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeout)) { try { p.Kill(true); } catch { } return -1; }
            return p.ExitCode;
        }
        catch { return -1; }
    }
}
