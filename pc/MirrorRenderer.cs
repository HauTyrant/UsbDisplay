using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace UsbDisplay;

/// <summary>
/// Giải mã H.264/HEVC bằng Media Foundation (tăng tốc GPU qua D3D11) và vẽ thẳng lên cửa sổ bằng swap chain lật (flip model).
/// Toàn bộ nằm trên GPU: khung giải mã -> chép sang texture NV12 riêng -> bộ xử lý video D3D11 (đổi màu + co giãn) -> back buffer.
/// Mỗi khung giải mã xong được trình chiếu ngay (Present 0, không chờ vsync -> DWM lấy khung mới nhất) để trễ thấp nhất.
/// Mọi lời gọi D3D/MF chạy trên một luồng riêng; Feed/Resize an toàn từ luồng khác.
/// </summary>
public sealed class MirrorRenderer : IDisposable
{
    static readonly Guid CLSID_H264 = new("62CE7E72-4C71-4d20-B15D-452831A87D9D");
    static readonly Guid CLSID_HEVC = new("420A51A3-D605-430C-B4FC-45274FA6C562");
    static readonly Guid IID_IMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    static readonly Guid MF_LOW_LATENCY = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    const int MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x100, MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x200;

    public event Action<string> Log;
    /// <summary>(ptsUs của khung, Stopwatch ticks lúc Present xong, thời gian giải mã ms).</summary>
    public event Action<long, long, double> FramePresented;

    readonly IntPtr _hwnd;
    readonly object _qLock = new();
    readonly Queue<Item> _queue = new();
    readonly AutoResetEvent _wake = new(false);
    readonly Thread _thread;
    volatile bool _stop;
    volatile int _wantW, _wantH;
    volatile bool _resize, _redraw;
    byte[] _pendingConfig;
    bool _waitKey;
    int _errors;
    /// <summary>Bộ giải mã vừa dựng lại -> cần điện thoại gửi keyframe.</summary>
    public event Action NeedKeyframe;

    // D3D
    ID3D11Device _dev;
    ID3D11DeviceContext _ctx;
    ID3D11VideoDevice _vdev;
    ID3D11VideoContext _vctx;
    IDXGIFactory2 _factory;
    IDXGISwapChain1 _swap;
    int _bbW, _bbH;
    ID3D11Texture2D _frame, _staging;
    int _frameW, _frameH;
    ID3D11VideoProcessorEnumerator _vpe;
    ID3D11VideoProcessor _vp;
    ID3D11VideoProcessorInputView _inView;
    ID3D11VideoProcessorOutputView _outView;
    bool _hasFrame;

    // MF
    IMFDXGIDeviceManager _mgr;
    IMFTransform _mft;
    bool _mftProvides;
    int _outSize;
    int _texW, _texH;          // kích thước khung giải mã (có thể đã căn lề 16)
    int _vw, _vh;              // kích thước thật của luồng (cắt viền căn lề)
    string _codec;
    readonly Dictionary<long, long> _inTimes = new(); // pts -> lúc đưa vào giải mã

    public string DecoderInfo { get; private set; } = "";
    public bool Failed { get; private set; }

    struct Item
    {
        public int Kind;   // 0 = khung, 1 = cấu hình luồng mới
        public byte[] Data;
        public long Pts;
        public byte Flags;
        public string Codec;
        public int W, H;
        public double Fps;
    }

    public MirrorRenderer(IntPtr hwnd, int w, int h)
    {
        _hwnd = hwnd;
        _wantW = Math.Max(1, w);
        _wantH = Math.Max(1, h);
        _thread = new Thread(Run) { IsBackground = true, Name = "mirror-render", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>Có bộ giải mã Media Foundation cho codec này không (HEVC cần "HEVC Video Extensions").</summary>
    public static bool CanDecode(string codec)
    {
        try
        {
            MediaFactory.MFStartup(true).CheckError();
            using var t = CreateMft(codec == "hevc" ? CLSID_HEVC : CLSID_H264);
            return true;
        }
        catch { return false; }
    }

    public int QueueLength { get { lock (_qLock) return _queue.Count; } }

    /// <summary>Luồng mới (đổi codec / kích thước – vd. xoay điện thoại).</summary>
    public void Configure(string codec, int w, int h, double fps)
    {
        lock (_qLock)
        {
            _queue.Enqueue(new Item { Kind = 1, Codec = codec, W = w, H = h, Fps = fps });
        }
        _wake.Set();
    }

    public void Feed(byte[] buf, int off, int len, long ptsUs, byte flags)
    {
        var d = new byte[len];
        Buffer.BlockCopy(buf, off, d, 0, len);
        lock (_qLock) _queue.Enqueue(new Item { Kind = 0, Data = d, Pts = ptsUs, Flags = flags });
        _wake.Set();
    }

    public void Resize(int w, int h)
    {
        if (w <= 0 || h <= 0) return;
        _wantW = w;
        _wantH = h;
        _resize = true;
        _wake.Set();
    }

    /// <summary>Vẽ lại khung cuối (vd. cửa sổ vừa hiện lại).</summary>
    public void Redraw()
    {
        _redraw = true;
        _wake.Set();
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _thread.Join(3000);
    }

    // =====================================================================

    void Run()
    {
        try
        {
            MediaFactory.MFStartup(true).CheckError();
            InitD3D();
            while (!_stop)
            {
                Item? next = null;
                lock (_qLock) if (_queue.Count > 0) next = _queue.Dequeue();
                if (_resize) { _resize = false; DoResize(); if (_hasFrame) Present(-1, 0); }
                if (_redraw) { _redraw = false; if (_hasFrame) Present(-1, 0); }
                if (next == null) { _wake.WaitOne(100); continue; }
                var it = next.Value;
                try
                {
                    if (it.Kind == 1) SetupDecoder(it.Codec, it.W, it.H, it.Fps);
                    else Decode(it);
                }
                catch (Exception e)
                {
                    if (++_errors <= 3)
                    {
                        var st = (e.StackTrace ?? "").Split('\n').Take(3).Select(s => s.Trim());
                        Log?.Invoke("Giải mã lỗi: " + e.Message.Trim() + " @ " + string.Join(" | ", st));
                    }
                    // giải mã hỏng -> dựng lại bộ giải mã (giữ SPS/PPS), xin keyframe mới từ điện thoại
                    if (_codec != null && it.Kind == 0)
                    {
                        var cfg = _pendingConfig;
                        try { SetupDecoder(_codec, _vw, _vh, 60); } catch { }
                        _pendingConfig = cfg;
                        _waitKey = true;
                        NeedKeyframe?.Invoke();
                    }
                }
            }
        }
        catch (Exception e)
        {
            Failed = true;
            Log?.Invoke("Không khởi tạo được bộ giải mã/hiển thị GPU: " + e.Message);
        }
        finally
        {
            ReleaseDecoder();
            ReleaseViews();
            _frame?.Dispose(); _staging?.Dispose();
            _swap?.Dispose(); _factory?.Dispose(); _mgr?.Dispose();
            _vctx?.Dispose(); _vdev?.Dispose(); _ctx?.Dispose(); _dev?.Dispose();
        }
    }

    void InitD3D()
    {
        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
        D3D11.D3D11CreateDevice((IDXGIAdapter)null, DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport, levels, out _dev, out _ctx).CheckError();
        using (var mt = _dev.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true); // MF dùng chung device
        _vdev = _dev.QueryInterface<ID3D11VideoDevice>();
        _vctx = _ctx.QueryInterface<ID3D11VideoContext>();
        using (var dxgiDev = _dev.QueryInterface<IDXGIDevice>())
        using (var adapter = dxgiDev.GetAdapter())
        {
            _factory = adapter.GetParent<IDXGIFactory2>();
            DecoderInfo = adapter.Description.Description;
        }
        _bbW = _wantW; _bbH = _wantH;
        var desc = new SwapChainDescription1
        {
            Width = (uint)_bbW,
            Height = (uint)_bbH,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 3,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore,
        };
        _swap = _factory.CreateSwapChainForHwnd(_dev, _hwnd, desc, null, null);
        _factory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAltEnter);
        _mgr = MediaFactory.MFCreateDXGIDeviceManager();
        _mgr.ResetDevice(_dev).CheckError();
        // nền đen trước khi có hình
        ClearBlack();
    }

    void ClearBlack()
    {
        using var bb = _swap.GetBuffer<ID3D11Texture2D>(0);
        using var rtv = _dev.CreateRenderTargetView(bb);
        _ctx.ClearRenderTargetView(rtv, new Vortice.Mathematics.Color4(0, 0, 0, 1));
        _swap.Present(0, PresentFlags.None);
    }

    void DoResize()
    {
        int w = _wantW, h = _wantH;
        if (w == _bbW && h == _bbH) return;
        ReleaseViews();
        _ctx.ClearState();
        _ctx.Flush();
        _swap.ResizeBuffers(0, (uint)w, (uint)h, Format.Unknown, SwapChainFlags.None).CheckError();
        _bbW = w; _bbH = h;
        if (!_hasFrame) ClearBlack();
    }

    void ReleaseViews()
    {
        _outView?.Dispose(); _outView = null;
        _inView?.Dispose(); _inView = null;
        _vp?.Dispose(); _vp = null;
        _vpe?.Dispose(); _vpe = null;
    }

    // ------------------------------------------------------------------ Media Foundation

    static IMFTransform CreateMft(Guid clsid)
    {
        var t = Type.GetTypeFromCLSID(clsid, true)!;
        object o = Activator.CreateInstance(t)!;
        IntPtr unk = Marshal.GetIUnknownForObject(o);
        try
        {
            var iid = IID_IMFTransform;
            int hr = Marshal.QueryInterface(unk, ref iid, out IntPtr p);
            if (hr < 0) throw new COMException("QueryInterface IMFTransform", hr);
            return new IMFTransform(p);
        }
        finally
        {
            Marshal.Release(unk);
            Marshal.ReleaseComObject(o);
        }
    }

    void ReleaseDecoder()
    {
        if (_mft != null)
        {
            try { _mft.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); } catch { }
            _mft.Dispose();
            _mft = null;
        }
        _pendingConfig = null;
        _inTimes.Clear();
    }

    void SetupDecoder(string codec, int w, int h, double fps)
    {
        ReleaseDecoder();
        _codec = codec;
        _vw = w; _vh = h;
        _mft = CreateMft(codec == "hevc" ? CLSID_HEVC : CLSID_H264);
        var attr = _mft.Attributes;
        bool d3d = false;
        try { d3d = attr.GetUInt32(TransformAttributeKeys.D3D11Aware) != 0; } catch { }
        try { attr.Set(MF_LOW_LATENCY, 1u); } catch { }   // không giữ khung để sắp xếp lại -> ra hình ngay
        if (d3d) _mft.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(ulong)_mgr.NativePointer);

        using (var it = MediaFactory.MFCreateMediaType())
        {
            it.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            it.Set(MediaTypeAttributeKeys.Subtype, codec == "hevc" ? VideoFormatGuids.Hevc : VideoFormatGuids.H264);
            MediaFactory.MFSetAttributeSize(it, MediaTypeAttributeKeys.FrameSize, (uint)w, (uint)h);
            MediaFactory.MFSetAttributeRatio(it, MediaTypeAttributeKeys.FrameRate, (uint)Math.Max(1, Math.Round(fps)), 1);
            it.Set(MediaTypeAttributeKeys.InterlaceMode, 2u); // progressive
            _mft.SetInputType(0, it, 0);
        }
        SetNv12Output();
        _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        Log?.Invoke($"Giải mã {codec.ToUpperInvariant()} {w}×{h} bằng Media Foundation" + (d3d ? $" (GPU: {DecoderInfo})" : " (CPU)"));
    }

    void SetNv12Output()
    {
        for (int i = 0; ; i++)
        {
            IMFMediaType t;
            try { t = _mft.GetOutputAvailableType(0, i); }
            catch { throw new Exception("bộ giải mã không xuất được NV12"); }
            using (t)
            {
                if (t.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12) continue;
                _mft.SetOutputType(0, t, 0);
                ulong fs = t.GetUInt64(MediaTypeAttributeKeys.FrameSize);
                _texW = (int)(fs >> 32); _texH = (int)(fs & 0xffffffff);
                break;
            }
        }
        var osi = _mft.GetOutputStreamInfo(0);
        _mftProvides = (osi.Flags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
        _outSize = osi.Size;
    }

    void Decode(Item it)
    {
        if ((it.Flags & 2) != 0)
        {
            // SPS/PPS(/VPS): điện thoại chỉ gửi một lần lúc bắt đầu -> giữ lại, ghép trước MỌI keyframe
            // (để dựng lại bộ giải mã giữa chừng vẫn giải mã tiếp được)
            _pendingConfig = it.Data;
            return;
        }
        if (_mft == null) return;
        bool key = (it.Flags & 1) != 0;
        if (_waitKey && !key) return;   // vừa dựng lại bộ giải mã: bỏ khung P cho tới keyframe
        byte[] data = it.Data;
        if (key && _pendingConfig != null)
        {
            data = new byte[_pendingConfig.Length + it.Data.Length];
            Buffer.BlockCopy(_pendingConfig, 0, data, 0, _pendingConfig.Length);
            Buffer.BlockCopy(it.Data, 0, data, _pendingConfig.Length, it.Data.Length);
        }
        if (key) _waitKey = false;

        using var sample = MediaFactory.MFCreateSample();
        using (var buf = MediaFactory.MFCreateMemoryBuffer(data.Length))
        {
            buf.Lock(out IntPtr p, out _, out _);
            Marshal.Copy(data, 0, p, data.Length);
            buf.Unlock();
            buf.CurrentLength = data.Length;
            sample.AddBuffer(buf);
        }
        sample.SampleTime = it.Pts * 10;
        if ((it.Flags & 1) != 0) sample.Set(SampleAttributeKeys.CleanPoint, 1u);
        if (_inTimes.Count > 64) _inTimes.Clear();
        _inTimes[it.Pts * 10] = Stopwatch.GetTimestamp();

        for (int attempt = 0; ; attempt++)
        {
            try { _mft.ProcessInput(0, sample, 0); break; }
            catch (SharpGenException e) when (e.ResultCode.Code == MF_E_NOTACCEPTING && attempt < 3)
            {
                Drain();
            }
        }
        Drain();
    }

    void Drain()
    {
        while (true)
        {
            var odb = new OutputDataBuffer { StreamID = 0 };
            IMFSample own = null;
            if (!_mftProvides)
            {
                own = MediaFactory.MFCreateSample();
                using var b = MediaFactory.MFCreateMemoryBuffer(_outSize);
                own.AddBuffer(b);
                odb.Sample = own;
            }
            var r = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref odb, out _);
            if (r == Vortice.MediaFoundation.ResultCode.TransformNeedMoreInput) { own?.Dispose(); return; }
            if (r == Vortice.MediaFoundation.ResultCode.TransformStreamChange) { own?.Dispose(); SetNv12Output(); continue; }
            if (r.Failure) { own?.Dispose(); throw new SharpGenException(r); }
            odb.Events?.Dispose();
            var s = own ?? odb.Sample;
            try
            {
                if (s == null) continue;
                long t = 0;
                try { t = s.SampleTime; } catch { }
                CopyFrame(s);
                double decMs = _inTimes.Remove(t, out long t0) ? (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency : 0;
                Present(t / 10, decMs);
            }
            finally { s?.Dispose(); }
        }
    }

    void EnsureFrameTexture(int w, int h)
    {
        if (_frame != null && _frameW == w && _frameH == h) return;
        ReleaseViews();
        _frame?.Dispose(); _staging?.Dispose(); _staging = null;
        _frame = null;
        // Mỗi GPU/driver chấp nhận texture NV12 làm đầu vào bộ xử lý video với cờ bind khác nhau -> thử lần lượt
        for (; _bindIdx < FrameBinds.Length && _frame == null; _bindIdx++)
        {
            var d = new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.NV12,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = FrameBinds[_bindIdx],
            };
            try { _frame = _dev.CreateTexture2D(in d); break; } catch { }
        }
        if (_frame == null) throw new Exception("GPU không tạo được texture NV12");
        _frameW = w; _frameH = h;
    }

    static readonly BindFlags[] FrameBinds = { BindFlags.Decoder, BindFlags.RenderTarget, BindFlags.None, BindFlags.ShaderResource };
    int _bindIdx;

    void CopyFrame(IMFSample s)
    {
        using var mb = s.GetBufferByIndex(0);
        IMFDXGIBuffer dx = null;
        try { dx = mb.QueryInterfaceOrNull<IMFDXGIBuffer>(); } catch { }
        if (dx != null)
        {
            using (dx)
            {
                IntPtr texPtr = dx.GetResource(IID_ID3D11Texture2D);
                using var tex = new ID3D11Texture2D(texPtr);
                uint sub = dx.SubresourceIndex;
                var td = tex.Description;
                EnsureFrameTexture((int)td.Width, (int)td.Height);
                _ctx.CopySubresourceRegion(_frame, 0, 0, 0, 0, tex, sub, null);
            }
        }
        else
        {
            // giải mã CPU: NV12 trong bộ nhớ -> texture staging -> texture khung
            EnsureFrameTexture(_texW, _texH);
            if (_staging == null)
            {
                var d = new Texture2DDescription
                {
                    Width = (uint)_texW, Height = (uint)_texH, MipLevels = 1, ArraySize = 1, Format = Format.NV12,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Write,
                };
                _staging = _dev.CreateTexture2D(in d);
            }
            IntPtr src; int pitch;
            IMF2DBuffer b2 = mb.QueryInterfaceOrNull<IMF2DBuffer>();
            bool locked2d = b2 != null;
            if (locked2d) b2.Lock2D(out src, out pitch);
            else { mb.Lock(out src, out _, out _); pitch = _texW; }
            try
            {
                var map = _ctx.Map(_staging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
                unsafe
                {
                    byte* s0 = (byte*)src, d0 = (byte*)map.DataPointer;
                    for (int y = 0; y < _texH; y++) Buffer.MemoryCopy(s0 + y * pitch, d0 + y * map.RowPitch, map.RowPitch, _texW);
                    byte* sUv = s0 + pitch * _texH, dUv = d0 + map.RowPitch * _texH;
                    for (int y = 0; y < _texH / 2; y++) Buffer.MemoryCopy(sUv + y * pitch, dUv + y * map.RowPitch, map.RowPitch, _texW);
                }
                _ctx.Unmap(_staging, 0);
                _ctx.CopyResource(_frame, _staging);
            }
            finally
            {
                if (locked2d) { b2.Unlock2D(); b2.Dispose(); } else mb.Unlock();
            }
        }
        _hasFrame = true;
    }

    // ------------------------------------------------------------------ hiển thị

    void EnsureProcessor()
    {
        if (_vp != null) return;
        var cd = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(60, 1),
            InputWidth = (uint)_frameW,
            InputHeight = (uint)_frameH,
            OutputFrameRate = new Rational(60, 1),
            OutputWidth = (uint)_bbW,
            OutputHeight = (uint)_bbH,
            Usage = VideoUsage.OptimalSpeed,
        };
        _vpe = _vdev.CreateVideoProcessorEnumerator(cd);
        _vp = _vdev.CreateVideoProcessor(_vpe, 0);
        var ivd = new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
        };
        while (_vdev.CreateVideoProcessorInputView(_frame, _vpe, ivd, out _inView).Failure)
        {
            // cờ bind hiện tại không dùng được -> tạo lại texture với cờ kế tiếp (mất khung hiện tại, khung sau có hình)
            if (_bindIdx >= FrameBinds.Length - 1) throw new Exception("GPU không nhận texture NV12 làm đầu vào bộ xử lý video");
            _bindIdx++;
            int w = _frameW, h = _frameH;
            _frame.Dispose(); _frame = null;
            EnsureFrameTexture(w, h);
            if (_vp == null) { _vpe = _vdev.CreateVideoProcessorEnumerator(cd); _vp = _vdev.CreateVideoProcessor(_vpe, 0); }
        }
        Log?.Invoke($"Bộ xử lý video: texture NV12 dùng cờ {FrameBinds[_bindIdx]}");
        using (var bb = _swap.GetBuffer<ID3D11Texture2D>(0))
        {
            _outView = _vdev.CreateVideoProcessorOutputView(bb, _vpe, new VideoProcessorOutputViewDescription
            {
                ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 },
            });
        }
        // điện thoại mã hoá BT.709, dải giới hạn (16–235) -> RGB đầy đủ 0–255
        _vctx.VideoProcessorSetStreamColorSpace(_vp, 0, new VideoProcessorColorSpace { YCbCr_Matrix = 1, Nominal_Range = 1 });
        _vctx.VideoProcessorSetOutputColorSpace(_vp, new VideoProcessorColorSpace { RGB_Range = 0 });
        _vctx.VideoProcessorSetStreamFrameFormat(_vp, 0, VideoFrameFormat.Progressive);
        _vctx.VideoProcessorSetStreamAutoProcessingMode(_vp, 0, false);
        _vctx.VideoProcessorSetOutputBackgroundColor(_vp, false, new VideoColor { Rgba = new VideoColorRgba { R = 0, G = 0, B = 0, A = 1 } });
    }

    /// <summary>Vẽ texture khung hiện tại lên back buffer (giữ tỉ lệ, viền đen) rồi Present. pts &lt; 0 = vẽ lại.</summary>
    void Present(long ptsUs, double decMs)
    {
        if (!_hasFrame) return;
        EnsureProcessor();
        int vw = Math.Min(_vw > 0 ? _vw : _frameW, _frameW), vh = Math.Min(_vh > 0 ? _vh : _frameH, _frameH);
        // khung chữ nhật đích giữ đúng tỉ lệ
        double sc = Math.Min((double)_bbW / vw, (double)_bbH / vh);
        int dw = Math.Max(1, (int)Math.Round(vw * sc)), dh = Math.Max(1, (int)Math.Round(vh * sc));
        int dx = (_bbW - dw) / 2, dy = (_bbH - dh) / 2;
        _vctx.VideoProcessorSetStreamSourceRect(_vp, 0, true, new RawRect(0, 0, vw, vh));
        _vctx.VideoProcessorSetStreamDestRect(_vp, 0, true, new RawRect(dx, dy, dx + dw, dy + dh));
        _vctx.VideoProcessorSetOutputTargetRect(_vp, true, new RawRect(0, 0, _bbW, _bbH));
        var streams = new[] { new VideoProcessorStream { Enable = true, InputSurface = _inView } };
        _vctx.VideoProcessorBlt(_vp, _outView, 0, 1, streams).CheckError();
        _swap.Present(0, PresentFlags.None);
        if (ptsUs >= 0) FramePresented?.Invoke(ptsUs, Stopwatch.GetTimestamp(), decMs);
    }
}
