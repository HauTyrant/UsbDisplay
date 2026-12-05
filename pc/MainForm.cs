using System.Drawing;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;
using UsbDisplay.Ui;

namespace UsbDisplay;

public sealed class Settings
{
    public string Monitor = "auto";   // auto = màn hình ảo (mở rộng) – mặc định
    public int SettingsVersion;       // 2: Monitor mặc định chuyển về màn hình ảo
    public string Codec = "auto";
    public string Encoder = "auto";
    public int BitrateMbps = 0;
    public int Fps = 0;
    public bool MatchMode = true;
    public bool Portrait = false;
    public bool Cursor = true;
    public bool ShowStats = false;
    public string AudioMode = "auto"; // auto / dev:<id thiết bị phát> / mirror / off
    public string Input = "touch";
    public bool ReleaseVirtual = true; // ngắt kết nối -> tắt màn hình ảo, cửa sổ về màn hình chính
    public bool AutoStart = false;     // tự bắt đầu khi cắm máy tính bảng
    public int DevW, DevH, DevHz;      // kích thước máy tính bảng lần dùng gần nhất (để biết mode cần thêm trước khi kết nối)
    public string Theme = "auto";      // auto / light / dark
    public bool MicEnabled = false;    // dùng micro máy tính bảng làm đầu vào âm thanh cho PC
    public string MicTarget = "auto";  // auto (micro ảo đầu tiên) / dev:<id thiết bị phát> / none
    public string MicSource = "voice"; // voice (lọc ồn, khử vọng) / raw
    // chiếu điện thoại lên PC
    public string MirrorCodec = "h264";
    public int MirrorMaxSize = -1, MirrorFps = 0, MirrorBitrate = 0;
    public bool MirrorAudio = true, MirrorTopMost = false, MirrorSkipConsent = false, MirrorControl = true;
    public string MirrorAudioDevice = "default";

    static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UsbDisplay", "settings.json");
    static readonly JsonSerializerOptions Opt = new() { IncludeFields = true, WriteIndented = true };

    public static Settings Load()
    {
        Settings s;
        try { s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Opt) ?? new Settings(); }
        catch { s = new Settings(); }
        if (s.SettingsVersion < 2)
        {
            // bản 1.2+: luôn xuất ra màn hình ảo theo mặc định (tên \\.\DISPLAYn cũ có thể đã đổi)
            s.Monitor = "auto";
            s.SettingsVersion = 2;
        }
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opt));
        }
        catch { }
    }

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, Opt), Opt);
}

public sealed partial class MainForm : Form
{
    // ---- chụp ảnh giao diện để kiểm tra (--uishot) ----
    public static string ShotPath, ShotPage = "home", ShotTheme, ShotDemo;

    // ---- trạng thái ----
    readonly Settings _settings = Settings.Load();
    Session _session;
    HashSet<string> _encoders;
    string _ffmpeg;
    Settings _snap;
    DeviceHello _lastHello;
    StreamPlan _plan;
    bool _streaming, _startPending, _loading = true, _demoLive;
    string _lastError;
    (int w, int h, int hz)? _missingMode;
    List<Adb.DeviceEntry> _devices = new();
    readonly HashSet<string> _seenReady = new();
    readonly Dictionary<string, string> _names = new();
    bool _polling, _devicesLoaded;
    readonly System.Windows.Forms.Timer _poll = new() { Interval = 2000 };

    // ---- khung ----
    readonly VStack _sidebar = new() { Pad = new Padding(12, 14, 12, 14), Gap = 2 };
    readonly Panel _host = new() { Dock = DockStyle.Fill };
    readonly NavItem _navHome = new("Trang chính", Glyphs.Home), _navSettings = new("Cài đặt", Glyphs.Settings), _navLog = new("Nhật ký", Glyphs.Log);
    readonly TextBlock _sideFooter = new("Phiên bản 1.2  ·  © " + DonateForm.Author, 8.5f) { Color = () => Theme.TextFaint };
    readonly DonateCard _donateCard = new();
    readonly FlatButton _btnDonate =new("Ủng hộ tác giả", ButtonKind.Subtle, "") { HPad = 10 };
    ScrollPage _pageHome, _pageSettings;
    VStack _pageLog;

    // ---- trang chính ----
    readonly Illustration _illus = new();
    readonly StatusPill _pill = new();
    readonly TextBlock _heroTitle = new("", 17, true);
    readonly TextBlock _heroDesc = new("", 10) { Color = () => Theme.TextMuted };
    readonly TextBlock _heroError = new("", 9.5f) { Color = () => Theme.Warning, Visible = false };
    readonly DropDown _cboDevice = new() { PreferredWidth = 300 };
    HStack _deviceRow;
    readonly FlatButton _btnMain = new("Bắt đầu", ButtonKind.Primary, Glyphs.Play) { FontSize = 11, MinHeight = 44, MinWidth = 190, HPad = 24 };
    readonly ToggleSwitch _swAutoHero = new();
    readonly VStack _checkCard = new() { Card = true, Pad = new Padding(20, 18, 20, 18), Gap = 14 };
    readonly StatTile _tFps = new("Khung hình", Glyphs.Video), _tLat = new("Độ trễ USB", Glyphs.Clock),
        _tRate = new("Băng thông", Glyphs.Network), _tAudio = new("Âm thanh", Glyphs.Volume);
    readonly DropDown _cboAudio = new();
    readonly TextBlock _lblAudio = new("", 9) { Color = () => Theme.TextMuted };
    readonly FlatButton _btnTone = new("Phát âm thử", ButtonKind.Secondary, Glyphs.Volume);
    readonly Segmented _segInput = new(("Cảm ứng", Glyphs.Touch), ("Chuột", Glyphs.Mouse), ("Tắt", null));
    readonly Segmented _segOrient = new(("Ngang", null), ("Dọc", null));
    readonly TextBlock _lblInput = new("", 9) { Color = () => Theme.TextMuted };
    static readonly string MicGlyph = ((char)0xE720).ToString();
    readonly ToggleSwitch _swMic = new();
    readonly DropDown _cboMic = new();
    readonly Segmented _segMicSrc = new(("Giọng nói (lọc ồn)", null), ("Âm thanh gốc", null)) { SegmentMinWidth = 150 };
    readonly LevelMeter _micMeter = new();
    readonly TextBlock _lblMic = new("", 9) { Color = () => Theme.TextMuted };
    readonly FlatButton _btnMicDefault = new("Đặt làm micro mặc định", ButtonKind.Secondary, MicGlyph);
    readonly FlatButton _btnMicInstall = new("Tải micro ảo (VB-CABLE)…", ButtonKind.Secondary, Glyphs.Download);
    List<CoreAudio.VirtualMic> _vmics = new();
    string _micState;
    bool _fillingMic;

    // ---- cài đặt ----
    readonly DropDown _cboMonitor = new() { PreferredWidth = 320 };
    readonly FlatButton _btnRescan = new("", ButtonKind.Subtle, Glyphs.Refresh) { MinHeight = 36 };
    readonly ToggleSwitch _swMatch = new(), _swRelease = new(), _swCursor = new(), _swStats = new(), _swAuto = new();
    readonly FlatButton _btnVdd = new("Cài đặt…", ButtonKind.Secondary, Glyphs.Download);
    SettingRow _rowVdd;
    readonly DropDown _cboCodec = new() { PreferredWidth = 220 }, _cboEncoder = new() { PreferredWidth = 220 },
        _cboBitrate = new() { PreferredWidth = 220 }, _cboFps = new() { PreferredWidth = 220 };
    readonly FlatButton _btnInstall = new("Cài / cập nhật", ButtonKind.Secondary, Glyphs.Download);
    readonly Segmented _segTheme = new(("Tự động", null), ("Sáng", null), ("Tối", null)) { SegmentMinWidth = 84 };
    readonly TextBlock _about = new("", 9) { Color = () => Theme.TextMuted };

    // ---- nhật ký ----
    readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, WordWrap = true };

    public MainForm()
    {
        Text = "USB Display";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        Theme.Apply(ShotTheme ?? _settings.Theme);
        if (ShotPath != null) { Opacity = 0; ShowInTaskbar = false; }
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);

        BuildSidebar();
        BuildHome();
        BuildMirror();
        BuildSettings();
        BuildLog();

        _host.Controls.Add(_pageHome);
        _host.Controls.Add(_pageMirror);
        _host.Controls.Add(_pageSettings);
        _host.Controls.Add(_pageLog);
        Controls.Add(_host);
        Controls.Add(_sidebar);

        // Chưa có driver màn hình ảo -> chỉ hiện màn hình cài đặt driver, cài xong mới vào app
        if (ShotPage == "vddgate" || (ShotPath == null && !VddGate.Ready()))
        {
            _gate = new VddGate();
            _gate.Passed += EnterApp;
            _host.Visible = false;
            _sidebar.Visible = false;
            Controls.Add(_gate);
            _gate.BringToFront();
        }

        LoadSettingsToUi();
        ShowPage(_navHome);
        SizeToDpi();
        ApplyTheme();
        _loading = false;

        Theme.Changed += OnThemeChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _poll.Tick += (_, _) => { if (_session == null) RefreshDevicesAsync(); };

        FormClosing += (_, _) =>
        {
            _poll.Stop();
            SaveSettings();
            StopMirror();
            _reconnectGen++;
            if (_pendingRelease is { } held)
            {
                _pendingRelease = null;
                try { VirtualScreen.Release(held, _ => { }); } catch { }
            }
            var s = _session;
            if (s == null) return;
            // Chờ phiên dọn dẹp xong (gồm tắt màn hình ảo) trước khi tiến trình thoát
            s.Stop();
            s.Join(5000);
        };
        FormClosed += (_, _) =>
        {
            Theme.Changed -= OnThemeChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        };
        Shown += OnShown;
    }

    // =====================================================================
    // Dựng giao diện
    // =====================================================================

    static TextBlock H1(string t) => new(t, 20, true);
    static TextBlock Sub(string t) => new(t, 10) { Color = () => Theme.TextMuted };
    static TextBlock Section(string t) => new(t, 11, true);
    static VStack Card(Padding pad, int gap = 12) => new() { Card = true, Pad = pad, Gap = gap };

    static HStack CardHeader(string glyph, string title)
    {
        var h = new HStack { Gap = 12 };
        h.Add(new IconGlyph(glyph, 12) { Box = 34, Color = () => Theme.Accent, Circle = () => Theme.AccentSoft });
        h.Add(new TextBlock(title, 11.5f, true) { SingleLine = true }, 1);
        return h;
    }

    void BuildSidebar()
    {
        _sidebar.Dock = DockStyle.Left;
        var spacer = new Control { TabStop = false };
        _sidebar.Add(new Brand(), _navHome, _navMirror, _navSettings, _navLog, spacer, _donateCard, _btnDonate, _sideFooter);
        _sidebar.GapBefore(_sideFooter, 10);
        _btnDonate.Click += (_, _) => ShowDonate();
        _donateCard.Click += (_, _) => ShowDonate();
        // cửa sổ đủ cao -> thẻ có mã QR; thấp -> chỉ một nút gọn (không đè lên các mục điều hướng)
        void FitDonate()
        {
            bool big = _sidebar.Height >= this.S(660);
            if (_donateCard.Visible != big) { _donateCard.Visible = big; _btnDonate.Visible = !big; _sidebar.PerformLayout(); }
        }
        _btnDonate.Visible = false;
        _sidebar.Resize += (_, _) => FitDonate();
        _sidebar.GapBefore(_navHome, 22);
        _sidebar.Fill = spacer;
        foreach (var n in new[] { _navHome, _navMirror, _navSettings, _navLog }) n.Click += (s, _) => ShowPage((NavItem)s);
    }

    void BuildHome()
    {
        var page = new VStack { Pad = new Padding(32, 28, 32, 32), Gap = 16 };

        // -- tiêu đề --
        page.Add(H1("Màn hình phụ"), Sub("Dùng máy tính bảng / điện thoại Android làm màn hình thứ hai cho máy tính qua cáp USB."));

        // -- thẻ trạng thái chính --
        var right = new VStack { Gap = 8 };
        var pillRow = new HStack().Add(_pill).Spacer();
        _deviceRow = new HStack { Gap = 10 };
        _deviceRow.Add(new TextBlock("Thiết bị", 10) { Color = () => Theme.TextMuted, SingleLine = true }).Add(_cboDevice);
        _deviceRow.Spacer();
        _deviceRow.Visible = false;
        var btnRow = new HStack { Gap = 12 }.Add(_btnMain).Spacer();
        var autoRow = new HStack { Gap = 10 }.Add(_swAutoHero).Add(new TextBlock("Tự động bắt đầu khi cắm máy tính bảng", 9.5f) { Color = () => Theme.TextMuted, SingleLine = true }).Spacer();
        right.Add(pillRow, _heroTitle, _heroDesc, _heroError, _deviceRow, btnRow, autoRow);
        right.GapBefore(btnRow, 14);
        right.GapBefore(autoRow, 10);
        right.GapBefore(_heroTitle, 10);
        var heroRow = new HStack { Gap = 28 }.Add(_illus).Add(right, 1);
        var hero = Card(new Padding(24, 24, 24, 22));
        hero.Add(heroRow);
        page.Add(hero);

        // -- việc cần chuẩn bị --
        _checkCard.Visible = false;
        page.Add(_checkCard);

        // -- hiệu năng --
        var perf = Section("Hiệu năng");
        page.Add(perf);
        page.GapBefore(perf, 12);
        page.Add(new HStack { Gap = 12 }.Add(_tFps, 1).Add(_tLat, 1).Add(_tRate, 1).Add(_tAudio, 1));
        ResetTiles();

        // -- tuỳ chọn nhanh --
        var quick = Section("Tuỳ chọn nhanh");
        page.Add(quick);
        page.GapBefore(quick, 12);

        var audio = Card(new Padding(20, 18, 20, 20), 12);
        audio.Add(CardHeader(Glyphs.Volume, "Âm thanh trên máy tính bảng"), _cboAudio, _lblAudio, new HStack().Add(_btnTone).Spacer());
        var ctl = Card(new Padding(20, 18, 20, 20), 10);
        var lblTouch = new TextBlock("Khi chạm vào máy tính bảng", 9.5f) { Color = () => Theme.TextMuted };
        var lblOrient = new TextBlock("Hướng màn hình", 9.5f) { Color = () => Theme.TextMuted };
        ctl.Add(CardHeader(Glyphs.Touch, "Điều khiển & hướng"), lblTouch, _segInput, _lblInput, lblOrient, _segOrient);
        ctl.GapBefore(lblTouch, 14);
        ctl.GapBefore(lblOrient, 14);
        page.Add(new HStack { Gap = 16 }.Add(audio, 1).Add(ctl, 1));

        // -- micro --
        var mic = Card(new Padding(20, 18, 20, 20), 10);
        var micHead = CardHeader(MicGlyph, "Micro của máy tính bảng");
        micHead.Add(_swMic);
        var micDesc = new TextBlock("Dùng micro của máy tính bảng để gọi điện, họp trực tuyến hay ghi âm trên máy tính.", 9.5f) { Color = () => Theme.TextMuted };
        var micTo = new TextBlock("Đưa tiếng vào", 9.5f) { Color = () => Theme.TextMuted };
        var micQ = new TextBlock("Kiểu thu", 9.5f) { Color = () => Theme.TextMuted };
        var micLvl = new TextBlock("Mức âm", 9.5f) { Color = () => Theme.TextMuted };
        var srcRow = new HStack().Add(_segMicSrc).Spacer();
        mic.Add(micHead, micDesc, micTo, _cboMic, micQ, srcRow, micLvl, _micMeter, _lblMic, new HStack { Gap = 10 }.Add(_btnMicDefault).Add(_btnMicInstall).Spacer());
        mic.GapBefore(micTo, 12);
        mic.GapBefore(micQ, 14);
        mic.GapBefore(micLvl, 14);
        page.Add(mic);

        _pageHome = new ScrollPage(page) { Dock = DockStyle.Fill };

        // -- sự kiện --
        _btnMain.Click += (_, _) => OnMainButton();
        _cboDevice.SelectedIndexChanged += (_, _) => { if (!_loading) UpdateHero(); };
        _swAutoHero.CheckedChanged += (_, _) => SetAutoStart(_swAutoHero.Checked);
        _cboAudio.Opening += (_, _) => FillAudioDevices(_cboAudio.SelectedKey ?? _settings.AudioMode);
        _cboAudio.SelectedIndexChanged += (_, _) =>
        {
            if (_fillingAudio) return;
            UpdateAudioHint();
            if (_session != null) _session.AudioMode = _cboAudio.SelectedKey;
            SaveSettings();
        };
        _btnTone.Click += (_, _) => PlayTestTone();
        _swMic.CheckedChanged += (_, _) => { if (_loading) return; ApplyMic(); };
        _cboMic.Opening += (_, _) => FillMicDevices(_cboMic.SelectedKey ?? _settings.MicTarget);
        _cboMic.SelectedIndexChanged += (_, _) => { if (_fillingMic || _loading) return; ApplyMic(); };
        _segMicSrc.SelectedIndexChanged += (_, _) => { if (_loading) return; ApplyMic(); };
        _btnMicDefault.Click += (_, _) =>
        {
            var vm = SelectedVirtualMic();
            if (vm == null) return;
            Log(CoreAudio.SetDefaultEndpoint(vm.Capture.Id)
                ? $"Đã đặt “{vm.Capture.Name}” làm micro mặc định của Windows."
                : "Không đặt được micro mặc định – hãy chọn trong Cài đặt âm thanh của Windows.");
            UpdateMicHint();
        };
        _btnMicInstall.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true }); }
            catch (Exception ex) { Log("Không mở được trình duyệt: " + ex.Message); }
            Log("Cài VB-CABLE (chạy VBCABLE_Setup_x64.exe bằng quyền quản trị → Install Driver), rồi quay lại đây – danh sách micro tự cập nhật.");
        };
        Activated += (_, _) =>
        {
            if (_loading || ShotPath != null) return;
            FillMicDevices(_cboMic.SelectedKey ?? _settings.MicTarget);
            UpdateChecklist();
        };
        _segInput.SelectedIndexChanged += (_, _) =>
        {
            UpdateInputHint();
            if (_session != null) _session.Input.Mode = CurrentInputMode();
            SaveSettings();
        };
        _segOrient.SelectedIndexChanged += (_, _) =>
        {
            _illus.Portrait = _segOrient.SelectedIndex == 1;
            _illus.Invalidate();
            SaveSettings();
            if (_loading) return;
            UpdateChecklist();
            // đang chạy -> kết nối lại theo hướng mới (nếu driver ảo đã có mode tương ứng)
            if (_session != null && NeededMode() == null) RestartSession();
            UpdateInputHint();
        };
    }

    void BuildSettings()
    {
        var page = new VStack { Pad = new Padding(32, 28, 32, 32), Gap = 10 };
        page.Add(H1("Cài đặt"), Sub("Mặc định đã được chọn để có hình nét nhất và độ trễ thấp nhất – thường không cần thay đổi."));

        VStack Group(string title, params SettingRow[] rows)
        {
            var sec = Section(title);
            page.Add(sec);
            page.GapBefore(sec, 22);
            var c = Card(new Padding(0, 2, 0, 2), 0);
            rows[0].Divider = false;
            c.Add(rows);
            page.Add(c);
            return c;
        }

        _rowVdd = new SettingRow(Glyphs.Display, "Màn hình ảo (driver)", "", _btnVdd);
        Group("Màn hình",
            new SettingRow(Glyphs.Display, "Màn hình hiển thị lên máy tính bảng",
                "Mặc định xuất ra màn hình ảo để máy tính bảng là màn hình MỞ RỘNG. Chọn một màn hình thật nếu chỉ muốn nhân bản nó.",
                _cboMonitor, _btnRescan),
            new SettingRow(Glyphs.Sparkle, "Khớp độ phân giải với máy tính bảng",
                "Đặt màn hình ảo đúng độ phân giải và tần số quét của thiết bị để hình sắc nét, không co giãn.", _swMatch),
            new SettingRow(Glyphs.Plug, "Đưa cửa sổ về màn hình chính khi ngắt kết nối",
                "Rút cáp, đóng app hay mất kết nối: tắt màn hình ảo để không cửa sổ nào bị kẹt ở màn hình không ai nhìn thấy.", _swRelease),
            _rowVdd);

        Group("Hình ảnh",
            new SettingRow(Glyphs.Video, "Định dạng nén (codec)", "HEVC đẹp hơn ở cùng băng thông; H.264 tương thích với nhiều thiết bị hơn.", _cboCodec),
            new SettingRow(Glyphs.Speed, "Bộ mã hoá", "Dùng card đồ hoạ (GPU) để nén nhanh, ít trễ và nhẹ máy.", _cboEncoder),
            new SettingRow(Glyphs.Network, "Băng thông tối đa", "Tự động theo độ phân giải và tần số quét. Tăng lên nếu hình bị nhoè khi chuyển động nhanh.", _cboBitrate),
            new SettingRow(Glyphs.Clock, "Số khung hình mỗi giây", "Mặc định bằng tần số quét của máy tính bảng.", _cboFps),
            new SettingRow(Glyphs.Mouse, "Hiện con trỏ chuột", "Vẽ con trỏ chuột của máy tính lên hình trên máy tính bảng.", _swCursor),
            new SettingRow(Glyphs.Info, "Hiện thông số trên máy tính bảng", "Hiển thị fps, băng thông, thời gian giải mã ở góc màn hình máy tính bảng.", _swStats));

        Group("Kết nối",
            new SettingRow(Glyphs.Usb, "Tự động bắt đầu khi cắm máy tính bảng", "Mở app này lên rồi cắm cáp là dùng được ngay, không cần bấm Bắt đầu.", _swAuto),
            new SettingRow(Glyphs.Tablet, "Ứng dụng trên máy tính bảng", "Cài hoặc cập nhật app USB Display lên thiết bị đang cắm (app cũng tự cài khi bấm Bắt đầu).", _btnInstall));

        Group("Giao diện",
            new SettingRow(Glyphs.Color, "Chủ đề màu", "Tự động theo chế độ Sáng / Tối của Windows.", _segTheme));

        page.Add(_about);
        page.GapBefore(_about, 18);

        _pageSettings = new ScrollPage(page) { Dock = DockStyle.Fill, Visible = false };

        _cboCodec.SetItems(new[] { new Choice("auto", "Tự động (khuyên dùng)"), new Choice("hevc", "HEVC / H.265"), new Choice("h264", "H.264") }, "auto");
        _cboEncoder.SetItems(new[]
        {
            new Choice("auto", "Tự động theo card đồ hoạ"), new Choice("nvenc", "NVIDIA NVENC"), new Choice("amf", "AMD AMF"),
            new Choice("qsv", "Intel QuickSync"), new Choice("sw", "CPU (chậm hơn)"),
        }, "auto");

        _btnRescan.Click += (_, _) => RefreshMonitors();
        _cboMonitor.Opening += (_, _) => RefreshMonitors();
        _btnVdd.Click += (_, _) => AddVddMode();
        _btnInstall.Click += (_, _) => InstallApk();
        _swAuto.CheckedChanged += (_, _) => SetAutoStart(_swAuto.Checked);
        _swRelease.CheckedChanged += (_, _) => { if (_session != null) _session.ReleaseVirtualOnEnd = _swRelease.Checked; SaveSettings(); };
        foreach (var sw in new[] { _swMatch, _swCursor, _swStats }) sw.CheckedChanged += (_, _) => SaveSettings();
        foreach (var dd in new[] { _cboMonitor, _cboCodec, _cboEncoder, _cboBitrate, _cboFps }) dd.SelectedIndexChanged += (_, _) => SaveSettings();
        _segTheme.SelectedIndexChanged += (_, _) =>
        {
            if (_loading) return;
            Theme.Apply(_segTheme.SelectedIndex switch { 1 => "light", 2 => "dark", _ => "auto" });
            SaveSettings();
        };
    }

    void BuildLog()
    {
        _pageLog = new VStack { Pad = new Padding(32, 28, 32, 28), Gap = 10, Dock = DockStyle.Fill, Visible = false };
        var copy = new FlatButton("Sao chép", ButtonKind.Secondary, Glyphs.Copy);
        var clear = new FlatButton("Xoá", ButtonKind.Secondary, Glyphs.Delete);
        copy.Click += (_, _) => { try { if (_log.TextLength > 0) Clipboard.SetText(_log.Text); } catch { } };
        clear.Click += (_, _) => _log.Clear();
        var head = new HStack { Gap = 8 }.Add(H1("Nhật ký"), 1).Add(copy).Add(clear);
        var card = Card(new Padding(16, 12, 6, 12), 0);
        card.Add(_log);
        card.Fill = _log;
        _pageLog.Add(head, Sub("Chi tiết kỹ thuật của từng phiên kết nối – hữu ích khi cần tìm nguyên nhân lỗi."), card);
        _pageLog.Fill = card;
        _pageLog.GapBefore(card, 16);
    }

    void ShowPage(NavItem nav)
    {
        foreach (var n in new[] { _navHome, _navMirror, _navSettings, _navLog }) n.Selected = n == nav;
        _pageHome.Visible = nav == _navHome;
        _pageMirror.Visible = nav == _navMirror;
        _pageSettings.Visible = nav == _navSettings;
        _pageLog.Visible = nav == _navLog;
        if (nav == _navLog) { _log.SelectionStart = _log.TextLength; _log.ScrollToCaret(); }
    }

    // =====================================================================
    // DPI + theme
    // =====================================================================

    void SizeToDpi()
    {
        _sidebar.Width = this.S(248);
        MinimumSize = new Size(this.S(900), this.S(640));
        _log.Font = Theme.Font(9.5f, DeviceDpi, FontStyle.Regular, "Consolas");
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // ước lượng kích thước cửa sổ theo DPI thật của màn hình chứa nó, không vượt quá vùng làm việc
        var wa = Screen.FromControl(this).WorkingArea;
        ClientSize = new Size(Math.Min(this.S(1060), wa.Width - 40), Math.Min(this.S(860), wa.Height - 60));
        CenterToScreen();
        SizeToDpi();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        SizeToDpi();
        PerformLayout();
        Invalidate(true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ThemeTitleBar(this);
    }

    void OnUserPreferenceChanged(object s, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            SafeUi(Theme.Refresh);
    }

    void OnThemeChanged() => SafeUi(ApplyTheme);

    void ApplyTheme()
    {
        BackColor = Theme.Bg;
        _host.BackColor = Theme.Bg;
        _sidebar.BackColor = Theme.Sidebar;
        _log.BackColor = Theme.Surface;
        _log.ForeColor = Theme.Text;
        void Walk(Control c)
        {
            if (c is VStack v) v.ApplyTheme();
            foreach (Control k in c.Controls) Walk(k);
        }
        Walk(this);
        Theme.ThemeTitleBar(this);
        Theme.ThemeScrollbars(_pageHome);
        Theme.ThemeScrollbars(_pageSettings);
        Theme.ThemeScrollbars(_log);
        Invalidate(true);
    }

    void SafeUi(Action a)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        try { BeginInvoke(a); } catch (InvalidOperationException) { }
    }

    // =====================================================================
    // Cài đặt <-> UI
    // =====================================================================

    void LoadSettingsToUi()
    {
        _cboCodec.SelectKey(_settings.Codec);
        _cboEncoder.SelectKey(_settings.Encoder);
        var rates = new List<int> { 0, 20, 40, 60, 80, 100, 150, 200 };
        if (!rates.Contains(_settings.BitrateMbps)) rates.Add(_settings.BitrateMbps);
        _cboBitrate.SetItems(rates.OrderBy(x => x).Select(r => new Choice(r.ToString(), r == 0 ? "Tự động (khuyên dùng)" : $"{r} Mbps")), _settings.BitrateMbps.ToString());
        var fps = new List<int> { 0, 30, 60, 90, 120, 144, 165 };
        if (!fps.Contains(_settings.Fps)) fps.Add(_settings.Fps);
        _cboFps.SetItems(fps.OrderBy(x => x).Select(f => new Choice(f.ToString(), f == 0 ? "Theo máy tính bảng" : $"{f} khung hình/giây")), _settings.Fps.ToString());
        _segInput.SelectedIndex = _settings.Input switch { "mouse" => 1, "off" => 2, _ => 0 };
        _segOrient.SelectedIndex = _settings.Portrait ? 1 : 0;
        _illus.Portrait = _settings.Portrait;
        _swMatch.Checked = _settings.MatchMode;
        _swCursor.Checked = _settings.Cursor;
        _swStats.Checked = _settings.ShowStats;
        _swRelease.Checked = _settings.ReleaseVirtual;
        _swAuto.Checked = _swAutoHero.Checked = _settings.AutoStart;
        _segTheme.SelectedIndex = _settings.Theme switch { "light" => 1, "dark" => 2, _ => 0 };
        _swMic.Checked = _settings.MicEnabled;
        _segMicSrc.SelectedIndex = _settings.MicSource == "raw" ? 1 : 0;
        LoadMirrorSettings();
        UpdateInputHint();
    }

    Settings SaveSettings()
    {
        if (_loading) return _settings.Clone();
        _settings.Codec = _cboCodec.SelectedKey ?? "auto";
        _settings.Encoder = _cboEncoder.SelectedKey ?? "auto";
        _settings.Input = _segInput.SelectedIndex switch { 1 => "mouse", 2 => "off", _ => "touch" };
        _settings.BitrateMbps = int.TryParse(_cboBitrate.SelectedKey, out var br) ? br : 0;
        _settings.Fps = int.TryParse(_cboFps.SelectedKey, out var f) ? f : 0;
        _settings.MatchMode = _swMatch.Checked;
        _settings.Portrait = _segOrient.SelectedIndex == 1;
        _settings.Cursor = _swCursor.Checked;
        _settings.ShowStats = _swStats.Checked;
        _settings.ReleaseVirtual = _swRelease.Checked;
        _settings.AutoStart = _swAuto.Checked;
        _settings.Theme = Theme.Mode;
        if (_cboAudio.SelectedKey != null) _settings.AudioMode = _cboAudio.SelectedKey;
        _settings.MicEnabled = _swMic.Checked;
        _settings.MicSource = _segMicSrc.SelectedIndex == 1 ? "raw" : "voice";
        if (_cboMic.SelectedKey != null) _settings.MicTarget = _cboMic.SelectedKey;
        if (_cboMonitor.SelectedKey != null) _settings.Monitor = _cboMonitor.SelectedKey;
        SaveMirrorSettings();
        if (ShotPath == null) _settings.Save(); // chế độ chụp thử không được đụng vào cài đặt thật
        return _settings.Clone();
    }

    void SetAutoStart(bool on)
    {
        if (_swAuto.Checked != on) _swAuto.Checked = on;
        if (_swAutoHero.Checked != on) _swAutoHero.Checked = on;
        SaveSettings();
        // bật lên khi thiết bị đang cắm sẵn -> bắt đầu luôn
        if (on && !_loading && _session == null && !_startPending && SelectedDevice?.State == "device") StartSession();
    }

    InputMode CurrentInputMode() => _segInput.SelectedIndex switch { 1 => InputMode.Mouse, 2 => InputMode.Off, _ => InputMode.Touch };

    void UpdateInputHint()
    {
        _lblInput.Text = _segInput.SelectedIndex switch
        {
            1 => "Chạm để di chuyển và bấm chuột, như dùng bàn di chuột.",
            2 => "Máy tính bảng chỉ hiển thị, không điều khiển máy tính.",
            _ => "Chạm, vuốt, chụm hai ngón như một màn hình cảm ứng thật.",
        } + (_segOrient.SelectedIndex == 1 && NeededMode() != null ? "\nCần thêm hướng dọc cho màn hình ảo – xem mục Cần chuẩn bị ở trên." : "");
    }

    // =====================================================================
    // Khởi động
    // =====================================================================

    VddGate _gate;

    void OnShown(object sender, EventArgs e)
    {
        ApplyTheme(); // lúc này mọi handle đã có -> thanh cuộn tối áp dụng được
        if (_gate != null)
        {
            Theme.ThemeScrollbars(_gate);
            Log("Chưa cài Virtual Display Driver – đang chờ cài driver màn hình ảo.");
            if (ShotPath != null) _ = TakeShotLater();
            return;
        }
        StartApp();
    }

    /// <summary>Driver ảo vừa cài xong trên màn hình chặn -> mở giao diện chính.</summary>
    void EnterApp()
    {
        if (_gate == null) return;
        var g = _gate;
        _gate = null;
        Controls.Remove(g);
        g.Dispose();
        _sidebar.Visible = true;
        _host.Visible = true;
        ApplyTheme();
        Log("Đã có màn hình ảo.");
        StartApp();
    }

    async void StartApp()
    {
        // Chưa có phiên nào thì không ai nhìn thấy màn hình ảo (vd. lần trước app bị tắt ngang) -> đưa cửa sổ về màn hình chính
        if (_settings.ReleaseVirtual && ShotPath == null)
            try { VirtualScreen.ReleaseAll(Log); } catch (Exception ex) { Log("Tắt màn hình ảo lỗi: " + ex.Message); }
        RefreshMonitors();
        UpdateVddRow();
        FillAudioDevices(_settings.AudioMode);
        FillMicDevices(_settings.MicTarget);
        _ffmpeg = FfmpegEncoder.FindFfmpeg();
        UpdateAbout();
        UpdateHero();
        UpdateChecklist();
        RefreshDevicesAsync();
        _poll.Start();

        if (ShotPath != null) _ = TakeShotLater();

        if (_ffmpeg == null)
        {
            Log("KHÔNG tìm thấy ffmpeg.exe. Tải bản build Windows (ffmpeg >= 6.1, ví dụ gyan.dev \"full\" hoặc BtbN) và đặt ffmpeg.exe cạnh UsbDisplay.exe hoặc trong PATH.");
            return;
        }
        Log("ffmpeg: " + _ffmpeg);
        Log("Đang dò encoder phần cứng…");
        _encoders = await Task.Run(() => FfmpegEncoder.ProbeEncoders(_ffmpeg, s => SafeUi(() => Log(s))));
        Log("Encoder dùng được: " + (_encoders.Count > 0 ? string.Join(", ", _encoders) : "(không có)"));
        UpdateAbout();
        if (_startPending) { _startPending = false; StartSession(); }
        UpdateHero();
    }

    void UpdateAbout()
    {
        _about.Text = "USB Display 1.2  ·  ffmpeg: " + (_ffmpeg ?? "không tìm thấy") + "  ·  adb: " + (Adb.PathOrNull ?? "không tìm thấy") +
                      (_encoders != null ? "  ·  encoder: " + (_encoders.Count > 0 ? string.Join(", ", _encoders) : "CPU") : "");
    }

    // =====================================================================
    // Thiết bị Android
    // =====================================================================

    Adb.DeviceEntry SelectedDevice => _devices.FirstOrDefault(d => d.Serial == _cboDevice.SelectedKey);

    string NameOf(Adb.DeviceEntry d) => d == null ? "" : _names.TryGetValue(d.Serial, out var n) ? n : d.Description;

    void RefreshDevicesAsync()
    {
        if (_polling) return;
        _polling = true;
        Task.Run(() => Adb.PathOrNull == null ? null : Adb.Devices()).ContinueWith(t => SafeUi(() =>
        {
            _polling = false;
            ApplyDevices(t.IsCompletedSuccessfully ? t.Result : null);
        }));
    }

    void ApplyDevices(List<Adb.DeviceEntry> list)
    {
        bool first = !_devicesLoaded;
        _devicesLoaded = true;
        list ??= new();
        string keep = _cboDevice.SelectedKey;
        bool changed = list.Count != _devices.Count || list.Where((d, i) => d != _devices[i]).Any();
        _devices = list;
        if (changed || first)
        {
            var ready = list.FirstOrDefault(d => d.State == "device")?.Serial;
            var sel = list.Any(d => d.Serial == keep && d.State == "device") ? keep : ready ?? keep;
            _cboDevice.SetItems(list.Select(d => new Choice(d.Serial, DeviceLabel(d))), sel);
            UpdateMirrorDevices();
            _deviceRow.Visible = list.Count > 1;
            foreach (var d in list.Where(d => d.State == "device" && !_names.ContainsKey(d.Serial))) FetchName(d.Serial);
            foreach (var d in list.Where(d => d.State == "unauthorized" && !_seenReady.Contains("?" + d.Serial)))
            {
                Log($"{d.Serial}: chưa cấp quyền – mở khoá máy tính bảng và bấm \"Cho phép gỡ lỗi USB\".");
                _seenReady.Add("?" + d.Serial);
            }
        }

        // tự bắt đầu khi một thiết bị MỚI cắm vào (bấm Dừng thì không tự bật lại cho đến khi cắm lại cáp)
        var readyNow = list.Where(d => d.State == "device").Select(d => d.Serial).ToHashSet();
        var fresh = readyNow.Where(s => !_seenReady.Contains(s)).ToList();
        _seenReady.RemoveWhere(s => !s.StartsWith("?") && !readyNow.Contains(s));
        foreach (var s in fresh) _seenReady.Add(s);
        if (fresh.Count > 0 && _settings.AutoStart && _session == null && !_startPending && ShotPath == null)
        {
            _cboDevice.SelectKey(fresh[0]);
            Log("Đã cắm " + NameOf(list.First(d => d.Serial == fresh[0])) + " – tự động bắt đầu.");
            StartSession();
        }
        if (changed || first) { UpdateHero(); UpdateChecklist(); }
    }

    string DeviceLabel(Adb.DeviceEntry d) => d.State switch
    {
        "device" => NameOf(d),
        "unauthorized" => $"{d.Serial} (chờ cho phép)",
        _ => $"{d.Serial} ({d.State})",
    };

    void FetchName(string serial)
    {
        _names[serial] = _devices.FirstOrDefault(d => d.Serial == serial)?.Description ?? serial;
        Task.Run(() =>
        {
            string man = Adb.Shell(serial, "getprop ro.product.manufacturer", 5000).Trim();
            string model = Adb.Shell(serial, "getprop ro.product.model", 5000).Trim();
            if (man.Length > 0) man = char.ToUpper(man[0]) + man[1..].ToLowerInvariant();
            return model.StartsWith(man, StringComparison.OrdinalIgnoreCase) || man.Length == 0 ? model : $"{man} {model}";
        }).ContinueWith(t => SafeUi(() =>
        {
            if (!t.IsCompletedSuccessfully || string.IsNullOrWhiteSpace(t.Result) || t.Result.Contains("error", StringComparison.OrdinalIgnoreCase)) return;
            _names[serial] = t.Result;
            _cboDevice.SetItems(_devices.Select(d => new Choice(d.Serial, DeviceLabel(d))), _cboDevice.SelectedKey);
            UpdateMirrorDevices();
            UpdateHero();
        }));
    }

    // =====================================================================
    // Thẻ trạng thái + danh sách cần chuẩn bị
    // =====================================================================

    void UpdateHero()
    {
        var d = SelectedDevice;
        string name = NameOf(d);
        bool running = _session != null || _demoLive;
        SceneState st;
        if (running && _streaming)
        {
            st = SceneState.Live;
            _pill.Set("Đang hiển thị", () => Theme.Success, () => Theme.SuccessSoft, true);
            _heroTitle.Text = $"{(string.IsNullOrEmpty(name) ? "Máy tính bảng" : name)} đang là màn hình phụ";
            _heroDesc.Text = PlanText();
        }
        else if (running || _startPending)
        {
            st = SceneState.Connecting;
            _pill.Set("Đang kết nối", () => Theme.Accent, () => Theme.AccentSoft, true);
            _heroTitle.Text = _startPending ? "Đang chuẩn bị…" : "Đang kết nối…";
            _heroDesc.Text = _startPending
                ? "Đang dò bộ mã hoá video của máy tính – sẽ tự bắt đầu ngay sau đó."
                : $"Đang mở app trên {(string.IsNullOrEmpty(name) ? "máy tính bảng" : name)}. Lần đầu có thể mất vài giây để cài app.";
        }
        else if (Adb.PathOrNull == null)
        {
            st = SceneState.Problem;
            _pill.Set("Thiếu thành phần", () => Theme.Warning, () => Theme.WarningSoft);
            _heroTitle.Text = "Chưa thể kết nối";
            _heroDesc.Text = "Không tìm thấy adb.exe (thư mục platform-tools) cạnh UsbDisplay.exe.";
        }
        else if (d == null)
        {
            st = SceneState.NoDevice;
            _pill.Set(_devicesLoaded ? "Chưa kết nối" : "Đang tìm thiết bị", () => Theme.TextMuted, () => Theme.SurfaceAlt, !_devicesLoaded);
            _heroTitle.Text = "Cắm máy tính bảng vào máy tính";
            _heroDesc.Text = "Dùng cáp USB, rồi bật “Gỡ lỗi USB” (USB debugging) trong Tuỳ chọn nhà phát triển của máy tính bảng. App sẽ tự nhận ra thiết bị.";
        }
        else if (d.State == "unauthorized")
        {
            st = SceneState.Waiting;
            _pill.Set("Chờ cho phép", () => Theme.Warning, () => Theme.WarningSoft, true);
            _heroTitle.Text = "Bấm “Cho phép” trên máy tính bảng";
            _heroDesc.Text = "Mở khoá màn hình máy tính bảng và chấp nhận Gỡ lỗi USB cho máy tính này (nên đánh dấu “Luôn cho phép”).";
        }
        else if (d.State != "device")
        {
            st = SceneState.Waiting;
            _pill.Set("Chưa sẵn sàng", () => Theme.Warning, () => Theme.WarningSoft);
            _heroTitle.Text = "Máy tính bảng chưa sẵn sàng";
            _heroDesc.Text = $"Trạng thái: {d.State}. Thử rút cáp ra rồi cắm lại.";
        }
        else
        {
            st = SceneState.Ready;
            _pill.Set("Sẵn sàng", () => Theme.Accent, () => Theme.AccentSoft);
            _heroTitle.Text = $"{name} đã sẵn sàng";
            _heroDesc.Text = _ffmpeg == null
                ? "Thiếu ffmpeg.exe – xem mục cần chuẩn bị bên dưới."
                : "Bấm Bắt đầu để dùng máy tính bảng làm màn hình phụ.";
        }

        _heroError.Visible = !running && !_startPending && !string.IsNullOrEmpty(_lastError);
        _heroError.Text = "Lần trước: " + _lastError;
        _illus.State = st;

        if (running || _startPending)
        {
            _btnMain.Text = _startPending ? "Huỷ" : "Dừng";
            _btnMain.Kind = ButtonKind.Danger;
            _btnMain.Glyph = Glyphs.Stop;
            _btnMain.Enabled = true;
        }
        else
        {
            _btnMain.Text = "Bắt đầu";
            _btnMain.Kind = ButtonKind.Primary;
            _btnMain.Glyph = Glyphs.Play;
            _btnMain.Enabled = d?.State == "device" && _ffmpeg != null;
        }
        _pageHome?.PerformLayout();
    }

    string PlanText()
    {
        var p = _plan;
        if (p == null) return "";
        string codec = p.Encoder.Codec == "hevc" ? "HEVC" : "H.264";
        string enc = p.Encoder.Family switch { "nvenc" => "NVIDIA", "amf" => "AMD", "qsv" => "Intel", _ => "CPU" };
        string mode = p.Output.IsVirtual ? "màn hình mở rộng" : "nhân bản " + p.Output.FriendlyName;
        return $"{p.Width}×{p.Height}  ·  {p.Encoder.Fps} Hz  ·  {codec} ({enc})  ·  {mode}";
    }

    void UpdateChecklist()
    {
        var items = new List<Control>();
        if (Adb.PathOrNull == null)
            items.Add(CheckItem(Glyphs.Error, () => Theme.Danger, () => Theme.DangerSoft, "Thiếu adb (platform-tools)",
                "Đặt thư mục platform-tools cạnh UsbDisplay.exe để máy tính nói chuyện được với máy tính bảng qua USB.", null));
        if (_ffmpeg == null)
            items.Add(CheckItem(Glyphs.Error, () => Theme.Danger, () => Theme.DangerSoft, "Thiếu ffmpeg.exe",
                "Tải ffmpeg bản Windows (6.1 trở lên, ví dụ gyan.dev “full”) và đặt ffmpeg.exe cạnh UsbDisplay.exe.", null));
        if (!_vddWorking)
        {
            var b = new FlatButton("Cài màn hình ảo", ButtonKind.Primary, Glyphs.Download);
            b.Click += (_, _) => AddVddMode();
            items.Add(CheckItem(Glyphs.Warning, () => Theme.Warning, () => Theme.WarningSoft, "Chưa có màn hình ảo",
                "Không có nó, máy tính bảng chỉ nhân bản được màn hình đang có. Cài driver màn hình ảo (cần quyền quản trị) để dùng làm màn hình MỞ RỘNG.", b));
        }
        else if (NeededMode() is { } m && m.h > m.w)
        {
            var b = new FlatButton("Thêm hướng dọc", ButtonKind.Primary, Glyphs.Add);
            b.Click += (_, _) => AddVddMode();
            items.Add(CheckItem(Glyphs.Info, () => Theme.Accent, () => Theme.AccentSoft, $"Bật hướng dọc {m.w}×{m.h} @ {m.hz} Hz",
                "Màn hình ảo chưa có độ phân giải dọc nên máy tính bảng vẫn hiển thị ngang. Bấm để thêm cả hướng ngang lẫn dọc (cần quyền quản trị một lần).", b));
        }
        else if (NeededMode() is { } m2)
        {
            var b = new FlatButton("Thêm độ phân giải", ButtonKind.Primary, Glyphs.Add);
            b.Click += (_, _) => AddVddMode();
            items.Add(CheckItem(Glyphs.Info, () => Theme.Accent, () => Theme.AccentSoft, $"Thêm độ phân giải {m2.w}×{m2.h} @ {m2.hz} Hz",
                "Màn hình ảo chưa có đúng độ phân giải của máy tính bảng nên hình có thể bị co giãn, kém nét. Bấm để thêm (cần quyền quản trị).", b));
        }

        // Cài VB-CABLE thường tự đặt "CABLE Input" làm loa mặc định -> máy tính im lặng
        try
        {
            var en = CoreAudio.NewEnumerator();
            string dr = CoreAudio.DefaultRenderId(en);
            System.Runtime.InteropServices.Marshal.ReleaseComObject(en);
            var vm = _vmics.FirstOrDefault(v => v.Render.Id == dr);
            if (vm != null)
            {
                var b = new FlatButton("Mở cài đặt âm thanh", ButtonKind.Primary, Glyphs.Settings);
                b.Click += (_, _) =>
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:sound") { UseShellExecute = true }); } catch { }
                };
                items.Add(CheckItem(Glyphs.Warning, () => Theme.Warning, () => Theme.WarningSoft, $"Loa mặc định đang là “{vm.Render.Name}”",
                    "Đây là đầu vào của micro ảo nên bạn sẽ không nghe thấy tiếng từ máy tính. Chọn lại loa/tai nghe thật trong mục Output.", b));
            }
        }
        catch { }

        _checkCard.SuspendLayout();
        foreach (Control c in _checkCard.Controls.Cast<Control>().ToList()) { _checkCard.Controls.Remove(c); c.Dispose(); }
        if (items.Count > 0)
        {
            _checkCard.Add(new TextBlock("Cần chuẩn bị", 12, true));
            _checkCard.Add(items.ToArray());
        }
        _checkCard.ResumeLayout();
        _checkCard.Visible = items.Count > 0;
        _checkCard.ApplyTheme();
        _checkCard.PerformLayout();
        _pageHome?.Content.PerformLayout();
        _pageHome?.PerformLayout();
    }

    static Control CheckItem(string glyph, Func<Color> color, Func<Color> soft, string title, string desc, FlatButton action)
    {
        var row = new HStack { Gap = 14 };
        row.Add(new IconGlyph(glyph, 12) { Box = 38, Color = color, Circle = soft });
        var text = new VStack { Gap = 2 };
        text.Add(new TextBlock(title, 10.5f, true), new TextBlock(desc, 9.5f) { Color = () => Theme.TextMuted });
        row.Add(text, 1);
        if (action != null) row.Add(action);
        return row;
    }

    // =====================================================================
    // Số liệu
    // =====================================================================

    void ResetTiles()
    {
        foreach (var t in new[] { _tFps, _tLat, _tRate, _tAudio }) { t.Dim = true; t.Set("—", "", "Chưa kết nối"); }
        _micMeter.Level = -120;
        _micState = null;
        UpdateMicHint();
    }

    void OnStats(SessionStats st)
    {
        if (!_streaming)
        {
            _streaming = true;
            _streamStartT = Environment.TickCount64;
            _pendingRelease = null; // phiên mới đã dùng lại màn hình ảo đang giữ
            UpdateHero();
        }
        if (_reconnectTries > 0 && Environment.TickCount64 - _streamStartT > 30_000) _reconnectTries = 0; // chạy ổn 30 s -> đếm lại
        foreach (var t in new[] { _tFps, _tLat, _tRate, _tAudio }) t.Dim = false;
        int target = _plan?.Encoder.Fps ?? 60;
        // Chỉ gửi khung hình khi màn hình thay đổi -> màn hình đứng yên thì fps thấp là bình thường; chỉ cảnh báo khi bị bỏ khung
        _tFps.Set($"{st.DeviceFps:0}", "fps", st.Dropped > 0 ? $"Tối đa {target} · bỏ {st.Dropped}" : $"Tối đa {target} · theo nội dung",
            st.Dropped > 0 ? () => Theme.Warning : st.DeviceFps >= target * 0.85 ? () => Theme.Success : null);
        _tLat.Set($"{st.RttMs:0.0}", "ms", $"Giải mã {st.DecodeMs:0.0} ms",
            st.RttMs < 12 ? () => Theme.Success : st.RttMs < 30 ? null : () => Theme.Warning);
        string codec = _plan == null ? "" : (_plan.Encoder.Codec == "hevc" ? "HEVC" : "H.264") + " · " + (_plan.Encoder.BitrateKbps / 1000) + " Mbps tối đa";
        _tRate.Set($"{st.SendMbps:0.0}", "Mbps", codec);
        if (st.Audio)
            _tAudio.Set($"{st.AudioMs:0}", "ms", $"{RouteName(st.AudioRoute)} · trễ đệm", st.AudioUnderruns > 3 ? () => Theme.Warning : null);
        else
            _tAudio.Set("Tắt", "", "Không truyền âm thanh");
        _micMeter.Level = st.Mic ? st.MicLevelDb : -120;
        if (st.MicState != _micState) { _micState = st.MicState; UpdateMicHint(); }
    }

    // =====================================================================
    // Micro máy tính bảng
    // =====================================================================

    /// <summary>"dev:&lt;id&gt;" cho micro ảo (khuyên dùng) và loa nghe thử; "none" = chỉ đo mức âm.</summary>
    void FillMicDevices(string want)
    {
        _fillingMic = true;
        try
        {
            try { _vmics = CoreAudio.VirtualMics(); } catch { _vmics = new(); }
            var items = new List<Choice>();
            foreach (var v in _vmics) items.Add(new Choice("dev:" + v.Render.Id, "Micro ảo: " + v.Capture.Name));
            if (_vmics.Count == 0) items.Add(new Choice("none", "Chưa có micro ảo – chỉ đo mức âm"));
            List<CoreAudio.Endpoint> spk;
            try { spk = CoreAudio.RenderEndpoints(); } catch { spk = new(); }
            foreach (var e in spk.Where(e => !_vmics.Any(v => v.Render.Id == e.Id)))
                items.Add(new Choice("dev:" + e.Id, "Nghe thử qua: " + e.Name));
            if (want == "auto" || string.IsNullOrEmpty(want) || !items.Any(c => c.Key == want))
                want = _vmics.Count > 0 ? "dev:" + _vmics[0].Render.Id : "none";
            _cboMic.SetItems(items, want);
        }
        finally { _fillingMic = false; }
        UpdateMicHint();
    }

    CoreAudio.VirtualMic SelectedVirtualMic() => _vmics.FirstOrDefault(v => "dev:" + v.Render.Id == _cboMic.SelectedKey);

    string CurrentMicMode() => _swMic.Checked ? _cboMic.SelectedKey ?? "none" : "off";
    string CurrentMicSource() => _segMicSrc.SelectedIndex == 1 ? "raw" : "voice";

    void ApplyMic()
    {
        SaveSettings();
        if (_session != null)
        {
            _session.MicSource = CurrentMicSource();
            _session.MicMode = CurrentMicMode();
        }
        UpdateMicHint();
    }

    void UpdateMicHint()
    {
        bool on = _swMic.Checked;
        var vm = SelectedVirtualMic();
        string k = _cboMic.SelectedKey ?? "none";
        _cboMic.Enabled = _segMicSrc.Enabled = on;
        _micMeter.Dim = !on || (_session == null && !_demoLive);
        _btnMicInstall.Visible = _vmics.Count == 0;
        bool isDefault = false;
        if (vm != null) try { isDefault = CoreAudio.DefaultCaptureId() == vm.Capture.Id; } catch { }
        _btnMicDefault.Visible = vm != null;
        _btnMicDefault.Enabled = on && !isDefault;
        _btnMicDefault.Text = isDefault ? "Đang là micro mặc định" : "Đặt làm micro mặc định";

        string hint;
        if (!on) hint = "Đang tắt. Bật công tắc để máy tính dùng micro của máy tính bảng.";
        else if (_micState == "denied") hint = "Máy tính bảng chưa cho phép dùng micro – bấm “Cho phép” trên máy tính bảng.";
        else if (_micState == "error") hint = "Không mở được micro trên máy tính bảng – xem Nhật ký.";
        else if (vm != null) hint = $"Trong Zoom, Meet, Discord… chọn micro “{vm.Capture.Name}”" + (isDefault ? " (đã là micro mặc định)." : ", hoặc bấm “Đặt làm micro mặc định”.");
        else if (k == "none") hint = "Chưa có micro ảo nên ứng dụng trên máy tính chưa chọn được micro này. Cài VB-CABLE (miễn phí) rồi quay lại đây.";
        else hint = "Đang phát tiếng micro ra loa để nghe thử – đeo tai nghe để tránh tiếng hú.";
        if (on && _session == null) hint += "\nMicro bật khi kết nối với máy tính bảng.";
        else if (on && _micState == "on") hint = "● Đang thu  ·  " + hint;
        _lblMic.Text = hint;
        _lblMic.Color = on && _micState is "denied" or "error" ? () => Theme.Warning : () => Theme.TextMuted;
        _lblMic.Invalidate();
    }

    static string RouteName(string r)
    {
        if (string.IsNullOrEmpty(r) || r == "?") return "Máy tính bảng";
        var m = Regex.Match(r, @"^(.*) \(type (\d+)\)$");
        if (!m.Success) return r;
        return int.Parse(m.Groups[2].Value) switch
        {
            1 or 2 => "Loa máy tính bảng",
            3 or 4 => "Tai nghe",
            7 or 8 or 26 or 27 or 30 => m.Groups[1].Value.Trim() + " (Bluetooth)",
            _ => m.Groups[1].Value.Trim(),
        };
    }

    // =====================================================================
    // Âm thanh
    // =====================================================================

    bool _fillingAudio;
    List<CoreAudio.Endpoint> _audioEps = new();

    /// <summary>
    /// "Loa riêng: &lt;thiết bị&gt;" cho mỗi thiết bị phát (nên dùng loa ảo như Steam Streaming Speakers / CABLE Input –
    /// chọn nó trong Sound output thì tiếng chỉ ra tablet), "Phát giống loa máy tính", "Tắt". "auto" = loa ảo đầu tiên, không có thì nhân bản.
    /// </summary>
    void FillAudioDevices(string want)
    {
        _fillingAudio = true;
        try
        {
            try { _audioEps = CoreAudio.RenderEndpoints(); } catch { _audioEps = new(); }
            var virt = CoreAudio.PreferredVirtual(_audioEps);
            var items = new List<Choice>();
            foreach (var e in _audioEps.OrderByDescending(e => e.Id == virt?.Id))
                items.Add(new Choice("dev:" + e.Id, "Loa riêng: " + e.Name + (e.Id == virt?.Id ? "  (khuyên dùng)" : "")));
            items.Add(new Choice("mirror", "Phát giống loa máy tính"));
            items.Add(new Choice("off", "Tắt âm thanh"));
            if (want == "auto" || want == "tablet" || string.IsNullOrEmpty(want)) want = virt != null ? "dev:" + virt.Id : "mirror";
            if (!items.Any(c => c.Key == want)) want = "mirror";
            _cboAudio.SetItems(items, want);
        }
        finally { _fillingAudio = false; }
        UpdateAudioHint();
    }

    void UpdateAudioHint()
    {
        string k = _cboAudio.SelectedKey ?? "off";
        var ep = k.StartsWith("dev:") ? _audioEps.FirstOrDefault(e => "dev:" + e.Id == k) : null;
        _lblAudio.Text = ep != null
            ? $"Chọn “{ep.Name}” làm loa trong Windows (biểu tượng loa ở thanh tác vụ, hoặc riêng cho từng app) để tiếng phát ra máy tính bảng."
            : k == "mirror" ? "Máy tính bảng phát cùng âm thanh đang ra loa của máy tính." : "Không truyền âm thanh sang máy tính bảng.";
        _btnTone.Enabled = k != "off";
    }

    void PlayTestTone()
    {
        string k = _cboAudio.SelectedKey ?? "";
        string id = k.StartsWith("dev:") ? k[4..] : null;
        _btnTone.Enabled = false;
        Task.Run(() => AudioTone.Play(id)).ContinueWith(t => SafeUi(() =>
        {
            _btnTone.Enabled = true;
            if (t.Result != null) Log("Phát âm thử lỗi: " + t.Result);
            else if (_session == null) Log("Đã phát âm thử – bấm Bắt đầu để nghe trên máy tính bảng.");
        }));
    }

    // =====================================================================
    // Màn hình / driver ảo / app Android
    // =====================================================================

    void RefreshMonitors()
    {
        var outputs = Displays.Enumerate();
        var items = new List<Choice> { new("auto", "Màn hình ảo – mở rộng (mặc định)") };
        foreach (var o in outputs)
            items.Add(new Choice(o.DeviceName, (o.IsVirtual ? "Màn hình ảo" : o.FriendlyName) + $"  ·  {o.Bounds.Width}×{o.Bounds.Height} @ {o.RefreshHz} Hz" +
                                               (o.IsPrimary ? "  (chính)" : "") + "  –  " + o.DeviceName.Replace(@"\\.\", "")));
        var off = VirtualScreen.Detached();
        if (off != null && !outputs.Any(o => o.DeviceName == off.DeviceName))
            items.Add(new Choice(off.DeviceName, "Màn hình ảo (đang tắt, tự bật khi Bắt đầu)  –  " + off.DeviceName.Replace(@"\\.\", "")));
        _cboMonitor.SetItems(items, _cboMonitor.SelectedKey ?? _settings.Monitor);
        _vddWorking = outputs.Any(o => o.IsVirtual) || off != null;
        if (!_vddWorking && !_warnedNoVirtual)
        {
            _warnedNoVirtual = true;
            Log("Chưa có màn hình ảo nào. Để dùng thiết bị như màn hình RỜI (mở rộng), cài Virtual Display Driver. Hiện chỉ có thể nhân bản (mirror) màn hình có sẵn.");
        }
    }
    bool _warnedNoVirtual, _vddWorking; // _vddWorking: Windows đang có màn hình ảo (không chỉ có file cấu hình)

    void UpdateVddRow()
    {
        bool ok = Vdd.IsInstalled && _vddWorking, broken = Vdd.IsInstalled && !_vddWorking;
        _rowVdd.Desc.Text = ok
            ? "Đã cài Virtual Display Driver. Thêm đúng độ phân giải của máy tính bảng nếu hình bị co giãn."
            : broken
            ? "Đã cài nhưng driver KHÔNG hoạt động (Windows không có màn hình ảo). Bấm Sửa để cài lại và bật lại driver; vẫn lỗi thì khởi động lại máy."
            : "Chưa cài. Cần có để máy tính bảng là màn hình MỞ RỘNG (không chỉ nhân bản). Cần quyền quản trị.";
        _btnVdd.Text = ok ? "Thêm độ phân giải" : broken ? "Sửa driver…" : "Cài đặt…";
        _btnVdd.Glyph = ok ? Glyphs.Add : broken ? Glyphs.Refresh : Glyphs.Download;
        _rowVdd.PerformLayout();
        _pageSettings?.PerformLayout();
    }

    void InstallApk()
    {
        var d = SelectedDevice;
        if (d == null || d.State != "device") { Log("Chưa có máy tính bảng sẵn sàng để cài app."); ShowPage(_navLog); return; }
        var apk = Path.Combine(AppContext.BaseDirectory, "UsbDisplay.apk");
        if (!File.Exists(apk)) { Log("Không thấy " + apk); return; }
        Log("Đang cài " + apk + " …");
        _btnInstall.Enabled = false;
        _btnInstall.Text = "Đang cài…";
        Task.Run(() => Adb.Install(d.Serial, apk)).ContinueWith(t => SafeUi(() =>
        {
            _btnInstall.Enabled = true;
            _btnInstall.Text = t.Result.ok ? "Đã cài ✓" : "Cài / cập nhật";
            Log(t.Result.ok ? "Đã cài app Android." : "Cài thất bại: " + t.Result.output);
        }));
    }

    void AddVddMode()
    {
        var (w, hh, hz) = DeviceSize();
        if (_segOrient.SelectedIndex == 1) (w, hh) = (hh, w);
        if (!Vdd.IsInstalled || !_vddWorking)
        {
            Log((Vdd.IsInstalled ? "Sửa" : "Cài") + " Virtual Display Driver (gói driver đã ký số, cần quyền admin)…");
            _btnVdd.Enabled = false;
            Task.Run(() => { var r = Vdd.InstallElevated(w, hh, hz); Thread.Sleep(2500); return r; })
                .ContinueWith(t => SafeUi(() =>
                {
                    _btnVdd.Enabled = true;
                    Log(t.Result.msg);
                    UpdateVddRow();
                    RefreshMonitors();
                    UpdateChecklist();
                }));
            return;
        }
        if (w <= 0)
        {
            Log("Hãy bấm Bắt đầu một lần để app đọc độ phân giải/tần số thiết bị, sau đó bấm lại nút này.");
            ShowPage(_navLog);
            return;
        }
        Log($"Thêm {w}×{hh} và {hh}×{w} @ {hz}Hz (ngang + dọc) vào driver ảo (cần quyền admin)…");
        Task.Run(() => { var r = Vdd.AddModeElevated(w, hh, hz); Thread.Sleep(1500); return r; })
            .ContinueWith(t => SafeUi(() =>
            {
                Log(t.Result.msg);
                if (t.Result.ok) _missingMode = null;
                UpdateVddRow();
                RefreshMonitors();
                UpdateChecklist();
                // driver vừa khởi động lại -> phiên đang chạy (nếu có) kết nối lại để dùng mode mới
                if (t.Result.ok && _session != null) RestartSession();
            }));
    }

    /// <summary>Kích thước gốc (ngang) của thiết bị: từ phiên hiện tại/lần trước, hoặc lần dùng gần nhất đã lưu.</summary>
    (int w, int h, int hz) DeviceSize()
    {
        var h = _session?.Hello ?? _lastHello;
        if (h != null) return (h.Width, h.Height, (int)Math.Round(h.Refresh));
        return (_settings.DevW, _settings.DevH, _settings.DevHz);
    }

    /// <summary>Mode driver ảo còn thiếu cho hướng màn hình đang chọn (null = đủ).</summary>
    (int w, int h, int hz)? NeededMode()
    {
        if (!Vdd.IsInstalled) return null;
        var (w, h, hz) = DeviceSize();
        if (w <= 0 || h <= 0) return _missingMode;
        bool portrait = _segOrient.SelectedIndex == 1;
        if (!portrait && !_swMatch.Checked) return null;
        if (portrait) (w, h) = (h, w);
        return Vdd.HasMode(w, h) ? null : (w, h, hz);
    }

    bool _restartPending;

    /// <summary>Dừng phiên đang chạy rồi tự Bắt đầu lại (vd. khi đổi hướng màn hình).</summary>
    void RestartSession()
    {
        if (_session == null) return;
        _restartPending = true;
        _session.ReleaseVirtualOnEnd = false; // kết nối lại ngay -> không cần dời cửa sổ về màn hình chính
        Log("Đổi cấu hình – đang kết nối lại…");
        _session.Stop();
    }

    // =====================================================================
    // Phiên
    // =====================================================================

    // Tự kết nối lại khi mất kết nối giữa chừng (vd. adb server bị một công cụ khác khởi động lại, cáp chập chờn)
    const int MaxReconnect = 5;
    int _reconnectTries, _reconnectGen;
    long _streamStartT;
    string _pendingRelease; // màn hình ảo đang được giữ trong lúc chờ kết nối lại

    void TryReconnect(string serial)
    {
        int gen = ++_reconnectGen;
        _reconnectTries++;
        Log($"Đang tự kết nối lại (lần {_reconnectTries}/{MaxReconnect})…");
        Task.Run(() =>
        {
            for (int i = 0; i < 30; i++)
            {
                Thread.Sleep(1000);
                if (gen != _reconnectGen) return;
                try { if (Adb.Devices().Any(d => d.Serial == serial && d.State == "device")) break; } catch { }
            }
            SafeUi(() =>
            {
                if (gen != _reconnectGen || _session != null) return;
                StartSession();
                if (_session == null) GiveUpReconnect("không thấy máy tính bảng");
            });
        });
    }

    void GiveUpReconnect(string why)
    {
        _reconnectGen++;
        _reconnectTries = 0;
        if (why != null) Log("Không kết nối lại được: " + why);
        if (_pendingRelease is { } name)
        {
            _pendingRelease = null;
            Task.Run(() =>
            {
                try { VirtualScreen.Release(name, Log); } catch (Exception e) { Log("Tắt màn hình ảo lỗi: " + e.Message); }
                SafeUi(RefreshMonitors);
            });
        }
    }

    void OnMainButton()
    {
        if (_session == null) _reconnectGen++; // đang chờ tự kết nối lại -> bắt đầu ngay
        if (_session != null) { _reconnectGen++; _session.Stop(); _btnMain.Enabled = false; _btnMain.Text = "Đang dừng…"; return; }
        if (_startPending) { _startPending = false; UpdateHero(); return; }
        StartSession();
    }

    void StartSession()
    {
        var d = SelectedDevice;
        if (d == null || d.State != "device") { Log("Chưa có máy tính bảng sẵn sàng."); UpdateHero(); return; }
        if (_ffmpeg == null) { Log("Thiếu ffmpeg.exe."); UpdateChecklist(); return; }
        if (_encoders == null) { _startPending = true; UpdateHero(); return; }

        _snap = SaveSettings();
        _lastError = null;
        _streaming = false;
        _plan = null;
        var s = new Session(d.Serial);
        s.Input.Mode = CurrentInputMode();
        s.AudioMode = _cboAudio.SelectedKey ?? "off";
        s.MicSource = CurrentMicSource();
        s.MicMode = CurrentMicMode();
        s.MicStateChanged += (st, _) => SafeUi(() => { if (_session == s) { _micState = st; UpdateMicHint(); } });
        s.ReleaseVirtualOnEnd = _swRelease.Checked;
        s.KeepVirtualOnLoss = _swRelease.Checked; // giữ màn hình ảo trong lúc tự kết nối lại
        s.Log += Log;
        s.PlanProvider = MakePlan;
        s.Stats += st => SafeUi(() => { if (_session == s) OnStats(st); });
        s.Ended += reason => SafeUi(() => OnSessionEnded(s, reason));
        _session = s;
        ResetTiles();
        UpdateHero();
        UpdateInputHint();
        s.Start();
    }

    void OnSessionEnded(Session s, string reason)
    {
        Log("Kết thúc phiên: " + reason);
        if (_session != s) return;
        _session = null;
        _streaming = false;
        _lastError = reason == "Đã dừng" ? null : reason;
        ResetTiles();
        RefreshMonitors(); // màn hình ảo có thể vừa được tắt
        UpdateHero();
        UpdateChecklist();
        UpdateInputHint();
        RefreshDevicesAsync();
        if (_restartPending) { _restartPending = false; if (reason == "Đã dừng") StartSession(); return; }
        bool kept = s.ConnectionLost && s.KeepVirtualOnLoss && s.OutputDeviceName != null;
        if (kept) _pendingRelease = s.OutputDeviceName;
        else if (s.ReleaseVirtualOnEnd && s.OutputDeviceName == _pendingRelease) _pendingRelease = null; // phiên đã tự tháo
        if (s.ConnectionLost && s.Hello != null && _reconnectTries < MaxReconnect) TryReconnect(s.Serial);
        else GiveUpReconnect(s.ConnectionLost ? $"đã thử {MaxReconnect} lần" : null);
    }

    StreamPlan MakePlan(DeviceHello h)
    {
        _lastHello = h;
        var plan = Planner.Make(h, _snap, _encoders, _ffmpeg, Log);
        (int, int, int)? missing = null;
        try
        {
            int devW = _snap.Portrait ? h.Height : h.Width, devH = _snap.Portrait ? h.Width : h.Height;
            if (_snap.MatchMode && plan.Output.IsVirtual && !Displays.Modes(plan.Output.DeviceName).Any(m => m.w == devW && m.h == devH))
                missing = (devW, devH, (int)Math.Round(h.Refresh));
        }
        catch { }
        SafeUi(() =>
        {
            _plan = plan;
            _missingMode = missing;
            (_settings.DevW, _settings.DevH, _settings.DevHz) = (h.Width, h.Height, (int)Math.Round(h.Refresh));
            SaveSettings();
            UpdateHero();
            UpdateChecklist();
        });
        return plan;
    }

    // =====================================================================
    // Nhật ký
    // =====================================================================

    void Log(string s)
    {
        if (InvokeRequired)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(() => Log(s)); } catch (InvalidOperationException) { }
            return;
        }
        if (_log.TextLength > 200_000) _log.Clear();
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {s}\r\n");
    }

    // =====================================================================
    // Chụp giao diện (kiểm thử): --uishot <png> <home|settings|log> <light|dark|auto> [live]
    // =====================================================================

    async Task TakeShotLater()
    {
        if (_gate != null)
        {
            await Task.Delay(1500);
            SaveShot(ShotPath);
            Close();
            return;
        }
        ShowPage(ShotPage.StartsWith("settings") ? _navSettings : ShotPage == "log" ? _navLog : ShotPage == "mirror" ? _navMirror : _navHome);
        await Task.Delay(3500);
        if (ShotPage == "donate")
        {
            var df = new DonateForm();
            df.Show(this);
            await Task.Delay(600);
            using (var bmp = new Bitmap(df.Width, df.Height)) { df.DrawToBitmap(bmp, new Rectangle(0, 0, df.Width, df.Height)); bmp.Save(ShotPath, System.Drawing.Imaging.ImageFormat.Png); }
            df.Close();
            SaveShot(ShotPath.Replace(".png", "-main.png"));
            Close();
            return;
        }
        if (ShotDemo == "session")
        {
            // chạy một phiên THẬT qua đúng nút Bắt đầu / Dừng của giao diện
            for (int i = 0; i < 100 && (_encoders == null || SelectedDevice?.State != "device"); i++) await Task.Delay(200);
            OnMainButton();
            for (int i = 0; i < 150 && !_streaming && (_session != null || _startPending); i++) await Task.Delay(200);
            await Task.Delay(4000);
            SaveShot(ShotPath);
            OnMainButton();
            for (int i = 0; i < 50 && _session != null; i++) await Task.Delay(200);
            await Task.Delay(1500);
            SaveShot(ShotPath.Replace(".png", "-ended.png"));
            File.WriteAllText(ShotPath + ".log", _log.Text);
            Close();
            return;
        }
        if (ShotDemo == "live")
        {
            _demoLive = true;
            _plan = new StreamPlan
            {
                Width = 2944, Height = 1840,
                Encoder = new EncoderOptions { Fps = 144, Codec = "hevc", Family = "nvenc", BitrateKbps = 120000 },
                Output = new OutputInfo { IsVirtual = true, DeviceName = @"\\.\DISPLAY10", FriendlyName = "VDD by MTT" },
            };
            OnStats(new SessionStats
            {
                DeviceFps = 143, SendFps = 144, SendMbps = 38.4, RttMs = 3.2, DecodeMs = 4.1, Dropped = 0,
                Audio = true, AudioMs = 27, AudioRoute = "TB373FU (type 2)",
                Mic = _swMic.Checked, MicState = _swMic.Checked ? "on" : null, MicLevelDb = -18,
            });
            await Task.Delay(400);
        }
        if (ShotPage == "settings-scrolled") { _pageSettings.AutoScrollPosition = new Point(0, 2000); await Task.Delay(300); }
        if (ShotPage == "home-scrolled") { _pageHome.AutoScrollPosition = new Point(0, 2000); await Task.Delay(300); }
        if (ShotDemo is "screen" or "menu")
        {
            // chụp thật từ màn hình (có thanh tiêu đề DWM và danh sách bật lên)
            Opacity = 1; TopMost = true; Activate();
            await Task.Delay(500);
            if (ShotDemo == "menu") { _cboAudio.Open(); await Task.Delay(500); }
            using var sb = new Bitmap(Width, Height);
            using (var g = Graphics.FromImage(sb)) g.CopyFromScreen(Bounds.Location, Point.Empty, Bounds.Size);
            sb.Save(ShotPath, System.Drawing.Imaging.ImageFormat.Png);
            Close();
            return;
        }
        SaveShot(ShotPath);
        Close();
    }

    void ShowDonate()
    {
        using var f = new DonateForm();
        f.ShowDialog(this);
    }

    void SaveShot(string path)
    {
        using var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
}
