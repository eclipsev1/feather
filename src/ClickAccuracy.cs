using System.Drawing;
using System.Drawing.Imaging;

namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's ClickAccuracy.
/// Dual-ROI (wide 160x160 + tight 48x48) pixel-change detector so tiny checkboxes/toggles
/// aren't misread as missed clicks, plus thread-safe per-model click accuracy stats.
/// </summary>
internal static class ClickAccuracy
{
    internal sealed record Sample(string Model, bool? OnControl, bool Snapped, bool ChangedNothing, bool Failed);

    static readonly object Gate = new();
    static readonly List<Sample> Samples = new();
    const int MaxSamples = 1000;

    internal static void Record(string model, bool? onControl, bool snapped, bool changedNothing, bool failed)
    {
        lock (Gate)
        {
            Samples.Add(new Sample(model ?? "", onControl, snapped, changedNothing, failed));
            if (Samples.Count > MaxSamples) Samples.RemoveAt(0);
        }
    }

    internal static string SummaryLine()
    {
        List<Sample> snap;
        lock (Gate) snap = Samples.ToList();
        if (snap.Count == 0) return "no clicks recorded yet";
        return string.Join(" | ", snap.GroupBy(s => s.Model).Select(g =>
        {
            int total = g.Count();
            int snapped = g.Count(x => x.Snapped);
            int unchanged = g.Count(x => x.ChangedNothing);
            int failed = g.Count(x => x.Failed);
            return $"{(g.Key.Length > 0 ? g.Key : "local")}: {total} clicks (snap={snapped} noop={unchanged} fail={failed})";
        }));
    }

    /// <summary>True only when BOTH wide (160x160) and tight (48x48) ROIs around (screenX, screenY) look identical.</summary>
    internal static bool LeftPixelsUnchanged(Bitmap before, Bitmap after, int screenX, int screenY)
    {
        Bitmap ba = null, bb = null;
        bool ownA = false, ownB = false;
        BitmapData bdA = null, bdB = null;
        try
        {
            if (before == null || after == null) return false;
            if (ReferenceEquals(before, after)) return true;
            if (before.Width != after.Width || before.Height != after.Height) return false;
            ba = ToComparable(before, out ownA);
            bb = ToComparable(after, out ownB);
            int bppA = Image.GetPixelFormatSize(ba.PixelFormat) / 8;
            int bppB = Image.GetPixelFormatSize(bb.PixelFormat) / 8;
            if (bppA < 3 || bppB < 3) return false;
            var vs = Actions.VirtualScreen;
            long lxLong = (long)screenX - vs.Left, lyLong = (long)screenY - vs.Top;
            if (lxLong < int.MinValue || lxLong > int.MaxValue || lyLong < int.MinValue || lyLong > int.MaxValue) return false;
            int lx = (int)lxLong, ly = (int)lyLong;
            if (lx < 0 || ly < 0 || lx >= ba.Width || ly >= ba.Height) return false;
            var full = new Rectangle(0, 0, ba.Width, ba.Height);
            // One full-frame lock per bitmap instead of four sub-rect LockBits copies keeps this under ~0.15 ms.
            bdA = ba.LockBits(full, ImageLockMode.ReadOnly, ba.PixelFormat);
            bdB = bb.LockBits(full, ImageLockMode.ReadOnly, bb.PixelFormat);
            var wide = RegionDiffLocked(bdA, bdB, bppA, bppB, ba.Width, ba.Height, lx, ly, 80, 0, out _);
            if (wide.meanAbs >= 0.008 || wide.changedFrac >= 0.025) return false;
            var tight = RegionDiffLocked(bdA, bdB, bppA, bppB, ba.Width, ba.Height, lx, ly, 24, 1, out bool thinLineOnly);
            // A blinking text caret or thin focus underline is a 1-2 px line; do not report that as a UI change.
            if (thinLineOnly) return true;
            return tight.meanAbs < 0.005 && tight.changedFrac < 0.007;
        }
        catch { return false; }
        finally
        {
            if (bdB != null && bb != null) { try { bb.UnlockBits(bdB); } catch { } }
            if (bdA != null && ba != null) { try { ba.UnlockBits(bdA); } catch { } }
            if (ownB) bb?.Dispose();
            if (ownA) ba?.Dispose();
        }
    }

    static unsafe (double meanAbs, double changedFrac) RegionDiffLocked(
        BitmapData a, BitmapData b, int bppA, int bppB, int width, int height, int cx, int cy, int half, int sampleStep, out bool thinLineOnly)
    {
        thinLineOnly = false;
        int x0 = (int)Math.Clamp((long)cx - half, 0, width);
        int y0 = (int)Math.Clamp((long)cy - half, 0, height);
        int x1 = (int)Math.Clamp((long)cx + half, 0, width);
        int y1 = (int)Math.Clamp((long)cy + half, 0, height);
        int rw = x1 - x0, rh = y1 - y0;
        if (rw < 8 || rh < 8) return (1.0, 1.0);
        // Full 1px sampling on the tight 48x48 ROI catches tiny checkbox/radio toggles cleanly; wide ROI samples ~27x27.
        int step = sampleStep > 0 ? sampleStep : Math.Max(1, rw / 24);
        long sum = 0;
        int changed = 0, pixels = 0;
        int minCx = int.MaxValue, minCy = int.MaxValue, maxCx = int.MinValue, maxCy = int.MinValue;
        byte* baseA = (byte*)a.Scan0;
        byte* baseB = (byte*)b.Scan0;
        for (int y = y0; y < y1; y += step)
        {
            // Handle bottom-up bitmaps (negative Stride) without walking outside the locked scan.
            long rowA = a.Stride >= 0 ? (long)y * a.Stride : (long)(height - 1 - y) * -(long)a.Stride;
            long rowB = b.Stride >= 0 ? (long)y * b.Stride : (long)(height - 1 - y) * -(long)b.Stride;
            byte* pA = baseA + rowA;
            byte* pB = baseB + rowB;
            for (int x = x0; x < x1; x += step)
            {
                int oA = x * bppA;
                int oB = x * bppB;
                int d = Math.Abs(pA[oA] - pB[oB]) + Math.Abs(pA[oA + 1] - pB[oB + 1]) + Math.Abs(pA[oA + 2] - pB[oB + 2]);
                sum += d;
                if (d >= 36)
                {
                    changed++;
                    if (x < minCx) minCx = x;
                    if (x > maxCx) maxCx = x;
                    if (y < minCy) minCy = y;
                    if (y > maxCy) maxCy = y;
                }
                pixels++;
            }
        }
        if (changed > 0)
        {
            int cw = maxCx - minCx + 1, ch = maxCy - minCy + 1;
            thinLineOnly = Math.Min(cw, ch) <= 2 && Math.Max(cw, ch) >= 6;
        }
        return pixels > 0 ? (sum / (255.0 * pixels * 3), changed / (double)pixels) : (1.0, 1.0);
    }

    static Bitmap ToComparable(Bitmap src, out bool owned)
    {
        owned = false;
        PixelFormat pf = src.PixelFormat;
        if (pf == PixelFormat.Format32bppArgb || pf == PixelFormat.Format32bppRgb ||
            pf == PixelFormat.Format32bppPArgb || pf == PixelFormat.Format24bppRgb)
            return src;
        owned = true;
        var clone = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
        try
        {
            using (var g = Graphics.FromImage(clone))
                g.DrawImageUnscaled(src, 0, 0);
            return clone;
        }
        catch
        {
            clone.Dispose();
            owned = false;
            throw;
        }
    }
}
