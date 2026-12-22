using System.Drawing;
using System.Drawing.Imaging;

namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's ScreenHistoryPolicy.
/// Keeps a rolling 10-second ring of up to 10 compact 640px JPEGs (&lt;0.6 MB RAM, $0 GPU).
/// On demand ("what just happened?", "why did that close?"), stitches up to 6 frames into one
/// labeled 1280px 2x3 contact-sheet JPEG for instant temporal awareness.
/// </summary>
internal static class ScreenHistory
{
    sealed record Keyframe(long AtTick, byte[] Jpeg, byte[] Sig64);

    const int MaxFrames = 10;
    const long MaxAgeMs = 10_000;
    const long MinIntervalMs = 1_000;
    static readonly object Gate = new();
    static readonly List<Keyframe> Ring = new();
    static long lastPushTick;

    internal static bool IsReadyToRecord { get { lock (Gate) return Environment.TickCount64 - lastPushTick >= MinIntervalMs; } }

    internal static void Record(Bitmap shot, byte[] sig64)
    {
        if (shot == null || sig64 == null) return;
        long now = Environment.TickCount64;
        lock (Gate)
        {
            if (now - lastPushTick < MinIntervalMs) return;
            if (Ring.Count > 0 && ClickPrewarm.IsVisuallySame(Ring[^1].Sig64, sig64) && now - lastPushTick < 3500)
                return;
            lastPushTick = now;
        }
        byte[] jpeg;
        try { jpeg = LiveContext.EncodeJpeg(shot, 640, 62, fast: true); }
        catch { return; }
        lock (Gate)
        {
            Ring.Add(new Keyframe(now, jpeg, sig64));
            Ring.RemoveAll(k => now - k.AtTick > MaxAgeMs);
            while (Ring.Count > MaxFrames) Ring.RemoveAt(0);
        }
    }

    internal static bool WantsHistory(string question) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            question ?? "",
            @"\b(?:what\s+just\s+happened|why\s+did\s+that|what\s+flashed|what\s+changed|show\s+what\s+happened|a\s+second\s+ago|just\s+now)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static byte[] BuildFilmstripJpeg(int maxTiles = 6)
    {
        List<Keyframe> snap;
        long now = Environment.TickCount64;
        lock (Gate)
        {
            Ring.RemoveAll(k => now - k.AtTick > MaxAgeMs);
            if (Ring.Count < 2) return null;
            int take = Math.Min(maxTiles, Ring.Count);
            snap = Ring.Skip(Ring.Count - take).ToList();
        }
        int cols = snap.Count <= 2 ? snap.Count : 3;
        int rows = (int)Math.Ceiling(snap.Count / (double)cols);
        const int tw = 420, th = 236;
        using var canvas = new Bitmap(cols * tw, rows * th, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(Color.Black);
            using var font = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel);
            for (int i = 0; i < snap.Count; i++)
            {
                int r = i / cols, c = i % cols;
                using var ms = new MemoryStream(snap[i].Jpeg);
                using var tile = new Bitmap(ms);
                g.DrawImage(tile, c * tw, r * th, tw, th);
                double ago = Math.Max(0, (now - snap[i].AtTick) / 1000.0);
                string lbl = $"-{ago:0.0}s";
                g.FillRectangle(Brushes.Black, c * tw + 6, r * th + 6, 54, 22);
                g.DrawString(lbl, font, Brushes.White, c * tw + 10, r * th + 8);
            }
        }
        return LiveContext.EncodeJpeg(canvas, 1280, 68, fast: true);
    }

    internal static int Count { get { lock (Gate) return Ring.Count; } }

    internal static string FormatCompactStatus()
    {
        long now = Environment.TickCount64;
        lock (Gate)
        {
            Ring.RemoveAll(k => now - k.AtTick > MaxAgeMs);
            if (Ring.Count < 2) return "";
            double age = Math.Max(0, (now - Ring[^1].AtTick) / 1000.0);
            bool moved = !ClickPrewarm.IsVisuallySame(Ring[^2].Sig64, Ring[^1].Sig64);
            return $"Screen motion: {(moved ? "changed" : "steady")} {age:0.0}s ago ({Ring.Count} frames)";
        }
    }
}
