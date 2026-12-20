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
    int level;
    float amplitude, phase;
    bool fast, hover, pressed, sharing, widgetActive, badgeDrawn;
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

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x007E && Visible) BeginInvoke(Position);
        if (m.Msg == 0x00FF) UserInput?.Invoke(); // Physical input only; never read or store the keys.
        base.WndProc(ref m);
    }

    void Ui(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (!InvokeRequired) { action(); return; }
        try { BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    public void Heard(string text, bool final) => Ui(() =>
    {
        if (Visible && mic == MicState.Listening && !string.IsNullOrWhiteSpace(text))
            effects.Caption(text, final ? 1250 : Motion.Caption, false);
    });

    public void Log(string text, double ms, bool ok) => Ui(() =>
    {
        Result?.Invoke(text);
        if (Visible) effects.Caption(text, ok ? Motion.Caption : 4400, !ok);
    });

    public void SetSpeed(bool on) => Ui(() =>
    {
        fast = on;
        if (widgetActive) widget.PushSpeed(on);
        Flash();
    });
    public void Flash() => Ui(() => flashAt = Environment.TickCount64);
    public void ClearLog() => Ui(effects.ClearCaption);
    public void Annotate(int x, int y) => Ui(() => { if (Visible) effects.Mark(new Point(x, y)); });
    public void SetLevel(int value)
    {
        int clamped = Math.Clamp(value, 0, 100);
        Volatile.Write(ref level, clamped);
        // The page only hears real microphone levels while actually listening; never simulated input.
        if (widgetActive && mic == MicState.Listening) widget.PushLevel(clamped / 100f);
    }
    internal void SetMic(MicState state, bool screen)
    {
        mic = state;
        sharing = screen;
        if (state != MicState.Listening) { amplitude = 0; SetLevel(0); effects.ClearCaption(); }
        if (Visible) Render();
    }

    void Render()
    {
        if (placement.IsEmpty || !Visible) return;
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
        float target = MathF.Sqrt(Volatile.Read(ref level) / 100f);
        amplitude += (target - amplitude) * (1 - MathF.Exp(-dt / (float)(target > amplitude ? Motion.Attack : Motion.Release)));
        float pulse = MathF.Exp(-(now - flashAt) / (float)Motion.Pulse);
        phase = motion && !resume ? (phase + MathF.Tau * dt / (fast ? Motion.FastBreath : Motion.Breath)) % MathF.Tau : 0;
        int interval = motion && (amplitude > 0.05f || fast || pulse > 0.02f || working) ? 25 : resume || !motion ? 100 : 50;
        if (timer.Interval != interval) timer.Interval = interval;
        if (widgetActive)
        {
            // The hosted Feather UI is the badge; never draw a second one underneath it.
            if (badgeDrawn) { badgeDrawn = false; Present(placement, _ => { }, 0); }
            string state, action = "";
            if (working) state = "acting";
            else if (speaking) { state = "acting"; action = "Speaking"; }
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
