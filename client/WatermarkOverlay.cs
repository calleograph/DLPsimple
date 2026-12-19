using System.Drawing.Drawing2D;
using System.Runtime.Versioning;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class WatermarkOverlay : Form
{
    private static readonly Color Key = Color.FromArgb(1, 2, 3);
    private string watermark = "";
    private int opacity = 96;
    private int fontSize = 24;
    private int angle = 30;

    public WatermarkOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Bounds = SystemInformation.VirtualScreen;
        BackColor = Key;
        TransparencyKey = Key;
        Opacity = 0.72;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x00000020 | 0x00000080 | 0x08000000;
            return parameters;
        }
    }

    public void Configure(string text, int opacityValue, int fontSizeValue, int angleValue)
    {
        watermark = text;
        opacity = Math.Clamp(opacityValue, 0, 255);
        fontSize = Math.Clamp(fontSizeValue, 10, 80);
        angle = Math.Clamp(angleValue, 0, 90);
        var screen = SystemInformation.VirtualScreen;
        if (Bounds != screen)
            Bounds = screen;
        Invalidate();
    }

    public void SetActive(bool active)
    {
        if (active)
        {
            if (!Visible)
                Show();
            Invalidate();
        }
        else if (Visible)
        {
            Hide();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (watermark.Length == 0)
            return;
        var shade = Math.Clamp(255 - opacity, 80, 200);
        using var brush = new SolidBrush(Color.FromArgb(shade, shade, shade));
        using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        var size = e.Graphics.MeasureString(watermark, font);
        var stepX = Math.Max(260f, size.Width + 120f);
        var stepY = Math.Max(120f, size.Height * 3.5f);
        var state = e.Graphics.Save();
        try
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            e.Graphics.TranslateTransform(Width / 2f, Height / 2f);
            e.Graphics.RotateTransform(angle);
            for (var y = -(float)Height; y < Height; y += stepY)
                for (var x = -(float)Width; x < Width; x += stepX)
                    e.Graphics.DrawString(watermark, font, brush, x, y);
        }
        finally
        {
            e.Graphics.Restore(state);
        }
    }
}
