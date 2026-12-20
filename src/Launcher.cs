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
    readonly CheckBox screenBox = new(), audioBox = new(), speakBox = new(), fastBox = new(), duplexBox = new();
    readonly TextBox command = new();
    readonly Panel orb = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 100 };
    UiState current = new(false, MicState.Paused, false, false, false, true, false, false, "", "", "", "", "");
    Point drag;
    bool dragging, syncing;
    float phase;

    internal event Action StartStop, HideRequested, QuitRequested;
    internal event Action<string> CommandSubmitted;
    internal event Action<bool> ScreenShareChanged, ComputerAudioChanged, SpeakChanged, LightningChanged, DuplexChanged;
    internal void ResetDuplex() { syncing = true; duplexBox.Checked = false; syncing = false; }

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
        ClientSize = new Size(420, 612);
        BackColor = Color.FromArgb(9, 13, 21);
        DoubleBuffered = true;
        Font = new Font("Segoe UI", 9.5f);

        var title = new Label { Text = "FEATHER", ForeColor = Color.FromArgb(241, 245, 249), Font = new Font("Segoe UI Semibold", 13.5f), Location = new Point(24, 18), AutoSize = true };
        var subtitle = new Label { Text = "Esc twice stops", ForeColor = Color.FromArgb(148, 163, 184), Font = new Font("Segoe UI", 8.5f), Location = new Point(304, 24), AutoSize = true };
        Controls.Add(title); Controls.Add(subtitle);
        title.MouseDown += (_, e) => { dragging = true; drag = e.Location; };
        title.MouseMove += (_, e) => { if (dragging) Location = new Point(Left + e.X - drag.X, Top + e.Y - drag.Y); };
        title.MouseUp += (_, _) => dragging = false;
        subtitle.MouseDown += (_, e) => { dragging = true; drag = e.Location; };
        subtitle.MouseMove += (_, e) => { if (dragging) Location = new Point(Left + e.X - drag.X, Top + e.Y - drag.Y); };
        subtitle.MouseUp += (_, _) => dragging = false;

        orb.Location = new Point(160, 36); orb.Size = new Size(100, 100); orb.BackColor = Color.Transparent;
        orb.Cursor = Cursors.Hand;
        orb.Click += (_, _) => StartStop?.Invoke();
        orb.Paint += PaintOrb;
        Controls.Add(orb);

        stateLabel.AutoSize = false; stateLabel.TextAlign = ContentAlignment.MiddleCenter; stateLabel.Bounds = new Rectangle(20, 136, 380, 26);
        stateLabel.ForeColor = Color.FromArgb(230, 235, 245); stateLabel.Font = new Font("Segoe UI Semibold", 11f);
        Controls.Add(stateLabel);

        StyleInfo(modelLabel, 166);
        StyleInfo(micLabel, 188);
        StyleInfo(liveLabel, 210);

        StyleButton(primary, "Start listening", Color.FromArgb(15, 118, 110), Color.White);
        primary.Bounds = new Rectangle(24, 238, 372, 38);
        primary.Click += (_, _) => StartStop?.Invoke();
        Controls.Add(primary);

        StyleCheck(screenBox, "Live screen awareness", 292, false, v => ScreenShareChanged?.Invoke(v));
        StyleCheck(audioBox, "Listen to system audio (context only)", 318, false, v => ComputerAudioChanged?.Invoke(v));
        StyleCheck(speakBox, "Voice replies (off = HUD card only)", 344, false, v => SpeakChanged?.Invoke(v));
        StyleCheck(fastBox, "Lightning mode", 370, false, v => LightningChanged?.Invoke(v));
        StyleCheck(duplexBox, "Experimental duplex audio", 396, false, v => DuplexChanged?.Invoke(v));

        var prompt = new Label { Text = "COMMAND", ForeColor = Color.FromArgb(148, 163, 184), Location = new Point(24, 434), AutoSize = true, Font = new Font("Segoe UI Semibold", 8f) };
        Controls.Add(prompt);
        command.Bounds = new Rectangle(24, 456, 300, 28);
        command.PlaceholderText = "Ask or tell Feather what to do…";
        command.AccessibleName = "Command Feather";
        command.BackColor = Color.FromArgb(15, 23, 36); command.ForeColor = Color.FromArgb(241, 245, 249); command.BorderStyle = BorderStyle.FixedSingle;
        command.Font = new Font("Segoe UI", 9.5f);
        command.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SubmitCommand(); } };
        Controls.Add(command);
        StyleButton(send, "Send", Color.FromArgb(30, 41, 59), Color.FromArgb(241, 245, 249));
        send.Bounds = new Rectangle(332, 456, 64, 27);
        send.Click += (_, _) => SubmitCommand();
        Controls.Add(send);

        answerLabel.Bounds = new Rectangle(24, 492, 372, 48);
        answerLabel.ForeColor = Color.FromArgb(226, 232, 240);
        answerLabel.Font = new Font("Segoe UI", 9f); answerLabel.AutoEllipsis = true;
        Controls.Add(answerLabel);
        transcriptLabel.Bounds = new Rectangle(24, 540, 372, 20);
        transcriptLabel.ForeColor = Color.FromArgb(148, 163, 184); transcriptLabel.Font = new Font("Segoe UI", 8.5f);
        transcriptLabel.AutoEllipsis = true;
        Controls.Add(transcriptLabel);

        StyleButton(hide, "Minimize to bar", Color.FromArgb(21, 30, 46), Color.FromArgb(226, 232, 240));
        hide.Bounds = new Rectangle(24, 566, 132, 28); hide.Click += (_, _) => { Hide(); HideRequested?.Invoke(); };
        Controls.Add(hide);
        StyleButton(quit, "Quit", Color.FromArgb(21, 30, 46), Color.FromArgb(226, 232, 240));
        quit.Bounds = new Rectangle(332, 566, 64, 28); quit.Click += (_, _) => QuitRequested?.Invoke();
        Controls.Add(quit);

        timer.Tick += (_, _) =>
        {
            if (!Visible || !current.Running || !SystemInformation.IsMenuAnimationEnabled) return;
            phase = (phase + MathF.Tau * timer.Interval / (current.Fast ? Motion.FastBreath : Motion.Breath)) % MathF.Tau;
            orb.Invalidate();
        };
        timer.Start();
        ResumeLayout();
    }

    void SubmitCommand()
    {
        string text = command.Text.Trim();
        if (text.Length == 0) return;
        command.Text = "";
        CommandSubmitted?.Invoke(text);
    }

    void StyleInfo(Label label, int y)
    {
        label.Bounds = new Rectangle(24, y, 372, 18); label.ForeColor = Color.FromArgb(160, 170, 188);
        label.TextAlign = ContentAlignment.MiddleCenter;
        label.Font = new Font("Segoe UI", 8.5f); label.AutoEllipsis = true;
        Controls.Add(label);
    }

    static void StyleButton(Button button, string text, Color back, Color fore)
    {
        button.Text = text; button.FlatStyle = FlatStyle.Flat; button.FlatAppearance.BorderSize = 0;
        button.BackColor = back; button.ForeColor = fore; button.Cursor = Cursors.Hand;
        button.Font = new Font("Segoe UI Semibold", 9.5f);
    }

    void StyleCheck(CheckBox box, string text, int y, bool value, Action<bool> changed)
    {
        box.Text = text; box.ForeColor = Color.FromArgb(214, 222, 236); box.BackColor = Color.Transparent;
        box.Bounds = new Rectangle(26, y, 368, 22); box.Checked = value;
        box.CheckAlign = ContentAlignment.MiddleRight;
        box.Cursor = Cursors.Hand;
        box.CheckedChanged += (_, _) => { if (!syncing) changed(box.Checked); };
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
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        string label = current.Busy ? "Working" : current.Speaking ? "Speaking" : current.Fast ? "Lightning" : current.Mic switch
        {
            MicState.Listening => "Listening", MicState.Paused => "Paused", MicState.Unavailable => "Mic off", _ => "Starting"
        };
        bool resume = (current.Mic is MicState.Paused or MicState.Unavailable) && !current.Busy && !current.Speaking;
        if (orbArt == null)
        {
            preview.Draw(g, orb.Width / 100f, label, resume, current.Fast, phase, 0, 0, false, false);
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
        if (current == next) return;
        current = next;
        orb.Invalidate();
        stateLabel.Text = next.Busy ? "Working on it" : next.Speaking ? "Speaking" : next.Running ? "Listening" : "Ready when you are";
        micLabel.Text = next.MicText;
        modelLabel.Text = next.ModelText;
        liveLabel.Text = next.LiveText;
        transcriptLabel.Text = next.Transcript.Length > 0 ? "Heard: " + next.Transcript : "";
        answerLabel.Text = next.Answer;
        primary.Text = next.Running ? "Stop listening" : next.Busy || next.Speaking ? "Stop" : "Start listening";
        primary.BackColor = next.Fast ? Color.FromArgb(245, 158, 11) : Color.FromArgb(15, 118, 110);
        primary.ForeColor = next.Fast ? Color.FromArgb(20, 14, 5) : Color.White;
        syncing = true;
        screenBox.Checked = next.Sharing;
        audioBox.Checked = next.ComputerAudio;
        speakBox.Checked = next.SpeakReplies;
        fastBox.Checked = next.Fast;
        syncing = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.ScaleTransform(DeviceDpi / 96f, DeviceDpi / 96f);
        using var pen = new Pen(Color.FromArgb(30, 41, 59), 1);
        e.Graphics.DrawRectangle(pen, 0, 0, 419, 611);
        using var topAccent = new Pen(Color.FromArgb(140, 45, 212, 191), 1.5f);
        e.Graphics.DrawLine(topAccent, 1, 1, 418, 1);
        using var line = new Pen(Color.FromArgb(30, 41, 59), 1);
        e.Graphics.DrawLine(line, 24, 422, 396, 422);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { timer.Dispose(); preview.Dispose(); orbArt?.Dispose(); }
        base.Dispose(disposing);
    }
}
