using System.Drawing;
using System.Globalization;

namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's CompletionCheck.
/// Checks an optional "expect" visible-text condition locally via UIA + Windows OCR (0 cloud tokens),
/// eliminating the extra pendingVerify cloud round-trip (~1.5 s saved per multi-step task).
/// Zero-regex bounded token matching keeps short expect values low-false-positive and fast.
/// </summary>
internal static class CompletionCheck
{
    // CJK scripts do not use spaces between words, so word-boundary matching must not reject a
    // valid substring match such as "北京" inside "北京市". Includes supplementary-plane kana and CJK Ext B-I.
    static bool IsCjkCodePoint(int cp) =>
        (cp >= 0x3040 && cp <= 0x30FF) ||
        (cp >= 0x3400 && cp <= 0x4DBF) ||
        (cp >= 0x4E00 && cp <= 0x9FFF) ||
        (cp >= 0xAC00 && cp <= 0xD7AF) ||
        (cp >= 0xF900 && cp <= 0xFAFF) ||
        (cp >= 0x1AFF0 && cp <= 0x1AFFF) || // Kana Extended-B
        (cp >= 0x1B000 && cp <= 0x1B16F) || // Kana Supplement / Extended-A / Small Kana Extension
        (cp >= 0x20000 && cp <= 0x2A6DF) || // CJK Unified Ideographs Extension B
        (cp >= 0x2A700 && cp <= 0x2B73F) || // Extension C
        (cp >= 0x2B740 && cp <= 0x2B81F) || // Extension D
        (cp >= 0x2B820 && cp <= 0x2CEAF) || // Extension E
        (cp >= 0x2CEB0 && cp <= 0x2EBEF) || // Extension F
        (cp >= 0x2EBF0 && cp <= 0x2EE5F) || // Extension I
        (cp >= 0x2F800 && cp <= 0x2FA1F) || // Compatibility Ideographs Supplement
        (cp >= 0x30000 && cp <= 0x323AF);   // Extensions G-H

    static int CodePointAt(string s, int index, out int length)
    {
        char c = s[index];
        if (char.IsHighSurrogate(c) && index + 1 < s.Length && char.IsLowSurrogate(s[index + 1]))
        {
            length = 2;
            return char.ConvertToUtf32(c, s[index + 1]);
        }
        length = 1;
        return c;
    }

    static bool IsLetterOrDigitCodePoint(int cp)
    {
        if (cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF)) return false;
        return System.Text.Rune.IsLetterOrDigit(new System.Text.Rune(cp));
    }

    static bool IsWordCodePoint(int cp) => !IsCjkCodePoint(cp) && IsLetterOrDigitCodePoint(cp);

    static bool IsCjk(char c) => IsCjkCodePoint(c);

    static bool IsWordChar(char c) => IsWordCodePoint(c);

    static bool ContainsCjk(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length;)
        {
            int cp = CodePointAt(s, i, out int len);
            if (IsCjkCodePoint(cp)) return true;
            i += len;
        }
        return false;
    }

    static bool IsWordCharAt(string s, int index)
    {
        if (index < 0 || index >= s.Length) return false;
        return IsWordCodePoint(CodePointAt(s, index, out _));
    }

    static bool IsWordCharBefore(string s, int index)
    {
        if (index <= 0 || index > s.Length) return false;
        int i = index - 1;
        if (char.IsLowSurrogate(s[i]) && i > 0 && char.IsHighSurrogate(s[i - 1]))
            return IsWordCodePoint(char.ConvertToUtf32(s[i - 1], s[i]));
        return IsWordCodePoint(s[i]);
    }

    static bool HasAlnum(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length;)
        {
            int cp = CodePointAt(s, i, out int len);
            if (IsLetterOrDigitCodePoint(cp)) return true;
            i += len;
        }
        return false;
    }

    static bool ContainsBounded(string haystack, string want)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(want)) return false;
        bool wantStartWord = IsWordCharAt(want, 0);
        int wantLastStart = want.Length - 1;
        if (wantLastStart > 0 && char.IsLowSurrogate(want[wantLastStart]) && char.IsHighSurrogate(want[wantLastStart - 1]))
            wantLastStart--;
        bool wantEndWord = IsWordCharAt(want, wantLastStart);
        int searchFrom = 0;
        while (searchFrom <= haystack.Length - want.Length)
        {
            int idx = haystack.IndexOf(want, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;
            bool leftOk = !wantStartWord || idx == 0 || !IsWordCharBefore(haystack, idx);
            int end = idx + want.Length;
            bool rightOk = !wantEndWord || end >= haystack.Length || !IsWordCharAt(haystack, end);
            if (leftOk && rightOk) return true;
            searchFrom = idx + 1;
        }
        return false;
    }

    static string CollapseSpaces(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        bool needs = false;
        char prev = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            // Any non-space whitespace (tab/newline/NBSP) or a leading/doubled space needs collapsing;
            // checking only prev==' ' left single tabs/newlines untouched so "Job\tState" never matched "Job State".
            if (char.IsWhiteSpace(c) && (c != ' ' || prev == ' ' || prev == '\0')) { needs = true; break; }
            if (char.IsWhiteSpace(c)) { prev = ' '; continue; }
            prev = c;
        }
        if (!needs && (s.Length == 0 || !char.IsWhiteSpace(s[^1]))) return s;
        var sb = new System.Text.StringBuilder(s.Length);
        bool pendingSpace = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { pendingSpace = sb.Length > 0; continue; }
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    static string ElementIdentity(UiaBridge.ElementInfo el)
    {
        if (el == null) return "";
        if (el.RuntimeId is { Length: > 0 }) return "rid:" + string.Join(",", el.RuntimeId);
        return "el:" + (el.Type ?? "") + "|" + (el.Name ?? "").Trim();
    }

    static bool MatchesExpectText(string haystack, string want)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(want)) return false;
        // Bounded match on the raw text is the common fast path (0 allocations).
        if (ContainsBounded(haystack, want)) return true;
        // UIA/OCR text may contain newlines or repeated spaces; retry after whitespace collapse.
        string normalizedHay = CollapseSpaces(haystack);
        string normalizedWant = CollapseSpaces(want);
        if (normalizedHay == haystack && normalizedWant == want) return false;
        return ContainsBounded(normalizedHay, normalizedWant);
    }

    internal static async Task<bool?> VerifyLocalAsync(
        IntPtr hwnd, Bitmap shot, IReadOnlyList<UiaBridge.ElementInfo> elements, string expectText, CancellationToken ct,
        IReadOnlyList<UiaBridge.ElementInfo> beforeElements = null, string beforeTitle = null, Bitmap beforeShot = null)
    {
        string want = CollapseSpaces((expectText ?? "").Trim());
        if (want.Length < 2 || !HasAlnum(want)) return null;
        // Privacy Shield: never confirm completion from a sensitive window's elements/title/OCR.
        if (Actions.ForegroundWindowOverride == null && hwnd != IntPtr.Zero && PrivacyAppPolicy.IsForegroundSensitive(hwnd))
            return null;
        // Avoid premature exit: text that was already present before the batch is not proof the action completed.
        bool shortWant = want.Length <= 3 && !ContainsCjk(want);
        bool ElementMatches(UiaBridge.ElementInfo el)
        {
            if (el == null || string.IsNullOrWhiteSpace(el.Name) || AgentLoop.IsSensitiveFieldName(el.Name)) return false;
            string elName = CollapseSpaces(el.Name.Trim());
            bool Hit(string name) => shortWant
                ? string.Equals(name, want, StringComparison.OrdinalIgnoreCase)
                : MatchesExpectText(name, want);
            if (Hit(elName)) return true;
            // Fast path: ordinary UIA labels have no markup/control characters, so skip the sanitizer cost.
            string rawName = el.Name;
            bool needsSanitize = false;
            for (int i = 0; i < rawName.Length; i++)
            {
                char c = rawName[i];
                if (c == '<' || c == '>' || c == '`' || c == '~' || c == '\n' || c == '\r' || c == '\t' || char.IsControl(c) ||
                    CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format) { needsSanitize = true; break; }
            }
            if (!needsSanitize) return false;
            string sanitized = CollapseSpaces(Model.SanitizeUntrustedText(rawName, 500, collapseNewlines: true).Trim());
            return sanitized.Length > 0 && !string.Equals(sanitized, elName, StringComparison.Ordinal) && Hit(sanitized);
        }
        bool expectWasVisibleBefore = false;
        HashSet<string> beforeMatchIds = null;
        if (beforeElements != null)
        {
            for (int i = 0; i < beforeElements.Count; i++)
            {
                var bel = beforeElements[i];
                if (!ElementMatches(bel)) continue;
                expectWasVisibleBefore = true;
                beforeMatchIds ??= new HashSet<string>(StringComparer.Ordinal);
                beforeMatchIds.Add(ElementIdentity(bel));
            }
        }
        // 1. Instant UIA element text check (~0 ms).
        // Pre-existing text on the same element is not proof, but the same text on a new element
        // (different RuntimeId, or a different control) is a genuine completion.
        if (elements != null)
        {
            for (int i = 0; i < elements.Count; i++)
            {
                var el = elements[i];
                if (!ElementMatches(el)) continue;
                if (!expectWasVisibleBefore || beforeMatchIds == null || !beforeMatchIds.Contains(ElementIdentity(el))) return true;
            }
        }
        // 2. Check active window title (~0 ms).
        if (Actions.ForegroundWindowOverride == null && hwnd != IntPtr.Zero)
        {
            string title = Actions.WindowTitle(hwnd) ?? "";
            bool titleHit = MatchesExpectText(title, want);
            if (!titleHit)
            {
                string safeTitle = Model.SanitizeUntrustedText(title, 500, collapseNewlines: true);
                titleHit = !string.Equals(safeTitle, title, StringComparison.Ordinal) && MatchesExpectText(safeTitle, want);
            }
            if (titleHit)
            {
                string beforeRaw = beforeTitle ?? "";
                string beforeSafe = Model.SanitizeUntrustedText(beforeRaw, 500, collapseNewlines: true);
                if (!MatchesExpectText(beforeRaw, want) && !MatchesExpectText(beforeSafe, want))
                    return true;
            }
        }
        // 3. Free local Windows OCR check (~15 ms CPU, 0 MB VRAM), scoped to active window ROI to avoid cross-monitor/overlay false positives.
        // Skip OCR when the expectation was already visible before the batch (pre-existing text is not proof of completion).
        if (!expectWasVisibleBefore && shot != null)
        {
            try
            {
                if (shot.Width >= 64 && shot.Height >= 64)
                {
                    Rectangle? roi = null;
                    if (Actions.ForegroundWindowOverride == null && hwnd != IntPtr.Zero && Actions.WindowRect(hwnd, out var wr) &&
                        wr.Right - wr.Left >= 60 && wr.Bottom - wr.Top >= 60)
                    {
                        var vs = Actions.VirtualScreen;
                        if (vs.Width > 0 && vs.Height > 0)
                        {
                            // Map the window rect from virtual-screen space into shot pixel space so a scaled
                            // capture (DPI virtualization / resized frame) crops the same region as a 1:1 one.
                            double sx = shot.Width / (double)vs.Width;
                            double sy = shot.Height / (double)vs.Height;
                            if (double.IsFinite(sx) && double.IsFinite(sy) && sx > 0 && sy > 0)
                            {
                                int rx = (int)Math.Floor((wr.Left - (double)vs.Left) * sx);
                                int ry = (int)Math.Floor((wr.Top - (double)vs.Top) * sy);
                                int rw = (int)Math.Ceiling((wr.Right - wr.Left) * sx);
                                int rh = (int)Math.Ceiling((wr.Bottom - wr.Top) * sy);
                                if (rw > 0 && rh > 0)
                                {
                                    var winRoi = Rectangle.Intersect(
                                        new Rectangle(rx, ry, rw, rh),
                                        new Rectangle(0, 0, shot.Width, shot.Height));
                                    if (winRoi.Width >= 40 && winRoi.Height >= 40) roi = winRoi;
                                }
                            }
                        }
                    }
                    int minScore = want.Length <= 3 ? 95 : (want.Length <= 4 ? 88 : (want.Contains(' ') ? 72 : 78));
                    // Static canvas/OCR text that was already on screen before the batch is not proof the action completed.
                    // UIA before-elements already cover this; a distinct pre-batch frame covers text UIA cannot see.
                    if (beforeShot != null && !ReferenceEquals(beforeShot, shot))
                    {
                        // A differently sized pre-frame cannot be compared pixel-for-pixel; fail closed instead of
                        // treating text that may already have been on screen as a new completion.
                        if (beforeShot.Width != shot.Width || beforeShot.Height != shot.Height) return false;
                        var preHit = await OcrSnapper.FindTextInRegionAsync(beforeShot, want, roi, null, ct, stripUiNouns: false).ConfigureAwait(false);
                        if (preHit != null && preHit.Score >= minScore) return false;
                    }
                    var hit = await OcrSnapper.FindTextInRegionAsync(shot, want, roi, null, ct, stripUiNouns: false).ConfigureAwait(false);
                    if (hit != null && hit.Score >= minScore && !AgentLoop.IsOnFeatherOrb(hit.X, hit.Y) && !AgentLoop.IsOwnCursorLabel(hit.Text, want))
                        return true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return false; }
        }
        return false;
    }
}
