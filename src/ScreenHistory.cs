using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Rolling keyframe + motion ring for temporal screen awareness ("what just happened?", "why did that close?").
/// Stores distinct visual transitions only (duplicate frames refresh the current keyframe's liveness instead
/// of adding another tile), tracks changed-cell motion metadata per transition, and stitches up to six
/// keyframes into one labeled 1280px contact sheet on demand. All work stays in RAM (&lt;1 MB, $0 GPU).
/// </summary>
internal static class ScreenHistory
{
    sealed class Keyframe
    {
        internal long AtTick;        // when this image first appeared on screen
        internal long LastSeenTick;  // last time the screen still matched this image
        internal byte[] Jpeg;
        internal byte[] Sig64;
        internal double Motion;      // changed-cell fraction vs the previous keyframe (0 for the first)
        internal int ChangedCells;
        internal Rectangle ChangedNorm; // 0..1000 normalized bounding box of the changed cells
    }

    const int MaxFrames = 18;
    const long MaxTotalBytes = 1_500_000;
    const long MaxAgeMs = 12_000;
    const long MinIntervalMs = 350;
    const long FastMinIntervalMs = 150;
    const double FastMotionThreshold = 0.02;
    const double VisibleMotionThreshold = 0.005;
    const int MotionCellDelta = 12;
    const int ThumbW = 64, ThumbH = 36;
    const int TileW = 480, TileH = 270;
    const int CompactMaxWidth = 768;
    const int CompactMaxStoredWidth = 1024;
    const int CompactMaxBytes = 120 * 1024;
    const long CompactQuality = 66;
    static readonly object Gate = new();
    static readonly List<Keyframe> Ring = new();
    static IntPtr lastForegroundHwnd;
    static long lastPushTick;
    static long lastTransitionTick;
    static double lastMotion;
    static long recordSeq;
    static long publishedSeq;

    internal static bool IsReadyToRecord
    {
        get
        {
            lock (Gate)
            {
                long min = lastMotion >= FastMotionThreshold ? FastMinIntervalMs : MinIntervalMs;
                return Environment.TickCount64 - lastPushTick >= min;
            }
        }
    }

    internal static double LastMotionScore { get { lock (Gate) return lastMotion; } }
    internal static long LastTransitionTick { get { lock (Gate) return lastTransitionTick; } }
    internal static int Count { get { lock (Gate) return Ring.Count; } }

    static readonly Regex WantsHistoryRx = new(
        @"\b(?:what\s+just\s+happened|what\s+(?:just\s+)?changed|why\s+did\s+(?:that|it|this)|what\s+flashed|show\s+what\s+happened|a\s+second\s+ago|just\s+now|what\s+was\s+that)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool WantsHistory(string question) => WantsHistoryRx.IsMatch(question ?? "");

    static void PruneRingLocked(long now)
    {
        int write = 0;
        for (int i = 0; i < Ring.Count; i++)
        {
            var k = Ring[i];
            if (now - Math.Max(k.AtTick, k.LastSeenTick) > MaxAgeMs) continue;
            if (write != i) Ring[write] = k;
            write++;
        }
        if (write < Ring.Count) Ring.RemoveRange(write, Ring.Count - write);
    }

    static long RingBytesLocked()
    {
        long total = 0;
        for (int i = 0; i < Ring.Count; i++) total += Ring[i]?.Jpeg?.Length ?? 0;
        return total;
    }

    static void ClearRingLocked()
    {
        Ring.Clear();
        lastForegroundHwnd = IntPtr.Zero;
        lastMotion = 0;
        lastTransitionTick = 0;
        lastPushTick = 0;
        recordSeq++;
        publishedSeq = recordSeq;
    }

    static int CountChangedCells(byte[] a, byte[] b, out Rectangle changedNorm)
    {
        changedNorm = Rectangle.Empty;
        if (a == null || b == null || a.Length != b.Length) return 0;
        bool grid = a.Length == ThumbW * ThumbH;
        int minX = ThumbW, minY = ThumbH, maxX = -1, maxY = -1;
        int changed = 0;
        if (grid)
        {
            for (int y = 0; y < ThumbH; y++)
            {
                int row = y * ThumbW;
                for (int x = 0; x < ThumbW; x++)
                {
                    int idx = row + x;
                    int d = a[idx] - b[idx];
                    if (d < 0) d = -d;
                    if (d <= MotionCellDelta) continue;
                    changed++;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        else
        {
            for (int i = 0; i < a.Length; i++)
            {
                int d = a[i] - b[i];
                if (d < 0) d = -d;
                if (d <= MotionCellDelta) continue;
                changed++;
            }
        }
        if (changed > 0 && maxX >= minX && maxY >= minY)
        {
            int x0 = (int)Math.Floor(minX * 1000.0 / ThumbW);
            int y0 = (int)Math.Floor(minY * 1000.0 / ThumbH);
            int x1 = (int)Math.Ceiling((maxX + 1) * 1000.0 / ThumbW);
            int y1 = (int)Math.Ceiling((maxY + 1) * 1000.0 / ThumbH);
            changedNorm = new Rectangle(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
        }
        return changed;
    }

    /// <summary>
    /// Records a screen frame. Identical frames never create duplicate tiles: they only refresh the current
    /// keyframe's last-seen time (so age/liveness stay accurate without re-encoding JPEG). A new keyframe is
    /// stored only for a genuinely different, non-sensitive picture.
    /// </summary>
    internal static void Record(Bitmap shot, byte[] sig64, byte[] preEncodedJpeg = null)
    {
        if (!ScreenConsent.IsAllowed)
        {
            lock (Gate) ClearRingLocked();
            return;
        }
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
        {
            // Do not let pre-shield keyframes resurface as "recent" after the user leaves a sensitive window.
            lock (Gate) ClearRingLocked();
            return;
        }
        if (shot == null || sig64 == null || sig64.Length == 0) return;

        long now = Environment.TickCount64;
        int changedCells;
        double motion;
        Rectangle changedNorm;
        long seq;
        lock (Gate)
        {
            long minInterval = lastMotion >= FastMotionThreshold ? FastMinIntervalMs : MinIntervalMs;
            if (now - lastPushTick < minInterval) return;
            seq = ++recordSeq;
            lastPushTick = now;
            if (Ring.Count > 0 && ClickPrewarm.IsVisuallySame(Ring[^1].Sig64, sig64))
            {
                Ring[^1].LastSeenTick = now;
                lastMotion = 0;
                publishedSeq = Math.Max(publishedSeq, seq);
                return;
            }
        }

        byte[] jpeg;
        try
        {
            jpeg = PrepareStoredJpeg(shot, preEncodedJpeg);
        }
        catch { return; }
        if (jpeg == null || jpeg.Length == 0) return;

        lock (Gate)
        {
            // Close the encode->publish privacy race atomically before mutating the ring.
            IntPtr fgNow = Actions.ForegroundWindowOverride == null ? Actions.ForegroundWindow() : IntPtr.Zero;
            if (!ScreenConsent.IsAllowed ||
                (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(fgNow)))
            {
                ClearRingLocked();
                return;
            }
            // Never blend motion frames across distinct windows (prevents cross-window strip leakage).
            if (Actions.ForegroundWindowOverride == null && fgNow != IntPtr.Zero &&
                lastForegroundHwnd != IntPtr.Zero && lastForegroundHwnd != fgNow)
            {
                ClearRingLocked();
            }
            if (Actions.ForegroundWindowOverride == null && fgNow != IntPtr.Zero)
                lastForegroundHwnd = fgNow;
            long publishNow = Environment.TickCount64;
            // A slow JPEG encode must never publish an older frame after a newer one already landed.
            if (seq < publishedSeq) return;
            // Diff against the keyframe that is actually newest now: another Record may have
            // published while this JPEG was encoding, so a pre-encode diff can point at a stale frame.
            changedCells = 0;
            motion = 0;
            changedNorm = Rectangle.Empty;
            if (Ring.Count > 0)
            {
                byte[] lastSig = Ring[^1].Sig64;
                changedCells = CountChangedCells(lastSig, sig64, out changedNorm);
                motion = changedCells / (double)Math.Max(1, sig64.Length);
                if (lastSig != null && lastSig.Length == sig64.Length && sig64.Length > 0 &&
                    changedCells / (double)sig64.Length <= 0.005)
                {
                    Ring[^1].LastSeenTick = publishNow;
                    lastMotion = 0;
                    publishedSeq = Math.Max(publishedSeq, seq);
                    return;
                }
            }
            publishedSeq = seq;
            PruneRingLocked(publishNow);
            Ring.Add(new Keyframe
            {
                AtTick = publishNow,
                LastSeenTick = publishNow,
                Jpeg = jpeg,
                Sig64 = (byte[])sig64.Clone(),
                Motion = motion,
                ChangedCells = changedCells,
                ChangedNorm = changedNorm,
            });
            lastTransitionTick = publishNow;
            lastMotion = motion;
            while (Ring.Count > MaxFrames) Ring.RemoveAt(0);
            while (Ring.Count > 1 && RingBytesLocked() > MaxTotalBytes) Ring.RemoveAt(0);
        }
    }

    /// <summary>
    /// Stitches the newest distinct transitions into a labeled contact sheet (up to 3 columns x 2 rows).
    /// Returns null when fewer than two distinct transitions exist, consent is missing, or the foreground is
    /// privacy-sensitive. Tiles carry their relative time and changed-cell percentage.
    /// </summary>
    internal static string DescribeNormalizedRegion(Rectangle changedNorm)
    {
        if (changedNorm.IsEmpty || changedNorm.Width <= 0 || changedNorm.Height <= 0) return "";
        int cx = changedNorm.X + changedNorm.Width / 2;
        int cy = changedNorm.Y + changedNorm.Height / 2;
        string v = cy < 333 ? "top" : cy > 666 ? "bottom" : "mid";
        string h = cx < 333 ? "left" : cx > 666 ? "right" : "center";
        return v == "mid" && h == "center" ? "center" : $"{v}-{h}";
    }

    internal static Rectangle LastChangedNorm { get { lock (Gate) return Ring.Count > 0 ? Ring[^1].ChangedNorm : Rectangle.Empty; } }

    internal static byte[] BuildFilmstripJpeg(int maxTiles = 6) => BuildFilmstripJpeg(maxTiles, out _);

    internal static byte[] BuildFilmstripJpeg(int maxTiles, out int tileCount)
    {
        tileCount = 0;
        if (!ScreenConsent.IsAllowed)
        {
            lock (Gate) ClearRingLocked();
            return null;
        }
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
        {
            lock (Gate) ClearRingLocked();
            return null;
        }
        if (maxTiles < 1) maxTiles = 1;
        List<Keyframe> snap;
        long now = Environment.TickCount64;
        lock (Gate)
        {
            PruneRingLocked(now);
            if (Ring.Count < 2) return null;
            int take = Math.Min(maxTiles, Ring.Count);
            snap = Ring.GetRange(Ring.Count - take, take);
        }

        int cols = snap.Count <= 2 ? snap.Count : 3;
        int rows = (int)Math.Ceiling(snap.Count / (double)cols);
        using var canvas = new Bitmap(cols * TileW, rows * TileH, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(Color.FromArgb(12, 14, 18));
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var font = new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var plate = new SolidBrush(Color.FromArgb(212, 0, 0, 0));
            using var text = new SolidBrush(Color.FromArgb(246, 248, 251));
            using var format = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap,
                Trimming = StringTrimming.EllipsisCharacter,
            };
            using var changePen = new Pen(Color.FromArgb(220, 56, 189, 248), 2f);
            for (int i = 0; i < snap.Count; i++)
            {
                int r = i / cols, c = i % cols;
                int x = c * TileW, y = r * TileH;
                try
                {
                    using var ms = new MemoryStream(snap[i].Jpeg, writable: false);
                    using var tile = new Bitmap(ms);
                    g.DrawImage(tile, x, y, TileW, TileH);
                }
                catch
                {
                    g.FillRectangle(plate, x, y, TileW, TileH);
                }

                // Highlight the exact changed region (0..1000 norm) so low-detail filmstrips pinpoint tiny toasts/buttons.
                if (snap[i].Motion >= VisibleMotionThreshold && snap[i].ChangedNorm.Width > 0 && snap[i].ChangedNorm.Height > 0)
                {
                    var cn = snap[i].ChangedNorm;
                    int rx = x + Math.Clamp(cn.X * TileW / 1000, 0, TileW - 2);
                    int ry = y + Math.Clamp(cn.Y * TileH / 1000, 0, TileH - 2);
                    int rw = Math.Clamp(cn.Width * TileW / 1000, 6, TileW - (rx - x));
                    int rh = Math.Clamp(cn.Height * TileH / 1000, 6, TileH - (ry - y));
                    g.DrawRectangle(changePen, rx, ry, rw, rh);
                }

                double ago = Math.Max(0, (now - snap[i].AtTick) / 1000.0);
                string label = ago < 0.05
                    ? "now"
                    : "-" + ago.ToString("0.0", CultureInfo.InvariantCulture) + "s";
                if (snap[i].Motion >= VisibleMotionThreshold)
                    label += "  \u0394" + (snap[i].Motion * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

                var size = g.MeasureString(label, font, 512, format);
                int plateW = Math.Min(TileW - 12, (int)Math.Ceiling(size.Width) + 12);
                int plateH = Math.Min(TileH - 12, (int)Math.Ceiling(size.Height) + 6);
                var plateRect = new Rectangle(x + 6, y + 6, Math.Max(24, plateW), Math.Max(18, plateH));
                g.FillRectangle(plate, plateRect);
                g.DrawString(label, font, text,
                    new RectangleF(plateRect.X + 6, plateRect.Y + 1, Math.Max(1, plateRect.Width - 8), plateRect.Height - 2), format);
            }
        }
        byte[] result = LiveContext.EncodeJpeg(canvas, 1280, 70, fast: true);
        // Close the encode->return privacy race (Alt-Tab to a sensitive window during JPEG encode).
        if (!ScreenConsent.IsAllowed ||
            (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow())))
        {
            lock (Gate) ClearRingLocked();
            return null;
        }
        tileCount = snap.Count;
        return result;
    }

    /// <summary>
    /// Returns the normalized [0..1000] bounding box, changed-cell fraction and age of the most recent
    /// visual transition within <paramref name="maxAgeMs"/>. Lets callers ground "what changed?" to a
    /// screen region from the existing temporal ring with zero new capture or model calls.
    /// </summary>
    internal static bool TryGetRecentChangeRegion(long maxAgeMs, out Rectangle normBounds, out double motion, out long ageMs)
    {
        normBounds = Rectangle.Empty;
        motion = 0;
        ageMs = 0;
        if (!ScreenConsent.IsAllowed)
        {
            lock (Gate) ClearRingLocked();
            return false;
        }
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
        {
            lock (Gate) ClearRingLocked();
            return false;
        }
        if (maxAgeMs <= 0) maxAgeMs = MaxAgeMs;
        long now = Environment.TickCount64;
        lock (Gate)
        {
            PruneRingLocked(now);
            for (int i = Ring.Count - 1; i >= 0; i--)
            {
                var k = Ring[i];
                if (k.ChangedCells <= 0 || k.ChangedNorm.Width <= 0 || k.ChangedNorm.Height <= 0) continue;
                long age = now - k.AtTick;
                if (age < 0 || age > maxAgeMs) continue;
                normBounds = k.ChangedNorm;
                motion = k.Motion;
                ageMs = age;
                return true;
            }
        }
        return false;
    }

    /// <summary>Compact prompt-ready description of the latest changed screen region, or empty when unknown.</summary>
    internal static string FormatRecentChange(long maxAgeMs = 8000) => FormatRecentChange(maxAgeMs, out _);

    /// <summary>
    /// Single-snapshot variant: the returned text and <paramref name="normBounds"/> always describe the same
    /// keyframe, so callers cannot pair a region line with labels from a different transition.
    /// </summary>
    internal static string FormatRecentChange(long maxAgeMs, out Rectangle normBounds)
    {
        normBounds = Rectangle.Empty;
        if (!TryGetRecentChangeRegion(maxAgeMs, out var r, out double motion, out long age)) return "";
        normBounds = r;
        return $"recent change region [{r.X},{r.Y},{r.Width}x{r.Height}] (0..1000) motion={(motion * 100).ToString("0.#", CultureInfo.InvariantCulture)}% age={(age / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)}s";
    }

    static bool TryGetJpegSize(byte[] jpeg, out int width, out int height)
    {
        width = height = 0;
        if (jpeg == null || jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return false;
        int i = 2;
        while (i + 4 <= jpeg.Length)
        {
            if (jpeg[i] != 0xFF) { i++; continue; }
            byte marker = jpeg[i + 1];
            if (marker == 0xFF) { i++; continue; }
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { i += 2; continue; }
            if (marker == 0xD9 || marker == 0xDA) return false;
            int len = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (len < 2 || i + 2 + len > jpeg.Length) return false;
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (len < 7 || i + 9 > jpeg.Length) return false;
                height = (jpeg[i + 5] << 8) | jpeg[i + 6];
                width = (jpeg[i + 7] << 8) | jpeg[i + 8];
                return width > 0 && height > 0;
            }
            i += 2 + len;
        }
        return false;
    }

    static byte[] PrepareStoredJpeg(Bitmap shot, byte[] preEncodedJpeg)
    {
        if (preEncodedJpeg == null || preEncodedJpeg.Length == 0)
            return LiveContext.EncodeJpeg(shot, 640, 62, fast: true);
        bool dimsOk = TryGetJpegSize(preEncodedJpeg, out int jw, out _) ? jw <= CompactMaxStoredWidth : shot.Width <= CompactMaxStoredWidth;
        if (preEncodedJpeg.Length <= CompactMaxBytes && dimsOk)
            return preEncodedJpeg;
        // Keep the 12-slot ring compact: cap stored width/bytes on enqueue while staying wider than the 420px tiles.
        byte[] compact = LiveContext.EncodeJpeg(shot, CompactMaxWidth, CompactQuality, fast: true);
        if (compact == null || compact.Length == 0) return preEncodedJpeg;
        if (compact.Length > CompactMaxBytes)
        {
            byte[] smaller = LiveContext.EncodeJpeg(shot, 640, 52, fast: true);
            if (smaller != null && smaller.Length > 0 && smaller.Length < compact.Length) compact = smaller;
        }
        return compact;
    }

    internal static string FormatCompactStatus()
    {
        if (!ScreenConsent.IsAllowed)
        {
            lock (Gate) ClearRingLocked();
            return "";
        }
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
        {
            lock (Gate) ClearRingLocked();
            return "";
        }
        long now = Environment.TickCount64;
        long ageMs;
        double motion;
        int count;
        lock (Gate)
        {
            PruneRingLocked(now);
            if (Ring.Count == 0) return "";
            ageMs = Math.Max(0, now - lastTransitionTick);
            motion = lastMotion;
            count = Ring.Count;
        }
        double age = ageMs / 1000.0;
        string ageText = age.ToString("0.0", CultureInfo.InvariantCulture);
        if (motion >= FastMotionThreshold)
            return $"Screen motion: {(motion * 100).ToString("0.#", CultureInfo.InvariantCulture)}% changed {ageText}s ago ({count} keyframes)";
        if (motion > 0)
            return $"Screen motion: small change {(motion * 100).ToString("0.#", CultureInfo.InvariantCulture)}% {ageText}s ago ({count} keyframes)";
        return $"Screen motion: steady {ageText}s ago ({count} keyframes)";
    }
}
