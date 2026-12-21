using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>Conservative cleanup for casual, stuttered, or mumbled ASR output; never invents commands.</summary>
internal static class FuzzyCommands
{
    const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    static readonly (string pattern, string replacement)[] Phrases =
    {
        (@"\bopen\s+(?:the\s+)?(?:no|not|note|notes|nota|note\s*pad|no\s*pad|not\s*pad|notebook|notepad)(?:\s+(?:app|application))?\b", "open notepad"),
        (@"\b(?:calcu?lator|calculater|calclator)\b", "calculator"),
        (@"\b(?:inter?net|browzer|browser)\b", "browser"),
        (@"\b(?:nintab|newtab|nude\s+tab)\b", "new tab"),
        (@"\b(new|close|next|previous|prev|last|reopen|restore|this|that)\s+(?:tub|top|tap|tag|cab|dub|sub|tabe)\b", "$1 tab")
    };

    internal static string Normalize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw ?? "";
        string text = raw.Trim();
        // Never rewrite the literal payload of type/write/say commands.
        if (Regex.IsMatch(text, @"^(?:please\s+)?(?:type|write|say|speak)\s+", Rx)) return text;
        text = CleanDisfluencies(text);
        // Drop spoken fillers at the start of a request.
        text = Regex.Replace(text, @"^(?:(?:uh+|um+|erm+|hmm+|like|so|okay|ok|well|yeah|yes|yep)\s*[,.\s]*)+", "", Rx).Trim();
        foreach (var (pattern, replacement) in Phrases)
            text = Regex.Replace(text, pattern, replacement, Rx);
        return text;
    }

    /// <summary>
    /// Cleans human stutters, hesitation fillers, self-correction restarts, and short Whisper garbage lead-ins
    /// without altering intentional multi-step or conditional requests.
    /// </summary>
    internal static string CleanDisfluencies(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();

        // 1. Drop short Whisper lead-in fragment before a clear directed command sentence (e.g. "I'll conceal him. Can you click on X?").
        var leadSplit = Regex.Match(s, @"^([^.?!]{2,36})[.?!]\s+((?:can|could|would|will)\s+you\s+\S.+|please\s+\S.+|(?:open|click|go\s+to|search|find|play|mute|unmute|set|turn|skip|seek|scroll|close|kill|focus|switch)\s+\S.+)$", Rx);
        if (leadSplit.Success &&
            leadSplit.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 5 &&
            !Regex.IsMatch(leadSplit.Groups[1].Value, @"\b(?:when|until|if|once|after|before|stop|don't|dont|not)\b", Rx))
        {
            s = leadSplit.Groups[2].Value.Trim();
        }

        // 2. Self-correction restart ("open a new thing, uh, open X" / "click the, wait, click Y" / "open brave, actually open chrome").
        var restart = Regex.Match(s, @"^(.+?)[,;.\s]+(?:uh+|um+|erm+|i\s+mean|i\s+meant|actually|wait|no|nah|instead)[,;.\s]+((?:open|launch|click|tap|go\s+to|search|find|play|scroll|close|kill|focus|switch\s+to|mute|unmute|set|turn|skip|seek)\b.+)$", Rx);
        if (restart.Success &&
            !Regex.IsMatch(restart.Groups[1].Value, @"\b(?:and\s+then|until|when|stop\s+when)\b", Rx))
        {
            s = restart.Groups[2].Value.Trim();
        }
        // Repeated verb restart across a sentence boundary ("open a new thing. Open X." -> "Open X.").
        var sentRestart = Regex.Match(s, @"^(open|click|go\s+to|search|play|scroll|close|kill|turn|set)\s+[^.?!]{2,40}[.?!]\s+(\1\s+\S.+)$", Rx);
        if (sentRestart.Success)
            s = sentRestart.Groups[2].Value.Trim();

        // Trailing-verb self-correction ("anti-gravity no open" -> "open anti-gravity"), never overriding "don't/do not".
        var trailingVerb = Regex.Match(s, @"^([a-z0-9][a-z0-9\s\-]{2,28})\s+no\s+(open|launch|click|play|close|focus)$", Rx);
        if (trailingVerb.Success &&
            !Regex.IsMatch(trailingVerb.Groups[1].Value, @"\b(?:don'?t|do\s+not|say|type|write|please|stop|no|there'?s|i)\b", Rx))
        {
            s = $"{trailingVerb.Groups[2].Value} {trailingVerb.Groups[1].Value.Trim()}";
        }
        // Normalize "lighting mode" / "in light mode" ASR slips into "lightning mode" when clearly used as speed mode.
        s = Regex.Replace(s, @"\blighting\s+mode\b", "lightning mode", Rx);
        s = Regex.Replace(s, @"\b(play\s+(?:the\s+)?(?:game|it)\s+in|turn\s+on|use)\s+light\s+mode\b", "$1 lightning mode", Rx);
        // 2b. Collapse mid-request restart ("can you look can you search up X" -> "can you search up X").
        s = Regex.Replace(s, @"\b((?:can|could|would)\s+you)\s+(?:look|check|go|uh+|um+)?\s*\1\s+", "$1 ", Rx);
        // 3. Remove mid-utterance hesitation sounds ("uh", "um", "erm", "uhh", "umm").
        s = Regex.Replace(s, @"(?<=\s|^)(?:uh+|um+|erm+|hmm+)(?=\s|$|[,.])", " ", Rx);
        // 4. Collapse consecutive immediate stuttered word duplicates ("open open" -> "open", "the the" -> "the")
        //    and exact repeated short command phrases ("go to helium browser go to helium browser").
        s = Regex.Replace(s, @"\b([a-z]{2,})\s+\1\b", "$1", Rx);
        s = Regex.Replace(s, @"^(.{6,40}?)[,.?!]?\s+\1([.?!]?)$", "$1$2", Rx);
        s = Regex.Replace(s, @"\s+([,.?!])", "$1");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    internal static int Distance(string a, string b)
    {
        a ??= ""; b ??= "";
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>Resolve one app argument against known aliases, tolerating small ASR slips.</summary>
    internal static string ResolveApp(string arg, (string[] aliases, string target, string label)[] apps)
    {
        if (string.IsNullOrWhiteSpace(arg)) return null;
        string want = Regex.Replace(arg.ToLowerInvariant(), @"[^a-z0-9 ]+", " ").Trim();
        want = Regex.Replace(want, @"\s+", " ");
        if (want.Length < 3) return null;
        string best = null;
        int bestDistance = int.MaxValue;
        bool tie = false;
        foreach (var app in apps)
        {
            foreach (string alias in app.aliases)
            {
                if (alias.Length < 3) continue;
                int limit = alias.Length <= 5 ? 1 : 2;
                if (alias.Contains(' ') != want.Contains(' ')) continue;
                int d = Distance(want, alias);
                if (d > limit) continue;
                if (d < bestDistance) { bestDistance = d; best = app.label + "|" + app.target; tie = false; }
                else if (d == bestDistance && best != app.label + "|" + app.target) tie = true;
            }
        }
        return tie ? null : best;
    }
}
