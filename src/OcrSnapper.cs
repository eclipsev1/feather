using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Lightning;

/// <summary>
/// Benson-inspired zero-VRAM Windows native OCR text finder &amp; zoom-snapper.
/// Handles non-UIA controls (canvas buttons, custom Electron UIs, video overlays) by locating or snapping
/// clicks directly to the exact bounding box of matching rendered text (~12-25 ms CPU, 0 MB VRAM).
/// </summary>
internal static class OcrSnapper
{
    internal sealed record OcrMatch(string Text, int X, int Y, Rectangle Bounds, int Score);
    internal sealed record SceneTextBox(string Text, int NormX, int NormY, Rectangle Bounds);
    readonly record struct WordBox(string Norm, double X, double Y, double W, double H);
    readonly record struct LineBox(string Text, List<WordBox> Words, double MinY, double MaxY);
    sealed record CachedSceneScan(long AtTick, int W, int H, ulong Hash, List<SceneTextBox> Boxes);
    static CachedSceneScan lastSceneScan;

    static readonly Lazy<OcrEngine> Engine = new(() =>
        OcrEngine.TryCreateFromUserProfileLanguages() ?? OcrEngine.TryCreateFromLanguage(new Language("en-US")));
    static readonly SemaphoreSlim Gate = new(1, 1);
    // BlinkDive-style 2-second OCR reuse cache keyed by exact crop dimensions + sampled BGRA digest.
    sealed record CachedOcr(long AtTick, int W, int H, ulong Hash, IReadOnlyList<OcrLine> Lines, double ScaleX, double ScaleY);
    static readonly object CacheGate = new();
    static CachedOcr lastOcrCache;
    internal static int CacheHits { get; private set; }

    static IReadOnlyList<OcrLine> TryGetCachedLines(int w, int h, ulong digest, double scaleX, double scaleY)
    {
        lock (CacheGate)
        {
            var hit = lastOcrCache;
            if (hit == null || hit.Lines == null || hit.Lines.Count == 0 ||
                hit.W == 0 || hit.W != w || hit.H != h || hit.Hash != digest ||
                hit.ScaleX != scaleX || hit.ScaleY != scaleY)
                return null;
            long now = Environment.TickCount64;
            if (now - hit.AtTick > 2000) return null;
            CacheHits++;
            // Sliding TTL: repeated identical frames keep hitting instead of re-running OCR every 2 s.
            lastOcrCache = hit with { AtTick = now };
            return hit.Lines;
        }
    }

    static readonly Regex NormRx = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);
    static readonly Regex CleanLeadRx = new(@"^(?:the|a|an)\s+", RegexOptions.Compiled);
    static readonly Regex CleanTrailRx = new(@"(?:\s+(?:video|image|picture|photo|post|tweet|article|card|tile|result|title|thumbnail|preview|row|entry|button|btn|link|icon|tab|option|item|control|text|label))+$", RegexOptions.Compiled);
    static readonly Regex CollapseWsRx = new(@"\s+", RegexOptions.Compiled);
    static readonly Regex HasAlnumRx = new(@"[\p{L}\p{N}]", RegexOptions.Compiled);
    static readonly Regex PersistStripRx = new(@"[^\p{L}\p{N}]", RegexOptions.Compiled);
    static readonly HashSet<string> GenericUiWords = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "video", "image", "picture", "photo", "post", "tweet", "article",
        "card", "tile", "result", "title", "thumbnail", "preview", "row", "entry", "button", "btn",
        "link", "icon", "tab", "option", "item", "control", "text", "label"
    };

    static bool IsGenericUiQuery(string normalized)
    {
        if (string.IsNullOrEmpty(normalized)) return true;
        bool any = false;
        int start = 0;
        while (start < normalized.Length)
        {
            int sp = normalized.IndexOf(' ', start);
            int end = sp < 0 ? normalized.Length : sp;
            if (end > start)
            {
                any = true;
                if (!GenericUiWords.Contains(normalized[start..end])) return false;
            }
            if (sp < 0) break;
            start = sp + 1;
        }
        return any;
    }

    static unsafe ulong ComputeBgraDigest(IntPtr scan0, int stride, int w, int h)
    {
        if (scan0 == IntPtr.Zero || w <= 0 || h <= 0) return 0UL;
        // Full-coverage FNV-1a: sampled hashes could miss a scrolled/switched tab text region and reuse stale OCR lines.
        ulong hash = 14695981039346656037UL;
        byte* basePtr = (byte*)scan0;
        for (int y = 0; y < h; y++)
        {
            byte* row = basePtr + (long)y * stride;
            int x = 0;
            for (; x + 1 < w; x += 2)
            {
                hash ^= *(ulong*)(row + x * 4) & 0x00FFFFFF00FFFFFFUL;
                hash *= 1099511628211UL;
            }
            if (x < w)
            {
                hash ^= *(uint*)(row + x * 4) & 0x00FFFFFFu;
                hash *= 1099511628211UL;
            }
        }
        hash ^= (ulong)(w * 397 ^ h);
        return hash * 1099511628211UL;
    }

    static unsafe ulong ComputeBgraDigest(byte[] bgra, int w, int h)
    {
        if (bgra == null || w <= 0 || h <= 0 || bgra.Length < w * h * 4) return 0UL;
        fixed (byte* p = bgra)
            return ComputeBgraDigest((IntPtr)p, w * 4, w, h);
    }

    static unsafe byte[] CopyLockedToPacked(BitmapData data, int w, int h, out int length)
    {
        int rowBytes = w * 4;
        length = rowBytes * h;
        var buf = ArrayPool<byte>.Shared.Rent(length);
        fixed (byte* dst = buf)
        {
            byte* src = (byte*)data.Scan0;
            if (data.Stride == rowBytes)
                Buffer.MemoryCopy(src, dst, buf.Length, length);
            else
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy(src + (long)y * data.Stride, dst + (long)y * rowBytes, rowBytes, rowBytes);
        }
        return buf;
    }

    static string Norm(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        bool ascii = true;
        for (int i = 0; i < s.Length; i++)
            if (s[i] > 127) { ascii = false; break; }
        string lower;
        if (ascii) lower = s.ToLowerInvariant();
        else
        {
            try { lower = s.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant(); }
            catch { lower = s.ToLowerInvariant(); }
        }
        return NormRx.Replace(lower, " ").Trim();
    }

    static bool ContainsWholeWord(string needle, string haystack)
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

    internal static int ScoreWordSpan(string want, string span)
    {
        if (string.IsNullOrEmpty(want) || string.IsNullOrEmpty(span)) return 0;
        if (span == want) return 100;
        bool wordPrefix = want.Length >= 3 && span.StartsWith(want, StringComparison.Ordinal) &&
                          (span.Length == want.Length || span[want.Length] == ' ');
        if (wordPrefix) return 82;
        if (want.Length >= 5 && span.Length >= 5 && TokenSimilarity(want, span) >= 0.85) return 80;
        return want.Length >= 4 && TokenSimilarity(want, span) >= 0.78 ? 74 : 0;
    }

    internal static string CleanTargetQuery(string target, bool stripUiNouns = true)
    {
        string want = Norm(target);
        if (want.Length < 2 || want.Length > 64) return "";
        if (!stripUiNouns) return want;
        want = CleanLeadRx.Replace(want, "").Trim();
        // Strip stacked trailing UI nouns ("... video thumbnail" -> "..."); a single pass left generic words like "video".
        for (int pass = 0; pass < 3; pass++)
        {
            string before = want;
            want = CleanTrailRx.Replace(want, "").Trim();
            if (want == before) break;
        }
        return want.Length >= 2 && want.Length <= 48 ? want : "";
    }

    internal static async Task<OcrMatch> FindTextInRegionAsync(
        Bitmap shot, string target, Rectangle? roi = null, Point? nearPt = null, CancellationToken ct = default, bool stripUiNouns = true)
    {
        if (shot == null || string.IsNullOrWhiteSpace(target)) return null;
        string want = CleanTargetQuery(target, stripUiNouns);
        if (want.Length < 2) return null;
        if (!await Gate.WaitAsync(150, ct).ConfigureAwait(false)) return null;
        try
        {
            var ocr = Engine.Value;
            if (ocr == null) return null;
            var vs = Actions.VirtualScreen;
            Rectangle full = new(0, 0, shot.Width, shot.Height);
            Rectangle cropRect = roi.HasValue ? Rectangle.Intersect(roi.Value, full) : full;
            if (cropRect.Width < 16 || cropRect.Height < 16) return null;

            Bitmap work = null;
            bool ownsWork = false;
            byte[] bgra = null;
            int bgraLen = 0;
            try
            {
                int maxDim = (int)OcrEngine.MaxImageDimension;
                double scaleX = 1.0, scaleY = 1.0;
                Rectangle lockRect = cropRect;
                // 2x Bicubic upscale on small local ROI crops boosts 10-13px UI text recall.
                if (roi.HasValue && cropRect.Width <= 500 && cropRect.Height <= 300 &&
                    (maxDim <= 0 || (cropRect.Width * 2 <= maxDim && cropRect.Height * 2 <= maxDim)))
                {
                    int nw = cropRect.Width * 2, nh = cropRect.Height * 2;
                    work = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(work))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(shot, new Rectangle(0, 0, nw, nh), cropRect, GraphicsUnit.Pixel);
                    }
                    scaleX = 0.5;
                    scaleY = 0.5;
                    ownsWork = true;
                    lockRect = new Rectangle(0, 0, nw, nh);
                }
                else if (maxDim > 0 && (cropRect.Width > maxDim || cropRect.Height > maxDim))
                {
                    double s = Math.Min((double)maxDim / cropRect.Width, (double)maxDim / cropRect.Height);
                    int nw = Math.Max(16, (int)Math.Round(cropRect.Width * s));
                    int nh = Math.Max(16, (int)Math.Round(cropRect.Height * s));
                    work = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(work))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                        g.DrawImage(shot, new Rectangle(0, 0, nw, nh), cropRect, GraphicsUnit.Pixel);
                    }
                    scaleX = cropRect.Width / (double)nw;
                    scaleY = cropRect.Height / (double)nh;
                    ownsWork = true;
                    lockRect = new Rectangle(0, 0, nw, nh);
                }
                else if (shot.PixelFormat != PixelFormat.Format32bppArgb)
                {
                    work = shot.Clone(cropRect, PixelFormat.Format32bppArgb);
                    ownsWork = true;
                    lockRect = new Rectangle(0, 0, cropRect.Width, cropRect.Height);
                }
                else
                {
                    work = shot;
                }

                int w = lockRect.Width, h = lockRect.Height;
                ulong digest;
                IReadOnlyList<OcrLine> lines = null;
                var locked = work.LockBits(lockRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    digest = ComputeBgraDigest(locked.Scan0, locked.Stride, w, h);
                    lines = TryGetCachedLines(w, h, digest, scaleX, scaleY);
                    if (lines == null)
                        bgra = CopyLockedToPacked(locked, w, h, out bgraLen);
                }
                finally { work.UnlockBits(locked); }
                if (lines == null)
                {
                    using var sb = SoftwareBitmap.CreateCopyFromBuffer(
                        bgra.AsBuffer(0, bgraLen), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
                    var result = await ocr.RecognizeAsync(sb).AsTask(ct).ConfigureAwait(false);
                    lines = result?.Lines;
                    // Never cache an empty result: the contrast retry below must still run on the next call.
                    if (lines != null && lines.Count > 0)
                    {
                        lock (CacheGate)
                            lastOcrCache = new CachedOcr(Environment.TickCount64, w, h, digest, lines, scaleX, scaleY);
                    }
                }
                // Low-contrast/faded signs: when the native pass sees no lines at all, retry once on a
                // percentile-stretched grayscale copy (same buffer we already packed) and cache the hit.
                if ((lines == null || lines.Count == 0) && bgra != null && (long)w * h <= 1_200_000)
                {
                    byte[] stretched = StretchContrastGray(bgra, w, h);
                    if (stretched != null)
                    {
                        using var sb2 = SoftwareBitmap.CreateCopyFromBuffer(
                            stretched.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
                        var res2 = await ocr.RecognizeAsync(sb2).AsTask(ct).ConfigureAwait(false);
                        if (res2?.Lines != null && res2.Lines.Count > 0)
                        {
                            lines = res2.Lines;
                            lock (CacheGate)
                                lastOcrCache = new CachedOcr(Environment.TickCount64, w, h, digest, lines, scaleX, scaleY);
                        }
                    }
                }
                if (lines == null || lines.Count == 0)
                    return null;

                OcrMatch best = null;
                double bestDistSq = double.MaxValue;
                long bestArea = long.MaxValue;
                int bestScoreVal = -1;
                double secondBestDistSq = double.MaxValue;
                bool BetterMatch(int sc, double distSq, long area)
                {
                    if (best == null) return true;
                    if (sc != best.Score) return sc > best.Score;
                    if (distSq != bestDistSq) return distSq < bestDistSq;
                    // Duplicate labels at equal score and distance resolve to the tighter text run.
                    return area < bestArea;
                }
                string[] wantWords = want.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                bool genericQuery = IsGenericUiQuery(want);
                var joined = new System.Text.StringBuilder(64);
                int ScopedScore(int sc) => genericQuery ? Math.Min(sc, 60) : sc;
                bool IsFiniteWord(double x, double y, double ww, double hh) =>
                    double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(ww) && double.IsFinite(hh) && ww > 0 && hh > 0;

                void ConsiderScore(string matchText, int sc, double minX, double minY, double maxX, double maxY)
                {
                    if (sc <= 0) return;
                    if (!(minX <= maxX) || !(minY <= maxY) ||
                        !double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY)) return;
                    int bx = vs.Left + cropRect.X + (int)Math.Round(minX * scaleX);
                    int by = vs.Top + cropRect.Y + (int)Math.Round(minY * scaleY);
                    int bw = Math.Max(4, (int)Math.Round((maxX - minX) * scaleX));
                    int bh = Math.Max(4, (int)Math.Round((maxY - minY) * scaleY));
                    int cx = bx + bw / 2, cy = by + bh / 2;
                    double distSq = nearPt.HasValue
                        ? (cx - nearPt.Value.X) * (double)(cx - nearPt.Value.X) + (cy - nearPt.Value.Y) * (double)(cy - nearPt.Value.Y)
                        : 0;
                    long area = (long)bw * bh;
                    if (best != null && sc == bestScoreVal &&
                        bx == best.Bounds.X && by == best.Bounds.Y && bw == best.Bounds.Width && bh == best.Bounds.Height)
                        return;
                    bool sameTarget = best != null && Math.Abs(cx - best.X) <= 6 && Math.Abs(cy - best.Y) <= 6;
                    if (BetterMatch(sc, distSq, area))
                    {
                        if (best != null && sc == bestScoreVal && !sameTarget)
                            secondBestDistSq = Math.Min(secondBestDistSq, bestDistSq);
                        else if (best != null && sc > bestScoreVal)
                            secondBestDistSq = double.MaxValue;
                        bestScoreVal = sc;
                        string safeText;
                        try { safeText = PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(matchText ?? "")); }
                        catch { safeText = matchText ?? ""; }
                        best = new OcrMatch(safeText, cx, cy, new Rectangle(bx, by, bw, bh), sc);
                        bestDistSq = distSq;
                        bestArea = area;
                    }
                    else if (sc == bestScoreVal && !sameTarget)
                    {
                        secondBestDistSq = Math.Min(secondBestDistSq, distSq);
                    }
                }

                void ConsiderSpan(string matchText, string span, double minX, double minY, double maxX, double maxY)
                {
                    int sc = ScopedScore(ScoreWordSpan(want, span));
                    if (sc > 0) ConsiderScore(matchText, sc, minX, minY, maxX, maxY);
                }

                void SearchSpans(string matchText, List<WordBox> boxes)
                {
                    int wc = boxes.Count;
                    for (int i = 0; i < wc; i++)
                    {
                        if (boxes[i].Norm.Length == 0) continue;
                        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                        joined.Clear();
                        int matchedWords = 0;
                        int maxEnd = Math.Min(wc, i + wantWords.Length + 2);
                        for (int k = i; k < maxEnd; k++)
                        {
                            var wd = boxes[k];
                            if (wd.Norm.Length == 0) continue;
                            if (joined.Length > 0) joined.Append(' ');
                            joined.Append(wd.Norm);
                            matchedWords++;
                            for (int ci = 0; ci < wd.Norm.Length; ci++)
                                if (wd.Norm[ci] == ' ') matchedWords++;
                            minX = Math.Min(minX, wd.X); minY = Math.Min(minY, wd.Y);
                            maxX = Math.Max(maxX, wd.X + wd.W); maxY = Math.Max(maxY, wd.Y + wd.H);
                            if (matchedWords >= wantWords.Length)
                            {
                                ConsiderSpan(matchText, joined.ToString(), minX, minY, maxX, maxY);
                                break;
                            }
                        }
                    }
                }

                var lineBoxes = new List<LineBox>(lines.Count);
                foreach (var line in lines)
                {
                    if (line?.Words == null || line.Words.Count == 0) continue;
                    // Never match Feather's own captured HUD caption/tooltip text.
                    string lineText = line.Text ?? "";
                    if (AgentLoop.IsOwnCursorLabel(lineText, target)) continue;
                    var boxes = new List<WordBox>(line.Words.Count);
                    double lineMinY = double.MaxValue, lineMaxY = double.MinValue;
                    foreach (var wd in line.Words)
                    {
                        var r = wd.BoundingRect;
                        if (!IsFiniteWord(r.X, r.Y, r.Width, r.Height)) continue;
                        lineMinY = Math.Min(lineMinY, r.Y);
                        lineMaxY = Math.Max(lineMaxY, r.Y + r.Height);
                        string nw = Norm(wd.Text ?? "");
                        if (nw.Length > 0) boxes.Add(new WordBox(nw, r.X, r.Y, r.Width, r.Height));
                    }
                    if (boxes.Count == 0 || lineMinY > lineMaxY) continue;
                    SearchSpans(lineText, boxes);
                    // Whole-line match fallback for merged OCR tokens (word-bounded when substring).
                    string lt = Norm(lineText);
                    if (lt.Length >= want.Length && (lt == want || (want.Length >= 4 && ContainsWholeWord(want, lt))))
                    {
                        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                        foreach (var b in boxes)
                        {
                            minX = Math.Min(minX, b.X); minY = Math.Min(minY, b.Y);
                            maxX = Math.Max(maxX, b.X + b.W); maxY = Math.Max(maxY, b.Y + b.H);
                        }
                        ConsiderScore(lineText, ScopedScore(lt == want ? 95 : 65), minX, minY, maxX, maxY);
                    }
                    lineBoxes.Add(new LineBox(lineText, boxes, lineMinY, lineMaxY));
                }
                // Multi-line title cards (e.g. a YouTube title split across adjacent OCR lines directly under the thumbnail).
                if (wantWords.Length >= 2 && lineBoxes.Count >= 2)
                {
                    var ordered = new List<LineBox>(lineBoxes);
                    ordered.Sort((a, b) => a.MinY.CompareTo(b.MinY));
                    for (int li = 0; li + 1 < ordered.Count; li++)
                    {
                        var first = ordered[li];
                        var combined = new List<WordBox>(first.Words);
                        string combinedText = first.Text;
                        double prevBottom = first.MaxY;
                        double lineH = Math.Max(4, first.MaxY - first.MinY);
                        for (int lj = li + 1; lj < ordered.Count && lj <= li + 2; lj++)
                        {
                            var next = ordered[lj];
                            double gap = next.MinY - prevBottom;
                            if (gap < -4 || gap > Math.Max(16, lineH * 1.4)) break;
                            if (combined.Count + next.Words.Count > Math.Max(24, wantWords.Length * 4 + 8)) break;
                            if (combinedText.Length + 1 + next.Text.Length > 160) break;
                            combined.AddRange(next.Words);
                            combinedText = combinedText + " " + next.Text;
                            prevBottom = Math.Max(prevBottom, next.MaxY);
                            lineH = Math.Max(lineH, next.MaxY - next.MinY);
                            SearchSpans(combinedText, combined);
                        }
                    }
                }
                // Phonetic + spoken-number fallback (zero extra OCR cost, reuses cached lineBoxes):
                // matches e.g. "xform" -> "xworm" or "cloud opus fifty six" -> "Claude Opus 5.6" only when clear winner.
                if ((best == null || bestScoreVal < 80) && !genericQuery && !SoundMatch.IsPronounOrBlocked(want) && lineBoxes.Count > 0)
                {
                    string soundWant = SoundMatch.NormalizeSpokenNumbers(want);
                    int wantNormWords = soundWant.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                    int minSpanWords = Math.Max(1, wantNormWords - 1);
                    int maxSpanWords = Math.Max(wantWords.Length, wantNormWords) + 2;
                    double bestSound = 0.0, secondSound = 0.0;
                    double bestSoundDistSq = double.MaxValue;
                    int sBestBx = 0, sBestBy = 0, sBestBw = 0, sBestBh = 0, sBestCx = 0, sBestCy = 0;
                    string sBestText = "";

                    void ConsiderSound(string matchText, string span, double minX, double minY, double maxX, double maxY)
                    {
                        double sc = SoundMatch.Likeness(soundWant, span);
                        if (sc < 0.80) return;
                        if (!(minX <= maxX) || !(minY <= maxY) ||
                            !double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY)) return;
                        int bx = vs.Left + cropRect.X + (int)Math.Round(minX * scaleX);
                        int by = vs.Top + cropRect.Y + (int)Math.Round(minY * scaleY);
                        int bw = Math.Max(4, (int)Math.Round((maxX - minX) * scaleX));
                        int bh = Math.Max(4, (int)Math.Round((maxY - minY) * scaleY));
                        int cx = bx + bw / 2, cy = by + bh / 2;
                        double distSq = nearPt.HasValue
                            ? (cx - nearPt.Value.X) * (double)(cx - nearPt.Value.X) + (cy - nearPt.Value.Y) * (double)(cy - nearPt.Value.Y)
                            : 0;
                        bool sameSpot = sBestText.Length > 0 && Math.Abs(cx - sBestCx) <= 24 && Math.Abs(cy - sBestCy) <= 16;
                        if (sBestText.Length == 0 || sc > bestSound + 0.001 || (Math.Abs(sc - bestSound) <= 0.001 && distSq < bestSoundDistSq))
                        {
                            if (sBestText.Length > 0 && !sameSpot)
                                secondSound = Math.Max(secondSound, bestSound);
                            bestSound = sc;
                            bestSoundDistSq = distSq;
                            sBestBx = bx; sBestBy = by; sBestBw = bw; sBestBh = bh; sBestCx = cx; sBestCy = cy;
                            sBestText = span;
                        }
                        else if (!sameSpot && sc > secondSound)
                        {
                            secondSound = sc;
                        }
                    }

                    void SearchSoundSpans(string matchText, List<WordBox> boxes)
                    {
                        int wc = boxes.Count;
                        for (int i = 0; i < wc; i++)
                        {
                            if (boxes[i].Norm.Length == 0) continue;
                            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                            joined.Clear();
                            int tokCount = 0;
                            for (int k = i; k < wc && tokCount < maxSpanWords; k++)
                            {
                                var wd = boxes[k];
                                if (wd.Norm.Length == 0) continue;
                                if (joined.Length > 0) joined.Append(' ');
                                joined.Append(wd.Norm);
                                tokCount++;
                                for (int ci = 0; ci < wd.Norm.Length; ci++)
                                    if (wd.Norm[ci] == ' ') tokCount++;
                                minX = Math.Min(minX, wd.X); minY = Math.Min(minY, wd.Y);
                                maxX = Math.Max(maxX, wd.X + wd.W); maxY = Math.Max(maxY, wd.Y + wd.H);
                                if (tokCount >= minSpanWords && tokCount <= maxSpanWords)
                                    ConsiderSound(matchText, joined.ToString(), minX, minY, maxX, maxY);
                            }
                        }
                    }

                    for (int li = 0; li < lineBoxes.Count; li++)
                        SearchSoundSpans(lineBoxes[li].Text, lineBoxes[li].Words);

                    if (bestSound < 0.80 && wantNormWords >= 2 && lineBoxes.Count >= 2)
                    {
                        var ordered = new List<LineBox>(lineBoxes);
                        ordered.Sort((a, b) => a.MinY.CompareTo(b.MinY));
                        for (int li = 0; li + 1 < ordered.Count; li++)
                        {
                            var first = ordered[li];
                            var next = ordered[li + 1];
                            double lineH = Math.Max(4, first.MaxY - first.MinY);
                            double gap = next.MinY - first.MaxY;
                            if (gap < -4 || gap > Math.Max(16, lineH * 1.4)) continue;
                            if (first.Words.Count + next.Words.Count > Math.Max(24, maxSpanWords * 4)) continue;
                            var combined = new List<WordBox>(first.Words.Count + next.Words.Count);
                            combined.AddRange(first.Words);
                            combined.AddRange(next.Words);
                            SearchSoundSpans(first.Text + " " + next.Text, combined);
                        }
                    }

                    if (sBestText.Length > 0 && bestSound >= 0.80 && (bestSound >= 0.99 || bestSound - secondSound >= 0.08))
                    {
                        int mapped = Math.Clamp(81 + (int)Math.Round((bestSound - 0.80) / 0.20 * 13.0), 81, 94);
                        string safeText;
                        try { safeText = PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(sBestText)); }
                        catch { safeText = sBestText; }
                        if (!AgentLoop.IsOwnCursorLabel(safeText, target) && !UiaBridge.IsHighRisk(safeText))
                        {
                            best = new OcrMatch(safeText, sBestCx, sBestCy, new Rectangle(sBestBx, sBestBy, sBestBw, sBestBh), mapped);
                            bestScoreVal = mapped;
                            bestDistSq = bestSoundDistSq;
                        }
                    }
                }
                // Ambiguous exact snap guard: when two distinct exact-score text boxes are almost
                // equally close to the approximate point, keep the original click instead of jumping to a neighbor.
                if (best != null && nearPt.HasValue && bestScoreVal >= 95 && secondBestDistSq != double.MaxValue &&
                    Math.Sqrt(secondBestDistSq) - Math.Sqrt(bestDistSq) < 12.0)
                    return null;
                return best;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (bgra != null) ArrayPool<byte>.Shared.Return(bgra);
                if (ownsWork) work?.Dispose();
            }
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Full-frame OCR scan for privacy masking. Returns Ok=false when the engine is unavailable, busy, or fails,
    /// so callers can fail closed; a blank frame with no text returns Ok=true with an empty line list.
    /// Reuses the same Gate, lastOcrCache, and packed-BGRA path as FindTextInRegionAsync.
    /// </summary>
    internal static async Task<(bool Ok, IReadOnlyList<OcrLine> Lines, double ScaleX, double ScaleY)> ScanLinesAsync(Bitmap bmp, CancellationToken ct, bool useCache = true)
    {
        if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0)
            return (false, Array.Empty<OcrLine>(), 1.0, 1.0);
        ct.ThrowIfCancellationRequested();
        Bitmap work = null;
        bool ownsWork = false;
        bool gateAcquired = false;
        byte[] bgra = null;
        int bgraLen = 0;
        try
        {
            int maxDim = (int)OcrEngine.MaxImageDimension;
            double scaleX = 1.0, scaleY = 1.0;
            int w, h;
            if (maxDim > 0 && (bmp.Width > maxDim || bmp.Height > maxDim))
            {
                double s = Math.Min((double)maxDim / bmp.Width, (double)maxDim / bmp.Height);
                int nw = Math.Max(16, (int)Math.Round(bmp.Width * s));
                int nh = Math.Max(16, (int)Math.Round(bmp.Height * s));
                work = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(work))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g.DrawImage(bmp, new Rectangle(0, 0, nw, nh), new Rectangle(0, 0, bmp.Width, bmp.Height), GraphicsUnit.Pixel);
                }
                scaleX = bmp.Width / (double)nw;
                scaleY = bmp.Height / (double)nh;
                ownsWork = true;
                w = nw;
                h = nh;
            }
            else if (bmp.PixelFormat != PixelFormat.Format32bppArgb)
            {
                work = bmp.Clone(new Rectangle(0, 0, bmp.Width, bmp.Height), PixelFormat.Format32bppArgb);
                ownsWork = true;
                w = bmp.Width;
                h = bmp.Height;
            }
            else
            {
                // Already 32bppArgb: lock the caller's bitmap directly (no intermediate clone/copy).
                work = bmp;
                w = bmp.Width;
                h = bmp.Height;
            }

            ct.ThrowIfCancellationRequested();
            ulong digest;
            IReadOnlyList<OcrLine> lines = null;
            var locked = work.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                digest = ComputeBgraDigest(locked.Scan0, locked.Stride, w, h);
                lines = useCache ? TryGetCachedLines(w, h, digest, scaleX, scaleY) : null;
                if (lines == null)
                {
                    ct.ThrowIfCancellationRequested();
                    bgra = CopyLockedToPacked(locked, w, h, out bgraLen);
                }
            }
            finally { work.UnlockBits(locked); }

            if (lines != null)
                return (true, lines, scaleX, scaleY);

            ct.ThrowIfCancellationRequested();
            if (!await Gate.WaitAsync(150, ct).ConfigureAwait(false))
                return (false, Array.Empty<OcrLine>(), 1.0, 1.0);
            gateAcquired = true;
            ct.ThrowIfCancellationRequested();

            // Another caller may have completed the same frame while this call waited for the OCR gate.
            lines = useCache ? TryGetCachedLines(w, h, digest, scaleX, scaleY) : null;
            if (lines != null)
                return (true, lines, scaleX, scaleY);

            var ocr = Engine.Value;
            if (ocr == null) return (false, Array.Empty<OcrLine>(), 1.0, 1.0);

            using var sb = SoftwareBitmap.CreateCopyFromBuffer(
                bgra.AsBuffer(0, bgraLen), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
            var result = await ocr.RecognizeAsync(sb).AsTask(ct).ConfigureAwait(false);
            if (result?.Lines != null) lines = result.Lines;
            if (useCache && lines != null && lines.Count > 0)
            {
                lock (CacheGate)
                    lastOcrCache = new CachedOcr(Environment.TickCount64, w, h, digest, lines, scaleX, scaleY);
            }
            // Same low-contrast retry as the interactive OCR path: a faded secret must not slip through.
            if ((lines == null || lines.Count == 0) && bgra != null && (long)w * h <= 1_200_000)
            {
                ct.ThrowIfCancellationRequested();
                byte[] stretched = StretchContrastGray(bgra, w, h);
                if (stretched != null)
                {
                    using var sb2 = SoftwareBitmap.CreateCopyFromBuffer(
                        stretched.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
                    var res2 = await ocr.RecognizeAsync(sb2).AsTask(ct).ConfigureAwait(false);
                    if (res2?.Lines != null && res2.Lines.Count > 0)
                    {
                        lines = res2.Lines;
                        if (useCache)
                        {
                            lock (CacheGate)
                                lastOcrCache = new CachedOcr(Environment.TickCount64, w, h, digest, lines, scaleX, scaleY);
                        }
                    }
                }
            }
            if (lines == null)
                return (false, Array.Empty<OcrLine>(), 1.0, 1.0);
            return (true, lines, scaleX, scaleY);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (false, Array.Empty<OcrLine>(), 1.0, 1.0);
        }
        finally
        {
            if (bgra != null) ArrayPool<byte>.Shared.Return(bgra);
            if (ownsWork) work?.Dispose();
            if (gateAcquired) Gate.Release();
        }
    }

    /// <summary>Zooms into a local window around a VLM prediction and snaps to exact rendered text bounds.</summary>
    internal static async Task<OcrMatch> SnapToTextAsync(
        Bitmap shot, string target, int approxScreenX, int approxScreenY, int radiusX = 220, int radiusY = 120, CancellationToken ct = default, bool stripUiNouns = true)
    {
        var vs = Actions.VirtualScreen;
        int lx = approxScreenX - vs.Left;
        int ly = approxScreenY - vs.Top;
        var roi = new Rectangle(lx - radiusX, ly - radiusY, radiusX * 2, radiusY * 2);
        return await FindTextInRegionAsync(shot, target, roi, new Point(approxScreenX, approxScreenY), ct, stripUiNouns).ConfigureAwait(false);
    }

    /// <summary>Reads all visible text in a zoomed crop (2x bicubic upscale when small) plus Unicode script hints (~15 ms CPU, 0 VRAM).</summary>
    internal static async Task<string> ReadAllTextAsync(Bitmap crop, CancellationToken ct = default)
    {
        if (crop == null || crop.Width < 16 || crop.Height < 16) return "";
        if (!await Gate.WaitAsync(150, ct).ConfigureAwait(false)) return "";
        Bitmap work = null;
        bool ownsWork = false;
        byte[] bgra = null;
        try
        {
            var ocr = Engine.Value;
            if (ocr == null) return "";
            int maxDim = (int)OcrEngine.MaxImageDimension;
            int scale = 1;
            if (crop.Width <= 280 && crop.Height <= 160 && (maxDim <= 0 || (crop.Width * 3 <= maxDim && crop.Height * 3 <= maxDim)))
                scale = 3;
            else if (crop.Width <= 640 && crop.Height <= 360 && (maxDim <= 0 || (crop.Width * 2 <= maxDim && crop.Height * 2 <= maxDim)))
                scale = 2;
            if (scale > 1)
            {
                int nw = crop.Width * scale, nh = crop.Height * scale;
                work = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(work))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(crop, 0, 0, nw, nh);
                }
                ownsWork = true;
            }
            else if (crop.PixelFormat != PixelFormat.Format32bppArgb)
            {
                work = crop.Clone(new Rectangle(0, 0, crop.Width, crop.Height), PixelFormat.Format32bppArgb);
                ownsWork = true;
            }
            else work = crop;

            bgra = ToBgraBytes(work, out int w, out int h, out int bgraLen);
            using var sb = SoftwareBitmap.CreateCopyFromBuffer(
                bgra.AsBuffer(0, bgraLen), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
            var res = await ocr.RecognizeAsync(sb).AsTask(ct).ConfigureAwait(false);
            string joined = JoinOcrLines(res);
            // Retry once with contrast-stretched grayscale on faded or light-on-dark signs (~3 ms CPU, only when raw OCR misses).
            if (joined.Length == 0 && (long)w * h <= 1_200_000)
            {
                byte[] stretched = StretchContrastGray(bgra, w, h);
                if (stretched != null)
                {
                    using var sb2 = SoftwareBitmap.CreateCopyFromBuffer(
                        stretched.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
                    var res2 = await ocr.RecognizeAsync(sb2).AsTask(ct).ConfigureAwait(false);
                    joined = JoinOcrLines(res2);
                }
            }
            return joined;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return ""; }
        finally
        {
            if (bgra != null) ArrayPool<byte>.Shared.Return(bgra);
            if (ownsWork) work?.Dispose();
            Gate.Release();
        }
    }

    static string JoinOcrLines(OcrResult res)
    {
        if (res?.Lines == null || res.Lines.Count == 0) return "";
        string joined = string.Join(" | ", res.Lines
            .Select(l =>
            {
                string raw = (l.Text ?? "").Trim();
                try { raw = PrivacyRedactor.RedactText(raw); } catch { }
                return PrivacyRedactor.SanitizeUntrustedScreenData(raw);
            })
            .Where(t => t.Length > 0 && !AgentLoop.IsOwnCursorLabel(t, "")));
        if (joined.Length <= 320) return joined;
        int cut = 317;
        if (cut > 0 && char.IsHighSurrogate(joined[cut - 1])) cut--;
        return joined[..cut] + "...";
    }

    /// <summary>Percentile-stretched grayscale BGRA buffer for low-contrast / faded street signs; auto-inverts predominantly dark backgrounds.</summary>
    internal static byte[] StretchContrastGray(byte[] bgra, int w, int h)
    {
        int pixels = w * h;
        if (bgra == null || pixels <= 0 || bgra.Length < pixels * 4) return null;
        Span<int> hist = stackalloc int[256];
        hist.Clear();
        long sum = 0;
        for (int i = 0; i < pixels * 4; i += 4)
        {
            int lum = (bgra[i] * 29 + bgra[i + 1] * 150 + bgra[i + 2] * 77) >> 8;
            hist[lum]++;
            sum += lum;
        }
        int lo = 0, hi = 255, acc = 0;
        bool loSet = false;
        int loCut = Math.Max(1, pixels / 50), hiCut = pixels - loCut;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (!loSet && acc >= loCut) { lo = i; loSet = true; }
            if (acc >= hiCut) { hi = i; break; }
        }
        int span = hi - lo;
        if (span < 12) return null;
        bool invert = (sum / pixels) < 110;
        var dst = new byte[pixels * 4];
        for (int i = 0; i < pixels * 4; i += 4)
        {
            int lum = (bgra[i] * 29 + bgra[i + 1] * 150 + bgra[i + 2] * 77) >> 8;
            int v = Math.Clamp((lum - lo) * 255 / span, 0, 255);
            if (invert) v = 255 - v;
            dst[i] = dst[i + 1] = dst[i + 2] = (byte)v;
            dst[i + 3] = 255;
        }
        return dst;
    }

    /// <summary>Fast viewport-body OCR scan returning top readable text boxes with 0..1000 normalized centers (0 VRAM, ~15-25 ms CPU, cached 5 s).</summary>
    static readonly Dictionary<string, int> SceneLinePersistence = new(StringComparer.OrdinalIgnoreCase);
    static long lastSceneFrameTick;

    internal static string NormalizeScenePersistKey(string text, int normX, int normY)
    {
        string clean = PersistStripRx.Replace((text ?? "").ToLowerInvariant(), "");
        return $"{clean}|{normX / 25}|{normY / 25}";
    }

    internal static int ComputeSceneBoxRank(string text, int boxHeight, int persistFrames)
    {
        string scripts = DescribeScripts(text);
        // Only boost true non-Latin scripts; ignore ExtendedLatin so OCR diacritic glitches (e.g. "OLås") don't drown clean labels.
        bool nonLatin = scripts.Length > 0 && scripts != "ExtendedLatin";
        int rank = (nonLatin ? 500 : 0) + Math.Min(700, text.Length * 25) + Math.Min(500, boxHeight * 12);
        // Strongly demote static pinned UI/ad/footer lines sitting in the same spot across 3+ frames so fresh scene/map labels win slots.
        if (persistFrames >= 3) rank -= 2000;
        return rank;
    }

    internal static async Task<List<SceneTextBox>> ScanSceneTextAsync(Bitmap shot, int maxBoxes = 16, CancellationToken ct = default)
    {
        var empty = new List<SceneTextBox>();
        if (shot == null || shot.Width < 200 || shot.Height < 160 || maxBoxes <= 0) return empty;
        if (!await Gate.WaitAsync(150, ct).ConfigureAwait(false)) return empty;
        Bitmap work = null;
        bool ownsWork = false;
        byte[] bgra = null;
        int bgraLen = 0;
        try
        {
            var ocr = Engine.Value;
            if (ocr == null) return empty;
            // Skip browser top chrome (y < 8%) and OS taskbar (y > 95%) so slots go to viewport/scene/map labels.
            int yTop = (int)(shot.Height * 0.08);
            int yBot = (int)(shot.Height * 0.95);
            var bodyRect = new Rectangle(0, yTop, shot.Width, Math.Max(32, yBot - yTop));
            int maxDim = (int)OcrEngine.MaxImageDimension;
            double scaleX = 1.0, scaleY = 1.0;
            Rectangle lockRect = bodyRect;
            if (maxDim > 0 && (bodyRect.Width > maxDim || bodyRect.Height > maxDim))
            {
                double s = Math.Min((double)maxDim / bodyRect.Width, (double)maxDim / bodyRect.Height);
                int nw = Math.Max(16, (int)Math.Round(bodyRect.Width * s));
                int nh = Math.Max(16, (int)Math.Round(bodyRect.Height * s));
                work = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(work))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g.DrawImage(shot, new Rectangle(0, 0, nw, nh), bodyRect, GraphicsUnit.Pixel);
                }
                scaleX = bodyRect.Width / (double)nw;
                scaleY = bodyRect.Height / (double)nh;
                ownsWork = true;
                lockRect = new Rectangle(0, 0, nw, nh);
            }
            else if (shot.PixelFormat != PixelFormat.Format32bppArgb)
            {
                work = shot.Clone(bodyRect, PixelFormat.Format32bppArgb);
                ownsWork = true;
                lockRect = new Rectangle(0, 0, bodyRect.Width, bodyRect.Height);
            }
            else
            {
                work = shot;
            }
            int w = lockRect.Width, h = lockRect.Height;
            ulong digest;
            bool cacheHit = false;
            List<SceneTextBox> cachedBoxes = null;
            var locked = work.LockBits(lockRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                digest = ComputeBgraDigest(locked.Scan0, locked.Stride, w, h) ^
                         ((ulong)shot.Width * 0x9E3779B97F4A7C15UL) ^ ((ulong)shot.Height * 0xC2B2AE3D27D4EB4FUL);
                lock (CacheGate)
                {
                    if (lastSceneScan != null && Environment.TickCount64 - lastSceneScan.AtTick <= 2500 &&
                        lastSceneScan.W == w && lastSceneScan.H == h && lastSceneScan.Hash == digest)
                    {
                        cacheHit = true;
                        cachedBoxes = lastSceneScan.Boxes.Count <= maxBoxes
                            ? new List<SceneTextBox>(lastSceneScan.Boxes)
                            : lastSceneScan.Boxes.Take(maxBoxes).ToList();
                    }
                }
                if (!cacheHit)
                    bgra = CopyLockedToPacked(locked, w, h, out bgraLen);
            }
            finally { work.UnlockBits(locked); }
            if (cacheHit) return cachedBoxes;
            using var sb = SoftwareBitmap.CreateCopyFromBuffer(
                bgra.AsBuffer(0, bgraLen), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
            var res = await ocr.RecognizeAsync(sb).AsTask(ct).ConfigureAwait(false);
            var list = new List<(SceneTextBox box, int rank, string pKey)>();
            if (res?.Lines != null)
            {
                foreach (var line in res.Lines)
                {
                    if (line.Words == null || line.Words.Count == 0) continue;
                    string txt;
                    try { txt = CollapseWsRx.Replace(PrivacyRedactor.RedactText((line.Text ?? "").Trim()), " "); }
                    catch { txt = CollapseWsRx.Replace((line.Text ?? "").Trim(), " "); }
                    if (txt.Length < 2 || txt.Length > 48 || AgentLoop.IsOwnCursorLabel(txt, "")) continue;
                    if (!HasAlnumRx.IsMatch(txt)) continue;
                    double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                    foreach (var wd in line.Words)
                    {
                        var r = wd.BoundingRect;
                        minX = Math.Min(minX, r.X); minY = Math.Min(minY, r.Y);
                        maxX = Math.Max(maxX, r.X + r.Width); maxY = Math.Max(maxY, r.Y + r.Height);
                    }
                    int bx = (int)Math.Round(minX * scaleX);
                    int by = yTop + (int)Math.Round(minY * scaleY);
                    int bw = Math.Max(4, (int)Math.Round((maxX - minX) * scaleX));
                    int bh = Math.Max(4, (int)Math.Round((maxY - minY) * scaleY));
                    int nx = Math.Clamp((int)Math.Round((bx + bw * 0.5) * 1000.0 / Math.Max(1, shot.Width)), 0, 1000);
                    int ny = Math.Clamp((int)Math.Round((by + bh * 0.5) * 1000.0 / Math.Max(1, shot.Height)), 0, 1000);
                    string pKey = NormalizeScenePersistKey(txt, nx, ny);
                    int persist;
                    lock (CacheGate)
                    {
                        long nowTick = Environment.TickCount64;
                        if (nowTick - lastSceneFrameTick > 25_000) SceneLinePersistence.Clear();
                        SceneLinePersistence.TryGetValue(pKey, out persist);
                    }
                    int rank = ComputeSceneBoxRank(txt, bh, persist);
                    list.Add((new SceneTextBox(txt, nx, ny, new Rectangle(bx, by, bw, bh)), rank, pKey));
                }
            }
            lock (CacheGate)
            {
                lastSceneFrameTick = Environment.TickCount64;
                var seenNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in list) seenNow.Add(item.pKey);
                foreach (var k in SceneLinePersistence.Keys.Where(k => !seenNow.Contains(k)).ToList())
                    SceneLinePersistence.Remove(k);
                foreach (var k in seenNow)
                {
                    if (SceneLinePersistence.Count > 128 && !SceneLinePersistence.ContainsKey(k)) continue;
                    SceneLinePersistence[k] = SceneLinePersistence.TryGetValue(k, out int c) ? Math.Min(c + 1, 20) : 1;
                }
            }
            var allBoxes = list
                .OrderByDescending(x => x.rank)
                .Select(x => x.box)
                .ToList();
            lock (CacheGate)
                lastSceneScan = new CachedSceneScan(Environment.TickCount64, w, h, digest, allBoxes);
            return allBoxes.Count <= maxBoxes ? allBoxes : allBoxes.Take(maxBoxes).ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return empty; }
        finally
        {
            if (bgra != null) ArrayPool<byte>.Shared.Return(bgra);
            if (ownsWork) work?.Dispose();
            Gate.Release();
        }
    }

    internal static string FormatSceneScan(IReadOnlyList<SceneTextBox> boxes)
    {
        if (boxes == null || boxes.Count == 0) return "";
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < boxes.Count; i++)
        {
            if (i > 0) sb.Append(" | ");
            string safeText;
            try { safeText = PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(boxes[i].Text)); }
            catch { safeText = PrivacyRedactor.SanitizeUntrustedScreenData(boxes[i].Text); }
            sb.Append('"').Append(safeText).Append("\" @[").Append(boxes[i].NormX).Append(',').Append(boxes[i].NormY).Append(']');
            if (sb.Length > 600) break;
        }
        string scripts = DescribeScripts(string.Join(" ", boxes.Select(b => b.Text)));
        if (scripts.Length > 0) sb.Append(" [scripts: ").Append(scripts).Append(']');
        return sb.ToString();
    }

    /// <summary>Reports non-ASCII Unicode writing scripts / distinctive diacritics found in text (pure linguistic metadata).</summary>
    internal static string DescribeScripts(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var found = new List<string>(4);
        bool cyr = false, grk = false, heb = false, arb = false, geo = false, cjk = false, hgl = false, jpn = false, tha = false, dev = false, extLat = false;
        foreach (char c in text)
        {
            if (c is >= '\u0400' and <= '\u04FF') cyr = true;
            else if (c is >= '\u0370' and <= '\u03FF') grk = true;
            else if (c is >= '\u0590' and <= '\u05FF') heb = true;
            else if (c is >= '\u0600' and <= '\u06FF') arb = true;
            else if (c is >= '\u10A0' and <= '\u10FF') geo = true;
            else if (c is >= '\u3040' and <= '\u30FF') jpn = true;
            else if (c is >= '\uAC00' and <= '\uD7AF') hgl = true;
            else if (c is >= '\u4E00' and <= '\u9FFF') cjk = true;
            else if (c is >= '\u0E00' and <= '\u0E7F') tha = true;
            else if (c is >= '\u0900' and <= '\u097F') dev = true;
            else if (c is >= '\u00C0' and <= '\u024F') extLat = true;
        }
        if (cyr) found.Add("Cyrillic");
        if (grk) found.Add("Greek");
        if (heb) found.Add("Hebrew");
        if (arb) found.Add("Arabic");
        if (geo) found.Add("Georgian");
        if (jpn) found.Add("Japanese");
        if (hgl) found.Add("Hangul");
        if (cjk) found.Add("CJK");
        if (tha) found.Add("Thai");
        if (dev) found.Add("Devanagari");
        if (extLat) found.Add("ExtendedLatin");
        return string.Join(", ", found);
    }

    static double TokenSimilarity(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
        if (a == b) return 1.0;
        int n = a.Length, m = b.Length;
        if (Math.Abs(n - m) > Math.Max(n, m) / 2) return 0;
        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;
        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return 1.0 - (double)prev[m] / Math.Max(n, m);
    }

    static byte[] ToBgraBytes(Bitmap bmp, out int w, out int h, out int length) =>
        ToBgraBytes(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height), out w, out h, out length);

    static byte[] ToBgraBytes(Bitmap bmp, Rectangle rect, out int w, out int h, out int length)
    {
        w = rect.Width;
        h = rect.Height;
        int rowBytes = w * 4;
        length = rowBytes * h;
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var buf = ArrayPool<byte>.Shared.Rent(length);
            if (data.Stride == rowBytes)
                Marshal.Copy(data.Scan0, buf, 0, length);
            else
                for (int y = 0; y < h; y++)
                    Marshal.Copy(data.Scan0 + (nint)y * data.Stride, buf, y * rowBytes, rowBytes);
            return buf;
        }
        finally { bmp.UnlockBits(data); }
    }
}
