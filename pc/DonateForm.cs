using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Windows.Forms;
using UsbDisplay.Ui;

namespace UsbDisplay;

/// <summary>Cửa sổ "Ủng hộ tác giả": lời cảm ơn + mã QR nhận tiền (nhúng sẵn trong exe).</summary>
public sealed class DonateForm : Form
{
    public const string Author = "Đặng Quang Hậu";
    public const string RepoUrl = "https://github.com/HauTyrant/UsbDisplay";

    public DonateForm()
    {
        Text = "Ủng hộ tác giả";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.None;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        BackColor = Theme.Bg;

        var page = new VStack { Pad = new Padding(28, 22, 28, 22), Gap = 10, Dock = DockStyle.Fill };
        var title = new TextBlock("Mời tác giả một ly cà phê ☕", 15, true);
        var body = new TextBlock("USB Display là phần mềm miễn phí, mã nguồn mở. Nếu app giúp ích cho bạn, " +
                                 "một chút ủng hộ sẽ giúp mình có thêm động lực cập nhật và sửa lỗi. Cảm ơn bạn rất nhiều!", 10)
        { Color = () => Theme.TextMuted };
        var qr = new QrImage();
        var hint = new TextBlock("Quét bằng app ngân hàng, MoMo hoặc ZaloPay", 9) { Color = () => Theme.TextFaint };
        var author = new TextBlock($"Tác giả: {Author}  ·  github.com/HauTyrant", 9.5f) { Color = () => Theme.TextMuted };

        var gh = new FlatButton("Trang GitHub", ButtonKind.Secondary, "");
        gh.Click += (_, _) => { try { Process.Start(new ProcessStartInfo(RepoUrl) { UseShellExecute = true }); } catch { } };
        var close = new FlatButton("Đóng", ButtonKind.Primary) { MinWidth = 96 };
        close.Click += (_, _) => Close();
        var row = new HStack { Gap = 10 };
        row.Spacer().Add(gh).Add(close);

        page.Add(title, body, qr, hint, author, row);
        page.GapBefore(qr, 16);
        page.GapBefore(row, 16);
        Controls.Add(page);
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ThemeTitleBar(this);
        float k = DeviceDpi / 96f;
        ClientSize = new Size((int)(420 * k), (int)(720 * k));
    }

    /// <summary>Ảnh QR (cắt bỏ phần nền trống phía trên), bo góc trên nền trắng.</summary>
    internal sealed class QrImage : UiControl
    {
        static Image _img;
        static readonly Rectangle Crop = new(112, 222, 544, 700);

        internal static Image Img
        {
            get
            {
                if (_img != null) return _img;
                try
                {
                    using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("donate-qr.jpg");
                    if (s != null) _img = Image.FromStream(s);
                }
                catch { }
                return _img;
            }
        }

        public QrImage() { TabStop = false; AccessibleName = $"Mã QR nhận tiền – {Author}"; }

        public override Size GetPreferredSize(Size proposed) => new(proposed.Width, S(390));

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Theme.HighQuality(g);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            int h = Height, w = (int)(h * Crop.Width / (double)Crop.Height);
            var r = new Rectangle((Width - w) / 2, 0, w, h);
            using var path = Theme.Round(new RectangleF(r.X, r.Y, r.Width - 1, r.Height - 1), Sf(12));
            using (var b = new SolidBrush(Color.White)) g.FillPath(b, path);
            if (Img != null)
            {
                g.SetClip(path);
                g.DrawImage(Img, r, Crop, GraphicsUnit.Pixel);
                g.ResetClip();
            }
            using var pen = new Pen(Theme.Border);
            g.DrawPath(pen, path);
        }
    }
}

/// <summary>Thẻ "Ủng hộ tác giả" ở thanh bên: lời mời + mã QR nhỏ; bấm để mở cửa sổ QR lớn.</summary>
public sealed class DonateCard : UiControl
{
    // ô vuông chứa riêng mã QR trong ảnh gốc 768×1024 (khung xanh)
    static readonly Rectangle QrCrop = new(182, 243, 404, 405);
    bool _hover, _down;

    public DonateCard()
    {
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.PushButton;
        AccessibleName = "Ủng hộ tác giả – mở mã QR";
        SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick, true);
    }

    public override Size GetPreferredSize(Size proposed) => new(proposed.Width, S(262));

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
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
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        var bg = _down ? Theme.Pressed : _hover ? Theme.Hover : Theme.Surface;
        using (var p = Theme.Round(r, Sf(10)))
        {
            using (var b = new SolidBrush(bg)) g.FillPath(b, p);
            using (var pen = new Pen(Focused && ShowFocusCues ? Theme.Accent : Theme.Border, Focused && ShowFocusCues ? Sf(1.5f) : 1)) g.DrawPath(pen, p);
        }

        int pad = S(14), y = S(12);
        // tiêu đề: trái tim + chữ
        var iconFont = Theme.Icon(11, DeviceDpi);
        var titleFont = Theme.Semibold(10, DeviceDpi);
        var th = TextRenderer.MeasureText("Ág", titleFont, Size.Empty, TextFormatFlags.NoPadding).Height;
        TextRenderer.DrawText(g, "", iconFont, new Rectangle(pad, y, S(18), th), Theme.Danger,
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, "Ủng hộ tác giả", titleFont, new Rectangle(pad + S(22), y, Width - pad * 2, th), Theme.Text,
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        y += th + S(4);
        var small = Theme.Font(8.5f, DeviceDpi);
        var textRect = new Rectangle(pad, y, Width - pad * 2, S(34));
        TextRenderer.DrawText(g, "App hữu ích? Mời mình một ly cà phê nhé ☕", small, textRect, Theme.TextMuted,
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        y += S(38);

        // mã QR nhỏ trên nền trắng
        int qs = Math.Min(Width - pad * 2, Height - y - S(36));
        var qr = new Rectangle((Width - qs) / 2, y, qs, qs);
        using (var p = Theme.Round(new RectangleF(qr.X, qr.Y, qr.Width, qr.Height), Sf(8)))
        {
            using (var b = new SolidBrush(Color.White)) g.FillPath(b, p);
            var img = DonateForm.QrImage.Img;
            if (img != null)
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.SetClip(p);
                g.DrawImage(img, qr, QrCrop, GraphicsUnit.Pixel);
                g.ResetClip();
            }
        }
        y = qr.Bottom + S(8);
        TextRenderer.DrawText(g, DonateForm.Author.ToUpperInvariant(), Theme.Semibold(8.5f, DeviceDpi),
            new Rectangle(0, y, Width, S(18)), Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }
}
