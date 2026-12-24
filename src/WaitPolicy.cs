// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Brain/WaitPolicy.cs).
namespace Lightning;

/// <summary>
/// Safe bounded clamps for wait sleeps and expect/wait_for condition polling.
/// Default (unspecified) waits adapt to the most recent visual motion signal instead of sleeping a fixed 500 ms:
/// active motion gets a short settle pause, an already-settled screen returns almost immediately.
/// </summary>
internal static class WaitPolicy
{
    internal const int MinWaitMs = 50;
    internal const int DefaultWaitMs = 500;
    internal const int MaxWaitMs = 2000;
    internal const int DefaultWaitForTimeoutMs = 3000;
    internal const int DefaultExpectTimeoutMs = 2500;
    internal const int MinTimeoutMs = 200;
    internal const int MaxTimeoutMs = 15000;
    internal const int PollIntervalMs = 200;

    const double MotionEpsilon = 0.0015;
    const double ActiveDelta = 0.01;
    const double StrongDelta = 0.02;
    const double ModerateDelta = 0.002;
    static readonly object Gate = new();
    static bool hasSignal;
    static double ewmaDelta;
    static long lastMotionTick;
    static int stableStreak;

    // Three consecutive quiet frames means the surface really settled (not a single capture duplicate),
    // while keeping active waits/polls responsive during real loading animations.
    static bool SettledLocked => stableStreak >= 3;

    /// <summary>Feed a visual frame delta (0..1) so subsequent default waits and poll hints reflect current motion.</summary>
    internal static void NoteVisualDelta(double delta)
    {
        if (double.IsNaN(delta) || double.IsInfinity(delta)) return;
        if (delta < 0) delta = 0;
        if (delta > 1.0) delta = 1.0;
        long now = Environment.TickCount64;
        lock (Gate)
        {
            hasSignal = true;
            ewmaDelta = ewmaDelta * 0.7 + delta * 0.3;
            if (delta >= MotionEpsilon)
            {
                lastMotionTick = now;
                stableStreak = 0;
            }
            else if (stableStreak < 1000)
            {
                stableStreak++;
            }
        }
    }

    /// <summary>Clear motion history (e.g. when the watched surface changes or a session resets).</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            hasSignal = false;
            ewmaDelta = 0;
            lastMotionTick = 0;
            stableStreak = 0;
        }
    }

    /// <summary>Adaptive default poll cadence: fast while changing, slower when quiet, capped at PollIntervalMs.</summary>
    internal static int AdaptivePollMs
    {
        get
        {
            lock (Gate)
            {
                if (!hasSignal) return PollIntervalMs;
                long idle = Environment.TickCount64 - lastMotionTick;
                if (SettledLocked) return idle < 900 ? 140 : PollIntervalMs;
                // A stale motion signal must not keep the poller at full speed after the screen has settled.
                if (idle < 650)
                {
                    if (ewmaDelta >= StrongDelta) return 30;
                    if (ewmaDelta >= ActiveDelta) return 40;
                    if (ewmaDelta >= ModerateDelta) return 60;
                }
                if (idle < 250) return 90;
                if (idle < 900) return 140;
                return PollIntervalMs;
            }
        }
    }

    /// <summary>Adaptive poll cadence clamped to a caller's [minMs, maxMs] window (e.g. post-action settle probes).</summary>
    internal static int AdaptivePollMsClamped(int minMs, int maxMs)
    {
        if (maxMs < minMs) (minMs, maxMs) = (maxMs, minMs);
        minMs = Math.Max(1, minMs);
        maxMs = Math.Max(minMs, maxMs);
        return Math.Clamp(AdaptivePollMs, minMs, maxMs);
    }

    internal static int ClampedWaitMs(int? requestedMs)
    {
        if (requestedMs.HasValue)
            return Math.Clamp(requestedMs.Value, MinWaitMs, MaxWaitMs);
        lock (Gate)
        {
            if (!hasSignal) return DefaultWaitMs;
            long idle = Environment.TickCount64 - lastMotionTick;
            if (SettledLocked) return MinWaitMs;
            int wait;
            // Values >= 400 keep the caller's early-exit settle loop active while pixels are moving;
            // a settled screen returns immediately instead of sleeping a fixed 500 ms. The motion EWMA
            // only decays when new frames arrive, so gate it on freshness instead of trusting a stale value.
            if (idle < 650 && ewmaDelta >= StrongDelta) wait = 600;
            else if (idle < 650 && ewmaDelta >= ActiveDelta) wait = 540;
            else if (idle < 700 && ewmaDelta >= ModerateDelta) wait = 400;
            else if (idle < 250) wait = 220;
            else if (idle < 700) wait = 110;
            else wait = MinWaitMs;
            return Math.Clamp(wait, MinWaitMs, MaxWaitMs);
        }
    }

    /// <summary>Pure adaptive wait hint for callers that already have a visual delta and settle flag.</summary>
    internal static int ClampedWaitMs(int? requestedMs, double visualDelta, bool settled)
    {
        if (requestedMs.HasValue)
            return Math.Clamp(requestedMs.Value, MinWaitMs, MaxWaitMs);
        return SuggestWaitMs(visualDelta, settled);
    }

    internal static int SuggestWaitMs(double visualDelta, bool settled)
    {
        if (double.IsNaN(visualDelta) || visualDelta < 0) visualDelta = 0;
        if (settled || visualDelta < 0.0008) return MinWaitMs;
        if (visualDelta >= 0.02) return 200;
        if (visualDelta >= 0.004) return 120;
        return 80;
    }

    internal static int ClampedTimeout(int? requestedMs, int defaultMs)
    {
        if (requestedMs.HasValue)
            return Math.Clamp(requestedMs.Value, MinTimeoutMs, MaxTimeoutMs);
        int effective = defaultMs;
        lock (Gate)
        {
            if (hasSignal)
            {
                long idle = Environment.TickCount64 - lastMotionTick;
                // While the screen is actively changing, a condition may still be settling into view.
                if (ewmaDelta >= 0.012 && idle < 650)
                    effective = (int)Math.Round(defaultMs * 1.5);
                else if (ewmaDelta >= 0.004 && idle < 500)
                    effective = (int)Math.Round(defaultMs * 1.3);
            }
        }
        return Math.Clamp(effective, MinTimeoutMs, MaxTimeoutMs);
    }

    internal static int ClampedTimeout(int? requestedMs, int defaultMs, double visualDelta)
    {
        if (requestedMs.HasValue)
            return Math.Clamp(requestedMs.Value, MinTimeoutMs, MaxTimeoutMs);
        int effective = defaultMs;
        if (!double.IsNaN(visualDelta))
        {
            if (visualDelta >= 0.012) effective = (int)Math.Round(defaultMs * 1.5);
            else if (visualDelta >= 0.004) effective = (int)Math.Round(defaultMs * 1.3);
        }
        return Math.Clamp(effective, MinTimeoutMs, MaxTimeoutMs);
    }
}
