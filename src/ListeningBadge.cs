using System.Drawing.Drawing2D;
using System.Text.Json;

namespace Lightning;

public enum MicState { Starting, Listening, Paused, Unavailable }

/// <summary>
/// Native layered-window fallback pill with Echo's 7-puff organic breathing cloud orb
/// adapted to Feather's sky-blue / muted-slate / lightning-gold palette (zero slow frames).
/// </summary>
internal sealed class ListeningBadge : IDisposable
{
    internal const int Size = 164;
    const int Center = Size / 2;
    const int PillW = 156, PillH = 42, PillTop = 17;
    const int EdgeN = 72;

    internal sealed record Timing(int Attack, int Release, int Breath, int FastBreath,
        int Pulse, int Ring, int Caption);

    static T Read<T>(string name)
    {
        try
        {
            using var file = typeof(ListeningBadge).Assembly.GetManifestResourceStream($"Lightning.reference.{name}.json");
            if (file == null) return default;
            return JsonSerializer.Deserialize<T>(file);
        }
        catch { return default; }
    }

    // Fallback values match reference/motion.json shipped as an embedded resource.
    internal static readonly Timing Motion = NormalizeTiming(Read<Timing>("motion"));

    static Timing NormalizeTiming(Timing value)
    {
        var fallback = new Timing(65, 200, 4400, 1700, 180, 530, 2400);
        if (value == null) return fallback;
        return new Timing(
            value.Attack > 0 ? value.Attack : fallback.Attack,
            value.Release > 0 ? value.Release : fallback.Release,
            value.Breath > 0 ? value.Breath : fallback.Breath,
            value.FastBreath > 0 ? value.FastBreath : fallback.FastBreath,
            value.Pulse > 0 ? value.Pulse : fallback.Pulse,
            value.Ring > 0 ? value.Ring : fallback.Ring,
            value.Caption > 0 ? value.Caption : fallback.Caption);
    }
    static readonly float PillY = PillTop + PillH / 2f;
    static readonly float ButtonX = Center + PillW / 2f - 18f;

    // 7-puff cloud geometry (MIT Echo bar.rs:294-334)
    static readonly (float Px, float Py, float R)[] Puffs = BuildPuffs();
    static readonly float[] ThCos = BuildCos();
    static readonly float[] ThSin = BuildSin();

    readonly float[] bestBuf = new float[EdgeN];
    readonly float[] smoothBuf = new float[EdgeN];
    readonly PointF[] cloudPts = new PointF[EdgeN];
    readonly PointF[] playPts = new PointF[3];
    readonly Color[] surroundColors = new Color[1];

    readonly Font font = new("Segoe UI Semibold", 12f, GraphicsUnit.Pixel);
    readonly SolidBrush ink = new(Color.FromArgb(241, 245, 249));
    readonly SolidBrush goldInk = new(Color.FromArgb(255, 249, 232));
    readonly Pen cloudRim = new(Color.FromArgb(95, 255, 255, 255), 1.1f);
    readonly SolidBrush cloudGloss = new(Color.FromArgb(145, 255, 255, 255));
    readonly StringFormat leftFmt = new(StringFormat.GenericDefault)
    {
        Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center,
        Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap
    };

    static (float Px, float Py, float R)[] BuildPuffs()
    {
        (float ang, float dist, float r)[] raw =
        {
            (0f, 0f, 0.60f),
            (-100f, 0.40f, 0.46f),
            (-38f, 0.44f, 0.42f),
            (22f, 0.43f, 0.45f),
            (84f, 0.42f, 0.44f),
            (146f, 0.45f, 0.40f),
            (205f, 0.43f, 0.46f),
        };
        var res = new (float, float, float)[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            float rad = raw[i].ang * MathF.PI / 180f;
            res[i] = (raw[i].dist * MathF.Cos(rad), raw[i].dist * MathF.Sin(rad), raw[i].r);
        }
        return res;
    }

    static float[] BuildCos()
    {
        var arr = new float[EdgeN];
        for (int i = 0; i < EdgeN; i++) arr[i] = MathF.Cos(-MathF.PI + i * MathF.Tau / EdgeN);
        return arr;
    }

    static float[] BuildSin()
    {
        var arr = new float[EdgeN];
        for (int i = 0; i < EdgeN; i++) arr[i] = MathF.Sin(-MathF.PI + i * MathF.Tau / EdgeN);
        return arr;
    }

    internal static bool OnButton(float x, float y) =>
        Math.Abs(x - ButtonX) <= 15 && Math.Abs(y - PillY) <= 15;

    internal void Draw(Graphics g, float scale, string label, bool resume, bool fast,
        float phase, float level, float pulse, bool hover, bool pressed)
    {
        if (!float.IsFinite(scale) || scale <= 0f) scale = 1f;
        if (!float.IsFinite(level)) level = 0f;
        if (!float.IsFinite(phase)) phase = 0f;
        if (!float.IsFinite(pulse)) pulse = 0f;
        label ??= "";
        var saved = g.Save();
        try
        {
            g.ScaleTransform(scale, scale);
            Color accent = fast ? Color.FromArgb(255, 222, 122) : resume ? Color.FromArgb(152, 187, 212) : Color.FromArgb(99, 212, 250);
            float px = Center - PillW / 2f;
            var rect = new RectangleF(px, PillTop, PillW, PillH);
            using (var path = RoundedRect(rect, PillH / 2f))
            using (var bg = new LinearGradientBrush(rect,
                fast ? Color.FromArgb(250, 138, 98, 22) : Color.FromArgb(245, 56, 57, 62),
                fast ? Color.FromArgb(252, 66, 44, 8) : Color.FromArgb(248, 40, 41, 45),
                LinearGradientMode.Vertical))
            using (var rim = new Pen(Color.FromArgb(fast ? 215 : 28, fast ? accent.R : 255, fast ? accent.G : 255, fast ? accent.B : 255), fast ? 1.5f : 1f))
            {
                g.FillPath(bg, path);
                g.DrawPath(rim, path);
            }

            // Left 7-puff breathing cloud orb
            float orbX = px + 21f;
            float vl = MathF.Sqrt(Math.Clamp(level, 0f, 1f));
            float amp = resume ? 0f : (0.045f + 0.08f * vl);
            float radius = 12.5f * (1f + (resume ? 0f : 0.02f * MathF.Sin(phase) + 0.14f * vl + 0.05f * pulse));
            DrawCloudOrb(g, orbX, PillY, radius, phase, amp, fast, resume);

            // Status text
            g.DrawString(label, font, fast ? goldInk : ink, new RectangleF(px + 41f, PillTop, PillW - 76f, PillH), leftFmt);

            // Stop / Resume micro button
            float r = 11f + (pressed ? -0.8f : hover ? 0.6f : 0f);
            using var btnFill = new SolidBrush(fast
                ? (hover ? Color.FromArgb(255, 244, 196) : Color.FromArgb(250, 214, 114))
                : (hover ? Color.White : Color.FromArgb(236, 236, 238)));
            g.FillEllipse(btnFill, ButtonX - r, PillY - r, 2 * r, 2 * r);
            using var iconBrush = new SolidBrush(fast ? Color.FromArgb(45, 27, 4) : Color.FromArgb(32, 32, 34));
            if (resume)
            {
                playPts[0] = new PointF(ButtonX - 2.5f, PillY - 4f);
                playPts[1] = new PointF(ButtonX + 4f, PillY);
                playPts[2] = new PointF(ButtonX - 2.5f, PillY + 4f);
                g.FillPolygon(iconBrush, playPts);
            }
            else
            {
                using var stop = RoundedRect(new RectangleF(ButtonX - 3.2f, PillY - 3.2f, 6.4f, 6.4f), 1.4f);
                g.FillPath(iconBrush, stop);
            }
        }
        finally
        {
            g.Restore(saved);
        }
    }

    void DrawCloudOrb(Graphics g, float cx, float cy, float r, float phase, float amp, bool fast, bool resume)
    {
        Array.Clear(bestBuf, 0, EdgeN);
        for (int j = 0; j < Puffs.Length; j++)
        {
            var (px, py, r0) = Puffs[j];
            float pr = amp > 0.0005f ? r0 * (1f + amp * MathF.Sin(phase + j * 1.7f)) : r0;
            float p2mr2 = px * px + py * py - pr * pr;
            for (int i = 0; i < EdgeN; i++)
            {
                float bd = px * ThCos[i] + py * ThSin[i];
                float disc = bd * bd - p2mr2;
                if (disc >= 0f)
                {
                    float d = bd + MathF.Sqrt(disc);
                    if (d > bestBuf[i]) bestBuf[i] = d;
                }
            }
        }
        float maxE = 0.001f;
        for (int i = 0; i < EdgeN; i++)
        {
            float sum = 0f;
            for (int k = -2; k <= 2; k++) sum += bestBuf[(i + EdgeN + k) % EdgeN];
            float avg = sum * 0.2f;
            float v = MathF.Max(bestBuf[i] * 0.6f + avg * 0.4f, avg);
            smoothBuf[i] = v;
            if (v > maxE) maxE = v;
        }
        float scale = (r * 0.98f) / maxE;
        for (int i = 0; i < EdgeN; i++)
        {
            float e = smoothBuf[i] * scale;
            cloudPts[i] = new PointF(cx + ThCos[i] * e, cy + ThSin[i] * e);
        }
        using var path = new GraphicsPath();
        path.AddClosedCurve(cloudPts, 0.2f);
        surroundColors[0] = fast ? Color.FromArgb(255, 232, 154, 54) : resume ? Color.FromArgb(210, 126, 152, 184) : Color.FromArgb(255, 71, 136, 247);
        using var fill = new PathGradientBrush(path)
        {
            CenterPoint = new PointF(cx - r * 0.28f, cy - r * 0.34f),
            CenterColor = fast ? Color.FromArgb(255, 255, 245, 210) : resume ? Color.FromArgb(230, 215, 226, 238) : Color.FromArgb(255, 220, 248, 255),
            SurroundColors = surroundColors
        };
        g.FillPath(fill, path);
        g.DrawPath(cloudRim, path);
        g.FillEllipse(cloudGloss, cx - r * 0.42f, cy - r * 0.56f, r * 0.58f, r * 0.28f);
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

    bool disposed;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        font.Dispose();
        ink.Dispose();
        goldInk.Dispose();
        cloudRim.Dispose();
        cloudGloss.Dispose();
        leftFmt.Dispose();
    }
}
