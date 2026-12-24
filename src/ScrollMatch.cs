// Adapted from yiss/parachute (Apache-2.0): ParachuteVision/ScrollMatch.swift.
using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;

namespace Lightning;

/// <summary>Sub-millisecond vertical scroll shift detector using row-signature sequence matching.</summary>
internal static class ScrollMatch
{
    const int MaxSamples = 32;
    const int StripWidth = 16;

    static bool VerifyShift(ReadOnlySpan<uint> cur, ReadOnlySpan<uint> prev, int n, int shift)
    {
        if (shift <= -n || shift >= n) return false;
        int a = shift > 0 ? 0 : -shift;
        int b = shift > 0 ? n - shift : n;
        if (b <= a + 8) return false;

        int matches = 0, varyingTotal = 0, varyingMatches = 0;
        for (int k = a; k < b; k++)
        {
            bool eq = cur[k] == prev[k + shift];
            if (eq) matches++;
            if (k > a && cur[k] != cur[k - 1])
            {
                varyingTotal++;
                if (eq) varyingMatches++;
            }
        }
        if (matches * 10 < (b - a) * 8) return false;
        // Reject sparse/uniform backgrounds that pass on blank-row equality alone.
        if (varyingTotal < 2) return false;
        if (varyingMatches * 10 < varyingTotal * 7) return false;
        return true;
    }

    /// <summary>
    /// Find vertical shift dy where cur[i] == prev[i + dy] (dy &gt; 0 means content moved up, i.e. scrolled down).
    /// Returns 0 when evidently stationary, null when undecided or when the region is flat/blank.
    /// Zero heap allocations: votes live on the stack.
    /// </summary>
    internal static int? ColumnShift(ReadOnlySpan<uint> cur, ReadOnlySpan<uint> prev)
    {
        int n = Math.Min(cur.Length, prev.Length);
        if (n < 24) return null;

        int curChanges = 0, prevChanges = 0;
        for (int k = 1; k < n; k++)
        {
            if (cur[k] != cur[k - 1]) curChanges++;
            if (prev[k] != prev[k - 1]) prevChanges++;
        }
        // Sharp rejection of flat/blank regions: without row variation any shift is indistinguishable.
        if (curChanges < 4 || prevChanges < 4) return null;

        // Identical varied frames are conclusively stationary even when repeated rows defeat unique-row voting.
        bool identical = true;
        for (int k = 0; k < n; k++)
        {
            if (cur[k] != prev[k]) { identical = false; break; }
        }
        if (identical) return 0;

        Span<int> voteDy = stackalloc int[MaxSamples];
        Span<int> voteN = stackalloc int[MaxSamples];
        Span<int> sampleIdx = stackalloc int[MaxSamples];
        int voteCount = 0, total = 0, samples = 0;
        int step = Math.Max(1, n / (MaxSamples * 2));
        int i = 1;
        while (i + 1 < n && samples < MaxSamples)
        {
            uint v = cur[i];
            if (v != cur[i - 1] && v != cur[i + 1])
            {
                sampleIdx[samples++] = i;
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
                    for (int vi = 0; vi < voteCount; vi++)
                        if (voteDy[vi] == dy) { k = vi; break; }
                    if (k >= 0) voteN[k]++;
                    else if (voteCount < MaxSamples)
                    {
                        voteDy[voteCount] = dy;
                        voteN[voteCount] = 1;
                        voteCount++;
                    }
                }
                i += step;
            }
            else
            {
                i++;
            }
        }
        if (voteCount > 0 && total > 0)
        {
            int bestIdx = 0;
            for (int vi = 1; vi < voteCount; vi++)
                if (voteN[vi] > voteN[bestIdx]) bestIdx = vi;
            int bestN = voteN[bestIdx];
            if (bestN >= 3 && bestN * 2 >= total)
            {
                int shift = voteDy[bestIdx];
                if (VerifyShift(cur, prev, n, shift)) return shift;
            }
        }

        // Fallback for list/card layouts with repeated row signatures: vote bounded occurrences (<=4) per sample
        // so periodic rows cannot fan out into unbounded candidates.
        const int maxFallbackVotes = MaxSamples * 4;
        Span<int> fDy = stackalloc int[maxFallbackVotes];
        Span<int> fN = stackalloc int[maxFallbackVotes];
        int fCount = 0, fSamples = 0;
        for (int si = 0; si < samples; si++)
        {
            int i0 = sampleIdx[si];
            uint v = cur[i0];
            int occurrences = 0;
            for (int j = 0; j < n; j++)
            {
                if (prev[j] != v) continue;
                if (++occurrences > 4) break;
            }
            if (occurrences == 0 || occurrences > 4) continue;
            fSamples++;
            for (int j = 0; j < n; j++)
            {
                if (prev[j] != v) continue;
                int dy = j - i0;
                if (dy <= -n + 8 || dy >= n - 8) continue;
                int k = -1;
                for (int vi = 0; vi < fCount; vi++)
                    if (fDy[vi] == dy) { k = vi; break; }
                if (k >= 0) fN[k]++;
                else if (fCount < maxFallbackVotes)
                {
                    fDy[fCount] = dy;
                    fN[fCount] = 1;
                    fCount++;
                }
            }
        }
        if (fCount > 0 && fSamples >= 3)
        {
            for (int tried = 0; tried < 4; tried++)
            {
                int bi = -1;
                for (int vi = 0; vi < fCount; vi++)
                {
                    if (fN[vi] < 0) continue;
                    if (bi < 0 || fN[vi] > fN[bi] ||
                        (fN[vi] == fN[bi] && Math.Abs(fDy[vi]) < Math.Abs(fDy[bi])))
                        bi = vi;
                }
                if (bi < 0 || fN[bi] < 3 || fN[bi] * 2 < fSamples) break;
                int shift = fDy[bi];
                if (VerifyShift(cur, prev, n, shift)) return shift;
                fN[bi] = -1;
            }
        }
        return null;
    }

    /// <summary>Detect vertical scroll pixel shift across 3 body strips (skips top chrome and bottom taskbar).</summary>
    internal static int? DetectVerticalShift(Bitmap prev, Bitmap cur) =>
        DetectVerticalShift(prev, cur, null);

    /// <summary>ROI-scoped overload so multi-monitor bezel dead zones never distort scroll strips.</summary>
    internal static int? DetectVerticalShift(Bitmap prev, Bitmap cur, Rectangle? roi)
    {
        if (prev == null || cur == null || prev.Width != cur.Width || prev.Height != cur.Height)
            return null;
        if (ReferenceEquals(prev, cur)) return 0;
        int bppPrev = BytesPerPixel(prev.PixelFormat);
        int bppCur = BytesPerPixel(cur.PixelFormat);
        if (bppPrev == 0 || bppCur == 0) return null;

        Rectangle full = new(0, 0, prev.Width, prev.Height);
        Rectangle area = roi.HasValue ? Rectangle.Intersect(roi.Value, full) : full;
        if (area.Width < 64 || area.Height < 80) return null;

        int y0 = area.Y + (int)(area.Height * 0.14);
        int y1 = area.Y + (int)(area.Height * 0.92);
        if (y1 > area.Bottom) y1 = area.Bottom;
        if (y1 <= y0) return null;
        int rows = y1 - y0;
        if (rows < 32) return null;

        int stripW = Math.Min(StripWidth, area.Width);
        int maxStart = area.Width - stripW;
        if (stripW < 8 || maxStart < 0) return null;

        Span<int> found = stackalloc int[3];
        int foundCount = 0;
        int zeroCount = 0;

        var rect = new Rectangle(area.X, y0, area.Width, rows);
        BitmapData bdPrev = null, bdCur = null;
        uint[] sigPrev = null, sigCur = null, rawBuf = null;
        try
        {
            bdPrev = prev.LockBits(rect, ImageLockMode.ReadOnly, prev.PixelFormat);
            bdCur = cur.LockBits(rect, ImageLockMode.ReadOnly, cur.PixelFormat);
            sigPrev = ArrayPool<uint>.Shared.Rent(rows);
            sigCur = ArrayPool<uint>.Shared.Rent(rows);
            rawBuf = ArrayPool<uint>.Shared.Rent(rows);

            int c0 = area.Width / 4, c1 = area.Width / 2, c2 = (area.Width * 3) / 4;
            for (int c = 0; c < 3; c++)
            {
                int center = c == 0 ? c0 : (c == 1 ? c1 : c2);
                int sx = Math.Clamp(center - stripW / 2, 0, maxStart);
                HashStrip(bdPrev, bppPrev, sx, stripW, rows, sigPrev, rawBuf);
                HashStrip(bdCur, bppCur, sx, stripW, rows, sigCur, rawBuf);
                int? dy = ColumnShift(sigCur.AsSpan(0, rows), sigPrev.AsSpan(0, rows));
                if (dy is not { } d) continue;
                if (d == 0) zeroCount++;
                found[foundCount++] = d;
            }
        }
        catch { return null; }
        finally
        {
            if (bdPrev != null) try { prev.UnlockBits(bdPrev); } catch { }
            if (bdCur != null) try { cur.UnlockBits(bdCur); } catch { }
            if (sigPrev != null) ArrayPool<uint>.Shared.Return(sigPrev);
            if (sigCur != null) ArrayPool<uint>.Shared.Return(sigCur);
            if (rawBuf != null) ArrayPool<uint>.Shared.Return(rawBuf);
        }

        if (foundCount == 0) return null;
        if (foundCount == 1)
            return found[0];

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
                return (int)Math.Round((double)sum / agree, MidpointRounding.AwayFromZero);
        }
        return zeroCount >= 2 ? 0 : null;
    }

    static int BytesPerPixel(PixelFormat pf) => pf switch
    {
        PixelFormat.Format24bppRgb => 3,
        PixelFormat.Format32bppArgb or PixelFormat.Format32bppPArgb or PixelFormat.Format32bppRgb => 4,
        _ => 0
    };

    static unsafe void HashStrip(BitmapData bd, int bpp, int startX, int width, int rows, uint[] dst, uint[] raw)
    {
        if (bd == null || dst == null || raw == null) return;
        if (startX < 0) startX = 0;
        if (startX + width > bd.Width) width = bd.Width - startX;
        if (width < 4) { Array.Clear(dst, 0, rows); return; }
        if (rows > bd.Height) rows = bd.Height;
        if (rows <= 0) return;
        byte* basePtr = (byte*)bd.Scan0;
        int stride = bd.Stride;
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
