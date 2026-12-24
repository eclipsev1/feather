using System.Runtime.InteropServices;

namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's ActionJournal.
/// Tracks reversible actions within the last completed task so "undo that" actually reverses
/// app switches, opened tabs/URLs, typed text (backspace x N), and clipboard edits instead of only Ctrl+Z.
/// </summary>
internal static class ActionJournal
{
    internal enum EntryKind { SwitchedFromApp, OpenedTab, TypedText, ModifiedClipboard, Drawing }
    internal sealed record Entry(EntryKind Kind, IntPtr Hwnd = default, string Label = "", int CharCount = 0, string PrevClipboard = null);

    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

    const int MaxUndoTypedChars = 2000;
    const int MaxActiveEntries = 256;
    const int MaxClipboardChars = 64 * 1024;
    static readonly object Gate = new();
    static List<Entry> active = new();
    static List<Entry> lastCompleted = new();
    static readonly List<string> drawingUndo = new();
    static string activeGoal = "";
    static string lastGoal = "";
    const int MaxDrawingUndo = 64;

    static void AddActiveLocked(Entry entry)
    {
        active.Add(entry);
        if (active.Count > MaxActiveEntries) active.RemoveAt(0);
    }

    static string SanitizeLabel(string text, int max = 240)
    {
        string s = (text ?? "").Trim();
        if (s.IndexOf("://", StringComparison.Ordinal) >= 0)
            s = WorldState.SanitizeUrl(s);
        s = PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(s));
        if (PrivacyRedactor.HasSecret(s)) return "";
        if (s.Length > max)
        {
            int cut = max;
            if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
            s = s[..cut];
        }
        return s;
    }

    static string SafePriorTitle(IntPtr priorHwnd, string priorTitle)
    {
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(priorHwnd))
            return "";
        if (PrivacyRedactor.HasSecret(priorTitle ?? "")) return "";
        string redacted = PrivacyRedactor.RedactText(priorTitle ?? "");
        if (PrivacyRedactor.HasSecret(redacted)) return "";
        return redacted.Contains("[REDACTED]", StringComparison.OrdinalIgnoreCase) ? "" : redacted;
    }

    internal static void BeginTask(string goal, IntPtr priorHwnd, string priorTitle)
    {
        lock (Gate)
        {
            activeGoal = SanitizeLabel(goal, 160);
            active = new List<Entry>();
            if (priorHwnd != IntPtr.Zero && !Actions.WindowMatches(priorHwnd, "feather", "feather"))
            {
                string safeLabel = SafePriorTitle(priorHwnd, priorTitle);
                AddActiveLocked(new Entry(EntryKind.SwitchedFromApp, priorHwnd, safeLabel));
            }
        }
    }

    internal static void RecordOpenedTab(string urlOrLabel = "")
    {
        // Bind the tab to the window that was focused when it opened so undo can never close
        // a tab in a different browser window the user has since switched to.
        IntPtr fg = Actions.ForegroundWindowOverride == null ? Actions.ForegroundWindow() : IntPtr.Zero;
        IntPtr hwnd = fg != IntPtr.Zero && Actions.IsBrowserWindow(fg) ? fg : IntPtr.Zero;
        lock (Gate) AddActiveLocked(new Entry(EntryKind.OpenedTab, Hwnd: hwnd, Label: SanitizeLabel(urlOrLabel, 240)));
    }

    internal static void RecordTyped(int charCount, IntPtr hwnd = default)
    {
        if (charCount <= 0) return;
        IntPtr target = hwnd;
        if (target == IntPtr.Zero && Actions.ForegroundWindowOverride == null)
            target = Actions.ForegroundWindow();
        lock (Gate) AddActiveLocked(new Entry(EntryKind.TypedText, Hwnd: target, CharCount: charCount));
    }

    internal static void RecordClipboard(string prevText)
    {
        // Never keep passwords/tokens or multi-megabyte clipboard payloads in the in-memory journal.
        if (prevText != null)
        {
            if (prevText.Length > MaxClipboardChars) return;
            if (PrivacyRedactor.HasSecret(prevText) || MemoryStore.ContainsSecret(prevText, out _)) return;
        }
        lock (Gate) AddActiveLocked(new Entry(EntryKind.ModifiedClipboard, PrevClipboard: prevText));
    }

    internal static void RecordDrawing(string kind)
    {
        string clean = SanitizeDrawingKind(kind);
        lock (Gate)
        {
            AddActiveLocked(new Entry(EntryKind.Drawing, Label: clean));
            drawingUndo.Add(clean);
            if (drawingUndo.Count > MaxDrawingUndo) drawingUndo.RemoveAt(0);
        }
    }

    internal static bool TryPopDrawingUndo(out string kind)
    {
        lock (Gate)
        {
            if (drawingUndo.Count == 0)
            {
                kind = "";
                return false;
            }
            kind = drawingUndo[drawingUndo.Count - 1];
            drawingUndo.RemoveAt(drawingUndo.Count - 1);
            return true;
        }
    }

    static string SanitizeDrawingKind(string kind)
    {
        string s = (kind ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return "drawing";
        if (s.Length > 32)
        {
            int cut = 32;
            if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
            s = s[..cut];
        }
        return s;
    }

    static string PopDrawingLocked()
    {
        if (drawingUndo.Count == 0) return null;
        string kind = drawingUndo[drawingUndo.Count - 1];
        drawingUndo.RemoveAt(drawingUndo.Count - 1);
        return kind;
    }

    internal static void CompleteTask()
    {
        lock (Gate)
        {
            if (active.Count > 0 || activeGoal.Length > 0)
            {
                lastCompleted = new List<Entry>(active);
                if (lastCompleted.Count > MaxActiveEntries)
                    lastCompleted.RemoveRange(0, lastCompleted.Count - MaxActiveEntries);
                lastGoal = activeGoal;
            }
            active.Clear();
            activeGoal = "";
        }
    }

    internal static (bool ok, string summary) TryUndoLast()
    {
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
            return (false, "");
        List<Entry> todo;
        string goal;
        lock (Gate)
        {
            if (lastCompleted.Count == 0) return (false, "");
            todo = new List<Entry>(lastCompleted);
            goal = lastGoal;
            lastCompleted.Clear();
        }
        int undone = 0;
        int stopIndex = -1;
        for (int i = todo.Count - 1; i >= 0; i--)
        {
            var e = todo[i];
            if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
            {
                stopIndex = i;
                break;
            }
            switch (e.Kind)
            {
                case EntryKind.TypedText:
                    if (e.CharCount <= 0 || e.CharCount > MaxUndoTypedChars)
                    {
                        stopIndex = i;
                        break;
                    }
                    IntPtr fgNow = Actions.ForegroundWindow();
                    if (Actions.ForegroundWindowOverride == null &&
                        (PrivacyAppPolicy.IsForegroundSensitive(fgNow) ||
                         Actions.WindowMatches(fgNow, "feather", "feather") ||
                         e.Hwnd == IntPtr.Zero ||
                         fgNow != e.Hwnd))
                    {
                        stopIndex = i;
                        break;
                    }
                    Actions.TapRepeat(0x08, e.CharCount); // Batched Backspace
                    undone++;
                    break;
                case EntryKind.OpenedTab:
                    // Never close a tab when we could not bind the entry to the browser window that opened it;
                    // otherwise "undo that" after switching browsers would close an unrelated active tab.
                    if (e.Hwnd == IntPtr.Zero)
                    {
                        stopIndex = i;
                        break;
                    }
                    IntPtr tabFg = Actions.ForegroundWindow();
                    if (tabFg != e.Hwnd ||
                        PrivacyAppPolicy.IsForegroundSensitive(tabFg) ||
                        Actions.WindowMatches(tabFg, "feather", "feather") ||
                        !Actions.IsBrowserWindow(tabFg))
                    {
                        stopIndex = i;
                        break;
                    }
                    Actions.PressKey("ctrl+w");
                    undone++;
                    break;
                case EntryKind.SwitchedFromApp:
                    if (e.Hwnd != IntPtr.Zero && Actions.ForegroundWindowOverride == null)
                    {
                        if (PrivacyAppPolicy.IsForegroundSensitive(e.Hwnd))
                        {
                            stopIndex = i;
                            break;
                        }
                        bool focused = false;
                        if (IsWindow(e.Hwnd))
                        {
                            if (IsIconic(e.Hwnd)) ShowWindow(e.Hwnd, 9 /* SW_RESTORE */);
                            focused = SetForegroundWindow(e.Hwnd);
                        }
                        if (!focused && e.Label.Length > 0)
                            focused = Actions.FocusWindowByName(e.Label);
                        if (focused) undone++;
                        else stopIndex = i;
                    }
                    else if (e.Hwnd == IntPtr.Zero || Actions.ForegroundWindowOverride != null)
                    {
                        stopIndex = i;
                    }
                    break;
                case EntryKind.ModifiedClipboard:
                    if (e.PrevClipboard == null)
                    {
                        stopIndex = i;
                        break;
                    }
                    try
                    {
                        if (e.PrevClipboard.Length == 0) System.Windows.Forms.Clipboard.Clear();
                        else System.Windows.Forms.Clipboard.SetText(e.PrevClipboard);
                        undone++;
                    }
                    catch
                    {
                        stopIndex = i;
                    }
                    break;
                case EntryKind.Drawing:
                    string drawingKind;
                    lock (Gate) drawingKind = PopDrawingLocked();
                    if (drawingKind == null)
                    {
                        stopIndex = i;
                        break;
                    }
                    var board = AnnotationBoard.I;
                    if (board != null)
                    {
                        if (drawingKind == "diagram") board.ClearDiagram();
                        else board.EraseLast();
                        undone++;
                    }
                    else
                    {
                        lock (Gate)
                        {
                            drawingUndo.Add(drawingKind);
                            if (drawingUndo.Count > MaxDrawingUndo) drawingUndo.RemoveAt(0);
                        }
                        stopIndex = i;
                    }
                    break;
            }
            if (stopIndex >= 0) break;
        }
        string safeGoal = SanitizeLabel(goal, 120);
        Program.Log($"ActionJournal undo '{safeGoal}' -> {undone} step(s)");
        return undone > 0 ? (true, $"Undid {undone} step{(undone == 1 ? "" : "s")}.") : (false, "");
    }
}
