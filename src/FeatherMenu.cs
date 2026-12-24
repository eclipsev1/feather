using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Lightning;

/// <summary>Live state snapshot the menu renders. Kept free of UI types so BuildItems can be tested directly.</summary>
internal sealed record FeatherMenuSnapshot(
    bool Listening,
    bool Busy,
    bool Speaking,
    bool Watching,
    bool Ultrafast,
    bool ScreenAwareness,
    bool SystemAudio,
    bool VoiceReplies,
    bool DryRun,
    bool StreamerMode,
    bool StreamerRunning,
    string StreamerUrl,
    bool MaskAiScreenshots);

internal enum FeatherMenuItemKind
{
    Action,
    Toggle
}

internal sealed record FeatherMenuItem(
    string Id,
    string Label,
    FeatherMenuItemKind Kind,
    int Section,
    bool ToggleOn = false,
    bool Enabled = true,
    bool Destructive = false,
    bool AccentAmber = false,
    string Shortcut = "",
    bool KeepOpen = false);

/// <summary>Callbacks supplied by Controller; every value is optional so the menu is easy to host in isolation.</summary>
internal sealed class FeatherMenuCallbacks
{
    public Action ToggleListening { get; set; }
    public Action<bool> SetScreenAwareness { get; set; }
    public Action<bool> SetSystemAudio { get; set; }
    public Action<bool> SetVoiceReplies { get; set; }
    public Action<bool> SetUltrafast { get; set; }
    public Action<bool> SetDryRun { get; set; }
    public Action<bool> SetStreamerMode { get; set; }
    public Action<bool> SetMaskAiScreenshots { get; set; }
    public Action OpenCleanShare { get; set; }
    public Action CopyObsUrl { get; set; }
    public Action ResetResponseCard { get; set; }
    public Action ClearDrawings { get; set; }
    public Action OpenControlPanel { get; set; }
    public Action Quit { get; set; }
}

/// <summary>
/// Dark frosted floating right-click menu for Feather. Borderless, top-most, DPI-scaled,
/// custom painted (no default WinForms chrome), with rounded corners via DWM on Windows 11
/// and a rounded clipping region fallback elsewhere.
/// </summary>
internal sealed class FeatherMenu : Form
{
    const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    const int DWMWCP_ROUND = 2;
    const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    const int WS_EX_TOPMOST = 0x00000008;
    const int WS_EX_TOOLWINDOW = 0x00000080;

    const float LogicalWidth = 316f;
    const float CornerRadius = 10f;
    const float HeaderHeight = 46f;
    const float PrimaryRowHeight = 38f;
    const float RowHeight = 32f;
    const float FooterHeight = 36f;
    const float RowInsetX = 8f;
    const float DividerInsetX = 12f;
    const float DividerGap = 4f;
    const float BottomPadding = 4f;
    const float ToggleWidth = 36f;
    const float ToggleHeight = 20f;
    const float IconSize = 16f;
    const float IconLeft = 12f;
    const float IconTextGap = 9f;

    static readonly Color Background = Color.FromArgb(0x14, 0x16, 0x1B);
    static readonly Color Border = Color.FromArgb(0x26, 0x2C, 0x38);
    static readonly Color TextPrimary = Color.FromArgb(0xF3, 0xF6, 0xFA);
    static readonly Color TextMuted = Color.FromArgb(0x9A, 0xA4, 0xB4);
    static readonly Color Hover = Color.FromArgb(0x1F, 0x25, 0x30);
    static readonly Color Accent = Color.FromArgb(0x4B, 0x89, 0xFF);
    static readonly Color Amber = Color.FromArgb(0xF5, 0x9E, 0x0B);
    static readonly Color LiveGreen = Color.FromArgb(0x22, 0xC5, 0x5E);
    static readonly Color QuitRed = Color.FromArgb(0xEF, 0x44, 0x44);

    readonly System.Windows.Forms.Timer animTimer = new() { Interval = 15 };
    readonly Dictionary<string, float> toggleProgress = new();
    readonly Dictionary<string, float> toggleTargets = new();
    readonly List<RowLayout> rows = new();
    readonly List<RectangleF> dividers = new();

    IReadOnlyList<FeatherMenuItem> items = Array.Empty<FeatherMenuItem>();
    FeatherMenuSnapshot snapshot = EmptySnapshot();
    FeatherMenuCallbacks callbacks;
    Font titleFont, itemFont, itemBoldFont, hintFont, pillFont;
    StringFormat nearFormat, farFormat;
    float fontScale = -1f;
    float scale = 1f;
    int widthPx, heightPx;
    int activeIndex = -1, pressedIndex = -1;
    float highlightAlpha;
    long lastAnimTick;
    IntPtr previousForeground;
    bool closing, opening, disposed;

    readonly record struct RowLayout(int Index, FeatherMenuItem Item, RectangleF Bounds);

    public FeatherMenu()
    {
        Text = "Feather";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Background;
        Cursor = Cursors.Default;
        KeyPreview = true;

        nearFormat = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        farFormat = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Far,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.None,
            FormatFlags = StringFormatFlags.NoWrap
        };
        animTimer.Tick += OnAnimTick;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // Topmost in the style bits so showing the menu never calls SetWindowPos without SWP_NOACTIVATE.
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    internal IReadOnlyList<FeatherMenuItem> Items => items;
    internal FeatherMenuSnapshot Snapshot => snapshot;

    static FeatherMenuSnapshot EmptySnapshot() => new(
        false, false, false, false, false, false, false, false, false, false, false, "", false);

    /// <summary>Pure menu model: every label, enabled flag and toggle state is derived from the snapshot.</summary>
    internal static IReadOnlyList<FeatherMenuItem> BuildItems(FeatherMenuSnapshot state)
    {
        state ??= EmptySnapshot();
        bool active = state.Listening || state.Busy || state.Speaking;
        return new List<FeatherMenuItem>
        {
            new("start-stop", active ? "Stop listening" : "Start listening", FeatherMenuItemKind.Action, 0, Shortcut: "Esc×2"),
            new("audio", "System audio context", FeatherMenuItemKind.Toggle, 1, ToggleOn: state.SystemAudio, KeepOpen: true),
            new("voice", "Voice replies", FeatherMenuItemKind.Toggle, 1, ToggleOn: state.VoiceReplies, KeepOpen: true),
            new("ultrafast", "Ultrafast mode", FeatherMenuItemKind.Toggle, 1, ToggleOn: state.Ultrafast, AccentAmber: true, KeepOpen: true),
            new("dryrun", "Dry-run preview", FeatherMenuItemKind.Toggle, 1, ToggleOn: state.DryRun, KeepOpen: true),
            new("streamer", "Streamer mode (all apps)", FeatherMenuItemKind.Toggle, 1, ToggleOn: state.StreamerMode, KeepOpen: true),
            new("mask", "Mask AI screenshots", FeatherMenuItemKind.Toggle, 1, ToggleOn: state.MaskAiScreenshots, KeepOpen: true),
            new("clean-share", "Clean share window", FeatherMenuItemKind.Action, 2, Enabled: state.StreamerRunning),
            new("copy-obs", "Copy OBS viewer URL", FeatherMenuItemKind.Action, 2, Enabled: state.StreamerRunning),
            new("reset-card", "Reset response card", FeatherMenuItemKind.Action, 2),
            new("clear-drawings", "Clear drawings", FeatherMenuItemKind.Action, 2),
            new("control-panel", "Control panel…", FeatherMenuItemKind.Action, 2),
            new("quit", "Quit Feather", FeatherMenuItemKind.Action, 3, Destructive: true)
        };
    }

    internal static string StateText(FeatherMenuSnapshot state)
    {
        if (state == null) return "Paused";
        if (state.Busy || state.Speaking) return "Working";
        if (state.Listening)
        {
            if (state.Watching) return "Watching";
            if (state.Ultrafast) return "Ultrafast";
            return "Listening";
        }
        return "Paused";
    }

    internal void Open(Point screenPoint, FeatherMenuSnapshot next, FeatherMenuCallbacks actions)
    {
        if (disposed || IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<Point, FeatherMenuSnapshot, FeatherMenuCallbacks>(Open), screenPoint, next, actions); }
            catch (InvalidOperationException) { }
            return;
        }
        callbacks = actions ?? new FeatherMenuCallbacks();
        bool wasVisible = Visible;
        if (!wasVisible) previousForeground = GetForegroundWindow();

        var wa = Screen.FromPoint(screenPoint).WorkingArea;
        float dpi = LayerWindow.DpiScaleAt(screenPoint.X, screenPoint.Y);
        if (!float.IsFinite(dpi) || dpi <= 0f) dpi = Math.Clamp(DeviceDpi / 96f, 0.5f, 4f);
        if (!float.IsFinite(dpi) || dpi <= 0f) dpi = 1f;
        scale = Math.Clamp(dpi, 0.5f, 4f);
        EnsureFonts();
        ApplySnapshotCore(next, resetAnimations: !wasVisible);

        int margin = (int)Math.Round(8f * scale);
        int availW = Math.Max(1, wa.Width - margin * 2);
        int availH = Math.Max(1, wa.Height - margin * 2);
        if (widthPx > availW || heightPx > availH)
        {
            float fit = Math.Min(availW / (float)widthPx, availH / (float)heightPx);
            if (fit > 0.2f && fit < 1f)
            {
                scale = Math.Clamp(scale * fit, 0.35f, 4f);
                EnsureFonts();
                ApplySnapshotCore(next, resetAnimations: !wasVisible);
                margin = (int)Math.Round(8f * scale);
            }
        }
        int offset = (int)Math.Round(2f * scale);
        int x = screenPoint.X + offset;
        int y = screenPoint.Y + offset;
        if (x + widthPx > wa.Right - margin) x = screenPoint.X - widthPx - offset;
        if (y + heightPx > wa.Bottom - margin) y = screenPoint.Y - heightPx - offset;
        x = Math.Clamp(x, wa.Left + margin, Math.Max(wa.Left + margin, wa.Right - widthPx - margin));
        y = Math.Clamp(y, wa.Top + margin, Math.Max(wa.Top + margin, wa.Bottom - heightPx - margin));
        Location = new Point(x, y);

        if (!IsHandleCreated) CreateHandle();
        ApplyWindowShape();
        opening = true;
        try
        {
            if (!Visible) Show();
            Activate();
            if (!Focused)
            {
                try { SetForegroundWindow(Handle); } catch { }
                Focus();
            }
        }
        finally { opening = false; }
        InvalidateSafely();
    }

    internal void UpdateSnapshot(FeatherMenuSnapshot next)
    {
        if (disposed || IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<FeatherMenuSnapshot>(UpdateSnapshot), next); }
            catch (InvalidOperationException) { }
            return;
        }
        next ??= EmptySnapshot();
        if (!Visible)
        {
            if (next == snapshot) return;
            snapshot = next;
            items = BuildItems(snapshot);
            return;
        }
        if (next == snapshot) return;
        ApplySnapshotCore(next, resetAnimations: false);
    }

    void ApplySnapshotCore(FeatherMenuSnapshot next, bool resetAnimations)
    {
        snapshot = next ?? EmptySnapshot();
        items = BuildItems(snapshot);
        bool needsAnim = false;
        foreach (var item in items)
        {
            if (item.Kind != FeatherMenuItemKind.Toggle) continue;
            float target = item.ToggleOn ? 1f : 0f;
            if (resetAnimations || !toggleProgress.ContainsKey(item.Id))
            {
                toggleProgress[item.Id] = target;
                toggleTargets[item.Id] = target;
                continue;
            }
            if (!toggleTargets.TryGetValue(item.Id, out float oldTarget) || MathF.Abs(oldTarget - target) > 0.001f)
            {
                toggleTargets[item.Id] = target;
                if (MathF.Abs(toggleProgress[item.Id] - target) > 0.001f) needsAnim = true;
            }
        }
        if (activeIndex >= items.Count || (activeIndex >= 0 && !items[activeIndex].Enabled))
        {
            activeIndex = -1;
            highlightAlpha = 0f;
            Cursor = Cursors.Default;
        }
        if (pressedIndex >= items.Count) pressedIndex = -1;
        UpdateLayout();
        if (needsAnim) EnsureAnimating();
        InvalidateSafely();
    }

    static Font CreateMenuFont(string family, float px, FontStyle style)
    {
        if (!float.IsFinite(px) || px <= 0f) px = 12f;
        px = Math.Clamp(px, 6f, 128f);
        try { return new Font(family, px, style, GraphicsUnit.Pixel); }
        catch
        {
            try { return new Font(FontFamily.GenericSansSerif, px, style, GraphicsUnit.Pixel); }
            catch { return new Font(SystemFonts.DefaultFont.FontFamily, px, style, GraphicsUnit.Pixel); }
        }
    }

    void EnsureFonts()
    {
        if (titleFont != null && MathF.Abs(fontScale - scale) < 0.001f) return;
        DisposeFonts();
        float s = scale;
        titleFont = CreateMenuFont("Segoe UI Semibold", 14f * s, FontStyle.Regular);
        itemFont = CreateMenuFont("Segoe UI", 12.5f * s, FontStyle.Regular);
        itemBoldFont = CreateMenuFont("Segoe UI Semibold", 12.5f * s, FontStyle.Regular);
        hintFont = CreateMenuFont("Segoe UI", 11f * s, FontStyle.Regular);
        pillFont = CreateMenuFont("Segoe UI Semibold", 11f * s, FontStyle.Regular);
        fontScale = scale;
    }

    void DisposeFonts()
    {
        titleFont?.Dispose(); titleFont = null;
        itemFont?.Dispose(); itemFont = null;
        itemBoldFont?.Dispose(); itemBoldFont = null;
        hintFont?.Dispose(); hintFont = null;
        pillFont?.Dispose(); pillFont = null;
    }

    void UpdateLayout()
    {
        rows.Clear();
        dividers.Clear();
        float s = scale;
        widthPx = Math.Max(1, (int)Math.Round(LogicalWidth * s));
        float y = HeaderHeight * s;
        float divInset = DividerInsetX * s;
        float divH = Math.Max(1f, s);
        float divGap = DividerGap * s;

        void AddDivider()
        {
            y += divGap;
            dividers.Add(new RectangleF(divInset, y, Math.Max(1f, widthPx - divInset * 2f), divH));
            y += divH + divGap;
        }

        AddDivider();
        int lastSection = items.Count > 0 ? items[0].Section : -1;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Section != lastSection)
            {
                AddDivider();
                lastSection = item.Section;
            }
            float h = (item.Section == 0 ? PrimaryRowHeight : item.Section == 3 ? FooterHeight : RowHeight) * s;
            rows.Add(new RowLayout(i, item, new RectangleF(RowInsetX * s, y, Math.Max(1f, widthPx - RowInsetX * 2f * s), h)));
            y += h;
        }
        y += BottomPadding * s;
        heightPx = Math.Max(1, (int)Math.Ceiling(y));
        var size = new Size(widthPx, heightPx);
        if (ClientSize != size) ClientSize = size;
    }

    void InvalidateSafely()
    {
        if (disposed || IsDisposed || Disposing || !IsHandleCreated) return;
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (Environment.GetEnvironmentVariable("FEATHER_CAPTURE_HUD") != "1")
        {
            try { SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE); } catch { }
        }
        ApplyWindowShape();
    }

    void ApplyWindowShape()
    {
        if (!IsHandleCreated || IsDisposed || Disposing) return;
        int pref = DWMWCP_ROUND;
        bool dwmRounded = false;
        try
        {
            dwmRounded = DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)) == 0;
        }
        catch { dwmRounded = false; }
        if (dwmRounded)
        {
            var old = Region;
            if (old != null)
            {
                Region = null;
                old.Dispose();
            }
            return;
        }
        int cw = ClientSize.Width, ch = ClientSize.Height;
        if (cw <= 0 || ch <= 0) return;
        using var path = RoundedRect(new RectangleF(0, 0, cw, ch), CornerRadius * scale);
        var next = new Region(path);
        var previous = Region;
        Region = next;
        previous?.Dispose();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        // Layout is computed from the cursor monitor's DPI when the menu opens; never let WinForms rescale it.
        e.Cancel = true;
        base.OnDpiChanged(e);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        // The click that deactivated us already focused whatever the user clicked; never yank focus back.
        if (!disposed && !closing && !opening && Visible) HideMenu(restoreFocus: false);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (disposed) return;
        if (!Visible)
        {
            animTimer.Stop();
            activeIndex = -1;
            pressedIndex = -1;
            highlightAlpha = 0f;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !disposed)
        {
            e.Cancel = true;
            HideMenu(restoreFocus: true);
            return;
        }
        base.OnFormClosing(e);
    }

    void HideMenu(bool restoreFocus)
    {
        if (closing) return;
        closing = true;
        try
        {
            animTimer.Stop();
            activeIndex = -1;
            pressedIndex = -1;
            highlightAlpha = 0f;
            if (Capture)
            {
                try { Capture = false; } catch { }
            }
            if (Visible) Hide();
            IntPtr target = previousForeground;
            previousForeground = IntPtr.Zero;
            if (restoreFocus && target != IntPtr.Zero && target != Handle && IsWindow(target) && IsWindowVisible(target))
            {
                try { SetForegroundWindow(target); } catch { }
            }
        }
        finally
        {
            closing = false;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (disposed) return base.ProcessCmdKey(ref msg, keyData);
        Keys key = keyData & Keys.KeyCode;
        switch (key)
        {
            case Keys.Escape:
                HideMenu(restoreFocus: true);
                return true;
            case Keys.Up:
                MoveSelection(-1);
                return true;
            case Keys.Down:
                MoveSelection(1);
                return true;
            case Keys.Enter:
            case Keys.Space:
                InvokeActive();
                return true;
            default:
                return base.ProcessCmdKey(ref msg, keyData);
        }
    }

    void MoveSelection(int delta)
    {
        if (items.Count == 0) return;
        int count = items.Count;
        int start = activeIndex < 0 ? (delta > 0 ? -1 : 0) : activeIndex;
        for (int step = 1; step <= count; step++)
        {
            int index = ((start + delta * step) % count + count) % count;
            if (!items[index].Enabled) continue;
            SetActiveIndex(index);
            return;
        }
    }

    void InvokeActive()
    {
        if (activeIndex < 0 || activeIndex >= items.Count) return;
        InvokeItem(items[activeIndex]);
    }

    void SetActiveIndex(int index)
    {
        if (index >= items.Count) index = -1;
        if (index >= 0 && !items[index].Enabled) index = -1;
        if (index == activeIndex) return;
        activeIndex = index;
        highlightAlpha = 0f;
        Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
        if (index >= 0) EnsureAnimating();
        InvalidateSafely();
    }

    void EnsureAnimating()
    {
        if (disposed || IsDisposed || Disposing || !Visible) return;
        if (!animTimer.Enabled)
        {
            lastAnimTick = Environment.TickCount64;
            animTimer.Start();
        }
    }

    void OnAnimTick(object sender, EventArgs e)
    {
        if (disposed || IsDisposed || Disposing || !Visible)
        {
            animTimer.Stop();
            return;
        }
        long now = Environment.TickCount64;
        float dt = Math.Clamp((now - lastAnimTick) / 1000f, 0.001f, 0.1f);
        lastAnimTick = now;
        bool animating = false;
        if (activeIndex >= 0)
        {
            if (highlightAlpha < 1f)
            {
                highlightAlpha = MathF.Min(1f, highlightAlpha + dt / 0.09f);
                if (highlightAlpha < 1f) animating = true;
            }
        }
        else highlightAlpha = 0f;

        foreach (var pair in toggleTargets)
        {
            float target = pair.Value;
            float current = toggleProgress.TryGetValue(pair.Key, out float progress) ? progress : target;
            if (MathF.Abs(target - current) > 0.0005f)
            {
                current += (target - current) * (1f - MathF.Exp(-dt / 0.045f));
                if (MathF.Abs(target - current) <= 0.002f) current = target;
                else animating = true;
                toggleProgress[pair.Key] = current;
            }
            else if (current != target)
            {
                toggleProgress[pair.Key] = target;
            }
        }
        InvalidateSafely();
        if (!animating) animTimer.Stop();
    }

    int HitTest(Point point)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Bounds.Contains(point.X, point.Y)) return rows[i].Index;
        }
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int index = HitTest(e.Location);
        if (index >= 0 && (index >= items.Count || !items[index].Enabled)) index = -1;
        SetActiveIndex(index);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (pressedIndex >= 0)
        {
            pressedIndex = -1;
            InvalidateSafely();
        }
        SetActiveIndex(-1);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && pressedIndex >= 0)
        {
            pressedIndex = -1;
            InvalidateSafely();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        int index = HitTest(e.Location);
        pressedIndex = index >= 0 && index < items.Count && items[index].Enabled ? index : -1;
        if (pressedIndex >= 0)
        {
            SetActiveIndex(pressedIndex);
            try { Capture = true; } catch { }
        }
        InvalidateSafely();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        int pressed = pressedIndex;
        pressedIndex = -1;
        if (Capture)
        {
            try { Capture = false; } catch { }
        }
        InvalidateSafely();
        if (pressed < 0 || pressed >= items.Count) return;
        int index = HitTest(e.Location);
        if (index == pressed && items[pressed].Enabled) InvokeItem(items[pressed]);
    }

    void InvokeItem(FeatherMenuItem item)
    {
        if (item == null || !item.Enabled || disposed) return;
        if (item.Kind == FeatherMenuItemKind.Toggle)
        {
            bool nextOn = !item.ToggleOn;
            ApplySnapshotCore(ToggleSnapshot(snapshot, item.Id, nextOn), resetAnimations: false);
            try
            {
                switch (item.Id)
                {
                    case "screen": callbacks?.SetScreenAwareness?.Invoke(nextOn); break;
                    case "audio": callbacks?.SetSystemAudio?.Invoke(nextOn); break;
                    case "voice": callbacks?.SetVoiceReplies?.Invoke(nextOn); break;
                    case "ultrafast": callbacks?.SetUltrafast?.Invoke(nextOn); break;
                    case "dryrun": callbacks?.SetDryRun?.Invoke(nextOn); break;
                    case "streamer": callbacks?.SetStreamerMode?.Invoke(nextOn); break;
                    case "mask": callbacks?.SetMaskAiScreenshots?.Invoke(nextOn); break;
                }
            }
            catch (Exception ex) { Program.Log("menu toggle: " + ex.Message); }
            return;
        }

        HideMenu(restoreFocus: true);
        try
        {
            switch (item.Id)
            {
                case "start-stop": callbacks?.ToggleListening?.Invoke(); break;
                case "clean-share": callbacks?.OpenCleanShare?.Invoke(); break;
                case "copy-obs": callbacks?.CopyObsUrl?.Invoke(); break;
                case "reset-card": callbacks?.ResetResponseCard?.Invoke(); break;
                case "clear-drawings": callbacks?.ClearDrawings?.Invoke(); break;
                case "control-panel": callbacks?.OpenControlPanel?.Invoke(); break;
                case "quit": callbacks?.Quit?.Invoke(); break;
            }
        }
        catch (Exception ex) { Program.Log("menu action: " + ex.Message); }
    }

    static FeatherMenuSnapshot ToggleSnapshot(FeatherMenuSnapshot state, string id, bool on)
    {
        if (state == null) return EmptySnapshot();
        return id switch
        {
            "screen" => state with { ScreenAwareness = on },
            "audio" => state with { SystemAudio = on },
            "voice" => state with { VoiceReplies = on },
            "ultrafast" => state with { Ultrafast = on },
            "dryrun" => state with { DryRun = on },
            "streamer" => state with { StreamerMode = on },
            "mask" => state with { MaskAiScreenshots = on },
            _ => state
        };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (disposed || rows.Count == 0) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        int w = ClientSize.Width, h = ClientSize.Height;
        if (w <= 0 || h <= 0) return;
        g.Clear(Background);
        EnsureFonts();
        float s = scale;

        using (var bgBrush = new LinearGradientBrush(new Rectangle(0, 0, w, h), Color.FromArgb(0x19, 0x1C, 0x23), Color.FromArgb(0x11, 0x13, 0x18), 90f))
        {
            g.FillRectangle(bgBrush, 0, 0, w, h);
        }

        using (var borderPen = new Pen(Border, Math.Max(1f, s)))
        using (var borderPath = RoundedRect(new RectangleF(s * 0.5f, s * 0.5f, w - s, h - s), CornerRadius * s))
        {
            g.DrawPath(borderPen, borderPath);
        }
        using (var innerPen = new Pen(Color.FromArgb(18, 255, 255, 255), Math.Max(1f, s)))
        using (var innerPath = RoundedRect(new RectangleF(s * 1.5f, s * 1.5f, Math.Max(1f, w - s * 3f), Math.Max(1f, h - s * 3f)), Math.Max(1f, (CornerRadius - 1f) * s)))
        {
            g.DrawPath(innerPen, innerPath);
        }

        using (var dividerBrush = new SolidBrush(Border))
        {
            foreach (var divider in dividers)
                g.FillRectangle(dividerBrush, divider.X, divider.Y, divider.Width, divider.Height);
        }

        PaintHeader(g, w, s);
        for (int i = 0; i < rows.Count; i++) PaintRow(g, rows[i], s);
    }

    void PaintHeader(Graphics g, int w, float s)
    {
        float headerH = HeaderHeight * s;
        using (var titleBrush = new SolidBrush(TextPrimary))
        {
            g.DrawString("Feather", titleFont, titleBrush, new RectangleF(16f * s, 0f, w - 32f * s, headerH), nearFormat);
        }

        string state = StateText(snapshot);
        Color dotColor = StateDotColor(state);
        SizeF textSize = g.MeasureString(state, pillFont, new SizeF(1000f, 1000f), nearFormat);
        if (!float.IsFinite(textSize.Width) || textSize.Width < 0f) textSize.Width = 0f;
        float padX = 9f * s, dot = 6f * s, gap = 6f * s;
        float pillW = padX * 2f + dot + gap + textSize.Width + 2f * s;
        float pillH = 22f * s;
        float pillX = w - 12f * s - pillW;
        float pillY = (headerH - pillH) / 2f;
        using (var pillPath = RoundedRect(new RectangleF(pillX, pillY, pillW, pillH), pillH / 2f))
        using (var pillBrush = new SolidBrush(Hover))
        {
            g.FillPath(pillBrush, pillPath);
        }
        float dotX = pillX + padX + dot / 2f;
        float dotY = pillY + pillH / 2f;
        using (var dotBrush = new SolidBrush(dotColor))
        {
            g.FillEllipse(dotBrush, dotX - dot / 2f, dotY - dot / 2f, dot, dot);
        }
        using (var stateBrush = new SolidBrush(TextPrimary))
        {
            g.DrawString(state, pillFont, stateBrush,
                new RectangleF(pillX + padX + dot + gap, pillY, textSize.Width + 4f * s, pillH), nearFormat);
        }
    }

    void PaintRow(Graphics g, RowLayout row, float s)
    {
        var item = row.Item;
        var rect = row.Bounds;
        bool active = row.Index == activeIndex && item.Enabled;
        bool pressed = row.Index == pressedIndex && item.Enabled;
        if (active)
        {
            float alpha = Math.Clamp(highlightAlpha, 0f, 1f);
            using var hoverPath = RoundedRect(rect, 8f * s);
            if (item.Destructive)
            {
                using var hoverBrush = new SolidBrush(Color.FromArgb((int)Math.Round(52f * alpha), QuitRed));
                g.FillPath(hoverBrush, hoverPath);
            }
            else
            {
                using var hoverBrush = new SolidBrush(Color.FromArgb((int)Math.Round(255f * alpha), Hover));
                g.FillPath(hoverBrush, hoverPath);
                if (pressed)
                {
                    using var pressBrush = new SolidBrush(Color.FromArgb((int)Math.Round(26f * alpha), 255, 255, 255));
                    g.FillPath(pressBrush, hoverPath);
                }
            }
            using var hoverBorder = new Pen(Color.FromArgb((int)Math.Round((pressed ? 66f : 32f) * alpha), 255, 255, 255), Math.Max(1f, s));
            g.DrawPath(hoverBorder, hoverPath);
        }

        float iconSize = IconSize * s;
        float iconX = rect.X + IconLeft * s;
        float iconY = rect.Y + (rect.Height - iconSize) / 2f;
        float textX = iconX + iconSize + IconTextGap * s;
        float textH = rect.Height;
        if (item.Section == 0)
        {
            bool live = snapshot.Listening || snapshot.Busy || snapshot.Speaking;
            Color iconColor = live ? LiveGreen : Accent;
            PaintIcon(g, item.Id, new RectangleF(iconX, iconY, iconSize, iconSize), iconColor, Math.Max(1f, 1.5f * s));
            float labelX = textX;
            float shortcutW = 0f;
            if (!string.IsNullOrEmpty(item.Shortcut))
            {
                SizeF size = g.MeasureString(item.Shortcut, hintFont, new SizeF(1000f, 1000f), farFormat);
                if (!float.IsFinite(size.Width) || size.Width < 0f) size.Width = 0f;
                shortcutW = size.Width + 8f * s;
                using var hintBrush = new SolidBrush(TextMuted);
                g.DrawString(item.Shortcut, hintFont, hintBrush,
                    new RectangleF(rect.Right - 12f * s - size.Width, rect.Y, size.Width + 4f * s, textH), farFormat);
            }
            using var labelBrush = new SolidBrush(TextPrimary);
            g.DrawString(item.Label, itemBoldFont, labelBrush,
                new RectangleF(labelX, rect.Y, Math.Max(1f, rect.Right - 12f * s - shortcutW - labelX), textH), nearFormat);
            return;
        }

        if (item.Kind == FeatherMenuItemKind.Toggle)
        {
            float switchW = ToggleWidth * s, switchH = ToggleHeight * s;
            float trackX = rect.Right - 12f * s - switchW;
            float trackY = rect.Y + (rect.Height - switchH) / 2f;
            var trackRect = new RectangleF(trackX, trackY, switchW, switchH);
            float progress = toggleProgress.TryGetValue(item.Id, out float p) ? p : (item.ToggleOn ? 1f : 0f);
            progress = Math.Clamp(progress, 0f, 1f);
            Color onColor = item.AccentAmber ? Amber : Accent;
            Color trackColor = Blend(Border, onColor, progress);
            Color iconColor = progress > 0.5f ? onColor : (active ? TextPrimary : TextMuted);
            PaintIcon(g, item.Id, new RectangleF(iconX, iconY, iconSize, iconSize), iconColor, Math.Max(1f, 1.5f * s));
            using (var trackPath = RoundedRect(trackRect, switchH / 2f))
            {
                using (var trackBrush = new SolidBrush(trackColor))
                    g.FillPath(trackBrush, trackPath);
                using var trackPen = new Pen(Color.FromArgb(Math.Clamp((int)Math.Round(38f + 42f * progress), 0, 255), 255, 255, 255), Math.Max(1f, s * 0.8f));
                g.DrawPath(trackPen, trackPath);
            }
            float inset = 2f * s;
            float knobD = switchH - inset * 2f;
            float knobX = trackX + inset + (switchW - inset * 2f - knobD) * progress;
            float knobY = trackY + inset;
            using (var knobShadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                g.FillEllipse(knobShadow, knobX, knobY + 1f * s, knobD, knobD);
            Color knobColor = Blend(TextMuted, TextPrimary, progress);
            using (var knobBrush = new SolidBrush(knobColor))
                g.FillEllipse(knobBrush, knobX, knobY, knobD, knobD);
            float labelRight = trackX - 10f * s;
            using var labelBrush = new SolidBrush(TextPrimary);
            g.DrawString(item.Label, itemFont, labelBrush,
                new RectangleF(textX, rect.Y, Math.Max(1f, labelRight - textX), textH), nearFormat);
            return;
        }

        Color labelColor;
        Color actionIconColor;
        if (!item.Enabled)
        {
            labelColor = Color.FromArgb(90, TextMuted);
            actionIconColor = Color.FromArgb(70, TextMuted);
        }
        else if (item.Destructive && active)
        {
            labelColor = QuitRed;
            actionIconColor = QuitRed;
        }
        else
        {
            labelColor = TextPrimary;
            actionIconColor = active ? TextPrimary : TextMuted;
        }
        PaintIcon(g, item.Id, new RectangleF(iconX, iconY, iconSize, iconSize), actionIconColor, Math.Max(1f, 1.5f * s));
        using (var labelBrush = new SolidBrush(labelColor))
        {
            g.DrawString(item.Label, itemFont, labelBrush,
                new RectangleF(textX, rect.Y, Math.Max(1f, rect.Right - 12f * s - textX), textH), nearFormat);
        }
    }

    static void PaintIcon(Graphics g, string id, RectangleF box, Color color, float stroke)
    {
        if (box.Width <= 0f || box.Height <= 0f) return;
        float x = box.X, y = box.Y, w = box.Width, h = box.Height;
        PointF P(float u, float v) => new(x + u * w, y + v * h);
        using var pen = new Pen(color, Math.Max(1f, stroke))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        switch (id)
        {
            case "start-stop":
            {
                using var head = RoundedRect(new RectangleF(x + w * 0.36f, y + h * 0.08f, w * 0.28f, h * 0.50f), w * 0.14f);
                g.DrawPath(pen, head);
                g.DrawArc(pen, x + w * 0.22f, y + h * 0.26f, w * 0.56f, h * 0.48f, 0f, 180f);
                g.DrawLine(pen, P(0.50f, 0.74f), P(0.50f, 0.92f));
                g.DrawLine(pen, P(0.32f, 0.92f), P(0.68f, 0.92f));
                break;
            }
            case "screen":
            {
                using var path = new GraphicsPath();
                path.AddBezier(P(0.06f, 0.50f), P(0.24f, 0.14f), P(0.76f, 0.14f), P(0.94f, 0.50f));
                path.AddBezier(P(0.94f, 0.50f), P(0.76f, 0.86f), P(0.24f, 0.86f), P(0.06f, 0.50f));
                path.CloseFigure();
                g.DrawPath(pen, path);
                g.DrawEllipse(pen, x + w * 0.36f, y + h * 0.36f, w * 0.28f, h * 0.28f);
                break;
            }
            case "audio":
            case "voice":
            {
                using var path = new GraphicsPath();
                path.AddPolygon(new[] { P(0.10f, 0.38f), P(0.30f, 0.38f), P(0.52f, 0.16f), P(0.52f, 0.84f), P(0.30f, 0.62f), P(0.10f, 0.62f) });
                path.CloseFigure();
                g.DrawPath(pen, path);
                g.DrawArc(pen, x + w * 0.48f, y + h * 0.30f, w * 0.30f, h * 0.40f, -48f, 96f);
                if (id == "audio")
                    g.DrawArc(pen, x + w * 0.48f, y + h * 0.16f, w * 0.48f, h * 0.68f, -48f, 96f);
                break;
            }
            case "ultrafast":
            {
                using var path = new GraphicsPath();
                path.AddPolygon(new[] { P(0.58f, 0.06f), P(0.20f, 0.56f), P(0.48f, 0.56f), P(0.40f, 0.94f), P(0.82f, 0.42f), P(0.54f, 0.42f) });
                path.CloseFigure();
                using var fill = new SolidBrush(Color.FromArgb(46, color));
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
                break;
            }
            case "dryrun":
            {
                g.DrawEllipse(pen, x + w * 0.18f, y + h * 0.18f, w * 0.64f, h * 0.64f);
                g.DrawLine(pen, P(0.50f, 0.02f), P(0.50f, 0.30f));
                g.DrawLine(pen, P(0.50f, 0.70f), P(0.50f, 0.98f));
                g.DrawLine(pen, P(0.02f, 0.50f), P(0.30f, 0.50f));
                g.DrawLine(pen, P(0.70f, 0.50f), P(0.98f, 0.50f));
                using var dot = new SolidBrush(color);
                g.FillEllipse(dot, x + w * 0.44f, y + h * 0.44f, w * 0.12f, h * 0.12f);
                break;
            }
            case "streamer":
            {
                using var dot = new SolidBrush(color);
                g.FillEllipse(dot, x + w * 0.40f, y + h * 0.40f, w * 0.20f, h * 0.20f);
                g.DrawArc(pen, x + w * 0.16f, y + h * 0.20f, w * 0.44f, h * 0.60f, 128f, 104f);
                g.DrawArc(pen, x + w * 0.40f, y + h * 0.20f, w * 0.44f, h * 0.60f, -52f, 104f);
                g.DrawArc(pen, x + w * 0.02f, y + h * 0.08f, w * 0.56f, h * 0.84f, 130f, 100f);
                g.DrawArc(pen, x + w * 0.42f, y + h * 0.08f, w * 0.56f, h * 0.84f, -50f, 100f);
                break;
            }
            case "mask":
            {
                using var path = new GraphicsPath();
                path.AddPolygon(new[] { P(0.50f, 0.06f), P(0.88f, 0.22f), P(0.82f, 0.62f), P(0.50f, 0.94f), P(0.18f, 0.62f), P(0.12f, 0.22f) });
                path.CloseFigure();
                using var fill = new SolidBrush(Color.FromArgb(34, color));
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
                g.DrawLine(pen, P(0.36f, 0.50f), P(0.46f, 0.60f));
                g.DrawLine(pen, P(0.46f, 0.60f), P(0.64f, 0.38f));
                break;
            }
            case "copy-obs":
            {
                using var back = RoundedRect(new RectangleF(x + w * 0.34f, y + h * 0.10f, w * 0.54f, h * 0.62f), w * 0.10f);
                g.DrawPath(pen, back);
                using var front = RoundedRect(new RectangleF(x + w * 0.12f, y + h * 0.28f, w * 0.54f, h * 0.62f), w * 0.10f);
                g.DrawPath(pen, front);
                break;
            }
            case "reset-card":
            {
                g.DrawArc(pen, x + w * 0.16f, y + h * 0.16f, w * 0.68f, h * 0.68f, -50f, 280f);
                g.DrawLine(pen, P(0.72f, 0.24f), P(0.54f, 0.24f));
                g.DrawLine(pen, P(0.72f, 0.24f), P(0.72f, 0.42f));
                break;
            }
            case "clear-drawings":
            {
                using var path = new GraphicsPath();
                path.AddPolygon(new[] { P(0.58f, 0.08f), P(0.90f, 0.40f), P(0.52f, 0.84f), P(0.22f, 0.84f), P(0.08f, 0.60f) });
                path.CloseFigure();
                g.DrawPath(pen, path);
                g.DrawLine(pen, P(0.34f, 0.60f), P(0.66f, 0.84f));
                g.DrawLine(pen, P(0.52f, 0.84f), P(0.92f, 0.84f));
                break;
            }
            case "control-panel":
            {
                g.DrawLine(pen, P(0.08f, 0.26f), P(0.92f, 0.26f));
                g.DrawLine(pen, P(0.08f, 0.50f), P(0.92f, 0.50f));
                g.DrawLine(pen, P(0.08f, 0.74f), P(0.92f, 0.74f));
                using var dot = new SolidBrush(color);
                g.FillEllipse(dot, x + w * 0.28f, y + h * 0.16f, w * 0.20f, h * 0.20f);
                g.FillEllipse(dot, x + w * 0.62f, y + h * 0.40f, w * 0.20f, h * 0.20f);
                g.FillEllipse(dot, x + w * 0.42f, y + h * 0.64f, w * 0.20f, h * 0.20f);
                break;
            }
            case "quit":
            {
                g.DrawArc(pen, x + w * 0.18f, y + h * 0.20f, w * 0.64f, h * 0.64f, -55f, 290f);
                g.DrawLine(pen, P(0.50f, 0.06f), P(0.50f, 0.46f));
                break;
            }
            default:
            {
                using var dot = new SolidBrush(color);
                g.FillEllipse(dot, x + w * 0.28f, y + h * 0.28f, w * 0.44f, h * 0.44f);
                break;
            }
        }
    }

    static Color StateDotColor(string state) => state switch
    {
        "Listening" => LiveGreen,
        "Working" => Accent,
        "Watching" => Accent,
        "Ultrafast" => Amber,
        _ => TextMuted
    };

    static Color Blend(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)Math.Round(a.A + (b.A - a.A) * t),
            (int)Math.Round(a.R + (b.R - a.R) * t),
            (int)Math.Round(a.G + (b.G - a.G) * t),
            (int)Math.Round(a.B + (b.B - a.B) * t));
    }

    static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        float r = Math.Max(0f, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f));
        var path = new GraphicsPath();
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

    protected override void Dispose(bool disposing)
    {
        if (disposed) return;
        if (disposing)
        {
            disposed = true;
            animTimer.Stop();
            animTimer.Dispose();
            DisposeFonts();
            nearFormat?.Dispose(); nearFormat = null;
            farFormat?.Dispose(); farFormat = null;
            try
            {
                var region = Region;
                if (region != null)
                {
                    Region = null;
                    region.Dispose();
                }
            }
            catch { }
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
}
