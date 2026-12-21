using System.Drawing;
using System.Drawing.Imaging;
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

    static readonly Lazy<OcrEngine> Engine = new(() => OcrEngine.TryCreateFromLanguage(new Language("en-US")));
    static readonly object CacheGate = new();
    static string cachedBoardKey = "";
    static readonly List<(int R, int G, int B, int Value)> ColorCache = new();
    internal static string LastFailure = "";
    static GridLayout cachedLayout;
    static long cachedLayoutTick;

    static readonly HashSet<int> ValidTiles = new()
    {
        2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384
    };

    internal static void ResetCache()
    {
        lock (CacheGate)
        {
            cachedBoardKey = "";
            ColorCache.Clear();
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
        if (layout == null || !VerifyLayoutStillPresent(shot, layout))
        {
            layout = FindGrid(shot);
            if (layout == null) { LastFailure = "no-grid"; return null; }
            lock (CacheGate)
            {
                string key = $"{layout.FrameX / 12},{layout.FrameY / 12},{layout.FrameW / 12},{layout.BgR / 12},{layout.BgG / 12},{layout.BgB / 12}";
                if (key != cachedBoardKey)
                {
                    cachedBoardKey = key;
                    ColorCache.Clear();
                }
                cachedLayout = layout;
                cachedLayoutTick = Environment.TickCount64;
            }
        }
        else
        {
            lock (CacheGate) cachedLayoutTick = Environment.TickCount64;
        }

        var board = await ReadCellsAsync(shot, layout, ct).ConfigureAwait(false);
        if (board == null)
        {
            // Force fresh grid search on next attempt in case the window moved/scrolled.
            lock (CacheGate) cachedLayout = null;
            return null;
        }
        int nonZero = 0;
        for (int i = 0; i < 16; i++) if (board[i] != 0) nonZero++;
        if (nonZero < 2) { LastFailure = $"few-tiles({nonZero})"; return null; }
        LastFailure = "";
        return (board, layout);
    }

    internal static GridLayout FindGrid(Bitmap shot)
    {
        const int dw = 480, dh = 270;
        float sx = shot.Width / (float)dw;
        float sy = shot.Height / (float)dh;

        using var small = new Bitmap(dw, dh, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(shot, 0, 0, dw, dh);
        }

        byte[] rgb = new byte[dw * dh * 3];
        var bd = small.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            for (int y = 0; y < dh; y++)
                System.Runtime.InteropServices.Marshal.Copy(bd.Scan0 + y * bd.Stride, rgb, y * dw * 3, dw * 3);
        }
        finally { small.UnlockBits(bd); }

        static int DistSq(byte[] buf, int o, int r, int g, int b)
        {
            int db = buf[o] - b, dg = buf[o + 1] - g, dr = buf[o + 2] - r;
            return dr * dr + dg * dg + db * db;
        }

        var visited = new bool[dw * dh];
        var queue = new int[dw * dh];
        GridLayout best = null;
        int bestScore = 0;

        // Scan horizontal uniform bars (outer border or divider lines of a 4x4 grid).
        for (int y = 6; y < dh - 60; y += 2)
        {
            int runStart = 0;
            while (runStart < dw - 55)
            {
                int o0 = (y * dw + runStart) * 3;
                int b0 = rgb[o0], g0 = rgb[o0 + 1], r0 = rgb[o0 + 2];
                int runEnd = runStart + 1;
                while (runEnd < dw)
                {
                    int o = (y * dw + runEnd) * 3;
                    if (DistSq(rgb, o, r0, g0, b0) > 12 * 12) break;
                    runEnd++;
                }
                int runLen = runEnd - runStart;
                runStart = runEnd;
                if (runLen < 58 || runLen > 265) continue;

                int seedX = runEnd - runLen / 2;
                int seedIdx = y * dw + seedX;
                if (visited[seedIdx]) continue;

                int so = seedIdx * 3;
                int sb = rgb[so], sg = rgb[so + 1], sr = rgb[so + 2];

                // Flood fill this uniform frame color, aborting early if it sprawls across the whole page.
                int head = 0, tail = 0;
                queue[tail++] = seedIdx;
                visited[seedIdx] = true;
                int minX = seedX, maxX = seedX, minY = y, maxY = y;
                bool aborted = false;

                while (head < tail)
                {
                    int idx = queue[head++];
                    int cy = idx / dw, cx = idx - cy * dw;
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;
                    if (maxX - minX > 270 || maxY - minY > 270) { aborted = true; break; }

                    int[] nbs = [idx - 1, idx + 1, idx - dw, idx + dw];
                    if (cx > 0 && !visited[nbs[0]] && DistSq(rgb, nbs[0] * 3, sr, sg, sb) <= 18 * 18) { visited[nbs[0]] = true; queue[tail++] = nbs[0]; }
                    if (cx < dw - 1 && !visited[nbs[1]] && DistSq(rgb, nbs[1] * 3, sr, sg, sb) <= 18 * 18) { visited[nbs[1]] = true; queue[tail++] = nbs[1]; }
                    if (cy > 0 && !visited[nbs[2]] && DistSq(rgb, nbs[2] * 3, sr, sg, sb) <= 18 * 18) { visited[nbs[2]] = true; queue[tail++] = nbs[2]; }
                    if (cy < dh - 1 && !visited[nbs[3]] && DistSq(rgb, nbs[3] * 3, sr, sg, sb) <= 18 * 18) { visited[nbs[3]] = true; queue[tail++] = nbs[3]; }
                }
                if (aborted) continue;

                int bw = maxX - minX + 1, bh = maxY - minY + 1;
                if (bw < 58 || bh < 58 || bw > 265 || bh > 265) continue;
                float aspect = bw / (float)bh;
                if (aspect < 0.85f || aspect > 1.18f) continue;
                float areaRatio = tail / (float)(bw * bh);
                // Grid frame + 3x3 gaps occupy roughly 7%-50% of bounding box; solid boxes fail here.
                if (areaRatio < 0.05f || areaRatio > 0.52f) continue;

                var layout = ExtractCellsFromBox(rgb, dw, dh, minX, minY, bw, bh, sr, sg, sb, sx, sy);
                if (layout == null) continue;
                int score = bw * bh;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = layout;
                }
            }
        }
        return best;
    }

    static GridLayout ExtractCellsFromBox(byte[] rgb, int dw, int dh, int bx, int by, int bw, int bh, int sr, int sg, int sb, float sx, float sy)
    {
        static bool MatchBg(byte[] buf, int o, int r, int g, int b)
        {
            int db = buf[o] - b, dg = buf[o + 1] - g, dr = buf[o + 2] - r;
            return dr * dr + dg * dg + db * db <= 22 * 22;
        }

        float[] colBg = new float[bw];
        for (int x = 0; x < bw; x++)
        {
            int hits = 0;
            for (int y = 0; y < bh; y++)
                if (MatchBg(rgb, ((by + y) * dw + (bx + x)) * 3, sr, sg, sb)) hits++;
            colBg[x] = hits / (float)bh;
        }
        float[] rowBg = new float[bh];
        for (int y = 0; y < bh; y++)
        {
            int hits = 0;
            for (int x = 0; x < bw; x++)
                if (MatchBg(rgb, ((by + y) * dw + (bx + x)) * 3, sr, sg, sb)) hits++;
            rowBg[y] = hits / (float)bw;
        }

        var xs = FindCellSpans(colBg, bw);
        var ys = FindCellSpans(rowBg, bh);
        if (xs == null || ys == null) return null;

        int validCells = 0;
        var cells = new Rectangle[16];
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                int cx = bx + xs[c].Start, cy = by + ys[r].Start;
                int cw = xs[c].Len, ch = ys[r].Len;
                if (cw < 10 || ch < 10) return null;
                float cAspect = cw / (float)ch;
                if (cAspect < 0.78f || cAspect > 1.28f) return null;

                // Ensure the cell interior actually differs from the grid frame color (not an empty frame/paragraph).
                int nonBg = 0, total = 0;
                for (int py = cy + 2; py < cy + ch - 2; py++)
                {
                    for (int px = cx + 2; px < cx + cw - 2; px++)
                    {
                        if (px < 0 || py < 0 || px >= dw || py >= dh) continue;
                        total++;
                        if (!MatchBg(rgb, (py * dw + px) * 3, sr, sg, sb)) nonBg++;
                    }
                }
                if (total > 0 && nonBg / (float)total >= 0.70f) validCells++;

                cells[r * 4 + c] = new Rectangle(
                    (int)Math.Round(cx * sx),
                    (int)Math.Round(cy * sy),
                    (int)Math.Round(cw * sx),
                    (int)Math.Round(ch * sy));
            }
        }
        if (validCells < 12) return null;

        return new GridLayout(
            cells,
            (int)Math.Round(bx * sx),
            (int)Math.Round(by * sy),
            (int)Math.Round(bw * sx),
            (int)Math.Round(bh * sy),
            sr, sg, sb);
    }

    static (int Start, int Len)[] FindCellSpans(float[] bgFrac, int len)
    {
        // A gap pixel has >= 60% background along the entire board axis; cell interiors drop well below that.
        bool[] isGap = new bool[len];
        for (int i = 0; i < len; i++) isGap[i] = bgFrac[i] >= 0.62f;

        var spans = new List<(int Start, int Len)>();
        int idx = 0;
        while (idx < len)
        {
            while (idx < len && isGap[idx]) idx++;
            int start = idx;
            while (idx < len && !isGap[idx]) idx++;
            if (idx - start >= Math.Max(8, len / 10))
                spans.Add((start, idx - start));
        }
        if (spans.Count != 4) return null;
        int minL = spans.Min(s => s.Len), maxL = spans.Max(s => s.Len);
        if (maxL > minL * 1.25f) return null;
        return spans.ToArray();
    }

    static bool VerifyLayoutStillPresent(Bitmap shot, GridLayout layout)
    {
        try
        {
            if (layout.FrameX < 0 || layout.FrameY < 0 ||
                layout.FrameX + layout.FrameW > shot.Width || layout.FrameY + layout.FrameH > shot.Height)
                return false;
            // Sample 8 points along the outer top/bottom/left/right border frame and inner divider crosshairs.
            var pts = new (int x, int y)[]
            {
                (layout.FrameX + layout.FrameW / 2, layout.FrameY + 3),
                (layout.FrameX + layout.FrameW / 2, layout.FrameY + layout.FrameH - 4),
                (layout.FrameX + 3, layout.FrameY + layout.FrameH / 2),
                (layout.FrameX + layout.FrameW - 4, layout.FrameY + layout.FrameH / 2),
                ((layout.Cells[0].Right + layout.Cells[1].Left) / 2, layout.FrameY + layout.FrameH / 2),
                ((layout.Cells[1].Right + layout.Cells[2].Left) / 2, layout.FrameY + layout.FrameH / 2),
                (layout.FrameX + layout.FrameW / 2, (layout.Cells[0].Bottom + layout.Cells[4].Top) / 2),
                (layout.FrameX + layout.FrameW / 2, (layout.Cells[4].Bottom + layout.Cells[8].Top) / 2),
            };
            int ok = 0;
            foreach (var (x, y) in pts)
            {
                if (x < 0 || y < 0 || x >= shot.Width || y >= shot.Height) continue;
                var px = shot.GetPixel(x, y);
                int dr = px.R - layout.BgR, dg = px.G - layout.BgG, db = px.B - layout.BgB;
                if (dr * dr + dg * dg + db * db <= 28 * 28) ok++;
            }
            return ok >= 6;
        }
        catch { return false; }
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
        var fastBoard = TryReadCellsFastFromColors(roiShot, shifted);
        if (fastBoard != null)
        {
            LastFailure = "";
            return fastBoard;
        }
        if (!VerifyLayoutStillPresent(roiShot, shifted)) { LastFailure = "roi-moved"; return null; }
        var board = await ReadCellsAsync(roiShot, shifted, ct).ConfigureAwait(false);
        if (board == null) return null;
        int nonZero = 0;
        for (int i = 0; i < 16; i++) if (board[i] != 0) nonZero++;
        if (nonZero < 2) { LastFailure = $"few-tiles({nonZero})"; return null; }
        LastFailure = "";
        return board;
    }

    // Ultra-fast (~0.03 ms) 16-cell rim color reader using the exact strict <=8 RGB cache once board colors are learned.
    // Returns null immediately on any uncached color or mid-slide disagreement so full ReadCellsAsync handles it safely.
    static int[] TryReadCellsFastFromColors(Bitmap shot, GridLayout layout)
    {
        lock (CacheGate) { if (ColorCache.Count < 2) return null; }
        try
        {
            var roi = Rectangle.Intersect(
                new Rectangle(layout.FrameX, layout.FrameY, layout.FrameW, layout.FrameH),
                new Rectangle(0, 0, shot.Width, shot.Height));
            if (roi.Width < 32 || roi.Height < 32) return null;
            var board = new int[16];
            int nonZero = 0;
            var bd = shot.LockBits(roi, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = bd.Stride;
                int bytes = stride * roi.Height;
                byte[] px = new byte[bytes];
                System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, px, 0, bytes);
                for (int i = 0; i < 16; i++)
                {
                    var c = layout.Cells[i];
                    int x0 = c.X - roi.X, y0 = c.Y - roi.Y;
                    int x1 = Math.Clamp(x0 + c.Width / 5, 0, roi.Width - 1);
                    int x2 = Math.Clamp(x0 + (c.Width * 4) / 5, 0, roi.Width - 1);
                    int xc = Math.Clamp(x0 + c.Width / 2, 0, roi.Width - 1);
                    int y1 = Math.Clamp(y0 + c.Height / 5, 0, roi.Height - 1);
                    int yc = Math.Clamp(y0 + c.Height / 2, 0, roi.Height - 1);
                    int o1 = yc * stride + x1 * 4, o2 = yc * stride + x2 * 4, o3 = y1 * stride + xc * 4;
                    int r1 = px[o1 + 2], g1 = px[o1 + 1], b1 = px[o1];
                    int r2 = px[o2 + 2], g2 = px[o2 + 1], b2 = px[o2];
                    int r3 = px[o3 + 2], g3 = px[o3 + 1], b3 = px[o3];
                    if ((r1 - r2) * (r1 - r2) + (g1 - g2) * (g1 - g2) + (b1 - b2) * (b1 - b2) > 8 * 8 ||
                        (r1 - r3) * (r1 - r3) + (g1 - g3) * (g1 - g3) + (b1 - b3) * (b1 - b3) > 8 * 8)
                        return null; // Mid-slide or text edge — fall back to full ReadCellsAsync.
                    int r = (r1 + r2 + r3) / 3, g = (g1 + g2 + g3) / 3, b = (b1 + b2 + b3) / 3;
                    int dbg = (r - layout.BgR) * (r - layout.BgR) + (g - layout.BgG) * (g - layout.BgG) + (b - layout.BgB) * (b - layout.BgB);
                    if (dbg <= 14 * 14) { board[i] = 0; continue; }
                    int v = LookupColor(r, g, b);
                    if (v == 0) return null; // Unseen tile value (e.g. new 512) — learn via OCR.
                    board[i] = v;
                    nonZero++;
                }
            }
            finally { shot.UnlockBits(bd); }
            return nonZero >= 2 ? board : null;
        }
        catch { return null; }
    }

    static async Task<int[]> ReadCellsAsync(Bitmap shot, GridLayout layout, CancellationToken ct)
    {
        var board = new int[16];
        var unknowns = new List<(int Index, int R, int G, int B, float Fg, int Bw, int Bh, Bitmap Glyph)>();

        try
        {
            // Lock and copy ONLY the grid ROI (~1 MB) instead of the entire 1920x1080 desktop (~8.3 MB).
            var roi = Rectangle.Intersect(
                new Rectangle(layout.FrameX, layout.FrameY, layout.FrameW, layout.FrameH),
                new Rectangle(0, 0, shot.Width, shot.Height));
            if (roi.Width < 32 || roi.Height < 32) { LastFailure = "bad-roi"; return null; }
            var bd = shot.LockBits(roi, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = bd.Stride;
                int bytes = stride * roi.Height;
                byte[] pixels = new byte[bytes];
                System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, pixels, 0, bytes);

                for (int i = 0; i < 16; i++)
                {
                    var rawCell = layout.Cells[i];
                    var cell = new Rectangle(rawCell.X - roi.X, rawCell.Y - roi.Y, rawCell.Width, rawCell.Height);
                    var (mr, mg, mb) = SampleRingMedian(pixels, stride, roi.Width, roi.Height, cell);

                    // Compute tight bounding box of interior glyph pixels differing from the tile background color.
                    int x0 = Math.Clamp(cell.Left + Math.Max(2, (int)(cell.Width * 0.08f)), 0, roi.Width - 1);
                    int x1 = Math.Clamp(cell.Right - Math.Max(2, (int)(cell.Width * 0.08f)), x0, roi.Width);
                    int y0 = Math.Clamp(cell.Top + Math.Max(2, (int)(cell.Height * 0.14f)), 0, roi.Height - 1);
                    int y1 = Math.Clamp(cell.Bottom - Math.Max(2, (int)(cell.Height * 0.14f)), y0, roi.Height);
                    int total = 0, fg = 0;
                    int gx0 = x1, gy0 = y1, gx1 = x0, gy1 = y0;
                    for (int y = y0; y < y1; y++)
                    {
                        for (int x = x0; x < x1; x++)
                        {
                            total++;
                            int o = y * stride + x * 4;
                            int dr = pixels[o + 2] - mr, dg = pixels[o + 1] - mg, db = pixels[o] - mb;
                            int d2 = dr * dr + dg * dg + db * db;
                            if (d2 >= 42 * 42)
                            {
                                fg++;
                                if (x < gx0) gx0 = x;
                                if (x > gx1) gx1 = x;
                                if (y < gy0) gy0 = y;
                                if (y > gy1) gy1 = y;
                            }
                        }
                    }

                    if (total == 0 || fg / (float)total < 0.010f || gx1 <= gx0 || gy1 <= gy0)
                    {
                        board[i] = 0;
                        continue;
                    }

                    // Check exact-tight per-board RGB cache (<= 8 dist prevents confusing close colors like 2 vs 4).
                    int cached = LookupColor(mr, mg, mb);
                    if (cached > 0)
                    {
                        board[i] = cached;
                        continue;
                    }

                    // Render isolated crisp black-on-white glyph bitmap for batched Windows OCR.
                    Bitmap glyph = RenderGlyphBinary(pixels, stride, gx0, gy0, gx1 - gx0 + 1, gy1 - gy0 + 1, mr, mg, mb);
                    unknowns.Add((i, mr, mg, mb, fg / (float)total, gx1 - gx0 + 1, gy1 - gy0 + 1, glyph));
                }
            }
            finally { shot.UnlockBits(bd); }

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
                        int pal = MatchClassicTileColor(it.R, it.G, it.B);
                        if (pal > 0)
                        {
                            val = pal;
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

    internal static int MatchClassicTileColor(int r, int g, int b)
    {
        int bestVal = 0, bestD2 = 12 * 12 + 1;
        foreach (var (pr, pg, pb, pv) in Classic2048Palette)
        {
            int dr = r - pr, dg = g - pg, db = b - pb;
            int d2 = dr * dr + dg * dg + db * db;
            if (d2 < bestD2) { bestD2 = d2; bestVal = pv; }
        }
        return bestVal;
    }

    static (int R, int G, int B) SampleRingMedian(byte[] pixels, int stride, int w, int h, Rectangle cell)
    {
        var rs = new List<int>(64);
        var gs = new List<int>(64);
        var bs = new List<int>(64);
        int topY = Math.Clamp(cell.Top + Math.Max(2, (int)(cell.Height * 0.11f)), 0, h - 1);
        int botY = Math.Clamp(cell.Bottom - Math.Max(2, (int)(cell.Height * 0.11f)), 0, h - 1);
        int lx = Math.Clamp(cell.Left + Math.Max(2, (int)(cell.Width * 0.18f)), 0, w - 1);
        int rx = Math.Clamp(cell.Right - Math.Max(2, (int)(cell.Width * 0.18f)), 0, w - 1);
        int step = Math.Max(1, (rx - lx) / 14);
        for (int x = lx; x <= rx; x += step)
        {
            int o1 = topY * stride + x * 4;
            int o2 = botY * stride + x * 4;
            bs.Add(pixels[o1]); gs.Add(pixels[o1 + 1]); rs.Add(pixels[o1 + 2]);
            bs.Add(pixels[o2]); gs.Add(pixels[o2 + 1]); rs.Add(pixels[o2 + 2]);
        }
        rs.Sort(); gs.Sort(); bs.Sort();
        if (rs.Count == 0) return (0, 0, 0);
        int mid = rs.Count / 2;
        return (rs[mid], gs[mid], bs[mid]);
    }

    static Bitmap RenderGlyphBinary(byte[] pixels, int stride, int gx, int gy, int gw, int gh, int mr, int mg, int mb)
    {
        const int targetH = 72;
        float scale = targetH / (float)Math.Max(1, gh);
        int targetW = Math.Clamp((int)Math.Round(gw * scale), 16, 220);
        var raw = new Bitmap(gw, gh, PixelFormat.Format32bppArgb);
        var rbd = raw.LockBits(new Rectangle(0, 0, gw, gh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] dst = new byte[rbd.Stride * gh];
            for (int y = 0; y < gh; y++)
            {
                for (int x = 0; x < gw; x++)
                {
                    int so = (gy + y) * stride + (gx + x) * 4;
                    int dr = pixels[so + 2] - mr, dg = pixels[so + 1] - mg, db = pixels[so] - mb;
                    byte ink = (dr * dr + dg * dg + db * db >= 38 * 38) ? (byte)0 : (byte)255;
                    int dO = y * rbd.Stride + x * 4;
                    dst[dO] = ink; dst[dO + 1] = ink; dst[dO + 2] = ink; dst[dO + 3] = 255;
                }
            }
            System.Runtime.InteropServices.Marshal.Copy(dst, 0, rbd.Scan0, dst.Length);
        }
        finally { raw.UnlockBits(rbd); }

        var scaled = new Bitmap(targetW, targetH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.Clear(Color.White);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(raw, 0, 0, targetW, targetH);
        }
        raw.Dispose();
        return scaled;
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

        using var ms = new MemoryStream();
        strip.Save(ms, ImageFormat.Png);
        ms.Position = 0;
        using var ras = ms.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(ct).ConfigureAwait(false);
        using var sb = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore).AsTask(ct).ConfigureAwait(false);
        var result = await ocr.RecognizeAsync(sb).AsTask(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var values = new int[items.Count];
        var rawTokens = new List<string>();
        var rowTokens = new List<int>[rows];
        for (int r = 0; r < rows; r++) rowTokens[r] = new List<int>();

        foreach (var line in result.Lines)
        {
            foreach (var word in line.Words)
            {
                rawTokens.Add(word.Text);
                double wx = word.BoundingRect.X + word.BoundingRect.Width * 0.5;
                double wy = word.BoundingRect.Y + word.BoundingRect.Height * 0.5;
                int rowIdx = Math.Clamp((int)Math.Floor((wy - padY + rowGap * 0.5) / (glyphH + rowGap)), 0, rows - 1);
                string[] parts = word.Text.Split(['x', 'X', ',', '.', ' ', '\'', '"', '`'], StringSplitOptions.RemoveEmptyEntries);
                foreach (string part in parts)
                {
                    int pv = ParseTileToken(part);
                    if (pv > 0) rowTokens[rowIdx].Add(pv);
                }
                int val = ParseTileToken(word.Text);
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
            if (rowTokens[r].Count == end - start)
            {
                for (int k = 0; k < rowTokens[r].Count; k++)
                    values[start + k] = rowTokens[r][k];
            }
        }
        string raw = string.Join(",", rawTokens);
        if (raw.Length > 80) raw = raw[..80];
        return (values, raw);
    }

    internal static int ParseTileToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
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

    static int LookupColor(int r, int g, int b)
    {
        lock (CacheGate)
        {
            foreach (var c in ColorCache)
            {
                int dr = r - c.R, dg = g - c.G, db = b - c.B;
                // Strict tolerance (<= 8) ensures distinct pale tiles like #eee4da (2) and #ede0c8 (4) never collide.
                if (dr * dr + dg * dg + db * db <= 8 * 8) return c.Value;
            }
        }
        return 0;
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
}
