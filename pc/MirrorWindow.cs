using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace UsbDisplay;

/// <summary>
/// Cửa sổ hiển thị màn hình điện thoại trên PC. Hình được vẽ thẳng bằng GPU (MirrorRenderer) nên OBS bắt được bằng
/// nguồn "Window Capture" (phương pháp Windows 10 1903+); âm thanh phát ra loa Windows -> OBS "Desktop Audio" hoặc
/// "Application Audio Capture" (UsbDisplay.exe).
/// F11 / nhấp đúp / Alt+Enter: toàn màn hình; Esc: thoát toàn màn hình.
/// </summary>
public sealed class MirrorWindow : Form
{
    public readonly MirrorSession Session;
    MirrorRenderer _renderer;
    readonly string _serial;
    MirrorControl _ctl;
    bool _controlEnabled, _touching;
    MirrorStreamInfo _info;
    bool _fullscreen, _shown, _closing;
    FormWindowState _prevState;
    Rectangle _prevBounds;

    public event Action<string> LogLine;
    public event Action<MirrorStats> StatsUpdated;
    public event Action<string> WaitingFor;
    /// <summary>Phiên kết thúc (lý do, có thể kết nối lại).</summary>
    public event Action<string, bool> SessionEnded;
    public event Action<MirrorStreamInfo> Started;
    /// <summary>Bật/tắt điều khiển bằng F9 ngay trong cửa sổ.</summary>
    public event Action<bool> ControlToggled;

    public MirrorStreamInfo Info => _info;

    public MirrorWindow(string serial, MirrorOptions options)
    {
        Text = "USB Display – Điện thoại";
        BackColor = Color.Black;
        StartPosition = FormStartPosition.Manual;
        KeyPreview = true;
        AutoScaleMode = AutoScaleMode.None;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        // không để GDI xoá nền -> không nháy khi đổi kích thước (swap chain tự vẽ toàn bộ vùng client)
        SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        var wa = Screen.PrimaryScreen!.WorkingArea;
        Bounds = new Rectangle(wa.X + wa.Width / 4, wa.Y + wa.Height / 8, wa.Width / 2, wa.Height * 3 / 4);

        _serial = serial;
        Session = new MirrorSession(serial, options);
        Session.Log += s => LogLine?.Invoke(s);
        Session.Stats += s => StatsUpdated?.Invoke(s);
        Session.Waiting += s => WaitingFor?.Invoke(s);
        Session.StreamStarted += info => BeginInvokeSafe(() => OnStreamStarted(info));
        Session.Ended += (why, lost) => BeginInvokeSafe(() => SessionEnded?.Invoke(why, lost));
    }

    /// <summary>Tạo handle (chưa hiện cửa sổ), khởi tạo GPU rồi kết nối điện thoại. Cửa sổ hiện khi có hình.</summary>
    public void Begin()
    {
        _ = Handle;
        _renderer = new MirrorRenderer(Handle, Math.Max(1, ClientSize.Width), Math.Max(1, ClientSize.Height));
        _renderer.Log += s => LogLine?.Invoke(s);
        _renderer.NeedKeyframe += () => Session.RequestKeyframe();
        Session.Renderer = _renderer;
        Session.Start();
    }

    void BeginInvokeSafe(Action a)
    {
        if (IsDisposed || _closing) return;
        try { BeginInvoke(a); } catch { }
    }

    void OnStreamStarted(MirrorStreamInfo info)
    {
        bool orientationChanged = _info == null || (_info.Width > _info.Height) != (info.Width > info.Height);
        _info = info;
        if (!_fullscreen && orientationChanged) FitToVideo(info.Width, info.Height);
        if (!_shown)
        {
            _shown = true;
            Show();
            Activate();
        }
        if (_controlEnabled) EnsureControl();
        UpdateTitle();
        Started?.Invoke(info);
    }

    /// <summary>Đặt cửa sổ đúng tỉ lệ video, chiếm tối đa ~85% vùng làm việc của màn hình đang đứng.</summary>
    void FitToVideo(int vw, int vh)
    {
        if (WindowState != FormWindowState.Normal) return;
        var wa = Screen.FromRectangle(Bounds).WorkingArea;
        var chrome = new Size(Width - ClientSize.Width, Height - ClientSize.Height);
        if (!_shown) chrome = SizeFromClientSize(new Size(100, 100)) - new Size(100, 100);
        double maxW = wa.Width * 0.85 - chrome.Width, maxH = wa.Height * 0.85 - chrome.Height;
        double sc = Math.Min(maxW / vw, maxH / vh);
        var client = new Size(Math.Max(160, (int)(vw * sc)), Math.Max(160, (int)(vh * sc)));
        var size = client + chrome;
        Bounds = new Rectangle(wa.X + (wa.Width - size.Width) / 2, wa.Y + (wa.Height - size.Height) / 2, size.Width, size.Height);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (ClientSize.Width > 0 && ClientSize.Height > 0) _renderer?.Resize(ClientSize.Width, ClientSize.Height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // nội dung do swap chain vẽ; chỉ yêu cầu vẽ lại khung cuối (vd. sau khi bị che)
        _renderer?.Redraw();
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    // ------------------------------------------------------------------ điều khiển bằng chuột & bàn phím

    /// <summary>Bật/tắt điều khiển điện thoại từ cửa sổ này.</summary>
    public bool ControlEnabled
    {
        get => _controlEnabled;
        set
        {
            if (_controlEnabled == value) return;
            _controlEnabled = value;
            if (value) { if (_info != null) EnsureControl(); }
            else { EndTouch(); _ctl?.Dispose(); _ctl = null; }
            UpdateTitle();
        }
    }

    bool ControlActive => _controlEnabled && _ctl is { Ready: true };

    void EnsureControl()
    {
        if (_ctl != null) return;
        _ctl = Session.ShellMode ? new MirrorControl(Session) : new MirrorControl(_serial);
        _ctl.Log += s => LogLine?.Invoke(s);
        _ctl.Start();
    }

    void UpdateTitle()
    {
        string model = _info?.Model ?? "Điện thoại";
        Text = $"USB Display – {model}" + (_controlEnabled ? "  ·  Điều khiển: BẬT (F9 tắt)" : "  ·  Chỉ xem (F9 bật điều khiển)");
    }

    /// <summary>Điểm trong cửa sổ -> điểm ảnh trên màn hình điện thoại (khớp đúng khung hình đã giữ tỉ lệ).</summary>
    bool MapPoint(Point p, out double x, out double y, bool clamp = false)
    {
        x = y = 0;
        var i = _info;
        if (i == null || i.SrcWidth <= 0 || i.Width <= 0) return false;
        double sc = Math.Min((double)ClientSize.Width / i.Width, (double)ClientSize.Height / i.Height);
        double dw = i.Width * sc, dh = i.Height * sc, dx = (ClientSize.Width - dw) / 2, dy = (ClientSize.Height - dh) / 2;
        double nx = (p.X - dx) / dw, ny = (p.Y - dy) / dh;
        bool inside = nx is >= 0 and <= 1 && ny is >= 0 and <= 1;
        if (!inside && !clamp) return false;
        nx = Math.Clamp(nx, 0, 0.9999); ny = Math.Clamp(ny, 0, 0.9999);
        x = nx * i.SrcWidth; y = ny * i.SrcHeight;
        return true;
    }

    void EndTouch()
    {
        if (!_touching) return;
        _touching = false;
        Capture = false;
        if (MapPoint(PointToClient(Cursor.Position), out var x, out var y, true)) _ctl?.Touch(1, x, y);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!ControlActive) return;
        switch (e.Button)
        {
            case MouseButtons.Left when MapPoint(e.Location, out var x, out var y):
                _touching = true;
                Capture = true;
                _ctl.Touch(0, x, y);
                break;
            case MouseButtons.Right or MouseButtons.XButton1: _ctl.Tap(AndroidKeys.Back); break;
            case MouseButtons.Middle: _ctl.Tap(AndroidKeys.Home); break;
            case MouseButtons.XButton2: _ctl.Tap(AndroidKeys.AppSwitch); break;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_touching && ControlActive && MapPoint(e.Location, out var x, out var y, true)) _ctl.Touch(2, x, y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) EndTouch();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) EndTouch(); // mất chuột giữa chừng (Alt+Tab...) -> nhấc ngón tay, tránh "kẹt" chạm
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (ControlActive && MapPoint(e.Location, out var x, out var y))
            _ctl.Scroll(x, y, e.Delta / 120.0);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        EndTouch();
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        // chữ đã qua bố cục bàn phím / bộ gõ (Unikey...) -> gõ nguyên ký tự sang điện thoại
        if (ControlActive && e.KeyChar >= ' ' && ModifierKeys is Keys.None or Keys.Shift) { _ctl.Text(e.KeyChar.ToString()); e.Handled = true; }
    }

    protected override void OnDoubleClick(EventArgs e)
    {
        base.OnDoubleClick(e);
        if (!ControlActive) ToggleFullscreen(); // khi điều khiển: nhấp đúp là chạm hai lần trên điện thoại
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F11 || keyData == (Keys.Alt | Keys.Enter)) { ToggleFullscreen(); return true; }
        if (keyData == Keys.F9) { ControlEnabled = !ControlEnabled; ControlToggled?.Invoke(ControlEnabled); return true; }
        if (keyData == Keys.Escape && _fullscreen) { ToggleFullscreen(); return true; }
        if (ControlActive && (msg.Msg == 0x100 || msg.Msg == 0x104)) // WM_KEYDOWN / WM_SYSKEYDOWN
        {
            var key = keyData & Keys.KeyCode;
            var mods = keyData & Keys.Modifiers;
            int meta = (mods.HasFlag(Keys.Shift) ? AndroidKeys.MetaShift : 0) | (mods.HasFlag(Keys.Control) ? AndroidKeys.MetaCtrl : 0)
                       | (mods.HasFlag(Keys.Alt) ? AndroidKeys.MetaAlt : 0);
            if (keyData == (Keys.Control | Keys.V))
            {
                // dán chữ từ PC sang điện thoại
                try { if (Clipboard.ContainsText()) _ctl.Text(Clipboard.GetText()); } catch { }
                return true;
            }
            int code = AndroidKeys.Map(key);
            if (code == 0 && mods.HasFlag(Keys.Control)) code = AndroidKeys.Letter(key); // Ctrl+A / C / X / Z...
            if (code != 0) { _ctl.Tap(code, meta); return true; }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    public void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            _prevState = WindowState;
            _prevBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            var scr = Screen.FromControl(this).Bounds;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = scr;
            _fullscreen = true;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = _prevBounds;
            WindowState = _prevState;
            _fullscreen = false;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _closing = true;
        Session.Stop();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _ctl?.Dispose();
        _ctl = null;
        Session.Join(3000);
        _renderer?.Dispose();
    }

    /// <summary>Chụp vùng hình của cửa sổ (đọc từ màn hình – đúng như người dùng / OBS thấy).</summary>
    public void SaveShot(string path)
    {
        var r = RectangleToScreen(ClientRectangle);
        using var bmp = new Bitmap(r.Width, r.Height);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Location, Point.Empty, r.Size);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
}
