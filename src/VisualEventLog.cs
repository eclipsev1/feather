namespace Lightning;

/// <summary>
/// Append-only 30-second rolling ring of change-gated visual delta events (ZERO extra cloud spend).
/// Emitted strictly on real screen motion transitions (&gt;= 2% changed cells, &gt;= 1.2s cooldown),
/// cleared immediately on Privacy Shield / sensitive window focus, and appended at the END of the
/// prompt tail so provider prefix caches (system + history + primary NOW frame) stay warm.
/// </summary>
internal sealed class VisualEventLog
{
    internal const long MaxAgeMs = 30_000;
    internal const long MinCooldownMs = 1_200;
    internal const double MinMotionFraction = 0.02;
    internal const int MaxEntries = 32;

    static readonly VisualEventLog SharedInstance = new();
    internal static VisualEventLog Shared => SharedInstance;

    readonly object gate = new();
    readonly List<(long TickMs, string Line)> ring = new(MaxEntries + 2);
    long lastTickMs = -MinCooldownMs;
    IntPtr lastHwnd;

    internal int Count { get { lock (gate) return ring.Count; } }

    /// <summary>Records a real motion delta (or optional caption). Skips silently when suppressed or within cooldown.</summary>
    internal bool Record(long nowTickMs, IntPtr hwnd, string app, string kind, string detail, double motionFraction, bool isSensitive = false)
    {
        if (isSensitive)
        {
            Clear();
            return false;
        }
        if (motionFraction < MinMotionFraction) return false;
        lock (gate)
        {
            if (hwnd != IntPtr.Zero && lastHwnd != IntPtr.Zero && lastHwnd != hwnd)
                ring.Clear();
            if (hwnd != IntPtr.Zero) lastHwnd = hwnd;

            if (nowTickMs - lastTickMs < MinCooldownMs) return false;
            lastTickMs = nowTickMs;

            string safeApp = ClipClean(PrivacyRedactor.RedactText(app ?? ""), 28);
            string safeKind = ClipClean(kind ?? "change", 18);
            string safeDetail = ClipClean(PrivacyRedactor.RedactText(detail ?? ""), 96);
            string pct = (motionFraction * 100.0).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
            string line = safeDetail.Length > 0
                ? $"{safeApp} | {safeKind} Δ{pct}% | {safeDetail}"
                : $"{safeApp} | {safeKind} Δ{pct}%";
            ring.Add((nowTickMs, line));
            PruneLocked(nowTickMs);
            return true;
        }
    }

    internal void Clear()
    {
        lock (gate)
        {
            ring.Clear();
            lastTickMs = -MinCooldownMs;
            lastHwnd = IntPtr.Zero;
        }
    }

    internal string FormatTail(long nowTickMs, bool isSensitive = false)
    {
        if (isSensitive)
        {
            Clear();
            return "";
        }
        lock (gate)
        {
            PruneLocked(nowTickMs);
            if (ring.Count == 0) return "";
            var sb = new System.Text.StringBuilder(ring.Count * 64 + 32);
            for (int i = 0; i < ring.Count; i++)
            {
                if (i > 0) sb.Append('\n');
                double ago = Math.Max(0.0, (nowTickMs - ring[i].TickMs) / 1000.0);
                sb.Append('-').Append(ago.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
                  .Append("s | ").Append(ring[i].Line);
            }
            return sb.ToString();
        }
    }

    void PruneLocked(long nowTickMs)
    {
        long cutoff = nowTickMs - MaxAgeMs;
        int write = 0;
        for (int i = 0; i < ring.Count; i++)
        {
            if (ring[i].TickMs < cutoff) continue;
            if (write != i) ring[write] = ring[i];
            write++;
        }
        if (write < ring.Count) ring.RemoveRange(write, ring.Count - write);
        if (ring.Count > MaxEntries) ring.RemoveRange(0, ring.Count - MaxEntries);
    }

    static string ClipClean(string s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        string clean = s.Replace('\r', ' ').Replace('\n', ' ').Replace('|', '/').Trim();
        return clean.Length <= max ? clean : clean[..(max - 1)] + "…";
    }
}
