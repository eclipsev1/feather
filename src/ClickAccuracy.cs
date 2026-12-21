using System.Drawing;

namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's ClickAccuracy.
/// Dual-ROI (wide 160x160 + tight 48x48) pixel-change detector so tiny checkboxes/toggles
/// aren't misread as missed clicks, plus thread-safe per-model click accuracy stats.
/// </summary>
internal static class ClickAccuracy
{
    internal sealed record Sample(string Model, bool? OnControl, bool Snapped, bool ChangedNothing, bool Failed);

    static readonly object Gate = new();
    static readonly List<Sample> Samples = new();
    const int MaxSamples = 1000;

    internal static void Record(string model, bool? onControl, bool snapped, bool changedNothing, bool failed)
    {
        lock (Gate)
        {
            Samples.Add(new Sample(model ?? "", onControl, snapped, changedNothing, failed));
            if (Samples.Count > MaxSamples) Samples.RemoveAt(0);
        }
    }

    internal static string SummaryLine()
    {
        List<Sample> snap;
        lock (Gate) snap = Samples.ToList();
        if (snap.Count == 0) return "no clicks recorded yet";
        return string.Join(" | ", snap.GroupBy(s => s.Model).Select(g =>
        {
            int total = g.Count();
            int snapped = g.Count(x => x.Snapped);
            int unchanged = g.Count(x => x.ChangedNothing);
            int failed = g.Count(x => x.Failed);
            return $"{(g.Key.Length > 0 ? g.Key : "local")}: {total} clicks (snap={snapped} noop={unchanged} fail={failed})";
        }));
    }

    /// <summary>True only when BOTH wide (160x160) and tight (48x48) ROIs around (screenX, screenY) look identical.</summary>
    internal static bool LeftPixelsUnchanged(Bitmap before, Bitmap after, int screenX, int screenY)
    {
        if (before == null || after == null || before.Width != after.Width || before.Height != after.Height)
            return false;
        var vs = Actions.VirtualScreen;
        int lx = screenX - vs.Left, ly = screenY - vs.Top;
        double wide = RegionMeanAbsDiff(before, after, lx, ly, 80);
        if (wide >= 0.008) return false;
        double tight = RegionMeanAbsDiff(before, after, lx, ly, 24);
        return tight < 0.012;
    }

    static double RegionMeanAbsDiff(Bitmap a, Bitmap b, int cx, int cy, int half)
    {
        var r = Rectangle.Intersect(new Rectangle(cx - half, cy - half, half * 2, half * 2), new Rectangle(0, 0, a.Width, a.Height));
        if (r.Width < 8 || r.Height < 8) return 1.0;
        int step = Math.Max(1, r.Width / 24);
        long sum = 0;
        int n = 0;
        for (int y = r.Top; y < r.Bottom; y += step)
        {
            for (int x = r.Left; x < r.Right; x += step)
            {
                var p1 = a.GetPixel(x, y);
                var p2 = b.GetPixel(x, y);
                sum += Math.Abs(p1.R - p2.R) + Math.Abs(p1.G - p2.G) + Math.Abs(p1.B - p2.B);
                n += 3;
            }
        }
        return n > 0 ? sum / (255.0 * n) : 0.0;
    }
}
