using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Local multi-step computer-use loop: model proposes one verified primitive per turn,
/// Feather executes it with real input/UIA, captures a fresh frame, and continues.
/// </summary>
internal static class AgentLoop
{
    const int MaxSteps = 8;
    const string SystemPrompt =
        "You are Feather controlling a Windows desktop. Reply with EXACTLY ONE action line and nothing else.\n" +
        "Allowed actions:\n" +
        "OPEN <app name or url>\n" +
        "TYPE <text to type>\n" +
        "PRESS <key or chord, e.g. enter, tab, ctrl+s>\n" +
        "CLICK <exact accessible element name from the list>\n" +
        "FOCUS <accessible text field name>\n" +
        "SCROLL UP|DOWN\n" +
        "DRAG <from element name> | <to element name>\n" +
        "WAIT <milliseconds>\n" +
        "DRAW <short text to show on screen>\n" +
        "DONE <one-line summary>\n" +
        "FAIL <short reason>\n" +
        "Rules: one action per reply, never chain actions on one line; use only element names from the list for CLICK/FOCUS/DRAG; " +
        "never send, post, delete, pay or change passwords; if the task is complete reply DONE; if stuck reply FAIL.";

    internal static async Task<string> RunAsync(string goal, bool fast, CancellationToken ct)
    {
        goal = (goal ?? "").Trim();
        if (goal.Length == 0) return "Nothing to do.";
        var sw = Stopwatch.StartNew();
        var history = new StringBuilder();
        bool anyAction = false;
        int invalidReplies = 0;
        for (int step = 0; step < MaxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            if (sw.Elapsed > TimeSpan.FromSeconds(45)) break;
            IntPtr foreground = Actions.ForegroundWindow();
            string title = await UiaBridge.TitleAsync(foreground, ct).ConfigureAwait(false);
            var elements = await UiaBridge.ListAsync(foreground, 26, ct).ConfigureAwait(false);
            byte[] jpeg;
            using (var shot = Actions.CaptureScreen())
                jpeg = LiveContext.EncodeJpeg(shot, 768, 76);
            ct.ThrowIfCancellationRequested();

            string user = "Task: " + goal + "\nActive window: " + (title.Length > 0 ? title : "(untitled)") +
                "\nAccessible elements:\n" + Describe(elements) +
                "\nActions already performed:\n" + (history.Length == 0 ? "(none)" : history.ToString().TrimEnd()) +
                "\nNext action:";
            var result = await Model.StreamChatAsync(SystemPrompt, user, jpeg, null, ct, Model.PlannerModel).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(result.text))
                return "I couldn't get a plan from the local model.";
            var action = Parse(result.text);
            if (action == null)
            {
                invalidReplies++;
                history.AppendLine("- (invalid reply, use one allowed action): " + Clip(result.text, 70));
                if (invalidReplies >= 2) return "The local model didn't return a valid action.";
                continue;
            }
            string verb = action.Value.verb, arg = action.Value.arg.Trim();
            AnnotationBoard.I?.ShowResponse("Working: " + Label(verb, arg));
            switch (verb)
            {
                case "OPEN":
                {
                    string target = ResolveTarget(arg);
                    if (target.Length == 0) { history.AppendLine("- OPEN failed: empty target"); break; }
                    bool opened = Actions.OpenTarget(target);
                    if (!opened) { history.AppendLine("- OPEN " + arg + " failed"); break; }
                    bool isUrl = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                 target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                    bool matched = isUrl ? false : await WaitForWindowAsync(target, arg, ct).ConfigureAwait(false);
                    if (isUrl) await Task.Delay(fast ? 350 : 650, ct).ConfigureAwait(false);
                    anyAction = true;
                    history.AppendLine("- OPEN " + arg + (matched ? " (window confirmed)" : " (launched)"));
                    break;
                }
                case "TYPE":
                {
                    if (arg.Length == 0) { history.AppendLine("- TYPE skipped: empty text"); break; }
                    IntPtr fg = Actions.ForegroundWindow();
                    if (Actions.WindowMatches(fg, "feather", "feather"))
                    {
                        history.AppendLine("- TYPE refused: Feather's own window is in front");
                        return "I need a target app in front before I can type.";
                    }
                    Actions.TypeText(arg, 0, ct);
                    anyAction = true;
                    history.AppendLine("- TYPE " + Clip(arg, 48));
                    break;
                }
                case "PRESS":
                {
                    IntPtr fg = Actions.ForegroundWindow();
                    if (Actions.WindowMatches(fg, "feather", "feather"))
                    {
                        history.AppendLine("- PRESS refused: Feather's own window is in front");
                        return "I need a target app in front before I can press keys.";
                    }
                    bool ok = Actions.PressKey(arg, ct);
                    anyAction |= ok;
                    history.AppendLine("- PRESS " + arg + (ok ? "" : " (unknown key)"));
                    break;
                }
                case "CLICK":
                {
                    if (UiaBridge.IsHighRisk(arg))
                        return "I need your confirmation before clicking \"" + arg + "\".";
                    bool ok = await UiaBridge.ClickByNameAsync(Actions.ForegroundWindow(), arg, ct).ConfigureAwait(false);
                    anyAction |= ok;
                    history.AppendLine("- CLICK " + arg + (ok ? "" : " (not found or not clickable)"));
                    break;
                }
                case "FOCUS":
                {
                    bool ok = await UiaBridge.FocusByNameAsync(Actions.ForegroundWindow(), arg, ct).ConfigureAwait(false);
                    anyAction |= ok;
                    history.AppendLine("- FOCUS " + arg + (ok ? "" : " (not found)"));
                    break;
                }
                case "SCROLL":
                {
                    bool up = arg.StartsWith("up", StringComparison.OrdinalIgnoreCase);
                    Actions.Scroll(up ? 360 : -360, ct);
                    anyAction = true;
                    history.AppendLine("- SCROLL " + (up ? "UP" : "DOWN"));
                    break;
                }
                case "DRAG":
                {
                    var parts = arg.Split('|', 2, StringSplitOptions.TrimEntries);
                    if (parts.Length != 2) { history.AppendLine("- DRAG skipped: expected 'from | to'"); break; }
                    var current = await UiaBridge.ListAsync(Actions.ForegroundWindow(), 40, ct).ConfigureAwait(false);
                    var from = FindElement(current, parts[0]);
                    var to = FindElement(current, parts[1]);
                    if (from == null || to == null) { history.AppendLine("- DRAG skipped: element not found"); break; }
                    Actions.Drag(from.X + from.W / 2, from.Y + from.H / 2, to.X + to.W / 2, to.Y + to.H / 2, ct);
                    anyAction = true;
                    history.AppendLine("- DRAG " + parts[0] + " -> " + parts[1]);
                    break;
                }
                case "WAIT":
                {
                    int ms = int.TryParse(Regex.Match(arg, @"\d+").Value, out int parsed) ? Math.Clamp(parsed, 100, 2000) : 300;
                    await Task.Delay(ms, ct).ConfigureAwait(false);
                    history.AppendLine("- WAIT " + ms);
                    break;
                }
                case "DRAW":
                {
                    if (arg.Length > 0) AnnotationBoard.I?.ShowText(arg);
                    anyAction = true;
                    history.AppendLine("- DRAW " + Clip(arg, 60));
                    break;
                }
                case "DONE":
                {
                    if (!anyAction && step == 0)
                    {
                        history.AppendLine("- No action performed yet; take an action before DONE.");
                        continue;
                    }
                    string summary = arg.Length > 0 ? arg : "Done.";
                    AnnotationBoard.I?.ShowResponse(summary);
                    return summary;
                }
                case "FAIL":
                    return "I couldn't complete that: " + (arg.Length > 0 ? arg : "the plan failed.");
            }
            await Task.Delay(fast ? 55 : 120, ct).ConfigureAwait(false);
        }
        string fallback = "I reached the step limit before finishing.";
        AnnotationBoard.I?.ShowResponse(fallback);
        return fallback;
    }

    static async Task<bool> WaitForWindowAsync(string target, string arg, CancellationToken ct)
    {
        for (int i = 0; i < 30; i++)
        {
            ct.ThrowIfCancellationRequested();
            IntPtr fg = Actions.ForegroundWindow();
            if (Actions.WindowMatches(fg, target, arg)) return true;
            await Task.Delay(60, ct).ConfigureAwait(false);
        }
        return false;
    }

    static string ResolveTarget(string arg)
    {
        string a = (arg ?? "").Trim().Trim('"', '\'');
        if (a.Length == 0) return "";
        if (Regex.IsMatch(a, @"^https?://", RegexOptions.IgnoreCase)) return a;
        if (Regex.IsMatch(a, @"^[a-z0-9-]+(\.[a-z0-9-]+)+([/?#].*)?$", RegexOptions.IgnoreCase))
            return "https://" + a;
        string lower = a.ToLowerInvariant();
        if (Regex.IsMatch(lower, @"\bnotepad\b|\bnotes?\b")) return "notepad.exe";
        if (Regex.IsMatch(lower, @"\bcalculator\b|\bcalc\b")) return "calc.exe";
        if (Regex.IsMatch(lower, @"\bexplorer\b|\bfiles?\b")) return "explorer.exe";
        if (Regex.IsMatch(lower, @"\bpaint\b")) return "mspaint.exe";
        if (Regex.IsMatch(lower, @"\bsettings\b")) return "ms-settings:";
        if (Regex.IsMatch(lower, @"\bchrome\b")) return "chrome.exe";
        if (Regex.IsMatch(lower, @"\bedge\b|\bbrowser\b")) return "msedge.exe";
        if (Regex.IsMatch(lower, @"\bterminal\b|\bcmd\b|\bcommand prompt\b")) return "wt.exe";
        return a;
    }

    static (string verb, string arg)? Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string text = raw.Trim().Trim('`');
        // Use the first line that starts with an allowed action.
        foreach (string line in text.Split('\n'))
        {
            string clean = line.Trim().TrimStart('-', '*', '>', ' ').Trim('`');
            var m = Regex.Match(clean,
                @"^(OPEN|TYPE|PRESS|CLICK|FOCUS|SCROLL|DRAG|WAIT|DRAW|DONE|FAIL)\b\s*[:\-]?\s*(.*)$",
                RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            string verb = m.Groups[1].Value.ToUpperInvariant();
            string arg = m.Groups[2].Value.Trim();
            arg = Regex.Split(arg, @"\s*,\s*(?=(?:OPEN|TYPE|PRESS|CLICK|FOCUS|SCROLL|DRAG|WAIT|DRAW|DONE|FAIL)\b)|\s+(?:then|and)\s+(?=(?:OPEN|TYPE|PRESS|CLICK|FOCUS|SCROLL|DRAG|WAIT|DRAW|DONE|FAIL)\b)",
                RegexOptions.IgnoreCase)[0].Trim().TrimEnd(',', ';');
            if (arg.Length >= 2 && ((arg[0] == '"' && arg[^1] == '"') || (arg[0] == '\'' && arg[^1] == '\'')))
                arg = arg[1..^1];
            if ((verb == "DONE" || verb == "FAIL") && arg.Length == 0) arg = verb == "DONE" ? "Done." : "unspecified reason";
            return (verb, arg);
        }
        return null;
    }

    static string Describe(List<UiaBridge.ElementInfo> elements)
    {
        if (elements.Count == 0) return "(no named controls exposed)";
        var sb = new StringBuilder();
        foreach (var e in elements)
        {
            sb.Append("- ").Append(e.Type).Append(" \"").Append(e.Name).Append("\"");
            if (e.Type == "Edit") sb.Append(" (text field)");
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    static UiaBridge.ElementInfo FindElement(List<UiaBridge.ElementInfo> list, string name)
    {
        string want = (name ?? "").Trim().ToLowerInvariant();
        return list.FirstOrDefault(e => e.Name.ToLowerInvariant() == want)
            ?? list.FirstOrDefault(e => e.Name.ToLowerInvariant().Contains(want));
    }

    static string Label(string verb, string arg)
    {
        string a = Clip(arg, 42);
        return verb switch
        {
            "OPEN" => "opening " + a,
            "TYPE" => "typing",
            "PRESS" => "pressing " + a,
            "CLICK" => "clicking " + a,
            "FOCUS" => "focusing " + a,
            "SCROLL" => "scrolling " + a,
            "DRAG" => "dragging",
            "WAIT" => "waiting",
            "DRAW" => "drawing on screen",
            _ => verb.ToLowerInvariant()
        };
    }

    static string Clip(string text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..(max - 1)] + "…";
}
