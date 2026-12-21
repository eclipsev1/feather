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
    long last, flashAt = -10000;
    internal long SlowFrames { get; private set; }
    int level;
    float amplitude, phase;
    string liveAction = "";
    long liveActionUntil;
    bool fast, hover, pressed, sharing, widgetActive, badgeDrawn;
    internal bool IsFast => fast;
    MicState mic = MicState.Starting;
    Rectangle placement;
    internal event Action Toggle, OpenLauncher, UserInput;
    internal event Action<string> Result;
    internal event Action StopRequested, ResumeRequested;
    internal event Action<string> CommandRequested;
    internal Func<bool> Working, Speaking;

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
        widget.MenuRequested += () => OpenLauncher?.Invoke();
        widget.Crashed += () => Ui(() => { widgetActive = false; SyncWidget(); });
        timer.Tick += (_, _) => Render();
        VisibleChanged += (_, _) =>
        {
            timer.Enabled = Visible;
            if (Visible) { last = Environment.TickCount64; Position(); }
            else effects.Dispose();
            SyncWidget();
        };
        DpiChanged += (_, _) => BeginInvoke(Position);
        _ = InitializeWidget();
    }

    async Task InitializeWidget()
    {
        bool ok = await widget.InitializeAsync();
        Ui(() =>
        {
            widgetActive = ok && !widget.Failed;
            SyncWidget();
        });
    }

    void SyncWidget()
    {
        if (IsDisposed || widget.IsDisposed) return;
        if (widgetActive && Visible) { if (!widget.Visible) widget.Show(); }
        else if (widget.Visible) widget.Hide();
    }

    internal void Position()
    {
        if (!Visible) return;
        var area = Screen.PrimaryScreen.WorkingArea;
        int size = (int)Math.Round(ListeningBadge.Size * DeviceDpi / 96.0);
        placement = new Rectangle(area.Left + (area.Width - size) / 2, area.Top, size, size);
        effects.Dispose();
        Render();
    }

    [DllImport("user32.dll")]
    static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, byte[] pData, ref uint pcbSize, uint cbSizeHeader);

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
        uint headerSize = (uint)(IntPtr.Size == 8 ? 24 : 16);
        uint size = 64;
        byte[] buf = new byte[64];
        uint ret = GetRawInputData(lParam, 0x10000003u, buf, ref size, headerSize);
        if (ret == uint.MaxValue || ret < headerSize) return false;
        uint dwType = BitConverter.ToUInt32(buf, 0);
        IntPtr hDevice = IntPtr.Size == 8 ? (IntPtr)BitConverter.ToInt64(buf, 8) : (IntPtr)BitConverter.ToInt32(buf, 8);
        if (dwType == 0 && ret >= headerSize + 20)
        {
            if (hDevice == IntPtr.Zero) return false;
            ushort btn = BitConverter.ToUInt16(buf, (int)headerSize + 4);
            int lx = BitConverter.ToInt32(buf, (int)headerSize + 12);
            int ly = BitConverter.ToInt32(buf, (int)headerSize + 16);
            return IsPhysicalRawInput(dwType, hDevice, btn, lx, ly);
        }
        return IsPhysicalRawInput(dwType, hDevice, 0, 0, 0);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x007E && Visible) BeginInvoke(Position);
        if (m.Msg == 0x00FF && TryIsPhysicalRawInput(m.LParam)) UserInput?.Invoke(); // Physical input only; never read or store keys.
        base.WndProc(ref m);
    }

    void Ui(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (!InvokeRequired) { action(); return; }
        try { BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    void WakeTimer()
    {
        if (Visible && !IsDisposed && !timer.Enabled)
        {
            last = Environment.TickCount64;
            timer.Start();
        }
    }

    public void SetLiveAction(string text, int holdMs = 3500) => Ui(() =>
    {
        string clean = (text ?? "").ReplaceLineEndings(" ").Trim();
        if (clean.Length > 28) clean = clean[..27] + "…";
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

    public void Heard(string text, bool final) => Ui(() =>
    {
        if (Visible && mic == MicState.Listening && !string.IsNullOrWhiteSpace(text))
        {
            WakeTimer();
            effects.Caption(text, final ? 1150 : Motion.Caption, false);
        }
    });

    public void Log(string text, double ms, bool ok) => Ui(() =>
    {
        Result?.Invoke(text);
        if (Visible) { WakeTimer(); effects.Caption(text, ok ? Motion.Caption : 4400, !ok); }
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
        if (clamped > 2) Ui(WakeTimer);
        // The page only hears real microphone levels while actually listening; never simulated input.
        if (widgetActive && mic == MicState.Listening) widget.PushLevel(clamped / 100f);
    }
    internal void SetMic(MicState state, bool screen)
    {
        mic = state;
        sharing = screen;
        if (state != MicState.Listening) { amplitude = 0; SetLevel(0); effects.ClearCaption(); }
        WakeTimer();
        if (Visible) Render();
    }

    void Render()
    {
        if (placement.IsEmpty || !Visible) return;
        var frameSw = System.Diagnostics.Stopwatch.StartNew();
        long now = Environment.TickCount64;
        long dt = Math.Clamp(now - last, 0, 100);
        last = now;
        bool working = Working?.Invoke() == true;
        bool speaking = Speaking?.Invoke() == true;
        bool resume = (mic is MicState.Paused or MicState.Unavailable) && !working && !speaking;
        string label = working ? "Working" : speaking ? "Speaking" : mic switch
        {
            MicState.Paused => "Paused",
            MicState.Unavailable => "Mic off",
            MicState.Starting => "Starting",
            _ => fast ? "Lightning" : sharing ? "Sharing" : "Listening"
        };
        string hint = $"Feather: {label}. {(resume ? "Resume" : "Stop")} or open launcher";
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
        int interval = motion && (effects.HasActiveAnimation || amplitude > 0.04f || fast || pulse > 0.02f || working) ? 16 : resume || !motion ? 100 : 40;
        if (timer.Interval != interval) timer.Interval = interval;
        if (widgetActive)
        {
            // The hosted Feather UI is the badge; never draw a second one underneath it.
            if (badgeDrawn) { badgeDrawn = false; Present(placement, _ => { }, 0); }
            string state, action = "";
            if (working) { state = "acting"; action = liveAction; }
            else if (speaking) { state = "acting"; action = "Speaking"; }
            else if (liveAction.Length > 0) { state = "acting"; action = liveAction; }
            else state = mic switch
            {
                MicState.Listening => "listening",
                MicState.Starting => "connecting",
                _ => "paused"
            };
            widget.PushState(state, action);
        }
        else
        {
            Present(placement, g => badge.Draw(g, DeviceDpi / 96f, label, resume, fast, phase,
                motion ? amplitude : 0, motion ? pulse : 0, hover, pressed), resume ? (byte)214 : (byte)255);
            badgeDrawn = true;
        }
        effects.Update(now, fast, working, motion ? pulse : 0, MathF.Sin(phase), motion);
        frameSw.Stop();
        if (frameSw.ElapsedMilliseconds > 30) SlowFrames++;
        // Stop animation timer completely when paused/calm and no HUD effects are animating.
        if (resume && !effects.HasActiveAnimation && amplitude < 0.01f && pulse < 0.01f && liveAction.Length == 0)
            timer.Stop();
    }

    bool ButtonAt(Point point) => OnButton(point.X * 96f / DeviceDpi, point.Y * 96f / DeviceDpi);
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool over = ButtonAt(e.Location);
        if (hover != over) { hover = over; Render(); }
    }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; }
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
        if (toggle) Toggle?.Invoke();
        else if (e.Button == MouseButtons.Right || (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location)))
            OpenLauncher?.Invoke();
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            if (I == this) I = null;
            timer.Dispose();
            widgetActive = false;
            widget.Dispose();
            effects.Dispose();
            badge.Dispose();
        }
        base.Dispose(disposing);
    }
}
