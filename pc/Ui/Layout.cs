using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace UsbDisplay.Ui;

/// <summary>Xếp các control con theo chiều dọc, mỗi con rộng bằng cột. Card = true: vẽ thẻ bo góc có viền.</summary>
public class VStack : Panel
{
    public int Gap = 12;
    public Padding Pad = Padding.Empty;     // logic px
    public bool Card;
    public Func<Color> CardColor = () => Theme.Surface;
    public Func<Color> CardBorder = () => Theme.Border;
    public Control Fill;                   // control chiếm phần chiều cao còn lại (nếu có)
    readonly Dictionary<Control, int> _gapBefore = new();

    public VStack()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    public VStack Add(params Control[] cs) { foreach (var c in cs) Controls.Add(c); return this; }

    /// <summary>Đặt khoảng cách riêng phía trên một control (logic px).</summary>
    public void GapBefore(Control c, int gap) => _gapBefore[c] = gap;

    public void ApplyTheme() { if (Card) BackColor = CardColor(); Invalidate(); }

    int S(int v) => UiExt.S(this, v);

    IEnumerable<Control> Visible() => Controls.Cast<Control>().Where(c => c.Visible);

    public override Size GetPreferredSize(Size proposed)
    {
        int w = proposed.Width > 0 ? proposed.Width : Width;
        int inner = Math.Max(1, w - S(Pad.Horizontal));
        int h = S(Pad.Vertical), n = 0;
        foreach (var c in Visible())
        {
            if (n++ > 0) h += S(_gapBefore.TryGetValue(c, out var gb) ? gb : Gap);
            h += c == Fill ? S(120) : c.GetPreferredSize(new Size(inner, 0)).Height;
        }
        return new Size(w, h);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        int x = S(Pad.Left), y = S(Pad.Top), inner = Math.Max(1, Width - S(Pad.Horizontal));
        var vis = Visible().ToList();
        int fixedH = 0;
        for (int i = 0; i < vis.Count; i++)
        {
            if (i > 0) fixedH += S(_gapBefore.TryGetValue(vis[i], out var gb) ? gb : Gap);
            if (vis[i] != Fill) fixedH += vis[i].GetPreferredSize(new Size(inner, 0)).Height;
        }
        int fillH = Math.Max(S(80), Height - S(Pad.Vertical) - fixedH);
        for (int i = 0; i < vis.Count; i++)
        {
            var c = vis[i];
            if (i > 0) y += S(_gapBefore.TryGetValue(c, out var gb) ? gb : Gap);
            int h = c == Fill ? fillH : c.GetPreferredSize(new Size(inner, 0)).Height;
            c.SetBounds(x, y, inner, h);
            y += h;
        }
    }

    protected override void OnControlAdded(ControlEventArgs e) { base.OnControlAdded(e); e.Control.VisibleChanged += ChildChanged; }
    void ChildChanged(object s, EventArgs e) { PerformLayout(); Parent?.PerformLayout(); }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (!Card) { e.Graphics.Clear(BackColor); return; }
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Bg);
        Theme.HighQuality(g);
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var p = Theme.Round(r, this.Sf(10));
        using var b = new SolidBrush(BackColor);
        g.FillPath(b, p);
        using var pen = new Pen(CardBorder());
        g.DrawPath(pen, p);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); PerformLayout(); Invalidate(); }
}

/// <summary>Xếp ngang: control có trọng số 0 lấy bề rộng ưa thích, các control có trọng số chia phần còn lại.</summary>
public class HStack : Panel
{
    public int Gap = 12;
    public bool AlignTop;
    readonly Dictionary<Control, float> _weights = new();

    public HStack()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    public HStack Add(Control c, float weight = 0) { _weights[c] = weight; Controls.Add(c); return this; }
    public HStack Spacer() => Add(new Control { TabStop = false, Height = 1 }, 1);

    int S(int v) => UiExt.S(this, v);
    IEnumerable<Control> Visible() => Controls.Cast<Control>().Where(c => c.Visible);

    int[] Widths(int total)
    {
        var vis = Visible().ToList();
        var w = new int[vis.Count];
        int used = S(Gap) * Math.Max(0, vis.Count - 1);
        float sum = 0;
        for (int i = 0; i < vis.Count; i++)
        {
            float wt = _weights.TryGetValue(vis[i], out var x) ? x : 0;
            if (wt <= 0) { w[i] = vis[i].GetPreferredSize(Size.Empty).Width; used += w[i]; }
            else sum += wt;
        }
        int rest = Math.Max(0, total - used);
        for (int i = 0; i < vis.Count; i++)
        {
            float wt = _weights.TryGetValue(vis[i], out var x) ? x : 0;
            if (wt > 0) w[i] = (int)(rest * wt / sum);
        }
        return w;
    }

    public override Size GetPreferredSize(Size proposed)
    {
        int total = proposed.Width > 0 ? proposed.Width : Width;
        var vis = Visible().ToList();
        var w = Widths(total);
        int h = 0;
        for (int i = 0; i < vis.Count; i++) h = Math.Max(h, vis[i].GetPreferredSize(new Size(w[i], 0)).Height);
        return new Size(total, h);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        var vis = Visible().ToList();
        var w = Widths(Width);
        int x = 0;
        var hs = vis.Select((c, i) => c.GetPreferredSize(new Size(w[i], 0)).Height).ToList();
        int rowH = Height;
        for (int i = 0; i < vis.Count; i++)
        {
            int h = vis[i] is VStack or StatTile ? rowH : Math.Min(hs[i], rowH);
            int y = AlignTop || vis[i] is VStack ? 0 : (rowH - h) / 2;
            vis[i].SetBounds(x, y, w[i], h);
            x += w[i] + S(Gap);
        }
    }

    protected override void OnControlAdded(ControlEventArgs e) { base.OnControlAdded(e); e.Control.VisibleChanged += (_, _) => { PerformLayout(); Parent?.PerformLayout(); }; }
    protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(BackColor);
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); PerformLayout(); }
}

/// <summary>Trang cuộn dọc, nội dung căn giữa với bề rộng tối đa.</summary>
public class ScrollPage : Panel
{
    public readonly VStack Content;
    public int MaxContentWidth = 940;

    public ScrollPage(VStack content)
    {
        Content = content;
        AutoScroll = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Controls.Add(content);
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.ThemeScrollbars(this); }

    protected override void OnLayout(LayoutEventArgs e)
    {
        int cw = ClientSize.Width;
        int w = Math.Min(cw, this.S(MaxContentWidth));
        int h = Content.GetPreferredSize(new Size(w, 0)).Height;
        // nếu nội dung cao hơn trang thì thanh cuộn chiếm chỗ -> tính lại theo bề rộng mới
        AutoScrollMinSize = new Size(0, h);
        Content.SetBounds((cw - w) / 2, AutoScrollPosition.Y, w, h);
        base.OnLayout(e);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); PerformLayout(); }
}

/// <summary>Một dòng cài đặt kiểu Windows 11: tiêu đề + mô tả bên trái, control bên phải.</summary>
public class SettingRow : Panel
{
    public readonly IconGlyph Icon;
    public readonly TextBlock Title, Desc;
    public readonly HStack Right = new() { Gap = 8 };
    public bool Divider = true;

    public SettingRow(string glyph, string title, string desc, params Control[] right)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Icon = new IconGlyph(glyph, 13) { Color = () => Theme.TextMuted, Box = 28 };
        Title = new TextBlock(title, 10.5f);
        Desc = new TextBlock(desc, 9) { Color = () => Theme.TextMuted };
        foreach (var c in right) { Right.Add(c); c.AccessibleName ??= title; }
        Controls.Add(Icon); Controls.Add(Title); Controls.Add(Desc); Controls.Add(Right);
    }

    int S(int v) => UiExt.S(this, v);

    (int leftW, int rightW, int iconW) Cols(int w)
    {
        int iconW = S(28) + S(14);
        int rightW = Right.GetPreferredSize(Size.Empty).Width;
        // tổng bề rộng ưa thích của các control bên phải
        rightW = Right.Controls.Cast<Control>().Where(c => c.Visible).Sum(c => c.GetPreferredSize(Size.Empty).Width)
                 + S(Right.Gap) * Math.Max(0, Right.Controls.Cast<Control>().Count(c => c.Visible) - 1);
        int leftW = Math.Max(S(120), w - S(36) - iconW - rightW - S(20));
        return (leftW, rightW, iconW);
    }

    public override Size GetPreferredSize(Size proposed)
    {
        int w = proposed.Width > 0 ? proposed.Width : Width;
        var (lw, _, _) = Cols(w);
        int th = Title.GetPreferredSize(new Size(lw, 0)).Height;
        int dh = string.IsNullOrEmpty(Desc.Text) ? 0 : Desc.GetPreferredSize(new Size(lw, 0)).Height + S(2);
        int rh = Right.GetPreferredSize(new Size(Cols(w).rightW, 0)).Height;
        return new Size(w, Math.Max(th + dh, rh) + S(30));
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        var (lw, rw, iw) = Cols(Width);
        int th = Title.GetPreferredSize(new Size(lw, 0)).Height;
        int dh = string.IsNullOrEmpty(Desc.Text) ? 0 : Desc.GetPreferredSize(new Size(lw, 0)).Height;
        int rh = Right.GetPreferredSize(new Size(rw, 0)).Height;
        int x = S(18);
        int textH = th + (dh > 0 ? dh + S(2) : 0);
        int ty = (Height - textH) / 2;
        Icon.SetBounds(x, (Height - S(28)) / 2, S(28), S(28));
        Title.SetBounds(x + iw, ty, lw, th);
        Desc.SetBounds(x + iw, ty + th + S(2), lw, dh);
        Right.SetBounds(Width - S(18) - rw, (Height - rh) / 2, rw, rh);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        if (Divider)
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, S(18), 0, Width - S(18), 0);
        }
    }

    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); PerformLayout(); }
}

/// <summary>Logo + tên app ở đầu thanh bên.</summary>
public class Brand : UiControl
{
    static Image _logo;
    static Image Logo
    {
        get
        {
            if (_logo != null) return _logo;
            try
            {
                using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png");
                if (s != null) _logo = Image.FromStream(s);
            }
            catch { }
            return _logo;
        }
    }

    public Brand() { TabStop = false; }
    public override Size GetPreferredSize(Size proposed) => new(proposed.Width, S(64));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.HighQuality(g);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        int sz = S(40), y = (Height - sz) / 2;
        if (Logo != null) g.DrawImage(Logo, new Rectangle(S(8), y, sz, sz));
        int tx = S(8) + sz + S(12);
        TextRenderer.DrawText(g, "USB Display", Theme.Semibold(13, DeviceDpi), new Point(tx, y - S(1)), Theme.Text, TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, "Màn hình phụ qua cáp USB", Theme.Font(8.5f, DeviceDpi), new Point(tx, y + S(24)), Theme.TextMuted, TextFormatFlags.NoPadding);
    }
}
