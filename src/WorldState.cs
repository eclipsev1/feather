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
    const int MaxFieldChars = 512;
    const long MediaMemoryTtlMs = 120_000;
    sealed class MediaMemory
    {
        internal string Line = "";
        internal long Tick;
    }
    static MediaMemory recentMedia;

    const string SensitiveKeyPattern =
        @"token|code|key|secret|password|passwd|pwd|pass|sessionid|session_id|session|sid|auth|authorization|" +
        @"bearer|cookie|sig|signature|credential|credentials|otp|passcode|pin|api_key|apikey|access_token|" +
        @"id_token|refresh_token|client_secret|secret_key|private_key";
    static readonly Regex SensitiveUrlRx = new(
        @"(?i)(?:^|[?&#/;]|%26|%3f)(?:" + SensitiveKeyPattern + @")(?:=|%3d)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex SensitiveParamRx = new(
        @"(?i)(?<prefix>(?:" + SensitiveKeyPattern + @")(?:=|%3d))[^&#\s]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static string RedactUserInfo(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        int scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return text;
        StringBuilder sb = null;
        int copyFrom = 0;
        int search = 0;
        while (scheme >= 0)
        {
            int authStart = scheme + 3;
            int authEnd = authStart;
            while (authEnd < text.Length)
            {
                char c = text[authEnd];
                if (c == '/' || c == '?' || c == '#' || c == '\r' || c == '\n') break;
                authEnd++;
            }
            int lastAt = authEnd > authStart ? text.LastIndexOf('@', authEnd - 1, authEnd - authStart) : -1;
            if (lastAt >= authStart)
            {
                sb ??= new StringBuilder(text.Length);
                sb.Append(text, copyFrom, authStart - copyFrom);
                sb.Append("[redacted]@");
                copyFrom = lastAt + 1;
            }
            search = authEnd > scheme ? authEnd : scheme + 3;
            scheme = text.IndexOf("://", search, StringComparison.Ordinal);
        }
        if (sb == null) return text;
        if (copyFrom < text.Length) sb.Append(text, copyFrom, text.Length - copyFrom);
        return sb.ToString();
    }

    static string ClipField(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= MaxFieldChars) return text ?? "";
        int cut = MaxFieldChars;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut];
    }

    static string RedactLoose(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = RedactUserInfo(text);
        if (SensitiveUrlRx.IsMatch(text))
            text = SensitiveParamRx.Replace(text, m => m.Groups["prefix"].Value + "[redacted]");
        text = PrivacyRedactor.RedactText(text);
        text = PrivacyRedactor.SanitizeUntrustedScreenData(text);
        text = text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        return ClipField(text.Trim());
    }

    internal static void RecordMediaState(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        string safe = RedactLoose(line.Trim());
        if (safe.Length == 0) return;
        lock (Gate)
        {
            recentMedia ??= new MediaMemory();
            recentMedia.Line = safe;
            recentMedia.Tick = Environment.TickCount64;
        }
    }

    internal static bool TryGetRecentMedia(int maxAgeMs, out string mediaLine)
    {
        mediaLine = "";
        long now = Environment.TickCount64;
        long ttl = maxAgeMs > 0 ? maxAgeMs : MediaMemoryTtlMs;
        lock (Gate)
        {
            if (recentMedia == null || recentMedia.Line.Length == 0) return false;
            if (now - recentMedia.Tick > ttl)
            {
                recentMedia.Line = "";
                recentMedia.Tick = 0;
                return false;
            }
            mediaLine = recentMedia.Line;
            return true;
        }
    }

    internal static void RecordTransition(string entry)
    { 
        if (string.IsNullOrWhiteSpace(entry)) return;
        string safe = RedactLoose(entry.Trim());
        if (string.IsNullOrWhiteSpace(safe)) return;
        lock (Gate)
        {
            cached = null;
            TransitionLog.Enqueue($"{DateTime.Now:HH:mm:ss} {safe}");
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

        if (PrivacyAppPolicy.IsForegroundSensitive(fg))
        {
            lock (Gate) cached = null;
            return null;
        }

        string fastTitle = "";
        try { fastTitle = (Actions.WindowTitle(fg) ?? "").Trim(); } catch { }
        bool isBrowserFast = false;
        try { isBrowserFast = Actions.IsBrowserWindow(fg); } catch { }

        Snapshot cachedSnap;
        lock (Gate) cachedSnap = cached;
        string prefetchedUrl = null;
        if (cachedSnap != null && cachedSnap.Hwnd == fg && cachedSnap.WindowTitle == fastTitle &&
            Environment.TickCount64 - cachedSnap.CapturedAtTick < 200 && cachedSnap.IsBrowser == isBrowserFast)
        {
            if (!isBrowserFast) return cachedSnap;
            prefetchedUrl = ReadBrowserUrl(fg);
            if (string.Equals(prefetchedUrl, cachedSnap.BrowserUrl, StringComparison.Ordinal))
                return cachedSnap;
        }

        var mediaTask = MediaBridge.GetSnapshotAsync(null, ct);
        string procName = "";
        string title = fastTitle;
        bool isBrowser = isBrowserFast;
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
            var focused = await Task.Run(() => ReadFocusedAndUrl(fg, isBrowser, prefetchedUrl), ct).ConfigureAwait(false);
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

        title = RedactLoose(title);
        url = SanitizeUrl(url);
        mediaLine = RedactLoose(mediaLine);
        if (mediaLine.Length > 0)
        {
            RecordMediaState(mediaLine);
            ConversationContext.Remember("media", mediaLine);
        }
        focusName = RedactLoose(focusName);
        focusType = RedactLoose(focusType);
        var snap = new Snapshot(fg, procName, title, isBrowser, url, mediaLine, focusName, focusType, focusPwd, Environment.TickCount64);
        lock (Gate) cached = snap;
        return snap;
    }

    static (string name, string type, bool isPwd) ReadFocusedElement()
    {
        string name = "", type = "";
        bool isPwd = false;
        try
        {
            var fe = AutomationElement.FocusedElement;
            if (fe != null)
            {
                isPwd = fe.Current.IsPassword;
                type = fe.Current.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "";
                name = isPwd ? "[password field]" : (fe.Current.Name ?? "").Trim().ReplaceLineEndings(" ");
                if (name.Length > 60)
                {
                    int cut = 60;
                    if (cut > 0 && char.IsHighSurrogate(name[cut - 1])) cut--;
                    name = name[..cut];
                }
            }
        }
        catch { }
        return (name, type, isPwd);
    }

    static string ReadBrowserUrl(IntPtr fg)
    {
        if (fg == IntPtr.Zero) return "";
        string url = "";
        try
        {
            // Walk chrome subtree only (skip ControlType.Document DOM trees so heavy web apps stay <3 ms).
            var root = AutomationElement.FromHandle(fg);
            var walker = TreeWalker.RawViewWalker;
            var stack = new Stack<(AutomationElement El, int Depth)>();
            stack.Push((root, 0));
            int visited = 0;
            while (stack.Count > 0 && visited < 120)
            {
                var (node, depth) = stack.Pop();
                visited++;
                if (depth > 0)
                {
                    var ct = node.Current.ControlType;
                    if (ct == ControlType.Document) continue;
                    if ((ct == ControlType.Edit || ct == ControlType.ComboBox) && !node.Current.IsPassword)
                    {
                        string en = (node.Current.Name ?? "").ToLowerInvariant();
                        if ((en.Contains("address") || en.Contains("omnibox") || en.Contains("url") || en.Contains("location")) &&
                            node.TryGetCurrentPattern(ValuePattern.Pattern, out object vpObj) && vpObj is ValuePattern vp)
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
                if (depth >= 6) continue;
                AutomationElement child = null;
                try { child = walker.GetFirstChild(node); } catch { }
                int pushedChildren = 0;
                while (child != null && pushedChildren < 64 && stack.Count < 256)
                {
                    stack.Push((child, depth + 1));
                    pushedChildren++;
                    try { child = walker.GetNextSibling(child); } catch { child = null; }
                }
            }
        }
        catch { }
        return url;
    }

    static (string url, string name, string type, bool isPwd) ReadFocusedAndUrl(IntPtr fg, bool isBrowser, string prefetchedUrl = null)
    {
        var (name, type, isPwd) = ReadFocusedElement();
        string url = isBrowser ? (prefetchedUrl ?? ReadBrowserUrl(fg)) : "";
        return (url, name, type, isPwd);
    }

    internal static string SanitizeUrl(string raw)
    {
        raw = (raw ?? "").Trim();
        if (raw.Length == 0) return "";
        raw = RedactUserInfo(raw);
        string scan = PrivacyRedactor.NormalizeForScan(raw);
        bool sensitive = SensitiveUrlRx.IsMatch(raw);
        bool sensitiveEncoded = !sensitive && !ReferenceEquals(scan, raw) && SensitiveUrlRx.IsMatch(scan);
        if (sensitive || sensitiveEncoded)
        {
            int q = raw.IndexOf('?');
            int f = raw.IndexOf('#');
            int cut = (q >= 0 && f >= 0) ? Math.Min(q, f) : Math.Max(q, f);
            if (cut > 0)
            {
                string baseUrl = PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(raw[..cut]));
                baseUrl = baseUrl.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
                return ClipField(baseUrl + (raw[cut] == '#' ? "#[redacted]" : "?[redacted]"));
            }
            if (sensitive)
            {
                raw = SensitiveParamRx.Replace(raw, m => m.Groups["prefix"].Value + "[redacted]");
            }
            else
            {
                string safeEncoded = PrivacyRedactor.RedactText(raw);
                safeEncoded = PrivacyRedactor.SanitizeUntrustedScreenData(safeEncoded);
                return ClipField(safeEncoded.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim());
            }
        }
        string safe = PrivacyRedactor.RedactText(raw);
        safe = PrivacyRedactor.SanitizeUntrustedScreenData(safe);
        return ClipField(safe.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim());
    }

    internal static string FormatCompactHeader(Snapshot snap)
    {
        if (snap == null) return "";
        var sb = new StringBuilder();
        if (snap.WindowTitle.Length > 0 || snap.ProcessName.Length > 0)
            sb.Append("Active: ").Append(snap.ProcessName).Append(" — ").Append(RedactLoose(snap.WindowTitle));
        if (snap.BrowserUrl.Length > 0)
            sb.Append("\nURL: ").Append(SanitizeUrl(snap.BrowserUrl));
        if (snap.MediaLine.Length > 0)
            sb.Append("\nMedia: ").Append(RedactLoose(snap.MediaLine));
        string focusName = RedactLoose(snap.FocusedName);
        string focusType = RedactLoose(snap.FocusedType);
        if (focusName.Length > 0 || focusType.Length > 0)
            sb.Append("\nFocus: ").Append(focusType).Append(focusName.Length > 0 ? $" '{focusName}'" : "");
        string tx = FormatTransitions();
        if (tx.Length > 0)
            sb.Append("\nRecent: ").Append(tx);
        if (snap.MediaLine.Length == 0 && TryGetRecentMedia(120_000, out string lastMedia) && lastMedia.Length > 0)
            sb.Append("\nLast media: ").Append(lastMedia);
        string topics = ConversationContext.RecentSummary();
        if (topics.Length > 0)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("Recent topics: ").Append(topics);
        }
        return sb.ToString();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
