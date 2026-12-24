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

    static readonly Regex DisambiguatingGoalRx = new(
        @"\b(?:first|second|third|fourth|fifth|last|next|previous|prev|left|right|top|bottom|upper|lower|middle|center|centre|corner|leftmost|rightmost|topmost|bottommost|nearest|closest|beside|above|below|under|near|inside|row|column|\d+(?:st|nd|rd|th))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex ClickModifierRx = new(
        @"\b(?:left|right)[\s-]*click(?:ing|s)?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>True when the goal itself supplies a spatial/ordinal hint that can disambiguate duplicate labels.</summary>
    internal static bool GoalHasDisambiguatingHint(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        // "right click" / "left click" are button modifiers, not spatial hints for duplicate controls.
        string cleaned = ClickModifierRx.Replace(goal, " ");
        return DisambiguatingGoalRx.IsMatch(cleaned);
    }

    /// <summary>
    /// True when the match is unsafe to click blindly: missing, or tied with another equal-scoring element
    /// while the goal carries no spatial/ordinal hint to pick the right duplicate.
    /// </summary>
    internal static bool IsAmbiguousMatch(Match m, string goal)
    {
        if (m == null || m.Element == null) return true;
        if (m.Ties <= 0) return false;
        return !GoalHasDisambiguatingHint(goal);
    }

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
        "show", "hide", "view", "other", "extra", "panel", "dialog", "control", "section",
        "video", "videos", "thumbnail", "thumbnails", "image", "images", "photo", "photos",
        "picture", "pictures", "clip", "clips", "media"
    };

    static readonly Regex SigTokenRx = new(@"[\p{L}\p{N}]{2,}", RegexOptions.Compiled);
    static readonly Regex StripSpatialRx = new(@"\s+\b(?:at|near|beside|next\s+to|below|above|under|inside|behind|to\s+the\s+(?:left|right)\s+of|right\s+of|left\s+of|(?:top|bottom)(?:-(?:left|right))?\s+of|(?:in|on)\s+(?:the\s+)?(?:top|bottom|left|right|upper|lower|center|corner))\b.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex NormTextRx = new(@"\s+", RegexOptions.Compiled);

    static string[] SignificantTokens(string text) =>
        SigTokenRx.Matches((text ?? "").ToLowerInvariant())
            .Select(m => m.Value)
            .Where(w => !GenericUiWords.Contains(w))
            .ToArray();

    internal static string StripSpatialClause(string text)
    {
        string s = (text ?? "").Trim();
        if (s.Length == 0) return s;
        // Drop trailing location qualifiers so anchor nouns never hijack target matching or role checks.
        string stripped = StripSpatialRx.Replace(s, "").Trim();
        return stripped.Length >= 2 ? stripped : s;
    }

    static string NormText(string text) =>
        NormTextRx.Replace((text ?? "").ToLowerInvariant(), " ").Trim(' ', '.', ':', '…');

    internal static bool IsInteractive(string role) => InteractiveRoles.Contains(NormRole(role));

    static bool ContainsWholeWords(string needle, string haystack)
    {
        if (string.IsNullOrEmpty(needle) || string.IsNullOrEmpty(haystack)) return false;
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
        if (have.StartsWith(want, StringComparison.Ordinal))
        {
            bool wordEnd = want.Length == have.Length || !char.IsLetterOrDigit(have[want.Length]);
            return wordEnd ? 75 : 48;
        }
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
        if (have == want) return true;
        if (RoleSynonyms.TryGetValue(want, out var syns)) return syns.Contains(have);
        return want.Length >= 4 && have.Contains(want, StringComparison.Ordinal);
    }

    static (double x, double y) Center(UiaBridge.ElementInfo el) => (el.X + el.W / 2.0, el.Y + el.H / 2.0);

    static long Area(UiaBridge.ElementInfo el) => (long)el.W * el.H;

    static bool PlausibleRect(UiaBridge.ElementInfo el)
    {
        if (el == null) return false;
        if (el.W <= 0 || el.H <= 0 || el.W > 20_000 || el.H > 20_000) return false;
        if (el.X is < -100_000 or > 100_000 || el.Y is < -100_000 or > 100_000) return false;
        long right = (long)el.X + el.W;
        long bottom = (long)el.Y + el.H;
        return right is > -200_000 and < 200_000 && bottom is > -200_000 and < 200_000;
    }

    static bool HasSecretName(UiaBridge.ElementInfo el) =>
        el != null && !string.IsNullOrEmpty(el.Name) && PrivacyRedactor.HasSecret(el.Name);

    /// <summary>
    /// Penalizes giant container/wrapper rects (document bodies, list rows, full-width panels) so duplicate
    /// labels resolve to the compact actionable control instead of the first DOM hit; rewards compact controls.
    /// </summary>
    static int ControlSizeAdjustment(UiaBridge.ElementInfo el)
    {
        long area = Area(el);
        int adj = 0;
        if (el.W > 700) adj -= Math.Min(24, (el.W - 700) / 50 + 1);
        if (el.H > 220) adj -= Math.Min(24, (el.H - 220) / 40 + 1);
        if (area > 160_000) adj -= 12;
        if (el.W <= 320 && el.H <= 100) adj += 6;
        return adj;
    }

    internal static Match BestMatch(string label, string role, string near, List<UiaBridge.ElementInfo> elements)
        => BestMatchDetailed(label, role, near, elements).Match;

    /// <summary>
    /// Strict match for background zero-cursor actions: rejects missing matches, equal-score ties,
    /// and close runner-up scores so a duplicate/ambiguous control is never acted on silently.
    /// </summary>
    internal static Match BestMatchUnique(string label, string role, string near, List<UiaBridge.ElementInfo> elements,
        int minScore = MinimumScore, int minMargin = MinimumUniqueMargin)
    {
        var (match, runnerUp) = BestMatchDetailed(label, role, near, elements);
        if (match?.Element == null) return null;
        if (match.Score < minScore) return null;
        if (match.Ties > 0 || IsAmbiguousMatch(match, "")) return null;
        if (runnerUp > 0 && match.Score - runnerUp < Math.Max(1, minMargin)) return null;
        return match;
    }

    internal const int MinimumUniqueMargin = 10;

    internal static (Match Match, int RunnerUpScore) BestMatchDetailed(string label, string role, string near, List<UiaBridge.ElementInfo> elements)
    {
        if (elements == null || elements.Count == 0 || string.IsNullOrWhiteSpace(label)) return (null, 0);
        string wantedRole = (role ?? "").Trim();
        string nearText = (near ?? "").Trim();

        (double x, double y)? anchor = null;
        if (nearText.Length > 0)
        {
            int bestAnchor = 0;
            long bestAnchorArea = long.MaxValue;
            foreach (var el in elements)
            {
                if (!PlausibleRect(el) || HasSecretName(el)) continue;
                int s = TextScore(nearText, el.Name);
                if (s == 0) continue;
                long area = Area(el);
                // Prefer the most compact element when duplicate anchor labels tie (e.g. repeated section headers).
                if (s > bestAnchor || (s == bestAnchor && area < bestAnchorArea))
                {
                    bestAnchor = s;
                    bestAnchorArea = area;
                    anchor = Center(el);
                }
            }
            if (bestAnchor < MinimumScore) anchor = null;
        }

        // MIT Echo resolve.py rule: when matching controls tie between browser chrome and page content, prefer in-page.
        var docs = elements.Where(d => PlausibleRect(d) && !HasSecretName(d) && NormRole(d.Type) is "document" or "axwebarea" or "webarea").ToList();
        bool InPage(UiaBridge.ElementInfo el)
        {
            if (docs.Count == 0 || NormRole(el.Type) is "document" or "axwebarea" or "webarea") return false;
            var c = Center(el);
            return docs.Any(d => c.x >= d.X && c.x <= d.X + d.W && c.y >= d.Y && c.y <= d.Y + d.H);
        }

        string[] significantWant = SignificantTokens(label);
        string wantNorm = NormText(label);
        var scored = new List<(UiaBridge.ElementInfo el, int score)>();
        foreach (var el in elements)
        {
            if (!PlausibleRect(el) || HasSecretName(el)) continue;
            int score = TextScore(label, el.Name);
            if (score < MinimumScore - 5) continue;
            // MIT Echo resolve.py rule: generic qualifiers ("options", "settings", "more") must never carry a partial match alone.
            if (score < 100)
            {
                if (significantWant.Length > 0)
                {
                    string candLow = (el.Name ?? "").ToLowerInvariant();
                    if (!significantWant.Any(t => ContainsWholeWords(t, candLow))) continue;
                }
                else if (wantNorm.Length > 0 && !string.Equals(wantNorm, NormText(el.Name), StringComparison.Ordinal))
                {
                    // A query made only of generic words ("video", "more options") must match exactly, never a near neighbor.
                    continue;
                }
            }
            if (wantedRole.Length > 0) score += RoleMatches(wantedRole, el) ? 15 : -25;
            else if (IsInteractive(el.Type)) score += 5;
            if (!el.Enabled) score -= 30;
            if (InPage(el)) score += 4;
            score += ControlSizeAdjustment(el);
            if (anchor is (double ax, double ay))
            {
                var c = Center(el);
                double d = Math.Sqrt((c.x - ax) * (c.x - ax) + (c.y - ay) * (c.y - ay));
                score += Math.Max(0, 30 - (int)(d / 20.0));
            }
            if (score >= MinimumScore) scored.Add((el, score));
        }
        if (scored.Count == 0) return (null, 0);
        double AnchorDist(UiaBridge.ElementInfo el)
        {
            if (anchor is not (double ax, double ay)) return 0;
            var c = Center(el);
            return Math.Sqrt((c.x - ax) * (c.x - ax) + (c.y - ay) * (c.y - ay));
        }
        scored.Sort((a, b) =>
        {
            int cmp = b.score.CompareTo(a.score);
            if (cmp != 0) return cmp;
            if (anchor != null)
            {
                cmp = AnchorDist(a.el).CompareTo(AnchorDist(b.el));
                if (cmp != 0) return cmp;
            }
            cmp = Area(a.el).CompareTo(Area(b.el));
            if (cmp != 0) return cmp;
            cmp = a.el.Y.CompareTo(b.el.Y);
            return cmp != 0 ? cmp : a.el.X.CompareTo(b.el.X);
        });
        var best = scored[0];
        int ties = 0;
        for (int i = 1; i < scored.Count; i++)
            if (scored[i].score == best.score) ties++;
        int runnerUp = scored.Count > 1 ? scored[1].score : 0;
        return (new Match(best.el, best.score, ties), runnerUp);
    }

    /// <summary>True when an element's label shares meaningful tokens (or sounds close) to the requested click target.</summary>
    internal static bool HintMatchesName(string targetHint, string elementName)
    {
        if (string.IsNullOrWhiteSpace(targetHint) || string.IsNullOrWhiteSpace(elementName)) return false;
        string stripped = StripSpatialClause(targetHint);
        string hintNorm = NormText(stripped);
        string elLower = NormText(elementName);
        if (hintNorm.Length == 0 || elLower.Length == 0) return false;
        if (string.Equals(elLower, hintNorm, StringComparison.Ordinal)) return true;
        string[] tokens = SignificantTokens(stripped);
        if (tokens.Length == 0) return false;
        int matched = 0;
        for (int i = 0; i < tokens.Length; i++)
            if (ContainsWholeWords(tokens[i], elLower)) matched++;
        if (matched > 0 && (matched == tokens.Length || matched * 2 >= tokens.Length)) return true;
        return SoundMatch.BestSpanLikeness(SoundMatch.NormalizeSpokenNumbers(stripped), elementName) >= 0.78;
    }

    internal static bool IsMismatchedNamedElement(string targetHint, string elementName)
    {
        if (string.IsNullOrWhiteSpace(targetHint) || string.IsNullOrWhiteSpace(elementName)) return false;
        string stripped = StripSpatialClause(targetHint);
        string[] tokens = SignificantTokens(stripped);
        if (tokens.Length == 0) return false;
        return !HintMatchesName(stripped, elementName);
    }

    /// <summary>
    /// Nudge a near-miss pixel click onto the closest matching interactive UIA control center.
    /// Tight tolerance snaps unconditionally; wider tolerance (up to ~42px) snaps only when the element name matches <paramref name="targetHint"/>.
    /// </summary>
    internal static (UiaBridge.ElementInfo Element, int X, int Y, double Distance)? SnapTarget(
        int x, int y, List<UiaBridge.ElementInfo> elements, int tolerance = 14, string targetHint = "", int namedTolerance = 42)
    {
        if (elements == null || elements.Count == 0) return null;
        string strippedHint = StripSpatialClause(targetHint);
        string hintNorm = NormText(strippedHint);
        string[] hintTokens = string.IsNullOrWhiteSpace(strippedHint) ? [] : SignificantTokens(strippedHint);
        UiaBridge.ElementInfo bestEl = null;
        double bestDist = double.MaxValue;
        int bestRank = -1;
        foreach (var el in elements)
        {
            if (!PlausibleRect(el) || !el.Enabled || !IsInteractive(el.Type) || HasSecretName(el)) continue;
            int right = el.X + el.W, bottom = el.Y + el.H;
            string elLower = NormText(el.Name);
            bool exactMatch = hintNorm.Length > 0 && string.Equals(elLower, hintNorm, StringComparison.Ordinal);
            int matchedTokens = 0;
            if (hintTokens.Length > 0 && elLower.Length > 0)
            {
                for (int ti = 0; ti < hintTokens.Length; ti++)
                    if (ContainsWholeWords(hintTokens[ti], elLower)) matchedTokens++;
            }
            bool namedMatch = exactMatch || (hintTokens.Length > 0 && matchedTokens > 0 &&
                                              (matchedTokens == hintTokens.Length || matchedTokens * 2 >= hintTokens.Length));
            // Only keep the click un-snapped when it already lands inside a compact control (or a matching named element).
            // Large wrapper rows/listitems must never block snapping to a specific button slightly offset inside them.
            if (x >= el.X && x <= right && y >= el.Y && y <= bottom)
            {
                if ((el.W <= 260 && el.H <= 90) || namedMatch) return null;
                continue;
            }
            long dx = Math.Max(Math.Max((long)el.X - x, 0L), (long)x - right);
            long dy = Math.Max(Math.Max((long)el.Y - y, 0L), (long)y - bottom);
            double d = Math.Sqrt((double)dx * dx + (double)dy * dy);
            int limit = namedMatch ? Math.Max(tolerance, namedTolerance) : tolerance;
            if (d <= limit)
            {
                int rank = exactMatch ? 2 : (namedMatch ? 1 : 0);
                bool better = false;
                if (rank > bestRank) better = true;
                else if (rank == bestRank)
                {
                    if (d < bestDist - 0.5) better = true;
                    else if (Math.Abs(d - bestDist) <= 0.5)
                    {
                        long area = Area(el);
                        long bestArea = bestEl == null ? long.MaxValue : Area(bestEl);
                        // Duplicate buttons at equal snap distance resolve to the tighter control.
                        if (area < bestArea) better = true;
                    }
                }
                if (better)
                {
                    bestDist = d;
                    bestEl = el;
                    bestRank = rank;
                }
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
