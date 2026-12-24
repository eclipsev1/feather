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

    static readonly Regex NonAlphaRx = new(@"[^a-z\s]+", RegexOptions.Compiled);
    static readonly Regex WhitespaceRx = new(@"\s+", RegexOptions.Compiled);
    static readonly Regex LeadFillerRx = new(@"^(?:(?:ok|okay|please|hey|feather|yeah|yes|yep|alright|all\s+right|so|and|now|just|uh+|um+|erm+|hmm+|er|ah|eh)\s+)+", RegexOptions.Compiled);
    static readonly Regex TrailingFillerRx = new(@"(?:\s+(?:please|pls|now|right\s+now|thanks|thank\s+you|feather|ok|okay|for\s+me|again))+$", RegexOptions.Compiled);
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

    internal static bool IsResumePhrase(string text) => IsResumePhrase(text, requirePausedTask: true);

    internal static bool IsResumePhrase(string text, bool requirePausedTask)
    {
        // Bare continuation words are common in background speech; only treat them as a resume
        // when there is actually a paused task to resume (explicit wake phrases are handled by the caller).
        if (requirePausedTask && !HasPausedTask) return false;
        string s = NonAlphaRx.Replace((text ?? "").Trim().ToLowerInvariant(), " ");
        s = WhitespaceRx.Replace(s, " ").Trim();
        s = LeadFillerRx.Replace(s, "").Trim();
        for (int i = 0; i < 3; i++)
        {
            string next = TrailingFillerRx.Replace(s, "").Trim();
            if (next == s) break;
            s = next;
        }
        return s is "continue" or "resume" or "proceed" or "unpause" or "keep going" or "keep on going" or
            "go on" or "go ahead" or "carry on" or "continue the task" or "resume the task" or
            "continue task" or "resume task" or "continue the work" or "resume the work" or
            "pick up where you left off" or "pick up where we left off" or "continue where you left off" or
            "continue where we left off" or "continue from where you left off" or
            "resume where you left off" or "resume where we left off" or "resume from where you left off" or
            "keep going with the task" or "carry on with the task";
    }
}
