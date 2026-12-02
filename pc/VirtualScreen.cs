using System.Text.Json;

namespace UsbDisplay;

/// <summary>
/// Màn hình ảo (VDD) chỉ có ích khi đang có thiết bị hiển thị nó. Khi phiên kết thúc vì bất kỳ lý do gì
/// (bấm Dừng, đóng app PC, app trên tablet bị tắt, rút cáp, mất tín hiệu) ta tháo nó khỏi desktop để Windows
/// dời mọi cửa sổ về màn hình chính; lúc Bắt đầu phiên mới thì gắn lại đúng vị trí + mode cũ.
/// </summary>
public static class VirtualScreen
{
    sealed class State
    {
        public string Device;
        public int X, Y, W, H, Hz;
    }

    static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UsbDisplay", "virtual-display.json");
    static readonly JsonSerializerOptions Opt = new() { IncludeFields = true };
    static readonly object Gate = new();

    static State LoadState()
    {
        try { return JsonSerializer.Deserialize<State>(File.ReadAllText(FilePath), Opt); }
        catch { return null; }
    }

    static void SaveState(State s)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(s, Opt));
        }
        catch { }
    }

    static void ClearState() { try { File.Delete(FilePath); } catch { } }

    /// <summary>Tháo màn hình ảo <paramref name="device"/> khỏi desktop (ghi nhớ vị trí + mode để gắn lại sau).</summary>
    public static bool Release(string device, Action<string> log)
    {
        lock (Gate)
        {
            var outputs = Displays.Enumerate();
            var o = outputs.FirstOrDefault(x => x.DeviceName == device);
            if (o == null || !o.IsVirtual) return false;
            // Không bao giờ tháo màn hình chính / màn hình duy nhất – sẽ không còn chỗ cho các cửa sổ
            if (o.IsPrimary || outputs.Count < 2) return false;
            var mode = Displays.CurrentMode(device);
            SaveState(new State
            {
                Device = device, X = o.Bounds.X, Y = o.Bounds.Y,
                W = mode?.w ?? o.Bounds.Width, H = mode?.h ?? o.Bounds.Height, Hz = mode?.hz ?? o.RefreshHz,
            });
            var err = Displays.Detach(device);
            log(err == null
                ? $"Đã tắt màn hình ảo {Short(device)} – các cửa sổ trên đó được chuyển về màn hình chính."
                : $"Không tắt được màn hình ảo {Short(device)}: {err}");
            return err == null;
        }
    }

    /// <summary>Tháo mọi màn hình ảo đang gắn (dùng khi mở app: không có phiên nào thì không ai nhìn thấy chúng).</summary>
    public static void ReleaseAll(Action<string> log)
    {
        foreach (var o in Displays.Enumerate().Where(o => o.IsVirtual).ToList()) Release(o.DeviceName, log);
    }

    /// <summary>Có màn hình ảo nào đang bị tháo (sẽ được gắn lại khi Bắt đầu) không.</summary>
    public static DisplayAdapterInfo Detached()
    {
        var st = LoadState();
        var adapters = Displays.Adapters();
        var a = (st != null ? adapters.FirstOrDefault(x => x.DeviceName == st.Device && !x.Attached) : null)
                ?? adapters.FirstOrDefault(x => x.LooksVirtual && !x.Attached);
        return a == null ? null : new DisplayAdapterInfo(a.DeviceName, a.DeviceString);
    }

    public record DisplayAdapterInfo(string DeviceName, string Name);

    /// <summary>
    /// Gắn lại màn hình ảo trước khi lập kế hoạch phiên. <paramref name="monitor"/> là lựa chọn màn hình nguồn
    /// ("auto" hoặc \\.\DISPLAYn). Trả về true nếu vừa gắn lại.
    /// </summary>
    public static bool Restore(string monitor, Action<string> log)
    {
        lock (Gate)
        {
            var st = LoadState();
            var outputs = Displays.Enumerate();
            if (monitor == "auto" && outputs.Any(o => o.IsVirtual)) { ClearState(); return false; }
            if (monitor != "auto" && outputs.Any(o => o.DeviceName == monitor)) return false;

            var adapters = Displays.Adapters();
            var target = monitor != "auto"
                ? adapters.FirstOrDefault(a => a.DeviceName == monitor && !a.Attached)
                : (st != null ? adapters.FirstOrDefault(a => a.DeviceName == st.Device && !a.Attached && a.LooksVirtual) : null)
                  ?? adapters.FirstOrDefault(a => a.LooksVirtual && !a.Attached);
            if (target == null) return false;

            // Vị trí + mode: lấy theo lần tháo trước; không có thì đặt bên phải màn hình chính với mode lớn nhất
            var prim = outputs.FirstOrDefault(o => o.IsPrimary) ?? outputs.FirstOrDefault();
            var modes = Displays.Modes(target.DeviceName);
            var best = modes.OrderByDescending(m => m.w * m.h).ThenByDescending(m => m.hz).FirstOrDefault();
            bool same = st != null && st.Device == target.DeviceName && st.W > 0 && st.H > 0;
            int x = same ? st.X : prim?.Bounds.Right ?? 0, y = same ? st.Y : 0;
            var tries = new List<(int w, int h, int hz)>();
            if (same) { tries.Add((st.W, st.H, st.Hz)); tries.Add((st.W, st.H, 0)); }
            if (best != default) tries.Add(best);
            tries.Add((1920, 1080, 0));

            string err = null;
            foreach (var (w, h, hz) in tries)
            {
                err = Displays.Attach(target.DeviceName, x, y, w, h, hz);
                if (err == null) break;
            }
            if (err != null) { log($"Không bật lại được màn hình ảo {Short(target.DeviceName)}: {err}"); return false; }

            // Chờ DXGI thấy màn hình mới (driver IddCx cần một chút thời gian)
            for (int i = 0; i < 25 && !Displays.Enumerate().Any(o => o.DeviceName == target.DeviceName); i++) Thread.Sleep(200);
            ClearState();
            log($"Đã bật lại màn hình ảo {Short(target.DeviceName)}.");
            return true;
        }
    }

    static string Short(string dev) => dev.Replace(@"\\.\", "");
}
