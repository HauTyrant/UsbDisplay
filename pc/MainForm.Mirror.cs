using System.Drawing;
using System.Windows.Forms;
using UsbDisplay.Ui;

namespace UsbDisplay;

/// <summary>Trang "Chiếu điện thoại": xem màn hình điện thoại / máy tính bảng Android trên PC (kèm âm thanh).</summary>
public sealed partial class MainForm
{
    static readonly string PhoneGlyph = ((char)0xE8EA).ToString();

    readonly NavItem _navMirror = new("Chiếu điện thoại", ((char)0xE8EA).ToString());
    ScrollPage _pageMirror;

    readonly StatusPill _mirPill = new();
    readonly TextBlock _mirTitle = new("", 17, true);
    readonly TextBlock _mirDesc = new("", 10) { Color = () => Theme.TextMuted };
    readonly TextBlock _mirError = new("", 9.5f) { Color = () => Theme.Warning, Visible = false };
    readonly DropDown _cboMirDevice = new() { PreferredWidth = 300 };
    readonly FlatButton _btnMirror = new("Bắt đầu chiếu", ButtonKind.Primary, Glyphs.Play) { FontSize = 11, MinHeight = 44, MinWidth = 190, HPad = 24 };
    readonly FlatButton _btnMirFull = new("Toàn màn hình", ButtonKind.Secondary, Glyphs.Display) { MinHeight = 44 };
    readonly StatTile _mFps = new("Khung hình", Glyphs.Video), _mLat = new("Độ trễ", Glyphs.Clock),
        _mRate = new("Băng thông", Glyphs.Network), _mAudio = new("Âm thanh", Glyphs.Volume);
    readonly DropDown _cboMirSize = new() { PreferredWidth = 220 }, _cboMirFps = new() { PreferredWidth = 220 },
        _cboMirRate = new() { PreferredWidth = 220 }, _cboMirCodec = new() { PreferredWidth = 220 }, _cboMirAudioDev = new() { PreferredWidth = 300 };
    readonly ToggleSwitch _swMirAudio = new(), _swMirTop = new(), _swMirSkip = new(), _swMirCtl = new();
    readonly TextBlock _lblMirAudio = new("", 9) { Color = () => Theme.TextMuted };

    MirrorWindow _mirror;
    string _mirWaiting, _mirLastError;
    bool _mirStreaming, _hevcOk;
    int _mirReconnects;

    void BuildMirror()
    {
        var page = new VStack { Pad = new Padding(32, 28, 32, 32), Gap = 16 };
        page.Add(H1("Chiếu điện thoại lên PC"),
            Sub("Xem và ghi lại màn hình điện thoại / máy tính bảng Android trên máy tính qua cáp USB – độ trễ thấp, đủ khung hình, kèm âm thanh."));

        // -- thẻ trạng thái --
        var right = new VStack { Gap = 8 };
        var devRow = new HStack { Gap = 10 };
        devRow.Add(new TextBlock("Thiết bị", 10) { Color = () => Theme.TextMuted, SingleLine = true }).Add(_cboMirDevice).Spacer();
        var btnRow = new HStack { Gap = 12 }.Add(_btnMirror).Add(_btnMirFull).Spacer();
        right.Add(new HStack().Add(_mirPill).Spacer(), _mirTitle, _mirDesc, _mirError, devRow, btnRow);
        right.GapBefore(_mirTitle, 10);
        right.GapBefore(btnRow, 14);
        var icon = new IconGlyph(PhoneGlyph, 34) { Box = 120, Color = () => Theme.Accent, Circle = () => Theme.AccentSoft };
        var hero = Card(new Padding(24, 24, 24, 22));
        hero.Add(new HStack { Gap = 28 }.Add(icon).Add(right, 1));
        page.Add(hero);

        // -- hiệu năng --
        var perf = Section("Hiệu năng");
        page.Add(perf);
        page.GapBefore(perf, 12);
        page.Add(new HStack { Gap = 12 }.Add(_mFps, 1).Add(_mLat, 1).Add(_mRate, 1).Add(_mAudio, 1));
        ResetMirrorTiles();

        // -- hình ảnh --
        VStack Group(string title, params SettingRow[] rows)
        {
            var sec = Section(title);
            page.Add(sec);
            page.GapBefore(sec, 12);
            var c = Card(new Padding(0, 2, 0, 2), 0);
            rows[0].Divider = false;
            c.Add(rows);
            page.Add(c);
            return c;
        }
        Group("Điều khiển",
            new SettingRow(Glyphs.Mouse, "Điều khiển bằng chuột & bàn phím",
                "Chuột trái = chạm/vuốt, chuột phải = Quay lại, chuột giữa = Màn hình chính, lăn chuột = cuộn. Gõ phím (cả tiếng Việt), Ctrl+V dán chữ từ PC. Phím F9 bật/tắt nhanh trong cửa sổ.", _swMirCtl));
        Group("Hình ảnh",
            new SettingRow(Glyphs.Display, "Độ phân giải", "Tự động = nét nhất theo màn hình PC mà vẫn giữ đủ fps. Gốc = đúng độ phân giải điện thoại.", _cboMirSize),
            new SettingRow(Glyphs.Clock, "Khung hình mỗi giây", "Mặc định bằng tần số quét điện thoại (vd. 120 Hz → 120 fps).", _cboMirFps),
            new SettingRow(Glyphs.Network, "Băng thông", "Tự động theo độ phân giải và fps. Tăng lên nếu hình bị nhoè khi chuyển động nhanh.", _cboMirRate),
            new SettingRow(Glyphs.Video, "Định dạng nén", "H.264 có trễ thấp nhất và chạy mọi nơi. H.265 cần “HEVC Video Extensions” trên Windows.", _cboMirCodec),
            new SettingRow(Glyphs.Display, "Cửa sổ luôn nằm trên cùng", "Giữ cửa sổ điện thoại nổi trên các cửa sổ khác.", _swMirTop),
            new SettingRow(Glyphs.Check, "Không hỏi lại trên điện thoại",
                "Cho app quyền quay màn hình vĩnh viễn (qua adb) để không phải bấm “Bắt đầu” mỗi lần. Tắt để hỏi lại.", _swMirSkip));

        // -- âm thanh --
        var aud = Card(new Padding(20, 18, 20, 20), 10);
        var audHead = CardHeader(Glyphs.Volume, "Âm thanh của điện thoại");
        audHead.Add(_swMirAudio);
        var audTo = new TextBlock("Phát ra", 9.5f) { Color = () => Theme.TextMuted };
        aud.Add(audHead, new TextBlock("Truyền âm thanh trò chơi, video, nhạc… từ điện thoại sang loa máy tính (Android 10 trở lên). " +
            "Âm thanh cuộc gọi và một số ứng dụng chặn ghi âm sẽ không được truyền.", 9.5f) { Color = () => Theme.TextMuted },
            audTo, _cboMirAudioDev, _lblMirAudio);
        aud.GapBefore(audTo, 12);
        var secA = Section("Âm thanh");
        page.Add(secA);
        page.GapBefore(secA, 12);
        page.Add(aud);

        // -- OBS --
        var obs = Card(new Padding(20, 18, 20, 20), 8);
        obs.Add(CardHeader(Glyphs.Info, "Ghi hình / livestream bằng OBS"),
            new TextBlock("1. Bắt đầu chiếu, rồi trong OBS thêm nguồn “Window Capture” (Chụp cửa sổ) → chọn cửa sổ “[UsbDisplay.exe]: USB Display – <tên máy>”, " +
                          "Phương pháp chụp: “Windows 10 (1903 trở lên)”.", 9.5f) { Color = () => Theme.TextMuted },
            new TextBlock("2. Âm thanh: thêm “Application Audio Capture” (Chụp âm thanh ứng dụng) → chọn UsbDisplay.exe để chỉ ghi tiếng điện thoại, " +
                          "hoặc dùng “Desktop Audio” có sẵn.", 9.5f) { Color = () => Theme.TextMuted },
            new TextBlock("3. Cửa sổ có thể thu nhỏ/che khuất vẫn ghi được; F11 hoặc nhấp đúp để toàn màn hình, Esc để thoát.", 9.5f) { Color = () => Theme.TextMuted });
        var secO = Section("Ghi hình");
        page.Add(secO);
        page.GapBefore(secO, 12);
        page.Add(obs);

        _pageMirror = new ScrollPage(page) { Dock = DockStyle.Fill, Visible = false };

        // -- lựa chọn --
        _cboMirSize.SetItems(new[] { new Choice("-1", "Tự động – nét nhất theo màn PC, giữ đủ fps (khuyên dùng)"), new Choice("0", "Gốc (nét nhất, máy yếu có thể giảm fps)"),
            new Choice("2400", "Tối đa 2400 px"), new Choice("1920", "Tối đa 1920 px (Full HD)"), new Choice("1280", "Tối đa 1280 px (trễ thấp nhất)") }, "-1");
        _cboMirFps.SetItems(new[] { new Choice("0", "Theo điện thoại (tối đa)"), new Choice("144", "144 khung hình/giây"), new Choice("120", "120 khung hình/giây"),
            new Choice("90", "90 khung hình/giây"), new Choice("60", "60 khung hình/giây"), new Choice("30", "30 khung hình/giây") }, "0");
        _cboMirRate.SetItems(new[] { 0, 16, 24, 32, 48, 64, 80 }.Select(r => new Choice(r.ToString(), r == 0 ? "Tự động (khuyên dùng)" : $"{r} Mbps")), "0");
        _hevcOk = MirrorRenderer.CanDecode("hevc");
        _cboMirCodec.SetItems(new[] { new Choice("h264", "H.264 (khuyên dùng)"), new Choice("hevc", _hevcOk ? "H.265 / HEVC" : "H.265 / HEVC (Windows chưa có bộ giải mã)") }, "h264");

        _btnMirror.Click += (_, _) => { if (_mirror != null) StopMirror(); else StartMirror(); };
        _btnMirFull.Click += (_, _) => { if (_mirror is { Visible: true }) { _mirror.Activate(); _mirror.ToggleFullscreen(); } };
        _cboMirDevice.SelectedIndexChanged += (_, _) => { if (!_loading) UpdateMirrorHero(); };
        _cboMirAudioDev.Opening += (_, _) => FillMirrorAudioDevices(_cboMirAudioDev.SelectedKey ?? _settings.MirrorAudioDevice);
        _swMirAudio.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            SaveSettings();
            UpdateMirrorAudioHint();
            if (_mirror?.Session is { Connected: true } s) s.SetAudio(_swMirAudio.Checked);
        };
        _swMirTop.CheckedChanged += (_, _) => { if (_loading) return; SaveSettings(); if (_mirror != null) _mirror.TopMost = _swMirTop.Checked; };
        _swMirCtl.CheckedChanged += (_, _) => { if (_loading) return; SaveSettings(); if (_mirror != null) _mirror.ControlEnabled = _swMirCtl.Checked; };
        _swMirSkip.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            SaveSettings();
            // tắt -> thu hồi quyền đã cấp qua adb để điện thoại hỏi lại
            if (!_swMirSkip.Checked && MirrorSerial is { } ser)
                Task.Run(() => { try { Adb.Shell(ser, "appops set com.usbdisplay PROJECT_MEDIA default"); } catch { } });
        };
        foreach (var dd in new[] { _cboMirSize, _cboMirFps, _cboMirRate, _cboMirCodec, _cboMirAudioDev })
            dd.SelectedIndexChanged += (_, _) => { if (!_loading) { SaveSettings(); UpdateMirrorAudioHint(); } };
        UpdateMirrorHero();
    }

    void LoadMirrorSettings()
    {
        _cboMirSize.SelectKey(_settings.MirrorMaxSize.ToString());
        _cboMirFps.SelectKey(_settings.MirrorFps.ToString());
        _cboMirRate.SelectKey(_settings.MirrorBitrate.ToString());
        _cboMirCodec.SelectKey(_settings.MirrorCodec);
        _swMirAudio.Checked = _settings.MirrorAudio;
        _swMirTop.Checked = _settings.MirrorTopMost;
        _swMirCtl.Checked = _settings.MirrorControl;
        _swMirSkip.Checked = _settings.MirrorSkipConsent;
        FillMirrorAudioDevices(_settings.MirrorAudioDevice);
        ResetMirrorTiles();
    }

    void SaveMirrorSettings()
    {
        _settings.MirrorMaxSize = int.TryParse(_cboMirSize.SelectedKey, out var a) ? a : -1;
        _settings.MirrorFps = int.TryParse(_cboMirFps.SelectedKey, out var b) ? b : 0;
        _settings.MirrorBitrate = int.TryParse(_cboMirRate.SelectedKey, out var c) ? c : 0;
        _settings.MirrorCodec = _cboMirCodec.SelectedKey ?? "h264";
        _settings.MirrorAudio = _swMirAudio.Checked;
        _settings.MirrorTopMost = _swMirTop.Checked;
        _settings.MirrorControl = _swMirCtl.Checked;
        _settings.MirrorSkipConsent = _swMirSkip.Checked;
        if (_cboMirAudioDev.SelectedKey != null) _settings.MirrorAudioDevice = _cboMirAudioDev.SelectedKey;
    }

    bool _fillingMirAudio;
    void FillMirrorAudioDevices(string want)
    {
        _fillingMirAudio = true;
        try
        {
            var items = new List<Choice> { new("default", "Loa mặc định của Windows") };
            try { items.AddRange(CoreAudio.RenderEndpoints().Select(e => new Choice(e.Id, e.Name))); } catch { }
            _cboMirAudioDev.SetItems(items, items.Any(i => i.Key == want) ? want : "default");
        }
        finally { _fillingMirAudio = false; }
        UpdateMirrorAudioHint();
    }

    void UpdateMirrorAudioHint()
    {
        _cboMirAudioDev.Enabled = _swMirAudio.Checked;
        _lblMirAudio.Text = !_swMirAudio.Checked
            ? "Đang tắt – chỉ truyền hình ảnh."
            : _cboMirAudioDev.SelectedKey == "default" || _cboMirAudioDev.SelectedKey == null
                ? "Âm thanh phát ra loa/tai nghe đang dùng của máy tính. OBS ghi được bằng Desktop Audio hoặc Application Audio Capture."
                : "Chọn “CABLE Input” (VB-CABLE) nếu muốn đưa tiếng điện thoại thành một micro ảo cho Discord / OBS.";
    }

    string MirrorSerial => _cboMirDevice.SelectedKey is { } k && _devices.Any(d => d.Serial == k && d.State == "device") ? k : null;

    void UpdateMirrorDevices()
    {
        string keep = _cboMirDevice.SelectedKey;
        var ready = _devices.FirstOrDefault(d => d.State == "device")?.Serial;
        _cboMirDevice.SetItems(_devices.Select(d => new Choice(d.Serial, DeviceLabel(d))),
            _devices.Any(d => d.Serial == keep && d.State == "device") ? keep : ready ?? keep);
        UpdateMirrorHero();
    }

    void ResetMirrorTiles()
    {
        _mFps.Set("–", "fps", "chưa chạy");
        _mLat.Set("–", "ms", "từ điện thoại tới màn hình");
        _mRate.Set("–", "Mbps", "qua USB");
        _mAudio.Set(_swMirAudio.Checked ? "Bật" : "Tắt", "", "48 kHz stereo");
    }

    void UpdateMirrorHero()
    {
        _mirError.Visible = _mirLastError != null && _mirror == null;
        _mirError.Text = _mirLastError ?? "";
        if (_mirror != null && _mirStreaming)
        {
            _mirPill.Set("Đang chiếu", () => Theme.Success, () => Theme.SuccessSoft, true);
            _mirTitle.Text = $"{_mirror.Session.Model} đang chiếu lên máy tính";
            var i = _mirror.Info;
            _mirDesc.Text = i == null ? "" : $"{i.Codec.ToUpperInvariant()} {i.Width}×{i.Height} @ {i.Fps} fps • nhấp đúp vào cửa sổ hoặc F11 để toàn màn hình.";
            _btnMirror.Text = "Dừng chiếu"; _btnMirror.Glyph = Glyphs.Stop; _btnMirror.Kind = ButtonKind.Danger;
            _btnMirFull.Visible = true;
        }
        else if (_mirror != null)
        {
            _mirPill.Set("Đang kết nối", () => Theme.Accent, () => Theme.AccentSoft, true);
            _mirTitle.Text = _mirWaiting != null ? "Xác nhận trên điện thoại" : "Đang kết nối…";
            _mirDesc.Text = _mirWaiting ?? "Đang mở app trên điện thoại…";
            _btnMirror.Text = "Huỷ"; _btnMirror.Glyph = Glyphs.Stop; _btnMirror.Kind = ButtonKind.Secondary;
            _btnMirFull.Visible = false;
        }
        else
        {
            bool ready = MirrorSerial != null;
            _mirPill.Set(ready ? "Sẵn sàng" : "Chưa kết nối", () => ready ? Theme.Accent : Theme.TextMuted, () => ready ? Theme.AccentSoft : Theme.SurfaceAlt);
            _mirTitle.Text = ready ? "Chiếu màn hình thiết bị lên máy tính" : "Cắm điện thoại vào máy tính";
            _mirDesc.Text = ready
                ? "Bấm Bắt đầu chiếu – hình hiện trong một cửa sổ riêng trên PC (Android 10–11 cần bấm “Bắt đầu” trên điện thoại để cho phép)."
                : "Dùng cáp USB và bật “Gỡ lỗi USB” (USB debugging) trong Tuỳ chọn nhà phát triển của điện thoại.";
            _btnMirror.Text = "Bắt đầu chiếu"; _btnMirror.Glyph = Glyphs.Play; _btnMirror.Kind = ButtonKind.Primary;
            _btnMirror.Enabled = ready;
            _btnMirFull.Visible = false;
        }
        if (_mirror != null) _btnMirror.Enabled = true;
    }

    MirrorOptions CurrentMirrorOptions()
    {
        var s = SaveSettings();
        return new MirrorOptions
        {
            Codec = s.MirrorCodec == "hevc" && _hevcOk ? "hevc" : "h264",
            MaxSize = s.MirrorMaxSize,
            Fps = s.MirrorFps,
            BitrateMbps = s.MirrorBitrate,
            Audio = s.MirrorAudio,
            AudioDevice = s.MirrorAudioDevice == "default" ? null : s.MirrorAudioDevice,
            SkipConsent = s.MirrorSkipConsent,
        };
    }

    void StartMirror(bool reconnect = false)
    {
        var serial = MirrorSerial;
        if (serial == null || _mirror != null) return;
        if (!reconnect) _mirReconnects = 0;
        _mirLastError = null;
        _mirWaiting = null;
        _mirStreaming = false;
        var opt = CurrentMirrorOptions();
        if (_settings.MirrorCodec == "hevc" && !_hevcOk) Log("Windows chưa có bộ giải mã HEVC – dùng H.264.");
        var w = new MirrorWindow(serial, opt) { TopMost = _settings.MirrorTopMost };
        w.ControlEnabled = _settings.MirrorControl;
        w.ControlToggled += on => { _settings.MirrorControl = on; _loading = true; _swMirCtl.Checked = on; _loading = false; SaveSettings(); };
        _mirror = w;
        w.LogLine += s => Log("[Chiếu] " + s);
        w.WaitingFor += s => SafeUi(() => { if (_mirror != w) return; _mirWaiting = s; UpdateMirrorHero(); });
        w.Started += info => SafeUi(() =>
        {
            if (_mirror != w) return;
            _mirStreaming = true;
            _mirWaiting = null;
            UpdateMirrorHero();
        });
        w.StatsUpdated += st => SafeUi(() => { if (_mirror == w) OnMirrorStats(st); });
        w.SessionEnded += (why, lost) =>
        {
            if (_mirror != w) return;
            _mirror = null;
            _mirStreaming = false;
            if (w.Visible || !w.IsDisposed) { try { w.Close(); w.Dispose(); } catch { } }
            Log("[Chiếu] Kết thúc: " + why);
            // mất kết nối giữa chừng -> điện thoại còn giữ quyền ~30 s -> tự nối lại không cần bấm lại
            if (lost && _mirReconnects < 5)
            {
                _mirReconnects++;
                Log($"[Chiếu] Đang kết nối lại ({_mirReconnects}/5)…");
                var t = new System.Windows.Forms.Timer { Interval = 1500 };
                t.Tick += (_, _) => { t.Stop(); t.Dispose(); if (_mirror == null) StartMirror(true); };
                t.Start();
            }
            else if (why != "Đã dừng") _mirLastError = why;
            ResetMirrorTiles();
            UpdateMirrorHero();
        };
        w.FormClosed += (_, _) =>
        {
            // người dùng đóng cửa sổ chiếu = dừng
            if (_mirror == w) { _mirror = null; _mirStreaming = false; ResetMirrorTiles(); UpdateMirrorHero(); }
        };
        try { w.Begin(); }
        catch (Exception e)
        {
            _mirror = null;
            _mirLastError = "Không khởi tạo được cửa sổ chiếu: " + e.Message;
            w.Dispose();
        }
        UpdateMirrorHero();
    }

    void StopMirror()
    {
        var w = _mirror;
        _mirror = null;
        _mirStreaming = false;
        _mirReconnects = 99;
        if (w != null)
        {
            try { if (!w.IsDisposed) { w.Close(); w.Dispose(); } } catch { }
        }
        ResetMirrorTiles();
        UpdateMirrorHero();
    }

    void OnMirrorStats(MirrorStats st)
    {
        _mFps.Set($"{st.Fps:0}", "fps", st.PhoneFps > 0 ? $"điện thoại gửi {st.PhoneFps:0} fps" : "", () => Theme.Text);
        if (double.IsNaN(st.LatencyMs)) _mLat.Set("…", "ms", "đang đồng bộ đồng hồ");
        else _mLat.Set($"{st.LatencyMs:0}", "ms", $"cao nhất {st.LatencyMaxMs:0} ms • giải mã {st.DecodeMs:0.0} ms",
            () => st.LatencyMs < 50 ? Theme.Success : st.LatencyMs < 90 ? Theme.Text : Theme.Warning);
        _mRate.Set($"{st.Mbps:0.0}", "Mbps", st.Dropped > 0 ? $"bỏ {st.Dropped} khung (PC chậm)" : $"USB phản hồi {st.RttMs:0.0} ms");
        _mAudio.Set(st.AudioState == "on" ? "Bật" : _swMirAudio.Checked ? (st.AudioState == null ? "…" : "Lỗi") : "Tắt", "",
            st.AudioState == "on" ? $"đệm {st.AudioQueueMs:0} ms" + (st.AudioUnderruns > 0 ? $" • hụt {st.AudioUnderruns}" : "") : "48 kHz stereo");
    }
}
