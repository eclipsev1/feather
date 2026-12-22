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
    sealed record CachedSceneScan(long AtTick, int W, int H, ulong Hash, List<SceneTextBox> Boxes);
    static CachedSceneScan lastSceneScan;

    static readonly Lazy<OcrEngine> Engine = new(() =>
        OcrEngine.TryCreateFromUserProfileLanguages() ?? OcrEngine.TryCreateFromLanguage(new Language("en-US")));
    static readonly SemaphoreSlim Gate = new(1, 1);
    // BlinkDive-style 5-second OCR reuse cache keyed by exact crop dimensions + sampled BGRA digest.
    sealed record CachedOcr(long AtTick, int W, int H, ulong Hash, IReadOnlyList<OcrLine> Lines, double ScaleX, double ScaleY);
    static readonly object CacheGate = new();
    static CachedOcr lastOcrCache;
    internal static int CacheHits { get; private set; }

    static ulong ComputeBgraDigest(byte[] bgra, int w, int h)
    {
        // Fast FNV-1a stride sample over BGRA buffer (~0.02 ms) — exact enough to detect any UI text/color change.
        ulong hash = 14695981039346656037UL;
        int len = bgra.Length;
        int step = Math.Max(4, (len / 2048) & ~3);
        for (int i = 0; i < len; i += step)
        {
            hash ^= bgra[i]; hash *= 1099511628211UL;
            if (i + 2 < len) { hash ^= bgra[i + 2]; hash *= 1099511628211UL; }
        }
        hash ^= (ulong)(w * 397 ^ h);
        return hash * 1099511628211UL;
    }

    static string Norm(string s) =>
        Regex.Replace((s ?? "").ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();

    internal static async Task<OcrMatch> FindTextInRegionAsync(
        Bitmap shot, string target, Rectangle? roi = null, Point? nearPt = null, CancellationToken ct = default)
    {
        if (shot == null || string.IsNullOrWhiteSpace(target)) return null;
        string want = Norm(target);
        if (want.Length < 2 || want.Length > 48) return null;
        // Strip leading generic action/role words ("the Skip Ad button" -> "skip ad").
        want = Regex.Replace(want, @"^(?:the|a|an)\s+", "");
        want = Regex.Replace(want, @"\s+(?:button|btn|link|icon|tab|option|item|control|text|label)$", "").Trim();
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
            try
            {
                bool ownsWork = false;
                if (cropRect == full) work = shot;
                else { work = shot.Clone(cropRect, PixelFormat.Format32bppArgb); ownsWork = true; }

                int maxDim = (int)OcrEngine.MaxImageDimension;
                double scaleX = 1.0, scaleY = 1.0;
                // Ported from Echo win_ocr.py: 2x Bicubic upscale on small local ROI crops boosts 10-13px UI text recall dramatically.
                if (roi.HasValue && work.Width <= 500 && work.Height <= 300 && (maxDim <= 0 || (work.Width * 2 <= maxDim && work.Height * 2 <= maxDim)))
                {
                    int nw = work.Width * 2, nh = work.Height * 2;
                    var up = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(up))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(work, 0, 0, nw, nh);
                    }
                    scaleX = 0.5;
                    scaleY = 0.5;
                    if (ownsWork) work.Dispose();
                    work = up;
                    ownsWork = true;
                }
                else if (maxDim > 0 && (work.Width > maxDim || work.Height > maxDim))
                {
                    double s = Math.Min((double)maxDim / work.Width, (double)maxDim / work.Height);
                    int nw = Math.Max(16, (int)Math.Round(work.Width * s));
                    int nh = Math.Max(16, (int)Math.Round(work.Height * s));
                    var resized = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(resized))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                        g.DrawImage(work, 0, 0, nw, nh);
                    }
                    scaleX = work.Width / (double)nw;
                    scaleY = work.Height / (double)nh;
                    if (ownsWork) work.Dispose();
                    work = resized;
                    ownsWork = true;
                }

                byte[] bgra = ToBgraBytes(work, out int w, out int h);
                ulong digest = ComputeBgraDigest(bgra, w, h);
                IReadOnlyList<OcrLine> lines = null;
                lock (CacheGate)
                {
                    if (lastOcrCache != null && Environment.TickCount64 - lastOcrCache.AtTick <= 5000 &&
                        lastOcrCache.W == w && lastOcrCache.H == h && lastOcrCache.Hash == digest)
                    {
                        lines = lastOcrCache.Lines;
                        scaleX = lastOcrCache.ScaleX;
                        scaleY = lastOcrCache.ScaleY;
                        CacheHits++;
                    }
                }
                if (lines == null)
                {
                    using var sb = SoftwareBitmap.CreateCopyFromBuffer(
                        bgra.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
                    var result = await ocr.RecognizeAsync(sb).AsTask(ct).ConfigureAwait(false);
                    lines = result?.Lines;
                    if (lines != null)
                    {
                        lock (CacheGate)
                            lastOcrCache = new CachedOcr(Environment.TickCount64, w, h, digest, lines, scaleX, scaleY);
                    }
                }
                if (lines == null || lines.Count == 0)
                {
                    if (ownsWork) work.Dispose();
                    return null;
                }

                OcrMatch best = null;
                double bestDist = double.MaxValue;
                string[] wantWords = want.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                foreach (var line in lines)
                {
                    if (line.Words == null || line.Words.Count == 0) continue;
                    // Never match Feather's own captured HUD caption/tooltip text ("looking for: ...", "Clicking ...").
                    if (AgentLoop.IsOwnCursorLabel(line.Text, target)) continue;
                    int wc = line.Words.Count;
                    // Check exact contiguous word spans of length == wantWords.Length first, then full line.
                    for (int i = 0; i < wc; i++)
                    {
                        if (i + wantWords.Length <= wc)
                        {
                            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                            var joined = new System.Text.StringBuilder();
                            for (int k = 0; k < wantWords.Length; k++)
                            {
                                var wd = line.Words[i + k];
                                if (k > 0) joined.Append(' ');
                                joined.Append(Norm(wd.Text));
                                var r = wd.BoundingRect;
                                minX = Math.Min(minX, r.X); minY = Math.Min(minY, r.Y);
                                maxX = Math.Max(maxX, r.X + r.Width); maxY = Math.Max(maxY, r.Y + r.Height);
                            }
                            string span = joined.ToString().Trim();
                            int sc = span == want ? 100
                                : (span.StartsWith(want, StringComparison.Ordinal) && want.Length >= 3 ? 78
                                : (want.Length >= 4 && TokenSimilarity(want, span) >= 0.78 ? 74 : 0));
                            if (sc > 0)
                            {
                                int bx = vs.Left + cropRect.X + (int)Math.Round(minX * scaleX);
                                int by = vs.Top + cropRect.Y + (int)Math.Round(minY * scaleY);
                                int bw = Math.Max(4, (int)Math.Round((maxX - minX) * scaleX));
                                int bh = Math.Max(4, (int)Math.Round((maxY - minY) * scaleY));
                                int cx = bx + bw / 2, cy = by + bh / 2;
                                double dist = nearPt.HasValue
                                    ? Math.Sqrt(Math.Pow(cx - nearPt.Value.X, 2) + Math.Pow(cy - nearPt.Value.Y, 2))
                                    : 0;
                                if (best == null || sc > best.Score || (sc == best.Score && dist < bestDist))
                                {
                                    best = new OcrMatch(line.Text, cx, cy, new Rectangle(bx, by, bw, bh), sc);
                                    bestDist = dist;
                                }
                            }
                        }
                    }
                    // Whole-line match fallback for merged OCR tokens.
                    string lt = Norm(line.Text);
                    if (lt.Length >= want.Length && (lt == want || (want.Length >= 4 && lt.Contains(want, StringComparison.Ordinal))))
                    {
                        double minX = line.Words.Min(x => x.BoundingRect.X);
                        double minY = line.Words.Min(x => x.BoundingRect.Y);
                        double maxX = line.Words.Max(x => x.BoundingRect.X + x.BoundingRect.Width);
                        double maxY = line.Words.Max(x => x.BoundingRect.Y + x.BoundingRect.Height);
                        int sc = lt == want ? 95 : 65;
                        int bx = vs.Left + cropRect.X + (int)Math.Round(minX * scaleX);
                        int by = vs.Top + cropRect.Y + (int)Math.Round(minY * scaleY);
                        int bw = Math.Max(4, (int)Math.Round((maxX - minX) * scaleX));
                        int bh = Math.Max(4, (int)Math.Round((maxY - minY) * scaleY));
                        int cx = bx + bw / 2, cy = by + bh / 2;
                        double dist = nearPt.HasValue
                            ? Math.Sqrt(Math.Pow(cx - nearPt.Value.X, 2) + Math.Pow(cy - nearPt.Value.Y, 2))
                            : 0;
                        if (best == null || sc > best.Score || (sc == best.Score && dist < bestDist))
                        {
                            best = new OcrMatch(line.Text, cx, cy, new Rectangle(bx, by, bw, bh), sc);
                            bestDist = dist;
                        }
                    }
                }
                if (ownsWork) work.Dispose();
                return best;
            }
            catch
            {
                return null;
            }
        }
        finally { Gate.Release(); }
    }

    /// <summary>Zooms into a local window around a VLM prediction and snaps to exact rendered text bounds.</summary>
    internal static async Task<OcrMatch> SnapToTextAsync(
        Bitmap shot, string target, int approxScreenX, int approxScreenY, int radiusX = 220, int radiusY = 120, CancellationToken ct = default)
    {
        var vs = Actions.VirtualScreen;
        int lx = approxScreenX - vs.Left;
        int ly = approxScreenY - vs.Top;
        var roi = new Rectangle(lx - radiusX, ly - radiusY, radiusX * 2, radiusY * 2);
        return await FindTextInRegionAsync(shot, target, roi, new Point(approxScreenX, approxScreenY), ct).ConfigureAwait(false);
    }

    /// <summary>Reads all visible text in a zoomed crop (2x bicubic upscale when small) plus Unicode script hints (~15 ms CPU, 0 VRAM).</summary>
    internal static async Task<string> ReadAllTextAsync(Bitmap crop, CancellationToken ct = default)
    {
        if (crop == null || crop.Width < 16 || crop.Height < 16) return "";
        if (!await Gate.WaitAsync(150, ct).ConfigureAwait(false)) return "";
        Bitmap work = null;
        bool ownsWork = false;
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

            byte[] bgra = ToBgraBytes(work, out int w, out int h);
            using var sb = SoftwareBitmap.CreateCopyFromBuffer(
                bgra.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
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
        catch { return ""; }
        finally
        {
            if (ownsWork) work?.Dispose();
            Gate.Release();
        }
    }

    static string JoinOcrLines(OcrResult res)
    {
        if (res?.Lines == null || res.Lines.Count == 0) return "";
        string joined = string.Join(" | ", res.Lines
            .Select(l => (l.Text ?? "").Trim())
            .Where(t => t.Length > 0 && !AgentLoop.IsOwnCursorLabel(t, "")));
        return joined.Length > 320 ? joined[..317] + "..." : joined;
    }

    /// <summary>Percentile-stretched grayscale BGRA buffer for low-contrast / faded street signs; auto-inverts predominantly dark backgrounds.</summary>
    internal static byte[] StretchContrastGray(byte[] bgra, int w, int h)
    {
        int pixels = w * h;
        if (bgra == null || pixels <= 0 || bgra.Length < pixels * 4) return null;
        var hist = new int[256];
        long sum = 0;
        for (int i = 0; i < pixels * 4; i += 4)
        {
            int lum = (bgra[i] * 29 + bgra[i + 1] * 150 + bgra[i + 2] * 77) >> 8;
            hist[lum]++;
            sum += lum;
        }
        int lo = 0, hi = 255, acc = 0;
        int loCut = Math.Max(1, pixels / 50), hiCut = pixels - loCut;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (lo == 0 && acc >= loCut) lo = i;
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
        string clean = Regex.Replace((text ?? "").ToLowerInvariant(), @"[^\p{L}\p{N}]", "");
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
        try
        {
            var ocr = Engine.Value;
            if (ocr == null) return empty;
            // Skip browser top chrome (y < 8%) and OS taskbar (y > 95%) so slots go to viewport/scene/map labels.
            int yTop = (int)(shot.Height * 0.08);
            int yBot = (int)(shot.Height * 0.95);
            var bodyRect = new Rectangle(0, yTop, shot.Width, Math.Max(32, yBot - yTop));
            work = shot.Clone(bodyRect, PixelFormat.Format32bppArgb);
            ownsWork = true;
            byte[] bgra = ToBgraBytes(work, out int w, out int h);
            ulong digest = ComputeBgraDigest(bgra, w, h);
            lock (CacheGate)
            {
                if (lastSceneScan != null && Environment.TickCount64 - lastSceneScan.AtTick <= 5000 &&
                    lastSceneScan.W == w && lastSceneScan.H == h && lastSceneScan.Hash == digest)
                    return lastSceneScan.Boxes;
            }
            using var sb = SoftwareBitmap.CreateCopyFromBuffer(
                bgra.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
            var res = await ocr.RecognizeAsync(sb).AsTask(ct).ConfigureAwait(false);
            var list = new List<(SceneTextBox box, int rank)>();
            if (res?.Lines != null)
            {
                foreach (var line in res.Lines)
                {
                    if (line.Words == null || line.Words.Count == 0) continue;
                    string txt = Regex.Replace((line.Text ?? "").Trim(), @"\s+", " ");
                    if (txt.Length < 2 || txt.Length > 48 || AgentLoop.IsOwnCursorLabel(txt, "")) continue;
                    if (!Regex.IsMatch(txt, @"[\p{L}\p{N}]")) continue;
                    double minX = line.Words.Min(wd => wd.BoundingRect.X);
                    double minY = line.Words.Min(wd => wd.BoundingRect.Y);
                    double maxX = line.Words.Max(wd => wd.BoundingRect.X + wd.BoundingRect.Width);
                    double maxY = line.Words.Max(wd => wd.BoundingRect.Y + wd.BoundingRect.Height);
                    int bx = (int)Math.Round(minX);
                    int by = yTop + (int)Math.Round(minY);
                    int bw = Math.Max(4, (int)Math.Round(maxX - minX));
                    int bh = Math.Max(4, (int)Math.Round(maxY - minY));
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
                    list.Add((new SceneTextBox(txt, nx, ny, new Rectangle(bx, by, bw, bh)), rank));
                }
            }
            lock (CacheGate)
            {
                lastSceneFrameTick = Environment.TickCount64;
                var seenNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in list)
                    seenNow.Add(NormalizeScenePersistKey(item.box.Text, item.box.NormX, item.box.NormY));
                foreach (var k in SceneLinePersistence.Keys.Where(k => !seenNow.Contains(k)).ToList())
                    SceneLinePersistence.Remove(k);
                foreach (var k in seenNow)
                {
                    if (SceneLinePersistence.Count > 128 && !SceneLinePersistence.ContainsKey(k)) continue;
                    SceneLinePersistence[k] = SceneLinePersistence.TryGetValue(k, out int c) ? Math.Min(c + 1, 20) : 1;
                }
            }
            var boxes = list
                .OrderByDescending(x => x.rank)
                .Select(x => x.box)
                .Take(maxBoxes)
                .ToList();
            lock (CacheGate)
                lastSceneScan = new CachedSceneScan(Environment.TickCount64, w, h, digest, boxes);
            return boxes;
        }
        catch { return empty; }
        finally
        {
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
            sb.Append('"').Append(boxes[i].Text).Append("\" @[").Append(boxes[i].NormX).Append(',').Append(boxes[i].NormY).Append(']');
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

    static byte[] ToBgraBytes(Bitmap bmp, out int w, out int h)
    {
        w = bmp.Width;
        h = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var buf = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, buf, y * w * 4, w * 4);
            return buf;
        }
        finally { bmp.UnlockBits(data); }
    }
}
