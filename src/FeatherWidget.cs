using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Lightning;

/// <summary>
/// Hosts the supplied Feather HTML overlay (ui/index.html?overlay) in a small transparent,
/// topmost WebView2 window. Input is accepted only inside a window Region shaped around the
/// orb and the variable-width pill; everything else reaches the desktop. The host owns speed:
/// speech transcripts are never forwarded into the page, so the page's own speed parsing can
/// never fight the host. State/level/speed/action pushes are coalesced and JSON-serialized.
/// </summary>
internal sealed class FeatherWidget : Form
{
    internal const string HostName = "feather.resource";
    internal const string Origin = "https://" + HostName;
    const int CssWidth = 420, CssHeight = 56;   // horizontal obsidian bar up to 396 px + shadow slack
    const int PillHeight = 44;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WS_EX_TOPMOST = 0x00000008;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x00000020;

    // Static drop contour from ui/motion.js, five cubic segments in the orb's -27..27 viewBox.
    static readonly float[] Contour =
    {
        -25.7f, 4.4f, -26.3f, -8.4f, -15.7f, -19.6f, -1.5f, -23.5f, 6.7f, -25.8f, 15.9f, -28.3f,
        20.7f, -23.6f, 25.4f, -19f, 26.7f, -7.8f, 25.4f, 1.3f, 23.4f, 15.2f, 14.8f, 25.8f, .2f, 26f,
        -14.2f, 26.2f, -25.1f, 17.7f, -25.7f, 4.4f
    };

    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(48, 49, 54) };
    readonly object gate = new();
    internal event Action StopRequested, ResumeRequested, MenuRequested, Crashed;
    internal event Action<string> CommandRequested;

    CoreWebView2Environment environment;
    Task<bool> initialize;
    volatile bool ready, failed;
    bool entryOpen, placed;
    readonly System.Windows.Forms.Timer savePositionTimer = new() { Interval = 350 };
    readonly System.Windows.Forms.Timer dragTimer = new() { Interval = 15 };
    readonly System.Windows.Forms.Timer stepAsideTimer = new() { Interval = 1200 };
    bool steppedAside;
    Point dragStartCursor, dragStartWindow;
    long dragStartTick;
    bool dragging;
    static readonly string PositionFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lightning", "widget-position.json");
    int pillWidth = 84;
    float scaleFactor = 1;
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> MessageCounts = new();

    // Coalescing pump: latest value per channel wins; only actual changes are serialized.
    string pendingState, sentState = "", pendingAction, sentAction = "";
    bool? pendingSpeed, sentSpeed;
    float? pendingLevel, sentLevel;
    bool stateDirty, actionDirty, flushing;

    public FeatherWidget()
    {
        Text = "Feather";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        savePositionTimer.Tick += (_, _) => { savePositionTimer.Stop(); SavePosition(); };
        dragTimer.Tick += (_, _) => DragTick();
        stepAsideTimer.Tick += (_, _) => ClearStepAside();
        AutoScaleMode = AutoScaleMode.None;
        // Match the charcoal pill fill so the rounded Region edge has zero white or black fringe.
        BackColor = Color.FromArgb(48, 49, 54);
        TransparencyKey = Color.Empty;
        Controls.Add(web);
        ApplyDpiSize();
    }

    internal bool Ready => ready;
    internal bool Failed => failed;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // Topmost in the style bits: Form.TopMost uses SetWindowPos without SWP_NOACTIVATE.
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    internal static string UiFolder => Path.Combine(AppContext.BaseDirectory, "ui");

    internal Task<bool> InitializeAsync()
    {
        lock (gate) return initialize ??= InitializeCoreAsync();
    }

    async Task<bool> InitializeCoreAsync()
    {
        try
        {
            if (!Directory.Exists(Path.Combine(UiFolder, "assets"))) throw new DirectoryNotFoundException(UiFolder);
            string userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Lightning", "WebView2");
            environment = await CoreWebView2Environment.CreateAsync(null, userData);
            await web.EnsureCoreWebView2Async(environment);
            var core = web.CoreWebView2;
            var settings = core.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.AreHostObjectsAllowed = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsScriptEnabled = true;
            settings.IsWebMessageEnabled = true;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsPinchZoomEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;

            core.SetVirtualHostNameToFolderMapping(HostName, UiFolder, CoreWebView2HostResourceAccessKind.Allow);
            core.NavigationStarting += (_, e) => { if (!Allowed(e.Uri)) e.Cancel = true; };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.DownloadStarting += (_, e) => { e.Cancel = true; e.Handled = true; };
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (Allowed(e.Request.Uri)) return;
                e.Response = environment.CreateWebResourceResponse(new MemoryStream(), 403, "Blocked", "");
            };
            core.ProcessFailed += (_, _) => Ui(() =>
            {
                failed = true;
                ready = false;
                Crashed?.Invoke();
                if (!IsDisposed) Hide();
            });
            core.WebMessageReceived += (_, e) =>
            {
                // The event args are only valid inside the handler; snapshot the JSON before marshalling to the UI thread.
                string messageJson;
                try { messageJson = e.WebMessageAsJson; } catch { return; }
                Ui(() => OnMessage(messageJson));
            };
            await core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript());

            var navigated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Completed(object sender, CoreWebView2NavigationCompletedEventArgs e) => navigated.TrySetResult(e.IsSuccess);
            web.NavigationCompleted += Completed;
            core.Navigate(Origin + "/index.html?overlay");
            using var navTimeoutCts = new CancellationTokenSource();
            var navDelay = Task.Delay(10000, navTimeoutCts.Token);
            bool loaded = await Task.WhenAny(navigated.Task, navDelay) == navigated.Task && navigated.Task.Result;
            navTimeoutCts.Cancel();
            web.NavigationCompleted -= Completed;
            if (!loaded) throw new InvalidOperationException("Feather page did not load.");
            string probe = await core.ExecuteScriptAsync("typeof Feather==='object'&&typeof Feather.setState==='function'");
            if (probe != "true") throw new InvalidOperationException("Feather page script missing.");
            if (IsDisposed || Disposing)
            {
                failed = true;
                return false;
            }
            ready = true;
            return true;
        }
        catch (Exception ex)
        {
            Program.Log("webview init failed: " + ex.Message);
            failed = true;
            return false;
        }
    }

    static bool Allowed(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        string.Equals(u.Host, HostName, StringComparison.OrdinalIgnoreCase);

    void Ui(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (!InvokeRequired) { action(); return; }
        try { BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    // ---- host -> page: coalesced, serialized pushes. Speech transcripts are never sent. ----

    internal void PushState(string state, string action)
    {
        state ??= "";
        action ??= "";
        lock (gate)
        {
            pendingState = state;
            pendingAction = action;
            stateDirty = pendingState != sentState;
            actionDirty = pendingAction != sentAction;
            if (!stateDirty && !actionDirty) return;
        }
        Kick();
    }

    internal void PushSpeed(bool on)
    {
        lock (gate)
        {
            if (pendingSpeed == on || (pendingSpeed == null && sentSpeed == on)) return;
            pendingSpeed = on;
        }
        Kick();
    }

    internal void PushLevel(float normalized)
    {
        if (!float.IsFinite(normalized)) normalized = 0f;
        normalized = Math.Clamp(normalized, 0, 1);
        lock (gate)
        {
            if (pendingLevel == normalized) return;
            if (pendingLevel == null && sentLevel == normalized) return;
            pendingLevel = normalized;
        }
        Kick();
    }

    void Kick()
    {
        if (!ready || IsDisposed) return;
        lock (gate)
        {
            bool speedDirty = pendingSpeed.HasValue && pendingSpeed != sentSpeed;
            bool levelDirty = pendingLevel.HasValue && pendingLevel != sentLevel;
            if (!stateDirty && !actionDirty && !speedDirty && !levelDirty) return;
        }
        Ui(FlushAsync);
    }

    async void FlushAsync()
    {
        lock (gate)
        {
            if (flushing) return;
            flushing = true;
        }
        bool aborted = false;
        try
        {
            while (ready && !IsDisposed)
            {
                if (web.CoreWebView2 == null) { aborted = true; failed = true; ready = false; break; }
                string state, action, script;
                bool? speed;
                float? level;
                lock (gate)
                {
                    state = stateDirty ? pendingState : null;
                    action = actionDirty ? pendingAction : null;
                    speed = pendingSpeed.HasValue && pendingSpeed != sentSpeed ? pendingSpeed : null;
                    level = pendingLevel.HasValue && pendingLevel != sentLevel ? pendingLevel : null;
                    if (state == null && action == null && speed == null && level == null)
                    {
                        stateDirty = actionDirty = false;
                        return;
                    }
                    var parts = new StringBuilder();
                    // Action first: the page's setAction forces the acting state, and setState
                    // for a non-acting state clears the action — order decides which one sticks.
                    if (action != null) parts.Append("Feather.setAction(").Append(JsonSerializer.Serialize(action)).Append(");");
                    if (state != null) parts.Append("Feather.setState(").Append(JsonSerializer.Serialize(state)).Append(");");
                    if (speed != null) parts.Append("Feather.setSpeedMode(").Append(speed.Value ? "true" : "false").Append(");");
                    if (level != null) parts.Append("Feather.setAudioLevel(")
                        .Append(level.Value.ToString("0.###", CultureInfo.InvariantCulture)).Append(");");
                    script = parts.ToString();
                    stateDirty = actionDirty = false;
                }
                try
                {
                    if (speed != null)
                    {
                        var edge = speed.Value ? Color.FromArgb(98, 70, 18) : Color.FromArgb(48, 49, 54);
                        BackColor = edge;
                        web.DefaultBackgroundColor = edge;
                    }
                    await web.CoreWebView2.ExecuteScriptAsync(script);
                    lock (gate)
                    {
                        if (state != null) { sentState = state; stateDirty = pendingState != sentState; }
                        if (action != null) { sentAction = action; actionDirty = pendingAction != sentAction; }
                        if (speed != null) { sentSpeed = speed; if (pendingSpeed == sentSpeed) pendingSpeed = null; }
                        if (level != null) sentLevel = level;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or NullReferenceException or ObjectDisposedException or COMException)
                {
                    aborted = true;
                    failed = true;
                    ready = false;
                    return; // webview gone; ProcessFailed or re-init will surface it
                }
                catch (Exception ex)
                {
                    Program.Log("widget flush: " + ex.Message);
                    aborted = true;
                    failed = true;
                    ready = false;
                    return;
                }
                lock (gate)
                {
                    bool more = stateDirty || actionDirty ||
                        (pendingSpeed.HasValue && pendingSpeed != sentSpeed) ||
                        (pendingLevel.HasValue && pendingLevel != sentLevel);
                    if (!more) return;
                }
                await Task.Delay(16); // bound script round-trips while levels stream in
            }
        }
        finally
        {
            bool again;
            lock (gate)
            {
                flushing = false;
                again = !aborted && ready && !IsDisposed && (stateDirty || actionDirty ||
                    (pendingSpeed.HasValue && pendingSpeed != sentSpeed) ||
                    (pendingLevel.HasValue && pendingLevel != sentLevel));
            }
            if (again) Kick();
        }
    }

    // ---- page -> host bridge messages ----

    void OnMessage(string json)
    {
        if (!ready || string.IsNullOrEmpty(json)) return;
        string type = null, text = null;
        int pill = 0;
        bool open = false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String) return;
            type = kind.GetString();
            if (root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String) text = t.GetString();
            if (root.TryGetProperty("pill", out var p) && p.ValueKind == JsonValueKind.Number)
            {
                if (p.TryGetInt32(out int pi)) pill = pi;
                else if (p.TryGetDouble(out double pd) && double.IsFinite(pd)) pill = (int)Math.Round(Math.Clamp(pd, 0, 100000));
            }
            if (root.TryGetProperty("open", out var o) && o.ValueKind is JsonValueKind.True or JsonValueKind.False) open = o.GetBoolean();
        }
        catch (JsonException) { return; }
        catch (InvalidOperationException) { return; }
        catch (FormatException) { return; }

        if (type != null)
        {
            if (type.Length > 48) type = type[..48];
            if (MessageCounts.ContainsKey(type) || MessageCounts.Count < 64)
                MessageCounts.AddOrUpdate(type, 1, (_, count) => count + 1);
        }
        try
        {
            switch (type)
            {
                case "interrupt": StopRequested?.Invoke(); break;
                case "resume": ResumeRequested?.Invoke(); break;
                case "command":
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        string command = text.Trim();
                        if (command.Length > 2000) command = command[..2000];
                        CommandRequested?.Invoke(command);
                    }
                    break;
                case "menu": MenuRequested?.Invoke(); break;
                case "dragstart": BeginDrag(); break;
                case "drag": break; // native drag timer follows the global cursor, even if WebView2 loses capture
                case "entry": SetEntryMode(open); break;
                case "layout": if (pill > 0 && pill != pillWidth) { pillWidth = pill; ApplyShape(); } break;
                // speed/state echoes are observed only: the host is the speed authority (no feedback loop).
            }
        }
        catch (Exception ex) { Program.Log("widget message: " + ex.Message); }
    }

    void BeginDrag()
    {
        if (dragging || IsDisposed || !IsHandleCreated) return;
        var c = Actions.Cursor();
        dragStartCursor = new Point(c.X, c.Y);
        dragStartWindow = Location;
        dragStartTick = Environment.TickCount64;
        dragging = true;
        dragTimer.Stop();
        dragTimer.Start();
    }

    void EndDrag(bool save)
    {
        bool was = dragging;
        dragging = false;
        try { dragTimer.Stop(); } catch { }
        if (was && save) ScheduleSavePosition();
    }

    void DragTick()
    {
        if (!dragging) { dragTimer.Stop(); return; }
        // Never leave the 15 ms drag timer stuck if the mouse-up was lost or the widget was hidden.
        if (IsDisposed || !Visible || Environment.TickCount64 - dragStartTick > 60000)
        {
            EndDrag(true);
            return;
        }
        if ((GetAsyncKeyState(0x01) & 0x8000) == 0)
        {
            EndDrag(true);
            return;
        }
        var c = Actions.Cursor();
        var target = ClampToScreens(dragStartWindow.X + c.X - dragStartCursor.X,
            dragStartWindow.Y + c.Y - dragStartCursor.Y);
        if (target != Location)
        {
            Location = target;
            AnnotationBoard.I?.RepositionIfAnchored();
        }
    }

    Rectangle ScreenBounds()
    {
        var vs = SystemInformation.VirtualScreen;
        return new Rectangle(vs.Left, vs.Top, vs.Width, vs.Height);
    }

    Point ClampToScreens(int x, int y)
    {
        var screens = Screen.AllScreens;
        if (screens.Length == 0)
        {
            var bounds = ScreenBounds();
            return new Point(
                Math.Clamp(x, bounds.Left, Math.Max(bounds.Left, bounds.Right - Width)),
                Math.Clamp(y, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - Height)));
        }
        var center = new Point(x + Width / 2, y + Height / 2);
        Screen target = screens.FirstOrDefault(s => s.WorkingArea.Contains(center)) ?? Screen.FromPoint(center);
        var wa = target.WorkingArea;
        return new Point(
            Math.Clamp(x, wa.Left, Math.Max(wa.Left, wa.Right - Width)),
            Math.Clamp(y, wa.Top, Math.Max(wa.Top, wa.Bottom - Height)));
    }

    void ScheduleSavePosition()
    {
        if (!IsHandleCreated || IsDisposed) return;
        savePositionTimer.Stop();
        savePositionTimer.Start();
    }

    void SavePosition()
    {
        try
        {
            if (!placed || WindowState != FormWindowState.Normal) return;
            Directory.CreateDirectory(Path.GetDirectoryName(PositionFile));
            string temp = PositionFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new { x = Left, y = Top }));
            File.Move(temp, PositionFile, true);
        }
        catch { }
    }

    bool TryRestorePosition(out Point point)
    {
        point = default;
        try
        {
            if (!File.Exists(PositionFile)) return false;
            var info = new FileInfo(PositionFile);
            if (info.Length > 4096 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(PositionFile));
            if (!doc.RootElement.TryGetProperty("x", out var x) || !doc.RootElement.TryGetProperty("y", out var y)) return false;
            int px = x.GetInt32(), py = y.GetInt32();
            if (px < -100000 || px > 100000 || py < -100000 || py > 100000) return false;
            var savedRect = new Rectangle(px, py, Width, Height);
            if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(savedRect))) return false;
            point = ClampToScreens(px, py);
            return true;
        }
        catch { return false; }
    }

    void SetEntryMode(bool open)
    {
        if (open == entryOpen || IsDisposed || Disposing || !IsHandleCreated) return;
        entryOpen = open;
        int style = GetWindowLong(Handle, GWL_EXSTYLE);
        int next = open ? style & ~WS_EX_NOACTIVATE : style | WS_EX_NOACTIVATE;
        if (next != style)
        {
            SetWindowLong(Handle, GWL_EXSTYLE, next);
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0037u);
        }
        if (open)
        {
            Activate();
            web.Focus();
            if (ready && web.CoreWebView2 != null)
            {
                try { _ = web.CoreWebView2.ExecuteScriptAsync("document.getElementById('prompt').focus()"); }
                catch { }
            }
        }
    }

    // ---- shape, size, placement ----

    void ApplyDpiSize()
    {
        int dpi = DeviceDpi;
        float sf = dpi > 0 ? dpi / 96f : 1f;
        if (!float.IsFinite(sf) || sf <= 0f) sf = 1f;
        scaleFactor = Math.Clamp(sf, 0.5f, 4f);
        Size = new Size(
            Math.Max(1, (int)Math.Round(CssWidth * scaleFactor)),
            Math.Max(1, (int)Math.Round(CssHeight * scaleFactor)));
        ApplyShape();
    }

    internal void PlaceTopCenter()
    {
        var area = Screen.PrimaryScreen.WorkingArea;
        int margin = (int)Math.Round(10 * scaleFactor);
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + margin);
        placed = true;
    }

    void RestoreOrPlaceTopCenter()
    {
        if (Environment.GetEnvironmentVariable("FEATHER_RESTORE_POS") == "1" && TryRestorePosition(out var saved))
        {
            Location = saved;
            placed = true;
            return;
        }
        PlaceTopCenter();
    }

    void ClampCurrentPosition()
    {
        var clamped = ClampToScreens(Left, Top);
        if (clamped != Location) Location = clamped;
        ScheduleSavePosition();
    }

    void ApplyShape()
    {
        if (!IsHandleCreated && !IsDisposed) CreateHandle();
        if (Width <= 0 || Height <= 0) return;
        float scale = scaleFactor;
        float cx = Width / 2f, cy = Height / 2f;
        // Inset by ~1 px inside #pill so the rounded Region stays strictly on opaque charcoal (no white/blank seam).
        float pw = Math.Clamp(pillWidth, 162, 396) * scale - 2f;
        float ph = PillHeight * scale - 2f;
        var pill = new RectangleF(cx - pw / 2f, cy - ph / 2f, pw, ph);
        using var pillPath = new GraphicsPath();
        pillPath.AddRoundedRectangle(pill, new SizeF(ph / 2f, ph / 2f));
        var shape = new Region(pillPath);
        var previous = Region;
        Region = shape;
        previous?.Dispose();
        UpdateCachedVisual();
    }

    readonly object visualGate = new();
    Rectangle cachedBounds;
    bool cachedVisible;
    float cachedScale = 1f;
    int cachedPillWidth = 172;

    void UpdateCachedVisual()
    {
        lock (visualGate)
        {
            cachedBounds = Bounds;
            cachedVisible = Visible;
            cachedScale = scaleFactor > 0 ? scaleFactor : 1f;
            cachedPillWidth = pillWidth > 0 ? pillWidth : 172;
        }
    }

    internal bool ContainsVisual(int screenX, int screenY)
    {
        Rectangle b;
        bool vis;
        float s;
        int pwCss;
        lock (visualGate) { b = cachedBounds; vis = cachedVisible; s = cachedScale; pwCss = cachedPillWidth; }
        if (!vis || !b.Contains(screenX, screenY)) return false;
        float lx = screenX - b.Left, ly = screenY - b.Top;
        float cx = b.Width / 2f, cy = b.Height / 2f;
        float pw = Math.Clamp(pwCss, 162, 396) * s + 4f, ph = PillHeight * s + 4f;
        return lx >= cx - pw / 2f && lx <= cx + pw / 2f && ly >= cy - ph / 2f && ly <= cy + ph / 2f;
    }

    internal string VisualBoundsSummary()
    {
        lock (visualGate) return $"bounds={cachedBounds} vis={cachedVisible} pill={cachedPillWidth}";
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        UpdateCachedVisual();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateCachedVisual();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (Environment.GetEnvironmentVariable("FEATHER_CAPTURE_HUD") != "1") SetWindowDisplayAffinity(Handle, 0x11);
        ApplyDpiSize();
        if (ready)
        {
            try { BeginInvoke(new Action(Kick)); }
            catch (InvalidOperationException) { }
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        e.Cancel = true;
        base.OnDpiChanged(e);
        ApplyDpiSize();
        if (placed) Location = ClampToScreens(Left, Top);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && !placed) RestoreOrPlaceTopCenter();
        if (Visible) ApplyShape();
        else EndDrag(true);
        // Never leave activation enabled on a hidden widget (it would steal focus when shown again).
        if (!Visible && entryOpen) SetEntryMode(false);
        UpdateCachedVisual();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x007E && Visible && placed)
        {
            try { BeginInvoke(ClampCurrentPosition); } catch (InvalidOperationException) { }
        }
        // Clicks are delivered but never activate; while the prompt is open (entry mode) allow activation.
        if (m.Msg == 0x0021) { m.Result = (IntPtr)(entryOpen ? 1 : 3); return; } // WM_MOUSEACTIVATE -> MA_ACTIVATE / MA_NOACTIVATE
        base.WndProc(ref m);
    }

    // ---- runtime assets ----

    string CursorDataUrl()
    {
        try
        {
            string file = Path.Combine(UiFolder, "assets", "Cursor.png");
            using var source = new Bitmap(file);
            var sized = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(sized))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(source, 0, 0, 32, 32);
            }
            using var memory = new MemoryStream();
            sized.Save(memory, System.Drawing.Imaging.ImageFormat.Png);
            sized.Dispose();
            return "data:image/png;base64," + Convert.ToBase64String(memory.ToArray());
        }
        catch { return "none"; }
    }

    string BridgeScript()
    {
        // Runtime host adaptation only; the shipped files in ui/ stay byte-identical.
        string cursor = CursorDataUrl();
        return """
(() => {
  const post = (type, detail) => {
    try { window.chrome.webview.postMessage(Object.assign({ type }, detail || {})); } catch (_) {}
  };
  for (const type of ['interrupt', 'resume', 'command'])
    window.addEventListener('feather:' + type, ({ detail }) => post(type, detail || {}));

  document.addEventListener('DOMContentLoaded', () => {
    const orb = document.getElementById('orb'), pill = document.getElementById('pill'),
      field = document.getElementById('prompt'), sun = document.getElementById('sun');
    if (!orb || !pill || !field) return;

    // Cropped host: the native HudEffects layer owns monitor corner lighting.
    if (sun) sun.style.display = 'none';

    // Supplied brand cursor over the Feather UI only; the system cursor is never touched.
    const style = document.createElement('style');
    style.textContent = '*{cursor:url("assets/Feather.cur"),url("CURSOR_DATA") 26 3,auto!important}'
      + 'button:focus-visible{outline:none!important}';
    document.head.append(style);
    document.addEventListener('pointerup', () => {
      setTimeout(() => { const a = document.activeElement; if (a && a.tagName === 'BUTTON') a.blur(); }, 0);
    }, true);

    const report = () => post('layout', { pill: pill.offsetWidth });
    new ResizeObserver(report).observe(pill);
    report();

    // Drag moves the native form; in-page repositioning is replaced, not patched.
    let drag = null, moved = false;
    orb.onpointerdown = e => {
      if (e.button !== 0) return;
      moved = false;
      // Screen coordinates stay stable while the native host moves under the pointer.
      drag = { x: e.screenX, y: e.screenY };
      try { orb.setPointerCapture(e.pointerId); } catch (_) {}
      post('dragstart');
    };
    orb.onpointermove = e => {
      if (!drag) return;
      const dx = e.screenX - drag.x, dy = e.screenY - drag.y;
      if (!moved && Math.hypot(dx, dy) < 4) return;
      moved = true;
      post('drag', { dx, dy });
    };
    orb.onpointerup = () => { drag = null; };
    orb.onpointercancel = () => { drag = null; };
    orb.onlostpointercapture = () => drag = null;
    document.addEventListener('click', e => {
      if (moved && orb.contains(e.target)) {
        moved = false;
        e.stopPropagation();
        e.preventDefault();
      }
    }, true);

    new MutationObserver(() => post('entry', { open: !field.hidden }))
      .observe(field, { attributes: true, attributeFilter: ['hidden'] });

    document.addEventListener('contextmenu', e => { e.preventDefault(); post('menu'); });
  });
})();
""".Replace("CURSOR_DATA", cursor);
    }

    // ---- integration test hook (synthetic inputs only; invoked by an external runner) ----

    internal async Task<string> IntegrationTestAsync(string capturePath, Action<string> log)
    {
        if (!ready && !await InitializeAsync()) return "INIT FAILED";
        var core = web.CoreWebView2;
        var lines = new List<string>();
        void Note(string line) { lines.Add(line); log?.Invoke(line); }

        int interrupts = 0, resumes = 0, menus = 0, entries = 0;
        var commands = new List<string>();
        StopRequested += () => interrupts++;
        ResumeRequested += () => resumes++;
        MenuRequested += () => menus++;
        CommandRequested += text => commands.Add(text);

        async Task<string> Eval(string js) => await core.ExecuteScriptAsync(js);
        async Task<bool> WaitFor(string js, int ms = 2500)
        {
            for (int waited = 0; waited < ms; waited += 60)
            {
                if (await Eval(js) == "true") return true;
                await Task.Delay(60);
            }
            return false;
        }

        Note("loaded=" + await Eval("document.readyState"));
        Note("api=" + await Eval("typeof Feather"));
        Note("initial=" + await Eval("JSON.stringify(Feather.getState())"));
        Note("sun hidden=" + await Eval("getComputedStyle(document.getElementById('sun')).display==='none'"));
        Note("cursor rule=" + await Eval("getComputedStyle(document.getElementById('orb')).cursor.includes('Feather.cur')"));
        Note("orb onclick attached=" + await Eval("typeof document.getElementById('orb').onclick"));

        // State, speed, level and action go through the live overlay when present — the same
        // channel production uses — so the test never fights the overlay's own state pump.
        var overlay = Overlay.I;
        if (overlay != null)
        {
            overlay.SetMic(MicState.Listening, false);
            Note("overlay listening -> " + await WaitFor("Feather.getState().state==='listening'"));
            overlay.SetSpeed(true);
            Note("overlay speed -> " + await WaitFor("Feather.getState().lightning===true"));
            overlay.SetLevel(55);
            Note("overlay level -> " + await WaitFor("Feather.getState().level>0.4"));
            overlay.SetLevel(0);
            overlay.Speaking = () => true;
            Note("speaking action -> " + await WaitFor("Feather.getState().action==='Speaking'"));
            overlay.Speaking = null;
        }
        else Note("overlay missing — state channel unverified");

        await Eval("document.getElementById('stop').click()");
        for (int i = 0; i < 40 && interrupts == 0; i++) await Task.Delay(50);
        Note("interrupt event -> " + (interrupts > 0));
        Note("interrupted state -> " + await Eval("Feather.getState().state"));
        overlay?.SetSpeed(false);
        overlay?.SetMic(MicState.Paused, false); // what the controller does on stop
        await Task.Delay(200);

        await Eval("document.getElementById('stop').click()");
        for (int i = 0; i < 40 && resumes == 0; i++) await Task.Delay(50);
        Note("resume event -> " + (resumes > 0));
        overlay?.SetMic(MicState.Listening, false);

        Note("pre-entry probe=" + await Eval("JSON.stringify({hidden:document.getElementById('prompt').hidden,state:Feather.getState().state})"));
        await Eval("""
window.__log=[];
const pf=document.getElementById('prompt');
pf.addEventListener('blur',()=>__log.push('blur'));
pf.addEventListener('focus',()=>__log.push('focus'));
new MutationObserver(()=>__log.push('hidden='+pf.hidden)).observe(pf,{attributes:true,attributeFilter:['hidden']});
'instrumented'
""");
        Note("orb click eval=" + await Eval("document.getElementById('orb').click();'fired'"));
        await Task.Delay(350);
        Note("post-click probe=" + await Eval("JSON.stringify({hidden:document.getElementById('prompt').hidden,active:(document.activeElement||{}).id||'',focus:document.hasFocus()})"));
        Note("entry trace=" + await Eval("JSON.stringify(window.__log)"));
        bool opened = await WaitFor("!document.getElementById('prompt').hidden", 900);
        Note("entry opens -> " + opened);
        Note("entry msg count -> " + MessageCounts.GetValueOrDefault("entry"));
        await Eval("""
const f=document.getElementById('prompt');
f.value='integration probe';
f.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true}));
""");
        for (int i = 0; i < 40 && commands.Count == 0; i++) await Task.Delay(50);
        Note("command event -> " + (commands.Count > 0 ? commands[0] : "MISSING"));
        entries = await Eval("document.getElementById('prompt').hidden") == "true" ? 1 : 0;
        Note("entry closed after command -> " + (entries == 1));

        int dragsBefore = MessageCounts.GetValueOrDefault("drag");
        var before = Location;
        string dragEval = await Eval("""
try {
  const orb=document.getElementById('orb');
  const r=orb.getBoundingClientRect(),cx=r.left+r.width/2,cy=r.top+r.height/2;
  const down=new PointerEvent('pointerdown',{button:0,pointerId:7,clientX:cx,clientY:cy,bubbles:true});
  orb.dispatchEvent(down);
  orb.dispatchEvent(new PointerEvent('pointermove',{pointerId:7,clientX:cx-64,clientY:cy-44,bubbles:true}));
  'dispatched ok'
} catch(err) { 'threw: '+err.message }
""");
        Note("drag eval=" + dragEval);
        for (int i = 0; i < 30 && Location == before; i++) await Task.Delay(50);
        var movedBy = new Point(Location.X - before.X, Location.Y - before.Y);
        Note("drag msgs -> " + (MessageCounts.GetValueOrDefault("drag") - dragsBefore) +
            " dragstart msgs -> " + MessageCounts.GetValueOrDefault("dragstart"));
        Note("drag moved form -> " + (Location != before) + " delta=" + movedBy.X + "," + movedBy.Y +
            " expected~" + (int)(-64 * scaleFactor) + "," + (int)(-44 * scaleFactor));

        await Eval("document.dispatchEvent(new MouseEvent('contextmenu',{bubbles:true}))");
        for (int i = 0; i < 30 && menus == 0; i++) await Task.Delay(50);
        Note("menu event -> " + (menus > 0));

        Note("region shaped -> " + (Region != null));
        Note("pill width reported -> " + pillWidth);

        using (var stream = File.Create(capturePath))
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        using (var shot = new Bitmap(capturePath))
        {
            var corner = shot.GetPixel(2, 2);
            var mid = shot.GetPixel(shot.Width / 2, shot.Height / 2 - (int)(11 * scaleFactor));
            Note("capture=" + capturePath + " " + shot.Width + "x" + shot.Height);
            Note("capture corner alpha=" + corner.A + " orb alpha=" + mid.A);
        }
        Note("DONE");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Echo-style STEP_ASIDE: temporarily turns the pill click-through so a click underneath lands cleanly.</summary>
    internal void StepAside(int durationMs = 1200)
    {
        if (IsDisposed) return;
        int ms = Math.Clamp(durationMs, 250, 5000);
        void Apply()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (!steppedAside)
            {
                steppedAside = true;
                int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                SetWindowLong(Handle, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT);
            }
            stepAsideTimer.Stop();
            stepAsideTimer.Interval = ms;
            stepAsideTimer.Start();
        }
        try { if (InvokeRequired) BeginInvoke(Apply); else Apply(); } catch { }
    }

    void ClearStepAside()
    {
        stepAsideTimer.Stop();
        if (!steppedAside || IsDisposed || !IsHandleCreated) return;
        steppedAside = false;
        int ex = GetWindowLong(Handle, GWL_EXSTYLE);
        SetWindowLong(Handle, GWL_EXSTYLE, ex & ~WS_EX_TRANSPARENT);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ready = false;
            EndDrag(false);
            ClearStepAside();
            stepAsideTimer.Stop();
            savePositionTimer.Stop();
            dragTimer.Stop();
            stepAsideTimer.Dispose();
            savePositionTimer.Dispose();
            dragTimer.Dispose();
            web.Dispose();
            environment = null;
        }
        base.Dispose(disposing);
    }

    static int GetWindowLong(IntPtr hwnd, int index) => IntPtr.Size == 8
        ? (int)GetWindowLongPtr64(hwnd, index) : GetWindowLong32(hwnd, index);

    static void SetWindowLong(IntPtr hwnd, int index, int value)
    {
        if (IntPtr.Size == 8) SetWindowLongPtr64(hwnd, index, (IntPtr)value);
        else SetWindowLong32(hwnd, index, value);
    }

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong32(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong32(IntPtr hwnd, int index, int value);
}
