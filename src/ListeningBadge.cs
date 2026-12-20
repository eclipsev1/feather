using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json;

namespace Lightning;

public enum MicState { Starting, Listening, Paused, Unavailable }

internal sealed class ListeningBadge : IDisposable
{
    internal const int Size = 164;
    const int Center = Size / 2;
    const int PillW = 152, PillH = 40, PillTop = 18;
    const int OrbDrawSize = 28;

    internal sealed record Timing(int Attack, int Release, int Breath, int FastBreath,
        int Pulse, int Ring, int Caption);

    static T Read<T>(string name)
    {
        using var file = typeof(ListeningBadge).Assembly.GetManifestResourceStream($"Lightning.reference.{name}.json");
        return JsonSerializer.Deserialize<T>(file);
    }

    internal static readonly Timing Motion = Read<Timing>("motion");
    static readonly float PillY = PillTop + PillH / 2f;
    static readonly float ButtonX = Center + PillW / 2f - 18f;
    static readonly ImageAttributes AmberTint = BuildAmberTint();
    readonly Bitmap orbArt = LoadFeatherArt();
    readonly Font font = new("Segoe UI Semibold", 12f, GraphicsUnit.Pixel);
    readonly SolidBrush ink = new(Color.FromArgb(241, 245, 249));
    readonly StringFormat leftFmt = new(StringFormat.GenericDefault)
    {
        Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center,
        Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap
    };

    internal static bool OnButton(float x, float y) =>
        Math.Abs(x - ButtonX) <= 15 && Math.Abs(y - PillY) <= 15;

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
        Color accent = fast ? Color.FromArgb(251, 191, 36) : resume ? Color.FromArgb(100, 116, 139) : Color.FromArgb(45, 212, 191);
        float px = Center - PillW / 2f;
        var rect = new RectangleF(px, PillTop, PillW, PillH);
        using (var path = RoundedRect(rect, PillH / 2f))
        using (var bg = new LinearGradientBrush(rect, Color.FromArgb(242, 15, 23, 36), Color.FromArgb(246, 8, 12, 20), LinearGradientMode.Vertical))
        using (var rim = new Pen(Color.FromArgb(fast ? 130 : 88, accent.R, accent.G, accent.B), 1f))
        {
            g.FillPath(bg, path);
            g.DrawPath(rim, path);
        }

        // Left rotating Feather arc emblem
        var state = g.Save();
        float orbX = px + 6f + OrbDrawSize / 2f;
        float swell = 1 + 0.015f * MathF.Sin(phase) + 0.04f * level + 0.03f * pulse;
        g.TranslateTransform(orbX, PillY);
        g.RotateTransform(fast ? phase * 18f : phase * 4f);
        g.ScaleTransform(swell, swell);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var dest = new Rectangle(-OrbDrawSize / 2, -OrbDrawSize / 2, OrbDrawSize, OrbDrawSize);
        if (orbArt != null)
        {
            if (fast) g.DrawImage(orbArt, dest, 0, 0, orbArt.Width, orbArt.Height, GraphicsUnit.Pixel, AmberTint);
            else g.DrawImage(orbArt, dest);
        }
        else
        {
            using var ring = new Pen(accent, 2f);
            g.DrawEllipse(ring, -11, -11, 22, 22);
        }
        g.Restore(state);

        // Status text
        g.DrawString(label, font, ink, new RectangleF(px + 41f, PillTop, PillW - 74f, PillH), leftFmt);

        // Stop / Resume micro button
        float r = 11f + (pressed ? -0.8f : hover ? 0.6f : 0f);
        using var btnFill = new SolidBrush(Color.FromArgb(hover ? 42 : 20, 255, 255, 255));
        using var btnRim = new Pen(Color.FromArgb(resume ? 180 : 75, resume ? accent.R : 255, resume ? accent.G : 255, resume ? accent.B : 255), 1f);
        g.FillEllipse(btnFill, ButtonX - r, PillY - r, 2 * r, 2 * r);
        g.DrawEllipse(btnRim, ButtonX - r, PillY - r, 2 * r, 2 * r);
        if (resume)
        {
            using var playBrush = new SolidBrush(accent);
            g.FillPolygon(playBrush, new PointF[] { new(ButtonX - 2.5f, PillY - 4f), new(ButtonX + 4f, PillY), new(ButtonX - 2.5f, PillY + 4f) });
        }
        else
        {
            using var stopBrush = new SolidBrush(Color.FromArgb(241, 245, 249));
            using var stop = RoundedRect(new RectangleF(ButtonX - 3.2f, PillY - 3.2f, 6.4f, 6.4f), 1.4f);
            g.FillPath(stopBrush, stop);
        }
    }

    static GraphicsPath RoundedRect(RectangleF r, float rad)
    {
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void Dispose()
    {
        orbArt?.Dispose();
        font.Dispose();
        ink.Dispose();
        leftFmt.Dispose();
    }
}
