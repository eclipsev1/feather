namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's ActionJournal.
/// Tracks reversible actions within the last completed task so "undo that" actually reverses
/// app switches, opened tabs/URLs, typed text (backspace x N), and clipboard edits instead of only Ctrl+Z.
/// </summary>
internal static class ActionJournal
{
    internal enum EntryKind { SwitchedFromApp, OpenedTab, TypedText, ModifiedClipboard }
    internal sealed record Entry(EntryKind Kind, IntPtr Hwnd = default, string Label = "", int CharCount = 0, string PrevClipboard = null);

    static readonly object Gate = new();
    static List<Entry> active = new();
    static List<Entry> lastCompleted = new();
    static string activeGoal = "";
    static string lastGoal = "";

    internal static void BeginTask(string goal, IntPtr priorHwnd, string priorTitle)
    {
        lock (Gate)
        {
            activeGoal = goal ?? "";
            active = new List<Entry>();
            if (priorHwnd != IntPtr.Zero && !Actions.WindowMatches(priorHwnd, "feather", "feather"))
                active.Add(new Entry(EntryKind.SwitchedFromApp, priorHwnd, priorTitle ?? ""));
        }
    }

    internal static void RecordOpenedTab(string urlOrLabel = "")
    {
        lock (Gate) active.Add(new Entry(EntryKind.OpenedTab, Label: urlOrLabel ?? ""));
    }

    internal static void RecordTyped(int charCount)
    {
        if (charCount <= 0) return;
        lock (Gate) active.Add(new Entry(EntryKind.TypedText, CharCount: charCount));
    }

    internal static void RecordClipboard(string prevText)
    {
        lock (Gate) active.Add(new Entry(EntryKind.ModifiedClipboard, PrevClipboard: prevText));
    }

    internal static void CompleteTask()
    {
        lock (Gate)
        {
            if (active.Count > 0)
            {
                lastCompleted = new List<Entry>(active);
                lastGoal = activeGoal;
            }
            active.Clear();
            activeGoal = "";
        }
    }

    internal static (bool ok, string summary) TryUndoLast()
    {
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
        for (int i = todo.Count - 1; i >= 0; i--)
        {
            var e = todo[i];
            switch (e.Kind)
            {
                case EntryKind.TypedText:
                    if (e.CharCount <= 200)
                    {
                        for (int k = 0; k < e.CharCount; k++) Actions.Tap(0x08); // Backspace
                        undone++;
                    }
                    break;
                case EntryKind.OpenedTab:
                    if (Actions.IsBrowserWindow(Actions.ForegroundWindow()))
                    {
                        Actions.PressKey("ctrl+w");
                        undone++;
                    }
                    break;
                case EntryKind.SwitchedFromApp:
                    if (e.Hwnd != IntPtr.Zero && Actions.ForegroundWindowOverride == null)
                    {
                        Actions.FocusWindowByName(e.Label);
                        undone++;
                    }
                    break;
                case EntryKind.ModifiedClipboard:
                    if (e.PrevClipboard != null)
                    {
                        try { System.Windows.Forms.Clipboard.SetText(e.PrevClipboard); undone++; } catch { }
                    }
                    break;
            }
        }
        Program.Log($"ActionJournal undo '{goal}' -> {undone} step(s)");
        return undone > 0 ? (true, $"Undid {undone} step{(undone == 1 ? "" : "s")}.") : (false, "");
    }
}
