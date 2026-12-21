using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace Lightning;

/// <summary>
/// Lightweight, read-only snapshot of active desktop context (window, browser URL, SMTC media, focused control).
/// Cached briefly to stay &lt;5 ms with zero idle polling CPU. Redacts sensitive fields.
/// </summary>
internal static class WorldState
{
    internal sealed record Snapshot(
        IntPtr Hwnd,
        string ProcessName,
        string WindowTitle,
        bool IsBrowser,
        string BrowserUrl,
        string MediaLine,
        string FocusedName,
        string FocusedType,
        bool FocusedIsPassword,
        long CapturedAtTick);

    static readonly object Gate = new();
    static Snapshot cached;
    static readonly Queue<string> TransitionLog = new();
    const int MaxTransitions = 6;

    static readonly Regex SensitiveUrlRx = new(
        @"(?:token|code|key|secret|password|passwd|session|sid|auth|bearer|access_token)=",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static void RecordTransition(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return;
        lock (Gate)
        {
            TransitionLog.Enqueue($"{DateTime.Now:HH:mm:ss} {entry.Trim()}");
            while (TransitionLog.Count > MaxTransitions) TransitionLog.Dequeue();
        }
    }

    internal static string FormatTransitions()
    {
        lock (Gate)
            return TransitionLog.Count == 0 ? "" : string.Join(" -> ", TransitionLog);
    }

    internal static async Task<Snapshot> CaptureAsync(CancellationToken ct = default)
    {
        if (Actions.ForegroundWindowOverride != null) return null;
        IntPtr fg = Actions.ForegroundWindow();
        if (fg == IntPtr.Zero) return null;

        lock (Gate)
        {
            if (cached != null && cached.Hwnd == fg && Environment.TickCount64 - cached.CapturedAtTick < 400)
                return cached;
        }

        var mediaTask = MediaBridge.GetSnapshotAsync(null, ct);
        string procName = "";
        string title = "";
        bool isBrowser = false;
        string url = "";
        string focusName = "";
        string focusType = "";
        bool focusPwd = false;

        try
        {
            title = (Actions.WindowTitle(fg) ?? "").Trim();
            isBrowser = Actions.IsBrowserWindow(fg);
            if (Actions.ForegroundWindowOverride == null)
            {
                try
                {
                    GetWindowThreadProcessId(fg, out uint pid);
                    if (pid != 0)
                    {
                        using var p = Process.GetProcessById((int)pid);
                        procName = p.ProcessName;
                    }
                }
                catch { }
            }
            var focused = await Task.Run(() => ReadFocusedAndUrl(fg, isBrowser), ct).ConfigureAwait(false);
            url = focused.url;
            focusName = focused.name;
            focusType = focused.type;
            focusPwd = focused.isPwd;
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        string mediaLine = "";
        try
        {
            var ms = await mediaTask.ConfigureAwait(false);
            if (ms != null) mediaLine = ms.ToCompactLine();
        }
        catch { }

        var snap = new Snapshot(fg, procName, title, isBrowser, url, mediaLine, focusName, focusType, focusPwd, Environment.TickCount64);
        lock (Gate) cached = snap;
        return snap;
    }

    static (string url, string name, string type, bool isPwd) ReadFocusedAndUrl(IntPtr fg, bool isBrowser)
    {
        string url = "", name = "", type = "";
        bool isPwd = false;
        try
        {
            var fe = AutomationElement.FocusedElement;
            if (fe != null)
            {
                isPwd = fe.Current.IsPassword;
                type = fe.Current.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "";
                name = isPwd ? "[password field]" : (fe.Current.Name ?? "").Trim();
                if (name.Length > 60) name = name[..60];
            }
        }
        catch { }
        if (isBrowser && fg != IntPtr.Zero)
        {
            try
            {
                var root = AutomationElement.FromHandle(fg);
                var cond = new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox));
                var edits = root.FindAll(TreeScope.Descendants, cond);
                int max = Math.Min(edits.Count, 12);
                for (int i = 0; i < max; i++)
                {
                    var el = edits[i];
                    if (el.Current.IsPassword) continue;
                    string en = (el.Current.Name ?? "").ToLowerInvariant();
                    if (!en.Contains("address") && !en.Contains("omnibox") && !en.Contains("url") && !en.Contains("location")) continue;
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object vpObj) && vpObj is ValuePattern vp)
                    {
                        string raw = (vp.Current.Value ?? "").Trim();
                        if (raw.Length > 0 && raw.Length <= 240)
                        {
                            url = SanitizeUrl(raw);
                            break;
                        }
                    }
                }
            }
            catch { }
        }
        return (url, name, type, isPwd);
    }

    static string SanitizeUrl(string raw)
    {
        if (SensitiveUrlRx.IsMatch(raw))
        {
            int q = raw.IndexOf('?');
            return q > 0 ? raw[..q] + "?[redacted]" : raw;
        }
        return PrivacyRedactor.RedactText(raw);
    }

    internal static string FormatCompactHeader(Snapshot snap)
    {
        if (snap == null) return "";
        var sb = new StringBuilder();
        if (snap.WindowTitle.Length > 0 || snap.ProcessName.Length > 0)
            sb.Append("Active: ").Append(snap.ProcessName).Append(" — ").Append(PrivacyRedactor.RedactText(snap.WindowTitle));
        if (snap.BrowserUrl.Length > 0)
            sb.Append("\nURL: ").Append(snap.BrowserUrl);
        if (snap.MediaLine.Length > 0)
            sb.Append("\nMedia: ").Append(PrivacyRedactor.RedactText(snap.MediaLine));
        if (snap.FocusedName.Length > 0 || snap.FocusedType.Length > 0)
            sb.Append("\nFocus: ").Append(snap.FocusedType).Append(snap.FocusedName.Length > 0 ? $" '{snap.FocusedName}'" : "");
        string tx = FormatTransitions();
        if (tx.Length > 0)
            sb.Append("\nRecent: ").Append(tx);
        return sb.ToString();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
