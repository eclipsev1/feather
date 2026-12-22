using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Lightning;

/// <summary>Bounded foreground-window UI Automation context and activation for the agent loop.</summary>
internal static class UiaBridge
{
    internal sealed class ElementInfo
    {
        public string Name = "";
        public string Type = "";
        public int X, Y, W, H;
        public bool Enabled;
        public bool? Selected; // ToggleState.On / SelectionItem.IsSelected (MIT/Apache-2.0 BlinkDive [SELECTED] tag)
        public int[] RuntimeId;
    }

    static readonly HashSet<string> HighRisk = new(StringComparer.OrdinalIgnoreCase)
    {
        "DELETE", "REMOVE", "ERASE", "SHRED", "SUBMIT", "SEND", "POST", "PUBLISH", "BUY", "PURCHASE",
        "PAY", "CHECKOUT", "TRANSFER", "CONFIRM", "APPROVE", "SAVE", "PASSWORD", "RESET", "CLEAR"
    };

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT pt);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    /// <summary>
    /// Bounds UIA COM calls (max 3 workers, 1 per PID) even when cancellation cannot interrupt a hung provider.
    /// Ported from Apache-2.0 BlinkDive NativeObservationLane.cs.
    /// </summary>
    internal sealed class NativeObservationLane(int maxWorkers = 3)
    {
        readonly object sync = new();
        readonly HashSet<uint> active = [];
        TaskCompletionSource changed = NewSignal();

        static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int ActiveCount { get { lock (sync) return active.Count; } }

        internal async Task<T> ReadAsync<T>(uint process, Func<CancellationToken, T> read, TimeSpan timeout, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(timeout);
            var readToken = budget.Token;
            try
            {
                while (true)
                {
                    readToken.ThrowIfCancellationRequested();
                    Task wake;
                    lock (sync)
                    {
                        if (active.Count < maxWorkers && active.Add(process)) break;
                        wake = changed.Task;
                    }
                    await wake.WaitAsync(readToken).ConfigureAwait(false);
                }

                // Never pass readToken to Task.Run so finally always frees the PID slot once COM returns.
                var worker = Task.Run(() =>
                {
                    try
                    {
                        readToken.ThrowIfCancellationRequested();
                        var value = read(readToken);
                        readToken.ThrowIfCancellationRequested();
                        return value;
                    }
                    finally
                    {
                        TaskCompletionSource signal;
                        lock (sync)
                        {
                            active.Remove(process);
                            signal = changed;
                            changed = NewSignal();
                        }
                        signal.TrySetResult();
                    }
                });
                _ = worker.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                var result = await worker.WaitAsync(readToken).ConfigureAwait(false);
                readToken.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && readToken.IsCancellationRequested)
            {
                throw new TimeoutException("UI Automation provider timed out.");
            }
        }
    }

    static readonly NativeObservationLane UiaLane = new(maxWorkers: 3);

    static uint ResolvePid(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return 0;
        try { GetWindowThreadProcessId(hwnd, out uint pid); return pid; }
        catch { return 0; }
    }

    static async Task<T> RunLaneAsync<T>(IntPtr hwnd, Func<CancellationToken, T> work, int timeoutMs, CancellationToken ct)
    {
        try { return await UiaLane.ReadAsync(ResolvePid(hwnd), work, TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false); }
        catch (TimeoutException) { return default; }
        catch (OperationCanceledException) { throw; }
        catch { return default; }
    }

    /// <summary>Returns false only when a different process's window (e.g. popup/toast) now covers (x,y).</summary>
    internal static bool IsPointOnWindowProcess(int x, int y, IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero) return true;
        try
        {
            IntPtr hit = WindowFromPoint(new POINT { X = x, Y = y });
            if (hit == IntPtr.Zero) return true;
            IntPtr root = GetAncestor(hit, 2); // GA_ROOT
            GetWindowThreadProcessId(root != IntPtr.Zero ? root : hit, out uint hitPid);
            GetWindowThreadProcessId(targetHwnd, out uint targetPid);
            if (hitPid == 0 || targetPid == 0) return true;
            return hitPid == targetPid;
        }
        catch { return true; }
    }

    static bool IsDesktopPointUncovered(int x, int y)
    {
        try
        {
            IntPtr h = WindowFromPoint(new POINT { X = x, Y = y });
            if (h == IntPtr.Zero) return false;
            var sb = new System.Text.StringBuilder(64);
            GetClassName(h, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls is "SysListView32" or "SHELLDLL_DefView" or "Progman" or "WorkerW") return true;
            IntPtr root = GetAncestor(h, 2); // GA_ROOT
            if (root == IntPtr.Zero) return false;
            sb.Clear();
            GetClassName(root, sb, sb.Capacity);
            string rcls = sb.ToString();
            return rcls is "Progman" or "WorkerW";
        }
        catch { return false; }
    }

    static T OnMta<T>(Func<T> work, int timeoutMs, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return default;
        T result = default;
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { failure = ex; }
        })
        { IsBackground = true, Name = "Feather.UiaBridge" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        if (!thread.Join(timeoutMs)) return default;
        return failure == null ? result : default;
    }

    internal static bool IsHighRisk(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        // Apache-2.0 BlinkDive ActionReview.cs rules: strip accelerator '&', normalize FormKC (fullwidth chars), split CamelCase.
        string visible = name.Replace("&", "");
        try { visible = visible.Normalize(System.Text.NormalizationForm.FormKC); }
        catch (ArgumentException) { return true; }
        string upper = visible.ToUpperInvariant();
        string key = System.Text.RegularExpressions.Regex.Replace(upper, @"\s+", "").TrimEnd('.', '!', '?', '…');
        if (HighRisk.Contains(key) || key.StartsWith("DELETE", StringComparison.Ordinal) || key.StartsWith("ERASE", StringComparison.Ordinal))
            return true;
        string split = System.Text.RegularExpressions.Regex.Replace(visible, @"([a-z])([A-Z])", "$1 $2");
        foreach (string word in split.ToUpperInvariant().Split(new[] { ' ', '-', '_', '.', ':', '(', ')', '/', '\\', '…', '!', '?' }, StringSplitOptions.RemoveEmptyEntries))
            if (HighRisk.Contains(word)) return true;
        return upper.Contains("SIGN IN") || upper.Contains("LOG IN") || upper.Contains("LOGIN");
    }

    /// <summary>
    /// Switching to a browser tab whose page title happens to say "Sign In", "Send", or "Save"
    /// never submits a form or deletes anything (tab Close X buttons are ControlType.Button, not TabItem).
    /// </summary>
    internal static bool IsHighRiskControl(string name, string controlType)
    {
        if (controlType is "TabItem" or "Tab") return false;
        return IsHighRisk(name);
    }

    internal static async Task<List<ElementInfo>> ListAsync(IntPtr foreground, int max = 40, string goalHint = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return await RunLaneAsync(foreground, _ => ListCore(foreground, max, goalHint), 320, ct).ConfigureAwait(false)
            ?? new List<ElementInfo>();
    }

    internal static async Task<List<ElementInfo>> ListAsync(IntPtr foreground, int max, CancellationToken ct)
        => await ListAsync(foreground, max, null, ct).ConfigureAwait(false);

    static readonly HashSet<string> GoalStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "this", "that", "and", "for", "with", "into", "from", "your", "please", "can", "you", "could",
        "click", "press", "tap", "button", "icon", "open", "just", "here", "there", "now", "one", "my", "to", "in", "on", "of"
    };

    static string[] ExtractGoalTokens(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return Array.Empty<string>();
        var list = new List<string>(8);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(goal.ToLowerInvariant(), @"[a-z0-9]{2,}"))
        {
            string tok = m.Value;
            if (!GoalStopWords.Contains(tok) && !list.Contains(tok)) list.Add(tok);
            if (list.Count >= 10) break;
        }
        return list.ToArray();
    }

    static List<ElementInfo> ListCore(IntPtr foreground, int max, string goalHint)
    {
        var list = new List<ElementInfo>();
        if (foreground == IntPtr.Zero) return list;
        AutomationElement root = AutomationElement.FromHandle(foreground);
        if (root == null) return list;
        var typeCond = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
        var filter = new AndCondition(
            typeCond,
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true));
        // Fetch all properties in ONE cross-process COM snapshot instead of ~6 RPCs per element.
        var cacheReq = new CacheRequest
        {
            TreeScope = TreeScope.Element,
            AutomationElementMode = AutomationElementMode.Full
        };
        cacheReq.Add(AutomationElement.ControlTypeProperty);
        cacheReq.Add(AutomationElement.IsOffscreenProperty);
        cacheReq.Add(AutomationElement.IsEnabledProperty);
        cacheReq.Add(AutomationElement.IsPasswordProperty);
        cacheReq.Add(AutomationElement.NameProperty);
        cacheReq.Add(AutomationElement.BoundingRectangleProperty);
        AutomationElementCollection all;
        using (cacheReq.Activate())
        {
            try { all = root.FindAll(TreeScope.Descendants, filter); }
            catch { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
        }
        int count = Math.Min(all.Count, 650);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vs = Actions.VirtualScreen;
        Actions.WindowRect(foreground, out var wr);
        int chromeBottomY = wr.Bottom > wr.Top + 200 ? wr.Top + 135 : vs.Top + 135;
        string[] goalTokens = ExtractGoalTokens(goalHint);
        bool wantsCopy = !string.IsNullOrWhiteSpace(goalHint) && goalHint.Contains("copy", StringComparison.OrdinalIgnoreCase);
        var scored = new List<(AutomationElement el, ElementInfo info, int score)>(Math.Min(count, 200));
        for (int i = 0; i < count; i++)
        {
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                var cur = e.Cached;
                var type = cur.ControlType;
                if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) continue;
                string name = (cur.Name ?? "").ReplaceLineEndings(" ").Trim();
                if (name.Length == 0 && type == ControlType.Edit) name = "text field";
                if (name.Length == 0) continue;
                if (name.Length > 52) name = name[..51] + "…";
                System.Windows.Rect r = cur.BoundingRectangle;
                if (double.IsInfinity(r.Width) || double.IsNaN(r.Width) || double.IsInfinity(r.Height) || double.IsNaN(r.Height) || r.Width < 6 || r.Height < 6) continue;
                int rx = (int)Math.Round(r.X), ry = (int)Math.Round(r.Y), rw = (int)Math.Round(r.Width), rh = (int)Math.Round(r.Height);
                int cx = rx + rw / 2, cy = ry + rh / 2;
                if (cx < vs.Left || cy < vs.Top || cx > vs.Right || cy > vs.Bottom) continue;
                string typeName = type.ProgrammaticName.Replace("ControlType.", "");
                if (!seen.Add($"{typeName}|{name}|{cx / 12}|{cy / 12}")) continue;
                int[] rid = null;
                var info = new ElementInfo
                {
                    Name = name,
                    Type = typeName,
                    X = rx, Y = ry, W = rw, H = rh,
                    Enabled = true,
                    RuntimeId = rid
                };
                int score = type == ControlType.Edit || type == ControlType.ComboBox ? 45
                    : type == ControlType.Button || type == ControlType.MenuItem ? 35
                    : type == ControlType.Hyperlink || type == ControlType.CheckBox || type == ControlType.RadioButton ? 28
                    : type == ControlType.TabItem ? 14 : 18;
                // Prioritize in-page content controls over browser tabs / window chrome (top ~135px).
                if (cy >= chromeBottomY) score += 32;
                string lowName = name.ToLowerInvariant();
                if (wantsCopy && lowName.Contains("copy", StringComparison.Ordinal)) score += 160;
                int tokenHits = 0;
                foreach (string tok in goalTokens)
                {
                    if (lowName.Contains(tok, StringComparison.Ordinal))
                    {
                        tokenHits++;
                        if (tokenHits >= 3) break;
                    }
                }
                if (tokenHits > 0) score += 80 + tokenHits * 50;
                if (lowName is "minimize" or "maximize" or "restore" or "close" or "back" or "forward" or "reload")
                    score -= 18;
                scored.Add((e, info, score));
            }
            catch { }
        }
        scored.Sort((a, b) =>
        {
            int c = b.score.CompareTo(a.score);
            if (c != 0) return c;
            c = a.info.Y.CompareTo(b.info.Y);
            return c != 0 ? c : a.info.X.CompareTo(b.info.X);
        });
        int take = Math.Min(max, scored.Count);
        for (int i = 0; i < take; i++)
        {
            var item = scored[i];
            try { item.info.RuntimeId = item.el.GetRuntimeId(); } catch { }
            // Read Toggle/Selection state only on shortlisted candidates (<= 40 RPCs) so the planner sees [SELECTED].
            if (item.info.Type is "CheckBox" or "RadioButton" or "TabItem" or "ListItem" or "Button")
            {
                try
                {
                    if (item.el.TryGetCurrentPattern(TogglePattern.Pattern, out var tpObj) && tpObj is TogglePattern tp)
                        item.info.Selected = tp.Current.ToggleState == ToggleState.On;
                    else if (item.el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var spObj) && spObj is SelectionItemPattern sp)
                        item.info.Selected = sp.Current.IsSelected;
                }
                catch { }
            }
            list.Add(item.info);
        }
        // Re-order selected shortlist top-to-bottom so [1]..[N] tags read cleanly down the screen.
        list.Sort((a, b) => { int c = a.Y.CompareTo(b.Y); return c != 0 ? c : a.X.CompareTo(b.X); });
        return list;
    }

    internal static async Task<bool> TryInvokeElementAsync(IntPtr foreground, ElementInfo el, CancellationToken ct = default)
    {
        if (el?.RuntimeId == null || el.RuntimeId.Length == 0 || IsHighRisk(el.Name)) return false;
        ct.ThrowIfCancellationRequested();
        return await RunLaneAsync(foreground, _ => InvokeElementCore(foreground, el.RuntimeId), 240, ct).ConfigureAwait(false);
    }

    static bool InvokeElementCore(IntPtr foreground, int[] runtimeId)
    {
        if (GetForegroundWindow() != foreground) return false;
        var el = FindByRuntimeId(foreground, runtimeId);
        if (el == null) return false;
        try
        {
            if (el.Current.IsOffscreen || !el.Current.IsEnabled || el.Current.IsPassword || IsHighRisk(el.Current.Name ?? ""))
                return false;
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object inv)) { ((InvokePattern)inv).Invoke(); return true; }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object tog)) { ((TogglePattern)tog).Toggle(); return true; }
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object sel)) { ((SelectionItemPattern)sel).Select(); return true; }
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object exp))
            {
                var p = (ExpandCollapsePattern)exp;
                if (p.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) p.Expand();
                else p.Collapse();
                return true;
            }
        }
        catch { }
        return false;
    }

    internal static async Task<bool> TrySetElementValueAsync(IntPtr foreground, ElementInfo el, string text, CancellationToken ct = default)
    {
        if (el?.RuntimeId == null || el.RuntimeId.Length == 0 || text == null) return false;
        ct.ThrowIfCancellationRequested();
        return await RunLaneAsync(foreground, _ => SetValueCore(foreground, el.RuntimeId, text), 240, ct).ConfigureAwait(false);
    }

    static bool SetValueCore(IntPtr foreground, int[] runtimeId, string text)
    {
        if (GetForegroundWindow() != foreground) return false;
        var el = FindByRuntimeId(foreground, runtimeId);
        if (el == null) return false;
        try
        {
            if (el.Current.IsOffscreen || !el.Current.IsEnabled || el.Current.IsPassword) return false;
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object valPat))
            {
                var vp = (ValuePattern)valPat;
                if (vp.Current.IsReadOnly) return false;
                try { el.SetFocus(); } catch { }
                vp.SetValue(text);
                return true;
            }
        }
        catch { }
        return false;
    }

    static AutomationElement FindByRuntimeId(IntPtr foreground, int[] runtimeId)
    {
        try
        {
            var root = AutomationElement.FromHandle(foreground);
            if (root == null) return null;
            return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.RuntimeIdProperty, runtimeId));
        }
        catch { return null; }
    }

    internal static async Task<bool> ClickByNameAsync(IntPtr foreground, string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) || IsHighRisk(name)) return false;
        ct.ThrowIfCancellationRequested();
        return await RunLaneAsync(foreground, rct => ClickCore(foreground, name.Trim(), rct), 320, ct).ConfigureAwait(false);
    }

    static bool ClickCore(IntPtr foreground, string target, CancellationToken ct)
    {
        if (GetForegroundWindow() != foreground) return false;
        AutomationElement root = AutomationElement.FromHandle(foreground);
        if (root == null) return false;
        var typeCond = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox));
        var filter = new AndCondition(
            typeCond,
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true));
        var cacheReq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        cacheReq.Add(AutomationElement.ControlTypeProperty);
        cacheReq.Add(AutomationElement.IsOffscreenProperty);
        cacheReq.Add(AutomationElement.IsEnabledProperty);
        cacheReq.Add(AutomationElement.IsPasswordProperty);
        cacheReq.Add(AutomationElement.NameProperty);
        cacheReq.Add(AutomationElement.BoundingRectangleProperty);
        AutomationElementCollection all;
        using (cacheReq.Activate())
        {
            try { all = root.FindAll(TreeScope.Descendants, filter); }
            catch { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
        }
        int count = Math.Min(all.Count, 400);
        AutomationElement best = null;
        string normalized = Normalize(target);
        int bestScore = 0;
        for (int i = 0; i < count; i++)
        {
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                var cur = e.Cached;
                if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) continue;
                string label = Normalize(cur.Name ?? "");
                if (label.Length == 0) continue;
                int score = MatchLabelScore(label, normalized);
                if (score == 0) continue;
                var type = cur.ControlType;
                System.Windows.Rect r = cur.BoundingRectangle;
                if (double.IsNaN(r.Width) || r.Width < 2 || r.Height < 2) continue;
                if (type == ControlType.Button) score += 10;
                // Avoid matching a browser tab title (e.g. "Game - Play Online") when clicking an in-page button like "PLAY".
                else if (type == ControlType.TabItem && !normalized.Contains("tab", StringComparison.Ordinal)) score -= 25;
                if (score > bestScore) { bestScore = score; best = e; }
            }
            catch { }
        }
        if (best == null || bestScore < 55) return false;
        string bestName = best.Current.Name ?? "";
        if (IsHighRisk(bestName)) return false;
        Program.Log($"UiaBridge click '{bestName}' for target='{target}' score={bestScore}");
        // Skip silent no-op InvokePattern on Electron/Chromium web views; physical click fires React/DOM handlers reliably.
        if (!Actions.IsElectronOrBrowser(foreground))
        {
            try
            {
                if (best.TryGetCurrentPattern(InvokePattern.Pattern, out object pattern))
                {
                    ((InvokePattern)pattern).Invoke();
                    return true;
                }
            }
            catch { }
        }
        try
        {
            System.Windows.Rect r = best.Current.BoundingRectangle;
            int cx = (int)Math.Round(r.X + r.Width / 2), cy = (int)Math.Round(r.Y + r.Height / 2);
            if (cx < 0 || cy < 0 || cx > Actions.VirtualScreen.Right || cy > Actions.VirtualScreen.Bottom) return false;
            if (GetForegroundWindow() != foreground) return false;
            Actions.GlideTo(cx, cy, 90, ct);
            Actions.ClickAt(cx, cy, false, 0, ct);
            return true;
        }
        catch { return false; }
    }

    internal static async Task<bool> FocusByNameAsync(IntPtr foreground, string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        ct.ThrowIfCancellationRequested();
        return await RunLaneAsync(foreground, rct => FocusCore(foreground, name.Trim(), rct), 320, ct).ConfigureAwait(false);
    }

    static bool FocusCore(IntPtr foreground, string target, CancellationToken ct)
    {
        if (GetForegroundWindow() != foreground) return false;
        AutomationElement root = AutomationElement.FromHandle(foreground);
        if (root == null) return false;
        var inputCond = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
        var filter = new AndCondition(
            inputCond,
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true));
        var cacheReq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        cacheReq.Add(AutomationElement.ControlTypeProperty);
        cacheReq.Add(AutomationElement.IsOffscreenProperty);
        cacheReq.Add(AutomationElement.IsEnabledProperty);
        cacheReq.Add(AutomationElement.IsPasswordProperty);
        cacheReq.Add(AutomationElement.NameProperty);
        cacheReq.Add(AutomationElement.AutomationIdProperty);
        cacheReq.Add(AutomationElement.BoundingRectangleProperty);
        AutomationElementCollection all;
        using (cacheReq.Activate())
        {
            try { all = root.FindAll(TreeScope.Descendants, filter); }
            catch { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
        }
        int count = Math.Min(all.Count, 300);
        string normalized = Normalize(target);
        for (int i = 0; i < count; i++)
        {
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                var cur = e.Cached;
                if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) continue;
                string label = Normalize((cur.Name ?? "") + " " + (cur.AutomationId ?? ""));
                bool match = label == normalized || label.Contains(normalized) || normalized.Contains(label) || normalized == "text field" || normalized == "text";
                if (!match) continue;
                try { e.SetFocus(); } catch { }
                System.Windows.Rect r = cur.BoundingRectangle;
                if (!double.IsNaN(r.Width) && r.Width > 2 && r.Height > 2)
                {
                    if (GetForegroundWindow() != foreground) return false;
                    Actions.ClickAt((int)Math.Round(r.X + r.Width / 2), (int)Math.Round(r.Y + r.Height / 2), false, 0, ct);
                }
                return true;
            }
            catch { }
        }
        return false;
    }

    internal static async Task<string> TitleAsync(IntPtr foreground, CancellationToken ct = default)
    {
        return await RunLaneAsync(foreground, _ =>
        {
            try
            {
                AutomationElement root = AutomationElement.FromHandle(foreground);
                return root?.Current.Name ?? "";
            }
            catch { return ""; }
        }, 150, ct).ConfigureAwait(false) ?? "";
    }

    internal static bool TryFindElementInList(List<ElementInfo> items, string target, out ElementInfo hit)
    {
        hit = null;
        if (items == null || items.Count == 0 || string.IsNullOrWhiteSpace(target)) return false;
        string normalized = Normalize(target);
        if (normalized.Length == 0) return false;
        string editNormalized = Normalize(System.Text.RegularExpressions.Regex.Replace(
            target, @"\b(?:input|box|field|bar|text\s*box)\b", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        int bestScore = 0;
        foreach (var el in items)
        {
            bool isInput = el.Type is "Edit" or "ComboBox";
            string query = isInput && editNormalized.Length > 0 ? editNormalized : normalized;
            int score = MatchLabelScore(Normalize(el.Name), query);
            if (score == 0) continue;
            if (el.Type == "Button") score += 10;
            else if (el.Type == "TabItem" && !normalized.Contains("tab", StringComparison.Ordinal)) score -= 25;
            if (isInput && (normalized.Contains("input") || normalized.Contains("box") || normalized.Contains("field") || normalized.Contains("search")))
                score += 12;
            if (score > bestScore) { bestScore = score; hit = el; }
        }
        return hit != null && bestScore >= 60;
    }

    internal static int MatchShellLabelScore(string rawShellName, string normalized)
    {
        if (string.IsNullOrWhiteSpace(rawShellName) || string.IsNullOrWhiteSpace(normalized)) return 0;
        string cleaned = System.Text.RegularExpressions.Regex.Replace(
            rawShellName.Trim(),
            @"\s*(?:-\s*\d+\s+running\s+windows?(?:\s+pinned)?|\bpinned\b)\s*$",
            "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        string normClean = Normalize(cleaned);
        if (normClean.Length == 0) return 0;
        if (normClean == normalized) return 100;
        string[] rawWant = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] want = rawWant.Where(w => w is not ("app" or "window" or "browser")).ToArray();
        if (want.Length == 0) want = rawWant;
        string[] have = normClean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (want.Length == 0 || have.Length == 0) return 0;
        if (string.Join(' ', want) == normClean) return 100;
        // Reject taskbar buttons with 2+ unrelated extra words (e.g. "Antigravity Quota Watcher" when user said "Antigravity").
        if (want.All(w => have.Any(h => h == w)) && have.Length - want.Length <= 1)
            return 88 - (have.Length - want.Length) * 8;
        return 0;
    }

    static readonly HashSet<string> UnrequestedActionVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "install", "uninstall", "download", "setup", "update", "reset", "restart",
        "remove", "bookmark", "share", "extension", "store"
    };

    internal static int MatchLabelScore(string label, string normalized)
    {
        if (label.Length == 0 || normalized.Length == 0) return 0;
        if (label == normalized) return 100;
        string[] wantTokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] labelTokens = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (wantTokens.Length == 0 || labelTokens.Length == 0) return 0;
        // Never let a generic target ("2048 board", "spotify") click an unrequested Install/Download/Uninstall/Reset button.
        foreach (string lt in labelTokens)
            if (UnrequestedActionVerbs.Contains(lt) && !wantTokens.Contains(lt, StringComparer.OrdinalIgnoreCase))
                return 0;
        // Require whole-word boundary (prevents "guess" matching "Leaderboard for OpenGuessr" or "play" matching a long page title).
        bool wholePhrase = System.Text.RegularExpressions.Regex.IsMatch(
            label, @"(?:^|\s)" + System.Text.RegularExpressions.Regex.Escape(normalized) + @"(?:\s|$)");
        if (wholePhrase)
            return labelTokens.Length <= wantTokens.Length + 3 ? 68 : 48;
        if (label.Length >= 4 && normalized.Contains(label) && label.Length * 2 >= normalized.Length &&
            System.Text.RegularExpressions.Regex.IsMatch(normalized, @"(?:^|\s)" + System.Text.RegularExpressions.Regex.Escape(label) + @"(?:\s|$)"))
            return 65;
        int matched = 0, significant = 0;
        bool fuzzyUsed = false;
        foreach (string w in wantTokens)
        {
            if (w is "on" or "the" or "my" or "button" or "icon" or "app" or "window" or "browser") continue;
            significant++;
            foreach (string l in labelTokens)
            {
                // Never let tiny stop-words like "no" ("No internet access") match "notepad"!
                if (l == w || (w.Length >= 4 && l.Length >= 4 && (l.StartsWith(w) || w.StartsWith(l))))
                {
                    matched++;
                    break;
                }
                // Match homophone / 1-char ASR slips (e.g. "zinc" <-> "zink") on exact UIA items.
                if (w.Length >= 4 && l.Length >= 4 && Math.Abs(w.Length - l.Length) <= (w.Length >= 6 ? 1 : 0) &&
                    FuzzyCommands.Distance(w, l) == 1)
                {
                    matched++;
                    fuzzyUsed = true;
                    break;
                }
            }
        }
        if (significant == 0 || matched == 0) return 0;
        if (matched == significant) return fuzzyUsed ? 60 : 55;
        return matched * 2 >= significant ? 35 : 0;
    }

    internal static (string Name, int X, int Y, bool IsDesktop)? FindShellTarget(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || IsHighRisk(name)) return null;
        return OnMta(() => FindShellCore(name.Trim()), 420, CancellationToken.None);
    }

    internal static async Task<bool> ClickShellTargetAsync(string name, CancellationToken ct = default)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.OpenTargetOverride != null ||
            string.IsNullOrWhiteSpace(name) || IsHighRisk(name)) return false;
        ct.ThrowIfCancellationRequested();
        var hit = await RunLaneAsync(IntPtr.Zero, _ => FindShellCore(name.Trim()), 420, ct).ConfigureAwait(false);
        if (hit == null) return false;
        ct.ThrowIfCancellationRequested();
        Program.Log($"UiaBridge shell click '{hit.Value.Name}' at ({hit.Value.X},{hit.Value.Y}) desktop={hit.Value.IsDesktop}");
        FeatherCursor.Pulse("Clicking " + name.Trim(), 1100);
        Actions.GlideTo(hit.Value.X, hit.Value.Y, 130, ct);
        Actions.ClickAt(hit.Value.X, hit.Value.Y, false, hit.Value.IsDesktop ? 2 : 1, ct);
        return true;
    }

    static (string Name, int X, int Y, bool IsDesktop)? FindShellCore(string target)
    {
        string normalized = Normalize(target);
        if (normalized.Length == 0) return null;

        // 1. Always search the Taskbar FIRST and return immediately if found.
        // Never let a covered Desktop shortcut (e.g. 'Brave' at top-left) outscore a visible Taskbar button!
        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar != IntPtr.Zero)
        {
            var tbHit = FindInRoot(taskbar, normalized, isDesktop: false);
            if (tbHit != null) return tbHit;
        }

        // 2. Only scan Desktop icons (Progman + WorkerW SHELLDLL_DefView) if nothing matched on the Taskbar.
        var desktopRoots = new List<IntPtr>();
        IntPtr progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            IntPtr defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero) desktopRoots.Add(defView);
        }
        EnumWindows((h, _) =>
        {
            IntPtr defView = FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero && !desktopRoots.Contains(defView)) desktopRoots.Add(defView);
            return true;
        }, IntPtr.Zero);

        (string Name, int X, int Y, bool IsDesktop)? bestDesktop = null;
        foreach (IntPtr root in desktopRoots)
        {
            var hit = FindInRoot(root, normalized, isDesktop: true);
            if (hit != null) { bestDesktop = hit; break; }
        }
        return bestDesktop;
    }

    static (string Name, int X, int Y, bool IsDesktop)? FindInRoot(IntPtr handle, string normalized, bool isDesktop)
    {
        AutomationElement root;
        try { root = AutomationElement.FromHandle(handle); } catch { return null; }
        if (root == null) return null;
        AutomationElementCollection all;
        try { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); } catch { return null; }

        string bestName = null;
        int bestX = 0, bestY = 0, bestScore = 0;
        int count = Math.Min(all.Count, 300);
        for (int i = 0; i < count; i++)
        {
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                if (e.Current.IsOffscreen || !e.Current.IsEnabled || e.Current.IsPassword) continue;
                var type = e.Current.ControlType;
                if (type != ControlType.Button && type != ControlType.ListItem && type != ControlType.MenuItem && type != ControlType.Hyperlink)
                    continue;
                string rawName = (e.Current.Name ?? "").Trim();
                int score = isDesktop
                    ? MatchLabelScore(Normalize(rawName), normalized)
                    : MatchShellLabelScore(rawName, normalized);
                if (score == 0) continue;
                System.Windows.Rect r = e.Current.BoundingRectangle;
                if (double.IsNaN(r.Width) || double.IsInfinity(r.Width) || r.Width < 4 || r.Height < 4) continue;
                int cx = (int)Math.Round(r.X + r.Width / 2), cy = (int)Math.Round(r.Y + r.Height / 2);
                if (cx < 0 || cy < 0 || cx > Actions.VirtualScreen.Right || cy > Actions.VirtualScreen.Bottom) continue;
                if (isDesktop && !IsDesktopPointUncovered(cx, cy)) continue;
                if (!isDesktop && type == ControlType.Button) score += 12;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestName = rawName;
                    bestX = cx;
                    bestY = cy;
                }
            }
            catch { }
        }
        if (bestName == null || bestScore < 50 || IsHighRisk(bestName)) return null;
        return (bestName, bestX, bestY, isDesktop);
    }

    static readonly object TabTermsGate = new();
    static long tabTermsTick;
    static IntPtr tabTermsHwnd;
    static string tabTermsCache = "";

    internal static string GetOpenBrowserTabTerms()
    {
        try
        {
            if (Actions.ForegroundWindowOverride != null) return "";
            IntPtr fg = Actions.ForegroundWindow();
            if (fg == IntPtr.Zero || !Actions.IsBrowserWindow(fg)) return "";
            long now = Environment.TickCount64;
            lock (TabTermsGate)
            {
                if (fg == tabTermsHwnd && now - tabTermsTick < 3000) return tabTermsCache;
            }
            var root = AutomationElement.FromHandle(fg);
            if (root == null) return "";
            var cacheReq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.None };
            cacheReq.Add(AutomationElement.NameProperty);
            AutomationElementCollection tabs;
            using (cacheReq.Activate())
            {
                tabs = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var terms = new List<string>(8);
            int totalLen = 0;
            int lim = Math.Min(tabs.Count, 14);
            for (int i = 0; i < lim && terms.Count < 8; i++)
            {
                string raw = "";
                try { raw = (tabs[i].Cached.Name ?? "").Trim(); } catch { continue; }
                if (raw.Length < 2) continue;
                int sep = raw.IndexOf(" - ", StringComparison.Ordinal);
                if (sep < 0) sep = raw.IndexOf(" | ", StringComparison.Ordinal);
                if (sep >= 2) raw = raw[..sep].Trim();
                // Trim browser suffix noise like " - Audio playing" or long dynamic page titles.
                if (raw.Length > 28)
                {
                    var words = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    raw = string.Join(' ', words.Take(3));
                }
                if (raw.Length < 2 || raw.Equals("New Tab", StringComparison.OrdinalIgnoreCase) || !seen.Add(raw)) continue;
                if (totalLen + raw.Length + 2 > 120) break;
                terms.Add(raw);
                totalLen += raw.Length + 2;
            }
            string joined = string.Join(", ", terms);
            lock (TabTermsGate) { tabTermsHwnd = fg; tabTermsTick = now; tabTermsCache = joined; }
            return joined;
        }
        catch { return ""; }
    }

    static string StripTabStatusSuffix(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return "";
        string s = rawTitle.Trim();
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+-\s+(?:Memory usage|Inactive|Discarded|Sleeping|Audio playing|Muted|High memory usage)\b.*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+-\s+(?:Brave|Google Chrome|Microsoft Edge|Mozilla Firefox|Arc|Vivaldi|Opera|Helium)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return s.Trim();
    }

    internal static int ScoreTabTitleMatch(string tabTitle, string query)
    {
        string cleanedRaw = StripTabStatusSuffix(tabTitle);
        string tNorm = Normalize(cleanedRaw);
        string qNorm = System.Text.RegularExpressions.Regex.Replace(Normalize(query), @"\b(?:the|my|a|an|this|that|tab|page|video|stream)\b", " ").Trim();
        qNorm = System.Text.RegularExpressions.Regex.Replace(qNorm, @"\s+", " ");
        if (tNorm.Length == 0 || qNorm.Length == 0) return 0;

        string rawLow = cleanedRaw.ToLowerInvariant();
        bool exactSiteSuffix = rawLow == qNorm ||
            rawLow.EndsWith(" - " + qNorm, StringComparison.Ordinal) ||
            rawLow.EndsWith(" / " + qNorm, StringComparison.Ordinal) ||
            rawLow.EndsWith(" | " + qNorm, StringComparison.Ordinal);
        if (qNorm.Length == 1)
            return exactSiteSuffix ? 125 : 0;
        if (exactSiteSuffix)
            return 130;

        string tCompact = tNorm.Replace(" ", "");
        string qCompact = qNorm.Replace(" ", "");
        if (tCompact.Contains(qCompact, StringComparison.Ordinal))
            return tCompact.StartsWith(qCompact, StringComparison.Ordinal) ? 120 : 100;

        var qToks = qNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2).ToArray();
        var tToks = tNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (qToks.Length == 0 || tToks.Length == 0) return 0;

        int exactTokHits = 0;
        foreach (string qt in qToks)
        {
            if (tToks.Any(tt => tt.Equals(qt, StringComparison.Ordinal) || (qt.Length >= 4 && tt.StartsWith(qt, StringComparison.Ordinal))))
                exactTokHits++;
        }
        if (exactTokHits == qToks.Length) return 90;

        // Generic phonetic match against tab title words / joined title head (zero site hardcoding).
        string qSkel = Actions.PhoneticSkeleton(qCompact);
        int best = exactTokHits * 2 >= qToks.Length && exactTokHits > 0 ? 55 : 0;
        if (qSkel.Length >= 3)
        {
            for (int i = 0; i < tToks.Length; i++)
            {
                string one = Actions.PhoneticSkeleton(tToks[i]);
                int sc = ScoreSkeletonPair(qSkel, one);
                if (sc > best) best = sc;
                if (i + 1 < tToks.Length)
                {
                    string two = Actions.PhoneticSkeleton(tToks[i] + tToks[i + 1]);
                    int sc2 = ScoreSkeletonPair(qSkel, two);
                    if (sc2 > best) best = sc2;
                }
            }
        }
        return best;
    }

    static int ScoreSkeletonPair(string qSkel, string cSkel)
    {
        if (qSkel.Length < 3 || cSkel.Length < 3 || qSkel[0] != cSkel[0]) return 0;
        if (qSkel == cSkel) return 85;
        int d = EditDist(qSkel, cSkel);
        int maxLen = Math.Max(qSkel.Length, cSkel.Length);
        if (d == 1 && maxLen >= 4) return 75;
        if (d == 2 && maxLen >= 6) return 65;
        return 0;
    }

    static int EditDist(string a, string b)
    {
        var dp = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) dp[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            int prev = dp[0];
            dp[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cur = dp[j];
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                dp[j] = Math.Min(Math.Min(dp[j] + 1, dp[j - 1] + 1), prev + cost);
                prev = cur;
            }
        }
        return dp[b.Length];
    }

    static AutomationElement FindBestBrowserTab(AutomationElement root, string query, int minScore, out string bestName, out int bestScore)
    {
        bestName = "";
        bestScore = 0;
        AutomationElementCollection tabs = null;
        try
        {
            var strip = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tab));
            if (strip != null)
                tabs = strip.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
        }
        catch { }
        if (tabs == null || tabs.Count == 0)
            tabs = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
        AutomationElement bestTab = null;
        int secondScore = 0;
        for (int i = 0; i < Math.Min(tabs.Count, 40); i++)
        {
            var tab = tabs[i];
            string raw = "";
            try { raw = (tab.Current.Name ?? "").Trim(); } catch { continue; }
            int sc = ScoreTabTitleMatch(raw, query);
            if (sc <= 0) continue;
            if (sc > bestScore) { secondScore = bestScore; bestScore = sc; bestTab = tab; bestName = raw; }
            else if (sc > secondScore) secondScore = sc;
        }
        if (bestTab == null || bestScore < minScore || (bestScore < 100 && bestScore - secondScore < 10))
            return null;
        return bestTab;
    }

    internal static bool FocusAnyBrowserTabByName(string query, IntPtr preferredFg, out string focusedTitle)
    {
        focusedTitle = "";
        if (string.IsNullOrWhiteSpace(query)) return false;
        if (preferredFg != IntPtr.Zero && Actions.IsBrowserWindow(preferredFg) &&
            FocusBrowserTabByName(query, preferredFg, out focusedTitle))
            return true;
        foreach (IntPtr h in Actions.EnumVisibleBrowserWindows())
        {
            if (h == preferredFg) continue;
            if (FocusBrowserTabByName(query, h, out focusedTitle))
                return true;
        }
        return false;
    }

    internal static bool FocusBrowserTabByName(string query, IntPtr hwnd, out string focusedTitle)
    {
        focusedTitle = "";
        if (hwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(query) || !Actions.IsBrowserWindow(hwnd)) return false;
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return false;
            // Require >= 100 for open/focus tab switching so random weak matches never steal focus.
            var bestTab = FindBestBrowserTab(root, query, 100, out string bestName, out _);
            if (bestTab == null) return false;

            Actions.ForceForegroundWindow(hwnd);
            if (bestTab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object spObj))
            {
                ((SelectionItemPattern)spObj).Select();
                focusedTitle = bestName;
                return true;
            }
            if (bestTab.TryGetCurrentPattern(InvokePattern.Pattern, out object ipObj))
            {
                ((InvokePattern)ipObj).Invoke();
                focusedTitle = bestName;
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    internal static bool CloseAnyBrowserTabByName(string query, IntPtr preferredFg, out string closedTitle)
    {
        closedTitle = "";
        if (string.IsNullOrWhiteSpace(query)) return false;
        if (preferredFg != IntPtr.Zero && Actions.IsBrowserWindow(preferredFg) &&
            CloseBrowserTabByName(query, preferredFg, out closedTitle))
            return true;
        foreach (IntPtr h in Actions.EnumVisibleBrowserWindows())
        {
            if (h == preferredFg) continue;
            if (CloseBrowserTabByName(query, h, out closedTitle))
                return true;
        }
        return false;
    }

    internal static bool CloseBrowserTabByName(string query, IntPtr hwnd, out string closedTitle)
    {
        closedTitle = "";
        if (hwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(query) || !Actions.IsBrowserWindow(hwnd)) return false;
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return false;
            var bestTab = FindBestBrowserTab(root, query, 60, out string bestName, out _);
            if (bestTab == null) return false;

            // Prefer the tab's own Close button so background tabs close without disturbing the active tab.
            try
            {
                var btns = bestTab.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                for (int i = 0; i < btns.Count; i++)
                {
                    string bn = "";
                    try { bn = (btns[i].Current.Name ?? "").Trim(); } catch { continue; }
                    if (bn.StartsWith("Close", StringComparison.OrdinalIgnoreCase) &&
                        btns[i].TryGetCurrentPattern(InvokePattern.Pattern, out object ipObj))
                    {
                        ((InvokePattern)ipObj).Invoke();
                        closedTitle = bestName;
                        return true;
                    }
                }
            }
            catch { }

            // Fallback: select the matching tab, then close it via ctrl+w.
            if (bestTab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object spObj))
            {
                ((SelectionItemPattern)spObj).Select();
                Thread.Sleep(60);
                Actions.PressKey("ctrl+w");
                closedTitle = bestName;
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    static string Normalize(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var chars = new List<char>(s.Length);
        bool space = false;
        foreach (char c in s.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c)) { chars.Add(c); space = false; }
            else if (!space && chars.Count > 0) { chars.Add(' '); space = true; }
        }
        return new string(chars.ToArray()).Trim();
    }
}
