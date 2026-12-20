using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json;

namespace Lightning;

public enum MicState { Starting, Listening, Paused, Unavailable }

internal sealed class ListeningBadge : IDisposable
{
    internal const int Size = 100;
    const int Center = Size / 2;
    const int OrbDrawSize = 54;

    sealed record Tokens(float CenterY, int PillTop, int PillWidth, int PillHeight, string Surface, string Font,
        float TypeSize, int ControlOffset, int ControlSize, string Control, string Ink);
    internal sealed record Timing(int Attack, int Release, int Breath, int FastBreath,
        int Pulse, int Ring, int Caption);

    static T Read<T>(string name)
    {
        using var file = typeof(ListeningBadge).Assembly.GetManifestResourceStream($"Lightning.reference.{name}.json");
        return JsonSerializer.Deserialize<T>(file);
    }

    static readonly Tokens Spec = Read<Tokens>("tokens");
    internal static readonly Timing Motion = Read<Timing>("motion");
    static readonly float PillY = Spec.PillTop + Spec.PillHeight / 2f;
    static readonly float ButtonX = Center + Spec.ControlOffset;
    static readonly ImageAttributes AmberTint = BuildAmberTint();
    readonly Bitmap orbArt = LoadFeatherArt();
    readonly Font font = new(Spec.Font, Spec.TypeSize, GraphicsUnit.Pixel);
    readonly SolidBrush surface = new(ColorTranslator.FromHtml(Spec.Surface));
    readonly SolidBrush button = new(ColorTranslator.FromHtml(Spec.Control));
    readonly SolidBrush ink = new(ColorTranslator.FromHtml(Spec.Ink));
    readonly StringFormat centered = new(StringFormat.GenericTypographic)
    {
        Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
        FormatFlags = StringFormatFlags.NoWrap
    };

    // The 16 px icon gets a full 28 px target; don't steal input from the desktop outside the pill.
    internal static bool OnButton(float x, float y) =>
        Math.Abs(x - ButtonX) <= 14 && Math.Abs(y - PillY) <= 14;

    static Bitmap LoadFeatherArt()
    {
        try
        {
            string file = Path.Combine(AppContext.BaseDirectory, "ui", "assets", "App.png");
            return File.Exists(file) ? new Bitmap(file) : null;
        }
        catch { return null; }
    }

    static ImageAttributes BuildAmberTint()
    {
        var attrs = new ImageAttributes();
        var matrix = new ColorMatrix(new[]
        {
            new[] { 1.15f, 0.28f, 0.05f, 0f, 0f },
            new[] { 0.45f, 0.78f, 0.12f, 0f, 0f },
            new[] { 0.08f, 0.16f, 0.22f, 0f, 0f },
            new[] { 0f,    0f,    0f,    1f, 0f },
            new[] { 0.12f, 0.05f, 0f,    0f, 1f },
        });
        attrs.SetColorMatrix(matrix);
        return attrs;
    }

    internal void Draw(Graphics g, float scale, string label, bool resume, bool fast,
        float phase, float level, float pulse, bool hover, bool pressed)
    {
        g.ScaleTransform(scale, scale);
        float h = Spec.PillHeight, w = Spec.PillWidth;
        using (var path = new GraphicsPath())
        {
            path.AddArc(Center - w / 2, Spec.PillTop, h, h, 90, 180);
            path.AddArc(Center + w / 2 - h, Spec.PillTop, h, h, -90, 180);
            path.CloseFigure();
            g.FillPath(surface, path);
        }
        g.DrawString(label, font, Brushes.White, new PointF(Center - 9, PillY + 0.4f), centered);
        float r = Spec.ControlSize / 2f + (pressed ? -0.7f : hover ? 0.8f : 0);
        g.FillEllipse(hover ? Brushes.White : button, ButtonX - r, PillY - r, 2 * r, 2 * r);
        if (resume)
        {
            g.FillPolygon(ink, new PointF[] { new(ButtonX - 2, PillY - 3.6f),
                new(ButtonX + 3.6f, PillY), new(ButtonX - 2, PillY + 3.6f) });
        }
        else
        {
            using var stop = new GraphicsPath();
            stop.AddRoundedRectangle(new RectangleF(ButtonX - 3, PillY - 3, 6, 6), new SizeF(1.4f, 1.4f));
            g.FillPath(ink, stop);
        }

        // Render Feather's own orb art (never a scalloped cloud or pointer logo).
        var state = g.Save();
        float wave = MathF.Sin(phase);
        float swell = 1 + 0.014f * wave + 0.065f * level + 0.05f * pulse;
        g.TranslateTransform(Center, Spec.CenterY);
        g.RotateTransform(2.5f * wave + 6f * level);
        g.ScaleTransform(swell, swell + 0.025f * level);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        var dest = new Rectangle(-OrbDrawSize / 2, -OrbDrawSize / 2, OrbDrawSize, OrbDrawSize);
        if (orbArt != null)
        {
            if (fast) g.DrawImage(orbArt, dest, 0, 0, orbArt.Width, orbArt.Height, GraphicsUnit.Pixel, AmberTint);
            else g.DrawImage(orbArt, dest);
        }
        else
        {
            DrawFallbackFeather(g, fast);
        }
        g.Restore(state);
    }

    static void DrawFallbackFeather(Graphics g, bool fast)
    {
        float r = OrbDrawSize * 0.46f;
        using var bg = new LinearGradientBrush(new PointF(0, -r), new PointF(0, r),
            fast ? Color.FromArgb(255, 224, 130) : Color.FromArgb(121, 207, 255),
            fast ? Color.FromArgb(230, 145, 55) : Color.FromArgb(134, 150, 255));
        g.FillEllipse(bg, -r, -r, 2 * r, 2 * r);
        using var pen = new Pen(Color.FromArgb(230, 17, 35, 57), 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawBezier(pen, -9f, 11f, -3f, 2f, 3f, -5f, 10f, -11f);
        g.DrawBezier(pen, -5f, 4f, -1f, -6f, 5f, -10f, 10f, -11f);
        g.DrawBezier(pen, -5f, 4f, 4f, 3f, 8f, -3f, 10f, -11f);
    }

    public void Dispose()
    {
        orbArt?.Dispose();
        font.Dispose();
        surface.Dispose();
        button.Dispose();
        ink.Dispose();
        centered.Dispose();
    }
}
