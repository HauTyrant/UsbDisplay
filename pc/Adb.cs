using System.Diagnostics;
using System.Text;

namespace UsbDisplay;

/// <summary>Bao bọc adb.exe (Android platform-tools).</summary>
static class Adb
{
    static string _path;

    public static string PathOrNull
    {
        get
        {
            if (_path != null) return _path;
            var candidates = new List<string>
            {
                Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe"),
                Path.Combine(AppContext.BaseDirectory, "adb.exe"),
            };
            foreach (var env in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            {
                var v = Environment.GetEnvironmentVariable(env);
                if (!string.IsNullOrEmpty(v)) candidates.Add(Path.Combine(v, "platform-tools", "adb.exe"));
            }
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Android", "Sdk", "platform-tools", "adb.exe"));
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (dir.Length > 0) candidates.Add(Path.Combine(dir.Trim('"'), "adb.exe"));
            }
            _path = candidates.FirstOrDefault(File.Exists);
            return _path;
        }
    }

    public static (int code, string output) Run(string args, int timeoutMs = 15000)
    {
        var exe = PathOrNull ?? throw new FileNotFoundException(
            "Không tìm thấy adb.exe. Đặt thư mục platform-tools cạnh UsbDisplay.exe hoặc thêm vào PATH.");
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var p = Process.Start(psi)!;
        var sb = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit(timeoutMs))
        {
            // Client đã thoát nhưng adb server nó vừa khởi động vẫn giữ pipe output -> không phải timeout thật
            if (p.HasExited) lock (sb) return (p.ExitCode, sb.ToString().Trim());
            // Không giết client: nếu client này đang khởi động adb server (vd. sau khi Unity tắt adb) thì server
            // chết theo khi client bị giết giữa chừng (đã đo: server mới bị thay lần nữa sau ~5 s) -> mất kết nối thêm lần nữa.
            // Để client tự kết thúc ở nền; người gọi coi như lỗi timeout.
            return (-1, sb + "\n(timeout)");
        }
        p.WaitForExit();
        lock (sb) return (p.ExitCode, sb.ToString().Trim());
    }

    public record DeviceEntry(string Serial, string State, string Description)
    {
        public override string ToString() => State == "device" ? $"{Description}  [{Serial}]" : $"{Serial}  ({State})";
    }

    public static List<DeviceEntry> Devices()
    {
        var list = new List<DeviceEntry>();
        var (_, output) = Run("devices -l", 10000);
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("List of") || line.StartsWith("*")) continue;
            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            string model = parts.FirstOrDefault(p => p.StartsWith("model:"))?.Substring(6).Replace('_', ' ') ?? parts[0];
            list.Add(new DeviceEntry(parts[0], parts[1], model));
        }
        return list;
    }

    public static string Shell(string serial, string cmd, int timeoutMs = 15000)
        => Run($"-s {serial} shell {cmd}", timeoutMs).output;

    public static bool Forward(string serial, int localPort, string remote, out string message)
    {
        var (code, output) = Run($"-s {serial} forward tcp:{localPort} {remote}");
        message = output;
        return code == 0;
    }

    public static void RemoveForward(string serial, int localPort)
    {
        try { Run($"-s {serial} forward --remove tcp:{localPort}", 5000); } catch { }
    }

    public static (bool ok, string output) Install(string serial, string apk)
    {
        var (code, output) = Run($"-s {serial} install -r -g \"{apk}\"", 120000);
        return (code == 0 && output.Contains("Success"), output);
    }

    public static bool IsPackageInstalled(string serial, string pkg)
        => Shell(serial, $"pm path {pkg}").Contains("package:");
}
