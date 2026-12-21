using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Pure late-bound UIA target resolver and near-miss click snapper (ported from MIT-licensed Benson's TargetResolver).
/// Matches elements by label, optional role synonym, and proximity to an anchor label, reporting ambiguity ties.
/// </summary>
internal static class TargetResolver
{
    internal sealed record Match(UiaBridge.ElementInfo Element, int Score, int Ties);

    internal const int MinimumScore = 40;

    static readonly HashSet<string> InteractiveRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "button", "link", "hyperlink", "checkbox", "radiobutton", "popupbutton", "menubutton", "menuitem",
        "menubaritem", "edit", "textfield", "textarea", "searchfield", "combobox", "switch", "slider",
        "tab", "tabitem", "tabbutton", "listItem", "dataitem", "treeitem", "cell", "row", "toolbarbutton", "splitbutton"
    };

    static readonly Dictionary<string, string[]> RoleSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["button"] = ["button", "splitbutton", "menubutton", "popupbutton", "toolbarbutton", "tabbutton"],
        ["link"] = ["hyperlink", "link"],
        ["field"] = ["edit", "textfield", "textarea", "searchfield", "combobox"],
        ["input"] = ["edit", "textfield", "textarea", "searchfield", "combobox"],
        ["edit"] = ["edit", "textfield", "textarea", "searchfield", "combobox"],
        ["search"] = ["edit", "searchfield", "combobox"],
        ["checkbox"] = ["checkbox", "switch"],
        ["switch"] = ["switch", "checkbox"],
        ["toggle"] = ["switch", "checkbox"],
        ["radio"] = ["radiobutton"],
        ["tab"] = ["tabitem", "tab", "tabbutton", "radiobutton"],
        ["menu"] = ["menuitem", "menubutton", "menubaritem", "popupbutton"],
        ["menuitem"] = ["menuitem"],
        ["row"] = ["listitem", "dataitem", "treeitem", "row", "cell"],
        ["slider"] = ["slider"]
    };

    static string NormRole(string role) =>
        new string((role ?? "").Where(char.IsLetter).ToArray()).ToLowerInvariant();

    static readonly HashSet<string> GenericUiWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "this", "that", "and", "for", "with", "from", "into", "button", "link", "tab", "icon",
        "click", "select", "dropdown", "box", "sidebar", "menu", "bar", "page", "in", "on", "of", "to",
        "option", "options", "more", "setting", "settings", "tool", "tools", "action", "actions",
        "show", "hide", "view", "other", "extra", "panel", "dialog", "control", "section"
    };

    static string[] SignificantTokens(string text) =>
        Regex.Matches((text ?? "").ToLowerInvariant(), @"[a-z0-9]{2,}")
            .Select(m => m.Value)
            .Where(w => !GenericUiWords.Contains(w))
            .ToArray();

    static string NormText(string text) =>
        Regex.Replace((text ?? "").ToLowerInvariant(), @"\s+", " ").Trim(' ', '.', ':', '…');

    internal static bool IsInteractive(string role) => InteractiveRoles.Contains(NormRole(role));

    static bool ContainsWholeWords(string needle, string haystack)
    {
        if (needle.Length == 0) return false;
        int idx = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(haystack[idx - 1]);
            int end = idx + needle.Length;
            bool rightOk = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk) return true;
            idx = haystack.IndexOf(needle, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }

    internal static int TextScore(string label, string candidate)
    {
        string want = NormText(label);
        string have = NormText(candidate);
        if (want.Length == 0 || have.Length == 0) return 0;
        if (want == have) return 100;
        if (have.StartsWith(want, StringComparison.Ordinal)) return 70;
        if (ContainsWholeWords(want, have)) return 55;
        if (have.Contains(want, StringComparison.Ordinal)) return 40;
        if (have.Length >= 3 && ContainsWholeWords(have, want)) return 35;
        return 0;
    }

    static bool RoleMatches(string wanted, UiaBridge.ElementInfo el)
    {
        string want = NormRole(wanted);
        if (want.Length == 0) return true;
        string have = NormRole(el.Type);
        if (have == want || have.Contains(want, StringComparison.Ordinal)) return true;
        return RoleSynonyms.TryGetValue(want, out var syns) && syns.Contains(have);
    }

    static (double x, double y) Center(UiaBridge.ElementInfo el) => (el.X + el.W / 2.0, el.Y + el.H / 2.0);

    internal static Match BestMatch(string label, string role, string near, List<UiaBridge.ElementInfo> elements)
    {
        if (elements == null || elements.Count == 0 || string.IsNullOrWhiteSpace(label)) return null;
        string wantedRole = (role ?? "").Trim();
        string nearText = (near ?? "").Trim();

        (double x, double y)? anchor = null;
        if (nearText.Length > 0)
        {
            int bestAnchor = 0;
            foreach (var el in elements)
            {
                int s = TextScore(nearText, el.Name);
                if (s > bestAnchor) { bestAnchor = s; anchor = Center(el); }
            }
            if (bestAnchor < MinimumScore) anchor = null;
        }

        // MIT Echo resolve.py rule: when matching controls tie between browser chrome and page content, prefer in-page.
        var docs = elements.Where(d => d.W > 0 && d.H > 0 && NormRole(d.Type) is "document" or "axwebarea" or "webarea").ToList();
        bool InPage(UiaBridge.ElementInfo el)
        {
            if (docs.Count == 0 || NormRole(el.Type) is "document" or "axwebarea" or "webarea") return false;
            var c = Center(el);
            return docs.Any(d => c.x >= d.X && c.x <= d.X + d.W && c.y >= d.Y && c.y <= d.Y + d.H);
        }

        string[] significantWant = SignificantTokens(label);
        var scored = new List<(UiaBridge.ElementInfo el, int score)>();
        foreach (var el in elements)
        {
            if (el.W <= 0 || el.H <= 0) continue;
            int score = TextScore(label, el.Name);
            if (score < MinimumScore - 5) continue;
            // MIT Echo resolve.py rule: generic qualifiers ("options", "settings", "more") must never carry a partial match alone.
            if (score < 100 && significantWant.Length > 0)
            {
                string candLow = (el.Name ?? "").ToLowerInvariant();
                if (!significantWant.Any(t => ContainsWholeWords(t, candLow))) continue;
            }
            if (wantedRole.Length > 0) score += RoleMatches(wantedRole, el) ? 15 : -25;
            else if (IsInteractive(el.Type)) score += 5;
            if (!el.Enabled) score -= 30;
            if (InPage(el)) score += 4;
            if (anchor is (double ax, double ay))
            {
                var c = Center(el);
                double d = Math.Sqrt((c.x - ax) * (c.x - ax) + (c.y - ay) * (c.y - ay));
                score += Math.Max(0, 30 - (int)(d / 20.0));
            }
            if (score >= MinimumScore) scored.Add((el, score));
        }
        if (scored.Count == 0) return null;
        scored.Sort((a, b) =>
        {
            int cmp = b.score.CompareTo(a.score);
            if (cmp != 0) return cmp;
            cmp = a.el.Y.CompareTo(b.el.Y);
            return cmp != 0 ? cmp : a.el.X.CompareTo(b.el.X);
        });
        var best = scored[0];
        int ties = 0;
        for (int i = 1; i < scored.Count; i++)
            if (scored[i].score == best.score) ties++;
        return new Match(best.el, best.score, ties);
    }

    /// <summary>
    /// Nudge a near-miss pixel click onto the closest matching interactive UIA control center.
    /// Tight tolerance snaps unconditionally; wider tolerance (up to ~42px) snaps only when the element name matches <paramref name="targetHint"/>.
    /// </summary>
    internal static (UiaBridge.ElementInfo Element, int X, int Y, double Distance)? SnapTarget(
        int x, int y, List<UiaBridge.ElementInfo> elements, int tolerance = 14, string targetHint = "", int namedTolerance = 42)
    {
        if (elements == null || elements.Count == 0) return null;
        string[] hintTokens = string.IsNullOrWhiteSpace(targetHint) ? [] : SignificantTokens(targetHint);
        UiaBridge.ElementInfo bestEl = null;
        double bestDist = double.MaxValue;
        bool bestNamed = false;
        foreach (var el in elements)
        {
            if (el.W <= 0 || el.H <= 0 || !el.Enabled || !IsInteractive(el.Type)) continue;
            int right = el.X + el.W, bottom = el.Y + el.H;
            if (x >= el.X && x <= right && y >= el.Y && y <= bottom) return null;
            int dx = Math.Max(Math.Max(el.X - x, 0), x - right);
            int dy = Math.Max(Math.Max(el.Y - y, 0), y - bottom);
            double d = Math.Sqrt(dx * dx + dy * dy);
            string elLower = (el.Name ?? "").ToLowerInvariant();
            bool namedMatch = hintTokens.Length > 0 && elLower.Length > 0 && hintTokens.Any(t => elLower.Contains(t, StringComparison.Ordinal));
            int limit = namedMatch ? Math.Max(tolerance, namedTolerance) : tolerance;
            if (d <= limit && ((namedMatch && !bestNamed) || (namedMatch == bestNamed && d < bestDist)))
            {
                bestDist = d;
                bestEl = el;
                bestNamed = namedMatch;
            }
        }
        if (bestEl == null) return null;
        // Center-snap normal buttons/tabs/inputs so near-misses don't clip the outer 3px CSS border.
        if (bestEl.W <= 260 && bestEl.H <= 90)
            return (bestEl, bestEl.X + bestEl.W / 2, bestEl.Y + bestEl.H / 2, bestDist);
        int insetX = Math.Min(8, Math.Max(2, bestEl.W / 4));
        int insetY = Math.Min(8, Math.Max(2, bestEl.H / 4));
        int sx = Math.Clamp(x, bestEl.X + insetX, Math.Max(bestEl.X + insetX, bestEl.X + bestEl.W - insetX));
        int sy = Math.Clamp(y, bestEl.Y + insetY, Math.Max(bestEl.Y + insetY, bestEl.Y + bestEl.H - insetY));
        return (bestEl, sx, sy, bestDist);
    }
}
