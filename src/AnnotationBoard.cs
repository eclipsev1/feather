using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Skydive-style click-through floating response caption and annotation layer.
/// Clean dark frosted card with soft outer depth shadow, ultra-subtle hairline rim (molten gold in Lightning Mode),
/// gentle vertical settle fade-in/out, and silky progressive word reveal during streaming or complete replies.
/// Never displays raw JSON payloads or noisy debug prefixes. Stays invisible to model screenshots.
/// </summary>
internal sealed class AnnotationBoard : IDisposable
{
    public static AnnotationBoard I { get; private set; }

    const int EnterMs = 190;
    const int ExitMs = 240;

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
    string fullText = "";
    string lastResponse = "";
    int revealedChars;
    bool isStreaming;
    float scale = 1f;
    float cardX = -1, cardY = -1;
    bool hasCard;
    bool exiting;
    bool disposed;
    long enterAt;
    long exitAt;
    long revealStartAt;
    int revealBaseChars;
    int revealTotalMs;
    Color cardColor = Color.FromArgb(244, 246, 250);
    bool cardBackground = true;

    readonly System.Windows.Forms.Timer autoHide = new() { Interval = 8500 };
    readonly System.Windows.Forms.Timer animTimer = new() { Interval = 16 };

    static readonly Rectangle ScreenRect = new(
        Screen.PrimaryScreen.Bounds.Left, Screen.PrimaryScreen.Bounds.Top,
        Screen.PrimaryScreen.Bounds.Width, Screen.PrimaryScreen.Bounds.Height);

    static readonly Regex RawJsonGuardRx = new(@"^\s*\{\s*""(?:action|steps|tool|done)""\s*:", RegexOptions.Compiled);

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
            StartExit();
        };
        animTimer.Tick += (_, _) => TickAnim();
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

    internal string CurrentText { get { lock (gate) return hasCard && !exiting ? lastResponse : ""; } }
    internal bool HasVisibleCard { get { lock (gate) return hasCard && !exiting && lastResponse.Length > 0; } }

    void StartExit()
    {
        lock (gate)
        {
            if (!hasCard && strokes.Count == 0) return;
            if (exiting) return;
            exiting = true;
            exitAt = Environment.TickCount64;
        }
        EnsureAnimating();
    }

    void EnsureAnimating()
    {
        if (disposed) return;
        if (!animTimer.Enabled) animTimer.Start();
        TickAnim();
    }

    static string SanitizeResponse(string raw)
    {
        string value = (raw ?? "").ReplaceLineEndings("\n").Trim();
        if (value.Length == 0) return "";
        if (RawJsonGuardRx.IsMatch(value)) return "";
        if (value.Length > 2200) value = value[..2199].TrimEnd() + "…";
        return value;
    }

    internal void ShowResponse(string value, bool streaming = false)
    {
        value = SanitizeResponse(value);
        if (value.Length == 0) return;
        Post(() =>
        {
            int holdMs;
            long now = Environment.TickCount64;
            bool fast = Overlay.I != null && Overlay.I.IsFast;
            lock (gate)
            {
                if (value == lastResponse && hasCard && !exiting)
                {
                    isStreaming = streaming;
                    return;
                }
                bool continuing = hasCard && !exiting && value.StartsWith(fullText, StringComparison.Ordinal) && fullText.Length > 0;
                bool fresh = !hasCard || exiting;
                scale = 1f;
                cardX = -1;
                cardY = -1;
                cardColor = fast ? Color.FromArgb(255, 249, 232) : Color.FromArgb(244, 246, 250);
                cardBackground = true;
                hasCard = true;
                exiting = false;
                isStreaming = streaming;

                if (fresh)
                {
                    enterAt = now;
                    revealBaseChars = 0;
                    revealedChars = 0;
                }
                else if (continuing)
                {
                    revealBaseChars = Math.Max(revealBaseChars, revealedChars);
                }
                else
                {
                    revealBaseChars = 0;
                    revealedChars = 0;
                    enterAt = now - 55; // softer cross-settle on quick status replacement
                }
                fullText = value;
                lastResponse = value;
                revealStartAt = now;
                int deltaChars = Math.Max(1, value.Length - revealBaseChars);
                revealTotalMs = streaming
                    ? Math.Clamp(deltaChars * 5, 45, 160)
                    : fast ? Math.Clamp(deltaChars * 3, 55, 220) : Math.Clamp(deltaChars * 7, 90, 360);

                holdMs = Math.Clamp(5800 + value.Length * 42, 7200, 22000);
            }
            autoHide.Stop();
            if (!streaming)
            {
                autoHide.Interval = holdMs;
                autoHide.Start();
            }
            EnsureAnimating();
        });
    }

    internal void ShowText(string value, float x = -1, float y = -1, float size = 1f, string color = "white", bool background = true)
    {
        value = SanitizeResponse(value);
        if (value.Length == 0) return;
        Post(() =>
        {
            long now = Environment.TickCount64;
            lock (gate)
            {
                fullText = value;
                lastResponse = value;
                hasCard = true;
                exiting = false;
                isStreaming = false;
                enterAt = now;
                revealBaseChars = value.Length;
                revealedChars = value.Length;
                revealTotalMs = 0;
                scale = Math.Clamp(size, 0.5f, 3f);
                cardX = x;
                cardY = y < 0 ? 78 : y;
                cardColor = ParseColor(color);
                cardBackground = background;
            }
            autoHide.Stop();
            EnsureAnimating();
        });
    }

    internal void RepositionIfAnchored()
    {
        Post(() =>
        {
            lock (gate)
            {
                if (!hasCard || cardX >= 0 || cardY >= 0) return;
            }
            TickAnim();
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
            TickAnim();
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
                cardX = cardX < 0 ? ScreenRect.Left + (ScreenRect.Width - 540 * scale) / 2 + dx : cardX + dx;
                cardY = Math.Clamp(cardY, 60, ScreenRect.Bottom - 80);
            }
            TickAnim();
        });
    }

    internal void EraseLast() => Post(StartExit);

    internal void ClearShapes()
    {
        Post(() => { lock (gate) strokes.Clear(); TickAnim(); });
    }

    internal void Clear()
    {
        Post(() =>
        {
            autoHide.Stop();
            lock (gate) { strokes.Clear(); }
            StartExit();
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
            TickAnim();
        });
    }

    void TickAnim()
    {
        if (disposed) return;
        long now = Environment.TickCount64;
        string showText;
        List<Stroke> showStrokes;
        float showScale, x, y, driftY = 0f;
        byte alpha = 255;
        Color color;
        bool bg, keepTicking = false, cardVisible;

        lock (gate)
        {
            showStrokes = new List<Stroke>(strokes);
            showScale = scale;
            x = cardX;
            y = cardY;
            color = cardColor;
            bg = cardBackground;
            cardVisible = hasCard && fullText.Length > 0;

            if (exiting)
            {
                float outT = Math.Clamp((now - exitAt) / (float)ExitMs, 0f, 1f);
                if (outT >= 1f)
                {
                    hasCard = false;
                    exiting = false;
                    fullText = "";
                    lastResponse = "";
                    revealedChars = 0;
                    cardVisible = false;
                }
                else
                {
                    alpha = (byte)Math.Round(255f * (1f - outT * outT));
                    driftY = -5f * outT;
                    keepTicking = true;
                }
            }
            else if (cardVisible)
            {
                float inT = Math.Clamp((now - enterAt) / (float)EnterMs, 0f, 1f);
                float easeIn = 1f - MathF.Pow(1f - inT, 3f);
                alpha = (byte)Math.Round(255f * easeIn);
                driftY = -8f * (1f - easeIn);
                if (inT < 1f) keepTicking = true;

                if (revealTotalMs > 0 && revealedChars < fullText.Length)
                {
                    float rt = Math.Clamp((now - revealStartAt) / (float)revealTotalMs, 0f, 1f);
                    int targetChars = revealBaseChars + (int)Math.Round((fullText.Length - revealBaseChars) * rt);
                    // Snap cleanly to word boundary when possible so partial letters don't jitter during reveal.
                    if (targetChars < fullText.Length && targetChars > 0)
                    {
                        int space = fullText.IndexOf(' ', targetChars);
                        if (space > targetChars && space - targetChars <= 8) targetChars = space;
                    }
                    revealedChars = Math.Clamp(targetChars, 0, fullText.Length);
                    if (revealedChars < fullText.Length) keepTicking = true;
                }
                else
                {
                    revealedChars = fullText.Length;
                }
            }
            showText = cardVisible ? fullText[..Math.Clamp(revealedChars, 0, fullText.Length)] : "";
        }

        if (!cardVisible && showStrokes.Count == 0)
        {
            animTimer.Stop();
            if (window != null && window.Visible) window.Hide();
            return;
        }

        Render(showText, cardVisible ? fullText : "", showStrokes, showScale, x, y, driftY, alpha, color, bg);
        if (!keepTicking && animTimer.Enabled) animTimer.Stop();
    }

    void Render(string visibleText, string layoutText, List<Stroke> showStrokes, float showScale,
        float x, float y, float driftY, byte opacity, Color color, bool bg)
    {
        if (disposed) return;
        try
        {
            window ??= new LayerWindow();
            bool fast = Overlay.I != null && Overlay.I.IsFast;
            if (fast) color = Color.FromArgb(255, 249, 232);

            using var measureBitmap = new Bitmap(1, 1);
            using var measure = Graphics.FromImage(measureBitmap);
            measure.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var format = new StringFormat(StringFormat.GenericTypographic)
            {
                Trimming = StringTrimming.None,
                FormatFlags = StringFormatFlags.NoClip | StringFormatFlags.MeasureTrailingSpaces
            };

            Font font = null;
            int cardWidth = 0, cardHeight = 0, left = 0, top = 0;
            int padX = 18, padY = 11, shadowPad = 14;
            try
            {
                float s = showScale;
                SizeF measured = SizeF.Empty;
                int maxWidth = Math.Max(220, Math.Min((int)Math.Round(560 * s), ScreenRect.Width - 64));
                bool singleLine = false;
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    font?.Dispose();
                    // Skydive-matched clean sans scale (~14.5 px, crisp & airy, never bulky)
                    font = new Font("Segoe UI", 14.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                    padX = (int)Math.Round(18 * s);
                    padY = (int)Math.Round(11 * s);
                    int innerW = Math.Max(100, maxWidth - padX * 2 - 4);
                    // Measure FULL target text so the card size doesn't jitter awkwardly while words stream in.
                    measured = layoutText.Length == 0 ? SizeF.Empty : measure.MeasureString(layoutText, font, innerW, format);
                    singleLine = layoutText.Length > 0 && !layoutText.Contains('\n') && measured.Height <= font.Height * 1.45f;
                    int contentW = (int)Math.Ceiling(measured.Width) + 6;
                    cardWidth = layoutText.Length == 0 ? 0 : Math.Min(maxWidth, Math.Max((int)(72 * s), contentW + padX * 2));
                    cardHeight = layoutText.Length == 0 ? 0 : (int)Math.Ceiling(measured.Height) + padY * 2 + 2;
                    if (layoutText.Length == 0 || cardHeight <= ScreenRect.Height - 40 || s <= 0.60f) break;
                    s *= 0.9f;
                }

                var widget = Overlay.I?.Widget;
                bool anchored = x < 0 && y < 0 && widget != null && widget.Visible && widget.Width > 0 && widget.Height > 0;
                if (anchored)
                {
                    left = widget.Left + (widget.Width - cardWidth) / 2;
                    top = widget.Bottom + 6;
                    if (top + cardHeight > ScreenRect.Bottom - 16 && widget.Top - cardHeight - 6 >= ScreenRect.Top + 12)
                        top = widget.Top - cardHeight - 6;
                }
                else
                {
                    left = x < 0 ? ScreenRect.Left + (ScreenRect.Width - cardWidth) / 2 : (int)x;
                    top = y < 0 ? ScreenRect.Top + 72 : (int)y;
                }
                left = Math.Clamp(left, ScreenRect.Left + 12, Math.Max(ScreenRect.Left + 12, ScreenRect.Right - cardWidth - 12));
                top = Math.Clamp(top + (int)Math.Round(driftY), ScreenRect.Top + 8, Math.Max(ScreenRect.Top + 8, ScreenRect.Bottom - cardHeight - 12));

                var bounds = showStrokes.Count == 0 && layoutText.Length > 0
                    ? new Rectangle(left - shadowPad, top - 4, Math.Max(1, cardWidth + shadowPad * 2), Math.Max(1, cardHeight + shadowPad + 8))
                    : ScreenRect;

                window.Present(bounds, g =>
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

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

                    if (layoutText.Length > 0)
                    {
                        var rect = new Rectangle(left - bounds.Left, top - bounds.Top, Math.Max(1, cardWidth), Math.Max(1, cardHeight));
                        int radius = singleLine ? Math.Min(20, rect.Height / 2) : 16;

                        if (bg)
                        {
                            // Soft layered ambient shadow for clean separation over bright/dark videos without a heavy box border.
                            for (int i = 3; i >= 1; i--)
                            {
                                int spread = i * 3;
                                var sr = new Rectangle(rect.X - spread / 2, rect.Y + i * 2, rect.Width + spread, rect.Height + spread / 2);
                                using var sp = RoundedRect(sr, radius + i * 2);
                                using var sb = new SolidBrush(Color.FromArgb(i == 1 ? 42 : i == 2 ? 26 : 14, 0, 0, 0));
                                g.FillPath(sb, sp);
                            }

                            using var back = new LinearGradientBrush(rect,
                                fast ? Color.FromArgb(236, 52, 36, 10) : Color.FromArgb(228, 28, 29, 34),
                                fast ? Color.FromArgb(242, 34, 22, 6) : Color.FromArgb(236, 20, 21, 25),
                                LinearGradientMode.Vertical);
                            using var path = RoundedRect(rect, radius);
                            g.FillPath(back, path);

                            // Ultra-subtle hairline rim (no loud thick white outline!).
                            using var rim = new Pen(
                                fast ? Color.FromArgb(165, 255, 218, 120) : Color.FromArgb(30, 255, 255, 255),
                                fast ? 1.2f : 1f);
                            g.DrawPath(rim, path);

                            // Whisper-soft top highlight crease for Skydive-grade frosted glass finish.
                            using var hi = new Pen(fast ? Color.FromArgb(72, 255, 244, 198) : Color.FromArgb(22, 255, 255, 255), 1f);
                            int inset = Math.Min(radius, rect.Width / 4);
                            g.DrawLine(hi, rect.X + inset, rect.Y + 1, rect.Right - inset, rect.Y + 1);
                        }

                        if (visibleText.Length > 0)
                        {
                            var textRect = new RectangleF(
                                rect.X + padX,
                                rect.Y + padY,
                                Math.Max(1, rect.Width - padX * 2 + 4),
                                Math.Max(1, rect.Height - padY * 2 + 4));
                            format.Alignment = singleLine ? StringAlignment.Center : StringAlignment.Near;
                            using var brush = new SolidBrush(color);
                            g.DrawString(visibleText, font, brush, textRect, format);
                        }
                    }
                }, opacity);

                if (!window.Visible) window.Show();
            }
            finally { font?.Dispose(); }
        }
        catch { }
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
                return
                [
                    new PointF(c.X - r * 1.6f, c.Y - r), new PointF(c.X + r * 1.6f, c.Y - r),
                    new PointF(c.X + r * 1.6f, c.Y + r), new PointF(c.X - r * 1.6f, c.Y + r),
                    new PointF(c.X - r * 1.6f, c.Y - r)
                ];
            case "underline":
                return [new PointF(c.X - r * 1.8f, c.Y + 22), new PointF(c.X + r * 1.8f, c.Y + 22)];
            case "arrow":
                var tip = new PointF(c.X + r * 1.5f, c.Y + r * 0.8f);
                return
                [
                    new PointF(c.X - r * 1.4f, c.Y - r * 0.8f), tip,
                    new PointF(tip.X - r * 0.55f, tip.Y - r * 0.05f),
                    tip,
                    new PointF(tip.X - r * 0.1f, tip.Y - r * 0.6f)
                ];
            case "check":
                return
                [
                    new PointF(c.X - r, c.Y), new PointF(c.X - r * 0.25f, c.Y + r * 0.65f),
                    new PointF(c.X + r * 1.2f, c.Y - r * 0.8f)
                ];
            case "cross":
                return
                [
                    new PointF(c.X - r * 0.8f, c.Y - r * 0.8f), new PointF(c.X + r * 0.8f, c.Y + r * 0.8f),
                    new PointF(c.X + r * 0.8f, c.Y - r * 0.8f), new PointF(c.X - r * 0.8f, c.Y + r * 0.8f)
                ];
            case "line":
                return [new PointF(c.X - r * 1.4f, c.Y), new PointF(c.X + r * 1.4f, c.Y)];
            default:
                return null;
        }
    }

    static Color ParseColor(string name) => (name ?? "").Trim().ToLowerInvariant() switch
    {
        "black" or "ink" => Color.FromArgb(12, 16, 24),
        "gold" or "yellow" or "amber" => Color.FromArgb(255, 224, 130),
        "red" => Color.FromArgb(251, 113, 133),
        "green" => Color.FromArgb(74, 222, 128),
        "teal" or "cyan" => Color.FromArgb(99, 212, 250),
        "blue" => Color.FromArgb(56, 189, 248),
        "orange" => Color.FromArgb(251, 146, 60),
        "pink" => Color.FromArgb(244, 114, 182),
        _ => Color.FromArgb(244, 246, 250)
    };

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
        try { animTimer.Stop(); animTimer.Dispose(); } catch { }
        try { window?.Dispose(); } catch { }
        try { marshal.Dispose(); } catch { }
        if (ReferenceEquals(I, this)) I = null;
    }
}
