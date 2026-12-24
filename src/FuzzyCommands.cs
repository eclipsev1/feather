using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>Conservative cleanup for casual, stuttered, or mumbled ASR output; never invents commands.</summary>
internal static class FuzzyCommands
{
    const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    static readonly Regex LeadSplitRx = new(@"^([^.?!]{2,36})[.?!]\s+((?:can|could|would|will)\s+you\s+\S.+|please\s+\S.+|(?:open|click|go\s+to|search|find|play|mute|unmute|set|turn|skip|seek|scroll|close|kill|focus|switch)\s+\S.+)$", Rx | RegexOptions.Compiled);
    static readonly Regex LeadSplitPrefixGuardRx = new(@"^(?:in|on|at|using|with|from|inside|for|to|the|my|our|your|a|an)\b", Rx | RegexOptions.Compiled);
    static readonly Regex LeadSplitClauseGuardRx = new(@"\b(?:when|until|if|once|after|before|unless|without|first|stop|don't|dont|not|quit|exit|shut\s*down|close\s+yourself)\b", Rx | RegexOptions.Compiled);
    static readonly Regex RestartRx = new(@"^(.+?)[,;.\s]+(?:uh+|um+|erm+|i\s+mean|i\s+meant|actually|wait|no|nah|instead)[,;.\s]+((?:open|launch|click|tap|go\s+to|search|find|play|scroll|close|kill|focus|switch\s+to|mute|unmute|set|turn|skip|seek)\b.+)$", Rx | RegexOptions.Compiled);
    static readonly Regex RestartClauseGuardRx = new(@"\b(?:and\s+then|until|when|stop\s+when|don'?t|do\s+not|never|shouldn'?t|didn'?t|why|how|what|who|where|which|did|does|is|are|was|were|if|unless|there'?s|there\s+is|there\s+are)\b", Rx | RegexOptions.Compiled);
    static readonly Regex RestartTrailingPrepGuardRx = new(@"\b(?:for|to|of|the|a|an|with|about|no|not|have|has|had|saying|named|called|titled)\s*$", Rx | RegexOptions.Compiled);
    static readonly Regex SentenceRestartRx = new(@"^(open|click|go\s+to|search|play|scroll|close|kill|turn|set)\s+[^.?!]{2,40}[.?!]\s+(\1\s+\S.+)$", Rx | RegexOptions.Compiled);
    static readonly Regex TrailingVerbRx = new(@"^([a-z0-9][a-z0-9\s\-]{2,28})\s+no\s+(open|launch|click|play|close|focus)$", Rx | RegexOptions.Compiled);
    static readonly Regex TrailingVerbGuardRx = new(@"\b(?:don'?t|do\s+not|say|type|write|please|stop|no|there'?s|i)\b", Rx | RegexOptions.Compiled);
    static readonly Regex LightingModeRx = new(@"\blighting\s+mode\b", Rx | RegexOptions.Compiled);
    static readonly Regex LightModeRx = new(@"\b(play\s+(?:the\s+)?(?:game|it)\s+in|turn\s+on|use)\s+light\s+mode\b", Rx | RegexOptions.Compiled);
    static readonly Regex MidRestartRx = new(@"\b((?:can|could|would)\s+you)\s+(?:look|check|go|uh+|um+)?\s*\1\s+", Rx | RegexOptions.Compiled);
    static readonly Regex HesitationRx = new(@"(?<=\s|^)(?:uh+|um+|erm+|hmm+)(?=\s|$|[.,])", Rx | RegexOptions.Compiled);
    static readonly Regex StutterWordRx = new(@"\b([a-z]{2,})(?:\s+\1)+\b", Rx | RegexOptions.Compiled);
    // Repeated words that carry meaning ("more more" = repeat multiplier, "left left" = two key presses)
    // must never be collapsed as a stutter.
    static readonly HashSet<string> IntentionalRepeatWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "left", "right", "up", "down", "enter", "space", "esc", "escape", "tab", "more", "scroll"
    };
    static readonly HashSet<string> KeepPolitenessWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "no", "nope", "nah", "yes", "yeah", "yep", "sure", "ok", "okay"
    };
    static readonly Regex RepeatedPhraseRx = new(@"^(.{6,40}?)[,.?!]?\s+\1([.?!]?)$", Rx | RegexOptions.Compiled);
    // Immediately duplicated short command clauses anywhere in the utterance:
    // "Open YouTube Open YouTube.", "open notepad, open notepad", "close spotify close spotify close spotify".
    static readonly Regex ImmediateClauseRepeatRx = new(
        @"((?:double\s+click|right\s+click|look\s+for|switch\s+to|go\s+to|pull\s+up|bring\s+up|open|launch|start|close|kill|click|tap|type|write|say|speak|play|search|find|focus|scroll|press|set|turn|mute|unmute|skip|seek|rewind|maximize|minimize)\b(?:\s+[^\s,.!?]+){1,4})(?:(?:\s+(?:and|then)\s+|[\s,.!?]+)\1\b)+",
        Rx | RegexOptions.Compiled);
    static readonly Regex SpaceBeforePunctRx = new(@"\s+([,.?!])", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex WhitespaceRx = new(@"\s+", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex NonAlnumSpaceRx = new(@"[^a-z0-9 ]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Each phrase carries cheap substring needles so the compiled regex only runs when the
    // utterance can possibly contain it. Cuts the hot routing path from ~30 regex calls to ~3.
    static readonly (Regex pattern, string replacement, string[] needles)[] Phrases =
    {
        (new Regex(@"\bopen\s+(?:the\s+)?(?:no|not|note|notes|nota|note\s*pad|no\s*pad|not\s*pad|notebook|notepad)(?:\s+(?:app|application))?(?=\s*(?:$|[.,!?]|\band\b|\bthen\b|\bplease\b|\bnow\b|\bfor\s+me\b))", Rx | RegexOptions.Compiled), "open notepad", new[] { "open" }),
        (new Regex(@"\b(?:calcu?lator|calculater|calclator)\b", Rx | RegexOptions.Compiled), "calculator", new[] { "calc" }),
        (new Regex(@"\b(?:inter?net|browzer|browser)\b", Rx | RegexOptions.Compiled), "browser", new[] { "net", "brow" }),
        (new Regex(@"\b(?:nintab|newtab|nude\s+tab)\b", Rx | RegexOptions.Compiled), "new tab", new[] { "tab" }),
        (new Regex(@"\b(?:new\s+tabb|newteb|new\s+teb|new\s+tab\s+tab)\b", Rx | RegexOptions.Compiled), "new tab", new[] { "new" }),
        // Live 19:17:25 "close the tub" / "close and tub" -> close the tab (keep "the" in the canonical form).
        (new Regex(@"\bclose\s+(?:the|and|a)\s+(?:tub|top|tap|tag|cab|dub|sub|tabe)\b(?!\s+(?:result|results|button|comment|comments|post|posts|video|videos|item|items|row|entry|section|header|bar|card|one|link|answer|pick|story|track|song|reddit|channel|menu|box|list|field)\b)", Rx | RegexOptions.Compiled), "close the tab", new[] { "close" }),
        (new Regex(@"\b(new|close|next|previous|prev|last|reopen|restore|this|that)\s+(?:tub|top|tap|tag|cab|dub|sub|tabe)\b(?!\s+(?:result|results|button|comment|comments|post|posts|video|videos|item|items|row|entry|section|header|bar|card|one|link|answer|pick|story|track|song|reddit|channel|menu|box|list|field)\b)", Rx | RegexOptions.Compiled), "$1 tab", new[] { "tub", "top", "tap", "tag", "cab", "dub", "sub", "tabe" }),
        // "you tube" / "you toob" / "youtub" -> YouTube (never touches canonical "YouTube").
        (new Regex(@"\b(?:you\s+(?:tube|toob|tub|tobe|toub|twoob)|yoo\s*tube|u\s*tube|youtub(?!e)|youtoob)\b", Rx | RegexOptions.Compiled), "YouTube", new[] { "you", "tube" }),
        (new Regex(@"\b(open|launch|go\s+to|search(?:\s+for)?|find)\s+(?:the\s+)?you(?=\s*(?:$|[.,!?]|\band\b|\bthen\b|\bplease\b))", Rx | RegexOptions.Compiled), "$1 YouTube", new[] { "you" }),
        // Consistent canonical spelling for spaced/hyphenated/truncated ASR variants.
        (new Regex(@"\banti[\s-]*grav(?:ity)?\b", Rx | RegexOptions.Compiled), "anti-gravity", new[] { "grav" }),
        // Generic command-word and system-word homophones (no hardcoded site/app/game names).
        (new Regex(@"\b(?:volum|volumn|volme)\b", Rx | RegexOptions.Compiled), "volume", new[] { "vol" }),
        (new Regex(@"\bun\s+mute\b", Rx | RegexOptions.Compiled), "unmute", new[] { "mute" }),
        (new Regex(@"\b(?:moot|mude)\b(?=\s+(?:the\s+)?(?:audio|sound|volume|music|video|it|this|app|browser|tab)\b)", Rx | RegexOptions.Compiled), "mute", new[] { "moot", "mude" }),
        // "put it on pause" / "leave the video on pause" / "put Spotify on pause" means pause, not unpause.
        (new Regex(@"\b(?:put|set|leave|keep|hold)\s+(?:[a-z0-9'-]+\s+){0,3}on\s+pause\b", Rx | RegexOptions.Compiled), "pause", new[] { "pause" }),
        // ASR slips for unpause: "un pause", "un-pause", "unpaws", "on pause it" (19:06:42 partial "Can you on pause the l").
        (new Regex(@"\bun[\s-]*(?:pause|paws|paus)\b", Rx | RegexOptions.Compiled), "unpause", new[] { "paus", "paws" }),
        (new Regex(@"\bunpauz\b", Rx | RegexOptions.Compiled), "unpause", new[] { "pauz" }),
        (new Regex(@"\bon\s+pause\b(?=\s+(?:it|that|this|the|your|my|music|video|song|track|audio|playback|youtube|movie|player)\b|$|[.,!?])", Rx | RegexOptions.Compiled), "unpause", new[] { "pause" }),
        (new Regex(@"\b(?:paws|paus)\b(?=\s+(?:the\s+)?(?:video|music|song|playback|it|this|that|movie)\b)", Rx | RegexOptions.Compiled), "pause", new[] { "paws", "paus" }),
        (new Regex(@"\blightening\b", Rx | RegexOptions.Compiled), "lightning", new[] { "lighten" }),
        (new Regex(@"\bultra[\s-]*fast(?:\s+(?:mode|speed))?\b", Rx | RegexOptions.Compiled), "lightning mode", new[] { "ultra" }),
        (new Regex(@"\bmaximise\b", Rx | RegexOptions.Compiled), "maximize", new[] { "mise" }),
        (new Regex(@"\bminimise\b", Rx | RegexOptions.Compiled), "minimize", new[] { "mise" }),
        (new Regex(@"\bscrawl\s+(up|down)\b", Rx | RegexOptions.Compiled), "scroll $1", new[] { "scrawl" }),
        (new Regex(@"\bscroll\s+(?:dowm|dwon|downn)\b", Rx | RegexOptions.Compiled), "scroll down", new[] { "scroll" }),
        (new Regex(@"\bscroll\s+(?:upp|upn)\b", Rx | RegexOptions.Compiled), "scroll up", new[] { "scroll" }),
        (new Regex(@"\b(?:serch|sarch)\b", Rx | RegexOptions.Compiled), "search", new[] { "serch", "sarch" }),
        (new Regex(@"^surge\b", Rx | RegexOptions.Compiled), "search", new[] { "surge" }),
        (new Regex(@"\bdouble\s+clique\b", Rx | RegexOptions.Compiled), "double click", new[] { "clique" }),
        (new Regex(@"\b(?:write|rite)\s+click\b", Rx | RegexOptions.Compiled), "right click", new[] { "click" }),
        (new Regex(@"^clock\s+on\b", Rx | RegexOptions.Compiled), "click on", new[] { "clock" }),
        (new Regex(@"^(?:go\s+too|go\s+two)\b", Rx | RegexOptions.Compiled), "go to", new[] { "too", "two" })
    };

    static readonly Regex LiteralPayloadPrefixRx = new(
        @"^(?:(?:hey|hi|hello|ok|okay|please|can\s+you|could\s+you|would\s+you|feather|jarvis|lightning|no|nope|nah|actually|instead|i\s+meant|i\s+mean|wait|hold\s+on|never\s+mind|yes|yeah|yep|alright)[,.\s]+)*(?:type|write|say|speak)\s+",
        Rx | RegexOptions.Compiled);

    // Literal dictation can follow fillers/hesitations/corrections. Match those prefixes so the
    // payload after the verb is preserved byte-for-byte before any disfluency cleanup touches it.
    static readonly Regex LiteralPayloadSplitRx = new(
        @"^(?<lead>(?:(?:uh+|um+|erm+|hmm+|like|so|okay|ok|well|yeah|yes|yep|hey|hi|hello|please|kindly|can\s+you|could\s+you|would\s+you|will\s+you|feather|jarvis|lightning|no|nope|nah|actually|instead|i\s+meant|i\s+mean|wait|hold\s+on|never\s+mind|don'?t|do\s+not|never|and|then|alright)[,.\s]+)*)(?<verb>type|write|say|speak)\s+(?<payload>.*)$",
        Rx | RegexOptions.Singleline | RegexOptions.Compiled);

    static bool MayBeLiteralPayload(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.IndexOf("type ", StringComparison.OrdinalIgnoreCase) >= 0 ||
               text.IndexOf("write ", StringComparison.OrdinalIgnoreCase) >= 0 ||
               text.IndexOf("say ", StringComparison.OrdinalIgnoreCase) >= 0 ||
               text.IndexOf("speak ", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    static bool AnyNeedle(string text, string[] needles)
    {
        for (int i = 0; i < needles.Length; i++)
            if (text.IndexOf(needles[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    static string NormalizeSmartApostrophes(string s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        int first = -1;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c is '\u2019' or '\u2018' or '\u02BC' or '\u00B4') { first = i; break; }
        }
        if (first < 0) return s;
        var chars = s.ToCharArray();
        for (int i = first; i < chars.Length; i++)
            if (chars[i] is '\u2019' or '\u2018' or '\u02BC' or '\u00B4') chars[i] = '\'';
        return new string(chars);
    }

    static bool HasSentenceBreakTail(string s)
    {
        for (int i = 0; i + 1 < s.Length; i++)
        {
            char c = s[i];
            if ((c == '.' || c == '?' || c == '!') && char.IsWhiteSpace(s[i + 1])) return true;
        }
        return false;
    }

    static bool HasSpaceBeforePunct(string s)
    {
        for (int i = 1; i < s.Length; i++)
        {
            char c = s[i];
            if ((c == ',' || c == '.' || c == '!' || c == '?') && char.IsWhiteSpace(s[i - 1])) return true;
        }
        return false;
    }

    static bool HasRepeatedPhrase(string s, string phrase)
    {
        int first = s.IndexOf(phrase, StringComparison.OrdinalIgnoreCase);
        return first >= 0 && s.IndexOf(phrase, first + phrase.Length, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    static bool MayBeRestart(string s) =>
        s.IndexOf("uh", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("um", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("erm", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("mean", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("actually", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("wait", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("instead", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf(" no", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf(" nah", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.StartsWith("no ", StringComparison.OrdinalIgnoreCase) ||
        s.StartsWith("nah ", StringComparison.OrdinalIgnoreCase);

    static bool TryPreserveLiteralPayload(string text, out string preserved)
    {
        preserved = text;
        var lit = LiteralPayloadSplitRx.Match(text);
        if (!lit.Success) return false;
        string lead = lit.Groups["lead"].Value;
        string verb = lit.Groups["verb"].Value;
        string payload = lit.Groups["payload"].Value;
        if (lead.Length > 0)
        {
            lead = CleanDisfluencies(lead);
            if (!(VoiceSmartHelpers.IsAnswerWindowOpen() || AgentLoop.HasRecentTurn(16_000)) || !VoiceSmartHelpers.IsShortAnswer(lead))
                lead = LeadingFillerRx.Replace(lead + " ", "").Trim();
            lead = lead.Trim();
        }
        preserved = (lead.Length > 0 ? lead + " " : "") + verb + " " + payload;
        return true;
    }

    static readonly Regex CommandLeadRx = new(
        @"^(?:(?:please|can\s+you|could\s+you|would\s+you|will\s+you|hey|hi|hello|ok|okay|alright|now|just|actually|so|and|then)\s+)*(?:open|launch|start|close|kill|focus|switch|click|tap|double\s+click|right\s+click|type|write|say|speak|play|pause|resume|mute|unmute|set|turn|scroll|search|find|look\s+for|go\s+to|go\s+back|skip|seek|rewind|fast\s*forward|copy|paste|save|delete|remove|refresh|reload|press|hit|drag|zoom|maximize|minimize|lock|take|show|record|repeat|check|uncheck|toggle|move|fill|send|post|submit|download|upload|open\s+up|pull\s+up|bring\s+up|head\s+to|navigate|jump\s+to|walk|watch|build|edit|create|make|call|schedule|book|order|accept|confirm|continue|dismiss|restore|retry|restart)\b",
        Rx | RegexOptions.Compiled);

    static readonly Regex LeadingFillerRx = new(
        @"^(?:(?:uh+|um+|erm+|hmm+|like|so|okay|ok|well|yeah|yes|yep)[,.\s]+)+",
        Rx | RegexOptions.Compiled);

    static readonly Regex TrailingPolitenessRx = new(
        @"(?:[,\s]+(?:please|pls|thanks?|thank\s+you))+$",
        Rx | RegexOptions.Compiled);

    static readonly Regex CompoundPayloadSplitRx = new(
        @"\b(?:and|then)\s+(?:type|write|say|speak)\s+",
        Rx | RegexOptions.Compiled);

    internal static string Normalize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw ?? "";
        string text = raw.Trim();
        bool mayLiteral = MayBeLiteralPayload(text);
        // Never rewrite the literal payload of type/write/say/speak commands (even after wake/polite/
        // filler/correction prefixes). Protect the payload before any disfluency cleanup can touch it.
        if (mayLiteral && TryPreserveLiteralPayload(text, out string preserved)) return preserved;
        // Protect literal trailing payload in compound commands BEFORE any disfluency cleanup so
        // repeated words or fillers inside the dictated payload are never collapsed.
        var mSplit = CompoundPayloadSplitRx.Match(text);
        if (mSplit.Success)
        {
            string head = text[..mSplit.Index];
            string tail = text[mSplit.Index..];
            head = CleanDisfluencies(head);
            if (!(VoiceSmartHelpers.IsAnswerWindowOpen() || AgentLoop.HasRecentTurn(16_000)) || !VoiceSmartHelpers.IsShortAnswer(head))
                head = LeadingFillerRx.Replace(head, "").Trim();
            if (!(MayBeLiteralPayload(head) && LiteralPayloadSplitRx.IsMatch(head)))
            {
                foreach (var (pattern, replacement, needles) in Phrases)
                    if (AnyNeedle(head, needles)) head = pattern.Replace(head, replacement);
            }
            if (head.Length == 0) return tail;
            return head + " " + tail;
        }
        text = CleanDisfluencies(text);
        if (mayLiteral && LiteralPayloadSplitRx.IsMatch(text)) return text;
        // Drop spoken fillers at the start of a request only when followed by a real separator (never chop "so" out of "sort"/"sorry").
        if (!(VoiceSmartHelpers.IsAnswerWindowOpen() || AgentLoop.HasRecentTurn(16_000)) || !VoiceSmartHelpers.IsShortAnswer(text))
            text = LeadingFillerRx.Replace(text, "").Trim();
        if (mayLiteral && LiteralPayloadSplitRx.IsMatch(text)) return text;
        foreach (var (pattern, replacement, needles) in Phrases)
            if (AnyNeedle(text, needles)) text = pattern.Replace(text, replacement);
        string withoutPoliteness = text;
        if (text.IndexOf("please", StringComparison.OrdinalIgnoreCase) >= 0 ||
            text.IndexOf("pls", StringComparison.OrdinalIgnoreCase) >= 0 ||
            text.IndexOf("thank", StringComparison.OrdinalIgnoreCase) >= 0)
            withoutPoliteness = TrailingPolitenessRx.Replace(text, "").Trim();
        // Keep single-word refusals/follow-ups intact ("no thanks" must not collapse to "no"),
        // but still strip "please" from real commands such as "open please" -> "open".
        if (withoutPoliteness.Length > 0 &&
            (withoutPoliteness.Contains(' ') || !KeepPolitenessWords.Contains(withoutPoliteness)))
            text = withoutPoliteness;
        return text;
    }

    static readonly Regex OpenCompoundStutterRx = new(@"\b(open)(?:[,\s]+)open\s+([a-z0-9]{2,24})\b", Rx | RegexOptions.Compiled);
    static readonly Regex OpenRestartTargetRx = new(@"^open\s+([a-z0-9]{2,24})\b", Rx | RegexOptions.Compiled);

    static bool DefaultIsKnownCompound(string s) =>
        Actions.MatchesKnownAppName(s) ||
        Knowledge.TryResolveCachedUrl(s, out _) ||
        BrowserBookmarks.TryResolve(s, out _);

    internal static string CleanDisfluencies(string raw) => CleanDisfluencies(raw, DefaultIsKnownCompound);

    /// <summary>
    /// Cleans human stutters, hesitation fillers, self-correction restarts, and short Whisper garbage lead-ins
    /// without altering intentional multi-step or conditional requests.
    /// </summary>
    internal static string CleanDisfluencies(string raw, Func<string, bool> isKnownCompound)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = NormalizeSmartApostrophes(raw.Trim());

        // 1. Drop short Whisper lead-in fragment before a clear directed command sentence (e.g. "I'll conceal him. Can you click on X?").
        if (HasSentenceBreakTail(s))
        {
            var leadSplit = LeadSplitRx.Match(s);
            if (leadSplit.Success &&
                leadSplit.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 5 &&
                !CommandLeadRx.IsMatch(leadSplit.Groups[1].Value) &&
                !LeadSplitPrefixGuardRx.IsMatch(leadSplit.Groups[1].Value) &&
                !LeadSplitClauseGuardRx.IsMatch(leadSplit.Groups[1].Value))
            {
                s = leadSplit.Groups[2].Value.Trim();
            }
        }

        // 2. Self-correction restart ("open a new thing, uh, open X" / "click the, wait, click Y" / "open brave, actually open chrome").
        if (MayBeRestart(s))
        {
            var restart = RestartRx.Match(s);
            if (restart.Success &&
                !RestartClauseGuardRx.IsMatch(restart.Groups[1].Value) &&
                !RestartTrailingPrepGuardRx.IsMatch(restart.Groups[1].Value))
            {
                if (isKnownCompound != null &&
                    restart.Groups[1].Value.Trim().Equals("open", StringComparison.OrdinalIgnoreCase))
                {
                    string tail = restart.Groups[2].Value.Trim();
                    var ot = OpenRestartTargetRx.Match(tail);
                    if (ot.Success && isKnownCompound("open" + ot.Groups[1].Value.ToLowerInvariant()))
                        s = "open open" + ot.Groups[1].Value.ToLowerInvariant() + tail[ot.Length..];
                    else
                        s = tail;
                }
                else
                {
                    s = restart.Groups[2].Value.Trim();
                }
            }
        }
        // Repeated verb restart across a sentence boundary ("open a new thing. Open X." -> "Open X.").
        if (HasSentenceBreakTail(s))
        {
            var sentRestart = SentenceRestartRx.Match(s);
            if (sentRestart.Success)
                s = sentRestart.Groups[2].Value.Trim();
        }

        // Trailing-verb self-correction ("anti-gravity no open" -> "open anti-gravity"), never overriding "don't/do not".
        if (s.IndexOf(" no ", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var trailingVerb = TrailingVerbRx.Match(s);
            if (trailingVerb.Success &&
                !TrailingVerbGuardRx.IsMatch(trailingVerb.Groups[1].Value))
            {
                s = $"{trailingVerb.Groups[2].Value} {trailingVerb.Groups[1].Value.Trim()}";
            }
        }
        // Normalize "lighting mode" / "in light mode" ASR slips into "lightning mode" when clearly used as speed mode.
        if (s.IndexOf("lighting", StringComparison.OrdinalIgnoreCase) >= 0)
            s = LightingModeRx.Replace(s, "lightning mode");
        if (s.IndexOf("light", StringComparison.OrdinalIgnoreCase) >= 0 && s.IndexOf("mode", StringComparison.OrdinalIgnoreCase) >= 0)
            s = LightModeRx.Replace(s, "$1 lightning mode");
        // 2b. Collapse mid-request restart ("can you look can you search up X" -> "can you search up X").
        if (HasRepeatedPhrase(s, "can you") || HasRepeatedPhrase(s, "could you") || HasRepeatedPhrase(s, "would you"))
            s = MidRestartRx.Replace(s, "$1 ");
        // 3. Remove mid-utterance hesitation sounds ("uh", "um", "erm", "uhh", "umm").
        if (s.IndexOf("uh", StringComparison.OrdinalIgnoreCase) >= 0 ||
            s.IndexOf("um", StringComparison.OrdinalIgnoreCase) >= 0 ||
            s.IndexOf("erm", StringComparison.OrdinalIgnoreCase) >= 0 ||
            s.IndexOf("hmm", StringComparison.OrdinalIgnoreCase) >= 0)
            s = HesitationRx.Replace(s, " "); // [,.])", " ", Rx);
        // 4. Preserve known compound "open open <word>" targets (e.g. openrouter/openai/openguessr)
        //    before collapsing immediate stuttered word duplicates ("open open" -> "open", "the the" -> "the").
        if (isKnownCompound != null && s.IndexOf("open", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            s = OpenCompoundStutterRx.Replace(s, m =>
            {
                string candidate = "open" + m.Groups[2].Value.ToLowerInvariant();
                return isKnownCompound(candidate) ? m.Groups[1].Value + " " + candidate : m.Value;
            });
        }
        s = StutterWordRx.Replace(s, m => IntentionalRepeatWords.Contains(m.Groups[1].Value) ? m.Value : m.Groups[1].Value);
        if (s.Length >= 13)
        {
            s = RepeatedPhraseRx.Replace(s, m =>
            {
                string phrase = m.Groups[1].Value;
                if (IsIntentionalRepeatPhrase(phrase)) return m.Value;
                return phrase + m.Groups[2].Value;
            });
        }
        // Collapse immediately duplicated short command clauses ("Open YouTube Open YouTube." -> "Open YouTube."),
        // but keep explicit repeated actions ("scroll down scroll down", "left left") intact.
        s = ImmediateClauseRepeatRx.Replace(s, m =>
        {
            string phrase = m.Groups[1].Value;
            return IsIntentionalRepeatPhrase(phrase) ? m.Value : phrase;
        });
        if (HasSpaceBeforePunct(s)) s = SpaceBeforePunctRx.Replace(s, "$1");
        s = WhitespaceRx.Replace(s, " ").Trim();
        return s;
    }

    internal static int Distance(string a, string b)
    {
        a ??= ""; b ??= "";
        if (string.Equals(a, b, StringComparison.Ordinal)) return 0;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        if (b.Length > a.Length) (a, b) = (b, a);
        int len = b.Length + 1;
        Span<int> prev = len <= 65 ? stackalloc int[len] : new int[len];
        Span<int> cur = len <= 65 ? stackalloc int[len] : new int[len];
        for (int j = 0; j < len; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            char ca = a[i - 1];
            for (int j = 1; j < len; j++)
            {
                int cost = ca == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            Span<int> tmp = prev;
            prev = cur;
            cur = tmp;
        }
        return prev[b.Length];
    }

    static bool IsIntentionalRepeatPhrase(string phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase)) return false;
        string[] parts = phrase.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        for (int i = 0; i < parts.Length; i++)
            if (!IntentionalRepeatWords.Contains(parts[i])) return false;
        return true;
    }

    static string NormalizeAppName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string normalized = NonAlnumSpaceRx.Replace(value.ToLowerInvariant(), " ").Trim();
        return WhitespaceRx.Replace(normalized, " ");
    }

    /// <summary>Resolve one app argument against known aliases, tolerating small ASR slips.</summary>
    internal static string ResolveApp(string arg, (string[] aliases, string target, string label)[] apps)
    {
        if (string.IsNullOrWhiteSpace(arg) || apps == null) return null;
        string want = NormalizeAppName(arg);
        if (want.Length < 3) return null;
        string bestLabel = null, bestTarget = null;
        int bestDistance = int.MaxValue;
        bool tie = false;
        foreach (var app in apps)
        {
            if (app.aliases == null) continue;
            foreach (string alias in app.aliases)
            {
                string aliasNorm = NormalizeAppName(alias);
                if (aliasNorm.Length < 3) continue;
                // Short aliases must match exactly unless one is a prefix of the other: 1 arbitrary
                // edit on a 3-5 letter word turns unrelated words into apps (call->calc, point->paint,
                // cad->cmd, hat->cat), while "note"/"notes" truncation stays safe.
                int limit;
                if (aliasNorm.Length <= 5)
                    limit = aliasNorm.Length != want.Length &&
                        (aliasNorm.StartsWith(want, StringComparison.Ordinal) || want.StartsWith(aliasNorm, StringComparison.Ordinal)) ? 1 : 0;
                else
                    limit = aliasNorm.Length <= 6 ? 1 : 2;
                if (Math.Abs(want.Length - aliasNorm.Length) > limit) continue;
                if (aliasNorm.Contains(' ') != want.Contains(' ')) continue;
                int d = Distance(want, aliasNorm);
                if (d > limit) continue;
                if (d < bestDistance)
                {
                    bestDistance = d;
                    bestLabel = app.label;
                    bestTarget = app.target;
                    tie = false;
                }
                else if (d == bestDistance && (bestLabel != app.label || bestTarget != app.target))
                {
                    tie = true;
                }
            }
        }
        return tie || bestLabel == null ? null : bestLabel + "|" + bestTarget;
    }
}
