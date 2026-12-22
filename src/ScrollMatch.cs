// Adapted from yiss/parachute (Apache-2.0): ParachuteVision/ScrollMatch.swift.
using System.Drawing;
using System.Drawing.Imaging;

namespace Lightning;

/// <summary>Sub-millisecond vertical scroll shift detector using row-signature sequence matching.</summary>
internal static class ScrollMatch
{
    /// <summary>
    /// Find vertical shift dy where cur[i] == prev[i + dy] (dy &gt; 0 means content moved up, i.e. scrolled down).
    /// Returns 0 when evidently stationary, null when undecided.
    /// </summary>
    internal static int? ColumnShift(ReadOnlySpan<uint> cur, ReadOnlySpan<uint> prev)
    {
        int n = Math.Min(cur.Length, prev.Length);
        if (n < 24) return null;
        const int maxSamples = 24;
        int step = Math.Max(1, n / (maxSamples * 2));
        var votes = new List<(int dy, int n)>(maxSamples);
        int total = 0, samples = 0;
        int i = 1;
        while (i + 1 < n && samples < maxSamples)
        {
            uint v = cur[i];
            if (v != cur[i - 1] && v != cur[i + 1])
            {
                samples++;
                int found = -1, cnt = 0;
                for (int j = 0; j < n; j++)
                {
                    if (prev[j] != v) continue;
                    cnt++;
                    found = j;
                    if (cnt > 1) break;
                }
                if (cnt == 1)
                {
                    int dy = found - i;
                    total++;
                    int k = -1;
                    for (int vi = 0; vi < votes.Count; vi++)
                        if (votes[vi].dy == dy) { k = vi; break; }
                    if (k >= 0) votes[k] = (dy, votes[k].n + 1);
                    else votes.Add((dy, 1));
                }
                i += step;
            }
            else
            {
                i++;
            }
        }
        if (votes.Count == 0) return null;
        var best = votes[0];
        for (int vi = 1; vi < votes.Count; vi++)
            if (votes[vi].n > best.n) best = votes[vi];
        if (best.n < 3 || best.n * 2 < total) return null;
        int shift = best.dy;
        if (shift == 0) return 0;
        int a = shift > 0 ? 0 : -shift;
        int b = shift > 0 ? n - shift : n;
        if (b <= a + 8) return null;
        int matches = 0;
        for (int k = a; k < b; k++)
            if (cur[k] == prev[k + shift]) matches++;
        return matches * 10 >= (b - a) * 8 ? shift : null;
    }

    /// <summary>Detect vertical scroll pixel shift across 3 body strips (skips top chrome and bottom taskbar).</summary>
    internal static int? DetectVerticalShift(Bitmap prev, Bitmap cur)
    {
        if (prev == null || cur == null || prev.Width != cur.Width || prev.Height != cur.Height)
            return null;
        if (ReferenceEquals(prev, cur)) return 0;
        int w = prev.Width, h = prev.Height;
        if (w < 64 || h < 80) return null;
        int bppPrev = BytesPerPixel(prev.PixelFormat);
        int bppCur = BytesPerPixel(cur.PixelFormat);
        if (bppPrev == 0 || bppCur == 0) return null;

        int y0 = (int)(h * 0.14);
        int y1 = (int)(h * 0.92);
        int rows = y1 - y0;
        if (rows < 32) return null;

        int[] stripX = [w / 4, w / 2, (w * 3) / 4];
        Span<int> found = stackalloc int[3];
        int foundCount = 0;
        int zeroCount = 0;

        var rect = new Rectangle(0, y0, w, rows);
        BitmapData bdPrev = null, bdCur = null;
        try
        {
            bdPrev = prev.LockBits(rect, ImageLockMode.ReadOnly, prev.PixelFormat);
            bdCur = cur.LockBits(rect, ImageLockMode.ReadOnly, cur.PixelFormat);
            var sigPrev = new uint[rows];
            var sigCur = new uint[rows];
            foreach (int cx in stripX)
            {
                int sx = Math.Clamp(cx - 8, 0, Math.Max(0, w - 16));
                HashStrip(bdPrev, bppPrev, sx, 16, rows, sigPrev);
                HashStrip(bdCur, bppCur, sx, 16, rows, sigCur);
                int? dy = ColumnShift(sigCur, sigPrev);
                if (dy is not { } d) continue;
                if (d == 0) zeroCount++;
                found[foundCount++] = d;
            }
        }
        catch { return null; }
        finally
        {
            if (bdPrev != null) prev.UnlockBits(bdPrev);
            if (bdCur != null) cur.UnlockBits(bdCur);
        }

        if (foundCount == 0) return null;
        if (foundCount == 1)
            return found[0] == 0 ? 0 : (Math.Abs(found[0]) >= 4 ? found[0] : null);

        // Pairwise consensus within +-1 px.
        for (int i = 0; i < foundCount; i++)
        {
            int agree = 1;
            int sum = found[i];
            for (int j = 0; j < foundCount; j++)
            {
                if (i == j) continue;
                if (Math.Abs(found[i] - found[j]) <= 1) { agree++; sum += found[j]; }
            }
            if (agree >= 2)
                return (int)Math.Round((double)sum / agree);
        }
        return zeroCount >= 2 ? 0 : null;
    }

    static int BytesPerPixel(PixelFormat pf) => pf switch
    {
        PixelFormat.Format24bppRgb => 3,
        PixelFormat.Format32bppArgb or PixelFormat.Format32bppPArgb or PixelFormat.Format32bppRgb => 4,
        _ => 0
    };

    static unsafe void HashStrip(BitmapData bd, int bpp, int startX, int width, int rows, uint[] dst)
    {
        byte* basePtr = (byte*)bd.Scan0;
        int stride = bd.Stride;
        uint[] raw = new uint[rows];
        for (int r = 0; r < rows; r++)
        {
            byte* row = basePtr + r * stride;
            uint h = 2166136261u;
            for (int x = startX; x < startX + width; x += 2)
            {
                int o = x * bpp;
                // Quantize low 3 bits to stay resilient to AA/compression jitter while preserving sharp line edges.
                uint q = (uint)((row[o] >> 3) | ((row[o + 1] >> 3) << 5) | ((row[o + 2] >> 3) << 10));
                h = (h ^ q) * 16777619u;
            }
            raw[r] = h;
        }
        // Fold 3-row vertical context so flat UI card/band edges remain unique while uniform backgrounds still collapse.
        for (int r = 0; r < rows; r++)
        {
            uint a = r > 0 ? raw[r - 1] : raw[r];
            uint b = raw[r];
            uint c = r + 1 < rows ? raw[r + 1] : raw[r];
            dst[r] = (a * 16777619u ^ b) * 16777619u ^ c;
        }
    }
}
