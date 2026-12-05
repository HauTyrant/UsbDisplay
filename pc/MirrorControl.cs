using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace UsbDisplay;

/// <summary>
/// Điều khiển điện thoại bằng chuột / bàn phím của PC: chạy com.usbdisplay.InputServer trên điện thoại bằng quyền shell
/// của adb (app_process, như scrcpy) và gửi lệnh dạng dòng chữ qua stdin. Không cần bật trợ năng trên điện thoại.
/// </summary>
public sealed class MirrorControl : IDisposable
{
    readonly string _serial;
    Process _proc;
    StreamWriter _in;
    readonly object _lock = new();
    volatile bool _ready, _disposed;

    public event Action<string> Log;
    readonly MirrorSession _session;
    public bool Ready => _session != null ? _session.Connected : _ready;

    public MirrorControl(string serial) { _serial = serial; }

    /// <summary>Gửi lệnh qua kết nối của phiên chiếu (chế độ quay bằng adb) – không cần tiến trình riêng.</summary>
    public MirrorControl(MirrorSession session) { _session = session; _serial = session.Serial; }

    /// <summary>Khởi động tiến trình điều khiển (chạy nền, không chặn).</summary>
    public void Start()
    {
        if (_session != null) return;
        Task.Run(() =>
        {
            try
            {
                var pm = Adb.Shell(_serial, "pm path com.usbdisplay", 10000);
                var apk = pm.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("package:"))?.Substring(8);
                if (string.IsNullOrEmpty(apk)) { Log?.Invoke("Điều khiển: chưa cài app USB Display trên điện thoại"); return; }
                var psi = new ProcessStartInfo(Adb.PathOrNull!, $"-s {_serial} shell CLASSPATH={apk} app_process / com.usbdisplay.InputServer")
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardInputEncoding = new UTF8Encoding(false),
                };
                var p = Process.Start(psi)!;
                lock (_lock)
                {
                    if (_disposed) { try { p.Kill(); } catch { } return; }
                    _proc = p;
                    _in = p.StandardInput;
                    _in.AutoFlush = true;
                    _in.NewLine = "\n";
                }
                p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log?.Invoke("Điều khiển: " + e.Data); };
                p.BeginErrorReadLine();
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    if (line == "ready") { _ready = true; Log?.Invoke("Điều khiển bằng chuột & bàn phím: sẵn sàng"); }
                    else if (line.Length > 0) Log?.Invoke("Điều khiển: " + line);
                }
                if (!_disposed) Log?.Invoke("Điều khiển: tiến trình trên điện thoại đã dừng");
            }
            catch (Exception e) { Log?.Invoke("Điều khiển lỗi: " + e.Message); }
            finally { _ready = false; }
        });
    }

    void Send(string line)
    {
        if (_session != null) { _session.SendControl(line); return; }
        if (!_ready) return;
        lock (_lock)
        {
            try { _in?.WriteLine(line); } catch { _ready = false; }
        }
    }

    static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>Chạm: 0 = xuống, 1 = nhấc, 2 = di chuyển. Toạ độ điểm ảnh màn hình điện thoại.</summary>
    public void Touch(int action, double x, double y) => Send($"t {action} {F(x)} {F(y)}");
    public void Scroll(double x, double y, double dy, double dx = 0) => Send($"s {F(x)} {F(y)} {F(dy)} {F(dx)}");
    public void Key(bool down, int keycode, int meta = 0) => Send($"k {(down ? 0 : 1)} {keycode} {meta}");
    public void Tap(int keycode, int meta = 0) { Key(true, keycode, meta); Key(false, keycode, meta); }
    public void Text(string s) { if (!string.IsNullOrEmpty(s)) Send("x " + Convert.ToBase64String(Encoding.UTF8.GetBytes(s))); }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _ready = false;
            try { _in?.Close(); } catch { }
            try { if (_proc is { HasExited: false }) _proc.Kill(); } catch { }
            _proc?.Dispose();
            _proc = null;
        }
    }
}

/// <summary>Mã phím Android (android.view.KeyEvent) cho các phím Windows không phải chữ.</summary>
static class AndroidKeys
{
    public const int Home = 3, Back = 4, Up = 19, Down = 20, Left = 21, Right = 22, VolUp = 24, VolDown = 25, Power = 26,
        Tab = 61, Space = 62, Enter = 66, Del = 67, Escape = 111, ForwardDel = 112, MoveHome = 122, MoveEnd = 123,
        PageUp = 92, PageDown = 93, AppSwitch = 187, Menu = 82, Paste = 279;
    public const int MetaShift = 0x1 | 0x40, MetaAlt = 0x2 | 0x10, MetaCtrl = 0x1000 | 0x2000;

    /// <summary>Phím đặc biệt -> keycode Android (0 = không phải phím đặc biệt, để WM_CHAR gõ chữ).</summary>
    public static int Map(System.Windows.Forms.Keys k) => k switch
    {
        System.Windows.Forms.Keys.Enter => Enter,
        System.Windows.Forms.Keys.Back => Del,
        System.Windows.Forms.Keys.Delete => ForwardDel,
        System.Windows.Forms.Keys.Tab => Tab,
        System.Windows.Forms.Keys.Up => Up,
        System.Windows.Forms.Keys.Down => Down,
        System.Windows.Forms.Keys.Left => Left,
        System.Windows.Forms.Keys.Right => Right,
        System.Windows.Forms.Keys.Home => MoveHome,
        System.Windows.Forms.Keys.End => MoveEnd,
        System.Windows.Forms.Keys.PageUp => PageUp,
        System.Windows.Forms.Keys.PageDown => PageDown,
        System.Windows.Forms.Keys.Escape => Back,
        _ => 0,
    };

    /// <summary>Phím chữ/số -> keycode Android (dùng cho tổ hợp Ctrl+A, Ctrl+C...).</summary>
    public static int Letter(System.Windows.Forms.Keys k) =>
        k is >= System.Windows.Forms.Keys.A and <= System.Windows.Forms.Keys.Z ? 29 + (k - System.Windows.Forms.Keys.A)
        : k is >= System.Windows.Forms.Keys.D0 and <= System.Windows.Forms.Keys.D9 ? 7 + (k - System.Windows.Forms.Keys.D0)
        : 0;
}
