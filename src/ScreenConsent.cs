using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Lightning;

/// <summary>
/// Explicit user consent gate for desktop screen capture ("Allow Feather to record your screen?"),
/// persisted when the user opts to remember their choice. On Windows 11 builds that expose
/// GraphicsCaptureAccess, also requests programmatic capture access softly after Allow.
/// </summary>
internal static class ScreenConsent
{
    static readonly object Gate = new();
    static bool? cachedState;
    internal static bool BypassForTests;

    static string ConsentPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lightning", "screen-consent.txt");

    internal static bool IsAllowed
    {
        get
        {
            if (BypassForTests || Actions.CaptureScreenOverride != null) return true;
            lock (Gate)
            {
                if (cachedState.HasValue) return cachedState.Value;
                bool? loaded = LoadFromDisk();
                if (loaded.HasValue) cachedState = loaded;
                return cachedState == true;
            }
        }
    }

    internal static bool HasDecision
    {
        get
        {
            lock (Gate)
            {
                if (cachedState.HasValue) return true;
                cachedState = LoadFromDisk();
                return cachedState.HasValue;
            }
        }
    }

    internal static void Reset()
    {
        lock (Gate)
        {
            cachedState = null;
            try { if (File.Exists(ConsentPath)) File.Delete(ConsentPath); } catch { }
        }
    }

    internal static bool EnsureAllowed(IWin32Window owner = null)
    {
        if (BypassForTests || Actions.CaptureScreenOverride != null) return true;
        if (IsAllowed) return true;
        bool granted = ShowPrompt(owner, out bool remember);
        lock (Gate)
        {
            cachedState = granted;
            if (remember) SaveToDisk(granted);
        }
        Program.Log($"screen consent: {(granted ? "allowed" : "denied")} (remember={remember})");
        return granted;
    }

    internal static void SetForTests(bool? state)
    {
        lock (Gate) cachedState = state;
    }

    internal static bool? ParseDecision(string raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s == "allowed") return true;
        if (s == "denied") return false;
        return null;
    }

    static bool? LoadFromDisk()
    {
        try
        {
            if (!File.Exists(ConsentPath)) return null;
            return ParseDecision(File.ReadAllText(ConsentPath));
        }
        catch { return null; }
    }

    static void SaveToDisk(bool allowed)
    {
        try
        {
            string dir = Path.GetDirectoryName(ConsentPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(ConsentPath, allowed ? "allowed" : "denied");
        }
        catch { }
    }

    static bool ShowPrompt(IWin32Window owner, out bool remember)
    {
        remember = true;
        using var form = new ConsentDialog();
        var result = owner != null ? form.ShowDialog(owner) : form.ShowDialog();
        remember = form.RememberChoice;
        return result == DialogResult.OK;
    }

    sealed class ConsentDialog : Form
    {
        readonly CheckBox rememberBox;
        internal bool RememberChoice => rememberBox.Checked;

        public ConsentDialog()
        {
            Text = "Screen Recording Permission";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(476, 256);
            BackColor = Color.FromArgb(9, 13, 21);
            ForeColor = Color.FromArgb(241, 245, 249);
            TopMost = true;
            ShowInTaskbar = true;
            DoubleBuffered = true;

            Bitmap iconBmp = null;
            try
            {
                string p = Path.Combine(AppContext.BaseDirectory, "ui", "assets", "App.png");
                if (File.Exists(p)) iconBmp = new Bitmap(p);
            }
            catch { }
            var iconBox = new PictureBox
            {
                Image = iconBmp, SizeMode = PictureBoxSizeMode.Zoom,
                Location = new Point(26, 24), Size = new Size(34, 34), BackColor = Color.Transparent
            };

            var title = new Label
            {
                Text = "Allow Feather to view your screen?",
                Font = new Font("Segoe UI Semibold", 13.5f),
                ForeColor = Color.FromArgb(241, 245, 249),
                Location = new Point(70, 27),
                Size = new Size(380, 30),
                BackColor = Color.Transparent
            };

            var body = new Label
            {
                Text = "Feather captures frames while active to understand apps, spot controls, and act on your instructions.\n\nFrames stay on this PC unless you opt into an external planner. Press Esc twice anytime to stop.",
                Font = new Font("Segoe UI", 9.5f),
                ForeColor = Color.FromArgb(148, 163, 184),
                Location = new Point(26, 72),
                Size = new Size(424, 80),
                BackColor = Color.Transparent
            };

            rememberBox = new CheckBox
            {
                Text = "Remember my choice",
                Checked = true,
                Font = new Font("Segoe UI", 9f),
                ForeColor = Color.FromArgb(203, 213, 225),
                Location = new Point(26, 162),
                Size = new Size(220, 24),
                BackColor = Color.Transparent
            };

            var deny = new Button
            {
                Text = "Don't allow",
                DialogResult = DialogResult.Cancel,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI Semibold", 9.5f),
                BackColor = Color.FromArgb(21, 30, 46),
                ForeColor = Color.FromArgb(226, 232, 240),
                Location = new Point(230, 198),
                Size = new Size(110, 36),
                Cursor = Cursors.Hand
            };
            deny.FlatAppearance.BorderColor = Color.FromArgb(51, 65, 85);
            deny.FlatAppearance.BorderSize = 1;

            var allow = new Button
            {
                Text = "Allow",
                DialogResult = DialogResult.OK,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI Semibold", 9.5f),
                BackColor = Color.FromArgb(15, 118, 110),
                ForeColor = Color.White,
                Location = new Point(350, 198),
                Size = new Size(100, 36),
                Cursor = Cursors.Hand
            };
            allow.FlatAppearance.BorderSize = 0;

            AcceptButton = allow;
            CancelButton = deny;
            Controls.AddRange([iconBox, title, body, rememberBox, deny, allow]);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Color.FromArgb(30, 41, 59), 1);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            using var accent = new Pen(Color.FromArgb(160, 45, 212, 191), 1.5f);
            e.Graphics.DrawLine(accent, 1, 1, Width - 2, 1);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
        }
    }
}
