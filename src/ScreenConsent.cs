using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;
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
    static readonly object PromptGate = new();
    static readonly string ConsentPath = BuildConsentPath();
    static bool? cachedState;
    static int promptThreadId;
    internal static volatile bool BypassForTests;

    static string BuildConsentPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root)) root = AppContext.BaseDirectory;
        return Path.Combine(root, "Lightning", "screen-consent.txt");
    }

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
        // A remembered denial on disk is a decision, not an unanswered prompt: fail closed without re-prompting.
        // An unremembered denial (in-memory only) still prompts again; --reset-screen-consent clears the file.
        if (LoadFromDisk() == false) return false;

        bool lockTaken = false;
        try
        {
            Monitor.TryEnter(PromptGate, 0, ref lockTaken);
            if (!lockTaken)
            {
                // If another thread is showing the modal prompt and is marshalling onto this UI thread,
                // blocking here would deadlock; fail closed instead and let the in-flight prompt decide.
                if (owner is Control control && control.IsHandleCreated && control.InvokeRequired)
                    return IsAllowed;
                if (SynchronizationContext.Current != null || Application.MessageLoop)
                    return IsAllowed;
                Monitor.Enter(PromptGate, ref lockTaken);
            }

            if (BypassForTests || Actions.CaptureScreenOverride != null || IsAllowed) return true;
            // Same-thread re-entry while the modal prompt is open must not open a nested prompt.
            if (Volatile.Read(ref promptThreadId) == Environment.CurrentManagedThreadId) return IsAllowed;

            bool remember = true;
            bool granted = false;
            Volatile.Write(ref promptThreadId, Environment.CurrentManagedThreadId);
            try
            {
                if (owner is Control ownerControl && ownerControl.IsHandleCreated && ownerControl.InvokeRequired)
                {
                    bool r = true;
                    bool promptResult = false;
                    ownerControl.Invoke(new Action(() => { promptResult = ShowPrompt(owner, out r); }));
                    granted = promptResult;
                    remember = r;
                }
                else
                {
                    granted = ShowPrompt(owner, out remember);
                }
            }
            catch (Exception ex)
            {
                Program.Log("screen consent prompt failed: " + ex.Message);
                granted = false;
                remember = false;
            }
            finally
            {
                Volatile.Write(ref promptThreadId, 0);
            }

            lock (Gate)
            {
                cachedState = granted;
                if (remember) SaveToDisk(granted);
            }
            Program.Log($"screen consent: {(granted ? "allowed" : "denied")} (remember={remember})");
            return granted;
        }
        finally
        {
            if (lockTaken) Monitor.Exit(PromptGate);
        }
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
            var info = new FileInfo(ConsentPath);
            if (!info.Exists || info.Length > 64 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            return ParseDecision(File.ReadAllText(ConsentPath));
        }
        catch { return null; }
    }

    static void SaveToDisk(bool allowed)
    {
        string temp = ConsentPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string dir = Path.GetDirectoryName(ConsentPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            byte[] bytes = Encoding.UTF8.GetBytes(allowed ? "allowed" : "denied");
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            try
            {
                if (File.Exists(ConsentPath) && (File.GetAttributes(ConsentPath) & FileAttributes.ReparsePoint) != 0)
                    File.Delete(ConsentPath);
            }
            catch { }
            bool moved = false;
            for (int attempt = 0; attempt < 3 && !moved; attempt++)
            {
                try { File.Move(temp, ConsentPath, overwrite: true); moved = true; }
                catch (IOException) when (attempt < 2) { Thread.Sleep(15); }
                catch (UnauthorizedAccessException) when (attempt < 2) { Thread.Sleep(15); }
            }
            if (!moved)
            {
                if (File.Exists(ConsentPath) && (File.GetAttributes(ConsentPath) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("consent path is a reparse point");
                File.Copy(temp, ConsentPath, overwrite: true);
            }
        }
        catch (Exception ex) { Program.Log("screen consent save failed: " + ex.Message); }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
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
        readonly Bitmap iconBmp;
        readonly Font[] ownedFonts;
        internal bool RememberChoice => rememberBox.Checked;

        public ConsentDialog()
        {
            Text = "Screen Recording Permission";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(476, 256);
            BackColor = Color.FromArgb(20, 24, 32);
            ForeColor = Color.FromArgb(236, 240, 246);
            TopMost = true;
            ShowInTaskbar = true;
            DoubleBuffered = true;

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

            var titleFont = new Font("Segoe UI Semibold", 13.5f);
            var bodyFont = new Font("Segoe UI", 9.5f);
            var checkFont = new Font("Segoe UI", 9f);
            var btnFont = new Font("Segoe UI Semibold", 9.5f);
            ownedFonts = [titleFont, bodyFont, checkFont, btnFont];

            var title = new Label
            {
                Text = "Allow Feather to view your screen?",
                Font = titleFont,
                ForeColor = Color.FromArgb(241, 245, 249),
                Location = new Point(70, 27),
                Size = new Size(380, 30),
                BackColor = Color.Transparent
            };

            var body = new Label
            {
                Text = "Feather captures frames while active to understand apps, spot controls, and act on your instructions.\n\nFrames stay on this PC unless you opt into an external planner. Press Esc twice anytime to stop.",
                Font = bodyFont,
                ForeColor = Color.FromArgb(148, 163, 184),
                Location = new Point(26, 72),
                Size = new Size(424, 80),
                BackColor = Color.Transparent
            };

            rememberBox = new CheckBox
            {
                Text = "Remember my choice",
                Checked = true,
                Font = checkFont,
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
                Font = btnFont,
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
                Font = btnFont,
                BackColor = Color.FromArgb(56, 130, 246),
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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                iconBmp?.Dispose();
                if (ownedFonts != null)
                    foreach (var f in ownedFonts) f?.Dispose();
            }
            base.Dispose(disposing);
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
