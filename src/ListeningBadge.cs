using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json;

namespace Lightning;

public enum MicState { Starting, Listening, Paused, Unavailable }

internal sealed class ListeningBadge : IDisposable
{
    internal const int Size = 100;
    const int Center = Size / 2;
    const int TextureSize = 60;

    sealed record Tokens(float CenterY, double Radius, double[][] Harmonics, string[] Blue,
        string[] Gold, int PillTop, int PillWidth, int PillHeight, string Surface, string Font,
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
    readonly Bitmap pearl = MakePearl(Spec.Blue);
    readonly Bitmap amber = MakePearl(Spec.Gold);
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

        // Move the shell independently so the pointer and stop target stay anchored.
        var state = g.Save();
        float wave = MathF.Sin(phase);
        float swell = 1 + 0.014f * wave + 0.065f * level + 0.05f * pulse;
        g.TranslateTransform(Center, Spec.CenterY);
        g.RotateTransform(4 * wave + 9 * level);
        g.ScaleTransform(swell, swell + 0.035f * level);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(fast ? amber : pearl, -TextureSize / 2, -TextureSize / 2, TextureSize, TextureSize);
        g.Restore(state);

        g.TranslateTransform(Center, Spec.CenterY);
        using var cursor = new GraphicsPath();
        cursor.AddBezier(-7.3f, -3.1f, -8.5f, -7, -5.7f, -9.4f, -2.1f, -8);
        cursor.AddLine(-2.1f, -8, 6.5f, -4.7f);
        cursor.AddBezier(6.5f, -4.7f, 10.3f, -3.2f, 10.1f, 1.4f, 6.4f, 2.4f);
        cursor.AddBezier(6.4f, 2.4f, 3, 3.1f, 3, 3.1f, 2.4f, 6.4f);
        cursor.AddBezier(2.4f, 6.4f, 1.7f, 10.5f, -3.3f, 10.8f, -4.6f, 6.7f);
        cursor.CloseFigure();
        using var core = new LinearGradientBrush(new PointF(-7, -8), new PointF(4, 9),
            fast ? Color.FromArgb(94, 63, 27) : Color.FromArgb(58, 71, 83),
            fast ? Color.FromArgb(66, 42, 19) : Color.FromArgb(41, 51, 65));
        g.FillPath(core, cursor);
    }

    // Fit the six scallops once at 4x, rather than scaling up a cutout of the screenshot.
    static Bitmap MakePearl(string[] palette)
    {
        var stops = palette.Select(ColorTranslator.FromHtml).ToArray();
        double[] heights = { -22, -12, 0, 9, 23 };
        const int density = 4;
        var texture = new Bitmap(TextureSize * density, TextureSize * density, PixelFormat.Format32bppPArgb);
        for (int j = 0; j < texture.Height; j++)
        {
            double y = (j + 0.5) / density - TextureSize / 2;
            int band = 0;
            while (band < stops.Length - 2 && y > heights[band + 1]) band++;
            double t = Math.Clamp((y - heights[band]) / (heights[band + 1] - heights[band]), 0, 1);
            var a = stops[band];
            var b = stops[band + 1];
            for (int i = 0; i < texture.Width; i++)
            {
                double x = (i + 0.5) / density - TextureSize / 2;
                double theta = 6 * Math.Atan2(y, x);
                double radius = Spec.Radius;
                for (int k = 0; k < Spec.Harmonics.Length; k++)
                {
                    var term = Spec.Harmonics[k];
                    radius += term[0] * Math.Cos((k + 1) * theta + term[1]);
                }
                double d = Math.Sqrt(x * x + y * y);
                double edge = radius - d;
                if (edge < -1) continue;
                double alpha = Math.Clamp(0.5 + edge * 0.66, 0, 1);
                double rim = Math.Clamp((d - 14) / 12, 0, 1);
                double light = 0.46 * rim * rim + 0.14 * Math.Clamp(1 - edge / 5, 0, 1);
                int Channel(int lo, int hi) => (int)Math.Round((lo + (hi - lo) * t) * (1 - light) + 255 * light);
                texture.SetPixel(i, j, Color.FromArgb((int)(255 * alpha),
                    Channel(a.R, b.R), Channel(a.G, b.G), Channel(a.B, b.B)));
            }
        }
        return texture;
    }

    public void Dispose()
    {
        pearl.Dispose();
        amber.Dispose();
        font.Dispose();
        surface.Dispose();
        button.Dispose();
        ink.Dispose();
        centered.Dispose();
    }
}
