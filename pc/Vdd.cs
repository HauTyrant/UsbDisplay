using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace UsbDisplay;

/// <summary>
/// Hỗ trợ Virtual Display Driver (github.com/VirtualDrivers/Virtual-Display-Driver) – driver IddCx
/// đã ký số, tạo màn hình ảo thật cho Windows để thiết bị được dùng như màn hình mở rộng.
/// </summary>
static class Vdd
{
    public const string SettingsPath = @"C:\VirtualDisplayDriver\vdd_settings.xml";

    public static bool IsInstalled => File.Exists(SettingsPath);

    /// <summary>vdd_settings.xml đã có độ phân giải w×h chưa (đọc được không cần quyền admin).</summary>
    public static bool HasMode(int w, int h)
    {
        try
        {
            var res = XDocument.Load(SettingsPath).Root?.Element("resolutions");
            return res != null && res.Elements("resolution").Any(e =>
                e.Element("width")?.Value.Trim() == w.ToString() && e.Element("height")?.Value.Trim() == h.ToString());
        }
        catch { return true; } // không đọc được thì đừng làm phiền người dùng
    }

    /// <summary>Mở chính app với quyền admin để sửa vdd_settings.xml và khởi động lại driver.</summary>
    public static (bool ok, string msg) AddModeElevated(int w, int h, int hz)
    {
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!, $"--vdd-add {w} {h} {hz}")
            {
                UseShellExecute = true,
                Verb = "runas",
            };
            using var p = Process.Start(psi)!;
            p.WaitForExit(60000);
            return p.ExitCode switch
            {
                0 => (true, $"Đã thêm {w}×{h} @ {hz}Hz vào driver ảo và khởi động lại driver."),
                2 => (false, "Không tìm thấy " + SettingsPath + " – hãy cài Virtual Display Driver trước."),
                _ => (false, $"Thêm mode thất bại (mã {p.ExitCode})."),
            };
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (false, "Đã huỷ yêu cầu quyền quản trị.");
        }
    }

    /// <summary>Chạy trong tiến trình đã nâng quyền (tham số --vdd-add).</summary>
    public static int AddModeAndRestart(int w, int h, int hz)
    {
        if (!File.Exists(SettingsPath)) return 2;
        var doc = XDocument.Load(SettingsPath, LoadOptions.PreserveWhitespace);
        var root = doc.Root!;
        bool changed = false;

        var monitors = root.Element("monitors");
        if (monitors == null) { monitors = new XElement("monitors", new XElement("count", 1)); root.AddFirst(monitors); changed = true; }
        var count = monitors.Element("count");
        if (count == null || !int.TryParse(count.Value, out var c) || c < 1)
        {
            monitors.SetElementValue("count", 1);
            changed = true;
        }

        var global = root.Element("global");
        if (global == null) { global = new XElement("global"); root.Add(global); changed = true; }
        if (!global.Elements("g_refresh_rate").Any(e => e.Value.Trim() == hz.ToString()))
        {
            global.Add(new XElement("g_refresh_rate", hz));
            changed = true;
        }

        var res = root.Element("resolutions");
        if (res == null) { res = new XElement("resolutions"); root.Add(res); changed = true; }
        // thêm cả chiều ngang lẫn chiều dọc -> đổi hướng máy tính bảng sau này không phải xin quyền admin lần nữa
        foreach (var (mw, mh) in new[] { (w, h), (h, w) })
        {
            bool exists = res.Elements("resolution").Any(e =>
                e.Element("width")?.Value.Trim() == mw.ToString() &&
                e.Element("height")?.Value.Trim() == mh.ToString() &&
                e.Element("refresh_rate")?.Value.Trim() == hz.ToString());
            if (!exists)
            {
                res.Add(new XElement("resolution",
                    new XElement("width", mw), new XElement("height", mh), new XElement("refresh_rate", hz)));
                changed = true;
            }
        }

        if (changed)
        {
            File.Copy(SettingsPath, SettingsPath + ".bak", true);
            doc.Save(SettingsPath);
        }
        return RestartDriver() ? 0 : 3;
    }

    // ===================== Cài driver (thay cho devcon / setup.exe) =====================

    /// <summary>Thư mục chứa gói driver đã ký (MttVDD.inf / .dll / .cat / vdd_settings.xml) đi kèm app.</summary>
    public static string BundledDriverDir => Path.Combine(AppContext.BaseDirectory, "vdd");

    public static bool IsDeviceInstalled()
    {
        var psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -Command \"@(Get-PnpDevice -Class Display -ErrorAction SilentlyContinue | " +
            "Where-Object { $_.HardwareID -contains 'Root\\MttVDD' }).Count\"")
        { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return int.TryParse(o, out var n) && n > 0;
    }

    /// <summary>Mở chính app với quyền admin để cài driver.</summary>
    public static (bool ok, string msg) InstallElevated(int w, int h, int hz)
    {
        if (!File.Exists(Path.Combine(BundledDriverDir, "MttVDD.inf")))
            return (false, "Không thấy gói driver trong " + BundledDriverDir);
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!, $"--vdd-install \"{BundledDriverDir}\" {w} {h} {hz}")
            { UseShellExecute = true, Verb = "runas" };
            using var p = Process.Start(psi)!;
            p.WaitForExit(180000);
            return p.ExitCode == 0
                ? (true, "Đã cài Virtual Display Driver" + (w > 0 ? $" với mode {w}×{h} @ {hz}Hz." : "."))
                : (false, $"Cài driver thất bại (mã {p.ExitCode}).");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (false, "Đã huỷ yêu cầu quyền quản trị.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwnd);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid classGuid, string desc, IntPtr hwnd, uint flags, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data, uint prop, byte[] buf, uint size);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiCallClassInstaller(uint dif, IntPtr set, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwnd, string hwid, string inf, uint flags, out bool reboot);

    static readonly Guid GUID_DEVCLASS_DISPLAY = new("4d36e968-e325-11ce-bfc1-08002be10318");
    const string HardwareId = @"Root\MttVDD";

    /// <summary>Chạy trong tiến trình đã nâng quyền (tham số --vdd-install).</summary>
    public static int InstallDriver(string dir, int w, int h, int hz, TextWriter log)
    {
        string inf = Path.Combine(dir, "MttVDD.inf");
        if (!File.Exists(inf)) { log.WriteLine("missing inf"); return 10; }

        // 1. File cấu hình mà driver đọc khi khởi động
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        if (!File.Exists(SettingsPath)) File.Copy(Path.Combine(dir, "vdd_settings.xml"), SettingsPath);
        if (w > 0) AddModeToXml(w, h, hz);

        // 2+3. Tạo thiết bị gốc Root\MttVDD (giống "devcon install") rồi cài driver đã ký cho nó
        return InstallRootDriver(inf, HardwareId, GUID_DEVCLASS_DISPLAY, "Display", IsDeviceInstalled(), log);
    }

    /// <summary>Tạo thiết bị "root-enumerated" với hardware ID cho trước (nếu chưa có) và cài driver từ .inf.</summary>
    internal static int InstallRootDriver(string inf, string hardwareId, Guid classGuid, string className, bool alreadyExists, TextWriter log)
    {
        if (!alreadyExists)
        {
            var cls = classGuid;
            IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
            if (set == new IntPtr(-1)) { log.WriteLine("CreateDeviceInfoList " + Marshal.GetLastWin32Error()); return 11; }
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiCreateDeviceInfoW(set, className, ref cls, null, IntPtr.Zero, 1 /*DICD_GENERATE_ID*/, ref data))
                { log.WriteLine("CreateDeviceInfo " + Marshal.GetLastWin32Error()); return 12; }
                byte[] hwid = System.Text.Encoding.Unicode.GetBytes(hardwareId + "\0\0");
                if (!SetupDiSetDeviceRegistryPropertyW(set, ref data, 1 /*SPDRP_HARDWAREID*/, hwid, (uint)hwid.Length))
                { log.WriteLine("SetHardwareId " + Marshal.GetLastWin32Error()); return 13; }
                if (!SetupDiCallClassInstaller(0x19 /*DIF_REGISTERDEVICE*/, set, ref data))
                { log.WriteLine("RegisterDevice " + Marshal.GetLastWin32Error()); return 14; }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }

        if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, inf, 1 /*INSTALLFLAG_FORCE*/, out bool reboot))
        {
            log.WriteLine("UpdateDriver " + Marshal.GetLastWin32Error());
            return 15;
        }
        log.WriteLine("ok reboot=" + reboot);
        return 0;
    }

    static void AddModeToXml(int w, int h, int hz)
    {
        var doc = XDocument.Load(SettingsPath, LoadOptions.PreserveWhitespace);
        var root = doc.Root!;
        var global = root.Element("global") ?? new XElement("global");
        if (global.Parent == null) root.Add(global);
        if (!global.Elements("g_refresh_rate").Any(e => e.Value.Trim() == hz.ToString()))
            global.Add(new XElement("g_refresh_rate", hz));
        var res = root.Element("resolutions") ?? new XElement("resolutions");
        if (res.Parent == null) root.Add(res);
        if (!res.Elements("resolution").Any(e => e.Element("width")?.Value.Trim() == w.ToString()
                                                 && e.Element("height")?.Value.Trim() == h.ToString()
                                                 && e.Element("refresh_rate")?.Value.Trim() == hz.ToString()))
            res.Add(new XElement("resolution", new XElement("width", w), new XElement("height", h), new XElement("refresh_rate", hz)));
        doc.Save(SettingsPath);
    }

    public static bool RestartDriver()
    {
        const string ps =
            "$d = Get-PnpDevice -Class Display -ErrorAction SilentlyContinue | Where-Object { " +
            "$_.HardwareID -contains 'Root\\MttVDD' -or $_.FriendlyName -like '*Virtual Display*' -or $_.FriendlyName -like '*IddSample*' }; " +
            "if (-not $d) { exit 4 }; " +
            "foreach ($x in $d) { Disable-PnpDevice -InstanceId $x.InstanceId -Confirm:$false; Start-Sleep -Milliseconds 800; " +
            "Enable-PnpDevice -InstanceId $x.InstanceId -Confirm:$false }; exit 0";
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{ps}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        p.WaitForExit(45000);
        return p.HasExited && p.ExitCode == 0;
    }
}
