using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Generic, zero-hardcoding pixel-only visual target tracker for commands like:
/// "follow the blue square for 20 seconds", "click the red circle until I stop", "keep clicking the green dot".
/// Strictly reads raw screen pixels (DXGI GPU ROI / GDI fallback) and sends raw OS mouse clicks —
/// zero DOM access, zero JS injection, zero CDP, zero test-specific rules.
/// Works on any app, browser, canvas, or game window.
/// </summary>
internal static class VisualTargetTracker
{
    internal enum ColorTarget { Blue, Red, Green, Yellow, Orange, Purple, Cyan, Pink, White }

    internal sealed record TrackRequest(ColorTarget Color, int DurationSeconds, string RawLabel);
    internal sealed record TrackResult(int ClicksSent, int MovesSeen, int ElapsedMs, string Reason);

    internal static bool TryParse(string goal, out TrackRequest req)
    {
        req = null;
        string s = (goal ?? "").Trim().ToLowerInvariant();
        if (s.Length < 8 || s.Length > 140) return false;
        s = Regex.Replace(s, @"^(?:(?:please|can you|could you|hey|okay|ok|now|just|go ahead and)\s+)+", "").Trim();
        if (!Regex.IsMatch(s, @"^(?:follow|track|chase|hit|tap|click(?:\s+on)?|keep\s+(?:clicking|hitting|tapping|following))\b"))
            return false;
        var cm = Regex.Match(s, @"\b(?<color>blue|red|green|yellow|orange|purple|violet|cyan|aqua|teal|pink|magenta|white)\s+(?:target\s+|moving\s+)?(?<shape>square|box|block|circle|dot|ball|target|tile|rect(?:angle)?|button|object|orb)\b");
        if (!cm.Success) return false;
        ColorTarget color = cm.Groups["color"].Value switch
        {
            "blue" => ColorTarget.Blue,
            "red" => ColorTarget.Red,
            "green" => ColorTarget.Green,
            "yellow" => ColorTarget.Yellow,
            "orange" => ColorTarget.Orange,
            "purple" or "violet" => ColorTarget.Purple,
            "cyan" or "aqua" or "teal" => ColorTarget.Cyan,
            "pink" or "magenta" => ColorTarget.Pink,
            _ => ColorTarget.White
        };
        int seconds = 20;
        var dm = Regex.Match(s, @"\bfor\s+(?<n>\d{1,3})\s*(?:s|sec|secs|second|seconds)\b");
        if (dm.Success && int.TryParse(dm.Groups["n"].Value, out int parsed))
            seconds = Math.Clamp(parsed, 1, 120);
        else if (Regex.IsMatch(s, @"\buntil\s+i\s+stop\b"))
            seconds = 120;
        req = new TrackRequest(color, seconds, $"{cm.Groups["color"].Value} {cm.Groups["shape"].Value}");
        return true;
    }

    internal static bool MatchesColor(byte r, byte g, byte b, ColorTarget target) => target switch
    {
        // Strict HSV-like chromatic dominance so dark UI chrome, text, and muted backgrounds never match.
        ColorTarget.Blue   => b >= 145 && b - r >= 65 && b - g >= 25 && (b > 175 || g >= 70),
        ColorTarget.Red    => r >= 155 && r - g >= 70 && r - b >= 70,
        ColorTarget.Green  => g >= 135 && g - r >= 50 && g - b >= 45,
        ColorTarget.Yellow => r >= 180 && g >= 165 && b <= 115 && Math.Abs(r - g) <= 75,
        ColorTarget.Orange => r >= 190 && g >= 80 && g <= 185 && b <= 100 && r - g >= 40,
        ColorTarget.Purple => r >= 100 && b >= 145 && g <= 110 && b - g >= 60,
        ColorTarget.Cyan   => g >= 145 && b >= 145 && r <= 110 && Math.Min(g, b) - r >= 60,
        ColorTarget.Pink   => r >= 175 && b >= 110 && g <= 125 && r - g >= 70,
        ColorTarget.White  => r >= 235 && g >= 235 && b >= 235,
        _ => false
    };

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint uPeriod);

    internal sealed record TrackCluster(int X, int Y, int AreaPx, Rectangle Box, double Fill, int ClusterCount);

    internal sealed class ScanScratch
    {
        public byte[] Mask = [];
        public byte[] Visited = [];
        public int[] Queue = [];

        public void Ensure(int size)
        {
            if (Mask.Length < size)
            {
                Mask = new byte[size];
                Visited = new byte[size];
                Queue = new int[size];
            }
            else
            {
                Array.Clear(Mask, 0, size);
                Array.Clear(Visited, 0, size);
            }
        }
    }

    /// <summary>
    /// Fast stride-sampled connected-region centroid scan using LockBits (zero allocations per frame when scratch provided).
    /// Returns screen-relative (x, y) centroid + bounding box of the largest matching compact color cluster.
    /// </summary>
    internal static (int x, int y, int area, Rectangle box)? FindCentroid(
        Bitmap bmp, ColorTarget color, Rectangle? searchRoi = null, int step = 3, int minSamples = 20)
    {
        var c = FindCluster(bmp, color, searchRoi, step, minSamples, null);
        return c == null ? null : (c.X, c.Y, c.AreaPx, c.Box);
    }

    internal static TrackCluster FindCluster(
        Bitmap bmp, ColorTarget color, Rectangle? searchRoi = null, int step = 3, int minSamples = 20, ScanScratch scratch = null)
    {
        if (bmp == null) return null;
        Rectangle full = new(0, 0, bmp.Width, bmp.Height);
        Rectangle roi = searchRoi.HasValue ? Rectangle.Intersect(searchRoi.Value, full) : full;
        if (roi.Width < 12 || roi.Height < 12) return null;

        var bd = bmp.LockBits(roi, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            unsafe
            {
                return FindClusterRaw((byte*)bd.Scan0, bd.Stride, roi.Width, roi.Height, roi.X, roi.Y, color, step, minSamples, scratch);
            }
        }
        finally { bmp.UnlockBits(bd); }
    }

    static unsafe TrackCluster FindClusterRaw(
        byte* scan0, int stride, int width, int height, int offX, int offY,
        ColorTarget color, int step, int minSamples, ScanScratch scratch)
    {
        if (scan0 == null || width < 12 || height < 12) return null;
        int gw = Math.Max(1, width / step);
        int gh = Math.Max(1, height / step);
        int total = gw * gh;
        scratch ??= new ScanScratch();
        scratch.Ensure(total);
        byte[] mask = scratch.Mask;

        for (int gy = 0; gy < gh; gy++)
        {
            byte* row = scan0 + (long)(gy * step) * stride;
            int mRow = gy * gw;
            for (int gx = 0; gx < gw; gx++)
            {
                int off = gx * step * 4;
                if (MatchesColor(row[off + 2], row[off + 1], row[off], color))
                    mask[mRow + gx] = 1;
            }
        }
        return FindLargestComponent(mask, scratch.Visited, scratch.Queue, gw, gh, offX, offY, step, minSamples, scan0, stride, width, height, color, requireSolid: true, out _);
    }

    static unsafe TrackCluster FindLargestComponent(
        byte[] mask, byte[] visited, int[] queue, int gw, int gh, int offX, int offY, int step, int minSamples,
        byte* scan0, int stride, int width, int height, ColorTarget color, bool requireSolid, out int solidRejected)
    {
        // Fast BFS connected-component labeling so a stray button or banner doesn't pull the centroid off the target.
        int total = gw * gh;
        int bestArea = 0;
        double bestFill = 0;
        int validCount = 0;
        solidRejected = 0;
        long bestSumX = 0, bestSumY = 0;
        int bMinX = 0, bMinY = 0, bMaxX = 0, bMaxY = 0;
        int maxCompactSide = Math.Max(gw, gh) * 45 / 100; // reject full-window solid backgrounds

        for (int i = 0; i < total; i++)
        {
            if (mask[i] == 0 || visited[i] != 0) continue;
            int head = 0, tail = 0;
            queue[tail++] = i;
            visited[i] = 1;
            int area = 0;
            long sx = 0, sy = 0;
            int minX = gw, minY = gh, maxX = 0, maxY = 0;

            while (head < tail)
            {
                int idx = queue[head++];
                int x = idx % gw;
                int y = idx / gw;
                area++;
                sx += x;
                sy += y;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;

                if (x > 0 && mask[idx - 1] != 0 && visited[idx - 1] == 0) { visited[idx - 1] = 1; queue[tail++] = idx - 1; }
                if (x + 1 < gw && mask[idx + 1] != 0 && visited[idx + 1] == 0) { visited[idx + 1] = 1; queue[tail++] = idx + 1; }
                if (y > 0 && mask[idx - gw] != 0 && visited[idx - gw] == 0) { visited[idx - gw] = 1; queue[tail++] = idx - gw; }
                if (y + 1 < gh && mask[idx + gw] != 0 && visited[idx + gw] == 0) { visited[idx + gw] = 1; queue[tail++] = idx + gw; }
            }

            int bw = maxX - minX + 1, bh = maxY - minY + 1;
            if (area < minSamples || bw > maxCompactSide || bh > maxCompactSide) continue;
            // Reject razor-thin lines/borders (require moderate density inside bounding box).
            double fill = area / (double)Math.Max(1, bw * bh);
            if (fill < 0.35) continue;
            // Reject extreme aspect-ratio thin banners/progress bars unless target is very small.
            double aspect = bw >= bh ? bw / (double)Math.Max(1, bh) : bh / (double)Math.Max(1, bw);
            if (aspect > 3.2) continue;
            if (requireSolid && scan0 != null)
            {
                var candBox = new Rectangle(minX * step, minY * step, bw * step, bh * step);
                int pcx = candBox.X + candBox.Width / 2;
                int pcy = candBox.Y + candBox.Height / 2;
                if (!IsSolidTargetRaw(scan0, stride, width, height, pcx, pcy, candBox, fill, color))
                {
                    solidRejected++;
                    continue;
                }
            }
            validCount++;
            if (area > bestArea)
            {
                bestArea = area;
                bestFill = fill;
                bestSumX = sx;
                bestSumY = sy;
                bMinX = minX; bMinY = minY; bMaxX = maxX; bMaxY = maxY;
            }
        }

        if (bestArea == 0) return null;
        int cx = offX + (int)Math.Round(bestSumX * step / (double)bestArea);
        int cy = offY + (int)Math.Round(bestSumY * step / (double)bestArea);
        var box = new Rectangle(offX + bMinX * step, offY + bMinY * step, (bMaxX - bMinX + 1) * step, (bMaxY - bMinY + 1) * step);
        return new TrackCluster(cx, cy, bestArea * step * step, box, bestFill, validCount);
    }

    static unsafe bool IsStillMatchingRaw(byte* scan0, int stride, int w, int h, int lx, int ly, ColorTarget color)
    {
        if (scan0 == null || lx < 2 || ly < 2 || lx >= w - 2 || ly >= h - 2) return false;
        int hits = 0;
        for (int dy = -1; dy <= 1; dy++)
        {
            byte* p = scan0 + (long)(ly + dy) * stride + (lx - 1) * 4;
            for (int dx = 0; dx < 3; dx++)
            {
                int o = dx * 4;
                if (MatchesColor(p[o + 2], p[o + 1], p[o], color)) hits++;
            }
        }
        return hits >= 5;
    }

    static unsafe bool IsSinglePixelMatchRaw(byte* scan0, int stride, int w, int h, int lx, int ly, ColorTarget color)
    {
        if (scan0 == null || lx < 0 || ly < 0 || lx >= w || ly >= h) return false;
        byte* p = scan0 + (long)ly * stride + lx * 4;
        return MatchesColor(p[2], p[1], p[0], color);
    }

    static unsafe bool IsSolidTargetRaw(byte* scan0, int stride, int w, int h, int cx, int cy, Rectangle box, double fill, ColorTarget color)
        => IsSolidTargetRaw(scan0, stride, w, h, cx, cy, box, fill, color, out _, out _);

    static unsafe bool IsSolidTargetRaw(byte* scan0, int stride, int w, int h, int cx, int cy, Rectangle box, double fill, ColorTarget color, out bool centerOk, out int quads)
    {
        centerOk = IsStillMatchingRaw(scan0, stride, w, h, cx, cy, color);
        // Sample at width/5 inside the box to stay clear of 1px grid borders and rounded corners.
        int qx = Math.Max(2, box.Width / 5);
        int qy = Math.Max(2, box.Height / 5);
        quads = 0;
        if (IsSinglePixelMatchRaw(scan0, stride, w, h, cx - qx, cy - qy, color)) quads++;
        if (IsSinglePixelMatchRaw(scan0, stride, w, h, cx + qx, cy - qy, color)) quads++;
        if (IsSinglePixelMatchRaw(scan0, stride, w, h, cx - qx, cy + qy, color)) quads++;
        if (IsSinglePixelMatchRaw(scan0, stride, w, h, cx + qx, cy + qy, color)) quads++;
        // Tolerate OS arrow cursor covering center + 1 quadrant on small squares while still rejecting hollow outlines.
        if (centerOk && quads >= 3) return true;
        if (quads >= 3 && fill >= 0.65) return true;
        if (quads == 4 && fill >= 0.55) return true;
        return centerOk && fill >= 0.72;
    }

    static unsafe TrackCluster FindClusterRawWithStats(
        byte* scan0, int stride, int width, int height, int offX, int offY,
        ColorTarget color, int step, int minSamples, ScanScratch scratch, out int solidRejected)
    {
        solidRejected = 0;
        if (scan0 == null || width < 12 || height < 12) return null;
        int gw = Math.Max(1, width / step);
        int gh = Math.Max(1, height / step);
        int total = gw * gh;
        scratch ??= new ScanScratch();
        scratch.Ensure(total);
        byte[] mask = scratch.Mask;

        for (int gy = 0; gy < gh; gy++)
        {
            byte* row = scan0 + (long)(gy * step) * stride;
            int mRow = gy * gw;
            for (int gx = 0; gx < gw; gx++)
            {
                int off = gx * step * 4;
                if (MatchesColor(row[off + 2], row[off + 1], row[off], color))
                    mask[mRow + gx] = 1;
            }
        }
        return FindLargestComponent(mask, scratch.Visited, scratch.Queue, gw, gh, offX, offY, step, minSamples, scan0, stride, width, height, color, requireSolid: true, out solidRejected);
    }

    internal static bool IsSolidTargetForTests(Bitmap bmp, Rectangle box, double fill, ColorTarget color)
    {
        var bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            unsafe
            {
                return IsSolidTargetRaw((byte*)bd.Scan0, bd.Stride, bmp.Width, bmp.Height, box.X + box.Width / 2, box.Y + box.Height / 2, box, fill, color);
            }
        }
        finally { bmp.UnlockBits(bd); }
    }

    /// <summary>
    /// Runs the pixel-only click-and-reacquire tracking loop on the foreground window until duration elapses,
    /// the user presses Esc / moves the mouse, or the target vanishes for > 2.5 s.
    /// Zero DOM/JS/CDP access — pure screen pixels + OS SendInput clicks.
    /// </summary>
    internal static async Task<TrackResult> RunAsync(IntPtr fgHwnd, TrackRequest req, CancellationToken ct)
    {
        var vs = Actions.VirtualScreen;
        Rectangle searchRoi = new(0, 0, vs.Width, vs.Height);
        if (Actions.WindowRect(fgHwnd, out var wr) && wr.Right - wr.Left > 100 && wr.Bottom - wr.Top > 100)
        {
            int topSkip = Math.Min(90, (wr.Bottom - wr.Top) / 10); // skip window chrome/tabs slightly
            searchRoi = Rectangle.Intersect(
                new Rectangle(wr.Left - vs.Left, wr.Top - vs.Top + topSkip, wr.Right - wr.Left, Math.Max(40, wr.Bottom - wr.Top - topSkip)),
                new Rectangle(0, 0, vs.Width, vs.Height));
        }

        // First frame lock — avoid clicking browser chrome; require stable target detection.
        // Apache-2.0 BlinkDive Follow.swift rule: require 2 agreeing frames + disjoint rect after each click for 0 misses.
        var sw = Stopwatch.StartNew();
        long limitMs = req.DurationSeconds * 1000L;
        int clicks = 0, moves = 0, fastSingleFrame = 0;
        int diagSkip = 0, diagNoHit = 0, diagFeather = 0, diagInsidePrev = 0;
        int diagWait2f = 0, diagMultiCluster = 0, diagPrevLit = 0, diagFillLow = 0, diagRatioBad = 0, diagSolidBad = 0, diagGdi = 0;
        long maxGapMs = 0, maxGapAtMs = 0, lastSolidLogAt = -9999;
        int lastClickX = -9999, lastClickY = -9999;
        Rectangle lastClickBox = Rectangle.Empty;
        double lockedArea = 0;
        int candX = -9999, candY = -9999;
        bool haveCandidate = false;
        long lastClickAt = -9999;
        long lastSeenAt = sw.ElapsedMilliseconds;
        long lastFreshFrameAt = sw.ElapsedMilliseconds;
        bool needMoveBeforeReclick = false;
        string reason = "time-up";
        Actions.POINT expectedPos = default;
        bool haveExpectedPos = false;
        var scratch = new ScanScratch();
        var dxgiRect = new Rectangle(vs.Left + searchRoi.X, vs.Top + searchRoi.Y, searchRoi.Width, searchRoi.Height);

        // Avoid clicking Feather's own orb/pill by reading its bounds if visible.
        static bool OnFeather(int sx, int sy)
        {
            try { return Overlay.I != null && Overlay.I.Visible && Overlay.I.Bounds.Contains(sx, sy); }
            catch { return false; }
        }

        // Scoped 1 ms Windows timer resolution so Thread.Sleep(1) wakes in ~1 ms instead of ~15.6 ms.
        bool hiRes = timeBeginPeriod(1) == 0;
        Program.Log($"visual-track start color={req.Color} label='{req.RawLabel}' dur={req.DurationSeconds}s roi={searchRoi.Width}x{searchRoi.Height}");
        Overlay.I?.SetLiveAction($"Tracking {req.Color}", req.DurationSeconds * 1000);

        try
        {
            while (sw.ElapsedMilliseconds < limitMs && !ct.IsCancellationRequested)
            {
                if (haveExpectedPos)
                {
                    var cur = Actions.Cursor();
                    if (Math.Abs(cur.X - expectedPos.X) > 48 || Math.Abs(cur.Y - expectedPos.Y) > 48)
                    {
                        reason = "user moved mouse";
                        break;
                    }
                }
                if (Actions.ForegroundWindow() != fgHwnd)
                {
                    reason = "window changed";
                    break;
                }

                TrackCluster hit = null;
                bool solidAtHit = false;
                bool prevClearedFlag = false;
                int frameSolidRej = 0;
                int frameOffX = searchRoi.X, frameOffY = searchRoi.Y;
                bool gotFreshFrame = false;

                unsafe
                {
                    bool dxOk = DxgiCapture.TryInspectRegion(dxgiRect, skipIfUnchanged: needMoveBeforeReclick, out gotFreshFrame, (pData, stride, w, h) =>
                    {
                        byte* basePtr = (byte*)pData;
                        hit = FindClusterRawWithStats(basePtr, stride, w, h, 0, 0, req.Color, step: 4, minSamples: 14, scratch, out frameSolidRej);
                        if (hit == null) return;
                        solidAtHit = true;
                        if (clicks > 0)
                        {
                            int plx = lastClickX - (vs.Left + searchRoi.X);
                            int ply = lastClickY - (vs.Top + searchRoi.Y);
                            prevClearedFlag = plx >= 2 && ply >= 2 && plx < w - 2 && ply < h - 2 &&
                                              !IsStillMatchingRaw(basePtr, stride, w, h, plx, ply, req.Color);
                        }
                    });
                    if (dxOk && gotFreshFrame)
                        lastFreshFrameAt = sw.ElapsedMilliseconds;
                    bool dxgiStalled = dxOk && !gotFreshFrame && sw.ElapsedMilliseconds - lastFreshFrameAt >= 45;
                    if (dxOk && !gotFreshFrame && !dxgiStalled)
                    {
                        diagSkip++;
                        if (needMoveBeforeReclick && sw.ElapsedMilliseconds - lastClickAt >= 150)
                            needMoveBeforeReclick = false;
                        Thread.Sleep(1);
                        continue;
                    }
                    if (!dxOk || dxgiStalled)
                    {
                        diagGdi++;
                        using Bitmap gdi = Actions.CaptureScreen();
                        if (gdi == null) { Thread.Sleep(1); continue; }
                        lastFreshFrameAt = sw.ElapsedMilliseconds;
                        frameOffX = 0; frameOffY = 0;
                        var bd = gdi.LockBits(new Rectangle(0, 0, gdi.Width, gdi.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                        try
                        {
                            byte* basePtr = (byte*)bd.Scan0;
                            Rectangle sub = Rectangle.Intersect(searchRoi, new Rectangle(0, 0, gdi.Width, gdi.Height));
                            byte* subPtr = basePtr + (long)sub.Y * bd.Stride + sub.X * 4;
                            hit = FindClusterRawWithStats(subPtr, bd.Stride, sub.Width, sub.Height, sub.X, sub.Y, req.Color, step: 4, minSamples: 14, scratch, out frameSolidRej);
                            if (hit != null)
                            {
                                solidAtHit = true;
                                if (clicks > 0)
                                {
                                    int plx = lastClickX - vs.Left;
                                    int ply = lastClickY - vs.Top;
                                    prevClearedFlag = plx >= 2 && ply >= 2 && plx < gdi.Width - 2 && ply < gdi.Height - 2 &&
                                                      !IsStillMatchingRaw(basePtr, bd.Stride, gdi.Width, gdi.Height, plx, ply, req.Color);
                                }
                            }
                        }
                        finally { gdi.UnlockBits(bd); }
                    }
                }
                if (frameSolidRej > 0)
                {
                    diagSolidBad += frameSolidRej;
                    if (hit == null && sw.ElapsedMilliseconds - lastSolidLogAt >= 500)
                    {
                        lastSolidLogAt = sw.ElapsedMilliseconds;
                        Program.Log($"visual-track solid-reject count={frameSolidRej} at={sw.ElapsedMilliseconds}ms");
                    }
                }

                long now = sw.ElapsedMilliseconds;
                if (hit == null)
                {
                    diagNoHit++;
                    haveCandidate = false;
                    if (now - lastSeenAt > 2500) { reason = "target disappeared"; break; }
                    Thread.Sleep(1);
                    continue;
                }
                lastSeenAt = now;

                int screenX = vs.Left + frameOffX + hit.X;
                int screenY = vs.Top + frameOffY + hit.Y;
                if (OnFeather(screenX, screenY)) { diagFeather++; Thread.Sleep(1); continue; }

                int distMoved = Math.Abs(screenX - lastClickX) + Math.Abs(screenY - lastClickY);
                var screenBox = new Rectangle(vs.Left + frameOffX + hit.Box.X, vs.Top + frameOffY + hit.Box.Y, hit.Box.Width, hit.Box.Height);
                bool disjointFromPrev = lastClickBox.IsEmpty || !screenBox.IntersectsWith(lastClickBox);
                bool insidePrev = !lastClickBox.IsEmpty && lastClickBox.Contains(screenX, screenY);

                if (needMoveBeforeReclick)
                {
                    if (insidePrev || (!disjointFromPrev && distMoved < 16))
                    {
                        diagInsidePrev++;
                        haveCandidate = false;
                        if (now - lastClickAt < 150)
                        {
                            Thread.Sleep(1);
                            continue;
                        }
                        needMoveBeforeReclick = false;
                    }
                    else
                    {
                        double ratio = lockedArea > 0 ? hit.AreaPx / lockedArea : 1.0;
                        bool fastClean = clicks > 0 && disjointFromPrev && prevClearedFlag &&
                                         hit.ClusterCount == 1 && hit.Fill >= 0.65 &&
                                         ratio >= 0.62 && ratio <= 1.48 && solidAtHit;
                        if (fastClean)
                        {
                            fastSingleFrame++;
                            moves++;
                            needMoveBeforeReclick = false;
                            haveCandidate = false;
                        }
                        else
                        {
                            if (clicks > 0)
                            {
                                if (hit.ClusterCount != 1) diagMultiCluster++;
                                else if (!prevClearedFlag) diagPrevLit++;
                                else if (hit.Fill < 0.65) diagFillLow++;
                                else if (ratio < 0.62 || ratio > 1.48) diagRatioBad++;
                                else if (!solidAtHit) diagSolidBad++;
                            }
                            if (!haveCandidate || Math.Abs(screenX - candX) > 10 || Math.Abs(screenY - candY) > 10)
                            {
                                diagWait2f++;
                                candX = screenX; candY = screenY;
                                haveCandidate = true;
                                Thread.Sleep(1);
                                continue;
                            }
                            moves++;
                            needMoveBeforeReclick = false;
                            haveCandidate = false;
                        }
                    }
                }

                if (!solidAtHit || sw.ElapsedMilliseconds >= limitMs)
                {
                    if (!solidAtHit) diagSolidBad++;
                    Thread.Sleep(1);
                    continue;
                }

                if (lastClickAt >= 0)
                {
                    long gap = now - lastClickAt;
                    if (gap > maxGapMs) { maxGapMs = gap; maxGapAtMs = now; }
                }
                Actions.ClickAt(screenX, screenY, false, 1, ct);
                clicks++;
                lockedArea = lockedArea <= 0 ? hit.AreaPx : (lockedArea * 0.75 + hit.AreaPx * 0.25);
                lastClickX = screenX;
                lastClickY = screenY;
                lastClickBox = screenBox;
                lastClickAt = now;
                expectedPos = new Actions.POINT { X = screenX, Y = screenY };
                haveExpectedPos = true;
                needMoveBeforeReclick = true;
                await Task.Yield();
            }
        }
        finally
        {
            if (hiRes) timeEndPeriod(1);
        }

        if (ct.IsCancellationRequested) reason = "canceled";
        Program.Log($"visual-track done color={req.Color} clicks={clicks} moves={moves} fast1f={fastSingleFrame} ms={sw.ElapsedMilliseconds} maxGap={maxGapMs}ms@{maxGapAtMs} skip={diagSkip} noHit={diagNoHit} gdi={diagGdi} inside={diagInsidePrev} wait2f={diagWait2f} c>1={diagMultiCluster} prevLit={diagPrevLit} fill={diagFillLow} ratio={diagRatioBad} solid={diagSolidBad} feather={diagFeather} reason={reason}");
        return new TrackResult(clicks, moves, (int)sw.ElapsedMilliseconds, reason);
    }
}
