using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Lightning;

/// <summary>
/// Click-through on-screen text and drawing layer (Skydive-style visual communication).
/// Voice/agent commands can show, resize, move, erase and draw; the HUD stays out of model captures.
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
            lock (gate)
            {
                if (value == lastResponse && hasCard) return;
                if (value.Length > 900) value = value[..900];
                if (!hasCard || lastResponse.Length == 0)
                {
                    scale = 1f;
                    cardX = -1; // auto-center
                    cardY = 118;
                    hasCard = true;
                }
                text = value;
                lastResponse = value;
                cardColor = Color.FromArgb(12, 16, 24);
                cardBackground = true;
            }
            Render();
        });
    }

    internal void ShowText(string value, float x = -1, float y = -1, float size = 1f, string color = "black", bool background = true)
    {
        value = (value ?? "").Trim();
        if (value.Length == 0) return;
        Post(() =>
        {
            lock (gate)
            {
                if (value.Length > 900) value = value[..900];
                text = value;
                lastResponse = value;
                hasCard = true;
                scale = Math.Clamp(size, 0.5f, 3f);
                cardX = x;
                cardY = y < 0 ? 118 : y;
                cardColor = ParseColor(color);
                cardBackground = background;
            }
            Render();
        });
    }

    Color cardColor = Color.FromArgb(12, 16, 24);
    bool cardBackground = true;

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

    internal void DrawShape(string shape, string color = "gold", bool marker = false, float size = 1f)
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
                Marker = marker, Width = marker ? 12f : 4f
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

    static Color ParseColor(string name)
    {
        return (name ?? "").Trim().ToLowerInvariant() switch
        {
            "black" or "ink" => Color.FromArgb(12, 16, 24),
            "gold" or "yellow" or "amber" => Color.FromArgb(255, 214, 125),
            "red" => Color.FromArgb(255, 112, 112),
            "green" => Color.FromArgb(130, 240, 160),
            "blue" or "cyan" => Color.FromArgb(120, 205, 255),
            "orange" => Color.FromArgb(255, 168, 92),
            "pink" => Color.FromArgb(255, 150, 200),
            _ => Color.White
        };
    }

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

            using var measureBitmap = new Bitmap(1, 1);
            using var measure = Graphics.FromImage(measureBitmap);
            using var format = new StringFormat
            {
                Trimming = StringTrimming.None,
                FormatFlags = StringFormatFlags.NoClip
            };
            Font font = null;
            int maxWidth = 0, cardWidth = 0, cardHeight = 0, left = 0, top = 0;
            try
            {
                float s = showScale;
                SizeF measured = SizeF.Empty;
                // Fit the whole response: grow down the screen and shrink the font only if needed.
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    font?.Dispose();
                    font = new Font("Segoe UI", 21 * s, FontStyle.Regular, GraphicsUnit.Pixel);
                    maxWidth = Math.Min((int)Math.Round(760 * s), ScreenRect.Width - 80);
                    maxWidth = Math.Max(maxWidth, 220);
                    measured = showText.Length == 0 ? SizeF.Empty
                        : measure.MeasureString(showText, font, new SizeF(maxWidth - 48, 10000), format);
                    cardWidth = showText.Length == 0 ? 0
                        : Math.Min(maxWidth, Math.Max((int)Math.Round(180 * s), (int)Math.Ceiling(measured.Width) + 48));
                    cardHeight = showText.Length == 0 ? 0 : (int)Math.Ceiling(measured.Height) + 40;
                    if (showText.Length == 0 || cardHeight <= ScreenRect.Height - 24 || s <= 0.6f) break;
                    s *= 0.9f;
                }
                left = x < 0 ? ScreenRect.Left + (ScreenRect.Width - cardWidth) / 2 : (int)x;
                top = (int)y;
                left = Math.Clamp(left, ScreenRect.Left + 8, Math.Max(ScreenRect.Left + 8, ScreenRect.Right - cardWidth - 8));
                top = Math.Clamp(top, ScreenRect.Top + 8, Math.Max(ScreenRect.Top + 8, ScreenRect.Bottom - cardHeight - 8));

                // A text-only card presents just its own small region instead of a full-screen DIB.
                var bounds = showStrokes.Count == 0 && showText.Length > 0
                    ? new Rectangle(left, top, Math.Max(1, cardWidth), Math.Max(1, cardHeight))
                    : ScreenRect;

                window.Present(bounds, g =>
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    foreach (var stroke in showStrokes)
                    {
                        if (stroke.Points == null || stroke.Points.Length < 2) continue;
                        Color strokeColor = stroke.Marker ? Color.FromArgb(150, stroke.Color) : stroke.Color;
                        using var pen = new Pen(strokeColor, stroke.Width)
                        {
                            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
                        };
                        g.DrawLines(pen, stroke.Points);
                    }
                    if (showText.Length > 0)
                    {
                        var rect = new Rectangle(left - bounds.Left, top - bounds.Top, cardWidth, cardHeight);
                        if (bg)
                        {
                            using var back = new SolidBrush(Color.FromArgb(246, 248, 252));
                            using var border = new Pen(Color.FromArgb(190, 40, 48, 62), 1.4f);
                            using var path = new GraphicsPath();
                            int radius = Math.Min(16, Math.Max(4, cardHeight / 2));
                            path.AddArc(rect.X, rect.Y, radius * 2, radius * 2, 180, 90);
                            path.AddArc(rect.Right - radius * 2, rect.Y, radius * 2, radius * 2, 270, 90);
                            path.AddArc(rect.Right - radius * 2, rect.Bottom - radius * 2, radius * 2, radius * 2, 0, 90);
                            path.AddArc(rect.X, rect.Bottom - radius * 2, radius * 2, radius * 2, 90, 90);
                            path.CloseFigure();
                            g.FillPath(back, path);
                            g.DrawPath(border, path);
                        }
                        var textRect = new RectangleF(rect.X + 24, rect.Y + 20, rect.Width - 48, rect.Height - 40);
                        using var brush = new SolidBrush(color);
                        g.DrawString(showText, font, brush, textRect, format);
                    }
                });
                if (!window.Visible) window.Show();
                lastRenderAt = Environment.TickCount64;
            }
            finally { font?.Dispose(); }
        }
        catch { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { window?.Dispose(); } catch { }
        try { marshal.Dispose(); } catch { }
        if (ReferenceEquals(I, this)) I = null;
    }
}
