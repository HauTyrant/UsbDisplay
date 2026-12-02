using System.Drawing;
using System.Runtime.InteropServices;

namespace UsbDisplay;

/// <summary>Một output DXGI (màn hình) – chỉ số adapter/output khớp với ffmpeg ddagrab.</summary>
public sealed class OutputInfo
{
    public int AdapterIndex;
    public int OutputIndex;
    public string AdapterName;
    public uint VendorId;
    public string DeviceName;      // \\.\DISPLAY3
    public string FriendlyName;    // tên EDID, vd. "VDD by MTT"
    public Rectangle Bounds;       // toạ độ desktop (pixel vật lý)
    public int RefreshHz;
    public bool IsVirtual;
    public bool IsPrimary => Bounds.X == 0 && Bounds.Y == 0;

    public string Vendor => VendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 => "AMD",
        0x8086 => "Intel",
        _ => $"0x{VendorId:X4}",
    };

    public override string ToString()
    {
        var tag = IsVirtual ? "  [ẢO]" : IsPrimary ? "  [chính]" : "";
        return $"{DeviceName.Replace(@"\\.\", "")} – {FriendlyName}  {Bounds.Width}×{Bounds.Height} @ {RefreshHz}Hz  ({Vendor}){tag}";
    }
}

public static unsafe class Displays
{
    // ---------------- DXGI (gọi qua vtable, không cần thư viện ngoài) ----------------

    [DllImport("dxgi.dll")]
    static extern int CreateDXGIFactory1(in Guid riid, out IntPtr factory);

    static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_ADAPTER_DESC
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long AdapterLuid;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_OUTPUT_DESC
    {
        public fixed char DeviceName[32];
        public int Left, Top, Right, Bottom;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    static IntPtr Vt(IntPtr obj, int i) => (*(IntPtr**)obj)[i];
    static void Release(IntPtr obj) { if (obj != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vt(obj, 2))(obj); }

    public static List<OutputInfo> Enumerate()
    {
        var names = FriendlyNames();
        var result = new List<OutputInfo>();
        if (CreateDXGIFactory1(IID_IDXGIFactory1, out var factory) < 0) return result;
        try
        {
            for (uint a = 0; ; a++)
            {
                IntPtr adapter;
                // IDXGIFactory::EnumAdapters = vtable[7]
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Vt(factory, 7))(factory, a, &adapter);
                if (hr < 0) break;
                try
                {
                    DXGI_ADAPTER_DESC ad;
                    // IDXGIAdapter::GetDesc = vtable[8]
                    ((delegate* unmanaged[Stdcall]<IntPtr, DXGI_ADAPTER_DESC*, int>)Vt(adapter, 8))(adapter, &ad);
                    string adName = new string(ad.Description);
                    for (uint o = 0; ; o++)
                    {
                        IntPtr output;
                        // IDXGIAdapter::EnumOutputs = vtable[7]
                        hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Vt(adapter, 7))(adapter, o, &output);
                        if (hr < 0) break;
                        try
                        {
                            DXGI_OUTPUT_DESC od;
                            // IDXGIOutput::GetDesc = vtable[7]
                            ((delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTPUT_DESC*, int>)Vt(output, 7))(output, &od);
                            if (od.AttachedToDesktop == 0) continue;
                            string dev = new string(od.DeviceName);
                            names.TryGetValue(dev, out var nm);
                            var info = new OutputInfo
                            {
                                AdapterIndex = (int)a,
                                OutputIndex = (int)o,
                                AdapterName = adName,
                                VendorId = ad.VendorId,
                                DeviceName = dev,
                                FriendlyName = string.IsNullOrWhiteSpace(nm.name) ? "Màn hình" : nm.name,
                                Bounds = Rectangle.FromLTRB(od.Left, od.Top, od.Right, od.Bottom),
                                RefreshHz = CurrentMode(dev)?.hz ?? 60,
                            };
                            string lname = info.FriendlyName.ToLowerInvariant();
                            info.IsVirtual = nm.indirect || lname.Contains("vdd") || lname.Contains("virtual")
                                             || lname.Contains("idd") || lname.Contains("linux fu");
                            result.Add(info);
                        }
                        finally { Release(output); }
                    }
                }
                finally { Release(adapter); }
            }
        }
        finally { Release(factory); }
        return result;
    }

    // ---------------- Tên màn hình (QueryDisplayConfig) ----------------

    [StructLayout(LayoutKind.Sequential)]
    struct LUID { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    struct PATH_SOURCE { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    struct PATH_TARGET
    {
        public LUID adapterId; public uint id; public uint modeInfoIdx; public int outputTechnology;
        public int rotation; public int scaling; public uint refreshNum, refreshDen;
        public int scanLineOrdering; public int targetAvailable; public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PATH_INFO { public PATH_SOURCE source; public PATH_TARGET target; public uint flags; }

    [StructLayout(LayoutKind.Sequential)]
    struct MODE_INFO { public int infoType; public uint id; public LUID adapterId; public fixed byte data[48]; }

    [StructLayout(LayoutKind.Sequential)]
    struct DEVICE_INFO_HEADER { public int type; public uint size; public LUID adapterId; public uint id; }

    [StructLayout(LayoutKind.Sequential)]
    struct SOURCE_DEVICE_NAME { public DEVICE_INFO_HEADER header; public fixed char viewGdiDeviceName[32]; }

    [StructLayout(LayoutKind.Sequential)]
    struct TARGET_DEVICE_NAME
    {
        public DEVICE_INFO_HEADER header; public uint flags; public int outputTechnology;
        public ushort edidManufactureId, edidProductCodeId; public uint connectorInstance;
        public fixed char monitorFriendlyDeviceName[64]; public fixed char monitorDevicePath[128];
    }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPath, out uint numMode);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPath, [Out] PATH_INFO[] paths, ref uint numMode, [Out] MODE_INFO[] modes, IntPtr topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(void* packet);

    const int OUTPUT_TECH_INDIRECT_WIRED = 16, OUTPUT_TECH_INDIRECT_VIRTUAL = 17;

    static Dictionary<string, (string name, bool indirect)> FriendlyNames()
    {
        var map = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            const uint QDC_ONLY_ACTIVE_PATHS = 2;
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out var np, out var nm) != 0) return map;
            var paths = new PATH_INFO[np];
            var modes = new MODE_INFO[nm];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return map;
            for (int i = 0; i < np; i++)
            {
                var src = new SOURCE_DEVICE_NAME();
                src.header.type = 1; // GET_SOURCE_NAME
                src.header.size = (uint)sizeof(SOURCE_DEVICE_NAME);
                src.header.adapterId = paths[i].source.adapterId;
                src.header.id = paths[i].source.id;
                if (DisplayConfigGetDeviceInfo(&src) != 0) continue;

                var tgt = new TARGET_DEVICE_NAME();
                tgt.header.type = 2; // GET_TARGET_NAME
                tgt.header.size = (uint)sizeof(TARGET_DEVICE_NAME);
                tgt.header.adapterId = paths[i].target.adapterId;
                tgt.header.id = paths[i].target.id;
                string friendly = "";
                bool indirect = false;
                if (DisplayConfigGetDeviceInfo(&tgt) == 0)
                {
                    friendly = new string(tgt.monitorFriendlyDeviceName);
                    indirect = tgt.outputTechnology is OUTPUT_TECH_INDIRECT_WIRED or OUTPUT_TECH_INDIRECT_VIRTUAL;
                }
                map[new string(src.viewGdiDeviceName)] = (friendly, indirect);
            }
        }
        catch { }
        return map;
    }

    // ---------------- Chế độ hiển thị ----------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ChangeDisplaySettingsExW(string deviceName, ref DEVMODE devMode, IntPtr hwnd, uint flags, IntPtr lParam);

    const int ENUM_CURRENT_SETTINGS = -1;
    const uint DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000;
    const uint CDS_UPDATEREGISTRY = 1;

    static DEVMODE NewDevMode() => new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };

    public static (int w, int h, int hz)? CurrentMode(string device)
    {
        var dm = NewDevMode();
        if (!EnumDisplaySettingsW(device, ENUM_CURRENT_SETTINGS, ref dm)) return null;
        return ((int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency);
    }

    public static List<(int w, int h, int hz)> Modes(string device)
    {
        var list = new HashSet<(int, int, int)>();
        var dm = NewDevMode();
        for (int i = 0; EnumDisplaySettingsW(device, i, ref dm); i++)
            list.Add(((int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency));
        return list.ToList();
    }

    // ---------------- Gắn / tháo màn hình khỏi desktop ----------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplayDevicesW(string device, uint devNum, ref DISPLAY_DEVICE dd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")]
    static extern int ChangeDisplaySettingsExNull(string deviceName, IntPtr devMode, IntPtr hwnd, uint flags, IntPtr lParam);

    const uint DM_POSITION = 0x20, CDS_NORESET = 0x10000000;
    const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 1;

    public record DisplayAdapter(string DeviceName, string DeviceString, string DeviceId, bool Attached)
    {
        /// <summary>Driver màn hình ảo (IddCx, vd. "Virtual Display Driver" = Root\MttVDD).</summary>
        public bool LooksVirtual =>
            DeviceId.StartsWith(@"Root\", StringComparison.OrdinalIgnoreCase)
            || DeviceString.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
            || DeviceString.Contains("IddCx", StringComparison.OrdinalIgnoreCase)
            || DeviceString.Contains("Idd", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Mọi nguồn hiển thị GDI (\\.\DISPLAYn), kể cả các nguồn đang tháo khỏi desktop (DXGI không liệt kê những nguồn này).</summary>
    public static List<DisplayAdapter> Adapters()
    {
        var list = new List<DisplayAdapter>();
        for (uint i = 0; i < 64; i++)
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevicesW(null, i, ref dd, 0)) break;
            list.Add(new DisplayAdapter(dd.DeviceName, dd.DeviceString ?? "", dd.DeviceID ?? "",
                (dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0));
        }
        return list;
    }

    /// <summary>
    /// Tháo màn hình khỏi desktop (giống "Disconnect this display" trong Cài đặt). Windows tự dời mọi cửa sổ
    /// đang nằm trên đó về màn hình còn lại và chuột không đi lạc sang vùng không còn ai nhìn thấy.
    /// </summary>
    public static string Detach(string device)
    {
        var dm = NewDevMode();
        dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT; // 0×0 tại (0,0) = tháo
        int r = ChangeDisplaySettingsExW(device, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero);
        if (r != 0) return $"ChangeDisplaySettingsEx(tháo) lỗi {r}";
        r = ChangeDisplaySettingsExNull(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
        return r == 0 ? null : $"Áp dụng cấu hình màn hình lỗi {r}";
    }

    /// <summary>Gắn lại màn hình vào desktop tại vị trí + mode cho trước (hz = 0: để Windows chọn).</summary>
    public static string Attach(string device, int x, int y, int w, int h, int hz)
    {
        var dm = NewDevMode();
        dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT | (hz > 0 ? DM_DISPLAYFREQUENCY : 0);
        dm.dmPositionX = x;
        dm.dmPositionY = y;
        dm.dmPelsWidth = (uint)w;
        dm.dmPelsHeight = (uint)h;
        dm.dmDisplayFrequency = (uint)Math.Max(hz, 0);
        int r = ChangeDisplaySettingsExW(device, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero);
        if (r != 0) return $"ChangeDisplaySettingsEx(gắn) lỗi {r}";
        r = ChangeDisplaySettingsExNull(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
        return r == 0 ? null : $"Áp dụng cấu hình màn hình lỗi {r}";
    }

    /// <summary>Đặt độ phân giải + tần số. Trả về null nếu thành công, ngược lại là thông báo lỗi.</summary>
    public static string SetMode(string device, int w, int h, int hz)
    {
        var dm = NewDevMode();
        if (!EnumDisplaySettingsW(device, ENUM_CURRENT_SETTINGS, ref dm)) return "Không đọc được mode hiện tại";
        dm.dmPelsWidth = (uint)w;
        dm.dmPelsHeight = (uint)h;
        dm.dmDisplayFrequency = (uint)hz;
        dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        int r = ChangeDisplaySettingsExW(device, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        return r == 0 ? null : $"ChangeDisplaySettingsEx lỗi {r}";
    }
}
