using System.Runtime.InteropServices;

namespace UsbDisplay;

/// <summary>
/// Thu âm thanh Windows đang phát ra thiết bị âm thanh mặc định bằng WASAPI loopback
/// (không cần driver / "Stereo Mix"). Xuất PCM 16-bit stereo little-endian ở tần số mẫu của bộ trộn (thường 48 kHz).
/// Tự mở lại khi người dùng đổi thiết bị phát mặc định hoặc thiết bị bị rút.
/// </summary>
public sealed class AudioLoopback : IDisposable
{
    /// <summary>(sampleRate, channels) – gọi mỗi lần (mở lại) luồng thu.</summary>
    public event Action<int, int> FormatChanged;
    /// <summary>(buffer, byteCount) PCM s16le stereo. Buffer được tái sử dụng – phải dùng ngay.</summary>
    public event Action<byte[], int> Data;
    public event Action<string> Log;

    /// <summary>
    /// Id thiết bị phát cần thu. Đặt = một thiết bị phát ảo (vd. "Steam Streaming Speakers", "CABLE Input")
    /// -> tablet thành một đầu ra âm thanh riêng: chọn thiết bị đó trong Sound output thì tiếng chỉ ra tablet.
    /// null -> thu thiết bị phát mặc định (tablet phát lại giống loa PC).
    /// </summary>
    public string DeviceId { get; init; }

    /// <summary>true = thu từ một thiết bị THU (micro) thay vì loopback thiết bị phát – dùng để kiểm thử micro ảo.</summary>
    public bool Capture { get; init; }

    volatile bool _stop;
    Thread _thread;

    string CurrentSourceId(CoreAudio.IMMDeviceEnumerator en)
    {
        if (DeviceId == null) return CoreAudio.DefaultRenderId(en);
        // thiết bị đã chọn còn hoạt động?
        if (en.GetDevice(DeviceId, out var d) != 0) return null;
        try { d.GetState(out uint st); return st == 1 /*ACTIVE*/ ? DeviceId : null; }
        finally { Marshal.ReleaseComObject(d); }
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "audio-loopback", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(1500);
    }

    void Run()
    {
        string lastErr = null;
        while (!_stop)
        {
            try
            {
                CaptureUntilChanged();
                lastErr = null;
            }
            catch (Exception e)
            {
                if (e.Message != lastErr) Log?.Invoke("Âm thanh: " + e.Message);
                lastErr = e.Message;
            }
            for (int i = 0; i < 10 && !_stop; i++) Thread.Sleep(100);
        }
    }

    void CaptureUntilChanged()
    {
        CoreAudio.IMMDeviceEnumerator en = null; CoreAudio.IMMDevice dev = null; IAudioClient client = null; IAudioCaptureClient cap = null;
        try
        {
            en = CoreAudio.NewEnumerator();
            string devId = CurrentSourceId(en) ?? throw new Exception(DeviceId != null
                ? "thiết bị phát đã chọn không còn hoạt động"
                : "không có thiết bị phát âm thanh");
            string devName = (Capture ? CoreAudio.CaptureEndpoints(en) : CoreAudio.RenderEndpoints(en)).FirstOrDefault(e => e.Id == devId)?.Name ?? devId;
            Check(en.GetDevice(devId, out dev), "GetDevice");
            var iid = IID_IAudioClient;
            Check(dev.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out object o), "Activate");
            client = (IAudioClient)o;

            Check(client.GetMixFormat(out IntPtr pwfx), "GetMixFormat");
            int tag, ch, rate, bits;
            bool isFloat;
            try
            {
                tag = (ushort)Marshal.ReadInt16(pwfx, 0);
                ch = (ushort)Marshal.ReadInt16(pwfx, 2);
                rate = Marshal.ReadInt32(pwfx, 4);
                bits = (ushort)Marshal.ReadInt16(pwfx, 14);
                isFloat = tag == 3 || (tag == 0xFFFE && Marshal.ReadInt32(pwfx, 24) == 3);
                // 20 ms bộ đệm chia sẻ; loopback luôn dùng định dạng của bộ trộn
                Check(client.Initialize(0 /*SHARED*/, Capture ? 0 : 0x00020000 /*LOOPBACK*/, 200_000, 0, pwfx, IntPtr.Zero), "Initialize");
            }
            finally { Marshal.FreeCoTaskMem(pwfx); }
            if (ch < 1 || (isFloat && bits != 32) || (!isFloat && bits != 16 && bits != 24 && bits != 32))
                throw new Exception($"định dạng âm thanh không hỗ trợ ({bits}-bit, {ch} kênh)");

            // Card âm thanh "hi-res" có thể chạy 96/192/384 kHz – vượt khả năng AudioTrack (≤192 kHz) và tốn băng thông.
            // Hạ về ≤48 kHz bằng hệ số nguyên (lấy trung bình k mẫu = lọc thông thấp đơn giản, không thêm trễ).
            _decim = 1;
            if (rate > 48000)
            {
                int k = rate % 48000 == 0 ? rate / 48000 : rate % 44100 == 0 ? rate / 44100 : 0;
                if (k == 0) for (k = (rate + 47999) / 48000; k < 64 && rate % k != 0; k++) { }
                _decim = Math.Max(1, k);
            }
            int outRate = rate / _decim;
            _accL = _accR = 0; _accN = 0;

            var iidCap = IID_IAudioCaptureClient;
            Check(client.GetService(ref iidCap, out object co), "GetService");
            cap = (IAudioCaptureClient)co;
            Check(client.Start(), "Start");
            FormatChanged?.Invoke(outRate, 2);
            Log?.Invoke($"Âm thanh: {(DeviceId != null ? "loa riêng \"" + devName + "\"" : "nhân bản loa mặc định (" + devName + ")")}, {rate} Hz, {ch} kênh {(isFloat ? "float" : "int")}{bits} → PCM 16-bit stereo {outRate} Hz");

            var outBuf = new byte[rate / 10 * 4];   // đủ cho 100 ms
            long nextCheck = Environment.TickCount64 + 2000;
            while (!_stop)
            {
                Thread.Sleep(2);
                Check(cap.GetNextPacketSize(out uint n), "GetNextPacketSize");
                while (n > 0 && !_stop)
                {
                    Check(cap.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _), "GetBuffer");
                    if (outBuf.Length < (int)frames * 4) outBuf = new byte[frames * 4];
                    bool silent = (flags & 2 /*SILENT*/) != 0 || data == IntPtr.Zero;
                    int bytes = Convert(data, (int)frames, ch, bits, isFloat, silent, outBuf) * 4;
                    cap.ReleaseBuffer(frames);
                    if (bytes > 0) Data?.Invoke(outBuf, bytes);
                    Check(cap.GetNextPacketSize(out n), "GetNextPacketSize");
                }
                if (Environment.TickCount64 >= nextCheck)
                {
                    nextCheck = Environment.TickCount64 + 2000;
                    // Đổi loa/tai nghe mặc định (chế độ nhân bản) hoặc thiết bị ảo bị gỡ -> mở lại
                    string id2 = CurrentSourceId(en);
                    if (id2 != devId)
                    {
                        Log?.Invoke(DeviceId != null ? "Âm thanh: thiết bị đã chọn không còn – thử mở lại." : "Âm thanh: thiết bị phát mặc định đã đổi – chuyển theo.");
                        return;
                    }
                }
            }
            client.Stop();
        }
        finally
        {
            foreach (var c in new object[] { cap, client, dev, en })
                if (c != null) try { Marshal.ReleaseComObject(c); } catch { }
        }
    }

    int _decim = 1, _accN;
    float _accL, _accR;

    /// <summary>Chuyển 1 gói WASAPI sang s16 stereo (downmix + hạ tần số); trả về số frame đầu ra.</summary>
    unsafe int Convert(IntPtr src, int frames, int ch, int bits, bool isFloat, bool silent, byte[] dst)
    {
        // Downmix về stereo: L = FL (+0.707·FC +0.707·BL/SL …), R tương tự (thứ tự kênh chuẩn WAVE: FL FR FC LFE BL BR SL SR)
        const float k = 0.7071f;
        int bps = bits / 8, stride = bps * ch, decim = _decim, outN = 0;
        float inv = 1f / decim;
        byte* p = (byte*)src;
        fixed (byte* d0 = dst)
        {
            short* d = (short*)d0;
            for (int i = 0; i < frames; i++, p += stride)
            {
                float l = 0, r = 0;
                if (!silent)
                {
                    l = S(p, 0); r = ch > 1 ? S(p, 1) : l;
                    if (ch >= 3) { float c = S(p, 2) * k; l += c; r += c; }
                    if (ch >= 6) { l += S(p, 4) * k; r += S(p, 5) * k; }
                    if (ch >= 8) { l += S(p, 6) * k; r += S(p, 7) * k; }
                }
                _accL += l; _accR += r;
                if (++_accN < decim) continue;
                d[2 * outN] = ToS16(_accL * inv);
                d[2 * outN + 1] = ToS16(_accR * inv);
                outN++;
                _accL = _accR = 0; _accN = 0;
            }
        }
        return outN;

        float S(byte* f, int c)
        {
            byte* s = f + c * bps;
            if (isFloat) return *(float*)s;
            return bits switch
            {
                16 => *(short*)s / 32768f,
                24 => ((s[0] << 8) | (s[1] << 16) | (s[2] << 24)) / 2147483648f,
                _ => *(int*)s / 2147483648f,
            };
        }
    }

    static short ToS16(float v)
    {
        int x = (int)MathF.Round(v * 32767f);
        return (short)Math.Clamp(x, short.MinValue, short.MaxValue);
    }

    static void Check(int hr, string what)
    {
        if (hr < 0)
        {
            string msg = (uint)hr switch
            {
                0x88890004 => "thiết bị âm thanh đã bị rút/vô hiệu",
                0x80070490 => "không có thiết bị phát âm thanh",
                _ => $"0x{hr:X8}",
            };
            throw new Exception($"{what}: {msg}");
        }
    }

    // ---------------- COM interop (Core Audio) ----------------

    static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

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

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
