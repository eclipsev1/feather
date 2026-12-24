// Adapted from yiss/parachute (Apache-2.0): ParachuteVision/Atlas.swift.
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

namespace Lightning;

/// <summary>Shelf-packing delta atlas that packs multiple localized screen change crops into one compact labeled image.</summary>
internal static class AtlasLayout
{
    internal const int Border = 2;
    internal const int TabH = 20;
    internal const int TabW = 24;
    internal const int Gap = 6;
    const int MinCellW = TabW + 8; // widest tab label ("#10") must fit inside its cell

    internal readonly record struct AtlasTile(Rectangle Src, Rectangle Dst, string Label);
    internal sealed record PackResult(int Width, int Height, Rectangle[] Dst, double Scale);
    internal sealed record AtlasResult(Bitmap Image, double Scale, AtlasTile[] Tiles) : IDisposable
    {
        public void Dispose() => Image?.Dispose();
    }

    static int EvenScaled(int v, double s)
        => Math.Max(2, (int)Math.Round(v * s / 2.0) * 2);

    static int EvenUp(int v) => (Math.Max(v, 2) + 1) & ~1;

    /// <summary>Shelf-pack crops tallest-first, scaling down uniformly so the packed atlas fits within maxSide.</summary>
    internal static PackResult Pack(IReadOnlyList<Size> sizes, int maxSide)
    {
        if (sizes == null || sizes.Count == 0)
            return new PackResult(2, 2, Array.Empty<Rectangle>(), 1.0);
        maxSide = Math.Clamp(maxSide, 64, 4096);
        int count = sizes.Count;
        // Insertion sort by descending height (tie: wider first, then original index) — no delegate allocation.
        var order = new int[count];
        for (int i = 0; i < count; i++)
        {
            int idx = i;
            int j = i - 1;
            while (j >= 0 && TallerFirst(sizes, idx, order[j]))
            {
                order[j + 1] = order[j];
                j--;
            }
            order[j + 1] = idx;
        }

        double s = 1.0;
        PackResult last = new(2, 2, Array.Empty<Rectangle>(), 1.0);
        var scaled = new Size[count];
        var cells = new Size[count];
        for (int iter = 0; iter < 40; iter++)
        {
            int widest = 2;
            double area = 0;
            for (int i = 0; i < count; i++)
            {
                int srcW = Math.Max(2, sizes[i].Width);
                int srcH = Math.Max(2, sizes[i].Height);
                int sw = s < 1.0 ? EvenScaled(srcW, s) : Math.Max(2, srcW & ~1);
                int sh = s < 1.0 ? EvenScaled(srcH, s) : Math.Max(2, srcH & ~1);
                scaled[i] = new Size(sw, sh);
                int cw = Math.Max(sw + 2 * Border, MinCellW);
                int ch = sh + 2 * Border + TabH;
                cells[i] = new Size(cw, ch);
                if (cw > widest) widest = cw;
                area += (cw + Gap) * (double)(ch + Gap);
            }
            int target = Math.Min(Math.Max((int)Math.Sqrt(area * 1.1), widest), Math.Max(maxSide, widest));
            var dst = new Rectangle[count];
            int x = 0, y = 0, shelfH = 0, usedW = 0, usedH = 0;
            for (int oi = 0; oi < count; oi++)
            {
                int i = order[oi];
                int cw = cells[i].Width, ch = cells[i].Height;
                if (x > 0 && x + cw > target)
                {
                    y += shelfH + Gap;
                    x = 0;
                    shelfH = 0;
                }
                dst[i] = new Rectangle(x + Border, y + TabH + Border, scaled[i].Width, scaled[i].Height);
                x += cw;
                if (x > usedW) usedW = x;
                if (y + ch > usedH) usedH = y + ch;
                x += Gap;
                if (ch > shelfH) shelfH = ch;
            }
            int w = EvenUp(usedW);
            int h = EvenUp(usedH);
            last = new PackResult(w, h, dst, s);
            if (w <= maxSide && h <= maxSide) return last;
            double next = s * ((double)maxSide / Math.Max(w, h) * 0.98);
            s = Math.Min(next, s * 0.98);
        }
        return last;
    }

    static bool TallerFirst(IReadOnlyList<Size> sizes, int a, int b)
    {
        int ha = sizes[a].Height, hb = sizes[b].Height;
        if (ha != hb) return ha > hb;
        int wa = sizes[a].Width, wb = sizes[b].Width;
        if (wa != wb) return wa > wb;
        return a < b;
    }

    static void GrowSpan(ref int lo, ref int hi, int minSpan, int limit)
    {
        int span = hi - lo;
        if (span >= minSpan) return;
        int grow = minSpan - span;
        lo -= grow / 2;
        hi += grow - grow / 2;
        if (lo < 0) { hi -= lo; lo = 0; }
        if (hi > limit) { lo -= hi - limit; hi = limit; }
        if (lo < 0) lo = 0;
        if (hi > limit) hi = limit;
        if (hi - lo < 1) hi = Math.Min(limit, lo + 1);
    }

    static Rectangle ClampEven(Rectangle r, int fullW, int fullH)
    {
        int x = Math.Clamp(r.X, 0, Math.Max(0, fullW - 1));
        int y = Math.Clamp(r.Y, 0, Math.Max(0, fullH - 1));
        int w = Math.Max(2, Math.Min(r.Width, fullW - x)) & ~1;
        int h = Math.Max(2, Math.Min(r.Height, fullH - y)) & ~1;
        if (x + w > fullW) x = Math.Max(0, fullW - w);
        if (y + h > fullH) y = Math.Max(0, fullH - h);
        return new Rectangle(x, y, w, h);
    }

    /// <summary>
    /// Find 2..maxTiles disjoint changed screen regions from 64x36 grayscale thumbs.
    /// Returns null for 0, 1, or full-screen changes. Boxes are tight around the changed cells (one grid cell
    /// of context), merged when nearly touching, clamped to the screen, and the largest clusters win.
    /// </summary>
    internal static List<Rectangle> FindChangedClusters(
        byte[] prevGray, byte[] curGray, int gridW, int gridH, int fullW, int fullH,
        int diffThr = 16, int maxTiles = 6)
    {
        if (prevGray == null || curGray == null || prevGray.Length != curGray.Length) return null;
        if (gridW <= 0 || gridH <= 0 || gridW > 4096 || gridH > 4096) return null;
        long n64 = (long)gridW * gridH;
        if (n64 <= 0 || n64 > 262_144 || prevGray.Length < n64) return null;
        if (fullW < 64 || fullH < 64 || maxTiles < 2) return null;
        int n = (int)n64;
        diffThr = Math.Clamp(diffThr, 1, 255);

        Span<bool> diff = n <= 4096 ? stackalloc bool[n] : new bool[n];
        int changedCount = 0;
        for (int i = 0; i < n; i++)
        {
            if (Math.Abs(prevGray[i] - curGray[i]) >= diffThr)
            {
                diff[i] = true;
                changedCount++;
            }
        }
        if (changedCount == 0 || changedCount > n * 0.35) return null;

        Span<bool> visited = n <= 4096 ? stackalloc bool[n] : new bool[n];
        Span<int> queue = n <= 4096 ? stackalloc int[n] : new int[n];
        var clusters = new List<(Rectangle Box, int Cells)>(8);
        double cellW = fullW / (double)gridW, cellH = fullH / (double)gridH;
        int pad = Math.Max(16, (int)Math.Round(Math.Max(cellW, cellH)));
        int minW = Math.Min(fullW, 120), minH = Math.Min(fullH, 80);
        var screen = new Rectangle(0, 0, fullW, fullH);

        for (int y = 0; y < gridH; y++)
        {
            for (int x = 0; x < gridW; x++)
            {
                int start = y * gridW + x;
                if (!diff[start] || visited[start]) continue;
                int head = 0, tail = 0;
                queue[tail++] = start;
                visited[start] = true;
                int minGx = x, maxGx = x, minGy = y, maxGy = y, cells = 0;
                while (head < tail)
                {
                    int cur = queue[head++];
                    int cx = cur % gridW, cy = cur / gridW;
                    cells++;
                    if (cx < minGx) minGx = cx;
                    if (cx > maxGx) maxGx = cx;
                    if (cy < minGy) minGy = cy;
                    if (cy > maxGy) maxGy = cy;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = cy + dy;
                        if ((uint)ny >= (uint)gridH) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = cx + dx;
                            if ((uint)nx >= (uint)gridW) continue;
                            int ni = ny * gridW + nx;
                            if (!diff[ni] || visited[ni]) continue;
                            visited[ni] = true;
                            queue[tail++] = ni;
                        }
                    }
                }

                int x0 = (int)Math.Floor(minGx * fullW / (double)gridW) - pad;
                int y0 = (int)Math.Floor(minGy * fullH / (double)gridH) - pad;
                int x1 = (int)Math.Ceiling((maxGx + 1) * fullW / (double)gridW) + pad;
                int y1 = (int)Math.Ceiling((maxGy + 1) * fullH / (double)gridH) + pad;
                x0 = Math.Clamp(x0, 0, fullW - 1);
                y0 = Math.Clamp(y0, 0, fullH - 1);
                x1 = Math.Clamp(x1, x0 + 1, fullW);
                y1 = Math.Clamp(y1, y0 + 1, fullH);
                if (x1 - x0 < minW) GrowSpan(ref x0, ref x1, minW, fullW);
                if (y1 - y0 < minH) GrowSpan(ref y0, ref y1, minH, fullH);
                var box = ClampEven(new Rectangle(x0, y0, Math.Max(2, x1 - x0), Math.Max(2, y1 - y0)), fullW, fullH);
                if (box.Width >= 32 && box.Height >= 32) clusters.Add((box, cells));
            }
        }
        if (clusters.Count == 0) return null;

        // Merge overlapping or nearly touching clusters until stable (tight union, clamped, even-sized).
        bool merged = true;
        while (merged && clusters.Count > 1)
        {
            merged = false;
            for (int i = 0; i < clusters.Count && !merged; i++)
            {
                var infl = Rectangle.Inflate(clusters[i].Box, 12, 12);
                for (int j = i + 1; j < clusters.Count; j++)
                {
                    if (!infl.IntersectsWith(clusters[j].Box)) continue;
                    var u = Rectangle.Union(clusters[i].Box, clusters[j].Box);
                    var nb = ClampEven(new Rectangle(u.X, u.Y, Math.Max(2, u.Width), Math.Max(2, u.Height)), fullW, fullH);
                    clusters[i] = (nb, clusters[i].Cells + clusters[j].Cells);
                    clusters.RemoveAt(j);
                    merged = true;
                    break;
                }
            }
        }

        // Keep the largest clusters when there are more regions than the atlas can hold.
        if (clusters.Count > maxTiles)
        {
            clusters.Sort((a, b) => b.Cells != a.Cells
                ? b.Cells.CompareTo(a.Cells)
                : (b.Box.Width * b.Box.Height).CompareTo(a.Box.Width * a.Box.Height));
            clusters.RemoveRange(maxTiles, clusters.Count - maxTiles);
        }
        if (clusters.Count < 2) return null;

        double totalArea = 0;
        foreach (var c in clusters) totalArea += c.Box.Width * (double)c.Box.Height;
        if (totalArea > fullW * (double)fullH * 0.42) return null;

        var boxes = new List<Rectangle>(clusters.Count);
        foreach (var c in clusters) boxes.Add(Rectangle.Intersect(c.Box, screen));
        // Stable top-to-bottom, left-to-right label ordering. Quantized row bands keep the comparator
        // strictly transitive (a tolerance-based comparator can violate ordering and throw in List.Sort).
        const int RowBand = 48;
        boxes.Sort((a, b) =>
        {
            int bandCmp = (a.Y / RowBand).CompareTo(b.Y / RowBand);
            if (bandCmp != 0) return bandCmp;
            int xCmp = a.X.CompareTo(b.X);
            return xCmp != 0 ? xCmp : a.Y.CompareTo(b.Y);
        });
        return boxes;
    }

    /// <summary>Render source crops into one shelf-packed labeled atlas bitmap.</summary>
    internal static AtlasResult RenderAtlas(Bitmap fullShot, IReadOnlyList<Rectangle> srcRects, int maxSide = 1024)
    {
        if (fullShot == null || srcRects == null || srcRects.Count == 0) return null;
        maxSide = Math.Clamp(maxSide, 64, 4096);
        int fullW = fullShot.Width, fullH = fullShot.Height;
        if (fullW < 2 || fullH < 2) return null;
        var full = new Rectangle(0, 0, fullW, fullH);
        var clamped = new List<Rectangle>(srcRects.Count);
        var sizes = new List<Size>(srcRects.Count);
        for (int i = 0; i < srcRects.Count; i++)
        {
            var c = Rectangle.Intersect(srcRects[i], full);
            if (c.Width < 16 || c.Height < 16) continue;
            clamped.Add(c);
            sizes.Add(c.Size);
        }
        if (clamped.Count == 0) return null;

        var pack = Pack(sizes, maxSide);
        if (pack.Dst.Length != clamped.Count) return null;
        var bmp = new Bitmap(pack.Width, pack.Height, PixelFormat.Format24bppRgb);
        var tiles = new AtlasTile[clamped.Count];
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.FromArgb(20, 22, 26));
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var borderPen = new Pen(Color.FromArgb(56, 189, 248), Border);
            using var tabBrush = new SolidBrush(Color.FromArgb(245, 188, 74));
            using var textBrush = new SolidBrush(Color.FromArgb(20, 20, 24));
            using var font = new Font("Segoe UI", 9f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var format = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap,
            };
            for (int i = 0; i < clamped.Count; i++)
            {
                var src = clamped[i];
                var dst = pack.Dst[i];
                string label = "#" + (i + 1).ToString(CultureInfo.InvariantCulture);
                g.DrawImage(fullShot, dst, src, GraphicsUnit.Pixel);
                g.DrawRectangle(borderPen, dst.X - 1, dst.Y - 1, dst.Width + 2, dst.Height + 2);
                int measured = (int)Math.Ceiling(g.MeasureString(label, font, 128, format).Width) + 10;
                int tw = Math.Clamp(measured, TabW, MinCellW);
                var tabRect = new Rectangle(dst.X - Border, dst.Y - Border - TabH, tw, TabH);
                if (tabRect.X < 0) tabRect.X = 0;
                if (tabRect.Y < 0) tabRect.Y = 0;
                if (tabRect.Right > bmp.Width) tabRect.Width = Math.Max(1, bmp.Width - tabRect.X);
                if (tabRect.Bottom > bmp.Height) tabRect.Height = Math.Max(1, bmp.Height - tabRect.Y);
                g.FillRectangle(tabBrush, tabRect);
                g.DrawString(label, font, textBrush, tabRect, format);
                tiles[i] = new AtlasTile(src, dst, label);
            }
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
        return new AtlasResult(bmp, pack.Scale, tiles);
    }

    /// <summary>Remap normalized [0..1000] atlas coordinates back to full-screen normalized [0..1000] coordinates.</summary>
    internal static (int nx, int ny)? TryRemapNormalizedToFull(int atlasNx, int atlasNy, AtlasResult atlas, int fullW, int fullH)
    {
        if (atlas?.Image == null || atlas.Tiles == null || atlas.Tiles.Length == 0 || fullW <= 0 || fullH <= 0)
            return null;
        if (atlas.Image.Width <= 0 || atlas.Image.Height <= 0) return null;
        double ax = Math.Clamp(atlasNx, 0, 1000) * atlas.Image.Width / 1000.0;
        double ay = Math.Clamp(atlasNy, 0, 1000) * atlas.Image.Height / 1000.0;
        AtlasTile? best = null;
        double bestDist = double.MaxValue;
        foreach (var t in atlas.Tiles)
        {
            if (t.Dst.Width <= 0 || t.Dst.Height <= 0) continue;
            if (ax >= t.Dst.Left && ax <= t.Dst.Right && ay >= t.Dst.Top && ay <= t.Dst.Bottom)
            {
                best = t;
                bestDist = 0;
                break;
            }
            double dx = ax < t.Dst.Left ? t.Dst.Left - ax : (ax > t.Dst.Right ? ax - t.Dst.Right : 0);
            double dy = ay < t.Dst.Top ? t.Dst.Top - ay : (ay > t.Dst.Bottom ? ay - t.Dst.Bottom : 0);
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d <= 16.0 && d < bestDist)
            {
                best = t;
                bestDist = d;
            }
        }
        if (best is not { } hit) return null;
        double rx = Math.Clamp((ax - hit.Dst.X) / Math.Max(1, hit.Dst.Width), 0.0, 1.0);
        double ry = Math.Clamp((ay - hit.Dst.Y) / Math.Max(1, hit.Dst.Height), 0.0, 1.0);
        double fx = hit.Src.X + rx * hit.Src.Width;
        double fy = hit.Src.Y + ry * hit.Src.Height;
        return (
            (int)Math.Clamp(Math.Round(fx * 1000.0 / fullW), 0, 1000),
            (int)Math.Clamp(Math.Round(fy * 1000.0 / fullH), 0, 1000));
    }

    internal static string FormatPromptNote(AtlasResult atlas)
    {
        if (atlas?.Image == null || atlas.Tiles == null || atlas.Tiles.Length == 0) return "";
        var sb = new System.Text.StringBuilder();
        sb.Append($"DELTA ATLAS attached: {atlas.Tiles.Length} changed crops packed into {atlas.Image.Width}x{atlas.Image.Height} — ");
        for (int i = 0; i < atlas.Tiles.Length; i++)
        {
            var s = atlas.Tiles[i].Src;
            if (i > 0) sb.Append(' ');
            sb.Append($"[{atlas.Tiles[i].Label}]=({s.X},{s.Y},{s.Width}x{s.Height})");
        }
        sb.Append(" — xy:[0..1000] maps inside the matching tile; omit xy or use click_id for controls outside.\n");
        return sb.ToString();
    }
}
