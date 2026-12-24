using System.Drawing.Drawing2D;
using static Lightning.ListeningBadge;

namespace Lightning;

public sealed record UiState(bool Running, MicState Mic, bool Fast, bool Busy, bool Speaking,
    bool Sharing, bool ComputerAudio, bool SpeakReplies, string MicText, string ModelText,
    string LiveText, string Transcript, string Answer);

/// <summary>Feather's control surface. Every live input has a visible switch; nothing runs hidden.</summary>
public sealed class Launcher : Form
{
    readonly ListeningBadge preview = new();
    readonly Label stateLabel = new(), micLabel = new(), modelLabel = new(), liveLabel = new();
    readonly Label transcriptLabel = new(), answerLabel = new();
    readonly Button primary = new(), send = new(), hide = new(), quit = new();
    readonly CheckBox screenBox = new(), audioBox = new(), speakBox = new(), fastBox = new(), duplexBox = new(), streamerBox = new();
    readonly TextBox command = new();
    readonly Panel orb = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 100 };
    readonly Font titleFont = new("Segoe UI Semibold", 15f);
    readonly Font bodyFont = new("Segoe UI", 9.5f);
    readonly Font buttonFont = new("Segoe UI Semibold", 9.5f);
    readonly Font stateFont = new("Segoe UI Semibold", 11f);
    readonly Font smallFont = new("Segoe UI", 9f);
    readonly Font metaFont = new("Segoe UI", 8.5f);
    readonly Font sectionFont = new("Segoe UI Semibold", 8f);
    UiState current = new(false, MicState.Paused, false, false, false, true, false, false, "", "", "", "", "");
    Point drag;
    bool dragging, syncing, disposed;
    float phase;

    internal event Action StartStop, HideRequested, QuitRequested;
    internal event Action<string> CommandSubmitted;
    internal event Action<bool> ComputerAudioChanged, SpeakChanged, LightningChanged, DuplexChanged, StreamerModeChanged;
    internal void SetStreamerModeChecked(bool value)
    {
        if (disposed || IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<bool>(SetStreamerModeChecked), value); }
            catch (InvalidOperationException) { }
            return;
        }
        syncing = true;
        try { streamerBox.Checked = value; }
        finally { syncing = false; }
    }
    internal void SyncMenuToggles(bool screen, bool audio, bool speak, bool fast)
    {
        if (disposed || IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<bool, bool, bool, bool>(SyncMenuToggles), screen, audio, speak, fast); }
            catch (InvalidOperationException) { }
            return;
        }
        syncing = true;
        try
        {
            screenBox.Checked = true;
            audioBox.Checked = audio;
            speakBox.Checked = speak;
            fastBox.Checked = fast;
        }
        finally { syncing = false; }
    }
    internal void ResetDuplex()
    {
        if (disposed || IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(ResetDuplex)); }
            catch (InvalidOperationException) { }
            return;
        }
        syncing = true;
        try { duplexBox.Checked = false; }
        finally { syncing = false; }
    }

    public Launcher()
    {
        Text = "Feather";
        try
        {
            string iconFile = Path.Combine(AppContext.BaseDirectory, "ui", "assets", "Feather.ico");
            if (File.Exists(iconFile)) Icon = new Icon(iconFile);
        }
        catch { }
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(420, 638);
        BackColor = Color.FromArgb(23, 26, 32);
        DoubleBuffered = true;
        Font = bodyFont;

        var title = new Label { Text = "Feather", ForeColor = Color.FromArgb(244, 246, 250), Font = titleFont, Location = new Point(24, 18), AutoSize = true };
        var subtitle = new Label { Text = "Esc twice stops", ForeColor = Color.FromArgb(168, 180, 197), Font = smallFont, Location = new Point(304, 25), AutoSize = true };
        Controls.Add(title); Controls.Add(subtitle);
        title.MouseDown += BeginDrag;
        title.MouseMove += MoveDrag;
        title.MouseUp += EndDrag;
        subtitle.MouseDown += BeginDrag;
        subtitle.MouseMove += MoveDrag;
        subtitle.MouseUp += EndDrag;

        orb.Location = new Point(160, 36); orb.Size = new Size(100, 100); orb.BackColor = Color.Transparent;
        orb.Cursor = Cursors.Hand;
        orb.Click += (_, _) => InvokeSafe(StartStop, "start/stop");
        orb.Paint += PaintOrb;
        Controls.Add(orb);

        stateLabel.AutoSize = false; stateLabel.TextAlign = ContentAlignment.MiddleCenter; stateLabel.Bounds = new Rectangle(20, 136, 380, 26);
        stateLabel.ForeColor = Color.FromArgb(230, 235, 245); stateLabel.Font = stateFont;
        Controls.Add(stateLabel);

        StyleInfo(modelLabel, 166);
        StyleInfo(micLabel, 188);
        StyleInfo(liveLabel, 210);

        StyleButton(primary, "Start listening", Color.FromArgb(75, 137, 255), Color.White);
        primary.Bounds = new Rectangle(24, 238, 372, 38);
        primary.Click += (_, _) => InvokeSafe(StartStop, "start/stop");
        Controls.Add(primary);

        StyleCheck(screenBox, "Live screen awareness (always on)", 292, true, _ => { screenBox.Checked = true; });
        screenBox.Enabled = false;
        StyleCheck(audioBox, "Listen to system audio (context only)", 318, false, v => ComputerAudioChanged?.Invoke(v));
        StyleCheck(speakBox, "Voice replies (off = HUD card only)", 344, false, v => SpeakChanged?.Invoke(v));
        StyleCheck(fastBox, "Ultrafast mode", 370, false, v => LightningChanged?.Invoke(v));
        StyleCheck(duplexBox, "Experimental duplex audio", 396, false, v => DuplexChanged?.Invoke(v));
        StyleCheck(streamerBox, "Streamer mode (clean share for all apps)", 422, false, v => StreamerModeChanged?.Invoke(v));

        var prompt = new Label { Text = "COMMAND", ForeColor = Color.FromArgb(148, 163, 184), Location = new Point(24, 460), AutoSize = true, Font = sectionFont };
        Controls.Add(prompt);
        command.Bounds = new Rectangle(24, 482, 300, 28);
        command.PlaceholderText = "Ask or tell Feather what to do…";
        command.AccessibleName = "Command Feather";
        command.BackColor = Color.FromArgb(33, 37, 45); command.ForeColor = Color.White; command.BorderStyle = BorderStyle.FixedSingle;
        command.Font = bodyFont;
        command.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SubmitCommand(); } };
        Controls.Add(command);
        StyleButton(send, "Send", Color.FromArgb(30, 41, 59), Color.FromArgb(241, 245, 249));
        send.Bounds = new Rectangle(332, 482, 64, 27);
        send.Click += (_, _) => SubmitCommand();
        Controls.Add(send);

        answerLabel.Bounds = new Rectangle(24, 518, 372, 48);
        answerLabel.ForeColor = Color.FromArgb(226, 232, 240);
        answerLabel.Font = smallFont; answerLabel.AutoEllipsis = true;
        Controls.Add(answerLabel);
        transcriptLabel.Bounds = new Rectangle(24, 566, 372, 20);
        transcriptLabel.ForeColor = Color.FromArgb(148, 163, 184); transcriptLabel.Font = metaFont;
        transcriptLabel.AutoEllipsis = true;
        Controls.Add(transcriptLabel);

        StyleButton(hide, "Minimize to bar", Color.FromArgb(21, 30, 46), Color.FromArgb(226, 232, 240));
        hide.Bounds = new Rectangle(24, 592, 132, 28); hide.Click += (_, _) => { Hide(); InvokeSafe(HideRequested, "hide"); };
        Controls.Add(hide);
        StyleButton(quit, "Quit", Color.FromArgb(21, 30, 46), Color.FromArgb(226, 232, 240));
        quit.Bounds = new Rectangle(332, 592, 64, 28); quit.Click += (_, _) => InvokeSafe(QuitRequested, "quit");
        Controls.Add(quit);

        timer.Tick += (_, _) =>
        {
            if (disposed || IsDisposed || Disposing) { timer.Stop(); return; }
            if (!Visible || !current.Running || !SystemInformation.IsMenuAnimationEnabled) { timer.Stop(); return; }
            int period = Math.Max(1, current.Fast ? Motion.FastBreath : Motion.Breath);
            phase = (phase + MathF.Tau * timer.Interval / period) % MathF.Tau;
            if (!float.IsFinite(phase)) phase = 0f;
            orb.Invalidate();
        };
        VisibleChanged += (_, _) => SyncAnimTimer();
        SyncAnimTimer();
        ResumeLayout();
    }

    void BeginDrag(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        dragging = true;
        drag = e.Location;
        if (sender is Control control)
        {
            try { control.Capture = true; } catch { }
        }
    }

    void MoveDrag(object sender, MouseEventArgs e)
    {
        if (!dragging) return;
        if (e.Button != MouseButtons.Left)
        {
            EndDrag(sender, e);
            return;
        }
        var vs = SystemInformation.VirtualScreen;
        int nx = Left + e.X - drag.X;
        int ny = Top + e.Y - drag.Y;
        nx = Math.Clamp(nx, vs.Left, Math.Max(vs.Left, vs.Right - Width));
        ny = Math.Clamp(ny, vs.Top, Math.Max(vs.Top, vs.Bottom - Height));
        Location = new Point(nx, ny);
    }

    void EndDrag(object sender, MouseEventArgs e)
    {
        dragging = false;
        if (sender is Control control)
        {
            try { control.Capture = false; } catch { }
        }
    }

    void SyncAnimTimer()
    {
        if (disposed || IsDisposed || Disposing) return;
        bool run = Visible && current.Running && SystemInformation.IsMenuAnimationEnabled;
        if (timer.Enabled != run) timer.Enabled = run;
    }

    static void InvokeSafe(Action action, string what)
    {
        if (action == null) return;
        try { action(); }
        catch (Exception ex) { Program.Log("launcher " + what + ": " + ex); }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!disposed && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            InvokeSafe(HideRequested, "hide");
            return;
        }
        base.OnFormClosing(e);
    }

    void SubmitCommand()
    {
        string text = command.Text.Trim();
        if (text.Length == 0) return;
        command.Text = "";
        InvokeSafe(() => CommandSubmitted?.Invoke(text), "command");
    }

    void StyleInfo(Label label, int y)
    {
        label.Bounds = new Rectangle(24, y, 372, 18); label.ForeColor = Color.FromArgb(160, 170, 188);
        label.TextAlign = ContentAlignment.MiddleCenter;
        label.Font = metaFont; label.AutoEllipsis = true;
        Controls.Add(label);
    }

    void StyleButton(Button button, string text, Color back, Color fore)
    {
        button.Text = text; button.FlatStyle = FlatStyle.Flat; button.FlatAppearance.BorderSize = 0;
        button.BackColor = back; button.ForeColor = fore; button.Cursor = Cursors.Hand;
        button.Font = buttonFont;
    }

    void StyleCheck(CheckBox box, string text, int y, bool value, Action<bool> changed)
    {
        box.Text = text; box.ForeColor = Color.FromArgb(214, 222, 236); box.BackColor = Color.Transparent;
        box.Bounds = new Rectangle(26, y, 368, 22); box.Checked = value;
        box.CheckAlign = ContentAlignment.MiddleRight;
        box.Cursor = Cursors.Hand;
        box.CheckedChanged += (_, _) => { if (!syncing) InvokeSafe(() => changed?.Invoke(box.Checked), "toggle " + text); };
        Controls.Add(box);
    }

    static Bitmap LoadOrbArt()
    {
        try
        {
            string file = Path.Combine(AppContext.BaseDirectory, "ui", "assets", "App.png");
            return File.Exists(file) ? new Bitmap(file) : null;
        }
        catch { return null; }
    }

    static readonly System.Drawing.Imaging.ImageAttributes Faded = BuildFaded();

    static System.Drawing.Imaging.ImageAttributes BuildFaded()
    {
        // Matches the widget's paused grayscale(.72) at opacity .84.
        // GDI+ ColorMatrix rows are input channels, columns are output channels.
        var attributes = new System.Drawing.Imaging.ImageAttributes();
        const float s = 0.28f, l = 0.72f; // color kept vs desaturated mix
        float r = 0.299f * l, g = 0.587f * l, b = 0.114f * l;
        var matrix = new System.Drawing.Imaging.ColorMatrix(new[]
        {
            new[] { r + s, r, r, 0f, 0f },
            new[] { g, g + s, g, 0f, 0f },
            new[] { b, b, b + s, 0f, 0f },
            new[] { 0f, 0f, 0f, 0.84f, 0f },
            new[] { 0f, 0f, 0f, 0f, 1f },
        });
        attributes.SetColorMatrix(matrix);
        return attributes;
    }

    readonly Bitmap orbArt = LoadOrbArt();

    void PaintOrb(object sender, PaintEventArgs e)
    {
        if (disposed) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        string label = current.Busy ? "Working" : current.Speaking ? "Speaking" : current.Fast ? "Ultrafast" : current.Mic switch
        {
            MicState.Listening => "Listening", MicState.Paused => "Paused", MicState.Unavailable => "Mic off", _ => "Starting"
        };
        bool resume = (current.Mic is MicState.Paused or MicState.Unavailable) && !current.Busy && !current.Speaking;
        if (orbArt == null)
        {
            float previewScale = Math.Min(orb.Width, orb.Height) / (float)ListeningBadge.Size;
            preview.Draw(g, previewScale, label, resume, current.Fast, phase, 0, 0, false, false);
            return;
        }

        // The supplied orb artwork is the launcher preview; the GDI pearl stays as fallback only.
        float swell = 1 + 0.02f * MathF.Sin(phase);
        float size = orb.Width * 0.88f * swell;
        var rect = new RectangleF((orb.Width - size) / 2, (orb.Height - size) / 2, size, size);
        if (current.Fast)
        {
            using var glowPath = new GraphicsPath();
            glowPath.AddEllipse(rect);
            using var glow = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(120, 255, 218, 145),
                SurroundColors = new[] { Color.FromArgb(0, 255, 218, 145) }
            };
            g.FillEllipse(glow, rect);
        }
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var dest = new[] { new PointF(rect.Left, rect.Top), new PointF(rect.Right, rect.Top), new PointF(rect.Left, rect.Bottom) };
        var src = new RectangleF(0, 0, orbArt.Width, orbArt.Height);
        if (resume) g.DrawImage(orbArt, dest, src, GraphicsUnit.Pixel, Faded);
        else g.DrawImage(orbArt, dest, src, GraphicsUnit.Pixel);
    }

    public void Update(UiState next)
    {
        if (next == null || disposed || IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<UiState>(Update), next); }
            catch (InvalidOperationException) { }
            return;
        }
        UpdateCore(next);
    }

    void UpdateCore(UiState next)
    {
        if (current == next) return;
        current = next;
        orb.Invalidate();
        stateLabel.Text = next.Busy ? "Working on it" : next.Speaking ? "Speaking" : next.Running ? "Listening" : "Ready when you are";
        micLabel.Text = next.MicText ?? "";
        modelLabel.Text = next.ModelText ?? "";
        liveLabel.Text = next.LiveText ?? "";
        transcriptLabel.Text = next.Transcript is { Length: > 0 } transcript ? "Heard: " + transcript : "";
        answerLabel.Text = next.Answer ?? "";
        primary.Text = next.Running ? "Stop listening" : next.Busy || next.Speaking ? "Stop" : "Start listening";
        primary.BackColor = next.Fast ? Color.FromArgb(248, 196, 106) : Color.FromArgb(181, 211, 236);
        primary.ForeColor = Color.FromArgb(20, 29, 43);
        syncing = true;
        try
        {
            screenBox.Checked = true;
            audioBox.Checked = next.ComputerAudio;
            speakBox.Checked = next.SpeakReplies;
            fastBox.Checked = next.Fast;
        }
        finally
        {
            syncing = false;
        }
        SyncAnimTimer();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        float s = DeviceDpi / 96f;
        if (!float.IsFinite(s) || s <= 0f) s = 1f;
        var g = e.Graphics;
        g.ScaleTransform(s, s);
        float w = ClientSize.Width / s;
        float h = ClientSize.Height / s;
        if (w <= 1f || h <= 1f) return;
        using var pen = new Pen(Color.FromArgb(54, 60, 72), 1f);
        g.DrawRectangle(pen, 0f, 0f, w - 1f, h - 1f);
        using var line = new Pen(Color.FromArgb(38, 43, 53), 1f);
        g.DrawLine(line, 24f, 448f, Math.Max(24f, w - 24f), 448f);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposed) return;
        if (disposing)
        {
            disposed = true;
            timer.Stop();
            timer.Dispose();
            preview.Dispose();
            orbArt?.Dispose();
            Icon?.Dispose();
            titleFont.Dispose();
            bodyFont.Dispose();
            buttonFont.Dispose();
            stateFont.Dispose();
            smallFont.Dispose();
            metaFont.Dispose();
            sectionFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
