using System.Drawing;
using System.Drawing.Drawing2D;

namespace Lightning;

// Passive visual feedback surfaces (click ripples, whisper captions, smooth ambient corner glow).
// Never take input and stay invisible to screenshots.
internal sealed class HudEffects(Overlay owner) : IDisposable
{
    readonly List<LayerWindow> corners = new();
    LayerWindow caption, ring;
    long captionStart, captionUntil, ringAt;
    float currentCornerAlpha;
    bool cornersFast;
    bool captionError;
    string captionText = "";
    long lastUpdateAt, lastCornerUpdateAt;
    byte lastCornerAlpha;

    public bool HasActiveAnimation =>
        ring != null ||
        (caption != null && Environment.TickCount64 < captionUntil + 220) ||
        Math.Abs(currentCornerAlpha - lastTargetCornerAlpha) > 0.6f;

    float lastTargetCornerAlpha;

    public void Caption(string text, int duration, bool error)
    {
        if (owner.IsDisposed) return;
        if (string.IsNullOrWhiteSpace(text)) { ClearCaption(); return; }
        // Keep one clean surface: never echo duplicate answer text above the pill while the card shows it.
        if (!error && AnnotationBoard.I is { HasVisibleCard: true } board)
        {
            string trimmed = text.Trim();
            if (trimmed == board.CurrentText || (trimmed.Length > 20 && board.CurrentText.StartsWith(trimmed[..20], StringComparison.OrdinalIgnoreCase)))
                return;
        }
        string line = text.ReplaceLineEndings(" ").Trim();
        if (line.Length > 120)
        {
            int cut = 119;
            if (char.IsHighSurrogate(line[cut - 1])) cut--;
            line = line[..cut] + "…";
        }
        long now = Environment.TickCount64;
        if (line != captionText || error != captionError)
        {
            captionText = line;
            captionError = error;
            captionStart = now;
            var anchorWidget = owner.Widget;
            bool useWidget = anchorWidget != null && !anchorWidget.IsDisposed && anchorWidget.Visible;
            var screen = useWidget ? Screen.FromControl(anchorWidget).WorkingArea : Screen.FromControl(owner).WorkingArea;
            float scale = LayerWindow.DpiScaleAt(screen.Left + screen.Width / 2f, screen.Top + screen.Height / 2f);
            if (!float.IsFinite(scale) || scale <= 0f) scale = owner.DpiScale;
            if (!float.IsFinite(scale) || scale <= 0f) scale = 1f;
            using var font = new Font("Segoe UI", 12.5f * scale, GraphicsUnit.Pixel);
            int width = Math.Min((int)(390 * scale), TextRenderer.MeasureText(line, font).Width + (int)(26 * scale));
            int height = (int)(28 * scale);
            int ax = useWidget ? anchorWidget.Left + (anchorWidget.Width - width) / 2 : screen.Left + (screen.Width - width) / 2;
            ax = Math.Clamp(ax, screen.Left + 8, Math.Max(screen.Left + 8, screen.Right - width - 8));
            int ay;
            if (useWidget)
            {
                int above = anchorWidget.Top - height - 4;
                ay = above >= screen.Top + 4 ? above : anchorWidget.Bottom + 4;
            }
            else ay = screen.Top + 8;
            caption ??= new LayerWindow();
            caption.Present(new Rectangle(ax, ay, width, height), g =>
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                var rect = new Rectangle(0, 0, width, height);
                using var background = new SolidBrush(Color.FromArgb(218, 22, 23, 28));
                g.FillRoundedRectangle(background, rect, new Size(height / 2, height / 2));
                using var rim = new Pen(error ? Color.FromArgb(140, 255, 138, 138) : Color.FromArgb(30, 255, 255, 255), 1f);
                g.DrawRoundedRectangle(rim, new Rectangle(0, 0, width - 1, height - 1), new Size(height / 2, height / 2));
                using var format = new StringFormat
                {
                    Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap
                };
                using var brush = new SolidBrush(error ? Color.FromArgb(255, 178, 166) : Color.FromArgb(232, 236, 245));
                g.DrawString(line, font, brush, new RectangleF(10 * scale, 0, width - 20 * scale, height), format);
            }, 0);
            if (!caption.Visible) ShowOwned(caption, owner);
        }
        captionUntil = now + duration;
    }

    static void ShowOwned(LayerWindow window, Overlay owner)
    {
        if (window.Visible) return;
        if (owner != null && !owner.IsDisposed && !owner.Disposing && owner.Visible) window.Show(owner);
        else window.Show();
    }

    public void ClearCaption()
    {
        caption?.Dispose();
        caption = null;
        captionText = "";
        captionError = false;
    }

    public void Mark(Point position)
    {
        if (owner.IsDisposed) return;
        ring?.Dispose();
        ring = new LayerWindow();
        ringAt = Environment.TickCount64;
        float markDpi = LayerWindow.DpiScaleAt(position.X, position.Y);
        if (!float.IsFinite(markDpi) || markDpi <= 0f) markDpi = owner.DpiScale;
        if (!float.IsFinite(markDpi) || markDpi <= 0f) markDpi = 1f;
        int half = Math.Max(1, (int)Math.Round(markDpi * 44f));
        ring.Bounds = new Rectangle(position.X - half, position.Y - half, half * 2, half * 2);
    }

    public void Update(long now, bool fast, bool active, float pulse, float wave, bool motion)
    {
        if (owner.IsDisposed) return;
        if (!float.IsFinite(pulse)) pulse = 0f;
        if (!float.IsFinite(wave)) wave = 0f;
        float dt = lastUpdateAt > 0 ? Math.Clamp((now - lastUpdateAt) / 1000f, 0.008f, 0.08f) : 0.016f;
        lastUpdateAt = now;

        // Smooth fade-in and fade-out for the whisper caption pill.
        if (caption != null)
        {
            long fadeOutEnd = captionUntil + 220;
            if (now >= fadeOutEnd)
            {
                ClearCaption();
            }
            else if (now < captionStart + 140)
            {
                float t = Math.Clamp((now - captionStart) / 140f, 0f, 1f);
                caption.SetAlpha((byte)Math.Round(255f * (1f - (1f - t) * (1f - t))));
            }
            else if (now > captionUntil)
            {
                float t = Math.Clamp((now - captionUntil) / 220f, 0f, 1f);
                caption.SetAlpha((byte)Math.Round(255f * (1f - t * t)));
            }
            else caption.SetAlpha(255);
        }

        // Crisp double-ripple arrival ring at click/point targets.
        if (ring != null)
        {
            float t = (now - ringAt) / (float)Math.Max(360, ListeningBadge.Motion.Ring);
            if (t >= 1f)
            {
                ring.Dispose();
                ring = null;
            }
            else
            {
                float ease = 1f - MathF.Pow(1f - t, 3f);
                Color col = fast ? Color.FromArgb(255, 214, 102) : Color.FromArgb(99, 212, 250);
                ring.Present(ring.Bounds, g =>
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float half = ring.Width / 2f;
                    float r1 = half * (motion ? 0.16f + 0.72f * ease : 0.45f);
                    int a1 = (int)Math.Round(215f * (1f - t) * (1f - t));
                    if (a1 > 2)
                    {
                        using var p1 = new Pen(Color.FromArgb(a1, col), Math.Max(1.2f, half / 18f * (1.1f - 0.5f * ease)));
                        g.DrawEllipse(p1, half - r1, half - r1, 2f * r1, 2f * r1);
                    }
                    if (t > 0.18f)
                    {
                        float k = Math.Clamp((t - 0.18f) / 0.82f, 0f, 1f);
                        float e2 = 1f - MathF.Pow(1f - k, 3f);
                        float r2 = half * (0.12f + 0.48f * e2);
                        int a2 = (int)Math.Round(175f * (1f - k));
                        if (a2 > 2)
                        {
                            using var p2 = new Pen(Color.FromArgb(a2, Color.White), Math.Max(1f, half / 28f));
                            g.DrawEllipse(p2, half - r2, half - r2, 2f * r2, 2f * r2);
                        }
                    }
                }, 255);
                if (!ring.Visible) ShowOwned(ring, owner);
            }
        }

        // Smooth ambient screen-corner aura: whisper-soft cyan when working, warm molten gold in Ultrafast mode.
        float targetAlpha = fast
            ? Math.Clamp(68f + 16f * wave + 38f * pulse, 0f, 128f)
            : active
                ? Math.Clamp(22f + 8f * wave + 16f * pulse, 0f, 52f)
                : Math.Clamp(12f * pulse, 0f, 24f);
        lastTargetCornerAlpha = targetAlpha;

        if (corners.Count > 0 && cornersFast != fast)
        {
            ClearCorners();
        }
        if (!float.IsFinite(currentCornerAlpha)) currentCornerAlpha = 0f;
        float lerp = 1f - MathF.Exp(-dt * (targetAlpha > currentCornerAlpha ? 9f : 5.5f));
        currentCornerAlpha += (targetAlpha - currentCornerAlpha) * lerp;
        if (!float.IsFinite(currentCornerAlpha) || Math.Abs(currentCornerAlpha - targetAlpha) < 0.5f) currentCornerAlpha = targetAlpha;
        byte alpha = (byte)Math.Clamp((int)Math.Round(currentCornerAlpha), 0, 255);

        if (alpha == 0)
        {
            if (corners.Count > 0) ClearCorners();
        }
        else if (corners.Count == 0)
        {
            cornersFast = fast;
            LightCorners(alpha, fast);
            lastCornerUpdateAt = now;
            lastCornerAlpha = alpha;
        }
        else if (now - lastCornerUpdateAt >= 30 || Math.Abs(alpha - lastCornerAlpha) >= 4)
        {
            lastCornerUpdateAt = now;
            lastCornerAlpha = alpha;
            foreach (var corner in corners) corner.SetAlpha(alpha);
        }
    }

    void LightCorners(byte alpha, bool fast)
    {
        var anchorWidget = owner.Widget;
        var screen = (anchorWidget != null && !anchorWidget.IsDisposed && anchorWidget.Visible
            ? Screen.FromControl(anchorWidget)
            : Screen.FromControl(owner)).Bounds;
        float cornerDpi = LayerWindow.DpiScaleAt(screen.Left + screen.Width / 2f, screen.Top + screen.Height / 2f);
        if (!float.IsFinite(cornerDpi) || cornerDpi <= 0f) cornerDpi = owner.DpiScale;
        if (!float.IsFinite(cornerDpi) || cornerDpi <= 0f) cornerDpi = 1f;
        int side = Math.Max(8, Math.Min((int)Math.Round(288 * cornerDpi), Math.Min(screen.Width, screen.Height) / 3));
        Color center = fast ? Color.FromArgb(255, 204, 82) : Color.FromArgb(99, 212, 250);
        Color surround = fast ? Color.FromArgb(0, 255, 176, 42) : Color.FromArgb(0, 71, 136, 247);
        try
        {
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
                        CenterColor = center,
                        SurroundColors = [surround],
                        Blend = new Blend { Positions = [0f, 0.45f, 0.8f, 1f], Factors = [0f, 0.12f, 0.5f, 1f] }
                    };
                    g.FillPath(gradient, path);
                }, alpha);
                ShowOwned(corner, owner);
            }
        }
        catch
        {
            ClearCorners();
            throw;
        }
    }

    void ClearCorners()
    {
        foreach (var corner in corners) corner.Dispose();
        corners.Clear();
        currentCornerAlpha = 0f;
        lastCornerAlpha = 0;
        lastCornerUpdateAt = 0;
    }

    public void Dispose()
    {
        ClearCaption();
        ClearCorners();
        ring?.Dispose();
        ring = null;
    }
}
