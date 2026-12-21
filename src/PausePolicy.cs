using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's PausePolicy.
/// Keeps a paused task context for 5 minutes after accidental mouse takeover so "continue"/"resume"
/// picks right back up with a safety re-check note instead of starting from scratch.
/// </summary>
internal static class PausePolicy
{
    internal const string StatusLabel = "Paused, you moved the mouse";
    internal const long ExpiryMs = 300_000;
    internal const string ResumeNote =
        "NOTE: The user moved the mouse, then asked you to continue. The screen may have changed — re-check before acting.";

    static readonly object Gate = new();
    static string pausedGoal;
    static long pausedAtTick;

    internal static void Save(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return;
        lock (Gate)
        {
            pausedGoal = goal.Trim();
            pausedAtTick = Environment.TickCount64;
        }
    }

    internal static bool HasPausedTask
    {
        get
        {
            lock (Gate)
                return !string.IsNullOrEmpty(pausedGoal) && Environment.TickCount64 - pausedAtTick < ExpiryMs;
        }
    }

    internal static string ConsumePausedGoal()
    {
        lock (Gate)
        {
            if (string.IsNullOrEmpty(pausedGoal) || Environment.TickCount64 - pausedAtTick >= ExpiryMs)
            {
                pausedGoal = null;
                return null;
            }
            string g = pausedGoal;
            pausedGoal = null;
            return g;
        }
    }

    internal static bool IsResumePhrase(string text)
    {
        string s = Regex.Replace((text ?? "").Trim().ToLowerInvariant(), @"[^a-z\s]+", " ").Trim();
        s = Regex.Replace(s, @"^(?:(?:ok|okay|please|hey|feather|yeah|yes|alright)\s+)+", "").Trim();
        return s is "continue" or "resume" or "proceed" or "keep going" or "go on" or "go ahead" or "carry on" or
            "continue the task" or "resume the task" or "pick up where you left off" or "continue where you left off";
    }
}
