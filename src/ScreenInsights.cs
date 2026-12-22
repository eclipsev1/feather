// Adapted from yiss/parachute (Apache-2.0): ParachuteCore/ScreenInsights.swift.
using System.Drawing;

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
                if (p.ToLowerInvariant() is not ("up" or "down" or "left" or "right"))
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
        var notes = new List<string>(8);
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
            if (!InteractiveTypes.Contains(el.Type ?? "")) continue;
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
            numbers.Sort((a, b) => (a.r.Y + a.r.Height * 0.5).CompareTo(b.r.Y + b.r.Height * 0.5));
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
                var rowTexts = new List<string>(rows.Count);
                foreach (var row in rows)
                {
                    row.Sort((a, b) => (a.r.X + a.r.Width * 0.5).CompareTo(b.r.X + b.r.Width * 0.5));
                    rowTexts.Add(string.Join(" ", row.Select(n => $"[{n.id}]={n.val}@{(int)Math.Round(n.r.X + n.r.Width * 0.5 - originX)}")));
                }
                notes.Add("numbers by row (id=val@x): " + string.Join(" / ", rowTexts));
            }
        }

        // 3. Elements that moved or resized within the same window title.
        if (prev != null && prev.Count > 0 && string.Equals(curTitle ?? "", prevTitle ?? "", StringComparison.Ordinal))
        {
            var prevByRid = new Dictionary<string, Rectangle>(StringComparer.Ordinal);
            var prevByKey = new Dictionary<string, Rectangle>(StringComparer.OrdinalIgnoreCase);
            var prevKeyCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var pel in prev)
            {
                if (pel == null || pel.W <= 0 || pel.H <= 0) continue;
                var pr = new Rectangle(pel.X, pel.Y, pel.W, pel.H);
                if (pel.RuntimeId is { Length: > 0 })
                    prevByRid.TryAdd(string.Join('.', pel.RuntimeId), pr);
                string key = $"{pel.Type}|{(pel.Name ?? "").Trim()}";
                prevKeyCounts[key] = prevKeyCounts.GetValueOrDefault(key) + 1;
                prevByKey.TryAdd(key, pr);
            }
            var moved = new List<string>(10);
            foreach (var (id, el, r) in positioned)
            {
                if (moved.Count >= 10) break;
                Rectangle pr;
                bool matched = false;
                if (el.RuntimeId is { Length: > 0 } && prevByRid.TryGetValue(string.Join('.', el.RuntimeId), out pr))
                    matched = true;
                else
                {
                    string key = $"{el.Type}|{(el.Name ?? "").Trim()}";
                    if (prevKeyCounts.GetValueOrDefault(key) == 1 && prevByKey.TryGetValue(key, out pr))
                        matched = true;
                    else
                        continue;
                }
                if (matched && (Math.Abs(r.X - pr.X) > 2 || Math.Abs(r.Y - pr.Y) > 2 ||
                                Math.Abs(r.Width - pr.Width) > 2 || Math.Abs(r.Height - pr.Height) > 2))
                    moved.Add($"[{id}]");
            }
            if (moved.Count > 0)
                notes.Add("moved or resized: " + string.Join(" ", moved));
        }

        if (notes.Count == 0) return null;
        string joined = "[screen relationships] " + string.Join("; ", notes);
        return joined.Length > 420 ? joined[..417] + "..." : joined;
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
