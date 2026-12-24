// Adapted from yiss/parachute (Apache-2.0): ParachuteCore/ScreenInsights.swift.
using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>Compact spatial relationships from UIA trees plus nav-vs-write loop feedback guard.</summary>
internal static class ScreenInsights
{
    /// <summary>
    /// Tracks unchanged batches and identical repeated writes.
    /// Keeps stopping repeated writes even while unrelated video/animations change the screen,
    /// while allowing plain scroll/arrow navigation to repeat as long as the viewport moves.
    /// </summary>
    internal sealed class ActionFeedback
    {
        int _still;
        int _repeated;
        string _lastSig = "";

        internal int StillCount => _still;
        internal int RepeatCount => _repeated;
        internal bool ShouldPause => _still >= 6 || _repeated >= 5;

        internal void Reset()
        {
            _still = 0;
            _repeated = 0;
            _lastSig = "";
        }

        internal static bool IsNavigationAction(string action, string key)
        {
            if (string.Equals(action, "scroll", StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.Equals(action, "press", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrWhiteSpace(key)) return false;
            var parts = key.Split([' ', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) return false;
            foreach (string p in parts)
                if (p.ToLowerInvariant() is not ("up" or "down" or "left" or "right" or "pageup" or "pagedown"))
                    return false;
            return true;
        }

        internal string Observe(string batchSig, bool allNavigation, bool changed, bool observed)
        {
            if (changed) _still = 0;
            if (string.IsNullOrEmpty(batchSig)) return null;
            _repeated = string.Equals(batchSig, _lastSig, StringComparison.Ordinal) && !(changed && allNavigation)
                ? _repeated + 1
                : 1;
            _lastSig = batchSig;
            if (_repeated >= 3 && !allNavigation)
                return $"[action feedback] Identical action repeated {_repeated} times. Check the target and result before acting again.";
            if (changed) return null;
            _still++;
            string evidence = observed ? "No change detected" : "No comparable screen observation";
            return $"[action feedback] {evidence} after {_still} consecutive action batches. Check the current state. Do not retry an uncertain write.";
        }
    }

    sealed class IntArrayComparer : IEqualityComparer<int[]>
    {
        internal static readonly IntArrayComparer Instance = new();
        public bool Equals(int[] a, int[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return a.AsSpan().SequenceEqual(b);
        }
        public int GetHashCode(int[] obj)
        {
            if (obj == null) return 0;
            int h = 17;
            for (int i = 0; i < obj.Length; i++) h = h * 31 + obj[i];
            return h;
        }
    }

    readonly struct ElementKey : IEquatable<ElementKey>
    {
        readonly string _type;
        readonly string _name;
        internal ElementKey(string type, string name)
        {
            _type = type ?? "";
            _name = (name ?? "").Trim();
        }
        public bool Equals(ElementKey other) =>
            string.Equals(_type, other._type, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_name, other._name, StringComparison.OrdinalIgnoreCase);
        public override bool Equals(object obj) => obj is ElementKey k && Equals(k);
        public override int GetHashCode() => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(_type),
            StringComparer.OrdinalIgnoreCase.GetHashCode(_name));
    }

    static readonly Regex ErrorSignalRx = new(
        @"\b(?:error|failed|failure|invalid|denied|rejected|blocked|warning|alert|not\s+allowed|unavailable|couldn'?t|cannot|can'?t)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex ModalSignalRx = new(
        @"\b(?:dialog|modal|popup|pop-?up|alert|confirm|are\s+you\s+sure|cookie|consent|permission|allow|deny|update\s+available|restore\s+pages?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Generic gate walls: captcha, login/registration, consent/cookie, expired session.
    static readonly Regex WallSignalRx = new(
        @"\b(?:captcha|i'?m\s+not\s+a\s+robot|verify\s+(?:you(?:'?re|\s+are)\s+human|your\s+identity|your\s+email)|sign\s+in|log\s+in|login|sign\s+up|create\s+(?:an?\s+)?account|authentication\s+required|session\s+expired|two[- ]factor|2fa|verification\s+code|accept\s+(?:all\s+)?cookies|cookie\s+(?:banner|settings)|privacy\s+(?:consent|preferences)|age\s+verification)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Transient busy states that should be reported as loading instead of as a new control.
    static readonly Regex LoadingSignalRx = new(
        @"\b(?:loading|please\s+wait|connecting|reconnecting|signing\s+in|processing|fetching|initializing|starting\s+up|buffering)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Media playback cues: "1:23 / 4:56" progress labels and active-playback toggle labels.
    static readonly Regex MediaTimeRx = new(
        @"^\d{1,2}:\d{2}(?::\d{2})?\s*(?:/|of)\s*\d{1,2}:\d{2}(?::\d{2})?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex MediaToggleRx = new(
        @"^(?:pause|resume|unmute)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static bool IsModalRole(string type)
    {
        string t = (type ?? "").Trim().ToLowerInvariant();
        return t is "dialog" or "window" or "alert" or "popup";
    }

    static string ClipLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "";
        string s = label.Trim();
        if (s.Length > 28)
        {
            int cut = 27;
            if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
            s = s[..cut] + "…";
        }
        // Keep notes comma/semicolon-safe for compact prompt serialization.
        if (s.IndexOfAny([',', ';', '\r', '\n']) >= 0)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) sb.Append(c is ',' or ';' or '\r' or '\n' ? ' ' : c);
            s = sb.ToString().Trim();
        }
        return s;
    }

    // Prompt-safe label: withhold sensitive field names, mask secrets, then clip for compact serialization.
    static string PromptLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "";
        string s = label.Trim();
        if (AgentLoop.IsSensitiveFieldName(s)) return "";
        if (PrivacyRedactor.HasSecret(s)) return "[redacted]";
        return ClipLabel(s);
    }

    static readonly HashSet<string> InteractiveTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Hyperlink", "Link", "Edit", "TextField", "CheckBox"
    };

    /// <summary>Emit compact spatial context lost by flat UIA lists: duplicate peers, numeric rows, and moved/resized controls.</summary>
    internal static string Describe(
        IReadOnlyList<UiaBridge.ElementInfo> cur,
        IReadOnlyList<UiaBridge.ElementInfo> prev,
        string curTitle,
        string prevTitle,
        Rectangle windowRect)
    {
        if (cur == null || cur.Count == 0) return null;
        var notes = new List<string>(10);
        bool hasWin = windowRect.Width > 0 && windowRect.Height > 0;
        var positioned = new List<(int id, UiaBridge.ElementInfo el, Rectangle r)>(cur.Count);
        var labelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < cur.Count; i++)
        {
            var el = cur[i];
            if (el == null || el.W <= 0 || el.H <= 0) continue;
            var r = new Rectangle(el.X, el.Y, el.W, el.H);
            if (hasWin && !r.IntersectsWith(windowRect)) continue;
            positioned.Add((i + 1, el, r));
            string lbl = (el.Name ?? "").Trim();
            if (lbl.Length > 0) labelCounts[lbl] = labelCounts.GetValueOrDefault(lbl) + 1;
        }

        // 1. Disambiguate duplicate interactive controls by nearest horizontal peer on the same row.
        foreach (var (id, el, r) in positioned)
        {
            if (notes.Count >= 6) break;
            if (!InteractiveTypes.Contains(el.Type ?? "") && !TargetResolver.IsInteractive(el.Type)) continue;
            string lbl = (el.Name ?? "").Trim();
            if (lbl.Length == 0 || labelCounts.GetValueOrDefault(lbl) <= 1) continue;
            double midY = r.Y + r.Height * 0.5;
            double midX = r.X + r.Width * 0.5;
            int peerId = -1;
            double peerMidX = 0;
            double bestDist = double.MaxValue;
            foreach (var (oid, oel, orRect) in positioned)
            {
                if (oid == id) continue;
                string olbl = (oel.Name ?? "").Trim();
                if (olbl.Length == 0 || string.Equals(olbl, lbl, StringComparison.OrdinalIgnoreCase)) continue;
                double oMidY = orRect.Y + orRect.Height * 0.5;
                double tolY = Math.Min(14.0, Math.Min(orRect.Height, r.Height) * 0.5);
                if (Math.Abs(oMidY - midY) > tolY) continue;
                if (!(orRect.Right <= r.Left || orRect.Left >= r.Right)) continue;
                double oMidX = orRect.X + orRect.Width * 0.5;
                double dist = Math.Abs(oMidX - midX);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    peerId = oid;
                    peerMidX = oMidX;
                }
            }
            if (peerId > 0)
                notes.Add($"[{id}] {(midX < peerMidX ? "left" : "right")} of [{peerId}] on same row");
        }

        // 2. Numeric row layout for grids, calculators, scorecards, and tables (3..36 integer labels).
        var numbers = new List<(int id, string val, Rectangle r)>();
        foreach (var item in positioned)
        {
            string lbl = (item.el.Name ?? "").Trim();
            if (lbl.Length is >= 1 and <= 8 && int.TryParse(lbl, out _))
                numbers.Add((item.id, lbl, item.r));
        }
        if (numbers.Count is >= 3 and <= 36)
        {
            numbers.Sort(static (a, b) => (a.r.Y + a.r.Height * 0.5).CompareTo(b.r.Y + b.r.Height * 0.5));
            var rows = new List<List<(int id, string val, Rectangle r)>>();
            foreach (var num in numbers)
            {
                double cy = num.r.Y + num.r.Height * 0.5;
                if (rows.Count > 0)
                {
                    var first = rows[^1][0];
                    double fy = first.r.Y + first.r.Height * 0.5;
                    if (cy - fy <= Math.Min(16.0, first.r.Height * 0.5))
                    {
                        rows[^1].Add(num);
                        continue;
                    }
                }
                rows.Add(new List<(int, string, Rectangle)> { num });
            }
            if (rows.Count > 1 && rows.Any(row => row.Count > 1))
            {
                int originX = hasWin ? windowRect.Left : Actions.VirtualScreen.Left;
                var rowSb = new StringBuilder(96);
                for (int ri = 0; ri < rows.Count; ri++)
                {
                    var row = rows[ri];
                    row.Sort(static (a, b) => (a.r.X + a.r.Width * 0.5).CompareTo(b.r.X + b.r.Width * 0.5));
                    if (ri > 0) rowSb.Append(" / ");
                    for (int ci = 0; ci < row.Count; ci++)
                    {
                        if (ci > 0) rowSb.Append(' ');
                        var n = row[ci];
                        rowSb.Append('[').Append(n.id).Append("]=").Append(n.val).Append('@')
                             .Append((int)Math.Round(n.r.X + n.r.Width * 0.5 - originX));
                    }
                }
                notes.Add("numbers by row (id=val@x): " + rowSb.ToString());
            }
        }

        // 3. Same-window deltas: moved/resized controls plus crisp appeared/error/enabled/focus signals.
        if (prev != null && prev.Count > 0 && string.Equals(curTitle ?? "", prevTitle ?? "", StringComparison.Ordinal))
        {
            var prevByRid = new Dictionary<int[], UiaBridge.ElementInfo>(IntArrayComparer.Instance);
            var prevByKey = new Dictionary<ElementKey, UiaBridge.ElementInfo>();
            var prevKeyCounts = new Dictionary<ElementKey, int>();
            foreach (var pel in prev)
            {
                if (pel == null || pel.W <= 0 || pel.H <= 0) continue;
                if (pel.RuntimeId is { Length: > 0 })
                    prevByRid.TryAdd(pel.RuntimeId, pel);
                var key = new ElementKey(pel.Type, pel.Name);
                prevKeyCounts[key] = prevKeyCounts.GetValueOrDefault(key) + 1;
                prevByKey.TryAdd(key, pel);
            }
            // A key-based match is only safe when the key is unique in both frames; otherwise a second
            // identical current control would be mistaken for the previous one and never reported as appeared.
            var curKeyCounts = new Dictionary<ElementKey, int>();
            foreach (var (_, cel, _) in positioned)
            {
                var ck = new ElementKey(cel.Type, cel.Name);
                curKeyCounts[ck] = curKeyCounts.GetValueOrDefault(ck) + 1;
            }
            var moved = new List<string>(10);
            var appeared = new List<string>(4);
            var errors = new List<string>(3);
            var walls = new List<string>(2);
            var loading = new List<string>(2);
            var media = new List<string>(2);
            var enabledNow = new List<string>(3);
            var focusNow = new List<string>(3);
            foreach (var (id, el, r) in positioned)
            {
                UiaBridge.ElementInfo pel = null;
                bool matched = false;
                if (el.RuntimeId is { Length: > 0 } && prevByRid.TryGetValue(el.RuntimeId, out pel))
                    matched = true;
                else
                {
                    var key = new ElementKey(el.Type, el.Name);
                    if (prevKeyCounts.GetValueOrDefault(key) == 1 && curKeyCounts.GetValueOrDefault(key) == 1 &&
                        prevByKey.TryGetValue(key, out pel))
                        matched = true;
                }
                if (!matched)
                {
                    string lbl = (el.Name ?? "").Trim();
                    string typeName = el.Type ?? "";
                    bool sensitive = lbl.Length > 0 && AgentLoop.IsSensitiveFieldName(lbl);
                    bool looksError = lbl.Length > 0 && !sensitive && ErrorSignalRx.IsMatch(lbl);
                    bool looksWall = lbl.Length > 0 && !sensitive && WallSignalRx.IsMatch(lbl);
                    bool looksLoading = typeName.Equals("ProgressBar", StringComparison.OrdinalIgnoreCase) ||
                                        (lbl.Length > 0 && !sensitive && LoadingSignalRx.IsMatch(lbl));
                    bool looksMedia = lbl.Length > 0 && !sensitive && (MediaTimeRx.IsMatch(lbl) || MediaToggleRx.IsMatch(lbl));
                    bool looksModal = IsModalRole(typeName) || (lbl.Length > 0 && !sensitive && ModalSignalRx.IsMatch(lbl));
                    bool interactive = InteractiveTypes.Contains(typeName) || TargetResolver.IsInteractive(typeName);
                    string shownLabel = lbl.Length > 0 && !sensitive ? PromptLabel(lbl) : "";
                    if (looksError)
                    {
                        if (errors.Count < 3) errors.Add($"[{id}] '{shownLabel}'");
                    }
                    else if (looksWall)
                    {
                        if (walls.Count < 2) walls.Add($"[{id}] '{shownLabel}'");
                    }
                    else if (looksLoading)
                    {
                        if (loading.Count < 2)
                            loading.Add(shownLabel.Length > 0 ? $"[{id}] '{shownLabel}'" : $"[{id}] ({(typeName.Length > 0 ? typeName : "control")})");
                    }
                    else if (looksMedia)
                    {
                        if (media.Count < 2) media.Add($"[{id}] '{shownLabel}'");
                    }
                    else if ((interactive || looksModal) && appeared.Count < 4)
                    {
                        string shown = shownLabel.Length > 0 ? $"'{shownLabel}'" : $"({(typeName.Length > 0 ? typeName : "control")})";
                        appeared.Add($"[{id}] {shown}{(looksModal ? " (modal)" : "")}");
                    }
                    continue;
                }
                if (moved.Count < 10 && (Math.Abs(r.X - pel.X) > 2 || Math.Abs(r.Y - pel.Y) > 2 ||
                                        Math.Abs(r.Width - pel.W) > 2 || Math.Abs(r.Height - pel.H) > 2))
                    moved.Add($"[{id}]");
                if (!pel.Enabled && el.Enabled && enabledNow.Count < 3)
                {
                    string nl = PromptLabel((el.Name ?? "").Trim());
                    if (nl.Length > 0) enabledNow.Add($"[{id}] '{nl}'");
                }
                if (el.Selected == true && pel.Selected != true && focusNow.Count < 3)
                {
                    string fl = PromptLabel((el.Name ?? "").Trim());
                    if (fl.Length > 0) focusNow.Add($"[{id}] '{fl}'");
                }
            }
            if (moved.Count > 0)
                notes.Add("moved or resized: " + string.Join(" ", moved));
            if (appeared.Count > 0)
                notes.Add("appeared: " + string.Join(", ", appeared));
            if (errors.Count > 0)
                notes.Add("error: " + string.Join(", ", errors));
            if (walls.Count > 0)
                notes.Add("wall: " + string.Join(", ", walls));
            if (loading.Count > 0)
                notes.Add("loading: " + string.Join(", ", loading));
            if (media.Count > 0)
                notes.Add("media: " + string.Join(", ", media));
            if (enabledNow.Count > 0)
                notes.Add("enabled: " + string.Join(", ", enabledNow));
            if (focusNow.Count > 0)
                notes.Add("focus: " + string.Join(", ", focusNow));
        }

        if (notes.Count == 0) return null;
        string joined = "[screen relationships] " + string.Join("; ", notes);
        if (joined.Length <= 420) return joined;
        int cut = 417;
        if (cut > 0 && char.IsHighSurrogate(joined[cut - 1])) cut--;
        return joined[..cut] + "...";
    }

    /// <summary>
    /// Maps a normalized [0..1000] screen-change region (e.g. from ScreenHistory.TryGetRecentChangeRegion)
    /// onto UIA elements whose centers fall inside it, producing compact labels for "what changed?" grounding.
    /// </summary>
    internal static string DescribeElementsInNormalizedRegion(
        Rectangle normRegion, IReadOnlyList<UiaBridge.ElementInfo> elements, Rectangle virtualScreen, int maxLabels = 4)
    {
        if (elements == null || elements.Count == 0 || maxLabels <= 0 ||
            normRegion.Width <= 0 || normRegion.Height <= 0 ||
            virtualScreen.Width <= 0 || virtualScreen.Height <= 0)
            return "";
        int nx0 = Math.Clamp(normRegion.X, 0, 1000);
        int ny0 = Math.Clamp(normRegion.Y, 0, 1000);
        int nx1 = Math.Clamp(normRegion.X + normRegion.Width, 0, 1000);
        int ny1 = Math.Clamp(normRegion.Y + normRegion.Height, 0, 1000);
        if (nx1 <= nx0 || ny1 <= ny0) return "";
        double x0 = virtualScreen.Left + nx0 * virtualScreen.Width / 1000.0;
        double y0 = virtualScreen.Top + ny0 * virtualScreen.Height / 1000.0;
        double x1 = virtualScreen.Left + nx1 * virtualScreen.Width / 1000.0;
        double y1 = virtualScreen.Top + ny1 * virtualScreen.Height / 1000.0;
        var labels = new List<string>(maxLabels);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in elements)
        {
            if (el == null || el.W <= 0 || el.H <= 0) continue;
            string lbl = (el.Name ?? "").Trim();
            if (lbl.Length == 0) continue;
            double cx = el.X + el.W / 2.0;
            double cy = el.Y + el.H / 2.0;
            if (cx < x0 || cx > x1 || cy < y0 || cy > y1) continue;
            string clipped = PromptLabel(lbl);
            if (clipped.Length == 0 || !seen.Add(clipped)) continue;
            labels.Add(clipped);
            if (labels.Count >= maxLabels) break;
        }
        return labels.Count == 0 ? "" : "changed near: " + string.Join(", ", labels);
    }

    /// <summary>Detects alternating drag-pan (horizontal or vertical) or zoom-in/out thrashing (A -> B -> A -> B).</summary>
    internal sealed class OscillationGuard
    {
        readonly List<int> _dragX = new(6);
        readonly List<int> _dragY = new(6);
        readonly List<int> _zoomDir = new(6);

        internal void Reset() { _dragX.Clear(); _dragY.Clear(); _zoomDir.Clear(); }
        internal void RecordDrag(int dx, int dy = 0)
        {
            if (Math.Abs(dx) >= 30)
            {
                _dragX.Add(dx > 0 ? 1 : -1);
                if (_dragX.Count > 5) _dragX.RemoveAt(0);
            }
            if (Math.Abs(dy) >= 30)
            {
                _dragY.Add(dy > 0 ? 1 : -1);
                if (_dragY.Count > 5) _dragY.RemoveAt(0);
            }
        }
        internal void RecordZoom(bool zoomIn)
        {
            _zoomDir.Add(zoomIn ? 1 : -1);
            if (_zoomDir.Count > 5) _zoomDir.RemoveAt(0);
        }

        internal string Warning()
        {
            if (CountReversals(_dragX) >= 2 || CountReversals(_dragY) >= 2)
                return "[oscillation guard] Drag direction flipped back and forth repeatedly. Stop panning blindly — inspect current labels, zoom out once to overview, or drag decisively in one direction.";
            if (CountReversals(_zoomDir) >= 2)
                return "[oscillation guard] Zoom reversed in/out repeatedly. Stop oscillating — pick one zoom level, verify target coordinates with find_place if needed, then place and submit.";
            return null;
        }

        static int CountReversals(List<int> seq)
        {
            int rev = 0;
            for (int i = 1; i < seq.Count; i++)
                if (seq[i] != seq[i - 1]) rev++;
            return rev;
        }
    }
}
