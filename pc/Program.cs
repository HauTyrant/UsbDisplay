using System.Windows.Forms;

namespace UsbDisplay;

/// <summary>Cửa sổ kiểm thử: thanh màu chạy ngang, vẽ lại đồng bộ với DWM (DwmFlush) -> nội dung đổi mỗi chu kỳ quét.</summary>
sealed class AnimForm : Form
{
    readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
    long _frames;

    public AnimForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = System.Drawing.Color.FromArgb(20, 24, 33);
        Text = "USB Display – kiểm thử chuyển động";
        Application.Idle += (_, _) =>
        {
            while (!IsDisposed && PeekMessage(out _, IntPtr.Zero, 0, 0, 0) == false)
            {
                Invalidate();
                Update();
                DwmFlush();
            }
        };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        _frames++;
        var g = e.Graphics;
        double t = _sw.Elapsed.TotalSeconds;
        int w = ClientSize.Width, h = ClientSize.Height, bw = w / 10;
        int x = (int)((t * w / 2) % (w + bw)) - bw;
        using var b1 = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(59, 130, 246));
        g.FillRectangle(b1, x, 0, bw, h);
        using var b2 = new System.Drawing.SolidBrush(System.Drawing.Color.White);
        using var font = new System.Drawing.Font("Segoe UI", 28);
        g.DrawString($"{_frames}", font, b2, 20, 20);
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmFlush();
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct MSG { public IntPtr h; public uint m; public IntPtr w, l; public uint t; public int x, y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool PeekMessage(out MSG m, IntPtr h, uint a, uint b, uint r);
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // Phải DPI-aware (Per-Monitor V2) trước mọi thứ, nếu không Windows trả toạ độ/kích thước màn hình
        // đã chia theo scale (vd. 2944x1840 @150% -> 1963x1227) => sai kích thước luồng và sai vị trí cảm ứng.
        SetProcessDpiAwarenessContext(new IntPtr(-4));

        // Chế độ nâng quyền: thêm mode vào Virtual Display Driver
        if (args.Length == 4 && args[0] == "--vdd-add")
        {
            try { return Vdd.AddModeAndRestart(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3])); }
            catch { return 1; }
        }

        // Chế độ nâng quyền: cài Virtual Display Driver từ gói đã ký: --vdd-install <dir> [w h hz]
        if (args.Length >= 1 && args[0] == "--vdd-diag") { Console.WriteLine(Vdd.Diagnostics()); return 0; }
        if (args.Length >= 2 && args[0] == "--vdd-install")
        {
            var logPath = Path.Combine(Path.GetTempPath(), "UsbDisplay-vdd-install.log");
            using var log = new StreamWriter(logPath, false) { AutoFlush = true };
            try
            {
                int w = args.Length >= 5 ? int.Parse(args[2]) : 0, h = args.Length >= 5 ? int.Parse(args[3]) : 0,
                    hz = args.Length >= 5 ? int.Parse(args[4]) : 0;
                return Vdd.InstallDriver(args[1], w, h, hz, log);
            }
            catch (Exception e) { log.WriteLine(e); return 1; }
        }

        // Liệt kê thiết bị phát âm thanh: --audiolist
        if (args.Length >= 1 && args[0] == "--audiolist")
        {
            foreach (var e in CoreAudio.RenderEndpoints()) Console.WriteLine($"{e.Name} | desc={e.Desc} | iface={e.Iface} | {e.Id}");
            Console.WriteLine("loa ảo gợi ý cho tablet: " + (CoreAudio.PreferredVirtual()?.Name ?? "(không có)"));
            return 0;
        }

        // Phát âm thử ra một thiết bị: --tone <deviceId|virtual|default> [ms]
        if (args.Length >= 2 && args[0] == "--tone")
        {
            string id = args[1] == "virtual" ? CoreAudio.PreferredVirtual()?.Id : args[1] == "default" ? null : args[1];
            Console.WriteLine(AudioTone.Play(id, args.Length > 2 ? int.Parse(args[2]) : 1500) ?? "ok");
            return 0;
        }

        // Micro: liệt kê thiết bị thu + micro ảo nhận diện được
        if (args.Length >= 1 && args[0] == "--miclist")
        {
            foreach (var e in CoreAudio.CaptureEndpoints()) Console.WriteLine($"thu: {e.Name} | desc={e.Desc} | iface={e.Iface} | {e.Id}");
            var vm = CoreAudio.VirtualMics();
            if (vm.Count == 0) Console.WriteLine("micro ảo: (không có)");
            foreach (var v in vm) Console.WriteLine($"micro ảo: phát vào \"{v.Render.Name}\" -> ứng dụng chọn \"{v.Capture.Name}\" | {v.Render.Id}");
            Console.WriteLine("micro mặc định: " + CoreAudio.DefaultCaptureId());
            var en = CoreAudio.NewEnumerator();
            string dr = CoreAudio.DefaultRenderId(en);
            Console.WriteLine("loa mặc định: " + CoreAudio.RenderEndpoints(en).FirstOrDefault(e => e.Id == dr)?.Name + " | " + dr);
            return 0;
        }

        // Đặt thiết bị âm thanh mặc định của Windows: --setdefault <endpointId>
        if (args.Length >= 2 && args[0] == "--setdefault")
        {
            bool ok = CoreAudio.SetDefaultEndpoint(args[1]);
            Console.WriteLine(ok ? "ok" : "lỗi");
            return ok ? 0 : 1;
        }

        // Đo trễ riêng phía PC: phát xung vào micro ảo như luồng tablet (gói 10 ms) rồi thu lại từ micro ảo: --cabletest <seconds>
        if (args.Length >= 2 && args[0] == "--cabletest")
            return CableTest(int.Parse(args[1]));

        // Phân tích WAV: --wavcheck <file> [hz]
        if (args.Length >= 2 && args[0] == "--wavcheck")
            return WavCheck(args[1], args.Length > 2 ? double.Parse(args[2]) : 0);

        // Thu từ thiết bị THU của Windows: --capture <captureId|virtualmic> <seconds> <out.wav>
        if (args.Length >= 4 && args[0] == "--capture")
            return CaptureTest(args[1], int.Parse(args[2]), args[3]);

        // Màn hình ảo: --vscreen list | release | restore
        if (args.Length >= 2 && args[0] == "--vscreen")
        {
            if (args[1] == "release") VirtualScreen.ReleaseAll(Console.WriteLine);
            else if (args[1] == "restore") Console.WriteLine("restored: " + VirtualScreen.Restore("auto", Console.WriteLine));
            foreach (var a in Displays.Adapters().Where(a => a.Attached || a.LooksVirtual))
                Console.WriteLine($"{a.DeviceName} | {a.DeviceString} | attached={a.Attached} virtual={a.LooksVirtual}");
            foreach (var o in Displays.Enumerate()) Console.WriteLine("  dxgi: " + o + " bounds=" + o.Bounds);
            return 0;
        }

        // Tự kiểm tra: in danh sách màn hình / mode / lệnh ffmpeg (dùng khi chẩn đoán)
        if (args.Length >= 1 && args[0] == "--selftest")
        {
            foreach (var o in Displays.Enumerate())
            {
                Console.WriteLine($"{o}  adapter={o.AdapterIndex} output={o.OutputIndex} bounds={o.Bounds} gpu={o.AdapterName}");
                var modes = Displays.Modes(o.DeviceName);
                Console.WriteLine($"   {modes.Count} modes, max {modes.OrderByDescending(m => m.w * m.h).ThenByDescending(m => m.hz).FirstOrDefault()}");
                Console.WriteLine("   ffmpeg " + FfmpegEncoder.BuildArgs(new EncoderOptions
                { AdapterIndex = o.AdapterIndex, OutputIndex = o.OutputIndex, Fps = o.RefreshHz, Codec = "hevc", Family = "nvenc" }));
            }
            Console.WriteLine("adb: " + (Adb.PathOrNull ?? "(none)"));
            Console.WriteLine("ffmpeg: " + (FfmpegEncoder.FindFfmpeg() ?? "(none)"));
            Console.WriteLine("vdd: " + Vdd.IsInstalled);
            return 0;
        }

        // Kiểm thử encoder: --encodetest <displayIndexInList> <h264|hevc> <seconds> <out.bin> [family]
        if (args.Length >= 5 && args[0] == "--encodetest")
            return EncodeTest(int.Parse(args[1]), args[2], int.Parse(args[3]), args[4], args.Length > 5 ? args[5] : null);

        // Chạy một phiên thật không cần giao diện: --sessiontest <serial> <seconds> [monitor|auto] [codec] [touch|audio|touch+audio]
        if (args.Length >= 3 && args[0] == "--sessiontest")
            return SessionTest(args[1], int.Parse(args[2]), args.Length > 3 ? args[3] : "auto",
                args.Length > 4 ? args[4] : "auto", args.Length > 5 ? string.Join(" ", args.Skip(5)) : "");

        // Chiếu điện thoại lên PC không cần giao diện chính: --mirrortest <serial> <seconds> [codec=h264] [max=0] [fps=0] [mbps=0] [audio=1] [shot=file.png] [full=1]
        if (args.Length >= 3 && args[0] == "--mirrortest")
            return MirrorTest(args[1], int.Parse(args[2]), args.Skip(3).ToArray());

        // Thử điều khiển điện thoại: --ctltest <serial> <lệnh;lệnh;...>  (lệnh: home | back | tap x y | swipe x1 y1 x2 y2 | scroll x y d | text chữ | key code | wait ms)
        if (args.Length >= 3 && args[0] == "--ctltest")
        {
            using var c = new MirrorControl(args[1]);
            c.Log += s => Console.WriteLine(s);
            c.Start();
            for (int i = 0; i < 100 && !c.Ready; i++) Thread.Sleep(100);
            if (!c.Ready) { Console.WriteLine("không sẵn sàng"); return 2; }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var cmd in string.Join(" ", args.Skip(2)).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var p = cmd.Split(' ', 2);
                double[] n = p.Length > 1 ? p[1].Split(' ').Select(v => double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0).ToArray() : Array.Empty<double>();
                switch (p[0])
                {
                    case "home": c.Tap(AndroidKeys.Home); break;
                    case "back": c.Tap(AndroidKeys.Back); break;
                    case "key": c.Tap((int)n[0]); break;
                    case "tap": c.Touch(0, n[0], n[1]); Thread.Sleep(40); c.Touch(1, n[0], n[1]); break;
                    case "swipe":
                        c.Touch(0, n[0], n[1]);
                        for (int s = 1; s <= 20; s++) { Thread.Sleep(10); c.Touch(2, n[0] + (n[2] - n[0]) * s / 20, n[1] + (n[3] - n[1]) * s / 20); }
                        c.Touch(1, n[2], n[3]);
                        break;
                    case "scroll": c.Scroll(n[0], n[1], n[2]); break;
                    case "text": c.Text(p[1]); break;
                    case "wait": Thread.Sleep((int)n[0]); break;
                }
                Console.WriteLine($"[{sw.ElapsedMilliseconds,5}] {cmd}");
            }
            Thread.Sleep(500);
            return 0;
        }

        // Chụp giao diện để kiểm tra: --uishot <png> <home|settings|settings-scrolled|log> <light|dark|auto> [live]
        if (args.Length >= 4 && args[0] == "--uishot")
        {
            MainForm.ShotPath = Path.GetFullPath(args[1]);
            MainForm.ShotPage = args[2];
            MainForm.ShotTheme = args[3];
            MainForm.ShotDemo = args.Length > 4 ? args[4] : null;
        }

        // Bộ hẹn giờ 1ms giúp các luồng ngủ/đánh thức chính xác hơn (giảm jitter)
        TimeBeginPeriod(1);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
        return 0;
    }

    static int MirrorTest(string serial, int seconds, string[] opts)
    {
        TimeBeginPeriod(1);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        void Log(string s) => Console.WriteLine($"[{t0.ElapsedMilliseconds,6}] {s}");
        string Opt(string k, string d) => opts.FirstOrDefault(o => o.StartsWith(k + "="))?.Substring(k.Length + 1) ?? d;
        var o = new MirrorOptions
        {
            Codec = Opt("codec", "h264"),
            MaxSize = int.Parse(Opt("max", "-1")),
            Fps = int.Parse(Opt("fps", "0")),
            BitrateMbps = int.Parse(Opt("mbps", "0")),
            Audio = Opt("audio", "1") == "1",
            SkipConsent = Opt("skipconsent", "0") == "1",
            LegacyCapture = Opt("legacy", "0") == "1",
        };
        var extra = new System.Text.Json.Nodes.JsonObject();
        if (Opt("oprate", null) is string opr) extra["opRate"] = int.Parse(opr);
        if (Opt("latency", null) is string lat) extra["latency"] = int.Parse(lat);
        if (Opt("bpp", null) is string bppS) extra["bpp"] = double.Parse(bppS, System.Globalization.CultureInfo.InvariantCulture);
        if (Opt("perffps", null) is string pf) extra["perfFps"] = int.Parse(pf);
        var vend = new System.Text.Json.Nodes.JsonObject();
        foreach (var a in opts.Where(x => x.StartsWith("vendor.") && x.Contains('=')))
        { int eq = a.IndexOf('='); vend[a[..eq]] = int.Parse(a[(eq + 1)..]); }
        if (vend.Count > 0) extra["vendor"] = vend;
        if (extra.Count > 0) { o.Extra = extra; Log("extra: " + extra.ToJsonString()); }
        Environment.SetEnvironmentVariable("USBDISPLAY_MIRROR_DEBUG", "1");
        string shot = Opt("shot", null);
        Log($"HEVC trên PC: {(MirrorRenderer.CanDecode("hevc") ? "có" : "không")}, H.264: {(MirrorRenderer.CanDecode("h264") ? "có" : "không")}");
        int rc = 0;
        var win = new MirrorWindow(serial, o);
        win.LogLine += s => Log(s);
        win.ControlEnabled = Opt("ctl", "1") == "1";
        if (Opt("ctlhome", "0") == "1") win.Started += _ => Task.Delay(2500).ContinueWith(_ => { win.Session.SendControl("k 0 3 0"); win.Session.SendControl("k 1 3 0"); Log("ctl: đã gửi HOME qua phiên (shell=" + win.Session.ShellMode + ")"); });
        win.StatsUpdated += st => Log(
            $"STATS fps={st.Fps:0.0} rx={st.RecvFps:0.0} phone={st.PhoneFps:0.0} {st.Mbps:0.0}Mbps lat={st.LatencyMs:0.0}ms p95={st.LatencyP95Ms:0.0} max={st.LatencyMaxMs:0.0} " +
            $"enc={st.EncodeMs:0.0} dec={st.DecodeMs:0.0} rtt={st.RttMs:0.00} q={st.Queue} drop={st.Dropped} audio={st.AudioState} aq={st.AudioQueueMs:0.0}ms under={st.AudioUnderruns}");
        win.Started += i => { if (Opt("full", "0") == "1") win.ToggleFullscreen(); };
        win.SessionEnded += (why, lost) => { Log($"ended: {why} lost={lost}"); if (win.Visible) win.Close(); else Application.ExitThread(); rc = lost ? 3 : 0; };
        var timer = new System.Windows.Forms.Timer { Interval = seconds * 1000 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (shot != null && win.Visible) { try { win.SaveShot(shot); Log("shot: " + shot); } catch (Exception e) { Log("shot lỗi: " + e.Message); } }
            win.Close();
            Application.ExitThread();
        };
        timer.Start();
        win.FormClosed += (_, _) => Application.ExitThread();
        win.Begin();
        Application.Run();
        win.Session.Join(3000);
        Log("done");
        return rc;
    }

    static int SessionTest(string serial, int seconds, string monitor, string codec, string opts)
    {
        TimeBeginPeriod(1);
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        void Log(string s) => Console.WriteLine($"[{t0.ElapsedMilliseconds,6}] {s}");
        string ff = FfmpegEncoder.FindFfmpeg();
        Log("probe encoders…");
        var enc = FfmpegEncoder.ProbeEncoders(ff, Log);
        Log("encoders: " + string.Join(",", enc));
        var settings = new Settings { Monitor = monitor, Codec = codec, ShowStats = true, Portrait = opts.Contains("portrait") };
        var s = new Session(serial);
        // opts: "touch", "audio", "touch+audio". Mặc định không đụng vào chuột/cảm ứng của PC và không truyền âm thanh
        s.Input.Mode = opts.Contains("touch") ? InputMode.Touch : InputMode.Off;
        s.AudioMode = opts.Contains("tabletaudio") ? "dev:" + CoreAudio.PreferredVirtual()?.Id : opts.Contains("audio") ? "mirror" : "off";
        // micro: mic[=none|virtual|default|<renderId>] micsrc=voice|raw|tone micwav=<file> mictoggle nogrant
        string Opt(string k) => opts.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(o => o.Split('=', 2)).FirstOrDefault(p => p[0] == k) is { } p ? (p.Length > 1 ? p[1] : "") : null;
        string micOpt = Opt("mic");
        if (micOpt != null)
        {
            string target = micOpt switch
            {
                "" or "none" => "none",
                "virtual" => CoreAudio.VirtualMics().FirstOrDefault() is { } vm ? "dev:" + vm.Render.Id : "none",
                "default" => "dev:" + CoreAudio.RenderEndpoints().FirstOrDefault()?.Id,
                _ => "dev:" + micOpt,
            };
            if (micOpt == "virtual" && target == "none") Log("Chưa có micro ảo – chỉ nhận luồng micro.");
            s.MicWavPath = Opt("micwav") is { Length: > 0 } w ? Path.GetFullPath(w) : null;
            s.MicAutoGrant = Opt("nogrant") == null;
            s.MicSource = Opt("micsrc") ?? "voice";
            s.MicMode = target;
            Log($"mic target={target} source={s.MicSource} wav={s.MicWavPath}");
        }
        bool micToggle = Opt("mictoggle") != null;
        var summary = new List<(double fps, int hitch, double gap, double lag, double lagMax, double arrGap, long ur, double rtt)>();
        var transports = new List<double>();
        s.Log += Log;
        s.PlanProvider = h => Planner.Make(h, settings, enc, ff, Log);
        if (micToggle)
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string keep = s.MicMode;
                Thread.Sleep(7000); Log("[test] TẮT micro"); s.MicMode = "off";
                Thread.Sleep(5000); Log("[test] BẬT micro"); s.MicMode = keep;
            });
        s.Stats += st => Log($"STATS pc {st.SendFps:0} fps {st.SendMbps:0.0} Mbps rtt {st.RttMs:0.0} ms | dev {st.DeviceFps:0} fps " +
                             $"decode {st.DecodeMs:0.0}/{st.DecodeMaxMs:0.0} ms drop {st.Dropped} {st.Decoder}" +
                             (st.Audio ? $" | audio {st.AudioRoute} buf {st.AudioMs:0}/{st.AudioTargetMs} ms underrun {st.AudioUnderruns} trim {st.AudioTrims} drop {st.AudioDrops}" : "") +
                             $" gapMax {st.FrameGapMaxMs:0.0} ms jitter p95 {st.JitterP95Ms:0.0} max {st.JitterMaxMs:0.0} ms late {st.LateFrames} | pcJit p95 {st.PcJitterP95Ms:0.0} max {st.PcJitterMaxMs:0.0}" +
                             (st.Mic || st.MicPackets > 0 ? $" | MIC {st.MicState} pkts {st.MicPackets} q {st.MicQueueMs:0} ms pad {st.MicPadMs:0.0} ms level {st.MicLevelDb:0.0} dB underrun {st.MicUnderruns} trim {st.MicTrims}" +
                                                            $" tabLag {st.MicLagMs:0.0}/{st.MicLagMaxMs:0.0} ms readGap {st.MicReadGapMaxMs:0.0} arrGap {st.MicArrivalGapMaxMs:0.0} ms" +
                                                            (st.MicTransportMs.Count > 0 ? $" transport {string.Join(",", st.MicTransportMs.Select(x => x.ToString("0.0")))} ms" : "") : ""));
        s.Stats += st => { lock (summary) { summary.Add((st.DeviceFps, st.LateFrames, st.JitterP95Ms, st.MicLagMs, st.MicLagMaxMs, st.MicArrivalGapMaxMs, st.MicUnderruns, st.RttMs)); transports.AddRange(st.MicTransportMs); } };

        // Đo trễ đầu-cuối của micro: thu từ micro ảo (như một ứng dụng Windows) và ghép với lúc gói xung tới PC
        AudioLoopback cap = null;
        var pcSide = new List<double>();
        if (Opt("miclat") != null && CoreAudio.VirtualMics().FirstOrDefault() is { } vmic)
        {
            var arrivals = new List<long>();
            s.MicOnset += t => { lock (arrivals) arrivals.Add(t); };
            int silent = int.MaxValue / 2;
            cap = new AudioLoopback { DeviceId = vmic.Capture.Id, Capture = true };
            cap.Data += (buf, len) =>
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i + 3 < len; i += 4)
                {
                    int a = Math.Abs((int)BitConverter.ToInt16(buf, i));
                    if (a > 3000)
                    {
                        if (silent > 4800)
                            lock (arrivals)
                            {
                                var src = arrivals.Where(x => x <= now).DefaultIfEmpty(0).Max();
                                double d = (now - src) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                                if (src != 0 && d < 500) lock (pcSide) pcSide.Add(d);
                            }
                        silent = 0;
                    }
                    else silent++;
                }
            };
            cap.Start();
            Log("đo trễ: thu từ " + vmic.Capture.Name);
        }
        var done = new ManualResetEventSlim();
        string reason = null;
        s.Ended += r => { reason = r; done.Set(); };
        s.Start();
        if (Opt("motion") is { } motion)
            new Thread(() =>
            {
                for (int i = 0; i < 100 && (s.Hello == null || s.Input.Target.Width == 0); i++) Thread.Sleep(100);
                var b = s.Input.Target;
                if (b.Width == 0) return;
                Thread.Sleep(2500);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long until = (seconds - 4) * 1000L;
                if (motion == "cursor")
                {
                    // di chuột theo vòng tròn
                    while (!done.IsSet && sw.ElapsedMilliseconds < until)
                    {
                        double a = sw.ElapsedMilliseconds / 1000.0 * Math.PI;
                        SetCursorPos(b.X + b.Width / 2 + (int)(Math.Cos(a) * b.Height / 3), b.Y + b.Height / 2 + (int)(Math.Sin(a) * b.Height / 3));
                        Thread.Sleep(2);
                    }
                    return;
                }
                // mặc định: cửa sổ hoạt hình vẽ lại mỗi lần DWM hợp thành (= tần số quét màn hình ảo) – như cuộn trang / xem video
                var f = new AnimForm { StartPosition = FormStartPosition.Manual, Bounds = new System.Drawing.Rectangle(b.X + b.Width / 8, b.Y + b.Height / 8, b.Width * 3 / 4, b.Height * 3 / 4) };
                var stopper = new System.Threading.Timer(_ => { try { f.BeginInvoke(f.Close); } catch { } }, null, until, Timeout.Infinite);
                Application.Run(f);
                stopper.Dispose();
            }) { IsBackground = true, ApartmentState = ApartmentState.STA }.Start();
        if (!done.Wait(seconds * 1000)) s.Stop();
        done.Wait(5000);
        cap?.Dispose();
        lock (summary)
        {
            static string P(List<double> v) => v.Count == 0 ? "—" :
                $"n={v.Count} tb {v.Average():0.0} min {v.Min():0.0} p95 {v.OrderBy(x => x).ElementAt((int)(v.Count * 0.95) - (v.Count >= 20 ? 1 : 0)):0.0} max {v.Max():0.0} ms";
            var live = summary.Skip(3).ToList(); // bỏ 3 giây khởi động
            Log("==== TÓM TẮT ====");
            if (live.Count > 0)
            {
                Log($"video: fps tb {live.Average(x => x.fps):0} | frame hiện trễ >1 chu kỳ: {live.Sum(x => x.hitch)} / {live.Sum(x => x.fps):0} | lệch nhịp p95 tb {live.Average(x => x.gap):0.0} ms | RTT tb {live.Average(x => x.rtt):0.0} max {live.Max(x => x.rtt):0.0} ms");
                if (live.Any(x => x.lag > 0)) Log($"mic trong tablet (phần cứng→app): tb {live.Where(x => x.lag > 0).Average(x => x.lag):0.0} max {live.Max(x => x.lagMax):0.0} ms");
                Log($"mic khoảng cách gói tới PC lớn nhất: {live.Max(x => x.arrGap):0.0} ms | underrun {live.Sum(x => x.ur)}");
            }
            Log("mic truyền tablet→PC: " + P(transports));
            lock (pcSide) Log("mic PC nhận→ứng dụng thu được (CABLE Output): " + P(pcSide));
        }
        Log($"ended: {reason}; connectionLost={s.ConnectionLost}; touch events received: {s.Input.TouchEvents} (inject ok {s.Input.TouchOk}, err {s.Input.TouchErrors}), mouse events: {s.Input.MouseEvents}");
        return 0;
    }

    /// <summary>Thu từ một thiết bị thu, phát hiện đầu xung (≥100 ms im lặng rồi |mẫu| &gt; 3000) và ghép với thời điểm nguồn gần nhất trước đó.</summary>
    static AudioLoopback LatencyCapture(string captureId, List<long> sources, List<double> results)
    {
        int silent = int.MaxValue / 2;
        var cap = new AudioLoopback { DeviceId = captureId, Capture = true };
        cap.Data += (buf, len) =>
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i + 3 < len; i += 4)
            {
                int a = Math.Abs((int)BitConverter.ToInt16(buf, i));
                if (a > 3000)
                {
                    if (silent > 4800)
                        lock (sources)
                        {
                            long src = sources.Where(x => x <= now).DefaultIfEmpty(0).Max();
                            double d = (now - src) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                            if (src != 0 && d < 500) lock (results) results.Add(d);
                        }
                    silent = 0;
                }
                else silent++;
            }
        };
        cap.Start();
        return cap;
    }

    static string Pct(List<double> v) => v.Count == 0 ? "—" :
        $"n={v.Count} tb {v.Average():0.0} min {v.Min():0.0} p95 {v.OrderBy(x => x).ElementAt(Math.Max(0, (int)(v.Count * 0.95) - 1)):0.0} max {v.Max():0.0} ms";

    static int CableTest(int seconds)
    {
        var vm = CoreAudio.VirtualMics().FirstOrDefault();
        if (vm == null) { Console.WriteLine("Chưa có micro ảo."); return 2; }
        var sources = new List<long>();
        var results = new List<double>();
        var sink = new MicSink { DeviceId = vm.Render.Id };
        sink.Log += Console.WriteLine;
        sink.Onset += t => { lock (sources) sources.Add(t); };
        sink.Start();
        var cap = LatencyCapture(vm.Capture.Id, sources, results);
        // giả lập tablet: gói 10 ms đúng nhịp thời gian thực, xung 50 ms mỗi 500 ms
        var buf = new byte[960];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long sent = 0;
        double ph = 0;
        while (sw.ElapsedMilliseconds < seconds * 1000L)
        {
            long due = (sent + 480) * 1000 / 48000;
            while (sw.ElapsedMilliseconds < due) Thread.Sleep(1);
            for (int i = 0; i < 480; i++)
            {
                bool on = (sent + i) % 24000 < 2400;
                short v = on ? (short)(Math.Sin(ph) * 16384) : (short)0;
                ph = on ? ph + 2 * Math.PI * 1000 / 48000 : 0;
                buf[2 * i] = (byte)v; buf[2 * i + 1] = (byte)(v >> 8);
            }
            sent += 480;
            sink.Write(buf, 0, buf.Length);
            if (sent % 48000 == 0)
            {
                var (_, q, ur, _, _, _, pad) = sink.TakeStats();
                Console.WriteLine($"q {q:0} ms pad {pad:0.0} ms underrun {ur}");
            }
        }
        cap.Dispose();
        sink.Dispose();
        lock (results) Console.WriteLine($"PC nhận → ứng dụng thu được ({vm.Capture.Name}): " + Pct(results.Skip(2).ToList()));
        return 0;
    }

    static int WavCheck(string file, double hz)
    {
        var b = File.ReadAllBytes(file);
        int ch = BitConverter.ToInt16(b, 22), rate = BitConverter.ToInt32(b, 24), bits = BitConverter.ToInt16(b, 34);
        int data = 12;
        while (data + 8 <= b.Length && System.Text.Encoding.ASCII.GetString(b, data, 4) != "data") data += 8 + BitConverter.ToInt32(b, data + 4);
        int len = Math.Min(BitConverter.ToInt32(b, data + 4), b.Length - data - 8), start = data + 8;
        int n = len / (2 * ch);
        var x = new short[n];
        for (int i = 0; i < n; i++) x[i] = BitConverter.ToInt16(b, start + i * 2 * ch);
        // bỏ phần im lặng tuyệt đối đầu/cuối
        int a0 = 0, a1 = n - 1;
        while (a0 < n && x[a0] == 0) a0++;
        while (a1 > a0 && x[a1] == 0) a1--;
        double sum = 0; int peak = 0, crossings = 0, gaps = 0, run = 0, maxRun = 0;
        for (int i = a0; i <= a1; i++)
        {
            sum += (double)x[i] * x[i];
            peak = Math.Max(peak, Math.Abs((int)x[i]));
            if (i > a0 && (x[i - 1] < 0) != (x[i] < 0)) crossings++;
            if (x[i] == 0) { run++; if (run == rate / 50) gaps++; maxRun = Math.Max(maxRun, run); } else run = 0;
        }
        int m = Math.Max(1, a1 - a0 + 1);
        double sec = m / (double)rate, rms = Math.Sqrt(sum / m);
        double freq = crossings / 2.0 / sec;
        string Db(double v) => v <= 0 ? "-inf" : $"{20 * Math.Log10(v / 32768.0):0.0}";
        Console.WriteLine($"wav: {rate} Hz, {ch} kênh, {bits}-bit, tổng {n / (double)rate:0.00} s, có tín hiệu {sec:0.00} s (từ {a0 / (double)rate:0.00} s)");
        Console.WriteLine($"rms {Db(rms)} dBFS, đỉnh {Db(peak)} dBFS, tần số (zero-crossing) {freq:0.0} Hz, đoạn rớt ≥20 ms: {gaps} (dài nhất {maxRun * 1000.0 / rate:0} ms)");
        bool ok = n > 0 && rms > 0;
        if (hz > 0) ok &= Math.Abs(freq - hz) <= 5 && gaps == 0;
        Console.WriteLine(ok ? "KẾT QUẢ: ĐẠT" : "KẾT QUẢ: KHÔNG ĐẠT");
        return ok ? 0 : 1;
    }

    static int CaptureTest(string id, int seconds, string outFile)
    {
        if (id == "virtualmic")
        {
            var vm = CoreAudio.VirtualMics().FirstOrDefault();
            if (vm == null) { Console.WriteLine("Chưa có micro ảo."); return 2; }
            id = vm.Capture.Id;
            Console.WriteLine("Thu từ micro ảo: " + vm.Capture.Name);
        }
        using var fs = File.Create(outFile);
        fs.Write(new byte[44]);
        long bytes = 0; int rate = 48000;
        var cap = new AudioLoopback { DeviceId = id, Capture = true };
        cap.Log += Console.WriteLine;
        cap.FormatChanged += (r, _) => rate = r;
        cap.Data += (buf, len) => { lock (fs) { fs.Write(buf, 0, len); bytes += len; } };
        cap.Start();
        Thread.Sleep(seconds * 1000);
        cap.Dispose();
        lock (fs) MicSink.WriteWavHeader(fs, bytes, rate, 2);
        Console.WriteLine($"đã ghi {bytes / 4.0 / rate:0.00} s vào {outFile}");
        return bytes > 0 ? 0 : 1;
    }

    static int EncodeTest(int idx, string codec, int seconds, string outFile, string family)
    {
        var o = Displays.Enumerate()[idx];
        family ??= o.VendorId switch { 0x10DE => "nvenc", 0x1002 => "amf", 0x8086 => "qsv", _ => "sw" };
        var opt = new EncoderOptions
        {
            FfmpegPath = FfmpegEncoder.FindFfmpeg(), AdapterIndex = o.AdapterIndex, OutputIndex = o.OutputIndex,
            Fps = o.RefreshHz, Codec = codec, Family = family, BitrateKbps = 30000,
        };
        Console.WriteLine($"Capture {o}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var fs = File.Create(outFile);
        int frames = 0, keys = 0, configs = 0;
        long bytes = 0, maxGap = 0, last = -1, first = -1, maxSize = 0;
        var enc = new FfmpegEncoder(opt);
        enc.Log += s => Console.WriteLine(s);
        enc.Packet += (data, pts, key, cfg) =>
        {
            lock (fs)
            {
                fs.Write(data);
                long now = sw.ElapsedMilliseconds;
                if (first < 0) first = now;
                if (cfg) { configs++; return; }
                frames++; bytes += data.Length; if (key) keys++;
                maxSize = Math.Max(maxSize, data.Length);
                if (last >= 0 && frames > 5) maxGap = Math.Max(maxGap, now - last);
                last = now;
            }
        };
        enc.Start();
        Thread.Sleep(seconds * 1000);
        enc.Dispose();
        double dur = (last - first) / 1000.0;
        Console.WriteLine($"first packet after {first} ms; configs={configs} frames={frames} keys={keys} " +
                          $"fps={(frames - 1) / Math.Max(dur, 0.001):0.0} avgKB={bytes / 1024.0 / Math.Max(frames, 1):0.0} maxKB={maxSize / 1024.0:0.0} maxGapMs={maxGap} mbps={bytes * 8 / 1e6 / Math.Max(dur, 0.001):0.0}");
        return frames > 0 ? 0 : 1;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    static extern uint TimeBeginPeriod(uint ms);
}
