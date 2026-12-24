using System.Runtime.InteropServices;
using static Lightning.ListeningBadge;

namespace Lightning;

public sealed class Overlay : LayerWindow
{
    public static Overlay I { get; private set; }
    readonly ListeningBadge badge = new();
    readonly HudEffects effects;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 32 };
    readonly FeatherWidget widget;
    readonly byte[] rawInputBuf = new byte[64];
    const uint WdaNone = 0x00000000;
    const uint WdaExcludeFromCapture = 0x00000011;
    long last, flashAt = -10000;
    internal long SlowFrames { get; private set; }
    int level;
    float amplitude, phase, dpiScale = 1f;
    string lastWidgetState = "", lastWidgetAction = "";
    internal float DpiScale => dpiScale > 0f ? dpiScale : Math.Clamp(DeviceDpi / 96f, 0.5f, 4f);
    string liveAction = "";
    long liveActionUntil;
    bool fast, hover, pressed, sharing, badgeDrawn;
    volatile bool widgetActive, timerRunning;
    volatile bool widgetReadyPending, widgetReadyOk;
    volatile MicState mic = MicState.Starting;
    internal bool IsFast => fast;
    Rectangle placement;
    internal event Action Toggle, OpenLauncher, MenuRequested, UserInput;
    internal event Action<string> Result;
    internal event Action StopRequested, ResumeRequested;
    internal event Action<string> CommandRequested;
    Func<bool> working, speaking;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<bool> Working
    {
        get => working;
        set { working = value; NotifyActivityChanged(); }
    }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<bool> Speaking
    {
        get => speaking;
        set { speaking = value; NotifyActivityChanged(); }
    }

    internal FeatherWidget Widget => widget;

    public Overlay() : base(false)
    {
        I = this;
        effects = new(this);
        Text = "Feather";
        Cursor = Cursors.Hand;
        AccessibleRole = AccessibleRole.PushButton;
        widget = new FeatherWidget();
        widget.StopRequested += () => StopRequested?.Invoke();
        widget.ResumeRequested += () => ResumeRequested?.Invoke();
        widget.CommandRequested += text => CommandRequested?.Invoke(text);
        widget.MenuRequested += RequestMenu;
        widget.Crashed += () => Ui(() => { widgetActive = false; SyncWidget(); WakeTimer(); if (Visible) Render(); });
        timer.Tick += (_, _) => Render();
        VisibleChanged += (_, _) =>
        {
            if (IsDisposed || Disposing) return;
            timer.Enabled = Visible;
            timerRunning = Visible;
            if (Visible) { EnsureRawInputSink(logSuccess: false); last = Environment.TickCount64; Position(); }
            else effects.Dispose();
            SyncWidget();
        };
        DpiChanged += (_, _) =>
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(Position); } catch (InvalidOperationException) { }
        };
        _ = InitializeWidget();
    }

    async Task InitializeWidget()
    {
        bool ok = await widget.InitializeAsync();
        if (IsDisposed || Disposing) return;
        widgetReadyOk = ok && !widget.Failed;
        widgetReadyPending = true;
        if (IsHandleCreated) Ui(ApplyWidgetReady);
    }

    void ApplyWidgetReady()
    {
        if (!widgetReadyPending) return;
        widgetReadyPending = false;
        widgetActive = widgetReadyOk;
        SyncWidget();
        if (Visible) { last = Environment.TickCount64; Render(); }
    }

    protected override void CreateHandle()
    {
        base.CreateHandle();
        ApplyCaptureAffinity();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Raw input registration is tied to the window handle; re-register whenever WinForms creates/recreates it.
        EnsureRawInputSink(logSuccess: true);
        // WebView2 init can finish before the overlay handle exists; Ui() would drop the callback, so apply it here.
        if (widgetReadyPending) ApplyWidgetReady();
    }

    static bool CaptureHudAllowed()
    {
        string env = Environment.GetEnvironmentVariable("FEATHER_CAPTURE_HUD");
        if (!string.IsNullOrEmpty(env)) return string.Equals(env, "1", StringComparison.Ordinal);
        return FeatherConfig.Current.ShowHudInCapture;
    }

    void ApplyCaptureAffinity()
    {
        if (IsDisposed || Disposing) return;
        uint affinity = CaptureHudAllowed() ? WdaNone : WdaExcludeFromCapture;
        if (IsHandleCreated && !SetWindowDisplayAffinity(Handle, affinity))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 0) Program.Log("overlay capture affinity failed err=" + err);
        }
        var w = widget;
        if (w != null && !w.IsDisposed && w.IsHandleCreated && !SetWindowDisplayAffinity(w.Handle, affinity))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 0) Program.Log("widget capture affinity failed err=" + err);
        }
    }

    void UnregisterRawInputSink()
    {
        if (rawInputHwnd == 0) return;
        rawInputHwnd = 0;
        try
        {
            var remove = new RawInputDevice[]
            {
                new() { UsagePage = 1, Usage = 2, Flags = 0x1, Target = IntPtr.Zero },
                new() { UsagePage = 1, Usage = 6, Flags = 0x1, Target = IntPtr.Zero },
            };
            RegisterRawInputDevices(remove, 2, (uint)Marshal.SizeOf<RawInputDevice>());
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RawInputDevice { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);
    long rawInputHwnd;

    void EnsureRawInputSink(bool logSuccess)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        IntPtr hwnd = Handle;
        // RIDEV_INPUTSINK (0x100) delivers WM_INPUT even while another app is foreground.
        var devices = new RawInputDevice[]
        {
            new() { UsagePage = 1, Usage = 2, Flags = 0x100, Target = hwnd },
            new() { UsagePage = 1, Usage = 6, Flags = 0x100, Target = hwnd },
        };
        if (!RegisterRawInputDevices(devices, 2, (uint)Marshal.SizeOf<RawInputDevice>()))
        {
            Program.Log("Overlay raw input registration failed err=" + Marshal.GetLastWin32Error() + " hwnd=0x" + hwnd.ToInt64().ToString("X"));
            return;
        }
        if (logSuccess || rawInputHwnd != hwnd.ToInt64())
        {
            rawInputHwnd = hwnd.ToInt64();
            Program.Log("Overlay raw input sink registered hwnd=0x" + rawInputHwnd.ToString("X"));
        }
    }

    void SyncWidget()
    {
        if (IsDisposed || widget.IsDisposed) return;
        if (widgetActive && Visible)
        {
            if (!widget.Visible) widget.Show();
            ApplyCaptureAffinity();
        }
        else if (widget.Visible) widget.Hide();
    }

    internal void Position()
    {
        if (IsDisposed || Disposing || !Visible) return;
        var area = Screen.PrimaryScreen?.WorkingArea ?? SystemInformation.VirtualScreen;
        float dpi = LayerWindow.DpiScaleAt(area.Left + area.Width / 2f, area.Top + area.Height / 2f);
        if (dpi <= 0f) dpi = Math.Clamp(DeviceDpi / 96f, 0.5f, 4f);
        dpiScale = dpi;
        int size = (int)Math.Round(ListeningBadge.Size * dpiScale);
        placement = new Rectangle(area.Left + (area.Width - size) / 2, area.Top, size, size);
        effects.Dispose();
        Render();
    }

    [DllImport("user32.dll")]
    static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, byte[] pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    internal static bool IsPhysicalRawInput(uint dwType, IntPtr hDevice, uint buttonFlags, int lastX, int lastY)
    {
        // SendInput / synthetic events deliver WM_INPUT with hDevice == IntPtr.Zero — never treat those as user takeover.
        if (hDevice == IntPtr.Zero) return false;
        if (dwType == 1) return true; // RIM_TYPEKEYBOARD (device ID only; never read or store keys)
        // Mouse movement alone NEVER pauses or interrupts Feather (fixes annoying "Paused · say continue" on mouse touch).
        // Only a deliberate physical mouse button press (left/right/middle down: 0x0001 | 0x0004 | 0x0010 = 0x0015) interrupts;
        // Esc x 2 remains the instant hardware kill switch.
        if (dwType == 0) return (buttonFlags & 0x0015u) != 0;
        return false;
    }

    bool TryIsPhysicalRawInput(IntPtr lParam)
    {
        uint headerSize = (uint)(IntPtr.Size == 8 ? 24 : 12);
        uint size = (uint)rawInputBuf.Length;
        uint ret = GetRawInputData(lParam, 0x10000003u, rawInputBuf, ref size, headerSize);
        if (ret == uint.MaxValue || ret < headerSize) return false;
        uint dwType = BitConverter.ToUInt32(rawInputBuf, 0);
        IntPtr hDevice = IntPtr.Size == 8 ? (IntPtr)BitConverter.ToInt64(rawInputBuf, 8) : (IntPtr)BitConverter.ToInt32(rawInputBuf, 4);
        if (dwType == 0 && ret >= headerSize + 20)
        {
            if (hDevice == IntPtr.Zero) return false;
            ushort btn = BitConverter.ToUInt16(rawInputBuf, (int)headerSize + 4);
            int lx = BitConverter.ToInt32(rawInputBuf, (int)headerSize + 12);
            int ly = BitConverter.ToInt32(rawInputBuf, (int)headerSize + 16);
            return IsPhysicalRawInput(dwType, hDevice, btn, lx, ly);
        }
        return IsPhysicalRawInput(dwType, hDevice, 0, 0, 0);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x007E && Visible)
        {
            try { BeginInvoke(Position); } catch (InvalidOperationException) { }
        }
        if (m.Msg == 0x00FF && TryIsPhysicalRawInput(m.LParam))
        {
            // Physical input only (hDevice != 0 excludes SendInput/keybd_event injection); never read or store keys.
            try { UserInput?.Invoke(); } catch (Exception ex) { Program.Log("overlay user input: " + ex.Message); }
        }
        base.WndProc(ref m);
    }

    void RequestMenu()
    {
        // Controller subscribes MenuRequested; standalone/legacy hosts keep the old Launcher behavior.
        if (MenuRequested != null) MenuRequested.Invoke();
        else OpenLauncher?.Invoke();
    }

    void Ui(Action action)
    {
        if (action == null || IsDisposed || Disposing || !IsHandleCreated) return;
        if (!InvokeRequired) { action(); return; }
        try { BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    void WakeTimer()
    {
        if (Visible && !IsDisposed && !Disposing && !timer.Enabled)
        {
            last = Environment.TickCount64;
            timerRunning = true;
            timer.Start();
        }
    }

    /// <summary>Push-based activity wakeup: called by Controller whenever Busy/Speaking changes so the hosted widget updates immediately without polling.</summary>
    public void NotifyActivityChanged()
    {
        if (IsDisposed || Disposing) return;
        Ui(() =>
        {
            if (IsDisposed || Disposing) return;
            if (!Visible) { SyncWidget(); return; }
            last = Environment.TickCount64;
            Render();
        });
    }

    internal static bool ShouldStopTimer(bool widgetActive, bool resume, bool effectsAnimating, float amplitude, float pulse, bool hasLiveAction, bool working, bool speaking)
    {
        bool calm = !effectsAnimating && pulse < 0.01f && !hasLiveAction && !working && !speaking;
        if (widgetActive) return calm;
        return resume && calm && amplitude < 0.01f;
    }

    public void SetLiveAction(string text, int holdMs = 3500) => Ui(() =>
    {
        string clean = (text ?? "").ReplaceLineEndings(" ").Trim();
        if (clean.Length > 28)
        {
            int cut = 27;
            if (char.IsHighSurrogate(clean[cut - 1])) cut--;
            clean = clean[..cut] + "…";
        }
        liveAction = clean;
        liveActionUntil = clean.Length > 0 ? Environment.TickCount64 + Math.Clamp(holdMs, 600, 15000) : 0;
        WakeTimer();
        if (Visible) Render();
    });

    public void ClearLiveAction() => Ui(() =>
    {
        liveAction = "";
        liveActionUntil = 0;
        WakeTimer();
        if (Visible) Render();
    });

    public void Heard(string text, bool final) { }

    public void Log(string text, double ms, bool ok) => Ui(() =>
    {
        Result?.Invoke(text);
    });

    public void SetSpeed(bool on) => Ui(() =>
    {
        fast = on;
        if (widgetActive) widget.PushSpeed(on);
        AnnotationBoard.I?.RepositionIfAnchored();
        WakeTimer();
        Flash();
    });
    public void Flash() => Ui(() => { flashAt = Environment.TickCount64; WakeTimer(); });
    public void ClearLog() => Ui(effects.ClearCaption);
    public void Annotate(int x, int y) => Ui(() => { if (Visible) { WakeTimer(); effects.Mark(new Point(x, y)); } });
    public void SetLevel(int value)
    {
        int clamped = Math.Clamp(value, 0, 100);
        Volatile.Write(ref level, clamped);
        if (clamped > 2 && !timerRunning && !widgetActive) Ui(WakeTimer);
        // The page only hears real microphone levels while actually listening; never simulated input.
        if (widgetActive && mic == MicState.Listening) widget.PushLevel(clamped / 100f);
    }
    internal void SetMic(MicState state, bool screen) => Ui(() =>
    {
        mic = state;
        sharing = screen;
        if (state != MicState.Listening)
        {
            amplitude = 0;
            Volatile.Write(ref level, 0);
            if (widgetActive) widget.PushLevel(0f);
            effects.ClearCaption();
        }
        WakeTimer();
        if (Visible) Render();
    });

    long lastRenderErrorLogAt;

    void Render()
    {
        // A transient UpdateLayeredWindow failure (display/DPI change, session transition) must never crash the UI loop.
        try { RenderCore(); }
        catch (Exception ex)
        {
            long now = Environment.TickCount64;
            if (now - lastRenderErrorLogAt >= 5000)
            {
                lastRenderErrorLogAt = now;
                Program.Log("overlay render: " + ex.Message);
            }
        }
    }

    void RenderCore()
    {
        if (IsDisposed || Disposing || placement.IsEmpty || !Visible) return;
        var frameSw = System.Diagnostics.Stopwatch.StartNew();
        long now = Environment.TickCount64;
        long dt = Math.Clamp(now - last, 0, 100);
        last = now;
        bool working = Working?.Invoke() == true;
        bool speaking = Speaking?.Invoke() == true;
        bool watching = LocalWatcher.IsWatching;
        bool resume = (mic is MicState.Paused or MicState.Unavailable) && !working && !speaking;
        string label = working ? "Working" : speaking ? "Speaking" : mic switch
        {
            MicState.Paused => "Paused",
            MicState.Unavailable => "Mic off",
            MicState.Starting => "Starting",
            _ => watching ? "Watching" : fast ? "Ultrafast" : sharing ? "Sharing" : "Listening"
        };
        string hint = $"Feather: {label}. {(resume ? "Resume" : "Stop")} or open menu";
        if (AccessibleName != hint) AccessibleName = hint;
        bool motion = SystemInformation.IsMenuAnimationEnabled;
        if (liveAction.Length > 0 && now >= liveActionUntil && !working)
        {
            liveAction = "";
            liveActionUntil = 0;
        }
        float target = MathF.Sqrt(Volatile.Read(ref level) / 100f);
        amplitude += (target - amplitude) * (1 - MathF.Exp(-dt / (float)(target > amplitude ? Motion.Attack : Motion.Release)));
        float pulse = MathF.Exp(-(now - flashAt) / (float)Motion.Pulse);
        phase = motion && !resume ? (phase + MathF.Tau * dt / (fast ? Motion.FastBreath : Motion.Breath)) % MathF.Tau : 0;
        bool effectsAnimating = effects.HasActiveAnimation;
        int interval = !motion ? 100
            : widgetActive ? (effectsAnimating ? 33 : 100)
            : (effectsAnimating || pulse > 0.02f || working || amplitude > 0.04f ? 16 : resume ? 100 : 32);
        if (timer.Interval != interval) timer.Interval = interval;
        if (widgetActive)
        {
            // The hosted Feather UI is the badge; never draw a second one underneath it.
            if (badgeDrawn) { badgeDrawn = false; Present(placement, _ => { }, 0); }
            string state, action = "";
            if (working) { state = "acting"; action = liveAction; }
            else if (speaking) { state = "acting"; action = "Speaking"; }
            else if (liveAction.Length > 0) { state = "acting"; action = liveAction; }
            else if (watching && mic == MicState.Listening) { state = "acting"; action = "Watching"; }
            else state = mic switch
            {
                MicState.Listening => "listening",
                MicState.Starting => "connecting",
                _ => "paused"
            };
            if (state != lastWidgetState || action != lastWidgetAction)
            {
                lastWidgetState = state;
                lastWidgetAction = action;
                widget.PushState(state, action);
            }
        }
        else
        {
            lastWidgetState = lastWidgetAction = "";
            Present(placement, g => badge.Draw(g, DpiScale, label, resume, fast, phase,
                motion ? amplitude : 0, motion ? pulse : 0, hover, pressed), resume ? (byte)214 : (byte)255);
            badgeDrawn = true;
        }
        effects.Update(now, fast, working, motion ? pulse : 0, MathF.Sin(phase), motion);
        frameSw.Stop();
        if (frameSw.ElapsedMilliseconds > 30) SlowFrames++;
        // Stop the host timer completely when calm. Hosted-widget state changes are pushed by
        // Controller via NotifyActivityChanged, so idle widget mode fires zero host timers.
        if (ShouldStopTimer(widgetActive, resume, effects.HasActiveAnimation, amplitude, pulse, liveAction.Length > 0, working, speaking))
        {
            timerRunning = false;
            timer.Stop();
        }
        else if (Visible && !timerRunning)
        {
            last = now;
            timerRunning = true;
            timer.Start();
        }
    }

    bool ButtonAt(Point point)
    {
        float scale = DpiScale;
        return OnButton(point.X / scale, point.Y / scale);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool over = ButtonAt(e.Location);
        if (hover != over) { hover = over; Render(); }
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hover) { hover = false; Render(); }
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        pressed = e.Button == MouseButtons.Left && ButtonAt(e.Location);
        if (pressed) Render();
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        bool toggle = pressed && ButtonAt(e.Location);
        pressed = false;
        try
        {
            if (toggle) Toggle?.Invoke();
            else if (e.Button == MouseButtons.Right) RequestMenu();
            else if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location)) OpenLauncher?.Invoke();
        }
        catch (Exception ex) { Program.Log("overlay click: " + ex.Message); }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            if (I == this) I = null;
            timerRunning = false;
            timer.Stop();
            timer.Dispose();
            UnregisterRawInputSink();
            widgetActive = false;
            widget.Dispose();
            effects.Dispose();
            badge.Dispose();
        }
        base.Dispose(disposing);
    }
}
