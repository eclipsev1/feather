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
            ClientSize = new Size(460, 248);
            BackColor = Color.FromArgb(20, 24, 32);
            ForeColor = Color.FromArgb(236, 240, 246);
            TopMost = true;
            ShowInTaskbar = true;
            DoubleBuffered = true;

            var title = new Label
            {
                Text = "Allow Feather to record your screen?",
                Font = new Font("Segoe UI Semibold", 13.5f),
                ForeColor = Color.White,
                Location = new Point(28, 26),
                Size = new Size(404, 30),
                BackColor = Color.Transparent
            };

            var body = new Label
            {
                Text = "Feather captures your screen while active so it can see apps, read controls, and carry out your commands.\n\nFrames stay on your PC unless you enable a cloud planner. Press Esc twice at any time to stop.",
                Font = new Font("Segoe UI", 9.5f),
                ForeColor = Color.FromArgb(182, 192, 208),
                Location = new Point(28, 66),
                Size = new Size(404, 82),
                BackColor = Color.Transparent
            };

            rememberBox = new CheckBox
            {
                Text = "Remember my choice",
                Checked = true,
                Font = new Font("Segoe UI", 9f),
                ForeColor = Color.FromArgb(196, 206, 220),
                Location = new Point(28, 158),
                Size = new Size(220, 24),
                BackColor = Color.Transparent
            };

            var deny = new Button
            {
                Text = "Don't allow",
                DialogResult = DialogResult.Cancel,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI Semibold", 9.5f),
                BackColor = Color.FromArgb(38, 44, 56),
                ForeColor = Color.FromArgb(224, 230, 238),
                Location = new Point(214, 192),
                Size = new Size(110, 36),
                Cursor = Cursors.Hand
            };
            deny.FlatAppearance.BorderColor = Color.FromArgb(66, 76, 94);
            deny.FlatAppearance.BorderSize = 1;

            var allow = new Button
            {
                Text = "Allow",
                DialogResult = DialogResult.OK,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI Semibold", 9.5f),
                BackColor = Color.FromArgb(56, 130, 246),
                ForeColor = Color.White,
                Location = new Point(332, 192),
                Size = new Size(100, 36),
                Cursor = Cursors.Hand
            };
            allow.FlatAppearance.BorderSize = 0;

            AcceptButton = allow;
            CancelButton = deny;
            Controls.AddRange([title, body, rememberBox, deny, allow]);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Color.FromArgb(64, 78, 102), 1);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
        }
    }
}
