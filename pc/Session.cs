using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UsbDisplay;

public sealed class DeviceHello
{
    public string Model;
    public int Width, Height;
    public double Refresh;
    public int Dpi;
    public JsonObject Codecs;
    public JsonObject Raw;

    public bool CodecUsable(string codec)
    {
        var c = Codecs?[codec] as JsonObject;
        if (c == null || c["present"]?.GetValue<bool>() != true) return false;
        return c["hw"]?.GetValue<bool>() == true;
    }

    public string Describe()
    {
        string Cd(string k)
        {
            var c = Codecs?[k] as JsonObject;
            if (c == null || c["present"]?.GetValue<bool>() != true) return "✗";
            bool hw = c["hw"]?.GetValue<bool>() == true, size = c["sizeOk"]?.GetValue<bool>() == true;
            bool ll = c["lowLatency"]?.GetValue<bool>() == true;
            return (hw ? "HW" : "SW") + (size ? "" : " (độ phân giải vượt giới hạn)") + (ll ? " low-latency" : "");
        }
        return $"{Model} – {Width}×{Height} @ {Refresh:0.#}Hz, {Dpi}dpi | HEVC: {Cd("hevc")} | H.264: {Cd("h264")}";
    }
}

/// <summary>Kế hoạch stream do UI quyết định sau khi nhận hello từ thiết bị.</summary>
public sealed class StreamPlan
{
    public EncoderOptions Encoder;
    public OutputInfo Output;
    public int Width, Height;
    public bool ShowStats;
}

public sealed class SessionStats
{
    public double SendFps, SendMbps, RttMs;
    public double DeviceFps, DecodeMs, DecodeMaxMs;
    public int Dropped;
    public string Decoder;
    public bool Audio;
    public double AudioMs;
    public int AudioTargetMs, AudioUnderruns, AudioDrops, AudioTrims;
    public string AudioRoute;
    // micro tablet -> PC
    public bool Mic;
    public string MicState;          // on / off / denied / error / null (chưa bật)
    public long MicPackets;
    public double MicQueueMs, MicLevelDb = -120;
    public long MicUnderruns, MicTrims;
    // đo độ trễ / giật
    public double MicLagMs, MicLagMaxMs, MicReadGapMaxMs;   // trong tablet: phần cứng -> app
    public double MicArrivalGapMaxMs, MicPadMs;             // phía PC: khoảng cách gói đến lớn nhất, đệm WASAPI
    public List<double> MicTransportMs = new();             // tablet gửi -> PC nhận (xung đo, theo đồng hồ đã đồng bộ)
    public double FrameGapMaxMs; public int Hitches;        // nhịp hiển thị video trên tablet
    public double JitterP95Ms, JitterMaxMs; public int LateFrames; // lệch nhịp hiển thị so với lúc chụp (frame trễ > 1 chu kỳ)
    public double PcJitterP95Ms, PcJitterMaxMs;             // lệch nhịp phía PC: (lúc gói mã hoá xong − PTS chụp)
}

/// <summary>Một phiên kết nối PC ↔ thiết bị qua adb forward (USB).</summary>
public sealed class Session : IDisposable
{
    public const int LocalPort = 27183;
    const string Package = "com.usbdisplay";

    const byte T_JSON = 1, T_VIDEO = 2, T_PING = 3, T_AUDIO = 4;
    const byte D_JSON = 1, D_TOUCH = 2, D_PONG = 3, D_MOUSE = 4, D_MIC = 5;

    public event Action<string> Log;
    public event Action<SessionStats> Stats;
    public event Action<string> Ended;

    /// <summary>Gọi trên luồng phiên khi nhận hello; trả về kế hoạch stream.</summary>
    public Func<DeviceHello, StreamPlan> PlanProvider;

    /// <summary>KEY_OPERATING_RATE cho decoder: 0 = theo fps, -1 = không đặt, 32767 = xung nhịp tối đa.</summary>
    public int OperatingRate = int.TryParse(Environment.GetEnvironmentVariable("USBDISPLAY_OPRATE"), out var r) ? r : 0;

    /// <summary>Phiên kết thúc (mọi lý do) -> tháo màn hình ảo đang stream để cửa sổ về màn hình chính.</summary>
    public bool ReleaseVirtualOnEnd = true;

    public readonly string Serial;
    public readonly InputInjector Input = new(default);
    public DeviceHello Hello { get; private set; }

    TcpClient _client;
    NetworkStream _ns;
    readonly object _sendLock = new();
    FfmpegEncoder _enc;
    StreamPlan _plan;
    volatile bool _stopped;
    Thread _thread;
    System.Threading.Timer _timer;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    long _lastRestartMs = -10000;
    long _lastRxMs;               // lần cuối nhận gói từ thiết bị (pong/stats/cảm ứng) – phát hiện rút cáp / tablet treo
    volatile string _lostReason;
    const int RxTimeoutMs = 8000;
    int _encoderFailures;

    // âm thanh (WASAPI loopback -> PCM 16-bit stereo)
    readonly object _audioLock = new();
    AudioLoopback _audio;
    volatile string _audioMode = "off";
    bool _connected;

    /// <summary>
    /// Nguồn âm thanh gửi sang thiết bị, đổi được khi đang chạy:
    /// "dev:&lt;id&gt;" = thu từ một thiết bị phát cụ thể (thường là loa ảo, vd. Steam Streaming Speakers) -> tablet là đầu ra riêng,
    /// "mirror" = nhân bản loa mặc định, "off" = tắt.
    /// </summary>
    public string AudioMode
    {
        get => _audioMode;
        set { _audioMode = value ?? "off"; ThreadPool.QueueUserWorkItem(_ => { UpdateAudio(); UpdateMic(); }); }
    }

    // micro tablet -> PC
    readonly object _micLock = new();
    MicSink _mic;
    string _micSent;                 // nguồn đã gửi cho tablet (null = đã tắt)
    volatile string _micMode = "off", _micSource = "voice";
    bool _micGranted;

    /// <summary>Đích phát luồng micro tablet: "dev:&lt;id thiết bị phát&gt;" (micro ảo), "none" (chỉ nhận – kiểm thử), "off".</summary>
    public string MicMode
    {
        get => _micMode;
        set { _micMode = value ?? "off"; ThreadPool.QueueUserWorkItem(_ => UpdateMic()); }
    }

    /// <summary>"voice" (khử vọng + lọc ồn), "raw" (micro gốc), "tone" (sóng 1 kHz – kiểm thử).</summary>
    public string MicSource
    {
        get => _micSource;
        set { _micSource = value ?? "voice"; ThreadPool.QueueUserWorkItem(_ => UpdateMic()); }
    }

    /// <summary>Ghi luồng micro nhận được ra WAV (kiểm thử).</summary>
    public string MicWavPath;
    /// <summary>Tự cấp quyền RECORD_AUDIO qua adb (tắt để kiểm thử luồng tablet tự xin quyền).</summary>
    public bool MicAutoGrant = true;
    /// <summary>(state, message) – tablet báo trạng thái micro.</summary>
    public event Action<string, string> MicStateChanged;
    /// <summary>Đầu xung đo (micsrc=pulse) tới PC – Stopwatch.GetTimestamp() lúc gói tới.</summary>
    public event Action<long> MicOnset;

    // đồng bộ đồng hồ tablet (ns) với PC (ns) qua ping/pong: lệch = tablet - pc, lấy theo lần RTT nhỏ nhất gần đây
    double _clockOffsetNs = double.NaN, _bestRttNs = double.MaxValue;
    long _bestRttAt;
    readonly List<long> _onsetArrivals = new();
    static double NowNs() => Stopwatch.GetTimestamp() * 1e9 / Stopwatch.Frequency;

    // thống kê
    long _bytes, _frames;
    long _statsT;
    readonly SessionStats _stats = new();

    public Session(string serial)
    {
        Serial = serial;
        Input.Log = s => Log?.Invoke(s);
    }

    /// <summary>Phiên kết thúc do mất kết nối giữa chừng (không phải người dùng bấm Dừng / lỗi cấu hình).</summary>
    public bool ConnectionLost { get; private set; }
    /// <summary>Khi mất kết nối thì không tháo màn hình ảo (người gọi sẽ tự kết nối lại hoặc tự tháo).</summary>
    public bool KeepVirtualOnLoss;
    /// <summary>Màn hình đầu ra của phiên (để người gọi tự tháo màn hình ảo nếu kết nối lại thất bại).</summary>
    public string OutputDeviceName => _plan?.Output is { IsVirtual: true } o ? o.DeviceName : null;

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "session" };
        _thread.Start();
    }

    void Run()
    {
        string reason = "Đã dừng";
        try
        {
            if (!Adb.IsPackageInstalled(Serial, Package))
            {
                var apk = Path.Combine(AppContext.BaseDirectory, "UsbDisplay.apk");
                if (!File.Exists(apk)) throw new Exception("App Android chưa được cài và không thấy UsbDisplay.apk cạnh UsbDisplay.exe");
                Log?.Invoke("Đang cài app Android…");
                var (ok, outp) = Adb.Install(Serial, apk);
                if (!ok) throw new Exception("Cài APK thất bại: " + outp);
            }
            if (!Adb.Forward(Serial, LocalPort, "localabstract:usbdisplay", out var fmsg))
                throw new Exception("adb forward thất bại: " + fmsg);
            Log?.Invoke("Mở app trên thiết bị…");
            Adb.Shell(Serial, $"am start -n {Package}/.MainActivity");

            Hello = ConnectAndHandshake();
            Log?.Invoke("Thiết bị: " + Hello.Describe());

            _plan = PlanProvider?.Invoke(Hello) ?? throw new Exception("Không có kế hoạch stream");
            Input.SetTarget(_plan.Output.Bounds);
            StartPipeline();
            lock (_audioLock) _connected = true;
            UpdateAudio();
            UpdateMic();

            _statsT = _clock.ElapsedMilliseconds;
            Interlocked.Exchange(ref _lastRxMs, _clock.ElapsedMilliseconds);
            _timer = new System.Threading.Timer(_ => Tick(), null, 1000, 1000);
            ReceiveLoop();
        }
        catch (Exception e)
        {
            if (!_stopped)
            {
                bool io = e is EndOfStreamException or IOException or SocketException && Hello != null;
                if (io) ConnectionLost = true;
                reason = io
                    ? "Thiết bị đã ngắt kết nối (app trên tablet bị đóng, rút cáp hoặc adb mất kết nối)"
                    : e.Message;
            }
        }
        finally
        {
            if (_lostReason != null) ConnectionLost = true;
            Cleanup();
            // mất kết nối giữa chừng + phía giao diện sẽ tự kết nối lại -> giữ màn hình ảo để cửa sổ không bị dồn về màn hình chính
            bool keep = ConnectionLost && KeepVirtualOnLoss;
            if (ReleaseVirtualOnEnd && !keep && _plan?.Output is { IsVirtual: true } o)
            {
                try { VirtualScreen.Release(o.DeviceName, s => Log?.Invoke(s)); }
                catch (Exception e) { Log?.Invoke("Tắt màn hình ảo lỗi: " + e.Message); }
            }
            try { Ended?.Invoke(_lostReason ?? reason); } catch { }
        }
    }

    /// <summary>Chờ luồng phiên kết thúc hẳn (đã dọn dẹp + tháo màn hình ảo).</summary>
    public bool Join(int ms) => _thread?.Join(ms) ?? true;

    DeviceHello ConnectAndHandshake()
    {
        Exception last = null;
        for (int attempt = 0; attempt < 20 && !_stopped; attempt++)
        {
            try
            {
                var c = new TcpClient { NoDelay = true, SendBufferSize = 1 << 20, ReceiveBufferSize = 1 << 16 };
                c.Connect("127.0.0.1", LocalPort);
                var ns = c.GetStream();
                ns.ReadTimeout = 3000;
                var (type, payload) = ReadPacket(ns);
                if (type != D_JSON) throw new IOException("gói đầu không phải hello");
                var o = JsonNode.Parse(Encoding.UTF8.GetString(payload))!.AsObject();
                if (o["type"]?.GetValue<string>() != "hello") throw new IOException("không nhận được hello");
                ns.ReadTimeout = Timeout.Infinite;
                _client = c;
                _ns = ns;
                return new DeviceHello
                {
                    Raw = o,
                    Model = o["model"]?.GetValue<string>() ?? "?",
                    Width = o["width"]!.GetValue<int>(),
                    Height = o["height"]!.GetValue<int>(),
                    Refresh = o["refresh"]!.GetValue<double>(),
                    Dpi = o["dpi"]?.GetValue<int>() ?? 0,
                    Codecs = o["codecs"] as JsonObject,
                };
            }
            catch (Exception e)
            {
                last = e;
                Thread.Sleep(500);
            }
        }
        throw new Exception("Không kết nối được app trên thiết bị (đã mở app USB Display chưa?): " + last?.Message);
    }

    static (byte type, byte[] payload) ReadPacket(Stream s)
    {
        var h = new byte[5];
        s.ReadExactly(h);
        int len = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(1));
        if (len < 0 || len > 16 * 1024 * 1024) throw new IOException("gói không hợp lệ");
        var p = new byte[len];
        s.ReadExactly(p);
        return (h[0], p);
    }

    void SendRaw(byte[] buf)
    {
        lock (_sendLock)
        {
            _ns?.Write(buf, 0, buf.Length);
        }
    }

    void SendJson(object obj)
    {
        var b = JsonSerializer.SerializeToUtf8Bytes(obj);
        var buf = new byte[5 + b.Length];
        buf[0] = T_JSON;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1), b.Length);
        b.CopyTo(buf, 5);
        SendRaw(buf);
    }

    void StartPipeline()
    {
        lock (this)
        {
            _enc?.Dispose();
            if (_stopped) return;
            var o = _plan.Encoder;
            var enc = new FfmpegEncoder(o);
            enc.Log += s => Log?.Invoke(s);
            enc.Packet += (d, pts, key, cfg) => OnPacket(enc, d, pts, key, cfg);
            enc.Exited += code => OnEncoderExited(enc, code);
            // Đổi encoder + gửi config trong cùng khoá gửi: gói của encoder cũ không thể lọt ra sau config mới
            lock (_sendLock)
            {
                _enc = enc;
                SendJson(new Dictionary<string, object>
                {
                    ["type"] = "config",
                    ["codec"] = o.Codec,
                    ["width"] = _plan.Width,
                    ["height"] = _plan.Height,
                    ["fps"] = o.Fps,
                    ["showStats"] = _plan.ShowStats,
                    ["operatingRate"] = OperatingRate,
                });
            }
            enc.Start();
            Log?.Invoke($"Stream {o.Codec.ToUpper()} {_plan.Width}×{_plan.Height} @ {o.Fps}fps, {o.BitrateKbps / 1000.0:0.#} Mbps, encoder {FfmpegEncoder.EncoderName(o.Family, o.Codec)}");
        }
    }

    void OnEncoderExited(FfmpegEncoder enc, int code)
    {
        if (_stopped || enc != _enc) return;
        _encoderFailures++;
        Log?.Invoke($"ffmpeg đã thoát (mã {code}).");
        if (_encoderFailures > 3)
        {
            Log?.Invoke("ffmpeg lỗi liên tục – dừng phiên. Xem log ffmpeg ở trên.");
            Stop();
            return;
        }
        ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(150); if (!_stopped) StartPipeline(); });
    }

    readonly List<double> _pcJit = new();
    static readonly StreamWriter _ptsDump = Environment.GetEnvironmentVariable("USBDISPLAY_PTS_DUMP") is { Length: > 0 } p
        ? new StreamWriter(p) { AutoFlush = true } : null;

    void OnPacket(FfmpegEncoder src, byte[] data, long ptsUs, bool key, bool config)
    {
        if (_stopped || src != _enc) return;
        if (!config)
        {
            double nowMs = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
            lock (_pcJit) if (_pcJit.Count < 4096) _pcJit.Add(nowMs - ptsUs / 1000.0);
            if (_ptsDump != null) lock (_ptsDump) _ptsDump.WriteLine($"{nowMs:0.000}\t{ptsUs / 1000.0:0.000}\t{data.Length}");
        }
        var buf = new byte[5 + 9 + data.Length];
        buf[0] = T_VIDEO;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1), 9 + data.Length);
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(5), ptsUs);
        buf[13] = (byte)((key ? 1 : 0) | (config ? 2 : 0));
        Buffer.BlockCopy(data, 0, buf, 14, data.Length);
        try
        {
            lock (_sendLock)
            {
                if (src != _enc) return;
                _ns?.Write(buf, 0, buf.Length);
            }
            Interlocked.Add(ref _bytes, buf.Length);
            if (!config) { Interlocked.Increment(ref _frames); _encoderFailures = 0; }
        }
        catch (Exception e)
        {
            if (!_stopped) { Log?.Invoke("Lỗi gửi: " + e.Message); Stop(); }
        }
    }

    void UpdateAudio()
    {
        lock (_audioLock)
        {
            if (!_connected || _stopped) return;
            string mode = _audioMode;
            bool on = mode == "mirror" || mode.StartsWith("dev:");
            string devId = mode.StartsWith("dev:") ? mode[4..] : null;
            if (_audio != null && (!on || _audio.DeviceId != devId))
            {
                _audio.Dispose();
                _audio = null;
                if (!on)
                {
                    try { SendJson(new Dictionary<string, object> { ["type"] = "audio", ["enabled"] = false }); } catch { }
                    Log?.Invoke("Âm thanh: tắt.");
                }
            }
            if (on && _audio == null)
            {
                var a = new AudioLoopback { DeviceId = devId };
                a.Log += s => Log?.Invoke(s);
                a.FormatChanged += (rate, ch) =>
                {
                    try { SendJson(new Dictionary<string, object> { ["type"] = "audio", ["enabled"] = true, ["rate"] = rate, ["channels"] = ch }); }
                    catch { }
                };
                a.Data += (pcm, len) => OnAudio(a, pcm, len);
                _audio = a;
                a.Start();
            }
        }
    }

    void UpdateMic()
    {
        lock (_micLock)
        {
            bool connected;
            lock (_audioLock) connected = _connected;
            if (!connected || _stopped) return;
            string mode = _micMode, src = _micSource;
            bool on = mode != "off";
            string devId = mode.StartsWith("dev:") ? mode[4..] : null;
            // chống vòng lặp: micro phát vào đúng thiết bị đang được thu để gửi ra loa tablet
            if (devId != null && _audioMode == "dev:" + devId)
            {
                Log?.Invoke("Micro: thiết bị đích trùng nguồn âm thanh gửi sang tablet (sẽ gây vọng) – chỉ nhận, không phát ra.");
                devId = null;
            }

            if (_mic != null && (!on || _mic.DeviceId != devId) && !(MicWavPath != null && _mic.DeviceId == devId))
            {
                _mic.Dispose();
                _mic = null;
            }
            if (on && _mic == null)
            {
                var m = new MicSink { DeviceId = devId, WavPath = MicWavPath };
                m.Log += s => Log?.Invoke(s);
                m.Onset += t =>
                {
                    lock (_onsetArrivals) { _onsetArrivals.Add(t); if (_onsetArrivals.Count > 50) _onsetArrivals.RemoveAt(0); }
                    MicOnset?.Invoke(t);
                };
                m.Start();
                _mic = m;
            }

            string want = on ? src : null;
            if (want == _micSent) return;
            if (on && src != "tone" && MicAutoGrant && !_micGranted)
            {
                // cấp quyền micro sẵn để tablet không phải hỏi (adb shell có quyền GRANT_RUNTIME_PERMISSIONS)
                var o = Adb.Shell(Serial, $"pm grant {Package} android.permission.RECORD_AUDIO", 5000);
                _micGranted = true;
                if (o.Length > 0) Log?.Invoke("Cấp quyền micro: " + o);
            }
            try
            {
                SendJson(new Dictionary<string, object> { ["type"] = "mic", ["enabled"] = on, ["source"] = src, ["rate"] = MicSink.Rate });
                _micSent = want;
                if (!on) { _stats.MicState = "off"; Log?.Invoke("Micro tablet: tắt."); }
            }
            catch { }
        }
    }

    void OnAudio(AudioLoopback src, byte[] pcm, int len)
    {
        if (_stopped || src != _audio) return;
        var buf = new byte[5 + len];
        buf[0] = T_AUDIO;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1), len);
        Buffer.BlockCopy(pcm, 0, buf, 5, len);
        try
        {
            SendRaw(buf);
            Interlocked.Add(ref _bytes, buf.Length);
        }
        catch (Exception e)
        {
            if (!_stopped) { Log?.Invoke("Lỗi gửi âm thanh: " + e.Message); Stop(); }
        }
    }

    void Tick()
    {
        if (_stopped) return;
        try
        {
            var ping = new byte[5 + 8];
            ping[0] = T_PING;
            BinaryPrimitives.WriteInt32BigEndian(ping.AsSpan(1), 8);
            BinaryPrimitives.WriteInt64BigEndian(ping.AsSpan(5), Stopwatch.GetTimestamp());
            SendRaw(ping);
        }
        catch { }
        long now = _clock.ElapsedMilliseconds;
        long silent = now - Interlocked.Read(ref _lastRxMs);
        if (silent > RxTimeoutMs)
        {
            // Thiết bị trả pong mỗi giây; im lặng quá lâu = rút cáp / app tablet bị đóng băng / adb mất kết nối
            _lostReason = $"Mất kết nối với thiết bị (không có phản hồi {silent / 1000} s)";
            Log?.Invoke(_lostReason);
            Stop();
            return;
        }
        double sec = Math.Max((now - _statsT) / 1000.0, 0.001);
        _statsT = now;
        _stats.SendFps = Interlocked.Exchange(ref _frames, 0) / sec;
        lock (_pcJit)
        {
            if (_pcJit.Count > 0)
            {
                double mn = _pcJit.Min();
                var dev = _pcJit.Select(x => x - mn).OrderBy(x => x).ToList();
                _stats.PcJitterP95Ms = dev[Math.Max(0, (int)(dev.Count * 0.95) - 1)];
                _stats.PcJitterMaxMs = dev[^1];
                _pcJit.Clear();
            }
        }
        _stats.SendMbps = Interlocked.Exchange(ref _bytes, 0) * 8 / 1e6 / sec;
        var mic = _mic;
        _stats.Mic = mic != null && _micSent != null;
        if (mic != null)
        {
            var (pk, q, ur, tr, lvl, gapMax, pad) = mic.TakeStats();
            _stats.MicArrivalGapMaxMs = gapMax;
            _stats.MicPadMs = pad;
            _stats.MicPackets = pk;
            _stats.MicQueueMs = mic.DeviceId != null ? q : 0;
            _stats.MicUnderruns = ur;
            _stats.MicTrims = tr;
            _stats.MicLevelDb = lvl;
        }
        else
        {
            _stats.MicPackets = _stats.MicUnderruns = _stats.MicTrims = 0;
            _stats.MicQueueMs = 0;
            _stats.MicLevelDb = -120;
        }
        Stats?.Invoke(_stats);
    }

    void ReceiveLoop()
    {
        var ns = _ns;
        while (!_stopped)
        {
            var (type, p) = ReadPacket(ns);
            Interlocked.Exchange(ref _lastRxMs, _clock.ElapsedMilliseconds);
            switch (type)
            {
                case D_TOUCH:
                {
                    int action = p[0], actionId = p[1], n = p[2];
                    var pts = new InputInjector.TouchPointer[n];
                    for (int i = 0; i < n; i++)
                    {
                        int o = 3 + i * 13;
                        pts[i] = new InputInjector.TouchPointer
                        {
                            Id = p[o],
                            X = BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(o + 1)),
                            Y = BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(o + 5)),
                            Pressure = BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(o + 9)),
                        };
                    }
                    try { Input.OnTouch(action, actionId, pts); } catch (Exception e) { Log?.Invoke("touch: " + e.Message); }
                    break;
                }
                case D_MOUSE:
                {
                    int kind = p[0];
                    float x = BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(1));
                    float y = BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(5));
                    int buttons = BinaryPrimitives.ReadInt32BigEndian(p.AsSpan(9));
                    float vs = BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(13));
                    float hs = BinaryPrimitives.ReadSingleBigEndian(p.AsSpan(17));
                    try { Input.OnMouse(kind, x, y, buttons, vs, hs); } catch (Exception e) { Log?.Invoke("mouse: " + e.Message); }
                    break;
                }
                case D_MIC:
                    _mic?.Write(p, 0, p.Length);
                    break;
                case D_PONG:
                {
                    long t = BinaryPrimitives.ReadInt64BigEndian(p);
                    long nowT = Stopwatch.GetTimestamp();
                    _stats.RttMs = (nowT - t) * 1000.0 / Stopwatch.Frequency;
                    if (p.Length >= 16)
                    {
                        double rttNs = (nowT - t) * 1e9 / Stopwatch.Frequency;
                        long tabNs = BinaryPrimitives.ReadInt64BigEndian(p.AsSpan(8));
                        // dùng mẫu có RTT nhỏ nhất trong ~10 s (ít bị trễ hàng đợi nhất); quá hạn thì nhận mẫu mới
                        long nowMs = _clock.ElapsedMilliseconds;
                        if (rttNs <= _bestRttNs || nowMs - _bestRttAt > 10000)
                        {
                            _bestRttNs = rttNs;
                            _bestRttAt = nowMs;
                            _clockOffsetNs = tabNs - (t * 1e9 / Stopwatch.Frequency + rttNs / 2);
                        }
                    }
                    break;
                }
                case D_JSON:
                {
                    var o = JsonNode.Parse(Encoding.UTF8.GetString(p))?.AsObject();
                    var t = o?["type"]?.GetValue<string>();
                    if (t == "stats")
                    {
                        _stats.DeviceFps = o["fps"]?.GetValue<double>() ?? 0;
                        _stats.DecodeMs = o["decodeMs"]?.GetValue<double>() ?? 0;
                        _stats.DecodeMaxMs = o["decodeMaxMs"]?.GetValue<double>() ?? 0;
                        _stats.Dropped = o["dropped"]?.GetValue<int>() ?? 0;
                        _stats.Decoder = o["decoder"]?.GetValue<string>();
                        _stats.Audio = o["audioMs"] != null;
                        _stats.AudioMs = o["audioMs"]?.GetValue<double>() ?? 0;
                        _stats.AudioUnderruns = o["audioUnderruns"]?.GetValue<int>() ?? 0;
                        _stats.AudioDrops = o["audioDrops"]?.GetValue<int>() ?? 0;
                        _stats.AudioTargetMs = o["audioTargetMs"]?.GetValue<int>() ?? 0;
                        _stats.AudioTrims = o["audioTrims"]?.GetValue<int>() ?? 0;
                        _stats.AudioRoute = o["audioRoute"]?.GetValue<string>();
                        _stats.MicLagMs = o["micLagMs"]?.GetValue<double>() ?? 0;
                        _stats.MicLagMaxMs = o["micLagMaxMs"]?.GetValue<double>() ?? 0;
                        _stats.MicReadGapMaxMs = o["micReadGapMaxMs"]?.GetValue<double>() ?? 0;
                        _stats.FrameGapMaxMs = o["frameGapMaxMs"]?.GetValue<double>() ?? 0;
                        _stats.Hitches = o["hitches"]?.GetValue<int>() ?? 0;
                        _stats.JitterP95Ms = o["jitterP95Ms"]?.GetValue<double>() ?? 0;
                        _stats.JitterMaxMs = o["jitterMaxMs"]?.GetValue<double>() ?? 0;
                        _stats.LateFrames = o["lateFrames"]?.GetValue<int>() ?? 0;
                        // xung đo: thời điểm tablet gửi (đồng hồ tablet) -> đổi sang đồng hồ PC, ghép với lúc PC nhận
                        _stats.MicTransportMs = new();
                        if (o["micOnsets"] is JsonArray arr && !double.IsNaN(_clockOffsetNs))
                            lock (_onsetArrivals)
                                foreach (var n in arr)
                                {
                                    double sentPcNs = n!.GetValue<long>() - _clockOffsetNs;
                                    foreach (var a in _onsetArrivals)
                                    {
                                        double d = (a * 1e9 / Stopwatch.Frequency - sentPcNs) / 1e6;
                                        if (d > -5 && d < 300) { _stats.MicTransportMs.Add(d); break; }
                                    }
                                }
                    }
                    else if (t == "mic")
                    {
                        string st = o["state"]?.GetValue<string>(), msg = o["message"]?.GetValue<string>();
                        _stats.MicState = st;
                        Log?.Invoke(st switch
                        {
                            "on" => "Micro tablet: đang bật.",
                            "off" => "Micro tablet: đã tắt trên thiết bị.",
                            "denied" => "Micro tablet: " + (msg ?? "chưa có quyền"),
                            _ => "Micro tablet lỗi: " + msg,
                        });
                        try { MicStateChanged?.Invoke(st, msg); } catch { }
                    }
                    else if (t == "restart")
                    {
                        long now = _clock.ElapsedMilliseconds;
                        if (now - _lastRestartMs > 1500)
                        {
                            _lastRestartMs = now;
                            Log?.Invoke("Thiết bị yêu cầu khởi động lại luồng: " + o["reason"]);
                            ThreadPool.QueueUserWorkItem(_ => StartPipeline());
                        }
                    }
                    break;
                }
            }
        }
    }

    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        try { _client?.Close(); } catch { }
    }

    void Cleanup()
    {
        _stopped = true;
        try { _timer?.Dispose(); } catch { }
        lock (_audioLock) { _connected = false; _audio?.Dispose(); _audio = null; }
        lock (_micLock) { _mic?.Dispose(); _mic = null; _micSent = null; }
        lock (this) { _enc?.Dispose(); _enc = null; }
        try { _client?.Close(); } catch { }
        Adb.RemoveForward(Serial, LocalPort);
    }

    public void Dispose() => Stop();
}
