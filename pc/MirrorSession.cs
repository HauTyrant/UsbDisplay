using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UsbDisplay;

public sealed class MirrorOptions
{
    public string Codec = "h264";     // h264 / hevc (HEVC cần "HEVC Video Extensions" trên Windows)
    public int MaxSize = -1;          // -1 = tự động (vừa màn hình PC lớn nhất + sức bộ mã hoá), 0 = gốc, >0 = cạnh dài tối đa
    public int Fps = 0;               // 0 = theo tần số quét của điện thoại
    public int BitrateMbps = 0;       // 0 = tự động
    public bool Audio = true;         // truyền âm thanh điện thoại (Android 10+)
    public string AudioDevice;        // null = loa mặc định của Windows; id thiết bị phát
    public int AudioBufferMs = 40;
    public bool SkipConsent;          // cấp sẵn quyền quay màn hình qua adb (không hiện hộp thoại trên điện thoại)
    public bool LegacyCapture;        // ép dùng MediaProjection (chia sẻ màn hình của Android) thay vì quay bằng adb
    public JsonObject Extra;          // tham số thêm cho bộ mã hoá điện thoại (kiểm thử: opRate, latency, vendor{})
}

public sealed class MirrorStats
{
    public double Fps, RecvFps, PhoneFps, Mbps, RttMs;
    public double LatencyMs, LatencyMaxMs, LatencyP95Ms;   // từ lúc điện thoại dựng khung -> PC trình chiếu
    public double EncodeMs, DecodeMs;
    public int Dropped, Queue;
    public string AudioState;
    public double AudioQueueMs;
    public long AudioUnderruns;
}

public sealed class MirrorStreamInfo
{
    public string Model, Codec, Encoder;
    public int Width, Height, Fps, Bitrate;
    public int SrcWidth, SrcHeight;     // kích thước màn hình thật của điện thoại (toạ độ chạm)
    public double Refresh;
}

/// <summary>
/// Phiên "chiếu điện thoại lên PC": nhận video (H.264/HEVC) + âm thanh (PCM) từ MirrorService trên điện thoại qua adb forward.
/// Video đưa thẳng vào MirrorRenderer (giải mã + hiển thị GPU), âm thanh phát ra loa Windows qua WASAPI.
/// </summary>
public sealed class MirrorSession
{
    public const int LocalPort = 27184;
    const string Package = "com.usbdisplay";
    const int MinVersionCode = 6;
    const byte M_JSON = 1, M_VIDEO = 2, M_AUDIO = 3, M_PONG = 4;
    const byte P_JSON = 1, P_PING = 3, P_CTL = 5;

    public readonly string Serial;
    public readonly MirrorOptions Options;
    public MirrorRenderer Renderer;

    public event Action<string> Log;
    public event Action<MirrorStats> Stats;
    public event Action<MirrorStreamInfo> StreamStarted;
    /// <summary>(lý do, mất kết nối giữa chừng hay không)</summary>
    public event Action<string, bool> Ended;
    public event Action<string> Waiting;

    public string Model { get; private set; } = "";
    public bool Connected { get; private set; }
    /// <summary>Đang quay bằng quyền shell của adb (kiểu scrcpy) – điều khiển đi chung kết nối này.</summary>
    public bool ShellMode { get; private set; }
    Process _shell;

    TcpClient _client;
    NetworkStream _ns;
    readonly object _sendLock = new();
    volatile bool _stopped, _userStop;
    Thread _thread;
    System.Threading.Timer _timer;
    MicSink _audio;
    string _audioState;

    // đồng bộ đồng hồ điện thoại (ns, monotonic) với PC
    double _offsetNs = double.NaN, _bestRtt = double.MaxValue, _lastRttMs;
    long _bestAt;
    static double NowNs() => Stopwatch.GetTimestamp() * 1e9 / Stopwatch.Frequency;

    // thống kê
    readonly object _statLock = new();
    long _rxFrames, _rxBytes, _presented;
    double _decSum, _latSum, _latMax;
    int _latN;
    readonly List<double> _lats = new();
    long _statT = Stopwatch.GetTimestamp();
    JsonObject _phoneStats;

    public MirrorSession(string serial, MirrorOptions options)
    {
        Serial = serial;
        Options = options;
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "mirror-session" };
        _thread.Start();
    }

    /// <summary>Người dùng dừng: báo điện thoại tắt hẳn dịch vụ quay màn hình.</summary>
    public void Stop()
    {
        _userStop = true;
        _stopped = true;
        try { SendJson(new { type = "stop" }); } catch { }
        try { _client?.Close(); } catch { }
    }

    /// <summary>Bật/tắt âm thanh khi đang chạy.</summary>
    public void SetAudio(bool on)
    {
        Options.Audio = on;
        try { SendJson(new { type = "audio", enabled = on }); } catch { }
        if (!on) { var a = _audio; _audio = null; a?.Dispose(); }
        else if (_audio == null && Connected) StartAudioSink();
    }

    public void RequestKeyframe()
    {
        try { SendJson(new { type = "keyframe" }); } catch { }
    }

    public bool Join(int ms) => _thread?.Join(ms) ?? true;

    void Run()
    {
        string reason = "Đã dừng";
        bool lost = false;
        try
        {
            EnsureApp();
            // Android 12+: quay màn hình bằng quyền shell của adb (kiểu scrcpy) – không bị hệ thống che bàn phím /
            // thanh trạng thái như khi "chia sẻ màn hình", không cần bấm cho phép. Máy cũ hơn: MediaProjection như trước.
            int.TryParse(Adb.Shell(Serial, "getprop ro.build.version.sdk").Trim(), out int devSdk);
            ShellMode = devSdk >= 31 && !Options.LegacyCapture;
            if (ShellMode && !StartShellServer(out var why))
            {
                Log?.Invoke("Không chạy được chế độ quay bằng adb (" + why + ") – dùng cách chia sẻ màn hình của Android.");
                ShellMode = false;
            }
            JsonObject hello;
            if (ShellMode)
            {
                if (!Adb.Forward(Serial, LocalPort, "localabstract:usbdisplay_shell", out var fmsg))
                    throw new Exception("adb forward thất bại: " + fmsg);
                hello = Handshake(false);
            }
            else
            {
                if (Options.SkipConsent)
                    Adb.Shell(Serial, $"appops set {Package} PROJECT_MEDIA allow");
                if (!Adb.Forward(Serial, LocalPort, "localabstract:usbdisplay_mirror", out var fmsg))
                    throw new Exception("adb forward thất bại: " + fmsg);
                Adb.Shell(Serial, $"am start -n {Package}/.MirrorActivity");
                hello = Handshake(true);
            }
            Model = hello["model"]?.GetValue<string>() ?? "Android";
            int sdk = hello["sdk"]?.GetValue<int>() ?? 0;
            Log?.Invoke($"Điện thoại: {Model} (Android {hello["android"]}), {hello["width"]}×{hello["height"]} @ {hello["refresh"]?.GetValue<double>():0.#} Hz");
            if (Options.Audio && hello["audio"]?.GetValue<bool>() != true)
                Log?.Invoke(sdk < 29 ? "Âm thanh: cần Android 10 trở lên – chỉ truyền hình." : "Âm thanh: app chưa có quyền ghi âm – chỉ truyền hình.");

            int bitrate = Options.BitrateMbps > 0 ? Options.BitrateMbps * 1_000_000 : 0;
            var cfg = new JsonObject
            {
                ["type"] = "mirror-config",
                ["codec"] = Options.Codec,
                ["maxSize"] = Math.Max(0, Options.MaxSize),
                ["fps"] = Options.Fps,
                ["bitrate"] = bitrate,
                ["audio"] = Options.Audio,
            };
            if (Options.MaxSize < 0)
            {
                // tự động: không gửi nhiều điểm ảnh hơn màn hình lớn nhất của PC hiển thị được
                var big = System.Windows.Forms.Screen.AllScreens.OrderByDescending(s => (long)s.Bounds.Width * s.Bounds.Height).First().Bounds;
                cfg["fitW"] = big.Width;
                cfg["fitH"] = big.Height;
                cfg["perfFit"] = true;
            }
            if (Options.Extra != null) foreach (var kv in Options.Extra) cfg[kv.Key] = kv.Value?.DeepClone();
            SendJson(cfg);
            Connected = true;
            if (Options.Audio) StartAudioSink();
            _timer = new System.Threading.Timer(_ => Tick(), null, 0, 250);
            ReceiveLoop();
        }
        catch (Exception e)
        {
            if (!_stopped)
            {
                lost = Connected && e is EndOfStreamException or IOException or SocketException;
                Log?.Invoke("Chi tiết: " + e.GetType().Name + ": " + e.Message + (e.InnerException != null ? " <- " + e.InnerException.Message : ""));
                reason = lost ? "Mất kết nối với điện thoại (rút cáp, adb khởi động lại hoặc dừng chiếu trên điện thoại)" : e.Message;
            }
        }
        finally
        {
            Connected = false;
            _timer?.Dispose();
            try { _client?.Close(); } catch { }
            var a = _audio; _audio = null; a?.Dispose();
            Adb.RemoveForward(Serial, LocalPort);
            StopShellServer();
            try { Ended?.Invoke(reason, lost && !_userStop); } catch { }
        }
    }

    /// <summary>Chạy com.usbdisplay.ShellServer trên điện thoại bằng quyền shell; chờ tới khi nó mở socket.</summary>
    bool StartShellServer(out string why)
    {
        why = null;
        var pm = Adb.Shell(Serial, $"pm path {Package}", 10000);
        var apk = pm.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("package:"))?.Substring(8);
        if (string.IsNullOrEmpty(apk)) { why = "không thấy APK"; return false; }
        var psi = new ProcessStartInfo(Adb.PathOrNull!, $"-s {Serial} shell CLASSPATH={apk} app_process / com.usbdisplay.ShellServer")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        var p = Process.Start(psi)!;
        _shell = p;
        var state = new TaskCompletionSource<string>();
        bool debug = Environment.GetEnvironmentVariable("USBDISPLAY_MIRROR_DEBUG") == "1";
        p.OutputDataReceived += (_, e) =>
        {
            var l = e.Data;
            if (l == null) { state.TrySetResult("exit"); return; }
            if (l is "listening" or "busy") { state.TrySetResult(l); return; }
            if (debug || l.StartsWith("err") || l.StartsWith("audio:") || l.StartsWith("capture:")) Log?.Invoke("Điện thoại: " + l);
        };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data) && debug) Log?.Invoke("Điện thoại (stderr): " + e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!state.Task.Wait(10000)) { why = "quá thời gian khởi động"; StopShellServer(); return false; }
        switch (state.Task.Result)
        {
            case "listening": return true;
            case "busy":
                StopShellServer();
                throw new Exception("Điện thoại đang chiếu cho một cửa sổ USB Display khác – đóng cửa sổ đó rồi thử lại.");
            default:
                why = "tiến trình dừng ngay khi khởi động";
                StopShellServer();
                return false;
        }
    }

    void StopShellServer()
    {
        var p = _shell;
        _shell = null;
        if (p == null) return;
        try { if (!p.HasExited && !p.WaitForExit(1500)) p.Kill(); } catch { }
        p.Dispose();
    }

    /// <summary>Gửi một lệnh điều khiển (chạm / phím / chữ) qua kết nối của phiên – chỉ ở chế độ quay bằng adb.</summary>
    public void SendControl(string line)
    {
        if (!Connected || !ShellMode) return;
        var b = Encoding.UTF8.GetBytes(line);
        try { SendPacket(P_CTL, b); } catch { }
    }

    void EnsureApp()
    {
        var info = Adb.Shell(Serial, $"dumpsys package {Package}", 15000);
        var m = System.Text.RegularExpressions.Regex.Match(info, @"versionCode=(\d+)");
        int ver = m.Success ? int.Parse(m.Groups[1].Value) : -1;
        if (ver >= MinVersionCode) return;
        var apk = Path.Combine(AppContext.BaseDirectory, "UsbDisplay.apk");
        if (!File.Exists(apk)) throw new Exception("Không thấy UsbDisplay.apk cạnh UsbDisplay.exe để cài app lên điện thoại");
        Log?.Invoke(ver < 0 ? "Đang cài app USB Display lên điện thoại…" : "Đang cập nhật app USB Display trên điện thoại (cần bản có chức năng chiếu màn hình)…");
        var (ok, outp) = Adb.Install(Serial, apk);
        if (!ok) throw new Exception("Cài APK thất bại: " + outp);
    }

    JsonObject Handshake(bool needConsent)
    {
        if (needConsent)
        {
            Waiting?.Invoke("Bấm “Bắt đầu” trên điện thoại để cho phép chiếu màn hình…");
            Log?.Invoke("Đang chờ xác nhận trên điện thoại (bấm “Bắt đầu” / “Start now”)…");
        }
        else Waiting?.Invoke("Đang kết nối với điện thoại…");
        var sw = Stopwatch.StartNew();
        Exception last = null;
        bool busyShown = false;
        while (!_stopped && sw.Elapsed.TotalSeconds < 90)
        {
            TcpClient c = null;
            try
            {
                c = new TcpClient { NoDelay = true, ReceiveBufferSize = 4 << 20, SendBufferSize = 1 << 16 };
                c.Connect("127.0.0.1", LocalPort);
                var ns = c.GetStream();
                ns.ReadTimeout = 2000;
                var (type, payload) = ReadPacket(ns);
                if (type != M_JSON) throw new IOException("gói đầu không phải JSON");
                var o = JsonNode.Parse(Encoding.UTF8.GetString(payload))!.AsObject();
                string t = o["type"]?.GetValue<string>();
                if (t == "mirror-denied")
                    throw new OperationCanceledException(o["message"]?.GetValue<string>() ?? "Điện thoại từ chối quay màn hình");
                if (t == "mirror-busy")
                {
                    if (!busyShown) { busyShown = true; Waiting?.Invoke("Điện thoại đang chiếu cho một cửa sổ USB Display khác – đóng cửa sổ đó (đang chờ)…"); Log?.Invoke("Điện thoại đang bận chiếu cho phiên khác – chờ…"); }
                    throw new IOException("điện thoại đang chiếu cho phiên khác");
                }
                if (t != "mirror-hello") throw new IOException("không nhận được hello");
                ns.ReadTimeout = Timeout.Infinite;
                _client = c;
                _ns = ns;
                return o;
            }
            catch (OperationCanceledException) { c?.Close(); throw; }
            catch (Exception e)
            {
                // dịch vụ chưa chạy (người dùng chưa bấm) -> adb đóng kết nối ngay; thử lại
                c?.Close();
                last = e;
                Thread.Sleep(400);
            }
        }
        if (_stopped) throw new Exception("Đã dừng");
        throw new Exception("Hết thời gian chờ: chưa cho phép chiếu màn hình trên điện thoại" + (last != null ? $" ({last.Message})" : ""));
    }

    static (byte type, byte[] payload) ReadPacket(Stream s)
    {
        var h = new byte[5];
        s.ReadExactly(h);
        int len = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(1));
        if (len < 0 || len > 64 * 1024 * 1024) throw new IOException("gói không hợp lệ");
        var p = new byte[len];
        s.ReadExactly(p);
        return (h[0], p);
    }

    void SendRaw(byte[] buf)
    {
        lock (_sendLock) _ns?.Write(buf, 0, buf.Length);
    }

    void SendPacket(byte type, byte[] b)
    {
        var buf = new byte[5 + b.Length];
        buf[0] = type;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1), b.Length);
        b.CopyTo(buf, 5);
        SendRaw(buf);
    }

    void SendJson(object obj)
    {
        var b = JsonSerializer.SerializeToUtf8Bytes(obj);
        var buf = new byte[5 + b.Length];
        buf[0] = P_JSON;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1), b.Length);
        b.CopyTo(buf, 5);
        SendRaw(buf);
    }

    void StartAudioSink()
    {
        try
        {
            string id = Options.AudioDevice;
            if (string.IsNullOrEmpty(id)) id = CoreAudio.DefaultRenderId(CoreAudio.NewEnumerator());
            if (id == null) { Log?.Invoke("Âm thanh: Windows không có loa/thiết bị phát nào."); return; }
            var a = new MicSink { DeviceId = id, Channels = 2, TargetMs = Options.AudioBufferMs, Label = "Âm thanh điện thoại" };
            a.Log += s => Log?.Invoke(s);
            a.Start();
            _audio = a;
        }
        catch (Exception e) { Log?.Invoke("Âm thanh: " + e.Message); }
    }

    void Tick()
    {
        if (_stopped) return;
        try
        {
            // PING [i64 ticks] – lần nhanh lúc đầu để đồng bộ đồng hồ sớm
            var p = new byte[13];
            p[0] = P_PING;
            BinaryPrimitives.WriteInt32BigEndian(p.AsSpan(1), 8);
            BinaryPrimitives.WriteInt64BigEndian(p.AsSpan(5), Stopwatch.GetTimestamp());
            SendRaw(p);
        }
        catch { }
        long now = Stopwatch.GetTimestamp();
        double sec = (now - _statT) / (double)Stopwatch.Frequency;
        if (sec < 1) return;
        var st = new MirrorStats { RttMs = _lastRttMs, Queue = Renderer?.QueueLength ?? 0, AudioState = _audioState };
        lock (_statLock)
        {
            st.RecvFps = _rxFrames / sec;
            st.Fps = _presented / sec;
            st.Mbps = _rxBytes * 8 / 1e6 / sec;
            st.DecodeMs = _presented > 0 ? _decSum / _presented : 0;
            st.LatencyMs = _latN > 0 ? _latSum / _latN : double.NaN;
            st.LatencyMaxMs = _latMax;
            if (_lats.Count > 0) { _lats.Sort(); st.LatencyP95Ms = _lats[(int)Math.Min(_lats.Count - 1, _lats.Count * 0.95)]; }
            _rxFrames = _rxBytes = _presented = 0;
            _decSum = _latSum = _latMax = 0;
            _latN = 0;
            _lats.Clear();
            _statT = now;
            if (_phoneStats != null)
            {
                st.PhoneFps = _phoneStats["fps"]?.GetValue<double>() ?? 0;
                st.EncodeMs = _phoneStats["encodeMs"]?.GetValue<double>() ?? 0;
                st.Dropped = _phoneStats["dropped"]?.GetValue<int>() ?? 0;
            }
        }
        var a = _audio;
        if (a != null)
        {
            var s = a.TakeStats();
            st.AudioQueueMs = s.queueMs;
            st.AudioUnderruns = s.underruns;
        }
        Stats?.Invoke(st);
    }

    void OnPresented(long ptsUs, long ticks, double decMs)
    {
        lock (_statLock)
        {
            _presented++;
            _decSum += decMs;
            if (!double.IsNaN(_offsetNs))
            {
                double lat = (ticks * 1e9 / Stopwatch.Frequency - (ptsUs * 1000.0 - _offsetNs)) / 1e6;
                if (lat > -5 && lat < 2000)
                {
                    _latSum += lat; _latN++;
                    _latMax = Math.Max(_latMax, lat);
                    _lats.Add(lat);
                }
            }
        }
    }

    void ReceiveLoop()
    {
        var r = Renderer;
        if (r != null) r.FramePresented += OnPresented;
        try
        {
            var ns = _ns;
            var h = new byte[5];
            byte[] buf = new byte[1 << 20];
            while (!_stopped)
            {
                ns.ReadExactly(h);
                int len = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(1));
                if (len < 0 || len > 64 * 1024 * 1024) throw new IOException("gói không hợp lệ");
                if (buf.Length < len) buf = new byte[Math.Max(len, buf.Length * 2)];
                ns.ReadExactly(buf, 0, len);
                switch (h[0])
                {
                    case M_VIDEO:
                        if (len < 9) break;
                        long pts = BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(0));
                        byte flags = buf[8];
                        lock (_statLock) { if ((flags & 2) == 0) _rxFrames++; _rxBytes += len; }
                        Renderer?.Feed(buf, 9, len - 9, pts, flags);
                        break;
                    case M_AUDIO:
                        _audio?.Write(buf, 0, len);
                        break;
                    case M_PONG:
                        if (len >= 16) OnPong(BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(0)), BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(8)));
                        break;
                    case M_JSON:
                        OnJson(JsonNode.Parse(Encoding.UTF8.GetString(buf, 0, len))!.AsObject());
                        break;
                }
            }
        }
        finally
        {
            if (r != null) r.FramePresented -= OnPresented;
        }
    }

    void OnPong(long sentTicks, long devNs)
    {
        long now = Stopwatch.GetTimestamp();
        double rtt = (now - sentTicks) * 1e9 / Stopwatch.Frequency;
        _lastRttMs = rtt / 1e6;
        double pcMid = sentTicks * 1e9 / Stopwatch.Frequency + rtt / 2;
        // lấy theo lần RTT nhỏ nhất trong 10 s gần đây (ít nhiễu nhất)
        if (rtt <= _bestRtt || now - _bestAt > Stopwatch.Frequency * 10)
        {
            _bestRtt = rtt;
            _bestAt = now;
            _offsetNs = devNs - pcMid;
        }
    }

    void OnJson(JsonObject o)
    {
        switch (o["type"]?.GetValue<string>())
        {
            case "mirror-start":
            {
                var info = new MirrorStreamInfo
                {
                    Model = Model,
                    Codec = o["codec"]?.GetValue<string>() ?? "h264",
                    Width = o["width"]!.GetValue<int>(),
                    Height = o["height"]!.GetValue<int>(),
                    Fps = o["fps"]?.GetValue<int>() ?? 60,
                    Bitrate = o["bitrate"]?.GetValue<int>() ?? 0,
                    Refresh = o["refresh"]?.GetValue<double>() ?? 60,
                    Encoder = o["encoder"]?.GetValue<string>() ?? "",
                    SrcWidth = o["srcWidth"]?.GetValue<int>() ?? 0,
                    SrcHeight = o["srcHeight"]?.GetValue<int>() ?? 0,
                };
                Log?.Invoke($"Điện thoại mã hoá {info.Codec.ToUpperInvariant()} {info.Width}×{info.Height} @ {info.Fps} fps, {info.Bitrate / 1e6:0.#} Mbps ({info.Encoder})");
                if (o["perfLimited"]?.GetValue<bool>() == true) Log?.Invoke("Đã giảm độ phân giải cho vừa sức bộ mã hoá của điện thoại (giữ đủ fps).");
                if (o["perf"] is JsonArray pf && Environment.GetEnvironmentVariable("USBDISPLAY_MIRROR_DEBUG") == "1") Log?.Invoke("PerformancePoints: " + string.Join("; ", pf.Select(x => x?.ToString())));
                if (o["vendorParams"] is JsonArray vp && Environment.GetEnvironmentVariable("USBDISPLAY_MIRROR_DEBUG") == "1")
                    Log?.Invoke("Tham số hãng: " + string.Join(", ", vp.Select(x => x?.ToString())) + " | " + o["format"]);
                Renderer?.Configure(info.Codec, info.Width, info.Height, info.Fps);
                StreamStarted?.Invoke(info);
                break;
            }
            case "mirror-stats":
                lock (_statLock) _phoneStats = o;
                break;
            case "mirror-audio":
            {
                _audioState = o["state"]?.GetValue<string>();
                string msg = o["message"]?.GetValue<string>();
                Log?.Invoke("Âm thanh điện thoại: " + (_audioState switch
                {
                    "on" => "đang truyền (48 kHz stereo)",
                    "off" => "tắt",
                    _ => msg ?? _audioState,
                }));
                break;
            }
            case "mirror-error":
                Log?.Invoke("Điện thoại báo lỗi: " + o["message"]?.GetValue<string>());
                break;
        }
    }
}
