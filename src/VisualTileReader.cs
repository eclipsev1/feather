using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Lightning;

/// <summary>
/// Theme-agnostic, site-agnostic 4x4 sliding-number-tile grid detector and reader.
/// Finds any square 4x4 grid directly from pixels, learns the current board's tile-color map
/// via one batched Windows OCR pass on unknown colors only, and feeds verified boards to TilePlayer.
/// </summary>
internal static class VisualTileReader
{
    internal sealed record GridLayout(Rectangle[] Cells, int FrameX, int FrameY, int FrameW, int FrameH, int BgR, int BgG, int BgB);

    static readonly Lazy<OcrEngine> Engine = new(() =>
        OcrEngine.TryCreateFromLanguage(new Language("en-US")) ?? OcrEngine.TryCreateFromUserProfileLanguages());
    static readonly object CacheGate = new();
    static string cachedBoardKey = "";
    static readonly List<(int R, int G, int B, int Value)> ColorCache = new();
    static readonly List<(int R, int G, int B)> EmptyColorCache = new(8);
    internal static volatile string LastFailure = "";
    static GridLayout cachedLayout;
    static long cachedLayoutTick;

    static readonly HashSet<int> ValidTiles = new()
    {
        2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384
    };

    internal static void ResetCache()
    {
        // Compile the AggressiveOptimization fast path here instead of on the first warm read.
        // The cold path skips this method (no cached colors yet), so otherwise its full-optimizing
        // JIT lands inside the first warm call and dominates warm latency.
        _ = TryFastReadVerified(null, null, out _);
        lock (CacheGate)
        {
            cachedBoardKey = "";
            ColorCache.Clear();
            EmptyColorCache.Clear();
            cachedLayout = null;
            cachedLayoutTick = 0;
        }
    }

    internal static async Task<(int[] Board, GridLayout Layout)?> TryReadBoardAsync(Bitmap shot, CancellationToken ct)
    {
        if (shot == null || shot.Width < 200 || shot.Height < 200) { LastFailure = "too-small"; return null; }

        GridLayout layout;
        lock (CacheGate)
        {
            layout = cachedLayout != null && Environment.TickCount64 - cachedLayoutTick < 15_000 ? cachedLayout : null;
        }
        bool layoutReady = false;
        if (layout != null)
        {
            var fastCached = TryFastReadVerified(shot, layout, out bool verified);
            if (fastCached != null)
            {
                lock (CacheGate) { if (ReferenceEquals(cachedLayout, layout)) cachedLayoutTick = Environment.TickCount64; }
                LastFailure = "";
                return (fastCached, layout);
            }
            if (verified)
            {
                lock (CacheGate) { if (ReferenceEquals(cachedLayout, layout)) cachedLayoutTick = Environment.TickCount64; }
                layoutReady = true;
            }
            else
            {
                // A cached layout that no longer matches must not survive a failed re-detection.
                // Only clear it if no other caller already replaced it with a newer layout.
                lock (CacheGate) { if (ReferenceEquals(cachedLayout, layout)) { cachedLayout = null; cachedLayoutTick = 0; } }
            }
        }
        if (!layoutReady)
        {
            try { layout = FindGrid(shot); }
            catch (Exception ex) { LastFailure = "err:" + ex.Message; return null; }
            if (layout == null) { LastFailure = "no-grid"; return null; }
            bool hasCachedColors;
            lock (CacheGate)
            {
                string key = $"{layout.FrameX / 12},{layout.FrameY / 12},{layout.FrameW / 12},{layout.FrameH / 12},{layout.BgR / 12},{layout.BgG / 12},{layout.BgB / 12}";
                if (key != cachedBoardKey)
                {
                    cachedBoardKey = key;
                    ColorCache.Clear();
                    EmptyColorCache.Clear();
                }
                cachedLayout = layout;
                cachedLayoutTick = Environment.TickCount64;
                hasCachedColors = ColorCache.Count > 0;
            }
            // A fresh layout has no cached tile colors, so the fast reader could only lock and verify
            // the frame before returning null; go straight to the cold cell scan.
            if (hasCachedColors)
            {
                var fastAfterDetect = TryFastReadVerified(shot, layout, out _);
                if (fastAfterDetect != null) { LastFailure = ""; return (fastAfterDetect, layout); }
            }
        }
        int[] board;
        try { board = await ReadCellsAsync(shot, layout, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { LastFailure = "err:" + ex.Message; return null; }
        if (board == null)
        {
            // Force fresh grid search on next attempt in case the window moved/scrolled.
            lock (CacheGate) { if (ReferenceEquals(cachedLayout, layout)) cachedLayout = null; }
            return null;
        }
        int nonZero = 0;
        for (int i = 0; i < 16; i++) if (board[i] != 0) nonZero++;
        if (nonZero < 2) { LastFailure = $"few-tiles({nonZero})"; return null; }
        LastFailure = "";
        return (board, layout);
    }

    internal static unsafe GridLayout FindGrid(Bitmap shot)
    {
        if (shot == null || shot.Width < 16 || shot.Height < 16) return null;
        // Preserve aspect ratio so portrait and ultrawide monitors keep square grids 1:1 (exact 480x270 on 16:9).
        float downScale = Math.Min(1f, 480f / Math.Max(shot.Width, shot.Height));
        int dw = Math.Max(64, (int)Math.Round(shot.Width * downScale));
        int dh = Math.Max(64, (int)Math.Round(shot.Height * downScale));
        float sx = shot.Width / (float)dw;
        float sy = shot.Height / (float)dh;
        int minSide = Math.Min(dw, dh);
        int minBox = Math.Max(48, (int)(minSide * 0.21f));
        int maxBox = Math.Max(minBox + 10, minSide - 5);

        byte[] rgb = ArrayPool<byte>.Shared.Rent(dw * dh * 3);
        bool[] visited = ArrayPool<bool>.Shared.Rent(dw * dh);
        int[] queue = ArrayPool<int>.Shared.Rent(dw * dh);
        try
        {
            if (!DownsampleToRgb24(shot, dw, dh, rgb))
            {
                using var small = new Bitmap(dw, dh, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g.DrawImage(shot, 0, 0, dw, dh);
                }
                var bd = small.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    for (int y = 0; y < dh; y++)
                        System.Runtime.InteropServices.Marshal.Copy(bd.Scan0 + y * bd.Stride, rgb, y * dw * 3, dw * 3);
                }
                finally { small.UnlockBits(bd); }
            }
            Array.Clear(visited, 0, dw * dh);

            GridLayout best = null;
            int bestScore = 0;
            fixed (byte* rgbPtr = rgb)
            fixed (bool* visitedPtr = visited)
            fixed (int* queuePtr = queue)
            {
                int rowBytes = dw * 3;
                // Scan horizontal uniform bars (outer border or divider lines of a 4x4 grid).
                for (int y = 6; y < dh - minBox; y += 2)
                {
                    int rowBase = y * dw;
                    byte* row = rgbPtr + y * rowBytes;
                    int runStart = 0;
                    while (runStart < dw - minBox + 3)
                    {
                        byte* p0 = row + runStart * 3;
                        int b0 = p0[0], g0 = p0[1], r0 = p0[2];
                        int runEnd = runStart + 1;
                        byte* pe = p0 + 3;
                        while (runEnd < dw)
                        {
                            int db = pe[0] - b0, dg = pe[1] - g0, dr = pe[2] - r0;
                            if (dr * dr + dg * dg + db * db > 12 * 12) break;
                            runEnd++;
                            pe += 3;
                        }
                        int runLen = runEnd - runStart;
                        runStart = runEnd;
                        if (runLen < minBox || runLen > maxBox) continue;

                        int seedX = runEnd - runLen / 2;
                        int seedIdx = rowBase + seedX;
                        if (visitedPtr[seedIdx]) continue;

                        byte* sp = row + seedX * 3;
                        int sb = sp[0], sg = sp[1], sr = sp[2];

                        // Any contiguous same-color run longer than maxBox guarantees the flood
                        // fill would exceed the bbox limit and abort; reject it in O(maxBox) instead
                        // of exploring tens of thousands of page-background pixels first.
                        if (ExtendsBeyondLimit(rgbPtr, dw, dh, seedX, y, sb, sg, sr, maxBox)) continue;

                        // Flood fill this uniform frame color, aborting early if it sprawls across the whole page.
                        // Queue packs (y << 9) | x because dw/dh <= 480, avoiding an integer division per pixel.
                        int head = 0, tail = 0;
                        queuePtr[tail++] = (y << 9) | seedX;
                        visitedPtr[seedIdx] = true;
                        int minX = seedX, maxX = seedX, minY = y, maxY = y;
                        bool aborted = false;

                        while (head < tail)
                        {
                            int code = queuePtr[head++];
                            int cx = code & 511;
                            int cy = code >> 9;
                            if (cx < minX) minX = cx;
                            else if (cx > maxX) maxX = cx;
                            if (cy < minY) minY = cy;
                            else if (cy > maxY) maxY = cy;
                            if (maxX - minX > maxBox + 5 || maxY - minY > maxBox + 5) { aborted = true; break; }

                            int idx = cy * dw + cx;
                            byte* pc = rgbPtr + cy * rowBytes + cx * 3;
                            if (cx > 0)
                            {
                                int n0 = idx - 1;
                                if (!visitedPtr[n0])
                                {
                                    byte* q = pc - 3;
                                    int db = q[0] - sb, dg = q[1] - sg, dr = q[2] - sr;
                                    if (dr * dr + dg * dg + db * db <= 18 * 18) { visitedPtr[n0] = true; queuePtr[tail++] = code - 1; }
                                }
                            }
                            if (cx < dw - 1)
                            {
                                int n1 = idx + 1;
                                if (!visitedPtr[n1])
                                {
                                    byte* q = pc + 3;
                                    int db = q[0] - sb, dg = q[1] - sg, dr = q[2] - sr;
                                    if (dr * dr + dg * dg + db * db <= 18 * 18) { visitedPtr[n1] = true; queuePtr[tail++] = code + 1; }
                                }
                            }
                            if (cy > 0)
                            {
                                int n2 = idx - dw;
                                if (!visitedPtr[n2])
                                {
                                    byte* q = pc - rowBytes;
                                    int db = q[0] - sb, dg = q[1] - sg, dr = q[2] - sr;
                                    if (dr * dr + dg * dg + db * db <= 18 * 18) { visitedPtr[n2] = true; queuePtr[tail++] = code - 512; }
                                }
                            }
                            if (cy < dh - 1)
                            {
                                int n3 = idx + dw;
                                if (!visitedPtr[n3])
                                {
                                    byte* q = pc + rowBytes;
                                    int db = q[0] - sb, dg = q[1] - sg, dr = q[2] - sr;
                                    if (dr * dr + dg * dg + db * db <= 18 * 18) { visitedPtr[n3] = true; queuePtr[tail++] = code + 512; }
                                }
                            }
                        }
                        if (aborted) continue;

                        int bw = maxX - minX + 1, bh = maxY - minY + 1;
                        if (bw < minBox || bh < minBox || bw > maxBox || bh > maxBox) continue;
                        float aspect = bw / (float)bh;
                        if (aspect < 0.85f || aspect > 1.18f) continue;
                        float areaRatio = tail / (float)(bw * bh);
                        // Grid frame + 3x3 gaps occupy roughly 7%-50% of bounding box; solid boxes fail here.
                        if (areaRatio < 0.05f || areaRatio > 0.52f) continue;

                        var layout = ExtractCellsFromBox(rgbPtr, dw, dh, minX, minY, bw, bh, sr, sg, sb, sx, sy);
                        if (layout == null) continue;
                        int score = bw * bh;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = layout;
                        }
                    }
                }
            }
            return best;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rgb);
            ArrayPool<bool>.Shared.Return(visited);
            ArrayPool<int>.Shared.Return(queue);
        }
    }

    // Straight-line extent test using the flood fill's exact color tolerance: returns true when the
    // seed's connected color component spans more than `limit` pixels along either cardinal axis.
    // An accepted grid box is <= maxBox wide and tall, so any longer straight run can never become
    // a valid layout; rejecting it here avoids flood-filling page background before the bbox abort.
    static unsafe bool ExtendsBeyondLimit(byte* rgb, int dw, int dh, int sx, int sy, int sb, int sg, int sr, int limit)
    {
        const int Tol = 18 * 18;
        int rowBytes = dw * 3;
        byte* row = rgb + sy * rowBytes;
        int left = 0;
        for (int x = sx - 1; x >= 0; x--)
        {
            byte* p = row + x * 3;
            int db = p[0] - sb, dg = p[1] - sg, dr = p[2] - sr;
            if (dr * dr + dg * dg + db * db > Tol) break;
            left++;
            if (left + 1 > limit) return true;
        }
        int right = 0;
        for (int x = sx + 1; x < dw; x++)
        {
            byte* p = row + x * 3;
            int db = p[0] - sb, dg = p[1] - sg, dr = p[2] - sr;
            if (dr * dr + dg * dg + db * db > Tol) break;
            right++;
            if (left + right + 1 > limit) return true;
        }
        int up = 0;
        for (int y = sy - 1; y >= 0; y--)
        {
            byte* p = rgb + y * rowBytes + sx * 3;
            int db = p[0] - sb, dg = p[1] - sg, dr = p[2] - sr;
            if (dr * dr + dg * dg + db * db > Tol) break;
            up++;
            if (up + 1 > limit) return true;
        }
        int down = 0;
        for (int y = sy + 1; y < dh; y++)
        {
            byte* p = rgb + y * rowBytes + sx * 3;
            int db = p[0] - sb, dg = p[1] - sg, dr = p[2] - sr;
            if (dr * dr + dg * dg + db * db > Tol) break;
            down++;
            if (up + down + 1 > limit) return true;
        }
        return false;
    }

    // Locks the full bitmap in its native pixel format (BGRA32/BGR24) so GDI+ never copies a
    // sub-region or converts pixel formats. Callers index with absolute bitmap coordinates.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool LockNative(Bitmap shot, ImageLockMode mode, out BitmapData bd, out int bpp)
    {
        bd = null;
        bpp = 4;
        var pf = shot.PixelFormat;
        PixelFormat lockFmt;
        if (pf == PixelFormat.Format32bppArgb || pf == PixelFormat.Format32bppPArgb || pf == PixelFormat.Format32bppRgb)
        {
            lockFmt = pf;
            bpp = 4;
        }
        else if (pf == PixelFormat.Format24bppRgb)
        {
            lockFmt = pf;
            bpp = 3;
        }
        else lockFmt = PixelFormat.Format32bppArgb;
        try { bd = shot.LockBits(new Rectangle(0, 0, shot.Width, shot.Height), mode, lockFmt); }
        catch { bd = null; return false; }
        return bd != null;
    }

    // Center-aligned bilinear downsample straight from the whole locked native-format frame into packed BGR24.
    static unsafe bool DownsampleToRgb24(Bitmap shot, int dw, int dh, byte[] rgb)
    {
        if (shot == null || rgb == null || dw <= 0 || dh <= 0 || dw > 480 || dh > 480 || rgb.Length < dw * dh * 3) return false;
        int sw = shot.Width, sh = shot.Height;
        if (sw <= 0 || sh <= 0) return false;
        if (!LockNative(shot, ImageLockMode.ReadOnly, out BitmapData bd, out int bpp)) return false;
        try
        {
            byte* src = (byte*)bd.Scan0;
            if (src == null) return false;
            int stride = bd.Stride;
            int* x0s = stackalloc int[480];
            int* x1s = stackalloc int[480];
            int* xws = stackalloc int[480];
            float fxScale = sw / (float)dw;
            for (int x = 0; x < dw; x++)
            {
                float f = (x + 0.5f) * fxScale - 0.5f;
                int a = (int)MathF.Floor(f);
                float frac = f - a;
                if (a < 0) { a = 0; frac = 0f; }
                else if (a >= sw - 1) { a = sw - 1; frac = 0f; }
                int b = a + 1 < sw ? a + 1 : a;
                x0s[x] = a * bpp;
                x1s[x] = b * bpp;
                xws[x] = (int)(frac * 256f + 0.5f);
            }
            float fyScale = sh / (float)dh;
            fixed (byte* dstBase = rgb)
            {
                byte* dst = dstBase;
                for (int y = 0; y < dh; y++)
                {
                    float f = (y + 0.5f) * fyScale - 0.5f;
                    int a = (int)MathF.Floor(f);
                    float frac = f - a;
                    if (a < 0) { a = 0; frac = 0f; }
                    else if (a >= sh - 1) { a = sh - 1; frac = 0f; }
                    int b = a + 1 < sh ? a + 1 : a;
                    int wy = (int)(frac * 256f + 0.5f);
                    byte* row0 = src + (long)a * stride;
                    byte* row1 = src + (long)b * stride;
                    int wy0 = 256 - wy;
                    for (int x = 0; x < dw; x++)
                    {
                        int wx = xws[x];
                        int invWx = 256 - wx;
                        int w00 = invWx * wy0;
                        int w01 = wx * wy0;
                        int w10 = invWx * wy;
                        int w11 = wx * wy;
                        byte* p00 = row0 + x0s[x];
                        byte* p01 = row0 + x1s[x];
                        byte* p10 = row1 + x0s[x];
                        byte* p11 = row1 + x1s[x];
                        dst[0] = (byte)((p00[0] * w00 + p01[0] * w01 + p10[0] * w10 + p11[0] * w11 + 32768) >> 16);
                        dst[1] = (byte)((p00[1] * w00 + p01[1] * w01 + p10[1] * w10 + p11[1] * w11 + 32768) >> 16);
                        dst[2] = (byte)((p00[2] * w00 + p01[2] * w01 + p10[2] * w10 + p11[2] * w11 + 32768) >> 16);
                        dst += 3;
                    }
                }
            }
            return true;
        }
        finally { shot.UnlockBits(bd); }
    }

    static unsafe GridLayout ExtractCellsFromBox(byte* rgb, int dw, int dh, int bx, int by, int bw, int bh, int sr, int sg, int sb, float sx, float sy)
    {
        Span<float> colBg = stackalloc float[bw];
        Span<float> rowBg = stackalloc float[bh];
        int* colHits = stackalloc int[bw];
        Span<int> xStart = stackalloc int[4];
        Span<int> xLen = stackalloc int[4];
        Span<int> yStart = stackalloc int[4];
        Span<int> yLen = stackalloc int[4];
        ComputeBgFrac(rgb, dw, bx, by, bw, bh, sr, sg, sb, 22 * 22, colBg, rowBg, colHits);
        bool spansOk = FindCellSpans(colBg, bw, xStart, xLen) && FindCellSpans(rowBg, bh, yStart, yLen);
        if (!spansOk)
        {
            // Early-game boards whose empty cell color sits close to the frame color (within the loose
            // 22-level interior tolerance) make whole cell columns read as background. Retry gap detection
            // with a tighter tolerance so those columns still separate from true grid gaps.
            ComputeBgFrac(rgb, dw, bx, by, bw, bh, sr, sg, sb, 16 * 16, colBg, rowBg, colHits);
            if (!FindCellSpans(colBg, bw, xStart, xLen) || !FindCellSpans(rowBg, bh, yStart, yLen)) return null;
        }

        int validCells = 0;
        var cells = new Rectangle[16];
        int rowBytes = dw * 3;
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                int cx = bx + xStart[c], cy = by + yStart[r];
                int cw = xLen[c], ch = yLen[r];
                if (cw < 10 || ch < 10) return null;
                float cAspect = cw / (float)ch;
                if (cAspect < 0.78f || cAspect > 1.28f) return null;

                // Ensure the cell interior actually differs from the grid frame color (not an empty frame/paragraph).
                int px0 = Math.Max(cx + 2, 0), px1 = Math.Min(cx + cw - 2, dw);
                int py0 = Math.Max(cy + 2, 0), py1 = Math.Min(cy + ch - 2, dh);
                int nonBg = 0, total = 0;
                for (int py = py0; py < py1; py++)
                {
                    byte* p = rgb + py * rowBytes + px0 * 3;
                    for (int px = px0; px < px1; px++, p += 3)
                    {
                        total++;
                        int db = p[0] - sb, dg = p[1] - sg, dr = p[2] - sr;
                        if (dr * dr + dg * dg + db * db > 22 * 22) nonBg++;
                    }
                }
                if (total > 0 && nonBg * 10 >= total * 7) validCells++;

                cells[r * 4 + c] = new Rectangle(
                    (int)Math.Round(cx * sx),
                    (int)Math.Round(cy * sy),
                    (int)Math.Round(cw * sx),
                    (int)Math.Round(ch * sy));
            }
        }
        // Require at least two cells that differ from the frame (the same minimum TryReadBoardAsync
        // enforces for non-empty tiles). A strict 12-cell threshold rejected real early-game boards
        // whenever a theme's empty cell color matches the grid frame color.
        if (validCells < 2) return null;

        return new GridLayout(
            cells,
            (int)Math.Round(bx * sx),
            (int)Math.Round(by * sy),
            (int)Math.Round(bw * sx),
            (int)Math.Round(bh * sy),
            sr, sg, sb);
    }

    // Single pass over the box accumulates column and row background fractions simultaneously.
    static unsafe void ComputeBgFrac(byte* rgb, int dw, int bx, int by, int bw, int bh, int sr, int sg, int sb, int tolSq, Span<float> colBg, Span<float> rowBg, int* colHits)
    {
        for (int x = 0; x < bw; x++) colHits[x] = 0;
        int rowBytes = dw * 3;
        for (int y = 0; y < bh; y++)
        {
            byte* p = rgb + (by + y) * rowBytes + bx * 3;
            int hits = 0;
            for (int x = 0; x < bw; x++, p += 3)
            {
                int db = p[0] - sb, dg = p[1] - sg, dr = p[2] - sr;
                if (dr * dr + dg * dg + db * db <= tolSq) { colHits[x]++; hits++; }
            }
            rowBg[y] = hits / (float)bw;
        }
        float invBh = 1f / bh;
        for (int x = 0; x < bw; x++) colBg[x] = colHits[x] * invBh;
    }

    static bool FindCellSpans(ReadOnlySpan<float> bgFrac, int len, Span<int> starts, Span<int> lens)
    {
        // A gap pixel has >= 60% background along the entire board axis; cell interiors drop well below that.
        Span<bool> isGap = stackalloc bool[len];
        for (int i = 0; i < len; i++) isGap[i] = bgFrac[i] >= 0.62f;

        int count = 0;
        int idx = 0;
        int minSpan = Math.Max(8, len / 10);
        while (idx < len)
        {
            while (idx < len && isGap[idx]) idx++;
            int start = idx;
            while (idx < len && !isGap[idx]) idx++;
            int spanLen = idx - start;
            if (spanLen >= minSpan)
            {
                if (count >= 4) return false;
                starts[count] = start;
                lens[count] = spanLen;
                count++;
            }
        }
        if (count != 4) return false;
        int minL = lens[0], maxL = lens[0];
        for (int i = 1; i < 4; i++)
        {
            int l = lens[i];
            if (l < minL) minL = l;
            if (l > maxL) maxL = l;
        }
        if (maxL > minL * 1.25f) return false;
        return true;
    }

    internal static async Task<int[]> TryReadBoardInRegionAsync(Bitmap roiShot, GridLayout layout, CancellationToken ct)
    {
        if (roiShot == null || layout == null || roiShot.Width < 40 || roiShot.Height < 40) return null;
        var shiftedCells = new Rectangle[16];
        for (int i = 0; i < 16; i++)
        {
            var c = layout.Cells[i];
            shiftedCells[i] = new Rectangle(c.X - layout.FrameX, c.Y - layout.FrameY, c.Width, c.Height);
        }
        var shifted = new GridLayout(shiftedCells, 0, 0, layout.FrameW, layout.FrameH, layout.BgR, layout.BgG, layout.BgB);
        // Validate the frame border before trusting cached cell colors: a scrolled/moved board must never
        // be read through a stale layout just because a few tile colors happen to match.
        var fastBoard = TryFastReadVerified(roiShot, shifted, out bool verified);
        if (!verified) { LastFailure = "roi-moved"; return null; }
        if (fastBoard != null)
        {
            LastFailure = "";
            return fastBoard;
        }
        int[] board;
        try { board = await ReadCellsAsync(roiShot, shifted, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { LastFailure = "err:" + ex.Message; return null; }
        if (board == null) return null;
        int nonZero = 0;
        for (int i = 0; i < 16; i++) if (board[i] != 0) nonZero++;
        if (nonZero < 2) { LastFailure = $"few-tiles({nonZero})"; return null; }
        LastFailure = "";
        return board;
    }

    // Single-LockBits frame-border verify + fast 16-cell rim color read using the strict <=8 RGB cache.
    // verified=false means the cached layout no longer matches the frame (moved/resized/theme change).
    // Returns null with verified=true when a full ReadCellsAsync pass is needed (unknown colors, slide, etc.).
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static unsafe int[] TryFastReadVerified(Bitmap shot, GridLayout layout, out bool verified)
    {
        verified = false;
        if (shot == null || layout == null) return null;
        int sw = shot.Width, sh = shot.Height;
        if (layout.FrameX < 0 || layout.FrameY < 0 ||
            layout.FrameX + layout.FrameW > sw || layout.FrameY + layout.FrameH > sh)
            return null;
        int roiX = layout.FrameX, roiY = layout.FrameY;
        int roiW = layout.FrameW, roiH = layout.FrameH;
        if (roiW < 32 || roiH < 32) return null;
        int roiR = roiX + roiW - 1, roiB = roiY + roiH - 1;

        Span<int> cR = stackalloc int[24];
        Span<int> cG = stackalloc int[24];
        Span<int> cB = stackalloc int[24];
        Span<int> cV = stackalloc int[24];
        Span<int> eR = stackalloc int[8];
        Span<int> eG = stackalloc int[8];
        Span<int> eB = stackalloc int[8];
        int colorCount, emptyCount;
        lock (CacheGate)
        {
            colorCount = ColorCache.Count;
            if (colorCount > 24) colorCount = 24;
            for (int i = 0; i < colorCount; i++)
            {
                var c = ColorCache[i];
                cR[i] = c.R; cG[i] = c.G; cB[i] = c.B; cV[i] = c.Value;
            }
            emptyCount = EmptyColorCache.Count;
            if (emptyCount > 8) emptyCount = 8;
            for (int i = 0; i < emptyCount; i++)
            {
                var c = EmptyColorCache[i];
                eR[i] = c.R; eG[i] = c.G; eB[i] = c.B;
            }
        }

        // Whole-bitmap native lock: a sub-rectangle LockBits makes GDI+ copy the region per frame.
        if (!LockNative(shot, ImageLockMode.ReadOnly, out BitmapData bd, out int bpp)) return null;
        try
        {
            byte* basePtr = (byte*)bd.Scan0;
            if (basePtr == null) return null;
            int stride = bd.Stride;
            // Sample 8 border/divider points before trusting cached cell colors.
            Span<(int x, int y)> pts = stackalloc (int x, int y)[8]
            {
                (roiX + roiW / 2, roiY + 3),
                (roiX + roiW / 2, roiB - 3),
                (roiX + 3, roiY + roiH / 2),
                (roiR - 3, roiY + roiH / 2),
                ((layout.Cells[0].Right + layout.Cells[1].Left) / 2, roiY + roiH / 2),
                ((layout.Cells[1].Right + layout.Cells[2].Left) / 2, roiY + roiH / 2),
                (roiX + roiW / 2, (layout.Cells[0].Bottom + layout.Cells[4].Top) / 2),
                (roiX + roiW / 2, (layout.Cells[4].Bottom + layout.Cells[8].Top) / 2),
            };
            int ok = 0;
            foreach (var (x, y) in pts)
            {
                if ((uint)x >= (uint)sw || (uint)y >= (uint)sh) continue;
                byte* p = basePtr + (long)y * stride + x * bpp;
                int dr = p[2] - layout.BgR, dg = p[1] - layout.BgG, db = p[0] - layout.BgB;
                if (dr * dr + dg * dg + db * db <= 28 * 28) ok++;
            }
            if (ok < 6) return null;
            verified = true;
            if (colorCount < 1) return null;

            var board = new int[16];
            int nonZero = 0;
            for (int i = 0; i < 16; i++)
            {
                var c = layout.Cells[i];
                int x1 = Math.Clamp(c.X + c.Width / 5, roiX, roiR);
                int x2 = Math.Clamp(c.X + (c.Width * 4) / 5, roiX, roiR);
                int xc = Math.Clamp(c.X + c.Width / 2, roiX, roiR);
                int y1 = Math.Clamp(c.Y + c.Height / 5, roiY, roiB);
                int y2 = Math.Clamp(c.Y + (c.Height * 4) / 5, roiY, roiB);
                int yc = Math.Clamp(c.Y + c.Height / 2, roiY, roiB);
                byte* p1 = basePtr + (long)yc * stride + x1 * bpp;
                byte* p2 = basePtr + (long)yc * stride + x2 * bpp;
                byte* p3 = basePtr + (long)y1 * stride + xc * bpp;
                byte* p4 = basePtr + (long)y2 * stride + xc * bpp;
                int r1 = p1[2], g1 = p1[1], b1 = p1[0];
                int r2 = p2[2], g2 = p2[1], b2 = p2[0];
                int r3 = p3[2], g3 = p3[1], b3 = p3[0];
                int r4 = p4[2], g4 = p4[1], b4 = p4[0];
                if ((r1 - r2) * (r1 - r2) + (g1 - g2) * (g1 - g2) + (b1 - b2) * (b1 - b2) > 8 * 8 ||
                    (r1 - r3) * (r1 - r3) + (g1 - g3) * (g1 - g3) + (b1 - b3) * (b1 - b3) > 8 * 8 ||
                    (r1 - r4) * (r1 - r4) + (g1 - g4) * (g1 - g4) + (b1 - b4) * (b1 - b4) > 8 * 8)
                    return null; // Mid-slide or text edge — fall back to full ReadCellsAsync.
                int r = (r1 + r2 + r3 + r4) >> 2, g = (g1 + g2 + g3 + g4) >> 2, b = (b1 + b2 + b3 + b4) >> 2;
                int dbg = (r - layout.BgR) * (r - layout.BgR) + (g - layout.BgG) * (g - layout.BgG) + (b - layout.BgB) * (b - layout.BgB);
                bool isEmpty = dbg <= 14 * 14;
                if (!isEmpty)
                {
                    for (int e = 0; e < emptyCount; e++)
                    {
                        int dr = r - eR[e], dg = g - eG[e], db = b - eB[e];
                        if (dr * dr + dg * dg + db * db <= 6 * 6) { isEmpty = true; break; }
                    }
                }
                if (isEmpty) { board[i] = 0; continue; }
                int v = 0;
                for (int k = 0; k < colorCount; k++)
                {
                    int dr = r - cR[k], dg = g - cG[k], db = b - cB[k];
                    if (dr * dr + dg * dg + db * db <= 8 * 8) { v = cV[k]; break; }
                }
                if (v == 0) return null; // Unseen tile value — learn via OCR.
                board[i] = v;
                nonZero++;
            }
            return nonZero >= 2 ? board : null;
        }
        finally { shot.UnlockBits(bd); }
    }

    static unsafe void ScanCells(
        Bitmap shot, GridLayout layout, Rectangle roi, int[] board,
        List<(int Index, int R, int G, int B, float Fg, int Bw, int Bh, Bitmap Glyph)> unknowns,
        List<(int R, int G, int B)> emptyColors)
    {
        // Whole-bitmap native lock avoids the GDI+ sub-rectangle copy on every cold scan.
        if (!LockNative(shot, ImageLockMode.ReadOnly, out BitmapData bd, out int bpp))
            throw new InvalidOperationException("lock failed");
        try
        {
            byte* basePtr = (byte*)bd.Scan0;
            int stride = bd.Stride;
            int sw = shot.Width, sh = shot.Height;
            int minX = Math.Max(roi.Left, 0), maxX = Math.Min(roi.Right, sw);
            int minY = Math.Max(roi.Top, 0), maxY = Math.Min(roi.Bottom, sh);
            for (int i = 0; i < 16; i++)
            {
                var cell = layout.Cells[i];
                var (mr, mg, mb) = SampleRingMedian(basePtr, stride, bpp, sw, sh, cell);

                // Compute tight bounding box of interior glyph pixels differing from the tile background color.
                int x0 = Math.Clamp(cell.Left + Math.Max(2, (int)(cell.Width * 0.08f)), minX, maxX - 1);
                int x1 = Math.Clamp(cell.Right - Math.Max(2, (int)(cell.Width * 0.08f)), x0, maxX);
                int y0 = Math.Clamp(cell.Top + Math.Max(2, (int)(cell.Height * 0.14f)), minY, maxY - 1);
                int y1 = Math.Clamp(cell.Bottom - Math.Max(2, (int)(cell.Height * 0.14f)), y0, maxY);
                int total = Math.Max(0, x1 - x0) * Math.Max(0, y1 - y0);
                if (total == 0)
                {
                    board[i] = 0;
                    emptyColors.Add((mr, mg, mb));
                    continue;
                }

                // Check exact-tight per-board RGB cache (<= 8 dist prevents confusing close colors like 2 vs 4)
                // before the interior scan so known tiles can stop as soon as the foreground ratio is proven.
                int cached = LookupColor(mr, mg, mb);
                int pal = 0;
                bool known = cached > 0;
                int knownValue = cached;
                if (!known)
                {
                    // Exact classic-palette backgrounds already identify the tile value; learn the color
                    // and skip glyph rendering/OCR, while unknown themes still go through Windows OCR.
                    pal = MatchClassicPalette(mr, mg, mb, 2 * 2 + 1);
                    if (pal > 0) { known = true; knownValue = pal; }
                }

                int fg = 0;
                int gx0 = x1, gy0 = y1, gx1 = x0, gy1 = y0;
                bool enough = false;
                for (int y = y0; y < y1 && !enough; y++)
                {
                    byte* p = basePtr + y * stride + x0 * bpp;
                    for (int x = x0; x < x1; x++, p += bpp)
                    {
                        int dr = p[2] - mr, dg = p[1] - mg, db = p[0] - mb;
                        int d2 = dr * dr + dg * dg + db * db;
                        if (d2 >= 42 * 42)
                        {
                            fg++;
                            if (x < gx0) gx0 = x;
                            if (x > gx1) gx1 = x;
                            if (y < gy0) gy0 = y;
                            if (y > gy1) gy1 = y;
                            if (known && fg * 100 >= total && gx1 > gx0 && gy1 > gy0)
                            {
                                enough = true;
                                break;
                            }
                        }
                    }
                }

                if (!enough && (fg / (float)total < 0.010f || gx1 <= gx0 || gy1 <= gy0))
                {
                    board[i] = 0;
                    emptyColors.Add((mr, mg, mb));
                    continue;
                }

                if (known)
                {
                    board[i] = knownValue;
                    if (pal > 0) RememberColor(mr, mg, mb, pal);
                    continue;
                }

                // Render isolated crisp black-on-white glyph bitmap for batched Windows OCR.
                Bitmap glyph = RenderGlyphBinary(basePtr, stride, bpp, gx0, gy0, gx1 - gx0 + 1, gy1 - gy0 + 1, mr, mg, mb);
                unknowns.Add((i, mr, mg, mb, fg / (float)total, gx1 - gx0 + 1, gy1 - gy0 + 1, glyph));
            }
        }
        finally { shot.UnlockBits(bd); }
    }

    static async Task<int[]> ReadCellsAsync(Bitmap shot, GridLayout layout, CancellationToken ct)
    {
        var board = new int[16];
        var unknowns = new List<(int Index, int R, int G, int B, float Fg, int Bw, int Bh, Bitmap Glyph)>();
        var emptyColors = new List<(int R, int G, int B)>(8);

        try
        {
            // Scan directly over the locked grid ROI pixels instead of copying ~1 MB per read.
            var roi = Rectangle.Intersect(
                new Rectangle(layout.FrameX, layout.FrameY, layout.FrameW, layout.FrameH),
                new Rectangle(0, 0, shot.Width, shot.Height));
            if (roi.Width < 32 || roi.Height < 32) { LastFailure = "bad-roi"; return null; }
            ScanCells(shot, layout, roi, board, unknowns, emptyColors);
            if (emptyColors.Count > 0) RememberEmptyColors(emptyColors);

            if (unknowns.Count > 0)
            {
                var (recognized, rawWords) = await OcrGlyphStripAsync(unknowns, ct).ConfigureAwait(false);
                if (recognized == null) { LastFailure = "ocr-null"; return null; }
                for (int u = 0; u < unknowns.Count; u++)
                {
                    int val = recognized[u];
                    if (!ValidTiles.Contains(val))
                    {
                        var it = unknowns[u];
                        // Relaxed classic palette fallback (dist<=22, 2x margin not needed for unique low tiles) catches warm/scaled 2048 tiles when OCR returns empty.
                        int pal = MatchClassicPalette(it.R, it.G, it.B, 22 * 22 + 1);
                        if (pal > 0)
                        {
                            val = pal;
                        }
                        else if (MatchesEmptyColor(emptyColors, it.R, it.G, it.B) && it.Fg < 0.06f)
                        {
                            // Stray cursor/shadow speck inside a cell matching an empty board cell color.
                            board[it.Index] = 0;
                            continue;
                        }
                        else
                        {
                            LastFailure = $"bad-val({val} c={it.Index} rgb={it.R},{it.G},{it.B} fg={it.Fg:0.00} box={it.Bw}x{it.Bh} raw='{rawWords}')";
                            return null;
                        }
                    }
                    board[unknowns[u].Index] = val;
                    RememberColor(unknowns[u].R, unknowns[u].G, unknowns[u].B, val);
                }
            }
            return board;
        }
        finally
        {
            foreach (var u in unknowns) u.Glyph?.Dispose();
        }
    }

    static readonly (int R, int G, int B, int Val)[] Classic2048Palette =
    [
        (238, 228, 218, 2), (237, 224, 200, 4), (242, 177, 121, 8), (245, 149, 99, 16),
        (246, 124, 95, 32), (246, 94, 59, 64), (237, 207, 114, 128), (237, 204, 97, 256),
        (237, 200, 80, 512), (237, 197, 63, 1024), (237, 194, 46, 2048),
    ];

    internal static int MatchClassicTileColor(int r, int g, int b) =>
        MatchClassicPalette(r, g, b, 12 * 12 + 1);

    static int MatchClassicPalette(int r, int g, int b, int maxD2Exclusive)
    {
        int bestVal = 0, bestD2 = maxD2Exclusive;
        foreach (var (pr, pg, pb, pv) in Classic2048Palette)
        {
            int dr = r - pr, dg = g - pg, db = b - pb;
            int d2 = dr * dr + dg * dg + db * db;
            if (d2 < bestD2) { bestD2 = d2; bestVal = pv; }
        }
        return bestVal;
    }

    static unsafe (int R, int G, int B) SampleRingMedian(byte* pixels, int stride, int bpp, int w, int h, Rectangle cell)
    {
        Span<int> rs = stackalloc int[64];
        Span<int> gs = stackalloc int[64];
        Span<int> bs = stackalloc int[64];
        int n = 0;
        int topY = Math.Clamp(cell.Top + Math.Max(2, (int)(cell.Height * 0.11f)), 0, h - 1);
        int botY = Math.Clamp(cell.Bottom - Math.Max(2, (int)(cell.Height * 0.11f)), 0, h - 1);
        int lx = Math.Clamp(cell.Left + Math.Max(2, (int)(cell.Width * 0.18f)), 0, w - 1);
        int rx = Math.Clamp(cell.Right - Math.Max(2, (int)(cell.Width * 0.18f)), 0, w - 1);
        int step = Math.Max(1, (rx - lx) / 14);
        for (int x = lx; x <= rx && n + 1 < 64; x += step)
        {
            int o1 = topY * stride + x * bpp;
            int o2 = botY * stride + x * bpp;
            bs[n] = pixels[o1]; gs[n] = pixels[o1 + 1]; rs[n] = pixels[o1 + 2];
            n++;
            bs[n] = pixels[o2]; gs[n] = pixels[o2 + 1]; rs[n] = pixels[o2 + 2];
            n++;
        }
        if (n == 0) return (0, 0, 0);
        SortSmall(rs[..n]); SortSmall(gs[..n]); SortSmall(bs[..n]);
        int mid = n / 2;
        return (rs[mid], gs[mid], bs[mid]);
    }

    // n is at most ~30; insertion sort beats generic Span<T>.Sort() here and avoids its first-call JIT.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void SortSmall(Span<int> a)
    {
        for (int i = 1; i < a.Length; i++)
        {
            int v = a[i];
            int j = i - 1;
            while (j >= 0 && a[j] > v)
            {
                a[j + 1] = a[j];
                j--;
            }
            a[j + 1] = v;
        }
    }

    static unsafe Bitmap RenderGlyphBinary(byte* pixels, int stride, int bpp, int gx, int gy, int gw, int gh, int mr, int mg, int mb)
    {
        const int targetH = 72;
        float scale = targetH / (float)Math.Max(1, gh);
        int targetW = Math.Clamp((int)Math.Round(gw * scale), 16, 220);
        using var raw = new Bitmap(gw, gh, PixelFormat.Format32bppArgb);
        var rbd = raw.LockBits(new Rectangle(0, 0, gw, gh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte* dstBase = (byte*)rbd.Scan0;
            int dstStride = rbd.Stride;
            for (int y = 0; y < gh; y++)
            {
                byte* dstRow = dstBase + (long)y * dstStride;
                int srcRow = (gy + y) * stride;
                for (int x = 0; x < gw; x++)
                {
                    int so = srcRow + (gx + x) * bpp;
                    int dr = pixels[so + 2] - mr, dg = pixels[so + 1] - mg, db = pixels[so] - mb;
                    byte ink = (dr * dr + dg * dg + db * db >= 38 * 38) ? (byte)0 : (byte)255;
                    int dO = x * 4;
                    dstRow[dO] = ink; dstRow[dO + 1] = ink; dstRow[dO + 2] = ink; dstRow[dO + 3] = 255;
                }
            }
        }
        finally { raw.UnlockBits(rbd); }

        var scaled = new Bitmap(targetW, targetH, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(scaled);
            g.Clear(Color.White);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(raw, 0, 0, targetW, targetH);
            return scaled;
        }
        catch
        {
            scaled.Dispose();
            throw;
        }
    }

    static async Task<(int[] Values, string RawWords)> OcrGlyphStripAsync(List<(int Index, int R, int G, int B, float Fg, int Bw, int Bh, Bitmap Glyph)> items, CancellationToken ct)
    {
        var ocr = Engine.Value;
        if (ocr == null) return (null, "");

        // Compact multi-row strip (<= 6 glyphs/row) with full cap-height "X" separators:
        // - Keeps image dimensions compact (~1300x252 max) well inside Windows OCR limits.
        // - Keeps digits on a shared cap-height baseline so 1-digit tiles ("2", "4", "8") aren't dropped.
        // - "X" (not in ParseTileToken) prevents horizontal cross-tile gluing ("2 4 4 4 2" -> "24442").
        const int padX = 48, padY = 32, gap = 28, rowGap = 52, maxPerRow = 6, sepW = 68, glyphH = 72;
        using var sepFont = new Font("Segoe UI", 96f, FontStyle.Bold, GraphicsUnit.Pixel);
        int rows = (items.Count + maxPerRow - 1) / maxPerRow;
        int totalW = 0;
        for (int r = 0; r < rows; r++)
        {
            int start = r * maxPerRow, end = Math.Min(items.Count, start + maxPerRow);
            int count = end - start;
            int rw = padX * 2 + (count + 1) * sepW + count * 2 * gap;
            for (int i = start; i < end; i++) rw += items[i].Glyph.Width;
            if (rw > totalW) totalW = rw;
        }
        int totalH = padY * 2 + rows * glyphH + Math.Max(0, rows - 1) * rowGap;
        var slotBounds = new Rectangle[items.Count];

        using var strip = new Bitmap(totalW, totalH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(strip))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            for (int r = 0; r < rows; r++)
            {
                int start = r * maxPerRow, end = Math.Min(items.Count, start + maxPerRow);
                int y = padY + r * (glyphH + rowGap);
                int x = padX;
                g.DrawString("X", sepFont, Brushes.Black, new RectangleF(x, y - 16, sepW, 104), sf);
                x += sepW + gap;
                for (int i = start; i < end; i++)
                {
                    var bmp = items[i].Glyph;
                    g.DrawImage(bmp, x, y, bmp.Width, bmp.Height);
                    slotBounds[i] = new Rectangle(x - gap / 2, y - 16, bmp.Width + gap, bmp.Height + 32);
                    x += bmp.Width + gap;
                    g.DrawString("X", sepFont, Brushes.Black, new RectangleF(x, y - 16, sepW, 104), sf);
                    x += sepW + gap;
                }
            }
        }

        using var sb = BitmapToSoftwareBitmap(strip);
        var result = await ocr.RecognizeAsync(sb).AsTask(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var values = new int[items.Count];
        var rawTokens = new List<string>();
        var rowTokens = new List<int>[rows];
        for (int r = 0; r < rows; r++) rowTokens[r] = new List<int>();

        if (result?.Lines != null)
            foreach (var line in result.Lines)
            {
                if (line.Words == null) continue;
                foreach (var word in line.Words)
                {
                    double wx = word.BoundingRect.X + word.BoundingRect.Width * 0.5;
                    double wy = word.BoundingRect.Y + word.BoundingRect.Height * 0.5;
                    int rowIdx = Math.Clamp((int)Math.Floor((wy - padY + rowGap * 0.5) / (glyphH + rowGap)), 0, rows - 1);
                    string wordText = word.Text ?? "";
                    rawTokens.Add(wordText);
                    string[] parts = wordText.Split(['x', 'X', ',', '.', ' ', '\'', '"', '`'], StringSplitOptions.RemoveEmptyEntries);
                    foreach (string part in parts)
                    {
                        int pv = ParseTileToken(part);
                        if (pv > 0) rowTokens[rowIdx].Add(pv);
                    }
                    int val = ParseTileToken(wordText);
                    if (val <= 0) continue;
                    for (int i = 0; i < slotBounds.Length; i++)
                    {
                        if (slotBounds[i].Contains((int)Math.Round(wx), (int)Math.Round(wy)))
                        {
                            values[i] = val;
                            break;
                        }
                    }
                }
            }
        // If Windows OCR glued neighbors across an "X" separator (e.g. "x2x4x8x16x"), splitting on X yields exact row count.
        for (int r = 0; r < rows; r++)
        {
            int start = r * maxPerRow, end = Math.Min(items.Count, start + maxPerRow);
            int count = end - start;
            if (rowTokens[r].Count != count) continue;
            bool allZero = true;
            for (int k = 0; k < count; k++)
                if (values[start + k] != 0) { allZero = false; break; }
            if (!allZero) continue;
            for (int k = 0; k < count; k++)
                values[start + k] = rowTokens[r][k];
        }
        string raw = string.Join(",", rawTokens);
        if (raw.Length > 80) raw = raw[..80];
        // Clean isolated retry only for glyphs missed in the batched strip (avoids failing the entire board on 1 quirk).
        for (int i = 0; i < items.Count; i++)
        {
            if (values[i] > 0 || items[i].Fg < 0.025f) continue;
            int retryVal = await OcrSingleGlyphAsync(ocr, items[i].Glyph, ct).ConfigureAwait(false);
            if (retryVal > 0) values[i] = retryVal;
        }
        return (values, raw);
    }

    static SoftwareBitmap BitmapToSoftwareBitmap(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height, rowBytes = w * 4;
        var buf = new byte[rowBytes * h];
        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            if (bd.Stride == rowBytes)
                System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
            else
                for (int y = 0; y < h; y++)
                    System.Runtime.InteropServices.Marshal.Copy(bd.Scan0 + y * bd.Stride, buf, y * rowBytes, rowBytes);
        }
        finally { bmp.UnlockBits(bd); }
        return SoftwareBitmap.CreateCopyFromBuffer(buf.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
    }

    static async Task<int> OcrSingleGlyphAsync(OcrEngine ocr, Bitmap glyph, CancellationToken ct)
    {
        try
        {
            int gw = Math.Max(glyph.Width, (int)Math.Round(glyph.Width * 1.33));
            int gh = Math.Max(glyph.Height, 96);
            int w = gw + 180, h = gh + 112;
            using var canvas = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.White);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(glyph, 90, 56, gw, gh);
            }
            using var sb = BitmapToSoftwareBitmap(canvas);
            var res = await ocr.RecognizeAsync(sb).AsTask(ct).ConfigureAwait(false);
            if (res?.Lines != null)
                foreach (var line in res.Lines)
                    if (line.Words != null)
                        foreach (var word in line.Words)
                        {
                            int v = ParseTileToken(word.Text);
                            if (v > 0) return v;
                        }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return 0;
    }

    internal static bool MatchesEmptyColor(IReadOnlyList<(int R, int G, int B)> empties, int r, int g, int b)
    {
        if (empties == null) return false;
        for (int i = 0; i < empties.Count; i++)
        {
            var e = empties[i];
            int dr = r - e.R, dg = g - e.G, db = b - e.B;
            if (dr * dr + dg * dg + db * db <= 6 * 6) return true;
        }
        return false;
    }

    internal static int ParseTileToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 64) return 0;
        Span<char> buf = stackalloc char[raw.Length];
        int n = 0;
        foreach (char ch in raw.Trim())
        {
            char mapped = ch switch
            {
                >= '0' and <= '9' => ch,
                'O' or 'o' or 'D' => '0',
                'I' or 'i' or 'l' or '|' or '!' => '1',
                'Z' or 'z' => '2',
                'S' or 's' => '5',
                'G' or 'b' => '6',
                'B' => '8',
                'g' or 'q' => '9',
                _ => '\0'
            };
            if (mapped != '\0') buf[n++] = mapped;
        }
        if (n == 0) return 0;
        if (int.TryParse(buf[..n], out int v) && ValidTiles.Contains(v)) return v;
        return 0;
    }

    static int LookupColorLocked(int r, int g, int b)
    {
        foreach (var c in ColorCache)
        {
            int dr = r - c.R, dg = g - c.G, db = b - c.B;
            // Strict tolerance (<= 8) ensures distinct pale tiles like #eee4da (2) and #ede0c8 (4) never collide.
            if (dr * dr + dg * dg + db * db <= 8 * 8) return c.Value;
        }
        return 0;
    }

    static int LookupColor(int r, int g, int b)
    {
        lock (CacheGate) return LookupColorLocked(r, g, b);
    }

    static void RememberColor(int r, int g, int b, int value)
    {
        lock (CacheGate)
        {
            for (int i = 0; i < ColorCache.Count; i++)
            {
                var c = ColorCache[i];
                int dr = r - c.R, dg = g - c.G, db = b - c.B;
                if (dr * dr + dg * dg + db * db <= 8 * 8)
                {
                    ColorCache[i] = (r, g, b, value);
                    return;
                }
            }
            if (ColorCache.Count < 24) ColorCache.Add((r, g, b, value));
        }
    }

    static bool MatchesCachedEmptyColor(int r, int g, int b)
    {
        lock (CacheGate) return MatchesEmptyColor(EmptyColorCache, r, g, b);
    }

    static void RememberEmptyColors(List<(int R, int G, int B)> colors)
    {
        lock (CacheGate)
        {
            foreach (var c in colors)
            {
                if (EmptyColorCache.Count >= 8) break;
                if (!MatchesEmptyColor(EmptyColorCache, c.R, c.G, c.B)) EmptyColorCache.Add(c);
            }
        }
    }
}
