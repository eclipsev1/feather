using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Lightning;

/// <summary>
/// Generic, zero-hardcoding pixel-only visual target tracker for commands like:
/// "follow the blue square for 20 seconds", "click the red circle until I stop", "keep clicking the green dot".
/// Strictly reads raw screen pixels (DXGI GPU ROI / GDI region fallback) and sends raw OS mouse clicks —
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
        else
        {
            var mm = Regex.Match(s, @"\bfor\s+(?<n>\d{1,2})\s*(?:m|min|mins|minute|minutes)\b");
            if (mm.Success && int.TryParse(mm.Groups["n"].Value, out int mins))
                seconds = Math.Clamp(mins * 60, 1, 120);
            else if (Regex.IsMatch(s, @"\buntil\s+i\s+stop\b"))
                seconds = 120;
        }
        req = new TrackRequest(color, seconds, $"{cm.Groups["color"].Value} {cm.Groups["shape"].Value}");
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);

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
        }
    }

    /// <summary>Reusable reader state so the per-tick DXGI callback never allocates a closure or delegate.</summary>
    sealed class ScanState
    {
        internal readonly ScanScratch Scratch = new();
        internal ColorTarget Color;
        internal int Step = 4;
        internal int MinSamples = 14;
        internal TrackCluster Hit;
        internal bool PrevCleared;
        internal int SolidRejected;
        internal bool HasPrevProbe;
        internal int PrevLocalX = -9999;
        internal int PrevLocalY = -9999;

        internal unsafe void Read(IntPtr pData, int stride, int w, int h)
        {
            Hit = null;
            PrevCleared = false;
            SolidRejected = 0;
            if (pData == IntPtr.Zero || w < 12 || h < 12) return;
            byte* basePtr = (byte*)pData;
            Hit = FindClusterRawWithStats(basePtr, stride, w, h, 0, 0, Color, Step, MinSamples, Scratch, out int rejected);
            SolidRejected = rejected;
            if (Hit == null || !HasPrevProbe) return;
            int plx = PrevLocalX, ply = PrevLocalY;
            PrevCleared = plx >= 2 && ply >= 2 && plx < w - 2 && ply < h - 2 &&
                          !IsStillMatchingRaw(basePtr, stride, w, h, plx, ply, Color);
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
        step = Math.Max(1, step);
        minSamples = Math.Max(1, minSamples);

        Bitmap work = bmp;
        Bitmap owned = null;
        Rectangle lockRect = roi;
        try
        {
            if (bmp.PixelFormat != PixelFormat.Format32bppArgb)
            {
                owned = new Bitmap(roi.Width, roi.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(owned))
                    g.DrawImage(bmp, new Rectangle(0, 0, roi.Width, roi.Height), roi, GraphicsUnit.Pixel);
                work = owned;
                lockRect = new Rectangle(0, 0, roi.Width, roi.Height);
            }
            var bd = work.LockBits(lockRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                unsafe
                {
                    return FindClusterRaw((byte*)bd.Scan0, bd.Stride, lockRect.Width, lockRect.Height, roi.X, roi.Y, color, step, minSamples, scratch);
                }
            }
            finally { work.UnlockBits(bd); }
        }
        finally { owned?.Dispose(); }
    }

    static unsafe TrackCluster FindClusterRaw(
        byte* scan0, int stride, int width, int height, int offX, int offY,
        ColorTarget color, int step, int minSamples, ScanScratch scratch)
        => FindClusterRawWithStats(scan0, stride, width, height, offX, offY, color, step, minSamples, scratch, out _);

    static unsafe TrackCluster FindLargestComponent(
        byte[] mask, int[] queue, int gw, int gh, int offX, int offY, int step, int minSamples,
        byte* scan0, int stride, int width, int height, ColorTarget color, out int solidRejected)
    {
        // Fast BFS connected-component labeling so a stray button or banner doesn't pull the centroid off the target.
        // mask: 0 = no match, 1 = unvisited match, 2 = visited. Grid coords are packed (y << 16 | x) to avoid per-node division.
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
            if (mask[i] != 1) continue;
            int head = 0, tail = 0;
            int y0 = i / gw;
            int x0 = i - y0 * gw;
            queue[tail++] = (y0 << 16) | x0;
            mask[i] = 2;
            int area = 0;
            long sx = 0, sy = 0;
            int minX = gw, minY = gh, maxX = 0, maxY = 0;

            while (head < tail)
            {
                int packed = queue[head++];
                int x = packed & 0xFFFF;
                int y = (int)((uint)packed >> 16);
                int idx = y * gw + x;
                area++;
                sx += x;
                sy += y;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;

                if (x > 0 && mask[idx - 1] == 1) { mask[idx - 1] = 2; queue[tail++] = packed - 1; }
                if (x + 1 < gw && mask[idx + 1] == 1) { mask[idx + 1] = 2; queue[tail++] = packed + 1; }
                if (y > 0 && mask[idx - gw] == 1) { mask[idx - gw] = 2; queue[tail++] = packed - 0x10000; }
                if (y + 1 < gh && mask[idx + gw] == 1) { mask[idx + gw] = 2; queue[tail++] = packed + 0x10000; }
            }

            int bw = maxX - minX + 1, bh = maxY - minY + 1;
            if (area < minSamples || bw > maxCompactSide || bh > maxCompactSide) continue;
            // Reject razor-thin lines/borders (require moderate density inside bounding box).
            double fill = area / (double)Math.Max(1, bw * bh);
            if (fill < 0.35) continue;
            // Reject extreme aspect-ratio thin banners/progress bars unless target is very small.
            double aspect = bw >= bh ? bw / (double)Math.Max(1, bh) : bh / (double)Math.Max(1, bw);
            if (aspect > 3.2) continue;
            if (scan0 != null)
            {
                int bx0 = minX * step, by0 = minY * step;
                int bwPx = Math.Min(width - bx0, bw * step);
                int bhPx = Math.Min(height - by0, bh * step);
                if (bwPx < 1 || bhPx < 1) continue;
                var candBox = new Rectangle(bx0, by0, bwPx, bhPx);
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
        int outX = bMinX * step, outY = bMinY * step;
        int outW = Math.Min(width - outX, (bMaxX - bMinX + 1) * step);
        int outH = Math.Min(height - outY, (bMaxY - bMinY + 1) * step);
        var box = new Rectangle(offX + outX, offY + outY, Math.Max(1, outW), Math.Max(1, outH));
        return new TrackCluster(cx, cy, bestArea * step * step, box, bestFill, validCount);
    }

    static unsafe bool IsStillMatchingRaw(byte* scan0, int stride, int w, int h, int lx, int ly, ColorTarget color)
    {
        if (scan0 == null || w <= 0 || h <= 0 || lx < 0 || ly < 0 || lx >= w || ly >= h) return false;
        int x0 = Math.Max(0, lx - 1), x1 = Math.Min(w - 1, lx + 1);
        int y0 = Math.Max(0, ly - 1), y1 = Math.Min(h - 1, ly + 1);
        if (x1 < x0 || y1 < y0) return false;
        int hits = 0, total = 0;
        for (int y = y0; y <= y1; y++)
        {
            byte* p = scan0 + (long)y * stride;
            for (int x = x0; x <= x1; x++)
            {
                int o = x * 4;
                if (MatchesColor(p[o + 2], p[o + 1], p[o], color)) hits++;
                total++;
            }
        }
        if (total <= 0) return false;
        return total >= 9 ? hits >= 5 : hits == total;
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
        step = Math.Max(1, step);
        minSamples = Math.Max(1, minSamples);
        int gw = Math.Max(1, width / step);
        int gh = Math.Max(1, height / step);
        int total = gw * gh;
        scratch ??= new ScanScratch();
        scratch.Ensure(total);
        byte[] mask = scratch.Mask;

        for (int gy = 0; gy < gh; gy++)
        {
            byte* row = scan0 + (long)gy * step * stride;
            int mRow = gy * gw;
            for (int gx = 0; gx < gw; gx++)
            {
                int off = gx * step * 4;
                mask[mRow + gx] = MatchesColor(row[off + 2], row[off + 1], row[off], color) ? (byte)1 : (byte)0;
            }
        }
        return FindLargestComponent(mask, scratch.Queue, gw, gh, offX, offY, step, minSamples, scan0, stride, width, height, color, out solidRejected);
    }

    internal static bool IsSolidTargetForTests(Bitmap bmp, Rectangle box, double fill, ColorTarget color)
    {
        if (bmp == null || box.Width <= 0 || box.Height <= 0) return false;
        Bitmap work = bmp;
        Bitmap owned = null;
        try
        {
            if (bmp.PixelFormat != PixelFormat.Format32bppArgb)
            {
                owned = new Bitmap(bmp.Width, bmp.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(owned)) g.DrawImage(bmp, 0, 0, bmp.Width, bmp.Height);
                work = owned;
            }
            var bd = work.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                unsafe
                {
                    return IsSolidTargetRaw((byte*)bd.Scan0, bd.Stride, bmp.Width, bmp.Height, box.X + box.Width / 2, box.Y + box.Height / 2, box, fill, color);
                }
            }
            finally { work.UnlockBits(bd); }
        }
        catch { return false; }
        finally { owned?.Dispose(); }
    }

    static TrackCluster ReadGdiRegion(ScanState scan, Rectangle roi, out bool solidAtHit, out bool prevCleared, out int solidRejected)
    {
        solidAtHit = false;
        prevCleared = false;
        solidRejected = 0;
        Bitmap gdi = null;
        try
        {
            gdi = Actions.CaptureRegion(roi);
            if (gdi == null || gdi.Width < 12 || gdi.Height < 12) return null;
            var bd = gdi.LockBits(new Rectangle(0, 0, gdi.Width, gdi.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                unsafe { scan.Read((IntPtr)bd.Scan0, bd.Stride, gdi.Width, gdi.Height); }
            }
            finally { gdi.UnlockBits(bd); }
            prevCleared = scan.PrevCleared;
            solidRejected = scan.SolidRejected;
            TrackCluster h = scan.Hit;
            solidAtHit = h != null;
            return h;
        }
        catch { return null; }
        finally { gdi?.Dispose(); }
    }

    /// <summary>
    /// Runs the pixel-only click-and-reacquire tracking loop on the foreground window until duration elapses,
    /// the user presses Esc / moves the mouse, or the target vanishes for > 2.5 s.
    /// Zero DOM/JS/CDP access — pure screen pixels + OS SendInput clicks.
    /// </summary>
    internal static async Task<TrackResult> RunAsync(IntPtr fgHwnd, TrackRequest req, CancellationToken ct)
    {
        var vs = Actions.VirtualScreen;
        Rectangle primary;
        try { primary = Screen.PrimaryScreen?.Bounds ?? vs; } catch { primary = vs; }
        Rectangle monitor;
        try { monitor = fgHwnd != IntPtr.Zero ? Screen.FromHandle(fgHwnd).Bounds : primary; } catch { monitor = primary; }
        if (monitor.Width < 64 || monitor.Height < 64) monitor = primary;

        // Search only the foreground window on its own monitor (never a full virtual-screen GDI grab).
        Rectangle searchRoi;
        if (Actions.WindowRect(fgHwnd, out var wr) && wr.Right - wr.Left > 100 && wr.Bottom - wr.Top > 100)
        {
            // Fullscreen/borderless windows have no browser chrome; keep the top band searchable.
            bool coversMonitor = wr.Left <= monitor.Left && wr.Top <= monitor.Top &&
                                 wr.Right >= monitor.Right && wr.Bottom >= monitor.Bottom;
            int topSkip = coversMonitor ? 0 : Math.Min(90, (wr.Bottom - wr.Top) / 10); // skip window chrome/tabs slightly
            var win = new Rectangle(wr.Left, wr.Top + topSkip, wr.Right - wr.Left, Math.Max(40, wr.Bottom - wr.Top - topSkip));
            searchRoi = Rectangle.Intersect(Rectangle.Intersect(win, monitor), vs);
        }
        else
        {
            searchRoi = Rectangle.Intersect(monitor, vs);
        }
        if (searchRoi.Width < 32 || searchRoi.Height < 32)
        {
            Program.Log($"visual-track abort color={req.Color} empty-roi");
            return new TrackResult(0, 0, 0, "no searchable region");
        }

        // DXGI pool covers every attached monitor; TryInspectRegion falls back to tight GDI region capture
        // automatically for spanning rects or unsupported/disabled outputs.
        bool canUseDxgi = true;

        // First frame lock — avoid clicking browser chrome; require stable target detection.
        // Apache-2.0 BlinkDive Follow.swift rule: require 2 agreeing frames + disjoint rect after each click for 0 misses.
        var sw = Stopwatch.StartNew();
        long limitMs = req.DurationSeconds * 1000L;
        int clicks = 0, moves = 0, fastSingleFrame = 0, predictedClicks = 0;
        int diagSkip = 0, diagNoHit = 0, diagFeather = 0, diagInsidePrev = 0;
        int diagWait2f = 0, diagMultiCluster = 0, diagPrevLit = 0, diagFillLow = 0, diagRatioBad = 0, diagSolidBad = 0, diagGdi = 0;
        long maxGapMs = 0, maxGapAtMs = 0, lastSolidLogAt = -9999;
        int lastProbeX = -9999, lastProbeY = -9999;
        Rectangle lastClickBox = Rectangle.Empty;
        double lockedArea = 0;
        int candX = -9999, candY = -9999;
        bool haveCandidate = false;
        long lastClickAt = -9999;
        long lastSeenAt = sw.ElapsedMilliseconds;
        bool needMoveBeforeReclick = false;
        string reason = "time-up";
        Actions.POINT expectedPos = default;
        bool haveExpectedPos = false;
        var scan = new ScanState { Color = req.Color, Step = 4, MinSamples = 14 };
        Action<IntPtr, int, int, int> reader = scan.Read;
        TrackCluster cachedHit = null;
        bool haveCached = false;
        int lastObsX = -9999, lastObsY = -9999;
        long lastObsAt = -9999;
        double velX = 0, velY = 0;
        bool haveObs = false;

        // One-time DXGI warm-up seeds the first cluster and sets hasAcquiredOnce so a static desktop
        // can reuse the cached hit instead of falling back to a GDI region capture on every tick.
        bool warmupAllowed = ScreenConsent.IsAllowed &&
            (Actions.ForegroundWindowOverride != null ||
             (!PrivacyAppPolicy.IsForegroundSensitive(fgHwnd) && Actions.ForegroundWindow() == fgHwnd));
        if (canUseDxgi && warmupAllowed)
        {
            try
            {
                var (warm, _) = DxgiCapture.TryCapture(searchRoi, skipIfUnchanged: false);
                if (warm != null)
                {
                    try
                    {
                        var seed = FindCluster(warm, req.Color, null, scan.Step, scan.MinSamples, scan.Scratch);
                        if (seed != null)
                        {
                            cachedHit = seed;
                            haveCached = true;
                            lastSeenAt = sw.ElapsedMilliseconds;
                        }
                    }
                    finally { warm.Dispose(); }
                }
            }
            catch { }
        }

        // Avoid clicking Feather's own visual orb/pill (never the full-screen transparent Overlay bounds).
        static bool OnFeather(int sx, int sy) => AgentLoop.IsOnFeatherOrb(sx, sy);

        // Scoped 1 ms Windows timer resolution so Thread.Sleep(1) wakes in ~1 ms instead of ~15.6 ms.
        bool hiRes = timeBeginPeriod(1) == 0;
        Program.Log($"visual-track start color={req.Color} label='{req.RawLabel}' dur={req.DurationSeconds}s roi={searchRoi.Width}x{searchRoi.Height} monitor={monitor.Width}x{monitor.Height} dxgi={canUseDxgi}");
        Overlay.I?.SetLiveAction($"Tracking {req.Color}", req.DurationSeconds * 1000);

        try
        {
            while (sw.ElapsedMilliseconds < limitMs && !ct.IsCancellationRequested)
            {
                if (!ScreenConsent.IsAllowed)
                {
                    reason = "screen consent revoked";
                    break;
                }
                if (Actions.ForegroundWindow() != fgHwnd)
                {
                    reason = "window changed";
                    break;
                }
                if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(fgHwnd))
                {
                    reason = "privacy shield active";
                    break;
                }
                if (haveExpectedPos)
                {
                    var cur = Actions.Cursor();
                    if (Math.Abs(cur.X - expectedPos.X) > 48 || Math.Abs(cur.Y - expectedPos.Y) > 48)
                    {
                        reason = "user moved mouse";
                        break;
                    }
                }
                if ((GetAsyncKeyState(0x1B) & 0x8000) != 0)
                {
                    reason = "escape pressed";
                    break;
                }

                long now = sw.ElapsedMilliseconds;
                TrackCluster hit = null;
                bool solidAtHit = false;
                bool prevClearedFlag = false;
                bool fromCache = false;
                int frameSolidRej = 0;

                scan.Color = req.Color;
                scan.HasPrevProbe = clicks > 0;
                scan.PrevLocalX = lastProbeX - searchRoi.X;
                scan.PrevLocalY = lastProbeY - searchRoi.Y;

                if (canUseDxgi)
                {
                    bool gotFresh = false;
                    bool dxOk = DxgiCapture.TryInspectRegion(searchRoi, skipIfUnchanged: true, out gotFresh, reader);
                    if (dxOk && gotFresh)
                    {
                        hit = scan.Hit;
                        solidAtHit = hit != null;
                        prevClearedFlag = scan.PrevCleared;
                        frameSolidRej = scan.SolidRejected;
                        if (hit != null) { cachedHit = hit; haveCached = true; }
                        else { cachedHit = null; haveCached = false; }
                    }
                    else if (dxOk)
                    {
                        diagSkip++;
                        velX = 0; velY = 0;
                        // Healthy DXGI with no new compositor frame means the desktop pixels did not change:
                        // reuse the last cluster instead of paying for a GDI region capture every tick.
                        if (haveCached && cachedHit != null)
                        {
                            hit = cachedHit;
                            fromCache = true;
                            solidAtHit = true;
                            prevClearedFlag = false;
                            if (needMoveBeforeReclick && now - lastClickAt >= 150) needMoveBeforeReclick = false;
                        }
                        else
                        {
                            if (needMoveBeforeReclick && now - lastClickAt >= 150) needMoveBeforeReclick = false;
                            if (now - lastSeenAt > 2500)
                            {
                                reason = "target disappeared";
                                break;
                            }
                            Thread.Sleep(1);
                            continue;
                        }
                    }
                    else
                    {
                        diagGdi++;
                        hit = ReadGdiRegion(scan, searchRoi, out solidAtHit, out prevClearedFlag, out frameSolidRej);
                        if (hit != null) { cachedHit = hit; haveCached = true; }
                        else { cachedHit = null; haveCached = false; }
                    }
                }
                else
                {
                    diagGdi++;
                    hit = ReadGdiRegion(scan, searchRoi, out solidAtHit, out prevClearedFlag, out frameSolidRej);
                    if (hit != null) { cachedHit = hit; haveCached = true; }
                    else { cachedHit = null; haveCached = false; }
                }

                long after = sw.ElapsedMilliseconds;
                if (frameSolidRej > 0)
                {
                    diagSolidBad += frameSolidRej;
                    if (hit == null && after - lastSolidLogAt >= 500)
                    {
                        lastSolidLogAt = after;
                        Program.Log($"visual-track solid-reject count={frameSolidRej} at={after}ms");
                    }
                }

                if (hit == null)
                {
                    diagNoHit++;
                    haveCandidate = false;
                    if (after - lastSeenAt > 2500) { reason = "target disappeared"; break; }
                    Thread.Sleep(1);
                    continue;
                }
                lastSeenAt = after;

                int screenX = searchRoi.X + hit.X;
                int screenY = searchRoi.Y + hit.Y;
                if (OnFeather(screenX, screenY)) { diagFeather++; Thread.Sleep(1); continue; }

                // Bounded velocity estimate for crisp lead; cached (unchanged) frames carry zero motion.
                if (!fromCache)
                {
                    if (haveObs)
                    {
                        long dt = after - lastObsAt;
                        if (dt > 0 && dt <= 250)
                        {
                            double vx = (screenX - lastObsX) / (double)dt;
                            double vy = (screenY - lastObsY) / (double)dt;
                            if (Math.Abs(vx) > 0.02 || Math.Abs(vy) > 0.02)
                            {
                                velX = velX * 0.55 + vx * 0.45;
                                velY = velY * 0.55 + vy * 0.45;
                            }
                            else
                            {
                                velX *= 0.5;
                                velY *= 0.5;
                            }
                        }
                        else
                        {
                            velX = 0;
                            velY = 0;
                        }
                    }
                    lastObsX = screenX;
                    lastObsY = screenY;
                    lastObsAt = after;
                    haveObs = true;
                }

                int distMoved = Math.Abs(screenX - lastProbeX) + Math.Abs(screenY - lastProbeY);
                var screenBox = new Rectangle(searchRoi.X + hit.Box.X, searchRoi.Y + hit.Box.Y, hit.Box.Width, hit.Box.Height);
                bool disjointFromPrev = lastClickBox.IsEmpty || !screenBox.IntersectsWith(lastClickBox);
                bool insidePrev = !lastClickBox.IsEmpty && lastClickBox.Contains(screenX, screenY);

                if (needMoveBeforeReclick)
                {
                    if (insidePrev || (!disjointFromPrev && distMoved < 16))
                    {
                        diagInsidePrev++;
                        haveCandidate = false;
                        if (after - lastClickAt < 150)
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
                                candX = screenX;
                                candY = screenY;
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

                if (!solidAtHit)
                {
                    diagSolidBad++;
                    Thread.Sleep(1);
                    continue;
                }
                if (sw.ElapsedMilliseconds >= limitMs) break;

                // Conservative click lead: capped by 45% of the target box and 24 px so a fast target never overshoots.
                int clickX = screenX, clickY = screenY;
                if (!fromCache)
                {
                    double speed = Math.Sqrt(velX * velX + velY * velY);
                    if (speed > 0.04)
                    {
                        double ox = velX * 10.0, oy = velY * 10.0;
                        double maxLead = Math.Min(24.0, Math.Max(4.0, Math.Min(hit.Box.Width, hit.Box.Height) * 0.45));
                        double mag = Math.Sqrt(ox * ox + oy * oy);
                        if (mag > maxLead && mag > 0) { ox *= maxLead / mag; oy *= maxLead / mag; }
                        int px = Math.Clamp((int)Math.Round(screenX + ox), searchRoi.Left + 1, searchRoi.Right - 2);
                        int py = Math.Clamp((int)Math.Round(screenY + oy), searchRoi.Top + 1, searchRoi.Bottom - 2);
                        if ((px != screenX || py != screenY) && !OnFeather(px, py))
                        {
                            clickX = px;
                            clickY = py;
                            predictedClicks++;
                        }
                    }
                }

                // Re-verify every safety gate immediately before producing input.
                if (!ScreenConsent.IsAllowed) { reason = "screen consent revoked"; break; }
                if (Actions.ForegroundWindow() != fgHwnd) { reason = "window changed"; break; }
                if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(fgHwnd))
                {
                    reason = "privacy shield active";
                    break;
                }
                if (haveExpectedPos)
                {
                    var cur = Actions.Cursor();
                    if (Math.Abs(cur.X - expectedPos.X) > 48 || Math.Abs(cur.Y - expectedPos.Y) > 48)
                    {
                        reason = "user moved mouse";
                        break;
                    }
                }
                if ((GetAsyncKeyState(0x1B) & 0x8000) != 0) { reason = "escape pressed"; break; }

                long clickNow = sw.ElapsedMilliseconds;
                if (lastClickAt >= 0)
                {
                    long gap = clickNow - lastClickAt;
                    if (gap > maxGapMs) { maxGapMs = gap; maxGapAtMs = clickNow; }
                }
                try { Actions.ClickAt(clickX, clickY, false, 1, ct); }
                catch (OperationCanceledException) { reason = "canceled"; break; }
                catch (Exception ex) { reason = "input error"; Program.Log("visual-track click error: " + ex.Message); break; }

                clicks++;
                lockedArea = lockedArea <= 0 ? hit.AreaPx : (lockedArea * 0.75 + hit.AreaPx * 0.25);
                lastProbeX = screenX;
                lastProbeY = screenY;
                lastClickBox = screenBox;
                lastClickAt = sw.ElapsedMilliseconds;
                expectedPos = new Actions.POINT { X = clickX, Y = clickY };
                haveExpectedPos = true;
                needMoveBeforeReclick = true;
                await Task.Yield();
            }
        }
        finally
        {
            if (hiRes) timeEndPeriod(1);
            try { Overlay.I?.ClearLiveAction(); } catch { }
        }

        if (ct.IsCancellationRequested) reason = "canceled";
        Program.Log($"visual-track done color={req.Color} clicks={clicks} moves={moves} fast1f={fastSingleFrame} pred={predictedClicks} ms={sw.ElapsedMilliseconds} maxGap={maxGapMs}ms@{maxGapAtMs} skip={diagSkip} noHit={diagNoHit} gdi={diagGdi} inside={diagInsidePrev} wait2f={diagWait2f} c>1={diagMultiCluster} prevLit={diagPrevLit} fill={diagFillLow} ratio={diagRatioBad} solid={diagSolidBad} feather={diagFeather} reason={reason}");
        return new TrackResult(clicks, moves, (int)sw.ElapsedMilliseconds, reason);
    }
}
