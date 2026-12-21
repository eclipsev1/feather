// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Audio/VoiceTurnPolicy.cs & voice-lexicon.json).
using System.Diagnostics;
using System.Text;

namespace Lightning;

/// <summary>
/// Trailing continuation-word hold (prevents committing mid-phrase like "Can you" before "close Spotify")
/// plus ShortAnswerWindow (keeps brief answers like "yes" / "second one" alive after Feather asks a question).
/// </summary>
internal static class VoiceSmartHelpers
{
    static readonly HashSet<string> ContinuationWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "to", "for", "of", "in", "on", "at", "by", "with", "from", "into",
        "and", "or", "but", "so", "if", "when", "then", "that", "this", "these", "those",
        "can", "could", "would", "will", "should", "you", "my", "your", "his", "her", "our",
        "open", "go", "click", "type", "search", "find", "play", "close", "switch", "send", "make",
    };

    static readonly HashSet<string> ShortAnswerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "yes", "yeah", "yep", "yup", "sure", "ok", "okay", "no", "nope", "nah",
        "first", "second", "third", "both", "neither", "either", "top", "bottom", "left", "right",
        "go", "ahead", "confirm", "cancel", "skip", "retry", "again", "stop", "done",
    };

    static readonly HashSet<string> PoliteWords = new(StringComparer.OrdinalIgnoreCase)
        { "please", "the", "one", "that", "this", "it", "do", "thanks" };

    static readonly object Gate = new();
    static double deadlineSeconds;

    static double NowSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    internal static bool HasTrailingContinuationWord(string partial)
    {
        if (string.IsNullOrWhiteSpace(partial)) return false;
        int end = partial.Length - 1;
        while (end >= 0 && !char.IsLetter(partial[end])) end--;
        if (end < 0) return false;
        int start = end;
        while (start >= 0 && char.IsLetter(partial[start])) start--;
        string lastWord = partial.Substring(start + 1, end - start);
        if (ContinuationWords.Contains(lastWord)) return true;
        // Also hold bare 2-word polite openers ("can you", "could you", "would you", "hey feather").
        string low = partial.Trim().TrimEnd('.', '!', '?', ',', ' ').ToLowerInvariant();
        return low is "can you" or "could you" or "would you" or "will you" or "hey feather" or "go to";
    }

    /// <summary>True when a reply asks the user a real question (ignores '?' inside http(s) URL queries).</summary>
    internal static bool ReplyInvitesAnswer(string reply)
    {
        if (string.IsNullOrEmpty(reply) || !reply.Contains('?')) return false;
        if (reply.IndexOf("http://", StringComparison.OrdinalIgnoreCase) < 0 &&
            reply.IndexOf("https://", StringComparison.OrdinalIgnoreCase) < 0)
            return true;
        var sb = new StringBuilder(reply.Length);
        int cursor = 0;
        while (cursor < reply.Length)
        {
            int hi = reply.IndexOf("http://", cursor, StringComparison.OrdinalIgnoreCase);
            int hs = reply.IndexOf("https://", cursor, StringComparison.OrdinalIgnoreCase);
            int start = hi >= 0 && (hs < 0 || hi <= hs) ? hi : hs;
            if (start < 0) { sb.Append(reply, cursor, reply.Length - cursor); break; }
            sb.Append(reply, cursor, start - cursor);
            int scheme = start == hi ? 7 : 8;
            int end = start + scheme;
            while (end < reply.Length && !char.IsWhiteSpace(reply[end]) && reply[end] is not (')' or ']' or '>' or '"' or '\'')) end++;
            while (end > start + scheme && reply[end - 1] == '?') end--;
            cursor = end;
        }
        return sb.ToString().Contains('?');
    }

    internal static void OpenAnswerWindow(double seconds = 12.0, double? nowSeconds = null)
    {
        double now = nowSeconds ?? NowSeconds();
        lock (Gate) deadlineSeconds = now + Math.Clamp(seconds, 1.0, 60.0);
    }

    internal static void CloseAnswerWindow() { lock (Gate) deadlineSeconds = 0.0; }

    internal static bool IsAnswerWindowOpen(double? nowSeconds = null)
    {
        double now = nowSeconds ?? NowSeconds();
        lock (Gate) return deadlineSeconds > now;
    }

    internal static bool IsShortAnswer(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var words = text.Trim().TrimEnd('.', '!', '?', ',', ' ').ToLowerInvariant().Replace('\u2019', '\'')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is 0 or > 3) return false;
        bool hasAnswer = false;
        foreach (string w in words)
        {
            if (ShortAnswerWords.Contains(w)) hasAnswer = true;
            else if (!PoliteWords.Contains(w)) return false;
        }
        return hasAnswer;
    }
}
