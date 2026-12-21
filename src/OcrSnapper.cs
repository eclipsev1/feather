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
