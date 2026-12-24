using System.Buffers;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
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
        public string Value = "";
        public bool IsPassword;
        public bool Focused;
    }

    static readonly HashSet<string> HighRisk = new(StringComparer.OrdinalIgnoreCase)
    {
        "DELETE", "REMOVE", "ERASE", "SHRED", "SUBMIT", "SEND", "POST", "PUBLISH", "BUY", "PURCHASE",
        "PAY", "PAYMENT", "PAYMENTS", "CHECKOUT", "TRANSFER", "CONFIRM", "APPROVE", "SAVE", "PASSWORD", "RESET", "CLEAR",
        "BOOK", "BOOKING", "RESERVE", "RESERVATION", "CHARGE", "AUTHORIZE", "SUBSCRIBE", "DONATE", "DEPOSIT", "BILLING", "RENEW"
    };

    static readonly string[] MoneyBookingPhrases =
    {
        "PLACE ORDER", "COMPLETE ORDER", "CONFIRM ORDER", "CHECK OUT",
        "MAKE PAYMENT", "SCHEDULE PAYMENT", "PROCEED TO PAYMENT", "PROCEED TO CHECKOUT",
        "COMPLETE PURCHASE", "CONFIRM PURCHASE", "PAY NOW", "SEND MONEY",
        "BOOK NOW", "BOOK FLIGHT", "BOOK HOTEL", "BOOK THIS", "CONFIRM BOOKING",
        "FINISH BOOKING", "REQUEST TO BOOK", "COMPLETE BOOKING", "RESERVE NOW",
        "COMPLETE RESERVATION", "ADD CARD", "CREDIT CARD", "DEBIT CARD", "CARD NUMBER",
        "ZAHLUNG BESTÄTIGEN", "ÜBERWEISUNG", "EFFECTUER LE VIREMENT", "CONFIRMER LE PAIEMENT",
        "FAZER PIX", "PAGAR AHORA", "CONFIRMAR COMPRA", "CONFERMA PAGAMENTO"
    };

    static readonly HashSet<string> MoneyBookingWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "BUY", "PURCHASE", "PAY", "PAYMENT", "PAYMENTS", "CHECKOUT", "TRANSFER",
        "BOOK", "BOOKING", "RESERVE", "RESERVATION", "CHARGE", "AUTHORIZE",
        "SUBSCRIBE", "DONATE", "DEPOSIT", "BILLING", "RENEW"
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
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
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

    // Short-TTL resolved-control cache: only pure data (RuntimeId/bounds/name/type) is kept, never a UIA element.
    // Keyed by hwnd + window title + target so a tab switch, navigation or window reuse invalidates immediately.
    sealed class CachedControl
    {
        internal long Tick;
        internal string Title;
        internal string Target;
        internal int[] RuntimeId;
        internal string Name;
        internal string Type;
        internal Rectangle Bounds;
    }
    static readonly object ControlCacheGate = new();
    static readonly Dictionary<IntPtr, CachedControl> ControlCache = new();
    const long ControlCacheTtlMs = 350;

    static string ControlCacheTitle(IntPtr hwnd)
    {
        try { return Actions.WindowTitle(hwnd) ?? ""; } catch { return ""; }
    }

    static CachedControl GetCachedControl(IntPtr hwnd, string target)
    {
        string title = ControlCacheTitle(hwnd);
        long now = Environment.TickCount64;
        lock (ControlCacheGate)
        {
            if (!ControlCache.TryGetValue(hwnd, out var c)) return null;
            if (now - c.Tick > ControlCacheTtlMs ||
                !string.Equals(c.Target, target, StringComparison.Ordinal) ||
                !string.Equals(c.Title, title, StringComparison.Ordinal))
            {
                ControlCache.Remove(hwnd);
                return null;
            }
            return c;
        }
    }

    static bool TryGetCachedBounds(IntPtr hwnd, string target, out Rectangle bounds)
    {
        bounds = default;
        var c = GetCachedControl(hwnd, target);
        if (c == null) return false;
        bounds = c.Bounds;
        return bounds.Width > 0 && bounds.Height > 0;
    }

    static void StoreCachedControl(IntPtr hwnd, string target, AutomationElement fresh, string name, string type, Rectangle bounds)
    {
        int[] rid = null;
        try { rid = fresh?.GetRuntimeId(); } catch { }
        string title = ControlCacheTitle(hwnd);
        lock (ControlCacheGate)
        {
            if (ControlCache.Count >= 8 && !ControlCache.ContainsKey(hwnd))
            {
                IntPtr oldestKey = IntPtr.Zero;
                long oldestTick = long.MaxValue;
                foreach (var kv in ControlCache)
                    if (kv.Value.Tick < oldestTick) { oldestTick = kv.Value.Tick; oldestKey = kv.Key; }
                if (oldestKey != IntPtr.Zero) ControlCache.Remove(oldestKey);
            }
            ControlCache[hwnd] = new CachedControl
            {
                Tick = Environment.TickCount64,
                Title = title,
                Target = target,
                RuntimeId = rid,
                Name = name ?? "",
                Type = type ?? "",
                Bounds = bounds
            };
        }
    }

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

    static readonly char[] RiskWordSeparators = new[] { ' ', '-', '_', '.', ':', '(', ')', '/', '\\', '…', '!', '?' };
    static readonly string[] SignInPhrases = new[] { "SIGN IN", "SIGNIN", "SIGN ON", "SIGNON", "LOG IN", "LOGIN", "LOG ON", "LOGON" };

    static bool IsAsciiOnly(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (s[i] > 127) return false;
        return true;
    }

    static string RemoveWhitespace(string s)
    {
        int first = -1;
        for (int i = 0; i < s.Length; i++)
            if (char.IsWhiteSpace(s[i])) { first = i; break; }
        if (first < 0) return s;
        var sb = new StringBuilder(s.Length);
        sb.Append(s, 0, first);
        for (int i = first; i < s.Length; i++)
            if (!char.IsWhiteSpace(s[i])) sb.Append(s[i]);
        return sb.ToString();
    }

    static string TrimRiskKeyEnd(string s)
    {
        int end = s.Length;
        while (end > 0)
        {
            char c = s[end - 1];
            if (c == '.' || c == '!' || c == '?' || c == '…') end--;
            else break;
        }
        return end == s.Length ? s : s[..end];
    }

    static string InsertCamelSpaces(string s)
    {
        int first = -1;
        for (int i = 0; i + 1 < s.Length; i++)
        {
            char a = s[i], b = s[i + 1];
            if (a >= 'a' && a <= 'z' && b >= 'A' && b <= 'Z') { first = i; break; }
        }
        if (first < 0) return s;
        var sb = new StringBuilder(s.Length + 4);
        sb.Append(s, 0, first + 1);
        sb.Append(' ');
        sb.Append(s[first + 1]);
        for (int i = first + 2; i < s.Length; i++)
        {
            char prev = s[i - 1], c = s[i];
            if (prev >= 'a' && prev <= 'z' && c >= 'A' && c <= 'Z') sb.Append(' ');
            sb.Append(c);
        }
        return sb.ToString();
    }

    static string CollapseWhitespace(string s)
    {
        bool need = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c) && (c != ' ' || (i + 1 < s.Length && char.IsWhiteSpace(s[i + 1]))))
            {
                need = true;
                break;
            }
        }
        if (!need) return s;
        var sb = new StringBuilder(s.Length);
        bool inWs = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c))
            {
                if (!inWs) { sb.Append(' '); inWs = true; }
            }
            else { sb.Append(c); inWs = false; }
        }
        return sb.ToString();
    }

    static bool ContainsSignIn(string spaced)
    {
        for (int p = 0; p < SignInPhrases.Length; p++)
        {
            string phrase = SignInPhrases[p];
            int idx = 0;
            while (idx <= spaced.Length - phrase.Length)
            {
                int hit = spaced.IndexOf(phrase, idx, StringComparison.Ordinal);
                if (hit < 0) break;
                bool leftOk = hit == 0 || !(spaced[hit - 1] >= 'A' && spaced[hit - 1] <= 'Z');
                int end = hit + phrase.Length;
                bool rightOk = end == spaced.Length || !(spaced[end] >= 'A' && spaced[end] <= 'Z');
                if (leftOk && rightOk) return true;
                idx = hit + 1;
            }
        }
        return false;
    }

    internal static bool IsMoneyOrBooking(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string visible = name.IndexOf('&') >= 0 ? name.Replace("&", "") : name;
        if (!IsAsciiOnly(visible))
        {
            try { visible = visible.Normalize(System.Text.NormalizationForm.FormKC); }
            catch (ArgumentException) { return true; }
        }
        string upper = visible.ToUpperInvariant();
        string spaced = CollapseWhitespace(upper);
        foreach (string phrase in MoneyBookingPhrases)
        {
            int idx = 0;
            while (idx <= spaced.Length - phrase.Length)
            {
                int hit = spaced.IndexOf(phrase, idx, StringComparison.Ordinal);
                if (hit < 0) break;
                bool leftOk = hit == 0 || !char.IsLetter(spaced[hit - 1]);
                int end = hit + phrase.Length;
                bool rightOk = end == spaced.Length || !char.IsLetter(spaced[end]);
                if (leftOk && rightOk) return true;
                idx = hit + 1;
            }
        }
        string split = InsertCamelSpaces(visible);
        foreach (string word in split.ToUpperInvariant().Split(RiskWordSeparators, StringSplitOptions.RemoveEmptyEntries))
            if (MoneyBookingWords.Contains(word)) return true;
        return false;
    }

    internal static bool IsHighRisk(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        // Apache-2.0 BlinkDive ActionReview.cs rules: strip accelerator '&', normalize FormKC (fullwidth chars), split CamelCase.
        string visible = name.IndexOf('&') >= 0 ? name.Replace("&", "") : name;
        if (!IsAsciiOnly(visible))
        {
            try { visible = visible.Normalize(System.Text.NormalizationForm.FormKC); }
            catch (ArgumentException) { return true; }
        }
        string upper = visible.ToUpperInvariant();
        string key = TrimRiskKeyEnd(RemoveWhitespace(upper));
        if (HighRisk.Contains(key) || key.StartsWith("DELETE", StringComparison.Ordinal) || key.StartsWith("ERASE", StringComparison.Ordinal))
            return true;
        string split = InsertCamelSpaces(visible);
        foreach (string word in split.ToUpperInvariant().Split(RiskWordSeparators, StringSplitOptions.RemoveEmptyEntries))
            if (HighRisk.Contains(word)) return true;
        string spaced = CollapseWhitespace(upper);
        return ContainsSignIn(spaced) || IsMoneyOrBooking(visible);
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
        if (PrivacyAppPolicy.IsForegroundSensitive(foreground)) return new List<ElementInfo>();
        return await RunLaneAsync(foreground, t => ListCore(foreground, max, goalHint, t), 320, ct).ConfigureAwait(false)
            ?? new List<ElementInfo>();
    }

    /// <summary>
    /// Instant focused-element snapshot: one bounded UiaLane call returns the focused control's Name, Type,
    /// Bounds, Value (only when not a password field) and IsPassword. Password values are never requested.
    /// </summary>
    internal static ElementInfo GetFocusedElementInfo(IntPtr foreground)
    {
        if (foreground == IntPtr.Zero) return null;
        if (PrivacyAppPolicy.IsForegroundSensitive(foreground)) return null;
        if (Actions.ForegroundWindowOverride == null && !IsWindow(foreground)) return null;
        try { return RunLaneAsync(foreground, t => GetFocusedCore(foreground, t), 250, CancellationToken.None).GetAwaiter().GetResult(); }
        catch { return null; }
    }

    static ElementInfo GetFocusedCore(IntPtr foreground, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (foreground == IntPtr.Zero) return null;
        if (PrivacyAppPolicy.IsForegroundSensitive(foreground)) return null;
        if (Actions.ForegroundWindowOverride == null && (!IsWindow(foreground) || GetForegroundWindow() != foreground)) return null;
        try
        {
            var req = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
            req.Add(AutomationElement.NameProperty);
            req.Add(AutomationElement.ControlTypeProperty);
            req.Add(AutomationElement.BoundingRectangleProperty);
            req.Add(AutomationElement.IsPasswordProperty);
            req.Add(AutomationElement.IsEnabledProperty);
            req.Add(AutomationElement.IsOffscreenProperty);
            AutomationElement focused;
            using (req.Activate())
            {
                focused = AutomationElement.FocusedElement;
                if (focused == null) return null;
            }
            ct.ThrowIfCancellationRequested();
            // Focus may have moved to a privacy-shielded window between the initial check and the UIA snapshot.
            if (Actions.ForegroundWindowOverride == null &&
                (GetForegroundWindow() != foreground || PrivacyAppPolicy.IsForegroundSensitive(foreground))) return null;
            var cur = focused.Cached;
            var type = cur.ControlType;
            bool isPassword = cur.IsPassword;
            bool enabled = cur.IsEnabled && !cur.IsOffscreen;
            string typeName = type?.ProgrammaticName?.Replace("ControlType.", "") ?? "";
            string name = (cur.Name ?? "").ReplaceLineEndings(" ").Trim();
            if (name.Length == 0 && (type == ControlType.Edit || type == ControlType.ComboBox || type == ControlType.Document))
                name = "text field";
            // Never expose a password control's label/value through the focused-element snapshot.
            name = isPassword ? "password field" : PrivacyRedactor.RedactText(name);
            if (name.Length > 52) name = ClipUnicode(name, 51) + "…";
            int x = 0, y = 0, w = 0, h = 0;
            System.Windows.Rect r = cur.BoundingRectangle;
            if (!double.IsNaN(r.Width) && !double.IsInfinity(r.Width) && !double.IsNaN(r.Height) && !double.IsInfinity(r.Height) &&
                r.Width >= 0 && r.Height >= 0)
            {
                x = (int)Math.Round(r.X);
                y = (int)Math.Round(r.Y);
                w = (int)Math.Round(r.Width);
                h = (int)Math.Round(r.Height);
            }
            string value = "";
            // Only request ValuePattern.Value for non-password controls: never read or cache password text.
            if (!isPassword && type != null &&
                (type == ControlType.Edit || type == ControlType.ComboBox || type == ControlType.Document ||
                 type == ControlType.Spinner || type == ControlType.Custom))
            {
                try
                {
                    var vreq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
                    vreq.Add(AutomationElement.IsPasswordProperty);
                    vreq.Add(ValuePattern.ValueProperty);
                    AutomationElement updated;
                    using (vreq.Activate()) updated = focused.GetUpdatedCache(vreq);
                    if (updated != null)
                    {
                        var uc = updated.Cached;
                        if (!uc.IsPassword)
                        {
                            object raw = updated.GetCachedPropertyValue(ValuePattern.ValueProperty, true);
                            if (raw is string s) value = s;
                        }
                    }
                }
                catch { }
            }
            if (value.Length > 512) value = value[..512];
            if (value.Length > 0) value = PrivacyRedactor.RedactText(value);
            return new ElementInfo
            {
                Name = name,
                Type = typeName,
                X = x, Y = y, W = w, H = h,
                Enabled = enabled,
                Value = value,
                IsPassword = isPassword,
                Focused = true
            };
        }
        catch { return null; }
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

    static List<ElementInfo> ListCore(IntPtr foreground, int max, string goalHint, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var list = new List<ElementInfo>();
        if (foreground == IntPtr.Zero || PrivacyAppPolicy.IsForegroundSensitive(foreground)) return list;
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
        cacheReq.Add(AutomationElement.RuntimeIdProperty);
        cacheReq.Add(TogglePattern.ToggleStateProperty);
        cacheReq.Add(SelectionItemPattern.IsSelectedProperty);
        bool avoidExtraRpc = Actions.IsElectronOrBrowser(foreground);
        AutomationElementCollection all;
        using (cacheReq.Activate())
        {
            try { all = root.FindAll(TreeScope.Descendants, filter); }
            catch
            {
                ct.ThrowIfCancellationRequested();
                try { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
                catch { return list; }
            }
        }
        ct.ThrowIfCancellationRequested();
        int count = Math.Min(all.Count, 650);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vs = Actions.VirtualScreen;
        Actions.WindowRect(foreground, out var wr);
        int chromeBottomY = wr.Bottom > wr.Top + 200 ? wr.Top + 135 : vs.Top + 135;
        string[] goalTokens = ExtractGoalTokens(goalHint);
        bool wantsCopy = !string.IsNullOrWhiteSpace(goalHint) && goalHint.Contains("copy", StringComparison.OrdinalIgnoreCase);
        bool wantsTab = !string.IsNullOrWhiteSpace(goalHint) && goalHint.Contains("tab", StringComparison.OrdinalIgnoreCase);
        bool wantsClose = !string.IsNullOrWhiteSpace(goalHint) && goalHint.Contains("close", StringComparison.OrdinalIgnoreCase);
        var scored = new List<(AutomationElement el, ElementInfo info, int score)>(Math.Min(count, 200));
        for (int i = 0; i < count; i++)
        {
            if ((i & 15) == 0) ct.ThrowIfCancellationRequested();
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
                if (name.Length > 52) name = ClipUnicode(name, 51) + "…";
                System.Windows.Rect r = cur.BoundingRectangle;
                if (double.IsNaN(r.X) || double.IsInfinity(r.X) || double.IsNaN(r.Y) || double.IsInfinity(r.Y) ||
                    double.IsInfinity(r.Width) || double.IsNaN(r.Width) || double.IsInfinity(r.Height) || double.IsNaN(r.Height) ||
                    r.Width < 6 || r.Height < 6) continue;
                int rx = (int)Math.Round(r.X), ry = (int)Math.Round(r.Y), rw = (int)Math.Round(r.Width), rh = (int)Math.Round(r.Height);
                // Reject full-window overlays/wrappers masquerading as interactive controls.
                if (rw > vs.Width * 9 / 10 && rh > vs.Height * 9 / 10 &&
                    type != ControlType.Edit && type != ControlType.ComboBox && type != ControlType.Document) continue;
                int cx = rx + rw / 2, cy = ry + rh / 2;
                if (cx < vs.Left || cy < vs.Top || cx >= vs.Right || cy >= vs.Bottom) continue;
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
                if (wantsTab && type == ControlType.TabItem) score += 28;
                if (wantsTab && !wantsClose && (lowName == "close" || lowName.StartsWith("close ", StringComparison.Ordinal))) score -= 60;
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
            ct.ThrowIfCancellationRequested();
            var item = scored[i];
            try
            {
                if (item.el.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is int[] cachedRid && cachedRid.Length > 0)
                    item.info.RuntimeId = cachedRid;
                else if (!avoidExtraRpc)
                    item.info.RuntimeId = item.el.GetRuntimeId();
            }
            catch { }
            // Prefer cached Toggle/Selection state (0 extra COM RPCs); fall back only if provider didn't supply it.
            if (item.info.Type is "CheckBox" or "RadioButton" or "TabItem" or "ListItem")
            {
                try
                {
                    object cachedToggle = item.el.GetCachedPropertyValue(TogglePattern.ToggleStateProperty, true);
                    if (cachedToggle is ToggleState ts)
                        item.info.Selected = ts == ToggleState.On;
                    else
                    {
                        object cachedSel = item.el.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true);
                        if (cachedSel is bool sel)
                            item.info.Selected = sel;
                        else if (!avoidExtraRpc && item.el.TryGetCurrentPattern(TogglePattern.Pattern, out var tpObj) && tpObj is TogglePattern tp)
                            item.info.Selected = tp.Current.ToggleState == ToggleState.On;
                        else if (!avoidExtraRpc && item.el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var spObj) && spObj is SelectionItemPattern sp)
                            item.info.Selected = sp.Current.IsSelected;
                    }
                }
                catch
                {
                    if (!avoidExtraRpc)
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
                }
            }
            list.Add(item.info);
        }
        // Re-order selected shortlist top-to-bottom so [1]..[N] tags read cleanly down the screen.
        list.Sort((a, b) => { int c = a.Y.CompareTo(b.Y); return c != 0 ? c : a.X.CompareTo(b.X); });
        return list;
    }

    internal static async Task<bool> TryInvokeElementAsync(IntPtr foreground, ElementInfo el, CancellationToken ct = default)
    {
        if (el?.RuntimeId == null || el.RuntimeId.Length == 0 || IsHighRisk(el.Name) || PrivacyAppPolicy.IsForegroundSensitive(foreground)) return false;
        ct.ThrowIfCancellationRequested();
        return await RunLaneAsync(foreground, t => InvokeElementCore(foreground, el.RuntimeId, t), 240, ct).ConfigureAwait(false);
    }

    static bool InvokeElementCore(IntPtr foreground, int[] runtimeId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (GetForegroundWindow() != foreground || PrivacyAppPolicy.IsForegroundSensitive(foreground)) return false;
        var el = FindByRuntimeId(foreground, runtimeId);
        if (el == null) return false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var cur = el.Cached;
            if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword || IsHighRisk(cur.Name ?? ""))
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
        catch (OperationCanceledException) { throw; }
        catch { }
        return false;
    }

    internal static async Task<bool> TrySetElementValueAsync(IntPtr foreground, ElementInfo el, string text, CancellationToken ct = default)
    {
        if (el?.RuntimeId == null || el.RuntimeId.Length == 0 || text == null || PrivacyAppPolicy.IsForegroundSensitive(foreground)) return false;
        ct.ThrowIfCancellationRequested();
        return await RunLaneAsync(foreground, t => SetValueCore(foreground, el.RuntimeId, text, t), 240, ct).ConfigureAwait(false);
    }

    static bool SetValueCore(IntPtr foreground, int[] runtimeId, string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (GetForegroundWindow() != foreground || PrivacyAppPolicy.IsForegroundSensitive(foreground)) return false;
        var el = FindByRuntimeId(foreground, runtimeId);
        if (el == null) return false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var cur = el.Cached;
            if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) return false;
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object valPat))
            {
                var vp = (ValuePattern)valPat;
                if (vp.Current.IsReadOnly) return false;
                ct.ThrowIfCancellationRequested();
                try { el.SetFocus(); } catch { }
                vp.SetValue(text);
                return true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return false;
    }

    static AutomationElement FindByRuntimeId(IntPtr foreground, int[] runtimeId)
    {
        try
        {
            var root = AutomationElement.FromHandle(foreground);
            if (root == null) return null;
            var cacheReq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
            cacheReq.Add(AutomationElement.IsOffscreenProperty);
            cacheReq.Add(AutomationElement.IsEnabledProperty);
            cacheReq.Add(AutomationElement.IsPasswordProperty);
            cacheReq.Add(AutomationElement.NameProperty);
            using (cacheReq.Activate())
                return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.RuntimeIdProperty, runtimeId));
        }
        catch { return null; }
    }

    // ---------- Background zero-cursor UIA control (no physical cursor move, no focus steal) ----------

    sealed class BackgroundCandidate
    {
        internal AutomationElement Element;
        internal ElementInfo Info;
    }

    static OrCondition BuildInteractiveTypeCondition() => new(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.SplitButton),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Spinner),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Custom),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Slider));

    static bool IsEditableInputType(string typeName) =>
        typeName is "Edit" or "ComboBox" or "Document" or "Spinner" or "Custom";

    static bool IsGenericInputTarget(string target)
    {
        string norm = Normalize(target);
        return norm is "text field" or "text box" or "textbox" or "text" or "input" or "input box" or
            "input field" or "field" or "edit" or "edit box" or "box" or "search box" or
            "search field" or "search bar";
    }

    static bool IsFeatherHudPoint(int x, int y)
    {
        try { if (AgentLoop.IsOnFeatherOrb(x, y)) return true; }
        catch { }
        try
        {
            IntPtr hit = WindowFromPoint(new POINT { X = x, Y = y });
            if (hit == IntPtr.Zero) return false;
            IntPtr root = GetAncestor(hit, 2); // GA_ROOT
            uint pid = ResolvePid(root != IntPtr.Zero ? root : hit);
            return pid != 0 && pid == (uint)Environment.ProcessId;
        }
        catch { return false; }
    }

    static bool TryValidScreenRect(System.Windows.Rect r, out Rectangle screen)
    {
        screen = default;
        if (double.IsNaN(r.X) || double.IsInfinity(r.X) || double.IsNaN(r.Y) || double.IsInfinity(r.Y) ||
            double.IsNaN(r.Width) || double.IsInfinity(r.Width) || double.IsNaN(r.Height) || double.IsInfinity(r.Height))
            return false;
        if (r.Width < 2 || r.Height < 2) return false;
        double left = Math.Round(r.X), top = Math.Round(r.Y);
        double right = Math.Round(r.X + r.Width), bottom = Math.Round(r.Y + r.Height);
        if (double.IsNaN(left) || double.IsInfinity(left) || double.IsNaN(top) || double.IsInfinity(top) ||
            double.IsNaN(right) || double.IsInfinity(right) || double.IsNaN(bottom) || double.IsInfinity(bottom))
            return false;
        var vs = Actions.VirtualScreen;
        if (vs.Width <= 0 || vs.Height <= 0) return false;
        double cx = left + (right - left) / 2.0, cy = top + (bottom - top) / 2.0;
        if (cx < vs.Left || cy < vs.Top || cx >= vs.Right || cy >= vs.Bottom) return false;
        double cl = Math.Max(left, vs.Left), ct = Math.Max(top, vs.Top);
        double cr = Math.Min(right, vs.Right), cb = Math.Min(bottom, vs.Bottom);
        if (cr - cl < 1 || cb - ct < 1) return false;
        if (cl < int.MinValue || ct < int.MinValue || cr > int.MaxValue || cb > int.MaxValue) return false;
        int l = (int)Math.Round(cl), t = (int)Math.Round(ct), rr = (int)Math.Round(cr), bb = (int)Math.Round(cb);
        if (rr - l < 1 || bb - t < 1) return false;
        screen = new Rectangle(l, t, rr - l, bb - t);
        return true;
    }

    static List<BackgroundCandidate> ScanBackgroundControls(AutomationElement root, bool includeUnnamedInputs, bool ignoreOwnHud, int max = 400, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var results = new List<BackgroundCandidate>();
        if (root == null) return results;
        var filter = new AndCondition(
            BuildInteractiveTypeCondition(),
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
            catch
            {
                ct.ThrowIfCancellationRequested();
                try { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
                catch { return results; }
            }
        }
        ct.ThrowIfCancellationRequested();
        int count = Math.Min(all.Count, max);
        for (int i = 0; i < count; i++)
        {
            if ((i & 15) == 0) ct.ThrowIfCancellationRequested();
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                var cur = e.Cached;
                if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) continue;
                var type = cur.ControlType;
                if (type == null) continue;
                string typeName = type.ProgrammaticName.Replace("ControlType.", "");
                string rawName = (cur.Name ?? "").ReplaceLineEndings(" ").Trim();
                if (rawName.Length == 0)
                {
                    if (includeUnnamedInputs && (type == ControlType.Edit || type == ControlType.ComboBox || type == ControlType.Document))
                        rawName = "text field";
                    else continue;
                }
                if (rawName.Length > 128) rawName = ClipUnicode(rawName, 127) + "…";
                if (IsHighRiskControl(rawName, typeName)) continue;
                if (!TryValidScreenRect(cur.BoundingRectangle, out Rectangle bounds)) continue;
                var vsBg = Actions.VirtualScreen;
                if (bounds.Width > vsBg.Width * 9 / 10 && bounds.Height > vsBg.Height * 9 / 10 &&
                    !IsEditableInputType(typeName)) continue;
                int cx = bounds.X + bounds.Width / 2, cy = bounds.Y + bounds.Height / 2;
                if (ignoreOwnHud && IsFeatherHudPoint(cx, cy)) continue;
                results.Add(new BackgroundCandidate
                {
                    Element = e,
                    Info = new ElementInfo
                    {
                        Name = rawName,
                        Type = typeName,
                        X = bounds.X, Y = bounds.Y, W = bounds.Width, H = bounds.Height,
                        Enabled = true
                    }
                });
            }
            catch { }
        }
        return results;
    }

    static (BackgroundCandidate Candidate, string Name) ResolveBackgroundMatch(List<BackgroundCandidate> candidates, string target)
    {
        if (candidates == null || candidates.Count == 0 || string.IsNullOrWhiteSpace(target)) return (null, "");
        var infos = new List<ElementInfo>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++) infos.Add(candidates[i].Info);
        var match = TargetResolver.BestMatchUnique(target, null, null, infos);
        if (match?.Element == null) return (null, "");
        BackgroundCandidate hit = null;
        for (int i = 0; i < candidates.Count; i++)
            if (ReferenceEquals(candidates[i].Info, match.Element)) { hit = candidates[i]; break; }
        if (hit == null || IsHighRiskControl(hit.Info.Name, hit.Info.Type)) return (null, "");
        return (hit, hit.Info.Name);
    }

    static BackgroundCandidate ResolveGenericInput(List<BackgroundCandidate> candidates)
    {
        if (candidates == null || candidates.Count == 0) return null;
        var infos = new List<ElementInfo>();
        var map = new Dictionary<ElementInfo, BackgroundCandidate>();
        foreach (var c in candidates)
        {
            if (!IsEditableInputType(c.Info.Type)) continue;
            var syn = new ElementInfo
            {
                Name = "text field", Type = c.Info.Type,
                X = c.Info.X, Y = c.Info.Y, W = c.Info.W, H = c.Info.H, Enabled = true
            };
            infos.Add(syn);
            map[syn] = c;
        }
        if (infos.Count == 0) return null;
        var match = TargetResolver.BestMatchUnique("text field", null, null, infos);
        if (match?.Element != null && map.TryGetValue(match.Element, out var hit)) return hit;
        return null;
    }

    static (BackgroundCandidate Candidate, string Name) ResolveInputCandidate(List<BackgroundCandidate> candidates, string target)
    {
        var hit = ResolveBackgroundMatch(candidates, target);
        if (hit.Candidate != null) return hit;
        string stripped = System.Text.RegularExpressions.Regex.Replace(
            target, @"\b(?:input|box|field|bar|text\s*box|textbox)\b", " ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        if (stripped.Length > 0 && !string.Equals(stripped, target, StringComparison.OrdinalIgnoreCase))
        {
            hit = ResolveBackgroundMatch(candidates, stripped);
            if (hit.Candidate != null) return hit;
        }
        if (IsGenericInputTarget(target))
        {
            var generic = ResolveGenericInput(candidates);
            if (generic != null) return (generic, generic.Info.Name);
        }
        return (null, "");
    }

    static bool FreshElementValid(
        AutomationElement element, out AutomationElement fresh, out string name, out string typeName, out System.Windows.Rect rect)
    {
        fresh = null;
        name = "";
        typeName = "";
        rect = default;
        if (element == null) return false;
        try
        {
            var freshReq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
            freshReq.Add(AutomationElement.IsOffscreenProperty);
            freshReq.Add(AutomationElement.IsEnabledProperty);
            freshReq.Add(AutomationElement.IsPasswordProperty);
            freshReq.Add(AutomationElement.NameProperty);
            freshReq.Add(AutomationElement.ControlTypeProperty);
            freshReq.Add(AutomationElement.BoundingRectangleProperty);
            using (freshReq.Activate()) fresh = element.GetUpdatedCache(freshReq);
            if (fresh == null) return false;
            var cur = fresh.Cached;
            if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) return false;
            var type = cur.ControlType;
            if (type == null) return false;
            typeName = type.ProgrammaticName.Replace("ControlType.", "");
            name = (cur.Name ?? "").ReplaceLineEndings(" ").Trim();
            if (name.Length == 0 && (type == ControlType.Edit || type == ControlType.ComboBox || type == ControlType.Document))
                name = "text field";
            if (IsHighRiskControl(name, typeName)) return false;
            rect = cur.BoundingRectangle;
            return TryValidScreenRect(rect, out _);
        }
        catch { return false; }
    }

    /// <summary>
    /// Returns the physical screen bounds of the single unambiguous matching control on <paramref name="hwnd"/>,
    /// clamped to the virtual screen and ignoring offscreen/password/high-risk controls and Feather's own HUD.
    /// Read-only; no cursor or focus side effects.
    /// </summary>
    internal static async Task<Rectangle?> FindControlBoundsAsync(IntPtr hwnd, string targetName, CancellationToken ct)
    {
        if (hwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(targetName)) return null;
        if (PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return null;
        if (ResolvePid(hwnd) == (uint)Environment.ProcessId) return null;
        if (IsHighRisk(targetName)) return null;
        if (!IsWindow(hwnd)) return null;
        ct.ThrowIfCancellationRequested();
        string target = targetName.Trim();
        if (TryGetCachedBounds(hwnd, target, out Rectangle cachedBounds)) return cachedBounds;
        return await RunLaneAsync<Rectangle?>(hwnd, t => FindControlBoundsCore(hwnd, target, t), 320, ct).ConfigureAwait(false);
    }

    static Rectangle? FindControlBoundsCore(IntPtr hwnd, string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsWindow(hwnd) || PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return null;
        if (ResolvePid(hwnd) == (uint)Environment.ProcessId) return null;
        if (IsHighRisk(target)) return null;
        if (TryGetCachedBounds(hwnd, target, out Rectangle cachedBounds)) return cachedBounds;
        AutomationElement root;
        try { root = AutomationElement.FromHandle(hwnd); } catch { return null; }
        if (root == null) return null;
        var candidates = ScanBackgroundControls(root, includeUnnamedInputs: true, ignoreOwnHud: true, ct: ct);
        var hit = ResolveInputCandidate(candidates, target);
        var cand = hit.Candidate;
        if (cand == null) return null;
        if (!FreshElementValid(cand.Element, out AutomationElement fresh, out string freshName, out string freshType, out System.Windows.Rect raw)) return null;
        if (!TryValidScreenRect(raw, out Rectangle bounds)) return null;
        int cx = bounds.X + bounds.Width / 2, cy = bounds.Y + bounds.Height / 2;
        if (IsFeatherHudPoint(cx, cy)) return null;
        StoreCachedControl(hwnd, target, fresh, freshName, freshType, bounds);
        return bounds;
    }

    /// <summary>
    /// Invokes/toggles/selects/expands the single unambiguous matching control through UIA patterns
    /// without moving the physical cursor or stealing window focus. Returns false on dry-run, privacy,
    /// high-risk, ambiguous, or unsupported-pattern targets.
    /// </summary>
    internal static async Task<bool> TryBackgroundInvokeAsync(IntPtr hwnd, string targetName, CancellationToken ct)
    {
        if (hwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(targetName)) return false;
        if (Actions.IsDryRun) return false;
        if (PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return false;
        if (ResolvePid(hwnd) == (uint)Environment.ProcessId) return false;
        if (IsHighRisk(targetName)) return false;
        if (!IsWindow(hwnd)) return false;
        ct.ThrowIfCancellationRequested();
        return await RunLaneAsync(hwnd, t => TryBackgroundInvokeCore(hwnd, targetName.Trim(), t), 320, ct).ConfigureAwait(false);
    }

    static bool TryBackgroundInvokeCore(IntPtr hwnd, string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Actions.IsDryRun || !IsWindow(hwnd) || PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return false;
        if (ResolvePid(hwnd) == (uint)Environment.ProcessId) return false;
        if (IsHighRisk(target)) return false;
        var cached = GetCachedControl(hwnd, target);
        if (cached?.RuntimeId is { Length: > 0 })
        {
            AutomationElement cachedEl = FindByRuntimeId(hwnd, cached.RuntimeId);
            if (cachedEl != null &&
                FreshElementValid(cachedEl, out AutomationElement cf, out string cn, out string cachedCt, out System.Windows.Rect cr) &&
                string.Equals(cn, cached.Name, StringComparison.Ordinal) &&
                string.Equals(cachedCt, cached.Type, StringComparison.Ordinal) &&
                TryValidScreenRect(cr, out _) &&
                TryInvokeBackgroundPatterns(hwnd, cf, cn, cachedCt, ct))
                return true;
        }
        ct.ThrowIfCancellationRequested();
        AutomationElement root;
        try { root = AutomationElement.FromHandle(hwnd); } catch { return false; }
        if (root == null) return false;
        var candidates = ScanBackgroundControls(root, includeUnnamedInputs: false, ignoreOwnHud: false, ct: ct);
        var hit = ResolveBackgroundMatch(candidates, target);
        var cand = hit.Candidate;
        if (cand == null) return false;
        ct.ThrowIfCancellationRequested();
        if (!FreshElementValid(cand.Element, out AutomationElement fresh, out string freshName, out string typeName, out System.Windows.Rect freshRect)) return false;
        if (!TryValidScreenRect(freshRect, out Rectangle bounds)) return false;
        if (!TryInvokeBackgroundPatterns(hwnd, fresh, freshName, typeName, ct)) return false;
        StoreCachedControl(hwnd, target, fresh, freshName, typeName, bounds);
        return true;
    }

    static bool TryInvokeBackgroundPatterns(IntPtr hwnd, AutomationElement fresh, string freshName, string typeName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Actions.IsDryRun || PrivacyAppPolicy.IsForegroundSensitive(hwnd) || !IsWindow(hwnd)) return false;
        try
        {
            if (fresh.TryGetCurrentPattern(InvokePattern.Pattern, out object invObj) && invObj is InvokePattern inv)
            {
                ct.ThrowIfCancellationRequested();
                inv.Invoke();
                Program.Log($"UiaBridge background invoke '{PrivacyRedactor.RedactText(freshName)}' type={typeName} via=Invoke");
                return true;
            }
            if (fresh.TryGetCurrentPattern(TogglePattern.Pattern, out object togObj) && togObj is TogglePattern tog)
            {
                ct.ThrowIfCancellationRequested();
                tog.Toggle();
                Program.Log($"UiaBridge background invoke '{PrivacyRedactor.RedactText(freshName)}' type={typeName} via=Toggle");
                return true;
            }
            if (fresh.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj) && selObj is SelectionItemPattern sel)
            {
                ct.ThrowIfCancellationRequested();
                sel.Select();
                Program.Log($"UiaBridge background invoke '{PrivacyRedactor.RedactText(freshName)}' type={typeName} via=Select");
                return true;
            }
            if (fresh.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object expObj) && expObj is ExpandCollapsePattern exp)
            {
                ct.ThrowIfCancellationRequested();
                var state = exp.Current.ExpandCollapseState;
                if (state == ExpandCollapseState.Collapsed || state == ExpandCollapseState.PartiallyExpanded) exp.Expand();
                else if (state == ExpandCollapseState.Expanded) exp.Collapse();
                else return false;
                Program.Log($"UiaBridge background invoke '{PrivacyRedactor.RedactText(freshName)}' type={typeName} via=ExpandCollapse");
                return true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return false;
    }

    /// <summary>
    /// Sets text through ValuePattern only on the single unambiguous editable, non-password control.
    /// Never calls SetFocus and never moves the physical cursor.
    /// </summary>
    internal static async Task<bool> TryBackgroundSetValueAsync(IntPtr hwnd, string targetName, string value, CancellationToken ct)
    {
        if (hwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(targetName) || value == null) return false;
        if (Actions.IsDryRun) return false;
        if (PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return false;
        if (ResolvePid(hwnd) == (uint)Environment.ProcessId) return false;
        if (IsHighRisk(targetName)) return false;
        if (!IsWindow(hwnd)) return false;
        ct.ThrowIfCancellationRequested();
        return await RunLaneAsync(hwnd, t => TryBackgroundSetValueCore(hwnd, targetName.Trim(), value, t), 320, ct).ConfigureAwait(false);
    }

    static bool TryBackgroundSetValueCore(IntPtr hwnd, string target, string value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Actions.IsDryRun || !IsWindow(hwnd) || PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return false;
        if (ResolvePid(hwnd) == (uint)Environment.ProcessId) return false;
        if (IsHighRisk(target)) return false;
        var cached = GetCachedControl(hwnd, target);
        if (cached?.RuntimeId is { Length: > 0 } && IsEditableInputType(cached.Type))
        {
            AutomationElement cachedEl = FindByRuntimeId(hwnd, cached.RuntimeId);
            if (cachedEl != null &&
                FreshElementValid(cachedEl, out AutomationElement cf, out string cn, out string cachedCt, out System.Windows.Rect cr) &&
                string.Equals(cn, cached.Name, StringComparison.Ordinal) &&
                string.Equals(cachedCt, cached.Type, StringComparison.Ordinal) &&
                IsEditableInputType(cachedCt) &&
                TryValidScreenRect(cr, out _) &&
                TrySetBackgroundValuePattern(hwnd, cf, cn, cachedCt, value, ct))
                return true;
        }
        ct.ThrowIfCancellationRequested();
        AutomationElement root;
        try { root = AutomationElement.FromHandle(hwnd); } catch { return false; }
        if (root == null) return false;
        var candidates = ScanBackgroundControls(root, includeUnnamedInputs: true, ignoreOwnHud: false, ct: ct);
        var hit = ResolveInputCandidate(candidates, target);
        var cand = hit.Candidate;
        if (cand == null || !IsEditableInputType(cand.Info.Type)) return false;
        ct.ThrowIfCancellationRequested();
        if (!FreshElementValid(cand.Element, out AutomationElement fresh, out string freshName, out string typeName, out System.Windows.Rect freshRect)) return false;
        if (!IsEditableInputType(typeName)) return false;
        if (!TryValidScreenRect(freshRect, out Rectangle bounds)) return false;
        if (!TrySetBackgroundValuePattern(hwnd, fresh, freshName, typeName, value, ct)) return false;
        StoreCachedControl(hwnd, target, fresh, freshName, typeName, bounds);
        return true;
    }

    static bool TrySetBackgroundValuePattern(IntPtr hwnd, AutomationElement fresh, string freshName, string typeName, string value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Actions.IsDryRun || PrivacyAppPolicy.IsForegroundSensitive(hwnd) || !IsWindow(hwnd)) return false;
        try
        {
            if (fresh.TryGetCurrentPattern(ValuePattern.Pattern, out object valObj) && valObj is ValuePattern vp)
            {
                if (vp.Current.IsReadOnly) return false;
                ct.ThrowIfCancellationRequested();
                if (Actions.IsDryRun || PrivacyAppPolicy.IsForegroundSensitive(hwnd) || !IsWindow(hwnd)) return false;
                vp.SetValue(value);
                Program.Log($"UiaBridge background set-value '{PrivacyRedactor.RedactText(freshName)}' type={typeName}");
                return true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return false;
    }

    /// <summary>
    /// Scrolls the window's scrollable container through ScrollPattern (SmallIncrement, escalating to
    /// LargeIncrement when the provider ignores small steps) with no cursor movement or focus change.
    /// </summary>
    internal static async Task<bool> TryBackgroundScrollAsync(IntPtr hwnd, bool down, int steps, CancellationToken ct)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (Actions.IsDryRun) return false;
        if (PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return false;
        if (ResolvePid(hwnd) == (uint)Environment.ProcessId) return false;
        if (!IsWindow(hwnd)) return false;
        if (steps <= 0) return false;
        int count = Math.Clamp(steps, 1, 8);
        ct.ThrowIfCancellationRequested();
        return await RunLaneAsync(hwnd, t => TryBackgroundScrollCore(hwnd, down, count, t), 420, ct).ConfigureAwait(false);
    }

    static double TryGetVerticalScrollPercent(ScrollPattern pattern)
    {
        try { return pattern.Current.VerticalScrollPercent; }
        catch { return -1; }
    }

    static bool TryBackgroundScrollCore(IntPtr hwnd, bool down, int steps, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Actions.IsDryRun || !IsWindow(hwnd) || PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return false;
        if (ResolvePid(hwnd) == (uint)Environment.ProcessId) return false;
        AutomationElement root;
        try { root = AutomationElement.FromHandle(hwnd); } catch { return false; }
        if (root == null) return false;
        ScrollPattern pattern = null;
        try
        {
            if (root.TryGetCurrentPattern(ScrollPattern.Pattern, out object rootObj) && rootObj is ScrollPattern rp && rp.Current.VerticallyScrollable)
                pattern = rp;
        }
        catch { }
        if (pattern == null)
        {
            var cacheReq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
            cacheReq.Add(AutomationElement.IsOffscreenProperty);
            cacheReq.Add(AutomationElement.IsEnabledProperty);
            cacheReq.Add(AutomationElement.BoundingRectangleProperty);
            cacheReq.Add(AutomationElement.ControlTypeProperty);
            AutomationElementCollection scrollables = null;
            using (cacheReq.Activate())
            {
                try { scrollables = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsScrollPatternAvailableProperty, true)); }
                catch { }
            }
            if (scrollables != null)
            {
                int lim = Math.Min(scrollables.Count, 24);
                int bestRank = -1;
                double bestArea = -1;
                for (int i = 0; i < lim; i++)
                {
                    if ((i & 7) == 0) ct.ThrowIfCancellationRequested();
                    AutomationElement e;
                    try { e = scrollables[i]; } catch { continue; }
                    try
                    {
                        var cur = e.Cached;
                        if (cur.IsOffscreen || !cur.IsEnabled) continue;
                        if (!e.TryGetCurrentPattern(ScrollPattern.Pattern, out object obj) || obj is not ScrollPattern sp) continue;
                        if (!sp.Current.VerticallyScrollable) continue;
                        var type = cur.ControlType;
                        int rank = type == ControlType.Document ? 3
                            : type == ControlType.Pane ? 2
                            : type == ControlType.List || type == ControlType.Table || type == ControlType.DataGrid || type == ControlType.Tree ? 1 : 0;
                        System.Windows.Rect r = cur.BoundingRectangle;
                        double area = 0;
                        if (!double.IsNaN(r.Width) && !double.IsInfinity(r.Width) && !double.IsNaN(r.Height) && !double.IsInfinity(r.Height) && r.Width > 0 && r.Height > 0)
                            area = r.Width * r.Height;
                        if (pattern == null || rank > bestRank || (rank == bestRank && area > bestArea))
                        {
                            pattern = sp;
                            bestRank = rank;
                            bestArea = area;
                        }
                    }
                    catch { }
                }
            }
        }
        if (pattern == null) return false;
        try
        {
            bool usedLarge = false;
            bool performed = false;
            double before = TryGetVerticalScrollPercent(pattern);
            for (int i = 0; i < steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (Actions.IsDryRun || !IsWindow(hwnd) || PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return performed;
                ScrollAmount amount = usedLarge
                    ? (down ? ScrollAmount.LargeIncrement : ScrollAmount.LargeDecrement)
                    : (down ? ScrollAmount.SmallIncrement : ScrollAmount.SmallDecrement);
                try
                {
                    pattern.Scroll(ScrollAmount.NoAmount, amount);
                    performed = true;
                }
                catch
                {
                    if (usedLarge) return performed;
                    try
                    {
                        pattern.Scroll(ScrollAmount.NoAmount, down ? ScrollAmount.LargeIncrement : ScrollAmount.LargeDecrement);
                        usedLarge = true;
                        performed = true;
                    }
                    catch { return performed; }
                }
                double after = TryGetVerticalScrollPercent(pattern);
                bool moved = before < 0 || after < 0 || Math.Abs(after - before) > 0.01;
                if (moved) { before = after; continue; }
                if (!usedLarge)
                {
                    // Some providers accept SmallIncrement without moving; escalate to a page step.
                    try
                    {
                        pattern.Scroll(ScrollAmount.NoAmount, down ? ScrollAmount.LargeIncrement : ScrollAmount.LargeDecrement);
                        usedLarge = true;
                        performed = true;
                        before = TryGetVerticalScrollPercent(pattern);
                    }
                    catch { break; }
                }
                else break; // reached the boundary at large-increment size
            }
            if (performed)
                Program.Log($"UiaBridge background scroll {(down ? "down" : "up")} steps={steps}");
            return performed;
        }
        catch { return false; }
    }

    internal static async Task<bool> ClickByNameAsync(IntPtr foreground, string name, CancellationToken ct = default)
        => (await ClickByNameNearAsync(foreground, name, null, ct).ConfigureAwait(false)).Ok;

    internal static async Task<(bool Ok, int X, int Y, string Name)> ClickByNameNearAsync(
        IntPtr foreground, string name, (int x, int y)? nearPt, CancellationToken ct = default)
    {
        if (Actions.IsDryRun) return (false, 0, 0, "");
        if (string.IsNullOrWhiteSpace(name) || IsHighRisk(name) || PrivacyAppPolicy.IsForegroundSensitive(foreground)) return (false, 0, 0, "");
        ct.ThrowIfCancellationRequested();
        (bool Ok, int X, int Y, string Name) res = (false, 0, 0, "");
        var hit = await RunLaneAsync(foreground, rct => ResolveClickCore(foreground, name.Trim(), nearPt, rct), 320, ct).ConfigureAwait(false);
        if (!hit.Found) return (false, 0, 0, "");
        if (hit.Invoked) return (true, hit.X, hit.Y, hit.Name);
        ct.ThrowIfCancellationRequested();
        // Run physical glide+click OUTSIDE UiaLane so slow animations never cause false timeouts or double-clicks.
        if (GetForegroundWindow() != foreground) return (false, 0, 0, "");
        var vs = Actions.VirtualScreen;
        if (hit.X < vs.Left || hit.Y < vs.Top || hit.X >= vs.Right || hit.Y >= vs.Bottom) return (false, 0, 0, "");
        if (AgentLoop.IsOnFeatherOrb(hit.X, hit.Y)) return (false, 0, 0, "");
        if (!IsPointOnWindowProcess(hit.X, hit.Y, foreground)) return (false, 0, 0, "");
        Actions.GlideTo(hit.X, hit.Y, 60, ct);
        if (GetForegroundWindow() != foreground || !IsPointOnWindowProcess(hit.X, hit.Y, foreground)) return (false, 0, 0, "");
        Actions.ClickAt(hit.X, hit.Y, false, 1, ct);
        res = (true, hit.X, hit.Y, hit.Name);
        return res;
    }

    internal static int ScoreClickCandidate(string normalizedLabel, string normalizedTarget, bool isButton, bool isTabItem)
    {
        if (string.IsNullOrEmpty(normalizedLabel) || string.IsNullOrEmpty(normalizedTarget)) return 0;
        int score = MatchLabelScore(normalizedLabel, normalizedTarget);
        if (score == 0) return 0;
        bool wantsTab = normalizedTarget.Contains("tab", StringComparison.Ordinal);
        bool wantsClose = normalizedTarget.Contains("close", StringComparison.Ordinal);
        // Switching to a named/generic tab must never click a popup's Close/Close-tab button.
        if (wantsTab && !wantsClose && (normalizedLabel == "close" || normalizedLabel.StartsWith("close ", StringComparison.Ordinal)))
            return 0;
        if (isButton) score += 10;
        if (isTabItem)
        {
            if (wantsTab) score += 20;
            else score -= 25;
        }
        else if (wantsTab && normalizedLabel.Contains("tab", StringComparison.Ordinal))
            score -= 20;
        // Reject weak substring hits inside giant compound containers (e.g. a 108-char summary wrapping a 6-char button label).
        if (score < 90 && normalizedLabel.Length > Math.Max(28, normalizedTarget.Length * 3))
            score -= 20;
        return score;
    }

    static (bool Found, bool Invoked, int X, int Y, string Name) ResolveClickCore(IntPtr foreground, string target, (int x, int y)? nearPt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (GetForegroundWindow() != foreground || PrivacyAppPolicy.IsForegroundSensitive(foreground)) return (false, false, 0, 0, "");
        AutomationElement root = AutomationElement.FromHandle(foreground);
        if (root == null) return (false, false, 0, 0, "");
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
            catch { return (false, false, 0, 0, ""); }
        }
        int count = Math.Min(all.Count, 400);
        AutomationElement best = null;
        string bestRawName = "";
        string bestTypeName = "";
        string normalized = Normalize(target);
        int bestScore = 0;
        double bestDist = double.MaxValue;
        int bestX = 0, bestY = 0;
        List<(AutomationElement El, string RawName, string TypeName, int X, int Y, double Dist)> soundCandidates = null;
        bool allowSound = !SoundMatch.IsPronounOrBlocked(target) && target.Length >= 2 && target.Length <= 72;
        for (int i = 0; i < count; i++)
        {
            if ((i & 15) == 0) ct.ThrowIfCancellationRequested();
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                var cur = e.Cached;
                if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) continue;
                string rawName = cur.Name ?? "";
                string label = Normalize(rawName);
                if (label.Length == 0) continue;
                var type = cur.ControlType;
                System.Windows.Rect r = cur.BoundingRectangle;
                if (double.IsNaN(r.X) || double.IsInfinity(r.X) || double.IsNaN(r.Y) || double.IsInfinity(r.Y) ||
                    double.IsNaN(r.Width) || double.IsInfinity(r.Width) || double.IsNaN(r.Height) || double.IsInfinity(r.Height) ||
                    r.Width < 2 || r.Height < 2) continue;
                var vsClick = Actions.VirtualScreen;
                if (r.Width > vsClick.Width * 9 / 10 && r.Height > vsClick.Height * 9 / 10 &&
                    type != ControlType.Edit && type != ControlType.ComboBox && type != ControlType.Document) continue;
                int cx = (int)Math.Round(r.X + r.Width / 2), cy = (int)Math.Round(r.Y + r.Height / 2);
                double dist = nearPt is { } np ? Math.Sqrt((cx - np.x) * (double)(cx - np.x) + (cy - np.y) * (double)(cy - np.y)) : 0;
                string typeName = type?.ProgrammaticName?.Replace("ControlType.", "") ?? "";
                int score = ScoreClickCandidate(label, normalized, type == ControlType.Button, type == ControlType.TabItem);
                if (score <= 0)
                {
                    if (allowSound && rawName.Length >= 2 && rawName.Length <= 80 &&
                        (!nearPt.HasValue || dist <= 240) && !IsHighRiskControl(rawName, typeName))
                    {
                        soundCandidates ??= new(Math.Min(count, 64));
                        soundCandidates.Add((e, rawName, typeName, cx, cy, dist));
                    }
                    continue;
                }
                // When planner supplied an explicit location, ignore far duplicate/unrelated hits unless exact match.
                if (nearPt.HasValue && dist > 240 && score < 100) continue;
                if (score > bestScore || (score == bestScore && dist < bestDist))
                {
                    bestScore = score;
                    bestDist = dist;
                    best = e;
                    bestRawName = rawName;
                    bestTypeName = typeName;
                    bestX = cx;
                    bestY = cy;
                }
            }
            catch { }
        }
        ct.ThrowIfCancellationRequested();
        // Phonetic + spoken-number fallback against live visible UIA labels (e.g. "xform" -> "xworm", "cloud opus fifty six" -> "Claude Opus 5.6").
        if ((best == null || bestScore < 55) && soundCandidates is { Count: > 0 })
        {
            string heardNorm = SoundMatch.NormalizeSpokenNumbers(target);
            double bestSound = 0.0, secondSound = 0.0;
            (AutomationElement El, string RawName, string TypeName, int X, int Y, double Dist)? sBest = null;
            for (int i = 0; i < soundCandidates.Count; i++)
            {
                var c = soundCandidates[i];
                double sc = SoundMatch.BestSpanLikeness(heardNorm, c.RawName);
                if (sc < 0.80) continue;
                bool sameSpot = sBest.HasValue && Math.Abs(c.X - sBest.Value.X) <= 24 && Math.Abs(c.Y - sBest.Value.Y) <= 16;
                if (!sBest.HasValue || sc > bestSound + 0.001 || (Math.Abs(sc - bestSound) <= 0.001 && c.Dist < sBest.Value.Dist))
                {
                    if (sBest.HasValue && !sameSpot)
                        secondSound = Math.Max(secondSound, bestSound);
                    bestSound = sc;
                    sBest = c;
                }
                else if (!sameSpot && sc > secondSound)
                {
                    secondSound = sc;
                }
            }
            if (sBest is { } win && bestSound >= 0.80 && (bestSound >= 0.99 || bestSound - secondSound >= 0.08))
            {
                best = win.El;
                bestRawName = win.RawName;
                bestTypeName = win.TypeName;
                bestX = win.X;
                bestY = win.Y;
                bestDist = win.Dist;
                bestScore = Math.Clamp(81 + (int)Math.Round((bestSound - 0.80) / 0.20 * 13.0), 81, 94);
                Program.Log($"UiaBridge sound-click '{PrivacyRedactor.RedactText(bestRawName).ReplaceLineEndings(" ")}' for target='{PrivacyRedactor.RedactText(target).ReplaceLineEndings(" ")}' sound={bestSound:0.00} d={bestDist:0}");
            }
        }
        if (best == null || bestScore < 55 || IsHighRiskControl(bestRawName, bestTypeName)) return (false, false, 0, 0, "");
        Program.Log($"UiaBridge click '{PrivacyRedactor.RedactText(bestRawName).ReplaceLineEndings(" ")}' for target='{PrivacyRedactor.RedactText(target).ReplaceLineEndings(" ")}' score={bestScore} d={bestDist:0}");
        // Skip silent no-op InvokePattern on Electron/Chromium web views; physical click fires React/DOM handlers reliably.
        if (!Actions.IsElectronOrBrowser(foreground))
        {
            try
            {
                if (best.TryGetCurrentPattern(InvokePattern.Pattern, out object pattern))
                {
                    ct.ThrowIfCancellationRequested();
                    ((InvokePattern)pattern).Invoke();
                    return (true, true, bestX, bestY, bestRawName);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            // Refresh offscreen/enabled/password/name/bounds in one COM snapshot before returning physical click coordinates.
            var freshReq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
            freshReq.Add(AutomationElement.IsOffscreenProperty);
            freshReq.Add(AutomationElement.IsEnabledProperty);
            freshReq.Add(AutomationElement.IsPasswordProperty);
            freshReq.Add(AutomationElement.NameProperty);
            freshReq.Add(AutomationElement.ControlTypeProperty);
            freshReq.Add(AutomationElement.BoundingRectangleProperty);
            AutomationElement freshEl;
            using (freshReq.Activate()) freshEl = best.GetUpdatedCache(freshReq);
            var fresh = freshEl.Cached;
            string freshName = fresh.Name ?? bestRawName;
            string freshType = fresh.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? bestTypeName;
            if (fresh.IsOffscreen || !fresh.IsEnabled || fresh.IsPassword || IsHighRiskControl(freshName, freshType))
                return (false, false, 0, 0, "");
            System.Windows.Rect r = fresh.BoundingRectangle;
            if (double.IsNaN(r.X) || double.IsInfinity(r.X) || double.IsNaN(r.Y) || double.IsInfinity(r.Y) ||
                double.IsNaN(r.Width) || double.IsInfinity(r.Width) || double.IsNaN(r.Height) || double.IsInfinity(r.Height) ||
                r.Width < 2 || r.Height < 2)
                return (false, false, 0, 0, "");
            int cx = (int)Math.Round(r.X + r.Width / 2), cy = (int)Math.Round(r.Y + r.Height / 2);
            return (true, false, cx, cy, freshName);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (false, false, 0, 0, ""); }
    }

    internal static async Task<bool> FocusByNameAsync(IntPtr foreground, string name, CancellationToken ct = default)
    {
        if (Actions.IsDryRun) return false;
        if (string.IsNullOrWhiteSpace(name) || PrivacyAppPolicy.IsForegroundSensitive(foreground)) return false;
        ct.ThrowIfCancellationRequested();
        var hit = await RunLaneAsync(foreground, t => FocusCore(foreground, name.Trim(), t), 320, ct).ConfigureAwait(false);
        if (!hit.Found) return false;
        if (!hit.ShouldClick) return true;
        ct.ThrowIfCancellationRequested();
        if (GetForegroundWindow() != foreground) return false;
        var vsF = Actions.VirtualScreen;
        if (hit.X < vsF.Left || hit.Y < vsF.Top || hit.X >= vsF.Right || hit.Y >= vsF.Bottom ||
            AgentLoop.IsOnFeatherOrb(hit.X, hit.Y) || !IsPointOnWindowProcess(hit.X, hit.Y, foreground))
            return true;
        Actions.GlideTo(hit.X, hit.Y, 45, ct);
        if (GetForegroundWindow() != foreground || !IsPointOnWindowProcess(hit.X, hit.Y, foreground)) return true;
        Actions.ClickAt(hit.X, hit.Y, false, 1, ct);
        return true;
    }

    static (bool Found, bool ShouldClick, int X, int Y) FocusCore(IntPtr foreground, string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (GetForegroundWindow() != foreground || PrivacyAppPolicy.IsForegroundSensitive(foreground)) return (false, false, 0, 0);
        AutomationElement root = AutomationElement.FromHandle(foreground);
        if (root == null) return (false, false, 0, 0);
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
            catch
            {
                ct.ThrowIfCancellationRequested();
                try { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
                catch { return (false, false, 0, 0); }
            }
        }
        int count = Math.Min(all.Count, 300);
        string normalized = Normalize(target);
        bool genericField = normalized is "text field" or "text";
        AutomationElement best = null;
        int bestScore = 0;
        bool bestHasPt = false;
        int bestX = 0, bestY = 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 15) == 0) ct.ThrowIfCancellationRequested();
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                var cur = e.Cached;
                if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) continue;
                var type = cur.ControlType;
                if (type != ControlType.Edit && type != ControlType.ComboBox && type != ControlType.Document) continue;
                string label = Normalize((cur.Name ?? "") + " " + (cur.AutomationId ?? ""));
                int score = 0;
                if (genericField)
                    score = type == ControlType.Edit ? 60 : type == ControlType.ComboBox ? 50 : 30;
                else if (label.Length > 0 && normalized.Length > 0)
                {
                    if (label == normalized) score = 100;
                    else if (label.Contains(normalized, StringComparison.Ordinal)) score = 75;
                    else if (label.Length >= 3 && normalized.Contains(label, StringComparison.Ordinal)) score = 55;
                    if (score > 0 && type == ControlType.Edit) score += 10;
                    else if (score > 0 && type == ControlType.ComboBox) score += 6;
                }
                if (score <= bestScore) continue;
                System.Windows.Rect r = cur.BoundingRectangle;
                bool hasPt = !double.IsNaN(r.Width) && !double.IsInfinity(r.Width) &&
                             !double.IsNaN(r.Height) && !double.IsInfinity(r.Height) &&
                             r.Width > 2 && r.Height > 2;
                best = e;
                bestScore = score;
                bestHasPt = hasPt;
                bestX = hasPt ? (int)Math.Round(r.X + r.Width / 2) : 0;
                bestY = hasPt ? (int)Math.Round(r.Y + r.Height / 2) : 0;
                if (bestScore >= 110) break;
            }
            catch { }
        }
        ct.ThrowIfCancellationRequested();
        if (best == null) return (false, false, 0, 0);
        try { best.SetFocus(); } catch { }
        return bestHasPt ? (true, true, bestX, bestY) : (true, false, 0, 0);
    }

    /// <summary>Lightweight single-point UIA state probe for post-click proof (TerpPilot proof.py style; zero tree scan, 80 ms cap).</summary>
    internal static async Task<(bool Ok, string Name, bool? Selected, bool Enabled, string Value)> ProbePointStateAsync(
        IntPtr foreground, int x, int y, CancellationToken ct = default)
    {
        if (foreground == IntPtr.Zero || PrivacyAppPolicy.IsForegroundSensitive(foreground))
            return (false, "", null, false, "");
        return await RunLaneAsync(foreground, t =>
        {
            t.ThrowIfCancellationRequested();
            if (Actions.ForegroundWindowOverride == null &&
                (GetForegroundWindow() != foreground || PrivacyAppPolicy.IsForegroundSensitive(foreground)))
                return (false, "", (bool?)null, false, "");
            try
            {
                var req = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
                req.Add(AutomationElement.NameProperty);
                req.Add(AutomationElement.IsEnabledProperty);
                req.Add(AutomationElement.IsPasswordProperty);
                req.Add(SelectionItemPattern.IsSelectedProperty);
                req.Add(TogglePattern.ToggleStateProperty);
                req.Add(ValuePattern.ValueProperty);
                AutomationElement el;
                using (req.Activate())
                {
                    el = AutomationElement.FromPoint(new System.Windows.Point(x, y));
                }
                if (el == null) return (false, "", (bool?)null, false, "");
                var cur = el.Cached;
                if (cur.IsPassword) return (true, "password field", null, cur.IsEnabled, "");
                string name = PrivacyRedactor.RedactText((cur.Name ?? "").ReplaceLineEndings(" ").Trim());
                if (name.Length > 48) name = ClipUnicode(name, 47) + "…";
                bool? selected = null;
                try
                {
                    object selObj = el.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, ignoreDefaultValue: true);
                    if (selObj is bool b) selected = b;
                    else
                    {
                        object togObj = el.GetCachedPropertyValue(TogglePattern.ToggleStateProperty, ignoreDefaultValue: true);
                        if (togObj is ToggleState ts) selected = ts == ToggleState.On;
                    }
                }
                catch { }
                string val = "";
                try
                {
                    object valObj = el.GetCachedPropertyValue(ValuePattern.ValueProperty, ignoreDefaultValue: true);
                    if (valObj is string vs && vs.Length > 0)
                    {
                        val = PrivacyRedactor.RedactText(vs.ReplaceLineEndings(" ").Trim());
                        if (val.Length > 32) val = ClipUnicode(val, 31) + "…";
                    }
                }
                catch { }
                return (true, name, selected, cur.IsEnabled, val);
            }
            catch (OperationCanceledException) { throw; }
            catch { return (false, "", (bool?)null, false, ""); }
        }, 80, ct).ConfigureAwait(false);
    }

    internal static async Task<string> TitleAsync(IntPtr foreground, CancellationToken ct = default)
    {
        if (PrivacyAppPolicy.IsForegroundSensitive(foreground)) return "";
        return await RunLaneAsync(foreground, t =>
        {
            t.ThrowIfCancellationRequested();
            try
            {
                if (GetForegroundWindow() != foreground || PrivacyAppPolicy.IsForegroundSensitive(foreground)) return "";
                AutomationElement root = AutomationElement.FromHandle(foreground);
                return root?.Current.Name ?? "";
            }
            catch (OperationCanceledException) { throw; }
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
        bool wantsTab = normalized.Contains("tab", StringComparison.Ordinal);
        bool wantsClose = normalized.Contains("close", StringComparison.Ordinal);
        int bestScore = 0;
        foreach (var el in items)
        {
            bool isInput = el.Type is "Edit" or "ComboBox";
            string query = isInput && editNormalized.Length > 0 ? editNormalized : normalized;
            string labelNorm = Normalize(el.Name);
            if (wantsTab && !wantsClose && (labelNorm == "close" || labelNorm.StartsWith("close ", StringComparison.Ordinal)))
                continue;
            int score = MatchLabelScore(labelNorm, query);
            if (score == 0) continue;
            if (el.Type == "Button") score += 10;
            if (el.Type == "TabItem")
            {
                if (wantsTab) score += 20;
                else score -= 25;
            }
            else if (wantsTab && labelNorm.Contains("tab", StringComparison.Ordinal))
                score -= 20;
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

    static bool ContainsIgnoreCase(string[] tokens, string value)
    {
        for (int i = 0; i < tokens.Length; i++)
            if (string.Equals(tokens[i], value, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool ContainsWholePhrase(string text, string phrase)
    {
        if (phrase.Length == 0 || phrase.Length > text.Length) return false;
        for (int i = 0; ; )
        {
            int idx = text.IndexOf(phrase, i, StringComparison.Ordinal);
            if (idx < 0) return false;
            bool leftOk = idx == 0 || char.IsWhiteSpace(text[idx - 1]);
            int end = idx + phrase.Length;
            bool rightOk = end == text.Length || char.IsWhiteSpace(text[end]);
            if (leftOk && rightOk) return true;
            i = idx + 1;
        }
    }

    static bool IsUnrequestedActionVerbSpan(ReadOnlySpan<char> t)
    {
        switch (t.Length)
        {
            case 5:
                return t.Equals("share", StringComparison.OrdinalIgnoreCase) || t.Equals("setup", StringComparison.OrdinalIgnoreCase) ||
                       t.Equals("store", StringComparison.OrdinalIgnoreCase) || t.Equals("reset", StringComparison.OrdinalIgnoreCase);
            case 6:
                return t.Equals("remove", StringComparison.OrdinalIgnoreCase) || t.Equals("update", StringComparison.OrdinalIgnoreCase);
            case 7:
                return t.Equals("install", StringComparison.OrdinalIgnoreCase) || t.Equals("restart", StringComparison.OrdinalIgnoreCase);
            case 8:
                return t.Equals("download", StringComparison.OrdinalIgnoreCase) || t.Equals("bookmark", StringComparison.OrdinalIgnoreCase);
            case 9:
                return t.Equals("uninstall", StringComparison.OrdinalIgnoreCase) || t.Equals("extension", StringComparison.OrdinalIgnoreCase);
            default:
                return false;
        }
    }

    static bool IsLabelStopWord(ReadOnlySpan<char> w) => w.Length switch
    {
        2 => w.SequenceEqual("on"),
        3 => w.SequenceEqual("the") || w.SequenceEqual("app"),
        4 => w.SequenceEqual("icon") || w.SequenceEqual("my"),
        6 => w.SequenceEqual("button") || w.SequenceEqual("window"),
        7 => w.SequenceEqual("browser"),
        _ => false
    };

    static bool ContainsWholePhraseSpan(ReadOnlySpan<char> text, ReadOnlySpan<char> phrase)
    {
        if (phrase.Length == 0 || phrase.Length > text.Length) return false;
        int i = 0;
        while (i <= text.Length - phrase.Length)
        {
            int idx = text[i..].IndexOf(phrase, StringComparison.Ordinal);
            if (idx < 0) return false;
            idx += i;
            bool leftOk = idx == 0 || char.IsWhiteSpace(text[idx - 1]);
            int end = idx + phrase.Length;
            bool rightOk = end == text.Length || char.IsWhiteSpace(text[end]);
            if (leftOk && rightOk) return true;
            i = idx + 1;
        }
        return false;
    }

    static int DistanceSpan(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.SequenceEqual(b)) return 0;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        if (b.Length > a.Length) { var tmp0 = a; a = b; b = tmp0; }
        int len = b.Length + 1;
        Span<int> prev = len <= 65 ? stackalloc int[len] : new int[len];
        Span<int> cur = len <= 65 ? stackalloc int[len] : new int[len];
        for (int j = 0; j < len; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            char ca = a[i - 1];
            for (int j = 1; j < len; j++)
            {
                int cost = ca == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            Span<int> swap = prev;
            prev = cur;
            cur = swap;
        }
        return prev[b.Length];
    }

    static int TokenizeSpans(ReadOnlySpan<char> s, Span<int> starts, Span<int> lens, out bool overflow)
    {
        overflow = false;
        int count = 0;
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && s[i] == ' ') i++;
            if (i >= s.Length) break;
            int start = i;
            while (i < s.Length && s[i] != ' ') i++;
            if (count >= starts.Length) { overflow = true; return 0; }
            starts[count] = start;
            lens[count] = i - start;
            count++;
        }
        return count;
    }

    internal static int MatchLabelScore(string label, string normalized)
    {
        if (string.IsNullOrEmpty(label) || string.IsNullOrEmpty(normalized)) return 0;
        if (label == normalized) return 100;
        ReadOnlySpan<char> labelSpan = label.AsSpan();
        ReadOnlySpan<char> normSpan = normalized.AsSpan();
        Span<int> wantStart = stackalloc int[24];
        Span<int> wantLen = stackalloc int[24];
        Span<int> labelStart = stackalloc int[32];
        Span<int> labelLen = stackalloc int[32];
        int wantCount = TokenizeSpans(normSpan, wantStart, wantLen, out bool wantOverflow);
        int labelCount = TokenizeSpans(labelSpan, labelStart, labelLen, out bool labelOverflow);
        if (wantOverflow || labelOverflow) return MatchLabelScoreSlow(label, normalized);
        if (wantCount == 0 || labelCount == 0) return 0;
        // Never let a generic target ("2048 board", "spotify") click an unrequested Install/Download/Uninstall/Reset button.
        for (int li = 0; li < labelCount; li++)
        {
            ReadOnlySpan<char> lt = labelSpan.Slice(labelStart[li], labelLen[li]);
            if (!IsUnrequestedActionVerbSpan(lt)) continue;
            bool wanted = false;
            for (int wi = 0; wi < wantCount; wi++)
            {
                if (normSpan.Slice(wantStart[wi], wantLen[wi]).Equals(lt, StringComparison.OrdinalIgnoreCase))
                { wanted = true; break; }
            }
            if (!wanted) return 0;
        }
        // Require whole-word boundary (prevents "guess" matching "Leaderboard for OpenGuessr" or "play" matching a long page title).
        bool wholePhrase = ContainsWholePhraseSpan(labelSpan, normSpan);
        if (wholePhrase)
            return labelCount <= wantCount + 3 ? 68 : 48;
        if (label.Length >= 4 && normSpan.IndexOf(labelSpan, StringComparison.Ordinal) >= 0 &&
            label.Length * 2 >= normalized.Length && ContainsWholePhraseSpan(normSpan, labelSpan))
            return 65;
        int matched = 0, significant = 0;
        bool fuzzyUsed = false;
        for (int wi = 0; wi < wantCount; wi++)
        {
            ReadOnlySpan<char> w = normSpan.Slice(wantStart[wi], wantLen[wi]);
            if (IsLabelStopWord(w)) continue;
            significant++;
            for (int li = 0; li < labelCount; li++)
            {
                ReadOnlySpan<char> l = labelSpan.Slice(labelStart[li], labelLen[li]);
                // Never let tiny stop-words like "no" ("No internet access") match "notepad"!
                if (l.SequenceEqual(w) ||
                    (w.Length >= 4 && l.Length >= 4 && (l.StartsWith(w, StringComparison.Ordinal) || w.StartsWith(l, StringComparison.Ordinal))))
                {
                    matched++;
                    break;
                }
                // Match homophone / 1-char ASR slips (e.g. "zinc" <-> "zink") on exact UIA items.
                if (w.Length >= 4 && l.Length >= 4 && Math.Abs(w.Length - l.Length) <= (w.Length >= 6 ? 1 : 0) &&
                    DistanceSpan(w, l) == 1)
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

    static int MatchLabelScoreSlow(string label, string normalized)
    {
        string[] wantTokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] labelTokens = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (wantTokens.Length == 0 || labelTokens.Length == 0) return 0;
        foreach (string lt in labelTokens)
            if (UnrequestedActionVerbs.Contains(lt) && !ContainsIgnoreCase(wantTokens, lt))
                return 0;
        bool wholePhrase = ContainsWholePhrase(label, normalized);
        if (wholePhrase)
            return labelTokens.Length <= wantTokens.Length + 3 ? 68 : 48;
        if (label.Length >= 4 && normalized.Contains(label, StringComparison.Ordinal) && label.Length * 2 >= normalized.Length &&
            ContainsWholePhrase(normalized, label))
            return 65;
        int matched = 0, significant = 0;
        bool fuzzyUsed = false;
        foreach (string w in wantTokens)
        {
            if (w is "on" or "the" or "my" or "button" or "icon" or "app" or "window" or "browser") continue;
            significant++;
            foreach (string l in labelTokens)
            {
                if (l == w || (w.Length >= 4 && l.Length >= 4 && (l.StartsWith(w, StringComparison.Ordinal) || w.StartsWith(l, StringComparison.Ordinal))))
                {
                    matched++;
                    break;
                }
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
        return RunLaneAsync(IntPtr.Zero, t => FindShellCore(name.Trim(), t), 420, CancellationToken.None).GetAwaiter().GetResult();
    }

    internal static async Task<bool> ClickShellTargetAsync(string name, CancellationToken ct = default)
    {
        if (Actions.IsDryRun || Actions.ForegroundWindowOverride != null || Actions.OpenTargetOverride != null ||
            string.IsNullOrWhiteSpace(name) || IsHighRisk(name)) return false;
        ct.ThrowIfCancellationRequested();
        var hit = await RunLaneAsync(IntPtr.Zero, t => FindShellCore(name.Trim(), t), 420, ct).ConfigureAwait(false);
        if (hit == null) return false;
        ct.ThrowIfCancellationRequested();
        var vsSh = Actions.VirtualScreen;
        if (hit.Value.X < vsSh.Left || hit.Value.Y < vsSh.Top || hit.Value.X >= vsSh.Right || hit.Value.Y >= vsSh.Bottom)
            return false;
        if (AgentLoop.IsOnFeatherOrb(hit.Value.X, hit.Value.Y))
        {
            Overlay.I?.Widget?.StepAside(1200);
            await Task.Delay(18, ct).ConfigureAwait(false);
        }
        string safeShellName = PrivacyRedactor.RedactText(hit.Value.Name ?? "");
        Program.Log($"UiaBridge shell click '{safeShellName}' at ({hit.Value.X},{hit.Value.Y}) desktop={hit.Value.IsDesktop}");
        FeatherCursor.Pulse("Clicking " + PrivacyRedactor.RedactText(name.Trim()), 1100);
        Actions.GlideTo(hit.Value.X, hit.Value.Y, 130, ct);
        Actions.ClickAt(hit.Value.X, hit.Value.Y, false, hit.Value.IsDesktop ? 2 : 1, ct);
        return true;
    }

    static (string Name, int X, int Y, bool IsDesktop)? FindShellCore(string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string normalized = Normalize(target);
        if (normalized.Length == 0) return null;

        // 1. Always search Taskbar(s) FIRST (including secondary monitors) and return immediately if found.
        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar != IntPtr.Zero)
        {
            var tbHit = FindInRoot(taskbar, normalized, isDesktop: false, ct: ct);
            if (tbHit != null) return tbHit;
        }
        IntPtr secTray = IntPtr.Zero;
        while ((secTray = FindWindowEx(IntPtr.Zero, secTray, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
        {
            ct.ThrowIfCancellationRequested();
            var tbHit = FindInRoot(secTray, normalized, isDesktop: false, ct: ct);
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
            ct.ThrowIfCancellationRequested();
            var hit = FindInRoot(root, normalized, isDesktop: true, ct: ct);
            if (hit != null) { bestDesktop = hit; break; }
        }
        return bestDesktop;
    }

    static (string Name, int X, int Y, bool IsDesktop)? FindInRoot(IntPtr handle, string normalized, bool isDesktop, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AutomationElement root;
        try { root = AutomationElement.FromHandle(handle); } catch { return null; }
        if (root == null) return null;
        var cacheReq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.None };
        cacheReq.Add(AutomationElement.ControlTypeProperty);
        cacheReq.Add(AutomationElement.IsOffscreenProperty);
        cacheReq.Add(AutomationElement.IsEnabledProperty);
        cacheReq.Add(AutomationElement.IsPasswordProperty);
        cacheReq.Add(AutomationElement.NameProperty);
        cacheReq.Add(AutomationElement.BoundingRectangleProperty);
        AutomationElementCollection all;
        using (cacheReq.Activate())
        {
            try { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); } catch { return null; }
        }

        string bestName = null;
        int bestX = 0, bestY = 0, bestScore = 0;
        var vs = Actions.VirtualScreen;
        int count = Math.Min(all.Count, 300);
        for (int i = 0; i < count; i++)
        {
            if ((i & 15) == 0) ct.ThrowIfCancellationRequested();
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                var cur = e.Cached;
                if (cur.IsOffscreen || !cur.IsEnabled || cur.IsPassword) continue;
                var type = cur.ControlType;
                if (type != ControlType.Button && type != ControlType.ListItem && type != ControlType.MenuItem && type != ControlType.Hyperlink)
                    continue;
                string rawName = (cur.Name ?? "").Trim();
                int score = isDesktop
                    ? MatchLabelScore(Normalize(rawName), normalized)
                    : MatchShellLabelScore(rawName, normalized);
                if (score == 0) continue;
                System.Windows.Rect r = cur.BoundingRectangle;
                if (double.IsNaN(r.Width) || double.IsInfinity(r.Width) || r.Width < 4 || r.Height < 4) continue;
                int cx = (int)Math.Round(r.X + r.Width / 2), cy = (int)Math.Round(r.Y + r.Height / 2);
                if (cx < vs.Left || cy < vs.Top || cx >= vs.Right || cy >= vs.Bottom) continue;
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
        return (PrivacyRedactor.RedactText(bestName), bestX, bestY, isDesktop);
    }

    static readonly object TabTermsGate = new();
    static readonly Dictionary<IntPtr, (long Tick, string Title, string Terms)> TabTermsCache = new();
    static readonly HashSet<IntPtr> TabTermsInFlight = new();

    internal static void ScheduleBrowserTabTermsRefresh(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || Actions.ForegroundWindowOverride != null || !Actions.IsBrowserWindow(hwnd) ||
            PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return;
        long now = Environment.TickCount64;
        string title = ControlCacheTitle(hwnd);
        lock (TabTermsGate)
        {
            if (TabTermsCache.Count > 0)
            {
                var dead = new List<IntPtr>();
                foreach (var key in TabTermsCache.Keys)
                    if (!IsWindow(key)) dead.Add(key);
                foreach (var key in dead) TabTermsCache.Remove(key);
            }
            if (TabTermsInFlight.Contains(hwnd) || TabTermsInFlight.Count >= 2) return;
            if (TabTermsCache.TryGetValue(hwnd, out var entry) && now - entry.Tick < 2000 &&
                string.Equals(entry.Title, title, StringComparison.Ordinal)) return;
            TabTermsInFlight.Add(hwnd);
        }
        _ = RefreshBrowserTabTermsAsync(hwnd);
    }

    static async Task RefreshBrowserTabTermsAsync(IntPtr hwnd)
    {
        string joined = "";
        bool completed = false;
        string title = ControlCacheTitle(hwnd);
        try
        {
            var res = await RunLaneAsync(hwnd, t => ReadBrowserTabTermsCore(hwnd, t), 200, CancellationToken.None).ConfigureAwait(false);
            if (res != null) { joined = res; completed = true; }
        }
        catch { }
        finally
        {
            long doneTick = Environment.TickCount64;
            lock (TabTermsGate)
            {
                TabTermsInFlight.Remove(hwnd);
                if (completed && IsWindow(hwnd))
                {
                    if (!TabTermsCache.ContainsKey(hwnd) && TabTermsCache.Count >= 6)
                    {
                        IntPtr oldestKey = IntPtr.Zero;
                        long oldestTick = long.MaxValue;
                        foreach (var kv in TabTermsCache)
                            if (kv.Value.Tick < oldestTick) { oldestTick = kv.Value.Tick; oldestKey = kv.Key; }
                        if (oldestKey != IntPtr.Zero) TabTermsCache.Remove(oldestKey);
                    }
                    TabTermsCache[hwnd] = (doneTick, title, joined);
                }
            }
        }
    }

    static string ReadBrowserTabTermsCore(IntPtr fg, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsWindow(fg) || PrivacyAppPolicy.IsForegroundSensitive(fg)) return "";
        var root = AutomationElement.FromHandle(fg);
        if (root == null) return "";
        var cacheReq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.None };
        cacheReq.Add(AutomationElement.NameProperty);
        AutomationElementCollection tabs = null;
        using (cacheReq.Activate())
        {
            try
            {
                var strip = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tab));
                if (strip != null)
                    tabs = strip.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
            }
            catch { }
            ct.ThrowIfCancellationRequested();
            if (tabs == null || tabs.Count == 0)
            {
                try { tabs = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem)); }
                catch { return ""; }
            }
        }
        if (tabs == null) return "";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var terms = new List<string>(8);
        int totalLen = 0;
        int lim = Math.Min(tabs.Count, 14);
        for (int i = 0; i < lim && terms.Count < 8; i++)
        {
            ct.ThrowIfCancellationRequested();
            string raw = "";
            try { raw = (tabs[i].Cached.Name ?? "").Trim(); } catch { continue; }
            if (raw.Length < 2) continue;
            raw = StripTabStatusSuffix(raw.ReplaceLineEndings(" "));
            raw = PrivacyRedactor.RedactText(raw);
            if (raw.Contains("[REDACTED", StringComparison.OrdinalIgnoreCase)) continue;
            if (raw.Length > 40)
            {
                int cut = raw.LastIndexOf(' ', 39);
                raw = cut >= 8 ? raw[..cut].Trim() : ClipUnicode(raw, 40);
            }
            if (raw.Length < 2 || raw.Equals("New Tab", StringComparison.OrdinalIgnoreCase) || !seen.Add(raw)) continue;
            if (totalLen + raw.Length + 2 > 120) break;
            terms.Add(raw);
            totalLen += raw.Length + 2;
        }
        return string.Join(", ", terms);
    }

    internal static string GetOpenBrowserTabTerms()
    {
        try
        {
            if (Actions.ForegroundWindowOverride != null) return "";
            IntPtr fg = Actions.ForegroundWindow();
            if (fg == IntPtr.Zero || !Actions.IsBrowserWindow(fg) || PrivacyAppPolicy.IsForegroundSensitive(fg)) return "";
            long now = Environment.TickCount64;
            string cached = "";
            bool needsRefresh;
            if (!IsWindow(fg)) return "";
            string title = ControlCacheTitle(fg);
            lock (TabTermsGate)
            {
                if (TabTermsCache.TryGetValue(fg, out var entry) && string.Equals(entry.Title, title, StringComparison.Ordinal))
                {
                    cached = entry.Terms;
                    needsRefresh = now - entry.Tick >= 3000;
                }
                else needsRefresh = true;
            }
            // Non-blocking: return cached terms immediately (0 ms on Alt-Tab) and refresh on UiaLane in background.
            if (needsRefresh) ScheduleBrowserTabTermsRefresh(fg);
            return cached;
        }
        catch { return ""; }
    }

    static readonly System.Text.RegularExpressions.Regex TabStatusSuffixRx = new(
        @"\s+-\s+(?:Memory usage|High memory usage|Inactive|Discarded|Sleeping|Audio playing|Muted)\b.*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly System.Text.RegularExpressions.Regex BrowserSuffixRx = new(
        @"\s+-\s+(?:Brave|Google Chrome|Microsoft Edge|Mozilla Firefox|Arc|Vivaldi|Opera GX|Opera|Helium|Chromium)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly System.Text.RegularExpressions.Regex ActiveSuffixRx = new(
        @",\s*active\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly System.Text.RegularExpressions.Regex TabCountSuffixRx = new(
        @"(?:\s+-\s+|\s*\(\s*|\s*,\s*)(?:tab\s+)?\d+\s+(?:of|/)\s+\d+(?:\s+tabs?)?\s*\)?$|\s*[-,(]\s*\d+\s+tabs?\s*\)?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    static string StripTabStatusSuffix(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return "";
        string original = rawTitle.Trim();
        // Status/tab-count suffixes always carry one of '-', ',' or '('; skip regex work for plain titles.
        if (original.IndexOf('-') < 0 && original.IndexOf(',') < 0 && original.IndexOf('(') < 0) return original;
        string s = original;
        for (int pass = 0; pass < 3; pass++)
        {
            string before = s;
            s = TabStatusSuffixRx.Replace(s, "");
            s = BrowserSuffixRx.Replace(s, "");
            s = ActiveSuffixRx.Replace(s, "");
            s = TabCountSuffixRx.Replace(s, "");
            s = s.Trim();
            if (s == before) break;
        }
        // Never turn a real title into an empty string just because it ended in a status word.
        return s.Length > 0 ? s : original;
    }

    internal static int ScoreTabTitleMatch(string tabTitle, string query)
    {
        string cleanedRaw = StripTabStatusSuffix(tabTitle);
        string tNorm = Normalize(cleanedRaw);
        string qNorm = StripQueryStopWords(Normalize(query));
        if (tNorm.Length == 0 || qNorm.Length == 0) return 0;

        string rawLow = cleanedRaw.ToLowerInvariant();
        bool exactSiteSuffix = rawLow == qNorm || EndsWithSeparatorSuffix(rawLow, qNorm);
        if (qNorm.Length == 1)
            return exactSiteSuffix ? 125 : 0;
        if (exactSiteSuffix)
            return 130;

        string tCompact = tNorm.Replace(" ", "");
        string qCompact = qNorm.Replace(" ", "");
        if (tCompact.Contains(qCompact, StringComparison.Ordinal))
            return tCompact.StartsWith(qCompact, StringComparison.Ordinal) ? 120 : 100;

        string[] qAll = qNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int qCount = 0;
        for (int qi = 0; qi < qAll.Length; qi++)
            if (qAll[qi].Length >= 2) qCount++;
        string[] tToks = tNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (qCount == 0 || tToks.Length == 0) return 0;

        int exactTokHits = 0;
        for (int qi = 0; qi < qAll.Length; qi++)
        {
            string qt = qAll[qi];
            if (qt.Length < 2) continue;
            for (int ti = 0; ti < tToks.Length; ti++)
            {
                string tt = tToks[ti];
                if (tt.Equals(qt, StringComparison.Ordinal) || (qt.Length >= 4 && tt.StartsWith(qt, StringComparison.Ordinal)))
                {
                    exactTokHits++;
                    break;
                }
            }
        }
        if (exactTokHits == qCount) return 90;

        // Generic phonetic match against tab title words / joined title head (zero site hardcoding).
        string qSkel = Actions.PhoneticSkeleton(qCompact);
        int best = exactTokHits * 2 >= qCount && exactTokHits > 0 ? 55 : 0;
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

    static bool EndsWithSeparatorSuffix(string text, string suffix)
    {
        int extra = text.Length - suffix.Length;
        if (extra < 3) return false;
        if (!text.EndsWith(suffix, StringComparison.Ordinal)) return false;
        int sep = extra - 3;
        return text[sep] == ' ' && (text[sep + 1] == '-' || text[sep + 1] == '/' || text[sep + 1] == '|') && text[sep + 2] == ' ';
    }

    static string StripQueryStopWords(string normalized)
    {
        if (normalized.Length == 0) return "";
        var sb = new StringBuilder(normalized.Length);
        int start = 0;
        while (start < normalized.Length)
        {
            int sp = normalized.IndexOf(' ', start);
            int end = sp < 0 ? normalized.Length : sp;
            ReadOnlySpan<char> tok = normalized.AsSpan(start, end - start);
            if (tok.Length > 0 && !IsQueryStopWord(tok))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(tok);
            }
            if (sp < 0) break;
            start = sp + 1;
        }
        return sb.Length == normalized.Length ? normalized : sb.ToString();
    }

    static bool IsQueryStopWord(ReadOnlySpan<char> token)
    {
        switch (token.Length)
        {
            case 1: return token[0] == 'a';
            case 2: return (token[0] == 'm' && token[1] == 'y') || (token[0] == 'a' && token[1] == 'n');
            case 3: return (token[0] == 't' && token[1] == 'h' && token[2] == 'e') ||
                           (token[0] == 't' && token[1] == 'a' && token[2] == 'b');
            case 4: return token.SequenceEqual("this") || token.SequenceEqual("that") || token.SequenceEqual("page");
            case 5: return token.SequenceEqual("video");
            case 6: return token.SequenceEqual("stream");
            default: return false;
        }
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
        Span<int> dp = b.Length <= 128 ? stackalloc int[b.Length + 1] : new int[b.Length + 1];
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

    static AutomationElement FindBestBrowserTab(AutomationElement root, string query, int minScore, out string bestName, out int bestScore, CancellationToken ct, bool allowTies = false)
    {
        ct.ThrowIfCancellationRequested();
        bestName = "";
        bestScore = 0;
        var cacheReq = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        cacheReq.Add(AutomationElement.NameProperty);
        AutomationElement BestFrom(AutomationElementCollection tabs, out string hitName, out int hitScore, out int secondScore)
        {
            hitName = "";
            hitScore = 0;
            secondScore = 0;
            AutomationElement bestTab = null;
            for (int i = 0; i < Math.Min(tabs.Count, 40); i++)
            {
                ct.ThrowIfCancellationRequested();
                AutomationElement tab;
                try { tab = tabs[i]; } catch { continue; }
                if (tab == null) continue;
                string raw = "";
                try { raw = (tab.Cached.Name ?? "").Trim(); } catch { continue; }
                int sc = ScoreTabTitleMatch(raw, query);
                if (sc <= 0) continue;
                if (sc > hitScore) { secondScore = hitScore; hitScore = sc; bestTab = tab; hitName = raw; }
                else if (sc > secondScore) secondScore = sc;
            }
            if (bestTab == null || hitScore < minScore ||
                (!allowTies && ((hitScore < 100 && hitScore - secondScore < 10) || (hitScore >= 100 && secondScore == hitScore))))
                return null;
            return bestTab;
        }
        using (cacheReq.Activate())
        {
            AutomationElement bestTab = null;
            string bestN = "";
            int bestSc = 0;
            int bestSecond = 0;
            try
            {
                var strips = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tab));
                for (int s = 0; s < Math.Min(strips.Count, 6); s++)
                {
                    ct.ThrowIfCancellationRequested();
                    AutomationElementCollection stripTabs = null;
                    try { stripTabs = strips[s].FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem)); }
                    catch { continue; }
                    if (stripTabs == null || stripTabs.Count == 0) continue;
                    var hit = BestFrom(stripTabs, out string n, out int sc, out int second);
                    if (hit == null) continue;
                    if (sc > bestSc) { bestTab = hit; bestN = n; bestSc = sc; bestSecond = second; }
                    else if (sc == bestSc) bestSecond = Math.Max(bestSecond, sc);
                }
            }
            catch { }
            if (bestTab == null)
            {
                ct.ThrowIfCancellationRequested();
                AutomationElementCollection allTabs = null;
                try { allTabs = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem)); }
                catch { return null; }
                if (allTabs != null)
                {
                    var hit = BestFrom(allTabs, out string n, out int sc, out int second);
                    if (hit != null) { bestTab = hit; bestN = n; bestSc = sc; bestSecond = second; }
                }
            }
            if (bestTab == null || bestSc < minScore ||
                (!allowTies && ((bestSc < 100 && bestSc - bestSecond < 10) || (bestSc >= 100 && bestSecond == bestSc))))
                return null;
            bestName = bestN;
            bestScore = bestSc;
            return bestTab;
        }
    }

    const int TabSwitchPerWindowTimeoutMs = 700;
    const int TabSwitchTotalBudgetMs = 1100;

    internal static bool FocusAnyBrowserTabByName(string query, IntPtr preferredFg, out string focusedTitle)
    {
        focusedTitle = "";
        if (string.IsNullOrWhiteSpace(query)) return false;
        long deadline = Environment.TickCount64 + TabSwitchTotalBudgetMs;
        int Remaining() => (int)Math.Min(TabSwitchPerWindowTimeoutMs, deadline - Environment.TickCount64);
        if (preferredFg != IntPtr.Zero && Actions.IsBrowserWindow(preferredFg))
        {
            int remain = Remaining();
            if (remain < 40) return false;
            if (FocusBrowserTabByName(query, preferredFg, out focusedTitle, remain))
                return true;
        }
        foreach (IntPtr h in Actions.EnumVisibleBrowserWindows())
        {
            if (h == preferredFg) continue;
            int remain = Remaining();
            if (remain < 80) break;
            if (FocusBrowserTabByName(query, h, out focusedTitle, remain))
                return true;
        }
        return false;
    }

    internal static bool FocusBrowserTabByName(string query, IntPtr hwnd, out string focusedTitle)
        => FocusBrowserTabByName(query, hwnd, out focusedTitle, TabSwitchPerWindowTimeoutMs);

    static bool FocusBrowserTabByName(string query, IntPtr hwnd, out string focusedTitle, int timeoutMs)
    {
        focusedTitle = "";
        if (hwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(query) || !Actions.IsBrowserWindow(hwnd) ||
            PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return false;
        try
        {
            // Cross-process COM lookup and pattern calls run in the bounded lane so a hung provider cannot wedge the caller.
            var result = RunLaneAsync(hwnd, t => FocusBrowserTabCore(hwnd, query, t), timeoutMs, CancellationToken.None).GetAwaiter().GetResult();
            if (!result.ok) return false;
            focusedTitle = PrivacyRedactor.RedactText(result.title ?? "");
            return true;
        }
        catch { return false; }
    }

    static (bool ok, string title) FocusBrowserTabCore(IntPtr hwnd, string query, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (Actions.IsDryRun || !IsWindow(hwnd) || PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return (false, "");
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return (false, "");
            // Require >= 100 for open/focus tab switching so random weak matches never steal focus.
            var bestTab = FindBestBrowserTab(root, query, 100, out string bestName, out _, ct);
            if (bestTab == null) return (false, "");

            ct.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != hwnd && !Actions.ForceForegroundWindow(hwnd)) return (false, "");
            ct.ThrowIfCancellationRequested();
            if (GetForegroundWindow() != hwnd || PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return (false, "");
            if (bestTab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object spObj))
            {
                ct.ThrowIfCancellationRequested();
                ((SelectionItemPattern)spObj).Select();
                return (true, bestName);
            }
            if (bestTab.TryGetCurrentPattern(InvokePattern.Pattern, out object ipObj))
            {
                ct.ThrowIfCancellationRequested();
                ((InvokePattern)ipObj).Invoke();
                return (true, bestName);
            }
            return (false, "");
        }
        catch (OperationCanceledException) { throw; }
        catch { return (false, ""); }
    }

    internal static bool CloseAnyBrowserTabByName(string query, IntPtr preferredFg, out string closedTitle)
    {
        closedTitle = "";
        if (string.IsNullOrWhiteSpace(query)) return false;
        long deadline = Environment.TickCount64 + TabSwitchTotalBudgetMs;
        int Remaining() => (int)Math.Min(TabSwitchPerWindowTimeoutMs, deadline - Environment.TickCount64);
        if (preferredFg != IntPtr.Zero && Actions.IsBrowserWindow(preferredFg))
        {
            int remain = Remaining();
            if (remain < 40) return false;
            if (CloseBrowserTabByName(query, preferredFg, out closedTitle, remain))
                return true;
        }
        foreach (IntPtr h in Actions.EnumVisibleBrowserWindows())
        {
            if (h == preferredFg) continue;
            int remain = Remaining();
            if (remain < 80) break;
            if (CloseBrowserTabByName(query, h, out closedTitle, remain))
                return true;
        }
        return false;
    }

    internal static bool CloseBrowserTabByName(string query, IntPtr hwnd, out string closedTitle, bool allowTies = false)
        => CloseBrowserTabByName(query, hwnd, out closedTitle, TabSwitchPerWindowTimeoutMs, allowTies);

    static bool CloseBrowserTabByName(string query, IntPtr hwnd, out string closedTitle, int timeoutMs, bool allowTies = false)
    {
        closedTitle = "";
        if (hwnd == IntPtr.Zero || string.IsNullOrWhiteSpace(query) || !Actions.IsBrowserWindow(hwnd) ||
            PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return false;
        try
        {
            var result = RunLaneAsync(hwnd, t => CloseBrowserTabCore(hwnd, query, t, allowTies), timeoutMs, CancellationToken.None).GetAwaiter().GetResult();
            if (!result.ok) return false;
            closedTitle = PrivacyRedactor.RedactText(result.title ?? "");
            return true;
        }
        catch { return false; }
    }

    static (bool ok, string title) CloseBrowserTabCore(IntPtr hwnd, string query, CancellationToken ct, bool allowTies = false)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (Actions.IsDryRun || !IsWindow(hwnd) || PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return (false, "");
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null) return (false, "");
            var bestTab = FindBestBrowserTab(root, query, 90, out string bestName, out _, ct, allowTies);
            if (bestTab == null) return (false, "");

            // Prefer the tab's own Close button so background tabs close without disturbing the active tab.
            try
            {
                ct.ThrowIfCancellationRequested();
                var btnCache = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
                btnCache.Add(AutomationElement.NameProperty);
                btnCache.Add(AutomationElement.IsOffscreenProperty);
                btnCache.Add(AutomationElement.IsEnabledProperty);
                AutomationElementCollection btns;
                using (btnCache.Activate())
                    btns = bestTab.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                if (btns != null)
                {
                    int btnLim = Math.Min(btns.Count, 12);
                    for (int i = 0; i < btnLim; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Actions.IsDryRun || PrivacyAppPolicy.IsForegroundSensitive(hwnd) || !IsWindow(hwnd)) return (false, "");
                        string bn = "";
                        bool usable = false;
                        try
                        {
                            var bc = btns[i].Cached;
                            bn = (bc.Name ?? "").Trim();
                            usable = !bc.IsOffscreen && bc.IsEnabled;
                        }
                        catch { continue; }
                        if (!usable) continue;
                        if (bn.StartsWith("Close", StringComparison.OrdinalIgnoreCase) &&
                            btns[i].TryGetCurrentPattern(InvokePattern.Pattern, out object ipObj))
                        {
                            ct.ThrowIfCancellationRequested();
                            ((InvokePattern)ipObj).Invoke();
                            return (true, bestName);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            // Fallback: focus the owning browser window FIRST so ctrl+w can never close a tab/doc in another app.
            if (bestTab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object spObj))
            {
                ct.ThrowIfCancellationRequested();
                if (Actions.IsDryRun || PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return (false, "");
                if (!Actions.ForceForegroundWindow(hwnd) || GetForegroundWindow() != hwnd)
                    return (false, "");
                ct.ThrowIfCancellationRequested();
                var sp = (SelectionItemPattern)spObj;
                sp.Select();
                bool selected = false;
                for (int w = 0; w < 12; w++)
                {
                    ct.ThrowIfCancellationRequested();
                    try { if (sp.Current.IsSelected) { selected = true; break; } } catch { break; }
                    if (ct.WaitHandle.WaitOne(10)) throw new OperationCanceledException(ct);
                }
                if (!selected || GetForegroundWindow() != hwnd || Actions.IsDryRun || PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return (false, "");
                ct.ThrowIfCancellationRequested();
                Actions.PressKey("ctrl+w", ct);
                return (true, bestName);
            }
            return (false, "");
        }
        catch (OperationCanceledException) { throw; }
        catch { return (false, ""); }
    }

    static string ClipUnicode(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
        int cut = max;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    static string Normalize(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        bool nonAscii = false;
        for (int i = 0; i < s.Length; i++)
            if (s[i] > 127) { nonAscii = true; break; }
        if (nonAscii)
        {
            try { s = s.Normalize(System.Text.NormalizationForm.FormKC); }
            catch (ArgumentException) { }
            s = s.Trim().ToLowerInvariant();
        }
        int start = 0, end = s.Length;
        while (start < end && char.IsWhiteSpace(s[start])) start++;
        while (end > start && char.IsWhiteSpace(s[end - 1])) end--;
        if (start >= end) return "";
        char[] rented = null;
        Span<char> buf = stackalloc char[128];
        int len = end - start;
        if (len > 128)
        {
            rented = ArrayPool<char>.Shared.Rent(len);
            buf = rented;
        }
        int n = 0;
        bool space = false;
        for (int i = start; i < end; i++)
        {
            char c = s[i];
            if (!nonAscii && (uint)(c - 'A') <= 25) c = (char)(c | 32);
            if (char.IsLetterOrDigit(c))
            {
                buf[n++] = c;
                space = false;
            }
            else if (!space && n > 0)
            {
                buf[n++] = ' ';
                space = true;
            }
        }
        while (n > 0 && buf[n - 1] == ' ') n--;
        string result = new string(buf[..n]);
        if (rented != null) ArrayPool<char>.Shared.Return(rented);
        return result;
    }
}
