using System.Drawing.Drawing2D;

namespace Lightning;

// These surfaces never take input and only exist while there is something to show.
internal sealed class HudEffects(Overlay owner) : IDisposable
{
    readonly List<LayerWindow> corners = new();
    LayerWindow caption, ring;
    long captionUntil, ringAt;
    byte lastAlpha;

    public void Caption(string text, int duration, bool error)
    {
        if (string.IsNullOrWhiteSpace(text)) { ClearCaption(); return; }
        string line = text.ReplaceLineEndings(" ").Trim();
        if (line.Length > 160) line = line[..160];
        float scale = owner.DeviceDpi / 96f;
        using var font = new Font("Segoe UI", 13 * scale, GraphicsUnit.Pixel);
        int width = Math.Min((int)(420 * scale),
            TextRenderer.MeasureText(line, font).Width + (int)(24 * scale));
        int height = (int)(32 * scale);
        var bounds = new Rectangle(owner.Left + (owner.Width - width) / 2, owner.Top - height,
            width, height);
        caption ??= new LayerWindow();
        caption.Present(bounds, g =>
        {
            using var background = new SolidBrush(Color.FromArgb(238, 35, 35, 38));
            g.FillRoundedRectangle(background, new Rectangle(0, 0, width, height), new Size(height / 2, height / 2));
            using var format = new StringFormat { Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(line, font, error ? Brushes.LightSalmon : Brushes.White,
                new RectangleF(10 * scale, 0, width - 20 * scale, height), format);
        });
        if (!caption.Visible) caption.Show(owner);
        captionUntil = Environment.TickCount64 + duration;
    }

    public void ClearCaption()
    {
        caption?.Dispose();
        caption = null;
    }

    public void Mark(Point position)
    {
        ring?.Dispose();
        ring = new LayerWindow();
        ringAt = Environment.TickCount64;
        int half = owner.DeviceDpi / 2;
        ring.Bounds = new Rectangle(position.X - half, position.Y - half, half * 2, half * 2);
    }

    public void Update(long now, bool fast, bool active, float pulse, float wave, bool motion)
    {
        if (caption != null && now >= captionUntil) ClearCaption();
        if (ring != null)
        {
            float t = (now - ringAt) / (float)ListeningBadge.Motion.Ring;
            if (t >= 1)
            {
                ring.Dispose();
                ring = null;
            }
            else
            {
                ring.Present(ring.Bounds, g =>
                {
                    float half = ring.Width / 2f;
                    float r = half * (motion ? 0.2f + 0.6f * t : 0.4f);
                    using var pen = new Pen(fast ? Color.Gold : Color.LightSkyBlue, half / 22);
                    g.DrawEllipse(pen, half - r, half - r, 2 * r, 2 * r);
                }, (byte)(220 * (1 - t)));
                if (!ring.Visible) ring.Show(owner);
            }
        }

        byte alpha = (byte)Math.Clamp((int)Math.Round(fast ? 72 + 16 * wave + 42 * pulse : active ? 18 : 14 * pulse), 0, 255);
        if (alpha == lastAlpha) return;
        lastAlpha = alpha;
        if (alpha == 0) ClearCorners();
        else if (corners.Count == 0) LightCorners(alpha);
        else foreach (var corner in corners) corner.SetAlpha(alpha);
    }

    void LightCorners(byte alpha)
    {
        var screen = Screen.FromControl(owner).Bounds;
        int side = Math.Min(owner.DeviceDpi * 3, Math.Min(screen.Width, screen.Height) / 3);
        foreach (bool right in new[] { false, true })
        foreach (bool bottom in new[] { false, true })
        {
            var corner = new LayerWindow();
            corners.Add(corner);
            var bounds = new Rectangle(right ? screen.Right - side : screen.Left,
                bottom ? screen.Bottom - side : screen.Top, side, side);
            corner.Present(bounds, g =>
            {
                int x = right ? side : 0, y = bottom ? side : 0;
                using var path = new GraphicsPath();
                path.AddEllipse(x - side, y - side, side * 2, side * 2);
                using var gradient = new PathGradientBrush(path)
                {
                    CenterColor = Color.FromArgb(255, 204, 82),
                    SurroundColors = new[] { Color.FromArgb(0, 255, 176, 42) },
                    Blend = new Blend { Positions = new[] { 0f, 0.45f, 0.8f, 1f },
                        Factors = new[] { 0f, 0.12f, 0.5f, 1f } }
                };
                g.FillPath(gradient, path);
            }, alpha);
            corner.Show(owner);
        }
    }

    void ClearCorners()
    {
        foreach (var corner in corners) corner.Dispose();
        corners.Clear();
        lastAlpha = 0;
    }

    public void Dispose()
    {
        ClearCaption();
        ClearCorners();
        ring?.Dispose();
        ring = null;
    }
}
