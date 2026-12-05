using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using UsbDisplay.Ui;

namespace UsbDisplay;

/// <summary>
/// Màn hình chặn lúc mở app khi máy chưa có Virtual Display Driver: giải thích, hướng dẫn từng bước và nút cài.
/// Chỉ khi driver đã cài (có màn hình ảo) mới vào được giao diện chính.
/// </summary>
public sealed class VddGate : ScrollPage
{
    public const string ManualUrl = "https://github.com/VirtualDrivers/Virtual-Display-Driver";

    /// <summary>Driver ảo đã sẵn sàng: đã cài MttVDD hoặc Windows đang có (hoặc đang tạm tắt) một màn hình ảo.</summary>
    /// Chỉ có file cấu hình (vdd_settings.xml) mà Windows không có màn hình ảo thì CHƯA tính là sẵn sàng.
    public static bool Ready() => Vdd.HasVirtualDisplay();

    /// <summary>Đã cài (có file cấu hình) nhưng driver không chạy -> giao diện "Sửa driver".</summary>
    readonly bool _repair = Vdd.IsInstalled;

    /// <summary>Gọi khi driver đã cài xong -> mở giao diện chính.</summary>
    public event Action Passed;

    readonly FlatButton _btnInstall, _btnRecheck, _btnManual, _btnExit;
    readonly TextBlock _status;
    readonly IconGlyph _statusIcon;
    readonly HStack _statusRow;
    bool _busy, _passed;
    // cài thủ công ở ngoài app -> tự nhận ra khi driver xuất hiện
    readonly System.Windows.Forms.Timer _watch = new() { Interval = 3000 };

    public VddGate() : base(new VStack { Pad = new Padding(36, 40, 36, 36), Gap = 16 })
    {
        MaxContentWidth = 720;
        Dock = DockStyle.Fill;
        var page = Content;

        // -- tiêu đề --
        var head = new HStack { Gap = 16 };
        head.Add(new IconGlyph(Glyphs.Display, 20) { Box = 56, Color = () => Theme.Accent, Circle = () => Theme.AccentSoft });
        var titles = new VStack { Gap = 4 };
        titles.Add(new TextBlock(_repair ? "Màn hình ảo chưa hoạt động" : "Cài màn hình ảo để bắt đầu", 20, true),
                   new TextBlock(_repair ? "Driver đã cài nhưng Windows không tạo được màn hình ảo – cần sửa trước khi dùng" : "Bước bắt buộc – chỉ làm một lần", 10.5f) { Color = () => Theme.TextMuted });
        head.Add(titles, 1);
        page.Add(head);

        page.Add(new TextBlock(
            "USB Display xuất hình ra một MÀN HÌNH ẢO, nhờ vậy máy tính bảng / điện thoại trở thành màn hình mở rộng thật sự " +
            "(kéo cửa sổ sang, độ phân giải và tần số quét riêng) thay vì chỉ nhân bản màn hình chính.\n" +
            "Màn hình ảo do Virtual Display Driver tạo ra – driver miễn phí, mã nguồn mở, đã ký số. Gói driver đi kèm sẵn trong app, không cần tải thêm.",
            10.5f) { Color = () => Theme.TextMuted });

        // -- hướng dẫn --
        var guide = new VStack { Card = true, Pad = new Padding(22, 20, 22, 20), Gap = 14 };
        var gh = new HStack { Gap = 12 };
        gh.Add(new IconGlyph(Glyphs.Info, 12) { Box = 34, Color = () => Theme.Accent, Circle = () => Theme.AccentSoft });
        gh.Add(new TextBlock("Hướng dẫn cài", 11.5f, true) { SingleLine = true }, 1);
        guide.Add(gh);
        guide.Add(Step(1, "Bấm nút  " + InstallText + "  ở dưới."));
        guide.Add(Step(2, "Windows hỏi “Bạn có muốn cho phép ứng dụng này thay đổi thiết bị?” (UAC) – bấm  Yes / Có."));
        guide.Add(Step(3, "Nếu Windows Security hỏi có tin cậy phần mềm của nhà phát hành “MikeTheTech” không – bấm  Install / Cài đặt."));
        guide.Add(Step(4, "Chờ vài giây: màn hình có thể nháy đen một lần khi màn hình ảo được tạo. Xong app sẽ tự mở giao diện chính."));
        page.Add(guide);

        // -- trạng thái --
        _statusIcon = new IconGlyph(Glyphs.Info, 11) { Box = 22 };
        _status = new TextBlock("", 10);
        _statusRow = new HStack { Gap = 8, Visible = false };
        _statusRow.Add(_statusIcon).Add(_status, 1);
        page.Add(_statusRow);

        // -- nút --
        _btnInstall = new FlatButton(InstallText, ButtonKind.Primary, _repair ? Glyphs.Refresh : Glyphs.Download) { MinHeight = 44, FontSize = 11, HPad = 22 };
        _btnRecheck = new FlatButton("Kiểm tra lại", ButtonKind.Secondary, Glyphs.Refresh) { MinHeight = 44 };
        _btnInstall.Click += (_, _) => Install();
        _btnRecheck.Click += (_, _) => Recheck(true);
        var row = new HStack { Gap = 12 }.Add(_btnInstall).Add(_btnRecheck).Spacer();
        page.Add(row);
        page.GapBefore(row, 6);

        // -- cài thủ công / thoát --
        var manual = new VStack { Card = true, Pad = new Padding(22, 16, 22, 16), Gap = 10 };
        manual.Add(new TextBlock("Cài bằng nút không được?", 10.5f, true));
        manual.Add(new TextBlock(
            "Tải bản cài “Virtual Display Driver” (VDD by MTT) từ trang GitHub chính thức, chạy trình cài, rồi quay lại đây bấm  Kiểm tra lại. " +
            "Nếu vừa cài xong mà vẫn chưa nhận, hãy khởi động lại máy.", 10) { Color = () => Theme.TextMuted });
        _btnManual = new FlatButton("Mở trang Virtual Display Driver", ButtonKind.Subtle, Glyphs.Network) { HPad = 8 };
        _btnManual.Click += (_, _) => { try { Process.Start(new ProcessStartInfo(ManualUrl) { UseShellExecute = true }); } catch { } };
        _btnExit = new FlatButton("Thoát", ButtonKind.Subtle) { HPad = 12 };
        _watch.Tick += (_, _) => Recheck(false);
        _btnExit.Click += (_, _) => FindForm()?.Close();
        var diag = new FlatButton("Sao chép thông tin lỗi", ButtonKind.Subtle, Glyphs.Copy) { HPad = 8 };
        diag.Click += async (_, _) => await CopyDiagnostics();
        manual.Add(new HStack { Gap = 8 }.Add(_btnManual).Add(diag).Spacer().Add(_btnExit));
        manual.Add(new TextBlock("Vẫn không được? Bấm  Sao chép thông tin lỗi  rồi dán gửi cho người hỗ trợ (Zalo / Messenger…).", 9.5f) { Color = () => Theme.TextFaint });
        page.Add(manual);
        page.GapBefore(manual, 10);

        if (!File.Exists(Path.Combine(Vdd.BundledDriverDir, "MttVDD.inf")))
            SetStatus(Glyphs.Warning, () => Theme.Warning, "Không thấy gói driver đi kèm (thư mục vdd cạnh UsbDisplay.exe). Hãy giải nén lại đầy đủ app, hoặc cài thủ công theo hướng dẫn bên dưới.");
        else if (_repair && MainForm.ShotPath == null)
            ShowDeviceStatusLater();
    }

    async Task CopyDiagnostics()
    {
        var text = await Task.Run(Vdd.Diagnostics);
        if (IsDisposed) return;
        try
        {
            Clipboard.SetText(text);
            SetStatus(Glyphs.Check, () => Theme.Success, "Đã sao chép thông tin lỗi – dán (Ctrl+V) vào tin nhắn gửi cho người hỗ trợ.");
        }
        catch
        {
            var f = Path.Combine(Path.GetTempPath(), "UsbDisplay-chan-doan.txt");
            File.WriteAllText(f, text);
            SetStatus(Glyphs.Info, () => Theme.Accent, "Đã lưu thông tin lỗi vào " + f);
        }
    }

    string InstallText =>_repair ? "Sửa driver màn hình ảo" : "Cài driver màn hình ảo";

    static string StatusSuffix(string st) =>
        st == null ? " (không thấy thiết bị “Virtual Display Driver” trong Device Manager)" : " (trạng thái thiết bị: " + st + ")";

    /// <summary>Driver đã cài nhưng không chạy: cho biết tình trạng trong Device Manager để dễ hỗ trợ.</summary>
    async void ShowDeviceStatusLater()
    {
        var st = await Task.Run(Vdd.DeviceStatus);
        if (IsDisposed || _busy || _passed) return;
        SetStatus(Glyphs.Warning, () => Theme.Warning,
            "Đã có file cấu hình driver nhưng Windows không có màn hình ảo" + StatusSuffix(st) + ". Bấm Sửa để cài lại và bật lại driver.");
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && MainForm.ShotPath == null) _watch.Start(); else _watch.Stop();
    }

    protected override void Dispose(bool disposing) { if (disposing) _watch.Dispose(); base.Dispose(disposing); }

    static Control Step(int n, string text)
    {
        var h = new HStack { Gap = 12, AlignTop = true };
        h.Add(new NumberBadge(n)).Add(new TextBlock(text, 10.5f), 1);
        return h;
    }

    void SetStatus(string glyph, Func<Color> color, string text)
    {
        _statusIcon.Glyph = glyph;
        _statusIcon.Color = color;
        _statusIcon.Invalidate();
        _status.Color = color;
        _status.Text = text;
        _statusRow.Visible = true;
        _status.Invalidate();
    }

    void SetBusy(bool busy)
    {
        _busy = busy;
        _btnInstall.Enabled = !busy;
        _btnRecheck.Enabled = !busy;
        _btnInstall.Invalidate();
        _btnRecheck.Invalidate();
    }

    void Ui(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); } catch { }
    }

    async void Install()
    {
        if (_busy) return;
        SetBusy(true);
        SetStatus(Glyphs.Clock, () => Theme.Accent, (_repair ? "Đang sửa (cài lại + bật lại driver)…" : "Đang cài…") + " hãy bấm Yes khi Windows hỏi quyền quản trị.");
        var (ok, msg) = await Task.Run(() => Vdd.InstallElevated(0, 0, 0));
        if (IsDisposed) return;
        if (!ok)
        {
            SetBusy(false);
            SetStatus(Glyphs.Error, () => Theme.Danger, msg + " Bấm cài lại, hoặc cài thủ công theo hướng dẫn bên dưới.");
            return;
        }
        SetStatus(Glyphs.Clock, () => Theme.Accent, "Đã cài driver – đang chờ Windows tạo màn hình ảo…");
        // driver vừa cài: Windows cần vài giây để dựng màn hình ảo
        bool seen = await Task.Run(() =>
        {
            for (int i = 0; i < 30; i++)
            {
                try { if (Displays.Enumerate().Any(o => o.IsVirtual) || VirtualScreen.Detached() != null) return true; } catch { }
                Thread.Sleep(500);
            }
            return false;
        });
        if (IsDisposed) return;
        SetBusy(false);
        if (seen || Ready()) { Pass(); return; }
        SetStatus(Glyphs.Warning, () => Theme.Warning, "Driver đã cài nhưng Windows chưa tạo màn hình ảo" + StatusSuffix(await Task.Run(Vdd.DeviceStatus)) + ". Hãy khởi động lại máy rồi mở lại app; nếu vẫn vậy, cài thủ công theo hướng dẫn bên dưới.");
    }

    void Recheck(bool manual)
    {
        if (_busy) return;
        if (Ready()) { Pass(); return; }
        if (manual) SetStatus(Glyphs.Warning, () => Theme.Warning, "Chưa thấy Virtual Display Driver trên máy. Hãy cài bằng nút ở trên, hoặc cài thủ công rồi bấm Kiểm tra lại.");
    }

    void Pass()
    {
        if (_passed) return;
        _passed = true;
        _watch.Stop();
        SetStatus(Glyphs.Check, () => Theme.Success, "Đã có màn hình ảo – đang mở app…");
        Ui(() => Passed?.Invoke());
    }

    /// <summary>Vòng tròn có số thứ tự bước.</summary>
    sealed class NumberBadge : UiControl
    {
        readonly int _n;
        public NumberBadge(int n) { _n = n; TabStop = false; }
        public override Size GetPreferredSize(Size proposed) => new(S(26), S(26));
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Theme.HighQuality(g);
            using (var b = new SolidBrush(Theme.AccentSoft)) g.FillEllipse(b, 0, 0, Width - 1, Height - 1);
            TextRenderer.DrawText(g, _n.ToString(), Theme.Semibold(9.5f, DeviceDpi), ClientRectangle, Theme.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }
}
