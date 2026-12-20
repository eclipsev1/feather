using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Lightning;

/// <summary>
/// Click-through HUD response card and on-screen drawing layer.
/// Measures and pads text cleanly so multi-line replies never clip, and stays invisible to model captures.
/// </summary>
internal sealed class AnnotationBoard : IDisposable
{
    public static AnnotationBoard I { get; private set; }

    sealed class Stroke
    {
        public string Shape;
        public PointF[] Points;
        public Color Color;
        public float Width;
        public bool Marker;
    }

    readonly object gate = new();
    readonly List<Stroke> strokes = new();
    readonly Control marshal;
    LayerWindow window;
    string text = "";
    string lastResponse = "";
    float scale = 1f;
    float cardX, cardY;
    bool hasCard;
    bool disposed;
    long lastRenderAt;

    readonly System.Windows.Forms.Timer autoHide = new() { Interval = 9500 };

    static readonly Rectangle ScreenRect = new(
        Screen.PrimaryScreen.Bounds.Left, Screen.PrimaryScreen.Bounds.Top,
        Screen.PrimaryScreen.Bounds.Width, Screen.PrimaryScreen.Bounds.Height);

    internal static void Initialize()
    {
        if (I != null) return;
        I = new AnnotationBoard();
    }

    AnnotationBoard()
    {
        marshal = new Control();
        marshal.CreateControl();
        autoHide.Tick += (_, _) =>
        {
            autoHide.Stop();
            lock (gate)
            {
                text = "";
                lastResponse = "";
                hasCard = false;
            }
            Render();
        };
    }

    void Post(Action action)
    {
        if (disposed) return;
        try
        {
            if (marshal.IsHandleCreated && marshal.InvokeRequired) marshal.BeginInvoke(action);
            else action();
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    internal string CurrentText { get { lock (gate) return lastResponse; } }

    internal void ShowResponse(string value)
    {
        value = (value ?? "").ReplaceLineEndings("\n").Trim();
        if (value.Length == 0) return;
        Post(() =>
        {
            int holdMs;
            lock (gate)
            {
                if (value == lastResponse && hasCard) return;
                if (value.Length > 2200) value = value[..2199].TrimEnd() + "…";
                scale = 1f;
                cardX = -1; // auto-center under HUD bar
                cardY = -1;
                hasCard = true;
                text = value;
                lastResponse = value;
                cardColor = Color.FromArgb(241, 245, 249);
                cardBackground = true;
                holdMs = Math.Clamp(6500 + value.Length * 45, 8000, 22000);
            }
            autoHide.Stop();
            autoHide.Interval = holdMs;
            autoHide.Start();
            Render();
        });
    }

    internal void ShowText(string value, float x = -1, float y = -1, float size = 1f, string color = "white", bool background = true)
    {
        value = (value ?? "").Trim();
        if (value.Length == 0) return;
        Post(() =>
        {
            lock (gate)
            {
                if (value.Length > 2200) value = value[..2199].TrimEnd() + "…";
                text = value;
                lastResponse = value;
                hasCard = true;
                scale = Math.Clamp(size, 0.5f, 3f);
                cardX = x;
                cardY = y < 0 ? 78 : y;
                cardColor = ParseColor(color);
                cardBackground = background;
            }
            autoHide.Stop();
            Render();
        });
    }

    Color cardColor = Color.FromArgb(241, 245, 249);
    bool cardBackground = true;

    internal void RepositionIfAnchored()
    {
        Post(() =>
        {
            lock (gate)
            {
                if (!hasCard || cardX >= 0 || cardY >= 0) return;
            }
            Render();
        });
    }

    internal void ResizeLast(float factor)
    {
        Post(() =>
        {
            lock (gate)
            {
                if (!hasCard) return;
                scale = Math.Clamp(scale * factor, 0.55f, 2.6f);
            }
            Render();
        });
    }

    internal void MoveLast(float dx, float dy)
    {
        Post(() =>
        {
            lock (gate)
            {
                if (!hasCard) return;
                cardY += dy;
                cardX = cardX < 0 ? ScreenRect.Left + (ScreenRect.Width - 680 * scale) / 2 + dx : cardX + dx;
                cardY = Math.Clamp(cardY, 60, ScreenRect.Bottom - 80);
            }
            Render();
        });
    }

    internal void EraseLast()
    {
        Post(() =>
        {
            lock (gate) { text = ""; lastResponse = ""; hasCard = false; }
            Render();
        });
    }

    internal void ClearShapes()
    {
        Post(() => { lock (gate) strokes.Clear(); Render(); });
    }

    internal void Clear()
    {
        Post(() =>
        {
            lock (gate) { strokes.Clear(); text = ""; lastResponse = ""; hasCard = false; }
            Render();
        });
    }

    internal void DrawShape(string shape, string color = "teal", bool marker = false, float size = 1f)
    {
        shape = (shape ?? "").ToLowerInvariant();
        Post(() =>
        {
            PointF center;
            lock (gate)
            {
                var cursor = Actions.Cursor();
                if (cursor.X > 0 || cursor.Y > 0) center = new PointF(cursor.X, cursor.Y);
                else if (hasCard) center = new PointF(ScreenRect.Left + ScreenRect.Width / 2f, 260);
                else center = new PointF(ScreenRect.Left + ScreenRect.Width / 2f, ScreenRect.Top + ScreenRect.Height / 2f);
            }
            float s = Math.Clamp(size, 0.4f, 3f) * 90f;
            var pts = BuildShape(shape, center, s);
            if (pts == null) return;
            var stroke = new Stroke
            {
                Shape = shape, Points = pts, Color = ParseColor(color),
                Marker = marker, Width = marker ? 12f : 3.5f
            };
            lock (gate) { strokes.Add(stroke); if (strokes.Count > 60) strokes.RemoveAt(0); }
            Render();
        });
    }

    static PointF[] BuildShape(string shape, PointF c, float r)
    {
        switch (shape)
        {
            case "circle":
            case "ellipse":
                var circle = new List<PointF>();
                for (int i = 0; i <= 48; i++)
                {
                    double a = i * Math.PI * 2 / 48;
                    circle.Add(new PointF(c.X + (float)Math.Cos(a) * r * 1.5f, c.Y + (float)Math.Sin(a) * r));
                }
                return circle.ToArray();
            case "box":
            case "rectangle":
                return new[]
                {
                    new PointF(c.X - r * 1.6f, c.Y - r), new PointF(c.X + r * 1.6f, c.Y - r),
                    new PointF(c.X + r * 1.6f, c.Y + r), new PointF(c.X - r * 1.6f, c.Y + r),
                    new PointF(c.X - r * 1.6f, c.Y - r)
                };
            case "underline":
                return new[] { new PointF(c.X - r * 1.8f, c.Y + 22), new PointF(c.X + r * 1.8f, c.Y + 22) };
            case "arrow":
                var tip = new PointF(c.X + r * 1.5f, c.Y + r * 0.8f);
                return new[]
                {
                    new PointF(c.X - r * 1.4f, c.Y - r * 0.8f), tip,
                    new PointF(tip.X - r * 0.55f, tip.Y - r * 0.05f),
                    tip,
                    new PointF(tip.X - r * 0.1f, tip.Y - r * 0.6f)
                };
            case "check":
                return new[]
                {
                    new PointF(c.X - r, c.Y), new PointF(c.X - r * 0.25f, c.Y + r * 0.65f),
                    new PointF(c.X + r * 1.2f, c.Y - r * 0.8f)
                };
            case "cross":
                return new[]
                {
                    new PointF(c.X - r * 0.8f, c.Y - r * 0.8f), new PointF(c.X + r * 0.8f, c.Y + r * 0.8f),
                    new PointF(c.X + r * 0.8f, c.Y - r * 0.8f), new PointF(c.X - r * 0.8f, c.Y + r * 0.8f)
                };
            case "line":
                return new[] { new PointF(c.X - r * 1.4f, c.Y), new PointF(c.X + r * 1.4f, c.Y) };
            default:
                return null;
        }
    }

    static Color ParseColor(string name) => (name ?? "").Trim().ToLowerInvariant() switch
    {
        "black" or "ink" => Color.FromArgb(12, 16, 24),
        "gold" or "yellow" or "amber" => Color.FromArgb(251, 191, 36),
        "red" => Color.FromArgb(251, 113, 133),
        "green" => Color.FromArgb(74, 222, 128),
        "teal" or "cyan" => Color.FromArgb(45, 212, 191),
        "blue" => Color.FromArgb(56, 189, 248),
        "orange" => Color.FromArgb(251, 146, 60),
        "pink" => Color.FromArgb(244, 114, 182),
        _ => Color.FromArgb(241, 245, 249)
    };

    void Render()
    {
        if (disposed) return;
        try
        {
            string showText;
            List<Stroke> showStrokes;
            float showScale, x, y;
            Color color;
            bool bg;
            lock (gate)
            {
                showText = text;
                showStrokes = new List<Stroke>(strokes);
                showScale = scale;
                x = cardX;
                y = cardY;
                color = cardColor;
                bg = cardBackground;
            }
            if (showText.Length == 0 && showStrokes.Count == 0)
            {
                if (window != null && window.Visible) window.Hide();
                return;
            }
            window ??= new LayerWindow();

            bool fast = Overlay.I != null && Overlay.I.IsFast;
            Color accent = fast ? Color.FromArgb(251, 191, 36) : Color.FromArgb(45, 212, 191);

            using var measureBitmap = new Bitmap(1, 1);
            using var measure = Graphics.FromImage(measureBitmap);
            measure.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var format = new StringFormat(StringFormat.GenericDefault)
            {
                Trimming = StringTrimming.None,
                FormatFlags = StringFormatFlags.NoClip | StringFormatFlags.MeasureTrailingSpaces
            };
            Font font = null;
            Font metaFont = null;
            int maxWidth = 0, cardWidth = 0, cardHeight = 0, left = 0, top = 0;
            int padX = 22, padTop = 10, padBottom = 18, headerH = bg ? 24 : 0;
            try
            {
                float s = showScale;
                SizeF measured = SizeF.Empty;
                int innerW = 0;
                // Measure with generous width/height safety buffers so GDI+ wrapping never clips last characters or descenders.
                for (int attempt = 0; attempt < 9; attempt++)
                {
                    font?.Dispose();
                    metaFont?.Dispose();
                    font = new Font("Segoe UI", 16.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                    metaFont = new Font("Segoe UI Semibold", 10.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                    padX = (int)Math.Round(22 * s);
                    padTop = (int)Math.Round(10 * s);
                    padBottom = (int)Math.Round(18 * s);
                    headerH = bg ? (int)Math.Round(26 * s) : 0;
                    maxWidth = Math.Max(260, Math.Min((int)Math.Round(840 * s), ScreenRect.Width - 48));
                    innerW = Math.Max(120, maxWidth - padX * 2 - 14);
                    measured = showText.Length == 0 ? SizeF.Empty
                        : measure.MeasureString(showText, font, innerW, format);
                    int contentW = (int)Math.Ceiling(measured.Width) + 14;
                    int minW = bg ? (int)Math.Round(220 * s) : (int)Math.Round(120 * s);
                    cardWidth = showText.Length == 0 ? 0 : Math.Min(maxWidth, Math.Max(minW, contentW + padX * 2));
                    cardHeight = showText.Length == 0 ? 0 : headerH + padTop + (int)Math.Ceiling(measured.Height) + padBottom + 6;
                    if (showText.Length == 0 || cardHeight <= ScreenRect.Height - 28 || s <= 0.58f) break;
                    s *= 0.9f;
                }
                var widget = Overlay.I?.Widget;
                bool anchoredToWidget = x < 0 && y < 0 && widget != null && widget.Visible && widget.Width > 0 && widget.Height > 0;
                if (anchoredToWidget)
                {
                    left = widget.Left + (widget.Width - cardWidth) / 2;
                    top = widget.Bottom + 8;
                    if (top + cardHeight > ScreenRect.Bottom - 8 && widget.Top - cardHeight - 8 >= ScreenRect.Top + 8)
                        top = widget.Top - cardHeight - 8;
                }
                else
                {
                    left = x < 0 ? ScreenRect.Left + (ScreenRect.Width - cardWidth) / 2 : (int)x;
                    top = y < 0 ? ScreenRect.Top + 76 : (int)y;
                }
                left = Math.Clamp(left, ScreenRect.Left + 8, Math.Max(ScreenRect.Left + 8, ScreenRect.Right - cardWidth - 8));
                top = Math.Clamp(top, ScreenRect.Top + 8, Math.Max(ScreenRect.Top + 8, ScreenRect.Bottom - cardHeight - 8));

                var bounds = showStrokes.Count == 0 && showText.Length > 0
                    ? new Rectangle(left, top, Math.Max(1, cardWidth), Math.Max(1, cardHeight))
                    : ScreenRect;

                window.Present(bounds, g =>
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    foreach (var stroke in showStrokes)
                    {
                        if (stroke.Points == null || stroke.Points.Length < 2) continue;
                        Color strokeColor = stroke.Marker ? Color.FromArgb(145, stroke.Color) : stroke.Color;
                        using var pen = new Pen(strokeColor, stroke.Width)
                        {
                            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
                        };
                        g.DrawLines(pen, stroke.Points);
                    }
                    if (showText.Length > 0)
                    {
                        var rect = new Rectangle(left - bounds.Left + 1, top - bounds.Top + 1, Math.Max(1, cardWidth - 2), Math.Max(1, cardHeight - 2));
                        if (bg)
                        {
                            using var back = new LinearGradientBrush(rect,
                                Color.FromArgb(242, 14, 21, 33),
                                Color.FromArgb(244, 8, 12, 20),
                                LinearGradientMode.Vertical);
                            using var border = new Pen(Color.FromArgb(fast ? 96 : 68, accent.R, accent.G, accent.B), 1f);
                            using var path = RoundedRect(rect, Math.Min(14, Math.Max(8, rect.Height / 3)));
                            g.FillPath(back, path);
                            g.DrawPath(border, path);

                            // Subtle top hairline divider beneath the mini HUD header.
                            int lineY = rect.Y + headerH;
                            using var div = new Pen(Color.FromArgb(28, 255, 255, 255), 1f);
                            g.DrawLine(div, rect.X + padX, lineY, rect.Right - padX, lineY);

                            // Header dot + "FEATHER" + right-aligned mode label.
                            int dotSize = (int)Math.Max(5, Math.Round(6 * s));
                            using var dotBrush = new SolidBrush(accent);
                            g.FillEllipse(dotBrush, rect.X + padX, rect.Y + (headerH - dotSize) / 2f, dotSize, dotSize);
                            using var metaBrush = new SolidBrush(Color.FromArgb(170, 203, 213, 225));
                            using var accentBrush = new SolidBrush(Color.FromArgb(220, accent.R, accent.G, accent.B));
                            using var lfmt = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
                            using var rfmt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
                            g.DrawString("FEATHER", metaFont, metaBrush,
                                new RectangleF(rect.X + padX + dotSize + 7 * s, rect.Y, 140 * s, headerH), lfmt);
                            g.DrawString(fast ? "LIGHTNING" : "LIVE", metaFont, accentBrush,
                                new RectangleF(rect.Right - padX - 110 * s, rect.Y, 110 * s, headerH), rfmt);
                        }
                        var textRect = new RectangleF(
                            rect.X + padX - 2,
                            rect.Y + headerH + padTop,
                            Math.Max(1, rect.Width - padX * 2 + 8),
                            Math.Max(1, rect.Height - headerH - padTop - padBottom + 10));
                        using var brush = new SolidBrush(color);
                        g.DrawString(showText, font, brush, textRect, format);
                    }
                });
                if (!window.Visible) window.Show();
                lastRenderAt = Environment.TickCount64;
            }
            finally { font?.Dispose(); metaFont?.Dispose(); }
        }
        catch { }
    }

    static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        int d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { autoHide.Stop(); autoHide.Dispose(); } catch { }
        try { window?.Dispose(); } catch { }
        try { marshal.Dispose(); } catch { }
        if (ReferenceEquals(I, this)) I = null;
    }
}
