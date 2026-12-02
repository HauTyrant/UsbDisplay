using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace UsbDisplay.Ui;

public record Choice(string Key, string Text) { public override string ToString() => Text; }

/// <summary>Control tự vẽ: nền lấy theo control cha, mọi kích thước tính theo DPI của chính nó.</summary>
public class UiControl : Control
{
    public UiControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
    }

    protected int S(int v) => UiExt.S(this, v);
    protected float Sf(float v) => UiExt.Sf(this, v);

    protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(BackColor);

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Parent?.PerformLayout();
        Invalidate();
    }

    protected void Relayout()
    {
        Parent?.PerformLayout();
        Invalidate();
    }
}

/// <summary>Đoạn chữ tự xuống dòng theo bề rộng.</summary>
public class TextBlock : UiControl
{
    float _size = 10;
    bool _semibold;
    public Func<Color> Color = () => Theme.Text;
    public bool SingleLine;

    public TextBlock(string text = "", float size = 10, bool semibold = false)
    {
        Text = text; _size = size; _semibold = semibold;
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
    }

    public float Size { get => _size; set { _size = value; Relayout(); } }
    public bool Semibold { get => _semibold; set { _semibold = value; Relayout(); } }
    public Font TextFont => _semibold ? Theme.Semibold(_size, DeviceDpi) : Theme.Font(_size, DeviceDpi);

    TextFormatFlags Flags => (SingleLine ? TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis : TextFormatFlags.WordBreak)
                             | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

    public override Size GetPreferredSize(Size proposed)
    {
        if (string.IsNullOrEmpty(Text)) return new Size(0, 0);
        int w = proposed.Width > 0 && !SingleLine ? proposed.Width : int.MaxValue;
        var sz = TextRenderer.MeasureText(Text, TextFont, new Size(w, int.MaxValue), Flags);
        if (SingleLine) sz.Height = TextRenderer.MeasureText("Ág", TextFont, new Size(int.MaxValue, int.MaxValue), Flags).Height;
        return new Size(sz.Width + 1, sz.Height);
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Relayout(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        TextRenderer.DrawText(e.Graphics, Text, TextFont, ClientRectangle, Color(), BackColor, Flags);
    }
}

/// <summary>Biểu tượng một ký tự (Segoe Fluent Icons), có thể có nền tròn nhạt.</summary>
public class IconGlyph : UiControl
{
    public string Glyph;
    public float Size = 12;
    public Func<Color> Color = () => Theme.Text;
    public Func<Color> Circle; // null = không nền
    public int Box = 0;        // cạnh ô (logic px), 0 = theo cỡ chữ

    public IconGlyph(string glyph, float size = 12) { Glyph = glyph; Size = size; TabStop = false; }

    public override Size GetPreferredSize(Size proposed)
    {
        int b = Box > 0 ? S(Box) : (int)Math.Ceiling(Size * DeviceDpi / 72f * 1.35f);
        return new Size(b, b);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        var r = ClientRectangle;
        if (Circle != null)
        {
            using var b = new SolidBrush(Circle());
            float d = Math.Min(r.Width, r.Height) - 1;
            g.FillEllipse(b, (r.Width - d) / 2f, (r.Height - d) / 2f, d, d);
        }
        TextRenderer.DrawText(g, Glyph, Theme.Icon(Size, DeviceDpi), r, Color(),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
}

public enum ButtonKind { Primary, Secondary, Danger, Subtle }

/// <summary>Nút bo góc, có trạng thái rê chuột / nhấn / focus bàn phím.</summary>
public class FlatButton : UiControl
{
    ButtonKind _kind;
    string _glyph;
    bool _hover, _down;
    public float FontSize = 10;
    public int MinHeight = 36;
    public int MinWidth = 0;
    public int HPad = 16;

    public FlatButton(string text, ButtonKind kind = ButtonKind.Secondary, string glyph = null)
    {
        Text = text; _kind = kind; _glyph = glyph;
        Cursor = Cursors.Hand; AccessibleRole = AccessibleRole.PushButton; AccessibleName = string.IsNullOrEmpty(text) ? glyph switch { Glyphs.Refresh => "Làm mới", _ => null } : text;
        SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick, true);
        TabStop = true;
    }

    public ButtonKind Kind { get => _kind; set { _kind = value; Invalidate(); } }
    public string Glyph { get => _glyph; set { _glyph = value; Relayout(); } }
    Font TextFont => _kind == ButtonKind.Primary || _kind == ButtonKind.Danger ? Theme.Semibold(FontSize, DeviceDpi) : Theme.Font(FontSize, DeviceDpi);

    public override Size GetPreferredSize(Size proposed)
    {
        var t = TextRenderer.MeasureText(Text ?? "", TextFont, Size.Empty, TextFormatFlags.NoPadding);
        int w = t.Width + S(HPad) * 2;
        if (!string.IsNullOrEmpty(_glyph)) w += (int)(FontSize * DeviceDpi / 72f) + (string.IsNullOrEmpty(Text) ? 0 : S(8));
        if (string.IsNullOrEmpty(Text)) w = Math.Max(w, S(MinHeight));
        return new Size(Math.Max(w, S(MinWidth)), Math.Max(S(MinHeight), t.Height + S(14)));
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Relayout(); }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override bool IsInputKey(Keys k) => k is Keys.Enter or Keys.Space || base.IsInputKey(k);
    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Enter or Keys.Space) { OnClick(EventArgs.Empty); e.Handled = true; }
        base.OnKeyUp(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        Color bg, fg, border = Color.Empty;
        switch (_kind)
        {
            case ButtonKind.Primary:
                bg = _down ? Theme.AccentPressed : _hover ? Theme.AccentHover : Theme.Accent; fg = Color.White; break;
            case ButtonKind.Danger:
                bg = _down ? Theme.Mix(Theme.DangerButton, Color.Black, .15f) : _hover ? Theme.DangerHover : Theme.DangerButton; fg = Color.White; break;
            case ButtonKind.Subtle:
                bg = _down ? Theme.Pressed : _hover ? Theme.Hover : Color.Transparent; fg = Theme.Accent; break;
            default:
                bg = _down ? Theme.Pressed : _hover ? Theme.Hover : Theme.SurfaceAlt; fg = Theme.Text; border = Theme.Border; break;
        }
        if (!Enabled)
        {
            bg = _kind == ButtonKind.Subtle ? Color.Transparent : Theme.Mix(Theme.SurfaceAlt, Theme.Border, .4f);
            fg = Theme.TextFaint; border = Color.Empty;
        }
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        float rad = Sf(6);
        if (bg.A > 0) { using var p = Theme.Round(r, rad); using var b = new SolidBrush(bg); g.FillPath(b, p); }
        if (border != Color.Empty) { using var p = Theme.Round(r, rad); using var pen = new Pen(border); g.DrawPath(pen, p); }
        if (Focused && ShowFocusCues)
        {
            using var p = Theme.Round(new RectangleF(1.5f, 1.5f, Width - 3.5f, Height - 3.5f), rad);
            using var pen = new Pen(Theme.Text, Sf(1.5f));
            g.DrawPath(pen, p);
        }

        var font = TextFont;
        var ts = TextRenderer.MeasureText(Text ?? "", font, Size.Empty, TextFormatFlags.NoPadding);
        int gw = string.IsNullOrEmpty(_glyph) ? 0 : (int)(FontSize * DeviceDpi / 72f);
        int gap = gw > 0 && !string.IsNullOrEmpty(Text) ? S(8) : 0;
        int total = gw + gap + (string.IsNullOrEmpty(Text) ? 0 : ts.Width);
        int x = (Width - total) / 2;
        if (gw > 0)
            TextRenderer.DrawText(g, _glyph, Theme.Icon(FontSize, DeviceDpi), new Rectangle(x, 0, gw, Height), fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        if (!string.IsNullOrEmpty(Text))
            TextRenderer.DrawText(g, Text, font, new Rectangle(x + gw + gap, 0, ts.Width + 2, Height), fg,
                TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Công tắc bật/tắt kiểu Windows 11.</summary>
public class ToggleSwitch : UiControl
{
    bool _checked, _hover;
    public event EventHandler CheckedChanged;

    public ToggleSwitch()
    {
        Cursor = Cursors.Hand; AccessibleRole = AccessibleRole.CheckButton;
        SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick, true);
        TabStop = true;
    }

    public bool Checked
    {
        get => _checked;
        set { if (_checked == value) return; _checked = value; Invalidate(); CheckedChanged?.Invoke(this, EventArgs.Empty); }
    }

    public override Size GetPreferredSize(Size proposed) => new(S(44), S(24));
    protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override bool IsInputKey(Keys k) => k == Keys.Space || base.IsInputKey(k);
    protected override void OnKeyUp(KeyEventArgs e) { if (e.KeyCode == Keys.Space) Checked = !Checked; base.OnKeyUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        float h = Sf(20), w = Sf(40);
        var r = new RectangleF((Width - w) / 2f, (Height - h) / 2f, w, h);
        using (var p = Theme.Round(r, h / 2))
        {
            if (_checked)
            {
                using var b = new SolidBrush(Enabled ? (_hover ? Theme.AccentHover : Theme.Accent) : Theme.TextFaint);
                g.FillPath(b, p);
            }
            else
            {
                using var b = new SolidBrush(_hover ? Theme.Hover : Theme.SurfaceAlt);
                g.FillPath(b, p);
                using var pen = new Pen(Enabled ? Theme.TextMuted : Theme.TextFaint, Sf(1));
                g.DrawPath(pen, p);
            }
        }
        float k = _checked ? Sf(14) : Sf(12);
        float kx = _checked ? r.Right - Sf(3) - k : r.X + Sf(4);
        using (var b = new SolidBrush(_checked ? Color.White : Theme.TextMuted))
            g.FillEllipse(b, kx, r.Y + (h - k) / 2f, k, k);
        if (Focused && ShowFocusCues)
        {
            var fr = RectangleF.Inflate(r, Sf(2.5f), Sf(2.5f));
            using var p = Theme.Round(fr, fr.Height / 2);
            using var pen = new Pen(Theme.Text, Sf(1.5f));
            g.DrawPath(pen, p);
        }
    }
}

/// <summary>Nhóm nút chọn một (segmented control).</summary>
public class Segmented : UiControl
{
    readonly (string text, string glyph)[] _opts;
    int _sel, _hover = -1;
    public event EventHandler SelectedIndexChanged;
    public int SegmentMinWidth = 0;

    public Segmented(params (string text, string glyph)[] options)
    {
        _opts = options;
        Cursor = Cursors.Hand; AccessibleRole = AccessibleRole.List;
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
    }

    public int SelectedIndex
    {
        get => _sel;
        set { value = Math.Clamp(value, 0, _opts.Length - 1); if (_sel == value) return; _sel = value; Invalidate(); SelectedIndexChanged?.Invoke(this, EventArgs.Empty); }
    }

    Font F => Theme.Font(10, DeviceDpi);

    int SegW()
    {
        int m = S(SegmentMinWidth);
        foreach (var o in _opts)
        {
            int w = TextRenderer.MeasureText(o.text, Theme.Semibold(10, DeviceDpi), Size.Empty, TextFormatFlags.NoPadding).Width + S(28);
            if (o.glyph != null) w += S(22);
            m = Math.Max(m, w);
        }
        return m;
    }

    public override Size GetPreferredSize(Size proposed) => new(SegW() * _opts.Length + S(8), S(36));

    int HitTest(Point p)
    {
        float sw = (Width - Sf(8)) / _opts.Length;
        int i = (int)((p.X - Sf(4)) / sw);
        return i >= 0 && i < _opts.Length ? i : -1;
    }

    protected override void OnMouseMove(MouseEventArgs e) { int h = HitTest(e.Location); if (h != _hover) { _hover = h; Invalidate(); } base.OnMouseMove(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = -1; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { Focus(); int h = HitTest(e.Location); if (h >= 0) SelectedIndex = h; base.OnMouseDown(e); }
    protected override bool IsInputKey(Keys k) => k is Keys.Left or Keys.Right || base.IsInputKey(k);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Left) SelectedIndex--;
        if (e.KeyCode == Keys.Right) SelectedIndex++;
        base.OnKeyDown(e);
    }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        var outer = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var p = Theme.Round(outer, Sf(7)))
        {
            using var b = new SolidBrush(Theme.SurfaceAlt);
            g.FillPath(b, p);
            using var pen = new Pen(Focused && ShowFocusCues ? Theme.Text : Theme.Border, Focused && ShowFocusCues ? Sf(1.5f) : 1);
            g.DrawPath(pen, p);
        }
        float sw = (Width - Sf(8)) / _opts.Length;
        for (int i = 0; i < _opts.Length; i++)
        {
            var r = new RectangleF(Sf(4) + i * sw, Sf(4), sw, Height - Sf(8));
            bool sel = i == _sel;
            if (sel || i == _hover)
            {
                using var p = Theme.Round(r, Sf(5));
                using var b = new SolidBrush(sel ? (Enabled ? Theme.Accent : Theme.TextFaint) : Theme.Hover);
                g.FillPath(b, p);
            }
            var fg = sel ? Color.White : Enabled ? Theme.Text : Theme.TextFaint;
            var font = sel ? Theme.Semibold(10, DeviceDpi) : F;
            var (text, glyph) = _opts[i];
            var ts = TextRenderer.MeasureText(text, font, Size.Empty, TextFormatFlags.NoPadding);
            int gw = glyph != null ? S(16) : 0, gap = glyph != null ? S(6) : 0;
            int x = (int)(r.X + (r.Width - ts.Width - gw - gap) / 2);
            if (glyph != null)
                TextRenderer.DrawText(g, glyph, Theme.Icon(10, DeviceDpi), new Rectangle(x, (int)r.Y, gw, (int)r.Height), fg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, text, font, new Rectangle(x + gw + gap, (int)r.Y, ts.Width + 2, (int)r.Height), fg,
                TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }
}

/// <summary>Hộp chọn (dropdown) tự vẽ, danh sách bật lên theo theme.</summary>
public class DropDown : UiControl
{
    public readonly List<Choice> Items = new();
    int _sel = -1;
    bool _hover, _open;
    public event EventHandler SelectedIndexChanged;
    /// <summary>Gọi ngay trước khi mở danh sách (để làm mới danh sách).</summary>
    public event EventHandler Opening;
    public int PreferredWidth = 260;

    public DropDown()
    {
        Cursor = Cursors.Hand; AccessibleRole = AccessibleRole.ComboBox;
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
    }

    public int SelectedIndex
    {
        get => _sel;
        set { if (value >= Items.Count) value = -1; if (_sel == value) return; _sel = value; Invalidate(); SelectedIndexChanged?.Invoke(this, EventArgs.Empty); }
    }

    public string SelectedKey => _sel >= 0 && _sel < Items.Count ? Items[_sel].Key : null;
    public Choice SelectedItem => _sel >= 0 && _sel < Items.Count ? Items[_sel] : null;

    /// <summary>Thay danh sách mà không phát sự kiện; giữ lựa chọn theo key nếu còn.</summary>
    public void SetItems(IEnumerable<Choice> items, string selectKey)
    {
        Items.Clear();
        Items.AddRange(items);
        _sel = Items.FindIndex(c => c.Key == selectKey);
        if (_sel < 0 && Items.Count > 0) _sel = 0;
        Invalidate();
    }

    public void SelectKey(string key)
    {
        int i = Items.FindIndex(c => c.Key == key);
        SelectedIndex = i >= 0 ? i : Items.Count > 0 ? 0 : -1;
    }

    public override Size GetPreferredSize(Size proposed) => new(S(PreferredWidth), S(36));

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Focus(); Open(); } base.OnMouseDown(e); }
    protected override bool IsInputKey(Keys k) => k is Keys.Up or Keys.Down or Keys.Enter or Keys.Space || base.IsInputKey(k);
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Enter or Keys.Space || (e.KeyCode == Keys.Down && e.Alt)) Open();
        else if (e.KeyCode == Keys.Down && _sel < Items.Count - 1) SelectedIndex = _sel + 1;
        else if (e.KeyCode == Keys.Up && _sel > 0) SelectedIndex = _sel - 1;
        base.OnKeyDown(e);
    }

    public void Open()
    {
        if (!Enabled || _open) return;
        Opening?.Invoke(this, EventArgs.Empty);
        if (Items.Count == 0) return;
        var menu = new ContextMenuStrip
        {
            Renderer = new MenuRenderer(),
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Font = Theme.Font(10, DeviceDpi),
            Padding = new Padding(S(4)),
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
        };
        for (int i = 0; i < Items.Count; i++)
        {
            int idx = i;
            var it = new ToolStripMenuItem(Items[i].Text) { Checked = i == _sel, Padding = new Padding(S(4), S(7), S(10), S(7)), AutoSize = true };
            it.Click += (_, _) => SelectedIndex = idx;
            menu.Items.Add(it);
        }
        menu.MinimumSize = new Size(Width, 0);
        menu.Closed += (_, _) =>
        {
            _open = false;
            // huỷ menu sau khi sự kiện Click của mục được xử lý; nếu cửa sổ đang đóng thì huỷ ngay
            // (cửa sổ đang đóng thì bỏ qua – ToolStrip vẫn còn dùng menu ngay sau sự kiện này, tiến trình sắp thoát)
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            Invalidate();
            try { BeginInvoke(() => menu.Dispose()); } catch (InvalidOperationException) { }
        };
        _open = true;
        Invalidate();
        menu.Show(this, new Point(0, Height + S(2)));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var p = Theme.Round(r, Sf(6)))
        {
            using var b = new SolidBrush(!Enabled ? Theme.Mix(Theme.SurfaceAlt, Theme.Border, .3f) : _hover || _open ? Theme.Hover : Theme.SurfaceAlt);
            g.FillPath(b, p);
            bool focus = (Focused && ShowFocusCues) || _open;
            using var pen = new Pen(focus ? Theme.Accent : Theme.Border, focus ? Sf(1.5f) : 1);
            g.DrawPath(pen, p);
        }
        var fg = Enabled ? Theme.Text : Theme.TextFaint;
        int chev = S(30);
        TextRenderer.DrawText(g, SelectedItem?.Text ?? "", Theme.Font(10, DeviceDpi),
            new Rectangle(S(12), 0, Width - S(12) - chev, Height), fg,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        TextRenderer.DrawText(g, Glyphs.ChevronDown, Theme.Icon(8, DeviceDpi), new Rectangle(Width - chev, 0, chev - S(6), Height),
            Enabled ? Theme.TextMuted : Theme.TextFaint, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
}

/// <summary>Bộ vẽ menu (danh sách dropdown) theo theme.</summary>
public sealed class MenuRenderer : ToolStripRenderer
{
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var b = new SolidBrush(Theme.Surface);
        e.Graphics.FillRectangle(b, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(Theme.BorderStrong);
        var r = e.AffectedBounds;
        e.Graphics.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected && !(e.Item is ToolStripMenuItem { Checked: true })) return;
        var g = e.Graphics;
        Theme.HighQuality(g);
        var r = new RectangleF(2, 1, e.Item.Width - 4, e.Item.Height - 2);
        using var p = Theme.Round(r, 5);
        using var b = new SolidBrush(e.Item.Selected ? Theme.Hover : Theme.Mix(Theme.Surface, Theme.AccentSoft, .7f));
        g.FillPath(b, p);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = Theme.Text;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        // vạch nhấn màu accent bên trái mục đang chọn
        float h = e.Item.Height * 0.42f;
        var r = new RectangleF(5, (e.Item.Height - h) / 2f, 3, h);
        using var p = Theme.Round(r, 1.5f);
        using var b = new SolidBrush(Theme.Accent);
        g.FillPath(b, p);
    }
}

/// <summary>Mục điều hướng ở thanh bên.</summary>
public class NavItem : UiControl
{
    readonly string _glyph;
    bool _selected, _hover;

    public NavItem(string text, string glyph)
    {
        Text = text; _glyph = glyph;
        Cursor = Cursors.Hand; AccessibleRole = AccessibleRole.PageTab; AccessibleName = text;
        SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick, true);
        TabStop = true;
    }

    public bool Selected { get => _selected; set { _selected = value; Invalidate(); } }
    public string Badge; // chấm nhỏ báo có việc cần làm

    public override Size GetPreferredSize(Size proposed) => new(proposed.Width, S(42));
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override bool IsInputKey(Keys k) => k is Keys.Enter or Keys.Space || base.IsInputKey(k);
    protected override void OnKeyUp(KeyEventArgs e) { if (e.KeyCode is Keys.Enter or Keys.Space) OnClick(EventArgs.Empty); base.OnKeyUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        var r = new RectangleF(0, Sf(2), Width, Height - Sf(4));
        if (_selected || _hover)
        {
            using var p = Theme.Round(r, Sf(6));
            using var b = new SolidBrush(_selected ? Theme.Surface : Theme.Hover);
            g.FillPath(b, p);
        }
        if (_selected)
        {
            float h = Sf(16);
            using var p = Theme.Round(new RectangleF(Sf(1), r.Y + (r.Height - h) / 2, Sf(3), h), Sf(1.5f));
            using var b = new SolidBrush(Theme.Accent);
            g.FillPath(b, p);
        }
        if (Focused && ShowFocusCues)
        {
            using var p = Theme.Round(RectangleF.Inflate(r, -1, -1), Sf(6));
            using var pen = new Pen(Theme.Text, Sf(1.5f));
            g.DrawPath(pen, p);
        }
        var fg = _selected ? Theme.Text : Theme.TextMuted;
        TextRenderer.DrawText(g, _glyph, Theme.Icon(12, DeviceDpi), new Rectangle(S(14), 0, S(22), Height),
            _selected ? Theme.Accent : fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, Text, _selected ? Theme.Semibold(10.5f, DeviceDpi) : Theme.Font(10.5f, DeviceDpi),
            new Rectangle(S(46), 0, Width - S(46), Height), fg, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        if (!string.IsNullOrEmpty(Badge))
        {
            int d = S(8);
            using var b = new SolidBrush(Badge == "error" ? Theme.Danger : Theme.Warning);
            g.FillEllipse(b, Width - S(18), (Height - d) / 2, d, d);
        }
    }
}

/// <summary>Viên trạng thái: chấm màu + chữ trên nền nhạt.</summary>
public class StatusPill : UiControl
{
    public Func<Color> Fore = () => Theme.TextMuted;
    public Func<Color> Back = () => Theme.SurfaceAlt;
    public bool Pulse;
    float _phase;
    readonly System.Windows.Forms.Timer _t = new() { Interval = 50 };

    public StatusPill()
    {
        TabStop = false;
        _t.Tick += (_, _) => { _phase += 0.08f; Invalidate(); };
    }

    public void Set(string text, Func<Color> fore, Func<Color> back, bool pulse = false)
    {
        Text = text; Fore = fore; Back = back; Pulse = pulse;
        _t.Enabled = pulse;
        Relayout();
    }

    public override Size GetPreferredSize(Size proposed)
    {
        var t = TextRenderer.MeasureText(Text ?? "", Theme.Semibold(9, DeviceDpi), Size.Empty, TextFormatFlags.NoPadding);
        return new Size(t.Width + S(34), S(26));
    }

    protected override void Dispose(bool disposing) { if (disposing) _t.Dispose(); base.Dispose(disposing); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        var r = new RectangleF(0, 0, Width - 1, Height - 1);
        using (var p = Theme.Round(r, r.Height / 2)) using (var b = new SolidBrush(Back())) g.FillPath(b, p);
        float d = Sf(8), cx = Sf(13), cy = Height / 2f;
        var fc = Fore();
        if (Pulse)
        {
            float k = (float)(0.5 + 0.5 * Math.Sin(_phase * Math.PI));
            float pd = d + Sf(6) * k;
            using var pb = new SolidBrush(Color.FromArgb((int)(90 * (1 - k)), fc));
            g.FillEllipse(pb, cx - pd / 2, cy - pd / 2, pd, pd);
        }
        using (var b = new SolidBrush(fc)) g.FillEllipse(b, cx - d / 2, cy - d / 2, d, d);
        TextRenderer.DrawText(g, Text, Theme.Semibold(9, DeviceDpi), new Rectangle(S(23), 0, Width - S(23), Height), fc,
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
}

/// <summary>Ô số liệu lớn (fps, độ trễ, ...).</summary>
public class StatTile : UiControl
{
    public string Title, Value = "—", Unit = "", Sub = "";
    public string Glyph;
    public Func<Color> ValueColor = () => Theme.Text;
    public bool Dim = true;

    public StatTile(string title, string glyph) { Title = title; Glyph = glyph; TabStop = false; }

    public void Set(string value, string unit, string sub, Func<Color> color = null)
    {
        Value = value; Unit = unit; Sub = sub; ValueColor = color ?? (() => Theme.Text);
        Invalidate();
    }

    public override Size GetPreferredSize(Size proposed) => new(S(150), S(104));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var p = Theme.Round(r, Sf(8)))
        {
            using var b = new SolidBrush(Theme.Surface);
            g.FillPath(b, p);
            using var pen = new Pen(Theme.Border);
            g.DrawPath(pen, p);
        }
        int pad = S(16);
        TextRenderer.DrawText(g, Glyph, Theme.Icon(10, DeviceDpi), new Rectangle(pad, S(14), S(18), S(18)), Theme.TextMuted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, Title, Theme.Font(9.5f, DeviceDpi), new Rectangle(pad + S(24), S(14), Width - pad * 2 - S(24), S(18)), Theme.TextMuted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

        var vf = Theme.Semibold(20, DeviceDpi);
        var vc = Dim ? Theme.TextFaint : ValueColor();
        var vs = TextRenderer.MeasureText(g, Value, vf, Size.Empty, TextFormatFlags.NoPadding);
        int vy = S(38);
        TextRenderer.DrawText(g, Value, vf, new Point(pad, vy), vc, TextFormatFlags.NoPadding);
        if (!string.IsNullOrEmpty(Unit))
        {
            var uf = Theme.Font(10, DeviceDpi);
            var us = TextRenderer.MeasureText(g, Unit, uf, Size.Empty, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, Unit, uf, new Point(pad + vs.Width + S(4), vy + vs.Height - us.Height - S(3)), Theme.TextMuted, TextFormatFlags.NoPadding);
        }
        TextRenderer.DrawText(g, Sub, Theme.Font(9, DeviceDpi), new Rectangle(pad, Height - S(28), Width - pad * 2, S(18)), Theme.TextFaint,
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
    }
}

public enum SceneState { NoDevice, Waiting, Ready, Connecting, Live, Problem }

/// <summary>Hình minh hoạ: màn hình PC nối cáp USB tới máy tính bảng; đổi màu theo trạng thái.</summary>
public class Illustration : UiControl
{
    SceneState _state = SceneState.NoDevice;
    public bool Portrait;
    float _phase;
    readonly System.Windows.Forms.Timer _t = new() { Interval = 40 };

    public Illustration()
    {
        TabStop = false;
        _t.Tick += (_, _) => { _phase = (_phase + 0.04f) % 1f; Invalidate(); };
    }

    public SceneState State
    {
        get => _state;
        set { _state = value; _t.Enabled = value is SceneState.Connecting or SceneState.Live; Invalidate(); }
    }

    public override Size GetPreferredSize(Size proposed) => new(S(232), S(156));
    protected override void Dispose(bool disposing) { if (disposing) _t.Dispose(); base.Dispose(disposing); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        float s = Math.Min(Width / 232f, Height / 156f);
        g.TranslateTransform((Width - 232 * s) / 2, (Height - 156 * s) / 2);
        g.ScaleTransform(s, s);

        // nền mềm
        using (var bg = new SolidBrush(Theme.Mix(Theme.Surface, Theme.AccentSoft, .75f)))
        using (var p = Theme.Round(new RectangleF(0, 0, 232, 156), 14)) g.FillPath(bg, p);

        bool live = _state == SceneState.Live, connecting = _state == SceneState.Connecting;
        bool hasDevice = _state is not SceneState.NoDevice;
        var frame = Theme.Dark ? Color.FromArgb(0xD8, 0xDE, 0xE8) : Color.FromArgb(0x33, 0x3D, 0x4F);
        var screenOff = Theme.Dark ? Color.FromArgb(0x3A, 0x3F, 0x4A) : Color.FromArgb(0xDD, 0xE3, 0xEC);

        // ---- màn hình PC ----
        var mon = new RectangleF(20, 26, 112, 72);
        using (var p = Theme.Round(mon, 6)) using (var b = new SolidBrush(frame)) g.FillPath(b, p);
        var monScr = RectangleF.Inflate(mon, -5, -5);
        using (var p = Theme.Round(monScr, 3))
        using (var b = new LinearGradientBrush(monScr, Theme.Accent, Theme.Cyan, 35f)) g.FillPath(b, p);
        // vài "cửa sổ" trên màn hình PC
        using (var w = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
        {
            g.FillRectangle(w, monScr.X + 8, monScr.Y + 8, 40, 26);
            g.FillRectangle(w, monScr.X + 54, monScr.Y + 18, 38, 30);
        }
        using (var b = new SolidBrush(frame))
        {
            g.FillRectangle(b, mon.X + mon.Width / 2 - 6, mon.Bottom, 12, 12);
            using var p = Theme.Round(new RectangleF(mon.X + mon.Width / 2 - 26, mon.Bottom + 11, 52, 6), 3);
            g.FillPath(b, p);
        }

        // ---- máy tính bảng ----
        RectangleF tab = Portrait ? new RectangleF(160, 30, 56, 86) : new RectangleF(140, 52, 82, 58);
        var cableEnd = new PointF(tab.X + tab.Width / 2, tab.Bottom);
        var cableStart = new PointF(mon.X + mon.Width / 2 + 14, mon.Bottom + 16);

        // cáp USB
        using (var path = new GraphicsPath())
        {
            path.AddBezier(cableStart, new PointF(cableStart.X, 150), new PointF(cableEnd.X, 152), cableEnd);
            var cableColor = live || connecting ? Theme.Accent : hasDevice ? Theme.TextMuted : Theme.TextFaint;
            using var pen = new Pen(cableColor, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            if (!hasDevice) pen.DashPattern = new[] { 2f, 2.2f };
            g.DrawPath(pen, path);
            if (connecting || live)
            {
                // các "gói dữ liệu" chạy dọc theo cáp
                using var flat = (GraphicsPath)path.Clone();
                flat.Flatten();
                var pts = flat.PathPoints;
                using var dot = new SolidBrush(live ? Color.White : Theme.Cyan);
                for (int k = 0; k < 3; k++)
                {
                    float t = (_phase + k / 3f) % 1f;
                    var pt = pts[(int)(t * (pts.Length - 1))];
                    g.FillEllipse(dot, pt.X - 2.2f, pt.Y - 2.2f, 4.4f, 4.4f);
                }
            }
        }

        if (!hasDevice)
        {
            using var pen = new Pen(Theme.TextFaint, 2f) { DashPattern = new[] { 3f, 2.5f } };
            using var p = Theme.Round(tab, 7);
            g.DrawPath(pen, p);
            using var tb = new SolidBrush(Theme.TextFaint);
            g.DrawString("?", Theme.Semibold(14, 96), tb, tab, Centered);
            return;
        }
        var tabFrame = Theme.Dark ? Color.FromArgb(0x10, 0x12, 0x16) : Color.FromArgb(0x1F, 0x29, 0x3A);
        using (var p = Theme.Round(tab, 7)) using (var b = new SolidBrush(tabFrame)) g.FillPath(b, p);
        if (Theme.Dark) using (var p = Theme.Round(tab, 7)) using (var pen = new Pen(Theme.BorderStrong)) g.DrawPath(pen, p);
        var tabScr = RectangleF.Inflate(tab, -4.5f, -4.5f);
        using (var p = Theme.Round(tabScr, 3.5f))
        {
            if (live)
            {
                using var b = new LinearGradientBrush(tabScr, Theme.Cyan, Theme.Accent, 35f);
                g.FillPath(b, p);
                using var w = new SolidBrush(Color.FromArgb(150, 255, 255, 255));
                g.FillRectangle(w, tabScr.X + 7, tabScr.Y + 7, tabScr.Width * 0.5f, tabScr.Height * 0.38f);
            }
            else
            {
                using var b = new SolidBrush(screenOff);
                g.FillPath(b, p);
            }
        }

        // huy hiệu trạng thái ở góc máy tính bảng
        if (_state is SceneState.Live or SceneState.Ready or SceneState.Problem or SceneState.Waiting)
        {
            var c = _state switch
            {
                SceneState.Live => Theme.Success,
                SceneState.Ready => Theme.Accent,
                _ => Theme.Warning,
            };
            string glyph = _state switch { SceneState.Live or SceneState.Ready => Glyphs.Check, _ => "!" };
            var badge = new RectangleF(tab.Right - 12, tab.Y - 10, 22, 22);
            using (var b = new SolidBrush(Theme.Surface)) g.FillEllipse(b, RectangleF.Inflate(badge, 2.5f, 2.5f));
            using (var b = new SolidBrush(c)) g.FillEllipse(b, badge);
            var font = glyph == "!" ? Theme.Semibold(10, 96) : Theme.Icon(8, 96);
            using var wb = new SolidBrush(Color.White);
            g.DrawString(glyph, font, wb, new RectangleF(badge.X, badge.Y + (glyph == "!" ? 0 : 0.5f), badge.Width, badge.Height), Centered);
        }
    }

    static readonly StringFormat Centered = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
}

/// <summary>Thanh mức âm (dBFS, -60..0) – xanh, vàng khi gần đỉnh, đỏ khi chạm đỉnh.</summary>
public class LevelMeter : UiControl
{
    double _level = -120, _shown = -120;
    public bool Dim;
    readonly System.Windows.Forms.Timer _t = new() { Interval = 33 };

    public LevelMeter()
    {
        TabStop = false;
        AccessibleRole = AccessibleRole.ProgressBar;
        AccessibleName = "Mức âm micro";
        _t.Tick += (_, _) =>
        {
            // lên nhanh, xuống chậm như đồng hồ VU
            double target = Dim ? -120 : _level;
            _shown = target > _shown ? target : Math.Max(target, _shown - 1.2);
            Invalidate();
            if (Math.Abs(_shown - target) < 0.01) _t.Stop();
        };
    }

    public double Level
    {
        get => _level;
        set { _level = value; if (IsHandleCreated) _t.Start(); }
    }

    public override Size GetPreferredSize(Size proposed) => new(S(200), S(8));

    protected override void Dispose(bool disposing)
    {
        if (disposing) _t.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        var r = new RectangleF(0, 0, Width - 1, Height - 1);
        using (var track = Theme.Round(r, r.Height / 2))
        using (var b = new SolidBrush(Theme.SurfaceAlt))
            g.FillPath(b, track);
        double f = Math.Clamp((_shown + 60) / 60.0, 0, 1);
        if (f <= 0.005) return;
        var fr = new RectangleF(0, 0, (float)(r.Width * f), r.Height);
        if (fr.Width < r.Height) fr.Width = r.Height;
        Color c = _shown > -3 ? Theme.Danger : _shown > -12 ? Theme.Warning : Theme.Success;
        using var p = Theme.Round(fr, r.Height / 2);
        using var fb = new SolidBrush(Dim ? Theme.TextFaint : c);
        g.FillPath(fb, p);
    }
}
