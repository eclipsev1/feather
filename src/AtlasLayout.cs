// Adapted from yiss/parachute (Apache-2.0): ParachuteVision/Atlas.swift.
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Lightning;

/// <summary>Shelf-packing delta atlas that packs multiple localized screen change crops into one compact labeled image.</summary>
internal static class AtlasLayout
{
    internal const int Border = 2;
    internal const int TabH = 20;
    internal const int TabW = 24;
    internal const int Gap = 6;

    internal readonly record struct AtlasTile(Rectangle Src, Rectangle Dst, string Label);
    internal sealed record PackResult(int Width, int Height, Rectangle[] Dst, double Scale);
    internal sealed record AtlasResult(Bitmap Image, double Scale, AtlasTile[] Tiles) : IDisposable
    {
        public void Dispose() => Image?.Dispose();
    }

    static int EvenScaled(int v, double s)
        => Math.Max(2, (int)Math.Round(v * s / 2.0) * 2);

    /// <summary>Shelf-pack crops tallest-first, scaling down uniformly so the packed atlas fits within maxSide.</summary>
    internal static PackResult Pack(IReadOnlyList<Size> sizes, int maxSide)
    {
        if (sizes == null || sizes.Count == 0)
            return new PackResult(2, 2, Array.Empty<Rectangle>(), 1.0);
        maxSide = Math.Max(64, maxSide);
        double s = 1.0;
        PackResult last = new(2, 2, Array.Empty<Rectangle>(), 1.0);
        var order = Enumerable.Range(0, sizes.Count).ToArray();
        var scaled = new Size[sizes.Count];
        var cells = new Size[sizes.Count];
        for (int iter = 0; iter < 40; iter++)
        {
            int widest = 2;
            double area = 0;
            for (int i = 0; i < sizes.Count; i++)
            {
                int sw = s < 1.0 ? EvenScaled(sizes[i].Width, s) : Math.Max(2, sizes[i].Width & ~1);
                int sh = s < 1.0 ? EvenScaled(sizes[i].Height, s) : Math.Max(2, sizes[i].Height & ~1);
                scaled[i] = new Size(sw, sh);
                int cw = Math.Max(sw + 2 * Border, TabW);
                int ch = sh + 2 * Border + TabH;
                cells[i] = new Size(cw, ch);
                if (cw > widest) widest = cw;
                area += (cw + Gap) * (double)(ch + Gap);
            }
            int target = Math.Min(Math.Max((int)Math.Sqrt(area * 1.1), widest), Math.Max(maxSide, widest));
            Array.Sort(order, (a, b) => cells[b].Height.CompareTo(cells[a].Height));
            var dst = new Rectangle[sizes.Count];
            int x = 0, y = 0, shelfH = 0, usedW = 0;
            foreach (int i in order)
            {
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
                x += Gap;
                if (ch > shelfH) shelfH = ch;
            }
            int w = (Math.Max(usedW, 2) + 1) & ~1;
            int h = (Math.Max(y + shelfH, 2) + 1) & ~1;
            last = new PackResult(w, h, dst, s);
            if (w <= maxSide && h <= maxSide) return last;
            s *= (double)maxSide / Math.Max(w, h) * 0.98;
        }
        return last;
    }

    /// <summary>Find 2..maxTiles disjoint changed screen regions from 64x36 grayscale thumbs (returns null for 0, 1, or full-screen changes).</summary>
    internal static List<Rectangle> FindChangedClusters(
        byte[] prevGray, byte[] curGray, int gridW, int gridH, int fullW, int fullH,
        int diffThr = 16, int maxTiles = 6)
    {
        if (prevGray == null || curGray == null || prevGray.Length != curGray.Length ||
            prevGray.Length != gridW * gridH || fullW < 640 || fullH < 400)
            return null;

        int n = gridW * gridH;
        var diff = new bool[n];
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

        var visited = new bool[n];
        var queue = new int[n];
        var boxes = new List<Rectangle>(8);
        const int pad = 56, minW = 160, minH = 120;

        for (int y = 0; y < gridH; y++)
        {
            for (int x = 0; x < gridW; x++)
            {
                int start = y * gridW + x;
                if (!diff[start] || visited[start]) continue;
                int head = 0, tail = 0;
                queue[tail++] = start;
                visited[start] = true;
                int minGx = x, maxGx = x, minGy = y, maxGy = y;
                while (head < tail)
                {
                    int cur = queue[head++];
                    int cx = cur % gridW, cy = cur / gridW;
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
                            if (diff[ni] && !visited[ni])
                            {
                                visited[ni] = true;
                                queue[tail++] = ni;
                            }
                        }
                    }
                }
                int x0 = minGx * fullW / gridW - pad;
                int y0 = minGy * fullH / gridH - pad;
                int x1 = (maxGx + 1) * fullW / gridW + pad;
                int y1 = (maxGy + 1) * fullH / gridH + pad;
                int w = Math.Max(minW, x1 - x0);
                int h = Math.Max(minH, y1 - y0);
                int rx = Math.Clamp(((x0 + x1) / 2) - w / 2, 0, Math.Max(0, fullW - w));
                int ry = Math.Clamp(((y0 + y1) / 2) - h / 2, 0, Math.Max(0, fullH - h));
                int rw = Math.Min(w, fullW - rx) & ~1;
                int rh = Math.Min(h, fullH - ry) & ~1;
                if (rw >= 32 && rh >= 32)
                    boxes.Add(new Rectangle(rx, ry, rw, rh));
            }
        }

        // Merge overlapping or nearly touching boxes.
        bool merged = true;
        while (merged && boxes.Count > 1)
        {
            merged = false;
            for (int i = 0; i < boxes.Count && !merged; i++)
            {
                var infl = Rectangle.Inflate(boxes[i], 12, 12);
                for (int j = i + 1; j < boxes.Count; j++)
                {
                    if (!infl.IntersectsWith(boxes[j])) continue;
                    var u = Rectangle.Union(boxes[i], boxes[j]);
                    boxes[i] = new Rectangle(u.X, u.Y, Math.Min(u.Width, fullW - u.X) & ~1, Math.Min(u.Height, fullH - u.Y) & ~1);
                    boxes.RemoveAt(j);
                    merged = true;
                    break;
                }
            }
        }

        if (boxes.Count < 2 || boxes.Count > maxTiles) return null;
        double totalArea = 0;
        foreach (var b in boxes) totalArea += b.Width * (double)b.Height;
        if (totalArea > fullW * (double)fullH * 0.42) return null;

        // Stable top-to-bottom, left-to-right label ordering.
        boxes.Sort((a, b) => Math.Abs(a.Y - b.Y) <= 48 ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        return boxes;
    }

    /// <summary>Render source crops into one shelf-packed labeled atlas bitmap.</summary>
    internal static AtlasResult RenderAtlas(Bitmap fullShot, IReadOnlyList<Rectangle> srcRects, int maxSide = 1024)
    {
        if (fullShot == null || srcRects == null || srcRects.Count == 0) return null;
        var full = new Rectangle(0, 0, fullShot.Width, fullShot.Height);
        var clamped = new List<Rectangle>(srcRects.Count);
        var sizes = new List<Size>(srcRects.Count);
        foreach (var r in srcRects)
        {
            var c = Rectangle.Intersect(r, full);
            if (c.Width < 16 || c.Height < 16) continue;
            clamped.Add(c);
            sizes.Add(new Size(c.Width, c.Height));
        }
        if (clamped.Count == 0) return null;

        var pack = Pack(sizes, maxSide);
        var bmp = new Bitmap(pack.Width, pack.Height, PixelFormat.Format24bppRgb);
        var tiles = new AtlasTile[clamped.Count];
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(20, 22, 26));
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var borderPen = new Pen(Color.FromArgb(56, 189, 248), Border);
            using var tabBrush = new SolidBrush(Color.FromArgb(245, 188, 74));
            using var textBrush = new SolidBrush(Color.FromArgb(20, 20, 24));
            using var font = new Font("Segoe UI", 9f, FontStyle.Bold, GraphicsUnit.Pixel);
            for (int i = 0; i < clamped.Count; i++)
            {
                var src = clamped[i];
                var dst = pack.Dst[i];
                string label = $"#{i + 1}";
                g.DrawImage(fullShot, dst, src, GraphicsUnit.Pixel);
                g.DrawRectangle(borderPen, dst.X - 1, dst.Y - 1, dst.Width + 1, dst.Height + 1);
                var tabRect = new Rectangle(dst.X - Border, dst.Y - Border - TabH, TabW, TabH);
                g.FillRectangle(tabBrush, tabRect);
                g.DrawString(label, font, textBrush, tabRect.X + 4, tabRect.Y + 4);
                tiles[i] = new AtlasTile(src, dst, label);
            }
        }
        return new AtlasResult(bmp, pack.Scale, tiles);
    }

    /// <summary>Remap normalized [0..1000] atlas coordinates back to full-screen normalized [0..1000] coordinates.</summary>
    internal static (int nx, int ny)? TryRemapNormalizedToFull(int atlasNx, int atlasNy, AtlasResult atlas, int fullW, int fullH)
    {
        if (atlas?.Image == null || atlas.Tiles == null || atlas.Tiles.Length == 0 || fullW <= 0 || fullH <= 0)
            return null;
        double ax = Math.Clamp(atlasNx, 0, 1000) * atlas.Image.Width / 1000.0;
        double ay = Math.Clamp(atlasNy, 0, 1000) * atlas.Image.Height / 1000.0;
        AtlasTile? best = null;
        double bestDist = double.MaxValue;
        foreach (var t in atlas.Tiles)
        {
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
        if (atlas == null || atlas.Tiles.Length == 0) return "";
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
