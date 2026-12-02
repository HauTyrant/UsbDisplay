using System.Runtime.InteropServices;

namespace UsbDisplay;

/// <summary>Interop tối thiểu với Windows Core Audio (MMDevice API) – liệt kê thiết bị phát.</summary>
static class CoreAudio
{
    public sealed record Endpoint(string Id, string Name, string Desc, string Iface);

    public static IMMDeviceEnumerator NewEnumerator() => (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();

    /// <summary>Các thiết bị phát (render) đang hoạt động.</summary>
    public static List<Endpoint> RenderEndpoints(IMMDeviceEnumerator en = null) => Endpoints(0, en);

    /// <summary>Các thiết bị thu (micro) đang hoạt động.</summary>
    public static List<Endpoint> CaptureEndpoints(IMMDeviceEnumerator en = null) => Endpoints(1, en);

    /// <summary>Micro ảo: đầu phát của dây cáp ảo (PC phát luồng micro tablet vào đây) + micro tương ứng mà ứng dụng Windows chọn.</summary>
    public sealed record VirtualMic(Endpoint Render, Endpoint Capture)
    {
        public string Name => Capture?.Name ?? Render.Name;
    }

    static readonly string[] VirtualMicKeys = { "VB-Audio", "CABLE", "VoiceMeeter", "Steam Streaming Microphone", "Virtual Audio Cable", "USB Display Mic" };

    public static List<VirtualMic> VirtualMics()
    {
        var en = NewEnumerator();
        try
        {
            var renders = RenderEndpoints(en);
            var caps = CaptureEndpoints(en);
            static bool Has(string s, string k) => s != null && s.Contains(k, StringComparison.OrdinalIgnoreCase);
            var list = new List<VirtualMic>();
            foreach (var r in renders)
            {
                if (!VirtualMicKeys.Any(k => Has(r.Name, k) || Has(r.Iface, k))) continue;
                // ghép với micro cùng giao diện thiết bị: "CABLE Input" -> "CABLE Output", "Speakers (Steam Streaming Microphone)" -> "Microphone (…)"
                string mate = Has(r.Desc, "Input") ? r.Desc.Replace("Input", "Output", StringComparison.OrdinalIgnoreCase) : null;
                var cap = caps.FirstOrDefault(c => mate != null && string.Equals(c.Desc, mate, StringComparison.OrdinalIgnoreCase) && c.Iface == r.Iface)
                          ?? caps.FirstOrDefault(c => c.Iface == r.Iface);
                if (cap != null) list.Add(new VirtualMic(r, cap));
            }
            // VB-CABLE 4.5 có cả "CABLE Input" lẫn "CABLE In 16ch" cùng đổ vào "CABLE Output" -> mỗi micro giữ một đầu phát, ưu tiên "… Input"
            return list.GroupBy(v => v.Capture.Id)
                .Select(g => g.OrderByDescending(v => Has(v.Render.Desc, "Input")).First())
                .ToList();
        }
        finally { Marshal.ReleaseComObject(en); }
    }

    /// <summary>Id micro mặc định (console), hoặc null.</summary>
    public static string DefaultCaptureId()
    {
        var en = NewEnumerator();
        try
        {
            if (en.GetDefaultAudioEndpoint(1 /*eCapture*/, 0 /*eConsole*/, out var d) != 0) return null;
            try { d.GetId(out string id); return id; }
            finally { Marshal.ReleaseComObject(d); }
        }
        finally { Marshal.ReleaseComObject(en); }
    }

    /// <summary>Đặt thiết bị làm mặc định của Windows cho mọi vai trò (console, multimedia, communications).</summary>
    public static bool SetDefaultEndpoint(string id)
    {
        try
        {
            var pc = (IPolicyConfig)new PolicyConfigCom();
            try
            {
                bool ok = true;
                for (int role = 0; role < 3; role++) ok &= pc.SetDefaultEndpoint(id, role) == 0;
                return ok;
            }
            finally { Marshal.ReleaseComObject(pc); }
        }
        catch { return false; }
    }

    static List<Endpoint> Endpoints(int flow, IMMDeviceEnumerator en)
    {
        var list = new List<Endpoint>();
        bool own = en == null;
        en ??= NewEnumerator();
        try
        {
            if (en.EnumAudioEndpoints(flow, 1 /*ACTIVE*/, out var col) != 0) return list;
            col.GetCount(out uint n);
            for (uint i = 0; i < n; i++)
            {
                if (col.Item(i, out var dev) != 0) continue;
                try
                {
                    dev.GetId(out string id);
                    string name = null, desc = null, iface = null;
                    if (dev.OpenPropertyStore(0 /*STGM_READ*/, out var ps) == 0)
                    {
                        name = GetString(ps, PKEY_Device_FriendlyName);
                        desc = GetString(ps, PKEY_Device_DeviceDesc);
                        iface = GetString(ps, PKEY_DeviceInterface_FriendlyName);
                        Marshal.ReleaseComObject(ps);
                    }
                    list.Add(new Endpoint(id, name, desc, iface));
                }
                finally { Marshal.ReleaseComObject(dev); }
            }
            Marshal.ReleaseComObject(col);
        }
        finally { if (own) Marshal.ReleaseComObject(en); }
        return list;
    }

    /// <summary>
    /// Thiết bị phát ảo phù hợp làm "loa riêng của tablet" (không có loa thật phía sau):
    /// VB-Audio "CABLE Input", "Steam Streaming Speakers", … – hoặc null nếu máy không có.
    /// </summary>
    public static Endpoint PreferredVirtual(List<Endpoint> eps = null)
    {
        eps ??= RenderEndpoints();
        static bool Has(string s, string k) => s != null && s.Contains(k, StringComparison.OrdinalIgnoreCase);
        return eps.FirstOrDefault(e => Has(e.Desc, "USB Display"))
            ?? eps.FirstOrDefault(e => Has(e.Iface, "Steam Streaming Speakers"))
            // VB-CABLE / VoiceMeeter để dành làm micro ảo (tránh vòng lặp micro -> loa tablet)
            ?? eps.FirstOrDefault(e => Has(e.Iface, "Virtual") && !Has(e.Iface, "VB-Audio") && !Has(e.Name, "CABLE"));
    }

    /// <summary>Id thiết bị phát mặc định (multimedia), hoặc null.</summary>
    public static string DefaultRenderId(IMMDeviceEnumerator en)
    {
        if (en.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out var d) != 0) return null;
        try { d.GetId(out string id); return id; }
        finally { Marshal.ReleaseComObject(d); }
    }

    static string GetString(IPropertyStore ps, PROPERTYKEY key)
    {
        if (ps.GetValue(ref key, out var pv) != 0) return null;
        try { return pv.vt == 31 /*VT_LPWSTR*/ ? Marshal.PtrToStringUni(pv.p) : null; }
        finally { PropVariantClear(ref pv); }
    }

    // ---------------- định nghĩa COM ----------------

    [StructLayout(LayoutKind.Sequential)]
    public struct PROPERTYKEY { public Guid fmtid; public uint pid; public PROPERTYKEY(string g, uint id) { fmtid = new Guid(g); pid = id; } }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct PROPVARIANT { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr p; }

    static readonly PROPERTYKEY PKEY_Device_FriendlyName = new("a45c254e-df1c-4efd-8020-67d146a850e0", 14);
    static readonly PROPERTYKEY PKEY_Device_DeviceDesc = new("a45c254e-df1c-4efd-8020-67d146a850e0", 2);
    static readonly PROPERTYKEY PKEY_DeviceInterface_FriendlyName = new("026e516e-b814-414b-83cd-856d6fef4822", 2);

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT pv);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    // IPolicyConfig (không công khai nhưng ổn định từ Windows 7) – đặt thiết bị âm thanh mặc định
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    class PolicyConfigCom { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
        [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
        [PreserveSig] int ResetDeviceFormat(IntPtr a);
        [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
        [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int GetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility(IntPtr a, int b);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }
}
