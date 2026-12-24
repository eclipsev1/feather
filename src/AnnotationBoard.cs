using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Click-through screen annotation layer plus a dedicated translucent floating response card:
/// - Arrows, circles, boxes, highlights, brackets, badges and freehand strokes stay 100% click-through.
/// - The response card lives in its own lightweight non-activating layered window so it can be moved,
///   resized and locked without stealing focus or blocking clicks outside the card itself.
/// - Layout is persisted in FeatherConfig (ResponseCardX/Y/W/H/Locked) and clamped to monitor working areas.
/// - Invisible to model captures via LayerWindow display affinity unless FEATHER_CAPTURE_HUD=1.
/// </summary>
internal sealed class AnnotationBoard : IDisposable
{
    public static AnnotationBoard I { get; private set; }

    const int EnterMs = 150;
    const int ExitMs = 220;
    const int DrawMs = 220;
    const int DiagramEnterMs = 180;
    const int DiagramExitMs = 200;
    const int MinCardW = 220;
    const int MaxCardW = 1600;
    const int MinCardH = 48;
    const int MaxCardH = 720;

    sealed class Stroke
    {
        public string Shape;
        public PointF[] Points;
        public Color Color;
        public float Width;
        public float Unit = 1f;
        public bool Marker;
        public bool Closed;
        public bool Smooth;
        public bool Fill;
        public int FillAlpha;
        public int StepNumber;
        public string Text;
        public float FontPx;
        public string Tier;
        public bool Ink;
        public long CreatedAt;
    }

    sealed class Callout
    {
        public string Text;
        public PointF Anchor;     // target point the arrow points to
        public long CreatedAt;
        public bool WithArrow;
        public bool HasLayout;
        public int LayoutPw, LayoutPh, LayoutArrowLen;
        public float LayoutDpi;
        public int Step;
    }

    enum CardZone
    {
        None,
        Move,
        Close,
        ResizeN,
        ResizeS,
        ResizeE,
        ResizeW,
        ResizeNE,
        ResizeNW,
        ResizeSE,
        ResizeSW
    }

    readonly object gate = new();
    readonly List<Stroke> strokes = new();
    readonly List<Callout> callouts = new();
    readonly Control marshal;
    LayerWindow window;
    CardWindow cardWindow;
    LayerWindow diagramWindow;
    Bitmap diagramBitmap;
    Rectangle diagramRect;
    bool diagramVisible;
    bool diagramExiting;
    long diagramEnterAt;
    long diagramExitAt;

    string fullText = "";
    string lastResponse = "";
    int revealedChars;
    bool isStreaming;
    float scale = 1f;
    bool hasCard;
    bool cardPersistent;
    bool exiting;
    volatile bool disposed;
    long enterAt;
    long exitAt;
    long revealStartAt;
    int revealBaseChars;
    int revealTotalMs;
    Color cardColor = Color.White;
    bool cardBackground = true;

    // Response-card layout (physical screen pixels). cfgX/cfgY == -1 means default bottom-center.
    // Manual position uses NaN for "unset" so negative multi-monitor coordinates remain valid.
    int cfgX = -1, cfgY = -1, cfgW, cfgH;
    bool cfgLocked;
    float manualCardX = float.NaN, manualCardY = float.NaN;

    // Live interaction state (UI thread only).
    CardZone dragZone = CardZone.None;
    Point dragStartScreen;
    Rectangle dragStartRect;
    bool dragMoved;
    bool cardHovered;
    float hoverAlpha;
    Rectangle lastCardRect;
    float lastCardScale = 1f;
    int lastHoldMs = 8500;

    readonly List<Stroke> renderStrokes = new();
    readonly List<Callout> renderCallouts = new();
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint uPeriod);
    [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    bool hiResAnimTimer;
    readonly System.Windows.Forms.Timer autoHide = new() { Interval = 8500 };
    readonly System.Windows.Forms.Timer animTimer = new() { Interval = 8 };
    readonly Bitmap measureBitmap = new(1, 1);
    readonly Graphics measureGraphics;
    readonly StringFormat sharedFormat = new(StringFormat.GenericTypographic)
    {
        Trimming = StringTrimming.None,
        FormatFlags = StringFormatFlags.NoClip | StringFormatFlags.MeasureTrailingSpaces
    };
    readonly Dictionary<int, Font> calloutFonts = new();
    readonly Dictionary<int, Font> handFonts = new();
    static readonly Lazy<bool> SegoePrintInstalled = new(() =>
    {
        try
        {
            using var family = new FontFamily("Segoe Print");
            return true;
        }
        catch { return false; }
    });
    Font cachedCardFont;
    float cachedCardFontPx;

    Font GetCalloutFont(float px, bool bold = false)
    {
        if (!float.IsFinite(px)) px = 16f;
        px = Math.Clamp(px, 8f, 192f);
        int key = (int)Math.Round(px * 10f);
        if (bold) key = -key;
        if (calloutFonts.TryGetValue(key, out var cached)) return cached;
        if (calloutFonts.Count >= 32)
        {
            foreach (var old in calloutFonts.Values) old.Dispose();
            calloutFonts.Clear();
        }
        Font created;
        try { created = new Font("Segoe UI", Math.Abs(key) / 10f, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }
        catch
        {
            try { created = new Font(FontFamily.GenericSansSerif, Math.Abs(key) / 10f, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }
            catch { created = new Font(SystemFonts.DefaultFont.FontFamily, Math.Abs(key) / 10f, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }
        }
        calloutFonts[key] = created;
        return created;
    }

    Font GetHandFont(float px)
    {
        if (!float.IsFinite(px)) px = 24f;
        px = Math.Clamp(px, 8f, 192f);
        int key = (int)Math.Round(px * 10f);
        if (handFonts.TryGetValue(key, out var cached)) return cached;
        if (handFonts.Count >= 24)
        {
            foreach (var old in handFonts.Values) old.Dispose();
            handFonts.Clear();
        }
        string family = SegoePrintInstalled.Value ? "Segoe Print" : "Segoe UI";
        Font created;
        try { created = new Font(family, key / 10f, FontStyle.Bold, GraphicsUnit.Pixel); }
        catch
        {
            try { created = new Font("Segoe UI", key / 10f, FontStyle.Bold, GraphicsUnit.Pixel); }
            catch { created = new Font(SystemFonts.DefaultFont.FontFamily, key / 10f, FontStyle.Bold, GraphicsUnit.Pixel); }
        }
        handFonts[key] = created;
        return created;
    }

    static Rectangle ScreenRect => Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);

    static int ClampInt(double value, int min, int max)
    {
        if (min > max) { int t = min; min = max; max = t; }
        if (!double.IsFinite(value)) return min;
        double rounded = Math.Round(value);
        if (rounded <= min) return min;
        if (rounded >= max) return max;
        return (int)rounded;
    }

    static Color WithAlpha(Color c, int alpha)
    {
        int a = Math.Clamp(alpha, 0, 255);
        return Color.FromArgb(a, c.R, c.G, c.B);
    }

    static bool HasSavedCardPosition(int x, int y) => x != -1 || y != -1;

    static float CardChromeScale(float s, int w, int h)
    {
        float sc = float.IsFinite(s) && s > 0f ? s : 1f;
        if (w > 0 && h > 0) sc = Math.Min(sc, Math.Min(w / 160f, h / 60f));
        return Math.Max(0.6f, sc);
    }

    static Point ToScreenPoint(float x, float y)
    {
        var vs = SystemInformation.VirtualScreen;
        double cx = float.IsFinite(x) ? x : vs.Left + vs.Width / 2.0;
        double cy = float.IsFinite(y) ? y : vs.Top + vs.Height / 2.0;
        int px = ClampInt(cx, vs.Left, Math.Max(vs.Left, vs.Right - 1));
        int py = ClampInt(cy, vs.Top, Math.Max(vs.Top, vs.Bottom - 1));
        return new Point(px, py);
    }

    static readonly Regex RawJsonGuardRx = new(@"^\s*\{\s*""(?:action|steps|tool|done)""\s*:", RegexOptions.Compiled);
    static readonly Color MarkerBlue = Color.FromArgb(41, 171, 226);

    internal static void Initialize()
    {
        if (I != null) return;
        I = new AnnotationBoard();
    }

    AnnotationBoard()
    {
        measureGraphics = Graphics.FromImage(measureBitmap);
        measureGraphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        marshal = new Control();
        marshal.CreateControl();
        LoadCardLayout();
        autoHide.Tick += (_, _) =>
        {
            autoHide.Stop();
            StartExit();
        };
        animTimer.Tick += (_, _) =>
        {
            try { TickAnim(); }
            catch (Exception ex)
            {
                try { animTimer.Stop(); StopHiResTimer(); } catch { }
                try { Program.Log("annotation tick: " + ex.Message); } catch { }
            }
        };
    }

    void LoadCardLayout()
    {
        try
        {
            var cfg = FeatherConfig.Current;
            if (cfg == null) return;
            lock (gate)
            {
                cfgLocked = cfg.ResponseCardLocked;
                if (!HasSavedCardPosition(cfg.ResponseCardX, cfg.ResponseCardY))
                {
                    cfgX = -1;
                    cfgY = -1;
                }
                else
                {
                    cfgX = Math.Clamp(cfg.ResponseCardX, -100000, 100000);
                    cfgY = Math.Clamp(cfg.ResponseCardY, -100000, 100000);
                }
                cfgW = cfg.ResponseCardW > 0 ? Math.Clamp(cfg.ResponseCardW, MinCardW, MaxCardW) : 0;
                cfgH = cfg.ResponseCardH > 0 ? Math.Clamp(cfg.ResponseCardH, MinCardH, MaxCardH) : 0;
            }
        }
        catch (Exception ex)
        {
            try { Program.Log("card layout load: " + ex.Message); } catch { }
        }
    }

    void PersistCardLayout()
    {
        int x, y, w, h;
        bool locked;
        lock (gate)
        {
            x = cfgX;
            y = cfgY;
            w = cfgW;
            h = cfgH;
            locked = cfgLocked;
        }
        try
        {
            var cfg = FeatherConfig.Current;
            if (cfg == null) return;
            cfg.ResponseCardX = x;
            cfg.ResponseCardY = y;
            cfg.ResponseCardW = w;
            cfg.ResponseCardH = h;
            cfg.ResponseCardLocked = locked;
            FeatherConfig.Save(cfg);
        }
        catch (Exception ex)
        {
            try { Program.Log("card layout save: " + ex.Message); } catch { }
        }
    }

    void Post(Action action)
    {
        if (disposed) return;
        try
        {
            if (marshal.IsHandleCreated && marshal.InvokeRequired) marshal.BeginInvoke((Action)(() => RunPosted(action)));
            else RunPosted(action);
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    void RunPosted(Action action)
    {
        if (disposed) return;
        try { action(); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    internal string CurrentText { get { lock (gate) return hasCard && !exiting ? lastResponse : ""; } }
    internal bool HasVisibleCard { get { lock (gate) return hasCard && !exiting && lastResponse.Length > 0; } }

    void StartExit()
    {
        lock (gate)
        {
            if (!hasCard) return;
            if (exiting) return;
            exiting = true;
            exitAt = Environment.TickCount64;
        }
        try { autoHide.Stop(); } catch { }
        EnsureAnimating();
    }

    void StartHiResTimer()
    {
        if (!hiResAnimTimer && timeBeginPeriod(1) == 0) hiResAnimTimer = true;
    }

    void StopHiResTimer()
    {
        if (!hiResAnimTimer) return;
        try { timeEndPeriod(1); } catch { }
        hiResAnimTimer = false;
    }

    void EnsureAnimating()
    {
        if (disposed) return;
        if (!animTimer.Enabled)
        {
            StartHiResTimer();
            animTimer.Start();
        }
        TickAnim();
    }

    static string SanitizeResponse(string raw)
    {
        string value = (raw ?? "").ReplaceLineEndings("\n").Trim();
        if (value.Length == 0) return "";
        if (RawJsonGuardRx.IsMatch(value)) return "";
        if (value.Length > 2200)
        {
            int cut = 2199;
            if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
            value = value[..cut].TrimEnd() + "…";
        }
        return value;
    }

    static int CommonPrefixLength(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
        int max = Math.Min(a.Length, b.Length);
        int i = 0;
        while (i < max && a[i] == b[i]) i++;
        if (i > 0 && i < a.Length && char.IsHighSurrogate(a[i - 1])) i--;
        return i;
    }

    static int SafeRevealIndex(string text, int index)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int idx = Math.Clamp(index, 0, text.Length);
        if (idx > 0 && idx < text.Length && char.IsLowSurrogate(text[idx])) idx--;
        if (idx < 0) idx = 0;
        return idx;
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
                    cardPersistent = false;
                    if (!finishedStream) return;
                    holdMs = Math.Clamp(5800 + value.Length * 42, 7200, 22000);
                    onlyStartHide = true;
                    lastHoldMs = holdMs;
                }
                else
                {
                    bool wasVisible = hasCard && !exiting;
                    bool continuing = wasVisible && fullText.Length > 0 && value.StartsWith(fullText, StringComparison.Ordinal);
                    bool shrinking = wasVisible && fullText.Length > 0 && value.Length <= fullText.Length && fullText.StartsWith(value, StringComparison.Ordinal);
                    bool fresh = !wasVisible;
                    if (fresh)
                    {
                        enterAt = now;
                        revealBaseChars = 0;
                        revealedChars = 0;
                    }
                    else if (continuing)
                    {
                        revealBaseChars = Math.Min(Math.Max(revealBaseChars, revealedChars), value.Length);
                        revealedChars = Math.Min(revealedChars, value.Length);
                    }
                    else if (shrinking)
                    {
                        revealBaseChars = Math.Min(revealBaseChars, value.Length);
                        revealedChars = Math.Min(revealedChars, value.Length);
                    }
                    else
                    {
                        int cp = CommonPrefixLength(fullText, value);
                        revealBaseChars = Math.Min(Math.Min(revealedChars, cp), value.Length);
                        revealedChars = Math.Min(revealedChars, value.Length);
                        if (revealedChars < revealBaseChars) revealedChars = revealBaseChars;
                    }
                    if (revealBaseChars < 0) revealBaseChars = 0;
                    // Streaming appends and shrinking updates keep the user's current card position/scale/color.
                    if (!(wasVisible && (continuing || shrinking)))
                    {
                        scale = 1f;
                        manualCardX = float.NaN;
                        manualCardY = float.NaN;
                        cardColor = Color.White;
                        cardBackground = true;
                    }
                    hasCard = true;
                    cardPersistent = false;
                    exiting = false;
                    isStreaming = streaming;
                    fullText = value;
                    lastResponse = value;
                    revealStartAt = now;
                    int deltaChars = Math.Max(1, value.Length - revealBaseChars);
                    revealTotalMs = streaming
                        ? Math.Clamp(deltaChars * 6, 50, 190)
                        : Math.Clamp(deltaChars * 16, 140, 760);
                    holdMs = Math.Clamp(5800 + value.Length * 42, 7200, 22000);
                    lastHoldMs = holdMs;
                }
            }
            if (onlyStartHide)
            {
                autoHide.Stop();
                autoHide.Interval = Math.Clamp(holdMs, 1200, 60000);
                if (!cardHovered) autoHide.Start();
                EnsureAnimating();
                return;
            }
            autoHide.Stop();
            if (!streaming && !cardHovered)
            {
                autoHide.Interval = Math.Clamp(holdMs, 1200, 60000);
                autoHide.Start();
            }
            EnsureAnimating();
        });
    }

    /// <summary>Places a translucent annotation pill with a hand-drawn blue arrow pointing at (x, y).</summary>
    internal void ShowAnnotation(string value, float x, float y, bool withArrow = true)
        => ShowAnnotation(value, x, y, withArrow, 0);

    internal void ShowAnnotation(string value, float x, float y, bool withArrow, int stepNumber)
    {
        value = SanitizeResponse(value);
        if (value.Length == 0) return;
        if (!float.IsFinite(x) || !float.IsFinite(y))
        {
            var sr = ScreenRect;
            x = sr.Left + sr.Width / 2f;
            y = sr.Top + sr.Height / 2f;
        }
        int step = Math.Clamp(stepNumber, 0, 99);
        Post(() =>
        {
            long now = Environment.TickCount64;
            var anchorMon = Screen.FromPoint(ToScreenPoint(x, y)).Bounds;
            lock (gate)
            {
                callouts.Add(new Callout
                {
                    Text = value,
                    Anchor = new PointF(
                        Math.Clamp(x, anchorMon.Left + 24, Math.Max(anchorMon.Left + 24, anchorMon.Right - 24)),
                        Math.Clamp(y, anchorMon.Top + 24, Math.Max(anchorMon.Top + 24, anchorMon.Bottom - 24))),
                    CreatedAt = now,
                    WithArrow = withArrow,
                    Step = step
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
        if (!float.IsFinite(x)) x = -1f;
        if (!float.IsFinite(y)) y = -1f;
        if (!float.IsFinite(size)) size = 1f;
        bool hasX = x != -1f;
        bool hasY = y != -1f;
        if (hasX || hasY)
        {
            var vs = SystemInformation.VirtualScreen;
            if (hasX) x = Math.Clamp(x, vs.Left, Math.Max(vs.Left, vs.Right - 1));
            if (hasY) y = Math.Clamp(y, vs.Top, Math.Max(vs.Top, vs.Bottom - 1));
        }
        Post(() =>
        {
            long now = Environment.TickCount64;
            lock (gate)
            {
                fullText = value;
                lastResponse = value;
                hasCard = true;
                cardPersistent = true;
                exiting = false;
                isStreaming = false;
                enterAt = now;
                revealBaseChars = value.Length;
                revealedChars = value.Length;
                revealTotalMs = 0;
                scale = Math.Clamp(size, 0.5f, 3f);
                manualCardX = hasX ? x : float.NaN;
                manualCardY = hasY ? y : 74f;
                cardColor = ParseColor(color);
                cardBackground = background;
            }
            autoHide.Stop();
            EnsureAnimating();
        });
    }

    internal bool HasVisibleDiagram
    {
        get { lock (gate) return diagramVisible && !diagramExiting; }
    }

    internal void ShowDiagram(DiagramSpec spec)
    {
        var normalized = DiagramRenderer.Normalize(spec);
        if (normalized.Title.Length == 0 && normalized.Subtitle.Length == 0 &&
            normalized.Nodes.Count == 0 && normalized.SideTitle.Length == 0 &&
            normalized.SideBullets.Count == 0 && normalized.Takeaway.Length == 0)
            return;
        Post(() =>
        {
            if (disposed) return;
            var screen = Screen.FromPoint(Cursor.Position);
            var wa = screen?.WorkingArea ?? ScreenRect;
            if (wa.Width <= 0 || wa.Height <= 0) wa = ScreenRect;
            var probe = new Point(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);
            float dpi = LayerWindow.DpiScaleAt(probe.X, probe.Y);
            if (!float.IsFinite(dpi) || dpi <= 0f) dpi = 1f;
            dpi = Math.Clamp(dpi, 0.5f, 4f);
            int maxLogical = Math.Clamp((int)Math.Floor((wa.Width - 32) / dpi), 320, 980);
            Bitmap bmp;
            try { bmp = DiagramRenderer.Render(normalized, dpi, maxLogical); }
            catch { return; }
            if (bmp == null || bmp.Width < 2 || bmp.Height < 2)
            {
                try { bmp?.Dispose(); } catch { }
                return;
            }

            int maxDispW = Math.Max(1, wa.Width - 24);
            int maxDispH = Math.Max(1, wa.Height - 40);
            float fit = 1f;
            if (bmp.Width > maxDispW) fit = Math.Min(fit, maxDispW / (float)bmp.Width);
            if (bmp.Height > maxDispH) fit = Math.Min(fit, maxDispH / (float)bmp.Height);
            int dispW = Math.Max(1, (int)Math.Round(bmp.Width * fit));
            int dispH = Math.Max(1, (int)Math.Round(bmp.Height * fit));
            int dx = wa.Left + Math.Max(0, (wa.Width - dispW) / 2);
            int dy = wa.Top + 24;
            if (dy + dispH > wa.Bottom - 16) dy = Math.Max(wa.Top + 8, wa.Bottom - 16 - dispH);

            lock (gate)
            {
                var old = diagramBitmap;
                diagramBitmap = bmp;
                diagramRect = new Rectangle(dx, dy, dispW, dispH);
                diagramVisible = true;
                diagramExiting = false;
                diagramEnterAt = Environment.TickCount64;
                old?.Dispose();
            }
            ActionJournal.RecordDrawing("diagram");
            EnsureAnimating();
        });
    }

    internal void ClearDiagram()
    {
        Post(() =>
        {
            bool changed = false;
            lock (gate)
            {
                if (diagramVisible && !diagramExiting)
                {
                    diagramExiting = true;
                    diagramExitAt = Environment.TickCount64;
                    changed = true;
                }
            }
            if (changed) EnsureAnimating();
        });
    }

    internal void ResetCardLayout()
    {
        Post(() =>
        {
            lock (gate)
            {
                cfgX = -1;
                cfgY = -1;
                cfgW = 0;
                cfgH = 0;
                manualCardX = float.NaN;
                manualCardY = float.NaN;
                scale = 1f;
            }
            CancelDrag();
            PersistCardLayout();
            EnsureAnimating();
        });
    }

    internal void ToggleCardLock()
    {
        Post(() =>
        {
            lock (gate) cfgLocked = !cfgLocked;
            CancelDrag();
            PersistCardLayout();
            EnsureAnimating();
        });
    }

    internal void SetCardLocked(bool locked)
    {
        Post(() =>
        {
            lock (gate) cfgLocked = locked;
            CancelDrag();
            PersistCardLayout();
            EnsureAnimating();
        });
    }

    void CancelDrag()
    {
        dragZone = CardZone.None;
        dragMoved = false;
        if (cardWindow != null && !cardWindow.IsDisposed)
        {
            try { cardWindow.Capture = false; } catch { }
            try { cardWindow.Cursor = Cursors.Default; } catch { }
        }
    }

    internal void RepositionIfAnchored()
    {
        Post(() => TickAnim());
    }

    internal void ResizeLast(float factor)
    {
        if (!float.IsFinite(factor) || factor <= 0f) return;
        factor = Math.Clamp(factor, 0.1f, 10f);
        Post(() =>
        {
            lock (gate)
            {
                if (!hasCard) return;
                scale = Math.Clamp(scale * factor, 0.55f, 2.6f);
                if (cfgW > 0) cfgW = Math.Clamp((int)Math.Round(cfgW * factor), MinCardW, MaxCardW);
                if (cfgH > 0) cfgH = Math.Clamp((int)Math.Round(cfgH * factor), MinCardH, MaxCardH);
            }
            TickAnim();
        });
    }

    internal void MoveLast(float dx, float dy)
    {
        if (!float.IsFinite(dx) || !float.IsFinite(dy)) return;
        Post(() =>
        {
            bool persist = false;
            lock (gate)
            {
                if (!hasCard) return;
                var baseRect = lastCardRect;
                if (baseRect.Width <= 0 || baseRect.Height <= 0)
                {
                    var bounds = ScreenRect;
                    baseRect = new Rectangle(bounds.Left + (bounds.Width - 520) / 2, bounds.Top + 74, 520, 80);
                }
                var center = new Point(baseRect.Left + baseRect.Width / 2, baseRect.Top + baseRect.Height / 2);
                var wa = Screen.FromPoint(center).WorkingArea;
                int maxX = Math.Max(wa.Left, wa.Right - baseRect.Width);
                int maxY = Math.Max(wa.Top, wa.Bottom - baseRect.Height);
                int nx = ClampInt((double)baseRect.X + dx, wa.Left, maxX);
                int ny = ClampInt((double)baseRect.Y + dy, wa.Top, maxY);
                if (float.IsFinite(manualCardX) || float.IsFinite(manualCardY))
                {
                    manualCardX = nx;
                    manualCardY = ny;
                }
                else
                {
                    cfgX = nx;
                    cfgY = ny;
                    if (cfgW <= 0) cfgW = Math.Clamp(baseRect.Width, MinCardW, MaxCardW);
                    if (cfgH <= 0) cfgH = Math.Clamp(baseRect.Height, MinCardH, MaxCardH);
                    persist = true;
                }
            }
            if (persist) PersistCardLayout();
            TickAnim();
        });
    }

    internal void EraseLast()
    {
        Post(() =>
        {
            bool erasedOverlay = false;
            bool erasedDiagram = false;
            lock (gate)
            {
                if (diagramVisible && !diagramExiting)
                {
                    diagramExiting = true;
                    diagramExitAt = Environment.TickCount64;
                    erasedDiagram = true;
                }
                else if (callouts.Count > 0) { callouts.RemoveAt(callouts.Count - 1); erasedOverlay = true; }
                else if (strokes.Count > 0) { strokes.RemoveAt(strokes.Count - 1); erasedOverlay = true; }
            }
            if (erasedOverlay || erasedDiagram) EnsureAnimating();
            else StartExit();
        });
    }

    internal void ClearShapes()
    {
        Post(() =>
        {
            lock (gate)
            {
                strokes.Clear();
                callouts.Clear();
                if (diagramVisible && !diagramExiting)
                {
                    diagramExiting = true;
                    diagramExitAt = Environment.TickCount64;
                }
            }
            EnsureAnimating();
        });
    }

    internal void Clear()
    {
        Post(() =>
        {
            try { autoHide.Stop(); } catch { }
            lock (gate)
            {
                strokes.Clear();
                callouts.Clear();
                if (diagramVisible && !diagramExiting)
                {
                    diagramExiting = true;
                    diagramExitAt = Environment.TickCount64;
                }
            }
            StartExit();
            EnsureAnimating();
        });
    }

    internal void DrawShape(string shape, string color = null, bool marker = false, float size = 1f, float atX = -1, float atY = -1)
    {
        string rawShape = (shape ?? "").Trim();
        string lower = rawShape.ToLowerInvariant();
        if (color == null)
        {
            if (lower == "platter") color = "#FFFFFFD9";
            else if (lower == "marker") color = "yellow";
            else if (lower == "write" || lower.StartsWith("write ", StringComparison.Ordinal) || lower.StartsWith("write:", StringComparison.Ordinal) ||
                     lower == "label" || lower.StartsWith("label ", StringComparison.Ordinal) || lower.StartsWith("label:", StringComparison.Ordinal)) color = "white";
            else color = "blue";
        }
        if (!float.IsFinite(size) || size <= 0f) size = 1f;
        if (!float.IsFinite(atX) || !float.IsFinite(atY)) { atX = -1f; atY = -1f; }
        bool eraser = lower is "eraser" or "erase";
        string writeText = "";
        bool writeShape = TryParseWriteShape(rawShape, out writeText);
        string labelTier = "body";
        string labelText = "";
        bool labelShape = !writeShape && TryParseLabelShape(rawShape, out labelTier, out labelText);
        Post(() =>
        {
            PointF center;
            if (atX != -1f || atY != -1f) center = ToScreenPoint(atX, atY);
            else
            {
                var cursor = Actions.Cursor();
                if (cursor.X != 0 || cursor.Y != 0) center = ToScreenPoint(cursor.X, cursor.Y);
                else center = ToScreenPoint(ScreenRect.Left + ScreenRect.Width / 2f, ScreenRect.Top + ScreenRect.Height / 2f);
            }
            long now = Environment.TickCount64;
            if (eraser)
            {
                float radius = Math.Clamp(20f * Math.Clamp(size, 0.4f, 3f), 6f, 160f);
                if (EraseStrokesAt(center, radius)) TickAnim();
                return;
            }
            if (writeShape)
            {
                string cleanText = SanitizeDrawText(writeText);
                if (cleanText.Length == 0) return;
                var textStroke = new Stroke
                {
                    Shape = "write",
                    Text = cleanText,
                    Points = [center],
                    Color = ParseColor(color),
                    Width = 3.6f,
                    Unit = 1f,
                    FontPx = 24f * Math.Clamp(size, 0.4f, 3f),
                    CreatedAt = now
                };
                lock (gate) { AddStrokeLocked(textStroke); }
                EnsureAnimating();
                return;
            }
            if (labelShape)
            {
                string cleanText = SanitizeDrawText(labelText);
                if (cleanText.Length == 0) return;
                var labelStroke = new Stroke
                {
                    Shape = "label",
                    Text = cleanText,
                    Tier = labelTier,
                    Points = [center],
                    Color = ParseColor(color),
                    Width = 3f,
                    Unit = 1f,
                    FontPx = LabelTierPx(labelTier) * Math.Clamp(size, 0.4f, 3f),
                    CreatedAt = now
                };
                lock (gate) { AddStrokeLocked(labelStroke); }
                EnsureAnimating();
                return;
            }
            var stroke = MakeStroke(lower, ParseColor(color), marker, size, center, now);
            if (stroke == null) return;
            lock (gate) { AddStrokeLocked(stroke); }
            EnsureAnimating();
        });
    }

    internal void DrawStepBadge(int number, float x, float y, string color = "blue", float size = 1f)
    {
        if (number <= 0) return;
        if (!float.IsFinite(x) || !float.IsFinite(y)) return;
        if (!float.IsFinite(size) || size <= 0f) size = 1f;
        Post(() =>
        {
            var center = ToScreenPoint(x, y);
            var stroke = MakeStroke("step" + number, ParseColor(color), false, size, center, Environment.TickCount64);
            if (stroke == null) return;
            lock (gate)
            {
                strokes.Add(stroke);
                if (strokes.Count > 80) strokes.RemoveAt(0);
            }
            EnsureAnimating();
        });
    }

    internal void DrawFreehand(PointF[] points, string color = "blue", float width = 3.6f, bool marker = true)
    {
        if (points == null || points.Length < 2) return;
        if (!float.IsFinite(width) || width <= 0f) width = 3.6f;
        var clean = new List<PointF>(points.Length);
        foreach (var pt in points)
        {
            if (!float.IsFinite(pt.X) || !float.IsFinite(pt.Y)) continue;
            clean.Add(new PointF(pt.X, pt.Y));
        }
        if (clean.Count < 2) return;
        var pts = clean.ToArray();
        Color parsed = ParseColor(color);
        float w = marker ? (width <= 4.2f ? 18f : Math.Clamp(width, 2f, 48f)) : Math.Clamp(width, 1f, 24f);
        Color strokeColor = marker ? WithAlpha(parsed, parsed.A < 255 ? parsed.A : 0x59) : parsed;
        Post(() =>
        {
            var stroke = new Stroke
            {
                Shape = marker ? "marker" : "pen",
                Points = pts,
                Color = strokeColor,
                Width = w,
                Unit = 1f,
                Marker = marker,
                Smooth = true,
                Ink = true,
                CreatedAt = Environment.TickCount64
            };
            lock (gate) { AddStrokeLocked(stroke); }
            EnsureAnimating();
        });
    }

    internal void DrawPolyline(PointF[] points, string color = "blue", float width = 3.6f, bool smooth = true, bool closed = false)
    {
        var pts = CleanStrokePoints(points);
        if (pts.Length < 2) return;
        if (!float.IsFinite(width) || width <= 0f) width = 3.6f;
        float w = Math.Clamp(width, 1f, 24f);
        Color parsed = ParseColor(color);
        Post(() =>
        {
            var stroke = new Stroke
            {
                Shape = "polyline",
                Points = pts,
                Color = parsed,
                Width = w,
                Unit = 1f,
                Smooth = smooth,
                Closed = closed,
                CreatedAt = Environment.TickCount64
            };
            lock (gate) { AddStrokeLocked(stroke); }
            EnsureAnimating();
        });
    }

    internal void DrawPen(PointF[] points, string color = "blue", float width = 3.6f)
    {
        var pts = CleanStrokePoints(points);
        if (pts.Length < 2) return;
        if (!float.IsFinite(width) || width <= 0f) width = 3.6f;
        float w = Math.Clamp(width, 1f, 24f);
        Color parsed = ParseColor(color);
        Post(() =>
        {
            var stroke = new Stroke
            {
                Shape = "pen",
                Points = pts,
                Color = parsed,
                Width = w,
                Unit = 1f,
                Smooth = true,
                Ink = true,
                CreatedAt = Environment.TickCount64
            };
            lock (gate) { AddStrokeLocked(stroke); }
            EnsureAnimating();
        });
    }

    internal void DrawMarker(PointF[] points, string color = "yellow", float width = 18f)
    {
        var pts = CleanStrokePoints(points);
        if (pts.Length < 2) return;
        if (!float.IsFinite(width) || width <= 0f) width = 18f;
        float w = Math.Clamp(width, 2f, 48f);
        Color parsed = ParseColor(color);
        Color strokeColor = WithAlpha(parsed, parsed.A < 255 ? parsed.A : 0x59);
        Post(() =>
        {
            var stroke = new Stroke
            {
                Shape = "marker",
                Points = pts,
                Color = strokeColor,
                Width = w,
                Unit = 1f,
                Marker = true,
                Smooth = true,
                Ink = true,
                CreatedAt = Environment.TickCount64
            };
            lock (gate) { AddStrokeLocked(stroke); }
            EnsureAnimating();
        });
    }

    internal void EraseAt(float x, float y, float radius = 20f)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return;
        if (!float.IsFinite(radius) || radius <= 0f) radius = 20f;
        float r = Math.Clamp(radius, 4f, 200f);
        var point = new PointF(x, y);
        Post(() =>
        {
            if (EraseStrokesAt(point, r)) TickAnim();
        });
    }

    internal void ErasePath(PointF[] path, float radius = 20f)
    {
        var pts = CleanStrokePoints(path);
        if (pts.Length == 0) return;
        if (!float.IsFinite(radius) || radius <= 0f) radius = 20f;
        float r = Math.Clamp(radius, 4f, 200f);
        Post(() =>
        {
            if (EraseStrokesNearPath(pts, r)) TickAnim();
        });
    }

    internal void WriteText(string text, float x, float y, string color = "white", float size = 1f)
    {
        string cleanText = SanitizeDrawText(text);
        if (cleanText.Length == 0) return;
        if (!float.IsFinite(size) || size <= 0f) size = 1f;
        float s = Math.Clamp(size, 0.4f, 3f);
        Color parsed = ParseColor(color);
        Post(() =>
        {
            PointF at;
            if (float.IsFinite(x) && float.IsFinite(y)) at = ToScreenPoint(x, y);
            else
            {
                var sr = ScreenRect;
                at = ToScreenPoint(sr.Left + sr.Width / 2f, sr.Top + sr.Height / 2f);
            }
            var stroke = new Stroke
            {
                Shape = "write",
                Text = cleanText,
                Points = [at],
                Color = parsed,
                Width = 3.6f,
                Unit = 1f,
                FontPx = 24f * s,
                CreatedAt = Environment.TickCount64
            };
            lock (gate) { AddStrokeLocked(stroke); }
            EnsureAnimating();
        });
    }

    internal void DrawLabel(string text, string tier = "body", string color = "white", float atX = -1, float atY = -1)
    {
        string cleanText = SanitizeDrawText(text);
        if (cleanText.Length == 0) return;
        string normTier = (tier ?? "body").Trim().ToLowerInvariant();
        if (normTier is not ("title" or "headline" or "body" or "caption")) normTier = "body";
        if (!float.IsFinite(atX) || !float.IsFinite(atY)) { atX = -1f; atY = -1f; }
        Color parsed = ParseColor(color);
        Post(() =>
        {
            PointF at;
            if (atX != -1f || atY != -1f) at = ToScreenPoint(atX, atY);
            else
            {
                var cursor = Actions.Cursor();
                if (cursor.X != 0 || cursor.Y != 0) at = ToScreenPoint(cursor.X, cursor.Y);
                else at = ToScreenPoint(ScreenRect.Left + ScreenRect.Width / 2f, ScreenRect.Top + ScreenRect.Height / 2f);
            }
            var stroke = new Stroke
            {
                Shape = "label",
                Text = cleanText,
                Tier = normTier,
                Points = [at],
                Color = parsed,
                Width = 3f,
                Unit = 1f,
                FontPx = LabelTierPx(normTier),
                CreatedAt = Environment.TickCount64
            };
            lock (gate) { AddStrokeLocked(stroke); }
            EnsureAnimating();
        });
    }

    static PointF[] CleanStrokePoints(PointF[] points)
    {
        if (points == null || points.Length == 0) return Array.Empty<PointF>();
        var clean = new List<PointF>(points.Length);
        foreach (var pt in points)
        {
            if (!float.IsFinite(pt.X) || !float.IsFinite(pt.Y)) continue;
            clean.Add(new PointF(pt.X, pt.Y));
        }
        return clean.ToArray();
    }

    static string SanitizeDrawText(string text)
    {
        string value = (text ?? "").ReplaceLineEndings("\n").Trim();
        if (value.Length > 240)
        {
            int cut = 239;
            if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
            value = value[..cut].TrimEnd() + "…";
        }
        return value;
    }

    static bool TryParseWriteShape(string rawShape, out string text)
    {
        text = "";
        if (string.IsNullOrEmpty(rawShape)) return false;
        string s = rawShape.Trim();
        if (s.Equals("write", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.StartsWith("write:", StringComparison.OrdinalIgnoreCase)) { text = s[6..].Trim(); return true; }
        if (s.StartsWith("write ", StringComparison.OrdinalIgnoreCase)) { text = s[6..].Trim(); return true; }
        return false;
    }

    static bool TryParseLabelShape(string rawShape, out string tier, out string text)
    {
        tier = "body";
        text = "";
        if (string.IsNullOrEmpty(rawShape)) return false;
        string s = rawShape.Trim();
        if (!s.StartsWith("label", StringComparison.OrdinalIgnoreCase)) return false;
        if (s.Length == 5) return true;
        if (s[5] != ':' && s[5] != ' ') return false;
        string rest = s[6..].Trim();
        if (rest.Length == 0) return true;
        int sep = rest.IndexOfAny([':', ' ']);
        string first = (sep > 0 ? rest[..sep] : rest).Trim().ToLowerInvariant();
        if (first is "title" or "headline" or "body" or "caption")
        {
            tier = first;
            text = sep > 0 ? rest[(sep + 1)..].Trim() : "";
            return true;
        }
        text = rest;
        return true;
    }

    static float LabelTierPx(string tier) => tier switch
    {
        "title" => 28f,
        "headline" => 20f,
        "body" => 15f,
        "caption" => 12f,
        _ => 15f
    };

    void AddStrokeLocked(Stroke stroke)
    {
        strokes.Add(stroke);
        if (strokes.Count > 80) strokes.RemoveAt(0);
    }

    static bool IsInkStroke(Stroke st) =>
        st != null && (st.Ink || st.Shape is "pen" or "marker" or "freehand");

    bool EraseStrokesAt(PointF point, float radius) => EraseStrokesNearPath([point], radius);

    bool EraseStrokesNearPath(PointF[] eraser, float radius)
    {
        if (eraser == null || eraser.Length == 0 || !float.IsFinite(radius) || radius <= 0f) return false;
        lock (gate)
        {
            bool removed = false;
            for (int i = strokes.Count - 1; i >= 0; i--)
            {
                var st = strokes[i];
                if (!IsInkStroke(st)) continue;
                if (StrokeNearPath(st, eraser, radius))
                {
                    strokes.RemoveAt(i);
                    removed = true;
                }
            }
            return removed;
        }
    }

    static bool StrokeNearPath(Stroke st, PointF[] eraser, float radius)
    {
        if (st == null || st.Points == null || st.Points.Length == 0) return false;
        double r2 = (double)radius * radius;
        var pts = st.Points;
        for (int ei = 0; ei < eraser.Length; ei++)
        {
            PointF ep = eraser[ei];
            if (!float.IsFinite(ep.X) || !float.IsFinite(ep.Y)) continue;
            if (pts.Length == 1)
            {
                double dx = pts[0].X - ep.X, dy = pts[0].Y - ep.Y;
                if (dx * dx + dy * dy <= r2) return true;
                continue;
            }
            for (int i = 0; i < pts.Length - 1; i++)
            {
                if (DistPointSegment(ep, pts[i], pts[i + 1]) <= r2) return true;
            }
        }
        for (int si = 0; si < pts.Length; si++)
        {
            PointF sp = pts[si];
            if (!float.IsFinite(sp.X) || !float.IsFinite(sp.Y)) continue;
            for (int ei = 0; ei < eraser.Length - 1; ei++)
            {
                if (DistPointSegment(sp, eraser[ei], eraser[ei + 1]) <= r2) return true;
            }
        }
        return false;
    }

    static double DistPointSegment(PointF p, PointF a, PointF b)
    {
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(a.X) || !float.IsFinite(a.Y) || !float.IsFinite(b.X) || !float.IsFinite(b.Y))
            return double.MaxValue;
        double abx = b.X - a.X, aby = b.Y - a.Y;
        double apx = p.X - a.X, apy = p.Y - a.Y;
        double len2 = abx * abx + aby * aby;
        double t = len2 <= 1e-9 ? 0.0 : Math.Clamp((apx * abx + apy * aby) / len2, 0.0, 1.0);
        double dx = apx - abx * t, dy = apy - aby * t;
        return dx * dx + dy * dy;
    }

    void TickAnim()
    {
        if (disposed) return;
        long now = Environment.TickCount64;
        string visibleText, layoutText;
        List<Stroke> showStrokes;
        List<Callout> showCallouts;
        float showScale, manualX, manualY, driftY = 0f;
        byte opacity = 255;
        Color color;
        bool bg, keepTicking = false, cardVisible, cardExiting;
        float hoverTarget;
        Bitmap diagramBmp = null;
        Rectangle diagramBounds = Rectangle.Empty;
        byte diagramAlpha = 0;

        lock (gate)
        {
            renderStrokes.Clear();
            if (strokes.Count > 0) renderStrokes.AddRange(strokes);
            renderCallouts.Clear();
            if (callouts.Count > 0) renderCallouts.AddRange(callouts);
            showStrokes = renderStrokes;
            showCallouts = renderCallouts;
            showScale = scale;
            manualX = manualCardX;
            manualY = manualCardY;
            color = cardColor;
            bg = cardBackground;
            cardVisible = hasCard && fullText.Length > 0;
            cardExiting = exiting;

            foreach (var st in showStrokes)
                if (now - st.CreatedAt < StrokeDurationMs(st) + 40) { keepTicking = true; break; }
            foreach (var co in showCallouts)
                if (now - co.CreatedAt < DrawMs + 120) { keepTicking = true; break; }

            if (exiting)
            {
                float outT = Math.Clamp((now - exitAt) / (float)ExitMs, 0f, 1f);
                if (outT >= 1f)
                {
                    hasCard = false;
                    cardPersistent = false;
                    exiting = false;
                    fullText = "";
                    lastResponse = "";
                    revealedChars = 0;
                    revealBaseChars = 0;
                    revealTotalMs = 0;
                    cardVisible = false;
                    cardExiting = false;
                }
                else
                {
                    opacity = (byte)Math.Round(255f * (1f - outT * outT));
                    driftY = -4f * outT;
                    keepTicking = true;
                }
            }
            else if (cardVisible)
            {
                float inT = Math.Clamp((now - enterAt) / (float)EnterMs, 0f, 1f);
                float easeIn = 1f - MathF.Pow(1f - inT, 3f);
                opacity = (byte)Math.Round(255f * easeIn);
                driftY = -6f * (1f - easeIn);
                if (inT < 1f) keepTicking = true;

                if (revealTotalMs > 0 && revealedChars < fullText.Length)
                {
                    float rt = Math.Clamp((now - revealStartAt) / (float)revealTotalMs, 0f, 1f);
                    float eased = 1f - (1f - rt) * (1f - rt);
                    int span = Math.Max(0, fullText.Length - revealBaseChars);
                    int target = revealBaseChars + (int)Math.Floor(span * eased);
                    if (target < revealedChars) target = revealedChars;
                    target = SafeRevealIndex(fullText, target);
                    revealedChars = Math.Clamp(target, 0, fullText.Length);
                    if (revealedChars < fullText.Length) keepTicking = true;
                }
                else
                {
                    revealedChars = fullText.Length;
                }
            }
            visibleText = cardVisible ? fullText[..Math.Clamp(revealedChars, 0, fullText.Length)] : "";
            layoutText = cardVisible ? fullText : "";
            hoverTarget = cardVisible && !cardExiting && cardHovered ? 1f : 0f;

            if (diagramVisible)
            {
                if (diagramExiting)
                {
                    float outT = Math.Clamp((now - diagramExitAt) / (float)DiagramExitMs, 0f, 1f);
                    if (outT >= 1f)
                    {
                        diagramVisible = false;
                        diagramExiting = false;
                        var dead = diagramBitmap;
                        diagramBitmap = null;
                        try { dead?.Dispose(); } catch { }
                    }
                    else
                    {
                        diagramAlpha = (byte)Math.Round(255f * (1f - outT * outT));
                        diagramBmp = diagramBitmap;
                        diagramBounds = diagramRect;
                        keepTicking = true;
                    }
                }
                else
                {
                    float inT = Math.Clamp((now - diagramEnterAt) / (float)DiagramEnterMs, 0f, 1f);
                    float easeIn = 1f - MathF.Pow(1f - inT, 3f);
                    diagramAlpha = (byte)Math.Round(255f * easeIn);
                    diagramBmp = diagramBitmap;
                    diagramBounds = diagramRect;
                    if (inT < 1f) keepTicking = true;
                }
            }
        }

        if (Math.Abs(hoverAlpha - hoverTarget) > 0.0005f)
        {
            hoverAlpha += (hoverTarget - hoverAlpha) * 0.30f;
            if (Math.Abs(hoverAlpha - hoverTarget) < 0.01f) hoverAlpha = hoverTarget;
            keepTicking = true;
        }

        bool anyOverlay = showStrokes.Count > 0 || showCallouts.Count > 0;
        if (anyOverlay) RenderOverlays(now, showStrokes, showCallouts);
        else HideOverlayWindow();

        if (layoutText.Length > 0)
        {
            RenderCard(now, visibleText, layoutText, showScale, manualX, manualY, opacity, driftY, color, bg, cardExiting, hoverAlpha);
        }
        else
        {
            HideCardWindow();
        }

        bool diagramActive = diagramBmp != null && diagramBounds.Width > 1 && diagramBounds.Height > 1;
        if (diagramActive && diagramAlpha > 0) RenderDiagram(diagramBmp, diagramBounds, diagramAlpha);
        else HideDiagramWindow();

        if (!anyOverlay && layoutText.Length == 0 && !diagramActive)
        {
            animTimer.Stop();
            StopHiResTimer();
            return;
        }
        if (!keepTicking && animTimer.Enabled)
        {
            animTimer.Stop();
            StopHiResTimer();
        }
    }

    void HideOverlayWindow()
    {
        if (window != null && !window.IsDisposed && window.Visible) window.Hide();
    }

    void HideDiagramWindow()
    {
        if (diagramWindow != null && !diagramWindow.IsDisposed && diagramWindow.Visible) diagramWindow.Hide();
    }

    void RenderDiagram(Bitmap bmp, Rectangle rect, byte opacity)
    {
        if (disposed || bmp == null) return;
        if (rect.Width <= 0 || rect.Height <= 0) return;
        try
        {
            if (diagramWindow != null && diagramWindow.IsDisposed) diagramWindow = null;
            diagramWindow ??= new LayerWindow();
            diagramWindow.Present(rect, g =>
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                if (bmp.Width == rect.Width && bmp.Height == rect.Height)
                {
                    g.DrawImageUnscaled(bmp, 0, 0);
                }
                else
                {
                    g.DrawImage(bmp, new Rectangle(0, 0, rect.Width, rect.Height), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel);
                }
            }, opacity);
            if (!diagramWindow.Visible) diagramWindow.Show();
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        catch { }
    }

    void HideCardWindow()
    {
        cardHovered = false;
        hoverAlpha = 0f;
        try { autoHide.Stop(); } catch { }
        if (dragZone != CardZone.None) CancelDrag();
        if (cardWindow != null && !cardWindow.IsDisposed && cardWindow.Visible) cardWindow.Hide();
    }

    (int Pw, int Ph, int ArrowLen, float Dpi) CalloutLayout(Callout co, Graphics g)
    {
        float dpi = LayerWindow.DpiScaleAt(co.Anchor.X, co.Anchor.Y);
        if (!float.IsFinite(dpi) || dpi <= 0f) dpi = 1f;
        if (co.HasLayout && Math.Abs(co.LayoutDpi - dpi) < 0.01f)
            return (co.LayoutPw, co.LayoutPh, co.LayoutArrowLen, co.LayoutDpi);
        var font = GetCalloutFont(16f * dpi);
        float maxW = Math.Max(120f, 420f * dpi);
        sharedFormat.Alignment = StringAlignment.Near;
        sharedFormat.LineAlignment = StringAlignment.Near;
        SizeF m = g.MeasureString(co.Text ?? "", font, (int)Math.Round(maxW), sharedFormat);
        if (!float.IsFinite(m.Width) || !float.IsFinite(m.Height)) m = SizeF.Empty;
        int padH = (int)Math.Round(18 * dpi);
        int badgeExtra = co.Step > 0 ? (int)Math.Round(30 * dpi) : 0;
        int pw = Math.Max((int)Math.Round(80 * dpi) + badgeExtra, (int)Math.Ceiling(m.Width) + padH * 2 + badgeExtra);
        int ph = Math.Max((int)Math.Round(40 * dpi), (int)Math.Ceiling(m.Height) + (int)Math.Round(20 * dpi));
        int arrowLen = co.WithArrow ? (int)Math.Round(58 * dpi) : 0;
        co.LayoutPw = pw; co.LayoutPh = ph; co.LayoutArrowLen = arrowLen; co.LayoutDpi = dpi; co.HasLayout = true;
        return (pw, ph, arrowLen, dpi);
    }

    static void CalloutPillRect(Callout co, int pw, int ph, int arrowLen, float cdpi, out int pillX, out int pillY, out bool placeRight, out Rectangle monWa)
    {
        var anchorPoint = ToScreenPoint(co.Anchor.X, co.Anchor.Y);
        monWa = Screen.FromPoint(anchorPoint).WorkingArea;
        int edge = (int)Math.Round(16 * cdpi);
        int gap = (int)Math.Round(8 * cdpi);
        placeRight = co.Anchor.X + arrowLen + pw < monWa.Right - edge;
        int px = placeRight
            ? ClampInt(co.Anchor.X + arrowLen + gap, int.MinValue, int.MaxValue)
            : ClampInt(co.Anchor.X - arrowLen - gap - pw, int.MinValue, int.MaxValue);
        pillX = Math.Clamp(px, monWa.Left + 10, Math.Max(monWa.Left + 10, monWa.Right - pw - 10));
        pillY = ClampInt(co.Anchor.Y - ph / 2f, monWa.Top + 10, Math.Max(monWa.Top + 10, monWa.Bottom - ph - 10));
    }

    (float Dpi, Font Face, SizeF Size) StrokeTextLayout(Stroke st)
    {
        if (st == null || st.Points == null || st.Points.Length == 0) return (1f, GetCalloutFont(15f), SizeF.Empty);
        PointF anchor = st.Points[0];
        float dpi = LayerWindow.DpiScaleAt(anchor.X, anchor.Y);
        if (!float.IsFinite(dpi) || dpi <= 0f) dpi = 1f;
        dpi = Math.Clamp(dpi, 0.5f, 4f);
        float px = float.IsFinite(st.FontPx) && st.FontPx > 0f ? st.FontPx : (st.Shape == "write" ? 24f : 15f);
        Font face = st.Shape == "write"
            ? GetHandFont(px * dpi)
            : GetCalloutFont(px * dpi, bold: st.Tier is "title" or "headline");
        string text = st.Text ?? "";
        if (text.Length == 0) return (dpi, face, SizeF.Empty);
        sharedFormat.Alignment = StringAlignment.Near;
        sharedFormat.LineAlignment = StringAlignment.Near;
        SizeF measured;
        try { measured = measureGraphics.MeasureString(text, face, new SizeF(4000f, 4000f), sharedFormat); }
        catch { measured = SizeF.Empty; }
        if (!float.IsFinite(measured.Width) || !float.IsFinite(measured.Height)) measured = SizeF.Empty;
        return (dpi, face, measured);
    }

    Rectangle ComputeOverlayBounds(List<Stroke> showStrokes, List<Callout> showCallouts)
    {
        var vs = SystemInformation.VirtualScreen;
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        void Include(double rx, double ry, double rw, double rh)
        {
            if (!double.IsFinite(rx) || !double.IsFinite(ry) || !double.IsFinite(rw) || !double.IsFinite(rh)) return;
            if (rw < 0) rw = 0;
            if (rh < 0) rh = 0;
            long l = (long)Math.Floor(rx);
            long t = (long)Math.Floor(ry);
            long r = (long)Math.Ceiling(rx + rw);
            long b = (long)Math.Ceiling(ry + rh);
            if (l < minX) minX = l;
            if (t < minY) minY = t;
            if (r > maxX) maxX = r;
            if (b > maxY) maxY = b;
        }

        foreach (var st in showStrokes)
        {
            if (st == null || st.Points == null || st.Points.Length == 0) continue;
            float unit = float.IsFinite(st.Unit) && st.Unit > 0f ? st.Unit : 1f;
            float pad = Math.Max(10f, st.Width * 2f + 16f * unit);
            if (st.Shape == "platter")
            {
                var pt = st.Points[0];
                if (float.IsFinite(pt.X) && float.IsFinite(pt.Y))
                {
                    float dpi = LayerWindow.DpiScaleAt(pt.X, pt.Y);
                    if (!float.IsFinite(dpi) || dpi <= 0f) dpi = 1f;
                    dpi = Math.Clamp(dpi, 0.5f, 4f);
                    float hw = 160f * unit * dpi + pad;
                    float hh = 56f * unit * dpi + pad;
                    Include(pt.X - hw, pt.Y - hh, hw * 2, hh * 2 + 8 * dpi);
                }
                continue;
            }
            if (st.Shape is "write" or "label")
            {
                var pt = st.Points[0];
                if (float.IsFinite(pt.X) && float.IsFinite(pt.Y))
                {
                    var layout = StrokeTextLayout(st);
                    float tp = Math.Max(8f, 6f * layout.Dpi);
                    Include(pt.X - tp, pt.Y - tp, layout.Size.Width + tp * 2, layout.Size.Height + tp * 2 + 2 * layout.Dpi);
                }
                continue;
            }
            foreach (var pt in st.Points)
            {
                if (!float.IsFinite(pt.X) || !float.IsFinite(pt.Y)) continue;
                Include(pt.X - pad, pt.Y - pad, pad * 2, pad * 2);
            }
            if (st.Shape == "badge" && st.StepNumber > 0)
            {
                var pt = st.Points[0];
                if (float.IsFinite(pt.X) && float.IsFinite(pt.Y))
                {
                    float dpi = LayerWindow.DpiScaleAt(pt.X, pt.Y);
                    if (!float.IsFinite(dpi) || dpi <= 0f) dpi = 1f;
                    float radius = 18f * unit * dpi + 8f * dpi;
                    Include(pt.X - radius, pt.Y - radius, radius * 2, radius * 2);
                }
            }
        }
        foreach (var co in showCallouts)
        {
            if (co == null) continue;
            var layout = CalloutLayout(co, measureGraphics);
            int pw = layout.Pw, ph = layout.Ph, arrowLen = layout.ArrowLen;
            float cdpi = float.IsFinite(layout.Dpi) && layout.Dpi > 0f ? layout.Dpi : 1f;
            CalloutPillRect(co, pw, ph, arrowLen, cdpi, out int pillX, out int pillY, out _, out _);
            int pad = (int)Math.Round(14 * cdpi);
            Include(pillX - pad, pillY - pad, pw + pad * 2, ph + pad * 2 + 4);
            int anchorPad = (int)Math.Round(28 * cdpi);
            Include(co.Anchor.X - anchorPad, co.Anchor.Y - anchorPad, anchorPad * 2, anchorPad * 2);
        }

        if (minX > maxX || minY > maxY) return Rectangle.Empty;
        long left = Math.Max(minX, (long)vs.Left);
        long top = Math.Max(minY, (long)vs.Top);
        long right = Math.Min(maxX, (long)vs.Right);
        long bottom = Math.Min(maxY, (long)vs.Bottom);
        if (right <= left || bottom <= top) return Rectangle.Empty;
        int x = (int)Math.Clamp(left, (long)int.MinValue, (long)int.MaxValue);
        int y = (int)Math.Clamp(top, (long)int.MinValue, (long)int.MaxValue);
        int w = (int)Math.Clamp(right - left, 1L, (long)int.MaxValue);
        int h = (int)Math.Clamp(bottom - top, 1L, (long)int.MaxValue);
        return new Rectangle(x, y, w, h);
    }

    void RenderOverlays(long now, List<Stroke> showStrokes, List<Callout> showCallouts)
    {
        if (disposed) return;
        try
        {
            if (window != null && window.IsDisposed) window = null;
            window ??= new LayerWindow();
            var bounds = ComputeOverlayBounds(showStrokes, showCallouts);
            if (bounds.Width < 1 || bounds.Height < 1)
            {
                if (window.Visible) window.Hide();
                return;
            }
            bool fast = Overlay.I != null && Overlay.I.IsFast;
            window.Present(bounds, g =>
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                foreach (var stroke in showStrokes) DrawStroke(g, stroke, now, bounds);
                foreach (var co in showCallouts) DrawCallout(g, co, now, bounds, fast);
            }, 255);
            if (!window.Visible) window.Show();
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        catch { }
    }

    void RenderCard(long now, string visibleText, string layoutText, float showScale, float manualX, float manualY,
        byte opacity, float driftY, Color color, bool bg, bool cardExiting, float hover)
    {
        if (disposed) return;
        if (layoutText.Length == 0) { HideCardWindow(); return; }
        if (!float.IsFinite(showScale) || showScale <= 0f) showScale = 1f;
        if (!float.IsFinite(driftY)) driftY = 0f;
        driftY = Math.Clamp(driftY, -200f, 200f);
        try
        {
            if (cardWindow != null && cardWindow.IsDisposed) cardWindow = null;
            cardWindow ??= new CardWindow(this);

            int cfgXl, cfgYl, cfgWl, cfgHl;
            bool locked;
            lock (gate)
            {
                cfgXl = cfgX;
                cfgYl = cfgY;
                cfgWl = cfgW;
                cfgHl = cfgH;
                locked = cfgLocked;
            }

            var vs = SystemInformation.VirtualScreen;
            bool hasManualX = float.IsFinite(manualX);
            bool hasManualY = float.IsFinite(manualY);
            bool useManual = hasManualX || hasManualY;
            bool useSaved = !useManual && HasSavedCardPosition(cfgXl, cfgYl);
            Rectangle wa;
            Point probe;
            if (useManual)
            {
                int mx = hasManualX ? ClampInt(manualX, vs.Left, Math.Max(vs.Left, vs.Right - 1)) : vs.Left + vs.Width / 2;
                int my = hasManualY ? ClampInt(manualY, vs.Top, Math.Max(vs.Top, vs.Bottom - 1)) : vs.Top + vs.Height / 2;
                probe = new Point(mx, my);
                wa = Screen.FromPoint(probe).WorkingArea;
            }
            else if (useSaved)
            {
                int savedW = cfgWl > 0 ? cfgWl : 520;
                int savedH = cfgHl > 0 ? cfgHl : 80;
                int px = ClampInt((double)cfgXl + savedW / 2.0, vs.Left, Math.Max(vs.Left, vs.Right - 1));
                int py = ClampInt((double)cfgYl + savedH / 2.0, vs.Top, Math.Max(vs.Top, vs.Bottom - 1));
                probe = new Point(px, py);
                wa = Screen.FromPoint(probe).WorkingArea;
            }
            else
            {
                wa = Screen.PrimaryScreen?.WorkingArea ?? vs;
                probe = new Point(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);
            }
            if (wa.Width <= 0 || wa.Height <= 0) wa = vs;

            float dpi = LayerWindow.DpiScaleAt(probe.X, probe.Y);
            if (!float.IsFinite(dpi) || dpi <= 0f)
            {
                try { dpi = cardWindow.DeviceDpi / 96f; } catch { dpi = 1f; }
            }
            if (!float.IsFinite(dpi) || dpi <= 0f) dpi = 1f;
            dpi = Math.Clamp(dpi, 0.5f, 4f);
            float s = showScale * dpi;
            if (!float.IsFinite(s) || s <= 0f) s = 1f;
            s = Math.Clamp(s, 0.4f, 4f);

            float fontPx = 16f * s;
            if (cachedCardFont == null || Math.Abs(cachedCardFontPx - fontPx) > 0.05f)
            {
                cachedCardFont?.Dispose();
                try { cachedCardFont = new Font("Segoe UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel); }
                catch { cachedCardFont = new Font(SystemFonts.DefaultFont.FontFamily, fontPx, FontStyle.Regular, GraphicsUnit.Pixel); }
                cachedCardFontPx = fontPx;
            }
            Font font = cachedCardFont;

            int padX = Math.Max(8, (int)Math.Round(24f * s));
            int padY = Math.Max(6, (int)Math.Round(14f * s));
            int minW = Math.Min(MinCardW, Math.Max(80, wa.Width - 8));
            int maxW = Math.Min(MaxCardW, Math.Max(minW, wa.Width - 8));
            int minH = Math.Min(MinCardH, Math.Max(32, wa.Height - 8));
            int maxH = Math.Min(MaxCardH, Math.Max(minH, wa.Height - 8));

            int cardW;
            if (!useManual && cfgWl > 0)
            {
                cardW = Math.Clamp(cfgWl, minW, maxW);
            }
            else
            {
                int autoMaxW = Math.Min(maxW, Math.Max(minW, (int)Math.Round(600f * s)));
                int innerMax = Math.Max(1, autoMaxW - padX * 2);
                sharedFormat.Alignment = StringAlignment.Near;
                sharedFormat.LineAlignment = StringAlignment.Near;
                SizeF m0 = measureGraphics.MeasureString(layoutText, font, innerMax, sharedFormat);
                if (!float.IsFinite(m0.Width) || !float.IsFinite(m0.Height)) m0 = SizeF.Empty;
                int contentW = (int)Math.Ceiling(m0.Width) + 4;
                cardW = Math.Min(autoMaxW, Math.Max(minW, contentW + padX * 2));
            }
            cardW = Math.Clamp(cardW, minW, maxW);
            int innerW = Math.Max(1, cardW - padX * 2);
            sharedFormat.Alignment = StringAlignment.Near;
            sharedFormat.LineAlignment = StringAlignment.Near;
            SizeF measured = measureGraphics.MeasureString(layoutText, font, innerW, sharedFormat);
            if (!float.IsFinite(measured.Width) || !float.IsFinite(measured.Height)) measured = SizeF.Empty;
            int cardH;
            if (!useManual && cfgHl > 0)
            {
                cardH = Math.Clamp(cfgHl, minH, maxH);
            }
            else
            {
                cardH = Math.Max(minH, (int)Math.Ceiling(measured.Height) + padY * 2 + 4);
                cardH = Math.Clamp(cardH, minH, maxH);
            }
            bool singleLine = !layoutText.Contains('\n') && measured.Height <= font.Height * 1.45f;

            int margin = (int)Math.Round(44f * s);
            int x, y;
            if (useManual)
            {
                x = hasManualX ? ClampInt(manualX, wa.Left, Math.Max(wa.Left, wa.Right - 1)) : wa.Left + (wa.Width - cardW) / 2;
                y = hasManualY ? ClampInt(manualY, wa.Top, Math.Max(wa.Top, wa.Bottom - 1)) : wa.Bottom - cardH - margin;
            }
            else if (useSaved)
            {
                x = cfgXl;
                y = cfgYl;
            }
            else
            {
                x = wa.Left + (wa.Width - cardW) / 2;
                y = wa.Bottom - cardH - margin;
            }
            int maxX = Math.Max(wa.Left, wa.Right - cardW);
            int maxY = Math.Max(wa.Top, wa.Bottom - cardH);
            x = Math.Clamp(x, wa.Left, maxX);
            y = Math.Clamp(y, wa.Top, maxY);
            int drift = ClampInt(driftY, -200, 200);
            if (drift != 0) y = Math.Clamp(y + drift, wa.Top, maxY);
            var rect = new Rectangle(x, y, Math.Max(1, cardW), Math.Max(1, cardH));
            int radius = Math.Min(Math.Max(4, (int)Math.Round(18f * s)), Math.Min(rect.Width, rect.Height) / 2);
            if (radius < 1) radius = 1;

            lock (gate)
            {
                lastCardRect = rect;
                lastCardScale = s;
            }

            bool fast = Overlay.I != null && Overlay.I.IsFast;
            float hoverLocal = cardExiting ? 0f : hover;
            cardWindow.Present(rect, g =>
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                var localRect = new Rectangle(0, 0, rect.Width, rect.Height);
                if (bg)
                {
                    using var path = RoundedRect(localRect, radius);
                    int bgA = (int)Math.Round(209f * (opacity / 255f));
                    using var back = new SolidBrush(Color.FromArgb(Math.Clamp(bgA, 0, 255), 16, 18, 22));
                    g.FillPath(back, path);
                    int hairA = (int)Math.Round((fast ? 85f : 38f) * (opacity / 255f));
                    Color hairCol = fast ? Color.FromArgb(Math.Clamp(hairA, 0, 255), 255, 226, 133) : Color.FromArgb(Math.Clamp(hairA, 0, 255), 255, 255, 255);
                    var insetRect = Rectangle.Inflate(localRect, -1, -1);
                    if (insetRect.Width > 2 && insetRect.Height > 2)
                    {
                        using var hairPath = RoundedRect(insetRect, Math.Max(1, radius - 1));
                        using var hairPen = new Pen(hairCol, Math.Max(1f, 1f * s));
                        g.DrawPath(hairPen, hairPath);
                    }
                }
                if (visibleText.Length > 0)
                {
                    var textRect = new RectangleF(padX, padY, Math.Max(1, rect.Width - padX * 2), Math.Max(1, rect.Height - padY * 2));
                    sharedFormat.Alignment = singleLine ? StringAlignment.Center : StringAlignment.Near;
                    sharedFormat.LineAlignment = StringAlignment.Center;
                    using var brush = new SolidBrush(WithAlpha(color, opacity));
                    g.SetClip(textRect);
                    if (!bg)
                    {
                        using var shadowBrush = new SolidBrush(Color.FromArgb(Math.Clamp((int)(opacity * 0.55f), 0, 255), 0, 0, 0));
                        g.DrawString(visibleText, font, shadowBrush, new RectangleF(textRect.X, textRect.Y + 1.2f * s, textRect.Width, textRect.Height), sharedFormat);
                    }
                    g.DrawString(visibleText, font, brush, textRect, sharedFormat);
                    g.ResetClip();
                }
                if (hoverLocal > 0.01f && bg && opacity > 20)
                {
                    int chromeA = (int)Math.Round(Math.Clamp(hoverLocal, 0f, 1f) * 150f * (opacity / 255f));
                    float chrome = CardChromeScale(s, rect.Width, rect.Height);
                    float closeSize = Math.Clamp(26f * chrome, 18f, 64f);
                    float inset = Math.Clamp(8f * chrome, 4f, 32f);
                    float cx = rect.Width - inset - closeSize / 2f;
                    float cy = inset + closeSize / 2f;
                    using var chromePen = new Pen(Color.FromArgb(Math.Clamp(chromeA, 0, 255), 255, 255, 255), Math.Max(1f, 1.5f * chrome))
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round
                    };
                    float arm = closeSize * 0.22f;
                    g.DrawLine(chromePen, cx - arm, cy - arm, cx + arm, cy + arm);
                    g.DrawLine(chromePen, cx - arm, cy + arm, cx + arm, cy - arm);
                    if (!locked)
                    {
                        float gripInset = inset;
                        float gx = rect.Width - gripInset;
                        float gy = rect.Height - gripInset;
                        float step = Math.Max(3f, 4.5f * chrome);
                        using var gripPen = new Pen(Color.FromArgb(Math.Clamp((int)(chromeA * 0.9f), 0, 255), 255, 255, 255), Math.Max(1f, 1.6f * chrome))
                        {
                            StartCap = LineCap.Round,
                            EndCap = LineCap.Round
                        };
                        for (int i = 0; i < 3; i++)
                        {
                            float off = i * step;
                            g.DrawLine(gripPen, gx - off, gy - step * 0.2f, gx - step * 0.2f, gy - off);
                        }
                    }
                    else
                    {
                        float lw = 12f * chrome, lh = 9f * chrome;
                        float lx = rect.Width - inset - lw, ly = rect.Height - inset - lh;
                        using var lockPen = new Pen(Color.FromArgb(Math.Clamp(chromeA, 0, 255), 255, 255, 255), Math.Max(1f, 1.4f * chrome))
                        {
                            StartCap = LineCap.Round,
                            EndCap = LineCap.Round
                        };
                        using var lockBrush = new SolidBrush(Color.FromArgb(Math.Clamp((int)(chromeA * 0.5f), 0, 255), 255, 255, 255));
                        g.FillRectangle(lockBrush, lx, ly + lh * 0.45f, lw, lh * 0.55f);
                        g.DrawArc(lockPen, lx + lw * 0.2f, ly, lw * 0.6f, lh * 0.9f, 180, 180);
                    }
                }
            }, 255);

            cardWindow.SetRoundedRegion(rect.Width, rect.Height, radius);
            cardWindow.SetClickThrough(!bg);
            if (!cardWindow.Visible) cardWindow.Show();
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        catch { }
    }

    static int StrokeDurationMs(Stroke st)
    {
        if (st == null) return DrawMs;
        if (st.Shape is "pen" or "marker" or "freehand")
        {
            int count = st.Points?.Length ?? 0;
            // ~800 points per second progressive draw-in, bounded so huge strokes still finish promptly.
            return Math.Clamp((int)Math.Round(count / 0.8), 90, 6000);
        }
        if (st.Shape == "write")
        {
            int len = st.Text?.Length ?? 0;
            return Math.Clamp(len * 22, 180, 1200);
        }
        return DrawMs;
    }

    void DrawStroke(Graphics g, Stroke st, long now, Rectangle bounds)
    {
        if (st == null || st.Points == null || st.Points.Length == 0) return;
        int duration = StrokeDurationMs(st);
        float p = duration <= 0 ? 1f : Math.Clamp((now - st.CreatedAt) / (float)duration, 0f, 1f);
        bool linearInk = st.Shape is "pen" or "marker" or "freehand";
        float ease = linearInk ? p : 1f - MathF.Pow(1f - p, 3f);
        if (ease <= 0f) return;
        float unit = float.IsFinite(st.Unit) && st.Unit > 0f ? st.Unit : 1f;
        Color baseColor = st.Color;

        if (st.Shape == "badge" && st.StepNumber > 0)
        {
            DrawStepBadgeStroke(g, st, bounds, ease);
            return;
        }

        var local = new PointF[st.Points.Length];
        for (int i = 0; i < st.Points.Length; i++)
        {
            PointF pt = st.Points[i];
            if (!float.IsFinite(pt.X) || !float.IsFinite(pt.Y))
            {
                local[i] = new PointF(bounds.Left, bounds.Top);
                continue;
            }
            local[i] = new PointF(pt.X - bounds.Left, pt.Y - bounds.Top);
        }

        if (st.Shape == "platter")
        {
            DrawPlatterStroke(g, st, local[0], ease, unit, baseColor);
            return;
        }
        if (st.Shape is "write" or "label")
        {
            DrawTextStroke(g, st, local[0], ease, baseColor);
            return;
        }

        if (st.Shape == "bracket")
        {
            int groups = local.Length / 3;
            for (int gi = 0; gi < groups; gi++)
            {
                float gp = Math.Clamp((ease - gi * 0.12f) / 0.64f, 0f, 1f);
                if (gp <= 0f) continue;
                var bpts = new[] { local[gi * 3], local[gi * 3 + 1], local[gi * 3 + 2] };
                DrawPolyline(g, bpts, false, false, baseColor, st.Width, gp, st.Marker, unit);
            }
            return;
        }

        if (st.Shape == "cross")
        {
            if (local.Length >= 4)
            {
                DrawPolyline(g, new[] { local[0], local[1] }, false, false, baseColor, st.Width, ease, st.Marker, unit);
                DrawPolyline(g, new[] { local[2], local[3] }, false, false, baseColor, st.Width, ease, st.Marker, unit);
            }
            return;
        }

        if (st.Fill)
        {
            using var fillPath = new GraphicsPath();
            fillPath.AddPolygon(local);
            int fa = (int)Math.Round((st.FillAlpha > 0 ? st.FillAlpha : 90) * ease);
            fa = Math.Clamp(fa, 0, 255);
            using var fillBrush = new SolidBrush(WithAlpha(baseColor, fa));
            g.FillPath(fillBrush, fillPath);
            using var borderPen = new Pen(WithAlpha(baseColor, Math.Clamp((int)(fa * 0.9f), 0, 255)), Math.Max(1f, st.Width * 0.7f))
            {
                LineJoin = LineJoin.Round
            };
            g.DrawPath(borderPen, fillPath);
            return;
        }

        if (st.Shape == "arrow")
        {
            DrawArrowStroke(g, local, st, ease, baseColor, unit);
            return;
        }

        var partial = PartialPoints(local, st.Closed, ease);
        if (partial.Length < 2) return;
        bool fullClosed = st.Closed && ease >= 0.999f;
        DrawPolyline(g, partial, fullClosed, st.Smooth, baseColor, st.Width, 1f, st.Marker, unit);
        if (linearInk && p < 0.999f)
        {
            PointF tip = partial[partial.Length - 1];
            if (float.IsFinite(tip.X) && float.IsFinite(tip.Y))
            {
                float nibR = Math.Max(2.5f, st.Width * (st.Marker ? 0.42f : 0.62f));
                int nibAlpha = st.Marker ? Math.Clamp(baseColor.A + 45, 90, 230) : Math.Clamp(baseColor.A == 0 ? 255 : baseColor.A, 0, 255);
                using (var nibBrush = new SolidBrush(WithAlpha(baseColor, nibAlpha)))
                    g.FillEllipse(nibBrush, tip.X - nibR, tip.Y - nibR, nibR * 2f, nibR * 2f);
                using (var nibPen = new Pen(Color.FromArgb(185, 255, 255, 255), Math.Max(1f, nibR * 0.32f)))
                    g.DrawEllipse(nibPen, tip.X - nibR, tip.Y - nibR, nibR * 2f, nibR * 2f);
            }
        }
    }

    void DrawPlatterStroke(Graphics g, Stroke st, PointF center, float ease, float unit, Color baseColor)
    {
        if (st == null || !float.IsFinite(center.X) || !float.IsFinite(center.Y)) return;
        PointF screen = st.Points[0];
        float dpi = LayerWindow.DpiScaleAt(screen.X, screen.Y);
        if (!float.IsFinite(dpi) || dpi <= 0f) dpi = 1f;
        dpi = Math.Clamp(dpi, 0.5f, 4f);
        float hw = 160f * unit * dpi;
        float hh = 56f * unit * dpi;
        if (!float.IsFinite(hw) || !float.IsFinite(hh) || hw < 1f || hh < 1f) return;
        var rect = new RectangleF(center.X - hw, center.Y - hh, hw * 2f, hh * 2f);
        float radius = Math.Clamp(12f * unit * dpi, 2f, Math.Min(rect.Width, rect.Height) / 2f);
        int fillAlpha = Math.Clamp((int)Math.Round((st.FillAlpha > 0 ? st.FillAlpha : 217) * ease), 0, 255);
        using (var shadow = RoundedRect(new RectangleF(rect.X, rect.Y + 4f * dpi, rect.Width, rect.Height), radius))
        using (var sb = new SolidBrush(Color.FromArgb(Math.Clamp((int)(fillAlpha * 0.28f), 0, 255), 0, 0, 0)))
            g.FillPath(sb, shadow);
        using (var path = RoundedRect(rect, radius))
        {
            using var fill = new SolidBrush(WithAlpha(Color.FromArgb(255, baseColor.R, baseColor.G, baseColor.B), fillAlpha));
            g.FillPath(fill, path);
            using var hair = new Pen(Color.FromArgb(Math.Clamp((int)(fillAlpha * 0.35f), 0, 255), 255, 255, 255), Math.Max(1f, dpi));
            g.DrawPath(hair, path);
        }
    }

    void DrawTextStroke(Graphics g, Stroke st, PointF anchor, float ease, Color baseColor)
    {
        if (st == null || string.IsNullOrEmpty(st.Text)) return;
        if (!float.IsFinite(anchor.X) || !float.IsFinite(anchor.Y)) return;
        var layout = StrokeTextLayout(st);
        string text = st.Text;
        int alpha = Math.Clamp((int)Math.Round(255f * Math.Clamp(ease, 0f, 1f)), 0, 255);
        alpha = Math.Clamp((int)Math.Round(alpha * (baseColor.A / 255f)), 0, 255);
        if (st.Shape == "write")
        {
            int chars = Math.Clamp((int)Math.Ceiling(text.Length * Math.Clamp(ease, 0f, 1f)), 0, text.Length);
            chars = SafeRevealIndex(text, chars);
            if (chars <= 0) return;
            text = text[..chars];
        }
        if (text.Length == 0) return;
        sharedFormat.Alignment = StringAlignment.Near;
        sharedFormat.LineAlignment = StringAlignment.Near;
        float shadowOff = Math.Max(1f, 1.4f * layout.Dpi);
        using (var shadow = new SolidBrush(Color.FromArgb(Math.Clamp((int)(alpha * 0.55f), 0, 255), 0, 0, 0)))
            g.DrawString(text, layout.Face, shadow, new PointF(anchor.X, anchor.Y + shadowOff), sharedFormat);
        using (var brush = new SolidBrush(WithAlpha(baseColor, alpha)))
            g.DrawString(text, layout.Face, brush, new PointF(anchor.X, anchor.Y), sharedFormat);
    }

    void DrawPolyline(Graphics g, PointF[] pts, bool closed, bool smooth, Color color, float width, float progress, bool marker, float unit)
    {
        if (pts == null || pts.Length < 2) return;
        float pr = float.IsFinite(progress) ? Math.Clamp(progress, 0f, 1f) : 1f;
        if (pr <= 0f) return;
        var drawPts = pr >= 0.999f ? pts : PartialPoints(pts, closed, pr);
        if (drawPts.Length < 2) return;
        bool drawClosed = closed && pr >= 0.999f;
        GraphicsPath BuildPath()
        {
            if (smooth && drawPts.Length >= 3) return BuildSmoothPath(drawPts, drawClosed);
            var path = new GraphicsPath();
            if (drawClosed) path.AddPolygon(drawPts);
            else path.AddLines(drawPts);
            return path;
        }
        using var path = BuildPath();
        float w = Math.Max(1f, float.IsFinite(width) ? width : 3.6f);
        float u = Math.Max(0.4f, float.IsFinite(unit) ? unit : 1f);
        int shadowA = marker ? 40 : 90;
        int glowA = marker ? 24 : 48;
        using (var shadowPen = new Pen(Color.FromArgb(shadowA, 0, 0, 0), w + (marker ? 2.5f : 4.5f) * u) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            g.DrawPath(shadowPen, path);
        using (var glowPen = new Pen(WithAlpha(color, glowA), w + (marker ? 4f : 7f) * u) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            g.DrawPath(glowPen, path);
        int mainAlpha = marker ? Math.Clamp(color.A < 1 ? 0x59 : (int)color.A, 1, 255) : Math.Clamp((int)color.A, 0, 255);
        using (var mainPen = new Pen(WithAlpha(color, mainAlpha), w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            g.DrawPath(mainPen, path);
    }

    void DrawArrowStroke(Graphics g, PointF[] local, Stroke st, float ease, Color color, float unit)
    {
        if (local == null || local.Length < 2) return;
        var shaft = PartialPoints(local, false, ease);
        if (shaft.Length >= 2)
        {
            using var path = BuildSmoothPath(shaft, false);
            float w = Math.Max(1f, st.Width);
            using (var shadowPen = new Pen(Color.FromArgb(95, 0, 0, 0), w + 4.5f * unit) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawPath(shadowPen, path);
            using (var glowPen = new Pen(WithAlpha(color, 52), w + 7f * unit) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawPath(glowPen, path);
            int shaftAlpha = st.Marker ? Math.Clamp(color.A < 1 ? 0x59 : (int)color.A, 1, 255) : Math.Clamp((int)color.A, 0, 255);
            using (var mainPen = new Pen(WithAlpha(color, shaftAlpha), w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawPath(mainPen, path);
        }
        if (ease > 0.5f)
        {
            float headT = Math.Clamp((ease - 0.5f) / 0.5f, 0f, 1f);
            PointF end = shaft.Length >= 1 ? shaft[shaft.Length - 1] : local[local.Length - 1];
            PointF prev = shaft.Length >= 2 ? shaft[shaft.Length - 2] : local[0];
            float dx = end.X - prev.X, dy = end.Y - prev.Y;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len > 0.001f)
            {
                dx /= len;
                dy /= len;
                int headAlpha = st.Marker ? Math.Clamp((color.A < 1 ? 0x59 : color.A) + 12, 1, 255) : Math.Clamp(color.A == 0 ? 255 : color.A, 0, 255);
                DrawArrowhead(g, end, dx, dy, 14f * unit * headT + 2f, 7.5f * unit * headT + 1f, color, headAlpha);
            }
        }
    }

    static void DrawArrowhead(Graphics g, PointF tip, float dirX, float dirY, float length, float halfWidth, Color color, int alpha)
    {
        if (!float.IsFinite(tip.X) || !float.IsFinite(tip.Y)) return;
        if (!float.IsFinite(dirX) || !float.IsFinite(dirY)) return;
        if (!float.IsFinite(length) || !float.IsFinite(halfWidth)) return;
        if (length <= 0.5f || halfWidth <= 0.5f) return;
        float bx = tip.X - dirX * length;
        float by = tip.Y - dirY * length;
        float px = -dirY, py = dirX;
        PointF left = new(bx + px * halfWidth, by + py * halfWidth);
        PointF right = new(bx - px * halfWidth, by - py * halfWidth);
        PointF notch = new(bx + dirX * length * 0.22f, by + dirY * length * 0.22f);
        PointF c1L = new(tip.X + (left.X - tip.X) * 0.34f - dirX * length * 0.05f, tip.Y + (left.Y - tip.Y) * 0.34f - dirY * length * 0.05f);
        PointF c2L = new(left.X + dirX * length * 0.12f, left.Y + dirY * length * 0.12f);
        PointF c1R = new(tip.X + (right.X - tip.X) * 0.34f - dirX * length * 0.05f, tip.Y + (right.Y - tip.Y) * 0.34f - dirY * length * 0.05f);
        PointF c2R = new(right.X + dirX * length * 0.12f, right.Y + dirY * length * 0.12f);
        int a = Math.Clamp(alpha, 0, 255);
        using (var shadowPath = TaperedArrowPath(tip, left, notch, right, c1L, c2L, c1R, c2R, 2f))
        using (var sb = new SolidBrush(Color.FromArgb(Math.Clamp((int)(a * 0.35f), 0, 255), 0, 0, 0)))
            g.FillPath(sb, shadowPath);
        using (var headPath = TaperedArrowPath(tip, left, notch, right, c1L, c2L, c1R, c2R, 0f))
        {
            using (var gb = new SolidBrush(WithAlpha(color, Math.Clamp(a / 3, 0, 255)))) g.FillPath(gb, headPath);
            using (var b = new SolidBrush(WithAlpha(color, a))) g.FillPath(b, headPath);
            using var pen = new Pen(WithAlpha(color, a), 1f) { LineJoin = LineJoin.Round };
            g.DrawPath(pen, headPath);
        }
    }

    static GraphicsPath TaperedArrowPath(PointF tip, PointF left, PointF notch, PointF right,
        PointF c1L, PointF c2L, PointF c1R, PointF c2R, float offsetY)
    {
        PointF Shift(PointF p) => new PointF(p.X, p.Y + offsetY);
        var path = new GraphicsPath();
        PointF t = Shift(tip), l = Shift(left), n = Shift(notch), r = Shift(right);
        path.AddBezier(t, Shift(c1L), Shift(c2L), l);
        path.AddLine(l, n);
        path.AddLine(n, r);
        path.AddBezier(r, Shift(c2R), Shift(c1R), t);
        path.CloseFigure();
        return path;
    }

    void DrawStepBadgeStroke(Graphics g, Stroke st, Rectangle bounds, float ease)
    {
        PointF c = st.Points[0];
        if (!float.IsFinite(c.X) || !float.IsFinite(c.Y)) return;
        float lx = c.X - bounds.Left;
        float ly = c.Y - bounds.Top;
        float dpi = LayerWindow.DpiScaleAt(c.X, c.Y);
        if (!float.IsFinite(dpi) || dpi <= 0f) dpi = 1f;
        float unit = float.IsFinite(st.Unit) && st.Unit > 0f ? st.Unit : 1f;
        float radius = 18f * unit * dpi * (0.6f + 0.4f * ease);
        if (radius < 1f) return;
        int a = (int)Math.Round(245f * ease);
        Color color = st.Color;
        using (var sb = new SolidBrush(Color.FromArgb(Math.Clamp((int)(a * 0.35f), 0, 255), 0, 0, 0)))
            g.FillEllipse(sb, lx - radius, ly - radius + 2f * dpi, radius * 2, radius * 2);
        using (var gb = new SolidBrush(WithAlpha(color, Math.Clamp(a / 4, 0, 255))))
            g.FillEllipse(gb, lx - radius - 4f * dpi, ly - radius - 4f * dpi, radius * 2 + 8f * dpi, radius * 2 + 8f * dpi);
        using (var b = new SolidBrush(WithAlpha(color, a)))
            g.FillEllipse(b, lx - radius, ly - radius, radius * 2, radius * 2);
        using (var pen = new Pen(Color.FromArgb(Math.Clamp((int)(a * 0.5f), 0, 255), 255, 255, 255), Math.Max(1f, 1.3f * dpi)))
            g.DrawEllipse(pen, lx - radius, ly - radius, radius * 2, radius * 2);
        var font = GetCalloutFont(Math.Clamp(radius * 0.95f, 9f, 48f), bold: true);
        sharedFormat.Alignment = StringAlignment.Center;
        sharedFormat.LineAlignment = StringAlignment.Center;
        using var tb = new SolidBrush(WithAlpha(Color.White, a));
        g.DrawString(st.StepNumber.ToString(), font, tb, new RectangleF(lx - radius, ly - radius, radius * 2, radius * 2), sharedFormat);
        sharedFormat.Alignment = StringAlignment.Near;
        sharedFormat.LineAlignment = StringAlignment.Near;
    }

    static PointF QuadraticPoint(PointF p0, PointF p1, PointF p2, float t)
    {
        float u = 1f - t;
        float x = u * u * p0.X + 2f * u * t * p1.X + t * t * p2.X;
        float y = u * u * p0.Y + 2f * u * t * p1.Y + t * t * p2.Y;
        if (!float.IsFinite(x)) x = p2.X;
        if (!float.IsFinite(y)) y = p2.Y;
        return new PointF(x, y);
    }

    void DrawCallout(Graphics g, Callout co, long now, Rectangle bounds, bool fast)
    {
        if (co == null) return;
        float p = Math.Clamp((now - co.CreatedAt) / (float)(DrawMs + 80), 0f, 1f);
        float ease = 1f - MathF.Pow(1f - p, 3f);
        int a = (int)Math.Round(250f * ease);
        if (a <= 0) return;
        var layout = CalloutLayout(co, measureGraphics);
        int pw = layout.Pw, ph = layout.Ph, arrowLen = layout.ArrowLen;
        float cdpi = float.IsFinite(layout.Dpi) && layout.Dpi > 0f ? layout.Dpi : 1f;
        CalloutPillRect(co, pw, ph, arrowLen, cdpi, out int pillX, out int pillY, out bool placeRight, out _);
        int localPillX = pillX - bounds.Left;
        int localPillY = pillY - bounds.Top;
        float tipX = co.Anchor.X - bounds.Left;
        float tipY = co.Anchor.Y - bounds.Top;
        int gap = (int)Math.Round(8 * cdpi);

        if (co.WithArrow)
        {
            float startX = placeRight ? localPillX - gap : localPillX + pw + gap;
            float startY = localPillY + ph / 2f;
            float endX = tipX;
            float endY = tipY;
            float dx = endX - startX, dy = endY - startY;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            float curve = Math.Min(16f * cdpi, dist * 0.14f) * (placeRight ? -1f : 1f);
            float nx = dist > 0.001f ? -dy / dist : 0f;
            float ny = dist > 0.001f ? dx / dist : 0f;
            PointF p0 = new(startX, startY);
            PointF pc = new((startX + endX) * 0.5f + nx * curve, (startY + endY) * 0.5f + ny * curve);
            PointF p2 = new(endX, endY);
            int samples = 18;
            int count = Math.Max(2, (int)Math.Ceiling(samples * ease) + 1);
            var pts = new PointF[count];
            for (int i = 0; i < count; i++)
            {
                float t = ease * (i / (float)(count - 1));
                pts[i] = QuadraticPoint(p0, pc, p2, t);
            }
            Color arrowBase = fast ? Color.FromArgb(255, 214, 96) : MarkerBlue;
            float aw = 3.6f * cdpi;
            using (var shadowPen = new Pen(Color.FromArgb(95, 0, 0, 0), aw + 4f * cdpi) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(shadowPen, pts);
            using (var glowPen = new Pen(WithAlpha(arrowBase, 55), aw + 6.5f * cdpi) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(glowPen, pts);
            using (var mainPen = new Pen(WithAlpha(arrowBase, Math.Min(255, a + 5)), aw) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(mainPen, pts);
            if (ease > 0.45f)
            {
                float headT = Math.Clamp((ease - 0.45f) / 0.55f, 0f, 1f);
                PointF end = pts[pts.Length - 1];
                PointF prev = pts.Length >= 2 ? pts[pts.Length - 2] : p0;
                float hdx = end.X - prev.X, hdy = end.Y - prev.Y;
                float hl = MathF.Sqrt(hdx * hdx + hdy * hdy);
                if (hl > 0.001f)
                {
                    hdx /= hl;
                    hdy /= hl;
                    DrawArrowhead(g, end, hdx, hdy, 13f * cdpi * (0.5f + 0.5f * headT), 7f * cdpi * (0.5f + 0.5f * headT), arrowBase, Math.Min(255, a + 5));
                }
            }
        }

        var pr = new Rectangle(localPillX, localPillY, pw, ph);
        int radius = Math.Min(ph / 2, Math.Max(4, (int)Math.Round(20 * cdpi)));
        for (int layer = 3; layer >= 1; layer--)
        {
            int grow = (int)Math.Round(layer * 2.2f * cdpi);
            int sa = (int)Math.Round((layer == 3 ? 22f : layer == 2 ? 34f : 50f) * (a / 250f));
            var shRect = new Rectangle(pr.X - grow, pr.Y - grow + (int)Math.Round(layer * 1.2f * cdpi), pr.Width + grow * 2, pr.Height + grow * 2);
            if (shRect.Width <= 0 || shRect.Height <= 0) continue;
            using var sp = RoundedRect(shRect, radius + grow);
            using var sb = new SolidBrush(Color.FromArgb(Math.Clamp(sa, 0, 255), 0, 0, 0));
            g.FillPath(sb, sp);
        }
        using (var pp = RoundedRect(pr, radius))
        {
            using var pb = new SolidBrush(Color.FromArgb(Math.Clamp((int)Math.Round(230f * (a / 250f)), 0, 255), 16, 18, 22));
            g.FillPath(pb, pp);
            Color hair = fast
                ? Color.FromArgb(Math.Clamp((int)(Math.Min(220, a) * 0.6f), 0, 255), 255, 226, 133)
                : Color.FromArgb(Math.Clamp((int)(42f * (a / 250f)), 0, 255), 255, 255, 255);
            using var hairPen = new Pen(hair, Math.Max(1f, 1f * cdpi));
            var inset = new Rectangle(pr.X + 1, pr.Y + 1, Math.Max(1, pr.Width - 2), Math.Max(1, pr.Height - 2));
            using var hp = RoundedRect(inset, Math.Max(1, radius - 1));
            g.DrawPath(hairPen, hp);
        }

        int padH = (int)Math.Round(18 * cdpi);
        int badgeExtra = co.Step > 0 ? (int)Math.Round(30 * cdpi) : 0;
        if (co.Step > 0)
        {
            float bd = 22f * cdpi;
            float bx = pr.X + padH;
            float by = pr.Y + (pr.Height - bd) / 2f;
            using (var bb = new SolidBrush(WithAlpha(fast ? Color.FromArgb(255, 214, 96) : MarkerBlue, Math.Min(255, a + 5))))
                g.FillEllipse(bb, bx, by, bd, bd);
            var bf = GetCalloutFont(Math.Clamp(13f * cdpi, 9f, 40f), bold: true);
            sharedFormat.Alignment = StringAlignment.Center;
            sharedFormat.LineAlignment = StringAlignment.Center;
            using var btb = new SolidBrush(WithAlpha(Color.White, Math.Min(255, a + 5)));
            g.DrawString(co.Step.ToString(), bf, btb, new RectangleF(bx, by, bd, bd), sharedFormat);
        }
        sharedFormat.Alignment = StringAlignment.Center;
        sharedFormat.LineAlignment = StringAlignment.Center;
        int padV = (int)Math.Round(9 * cdpi);
        var textRect = new RectangleF(pr.X + padH + badgeExtra, pr.Y + padV, Math.Max(1, pr.Width - padH * 2 - badgeExtra), Math.Max(1, pr.Height - padV * 2));
        using var tb = new SolidBrush(WithAlpha(Color.White, Math.Min(255, a + 5)));
        Font cfont = GetCalloutFont(16f * cdpi);
        g.DrawString(co.Text ?? "", cfont, tb, textRect, sharedFormat);
        sharedFormat.Alignment = StringAlignment.Near;
        sharedFormat.LineAlignment = StringAlignment.Near;
    }

    static Stroke MakeStroke(string shape, Color color, bool marker, float size, PointF c, long now)
    {
        float unit = Math.Clamp(float.IsFinite(size) ? size : 1f, 0.4f, 3f);
        float r = unit * 64f;
        Color strokeColor = marker ? WithAlpha(color, color.A < 255 ? color.A : 0x59) : color;
        var st = new Stroke
        {
            Shape = shape,
            Color = strokeColor,
            Marker = marker,
            Unit = unit,
            Width = marker ? 18f : 3.6f,
            CreatedAt = now
        };
        string badgeText = "";
        if (shape.StartsWith("step", StringComparison.Ordinal)) badgeText = shape[4..].Trim();
        else if (shape.StartsWith("badge", StringComparison.Ordinal)) badgeText = shape[5..].Trim();
        else if (int.TryParse(shape, out _)) badgeText = shape;
        if (badgeText.Length > 0 && int.TryParse(badgeText, out int stepNum) && stepNum > 0)
        {
            st.Shape = "badge";
            st.StepNumber = Math.Clamp(stepNum, 1, 99);
            st.Points = [c];
            st.Width = 2f;
            st.Marker = false;
            return st;
        }
        switch (shape)
        {
            case "platter":
            {
                st.Points = [c];
                st.Width = 2f;
                st.Marker = false;
                st.Color = color;
                st.FillAlpha = color.A < 255 ? color.A : 217;
                return st;
            }
            case "circle":
            case "ellipse":
            {
                var pts = new List<PointF>(48);
                const int count = 48;
                for (int i = 0; i < count; i++)
                {
                    double a = i * Math.PI * 2.0 / count;
                    float wob = 1f + 0.008f * MathF.Sin((float)a * 3f);
                    pts.Add(new PointF(c.X + (float)Math.Cos(a) * r * 1.45f * wob, c.Y + (float)Math.Sin(a) * r * wob));
                }
                st.Points = pts.ToArray();
                st.Closed = true;
                st.Smooth = true;
                st.Width = marker ? 18f : 3.4f;
                return st;
            }
            case "arc":
            {
                var pts = new List<PointF>(44);
                const int count = 42;
                double start = -Math.PI / 2.0;
                double sweep = Math.PI * 1.5;
                float rr = r * 1.25f;
                for (int i = 0; i <= count; i++)
                {
                    double a = start + sweep * (i / (double)count);
                    pts.Add(new PointF(c.X + (float)Math.Cos(a) * rr, c.Y + (float)Math.Sin(a) * rr));
                }
                st.Points = pts.ToArray();
                st.Smooth = true;
                st.Width = marker ? 18f : 3.4f;
                return st;
            }
            case "box":
            case "rectangle":
            case "rect":
            {
                float hw = r * 1.55f, hh = r * 0.95f;
                st.Points =
                [
                    new PointF(c.X - hw, c.Y - hh),
                    new PointF(c.X + hw, c.Y - hh),
                    new PointF(c.X + hw, c.Y + hh),
                    new PointF(c.X - hw, c.Y + hh)
                ];
                st.Closed = true;
                st.Smooth = false;
                st.Width = marker ? 18f : 3.4f;
                return st;
            }
            case "polyline":
            {
                st.Points =
                [
                    new PointF(c.X - r * 1.4f, c.Y + r * 0.55f),
                    new PointF(c.X - r * 0.65f, c.Y - r * 0.55f),
                    new PointF(c.X + r * 0.05f, c.Y + r * 0.35f),
                    new PointF(c.X + r * 0.75f, c.Y - r * 0.50f),
                    new PointF(c.X + r * 1.4f, c.Y + r * 0.30f)
                ];
                st.Smooth = false;
                st.Width = marker ? 18f : 3.4f;
                return st;
            }
            case "pen":
            {
                var pts = new List<PointF>(9);
                for (int i = 0; i < 9; i++)
                {
                    float t = i / 8f;
                    float x = c.X - r * 1.15f + r * 2.3f * t;
                    float y = c.Y + MathF.Sin(t * MathF.PI * 1.6f) * r * 0.42f - r * 0.10f * MathF.Cos(t * MathF.PI * 2.2f);
                    pts.Add(new PointF(x, y));
                }
                st.Points = pts.ToArray();
                st.Smooth = true;
                st.Ink = true;
                st.Width = marker ? 18f : 3.6f;
                return st;
            }
            case "marker":
            {
                var pts = new List<PointF>(7);
                for (int i = 0; i < 7; i++)
                {
                    float t = i / 6f;
                    pts.Add(new PointF(c.X - r * 1.5f + r * 3.0f * t, c.Y + MathF.Sin(t * MathF.PI * 1.3f) * r * 0.12f));
                }
                st.Points = pts.ToArray();
                st.Smooth = true;
                st.Marker = true;
                st.Ink = true;
                st.Color = WithAlpha(color, color.A < 255 ? color.A : 0x59);
                st.Width = 18f;
                return st;
            }
            case "highlight":
            {
                float hw = r * 1.65f, hh = r * 0.62f;
                st.Points =
                [
                    new PointF(c.X - hw, c.Y - hh),
                    new PointF(c.X + hw, c.Y - hh),
                    new PointF(c.X + hw, c.Y + hh),
                    new PointF(c.X - hw, c.Y + hh)
                ];
                st.Closed = true;
                st.Smooth = false;
                st.Fill = true;
                st.FillAlpha = 95;
                st.Width = 2.2f;
                st.Marker = false;
                return st;
            }
            case "underline":
            {
                var pts = new List<PointF>(17);
                for (int i = 0; i <= 16; i++)
                {
                    float t = i / 16f;
                    pts.Add(new PointF(c.X - r * 1.5f + r * 3.0f * t, c.Y + r * 0.28f + MathF.Sin(t * MathF.PI) * 2.2f * unit));
                }
                st.Points = pts.ToArray();
                st.Smooth = true;
                st.Width = marker ? 18f : 3.4f;
                return st;
            }
            case "arrow":
            {
                var tail = new PointF(c.X - r * 1.25f, c.Y + 2f * unit);
                var p1 = new PointF(c.X - r * 0.75f, c.Y - r * 0.10f);
                var p2 = new PointF(c.X - r * 0.35f, c.Y + r * 0.08f);
                var tip = new PointF(c.X, c.Y);
                st.Points = [tail, p1, p2, tip];
                st.Smooth = true;
                st.Width = marker ? 18f : 3.6f;
                return st;
            }
            case "check":
            {
                st.Points =
                [
                    new PointF(c.X - r * 0.65f, c.Y),
                    new PointF(c.X - r * 0.15f, c.Y + r * 0.48f),
                    new PointF(c.X + r * 0.85f, c.Y - r * 0.55f)
                ];
                st.Width = marker ? 18f : 3.6f;
                return st;
            }
            case "cross":
            {
                st.Points =
                [
                    new PointF(c.X - r * 0.55f, c.Y - r * 0.55f),
                    new PointF(c.X + r * 0.55f, c.Y + r * 0.55f),
                    new PointF(c.X + r * 0.55f, c.Y - r * 0.55f),
                    new PointF(c.X - r * 0.55f, c.Y + r * 0.55f)
                ];
                st.Width = marker ? 18f : 3.6f;
                return st;
            }
            case "bracket":
            {
                float hw = r * 1.6f, hh = r * 1.0f;
                float arm = Math.Min(hw, hh) * 0.45f;
                st.Points =
                [
                    new PointF(c.X - hw, c.Y - hh + arm),
                    new PointF(c.X - hw, c.Y - hh),
                    new PointF(c.X - hw + arm, c.Y - hh),
                    new PointF(c.X + hw - arm, c.Y - hh),
                    new PointF(c.X + hw, c.Y - hh),
                    new PointF(c.X + hw, c.Y - hh + arm),
                    new PointF(c.X + hw, c.Y + hh - arm),
                    new PointF(c.X + hw, c.Y + hh),
                    new PointF(c.X + hw - arm, c.Y + hh),
                    new PointF(c.X - hw + arm, c.Y + hh),
                    new PointF(c.X - hw, c.Y + hh),
                    new PointF(c.X - hw, c.Y + hh - arm)
                ];
                st.Width = marker ? 18f : 3.4f;
                return st;
            }
            case "line":
            {
                st.Points = [new PointF(c.X - r * 1.3f, c.Y), new PointF(c.X + r * 1.3f, c.Y)];
                st.Width = marker ? 18f : 3.6f;
                return st;
            }
            default:
                return null;
        }
    }

    static PointF[] PartialPoints(PointF[] pts, bool closed, float ease)
    {
        if (pts == null || pts.Length == 0) return Array.Empty<PointF>();
        if (pts.Length == 1) return [pts[0]];
        float e = float.IsFinite(ease) ? Math.Clamp(ease, 0f, 1f) : 1f;
        if (e >= 0.999f) return pts;
        int n = pts.Length;
        int segments = closed ? n : n - 1;
        if (segments <= 0) return pts;
        float f = e * segments;
        int full = (int)Math.Floor(f);
        float frac = f - full;
        if (full >= segments) return pts;
        int count = full + 1;
        if (frac > 0.001f) count++;
        if (count < 2) count = 2;
        var result = new PointF[count];
        for (int i = 0; i < count; i++)
            result[i] = i < n ? pts[i] : pts[n - 1];
        if (frac > 0.001f)
        {
            int a = full % n;
            int b = (full + 1) % n;
            result[count - 1] = new PointF(pts[a].X + (pts[b].X - pts[a].X) * frac, pts[a].Y + (pts[b].Y - pts[a].Y) * frac);
        }
        return result;
    }

    static GraphicsPath BuildSmoothPath(PointF[] pts, bool closed)
    {
        var path = new GraphicsPath();
        if (pts == null || pts.Length < 2) return path;
        int n = pts.Length;
        if (closed)
        {
            if (n < 3)
            {
                path.AddPolygon(pts);
                return path;
            }
            for (int i = 0; i < n; i++)
            {
                PointF p0 = pts[(i - 1 + n) % n];
                PointF p1 = pts[i];
                PointF p2 = pts[(i + 1) % n];
                PointF p3 = pts[(i + 2) % n];
                PointF c1 = new(p1.X + (p2.X - p0.X) / 6f, p1.Y + (p2.Y - p0.Y) / 6f);
                PointF c2 = new(p2.X - (p3.X - p1.X) / 6f, p2.Y - (p3.Y - p1.Y) / 6f);
                path.AddBezier(p1, c1, c2, p2);
            }
            path.CloseFigure();
        }
        else
        {
            for (int i = 0; i < n - 1; i++)
            {
                PointF p0 = i == 0 ? pts[i] : pts[i - 1];
                PointF p1 = pts[i];
                PointF p2 = pts[i + 1];
                PointF p3 = i + 2 >= n ? pts[i + 1] : pts[i + 2];
                PointF c1 = new(p1.X + (p2.X - p0.X) / 6f, p1.Y + (p2.Y - p0.Y) / 6f);
                PointF c2 = new(p2.X - (p3.X - p1.X) / 6f, p2.Y - (p3.Y - p1.Y) / 6f);
                path.AddBezier(p1, c1, c2, p2);
            }
        }
        return path;
    }

    internal static Color ParseColor(string name)
    {
        string key = (name ?? "").Trim().ToLowerInvariant();
        if (key.Length == 0) return Color.FromArgb(41, 171, 226);
        if (key[0] == '#') key = key[1..];
        if (key.Length == 6 && uint.TryParse(key, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb6))
            return Color.FromArgb(255, (int)((rgb6 >> 16) & 0xFF), (int)((rgb6 >> 8) & 0xFF), (int)(rgb6 & 0xFF));
        if (key.Length == 8 && uint.TryParse(key, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba8))
            return Color.FromArgb((int)(rgba8 & 0xFF), (int)((rgba8 >> 24) & 0xFF), (int)((rgba8 >> 16) & 0xFF), (int)((rgba8 >> 8) & 0xFF));
        return (name ?? "").Trim().ToLowerInvariant() switch
        {
            "red" => Color.FromArgb(255, 59, 48),
            "orange" => Color.FromArgb(255, 149, 0),
            "yellow" or "gold" or "amber" => Color.FromArgb(255, 204, 0),
            "green" => Color.FromArgb(52, 199, 89),
            "blue" => Color.FromArgb(0, 122, 255),
            "purple" or "violet" => Color.FromArgb(175, 82, 222),
            "pink" or "magenta" => Color.FromArgb(255, 45, 85),
            "white" => Color.White,
            "black" or "ink" => Color.Black,
            "gray" or "grey" => Color.FromArgb(142, 142, 147),
            "cyan" or "sky" or "teal" => Color.FromArgb(41, 171, 226),
            _ => Color.White
        };
    }

    static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        int w = rect.Width, h = rect.Height;
        if (w <= 0 || h <= 0) return path;
        int r = Math.Max(0, Math.Min(radius, Math.Min(w, h) / 2));
        if (r <= 0)
        {
            path.AddRectangle(rect);
            return path;
        }
        int d = r * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        if (!float.IsFinite(rect.X) || !float.IsFinite(rect.Y) || !float.IsFinite(rect.Width) || !float.IsFinite(rect.Height) || rect.Width <= 0f || rect.Height <= 0f)
            return path;
        float r = float.IsFinite(radius) ? Math.Max(0f, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f)) : 0f;
        if (r <= 0.01f)
        {
            path.AddRectangle(rect);
            return path;
        }
        float d = r * 2f;
        path.AddArc(rect.X, rect.Y, d, d, 180f, 90f);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270f, 90f);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    // ---------- interactive response-card window ----------

    CardZone HitZone(int lx, int ly, int w, int h, float uiScale, bool locked)
    {
        if (w <= 0 || h <= 0) return CardZone.None;
        if (lx < 0 || ly < 0 || lx >= w || ly >= h) return CardZone.None;
        float sc = CardChromeScale(uiScale, w, h);
        float closeSize = Math.Clamp(26f * sc, 18f, 64f);
        float inset = Math.Clamp(8f * sc, 4f, 32f);
        if (lx >= w - inset - closeSize && ly >= 0 && ly <= inset + closeSize && lx <= w)
            return CardZone.Close;
        if (locked) return CardZone.None;
        float grip = Math.Clamp(20f * sc, 12f, 48f);
        float edge = Math.Clamp(6f * sc, 4f, 16f);
        bool right = lx >= w - edge;
        bool left = lx <= edge;
        bool bottom = ly >= h - edge;
        bool top = ly <= edge;
        if (lx >= w - grip && ly >= h - grip) return CardZone.ResizeSE;
        if (lx <= grip && ly >= h - grip) return CardZone.ResizeSW;
        if (lx >= w - grip && ly <= grip) return CardZone.ResizeNE;
        if (lx <= grip && ly <= grip) return CardZone.ResizeNW;
        if (right) return CardZone.ResizeE;
        if (left) return CardZone.ResizeW;
        if (bottom) return CardZone.ResizeS;
        if (top) return CardZone.ResizeN;
        return CardZone.Move;
    }

    static Cursor CursorForZone(CardZone zone) => zone switch
    {
        CardZone.ResizeSE or CardZone.ResizeNW => Cursors.SizeNWSE,
        CardZone.ResizeSW or CardZone.ResizeNE => Cursors.SizeNESW,
        CardZone.ResizeE or CardZone.ResizeW => Cursors.SizeWE,
        CardZone.ResizeN or CardZone.ResizeS => Cursors.SizeNS,
        CardZone.Move => Cursors.SizeAll,
        CardZone.Close => Cursors.Hand,
        _ => Cursors.Default
    };

    bool IsCursorOnCard()
    {
        Rectangle rect;
        lock (gate) rect = lastCardRect;
        if (rect.Width <= 0 || rect.Height <= 0) return false;
        return rect.Contains(Cursor.Position);
    }

    void UpdateCardCursor(Point local)
    {
        Rectangle rect;
        float sc;
        bool locked;
        lock (gate)
        {
            rect = lastCardRect;
            sc = lastCardScale;
            locked = cfgLocked;
        }
        var zone = HitZone(local.X, local.Y, rect.Width, rect.Height, sc, locked);
        if (cardWindow != null && !cardWindow.IsDisposed)
        {
            var desired = CursorForZone(zone);
            try
            {
                if (!ReferenceEquals(cardWindow.Cursor, desired)) cardWindow.Cursor = desired;
            }
            catch { }
        }
    }

    void OnCardHover(bool hovered)
    {
        if (disposed) return;
        if (cardHovered == hovered) return;
        cardHovered = hovered;
        if (hovered)
        {
            try { autoHide.Stop(); } catch { }
        }
        else if (dragZone == CardZone.None)
        {
            bool restart;
            lock (gate) restart = hasCard && !exiting && !isStreaming && !cardPersistent;
            if (restart)
            {
                try
                {
                    autoHide.Stop();
                    autoHide.Interval = Math.Clamp(lastHoldMs, 1200, 60000);
                    autoHide.Start();
                }
                catch { }
            }
        }
        EnsureAnimating();
    }

    void OnCardMouseLeave()
    {
        if (disposed) return;
        if (dragZone != CardZone.None) return;
        if (IsCursorOnCard()) return;
        if (cardWindow != null && !cardWindow.IsDisposed)
        {
            try { cardWindow.Cursor = Cursors.Default; } catch { }
        }
        OnCardHover(false);
    }

    void OnCardCaptureLost()
    {
        if (disposed) return;
        bool wasDragging = dragZone != CardZone.None;
        if (wasDragging)
        {
            bool moved = dragMoved;
            dragZone = CardZone.None;
            dragMoved = false;
            if (moved) PersistCardLayout();
        }
        if (!IsCursorOnCard())
        {
            if (cardWindow != null && !cardWindow.IsDisposed)
            {
                try { cardWindow.Cursor = Cursors.Default; } catch { }
            }
            OnCardHover(false);
        }
        else if (wasDragging && cardWindow != null && !cardWindow.IsDisposed)
        {
            try { UpdateCardCursor(cardWindow.PointToClient(Cursor.Position)); } catch { }
        }
    }

    void OnCardMouseDown(MouseEventArgs e)
    {
        if (disposed) return;
        if (e.Button == MouseButtons.Right)
        {
            ToggleCardLock();
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        Rectangle rect;
        float sc;
        bool locked;
        lock (gate)
        {
            rect = lastCardRect;
            sc = lastCardScale;
            locked = cfgLocked;
        }
        if (rect.Width <= 0 || rect.Height <= 0) return;
        var zone = HitZone(e.X, e.Y, rect.Width, rect.Height, sc, locked);
        if (zone == CardZone.Close)
        {
            DismissCard();
            return;
        }
        // Double-clicking the bottom-right grip snaps the response card back to its default layout.
        if (e.Clicks >= 2 && zone == CardZone.ResizeSE)
        {
            ResetCardLayout();
            return;
        }
        if (zone == CardZone.None || locked) return;
        dragZone = zone;
        dragStartScreen = Cursor.Position;
        dragStartRect = rect;
        dragMoved = false;
        if (!cardHovered) OnCardHover(true);
        if (cardWindow != null && !cardWindow.IsDisposed)
        {
            try { cardWindow.Capture = true; } catch { }
        }
        UpdateCardCursor(e.Location);
        EnsureAnimating();
    }

    void OnCardMouseMove(MouseEventArgs e)
    {
        if (disposed) return;
        if (dragZone == CardZone.None)
        {
            if (!cardHovered) OnCardHover(true);
            UpdateCardCursor(e.Location);
            return;
        }
        Rectangle start = dragStartRect;
        Point cur = Cursor.Position;
        int dx = cur.X - dragStartScreen.X;
        int dy = cur.Y - dragStartScreen.Y;
        if (dx == 0 && dy == 0 && !dragMoved) return;
        dragMoved = true;
        var wa = Screen.FromPoint(cur).WorkingArea;
        if (wa.Width <= 0 || wa.Height <= 0) wa = Screen.PrimaryScreen?.WorkingArea ?? SystemInformation.VirtualScreen;
        int minW = Math.Min(MinCardW, Math.Max(80, wa.Width - 8));
        int maxW = Math.Min(MaxCardW, Math.Max(minW, wa.Width - 8));
        int minH = Math.Min(MinCardH, Math.Max(32, wa.Height - 8));
        int maxH = Math.Min(MaxCardH, Math.Max(minH, wa.Height - 8));

        if (dragZone == CardZone.Move)
        {
            int maxX = Math.Max(wa.Left, wa.Right - start.Width);
            int maxY = Math.Max(wa.Top, wa.Bottom - start.Height);
            int newX = ClampInt((double)start.X + dx, wa.Left, maxX);
            int newY = ClampInt((double)start.Y + dy, wa.Top, maxY);
            ApplyCardDragRect(new Rectangle(newX, newY, start.Width, start.Height));
            return;
        }

        bool west = dragZone is CardZone.ResizeW or CardZone.ResizeNW or CardZone.ResizeSW;
        bool east = dragZone is CardZone.ResizeE or CardZone.ResizeNE or CardZone.ResizeSE;
        bool north = dragZone is CardZone.ResizeN or CardZone.ResizeNW or CardZone.ResizeNE;
        bool south = dragZone is CardZone.ResizeS or CardZone.ResizeSW or CardZone.ResizeSE;
        int left = start.Left, top = start.Top, right = start.Right, bottom = start.Bottom;
        if (west) left = ClampInt((double)start.Left + dx, wa.Left, start.Right - minW);
        if (east) right = ClampInt((double)start.Right + dx, start.Left + minW, wa.Right);
        if (north) top = ClampInt((double)start.Top + dy, wa.Top, start.Bottom - minH);
        if (south) bottom = ClampInt((double)start.Bottom + dy, start.Top + minH, wa.Bottom);
        int w = Math.Clamp(right - left, minW, maxW);
        int h = Math.Clamp(bottom - top, minH, maxH);
        if (west) left = right - w;
        if (east) right = left + w;
        if (north) top = bottom - h;
        if (south) bottom = top + h;
        if (right > wa.Right) { right = wa.Right; left = right - w; }
        if (left < wa.Left) { left = wa.Left; right = left + w; }
        if (bottom > wa.Bottom) { bottom = wa.Bottom; top = bottom - h; }
        if (top < wa.Top) { top = wa.Top; bottom = top + h; }
        int finalW = Math.Max(1, right - left);
        int finalH = Math.Max(1, bottom - top);
        ApplyCardDragRect(new Rectangle(left, top, finalW, finalH));
    }

    void ApplyCardDragRect(Rectangle rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        lock (gate)
        {
            cfgX = rect.X;
            cfgY = rect.Y;
            cfgW = rect.Width;
            cfgH = rect.Height;
            manualCardX = float.NaN;
            manualCardY = float.NaN;
            lastCardRect = rect;
        }
        TickAnim();
    }

    void OnCardMouseUp(MouseEventArgs e)
    {
        if (disposed) return;
        if (e.Button != MouseButtons.Left) return;
        if (dragZone == CardZone.None) return;
        bool moved = dragMoved;
        dragZone = CardZone.None;
        dragMoved = false;
        if (cardWindow != null && !cardWindow.IsDisposed)
        {
            try { cardWindow.Capture = false; } catch { }
        }
        if (moved) PersistCardLayout();
        bool inside = IsCursorOnCard();
        if (inside)
        {
            if (cardWindow != null && !cardWindow.IsDisposed)
            {
                try { UpdateCardCursor(cardWindow.PointToClient(Cursor.Position)); } catch { }
            }
        }
        else
        {
            OnCardHover(false);
        }
        EnsureAnimating();
    }

    void DismissCard()
    {
        if (disposed) return;
        try { autoHide.Stop(); } catch { }
        CancelDrag();
        StartExit();
    }

    sealed class CardWindow : LayerWindow
    {
        const int WmHotkey = 0x0312;
        const int HotkeyId = 0x4643;
        const uint ModControl = 0x0002;
        const uint ModShift = 0x0004;
        const uint ModNoRepeat = 0x4000;

        const int GwlExStyle = -20;
        const int WsExTransparent = 0x00000020;

        readonly AnnotationBoard owner;
        int regionW = -1, regionH = -1, regionR = -1;
        bool clickThrough;
        IntPtr hotkeyHwnd;

        internal CardWindow(AnnotationBoard owner) : base(false)
        {
            this.owner = owner;
            Text = "Feather response card";
            Cursor = Cursors.Default;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            try { owner.OnCardHover(true); } catch { }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            try { owner.OnCardMouseLeave(); } catch { }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            try { owner.OnCardMouseMove(e); } catch { }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            try { owner.OnCardMouseDown(e); } catch { }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            try { owner.OnCardMouseUp(e); } catch { }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) { try { owner.OnCardCaptureLost(); } catch { } }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            regionW = regionH = regionR = -1;
            clickThrough = false;
            hotkeyHwnd = Handle;
            try
            {
                if (!RegisterHotKey(hotkeyHwnd, HotkeyId, ModControl | ModShift | ModNoRepeat, (uint)Keys.L))
                    Program.Log("card hotkey unavailable err=" + Marshal.GetLastWin32Error());
            }
            catch { }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (hotkeyHwnd != IntPtr.Zero)
            {
                try { UnregisterHotKey(hotkeyHwnd, HotkeyId); } catch { }
                hotkeyHwnd = IntPtr.Zero;
            }
            regionW = regionH = regionR = -1;
            clickThrough = false;
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmHotkey && m.WParam.ToInt64() == HotkeyId)
            {
                try { owner.ToggleCardLock(); } catch { }
                return;
            }
            base.WndProc(ref m);
        }

        internal void SetClickThrough(bool value)
        {
            if (clickThrough == value) return;
            clickThrough = value;
            if (!IsHandleCreated) return;
            try
            {
                int ex = GetWindowLong(Handle, GwlExStyle);
                int next = value ? (ex | WsExTransparent) : (ex & ~WsExTransparent);
                if (next != ex) SetWindowLong(Handle, GwlExStyle, next);
            }
            catch { }
        }

        internal void SetRoundedRegion(int w, int h, int radius)
        {
            if (w <= 0 || h <= 0) return;
            if (w == regionW && h == regionH && radius == regionR) return;
            if (!IsHandleCreated) return;
            int r = Math.Clamp(radius, 0, Math.Min(w, h) / 2);
            IntPtr rgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, Math.Max(0, r * 2), Math.Max(0, r * 2));
            if (rgn == IntPtr.Zero) return;
            if (SetWindowRgn(Handle, rgn, false) == 0)
            {
                DeleteObject(rgn);
                return;
            }
            regionW = w;
            regionH = h;
            regionR = radius;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        StopHiResTimer();
        try { autoHide.Stop(); autoHide.Dispose(); } catch { }
        try { animTimer.Stop(); animTimer.Dispose(); } catch { }
        try { cardWindow?.Dispose(); } catch { }
        try { window?.Dispose(); } catch { }
        try { diagramWindow?.Dispose(); } catch { }
        try { diagramBitmap?.Dispose(); diagramBitmap = null; } catch { }
        try { cachedCardFont?.Dispose(); cachedCardFont = null; } catch { }
        foreach (var f in calloutFonts.Values) { try { f.Dispose(); } catch { } }
        calloutFonts.Clear();
        foreach (var f in handFonts.Values) { try { f.Dispose(); } catch { } }
        handFonts.Clear();
        try { sharedFormat.Dispose(); } catch { }
        try { measureGraphics.Dispose(); } catch { }
        try { measureBitmap.Dispose(); } catch { }
        try { marshal.Dispose(); } catch { }
        if (ReferenceEquals(I, this)) I = null;
    }
}
