using System.Runtime.InteropServices;

namespace UsbDisplay;

/// <summary>
/// Phát luồng micro của tablet (PCM s16le mono 48 kHz) ra một thiết bị phát của Windows – thường là đầu vào
/// của dây cáp âm thanh ảo (vd. VB-CABLE "CABLE Input"), để ứng dụng Windows thu được qua micro ảo ("CABLE Output").
/// Có bộ đệm chống giật nhỏ (≈30 ms): thiếu dữ liệu thì phát im lặng, thừa quá nhiều thì cắt bớt để không tích trễ.
/// DeviceId = null -> không phát ra đâu cả (chỉ ghi WAV / thống kê – dùng khi kiểm thử).
/// </summary>
public sealed class MicSink : IDisposable
{
    public const int Rate = 48000;
    // có thể chỉnh qua biến môi trường để thử nghiệm độ trễ
    static readonly int TargetMsDefault = Env("USBDISPLAY_MIC_TARGET", 30), DeviceFillMs = Env("USBDISPLAY_MIC_FILL", 20),
        CatchUpMs = Env("USBDISPLAY_MIC_CATCHUP", 25), BufferMs = Env("USBDISPLAY_MIC_BUF", 100);
    const int MaxMs = 120;
    static int Env(string k, int d) => int.TryParse(Environment.GetEnvironmentVariable(k), out var v) ? v : d;

    public string DeviceId { get; init; }
    public string WavPath { get; init; }
    /// <summary>1 = mono (micro tablet), 2 = stereo xen kẽ (âm thanh điện thoại khi chiếu màn hình).</summary>
    public int Channels { get; init; } = 1;
    /// <summary>Mức đệm chống giật mục tiêu (ms).</summary>
    public int TargetMs { get; init; } = TargetMsDefault;
    /// <summary>Tiền tố nhật ký.</summary>
    public string Label { get; init; } = "Micro → PC";
    public event Action<string> Log;
    /// <summary>Đầu một xung âm (sau ≥100 ms im lặng) vừa tới – Stopwatch.GetTimestamp() lúc gói tới. Dùng để đo độ trễ.</summary>
    public event Action<long> Onset;

    readonly object _lock = new();
    readonly short[] _ring = new short[Rate * 2];  // 1 s mono / 0,5 s stereo
    int _head, _count;                        // đọc tại _head, có _count mẫu (mẫu đơn, stereo = 2 mẫu/khung)
    int Samples(int ms) => Rate * Channels * ms / 1000;
    bool _primed;
    int _skipCtr;
    int _winMin = int.MaxValue, _winN;  // mức đệm thấp nhất trong ~1 s (100 chu kỳ 10 ms)
    bool _settling;
    volatile bool _stop;
    Thread _thread;
    FileStream _wav;
    long _wavBytes;

    // thống kê (đặt lại mỗi lần TakeStats)
    long _packets, _underruns, _trims, _qSum, _qN, _padSum, _padN, _lastArrival, _gapMax;
    int _silentRun = int.MaxValue / 2;
    int _peak;

    public void Start()
    {
        if (WavPath != null)
        {
            _wav = File.Create(WavPath);
            _wav.Write(new byte[44]);
        }
        if (DeviceId == null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "mic-sink", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(1500);
        lock (_lock)
        {
            if (_wav != null)
            {
                WriteWavHeader(_wav, _wavBytes);
                _wav.Dispose();
                _wav = null;
            }
        }
    }

    /// <summary>Nhận một gói PCM từ tablet (luồng nhận của phiên).</summary>
    public void Write(byte[] pcm, int offset, int len)
    {
        int n = len / 2;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        bool onset = false;
        lock (_lock)
        {
            _packets++;
            if (_lastArrival != 0) _gapMax = Math.Max(_gapMax, now - _lastArrival);
            _lastArrival = now;
            if (_wav != null) { _wav.Write(pcm, offset, n * 2); _wavBytes += n * 2; }
            for (int i = 0; i < n; i++)
            {
                short v = (short)(pcm[offset + 2 * i] | (pcm[offset + 2 * i + 1] << 8));
                int a = Math.Abs((int)v);
                if (a > _peak) _peak = a;
                if (a > 3000) { if (_silentRun > Rate * Channels / 10) onset = true; _silentRun = 0; } else _silentRun++;
                if (DeviceId == null) continue;
                if (_count == _ring.Length) { _head = (_head + Channels) % _ring.Length; _count -= Channels; }
                _ring[(_head + _count) % _ring.Length] = v;
                _count++;
            }
            if (DeviceId == null) goto done;
            // tích trễ quá nhiều (vd. PC bận) -> bỏ phần cũ, giữ lại mức mục tiêu
            if (_count > Samples(MaxMs))
            {
                int drop = _count - Samples(TargetMs);
                drop -= drop % Channels;
                _head = (_head + drop) % _ring.Length;
                _count -= drop;
                _trims++;
            }
        done:;
        }
        if (onset) Onset?.Invoke(now);
    }

    public (long packets, double queueMs, long underruns, long trims, double levelDb, double arrivalGapMaxMs, double padMs) TakeStats()
    {
        lock (_lock)
        {
            var r = (_packets, _qN > 0 ? _qSum / (double)_qN * 1000 / (Rate * Channels) : _count * 1000.0 / (Rate * Channels), _underruns, _trims,
                _peak <= 0 ? -120 : 20 * Math.Log10(_peak / 32768.0),
                _gapMax * 1000.0 / System.Diagnostics.Stopwatch.Frequency, _padN > 0 ? _padSum / (double)_padN * 1000 / Rate : 0);
            _packets = _underruns = _trims = _qSum = _qN = _padSum = _padN = _gapMax = 0;
            _peak = 0;
            return r;
        }
    }

    void Run()
    {
        string lastErr = null;
        while (!_stop)
        {
            try { RenderUntilError(); lastErr = null; }
            catch (Exception e)
            {
                if (e.Message != lastErr) Log?.Invoke(Label + ": " + e.Message);
                lastErr = e.Message;
            }
            for (int i = 0; i < 10 && !_stop; i++) Thread.Sleep(100);
        }
    }

    unsafe void RenderUntilError()
    {
        CoreAudio.IMMDeviceEnumerator en = null; CoreAudio.IMMDevice dev = null; IAudioClient client = null; IAudioRenderClient rc = null;
        IntPtr wfx = Marshal.AllocCoTaskMem(18);
        try
        {
            en = CoreAudio.NewEnumerator();
            if (en.GetDevice(DeviceId, out dev) != 0) throw new Exception("không tìm thấy thiết bị đích");
            dev.GetState(out uint st);
            if (st != 1) throw new Exception("thiết bị đích không hoạt động");
            var iid = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
            Check(dev.Activate(ref iid, 23, IntPtr.Zero, out object o), "Activate");
            client = (IAudioClient)o;
            // WAVEFORMATEX PCM 48 kHz mono 16-bit; AUTOCONVERTPCM để Windows tự đổi sang định dạng bộ trộn
            Marshal.WriteInt16(wfx, 0, 1);
            Marshal.WriteInt16(wfx, 2, (short)Channels);
            Marshal.WriteInt32(wfx, 4, Rate);
            Marshal.WriteInt32(wfx, 8, Rate * 2 * Channels);
            Marshal.WriteInt16(wfx, 12, (short)(2 * Channels));
            Marshal.WriteInt16(wfx, 14, 16);
            Marshal.WriteInt16(wfx, 16, 0);
            // Chạy theo sự kiện: Windows đánh thức đúng lúc thiết bị cần dữ liệu (không phụ thuộc độ phân giải bộ hẹn giờ 15,6 ms)
            Check(client.Initialize(0, unchecked((int)0x88040000) /*AUTOCONVERTPCM|SRC_DEFAULT_QUALITY|EVENTCALLBACK*/, BufferMs * 10_000L, 0, wfx, IntPtr.Zero), "Initialize");
            Check(client.GetBufferSize(out uint bufFrames), "GetBufferSize");
            client.GetDevicePeriod(out long defPeriod, out _);
            using var evt = new AutoResetEvent(false);
            Check(client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
            int periodFrames = (int)(defPeriod * Rate / 10_000_000);
            var iidR = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
            Check(client.GetService(ref iidR, out object r), "GetService");
            rc = (IAudioRenderClient)r;
            string name = CoreAudio.RenderEndpoints(en).FirstOrDefault(e => e.Id == DeviceId)?.Name ?? DeviceId;
            // đệm thiết bị giữ ~1,5 chu kỳ (tối thiểu DeviceFillMs) – đủ an toàn mà không thêm trễ
            int fill = Math.Min((int)bufFrames, Math.Max(Rate * DeviceFillMs / 1000, periodFrames * 3 / 2));
            Log?.Invoke($"{Label}: phát vào \"{name}\" (48 kHz {(Channels == 2 ? "stereo" : "mono")}, đệm ~{TargetMs} ms + thiết bị {fill * 1000 / Rate} ms, chu kỳ {defPeriod / 10000.0:0.#} ms)");
            lock (_lock) _primed = false;

            bool started = false;
            while (!_stop)
            {
                if (started) evt.WaitOne(50);
                Check(client.GetCurrentPadding(out uint pad), "GetCurrentPadding");
                int want = fill - (int)pad;
                if (want <= 0) continue;
                want = Math.Min(want, (int)(bufFrames - pad));
                Check(rc.GetBuffer((uint)want, out IntPtr p), "GetBuffer");
                short* d = (short*)p;
                lock (_lock)
                {
                    _qSum += _count; _qN++;
                    _padSum += pad; _padN++;
                    if (!_primed && _count >= Samples(TargetMs)) _primed = true;
                    // Thiết bị đích có lúc khựng (vd. ứng dụng vừa mở micro ảo) làm đệm phình lên và giữ nguyên trễ đó.
                    // Đệm vượt mục tiêu > 25 ms -> bỏ 1/50 mẫu (nhanh hơn 2 %, tai không nhận ra) cho tới khi về mục tiêu.
                    // Thêm: nếu đệm *thấp nhất* trong 1 giây vẫn > mục tiêu + 8 ms (dư ổn định, vd. sau một đợt gói dồn lúc mới bật)
                    // thì cũng đuổi về mục tiêu – không phản ứng với dao động nhất thời.
                    _winMin = Math.Min(_winMin, _count);
                    if (++_winN >= 100)
                    {
                        if (_primed && _winMin > Samples(TargetMs + 8)) _settling = true;
                        _winMin = int.MaxValue; _winN = 0;
                    }
                    if (_settling && _count <= Samples(TargetMs)) _settling = false;
                    bool catchUp = _settling || _count > Samples(TargetMs + CatchUpMs);
                    int outN = 0, used = 0, wantS = want * Channels;
                    if (_primed)
                    {
                        // theo khung (stereo = 2 mẫu) để không lệch kênh khi bỏ bớt
                        while (outN < wantS && used + Channels <= _count)
                        {
                            if (catchUp && ++_skipCtr >= 50) { _skipCtr = 0; used += Channels; continue; }
                            for (int c = 0; c < Channels; c++) d[outN++] = _ring[(_head + used++) % _ring.Length];
                        }
                    }
                    for (int i = outN; i < wantS; i++) d[i] = 0;
                    _head = (_head + used) % _ring.Length;
                    _count -= used;
                    int take = outN;
                    if (_primed && take < wantS) { _underruns++; _primed = false; }  // hết dữ liệu -> chờ đầy lại
                }
                Check(rc.ReleaseBuffer((uint)want, 0), "ReleaseBuffer");
                if (!started) { Check(client.Start(), "Start"); started = true; }
            }
            client.Stop();
        }
        finally
        {
            Marshal.FreeCoTaskMem(wfx);
            foreach (var c in new object[] { rc, client, dev, en }) if (c != null) try { Marshal.ReleaseComObject(c); } catch { }
        }
    }

    public static void WriteWavHeader(Stream s, long dataBytes, int rate = Rate, int ch = 1)
    {
        s.Position = 0;
        var w = new BinaryWriter(s, System.Text.Encoding.ASCII, true);
        w.Write("RIFF"u8.ToArray()); w.Write((int)(36 + dataBytes)); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)ch); w.Write(rate); w.Write(rate * ch * 2);
        w.Write((short)(ch * 2)); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write((int)dataBytes);
        w.Flush();
    }

    static void Check(int hr, string what)
    {
        if (hr < 0) throw new Exception((uint)hr == 0x88890004 ? "thiết bị đích đã bị rút/vô hiệu" : $"{what}: 0x{hr:X8}");
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defPeriod, out long minPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }
}
