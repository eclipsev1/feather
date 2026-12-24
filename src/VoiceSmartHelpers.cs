// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Audio/VoiceTurnPolicy.cs & voice-lexicon.json).
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Trailing continuation-word hold (prevents committing mid-phrase like "Can you" before the target command)
/// plus ShortAnswerWindow (keeps brief answers like "yes" / "second one" alive after Feather asks a question).
/// </summary>
internal static class VoiceSmartHelpers
{
    static readonly Regex MultiSpaceRx = new(@"\s+", RegexOptions.Compiled);
    static readonly Regex SpaceBeforePunctRx = new(@"\s+([,.;:!?])", RegexOptions.Compiled);
    static readonly HashSet<string> AllowedSingleWordRepeats = new(StringComparer.OrdinalIgnoreCase)
    {
        "no", "nope", "wait", "go", "bye", "ha", "very", "really", "yes", "yeah", "ok", "okay",
        "again", "stop", "please", "so", "too", "right", "left", "up", "down", "enter", "space",
        "esc", "escape", "tab", "scroll", "well", "now", "there", "one", "more",
    };

    // Words that may form an intentional repeated action phrase ("scroll down scroll down", "left left").
    static readonly HashSet<string> AllowedRepeatPhraseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "left", "right", "up", "down", "enter", "space", "esc", "escape", "tab", "more", "scroll"
    };

    static readonly HashSet<string> ShortAnswerFillers = new(StringComparer.OrdinalIgnoreCase)
        { "uh", "um", "erm", "hmm", "er", "ah", "eh", "like", "well", "so" };

    static readonly HashSet<string> ContinuationWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "to", "for", "of", "in", "on", "at", "by", "with", "from", "into",
        "and", "or", "but", "so", "if", "when", "then", "that", "this", "these", "those",
        "because", "while", "until", "before", "after", "unless", "whether",
        "uh", "um", "er", "err",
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

    static readonly HashSet<string> ImperativeVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "launch", "start", "close", "kill", "focus", "switch", "click", "tap", "press",
        "type", "write", "say", "play", "pause", "resume", "mute", "unmute", "set", "turn",
        "scroll", "search", "find", "look", "go", "skip", "seek", "rewind", "refresh", "reload",
        "maximize", "minimize", "lock", "show", "record", "copy", "paste", "save", "delete",
        "remove", "zoom", "take", "put", "stop", "check", "uncheck", "toggle", "move", "fill",
        "send", "post", "submit", "download", "upload", "restore", "retry", "restart", "dismiss",
        "accept", "confirm", "continue", "watch", "call", "keep"
    };

    // Conditional/clause words mean the utterance may continue even if it starts with an imperative verb.
    static readonly HashSet<string> ImperativeConditionalGuards = new(StringComparer.OrdinalIgnoreCase)
    {
        "when", "until", "if", "once", "after", "before", "unless", "because", "while", "then",
        "whether", "or", "and"
    };

    // "turn it on" / "switch the light on" are complete commands even though "on" is a continuation word.
    static readonly HashSet<string> PhrasalParticleVerbs = new(StringComparer.OrdinalIgnoreCase)
        { "turn", "switch", "put", "set", "flip", "power", "keep" };

    static readonly HashSet<string> CompleteTrailingParticles = new(StringComparer.OrdinalIgnoreCase)
        { "on", "off", "up", "down", "out" };

    static readonly object Gate = new();
    static double deadlineSeconds;

    static double NowSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    static string TrimWord(string word) =>
        word.Trim('.', '!', '?', ',', ';', ':', '"', '\'', '(', ')', '\u2019', '\u2018').ToLowerInvariant();

    /// <summary>
    /// True for a short, complete imperative command such as "open notepad", "close this tab" or
    /// "turn it on". Rejects bare verbs, trailing articles/prepositions, conditionals and questions.
    /// </summary>
    internal static bool IsCleanShortImperativeCommand(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        if (trimmed.IndexOf('?') >= 0) return false;
        string[] words = trimmed.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2 || words.Length > 6) return false;
        string first = TrimWord(words[0]);
        if (!ImperativeVerbs.Contains(first)) return false;
        for (int i = 0; i < words.Length; i++)
        {
            string w = TrimWord(words[i]);
            if (w.Length == 0) return false;
            if (i > 0 && ImperativeConditionalGuards.Contains(w)) return false;
        }
        string last = TrimWord(words[^1]);
        if (!ContinuationWords.Contains(last)) return true;
        return words.Length >= 3 && CompleteTrailingParticles.Contains(last) && PhrasalParticleVerbs.Contains(first);
    }

    internal static bool HasTrailingContinuationWord(string partial)
    {
        if (string.IsNullOrWhiteSpace(partial)) return false;
        int end = partial.Length - 1;
        while (end >= 0 && !char.IsLetter(partial[end])) end--;
        if (end < 0) return false;
        int start = end;
        while (start >= 0 && char.IsLetter(partial[start])) start--;
        string lastWord = partial.Substring(start + 1, end - start);
        if (ContinuationWords.Contains(lastWord))
            return !IsCleanShortImperativeCommand(partial);
        // Also hold bare 2-word polite openers ("can you", "could you", "would you", "hey feather").
        string low = partial.Trim().TrimEnd('.', '!', '?', ',', ' ', ';', ':', '\u2026', '\u2014', '\u2013').ToLowerInvariant();
        return low is "can you" or "could you" or "would you" or "will you" or "hey feather" or "go to";
    }

    /// <summary>True when a reply asks the user a real question (ignores '?' inside http(s) URL queries).</summary>
    internal static bool ReplyInvitesAnswer(string reply)
    {
        if (string.IsNullOrEmpty(reply) || !reply.Contains('?')) return false;
        if (reply.IndexOf("http://", StringComparison.OrdinalIgnoreCase) < 0 &&
            reply.IndexOf("https://", StringComparison.OrdinalIgnoreCase) < 0)
            return true;
        int cursor = 0;
        while (cursor < reply.Length)
        {
            int hi = reply.IndexOf("http://", cursor, StringComparison.OrdinalIgnoreCase);
            int hs = reply.IndexOf("https://", cursor, StringComparison.OrdinalIgnoreCase);
            int start = hi >= 0 && (hs < 0 || hi <= hs) ? hi : hs;
            if (start < 0)
                return reply.AsSpan(cursor).Contains('?');
            if (reply.AsSpan(cursor, start - cursor).Contains('?'))
                return true;
            int scheme = start == hi ? 7 : 8;
            int end = start + scheme;
            while (end < reply.Length && !char.IsWhiteSpace(reply[end]) && reply[end] is not (')' or ']' or '>' or '"' or '\'')) end++;
            while (end > start + scheme && reply[end - 1] == '?') end--;
            cursor = end;
        }
        return false;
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
        var words = text.Trim().Replace('\u2019', '\'')
            .Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is 0 or > 3) return false;
        bool hasAnswer = false;
        foreach (string rawWord in words)
        {
            string w = rawWord.Trim('.', '!', '?', ',', ';', ':', '"', '\'', '(', ')',
                '\u2019', '\u2018', '\u201c', '\u201d', '\u2026', '\u2014', '\u2013').ToLowerInvariant();
            if (w.Length == 0) continue;
            if (ShortAnswerWords.Contains(w)) hasAnswer = true;
            else if (!PoliteWords.Contains(w) && !ShortAnswerFillers.Contains(w)) return false;
        }
        return hasAnswer;
    }

    /// <summary>Collapses whitespace and removes stray spaces before punctuation without touching words.</summary>
    internal static string NormalizeTranscriptSpacing(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = MultiSpaceRx.Replace(text.Trim(), " ");
        return SpaceBeforePunctRx.Replace(s, "$1");
    }

    /// <summary>Lowercase alphanumeric comparison key; ignores punctuation/case/extra spaces.</summary>
    internal static string CanonicalTranscriptKey(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        bool pendingSpace = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c))
            {
                if (pendingSpace && sb.Length > 0) sb.Append(' ');
                sb.Append(char.ToLowerInvariant(c));
                pendingSpace = false;
            }
            else if (c == '\'' || c == '\u2019')
            {
                continue;
            }
            else
            {
                pendingSpace = true;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Removes immediate duplicate n-grams caused by overlapping ASR windows (for example the same
    /// two-word command twice) while preserving deliberate single-word repeats like "no no" / "wait wait".
    /// </summary>
    internal static string CollapseImmediateRepeatedPhrases(string text)
    {
        string normalized = NormalizeTranscriptSpacing(text);
        if (normalized.Length == 0) return "";
        string[] raw = normalized.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (raw.Length < 2) return normalized;
        var tokens = new List<string>(raw.Length);
        var keys = new List<string>(raw.Length);
        for (int idx = 0; idx < raw.Length; idx++)
        {
            string tok = raw[idx];
            string key = CanonicalTranscriptKey(tok);
            if (key.Length == 0)
            {
                if (tokens.Count > 0) tokens[^1] += tok;
                continue;
            }
            tokens.Add(tok);
            keys.Add(key);
        }
        if (tokens.Count < 2) return NormalizeTranscriptSpacing(string.Join(" ", tokens));
        bool changed = true;
        while (changed)
        {
            changed = false;
            int count = keys.Count;
            int maxRun = Math.Min(12, count / 2);
            for (int n = maxRun; n >= 1 && !changed; n--)
            {
                for (int i = 0; i + n * 2 <= count; i++)
                {
                    bool same = true;
                    for (int k = 0; k < n; k++)
                    {
                        if (!string.Equals(keys[i + k], keys[i + n + k], StringComparison.Ordinal))
                        {
                            same = false;
                            break;
                        }
                    }
                    if (!same) continue;
                    if (IsAllowedRepeat(keys, i, n)) continue;
                    tokens.RemoveRange(i + n, n);
                    keys.RemoveRange(i + n, n);
                    changed = true;
                    break;
                }
            }
        }
        return NormalizeTranscriptSpacing(string.Join(" ", tokens));
    }

    static bool IsAllowedRepeat(List<string> keys, int start, int count)
    {
        if (count == 1) return AllowedSingleWordRepeats.Contains(keys[start]);
        for (int k = 0; k < count; k++)
            if (!AllowedRepeatPhraseWords.Contains(keys[start + k])) return false;
        return true;
    }

    internal static string CleanLiveTranscript(string text, bool isFinal = false)
    {
        string normalized = NormalizeTranscriptSpacing(text);
        if (normalized.Length == 0) return "";
        string collapsed = CollapseImmediateRepeatedPhrases(normalized);
        return isFinal ? NormalizeTranscriptSpacing(collapsed) : collapsed;
    }
}
