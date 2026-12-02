using System.Runtime.InteropServices;

namespace UsbDisplay;

/// <summary>Phát một tiếng "ding" ngắn ra một thiết bị phát cụ thể (WASAPI shared) – để thử loa riêng của tablet.</summary>
static class AudioTone
{
    /// <summary>Trả về null nếu thành công, ngược lại là thông báo lỗi.</summary>
    public static string Play(string deviceId, int ms = 1500)
    {
        string err = null;
        var t = new Thread(() => { try { err = PlayCore(deviceId, ms); } catch (Exception e) { err = e.Message; } });
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        t.Join();
        return err;
    }

    static unsafe string PlayCore(string deviceId, int ms)
    {
        var en = CoreAudio.NewEnumerator();
        CoreAudio.IMMDevice dev = null; IAudioClient client = null; IAudioRenderClient rc = null;
        try
        {
            deviceId ??= CoreAudio.DefaultRenderId(en);
            if (deviceId == null || en.GetDevice(deviceId, out dev) != 0) return "không tìm thấy thiết bị phát";
            var iid = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
            if (dev.Activate(ref iid, 23, IntPtr.Zero, out object o) != 0) return "Activate lỗi";
            client = (IAudioClient)o;
            client.GetMixFormat(out IntPtr wfx);
            int ch, rate, bits; bool isFloat;
            try
            {
                int tag = (ushort)Marshal.ReadInt16(wfx, 0);
                ch = (ushort)Marshal.ReadInt16(wfx, 2);
                rate = Marshal.ReadInt32(wfx, 4);
                bits = (ushort)Marshal.ReadInt16(wfx, 14);
                isFloat = tag == 3 || (tag == 0xFFFE && Marshal.ReadInt32(wfx, 24) == 3);
                int hr = client.Initialize(0, 0, 2_000_000 /*200 ms*/, 0, wfx, IntPtr.Zero);
                if (hr != 0) return $"Initialize 0x{hr:X8}";
            }
            finally { Marshal.FreeCoTaskMem(wfx); }
            if (!(isFloat && bits == 32) && bits != 16) return "định dạng không hỗ trợ";
            client.GetBufferSize(out uint bufFrames);
            var iidR = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
            if (client.GetService(ref iidR, out object r) != 0) return "GetService lỗi";
            rc = (IAudioRenderClient)r;

            long total = (long)rate * ms / 1000, pos = 0;
            bool started = false;
            while (pos < total + rate / 5)
            {
                client.GetCurrentPadding(out uint pad);
                int n = (int)(bufFrames - pad);
                if (n > 0)
                {
                    rc.GetBuffer((uint)n, out IntPtr p);
                    for (int i = 0; i < n; i++, pos++)
                    {
                        // 880 Hz rồi 660 Hz, tắt dần – dễ nhận ra trên loa tablet
                        double t = (double)pos / rate, f = t < ms / 2000.0 ? 880 : 660;
                        double env = pos < total ? Math.Exp(-3.0 * (t % (ms / 2000.0))) * 0.25 : 0;
                        float v = (float)(Math.Sin(2 * Math.PI * f * t) * env);
                        for (int c = 0; c < ch; c++)
                        {
                            if (isFloat) ((float*)p)[i * ch + c] = v;
                            else ((short*)p)[i * ch + c] = (short)(v * 32767);
                        }
                    }
                    rc.ReleaseBuffer((uint)n, 0);
                }
                if (!started) { client.Start(); started = true; }
                Thread.Sleep(10);
            }
            client.Stop();
            return null;
        }
        finally
        {
            foreach (var c in new object[] { rc, client, dev, en }) if (c != null) try { Marshal.ReleaseComObject(c); } catch { }
        }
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
