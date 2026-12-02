using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UsbDisplay.Ui;

/// <summary>Bảng màu + phông chữ dùng chung, tự theo chế độ Sáng/Tối của Windows.</summary>
public static class Theme
{
    public static bool Dark { get; private set; }
    public static string Mode { get; private set; } = "auto"; // auto / light / dark
    public static event Action Changed;

    public static void Apply(string mode)
    {
        Mode = mode is "light" or "dark" ? mode : "auto";
        bool d = Mode == "dark" || (Mode == "auto" && SystemDark());
        bool changed = d != Dark;
        Dark = d;
        if (changed) Changed?.Invoke();
    }

    /// <summary>Gọi khi Windows đổi chế độ màu (chỉ có tác dụng ở chế độ "auto").</summary>
    public static void Refresh() => Apply(Mode);

    public static bool SystemDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    // ---------------- màu ----------------
    static Color C(int rgb) => Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);

    public static Color Bg => Dark ? C(0x1B1C20) : C(0xF4F6FA);
    public static Color Sidebar => Dark ? C(0x151619) : C(0xEAEEF5);
    public static Color Surface => Dark ? C(0x25272D) : C(0xFFFFFF);
    public static Color SurfaceAlt => Dark ? C(0x2E3139) : C(0xF2F5FA);
    public static Color Hover => Dark ? C(0x383C46) : C(0xE4E9F2);
    public static Color Pressed => Dark ? C(0x41454F) : C(0xD9E0EB);
    public static Color Border => Dark ? C(0x363944) : C(0xE0E5ED);
    public static Color BorderStrong => Dark ? C(0x4A4E5A) : C(0xC9D1DD);
    public static Color Text => Dark ? C(0xF1F3F7) : C(0x111827);
    public static Color TextMuted => Dark ? C(0xA4AAB7) : C(0x586273);
    public static Color TextFaint => Dark ? C(0x737987) : C(0x95A0B1);
    public static Color Accent => Dark ? C(0x4F8EFF) : C(0x2563EB);
    public static Color AccentHover => Dark ? C(0x6CA1FF) : C(0x1D4ED8);
    public static Color AccentPressed => Dark ? C(0x3E7BEA) : C(0x1E40AF);
    public static Color AccentSoft => Dark ? C(0x1E3255) : C(0xE2EBFE);
    public static Color Cyan => Dark ? C(0x22D3EE) : C(0x06B6D4);
    public static Color Success => Dark ? C(0x3DDC97) : C(0x059669);
    public static Color SuccessSoft => Dark ? C(0x183A2D) : C(0xD9F4E8);
    public static Color Warning => Dark ? C(0xF5B83D) : C(0xB45309);
    public static Color WarningSoft => Dark ? C(0x3C3018) : C(0xFEF0C7);
    public static Color Danger => Dark ? C(0xF47174) : C(0xDC2626);
    public static Color DangerHover => Dark ? C(0xE0444B) : C(0xB91C1C);
    public static Color DangerButton => Dark ? C(0xCC3A41) : C(0xDC2626);
    public static Color DangerSoft => Dark ? C(0x3E2226) : C(0xFDE3E3);

    public static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    // ---------------- phông chữ ----------------
    static readonly HashSet<string> Families = LoadFamilies();
    static HashSet<string> LoadFamilies()
    {
        try { using var c = new InstalledFontCollection(); return c.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase); }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    public static readonly string TextFont = Families.Contains("Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
    public static readonly string DisplayFont = Families.Contains("Segoe UI Variable Display") ? "Segoe UI Variable Display" : "Segoe UI";
    public static readonly string IconFont = Families.Contains("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    static readonly Dictionary<(string, float, int, FontStyle), Font> Cache = new();

    /// <summary>Phông theo point nhưng quy ra pixel theo DPI của chính control (đúng khi kéo cửa sổ sang màn hình khác DPI).</summary>
    public static Font Font(float pt, int dpi, FontStyle style = FontStyle.Regular, string family = null)
    {
        family ??= TextFont;
        var key = (family, pt, dpi, style);
        lock (Cache)
        {
            if (!Cache.TryGetValue(key, out var f))
                Cache[key] = f = new Font(family, pt * dpi / 72f, style, GraphicsUnit.Pixel);
            return f;
        }
    }

    public static Font Semibold(float pt, int dpi) =>
        Families.Contains(DisplayFont + " Semibold") ? Font(pt, dpi, FontStyle.Regular, DisplayFont + " Semibold")
        : Families.Contains("Segoe UI Semibold") ? Font(pt, dpi, FontStyle.Regular, "Segoe UI Semibold")
        : Font(pt, dpi, FontStyle.Bold);

    public static Font Icon(float pt, int dpi) => Font(pt, dpi, FontStyle.Regular, IconFont);

    // ---------------- vẽ ----------------
    public static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void HighQuality(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
    }

    // ---------------- thanh cuộn / tiêu đề cửa sổ tối ----------------
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void ThemeScrollbars(Control c)
    {
        if (!c.IsHandleCreated) return;
        try { SetWindowTheme(c.Handle, Dark ? "DarkMode_Explorer" : "Explorer", null); } catch { }
    }

    public static void ThemeTitleBar(Form f)
    {
        if (!f.IsHandleCreated) return;
        try
        {
            int dark = Dark ? 1 : 0;
            DwmSetWindowAttribute(f.Handle, 20, ref dark, 4);              // DWMWA_USE_IMMERSIVE_DARK_MODE
            int cap = ColorTranslator.ToWin32(Bg);
            DwmSetWindowAttribute(f.Handle, 35, ref cap, 4);               // DWMWA_CAPTION_COLOR (Windows 11)
            int txt = ColorTranslator.ToWin32(Text);
            DwmSetWindowAttribute(f.Handle, 36, ref txt, 4);               // DWMWA_TEXT_COLOR
        }
        catch { }
    }
}

public static class UiExt
{
    public static int S(this Control c, int v) => (int)Math.Round(v * c.DeviceDpi / 96.0);
    public static float Sf(this Control c, float v) => v * c.DeviceDpi / 96f;
}

/// <summary>Các ký hiệu trong phông Segoe Fluent Icons / MDL2 Assets.</summary>
public static class Glyphs
{
    public const string Home = "", Settings = "", Log = "", Play = "", Stop = "",
        Refresh = "", Volume = "", Touch = "", Mouse = "", Display = "", Tablet = "",
        Check = "", Warning = "", Error = "", Info = "", ChevronDown = "", Copy = "",
        Delete = "", Download = "", Usb = "", Speed = "", Clock = "", Network = "",
        Color = "", Add = "", Video = "", Rotate = "", Plug = "", Sparkle = "";
}
