using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Exact Skydive-style click-through screen annotation and response layer:
/// - Pure pitch-black rounded capsule pill (#000000, crisp white Segoe UI text, zero bulky border/gradient).
/// - Hand-drawn smooth sky-blue marker arrow (#29ABE2) beside screen annotations and shapes with animated draw-in.
/// - Clean fade-in/out, soft progressive word reveal, and full write / draw / annotate / erase support.
/// - Invisible to model captures via LayerWindow display affinity.
/// </summary>
internal sealed class AnnotationBoard : IDisposable
{
    public static AnnotationBoard I { get; private set; }

    const int EnterMs = 150;
    const int ExitMs = 220;
    const int DrawMs = 220;

    sealed class Stroke
    {
        public string Shape;
        public PointF[] Points;
        public Color Color;
        public float Width;
        public bool Marker;
        public long CreatedAt;
    }

    sealed class Callout
    {
        public string Text;
        public PointF Anchor;     // target point the blue arrow points to
        public long CreatedAt;
        public bool WithArrow;
    }

    readonly object gate = new();
    readonly List<Stroke> strokes = new();
    readonly List<Callout> callouts = new();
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
    Color cardColor = Color.White;
    bool cardBackground = true;

    readonly System.Windows.Forms.Timer autoHide = new() { Interval = 8500 };
    readonly System.Windows.Forms.Timer animTimer = new() { Interval = 8 };

    static Rectangle ScreenRect => Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);

    static readonly Regex RawJsonGuardRx = new(@"^\s*\{\s*""(?:action|steps|tool|done)""\s*:", RegexOptions.Compiled);
    static readonly Color MarkerBlue = Color.FromArgb(41, 171, 226);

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
            if (!hasCard && strokes.Count == 0 && callouts.Count == 0) return;
            if (!hasCard) return;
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
        if (!streaming)
        {
            if (VoiceSmartHelpers.ReplyInvitesAnswer(value)) VoiceSmartHelpers.OpenAnswerWindow(12.0);
            else VoiceSmartHelpers.CloseAnswerWindow();
        }
        // Echo-style single surface: when the companion cursor is active, show short replies right beside the arrow.
        // If a card was already streaming on AnnotationBoard, dismiss it so it can never stay pinned after handoff.
        if (!streaming && value.Length <= 220 && FeatherCursor.Active &&
            Actions.ForegroundWindowOverride == null && Actions.ClickAtOverride == null)
        {
            Post(() =>
            {
                bool hadCard;
                lock (gate) hadCard = hasCard && !exiting;
                if (hadCard) { autoHide.Stop(); StartExit(); }
            });
            FeatherCursor.Say(value);
            return;
        }
        Post(() =>
        {
            int holdMs;
            long now = Environment.TickCount64;
            bool onlyStartHide = false;
            lock (gate)
            {
                if (value == lastResponse && hasCard && !exiting)
                {
                    bool finishedStream = isStreaming && !streaming;
                    isStreaming = streaming;
                    if (!finishedStream) return;
                    holdMs = Math.Clamp(5800 + value.Length * 42, 7200, 22000);
                    onlyStartHide = true;
                }
                else
                {
                    bool continuing = hasCard && !exiting && value.StartsWith(fullText, StringComparison.Ordinal) && fullText.Length > 0;
                    bool fresh = !hasCard || exiting;
                    scale = 1f;
                    cardX = -1;
                    cardY = -1;
                    cardColor = Color.White;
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
                        enterAt = now - 40;
                    }
                    fullText = value;
                    lastResponse = value;
                    revealStartAt = now;
                    int deltaChars = Math.Max(1, value.Length - revealBaseChars);
                    revealTotalMs = streaming
                        ? Math.Clamp(deltaChars * 5, 45, 160)
                        : Math.Clamp(deltaChars * 18, 120, 880);

                    holdMs = Math.Clamp(5800 + value.Length * 42, 7200, 22000);
                }
            }
            if (onlyStartHide)
            {
                autoHide.Stop();
                autoHide.Interval = holdMs;
                autoHide.Start();
                EnsureAnimating();
                return;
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

    /// <summary>Places a Skydive-style black annotation pill with a hand-drawn blue arrow pointing at (x, y).</summary>
    internal void ShowAnnotation(string value, float x, float y, bool withArrow = true)
    {
        value = SanitizeResponse(value);
        if (value.Length == 0) return;
        Post(() =>
        {
            long now = Environment.TickCount64;
            lock (gate)
            {
                callouts.Add(new Callout
                {
                    Text = value,
                    Anchor = new PointF(Math.Clamp(x, ScreenRect.Left + 24, ScreenRect.Right - 24),
                                        Math.Clamp(y, ScreenRect.Top + 24, ScreenRect.Bottom - 24)),
                    CreatedAt = now,
                    WithArrow = withArrow
                });
                if (callouts.Count > 12) callouts.RemoveAt(0);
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
                cardY = y < 0 ? 74 : y;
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
                cardX = cardX < 0 ? ScreenRect.Left + (ScreenRect.Width - 520 * scale) / 2 + dx : cardX + dx;
                cardY = Math.Clamp(cardY, 60, ScreenRect.Bottom - 80);
            }
            TickAnim();
        });
    }

    internal void EraseLast()
    {
        Post(() =>
        {
            bool erasedOverlay = false;
            lock (gate)
            {
                if (callouts.Count > 0) { callouts.RemoveAt(callouts.Count - 1); erasedOverlay = true; }
                else if (strokes.Count > 0) { strokes.RemoveAt(strokes.Count - 1); erasedOverlay = true; }
            }
            if (erasedOverlay) TickAnim();
            else StartExit();
        });
    }

    internal void ClearShapes()
    {
        Post(() => { lock (gate) { strokes.Clear(); callouts.Clear(); } TickAnim(); });
    }

    internal void Clear()
    {
        Post(() =>
        {
            autoHide.Stop();
            lock (gate) { strokes.Clear(); callouts.Clear(); }
            StartExit();
            TickAnim();
        });
    }

    internal void DrawShape(string shape, string color = "blue", bool marker = false, float size = 1f, float atX = -1, float atY = -1)
    {
        shape = (shape ?? "").ToLowerInvariant();
        Post(() =>
        {
            PointF center;
            if (atX >= 0 && atY >= 0) center = new PointF(atX, atY);
            else
            {
                var cursor = Actions.Cursor();
                if (cursor.X > 0 || cursor.Y > 0) center = new PointF(cursor.X, cursor.Y);
                else center = new PointF(ScreenRect.Left + ScreenRect.Width / 2f, ScreenRect.Top + ScreenRect.Height / 2f);
            }
            float s = Math.Clamp(size, 0.4f, 3f) * 64f;
            var pts = BuildShape(shape, center, s);
            if (pts == null) return;
            var stroke = new Stroke
            {
                Shape = shape,
                Points = pts,
                Color = ParseColor(color),
                Marker = marker,
                Width = marker ? 11f : 3.6f,
                CreatedAt = Environment.TickCount64
            };
            lock (gate) { strokes.Add(stroke); if (strokes.Count > 60) strokes.RemoveAt(0); }
            EnsureAnimating();
        });
    }

    void TickAnim()
    {
        if (disposed) return;
        long now = Environment.TickCount64;
        string showText;
        List<Stroke> showStrokes;
        List<Callout> showCallouts;
        float showScale, x, y, driftY = 0f;
        byte alpha = 255;
        Color color;
        bool bg, keepTicking = false, cardVisible;

        lock (gate)
        {
            showStrokes = new List<Stroke>(strokes);
            showCallouts = new List<Callout>(callouts);
            showScale = scale;
            x = cardX;
            y = cardY;
            color = cardColor;
            bg = cardBackground;
            cardVisible = hasCard && fullText.Length > 0;

            foreach (var st in showStrokes)
                if (now - st.CreatedAt < DrawMs) { keepTicking = true; break; }
            foreach (var co in showCallouts)
                if (now - co.CreatedAt < DrawMs + 80) { keepTicking = true; break; }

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
                    driftY = -4f * outT;
                    keepTicking = true;
                }
            }
            else if (cardVisible)
            {
                float inT = Math.Clamp((now - enterAt) / (float)EnterMs, 0f, 1f);
                float easeIn = 1f - MathF.Pow(1f - inT, 3f);
                alpha = (byte)Math.Round(255f * easeIn);
                driftY = -6f * (1f - easeIn);
                if (inT < 1f) keepTicking = true;

                if (revealTotalMs > 0 && revealedChars < fullText.Length)
                {
                    float rt = Math.Clamp((now - revealStartAt) / (float)revealTotalMs, 0f, 1f);
                    int targetChars = revealBaseChars + (int)Math.Round((fullText.Length - revealBaseChars) * rt);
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

        if (!cardVisible && showStrokes.Count == 0 && showCallouts.Count == 0)
        {
            animTimer.Stop();
            if (window != null && window.Visible) window.Hide();
            return;
        }

        Render(now, showText, cardVisible ? fullText : "", showStrokes, showCallouts, showScale, x, y, driftY, alpha, color, bg);
        if (!keepTicking && animTimer.Enabled) animTimer.Stop();
    }

    void Render(long now, string visibleText, string layoutText, List<Stroke> showStrokes, List<Callout> showCallouts,
        float showScale, float x, float y, float driftY, byte opacity, Color color, bool bg)
    {
        if (disposed) return;
        try
        {
            window ??= new LayerWindow();
            bool fast = Overlay.I != null && Overlay.I.IsFast;
            bool fullScreen = showStrokes.Count > 0 || showCallouts.Count > 0;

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
            int padX = 22, padY = 11;
            try
            {
                float s = showScale;
                SizeF measured = SizeF.Empty;
                int maxWidth = Math.Max(220, Math.Min((int)Math.Round(560 * s), ScreenRect.Width - 64));
                bool singleLine = false;
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    font?.Dispose();
                    font = new Font("Segoe UI", 16f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                    padX = (int)Math.Round(22 * s);
                    padY = (int)Math.Round(11 * s);
                    int innerW = Math.Max(100, maxWidth - padX * 2 - 4);
                    measured = layoutText.Length == 0 ? SizeF.Empty : measure.MeasureString(layoutText, font, innerW, format);
                    singleLine = layoutText.Length > 0 && !layoutText.Contains('\n') && measured.Height <= font.Height * 1.45f;
                    int contentW = (int)Math.Ceiling(measured.Width) + 4;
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
                    top = widget.Bottom + 8;
                    if (top + cardHeight > ScreenRect.Bottom - 16 && widget.Top - cardHeight - 8 >= ScreenRect.Top + 12)
                        top = widget.Top - cardHeight - 8;
                }
                else
                {
                    left = x < 0 ? ScreenRect.Left + (ScreenRect.Width - cardWidth) / 2 : (int)x;
                    top = y < 0 ? ScreenRect.Top + 72 : (int)y;
                }
                left = Math.Clamp(left, ScreenRect.Left + 12, Math.Max(ScreenRect.Left + 12, ScreenRect.Right - cardWidth - 12));
                top = Math.Clamp(top + (int)Math.Round(driftY), ScreenRect.Top + 8, Math.Max(ScreenRect.Top + 8, ScreenRect.Bottom - cardHeight - 12));

                var bounds = !fullScreen && layoutText.Length > 0
                    ? new Rectangle(left - 2, top - 2, Math.Max(1, cardWidth + 4), Math.Max(1, cardHeight + 4))
                    : ScreenRect;

                // Keep persistent drawings/annotations fully opaque even if the response card is fading out.
                byte layerOpacity = fullScreen ? (byte)255 : opacity;
                byte cardAlphaScale = fullScreen ? opacity : (byte)255;

                window.Present(bounds, g =>
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                    // 1. Hand-drawn animated marker strokes.
                    foreach (var stroke in showStrokes)
                    {
                        if (stroke.Points == null || stroke.Points.Length < 2) continue;
                        float p = Math.Clamp((now - stroke.CreatedAt) / (float)DrawMs, 0f, 1f);
                        float ease = 1f - MathF.Pow(1f - p, 3f);
                        int count = Math.Clamp((int)Math.Ceiling(stroke.Points.Length * ease), 2, stroke.Points.Length);
                        var slice = count == stroke.Points.Length ? stroke.Points : stroke.Points[..count];
                        Color strokeColor = stroke.Marker ? Color.FromArgb(140, stroke.Color) : stroke.Color;
                        using var pen = new Pen(strokeColor, stroke.Width)
                        {
                            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
                        };
                        g.DrawLines(pen, slice);
                    }

                    // 2. Skydive annotation callouts: smooth blue hand-drawn arrow -> pure pitch-black capsule pill.
                    using var annFont = new Font("Segoe UI", 16f, FontStyle.Regular, GraphicsUnit.Pixel);
                    foreach (var co in showCallouts)
                    {
                        float p = Math.Clamp((now - co.CreatedAt) / (float)(DrawMs + 80), 0f, 1f);
                        float ease = 1f - MathF.Pow(1f - p, 3f);
                        int a = (int)Math.Round(250f * ease);
                        SizeF m = g.MeasureString(co.Text, annFont, 420, format);
                        int pw = Math.Max(80, (int)Math.Ceiling(m.Width) + 40);
                        int ph = Math.Max(40, (int)Math.Ceiling(m.Height) + 20);
                        int arrowLen = co.WithArrow ? 58 : 0;
                        var monWa = System.Windows.Forms.Screen.FromPoint(new Point((int)co.Anchor.X, (int)co.Anchor.Y)).WorkingArea;
                        bool placeRight = co.Anchor.X + arrowLen + pw < monWa.Right - 16;
                        float tipX = co.Anchor.X - bounds.Left;
                        float tipY = co.Anchor.Y - bounds.Top;
                        int waLeft = monWa.Left - bounds.Left + 10;
                        int waRight = monWa.Right - bounds.Left - pw - 10;
                        int waTop = monWa.Top - bounds.Top + 10;
                        int waBottom = monWa.Bottom - bounds.Top - ph - 10;
                        int pillX = placeRight
                            ? (int)Math.Round(tipX + arrowLen + 8)
                            : (int)Math.Round(tipX - arrowLen - 8 - pw);
                        pillX = Math.Clamp(pillX, waLeft, Math.Max(waLeft, waRight));
                        int pillY = (int)Math.Clamp(Math.Round(tipY - ph / 2f), waTop, Math.Max(waTop, waBottom));

                        if (co.WithArrow)
                        {
                            float startX = placeRight ? pillX - 8 : pillX + pw + 8;
                            float endX = tipX + (placeRight ? 6 : -6);
                            float midX = (startX + endX) * 0.5f;
                            float drawnTipX = startX + (endX - startX) * ease;
                            Color arrowCol = Color.FromArgb(Math.Min(255, a + 5), fast ? Color.FromArgb(255, 214, 96) : MarkerBlue);
                            using var ap = new Pen(arrowCol, 3.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                            g.DrawBezier(ap, startX, tipY + 1.5f, midX, tipY - 0.5f, midX, tipY + 0.5f, drawnTipX, tipY);
                            if (p > 0.55f)
                            {
                                float headDir = placeRight ? 1f : -1f;
                                g.DrawLine(ap, drawnTipX, tipY, drawnTipX + 9f * headDir, tipY - 6.5f);
                                g.DrawLine(ap, drawnTipX, tipY, drawnTipX + 9f * headDir, tipY + 5.5f);
                            }
                        }

                        var pr = new Rectangle(pillX, pillY, pw, ph);
                        using var pp = RoundedRect(pr, Math.Min(ph / 2, 24));
                        using var pb = new SolidBrush(Color.FromArgb(a, 0, 0, 0));
                        g.FillPath(pb, pp);
                        if (fast)
                        {
                            using var grad = new LinearGradientBrush(pr, Color.FromArgb(Math.Min(220, a), 94, 234, 212), Color.FromArgb(Math.Min(220, a), 251, 191, 36), 18f);
                            grad.InterpolationColors = new ColorBlend
                            {
                                Colors = [Color.FromArgb(Math.Min(220, a), 94, 234, 212), Color.FromArgb(Math.Min(220, a), 192, 132, 252), Color.FromArgb(Math.Min(220, a), 251, 191, 36)],
                                Positions = [0f, 0.52f, 1f],
                            };
                            using var ufRim = new Pen(grad, 1.35f);
                            g.DrawPath(ufRim, pp);
                        }
                        using var tb = new SolidBrush(Color.FromArgb(Math.Min(255, a + 5), 255, 255, 255));
                        format.Alignment = StringAlignment.Center;
                        g.DrawString(co.Text, annFont, tb, new RectangleF(pr.X + 18, pr.Y + 9, pr.Width - 36, pr.Height - 16), format);
                    }

                    // 3. Main response pill: exact solid pitch-black capsule with crisp white text (no rim/gradient clutter).
                    if (layoutText.Length > 0 && cardAlphaScale > 2)
                    {
                        var rect = new Rectangle(left - bounds.Left, top - bounds.Top, Math.Max(1, cardWidth), Math.Max(1, cardHeight));
                        int radius = singleLine ? rect.Height / 2 : 20;
                        if (bg)
                        {
                            using var path = RoundedRect(rect, radius);
                            using var back = new SolidBrush(Color.FromArgb((int)Math.Round(248 * (cardAlphaScale / 255f)), 0, 0, 0));
                            g.FillPath(back, path);
                            if (fast)
                            {
                                int ra = (int)Math.Round(210 * (cardAlphaScale / 255f));
                                using var grad = new LinearGradientBrush(rect, Color.FromArgb(ra, 94, 234, 212), Color.FromArgb(ra, 251, 191, 36), 18f);
                                grad.InterpolationColors = new ColorBlend
                                {
                                    Colors = [Color.FromArgb(ra, 94, 234, 212), Color.FromArgb(ra, 192, 132, 252), Color.FromArgb(ra, 251, 191, 36)],
                                    Positions = [0f, 0.52f, 1f],
                                };
                                using var ufRim = new Pen(grad, 1.5f);
                                g.DrawPath(ufRim, path);
                            }
                        }
                        if (visibleText.Length > 0)
                        {
                            var textRect = new RectangleF(
                                rect.X + padX,
                                rect.Y + padY,
                                Math.Max(1, rect.Width - padX * 2 + 4),
                                Math.Max(1, rect.Height - padY * 2 + 4));
                            format.Alignment = singleLine ? StringAlignment.Center : StringAlignment.Near;
                            using var brush = new SolidBrush(Color.FromArgb(cardAlphaScale, color));
                            g.DrawString(visibleText, font, brush, textRect, format);
                        }
                    }
                }, layerOpacity);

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
            {
                var pts = new List<PointF>();
                for (int i = 0; i <= 50; i++)
                {
                    double a = i * Math.PI * 2 / 48;
                    float wob = 1f + 0.03f * MathF.Sin((float)a * 3f);
                    pts.Add(new PointF(c.X + (float)Math.Cos(a) * r * 1.45f * wob, c.Y + (float)Math.Sin(a) * r * wob));
                }
                return pts.ToArray();
            }
            case "box":
            case "rectangle":
                return
                [
                    new PointF(c.X - r * 1.55f, c.Y - r * 0.95f),
                    new PointF(c.X + r * 1.55f, c.Y - r * 0.95f),
                    new PointF(c.X + r * 1.55f, c.Y + r * 0.95f),
                    new PointF(c.X - r * 1.55f, c.Y + r * 0.95f),
                    new PointF(c.X - r * 1.55f, c.Y - r * 0.95f)
                ];
            case "underline":
            {
                var pts = new List<PointF>();
                for (int i = 0; i <= 16; i++)
                {
                    float t = i / 16f;
                    pts.Add(new PointF(c.X - r * 1.5f + r * 3.0f * t, c.Y + 18f + MathF.Sin(t * MathF.PI) * 2.2f));
                }
                return pts.ToArray();
            }
            case "arrow":
            {
                // Hand-drawn horizontal-ish blue arrow pointing right toward (c.X, c.Y) just like reference screenshot.
                var tail = new PointF(c.X - r * 1.1f, c.Y + 2f);
                var tip = new PointF(c.X - 6f, c.Y);
                return
                [
                    tail,
                    new PointF(tail.X + r * 0.35f, c.Y + 1f),
                    new PointF(tail.X + r * 0.7f, c.Y + 0.5f),
                    tip,
                    new PointF(tip.X - 10f, tip.Y - 6.5f),
                    tip,
                    new PointF(tip.X - 9.5f, tip.Y + 6f)
                ];
            }
            case "check":
                return
                [
                    new PointF(c.X - r * 0.65f, c.Y),
                    new PointF(c.X - r * 0.15f, c.Y + r * 0.48f),
                    new PointF(c.X + r * 0.85f, c.Y - r * 0.55f)
                ];
            case "cross":
                return
                [
                    new PointF(c.X - r * 0.55f, c.Y - r * 0.55f),
                    new PointF(c.X + r * 0.55f, c.Y + r * 0.55f),
                    new PointF(c.X + r * 0.55f, c.Y - r * 0.55f),
                    new PointF(c.X - r * 0.55f, c.Y + r * 0.55f)
                ];
            case "line":
                return [new PointF(c.X - r * 1.3f, c.Y), new PointF(c.X + r * 1.3f, c.Y)];
            default:
                return null;
        }
    }

    static Color ParseColor(string name) => (name ?? "").Trim().ToLowerInvariant() switch
    {
        "black" or "ink" => Color.FromArgb(0, 0, 0),
        "gold" or "yellow" or "amber" => Color.FromArgb(255, 214, 96),
        "red" => Color.FromArgb(255, 92, 114),
        "green" => Color.FromArgb(74, 222, 128),
        "teal" or "cyan" or "blue" or "" => MarkerBlue,
        "orange" => Color.FromArgb(251, 146, 60),
        "pink" => Color.FromArgb(244, 114, 182),
        _ => Color.White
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
