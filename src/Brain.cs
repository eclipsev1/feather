using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Lightning;

/// <summary>Real-time router: fires skills on PARTIAL speech, handles corrections and LIGHTNING mode.</summary>
public sealed class Brain
{
    sealed class NormalizedText
    {
        public string Raw = "";
        public string Text = "";
        public int[] Map = Array.Empty<int>();
    }

    static readonly string[] WakePrefixes =
    {
        "hey feather ", "hello feather ", "hi feather ", "feather ",
        "hey father ", "hello father ", "hi father ", "father ",
        "hey further ", "hello further ", "further ", "hey finder ", "finder ",
        "hey jarvis ", "hello jarvis ", "hi jarvis ", "jarvis ",
        "hey lightning ", "lightning ", "hey canary ", "canary ", "ok jarvis "
    };

    static readonly string[] CorrectionPrefixes =
    {
        "nope ", "no ", "actually ", "instead ", "i meant ", "i mean ", "wait ", "hold on ", "never mind ", "cancel that "
    };

    const string SpeedOnPattern =
        @"as\s+fast\s+as\s+you\s+(?:possibly\s+)?can" +
        @"|as\s+fast\s+as\s+possible" +
        @"|fast\s+as\s+you\s+(?:possibly\s+)?can" +
        @"|fast\s+as\s+possible" +
        @"|go\s+(?:super\s+|really\s+|ultra\s+)?fast(?:er|est)?" +
        @"|max\s+speed|maximum\s+speed|(?:lightning|ultrafast|ultra\s+fast)\s+mode|full\s+speed|go\s+nuts|turbo\s+mode|hurry\s+up|do\s+it\s+fast";

    static readonly Regex SpeedPrefixRx = new(@"^(?:" + SpeedOnPattern + @")(?:\s+|$)", RegexOptions.Compiled);
    static readonly Regex SpeedSuffixRx = new(@"\s*(?:" + SpeedOnPattern + @")$", RegexOptions.Compiled);
    static readonly Regex RawSpeedSuffixRx = new(@"(?:^|\s+)(?:" + SpeedOnPattern + @")\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpeedOffRx = new(@"\b(normal (?:speed|mode)|slow down|slow mode|regular (?:speed|mode)|standard (?:speed|mode)|calm down|stop (?:lightning|ultrafast|ultra fast)|(?:lightning|ultrafast|ultra fast)(?: mode)? off)\b", RegexOptions.Compiled);
    static readonly Regex PureSpeedOffRx = new(@"^(?:(?:turn|switch|flip|put)\s+off\s+(?:the\s+)?(?:lightning|ultrafast|ultra\s+fast)(?:\s+mode)?|(?:turn|switch|flip|put)\s+(?:the\s+)?(?:lightning|ultrafast|ultra\s+fast)(?:\s+mode)?\s+off|(?:disable|exit|deactivate|leave|stop)\s+(?:the\s+)?(?:lightning|ultrafast|ultra\s+fast)(?:\s+mode)?|(?:lightning|ultrafast|ultra\s+fast)(?:\s+mode)?\s+off|normal\s+(?:speed|mode)|regular\s+(?:speed|mode)|standard\s+(?:speed|mode)|slow\s+down|slow\s+mode)$", RegexOptions.Compiled);
    static readonly Regex PureSpeedOnRx = new(@"^(?:(?:turn|switch|flip|put|make)\s+on\s+(?:the\s+)?(?:lightning|lighting|light|ultrafast|ultra\s+fast)(?:\s+mode)?|(?:turn|switch|flip|make)\s+(?:it\s+)?(?:the\s+)?(?:lightning|ultrafast|ultra\s+fast)(?:\s+mode)?(?:\s+on)?|(?:put\s+it\s+in|go\s+(?:into|to)?|switch\s+to|enter|enable|activate|start|use)\s+(?:the\s+)?(?:lightning|lighting|ultrafast|ultra\s+fast)(?:\s+mode)?|(?:lightning|lighting|ultrafast|ultra\s+fast)(?:\s+mode)?(?:\s+on)?|go\s+(?:super\s+|really\s+|ultra\s+)?fast(?:er|est)?|speed\s+up|turbo(?:\s+mode)?)$", RegexOptions.Compiled);
    static readonly Regex PayloadControlRx = new(@"^(?<verb>say|speak|tell (?:me|them|him|her)|type|write)\s+(?<rest>.+)$", RegexOptions.Compiled);
    static readonly Regex PayloadRawRx = new(@"^\s*(?:say|speak|tell\s+(?:me|them|him|her)|type|write)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex DictatedQuoteRx = new(@"^(?:open\s+quote|quote)\s+(?<body>.*?)(?:\s+(?:close\s+quote|unquote))$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    static readonly Regex PoliteDeclineRx = new(@"^(?:no\s*,?\s*(?:thanks?|thank\s+you)|please\s+no|please\s+don'?t|i'?d\s+rather\s+not|not\s+now|no\s+need|(?:please\s+)?(?:don'?t|do\s+not|never))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex NegatedCommandRx = new(
        @"^(?:(?:no|nope|nah|wait|actually)[,.\s]+)*(?:please\s+)?(?:don'?t|do\s+not|never|avoid|stop\s+(?:me\s+)?from)\s+(?:open|open\s+up|launch|start|close|kill|quit|exit|click|tap|press|type|write|send|delete|remove|play|pause|resume|unpause|skip|seek|rewind|fast\s*forward|jump|advance|search|find|look\s+for|look\s+up|go\s+to|go\s+back|back|navigate|switch(?:\s+to)?|focus|scroll|drag|swipe|hover|point|touch|mute|unmute|set|turn|maximize|minimize|full\s*screen|fullscreen|zoom|pan|download|upload|buy|submit|post|call|install|enable|disable|reset|clear|erase|copy|paste|save|undo|redo|repeat|edit|modify|update|rename|fill|browse|watch|listen|record|show|hide|lock|shut\s*down|restart|reboot|sleep|hibernate|print|draw|highlight|select|bring\s+up|pull\s+up|do\s+(?:it|that)(?:\s+again)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex NegatedStatefulRx = new(
        @"^(?:(?:no|nope|nah)[,.\s]+)*(?:don'?t|do\s+not|never|not|no)\s+(?:more|again|go\s+back|back|undo|redo|repeat|do\s+(?:it|that)(?:\s+again)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex NegatedCorrectionTailRx = new(
        @"[,;]\s*(?:actually\s+|instead\s+|no\s+)?(?:open|launch|start|close|kill|click|tap|press|type|write|send|search|find|play|skip|seek|rewind|fast\s*forward|jump|advance|go\s+to|navigate|switch|focus|scroll|drag|mute|unmute|set|turn|delete|remove|maximize|minimize)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex MediaNextRx = new(
        @"^(?:next(?:\s+(?:track|song|video))?|skip(?:\s+(?:this|that|the))?(?:\s+(?:track|song|video|one|it))?|skip\s+to\s+(?:the\s+)?next(?:\s+(?:track|song|video|one))?|skip(?:\s+(?:forward|ahead)))$",
        RegexOptions.Compiled);
    static readonly Regex MediaPrevRx = new(
        @"^(?:previous(?:\s+(?:track|song|video))?|prev(?:\s+(?:track|song|video))?|last\s+(?:track|song|video)|skip\s+back|skip\s+to\s+(?:the\s+)?(?:previous|prev|last)(?:\s+(?:track|song|video|one))?)$",
        RegexOptions.Compiled);

    // Hoisted compiled hot-path regexes (routing eval + live voice router). Keeping these out of the
    // shared static Regex cache avoids repeated parsing and keeps per-route cost well under 250 us.
    static readonly Regex WhitespaceRx = new(@"\s+", RegexOptions.Compiled);
    static readonly Regex ByeRx = new(@"^(?:(?:bye|by|goodbye)(?:\s+(?:bye|feather|heather|father|further|finder|lightning|saturday|now|then))?|go\s+to\s+sleep|pause\s+listening|stop\s+(?:listening|working|completely|yourself|feather)|turn\s+off(?:\s+listening)?)$", RegexOptions.Compiled);
    static readonly Regex ArrowLeadRx = new(@"^(?:(?:ok|okay|alright|now|yeah|yes|so|just|well|um|uh|hey|feather)[,.\s]+)+", RegexOptions.Compiled);
    static readonly Regex ArrowLeadMatchRx = new(@"^(?:follow\s+my\s+instructions|listen\s+to\s+(?:me|my\s+moves)|do\s+this|press|hit|tap|move|go)[,.\s]+(.+)$", RegexOptions.Compiled);
    static readonly Regex ArrowPunctRx = new(@"[.,!?;:]+", RegexOptions.Compiled);
    static readonly Regex ArrowFillerRx = new(@"\b(?:and\s+then|and|then|arrow|key|keys)\b", RegexOptions.Compiled);
    static readonly Regex FollowInstructionsRx = new(@"\bfollow\s+my\s+instructions\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ScrollCommandRx = new(@"^(?:(?:now|just)\s+)?scroll(?:\s+(?:(?:a\s+bit|a\s+little(?:\s+bit)?|a\s+lot|back)\s+)?(up|down)(?:\s+(?:just\s+)?(?:a\s+bit|a\s+little(?:\s+bit)?|a\s+lot|a\s+few|more|slightly|some(?:\s+more)?))?(?:[.,\s]+more)*)?$", RegexOptions.Compiled);
    static readonly Regex ScrollBitRx = new(@"\b(?:bit|slightly|little|tiny)\b", RegexOptions.Compiled);
    static readonly Regex ScrollLotRx = new(@"\ba\s+lot\b", RegexOptions.Compiled);
    static readonly Regex MoreWordRx = new(@"\bmore\b", RegexOptions.Compiled);
    static readonly Regex RepeatLittleMoreRx = new(@"^(?:a\s+)?(?:little|bit)\s+more$", RegexOptions.Compiled);
    static readonly Regex RepeatEvenMoreRx = new(@"^(?:even|way|much|a\s+lot)\s+more$", RegexOptions.Compiled);
    static readonly Regex RepeatMoreRx = new(@"^more(?:[.,\s]+more)*$", RegexOptions.Compiled);
    static readonly Regex RepeatAgainRx = new(@"^(?:again|do\s+(?:it|that)\s+again|once\s+more|one\s+more\s+time|same\s+again|scroll\s+more|keep\s+scrolling|keep\s+going|keep\s+doing\s+that|further)$", RegexOptions.Compiled);
    static readonly Regex TabSwitchRx = new(@"^(?:(?:hey\s+)?feather[,.\s]+)?(?:(?:no|nope|nah|actually|instead|wait|hold\s+on|ok|okay|please|can\s+you|could\s+you)[,.\s]+)*(?:go\s+back\s+to|switch\s+back\s+to|back\s+to|return\s+to|go\s+to|switch\s+to)\s+(?:the\s+|my\s+)?([a-z0-9][a-z0-9\s\.\-]{0,30}?)(?:\s+(?:tab|app|application|window|browser))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TabSwitchRejectRx = new(@"\b(?:and|then|video|reaction|test|game|settings|bottom|top|page|second|minute|click|type|write|search|play|watch|new|next|prev(?:ious)?|last|first|other)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpecPreOpenRx = new(@"^(?:(?:uh|um|hey|ok|okay|alright|can\s+you|could\s+you|please)[,.\s]+)*(?:go\s+to|open|launch|switch\s+to)\s+(?:my\s+|the\s+)?(?<target>[a-z0-9][a-z0-9\s\-]{1,24}?)\s+(?:and|then)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpecPreOpenRejectRx = new(@"\b(?:don'?t|do\s+not|never|not|stop|cancel|wait|no|nope|nah)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    string lastSpecPreOpenKey = "";
    static readonly Regex PageNavQualifierRx = new(@"\b(?:homepage|home\s+page|home|main\s+page|front\s+page|start\s+page|feed|subscriptions?|inbox|notifications?|settings?|profile|library|history|trending|explore|channel|playlist|dashboard|account|billing)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    void TrySpeculativePreOpen(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || AgentLoop.IsRunning || Actions.IsDryRun) return;
        if (SpecPreOpenRejectRx.IsMatch(raw)) return;
        var m = SpecPreOpenRx.Match(raw.Trim());
        if (!m.Success) return;
        string target = m.Groups["target"].Value.Trim();
        if (target.Length < 2 || SoundMatch.IsPronounOrBlocked(target) || HasPageNavigationQualifier(target)) return;
        if (target.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 2) return;
        string key = target.ToLowerInvariant();
        if (string.Equals(Volatile.Read(ref lastSpecPreOpenKey), key, StringComparison.Ordinal)) return;
        Volatile.Write(ref lastSpecPreOpenKey, key);
        _ = Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (Actions.FocusWindowByName(target))
                { Program.Log($"spec-preopen focus '{target}' ({sw.Elapsed.TotalMilliseconds:0} ms)"); return; }
                IntPtr fg = Actions.ForegroundWindow();
                if (ShouldTryBrowserTabMatch(target, fg) && UiaBridge.FocusBrowserTabByName(target, fg, out string tab))
                { Program.Log($"spec-preopen tab '{target}' -> '{tab}' ({sw.Elapsed.TotalMilliseconds:0} ms)"); return; }
                if (Actions.TryOpenInstalledApp(target, out string app))
                { Program.Log($"spec-preopen app '{target}' -> '{app}' ({sw.Elapsed.TotalMilliseconds:0} ms)"); return; }
                string url = null;
                if (Knowledge.TryResolveCachedUrl(target, out string kUrl)) url = kUrl;
                else if (BrowserBookmarks.TryResolve(target, out string bUrl)) url = bUrl;
                if (!string.IsNullOrEmpty(url) && BrowserUrlHelpers.IsSafeNavigationUrl(url) && !PrivacyRedactor.HasSecret(url) && Actions.OpenTarget(url))
                { Program.Log($"spec-preopen url '{target}' -> '{BrowserUrlHelpers.SanitizedTabUrl(url)}' ({sw.Elapsed.TotalMilliseconds:0} ms)"); return; }
            }
            catch { }
        });
    }

    static bool HasPageNavigationQualifier(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        string t = target.Trim();
        return t.Contains(' ') && PageNavQualifierRx.IsMatch(t);
    }
    static readonly Regex DirectOpenAppRx = new(@"^(?:(?:no|nope|nah|actually|instead|now|stop|wait|hold\s+on)[,.\s]+)*(?:(?:open|launch|switch\s+to|focus)\s+(.+)|((?:the\s+)?[a-z0-9][a-z0-9\s\-]{2,32}\s+(?:app|application)))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex DirectOpenAppRejectRx = new(@"\b(?:then|in\s+a|new\s+tab|tab|website|site|url|video)\b|\band\s+(?:type|write|search|click|press|scroll|play|close|open|send|go|navigate|find|look|mute|set|turn)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TrailingFillerRx = new(@"(?:[\s,]+(?:too|also|as\s+well|either|please|pls|now|already|for\s+me|right\s+now|real\s+quick|thanks|thank\s+you))+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex DoubleCommaRx = new(@",\s*,+", RegexOptions.Compiled);
    static readonly Regex SelfCorrectedLeadRx = new(@"^(?:(?:open|close|click|play|search|find|type|focus|go\s+to|switch\s+to)[,.\s]+)+(?:(?:uh|um|er|wait|no|sorry|actually)[,.\s]+)*(?:(?:can|could|would)\s+(?:you|u)\s+(?:please\s+)?)?((?:open|close|click|play|search|find|type|focus|go\s+to|switch\s+to)\b.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SelfCorrectedStopRx = new(@"^(?:(?:no|nope|nah|ok|okay|wait)[,.\s]+)*stop(?:[,.\s]+stop)*[,.\s]+(?:(?:ok|okay|actually|instead|now)[,.\s]+)*((?:play\s+(?:online|bots|a\s+game)|open|go\s+to|search|click|switch\s+to)\b.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpeedConnectorRx = new(@"\b(?:in|with|and|using)\s*([.!?,]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpaceBeforePunctRx = new(@"\s+([.!?,])", RegexOptions.Compiled);
    static readonly Regex SpeedLeadAfterSentenceRx = new(@"(?:^|[.!?]\s+)(?:(?:can|could|would)\s+you\s+)?(?:use|yes|yeah|yep|ok|okay)[.!?,\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex MultiSentencePunctRx = new(@"(?:[.!?]\s*){2,}", RegexOptions.Compiled);
    static readonly Regex QuestionWakeStripRx = new(@"\b(?:feather|heather|father|further|finder|jarvis|lightning)\b", RegexOptions.Compiled);
    static readonly Regex QuestionGreetingRx = new(@"^(?:hello|hi|hey|yo|sup|good morning|good evening|can you hear me|you there|are you there)$", RegexOptions.Compiled);
    static readonly Regex QuestionQMarkRx = new(@"\b(?:you|your|feather|this|that|here|screen|window|page|app|score|game|video|tab|file|code|time|date|weather|what|who|why|how|where|when|which)\b", RegexOptions.Compiled);
    static readonly Regex QuestionWordRx = new(@"\b(?:screen|see|window|page|app|what|who|why|how|where|when|explain|summari[sz]e|describe|translate|tell me|read|help me|check|show me|look at)\b", RegexOptions.Compiled);
    static readonly Regex ActionLeadStrip1Rx = new(@"^(?:(?:yeah|yes|yep|ok|okay|alright|hey|hello|hi|dude|bro|yo|man|bruh|just|actually|go\s+(?:ahead\s+and|lightning)|let'?s|how about|can we|um|uh|oh|so|well|now|no|nah|nope|you aren'?t|you didn'?t|you don'?t|lightning mode|ultrafast|ultra\s+fast|as fast as you(?: possibly)? can|i want you to|want you to|can you not)[,.\s]+)+", RegexOptions.Compiled);
    static readonly Regex ActionLeadStrip2Rx = new(@"^(?:feather|heather|father|further|finder|jarvis|lightning)[,.\s]+", RegexOptions.Compiled);
    static readonly Regex ActionLeadStrip3Rx = new(@"^(?:please\s+|can you\s+(?:actually\s+|just\s+|also\s+)?|could you\s+(?:actually\s+|just\s+|also\s+)?|would you\s+(?:actually\s+|just\s+|also\s+)?|will you\s+|try\s+to\s+|actually\s+|also\s+|now\s+|just\s+)+", RegexOptions.Compiled);
    static readonly Regex ActionNegatedRx = new(@"^(?:don'?t|do\s+not|never|you\s+shouldn'?t|shouldn'?t|please\s+(?:don'?t|do\s+not|no)|no\s+thanks?|no\s+thank\s+you|i'?d\s+rather\s+not|not\s+now|no\s+need)\b", RegexOptions.Compiled);
    static readonly Regex ActionNegatedTailRx = new(@"[,;.]|\b(?:just|instead|but)\b", RegexOptions.Compiled);
    static readonly Regex ActionQuestionLeadRx = new(@"^(?:what|why|how|who|when|where|which|is|are|do(?!\s+(?:it|that|this)\b)|does|did|see|hear)\b", RegexOptions.Compiled);
    static readonly Regex ActionMidRequestRx = new(@"\b(?:can you|could you|please|now|want you to|go lightning|let'?s)\s+(?:(?:actually|just)\s+)?(?:open|launch|start|click|type|write|close|kill|find|search|look\s+for|browse|apply|check\s+out|pull\s+up|bring\s+up|play|go\s+(?:to|into)|jump\s+(?:to|into)|switch\s+(?:to|into)|head\s+to|skip|seek|jump|rewind|fast\s*forward|mute|unmute|set|turn|place|put|maximize|minimize|expand|full\s*screen|fullscreen|try\s+again)\b", RegexOptions.Compiled);
    static readonly Regex ActionPlayUntilRx = new(@"\bplay\b.*\b(?:continuously|until\s+i\s+stop|for me)\b", RegexOptions.Compiled);
    static readonly Regex ActionWinRx = new(@"\b(?:win\s+the\s+game|move\s+the\s+tiles|beat\s+(?:my|the)\s+(?:high\s+score|best)|try\s+again|do\s+(?:it|that)\s+again|keep\s+going)\b", RegexOptions.Compiled);
    static readonly Regex ActionQuestionVerbRx = new(@"^(?:open|launch|click|tap|type|write|press|scroll|drag|close|play|search|look\s+for|browse|go\s+(?:to|into)|jump\s+(?:to|into)|switch\s+(?:to|into)|head\s+to|skip|seek|jump|rewind|fast\s*forward|mute|unmute|set|turn|place|put|maximize|minimize|expand|full\s*screen|fullscreen)\b", RegexOptions.Compiled);
    static readonly Regex ActionVerbStartRx = new(@"^(?:(?:open|launch|start|create|make|write|type|press|click|double click|right click|tap|point|show me where|scroll|drag|slide|hover|check(?:\s+out)?|uncheck|toggle|move|copy|paste|save|download|upload|rename|fill|set|change|turn|enable|disable|add|remove|find(?:\s+me)?|browse|look\s+for|go\s+(?:to|into)|jump\s+(?:to|into)|head\s+to|navigate|switch(?:\s+(?:to|into))?|close|kill|quit|terminate|minimize|maximize|full\s*screen|fullscreen|select|delete|play|playing|place|put|build|edit|send|post|search|google|look up|call|schedule|book|order|swipe|restore|retry|reload|restart|dismiss|skip(?:\s+to)?|seek|rewind|fast\s*forward|go\s+halfway|put\s+it\s+halfway|mute|unmute|accept|confirm|continue|resume|follow|watch|walk|zoom|pan|submit|reply|pull\s+up|bring\s+up)\b|tell\s+(?!me\b))", RegexOptions.Compiled);
    static readonly Regex ActionLooseRx = new(@"\b(?:click it|click the|click on|open it|play it|open a new|type in|scroll down|scroll up|full\s*screen|fullscreen|start playing|keep playing|keep\s+(?:[a-z]+\s+)?[a-z]{3,}ing)\b", RegexOptions.Compiled);
    static readonly Regex ActionCompoundRx = new(@"\b(?:and then|then|and)\b.*\b(?:open|type|click|press|search|write|save|close|scroll|drag|play|playing|place|put)\b", RegexOptions.Compiled);
    static readonly Regex FollowUpActionRx = new(@"\b(?:browser|tab|window|youtube|search|look\s+for|find|open|browse|play|click|type|volume|mute|skip|seek|screen|page|app|not\s+\S+)\b", RegexOptions.Compiled);
    static readonly Regex SteerWordRx = new(@"\b(?:no|nope|nah|actually|instead|meant|wait|hold\s+on|stop|pause|unpause|cancel|open|close|kill|focus|switch|click|tap|press|type|write|say|send|search|find|play|keep|continue|resume|again|retry|go\s+on|do\s+that|faster|slower|lightning|normal|scroll|drag|hover|point|undo|back|yes|yeah|yep|sure|refresh|reload|skip|seek|rewind|fast\s*forward|mute|unmute|volume|new\s+game|restart|reset|until|when|once|after|reach|score|thousand|hundred|\d{2,}|left|right|up|down|enter|tab|esc|full\s*screen|fullscreen|higher|lower|bigger|smaller|more|less|better|harder|that|this|there|here|other|another|first|second|third|fourth|next|previous|prev|top|bottom|middle|halfway|center|corner|chrome|brave|helium|browser|youtube|email|chat)\b", RegexOptions.Compiled);
    static readonly Regex SteerQuestionRx = new(@"\b(?:why\s+didn'?t\s+you|why\s+did\s+you|what\s+are\s+you|did\s+you|are\s+you|can\s+you|could\s+you|do\s+you\s+see|what'?s\s+the\s+score|you\s+missed|it'?s\s+(?:at|already|over|past))\b", RegexOptions.Compiled);
    static readonly Regex BareIncompleteSteerRx = new(@"^(?:open|launch|close|click|tap|press|scroll|type|write|focus|switch|search|go|find|show|check|run|start|make|move|put|drag|look|look\s+for|read|see|turn|keep|let|want|watch|select|delete|remove|save|send|edit|navigate|can|could|hey|ok|okay|can\s+you|could\s+you|would\s+you|will\s+you|can\s+u|could\s+u|would\s+u)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex BareIncompleteVerbRx = new(@"^(?:open|open\s+up|launch|start|close|focus|switch(?:\s+to)?|click|tap|press|type|write|drag|move|put|set|turn|search|look\s+for|navigate|select|delete|remove|save|send|edit|check|show|find|go)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex SteerFillerTokenRx = new(@"^(?:uh|uhh|um|umm|er|erm|ah|oh|hmm+|huh|mm+|mhm|hey|hi|hello|ok|okay|alright|well|so|anyway|like|just|please|thanks|thank|thank\s+you|sorry|pardon|really|wow|you|i|we|they|he|she|me|him|her|them|my|your|our|their|the|a|an|this|that|these|those|it|it'?s|is|are|was|were|be|been|being|do|does|did|and|or|but|then|now|here|there|what|why|how|who|where|when|which)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex PossessiveChatterSteerRx = new(@"^(?:my|your|his|her|their|our)\s+(?:first|second|third|fourth|last|next)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex MediaWindowRx = new(@"\b(?:youtube|twitch|vimeo|netflix|plex|bilibili|dailymotion|spotify|soundcloud|video|player|watch|mpv|vlc)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SeekHalfwayRx = new(@"^(?:skip|jump|seek|go|move)(?:\s+(?:it|the\s+video|video|ahead|forward))?(?:\s+to)?(?:\s+exactly)?\s+(?:the\s+)?(?:half\s*way(?:\s+(?:point|mark))?|middle)(?:\s+(?:through|in|of|into)(?:\s+(?:(?:the|this|that|my|your)\s+)?[a-z0-9]+(?:\s+(?!and\b|then\b)[a-z0-9]+){0,3})?)?$", RegexOptions.Compiled);
    static readonly Regex SeekEndRx = new(@"^(?:skip|jump|seek|go|move)\s+(?:to\s+)?(?:the\s+)?(?:end|end\s+of\s+(?:the\s+|this\s+)?video)$", RegexOptions.Compiled);
    static readonly Regex SeekStartRx = new(@"^(?:skip|jump|seek|go|move)\s+(?:to\s+)?(?:the\s+)?(?:beginning|start|beginning\s+of\s+(?:the\s+|this\s+)?video|start\s+of\s+(?:the\s+|this\s+)?video)$", RegexOptions.Compiled);
    static readonly Regex SeekAbsSecondsRx = new(@"^(?:skip|jump|seek|go|move)\s+(?:to|at)\s+(?:the\s+)?(\d{1,4})\s*(s|sec|secs|second|seconds|m|min|mins|minute|minutes)(?:\s+mark)?$", RegexOptions.Compiled);
    static readonly Regex SeekDeltaShortRx = new(@"^(?:skip|jump|seek|advance|move)\s+(\d{1,3}|a|an|one)\s*(s|sec|secs|second|seconds|m|min|mins|minute|minutes)$", RegexOptions.Compiled);
    static readonly Regex SeekPercentRx = new(@"^(?:skip|jump|seek|go|move)(?:\s+(?:it|the\s+video|video))?\s+(?:to|at)\s+(?:exactly\s+)?(\d{1,2})\s*(?:%|percent)(?:\s+(?:through|in|of\s+(?:the|this)\s+video))?$", RegexOptions.Compiled);
    static readonly Regex SeekTimestampRx = new(@"^(?:skip|jump|seek|go)\s+(?:to|at)\s+(\d{1,2}):(\d{2})(?::(\d{2}))?$", RegexOptions.Compiled);
    static readonly Regex SeekDeltaLongRx = new(@"^(rewind|go\s+(?:back|forward|ahead)|(?:skip|jump|seek|move)\s+(?:back|forward|ahead)|fast\s+forward)\s+(\d{1,3}|a|an|one)\s*(s|sec|secs|second|seconds|m|min|mins|minute|minutes)$", RegexOptions.Compiled);

    // Compiled Route/command regexes (hoisted so Brain never thrashes the 15-entry static Regex cache).
    static readonly Regex BareWakeGreetingRx = new(@"^(?:(?:hey|hello|hi|yo)[.,?!\s]+)+(?:feather|father|further|finder|jarvis)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex InitialGreetingRx = new(@"^(?:hello|hi|hey)(?:\s+(?:feather|father|further|finder|jarvis))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex PresenceCheckRx = new(@"^(?:(?:can|do)\s+(?:you|u)\s+hear\s+me(?:\s+(?:now|yet))?|(?:are\s+)?(?:you|u)\s+there|(?:are\s+)?(?:you|u)\s+listening|is\s+(?:this|the)\s+mic\s+(?:on|working))$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VoiceEnrollRx = new(@"^(?:enroll|learn|save|register)\s+my\s+voice$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VoiceForgetRx = new(@"^(?:forget|clear|reset|remove|delete)\s+my\s+voice(?:print)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex QuitCommandRx = new(@"^(?:(?:close|quit|exit|shut\s*down)\s+(?:yourself|your\s+self|feather(?:\s+app)?|lightning)|turn\s+off\s+(?:yourself|your\s+self|feather(?:\s+app)?))$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // Explicit requests for Feather itself to close/quit, with ASR lead-in fluff or polite wrappers
    // ("okay goodbye, can you close yourself?", "I'll anticipate. Okay. Uh goodbye. Can you close yourself?").
    // Targets are limited to Feather itself so "close this window" / "close chrome" / "close the tab" never match.
    static readonly Regex SelfQuitClauseSplitRx = new(@"[.!?;]+", RegexOptions.Compiled);
    static readonly Regex SelfQuitClauseRx = new(
        @"^(?:(?:please|kindly|just|now|ok|okay|alright|so|well|um|uh|uhh|umm|er|erm|ah|oh|hmm|huh|mm|hey|feather|lightning|goodbye|bye|thanks|thank\s+you)[\s,]+)*" +
        @"(?:i\s+(?:want|need|would\s+like)\s+you\s+to\s+|go\s+ahead\s+and\s+)?" +
        @"(?:(?:can|could|would|will)\s+you\s+(?:please\s+)?)?" +
        @"(?:(?:please|kindly|just)\s+)?" +
        @"(?:" +
          @"(?:close|quit|exit|kill)\s+(?:yourself|your\s+self|your\s+screen|your\s+scream|feather(?:\s+app)?|feather'?s(?:\s+(?:window|app))?)(?:\s+down)?" +
          @"|(?:shut(?:\s+down)?|turn(?:\s+off)?|power(?:\s+off)?)\s+(?:yourself|your\s+self|your\s+screen|your\s+scream|feather(?:\s+app)?|feather'?s(?:\s+(?:window|app))?)(?:\s+(?:down|off))?" +
        @")" +
        @"(?:[\s,]*(?:please|now|right\s+now|down|off|thanks|thank\s+you|for\s+me))*" +
        @"(?:\s+(?:and|then)\s+.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SelfQuitNegationRx = new(@"\b(?:don'?t|dont|do\s+not|never|not|avoid|won'?t|wouldn'?t|shouldn'?t|cannot|can'?t)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex CompoundClauseSplitRx = new(@"(?:^|\s+)(?:and|then)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex PreQuitLeadRx = new(@"^(?:(?:ok|okay|alright|so|then|and|now|please|just|first|no|nope|nah|actually|instead|go\s+ahead\s+and|can\s+you|could\s+you|would\s+you|will\s+you)[,.\s]+)+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex CancelLeadInRx = new(@"^(?:(?:ok|okay|alright|no|nope|nah|wait|actually|well|so|uh|uhh|um|umm|er|erm|hmm|huh)[,.\s]+)*(?:(?:nevermind|never\s+mind)(?:\s+that)?|scratch\s+that|forget\s+(?:it|that))\b[\s,.\-!?]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex PendingVerbRx = new(@"^(?:open|launch|start|close|focus(?:\s+on)?|switch\s+to|go\s+to)(?:\s+(?:the|a|an|my|your))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex PendingCleanNounRx = new(@"^[a-z0-9][a-z0-9'\-]*(?:\s+[a-z0-9][a-z0-9'\-]*){0,2}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TileGameTitleRx = new(@"\b2048\b|\bsliding\s+tiles?\b|\bnumber\s+tiles?\b|\btile\s+puzzle\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TilePlayRx = new(@"^(?:play(?:\s+(?:it|this|that|this\s+game|the\s+game|the\s+puzzle|2048))?|keep\s+playing(?:\s+it)?|continue\s+playing(?:\s+it)?|resume\s+playing(?:\s+it)?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly HashSet<string> PendingNounReject = new(StringComparer.OrdinalIgnoreCase)
    {
        "yes", "yeah", "yep", "yup", "no", "nope", "nah", "ok", "okay", "alright", "sure",
        "thanks", "thank", "please", "what", "why", "how", "who", "when", "where", "which",
        "is", "are", "do", "does", "did", "can", "could", "would", "will", "should",
        "it", "that", "this", "them", "those", "these", "one", "more", "again", "stop", "wait",
        "cancel", "nevermind", "never", "forget", "scratch", "sorry", "hello", "hi", "hey", "feather", "lightning",
        "bye", "goodbye", "quit", "exit", "abort", "and", "then", "or", "but",
        "open", "close", "focus", "switch", "launch", "start", "play", "scroll", "click", "type", "write",
        "say", "speak", "send", "press", "delete", "remove", "go", "back", "next", "previous", "prev", "the", "a", "an"
    };
    static readonly Regex PlayingWordRx = new(@"\bplaying\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex SpeedTrailingPolitenessRx = new(@"\s+(?:please|now|right\s+now)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex SpeedDupPrefixRx = new(@"^((?:turn|switch|flip|put|make|go)\s+(?:on|off|into|to))\b(?:[.,!?\s]+\1\b)+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex SpeedDupTurnRx = new(@"^(turn\s+(?:on|off))\b(?:[.,!?\s]+\1\b)+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex SpeedDupToggleRx = new(@"^(turn\s+on\s+(?:the\s+)?(?:lightning|lighting|light|ultrafast|ultra\s+fast)(?:\s+mode)?)[.,!?\s]+(?:stop|wait|no)[.,!?\s]+\1$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex MultiSpeedOnlyRx = new(@"^(?:(?:go\s+(?:super\s+|really\s+|ultra\s+)?fast(?:er|est)?|fast\s+as\s+(?:you\s+)?(?:possibly\s+)?can|as\s+fast\s+as\s+(?:you\s+(?:possibly\s+)?can|possible)|speed\s+up|turbo(?:\s+mode)?|(?:turn\s+on\s+)?(?:the\s+)?(?:lightning|lighting|ultrafast|ultra\s+fast)(?:\s+mode)?)\s*[,.\?!\s]*)+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ClearLogCommandRx = new(@"^(?:clear|clear log)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // Optional single modifier before a media noun ("pause the YouTube video", "resume the Twitch stream")
    // without matching non-media objects ("pause the download", "play the game").
    const string MediaNounPattern = @"(?:music|song|video|track|audio|playback|movie|player|stream|clip|episode|media|tab)";
    const string MediaObjectPattern = @"(?:it|that|(?:the\s+)?(?:[a-z]+\s+)?" + MediaNounPattern + @")";
    // Legacy site token kept only where the original unpause/resume/continue branches accepted it.
    const string MediaLegacyObjectPattern = @"(?:it|that|youtube|(?:the\s+)?(?:[a-z]+\s+)?" + MediaNounPattern + @")";
    static readonly Regex MediaPauseCommandRx = new(@"^pause(?:\s+" + MediaLegacyObjectPattern + @")?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex QuotedTypeStartRx = new(@"^(?:type|write)\s+[""'\u201C\u201D]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex DictatedTypeStartRx = new(@"^(?:type|write)\s+(?:open\s+)?quote\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex WriteInRx = new(@"^(?:type|write)\s+(.+?)\s+(?:in|into|to|on|at)\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex WriteDeicticTargetRx = new(@"^(?:it|that|there|this|here|(?:right|over)\s+(?:there|here)|the\b|that\b|this\b|my\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex PronounPayloadRx = new(@"^(?:it|that|this|them|those)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CompoundTargetRx = new(@"\b(?:and|then)\s+\S", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CompoundPayloadRx = new(@"\b(?:and|then)\s+(?:press|hit|click|send|save|close|open|type|write|say|speak|play|scroll|go|enter)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex RawCompoundPayloadRx = new(@"[.,;]\s+(?:press|hit|click|send|save|close|open|type|write|say|speak|play|scroll|go|enter)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex RawCompoundTargetRx = new(@"[,;]\s+(?!(?:please|pls|thanks|thank\s+you|now|also|too|as\s+well)\b)\S", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex DeicticTypeTargetRx = new(@"^(?:type|write)\s+(?:(?:in|into|inside|on|at)\s+\S|(?:it|that|this)\s+(?:(?:right|over)\s+)?(?:there|here)\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CompoundActionTailRx = new(@"\b(?:and|then)\s+(?:open|click|type|write|paste|copy|save|send|scroll|press|close|switch|mute|set)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex TellTimeGuardRx = new(@"^(?:what time is it|what's the time|whats the time|tell me the time)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex PayloadQuestionRx = new(@"^(?:what|what's|whats|who|who's|whos|which|how|how's|hows|where|where's|wheres|when|when's|whens|why|see|hear|explain|summari[sz]e|describe|translate|read|tell me (?:about|what|why|how)|can you (?:see|hear|explain|tell|read)|do you (?:see|hear|know|think)|are you)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex PayloadMetaTypeRx = new(@"^(?:type|write|say|speak)\s+(?:using|with|via|by|through|on my|in my|properly|correctly|faster|better)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex PayloadTypeSayRx = new(@"^(?:type|write|say|speak)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex QuoteCharsRx = new(@"[""'\u201C\u201D]", RegexOptions.Compiled);
    static readonly Regex PayloadChatRx = new(@"\b(?:in(?:\s+the)?\s+chat|to\s+the\s+model|and\s+(?:click\s+)?(?:send|say|type|press))\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex SayInChatRx = new(@"^(?:(?:type|write|say)\s+and\s+(?:say|type|send)|(?:say|tell|type|write)\b.*\b(?:in(?:\s+the)?\s+chat|to\s+the\s+(?:model|chat)|and\s+(?:click\s+)?send))\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex TellTimeRx = new(@"^tell me (?:the time|what time is it|what's the time|whats the time|current time)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex QuotedPayloadStartRx = new(@"^(?:say|speak|tell\s+(?:me|them|him|her)|type|write)\s+[""'\u201C\u201D]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex DictatedPayloadStartRx = new(@"^(?:say|speak|tell\s+(?:me|them|him|her)|type|write)\s+(?:open\s+)?quote\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex StartsWithNegationRx = new(@"^(?:don'?t|do\s+not|never|avoid|please\s+(?:don'?t|do\s+not|no)|no\s+thanks?|no\s+thank\s+you|i'?d\s+rather\s+not|not\s+now|no\s+need)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // A negated clause followed by a replacement action ("don't open notepad, open calculator").
    // Only positive, non-destructive verbs are accepted as the replacement so a negated sentence
    // can never be turned into a close/kill/delete action.
    static readonly Regex NegatedCorrectionTailSplitRx = new(
        @"[.,;]\s*(?:actually\s+|instead\s+|no\s+|sorry\s+|ok\s+|okay\s+)*(?=(?:open|launch|start|click|tap|press|type|write|search|find|play|skip|seek|rewind|fast\s*forward|jump|advance|go\s+to|navigate|switch(?:\s+to)?|focus|scroll|drag|maximize|minimize|set|turn\s+on|enable|unmute)\b\s+\S)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpeedLeftoverRx = new(@"^(?:(?:turn|switch|flip|put|go|enter|enable|activate|use|set|in)\s*(?:on|to|into)?|on)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex HelpMeRx = new(@"^help me\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex HelpActionVerbRx = new(@"\b(?:open|click|type|write|close|kill|find|search|send|post|drag|scroll|fix|fill|set|switch|go to)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenTypeRx = new(@"^(?:open|launch|start)\s+(.+?)\s+(?:and|then)\s+(?:type|write)\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenTypeTailRx = new(@"\b(?:and|then)\s+(?:press|hit|click|close|save|send|search|type|write|say|speak|open|play|scroll|go|switch|focus|mute|set|turn)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex RawOpenTypeTailRx = new(@"[.,;]\s+(?:press|hit|click|close|save|send|search|type|write|say|speak|open|play|scroll|go|switch|focus|mute|set|turn|enter)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex AndThenRx = new(@"\b(?:and|then)\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenSearchRx = new(@"^(?:open|launch|start)\s+(.+?)\s+(?:and|then)\s+(?:search|look up|google)\s+(?:for\s+)?(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenSearchTailRx = new(@"\b(?:and|then)\s+(?:open|click|play|type|write|scroll|press|select|watch|read|summari[sz]e|download|send|save|copy|close|go|switch|mute|set)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex RawOpenSearchTailRx = new(@"[.,;]\s+(?:open|click|play|type|write|scroll|press|select|watch|read|summari[sz]e|download|send|save|copy|close|go|switch|mute|set)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenNewTabRx = new(@"^(?:open|start|launch|make|add|create)\s+(?:up\s+)?(?:a\s+|one\s+|the\s+)?(?:new\s+)?(?:browser\s+)?tab$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenSettingsPageRx = new(@"^open\s+.+\s+(?:settings|page)\.?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenCompoundRx = new(@"^(?:open|launch|start|bring\s+up|pull\s+up|go\s+to|take\s+me\s+to)\s+.+\s+(?:and|then)\s+(?:play|search|look\s+for|find|type|write|click|go|watch|open|message|send|scroll|press|close|switch|mute|set|turn|read|summari[sz]e|download|save|copy|reply|fill|check|compute|calculate)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenRx = new(@"^(?:open|launch|start|bring up|pull up|run|go to|take me to)\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex RawOpenPunctRx = new(@"[.,;]\s+(?:open|close|click|type|write|press|scroll|search|play|kill|switch|focus|send|save|copy|paste|launch|start|go|turn|set)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex StartPlayingArgRx = new(@"^(?:playing|doing|working|talking|running|moving|typing|scrolling|clicking|searching|watching)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex StartGameRx = new(@"^start\s+(?:a\s+|the\s+|my\s+)?(?:new\s+|another\s+)?(?:game|match|round|level|run|quiz|test|timer|stopwatch|recording|over|again)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ArticlePronounRx = new(@"^(?:it|that|this|the|a|an)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenRawRx = new(@"^(?:open|launch|start|bring\s+up|pull\s+up|run|go\s+to|take\s+me\s+to)\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenCommaConjunctionRx = new(@"[,;]\s*(?:then|and)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex UrlLeadingArticleRx = new(@"^(?:(?:the|a|an|my|your)\s+)+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex LooksDomainRx = new(@"^(?:www\.)?[a-z0-9-]+(?:\.[a-z0-9-]+)*\.(?:com|net|org|io|ai|dev|app|gg|tv|co|edu|gov)(?::\d{1,5})?(?:[/?#]\S*)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex AndThenWordRx = new(@"\b(?:and|then)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex OpenEntityHintRx = new(@"\b(?:video|launch|latest|stream|email|inbox|post|page|channel|first|second|third|new)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex RawCloseCompoundPunctRx = new(@"[.,;]\s+(?:open|close|kill|click|type|write|press|scroll|search|play|switch|focus|send|save|copy|paste|launch|start|go|turn|set)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex KillRx = new(@"^(?:kill|force\s+close|force\s+quit|terminate|end|quit|exit)\s+(?:the\s+|my\s+)?(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CloseOtherTabRx = new(@"^close\s+(?:the\s+|my\s+)?(?:other|previous|prev|last)\s+(?:tab|page)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CloseSimpleTargetRx = new(@"^close\s+(?:(?:the|this|that|my|current|active|open|browser|chrome|google\s+chrome|brave|edge|microsoft\s+edge|firefox|opera|arc|helium|safari)\s+)*(?:tab|video|page|stream)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex NamedTabRx = new(@"^close\s+(?:the\s+|my\s+)?(.+?)\s+(?:tab|page|video|stream)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CloseAppRx = new(@"^close\s+(?:the\s+|my\s+)?(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex InAppSuffixRx = new(@"\s+in\s+\S.*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex SwitchAppRx = new(@"^(?:switch\s+to|focus|focus\s+on)\s+(?:the\s+|my\s+)?(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex GoogleSearchRx = new(@"^google\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex AppVolumeRx = new(@"^(?:set|turn|put|change|drop|raise|lower)\s+(?:the\s+)?(this\s+app|active\s+app|current\s+app|this\s+window|the\s+browser|the\s+game|[a-z0-9][a-z0-9\-]{1,20})(?:'s)?\s+(?:volume|sound|audio)(?:\s+(?:down|up))?\s+to\s+(\d{1,3})\s*(?:%|percent)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex MasterVolumeRx = new(@"\b(?:(?:set|turn|put|change|drop|raise|lower)\s+(?:the\s+)?(?:volume|sound|audio|it)(?:\s+(?:down|up))?\s+(?:to|at)|volume(?:\s+(?:to|at))?)\s+(\d{1,3})\s*(?:%|percent)?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex AppMuteRx = new(@"^(unmute|mute)\s+(?:the\s+)?(this\s+app|active\s+app|current\s+app|this\s+window|this|it|browser|game|[a-z0-9][a-z0-9\s\-]{1,22})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VolumeUpRx = new(@"^(?:(?:turn\s+up\s+(?:the\s+)?volume|turn\s+(?:the\s+)?volume\s+up|turn\s+it\s+up|volume\s+up|louder|make\s+it\s+louder|raise\s+(?:the\s+)?volume|increase\s+(?:the\s+)?volume|crank\s+(?:it|the\s+volume)\s+up)(?:\s+(?:a\s+bit|a\s+little(?:\s+bit)?|slightly|more))?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VolumeDownRx = new(@"^(?:(?:turn\s+down\s+(?:the\s+)?volume|turn\s+(?:the\s+)?volume\s+down|turn\s+it\s+down|volume\s+down|quieter|make\s+it\s+quieter|lower\s+(?:the\s+)?volume|decrease\s+(?:the\s+)?volume|reduce\s+(?:the\s+)?volume|crank\s+(?:it|the\s+volume)\s+down)(?:\s+(?:a\s+bit|a\s+little(?:\s+bit)?|slightly|more))?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex UnmuteRx = new(@"^(?:unmute)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex MuteRx = new(@"^(?:mute)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex MediaPlayPauseRx = new(
        @"^(?:" +
          @"pause(?:\s+" + MediaLegacyObjectPattern + @")?" +
          @"|un[\s-]*pause(?:\s+" + MediaLegacyObjectPattern + @")?" +
          @"|play\s+(?:the\s+)?(?:[a-z]+\s+)?" + MediaNounPattern +
          @"|play\s+pause" +
          @"|resume(?:\s+" + MediaLegacyObjectPattern + @")?" +
          @"|continue\s+" + MediaLegacyObjectPattern +
        @")$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex MediaIndirectPauseRx = new(
        @"^(?:(?:throw|put|set|place|drop|get|have)\s+(?:it|that|this|the\s+(?:[a-z]+\s+)?" + MediaNounPattern + @")\s+(?:on|to|into)\s+pause(?:\s+now)?|(?:pause|freeze)\s+(?:it|that|this|the\s+(?:[a-z]+\s+)?" + MediaNounPattern + @")|turn\s+(?:it|that|this)\s+off)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex MediaIndirectResumeRx = new(
        @"^(?:(?:turn|switch|put|set|bring|get)\s+(?:it|that|this|things|the\s+(?:[a-z]+\s+)?" + MediaNounPattern + @")\s+back\s+on|(?:turn|switch)\s+(?:it|that|this)\s+on|(?:resume|unpause|continue|play)\s+(?:it|that|this|the\s+(?:[a-z]+\s+)?" + MediaNounPattern + @"))$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex MidSelfCorrectionRx = new(
        @"^(?<head>.+?)\s*[,;]?\s+(?:no[,\s]+wait|wait[,\s]+no|sorry[,\s]+actually|actually[,\s]+no|no[,\s]+actually|uh[,\s]+no|i\s+mean|i\s+meant)\s*[,;]?\s+(?<tail>(?:open|launch|start|close|kill|click|tap|press|type|write|send|search|find|play|pause|resume|unpause|skip|seek|rewind|go\s+to|switch\s+(?:to)?|focus|scroll|drag|mute|unmute|set|turn|maximize|minimize|show|make|put|bring|watch|look\s+for|browse)\b.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RetryFollowUpRx = new(@"^(?:try\s+(?:it\s+|that\s+)?again|retry|again|once\s+more|one\s+more\s+time|do\s+(?:it|that)\s+again|repeat\s+(?:it|that))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ContinueFollowUpRx = new(@"^(?:keep\s+going|go\s+on|continue|carry\s+on|resume)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex OtherChoiceFollowUpRx = new(@"^(?:no[,\s]+)?(?:the\s+)?other\s+(?:one|option|choice|tab|video|result|link|item|window|app)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex MediaStopRx = new(@"^stop(?:\s+" + MediaLegacyObjectPattern + @")$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ShowDesktopRx = new(@"^(?:show\s+desktop|minimize\s+everything|minimize\s+all)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex SwitchWindowRx = new(@"^(?:switch\s+window|alt\s+tab|next\s+window)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CloseWindowRx = new(@"^(?:close\s+(?:this\s+|the\s+)?window)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex LockCommandRx = new(@"^(?:lock\s+(?:my\s+|the\s+)?(?:pc|computer|screen|windows)|lock\s+it)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ScreenshotRx = new(@"^(?:take\s+a\s+screenshot|screenshot|screen\s+shot|grab\s+the\s+screen)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CurrentTimeRx = new(@"^(?:what\s+time\s+is\s+it|what'?s\s+the\s+time|tell\s+me\s+the\s+time|current\s+time)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex FollowInstructionsCommandRx = new(@"^(?:(?:now|ok|okay|alright|please|just)[,.\s]+)*(?:follow\s+my\s+instructions|listen\s+to\s+my\s+moves)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ClickRx = new(@"^(?:click|tap|press)\s+(?:on\s+)?(?:the\s+)?(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ClickSeekSpatialRx = new(@"\b(?:half\s*way|middle|beginning|start\s+of|end\s+of|progress\s*bar|timeline|seek\s*bar|\d{1,2}\s*(?:%|percent)|\d{1,2}:\d{2})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ClickDisambiguationRx = new(@"^(?:any|some|one)\s+|\b(?:second|third|fourth|first|other|another|lower|upper|next\s+to|under|below|above|beside|inside|prompt|ai'?s?|assistant|reply|response|code\s*block|that\s+one|this\s+one|wrong\s+one|right\s+one|playlist|for\s+the|of\s+the|bottom\s+(?:copy|button|one)|about|without|containing|mentioning|matching|called|named|where|which|latest|newest|oldest|random|highest|lowest|biggest|smallest|cool|best|good|favo(?:u)?rite|video|post|article|email|message|tweet|comment|thread|channel|song|track|album|episode|short|reel|clip|result|thumbnail|stream|card|story|photo|image|picture)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex NewTabRx = new(@"^(?:open\s+)?(?:a\s+|one\s+)?(?:new\s+)?(?:browser\s+)?tab$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ReopenTabRx = new(@"^(?:reopen|restore)\s+(?:the\s+|last\s+)?tab$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex NextTabRx = new(@"^(?:(?:go|switch)\s+to\s+)?(?:the\s+)?next\s+tab$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex PrevTabRx = new(@"^(?:(?:go|switch)\s+to\s+)?(?:the\s+)?(?:prev(?:ious)?|last)\s+tab$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex BackCommandRx = new(@"^(?:(?:no|nope|nah|wait|actually|wrong\s+(?:one|video|page))[,.\s]+)*(?:go\s+back|navigate\s+back|back\s+a\s+page)(?:[,.\s]+(?:go\s+back|back))*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex BackInPageRx = new(@"\b(?:page|video|navigate)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ForwardCommandRx = new(@"^(?:go\s+forward|navigate\s+forward|forward\s+a\s+page)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex RefreshRx = new(@"^(?:refresh|reload)(?:\s+(?:(?:the\s+|this\s+|current\s+)?(?:page|tab|browser)|it))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex FindRx = new(@"^(?:find(?:\s+(?:on|in)\s+(?:this\s+|the\s+)?page)?|(?:open|show)\s+(?:the\s+)?find(?:\s+bar)?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ZoomInRx = new(@"^zoom\s+in$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ZoomOutRx = new(@"^zoom\s+out$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ZoomResetRx = new(@"^(?:reset\s+zoom|zoom\s+reset)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex FullscreenRx = new(@"^(?:(?:go|make\s+it|put\s+it|toggle|switch|exit)\s+)?full\s*screen(?:\s+(?:mode|(?:the\s+|this\s+)?(?:browser|window|screen|game|video|player|it)))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ScrollTopRx = new(@"^scroll\s+(?:all\s+the\s+way\s+)?to\s+(?:the\s+)?top$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ScrollBottomRx = new(@"^scroll\s+(?:all\s+the\s+way\s+)?to\s+(?:the\s+)?bottom$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex AddressBarRx = new(@"^(?:show|switch\s+to|focus)\s+(?:the\s+)?address\s+bar$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex UndoRx = new(@"^(?:undo|undo that|undo it|undo this|undo the last (?:action|thing|step|change|edit|drawing|mark|annotation|shape|diagram)|undo last (?:action|thing|step|change|mark|drawing)|delete what you (?:just )?typed)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex StopWatchingRx = new(@"^(?:stop\s+watching|cancel\s+watcher(?:s)?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex WatchForRx = new(@"^(?:tell\s+me\s+when|let\s+me\s+know\s+when|watch\s+for)\s+(.+?)(?:\s+appears?|\s+shows?\s+up|\s+pops?\s+up)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ClearMacrosRx = new(@"^(?:clear|forget|reset)\s+(?:all\s+)?(?:saved\s+)?macros$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex RecordScreenRx = new(@"^(?:start\s+)?record(?:\s+(?:my|the))?\s+(?:screen|region|area)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex FinalQuestionGuardRx = new(@"^(?:what|what's|whats|why|how|who|who's|whos|when|when's|whens|where|where's|wheres|which|is|are|do|does|did|could|would|should|don'?t|do\s+not|never|avoid|can\s+you\s+see|do\s+you\s+see|read|summari[sz]e|explain)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex FinalActionVerbRx = new(@"\b(?:open|launch|click|tap|double\s*click|right\s*click|close|kill|quit|place|put|play|pause|resume|scroll|drag|type(?:\s+(?:it|that)\s+in)?|write|say|speak|send|search|find|move|press|switch|focus|start|refresh|reload|full\s*screen|fullscreen|new\s+tab|close\s+tab|mute|unmute|volume\s+(?:up|down|to|at|\d{1,3})|(?:set|turn|raise|lower|change|increase|decrease)\s+(?:the\s+)?volume|maximize|minimize|zoom|skip|seek|rewind|fast\s*forward|go\s+(?:to|into|in|back)|try\s+(?:it\s+)?again|do\s+(?:it|that)\s+again|complete\s+(?:it|this|that)|finish\s+(?:it|this|that)|tell\s+(?:it|them)\s+to|undo|redo|circle|highlight|point\s+at|doom\s*scroll|erase|draw)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex LiveQuestionWordRx = new(@"\b(?:what|why|how|who|when|where|which)\b", RegexOptions.Compiled);
    static readonly Regex FollowUpConfirmRx = new(@"^(?:do\s+it|go\s+ahead|search\s+it(?:\s+up)?|try\s+again|retry)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex FollowUpConfirmShortRx = new(@"^(?:do\s+it|go\s+ahead|try\s+again|retry)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CorrectionCueRx = new(@"^(?:no|nope|nah|actually|instead|not|just|in\s+the|on\s+my|on\s+the)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex FollowUpTopicRx = new(@"\b(?:you|your|that|this|there|here|instead|again|why|how|what|where|when|browser|tab|screen|window|page|app|video|score|game|other|another|next|previous|prev|option|choice|left|right|top|bottom)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex FollowUpOrdinalRx = new(@"^(?:the\s+)?(?:first|second|third|fourth)(?:\s+one)?$|\b(?:first|second|third|fourth)\s+(?:one|option|choice|tab|video|result|link|item|row|button)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex EchoCommandWordRx = new(@"\b(?:feather|heather|father|further|finder|jarvis|lightning|stop|cancel|bye)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex Word2PlusRx = new(@"[a-z0-9']{2,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex DeicticExactRx = new(@"^(?:it|that|this|one|other|another|previous|prev|last|first|second|third|new|old|current|active|same|window|tab|page|yourself|feather|lightning|ultrafast)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex DeicticOneRx = new(@"^(?:this|that|the|other|another|previous|prev|last|first|second|third|new|old|current|active)\s+one$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex DeicticWindowRx = new(@"^(?:other|another|previous|prev|last|first|second|third)\s+(?:window|tab|page|app)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CleanAppArgRx = new(@"\b(please|for me|now|right now|up|the|a|an|my|your|app|application|program|window|tab)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex ConjunctionAndRx = new(@"\s+and\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CleanClickPrefixRx = new(@"^(?:on\s+|into\s+|in\s+)?(?:the\s+|my\s+|that\s+)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CleanClickSpatialRx = new(@"\s+(?:in|at|on)\s+(?:the\s+|my\s+)?(?:(?:top|bottom|upper|lower)\s+)?(?:left|right|center|middle|corner|taskbar|desktop|screen|bar)\b.*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex CleanClickButtonRx = new(@"\s+(?:button|icon)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Zero-LLM instant visual / background command parsing (Round 18).
    static readonly Regex VisualColorSuffixRx = new(@"\s+(?:in|with|using)\s+(red|blue|green|yellow|gold|orange|purple|violet|pink|cyan|white|black)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualColorPrefixRx = new(@"^(red|blue|green|yellow|gold|orange|purple|violet|pink|cyan|white|black)\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualVerbRx = new(@"^(?:please\s+)?(?:draw|put|place|make|add|show)\s+(?:me\s+)?(?:a\s+|an\s+|the\s+)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualShapePrefixRx = new(@"^(?<shape>circle|ellipse|box|rectangle|rect|square|underline|under\s+line|highlight|highlighter|marker|arrow|point|check\s*mark|checkmark|check|tick|cross\s+mark|cross|line|badge|step\s*\d{1,2})\b\s*(?<rest>.*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualPrepositionRx = new(@"^(?:(?:around|round|on|over|under|below|at|to|toward|towards|pointing\s+(?:to|at))\s+)+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualArticleRx = new(@"^(?:the|my|this|that|a|an)\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualRoleSuffixRx = new(@"\s+(?:button|icon|link|tab|field|box|input|checkbox|check\s*box|option|menu\s*item|label|text|control)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualCoordRx = new(@"^(?<x>\d{1,4})\s*(?<px>%|percent)?\s*(?:,|\s)\s*(?<y>\d{1,4})\s*(?<py>%|percent)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualEraseAllRx = new(@"^(?:erase|remove|delete|clear|hide|dismiss|get\s+rid\s+of|take\s+off)\s+(?:(?:all|the|that|this|my|these|those|every)\s+)*(?:(?:thing|stuff|box|note|text)\s+(?:you|u|it|feather)\s+(?:drew|drawn|put|wrote|placed)|what\s+(?:you|u|it|feather)\s+(?:drew|drawn|put|wrote|placed)|drawings?|marks?|annotations?|shapes?|overlays?|board|canvas|screen|everything|arrows?|circles?|boxes?|highlights?|underlines?|callouts?|notes?)(?:\s+(?:on|from|off)\s+(?:my|the)\s+screen)?(?:\s+please)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualEraseLastRx = new(@"^erase\s+(?:(?:the|that|this)\s+)?(?:last|latest|most\s+recent|previous|that|this|it|one)(?:\s+(?:drawing|mark|annotation|shape|circle|box|arrow|highlight|underline|callout|text|diagram))?$|^(?:erase|remove|delete|clear)\s+(?:the\s+)?(?:last|latest|most\s+recent|previous)\s+(?:drawing|mark|annotation|shape|circle|box|arrow|highlight|underline|callout|text|diagram)$|^(?:erase|remove|delete|clear)\s+(?:the\s+)?(?:drawing|mark|annotation|shape|circle|box|arrow|highlight|underline|callout)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualUndoDrawingRx = new(@"^undo\s+(?:(?:the|that|my)\s+)?(?:last\s+|latest\s+|most\s+recent\s+)?(?:drawings?|marks?|annotations?|shapes?|diagrams?|overlays?|circles?|boxes?|arrows?|highlights?|underlines?|callouts?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualClearDiagramRx = new(@"^(?:clear|hide|close|remove|dismiss|delete|erase|undo)\s+(?:the\s+)?(?:last\s+)?(?:diagram|chart|infographic|flowchart)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualAutoScrollRx = new(@"^(?:auto[\s-]*scroll|autoscroll|doom[\s-]*scroll(?:ing)?|(?:keep|start)\s+(?:doom[\s-]*)?scrolling)(?:\s+(?:down|up))?$|^scroll\s+(?:down|up)\s+(?:continuously|non[\s-]*stop|forever|until\s+i\s+stop)$|^scroll\s+(?:continuously|non[\s-]*stop|forever|until\s+i\s+stop)(?:\s+(?:down|up))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualPauseScrollRx = new(@"^(?:pause|hold)\s+(?:the\s+)?(?:(?:auto|doom)[\s-]*)?scroll(?:ing)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualResumeScrollRx = new(@"^(?:resume|continue|unpause)\s+(?:the\s+)?(?:(?:auto|doom)[\s-]*)?scroll(?:ing)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualStopScrollRx = new(@"^stop\s+(?:the\s+)?(?:(?:auto|doom)[\s-]*)?scroll(?:ing)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualSmoothScrollRx = new(@"^(?:smooth(?:ly)?\s+scroll|(?:slowly|smoothly)\s+scroll|scroll\s+(?:slowly|smoothly)|scroll\s+(?:down|up)\s+(?:slowly|smoothly)|scroll\s+(?:slowly|smoothly)\s+(?:down|up))(?:\s+(?:down|up))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualSetValueRx = new(@"^(?:fill|set|enter|put)\s+(?:in\s+|into\s+)?(?:the\s+)?(?<target>.+?(?:field|box|input|search(?:\s+box)?|bar|textarea|text\s*box|edit))\s+(?:to|with|as)\s+(?<value>.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex VisualSetValue2Rx = new(@"^(?:type|write|enter)\s+(?<value>.+?)\s+(?:in|into|inside|on)\s+(?:the\s+)?(?<target>.+?(?:field|box|input|search(?:\s+box)?|bar|textarea|text\s*box|edit))$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal sealed class InstantVisualCommand
    {
        internal string Kind = "";
        internal string Shape = "";
        internal string Color = "";
        internal string Target = "";
        internal string Text = "";
        internal float NormX = -1f;
        internal float NormY = -1f;
        internal bool HasPoint;
        internal bool UsePixels;
        internal int Steps = 3;
        internal bool Up;
        internal bool Slow;
        internal string Action => Kind;
        internal string Direction => Up ? "up" : "down";
    }

    static Brain()
    {
        // FuzzyCommands/PrivacyRedactor and the read-only routing bench still use the static Regex cache;
        // a larger cache prevents repeated parsing of their patterns across mixed phrase sets.
        if (Regex.CacheSize < 256) Regex.CacheSize = 256;
    }

    readonly Voice voice;
    readonly object gate = new();
    readonly object partialWarmGate = new();
    string lastPartialWarmKey = "";
    long lastPartialWarmTick;
    const int PartialWarmMinIntervalMs = 300;
    readonly HashSet<string> utteranceKeys = new(StringComparer.Ordinal);
    readonly List<Task> workTasks = new();
    CancellationTokenSource cts = new();
    bool suppressVoiceUntilFinal;
    bool voiceUtteranceActive;
    int voiceRouting;
    bool correctionActive;
    string correctionAnchor = "";
    int activeWork;
    string pendingVerb = "";
    long pendingVerbTick;
    const int PendingVerbTtlMs = 3500;
    const float PendingVerbMinConf = 0.55f;

    public bool SpeedMode { get; private set; }
    public string CurrentTask { get; private set; } = "";
    public bool Busy => Volatile.Read(ref activeWork) > 0;
    internal event Action LocalAction;
    internal event Action<string, bool> Question;
    internal event Action Stopped;
    internal event Action QuitRequested;

    internal Action<string, bool> SpeakOverride;

    public Brain(Voice v)
    {
        voice = v;
        if (v != null)
        {
            v.Heard += OnHeard;
            v.PlaybackChanged += LiveContext.ObserveComputerAudio;
        }
    }

    // ---------- input normalization ----------

    static NormalizedText NormalizeMap(string raw)
    {
        raw ??= "";
        var sb = new StringBuilder(raw.Length);
        var map = new List<int>(raw.Length);
        bool pendingSpace = false;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            // Normalize smart apostrophes from ASR so "don’t" still matches don'?t guards; raw stays intact for payloads.
            if (c is '\u2019' or '\u2018' or '\u02BC' or '\u00B4') c = '\'';
            bool whitespace = char.IsWhiteSpace(c);
            bool allowed = whitespace || char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == ':' || c == '/' || c == '\'';
            if (!allowed || whitespace)
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace && sb.Length > 0)
            {
                sb.Append(' ');
                map.Add(i);
            }
            sb.Append(char.ToLowerInvariant(c));
            map.Add(i);
            pendingSpace = false;
        }
        return new NormalizedText { Raw = raw, Text = sb.ToString(), Map = map.ToArray() };
    }

    static string Segment(NormalizedText n, int start, int end)
    {
        start = Math.Clamp(start, 0, n.Text.Length);
        end = Math.Clamp(end, start, n.Text.Length);
        return n.Text.Substring(start, end - start);
    }

    static string RawFrom(NormalizedText n, int start)
    {
        if (start < 0 || start >= n.Text.Length) return "";
        int rawIndex = n.Map[start];
        return rawIndex >= 0 && rawIndex < n.Raw.Length ? n.Raw.Substring(rawIndex).TrimStart(',', '.', ';', ':', '-', '—', ' ') : "";
    }

    static string RawRange(NormalizedText n, int start, int end)
    {
        if (n.Text.Length == 0 || start < 0 || start >= n.Map.Length || end <= start) return "";
        end = Math.Clamp(end, start + 1, n.Map.Length);
        int ri0 = n.Map[start];
        int ri1 = n.Map[end - 1] + 1;
        if (ri0 < 0 || ri1 > n.Raw.Length || ri1 <= ri0) return "";
        return n.Raw.Substring(ri0, ri1 - ri0).Trim();
    }

    static bool IsWakeBoundaryPunct(char c) => c is '.' or '!' or '?' or ':' or ';' or ',';

    static string[] TrimmedCopies(string[] src)
    {
        var result = new string[src.Length];
        for (int i = 0; i < src.Length; i++) result[i] = src[i].TrimEnd();
        return result;
    }

    // Pre-trimmed wake/politeness cores: avoids allocating a new string per prefix on every route.
    static readonly string[] WakeCores = TrimmedCopies(WakePrefixes);

    static int StripWake(NormalizedText n, int start, int end)
    {
        if (start < 0) start = 0;
        if (end > n.Text.Length) end = n.Text.Length;
        if (start >= end) return start;
        ReadOnlySpan<char> s = n.Text.AsSpan(start, end - start);
        if (s.StartsWith("hey lightning mode".AsSpan(), StringComparison.Ordinal)) return start + "hey ".Length;
        for (int wi = 0; wi < WakeCores.Length; wi++)
        {
            ReadOnlySpan<char> core = WakeCores[wi].AsSpan();
            if (!s.StartsWith(core, StringComparison.Ordinal)) continue;
            int after = core.Length;
            // A wake word must end at a boundary ("father" must not match "fatherhood").
            if (after < s.Length && !char.IsWhiteSpace(s[after]) && !IsWakeBoundaryPunct(s[after])) continue;
            if (WakePrefixes[wi] == "lightning ")
            {
                int m = after;
                while (m < s.Length && (char.IsWhiteSpace(s[m]) || IsWakeBoundaryPunct(s[m]))) m++;
                ReadOnlySpan<char> remainder = s[m..];
                // Bare "lightning" is a speed-mode toggle, never a wake word.
                if (remainder.Length == 0 || remainder.SequenceEqual("mode".AsSpan()) || remainder.StartsWith("mode ".AsSpan(), StringComparison.Ordinal)) continue;
            }
            int j = after;
            // Tolerate ASR punctuation after the wake word ("Hey Feather. Open notepad").
            while (j < s.Length && (char.IsWhiteSpace(s[j]) || IsWakeBoundaryPunct(s[j]))) j++;
            return start + j;
        }
        return start;
    }

    static readonly string[] PolitePrefixes =
    {
        "hey ", "hi ", "hello ", "yeah ", "yes ", "yep ", "ok ", "okay ", "alright ", "so ", "well ",
        "um ", "uh ", "uhh ", "umm ", "er ", "erm ", "ah ", "oh ", "hmm ", "huh ", "mm ",
        "please ", "kindly ", "can you ", "could you ", "would you ", "will you", "can u ", "could u ", "would u ",
        "would you mind "
    };
    static readonly string[] PoliteCores = TrimmedCopies(PolitePrefixes);

    static bool IsBareConfirmationSpan(ReadOnlySpan<char> s)
    {
        int a = 0, b = s.Length;
        while (a < b && (char.IsWhiteSpace(s[a]) || IsWakeBoundaryPunct(s[a]))) a++;
        while (b > a && (char.IsWhiteSpace(s[b - 1]) || IsWakeBoundaryPunct(s[b - 1]))) b--;
        if (b <= a) return false;
        ReadOnlySpan<char> core = s[a..b];
        return core.Equals("yes".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               core.Equals("yeah".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               core.Equals("yep".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               core.Equals("yup".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               core.Equals("ok".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               core.Equals("okay".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
               core.Equals("alright".AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    static int StripPoliteness(NormalizedText n, int start, int end)
    {
        if (start < 0) start = 0;
        if (end > n.Text.Length) end = n.Text.Length;
        if (start >= end) return start;
        // Never strip a bare confirmation/answer word down to empty: idle "Yes." stays a no-op,
        // while answer-window and approval handling still see it.
        if (IsBareConfirmationSpan(n.Text.AsSpan(start, end - start))) return start;
        for (int guard = 0; guard < 6; guard++)
        {
            if (start >= end) break;
            ReadOnlySpan<char> s = n.Text.AsSpan(start, end - start);
            bool matched = false;
            for (int pi = 0; pi < PoliteCores.Length; pi++)
            {
                ReadOnlySpan<char> core = PoliteCores[pi].AsSpan();
                if (!s.StartsWith(core, StringComparison.Ordinal)) continue;
                int after = core.Length;
                if (after < s.Length && !char.IsWhiteSpace(s[after]) && !IsWakeBoundaryPunct(s[after])) continue;
                int j = after;
                while (j < s.Length && (char.IsWhiteSpace(s[j]) || IsWakeBoundaryPunct(s[j]))) j++;
                if (j == 0) continue;
                start += j;
                matched = true;
                break;
            }
            if (!matched) break;
        }
        return start;
    }

    static bool TryStripCorrection(NormalizedText n, int start, int end, out int prefixLength, out string prefixedSegment)
    {
        prefixedSegment = Segment(n, start, end);
        foreach (var pre in CorrectionPrefixes)
        {
            if (prefixedSegment.StartsWith(pre, StringComparison.Ordinal))
            {
                prefixLength = pre.Length;
                return true;
            }
        }
        prefixLength = 0;
        return false;
    }

    static bool TryStripSpeedPrefix(NormalizedText n, ref int start, int end)
    {
        var m = SpeedPrefixRx.Match(Segment(n, start, end));
        if (!m.Success) return false;
        start += m.Length;
        return true;
    }

    static bool TryStripSpeedSuffix(NormalizedText n, int start, ref int end)
    {
        var m = SpeedSuffixRx.Match(Segment(n, start, end));
        if (!m.Success) return false;
        end = start + m.Index;
        return true;
    }

    static string UnquotePayload(string text)
    {
        string s = text.Trim();
        if (s.Length >= 2)
        {
            char first = s[0], last = s[s.Length - 1];
            if ((first == '"' && last == '"') ||
                (first == '\'' && last == '\'') ||
                (first == '“' && last == '”'))
                return s.Substring(1, s.Length - 2);
        }
        var dictated = DictatedQuoteRx.Match(s);
        return dictated.Success ? dictated.Groups["body"].Value : s;
    }

    static bool TryParsePayloadCommand(NormalizedText n, int start, int end, out string payload, out bool speed, out bool isType)
    {
        payload = "";
        speed = false;
        isType = false;
        var control = PayloadControlRx.Match(Segment(n, start, end));
        if (!control.Success) return false;

        string verb = control.Groups["verb"].Value;
        isType = verb == "type" || verb == "write";
        string rawCommand = RawFrom(n, start);
        var raw = PayloadRawRx.Match(rawCommand);
        string rest = raw.Success ? rawCommand.Substring(raw.Length) : control.Groups["rest"].Value;

        string working = rest.TrimEnd();
        var speedSuffix = RawSpeedSuffixRx.Match(working);
        if (speedSuffix.Success)
        {
            string before = working.Substring(0, speedSuffix.Index).TrimEnd();
            if (before.Length > 0)
            {
                working = before;
                speed = true;
            }
        }
        payload = UnquotePayload(working);
        return payload.Length > 0;
    }

    // ---------- voice/typed entry points ----------

    internal Func<string> PlaybackTextProvider;

    internal static bool IsLikelySpeakerEcho(string heard, string playbackText)
    {
        if (string.IsNullOrWhiteSpace(heard) || string.IsNullOrWhiteSpace(playbackText)) return false;
        string h = heard.Trim().ToLowerInvariant();
        if (EchoCommandWordRx.IsMatch(h)) return false;
        var hWords = Word2PlusRx.Matches(h).Select(m => m.Value).ToList();
        if (hWords.Count < 3) return false;
        var pSet = new HashSet<string>(Word2PlusRx.Matches(playbackText.ToLowerInvariant()).Select(m => m.Value), StringComparer.Ordinal);
        if (pSet.Count < 4) return false;
        int matched = 0;
        foreach (string w in hWords) if (pSet.Contains(w)) matched++;
        return matched * 5 >= hWords.Count * 3; // >= 60% overlap with live speaker transcript
    }

    void OnHeard(string raw, float conf, bool final)
    {
        raw ??= "";
        // Echo guard runs on partials too: speaker bleed partials used to reach the partial-safe
        // routes (built-in app opens, new tab, lightning-mode toggle) before the final transcript arrived.
        if (!string.IsNullOrWhiteSpace(raw) && PlaybackTextProvider != null)
        {
            string playbackNow = PlaybackTextProvider();
            if (IsLikelySpeakerEcho(raw, playbackNow))
            {
                Program.Log("echo guard dropped speaker bleed: " + Clip(raw));
                if (final) EndVoiceUtterance();
                return;
            }
        }
        // Do not echo the user's spoken words into a floating top caption (clean Skydive surface).
        bool allowPartialPrep;
        bool partialEmergencyStop = false;
        lock (gate)
        {
            if (suppressVoiceUntilFinal)
            {
                if (final) EndVoiceUtteranceLocked();
                return;
            }
            if (!final && !string.IsNullOrWhiteSpace(raw)) voiceUtteranceActive = true;
            allowPartialPrep = !final && !suppressVoiceUntilFinal;
            if (allowPartialPrep && !string.IsNullOrWhiteSpace(raw) && (AgentLoop.IsRunning || Busy) &&
                IsEmergencyStopUtterance(raw, AgentLoop.IsRunning))
            {
                partialEmergencyStop = true;
                suppressVoiceUntilFinal = true;
                utteranceKeys.Clear();
                correctionActive = false;
                correctionAnchor = "";
            }
        }
        if (partialEmergencyStop)
        {
            // Emergency stop on a partial: cancel active work immediately instead of waiting for trailing
            // silence/Whisper. Keep listening (CancelWorkOnly, never StopAll) and suppress the rest of
            // this shouted utterance so its final cannot spawn a follow-up question or model call.
            MarkLocalAction();
            CancelWorkOnly();
            StopSpeaking();
            if (Actions.ForegroundWindowOverride == null)
                AnnotationBoard.I?.ShowResponse("Stopped task.");
            Overlay.I?.Log("stopped task (partial)", 0, true);
            return;
        }
        if (allowPartialPrep) MaybePrewarmOnPartial(raw);

        if (string.IsNullOrWhiteSpace(raw))
        {
            if (final) { Question?.Invoke("", true); EndVoiceUtterance(); }
            return;
        }

        lock (gate) voiceRouting++;
        try { Route(raw, final, conf, false); }
        catch (Exception ex) { Overlay.I?.Log("error: " + ex.Message, 0, false); }
        finally { lock (gate) voiceRouting--; }
        if (final)
        {
            try { MemorySkill.Observe(raw, true, MemoryStore.I, "voice"); } catch { }
            EndVoiceUtterance();
        }
    }

    /// <summary>
    /// Meaningful speech partials warm only non-destructive local state: a speculative screen/UIA snapshot and
    /// (for external planners only; FEATHER_BACKEND=ollama is isolated) the planner TLS/HTTP2 route. No actions fire here.
    /// </summary>
    void MaybePrewarmOnPartial(string raw)
    {
        string trimmed = (raw ?? "").Trim();
        if (trimmed.Length < 5) return;
        if (SherpaAsr.IsOutroGhost(trimmed) || SherpaAsr.IsBackchannelOrFiller(trimmed) || SherpaAsr.IsShortCliche(trimmed)) return;
        if (AgentLoop.IsRunning) return; // mid-run steering should not spend capture/network work on partials
        var playback = PlaybackTextProvider;
        if (playback != null && IsLikelySpeakerEcho(trimmed, playback())) return;
        string key = WhitespaceRx.Replace(trimmed.ToLowerInvariant(), " ");
        long now = Environment.TickCount64;
        lock (partialWarmGate)
        {
            if (key == lastPartialWarmKey) return;
            if (lastPartialWarmTick > 0 && now - lastPartialWarmTick < PartialWarmMinIntervalMs) return;
            lastPartialWarmKey = key;
            lastPartialWarmTick = now;
        }
        try { SpeculativeCache.TriggerWarmSnapshot(); } catch { }
        try { WhisperServer.PrewarmForSpeech(); } catch { }
        try { BrowserBookmarks.WarmAsync(); } catch { }
        try
        {
            // Strict FEATHER_BACKEND=ollama isolation: ExternalBackendOrder() is empty for ollama, so never warm a cloud socket.
            if (Model.ExternalBackendOrder().Length > 0) Model.PrewarmConnectionAsync();
        }
        catch { }
    }

    internal void InjectHeard(string raw, bool final, float conf = 1f) => OnHeard(raw, conf, final);

    /// <summary>Submits one typed command through the same router. Each submission is its own final utterance.</summary>
    public void Submit(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try { Route(text, true, 1f, true); }
        catch (Exception ex) { Overlay.I?.Log("error: " + ex.Message, 0, false); }
        try { MemorySkill.Observe(text, true, MemoryStore.I, "typed"); } catch { }
    }

    // ---------- routing ----------

    void Route(string raw, bool final, float conf, bool direct)
    {
        raw ??= "";
        // Quit must survive noisy lead-ins and trailing sentences ("I'll anticipate. Okay. Uh goodbye. Can you close yourself?",
        // "No, close yourself. Open anti-gravity.") and question punctuation.
        if (final && TryHandleSelfQuit(raw, direct, conf)) return;
        // Direct typed media commands skip normalization and the long command chain entirely.
        if (final && direct && !AgentLoop.IsRunning)
        {
            string probe = raw.Trim().TrimEnd('.', '!', '?', ',').ToLowerInvariant();
            if (probe.Length > 0 && IsFastMediaCandidate(probe))
            {
                string quick = StripTrailingFiller(probe);
                if (MediaNextRx.IsMatch(quick))
                {
                    FireQuick("media:next", "next track", _ => Actions.MediaNext(), direct);
                    return;
                }
                if (MediaPrevRx.IsMatch(quick))
                {
                    FireQuick("media:prev", "previous track", _ => Actions.MediaPrev(), direct);
                    return;
                }
                if (TryExtractSeekSpec(quick, out double? qr, out TimeSpan? qa, out TimeSpan? qd))
                {
                    FireSeek(raw, quick, direct, qr, qa, qd);
                    return;
                }
            }
        }
        if (final) raw = CleanMidSelfCorrection(raw);
        raw = FuzzyCommands.Normalize(raw);
        var n = NormalizeMap(raw);
        if (n.Text.Length == 0) return;
        int start = 0, end = n.Text.Length;
        if (!n.Text.StartsWith("lightning mode", StringComparison.Ordinal)) start = StripWake(n, start, end);
        bool wakeAddressed = start > 0;
        start = StripPoliteness(n, start, end);
        // Accept a wake word after conversational prefixes ("Okay, Feather, open ..."), but never strip "lightning" from "lightning mode".
        int lateWake = Segment(n, start, end).StartsWith("lightning mode", StringComparison.Ordinal)
            ? start
            : StripWake(n, start, end);
        if (lateWake > start)
        {
            wakeAddressed = true;
            start = StripPoliteness(n, lateWake, end);
        }
        bool addressed = wakeAddressed;
        string initial = Segment(n, start, end);
        string initialTrim = initial.Trim().TrimEnd('.', '!', '?', ',', ';', ':').Trim();
        // Complete a split-utterance open/close/focus ("Can you open" ... "YouTube?") within a short TTL.
        if (final)
        {
            string pendingNow;
            long pendingTickNow;
            lock (gate) { pendingNow = pendingVerb; pendingTickNow = pendingVerbTick; }
            if (pendingNow.Length > 0)
            {
                bool fresh = pendingTickNow > 0 && Environment.TickCount64 - pendingTickNow <= PendingVerbTtlMs;
                bool confOk = conf >= PendingVerbMinConf;
                lock (gate) { pendingVerb = ""; pendingVerbTick = 0; }
                if (fresh && confOk && IsCleanPendingNoun(initialTrim) &&
                    !IsStopText(initialTrim) && !IsByeText(initialTrim) &&
                    !StartsWithNegationOrStop(initialTrim) && !IsSelfQuitRequest(initialTrim))
                {
                    string completed = pendingNow + " " + initialTrim;
                    Program.Log("pending verb completed: " + Clip(completed));
                    Route(completed, final, conf, direct);
                    return;
                }
            }
        }
        // Handle bare greetings and presence checks ("Hello?", "Can you hear me?", "Hello Feather.").
        string initialNoPunct = initial.TrimEnd('.', '!', '?').Trim();
        bool bareWakeGreeting = BareWakeGreetingRx.IsMatch(n.Text.TrimEnd('.', '!', '?'));
        bool isPresenceCheck = PresenceCheckRx.IsMatch(initialNoPunct);
        if (initial.Length == 0 || bareWakeGreeting || InitialGreetingRx.IsMatch(initialNoPunct) || isPresenceCheck)
        {
            if (final && (addressed || bareWakeGreeting || isPresenceCheck || (initial.Length > 0 && !AgentLoop.IsRunning)))
            {
                string hiReply = isPresenceCheck ? "Yeah, I hear you." : "Hey — what can I help with?";
                AgentLoop.RecordTurn(raw.Trim(), hiReply);
                AnnotationBoard.I?.ShowResponse(hiReply);
                Speak(hiReply, SpeedMode);
                Overlay.I?.Log(isPresenceCheck ? "heard you" : "greeting", 0, true);
            }
            return;
        }

        // Local speaker-verification enrollment (CAM++ 29.6 MB CPU ONNX via sherpa-onnx; zero cloud/VRAM).
        if (final && VoiceEnrollRx.IsMatch(initial.TrimEnd('.', '!', '?')))
        {
            MarkLocalAction();
            bool ok = SpeakerGate.Enroll(SherpaAsr.LastUtteranceAudio, out string msg);
            if (!ok) msg = "Say a full sentence (2–3 seconds) and repeat \"enroll my voice\" — " + msg;
            AnnotationBoard.I?.ShowResponse(msg);
            Overlay.I?.Log(ok ? "voice enrolled" : "voice enroll needs more audio", 0, ok);
            return;
        }
        if (final && VoiceForgetRx.IsMatch(initial.TrimEnd('.', '!', '?')))
        {
            MarkLocalAction();
            SpeakerGate.ClearVoiceprint();
            const string cleared = "Cleared voiceprint — Feather listens to all voices again.";
            AnnotationBoard.I?.ShowResponse(cleared);
            Overlay.I?.Log("voiceprint cleared", 0, true);
            return;
        }

        // Stop / quit are evaluated before command rewriting so they work mid-action.
        // Self-close requests are checked on the raw utterance so leading ASR fluff or polite wrappers
        // never turn them into an AgentLoop goal that could click the foreground app's X button.
        if (final && TryHandleSelfQuit(raw, direct, conf)) return;
        // Voice approval / rejection while a high-risk click is paused under the orb.
        if (final && AgentLoop.WaitingForApproval)
        {
            string bare = initial.TrimEnd('.', '!', '?').Trim();
            if (AgentLoop.IsApprovalPhrase(bare, AgentLoop.PendingApprovalDescription))
            {
                AgentLoop.TryAnswerApproval(true);
                MarkLocalAction();
                return;
            }
            if (bare is "no" or "nope" or "nah" or "no thanks" or "don't do it" or "dont do it" or "deny" or "reject" or "dont" or "don't" or "abort" or "cancel")
            {
                AgentLoop.TryAnswerApproval(false);
                MarkLocalAction();
                return;
            }
            // Any new spoken alternative (e.g. "Sign in with Apple.") denies the paused high-risk click and steers immediately instead of hanging.
            if (bare.Length >= 4 && !IsStopText(initial) && !IsByeText(initial) &&
                bare is not ("yeah" or "yes" or "yep" or "sure" or "ok" or "okay" or "hmm" or "uh" or "um"))
            {
                AgentLoop.TryAnswerApproval(false);
                Program.Log($"approval dismissed by new command: '{bare}'");
            }
        }
        // Smart spoken stop:
        // - Conditional phrases ("stop when you reach 1000", "bye when you finish") fail IsStopText/IsByeText and route normally.
        // - Explicit Feather-pause phrases ("stop working", "stop listening", "go to sleep", "bye") pause listening via StopAll().
        // - Task-stop phrases ("stop", "stop it", "stop playing", "cancel") cancel ONLY the active task and stay listening.
        // - Double-Esc remains available as the instant hardware kill switch.
        if (IsByeText(initial))
        {
            if (final) StopAll();
            return;
        }
        if (IsStopText(initial) || IsEmergencyStopUtterance(raw, AgentLoop.IsRunning))
        {
            if (final) ConversationContext.ClearRecent();
            // Exact stop partial cuts TTS immediately for barge-in; task cancellation still waits for final
            // so a continuation like "stop when you reach 1000" never cancels the active task early.
            // Multi-clause shouts ("Stop calling. Stop.", "Stop, stop, stop.", "Wait, stop.", "Hey stop that.")
            // are recognized by IsEmergencyStopUtterance without matching negated or conditional stops.
            if (!final && voice != null && voice.Speaking) StopSpeaking();
            if (final) StopSpeaking();
            if (final && (AgentLoop.IsRunning || Busy))
            {
                MarkLocalAction();
                CancelWorkOnly();
                StopSpeaking();
                if (Actions.ForegroundWindowOverride == null)
                    AnnotationBoard.I?.ShowResponse("Stopped task.");
                Overlay.I?.Log("stopped task", 0, true);
                return;
            }
            if (final && IsContextualTaskStop(initial))
            {
                var lastTurn = AgentLoop.LastRecentTurn();
                bool mediaStop = PlayingWordRx.IsMatch(initial)
                    || (lastTurn != null && MediaTaskRx.IsMatch(lastTurn.Value.User + " " + lastTurn.Value.Feather));
                if (mediaStop && Actions.ForegroundWindowOverride == null)
                {
                    MarkLocalAction();
                    string ctx = ((lastTurn?.User ?? "") + " " + (lastTurn?.Feather ?? "")).ToLowerInvariant();
                    string appHint = ctx.Contains("spotify") ? "spotify"
                        : ctx.Contains("brave") ? "brave"
                        : ctx.Contains("chrome") ? "chrome"
                        : ctx.Contains("firefox") ? "firefox"
                        : ctx.Contains("edge") ? "msedge" : null;
                    Fire("media:stop-last", async ct =>
                    {
                        var (ok, _) = await MediaBridge.TryCommandAsync("pause", appHint, ct).ConfigureAwait(false);
                        if (ok)
                        {
                            string msg = appHint != null ? $"Paused {appHint}." : "Paused playback.";
                            WorldState.RecordTransition(msg);
                            WorldState.RecordMediaState(msg);
                            ConversationContext.Remember("media", msg);
                            AgentLoop.RecordTurn(raw.Trim(), msg);
                            AnnotationBoard.I?.ShowResponse(msg);
                            return;
                        }
                        await DoAgentTask($"pause/stop the previous task: {lastTurn?.User ?? "currently playing media"}", ct).ConfigureAwait(false);
                    }, direct);
                    return;
                }
                if (lastTurn != null && Actions.ForegroundWindowOverride == null)
                {
                    MarkLocalAction();
                    string ctxGoal = $"stop/undo the previous task: {lastTurn.Value.User}";
                    Fire("agent:stop-last", ct => DoAgentTask(ctxGoal, ct), direct);
                    return;
                }
            }
            return;
        }

        // Polite refusals never trigger a command and immediately stop any in-flight offer/action.
        if (final && PoliteDeclineRx.IsMatch(initial.TrimEnd('.', '!', '?').Trim()))
        {
            MarkLocalAction();
            CancelWorkOnly();
            StopSpeaking();
            Overlay.I?.Log("declined", 0, true);
            return;
        }
        // "nevermind / never mind / scratch that / forget it" (alone or with a negated verb) cancels locally;
        // a clear positive remainder ("nevermind, open notepad") routes as the replacement command.
        if (final && CancelLeadInRx.IsMatch(initial))
        {
            string cancelRest = CancelLeadInRx.Replace(initial, "", 1).Trim().Trim(',', '.', ';', ':', '!', '?', ' ');
            bool cancelOnly = cancelRest.Length == 0 || StartsWithNegationOrStop(cancelRest);
            if (cancelOnly)
            {
                MarkLocalAction();
                CancelWorkOnly();
                StopSpeaking();
                Program.Log("cancel lead-in ignored: " + Clip(initial));
                Overlay.I?.Log("ok, not doing that", 0, true);
                return;
            }
            var cancelRaw = CancelLeadInRx.Match(raw);
            string rawRest = cancelRaw.Success
                ? raw[(cancelRaw.Index + cancelRaw.Length)..].Trim().Trim(',', '.', ';', ':', '-', '!', '?', ' ')
                : "";
            string routeText = rawRest.Length > 0 ? rawRest : cancelRest;
            Program.Log("cancel lead-in dropped; routing remainder: " + Clip(routeText));
            Route(routeText, final, conf, direct);
            return;
        }
        // Explicit negation of an action verb ("don't open notepad", "never delete that") must not execute.
        // A self-correction tail ("don't open X, open Y" / "don't open X. open Y") runs only the
        // replacement action, deterministically, instead of the whole utterance reaching the model.
        if (final && (NegatedCommandRx.IsMatch(initial.Trim()) || NegatedStatefulRx.IsMatch(initial.Trim())))
        {
            if (NegatedCommandRx.IsMatch(initial.Trim()) && TryExtractNegatedCorrectionTail(raw, out string correctionTail))
            {
                Program.Log("negated clause dropped; routing correction: " + Clip(correctionTail));
                Route(correctionTail, final, conf, direct);
                return;
            }
            // No safe positive replacement tail was extracted: ignore the whole negated utterance,
            // including destructive tails such as "don't open X, close Y".
            Program.Log("negated command ignored: " + Clip(initial));
            Overlay.I?.Log("ok, not doing that", 0, true);
            return;
        }
        // Ambient/media/voice-call guard MUST run before any action route, not only at the fallback tail,
        // otherwise background speech like "open the door" during a video could trigger desktop actions.
        if (final && !direct && !addressed)
        {
            var earlyCtx = ConversationContext.Capture();
            var earlyDir = ConversationContext.Classify(raw, initial, addressed, direct, earlyCtx);
            if (earlyDir != ConversationContext.Directedness.Accept)
            {
                Program.Log($"context guard dropped ({earlyDir}{(earlyCtx.Summary.Length > 0 ? ", " + earlyCtx.Summary : "")}): {Clip(raw)}");
                if (earlyDir == ConversationContext.Directedness.IgnoreCall)
                    Overlay.I?.Log("ignored (in call — say Feather)", 0, false);
                return;
            }
        }

        // Incomplete explicit open/close/focus verb ("Can you open") is held briefly for a split-utterance
        // completion ("YouTube?") instead of starting an AgentLoop turn that just drops "open".
        if (final && conf >= PendingVerbMinConf && PendingVerbRx.IsMatch(initialTrim))
        {
            string pv = NormalizePendingVerb(initialTrim);
            lock (gate) { pendingVerb = pv; pendingVerbTick = Environment.TickCount64; }
            Program.Log("pending verb: " + pv);
            return;
        }
        // Explicit "close every/all <target> tab(s)" closes only matching tabs via UIA, never blind ctrl+w.
        if (final && TryExtractCloseAllTabsTarget(raw, out string closeAllTarget))
        {
            MarkLocalAction();
            if (AgentLoop.IsRunning || Busy) { CancelWorkOnly(); StopSpeaking(); }
            Fire("closetabs:" + closeAllTarget, ct => DoCloseAllTabsByNameAsync(closeAllTarget, raw.Trim(), ct), direct);
            return;
        }

        // Exact media transport/seek commands bypass the long command chain so hot voice commands
        // stay under the routing latency budget; negated/compound forms still use the full router.
        if (final && !AgentLoop.IsRunning && TryHandleFastMedia(raw, n, start, end, direct)) return;

        // Pure Lightning on/off toggle must flip SpeedMode + golden HUD immediately — even mid-run —
        // without canceling or polluting an active AgentLoop goal.
        // Collapse stuttered leading verb/phrase repeats ("turn on, turn on ultra fast mode" -> "turn on ultra fast mode")
        // and repeated toggle-stop-toggle utterances ("turn on ultrafast mode stop turn on ultrafast mode").
        string bareSpeed = SpeedTrailingPolitenessRx.Replace(initial.TrimEnd('.', '!', '?', ',').Trim(), "").Trim();
        // A leading misheard speed phrase ("Ultra Fast Mode Can you use ultra fast mode?") must not hide a
        // pure speed toggle behind the polite prefix.
        for (int guard = 0; guard < 3; guard++)
        {
            var leadSpeed = SpeedPrefixRx.Match(bareSpeed);
            if (!leadSpeed.Success || leadSpeed.Length >= bareSpeed.Length) break;
            string rest = bareSpeed[leadSpeed.Length..];
            foreach (string prefix in PolitePrefixes)
            {
                if (!rest.StartsWith(prefix, StringComparison.Ordinal)) continue;
                rest = rest[prefix.Length..];
                break;
            }
            rest = rest.Trim();
            if (rest.Length == 0 || rest == bareSpeed) break;
            bareSpeed = rest;
        }
        bareSpeed = SpeedDupPrefixRx.Replace(bareSpeed, "$1");
        bareSpeed = SpeedDupTurnRx.Replace(bareSpeed, "$1");
        var dupSpeed = SpeedDupToggleRx.Match(bareSpeed);
        if (dupSpeed.Success) bareSpeed = dupSpeed.Groups[1].Value;
        // Handle "go super fast go fast as fast as possible lightning mode" and "turn on lightning mode? lightning" cleanly.
        bool multiSpeedOnly = MultiSpeedOnlyRx.IsMatch(bareSpeed);
        if (PureSpeedOffRx.IsMatch(bareSpeed))
        {
            if (direct || TryMarkUtterance("speed:off"))
            {
                MarkLocalAction();
                EnableSpeed(false, final);
                if (AgentLoop.IsRunning) AgentLoop.SetFast(false);
            }
            return;
        }
        if (PureSpeedOnRx.IsMatch(bareSpeed) || multiSpeedOnly)
        {
            ApplySpeed(true, final, direct);
            if (AgentLoop.IsRunning) AgentLoop.SetFast(true);
            return;
        }
        // Repeated or embedded pure speed requests ("Ultra Fast Mode Can you use ultra fast mode?",
        // "switch to lightning mode", "use ultra fast mode") toggle locally and never reach Live/cloud.
        if (TryHandlePureSpeedRequest(initial, out bool pureSpeedEnable))
        {
            if (pureSpeedEnable)
            {
                ApplySpeed(true, final, direct);
                if (AgentLoop.IsRunning) AgentLoop.SetFast(true);
            }
            else if (direct || TryMarkUtterance("speed:off"))
            {
                MarkLocalAction();
                EnableSpeed(false, final);
                if (AgentLoop.IsRunning) AgentLoop.SetFast(false);
            }
            return;
        }

        // Zero-LLM instant visual/background commands run before CanvasSkill/MemorySkill so drawing-aware undo
        // and targeted annotations stay in sync with ActionJournal.
        if (final && CouldBeInstantVisualCommand(n, start, end) && TryHandleInstantVisualCommand(RawFrom(n, start), direct)) return;

        // Active sliding-tile/2048 play ("play it", "keep playing") uses the local board reader + TilePlayer
        // expectimax loop instead of slow planner turns. Generic: gated on the live foreground title.
        if (final && TryHandleTileGamePlay(raw, initial, direct)) return;

        // Live mid-run voice steering: while AgentLoop is running, only steer on directed commands, corrections,
        // stop-conditions, or questions about Feather — never let filler/ghost/background speech pivot the run.
        if (final && AgentLoop.IsRunning && !ClearLogCommandRx.IsMatch(initial.TrimEnd('.')))
        {
            string trimmed = raw.Trim();
            string bareSteer = initial.TrimEnd('.', '!', '?').Trim();
            if (Actions.ForegroundWindowOverride == null &&
                MediaPauseCommandRx.IsMatch(bareSteer))
            {
                MarkLocalAction();
                CancelWorkOnly();
                StopSpeaking();
                Fire("media:pause", async ct =>
                {
                    var (ok, msg) = await MediaBridge.TryCommandAsync("pause", null, ct).ConfigureAwait(false);
                    if (ok)
                    {
                        WorldState.RecordTransition(msg);
                        WorldState.RecordMediaState(msg);
                        ConversationContext.Remember("media", msg);
                        AnnotationBoard.I?.ShowResponse(msg);
                        AgentLoop.RecordTurn(trimmed, msg);
                    }
                    else Actions.PressKey("space", ct);
                }, direct);
                return;
            }
            if (Actions.ForegroundWindowOverride == null &&
                !bareSteer.Equals("resume", StringComparison.OrdinalIgnoreCase) &&
                TryGetMediaDesiredState(bareSteer, out string midMediaDesired))
            {
                // Pause/unpause parity while a task is running: unpause/resume/play-media must not
                // be mistaken for agent steering.
                MarkLocalAction();
                CancelWorkOnly();
                StopSpeaking();
                FireMediaExact(midMediaDesired, midMediaDesired == "pause" ? "pause" : "play", direct);
                return;
            }
            if (Actions.ForegroundWindowOverride == null &&
                TryExtractDirectTabSwitch(trimmed, out string directTab) &&
                !SoundMatch.IsPronounOrBlocked(directTab) &&
                !HasPageNavigationQualifier(directTab) &&
                TryFocusDirectTarget(directTab, Actions.ForegroundWindow(), out string switchedTitle, out bool switchedIsTab))
            {
                MarkLocalAction();
                CancelWorkOnly();
                StopSpeaking();
                Program.Log($"direct {(switchedIsTab ? "tab" : "window")} switch '{directTab}' -> '{switchedTitle}'");
                Overlay.I?.Log((switchedIsTab ? "tab " : "focus ") + switchedTitle, 0, true);
                AnnotationBoard.I?.ShowResponse("Switched to " + switchedTitle);
                AgentLoop.RecordTurn(trimmed, "Switched to " + switchedTitle);
                Overlay.I?.Flash();
                return;
            }
            if (Actions.ForegroundWindowOverride == null &&
                TryExtractDirectOpenApp(trimmed, p => Actions.ResolveDynamicAppFuzzy(p), out string dynApp) &&
                !SoundMatch.IsPronounOrBlocked(dynApp) &&
                !HasPageNavigationQualifier(dynApp))
            {
                MarkLocalAction();
                CancelWorkOnly();
                StopSpeaking();
                Fire("open-dyn:" + dynApp, ct => DoOpenDynamicAppAsync(dynApp, ct), direct);
                return;
            }
            // "go back" / "undo" while a task is looping must stop the task and return instead of being
            // dropped as non-steering chatter (which let the agent keep cycling browser tabs).
            if (!StartsWithNegationRx.IsMatch(bareSteer) && (BackCommandRx.IsMatch(bareSteer) || UndoRx.IsMatch(bareSteer)))
            {
                MarkLocalAction();
                CancelWorkOnly();
                StopSpeaking();
                if (TryHandleFollowUpBackUndo(trimmed, bareSteer, direct)) return;
                return;
            }
            if (ShouldSteerActiveAgent(trimmed, addressed, direct))
            {
                MarkLocalAction();
                if (AgentLoop.Steer(trimmed))
                    Overlay.I?.Log("steered: " + Clip(trimmed), 0, true);
            }
            return;
        }

        if (MemorySkill.TryHandle(initial, final, MemoryStore.I, out string memoryReply, out string memoryOverlay))
        {
            if (memoryReply.Length > 0)
            {
                Overlay.I?.Heard(memoryReply, true);
                AnnotationBoard.I?.ShowResponse(memoryReply);
                Speak(memoryReply, SpeedMode);
            }
            if (memoryOverlay.Length > 0) Overlay.I?.Log(memoryOverlay, 0, true);
            MarkLocalAction();
            return;
        }

        if (CanvasSkill.TryHandle(initial, final, out string canvasReply, out string canvasOverlay))
        {
            if (canvasReply.Length > 0)
            {
                Overlay.I?.Heard(canvasReply, true);
                Speak(canvasReply, SpeedMode);
            }
            if (canvasOverlay.Length > 0) Overlay.I?.Log(canvasOverlay, 0, true);
            MarkLocalAction();
            return;
        }

        bool speedWanted = false;

        // Correction and speed prefixes can appear in either order. Corrections cancel once per correction segment.
        for (;;)
        {
            if (TryStripCorrection(n, start, end, out int correctionLength, out string prefixedSegment))
            {
                bool isBareNo = prefixedSegment.StartsWith("no ", StringComparison.Ordinal) ||
                                prefixedSegment.StartsWith("nope ", StringComparison.Ordinal);
                string afterNo = prefixedSegment[correctionLength..].TrimStart();
                bool keepNoForAnswer = isBareNo &&
                                       VoiceSmartHelpers.IsAnswerWindowOpen() &&
                                       !AgentLoop.IsRunning &&
                                       !ActionVerbStartRx.IsMatch(afterNo);
                bool newCorrection = direct || MarkCorrection(prefixedSegment);
                // Never kill an active AgentLoop on a non-final partial utterance (e.g. "No clay.").
                if (newCorrection && (final || !AgentLoop.IsRunning)) { MarkLocalAction(); CancelTask(); }
                if (!keepNoForAnswer) start += correctionLength;
                if (start >= end) return;
                continue;
            }
            if (TryStripSpeedPrefix(n, ref start, end))
            {
                speedWanted = true;
                // "Ultra Fast Mode Can you use ultra fast mode?" leaves a polite wrapper after the
                // leading speed phrase; strip it so the remainder still matches PureSpeedOnRx.
                start = StripPoliteness(n, start, end);
                continue;
            }
            break;
        }

        // A correction prefix can precede stop/bye ("actually stop", "no, stop"); honor it after stripping.
        string postCorrection = Segment(n, start, end).TrimEnd('.', '!', '?').Trim();
        if (IsByeText(postCorrection))
        {
            if (final) StopAll();
            return;
        }
        if (IsStopText(postCorrection))
        {
            if (final && (AgentLoop.IsRunning || Busy))
            {
                MarkLocalAction();
                CancelWorkOnly();
                StopSpeaking();
                if (Actions.ForegroundWindowOverride == null)
                    AnnotationBoard.I?.ShowResponse("Stopped task.");
                Overlay.I?.Log("stopped task", 0, true);
            }
            else if (final) StopSpeaking();
            return;
        }

        // Say/type are terminal: their payload is data, never a nested command.
        // Preserve the pre-existing "tell me the time" skill, which would otherwise look like a say payload.
        string payloadCandidate = Segment(n, start, end);
        string rawPayloadCandidate = RawFrom(n, start);
        bool isQuotedType = QuotedTypeStartRx.IsMatch(rawPayloadCandidate) ||
                            DictatedTypeStartRx.IsMatch(payloadCandidate);
        var mWriteIn = WriteInRx.Match(payloadCandidate);
        if (mWriteIn.Success && final && !isQuotedType)
        {
            string textToType = mWriteIn.Groups[1].Value.Trim();
            string targetPhrase = mWriteIn.Groups[2].Value.Trim();
            // Pronoun/deictic targets ("type hi in it", "type it in right there") or compound tails go to the stateful AgentLoop.
            bool deicticTarget = WriteDeicticTargetRx.IsMatch(targetPhrase);
            bool pronounPayload = PronounPayloadRx.IsMatch(textToType);
            bool compoundTarget = CompoundTargetRx.IsMatch(targetPhrase);
            string rawTextToType = RawRange(n, start + mWriteIn.Groups[1].Index, start + mWriteIn.Groups[1].Index + mWriteIn.Groups[1].Length);
            string rawTargetPhrase = RawRange(n, start + mWriteIn.Groups[2].Index, start + mWriteIn.Groups[2].Index + mWriteIn.Groups[2].Length);
            bool compoundPayload = CompoundPayloadRx.IsMatch(textToType) || RawCompoundPayloadRx.IsMatch(rawTextToType);
            compoundTarget = compoundTarget || RawCompoundTargetRx.IsMatch(rawTargetPhrase);
            if (!deicticTarget && !pronounPayload && !compoundTarget && !compoundPayload)
            {
                string appArg = CleanAppArg(targetPhrase);
                string resolvedWrite = ResolveApp(appArg);
                if (resolvedWrite != null)
                {
                    // Preserve original casing from raw input for typed payload.
                    int rawValStart = start + mWriteIn.Groups[1].Index;
                    int rawValEnd = rawValStart + mWriteIn.Groups[1].Length - 1;
                    string rawTyped = textToType;
                    if (rawValStart >= 0 && rawValEnd >= rawValStart && rawValEnd < n.Map.Length)
                    {
                        int ri0 = n.Map[rawValStart];
                        int ri1 = n.Map[rawValEnd] + 1;
                        if (ri0 >= 0 && ri1 <= n.Raw.Length && ri1 > ri0)
                            rawTyped = n.Raw.Substring(ri0, ri1 - ri0).Trim();
                    }
                    bool alreadyOpenWrite = WasOpenedThisUtterance(resolvedWrite);
                    FireSync("open-type:" + resolvedWrite + ":" + rawTyped, ct => DoOpenAndType(resolvedWrite, rawTyped, ct, alreadyOpenWrite), direct);
                    return;
                }
            }
            string goal = RawFrom(n, start);
            Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            return;
        }
        // Unquoted target-only / deictic phrases ("type in youtube", "type in the chat", "type it right there")
        // go to the stateful visual AgentLoop — never literally type those words unless quoted.
        if (final && !isQuotedType &&
            DeicticTypeTargetRx.IsMatch(payloadCandidate))
        {
            string goal = RawFrom(n, start);
            Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            return;
        }
        bool hasCompoundActionTail = CompoundActionTailRx.IsMatch(payloadCandidate);
        if (!TellTimeGuardRx.IsMatch(payloadCandidate) &&
            !(final && hasCompoundActionTail) &&
            (PayloadQuestionRx.IsMatch(payloadCandidate) ||
             PayloadMetaTypeRx.IsMatch(payloadCandidate) ||
             (raw.TrimEnd().EndsWith('?') && PayloadTypeSayRx.IsMatch(payloadCandidate) &&
              !QuoteCharsRx.IsMatch(raw) &&
              !PayloadChatRx.IsMatch(payloadCandidate))))
        {
            if (direct || addressed || LooksLikeIntentionalQuestion(raw, payloadCandidate))
                Question?.Invoke(raw.Trim(), final);
            return;
        }
        // "say X in the chat" / "type and say X" / "say X and click send" -> AgentLoop (not TTS or Live Q&A).
        if (final && SayInChatRx.IsMatch(payloadCandidate))
        {
            string goal = RawFrom(n, start);
            Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            return;
        }
        bool tellTime = TellTimeRx.IsMatch(payloadCandidate);
        bool isQuoted = QuotedPayloadStartRx.IsMatch(rawPayloadCandidate) ||
                        DictatedPayloadStartRx.IsMatch(payloadCandidate);
        if (!tellTime && TryParsePayloadCommand(n, start, end, out string payload, out bool payloadSpeed, out bool isType) &&
            (isQuoted || !raw.TrimEnd().EndsWith('?')))
        {
            speedWanted |= payloadSpeed;
            ApplySpeed(speedWanted, final, direct);
            if (!final) return;
            if (isType && !isQuoted && PronounPayloadRx.IsMatch(payload.Trim().TrimEnd('.', '!', '?')))
            {
                string goal = RawFrom(n, start);
                Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                return;
            }
            if (!isType && (payload.Equals("this", StringComparison.OrdinalIgnoreCase) || payload.Equals("that", StringComparison.OrdinalIgnoreCase))) return;

            if (isType)
            {
                FireSync("type:" + payload, ct =>
                {
                    var sw = Stopwatch.StartNew();
                    ct.ThrowIfCancellationRequested();
                    Actions.TypeText(payload, SpeedMode ? 0 : 2, ct);
                    ct.ThrowIfCancellationRequested();
                    Overlay.I?.Log("typed " + payload.Length + " chars", sw.Elapsed.TotalMilliseconds, true);
                    Overlay.I?.Flash();
                }, direct);
            }
            else
            {
                FireSync("say:" + payload, ct =>
                {
                    ct.ThrowIfCancellationRequested();
                    Overlay.I?.Log("say: " + Clip(payload), 0, true);
                    SpeakNow(payload, SpeedMode);
                }, direct);
            }
            return;
        }

        string preSpeed = Segment(n, start, end).TrimEnd('.', '!', '?', ',').Trim();
        bool startsWithNegation = StartsWithNegationRx.IsMatch(preSpeed);
        if (!startsWithNegation && (SpeedOffRx.IsMatch(preSpeed) || PureSpeedOffRx.IsMatch(preSpeed)))
        {
            if (direct || TryMarkUtterance("speed:off"))
            {
                MarkLocalAction();
                EnableSpeed(false, final);
                if (AgentLoop.IsRunning) AgentLoop.SetFast(false);
            }
            return;
        }
        if (PureSpeedOnRx.IsMatch(preSpeed))
        {
            ApplySpeed(true, final, direct);
            if (AgentLoop.IsRunning) AgentLoop.SetFast(true);
            return;
        }

        while (TryStripSpeedSuffix(n, start, ref end)) speedWanted = true;
        ApplySpeed(speedWanted, final, direct);

        string t = StripTrailingFiller(Segment(n, start, end).TrimEnd('.', '!', '?').Trim());
        if (speedWanted && SpeedLeftoverRx.IsMatch(t)) return;
        if (t.Length == 0) return;

        if (final && !startsWithNegation && CouldBeInstantVisualCommand(n, start, end) && TryHandleInstantVisualCommand(RawRange(n, start, end), direct)) return;

        if (!startsWithNegation && SpeedOffRx.IsMatch(t))
        {
            if (direct || TryMarkUtterance("speed:off"))
            {
                MarkLocalAction();
                EnableSpeed(false, final);
            }
            return;
        }

        // --- quick conversational "help me ..." -> AgentLoop when it mentions doing something, else LiveContext ---
        if (HelpMeRx.IsMatch(payloadCandidate))
        {
            if (final && HelpActionVerbRx.IsMatch(payloadCandidate))
                Fire("agent:" + RawFrom(n, start), ct => DoAgentTask(RawFrom(n, start), ct), direct);
            else
                Question?.Invoke(raw.Trim(), final);
            return;
        }

        // --- compound familiar workflows (deterministic, no model round trip) ---
        var mOpenType = OpenTypeRx.Match(t);
        if (mOpenType.Success && final)
        {
            string appArgRaw = mOpenType.Groups[1].Value.Trim();
            string payloadText = mOpenType.Groups[2].Value.Trim();
            int rawValStart = start + mOpenType.Groups[2].Index;
            int rawValEnd = rawValStart + mOpenType.Groups[2].Length - 1;
            string rawTyped = payloadText;
            if (rawValStart >= 0 && rawValEnd >= rawValStart && rawValEnd < n.Map.Length)
            {
                int ri0 = n.Map[rawValStart];
                int ri1 = n.Map[rawValEnd] + 1;
                if (ri0 >= 0 && ri1 <= n.Raw.Length && ri1 > ri0)
                    rawTyped = n.Raw.Substring(ri0, ri1 - ri0).Trim();
            }
            bool hasTailAfterType = OpenTypeTailRx.IsMatch(payloadText) || RawOpenTypeTailRx.IsMatch(rawTyped);
            string rawAppArg = RawRange(n, start + mOpenType.Groups[1].Index, start + mOpenType.Groups[1].Index + mOpenType.Groups[1].Length);
            bool multiTarget = AndThenRx.IsMatch(appArgRaw) || RawCompoundTargetRx.IsMatch(rawAppArg);
            string appArg = CleanAppArg(appArgRaw);
            string resolvedOpen = !hasTailAfterType && !multiTarget ? ResolveApp(appArg) : null;
            if (resolvedOpen != null)
            {
                bool alreadyOpen = WasOpenedThisUtterance(resolvedOpen);
                FireSync("open-type:" + resolvedOpen + ":" + rawTyped, ct => DoOpenAndType(resolvedOpen, rawTyped, ct, alreadyOpen), direct);
                return;
            }
        }
        var mOpenSearch = OpenSearchRx.Match(t);
        if (mOpenSearch.Success && final)
        {
            string searchTarget = mOpenSearch.Groups[1].Value.Trim();
            string query = mOpenSearch.Groups[2].Value.Trim();
            bool isGenericSearch = searchTarget is "google" or "browser" or "the browser" or "my browser" or "internet" or "new tab" or "a new tab";
            int qStart = start + mOpenSearch.Groups[2].Index;
            int qEnd = qStart + mOpenSearch.Groups[2].Length;
            string rawQuery = RawRange(n, qStart, qEnd);
            bool hasTailAfterSearch = OpenSearchTailRx.IsMatch(query) || RawOpenSearchTailRx.IsMatch(rawQuery);
            if (isGenericSearch && !hasTailAfterSearch && query.Length > 0)
            {
                if (rawQuery.Length > 0) query = rawQuery;
                FireSync("open-search:" + query, ct => DoOpenUrl("https://www.google.com/search?q=" + Uri.EscapeDataString(query), "search " + query, ct), direct);
                return;
            }
            string goal = RawFrom(n, start);
            Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            return;
        }

        // --- OPEN NEW TAB (must run before mOpen, because CleanAppArg strips "tab" -> "a new"!) ---
        if (OpenNewTabRx.IsMatch(t.TrimEnd('.', '!', '?')))
        {
            FireQuick("key:newtab", "new tab", _ => Actions.PressKey("ctrl+t"), direct);
            return;
        }

        // --- OPEN APP / URL (partial-safe for built-in OS apps; compound "open X and/then <verb>..." & built-in macros go first!) ---
        if (final && Actions.ForegroundWindowOverride == null &&
            OpenSettingsPageRx.IsMatch(t))
        {
            var earlyMacro = MacroStore.TryMatchBuiltIn(t, "", false);
            if (earlyMacro != null)
            {
                Fire("macro:" + earlyMacro.Id, async ct =>
                {
                    var (ok, msg) = await MacroStore.ReplayAsync(earlyMacro, ct).ConfigureAwait(false);
                    if (ok) { AnnotationBoard.I?.ShowResponse(msg); AgentLoop.RecordTurn(raw.Trim(), msg); }
                    else await DoAgentTask(raw.Trim(), ct).ConfigureAwait(false);
                }, direct);
                return;
            }
        }
        if (final && OpenCompoundRx.IsMatch(t))
        {
            string goal = RawFrom(n, start);
            Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            return;
        }
        var mOpen = OpenRx.Match(t);
        if (mOpen.Success)
        {
            string rawOpenArg = mOpen.Groups[1].Value.Trim();
            if (CompoundTargetRx.IsMatch(rawOpenArg))
            {
                if (final)
                {
                    string goal = RawFrom(n, start);
                    Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                }
                return;
            }
            // Sentence/comma-separated compound ("open notepad. type hello", "open notepad, calculator") must keep its tail.
            string rawOpenFull = RawRange(n, start, end);
            bool openActionTail = RawOpenPunctRx.IsMatch(rawOpenFull);
            if (final && (openActionTail || RawCompoundTargetRx.IsMatch(rawOpenFull)))
            {
                if (!openActionTail && IsCorruptedOpenCompound(rawOpenFull, rawOpenArg))
                {
                    Program.Log("ignored corrupted open fragment: " + Clip(rawOpenFull));
                    return;
                }
                string goal = RawFrom(n, start);
                Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                return;
            }
            string arg = CleanAppArg(rawOpenArg);
            // "start playing it" / "start typing" / "start a new game" are action tasks, never app names ("open new game").
            if (StartPlayingArgRx.IsMatch(arg) || StartGameRx.IsMatch(t))
            {
                if (final)
                {
                    string goal = RawFrom(n, start);
                    Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                }
                return;
            }
            if (arg.Length > 0 && !ArticlePronounRx.IsMatch(arg))
            {
                string app = ResolveApp(arg) ?? (final ? FuzzyCommands.ResolveApp(arg, Apps) : null);
                if (app != null)
                {
                    Fire("open:" + app, ct => DoOpenAppAsync(app, ct), direct);
                    return;
                }
                if (final && Actions.ForegroundWindowOverride == null && arg.Length >= 4 && !arg.Contains('.'))
                {
                    string dynApp = Actions.ResolveDynamicAppFuzzy(arg);
                    if (dynApp != null)
                    {
                        Fire("open-dyn:" + dynApp, ct => DoOpenDynamicAppAsync(dynApp, ct), direct);
                        return;
                    }
                }
                // Preserve the user's original URL casing, path, query and fragment from the raw utterance.
                var mOpenRaw = OpenRawRx.Match(rawOpenFull);
                string rawOpenText = mOpenRaw.Success ? mOpenRaw.Groups[1].Value.Trim() : rawOpenArg;
                string urlCandidate = UrlLeadingArticleRx.Replace(rawOpenText, "").Trim();
                urlCandidate = urlCandidate.TrimEnd('.', '!', '?', ',', ';', ')', ']', '}', '"', '\'');
                if (urlCandidate.Contains(' '))
                {
                    int qIdx = urlCandidate.IndexOf('?');
                    urlCandidate = qIdx > 0
                        ? urlCandidate[..qIdx].Replace(" ", "") + urlCandidate[qIdx..].Replace(" ", "%20")
                        : urlCandidate.Replace(" ", "");
                }
                bool hasScheme = urlCandidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                 urlCandidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                bool looksDomain = LooksDomainRx.IsMatch(urlCandidate);
                string directUrl = hasScheme ? urlCandidate : looksDomain ? "https://" + urlCandidate : null;
                if (directUrl == null && !hasScheme && Actions.TryBuildExplicitDomainUrl(urlCandidate, out string explicitDomainUrl))
                    directUrl = explicitDomainUrl;
                if (directUrl != null)
                {
                    if (Uri.TryCreate(directUrl, UriKind.Absolute, out var parsedUrl) &&
                        (parsedUrl.Scheme == Uri.UriSchemeHttp || parsedUrl.Scheme == Uri.UriSchemeHttps) &&
                        !string.IsNullOrWhiteSpace(parsedUrl.Host))
                    {
                        FireSync("url:" + directUrl, ct => DoOpenUrl(directUrl, arg, ct), direct);
                        return;
                    }
                }
                // Single-letter open targets (e.g. "open x") check exact open browser tab site suffixes first, never fuzzy StartApps.
                if (final && arg.Length == 1 && Actions.ForegroundWindowOverride == null &&
                    UiaBridge.FocusAnyBrowserTabByName(arg, Actions.ForegroundWindow(), out string singleTab))
                {
                    MarkLocalAction();
                    Program.Log($"open single-char tab '{arg}' -> '{singleTab}'");
                    Overlay.I?.Log("tab " + singleTab, 0, true);
                    AnnotationBoard.I?.ShowResponse("Switched to " + singleTab);
                    AgentLoop.RecordTurn("open " + arg, "Switched to " + singleTab);
                    Overlay.I?.Flash();
                    return;
                }
                // Non-hardcoded fallback: StartApps / taskbar UIA first, then visual AgentLoop for web apps, videos, games, etc.
                if (final && arg.Length >= 2 && !AndThenWordRx.IsMatch(t))
                {
                    // Multi-word web/entity search requests skip StartApps; app/tab names try window & tab switch first.
                    if (OpenEntityHintRx.IsMatch(arg))
                    {
                        string goal = RawFrom(n, start);
                        Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                        return;
                    }
                    bool rawArgSingleToken = rawOpenArg.IndexOf(' ') < 0 && rawOpenArg.IndexOf('\t') < 0;
                    Fire("open-dyn:" + arg, ct => DoOpenDynamicAppAsync(arg, ct, rawArgSingleToken), direct);
                    return;
                }
            }
        }

        // --- generic kill / close / switch-to ANY running app (zero hardcoding!) ---
        if (final)
        {
            string rawFullBlock = RawRange(n, start, end);
            bool rawCompoundPunct = RawCloseCompoundPunctRx.IsMatch(rawFullBlock);
            var mKill = KillRx.Match(t);
            if (mKill.Success)
            {
                string rawKillTarget = mKill.Groups[1].Value.Trim();
                if (rawCompoundPunct || CompoundTargetRx.IsMatch(rawKillTarget) || rawKillTarget.Contains(',', StringComparison.Ordinal))
                {
                    string rawGoal = RawFrom(n, start);
                    Fire("agent:" + rawGoal, ct => DoAgentTask(rawGoal, ct), direct);
                    return;
                }
                string appTarget = CleanAppArg(rawKillTarget);
                if (appTarget.Length >= 2 && !IsDeicticOrNonAppTarget(appTarget))
                {
                    FireSync("kill:" + appTarget, ct => DoKillApp(appTarget, true, ct), direct);
                    return;
                }
            }
            // Guard against "close chrome tab", "close the video", or "close <active site> in <browser>" killing the whole browser!
            // Strip trailing conversational filler ("too", "also", "please", "now") so "close this tab also" / "close tesseract too" never leak into KillApp.
            string tClose = StripTrailingFiller(t);
            bool fgIsBrowser = Actions.ForegroundWindowOverride == null && Actions.IsBrowserWindow(Actions.ForegroundWindow());
            if (CloseOtherTabRx.IsMatch(tClose))
            {
                if (fgIsBrowser)
                {
                    Fire("key:closeothertab", async ct =>
                    {
                        Actions.PressKey("ctrl+shift+tab");
                        await Task.Delay(80, ct).ConfigureAwait(false);
                        Actions.PressKey("ctrl+w");
                        Overlay.I?.Log("close other tab", 80, true);
                    }, direct);
                    return;
                }
            }
            else if (CloseSimpleTargetRx.IsMatch(tClose))
            {
                FireQuick("key:closetab", "close tab", _ => Actions.PressKey("ctrl+w"), direct);
                return;
            }
            var mNamedTab = NamedTabRx.Match(tClose);
            if (mNamedTab.Success)
            {
                string tabName = StripTrailingFiller(mNamedTab.Groups[1].Value);
                string rawGoal = RawFrom(n, start);
                if (tabName.Length >= 2 && !IsDeicticOrNonAppTarget(tabName))
                {
                    Fire("closetab:" + tabName, async ct =>
                    {
                        var sw = Stopwatch.StartNew();
                        IntPtr fg = Actions.ForegroundWindow();
                        if (fgIsBrowser && UiaBridge.CloseBrowserTabByName(tabName, fg, out string closedTitle))
                        {
                            string msg = "Closed tab: " + Clip(closedTitle);
                            Overlay.I?.Log(msg, sw.Elapsed.TotalMilliseconds, true);
                            AnnotationBoard.I?.ShowResponse(msg);
                            AgentLoop.RecordTurn(rawGoal, msg);
                            Overlay.I?.Flash();
                            return;
                        }
                        if (fgIsBrowser && UiaBridge.ScoreTabTitleMatch(Actions.WindowTitle(fg), tabName) >= 60)
                        {
                            Actions.PressKey("ctrl+w", ct);
                            Overlay.I?.Log("close active tab " + tabName, sw.Elapsed.TotalMilliseconds, true);
                            AnnotationBoard.I?.ShowResponse("Closed " + tabName + " tab.");
                            AgentLoop.RecordTurn(rawGoal, "Closed " + tabName + " tab.");
                            Overlay.I?.Flash();
                            return;
                        }
                        // Never blindly press ctrl+w on the wrong tab — let AgentLoop locate it visually.
                        await DoAgentTask(rawGoal, ct).ConfigureAwait(false);
                    }, direct);
                    return;
                }
            }
            var mCloseApp = CloseAppRx.Match(tClose);
            if (mCloseApp.Success)
            {
                string rawTarget = StripTrailingFiller(InAppSuffixRx.Replace(mCloseApp.Groups[1].Value, ""));
                string rawGoal = RawFrom(n, start);
                if (rawCompoundPunct || CompoundTargetRx.IsMatch(rawTarget) || rawTarget.Contains(',', StringComparison.Ordinal))
                {
                    Fire("agent:" + rawGoal, ct => DoAgentTask(rawGoal, ct), direct);
                    return;
                }
                string appTarget = StripTrailingFiller(CleanAppArg(rawTarget));
                if (fgIsBrowser && appTarget.Length >= 3 && !IsDeicticOrNonAppTarget(appTarget) &&
                    !Actions.IsBrowserProcessName(appTarget) &&
                    Actions.WindowTitle(Actions.ForegroundWindow()).Contains(appTarget, StringComparison.OrdinalIgnoreCase))
                {
                    FireQuick("key:closetab", "close tab", _ => Actions.PressKey("ctrl+w"), direct);
                    return;
                }
                if (appTarget.Length >= 2 && !IsDeicticOrNonAppTarget(appTarget))
                {
                    if (Actions.KillAppOverride != null || Actions.ForegroundWindowOverride != null)
                        FireSync("close:" + appTarget, ct => DoKillApp(appTarget, false, ct), direct);
                    else
                        Fire("close:" + appTarget, ct => DoCloseSmartAsync(appTarget, rawGoal, ct), direct);
                    return;
                }
            }
            var mSwitchApp = SwitchAppRx.Match(t);
            if (mSwitchApp.Success)
            {
                string rawSwitchTarget = mSwitchApp.Groups[1].Value.Trim();
                if (rawCompoundPunct || CompoundTargetRx.IsMatch(rawSwitchTarget) || rawSwitchTarget.Contains(',', StringComparison.Ordinal))
                {
                    string rawGoal = RawFrom(n, start);
                    Fire("agent:" + rawGoal, ct => DoAgentTask(rawGoal, ct), direct);
                    return;
                }
                string appTarget = CleanAppArg(rawSwitchTarget);
                if (appTarget.Length >= 2 && !IsDeicticOrNonAppTarget(appTarget))
                {
                    Fire("focus:" + appTarget, ct => DoFocusAppAsync(appTarget, ct), direct);
                    return;
                }
            }
        }

        // Only explicit "google <query>" jumps straight to Google; "search <query>" goes to AgentLoop so it uses the active site/app's own search bar!
        var mSearch = GoogleSearchRx.Match(t);
        if (mSearch.Success && final)
        {
            string q = mSearch.Groups[1].Value.Trim();
            FireSync("search:" + q, ct => DoOpenUrl("https://www.google.com/search?q=" + Uri.EscapeDataString(q), "search " + q, ct), direct);
            return;
        }

        // --- media / volume / system. Exact % and per-app audio run before generic volume/mute. ---
        var mAppVol = final ? AppVolumeRx.Match(t) : Match.Empty;
        if (mAppVol.Success && int.TryParse(mAppVol.Groups[2].Value, out int appPct) && appPct <= 100)
        {
            string appName = mAppVol.Groups[1].Value.Trim();
            string query = appName is "this app" or "active app" or "current app" or "this window" ? "" : appName;
            FireQuick("vol:app:" + query + ":" + appPct, $"volume {appPct}%", _ =>
            {
                bool ok = Actions.SetAppAudio(query, appPct, appPct > 0 ? false : null);
                string label = query.Length == 0 ? "this app" : appName;
                AnnotationBoard.I?.ShowResponse(ok ? $"Set {label} volume to {appPct}%." : $"Couldn't find audio session for {label}.");
            }, direct);
            return;
        }
        var mMasterVol = final ? MasterVolumeRx.Match(t) : Match.Empty;
        if (mMasterVol.Success && int.TryParse(mMasterVol.Groups[1].Value, out int masterPct) && masterPct <= 100)
        {
            FireQuick("vol:set:" + masterPct, $"volume {masterPct}%", _ =>
            {
                bool ok = Actions.SetMasterVolume(masterPct);
                AnnotationBoard.I?.ShowResponse(ok ? $"Volume set to {masterPct}%." : "Couldn't change volume.");
            }, direct);
            return;
        }
        var mAppMute = final ? AppMuteRx.Match(t) : Match.Empty;
        if (mAppMute.Success)
        {
            bool shouldMute = mAppMute.Groups[1].Value == "mute";
            string target = mAppMute.Groups[2].Value.Trim();
            if (target is "volume" or "sound" or "audio" or "pc" or "computer" or "system" or "everything")
            {
                FireQuick("vol:mute:" + shouldMute, shouldMute ? "mute" : "unmute", _ => Actions.SetMasterMute(shouldMute), direct);
                return;
            }
            if (target is not ("mic" or "microphone"))
            {
                string query = target is "this app" or "active app" or "current app" or "this window" or "this" or "it" ? "" : target;
                FireQuick("vol:appmute:" + query + ":" + shouldMute, (shouldMute ? "mute " : "unmute ") + target, _ =>
                {
                    bool ok = Actions.SetAppAudio(query, null, shouldMute);
                    string label = query.Length == 0 ? "this app" : target;
                    AnnotationBoard.I?.ShowResponse(ok ? $"{(shouldMute ? "Muted" : "Unmuted")} {label}." : $"No active audio for {label}.");
                }, direct);
                return;
            }
        }
        string tSys = StripTrailingFiller(t);
        if (!startsWithNegation)
        {
            if (VolumeUpRx.IsMatch(tSys))
            {
                Action<CancellationToken> volUpAct = token =>
                {
                    int count = SpeedMode ? 5 : 3;
                    for (int i = 0; i < count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        Actions.VolumeUp();
                    }
                };
                RememberInstant("vol:up", "volume up", volUpAct);
                FireQuick("vol:up", "volume up", volUpAct, direct);
                return;
            }
            if (VolumeDownRx.IsMatch(tSys))
            {
                Action<CancellationToken> volDnAct = token =>
                {
                    int count = SpeedMode ? 5 : 3;
                    for (int i = 0; i < count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        Actions.VolumeDown();
                    }
                };
                RememberInstant("vol:dn", "volume down", volDnAct);
                FireQuick("vol:dn", "volume down", volDnAct, direct);
                return;
            }
            if (final && UnmuteRx.IsMatch(tSys)) { FireQuick("vol:unmute", "unmute", _ => Actions.SetMasterMute(false), direct); return; }
            if (final && MuteRx.IsMatch(tSys)) { FireQuick("vol:mute", "mute", _ => Actions.SetMasterMute(true), direct); return; }
            if (PausePolicy.HasPausedTask && PausePolicy.IsResumePhrase(tSys))
            {
                string resumed = PausePolicy.ConsumePausedGoal();
                if (!string.IsNullOrEmpty(resumed))
                {
                    Fire("resume:" + resumed, ct => DoAgentTask($"{resumed} [{PausePolicy.ResumeNote}]", ct), direct);
                    AnnotationBoard.I?.ShowResponse("Resuming...");
                    return;
                }
            }
            if (TryGetMediaDesiredState(tSys, out string mediaDesired)) { FireMediaExact(mediaDesired, mediaDesired == "pause" ? "pause" : "play", direct); return; }
            if (MediaStopRx.IsMatch(tSys))
            {
                // "stop the music" / "stop the video" while idle must pause playback (not fall through to Live).
                Fire("media:pause", async ct =>
                {
                    var (ok, msg) = await MediaBridge.TryCommandAsync("pause", null, ct).ConfigureAwait(false);
                    if (ok)
                    {
                        WorldState.RecordTransition(msg);
                        WorldState.RecordMediaState(msg);
                        ConversationContext.Remember("media", msg);
                        AnnotationBoard.I?.ShowResponse(msg);
                        AgentLoop.RecordTurn(tSys, msg);
                    }
                    else Actions.MediaPlayPause();
                }, direct);
                return;
            }
            if (MediaNextRx.IsMatch(tSys)) { FireQuick("media:next", "next track", _ => Actions.MediaNext(), direct); return; }
            if (MediaPrevRx.IsMatch(tSys)) { FireQuick("media:prev", "previous track", _ => Actions.MediaPrev(), direct); return; }
            if (ShowDesktopRx.IsMatch(tSys)) { FireQuick("win:desktop", "show desktop", _ => Actions.ShowDesktop(), direct); return; }
            if (SwitchWindowRx.IsMatch(tSys)) { FireQuick("win:switch", "switch window", _ => Actions.SwitchWindow(), direct); return; }
            if (final && CloseWindowRx.IsMatch(tSys)) { FireQuick("win:close", "close window", _ => Actions.CloseWindow(), direct); return; }
            if (final && LockCommandRx.IsMatch(tSys)) { FireQuick("sys:lock", "lock pc", _ => Actions.Lock(), direct); return; }
            if (ScreenshotRx.IsMatch(tSys))
            {
                FireSync("sys:shot", ct =>
                {
                    var sw = Stopwatch.StartNew();
                    ct.ThrowIfCancellationRequested();
                    Actions.SaveScreenshot();
                    ct.ThrowIfCancellationRequested();
                    Overlay.I?.Log("screenshot saved", sw.Elapsed.TotalMilliseconds, true);
                    Overlay.I?.Flash();
                    Speak("saved", SpeedMode, ct);
                }, direct);
                return;
            }
            if (CurrentTimeRx.IsMatch(tSys))
            {
                FireQuick("sys:time", "time", token =>
                {
                    string nowText = DateTime.Now.ToString("h:mm tt", CultureInfo.InvariantCulture);
                    Overlay.I?.Heard(nowText, true);
                    AnnotationBoard.I?.ShowResponse(nowText);
                }, direct);
                return;
            }
        }

        // Speculative mid-utterance pre-navigation (Skydive-style): as soon as a live partial completes
        // "go to <X> and..." / "open <X> then...", focus/open the known window/tab/app/bookmark immediately
        // so it is already loaded when the user finishes the second clause. Never guesses URLs or kills apps.
        if (!final && !startsWithNegation && Actions.OpenTargetOverride == null && Actions.ForegroundWindowOverride == null)
            TrySpeculativePreOpen(raw);

        // --- final-only actions ---
        if (!final) return;
        lastSpecPreOpenKey = "";
        // Stateful follow-ups (back/undo/more/again) require directed or live-context speech; never ambient chatter.
        bool statefulContextOk = addressed || direct ||
            (AgentLoop.HasRecentTurn(16_000) && !SherpaAsr.IsBackchannelOrFiller(raw) && !SherpaAsr.IsOutroGhost(raw));

        if (!startsWithNegation && TryHandleGroundedFollowUp(raw, t, direct)) return;

        if (TryExtractArrowSequence(raw, out string[] arrowKeys))
        {
            string label = string.Join(" ", arrowKeys);
            Fire("keys:" + label, async ct =>
            {
                for (int i = 0; i < arrowKeys.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    Actions.PressKey(arrowKeys[i], ct);
                    if (i + 1 < arrowKeys.Length) await Task.Delay(45, ct).ConfigureAwait(false);
                }
                Overlay.I?.Log("pressed " + label, 0, true);
                AnnotationBoard.I?.ShowResponse("Pressed " + label);
                AgentLoop.RecordTurn(raw.Trim(), "Pressed " + label);
            }, direct);
            return;
        }
        if (FollowInstructionsCommandRx.IsMatch(t.TrimEnd('.', '!', '?')))
        {
            const string readyMsg = "Ready — call out your moves (left, right, up, down).";
            AnnotationBoard.I?.ShowResponse(readyMsg);
            AgentLoop.RecordTurn(raw.Trim(), readyMsg);
            Overlay.I?.Log("ready for key commands", 0, true);
            return;
        }

        var mClick = !AndThenWordRx.IsMatch(t)
            ? ClickRx.Match(t)
            : Match.Empty;
        if (mClick.Success)
        {
            string rawTarget = mClick.Groups[1].Value.Trim();
            string target = CleanClickTarget(rawTarget).TrimEnd('.', '!', '?', ',').Trim();
            if (target.Length == 0) return;
            // Positional, media-seek, relational, or multi-instance disambiguation requests ("click the other copy button",
            // "click the second one", "click the copy button on the AI's prompt", "click halfway into this video")
            // MUST go to the visual AgentLoop so Haiku sees the screen + @(x%,y%) coordinates instead of blind UIA match #1.
            // Keep bare known-app spatial clicks ("click notepad in the bottom left") on DoClick.
            bool isKnownAppClick = ResolveApp(CleanAppArg(target)) != null;
            if (ClickSeekSpatialRx.IsMatch(rawTarget) ||
                (!isKnownAppClick && (SoundMatch.IsPronounOrBlocked(target) ||
                 target.Equals("copy", StringComparison.OrdinalIgnoreCase) ||
                 ClickDisambiguationRx.IsMatch(rawTarget))))
            {
                string goal = RawFrom(n, start);
                Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                return;
            }
            if (target == "enter") { FireQuick("key:enter", "press enter", _ => Actions.Enter(), direct); return; }
            if (target == "escape" || target == "esc") { FireQuick("key:esc", "press escape", _ => Actions.Escape(), direct); return; }
            if (target == "tab") { FireQuick("key:tab", "press tab", _ => Actions.Tap(0x09), direct); return; }
            if (target == "space") { FireQuick("key:space", "press space", _ => Actions.Tap(0x20), direct); return; }
            if (target == "backspace") { FireQuick("key:bs", "backspace", _ => Actions.Tap(0x08), direct); return; }
            if (target == "delete") { FireQuick("key:del", "delete", _ => Actions.Tap(0x2E), direct); return; }
            Fire("click:" + target, ct => DoClick(target, ct), direct);
            return;
        }
        if (t == "copy") { FireQuick("key:copy", "copy", _ => Actions.Copy(), direct); return; }
        if (t == "paste") { FireQuick("key:paste", "paste", _ => Actions.Paste(), direct); return; }
        if (t == "select all") { FireQuick("key:all", "select all", _ => Actions.SelectAll(), direct); return; }
        if (t == "enter" || t == "press enter") { FireQuick("key:enter", "press enter", _ => Actions.Enter(), direct); return; }
        if (t == "escape" || t == "cancel that" || t == "esc") { FireQuick("key:esc", "press escape", _ => Actions.Escape(), direct); return; }
        if (Actions.ForegroundWindowOverride == null)
        {
            string idleTabRaw = RawFrom(n, start).Trim();
            if (TryExtractDirectTabSwitch(idleTabRaw, out string idleTab) &&
                TryFocusDirectTarget(idleTab, Actions.ForegroundWindow(), out string idleTitle, out bool idleIsTab))
            {
                MarkLocalAction();
                Program.Log($"idle direct {(idleIsTab ? "tab" : "window")} switch '{idleTab}' -> '{idleTitle}'");
                Overlay.I?.Log((idleIsTab ? "tab " : "focus ") + idleTitle, 0, true);
                AnnotationBoard.I?.ShowResponse("Switched to " + idleTitle);
                AgentLoop.RecordTurn(idleTabRaw, "Switched to " + idleTitle);
                Overlay.I?.Flash();
                return;
            }
        }
        bool inBrowser = Actions.ForegroundWindowOverride != null || Actions.IsBrowserWindow(Actions.ForegroundWindow());
        if (NewTabRx.IsMatch(t)) { FireQuick("key:newtab", "new tab", _ => Actions.PressKey("ctrl+t"), direct); return; }
        if (inBrowser && ReopenTabRx.IsMatch(t)) { FireQuick("key:reopentab", "reopen tab", _ => Actions.PressKey("ctrl+shift+t"), direct); return; }
        if (inBrowser && NextTabRx.IsMatch(t)) { RememberInstant("key:nexttab", "next tab", _ => Actions.PressKey("ctrl+tab")); FireQuick("key:nexttab", "next tab", _ => Actions.PressKey("ctrl+tab"), direct); return; }
        if (inBrowser && PrevTabRx.IsMatch(t)) { RememberInstant("key:prevtab", "previous tab", _ => Actions.PressKey("ctrl+shift+tab")); FireQuick("key:prevtab", "previous tab", _ => Actions.PressKey("ctrl+shift+tab"), direct); return; }
        string tBack = StripTrailingFiller(t);
        if (statefulContextOk && !startsWithNegation && BackCommandRx.IsMatch(tBack))
        {
            bool explicitInPage = BackInPageRx.IsMatch(tBack);
            if (!explicitInPage && Actions.ForegroundWindowOverride == null && Actions.TryGoBackToPreviousWindow(out string prevWinTitle))
            {
                MarkLocalAction();
                string backLabel = string.IsNullOrWhiteSpace(prevWinTitle) ? "previous window" : Clip(prevWinTitle);
                Program.Log($"quick go back -> prev window '{backLabel}'");
                Overlay.I?.Log("back " + backLabel, 0, true);
                AnnotationBoard.I?.ShowResponse("Back to " + backLabel);
                AgentLoop.RecordTurn(raw.Trim(), "Back to " + backLabel);
                Overlay.I?.Flash();
                return;
            }
            // After an agent task that navigated away (minimized the user's app, looped browser tabs),
            // "go back" means return to where the user was rather than browser history; the journal
            // restores the pre-task window recorded when that task began.
            if (!explicitInPage && Actions.ForegroundWindowOverride == null && AgentLoop.HasRecentTurn(30_000))
            {
                var (backOk, backMsg) = ActionJournal.TryUndoLast();
                if (backOk)
                {
                    MarkLocalAction();
                    Program.Log("go back -> journal: " + backMsg);
                    Overlay.I?.Log(backMsg, 0, true);
                    AnnotationBoard.I?.ShowResponse(backMsg);
                    AgentLoop.RecordTurn(raw.Trim(), backMsg);
                    Overlay.I?.Flash();
                    return;
                }
            }
            if (inBrowser)
            {
                RememberInstant("key:back", "go back", _ => Actions.PressKey("alt+left"));
                FireQuick("key:back", "go back", _ => Actions.PressKey("alt+left"), direct);
                return;
            }
        }
        if (inBrowser && ForwardCommandRx.IsMatch(t)) { RememberInstant("key:fwd", "go forward", _ => Actions.PressKey("alt+right")); FireQuick("key:fwd", "go forward", _ => Actions.PressKey("alt+right"), direct); return; }
        if (RefreshRx.IsMatch(t)) { FireQuick("key:refresh", "refresh", _ => Actions.PressKey("ctrl+r"), direct); return; }
        if (inBrowser && FindRx.IsMatch(t)) { FireQuick("key:find", "find", _ => Actions.PressKey("ctrl+f"), direct); return; }
        if (final && !startsWithNegation && TryParseRepeatCommand(StripTrailingFiller(t), out int repMult, out bool half))
        {
            string repKey;
            string repLabel;
            Action<CancellationToken> baseAct;
            int baseScrollDelta;
            lock (gate)
            {
                long age = lastInstantTick > 0 ? Environment.TickCount64 - lastInstantTick : long.MaxValue;
                bool scrollRepeat = lastInstantKey.StartsWith("scroll:", StringComparison.Ordinal);
                bool allow = lastInstantAction != null &&
                    (statefulContextOk ? age <= 15_000 : (scrollRepeat && age <= 12_000));
                if (!allow)
                {
                    baseAct = null;
                    repKey = "";
                    repLabel = "";
                    baseScrollDelta = 0;
                }
                else
                {
                    repKey = lastInstantKey;
                    repLabel = lastInstantLabel;
                    baseAct = lastInstantAction;
                    baseScrollDelta = lastInstantScrollDelta;
                    lastInstantTick = Environment.TickCount64;
                }
            }
            if (baseAct != null)
            {
                Action<CancellationToken> repAct = half && baseScrollDelta != 0
                    ? _ => Actions.Scroll(baseScrollDelta / 2)
                    : ct =>
                    {
                        for (int i = 0; i < repMult; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            baseAct(ct);
                            if (i + 1 < repMult) Thread.Sleep(40);
                        }
                    };
                Program.Log($"instant repeat {repKey} x{repMult}{(half ? " half" : "")}");
                FireQuick(repKey, half ? repLabel + " (a bit)" : (repMult > 1 ? $"{repLabel} x{repMult}" : repLabel), repAct, direct);
                return;
            }
        }
        if (inBrowser && ZoomInRx.IsMatch(t)) { RememberInstant("key:zoomin", "zoom in", _ => Actions.PressKey("ctrl+=")); FireQuick("key:zoomin", "zoom in", _ => Actions.PressKey("ctrl+="), direct); return; }
        if (inBrowser && ZoomOutRx.IsMatch(t)) { RememberInstant("key:zoomout", "zoom out", _ => Actions.PressKey("ctrl+-")); FireQuick("key:zoomout", "zoom out", _ => Actions.PressKey("ctrl+-"), direct); return; }
        if (inBrowser && ZoomResetRx.IsMatch(t)) { FireQuick("key:zoomreset", "reset zoom", _ => Actions.PressKey("ctrl+0"), direct); return; }
        if (FullscreenRx.IsMatch(t) &&
            !(t is "fullscreen" or "full screen" && inBrowser && IsLikelyMediaWindow(Actions.WindowTitle(Actions.ForegroundWindow()))))
        {
            FireQuick("key:fullscreen", "fullscreen", _ => Actions.PressKey("f11"), direct);
            return;
        }
        if (TryExtractSeekSpec(t, out double? seekRatio, out TimeSpan? seekAbs, out TimeSpan? seekDelta))
        {
            FireSeek(raw, t, direct, seekRatio, seekAbs, seekDelta);
            return;
        }
        if (inBrowser && IsLikelyMediaWindow(Actions.WindowTitle(Actions.ForegroundWindow())) && TryExtractSeekDigit(t, out char fallbackDigit))
        {
            string key = fallbackDigit.ToString();
            FireQuick("key:seek:" + key, $"seek {((fallbackDigit - '0') * 10)}%", _ => Actions.PressKey(key), direct);
            return;
        }
        if (TryParseScrollCommand(StripTrailingFiller(t), out bool scrollUp, out int baseTicks, out int ticks))
        {
            int delta = (scrollUp ? 120 : -120) * baseTicks;
            string dir = scrollUp ? "up" : "down";
            RememberInstant("scroll:" + dir, "scroll " + dir, ct => Actions.ScrollInActiveWindow(baseTicks, scrollUp, ct), delta);
            Fire("scroll:" + dir, ct => DoScrollCommandAsync(dir, ticks, scrollUp, false, RawFrom(n, start).Trim(), ct), direct);
            return;
        }
        if (ScrollTopRx.IsMatch(t)) { FireQuick("key:top", "top", _ => Actions.Tap(0x24), direct); return; }
        if (ScrollBottomRx.IsMatch(t)) { FireQuick("key:bottom", "bottom", _ => Actions.Tap(0x23), direct); return; }
        if (inBrowser && AddressBarRx.IsMatch(t)) { FireQuick("key:addr", "address bar", _ => Actions.PressKey("ctrl+l"), direct); return; }
        if (statefulContextOk && !startsWithNegation && UndoRx.IsMatch(t))
        {
            if (TryUndoDrawing(out string drawingUndoMsg))
            {
                MarkLocalAction();
                AgentLoop.RecordTurn(raw.Trim(), drawingUndoMsg);
                AnnotationBoard.I?.ShowResponse(drawingUndoMsg);
                return;
            }
            var (jOk, jMsg) = ActionJournal.TryUndoLast();
            if (jOk)
            {
                MarkLocalAction();
                AgentLoop.RecordTurn(raw.Trim(), jMsg);
                AnnotationBoard.I?.ShowResponse(jMsg);
                return;
            }
            FireQuick("key:undo", "undo", _ => Actions.Chord(0x11, 0x5A), direct);
            AgentLoop.RecordTurn(raw.Trim(), "Undid the last action.");
            AnnotationBoard.I?.ShowResponse("Undid that.");
            return;
        }
        if (final && PausePolicy.HasPausedTask && PausePolicy.IsResumePhrase(t))
        {
            string resumed = PausePolicy.ConsumePausedGoal();
            if (!string.IsNullOrEmpty(resumed))
            {
                Fire("resume:" + resumed, ct => DoAgentTask($"{resumed} [{PausePolicy.ResumeNote}]", ct), direct);
                AnnotationBoard.I?.ShowResponse("Resuming...");
                return;
            }
        }
        if (final && StopWatchingRx.IsMatch(t))
        {
            LocalWatcher.Stop();
            MarkLocalAction();
            AnnotationBoard.I?.ShowResponse("Stopped watching.");
            return;
        }
        var watchMatch = final ? WatchForRx.Match(t) : Match.Empty;
        if (watchMatch.Success && Actions.ForegroundWindowOverride == null)
        {
            string needle = watchMatch.Groups[1].Value.Trim().Trim('"');
            if (needle.Length >= 2)
            {
                LocalWatcher.StartForText(needle, msg => AgentLoop.RecordTurn(raw.Trim(), msg));
                MarkLocalAction();
                AnnotationBoard.I?.ShowResponse($"Watching for \"{needle}\".");
                return;
            }
        }
        if (t == "clear" || t == "clear log") { MarkLocalAction(); AgentLoop.ClearTurns(); Overlay.I?.ClearLog(); ConversationContext.ClearRecent(); return; }
        if (final && ClearMacrosRx.IsMatch(t))
        {
            MacroStore.ClearAll();
            MarkLocalAction();
            AnnotationBoard.I?.ShowResponse("Cleared saved macros.");
            return;
        }
        // Optional snaprec companion integration (zero bundled bloat when absent).
        if (final && RecordScreenRx.IsMatch(t))
        {
            string snaprec = FindSnaprecExe();
            if (snaprec != null)
            {
                bool region = t.Contains("region") || t.Contains("area");
                FireQuick("snaprec:start", "start recording", _ =>
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(snaprec, region ? "" : "--full") { UseShellExecute = false }); } catch { }
                }, direct);
                AnnotationBoard.I?.ShowResponse(region ? "Select a region to record." : "Recording started.");
                return;
            }
        }
        if (final && Actions.ForegroundWindowOverride == null && t.Length >= 4)
        {
            string appClass = "", procName = "";
            bool fgBrowser = false;
            try
            {
                IntPtr fg = Actions.ForegroundWindow();
                fgBrowser = Actions.IsBrowserWindow(fg);
                procName = Actions.ForegroundProcessName(fg);
                appClass = fgBrowser ? "browser" : Actions.WindowTitle(fg).Split('-', '—')[^1].Trim().ToLowerInvariant();
            }
            catch { }
            var macro = MacroStore.TryMatchBuiltIn(t, procName, fgBrowser)
                ?? (t.Length >= 8 && MacroStore.Count > 0 ? MacroStore.TryMatch(t, appClass) : null);
            if (macro != null)
            {
                Fire("macro:" + macro.Id, async ct =>
                {
                    var (ok, msg) = await MacroStore.ReplayAsync(macro, ct).ConfigureAwait(false);
                    if (ok) { AnnotationBoard.I?.ShowResponse(msg); AgentLoop.RecordTurn(raw.Trim(), msg); }
                    else await DoAgentTask(raw.Trim(), ct).ConfigureAwait(false);
                }, direct);
                return;
            }
        }
        if (final && BareIncompleteVerbRx.IsMatch(t))
        {
            Program.Log("ignored incomplete verb: " + Clip(t));
            return;
        }
        if (final && LooksLikeActionTask(t))
        {
            string goal = RawFrom(n, start);
            if (goal.Length > 0)
            {
                Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                return;
            }
        }
        if (direct || addressed || LooksLikeIntentionalQuestion(raw, t))
        {
            // Skip Live.cs double-hop (-640 to -1,150 ms) for non-question action phrases that missed LooksLikeActionTask.
            if (final && !raw.TrimEnd().EndsWith('?') && !LooksLikeIntentionalQuestion(raw, t) &&
                !FinalQuestionGuardRx.IsMatch(t) &&
                FinalActionVerbRx.IsMatch(t))
            {
                string goal = RawFrom(n, start);
                if (goal.Length > 0)
                {
                    Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                    return;
                }
            }
            Question?.Invoke(raw.Trim(), final);
            return;
        }
        // Active 16 s follow-up window right after Feather replied or offered: accept short confirmations ("Yes.", "Do it.", "Go ahead.")
        // and natural continuations ("In the browser, not YouTube.") without requiring the wake word again.
        if (final && (VoiceSmartHelpers.IsAnswerWindowOpen() || AgentLoop.HasRecentTurn(16_000)) && !SherpaAsr.IsOutroGhost(raw))
        {
            if (VoiceSmartHelpers.IsAnswerWindowOpen() &&
                (VoiceSmartHelpers.IsShortAnswer(t) || FollowUpConfirmRx.IsMatch(t.TrimEnd('.', '!', '?'))))
            {
                Question?.Invoke(raw.Trim(), true);
                return;
            }
            // Contextual follow-ups ("why?", "the second one", "what about that?") go to Live with recent Q&A attached.
            if (ConversationContext.IsFollowUpCue(t))
            {
                bool cueCorrection = CorrectionCueRx.IsMatch(t);
                if (AgentLoop.HasRecentTurn(16_000) && cueCorrection && LooksLikeFollowUpAction(t))
                {
                    string goal = RawFrom(n, start);
                    Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                    return;
                }
                // "go back" / "undo" are desktop actions, never Live Q&A questions; sending them to the
                // model made Feather describe tabs instead of returning to the user's previous window.
                if (!startsWithNegation && TryHandleFollowUpBackUndo(raw.Trim(), t, direct)) return;
                Question?.Invoke(raw.Trim(), true);
                return;
            }
            if (AgentLoop.HasRecentTurn(16_000) && !SherpaAsr.IsBackchannelOrFiller(raw) && !SherpaAsr.IsShortCliche(raw))
            {
                int wc = t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                bool looksCorrection = CorrectionCueRx.IsMatch(t);
                if (wc >= 2 && looksCorrection && LooksLikeFollowUpAction(t))
                {
                    string goal = RawFrom(n, start);
                    Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                }
                else if (wc >= 4 || (wc >= 2 && (raw.TrimEnd().EndsWith('?') ||
                         FollowUpTopicRx.IsMatch(t) ||
                         FollowUpOrdinalRx.IsMatch(t))) ||
                         FollowUpConfirmShortRx.IsMatch(t.TrimEnd('.', '!', '?')))
                {
                    Question?.Invoke(raw.Trim(), true);
                }
            }
        }
    }

    internal static bool TryExtractNegatedCorrectionTail(string raw, out string tail)
    {
        tail = "";
        string s = raw ?? "";
        var m = NegatedCorrectionTailSplitRx.Match(s);
        if (!m.Success) return false;
        string rest = s[(m.Index + m.Length)..].Trim();
        if (rest.Length < 4) return false;
        tail = rest;
        return true;
    }

    /// <summary>
    /// True when the goal begins with an explicit negation of an action. A safe positive replacement
    /// tail ("don't open X, open Y") is returned in <paramref name="goal"/>; otherwise goal is empty.
    /// </summary>
    internal static bool TryExtractNegatedCorrectionGoal(string raw, out string goal)
    {
        goal = raw ?? "";
        string s = (raw ?? "").Trim();
        if (s.Length == 0) return false;
        bool negated = NegatedCommandRx.IsMatch(s) || NegatedStatefulRx.IsMatch(s);
        if (!negated) return false;
        if (NegatedCommandRx.IsMatch(s) && TryExtractNegatedCorrectionTail(s, out string tail))
        {
            goal = tail;
            return true;
        }
        goal = "";
        return true;
    }

    /// <summary>
    /// Conservative predicate for an unambiguous action command that must never spend a slow Live model turn.
    /// Questions, negations, self-quit phrases, and conversational confirmations return false.
    /// </summary>
    internal static bool ShouldBypassLiveModel(string raw)
    {
        string s = (raw ?? "").Trim();
        if (s.Length < 3) return false;
        if (IsSelfQuitRequest(s)) return false;
        string normalized = FuzzyCommands.Normalize(s);
        var n = NormalizeMap(normalized);
        if (n.Text.Length == 0) return false;
        int start = 0, end = n.Text.Length;
        if (!n.Text.StartsWith("lightning mode", StringComparison.Ordinal)) start = StripWake(n, start, end);
        start = StripPoliteness(n, start, end);
        int late = StripWake(n, start, end);
        if (late > start) start = StripPoliteness(n, late, end);
        string t = StripTrailingFiller(Segment(n, start, end).TrimEnd('.', '!', '?', ',', ' ').Trim());
        if (t.Length < 3) return false;
        // Negated commands and polite declines are handled locally by Brain (ignored/declined) with zero model turn.
        if (NegatedCommandRx.IsMatch(s) || NegatedCommandRx.IsMatch(normalized) || NegatedCommandRx.IsMatch(t) ||
            NegatedStatefulRx.IsMatch(t) || PoliteDeclineRx.IsMatch(t) ||
            CancelLeadInRx.IsMatch(t) || CancelLeadInRx.IsMatch(s)) return true;
        if (FinalQuestionGuardRx.IsMatch(t) || PayloadQuestionRx.IsMatch(t)) return false;
        if (LiveQuestionWordRx.IsMatch(t)) return false;
        // Pure speed-mode toggles, media transport, and stop/bye are local Brain commands; never burn a model turn on them.
        if (TryHandlePureSpeedRequest(s, out _) || TryHandlePureSpeedRequest(t, out _) ||
            PureSpeedOffRx.IsMatch(t) || PureSpeedOnRx.IsMatch(t) || SpeedOffRx.IsMatch(t) || MultiSpeedOnlyRx.IsMatch(t) ||
            MediaPlayPauseRx.IsMatch(t) || MediaStopRx.IsMatch(t) ||
            IsStopText(t) || IsByeText(t)) return true;
        return LooksLikeActionTaskCore(t) || FinalActionVerbRx.IsMatch(t);
    }

    internal void RequestQuitFromLive()
    {
        MarkLocalAction();
        QuitRequested?.Invoke();
    }

    static bool LooksLikeFollowUpAction(string t) =>
        FollowUpActionRx.IsMatch(t ?? "");

    static bool IsBareIncompleteOrFillerSteer(string raw)
    {
        string s = (raw ?? "").Trim();
        if (s.Length == 0) return true;
        s = s.Trim('.', '!', '?', ',', ';', ':').Trim();
        if (s.Length == 0) return true;
        string lower = WhitespaceRx.Replace(s.ToLowerInvariant(), " ").Trim();
        if (BareIncompleteSteerRx.IsMatch(lower)) return true;
        if (PossessiveChatterSteerRx.IsMatch(lower)) return true;
        string[] parts = lower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2)
        {
            bool allFiller = true;
            foreach (string p in parts)
            {
                string token = p.Trim('\'', '\u2019');
                if (!SteerFillerTokenRx.IsMatch(token)) { allFiller = false; break; }
            }
            if (allFiller) return true;
        }
        return false;
    }

    internal static bool ShouldSteerActiveAgent(string raw, bool addressed, bool direct)
    {
        string t = (raw ?? "").Trim();
        if (t.Length < 2) return false;
        // Bare incomplete verbs ("open", "close", "scroll") and short filler fragments must never
        // pivot or replace an active agent goal, even if addressed or typed.
        if (IsBareIncompleteOrFillerSteer(t)) return false;
        if (direct) return true;
        if (SherpaAsr.IsOutroGhost(t) || SherpaAsr.IsBackchannelOrFiller(t) || SherpaAsr.IsShortCliche(t))
            return false;
        if (addressed) return true;
        string lower = t.ToLowerInvariant();
        if (SteerWordRx.IsMatch(lower))
            return true;
        return SteerQuestionRx.IsMatch(lower);
    }

    static readonly Regex MidCommandFillerRx = new(@"^(?:(?:um|uh|oh|so|ok|okay|hey|and|then|now|just)[,.\s]+)+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex MidCommandStartRx = new(@"^(?:(?:can|could|would|will)\s+you\b|(?:send|tell|ask|remind|type|write|say|draft|compose|reply|email|text|message|call|search|find|google|open|launch|click|press|scroll|play|read|summarize|explain|check|show|close|kill|focus|switch)\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>True when a wake word sits inside an already-started command sentence (Benson v0.8.2 IsNamedInsideCommand).</summary>
    internal static bool IsNamedInsideCommand(string utterance, int nameStart)
    {
        if (string.IsNullOrEmpty(utterance) || nameStart <= 0 || nameStart > utterance.Length) return false;
        string before = utterance[..nameStart];
        int lastBound = before.LastIndexOfAny(['.', '!', '?']);
        if (lastBound >= 0)
        {
            // A wake word starting a fresh sentence still addresses Feather.
            string afterBound = before[(lastBound + 1)..].Trim();
            if (afterBound.Length == 0 || MidCommandFillerRx.Replace(afterBound, "").Trim().Length == 0) return false;
            before = afterBound;
        }
        string trimmed = MidCommandFillerRx.Replace(before.TrimStart(), "").Trim();
        return trimmed.Length > 0 && MidCommandStartRx.IsMatch(trimmed);
    }

    internal static bool LooksLikeIntentionalQuestion(string raw, string normalized)
    {
        if (string.IsNullOrWhiteSpace(normalized)) return false;
        if (SherpaAsr.IsOutroGhost(raw) || SherpaAsr.IsBackchannelOrFiller(raw)) return false;
        string baseText = normalized.Trim().TrimEnd('.', '!', '?');
        string s;
        if (baseText.IndexOf("feather", StringComparison.OrdinalIgnoreCase) >= 0 ||
            baseText.IndexOf("heather", StringComparison.OrdinalIgnoreCase) >= 0 ||
            baseText.IndexOf("father", StringComparison.OrdinalIgnoreCase) >= 0 ||
            baseText.IndexOf("further", StringComparison.OrdinalIgnoreCase) >= 0 ||
            baseText.IndexOf("finder", StringComparison.OrdinalIgnoreCase) >= 0 ||
            baseText.IndexOf("jarvis", StringComparison.OrdinalIgnoreCase) >= 0 ||
            baseText.IndexOf("lightning", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            s = QuestionWakeStripRx.Replace(baseText, m => IsNamedInsideCommand(baseText, m.Index) ? m.Value : " ").Trim();
            s = WhitespaceRx.Replace(s, " ");
        }
        else
        {
            bool needsCollapse = false;
            for (int i = 0; i < baseText.Length; i++)
            {
                char c = baseText[i];
                if (c == ' ')
                {
                    if (i + 1 < baseText.Length && baseText[i + 1] == ' ') { needsCollapse = true; break; }
                }
                else if (char.IsWhiteSpace(c)) { needsCollapse = true; break; }
            }
            s = needsCollapse ? WhitespaceRx.Replace(baseText, " ").Trim() : baseText;
        }
        int wordCount = 0;
        bool inWord = false;
        for (int i = 0; i < s.Length; i++)
        {
            bool ws = char.IsWhiteSpace(s[i]);
            if (!ws && !inWord) { wordCount++; inWord = true; }
            else if (ws) inWord = false;
        }
        if (wordCount == 0) return false;
        if (QuestionGreetingRx.IsMatch(s))
            return true;
        // Ignore short stray fragments and casual room chatter ("it's the", "can I eat?", "thank you", "wow").
        if (wordCount <= 2 && !raw.TrimEnd().EndsWith('?'))
            return false;
        if (raw.TrimEnd().EndsWith('?'))
            return wordCount >= 2 &&
                   QuestionQMarkRx.IsMatch(s);
        return QuestionWordRx.IsMatch(normalized);
    }

    internal static bool LooksLikeActionTaskForTests(string raw) => LooksLikeActionTask(raw);

    static bool LooksLikeActionTask(string raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return false;
        // Leading action verbs cannot be negated or turned into questions by the lead-in strippers.
        if (ActionVerbStartRx.IsMatch(s)) return true;
        // Strip repeated conversational lead-ins, speed phrases, and confirmation prefixes.
        for (int i = 0; i < 4; i++)
        {
            string next = ActionLeadStrip1Rx.Replace(s, "");
            next = ActionLeadStrip2Rx.Replace(next, "");
            next = ActionLeadStrip3Rx.Replace(next, "");
            if (next == s) break;
            s = next;
        }
        // Strip 1 short misheard/filler prefix before a comma (e.g. "Termal, Ultrafast, Open Helium.").
        int commaIdx = s.IndexOf(',');
        if (commaIdx is > 0 and <= 24)
        {
            string afterComma = s[(commaIdx + 1)..].TrimStart();
            if (afterComma.Length >= 4 && LooksLikeActionTaskCore(afterComma)) return true;
        }
        return LooksLikeActionTaskCore(s);
    }

    static bool LooksLikeActionTaskCore(string s)
    {
        if (ActionNegatedRx.IsMatch(s) &&
            !ActionNegatedTailRx.IsMatch(s))
            return false;
        if (ActionQuestionLeadRx.IsMatch(s)) return false;
        // Catch conversational mid-sentence requests ("Okay, oh, can you open YouTube?", "Can you skip halfway in the video?", "Can you look for ...").
        if (ActionMidRequestRx.IsMatch(s) ||
            ActionPlayUntilRx.IsMatch(s) ||
            ActionWinRx.IsMatch(s))
            return true;
        if (s.EndsWith('?') && !ActionQuestionVerbRx.IsMatch(s)) return false;
        if (ActionVerbStartRx.IsMatch(s))
            return true;
        return ActionLooseRx.IsMatch(s) ||
               ActionCompoundRx.IsMatch(s);
    }

    internal static bool IsLikelyMediaWindow(string title) =>
        !string.IsNullOrWhiteSpace(title) && MediaWindowRx.IsMatch(title);

    static readonly Regex ConditionalStopClauseRx = new(
        @"\b(?:when|once|after|until|before|if|as\s+soon\s+as|at\s+(?:score|\d)|reach(?:ing|es)?|hit(?:ting|s)?|get(?:ting|s)?\s+to)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static int NormalizeLowerCollapsed(string raw, Span<char> dst)
    {
        if (string.IsNullOrEmpty(raw)) return 0;
        int start = 0, end = raw.Length;
        while (start < end && char.IsWhiteSpace(raw[start])) start++;
        while (end > start && (char.IsWhiteSpace(raw[end - 1]) || raw[end - 1] is '.' or '!' or '?' or ',')) end--;
        int n = 0;
        bool pendingSpace = false;
        for (int i = start; i < end; i++)
        {
            char c = raw[i];
            if (char.IsWhiteSpace(c))
            {
                if (n > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                if (n >= dst.Length) return -1;
                dst[n++] = ' ';
                pendingSpace = false;
            }
            if (n >= dst.Length) return -1;
            dst[n++] = char.ToLowerInvariant(c);
        }
        return n;
    }

    static bool HasIfToken(ReadOnlySpan<char> t)
    {
        int i = t.IndexOf("if".AsSpan(), StringComparison.Ordinal);
        while (i >= 0)
        {
            bool left = i == 0 || !char.IsLetterOrDigit(t[i - 1]);
            int end = i + 2;
            bool right = end >= t.Length || !char.IsLetterOrDigit(t[end]);
            if (left && right) return true;
            if (end >= t.Length) break;
            int next = t[(i + 1)..].IndexOf("if".AsSpan(), StringComparison.Ordinal);
            if (next < 0) break;
            i += 1 + next;
        }
        return false;
    }

    static bool HasConditionalStopSpan(ReadOnlySpan<char> t) =>
        t.IndexOf("when".AsSpan(), StringComparison.Ordinal) >= 0 ||
        t.IndexOf("once".AsSpan(), StringComparison.Ordinal) >= 0 ||
        t.IndexOf("after".AsSpan(), StringComparison.Ordinal) >= 0 ||
        t.IndexOf("until".AsSpan(), StringComparison.Ordinal) >= 0 ||
        t.IndexOf("before".AsSpan(), StringComparison.Ordinal) >= 0 ||
        HasIfToken(t) ||
        t.IndexOf("as soon as".AsSpan(), StringComparison.Ordinal) >= 0 ||
        t.IndexOf(" at ".AsSpan(), StringComparison.Ordinal) >= 0 ||
        t.StartsWith("at ".AsSpan(), StringComparison.Ordinal) ||
        t.IndexOf("reach".AsSpan(), StringComparison.Ordinal) >= 0 ||
        t.IndexOf("hit".AsSpan(), StringComparison.Ordinal) >= 0 ||
        t.IndexOf("get to".AsSpan(), StringComparison.Ordinal) >= 0 ||
        t.IndexOf("gets to".AsSpan(), StringComparison.Ordinal) >= 0 ||
        t.IndexOf("getting to".AsSpan(), StringComparison.Ordinal) >= 0;

    static bool IsByeSuffixSpan(ReadOnlySpan<char> s) =>
        s.SequenceEqual("bye".AsSpan()) || s.SequenceEqual("feather".AsSpan()) || s.SequenceEqual("heather".AsSpan()) ||
        s.SequenceEqual("father".AsSpan()) || s.SequenceEqual("further".AsSpan()) || s.SequenceEqual("finder".AsSpan()) ||
        s.SequenceEqual("lightning".AsSpan()) || s.SequenceEqual("saturday".AsSpan()) || s.SequenceEqual("now".AsSpan()) ||
        s.SequenceEqual("then".AsSpan());

    static bool IsByeSpan(ReadOnlySpan<char> t)
    {
        if (t.Length == 0) return false;
        switch (t[0])
        {
            case 'b':
                if (t.StartsWith("bye".AsSpan()))
                {
                    ReadOnlySpan<char> rest = t[3..];
                    if (rest.IsEmpty) return true;
                    if (rest[0] == ' ' && IsByeSuffixSpan(rest[1..])) return true;
                }
                if (t.StartsWith("by".AsSpan()))
                {
                    ReadOnlySpan<char> rest = t[2..];
                    if (rest.IsEmpty) return true;
                    if (rest[0] == ' ' && IsByeSuffixSpan(rest[1..])) return true;
                }
                return false;
            case 'g':
                if (t.StartsWith("goodbye".AsSpan()))
                {
                    ReadOnlySpan<char> rest = t[7..];
                    if (rest.IsEmpty) return true;
                    if (rest[0] == ' ' && IsByeSuffixSpan(rest[1..])) return true;
                }
                return t.SequenceEqual("go to sleep".AsSpan());
            case 'p':
                return t.SequenceEqual("pause listening".AsSpan());
            case 's':
                if (!t.StartsWith("stop ".AsSpan())) return false;
                {
                    ReadOnlySpan<char> rest = t[5..];
                    return rest.SequenceEqual("listening".AsSpan()) || rest.SequenceEqual("working".AsSpan()) ||
                           rest.SequenceEqual("completely".AsSpan()) || rest.SequenceEqual("yourself".AsSpan()) ||
                           rest.SequenceEqual("feather".AsSpan());
                }
            case 't':
                return t.SequenceEqual("turn off".AsSpan()) || t.SequenceEqual("turn off listening".AsSpan());
            default:
                return false;
        }
    }

    static bool IsStopExactSpan(ReadOnlySpan<char> t) =>
        t.SequenceEqual("stop".AsSpan()) || t.SequenceEqual("stop it".AsSpan()) || t.SequenceEqual("stop that".AsSpan()) ||
        t.SequenceEqual("stop now".AsSpan()) || t.SequenceEqual("stop please".AsSpan()) || t.SequenceEqual("stop talking".AsSpan()) ||
        t.SequenceEqual("stop playing".AsSpan()) || t.SequenceEqual("stop the task".AsSpan()) || t.SequenceEqual("stop doing that".AsSpan()) ||
        t.SequenceEqual("stop scrolling".AsSpan()) || t.SequenceEqual("stop auto scroll".AsSpan()) || t.SequenceEqual("stop autoscroll".AsSpan()) || t.SequenceEqual("stop auto-scrolling".AsSpan()) ||
        t.SequenceEqual("stop stop".AsSpan()) || t.SequenceEqual("stop everything".AsSpan()) || t.SequenceEqual("stop all".AsSpan()) || t.SequenceEqual("cancel".AsSpan()) ||
        t.SequenceEqual("cancel it".AsSpan()) || t.SequenceEqual("cancel that".AsSpan()) || t.SequenceEqual("abort".AsSpan()) ||
        t.SequenceEqual("never mind".AsSpan()) || t.SequenceEqual("nevermind".AsSpan()) || t.SequenceEqual("never mind that".AsSpan()) ||
        t.SequenceEqual("nevermind that".AsSpan()) || t.SequenceEqual("forget it".AsSpan()) || t.SequenceEqual("forget that".AsSpan()) ||
        t.SequenceEqual("scratch that".AsSpan()) || t.SequenceEqual("shut up".AsSpan()) ||
        t.SequenceEqual("be quiet".AsSpan()) || t.SequenceEqual("quiet".AsSpan()) || t.SequenceEqual("wait".AsSpan()) ||
        t.SequenceEqual("hold on".AsSpan()) || t.SequenceEqual("wait wait".AsSpan());

    static readonly Regex StopClauseSplitRx = new(@"[.,!?;:]+", RegexOptions.Compiled);
    static readonly Regex EmergencyStopNegationRx = new(@"\b(?:don'?t|dont|do\s+not|never)\b|\bnot\s+(?:stop|cancel|abort|freeze|quit|hold\s+on)\b|\bstop\s+(?:me\s+)?from\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex EmergencyStopMediaRx = new(@"\b(?:music|song|songs|video|videos|spotify|youtube|netflix|track|tracks|audio|playback|movie|movies|episode|episodes|playing)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex EmergencyStopStartRx = new(@"^(?:stop|cancel|abort|freeze|hold\s+on|quit\s+(?:doing\s+(?:that|it|this)|it|that|this))\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex EmergencyStopObjectRx = new(
        @"^(?:stop(?:\s+(?:stop|it|that|this|now|please|everything|all|talking|playing|clicking|calling|scrolling|typing|moving|doing\s+(?:that|it|this)|the\s+task))*|cancel(?:\s+(?:it|that))?|abort|freeze|hold\s+on|quit\s+(?:doing\s+(?:that|it|this)|it|that|this))$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// True for hard spoken stop/cancel/abort commands, including repeated and multi-clause shouts
    /// ("Stop calling. Stop.", "Stop, stop, stop.", "Wait, stop.", "Hey stop that.").
    /// Negated and conditional forms ("don't stop", "never stop", "stop when you reach 1000",
    /// "stop after opening chrome", "stop at 2000") are never matched. Media-targeted stops
    /// ("stop the music", "stop spotify", "stop the video") do not match unless the agent loop is running.
    /// </summary>
    internal static bool IsEmergencyStopUtterance(string raw, bool agentRunning)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = WhitespaceRx.Replace(raw.Trim().TrimEnd('.', '!', '?', ',', ' '), " ").ToLowerInvariant();
        if (s.Length == 0) return false;
        if (EmergencyStopNegationRx.IsMatch(s) || StartsWithNegationRx.IsMatch(s)) return false;
        if (ConditionalStopClauseRx.IsMatch(s)) return false;
        if (IsByeText(raw)) return false;
        if (!agentRunning && EmergencyStopMediaRx.IsMatch(s)) return false;
        bool sawStop = false;
        foreach (string part in StopClauseSplitRx.Split(s))
        {
            string clause = part.Trim();
            if (clause.Length == 0) continue;
            clause = TrimStopPoliteness(clause);
            if (clause.Length == 0) continue;
            // Correction/filler lead-ins before a real stop ("wait stop", "no, stop", "actually stop").
            for (int guard = 0; guard < 4; guard++)
            {
                if (clause.StartsWith("wait ", StringComparison.Ordinal)) clause = clause[5..].Trim();
                else if (clause.StartsWith("actually ", StringComparison.Ordinal)) clause = clause[9..].Trim();
                else if (clause.StartsWith("instead ", StringComparison.Ordinal)) clause = clause[8..].Trim();
                else if (clause.StartsWith("nope ", StringComparison.Ordinal)) clause = clause[5..].Trim();
                else if (clause.StartsWith("nah ", StringComparison.Ordinal)) clause = clause[4..].Trim();
                else if (clause.StartsWith("no ", StringComparison.Ordinal)) clause = clause[3..].Trim();
                else break;
                clause = TrimStopPoliteness(clause);
                if (clause.Length == 0) break;
            }
            if (clause.Length == 0) continue;
            if (clause is "wait" or "hey" or "hello" or "hi" or "feather" or "lightning" or "jarvis" or "now" or "ok" or "okay" or "alright" or "no" or "nope" or "nah" or "actually" or "instead")
                continue;
            bool hard = agentRunning
                ? EmergencyStopStartRx.IsMatch(clause)
                : (EmergencyStopObjectRx.IsMatch(clause) || IsStopExactSpan(clause.AsSpan()));
            if (hard) { sawStop = true; continue; }
            return false;
        }
        return sawStop;
    }

    static readonly string[] StopTrailingFillers = { " please", " pls", " thanks", " thank you", " right now", " for me", " now", " already" };
    static readonly string[] StopLeadingFillers = { "uh ", "uhh ", "um ", "umm ", "er ", "erm ", "ah ", "oh ", "hmm ", "huh ", "mm ", "ok ", "okay ", "alright ", "please ", "hey ", "hello ", "hi ", "feather ", "lightning ", "jarvis " };

    static string TrimStopPoliteness(string t)
    {
        if (string.IsNullOrEmpty(t)) return "";
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 0; i < StopTrailingFillers.Length; i++)
            {
                string suf = StopTrailingFillers[i];
                if (t.Length > suf.Length && t.EndsWith(suf, StringComparison.Ordinal))
                {
                    t = t[..^suf.Length].Trim();
                    changed = true;
                }
            }
        }
        bool lead = true;
        while (lead)
        {
            lead = false;
            for (int i = 0; i < StopLeadingFillers.Length; i++)
            {
                string pre = StopLeadingFillers[i];
                if (t.Length > pre.Length && t.StartsWith(pre, StringComparison.Ordinal))
                {
                    t = t[pre.Length..].Trim();
                    lead = true;
                }
            }
        }
        return t;
    }

    internal static bool IsByeText(string raw)
    {
        Span<char> buf = stackalloc char[128];
        int n = NormalizeLowerCollapsed(raw, buf);
        if (n == 0) return false;
        if (n < 0)
        {
            string t = WhitespaceRx.Replace((raw ?? "").Trim().TrimEnd('.', '!', '?', ',', ' '), " ").ToLowerInvariant();
            if (t.Length == 0 || ConditionalStopClauseRx.IsMatch(t)) return false;
            if (ByeRx.IsMatch(t)) return true;
            string cleaned = TrimStopPoliteness(t);
            return cleaned.Length > 0 && !ConditionalStopClauseRx.IsMatch(cleaned) && ByeRx.IsMatch(cleaned);
        }
        ReadOnlySpan<char> span = buf[..n];
        if (HasConditionalStopSpan(span)) return false;
        if (IsByeSpan(span)) return true;
        string s = span.ToString();
        string trimmed = TrimStopPoliteness(s);
        if (trimmed == s || trimmed.Length == 0) return false;
        if (ConditionalStopClauseRx.IsMatch(trimmed)) return false;
        return IsByeSpan(trimmed.AsSpan());
    }

    static readonly Regex MediaTaskRx = new(@"\b(?:play|playing|song|track|music|video|youtube|spotify|watch|listen)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsContextualTaskStop(string raw)
    {
        string t = WhitespaceRx.Replace((raw ?? "").Trim().TrimEnd('.', '!', '?', ',', ' '), " ").ToLowerInvariant();
        return t is "stop" or "stop it" or "stop that" or "stop playing" or "stop the task" or "stop doing that" or "cancel it" or "cancel that";
    }

    internal static bool IsStopText(string raw)
    {
        Span<char> buf = stackalloc char[128];
        int n = NormalizeLowerCollapsed(raw, buf);
        if (n == 0) return false;
        if (n < 0)
        {
            string t = WhitespaceRx.Replace((raw ?? "").Trim().TrimEnd('.', '!', '?', ',', ' '), " ").ToLowerInvariant();
            if (t.Length == 0 || ConditionalStopClauseRx.IsMatch(t) || ByeRx.IsMatch(t)) return false;
            if (IsStopExactSpan(t.AsSpan())) return true;
            string cleaned = TrimStopPoliteness(t);
            return cleaned.Length > 0 && !ConditionalStopClauseRx.IsMatch(cleaned) && !IsByeSpan(cleaned.AsSpan()) && IsStopExactSpan(cleaned.AsSpan());
        }
        ReadOnlySpan<char> span = buf[..n];
        if (HasConditionalStopSpan(span) || IsByeSpan(span)) return false;
        if (IsStopExactSpan(span)) return true;
        string s = span.ToString();
        string trimmed = TrimStopPoliteness(s);
        if (trimmed == s || trimmed.Length == 0) return false;
        if (ConditionalStopClauseRx.IsMatch(trimmed) || IsByeSpan(trimmed.AsSpan())) return false;
        return IsStopExactSpan(trimmed.AsSpan());
    }

    static bool HasWord(string text, string word) => Regex.IsMatch(text, @"\b" + Regex.Escape(word) + @"\b");
    static string Clip(string s) => Clip(s, 28);
    static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length > max ? s.Substring(0, Math.Max(0, max - 1)) + "…" : s;

    static string FormatCursorTag(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "Feather";
        int colon = key.IndexOf(':');
        if (colon < 0) return "Feather";
        string verb = key[..colon];
        string rest = key[(colon + 1)..];
        int pipe = rest.IndexOf('|');
        if (pipe > 0) rest = rest[..pipe];
        return verb switch
        {
            "open" or "url" => "Opening " + rest,
            "open-type" => "Typing in " + rest,
            "click" => "Clicking " + rest,
            "type" => "Typing",
            "agent" => "Thinking",
            "play" => "Playing " + rest,
            "draw" => "Drawing",
            "scroll" => "Scrolling",
            "setval" => "Filling",
            _ => ""
        };
    }

    /// <summary>
    /// True when the utterance contains an explicit, non-negated request to close/quit Feather itself
    /// ("close yourself", "quit feather", "shut yourself down", "turn yourself off", "kill yourself"),
    /// even when preceded by ASR fluff or polite wrappers. Never matches negated forms or other targets.
    /// </summary>
    internal static bool IsSelfQuitRequest(string raw)
    {
        string s = (raw ?? "").Trim();
        if (s.Length == 0) return false;
        if (StartsWithNegationRx.IsMatch(s) &&
            !s.StartsWith("never mind", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("nevermind", StringComparison.OrdinalIgnoreCase)) return false;
        // Cheap prefilter for the routing hot path: every self-quit clause targets Feather itself.
        if (s.IndexOf("yourself", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("your self", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("your screen", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("your scream", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("feather", StringComparison.OrdinalIgnoreCase) < 0) return false;
        foreach (string sentence in SelfQuitClauseSplitRx.Split(s))
        {
            foreach (string commaPart in sentence.Split(','))
            {
                foreach (string sub in CompoundClauseSplitRx.Split(commaPart))
                {
                    if (IsSelfQuitClauseText(sub)) return true;
                }
            }
        }
        return false;
    }

    static bool IsSelfQuitClauseText(string clause)
    {
        string c = (clause ?? "").Trim();
        if (c.Length == 0) return false;
        if (!SelfQuitClauseRx.IsMatch(c)) return false;
        if (SelfQuitNegationRx.IsMatch(c)) return false;
        return true;
    }

    static bool TryExtractPreQuitClause(string raw, out string preClause)
    {
        preClause = "";
        string s = (raw ?? "").Trim();
        if (s.Length == 0) return false;
        foreach (string sentence in SelfQuitClauseSplitRx.Split(s))
        {
            var clauses = new List<string>();
            foreach (string commaPart in sentence.Split(','))
            {
                foreach (string sub in CompoundClauseSplitRx.Split(commaPart))
                {
                    string c = sub.Trim();
                    if (c.Length > 0) clauses.Add(c);
                }
            }
            for (int i = 0; i < clauses.Count; i++)
            {
                if (!IsSelfQuitClauseText(clauses[i])) continue;
                if (i > 0)
                {
                    string joined = string.Join(" ", clauses.Take(i));
                    preClause = StripPreQuitLead(joined);
                }
                return true;
            }
        }
        return false;
    }

    static string StripPreQuitLead(string clause)
    {
        string s = (clause ?? "").Trim();
        for (int i = 0; i < 4; i++)
        {
            string next = PreQuitLeadRx.Replace(s, "").Trim();
            if (next == s) break;
            s = next;
        }
        return s.Trim().TrimEnd('.', '!', '?', ',', ';', ':').Trim();
    }

    bool TryHandleSelfQuit(string raw, bool direct, float conf)
    {
        string s = (raw ?? "").Trim();
        if (s.Length == 0) return false;
        bool quitRequest = IsSelfQuitRequest(s) || QuitCommandRx.IsMatch(s.TrimEnd('.', '!', '?', ','));
        if (!quitRequest) return false;
        if (TryExtractPreQuitClause(s, out string preClause) && preClause.Length > 0)
            TryExecuteSafePreQuitClause(preClause);
        MarkLocalAction();
        QuitRequested?.Invoke();
        return true;
    }

    // Only simple open/focus/switch clauses are allowed to run before a compound self-quit; never AgentLoop.
    static bool TryExecuteSafePreQuitClause(string clause)
    {
        string s = StripPreQuitLead(clause);
        if (s.Length == 0) return false;
        var mOpen = OpenRx.Match(s);
        if (mOpen.Success)
        {
            string rawArg = mOpen.Groups[1].Value.Trim();
            if (CompoundTargetRx.IsMatch(rawArg) || rawArg.Contains(',') || RawCloseCompoundPunctRx.IsMatch(s) || RawOpenPunctRx.IsMatch(s)) return false;
            string arg = CleanAppArg(rawArg);
            if (arg.Length < 2 || ArticlePronounRx.IsMatch(arg) || IsDeicticOrNonAppTarget(arg)) return false;
            string resolved = ResolveApp(arg) ?? FuzzyCommands.ResolveApp(arg, Apps);
            if (resolved != null)
            {
                string label = resolved.Split('|')[0];
                string target = resolved.Split('|')[1];
                bool ok = Actions.FocusWindowByName(label) || Actions.OpenTarget(target);
                Program.Log($"pre-quit open '{arg}' -> '{label}' ok={ok}");
                return ok;
            }
            if (Actions.OpenTargetOverride != null || Actions.ForegroundWindowOverride != null)
            {
                bool ok = Actions.OpenAppDynamic(arg, out string matched);
                Program.Log($"pre-quit open-dyn '{arg}' -> '{matched}' ok={ok}");
                return ok;
            }
            if (Actions.FocusWindowByName(arg))
            {
                Program.Log($"pre-quit focus '{arg}' ok=True");
                return true;
            }
            if (Actions.TryOpenInstalledApp(arg, out string startMatched))
            {
                Program.Log($"pre-quit startapp '{arg}' -> '{startMatched}' ok=True");
                return true;
            }
            string dynMatched = arg;
            bool dynOk = Actions.OpenAppDynamic(arg, out dynMatched);
            Program.Log($"pre-quit open-dyn '{arg}' -> '{dynMatched}' ok={dynOk}");
            return dynOk;
        }
        var mSwitch = SwitchAppRx.Match(s);
        if (mSwitch.Success)
        {
            string arg = CleanAppArg(mSwitch.Groups[1].Value.Trim());
            if (arg.Length < 2 || IsDeicticOrNonAppTarget(arg)) return false;
            bool ok = Actions.FocusWindowByName(arg);
            Program.Log($"pre-quit switch '{arg}' ok={ok}");
            return ok;
        }
        return false;
    }

    static bool StartsWithNegationOrStop(string text)
    {
        string t = (text ?? "").Trim();
        if (t.Length == 0) return true;
        return StartsWithNegationRx.IsMatch(t) || NegatedCommandRx.IsMatch(t) || NegatedStatefulRx.IsMatch(t) ||
               PoliteDeclineRx.IsMatch(t) || IsStopText(t) || IsByeText(t);
    }

    static string NormalizePendingVerb(string text)
    {
        string s = (text ?? "").Trim().ToLowerInvariant();
        if (s.StartsWith("close", StringComparison.Ordinal)) return "close";
        if (s.StartsWith("focus", StringComparison.Ordinal) || s.StartsWith("switch", StringComparison.Ordinal) || s.StartsWith("go to", StringComparison.Ordinal))
            return "focus";
        return "open";
    }

    static bool IsCleanPendingNoun(string candidate)
    {
        string s = (candidate ?? "").Trim();
        if (s.Length < 2 || s.Length > 40) return false;
        if (!PendingCleanNounRx.IsMatch(s)) return false;
        string[] words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || words.Length > 3) return false;
        foreach (string w in words)
        {
            if (PendingNounReject.Contains(w)) return false;
            if (w is "don't" or "dont" or "do" or "not") return false;
        }
        if (Regex.IsMatch(s, @"^(?:what|why|how|who|when|where|which|is|are|do|does|did|can|could|would|will|should)\b", RegexOptions.IgnoreCase)) return false;
        return true;
    }

    static bool TryExtractCloseAllTabsTarget(string raw, out string target)
    {
        target = "";
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return false;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '\'' || c == '-' ? c : ' ');
        string[] words = WhitespaceRx.Replace(sb.ToString(), " ").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 3) return false;
        int closeIdx = Array.IndexOf(words, "close");
        if (closeIdx < 0) closeIdx = Array.IndexOf(words, "closing");
        if (closeIdx < 0) return false;
        string found = "";
        for (int i = 0; i < words.Length; i++)
        {
            if (words[i] is not ("tab" or "tabs")) continue;
            int q = -1;
            for (int j = i - 1; j > closeIdx; j--)
            {
                if (words[j] is "every" or "all") { q = j; break; }
                if (words[j] is "close" or "closing") break;
            }
            if (q < 0) continue;
            var parts = new List<string>();
            for (int k = q + 1; k < i; k++)
            {
                string w = words[k];
                if (w is "the" or "my" or "your" or "of" or "those" or "these") continue;
                parts.Add(w);
            }
            if (parts.Count == 0) continue;
            string cand = string.Join(" ", parts).Trim();
            if (cand.Length < 2 || cand.Length > 32) continue;
            if (cand is "tab" or "tabs" or "every" or "all" or "other" or "others" or "current" or "active" or "this" or "that" or "these" or "those" or "open" or "new") continue;
            if (parts.Any(p => p is "every" or "all" or "tab" or "tabs" or "and" or "then" or "close")) continue;
            found = cand;
        }
        if (found.Length == 0) return false;
        target = found;
        return true;
    }

    internal static bool IsDeicticOrNonAppTarget(string target)
    {
        string s = (target ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return true;
        return DeicticExactRx.IsMatch(s)
            || DeicticOneRx.IsMatch(s)
            || DeicticWindowRx.IsMatch(s);
    }

    static string CleanAppArg(string s)
    {
        s = CleanAppArgRx.Replace(s ?? "", " ");
        s = WhitespaceRx.Replace(s, " ").Trim().TrimEnd('.', '!', '?', ',', ';', ':').Trim();
        var conjunction = ConjunctionAndRx.Match(s);
        return conjunction.Success ? s.Substring(0, conjunction.Index).Trim() : s;
    }

    static string CleanClickTarget(string s)
    {
        s = (s ?? "").Trim();
        s = CleanClickPrefixRx.Replace(s, "");
        // Strip spatial hints like "in the bottom left", "on the taskbar", "on my desktop" so UIA label matching stays clean.
        s = CleanClickSpatialRx.Replace(s, "");
        s = CleanClickButtonRx.Replace(s, "");
        return WhitespaceRx.Replace(s, " ").Trim();
    }

    // Built-in Windows system targets only. Third-party apps, websites, videos, and games resolve dynamically
    // via StartApps, taskbar/desktop UIA, live discovery, and the steerable AgentLoop.
    static readonly (string[] aliases, string target, string label)[] Apps =
    {
        (new[] { "notepad", "note pad", "notes", "note app", "notes app", "text editor" }, "notepad.exe", "notepad"),
        (new[] { "calculator", "calc" }, "calc.exe", "calculator"),
        (new[] { "file explorer", "explorer", "files", "my files" }, "explorer.exe", "explorer"),
        (new[] { "edge", "microsoft edge" }, "msedge.exe", "edge"),
        (new[] { "settings", "windows settings", "setting" }, "ms-settings:", "settings"),
        (new[] { "terminal", "windows terminal", "powershell", "command prompt", "cmd" }, "wt.exe", "terminal"),
        (new[] { "task manager", "taskmgr" }, "taskmgr.exe", "task manager"),
        (new[] { "paint", "ms paint" }, "mspaint.exe", "paint"),
        (new[] { "photos", "photo app" }, "explorer.exe", "photos"),
        (new[] { "camera" }, "microsoft.windows.camera:", "camera"),
        (new[] { "store", "microsoft store" }, "ms-windows-store:", "store"),
    };

    static bool IsAliasWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    static bool ContainsWordAlias(string text, string alias)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(alias)) return false;
        int idx = 0;
        while ((idx = text.IndexOf(alias, idx, StringComparison.Ordinal)) >= 0)
        {
            int end = idx + alias.Length;
            bool left = idx == 0 || !IsAliasWordChar(text[idx - 1]);
            bool right = end >= text.Length || !IsAliasWordChar(text[end]);
            if (left && right) return true;
            idx = end;
        }
        return false;
    }

    static string ResolveApp(string arg)
    {
        string a = arg.Trim();
        foreach (var (aliases, target, label) in Apps)
        {
            foreach (var al in aliases)
            {
                if (a == al || ContainsWordAlias(a, al)) return label + "|" + target;
            }
        }
        return null;
    }

    // ---------- work execution, dedupe, cancellation ----------

    bool TryMarkUtterance(string key)
    {
        lock (gate) return !suppressVoiceUntilFinal && utteranceKeys.Add(key);
    }

    void MarkLocalAction() => LocalAction?.Invoke();

    bool MarkCorrection(string prefixedSegment)
    {
        lock (gate)
        {
            if (correctionActive && prefixedSegment.StartsWith(correctionAnchor, StringComparison.Ordinal)) return false;
            correctionActive = true;
            correctionAnchor = prefixedSegment;
            return true;
        }
    }

    // open-skydive instant.rs: 15 s repeat window for scroll/zoom commands ("again", "a little more").
    string lastInstantKey = "", lastInstantLabel = "";
    Action<CancellationToken> lastInstantAction;
    int lastInstantScrollDelta;
    long lastInstantTick;

    internal static bool TryParseScrollCommand(string text, out bool up, out int baseTicks, out int ticks)
    {
        up = false;
        baseTicks = 3;
        ticks = 3;
        string trimmed = StripTrailingFiller((text ?? "").Trim().TrimEnd('.', '!', '?', ',', ' '));
        if (trimmed.Length == 0) return false;
        char c0 = char.ToLowerInvariant(trimmed[0]);
        if (c0 == 's') { if (!trimmed.StartsWith("scroll", StringComparison.OrdinalIgnoreCase)) return false; }
        else if (c0 == 'n') { if (!trimmed.StartsWith("now", StringComparison.OrdinalIgnoreCase)) return false; }
        else if (c0 == 'j') { if (!trimmed.StartsWith("just", StringComparison.OrdinalIgnoreCase)) return false; }
        else return false;
        string s = trimmed.ToLowerInvariant();
        var m = ScrollCommandRx.Match(s);
        if (!m.Success) return false;
        up = m.Groups[1].Value == "up";
        baseTicks = ScrollBitRx.IsMatch(s) ? 2 : 3;
        if (ScrollLotRx.IsMatch(s)) baseTicks = Math.Min(6, baseTicks * 2);
        int moreCount = MoreWordRx.Matches(m.Value).Count;
        ticks = Math.Min(12, baseTicks + (moreCount > 0 ? moreCount * 2 - 1 : 0));
        return true;
    }

    internal static bool TryParseRepeatCommand(string text, out int multiplier, out bool half)
    {
        multiplier = 1;
        half = false;
        string trimmed = (text ?? "").Trim().TrimEnd('.', '!', '?', ',', ' ');
        if (trimmed.Length == 0) return false;
        char c0 = char.ToLowerInvariant(trimmed[0]);
        if (c0 != 'a' && c0 != 'b' && c0 != 'e' && c0 != 'w' && c0 != 'm' && c0 != 'o' && c0 != 's' && c0 != 'k' && c0 != 'f' && c0 != 'd' && c0 != 'l') return false;
        string s = trimmed.ToLowerInvariant();
        if (RepeatLittleMoreRx.IsMatch(s)) { half = true; return true; }
        if (RepeatEvenMoreRx.IsMatch(s)) { multiplier = 2; return true; }
        if (RepeatMoreRx.IsMatch(s))
        {
            multiplier = Math.Clamp(MoreWordRx.Matches(s).Count, 1, 4);
            return true;
        }
        return RepeatAgainRx.IsMatch(s);
    }

    void RememberInstant(string key, string label, Action<CancellationToken> action, int scrollDelta = 0)
    {
        lock (gate)
        {
            lastInstantKey = key;
            lastInstantLabel = label;
            lastInstantAction = action;
            lastInstantScrollDelta = scrollDelta;
            lastInstantTick = Environment.TickCount64;
        }
    }

    static string CleanMidSelfCorrection(string raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length < 10) return raw;
        if (raw.IndexOf("wait", StringComparison.OrdinalIgnoreCase) < 0 &&
            raw.IndexOf("actually", StringComparison.OrdinalIgnoreCase) < 0 &&
            raw.IndexOf("sorry", StringComparison.OrdinalIgnoreCase) < 0 &&
            raw.IndexOf("i mean", StringComparison.OrdinalIgnoreCase) < 0 &&
            raw.IndexOf("i meant", StringComparison.OrdinalIgnoreCase) < 0) return raw;
        var m = MidSelfCorrectionRx.Match(raw.Trim());
        if (!m.Success) return raw;
        string tail = m.Groups["tail"].Value.Trim();
        return tail.Length >= 3 ? tail : raw;
    }

    static void RememberFireContext(string key)
    {
        if (string.IsNullOrEmpty(key)) return;
        int colon = key.IndexOf(':');
        if (colon <= 0) return;
        string verb = key[..colon];
        string rest = key[(colon + 1)..];
        if (rest.Length == 0) return;
        switch (verb)
        {
            case "open":
            {
                int pipe = rest.IndexOf('|');
                string label = pipe > 0 ? rest[..pipe] : rest;
                ConversationContext.Remember("app", label);
                ConversationContext.Remember("task", "open " + label);
                break;
            }
            case "open-dyn":
                ConversationContext.Remember("app", rest);
                ConversationContext.Remember("task", "open " + rest);
                break;
            case "open-type":
            {
                int pipe = rest.IndexOf('|');
                int payloadColon = rest.IndexOf(':');
                int end = pipe > 0 ? pipe : payloadColon > 0 ? payloadColon : rest.Length;
                string label = rest[..end];
                if (label.Length > 0)
                {
                    ConversationContext.Remember("app", label);
                    ConversationContext.Remember("task", "type in " + label);
                }
                break;
            }
            case "url":
            {
                string safeUrl = WorldState.SanitizeUrl(rest);
                ConversationContext.Remember("site", safeUrl);
                ConversationContext.Remember("task", "open " + safeUrl);
                break;
            }
            case "open-search":
            case "search":
                ConversationContext.Remember("search", rest);
                ConversationContext.Remember("task", "search " + rest);
                break;
            case "agent":
                ConversationContext.Remember("task", rest);
                break;
            case "media":
                ConversationContext.Remember("media", rest switch
                {
                    "playpause" => "play/pause",
                    "next" => "next track",
                    "prev" => "previous track",
                    "seek" => "seek",
                    "pause" => "pause",
                    _ => rest
                });
                break;
            case "focus":
                ConversationContext.Remember("app", rest);
                ConversationContext.Remember("task", "switch to " + rest);
                break;
            case "click":
                ConversationContext.Remember("task", "click " + rest);
                break;
            case "type":
                ConversationContext.Remember("task", "type text");
                break;
            case "say":
                ConversationContext.Remember("task", "say text");
                break;
            case "closetab":
            case "closetabs":
                ConversationContext.Remember("task", verb + " " + rest);
                break;
            case "close":
            case "kill":
                ConversationContext.Remember("task", verb + " " + rest);
                break;
        }
    }

    static bool LooksLikeFailureOutcome(string outcome)
    {
        if (string.IsNullOrWhiteSpace(outcome)) return true;
        return outcome.IndexOf("couldn't", StringComparison.OrdinalIgnoreCase) >= 0 ||
               outcome.IndexOf("could not", StringComparison.OrdinalIgnoreCase) >= 0 ||
               outcome.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0 ||
               outcome.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0 ||
               outcome.IndexOf("wasn't able", StringComparison.OrdinalIgnoreCase) >= 0 ||
               outcome.IndexOf("was not able", StringComparison.OrdinalIgnoreCase) >= 0 ||
               outcome.IndexOf("unable", StringComparison.OrdinalIgnoreCase) >= 0 ||
               outcome.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    static bool TryGetMediaDesiredState(string t, out string desired)
    {
        desired = "";
        if (string.IsNullOrEmpty(t)) return false;
        string s = StripTrailingFiller(t.Trim().TrimEnd('.', '!', '?', ',').Trim());
        if (s.Length == 0) return false;
        if (s.IndexOf("pause", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("play", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("resume", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("continue", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("turn", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("throw", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("put", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("set", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("bring", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("get", StringComparison.OrdinalIgnoreCase) < 0 &&
            s.IndexOf("freeze", StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (MediaIndirectPauseRx.IsMatch(s)) { desired = "pause"; return true; }
        if (MediaIndirectResumeRx.IsMatch(s)) { desired = "play"; return true; }
        if (!MediaPlayPauseRx.IsMatch(s)) return false;
        if (s.StartsWith("unpause", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("resume", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("play", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("continue", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("turn", StringComparison.OrdinalIgnoreCase))
        {
            desired = s.EndsWith("off", StringComparison.OrdinalIgnoreCase) ? "pause" : "play";
            return true;
        }
        desired = "pause";
        return true;
    }

    void FireMediaExact(string desired, string label, bool direct)
    {
        if (Actions.ForegroundWindowOverride != null)
        {
            FireQuick("media:playpause", label, _ => Actions.MediaPlayPause(), direct);
            return;
        }
        Fire("media:" + desired, async ct =>
        {
            var (ok, msg) = await MediaBridge.TryCommandAsync(desired, null, ct).ConfigureAwait(false);
            if (ok)
            {
                WorldState.RecordTransition(msg);
                WorldState.RecordMediaState(msg);
                ConversationContext.Remember("media", msg);
                AnnotationBoard.I?.ShowResponse(msg);
                AgentLoop.RecordTurn(label, msg);
                return;
            }
            Actions.MediaPlayPause();
            ConversationContext.Remember("media", label);
            AgentLoop.RecordTurn(label, "Done: " + label);
        }, direct);
    }

    static string NewestRecentKind(int maxAgeMs)
    {
        string summary = ConversationContext.RecentSummary(maxAgeMs, 1);
        if (summary.Length == 0) return "";
        int colon = summary.IndexOf(':');
        return colon > 0 ? summary[..colon] : "";
    }

    bool TryHandleGroundedFollowUp(string raw, string t, bool direct)
    {
        if (string.IsNullOrEmpty(t)) return false;
        if (RetryFollowUpRx.IsMatch(t))
        {
            string goal = null;
            string newestKind = NewestRecentKind(120_000);
            if (newestKind == "fail") ConversationContext.TryGetRecent("fail", out goal, 120_000);
            else if (newestKind == "task") ConversationContext.TryGetRecent("task", out goal, 90_000);
            if (string.IsNullOrWhiteSpace(goal)) return false;
            MarkLocalAction();
            Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            return true;
        }
        if (ContinueFollowUpRx.IsMatch(t))
        {
            if (NewestRecentKind(90_000) == "task" && ConversationContext.TryGetRecent("task", out string task, 90_000))
            {
                MarkLocalAction();
                Fire("agent:" + task, ct => DoAgentTask(task, ct), direct);
                return true;
            }
            return false;
        }
        if (OtherChoiceFollowUpRx.IsMatch(t))
        {
            string ctx = ConversationContext.RecentSummary(90_000, 3);
            string goal = ctx.Length > 0 ? t + " (instead of recent: " + ctx + ")" : t;
            MarkLocalAction();
            Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            return true;
        }
        return false;
    }

    void FireQuick(string key, string label, Action<CancellationToken> action, bool direct)
    {
        FireSync(key, ct => DoQuick(label, action, ct), direct);
    }

    void FireSync(string key, Action<CancellationToken> action, bool direct)
    {
        Fire(key, ct =>
        {
            action(ct);
            return Task.CompletedTask;
        }, direct);
    }

    void Fire(string key, Func<CancellationToken, Task> act, bool direct)
    {
        if (!TryMarkUtterance(key, direct)) return;
        RememberFireContext(key);
        MarkLocalAction();
        StopSpeaking();
        Interlocked.Increment(ref activeWork);
        CurrentTask = key;
        if (Actions.ForegroundWindowOverride == null && Actions.ClickAtOverride == null)
            FeatherCursor.Pulse(FormatCursorTag(key), 950, SpeedMode);

        lock (gate)
        {
            CancellationToken ct = cts.Token;
            Task task;
            try
            {
                task = Task.Run(() => RunWork(key, act, ct));
            }
            catch
            {
                Interlocked.Decrement(ref activeWork);
                throw;
            }
            workTasks.Add(task);
            _ = task.ContinueWith(t =>
            {
                lock (gate) workTasks.Remove(t);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    bool TryMarkUtterance(string key, bool direct)
    {
        lock (gate)
        {
            if (direct) return true;
            return !suppressVoiceUntilFinal && utteranceKeys.Add(key);
        }
    }

    async Task RunWork(string taskKey, Func<CancellationToken, Task> act, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            Overlay.I?.Flash();
            await act(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Program.Log("work canceled: " + taskKey);
        }
        catch (Exception ex)
        {
            Program.Log("work error (" + taskKey + "): " + ex);
            if (!ct.IsCancellationRequested) Overlay.I?.Log("error: " + ex.Message, 0, false);
        }
        finally
        {
            Interlocked.Decrement(ref activeWork);
        }
    }

    internal async Task WhenIdleForTests()
    {
        for (;;)
        {
            Task[] snapshot;
            lock (gate) snapshot = workTasks.ToArray();
            if (snapshot.Length == 0) return;
            await Task.WhenAll(snapshot).ConfigureAwait(false);
        }
    }

    // ---------- zero-LLM instant visual / background commands (Round 18) ----------

    static bool lastAutoScrollUp;
    static volatile bool autoScrollActive;
    static long autoScrollGeneration;

    internal static bool TryParseVisualCommand(string raw, out InstantVisualCommand cmd) => TryParseInstantVisualCommand(raw, out cmd);

    static bool ContainsFieldKeyword(ReadOnlySpan<char> s) =>
        s.IndexOf("field", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("box", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("input", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("search", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("bar", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("textarea", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("edit", StringComparison.OrdinalIgnoreCase) >= 0;

    static bool ContainsDrawingKeyword(ReadOnlySpan<char> s) =>
        s.IndexOf("draw", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("mark", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("annotation", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("shape", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("diagram", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("overlay", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("circle", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("box", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("arrow", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("highlight", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("underline", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("callout", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("board", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("canvas", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("screen", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("everything", StringComparison.OrdinalIgnoreCase) >= 0;

    static bool ContainsShapeKeyword(ReadOnlySpan<char> s) =>
        s.IndexOf("circle", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("ellipse", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("box", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("rectangle", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("rect", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("square", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("underline", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("highlight", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("marker", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("arrow", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("point", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("check", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("cross", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("line", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("badge", StringComparison.OrdinalIgnoreCase) >= 0 ||
        s.IndexOf("step", StringComparison.OrdinalIgnoreCase) >= 0;

    static readonly Regex VisualLeadInRx = new(
        @"^(?:(?:ok|okay|alright|hey|yeah|yep|well|so)[,.\s]+|(?:please|kindly)\s+)+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex PoliteEraseLeadInRx = new(
        @"^(?:can|could|would|will)\s+(?:you|u)\s+(?:please\s+)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static ReadOnlySpan<char> StripVisualLeadIn(ReadOnlySpan<char> span, out bool hadPoliteModal)
    {
        hadPoliteModal = false;
        span = span.Trim();
        for (int pass = 0; pass < 3; pass++)
        {
            string tmp = span.ToString();
            var m = VisualLeadInRx.Match(tmp);
            if (m.Success && m.Length > 0 && m.Length < span.Length)
            {
                span = span[m.Length..].TrimStart();
                continue;
            }
            var pm = PoliteEraseLeadInRx.Match(tmp);
            if (pm.Success && pm.Length > 0 && pm.Length < span.Length)
            {
                hadPoliteModal = true;
                span = span[pm.Length..].TrimStart();
                continue;
            }
            break;
        }
        return span;
    }

    static bool LooksLikeInstantVisualStarter(ReadOnlySpan<char> span)
    {
        span = StripVisualLeadIn(span, out bool hadPoliteModal);
        if (span.Length < 3) return false;
        int i = 0;
        while (i < span.Length && !char.IsWhiteSpace(span[i])) i++;
        ReadOnlySpan<char> w = span[..i];
        if (hadPoliteModal)
        {
            return (w.Equals("erase", StringComparison.OrdinalIgnoreCase) ||
                    w.Equals("remove", StringComparison.OrdinalIgnoreCase) ||
                    w.Equals("delete", StringComparison.OrdinalIgnoreCase) ||
                    w.Equals("clear", StringComparison.OrdinalIgnoreCase) ||
                    w.Equals("hide", StringComparison.OrdinalIgnoreCase) ||
                    w.Equals("dismiss", StringComparison.OrdinalIgnoreCase) ||
                    w.Equals("undo", StringComparison.OrdinalIgnoreCase) ||
                    w.Equals("take", StringComparison.OrdinalIgnoreCase)) &&
                   ContainsDrawingKeyword(span);
        }
        if (w.Length == 0) return false;
        char c0 = char.ToLowerInvariant(w[0]);
        if (c0 is not ('a' or 'b' or 'c' or 'd' or 'e' or 'f' or 'h' or 'k' or 'm' or 'p' or 'r' or 's' or 't' or 'u' or 'w'))
            return false;
        if (w.Equals("circle", StringComparison.OrdinalIgnoreCase) || w.Equals("ellipse", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("box", StringComparison.OrdinalIgnoreCase) || w.Equals("rectangle", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("rect", StringComparison.OrdinalIgnoreCase) || w.Equals("square", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("underline", StringComparison.OrdinalIgnoreCase) || w.Equals("highlight", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("highlighter", StringComparison.OrdinalIgnoreCase) || w.Equals("marker", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("arrow", StringComparison.OrdinalIgnoreCase) || w.Equals("point", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("badge", StringComparison.OrdinalIgnoreCase) || w.StartsWith("step", StringComparison.OrdinalIgnoreCase))
            return true;
        if (w.Equals("draw", StringComparison.OrdinalIgnoreCase) || w.Equals("put", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("place", StringComparison.OrdinalIgnoreCase) || w.Equals("make", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("add", StringComparison.OrdinalIgnoreCase))
            return true;
        if (w.Equals("show", StringComparison.OrdinalIgnoreCase))
            return ContainsShapeKeyword(span);
        if (w.Equals("erase", StringComparison.OrdinalIgnoreCase)) return true;
        if (w.Equals("remove", StringComparison.OrdinalIgnoreCase) || w.Equals("delete", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("clear", StringComparison.OrdinalIgnoreCase) || w.Equals("close", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("undo", StringComparison.OrdinalIgnoreCase))
            return ContainsDrawingKeyword(span);
        if (w.Equals("fill", StringComparison.OrdinalIgnoreCase) || w.Equals("set", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("enter", StringComparison.OrdinalIgnoreCase))
            return ContainsFieldKeyword(span);
        if (w.Equals("type", StringComparison.OrdinalIgnoreCase) || w.Equals("write", StringComparison.OrdinalIgnoreCase))
            return ContainsFieldKeyword(span) &&
                   (span.IndexOf(" in ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    span.IndexOf(" into ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    span.IndexOf(" inside ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    span.IndexOf(" on ", StringComparison.OrdinalIgnoreCase) >= 0);
        if (w.Equals("scroll", StringComparison.OrdinalIgnoreCase))
            return span.IndexOf("slow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   span.IndexOf("smooth", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   span.IndexOf("continu", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   span.IndexOf("forever", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   span.IndexOf("non", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   span.IndexOf("until", StringComparison.OrdinalIgnoreCase) >= 0;
        if (w.Equals("smooth", StringComparison.OrdinalIgnoreCase) || w.Equals("smoothly", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("slowly", StringComparison.OrdinalIgnoreCase))
            return true;
        if (w.Equals("auto", StringComparison.OrdinalIgnoreCase) || w.StartsWith("auto", StringComparison.OrdinalIgnoreCase) ||
            w.StartsWith("doom", StringComparison.OrdinalIgnoreCase))
            return span.IndexOf("scroll", StringComparison.OrdinalIgnoreCase) >= 0;
        if (w.Equals("keep", StringComparison.OrdinalIgnoreCase) || w.Equals("start", StringComparison.OrdinalIgnoreCase))
            return span.IndexOf("scroll", StringComparison.OrdinalIgnoreCase) >= 0;
        if (w.Equals("pause", StringComparison.OrdinalIgnoreCase) || w.Equals("hold", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("resume", StringComparison.OrdinalIgnoreCase) || w.Equals("continue", StringComparison.OrdinalIgnoreCase) ||
            w.Equals("unpause", StringComparison.OrdinalIgnoreCase) || w.Equals("stop", StringComparison.OrdinalIgnoreCase))
            return span.IndexOf("scroll", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   ((autoScrollActive || AgentLoop.IsAutoScrolling) && w.Equals("pause", StringComparison.OrdinalIgnoreCase) && span.Length <= 6);
        return false;
    }

    static bool CouldBeInstantVisualCommand(NormalizedText n, int start, int end)
    {
        if (n == null || start < 0 || start >= end || end > n.Text.Length) return false;
        return LooksLikeInstantVisualStarter(n.Text.AsSpan(start, end - start));
    }

    internal static bool TryParseInstantVisualCommand(string raw, out InstantVisualCommand cmd)
    {
        cmd = null;
        if (string.IsNullOrEmpty(raw)) return false;
        ReadOnlySpan<char> rawSpan = raw.AsSpan().Trim();
        if (rawSpan.Length < 3) return false;
        if (!LooksLikeInstantVisualStarter(rawSpan)) return false;
        bool hasQuestionMark = rawSpan.IndexOf('?') >= 0;
        ReadOnlySpan<char> leadStripped = StripVisualLeadIn(rawSpan, out bool hadPoliteModal);
        string rawTrim = StripTrailingFiller(leadStripped.ToString());
        string s = WhitespaceRx.Replace(rawTrim.TrimEnd('.', '!', ',', '?'), " ").Trim();
        if (s.Length < 3) return false;
        string lower = s.ToLowerInvariant();
        if (hasQuestionMark)
        {
            // Allow polite erase/clear/undo questions ("Can you remove every drawing?"), never general questions.
            if (!hadPoliteModal) return false;
            if (VisualUndoDrawingRx.IsMatch(lower)) { cmd = new InstantVisualCommand { Kind = "undo-drawing" }; return true; }
            if (VisualClearDiagramRx.IsMatch(lower)) { cmd = new InstantVisualCommand { Kind = "clear-diagram" }; return true; }
            if (VisualEraseLastRx.IsMatch(lower)) { cmd = new InstantVisualCommand { Kind = "erase" }; return true; }
            if (VisualEraseAllRx.IsMatch(lower)) { cmd = new InstantVisualCommand { Kind = "clear" }; return true; }
            return false;
        }
        if (Regex.IsMatch(lower, @"^(?:what|why|how|who|when|where|which|is|are|do|does|did|could|would|should)\b", RegexOptions.IgnoreCase)) return false;
        if (StartsWithNegationRx.IsMatch(lower)) return false;
        if (lower.StartsWith("don't ", StringComparison.Ordinal) || lower.StartsWith("do not ", StringComparison.Ordinal) ||
            lower.StartsWith("never ", StringComparison.Ordinal) || lower.StartsWith("avoid ", StringComparison.Ordinal)) return false;

        if (VisualPauseScrollRx.IsMatch(lower))
        {
            cmd = new InstantVisualCommand { Kind = "pause-scroll" };
            return true;
        }
        if (VisualResumeScrollRx.IsMatch(lower))
        {
            cmd = new InstantVisualCommand { Kind = "resume-scroll" };
            return true;
        }
        if (VisualStopScrollRx.IsMatch(lower))
        {
            cmd = new InstantVisualCommand { Kind = "stop-scroll" };
            return true;
        }
        if (VisualUndoDrawingRx.IsMatch(lower))
        {
            cmd = new InstantVisualCommand { Kind = "undo-drawing" };
            return true;
        }
        if (VisualClearDiagramRx.IsMatch(lower))
        {
            cmd = new InstantVisualCommand { Kind = "clear-diagram" };
            return true;
        }
        if (VisualEraseLastRx.IsMatch(lower))
        {
            cmd = new InstantVisualCommand { Kind = "erase" };
            return true;
        }
        if (VisualEraseAllRx.IsMatch(lower))
        {
            cmd = new InstantVisualCommand { Kind = "clear" };
            return true;
        }
        if (VisualAutoScrollRx.IsMatch(lower))
        {
            cmd = new InstantVisualCommand { Kind = "auto-scroll", Up = Regex.IsMatch(lower, @"\bup\b") };
            return true;
        }
        if (VisualSmoothScrollRx.IsMatch(lower))
        {
            cmd = new InstantVisualCommand { Kind = "smooth-scroll", Up = Regex.IsMatch(lower, @"\bup\b"), Steps = 4, Slow = true };
            return true;
        }
        var mSet = VisualSetValueRx.Match(s);
        if (!mSet.Success) mSet = VisualSetValue2Rx.Match(s);
        if (mSet.Success)
        {
            string setTarget = VisualArticleRx.Replace(mSet.Groups["target"].Value.Trim(), "");
            string setValue = mSet.Groups["value"].Value.Trim();
            if (setTarget.Length >= 2 && setValue.Length > 0 && !setValue.Any(char.IsControl))
            {
                cmd = new InstantVisualCommand { Kind = "set-value", Target = setTarget, Text = setValue };
                return true;
            }
        }

        string work = s;
        string color = "";
        var mColorSuffix = VisualColorSuffixRx.Match(work);
        if (mColorSuffix.Success)
        {
            color = mColorSuffix.Groups[1].Value.ToLowerInvariant();
            work = work[..mColorSuffix.Index].Trim();
        }
        bool hadVerb = false;
        var mVerb = VisualVerbRx.Match(work);
        if (mVerb.Success)
        {
            string afterVerb = work[mVerb.Length..].Trim();
            if (afterVerb.Length >= 3)
            {
                work = afterVerb;
                hadVerb = true;
            }
        }
        var mColorPrefix = VisualColorPrefixRx.Match(work);
        if (mColorPrefix.Success)
        {
            if (color.Length == 0) color = mColorPrefix.Groups[1].Value.ToLowerInvariant();
            work = work[mColorPrefix.Length..].Trim();
        }
        var mShape = VisualShapePrefixRx.Match(work);
        if (!mShape.Success) return false;
        string rawShape = WhitespaceRx.Replace(mShape.Groups["shape"].Value.ToLowerInvariant(), " ");
        string rest = mShape.Groups["rest"].Value.Trim();
        if (rawShape == "line" && !Regex.IsMatch(rest, @"^(?:under|to|at|across)\b", RegexOptions.IgnoreCase)) return false;
        if (rawShape == "point" && !Regex.IsMatch(rest, @"^(?:at|to|on|towards?)\b", RegexOptions.IgnoreCase)) return false;
        if (rawShape == "cross" && !hadVerb) return false;
        string shape;
        switch (rawShape)
        {
            case "circle": case "ellipse": shape = "circle"; break;
            case "box": case "rectangle": case "rect": case "square": shape = "rectangle"; break;
            case "underline": case "under line": shape = "underline"; break;
            case "highlight": case "highlighter": case "marker": shape = "highlight"; break;
            case "arrow": shape = "arrow"; break;
            case "point": shape = "arrow"; break;
            case "check": case "check mark": case "checkmark": case "tick": shape = "check"; break;
            case "cross": case "cross mark": shape = "cross"; break;
            case "line": shape = "line"; break;
            case "badge": shape = "step1"; break;
            default:
                if (rawShape.StartsWith("step", StringComparison.Ordinal))
                {
                    if (!int.TryParse(rawShape.AsSpan(4).Trim(), out int stepNum) || stepNum < 1 || stepNum > 99) return false;
                    shape = "step" + stepNum;
                }
                else return false;
                break;
        }
        rest = VisualPrepositionRx.Replace(rest, "");
        rest = VisualArticleRx.Replace(rest, "");
        rest = rest.Trim();
        if (rest.Length == 0) return false;
        if (Regex.IsMatch(rest, @"^(?:back|around|up|down)\b", RegexOptions.IgnoreCase)) return false;
        if (Regex.IsMatch(rest, @"\b(?:and\s+then|and)\b|,", RegexOptions.IgnoreCase)) return false;
        string restLower = rest.ToLowerInvariant();
        if (restLower is "center" or "middle" or "screen center" or "center of the screen" or "middle of the screen")
        {
            cmd = new InstantVisualCommand { Kind = "draw", Shape = shape, Color = color, Target = rest, HasPoint = true, NormX = 500f, NormY = 500f };
            return true;
        }
        if (restLower is "top left" or "upper left") { cmd = new InstantVisualCommand { Kind = "draw", Shape = shape, Color = color, Target = rest, HasPoint = true, NormX = 200f, NormY = 200f }; return true; }
        if (restLower is "top right" or "upper right") { cmd = new InstantVisualCommand { Kind = "draw", Shape = shape, Color = color, Target = rest, HasPoint = true, NormX = 800f, NormY = 200f }; return true; }
        if (restLower is "bottom left" or "lower left") { cmd = new InstantVisualCommand { Kind = "draw", Shape = shape, Color = color, Target = rest, HasPoint = true, NormX = 200f, NormY = 800f }; return true; }
        if (restLower is "bottom right" or "lower right") { cmd = new InstantVisualCommand { Kind = "draw", Shape = shape, Color = color, Target = rest, HasPoint = true, NormX = 800f, NormY = 800f }; return true; }
        var mCoord = VisualCoordRx.Match(rest);
        if (mCoord.Success &&
            int.TryParse(mCoord.Groups["x"].Value, out int cx) && int.TryParse(mCoord.Groups["y"].Value, out int cy))
        {
            bool pct = mCoord.Groups["px"].Success || mCoord.Groups["py"].Success;
            bool usePixels = !pct && (cx > 1000 || cy > 1000);
            if (usePixels)
            {
                if (cx < 0 || cy < 0 || cx > 10000 || cy > 10000) return false;
                cmd = new InstantVisualCommand { Kind = "draw", Shape = shape, Color = color, Target = rest, HasPoint = true, UsePixels = true, NormX = cx, NormY = cy };
            }
            else
            {
                float nx = pct ? cx * 10f : cx;
                float ny = pct ? cy * 10f : cy;
                cmd = new InstantVisualCommand { Kind = "draw", Shape = shape, Color = color, Target = rest, HasPoint = true, NormX = Math.Clamp(nx, 0f, 1000f), NormY = Math.Clamp(ny, 0f, 1000f) };
            }
            return true;
        }
        string targetName = rest;
        if (targetName.Length > 64) return false;
        string targetStripped = VisualRoleSuffixRx.Replace(targetName, "").Trim();
        if (targetStripped.Length >= 2) targetName = targetStripped;
        if (targetName.Length < 2) return false;
        string tl = targetName.ToLowerInvariant();
        if (tl is "back" or "around" or "here" or "there" or "it" or "that" or "this" or "them" or "those" or "one" or "again" or "up" or "down" or "me" or "us" or "the" or "a" or "an" or "something" or "anything" or "everything" or "nothing" or "later" or "now" or "please" or "thanks") return false;
        if (Regex.IsMatch(targetName, @"\b(?:and\s+then|then)\b", RegexOptions.IgnoreCase)) return false;
        cmd = new InstantVisualCommand { Kind = "draw", Shape = shape, Color = color, Target = targetName };
        return true;
    }

    internal bool TryHandleInstantVisualCommand(string rawCmd, bool direct)
    {
        string goal = (rawCmd ?? "").Trim();
        if ((autoScrollActive || AgentLoop.IsAutoScrolling) && string.Equals(goal.TrimEnd('.', '!', '?'), "pause", StringComparison.OrdinalIgnoreCase))
            goal = "pause scrolling";
        if (!TryParseInstantVisualCommand(goal, out var cmd)) return false;
        switch (cmd.Kind)
        {
            case "pause-scroll":
                MarkLocalAction();
                AgentLoop.PauseSmoothScroll();
                AnnotationBoard.I?.ShowResponse("Paused scrolling.");
                Overlay.I?.Log("paused scrolling", 0, true);
                return true;
            case "resume-scroll":
            {
                MarkLocalAction();
                AgentLoop.ResumeSmoothScroll();
                if (Actions.IsDryRun)
                {
                    string dryMsg = "[dry-run] scroll " + (lastAutoScrollUp ? "up" : "down");
                    Program.Log(dryMsg);
                    AnnotationBoard.I?.ShowResponse(dryMsg);
                    return true;
                }
                if (!AgentLoop.IsRunning && !Busy)
                {
                    bool up = lastAutoScrollUp;
                    long gen = Interlocked.Increment(ref autoScrollGeneration);
                    Fire("scroll:auto:" + (up ? "up" : "down"), ct => DoAutoScrollAsync(up, goal, ct, gen), direct);
                }
                AnnotationBoard.I?.ShowResponse("Resuming scrolling.");
                Overlay.I?.Log("resuming scrolling", 0, true);
                return true;
            }
            case "stop-scroll":
                MarkLocalAction();
                CancelWorkOnly();
                AgentLoop.ResumeSmoothScroll();
                AnnotationBoard.I?.ShowResponse("Stopped scrolling.");
                Overlay.I?.Log("stopped scrolling", 0, true);
                return true;
            case "undo-drawing":
            {
                MarkLocalAction();
                if (TryUndoDrawing(out string undoMsg))
                {
                    AgentLoop.RecordTurn(goal, undoMsg);
                    AnnotationBoard.I?.ShowResponse(undoMsg);
                    return true;
                }
                return false;
            }
            case "clear-diagram":
            {
                var board = AnnotationBoard.I;
                if (board == null) { MarkLocalAction(); return true; }
                MarkLocalAction();
                board.ClearDiagram();
                const string clearedDiagram = "Cleared the diagram.";
                AgentLoop.RecordTurn(goal, clearedDiagram);
                AnnotationBoard.I?.ShowResponse(clearedDiagram);
                Overlay.I?.Log("cleared diagram", 0, true);
                return true;
            }
            case "clear":
            {
                if (AgentLoop.IsRunning) CancelWorkOnly();
                var board = AnnotationBoard.I;
                if (board == null) { MarkLocalAction(); return true; }
                MarkLocalAction();
                if (Regex.IsMatch(goal, @"\b(?:board|screen|overlay|everything)\b", RegexOptions.IgnoreCase)) board.Clear();
                else board.ClearShapes();
                while (ActionJournal.TryPopDrawingUndo(out _)) { }
                const string clearedDrawings = "Cleared the drawings.";
                AgentLoop.RecordTurn(goal, clearedDrawings);
                AnnotationBoard.I?.ShowResponse(clearedDrawings);
                Overlay.I?.Log("cleared drawings", 0, true);
                return true;
            }
            case "erase":
            {
                if (AgentLoop.IsRunning) CancelWorkOnly();
                var board = AnnotationBoard.I;
                if (board == null) { MarkLocalAction(); return true; }
                MarkLocalAction();
                bool popped = ActionJournal.TryPopDrawingUndo(out string poppedKind);
                if (popped && !string.IsNullOrEmpty(poppedKind) && poppedKind.StartsWith("diagram", StringComparison.OrdinalIgnoreCase))
                    board.ClearDiagram();
                else
                    board.EraseLast();
                const string erased = "Erased the last mark.";
                AgentLoop.RecordTurn(goal, erased);
                AnnotationBoard.I?.ShowResponse(erased);
                Overlay.I?.Log("erased last mark", 0, true);
                return true;
            }
            case "draw":
            {
                if (AnnotationBoard.I == null) { MarkLocalAction(); return true; }
                Fire("draw:" + cmd.Shape + ":" + cmd.Target, ct => DoInstantVisualDrawAsync(cmd, goal, ct), direct);
                return true;
            }
            case "smooth-scroll":
            {
                bool up = cmd.Up;
                int steps = Math.Clamp(cmd.Steps > 0 ? cmd.Steps : 4, 1, 8);
                string dir = up ? "up" : "down";
                if (Actions.IsDryRun)
                {
                    string dryMsg = $"[dry-run] scroll {dir}";
                    Program.Log(dryMsg);
                    AnnotationBoard.I?.ShowResponse(dryMsg);
                    return true;
                }
                RememberInstant("scroll:" + dir, "scroll " + dir, ct => Actions.ScrollInActiveWindow(3, up, ct), (up ? 120 : -120) * 3);
                Fire("scroll:smooth:" + dir, ct => DoScrollCommandAsync(dir, steps, up, true, goal, ct), direct);
                return true;
            }
            case "auto-scroll":
            {
                bool up = cmd.Up;
                lastAutoScrollUp = up;
                if (Actions.IsDryRun)
                {
                    string dryMsg = $"[dry-run] scroll {(up ? "up" : "down")}";
                    Program.Log(dryMsg);
                    AnnotationBoard.I?.ShowResponse(dryMsg);
                    return true;
                }
                if (AgentLoop.IsAutoScrolling) CancelWorkOnly();
                long gen = Interlocked.Increment(ref autoScrollGeneration);
                Fire("scroll:auto:" + (up ? "up" : "down"), ct => DoAutoScrollAsync(up, goal, ct, gen), direct);
                return true;
            }
            case "set-value":
            {
                if (string.IsNullOrWhiteSpace(cmd.Target) || string.IsNullOrEmpty(cmd.Text)) return false;
                Fire("setval:" + cmd.Target, ct => DoInstantSetValueAsync(cmd, goal, ct), direct);
                return true;
            }
        }
        return false;
    }

    internal static bool TryUndoDrawing(out string message)
    {
        message = "";
        var board = AnnotationBoard.I;
        if (board == null) return false;
        if (!ActionJournal.TryPopDrawingUndo(out string kind)) return false;
        string k = (kind ?? "").Trim().ToLowerInvariant();
        if (k.StartsWith("diagram", StringComparison.Ordinal))
        {
            board.ClearDiagram();
            message = "Removed the diagram.";
            return true;
        }
        if (k is "all" or "clear" or "clearall" or "drawings")
        {
            board.ClearShapes();
            message = "Cleared the drawings.";
            return true;
        }
        board.EraseLast();
        message = "Erased the last mark.";
        return true;
    }

    static float ComputeInstantShapeSize(string shape, int w, int h)
    {
        if (w <= 0 || h <= 0) return 1f;
        float size;
        switch (shape)
        {
            case "circle":
                size = Math.Max(w * 1.2f / 185.6f, h * 1.4f / 128f);
                break;
            case "rectangle":
                size = Math.Max(w * 1.15f / 198.4f, h * 1.35f / 121.6f);
                break;
            case "highlight":
                size = Math.Max(w * 1.1f / 211.2f, h * 1.5f / 79.36f);
                break;
            case "underline":
                size = w * 1.1f / 192f;
                break;
            default:
                size = Math.Max(w, h) / 128f;
                break;
        }
        if (!float.IsFinite(size) || size <= 0f) return 1f;
        return Math.Clamp(size, 0.4f, 3f);
    }

    async Task DoInstantVisualDrawAsync(InstantVisualCommand cmd, string goal, CancellationToken ct)
    {
        var board = AnnotationBoard.I;
        if (board == null)
        {
            await DoAgentTask(goal, ct).ConfigureAwait(false);
            return;
        }
        var sw = Stopwatch.StartNew();
        float x, y, size = 1f;
        if (cmd.HasPoint)
        {
            var vs = Actions.VirtualScreen;
            if (cmd.UsePixels)
            {
                x = (float)Math.Clamp((double)cmd.NormX, vs.Left, Math.Max(vs.Left, vs.Right - 1));
                y = (float)Math.Clamp((double)cmd.NormY, vs.Top, Math.Max(vs.Top, vs.Bottom - 1));
            }
            else
            {
                x = vs.Left + cmd.NormX * vs.Width / 1000f;
                y = vs.Top + cmd.NormY * vs.Height / 1000f;
            }
        }
        else
        {
            IntPtr fg = Actions.ForegroundWindow();
            Rectangle? bounds = null;
            if (Actions.ForegroundWindowOverride == null && fg != IntPtr.Zero && !PrivacyAppPolicy.IsForegroundSensitive(fg))
            {
                try { bounds = await UiaBridge.FindControlBoundsAsync(fg, cmd.Target, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { bounds = null; }
            }
            if (!bounds.HasValue || bounds.Value.Width <= 0 || bounds.Value.Height <= 0)
            {
                // No unambiguous UIA match: fall through cleanly to the vision agent loop.
                await DoAgentTask(goal, ct).ConfigureAwait(false);
                return;
            }
            var r = bounds.Value;
            x = r.Left + r.Width / 2f;
            y = r.Top + r.Height / 2f;
            size = ComputeInstantShapeSize(cmd.Shape, r.Width, r.Height);
            if (cmd.Shape == "underline")
                y = r.Bottom + 6f - 17.92f * Math.Clamp(size, 0.4f, 3f);
        }
        string color = string.IsNullOrEmpty(cmd.Color) ? (cmd.Shape == "highlight" ? "yellow" : "blue") : cmd.Color;
        bool marker = cmd.Shape == "highlight";
        board.DrawShape(cmd.Shape, color, marker, size, x, y);
        ActionJournal.RecordDrawing("stroke");
        string msg = cmd.Shape == "highlight" ? "Highlighted it." : "Drew " + cmd.Shape + ".";
        AgentLoop.RecordTurn(goal, msg);
        Program.Log($"instant visual {cmd.Shape} '{Clip(cmd.Target)}' at ({x:0},{y:0}) size={size:0.00} in {sw.Elapsed.TotalMilliseconds:0.0} ms");
        Overlay.I?.Log("drew " + cmd.Shape, sw.Elapsed.TotalMilliseconds, true);
        Overlay.I?.Flash();
    }

    async Task DoScrollCommandAsync(string dir, int ticks, bool up, bool smooth, string rawCmd, CancellationToken ct)
    {
        if (DryRunPreview("scroll", dir + " x" + ticks)) return;
        var sw = Stopwatch.StartNew();
        IntPtr fg = Actions.ForegroundWindowOverride == null ? Actions.ForegroundWindow() : IntPtr.Zero;
        bool didBackground = false;
        if (!AgentLoop.IsSelfTestProcess && Actions.ForegroundWindowOverride == null && fg != IntPtr.Zero && !PrivacyAppPolicy.IsForegroundSensitive(fg))
        {
            try { didBackground = await UiaBridge.TryBackgroundScrollAsync(fg, !up, ticks, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { didBackground = false; }
        }
        if (!didBackground)
            await AgentLoop.SmoothScrollAsync(ticks, up, SpeedMode, fg, ct, pauseAware: false).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Program.Log($"instant scroll {dir} x{ticks} smooth={smooth} bg={didBackground} ({sw.Elapsed.TotalMilliseconds:0} ms)");
        Overlay.I?.Log("scroll " + dir, sw.Elapsed.TotalMilliseconds, true);
        Overlay.I?.Flash();
        if (Actions.ForegroundWindowOverride == null)
            AgentLoop.RecordTurn(rawCmd, "Scrolled " + dir + ".");
    }

    async Task DoAutoScrollAsync(bool up, string rawCmd, CancellationToken ct, long generation = 0)
    {
        if (DryRunPreview("scroll", up ? "up" : "down")) return;
        lastAutoScrollUp = up;
        if (generation != 0 && generation != Volatile.Read(ref autoScrollGeneration)) return;
        autoScrollActive = true;
        AgentLoop.ResumeSmoothScroll();
        string dir = up ? "up" : "down";
        Overlay.I?.SetLiveAction("Auto-scrolling " + dir, 30000);
        var sw = Stopwatch.StartNew();
        IntPtr fg = Actions.ForegroundWindowOverride == null ? Actions.ForegroundWindow() : IntPtr.Zero;
        bool testMode = Actions.ForegroundWindowOverride != null || Actions.CaptureScreenOverride != null || AgentLoop.IsSelfTestProcess;
        int maxIterations = testMode ? 3 : int.MaxValue;
        int total = 0;
        try
        {
            for (int iteration = 0; iteration < maxIterations && !ct.IsCancellationRequested && sw.ElapsedMilliseconds < 120_000; iteration++)
            {
                if (generation != 0 && generation != Volatile.Read(ref autoScrollGeneration)) break;
                if (Actions.ForegroundWindowOverride == null)
                {
                    IntPtr now = Actions.ForegroundWindow();
                    if (now == IntPtr.Zero || PrivacyAppPolicy.IsForegroundSensitive(now) || (fg != IntPtr.Zero && now != fg)) break;
                }
                int sent = await AgentLoop.SmoothScrollAsync(1, up, SpeedMode, fg, ct, pauseAware: true).ConfigureAwait(false);
                if (sent <= 0) break;
                total += sent;
                await Task.Delay(SpeedMode ? 24 : 52, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (generation == 0 || generation == Volatile.Read(ref autoScrollGeneration))
            {
                autoScrollActive = false;
                Overlay.I?.ClearLiveAction();
            }
        }
        if (!ct.IsCancellationRequested && total > 0 && (generation == 0 || generation == Volatile.Read(ref autoScrollGeneration)))
        {
            Program.Log($"auto-scroll {dir} notches={total} ({sw.Elapsed.TotalMilliseconds:0} ms)");
            if (Actions.ForegroundWindowOverride == null)
                AgentLoop.RecordTurn(rawCmd, "Scrolled " + dir + ".");
        }
    }

    async Task DoInstantSetValueAsync(InstantVisualCommand cmd, string goal, CancellationToken ct)
    {
        if (Actions.IsDryRun)
        {
            string dryMsg = $"[dry-run] set {cmd.Target} to {cmd.Text}";
            Program.Log(dryMsg);
            AnnotationBoard.I?.ShowResponse(dryMsg);
            return;
        }
        var sw = Stopwatch.StartNew();
        IntPtr fg = Actions.ForegroundWindowOverride == null ? Actions.ForegroundWindow() : IntPtr.Zero;
        bool ok = false;
        if (Actions.ForegroundWindowOverride != null)
        {
            ok = true;
        }
        else if (fg != IntPtr.Zero && !PrivacyAppPolicy.IsForegroundSensitive(fg))
        {
            try { ok = await UiaBridge.TryBackgroundSetValueAsync(fg, cmd.Target, cmd.Text, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { ok = false; }
        }
        if (!ok)
        {
            await DoAgentTask(goal, ct).ConfigureAwait(false);
            return;
        }
        string msg = $"Set {cmd.Target} to {cmd.Text}.";
        Overlay.I?.Log("set " + Clip(cmd.Target), sw.Elapsed.TotalMilliseconds, true);
        AnnotationBoard.I?.ShowResponse(msg);
        AgentLoop.RecordTurn(goal, msg);
        Overlay.I?.Flash();
    }

    bool TryHandleTileGamePlay(string raw, string initial, bool direct)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.CaptureScreenOverride != null) return false;
        string candidate = (initial ?? "").Trim().TrimEnd('.', '!', '?', ',').Trim();
        bool hadSpeed = HasSpeedPhrase(candidate);
        if (hadSpeed)
        {
            candidate = SpeedPrefixRx.Replace(candidate, "");
            candidate = SpeedSuffixRx.Replace(candidate, "");
            candidate = StripTrailingFiller(candidate.Trim());
        }
        if (!TilePlayRx.IsMatch(candidate)) return false;
        IntPtr fg = Actions.ForegroundWindow();
        if (fg == IntPtr.Zero || Actions.WindowMatches(fg, "feather", "feather")) return false;
        string title = Actions.WindowTitle(fg) ?? "";
        if (!TileGameTitleRx.IsMatch(title)) return false;
        if (PrivacyAppPolicy.IsForegroundSensitive(fg) || !ScreenConsent.IsAllowed) return false;
        if (hadSpeed) ApplySpeed(true, true, direct);
        if (Busy && CurrentTask.StartsWith("tile:", StringComparison.Ordinal))
        {
            MarkLocalAction();
            return true;
        }
        if (AgentLoop.IsRunning || Busy)
        {
            MarkLocalAction();
            CancelWorkOnly();
            StopSpeaking();
        }
        string goal = StripTrailingFiller(candidate);
        Fire("tile:" + goal, ct => DoTileGamePlayAsync(goal, raw.Trim(), ct), direct);
        return true;
    }

    async Task DoTileGamePlayAsync(string goal, string rawGoal, CancellationToken ct)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.CaptureScreenOverride != null)
        {
            await DoAgentTask(rawGoal, ct).ConfigureAwait(false);
            return;
        }
        IntPtr expectedFg = Actions.ForegroundWindow();
        if (expectedFg == IntPtr.Zero || Actions.WindowMatches(expectedFg, "feather", "feather") ||
            PrivacyAppPolicy.IsForegroundSensitive(expectedFg) || !ScreenConsent.IsAllowed)
        {
            await DoAgentTask(rawGoal, ct).ConfigureAwait(false);
            return;
        }
        var sw = Stopwatch.StartNew();
        int moves = 0, maxTile = 0, failedReads = 0, stuckMoves = 0;
        VisualTileReader.GridLayout activeLayout = null;
        Rectangle boardScreenRect = Rectangle.Empty;
        var vs = Actions.VirtualScreen;
        Bitmap carryShot = null;
        byte[] carryGray = null;
        bool canceled = false;
        Program.Log($"brain smart-grid start fast={SpeedMode} goal='{Clip(goal, 60)}'");
        try
        {
            while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < 10 * 60_000)
            {
                IntPtr fg = Actions.ForegroundWindow();
                if (fg != expectedFg || fg == IntPtr.Zero || Actions.WindowMatches(fg, "feather", "feather") || PrivacyAppPolicy.IsForegroundSensitive(fg)) break;
                int[] board = null;
                byte[] before = null;
                if (activeLayout != null && boardScreenRect.Width >= 40)
                {
                    Bitmap roiShot = carryShot ?? Actions.CaptureRegion(boardScreenRect);
                    bool reused = carryShot != null;
                    carryShot = null;
                    try
                    {
                        board = await VisualTileReader.TryReadBoardInRegionAsync(roiShot, activeLayout, ct).ConfigureAwait(false);
                        if (board != null) before = reused && carryGray != null ? carryGray : AgentLoop.DownsampleGray(roiShot);
                        else activeLayout = null;
                    }
                    finally { roiShot.Dispose(); }
                    carryGray = null;
                }
                else
                {
                    carryShot?.Dispose();
                    carryShot = null;
                    carryGray = null;
                }
                if (board == null)
                {
                    using Bitmap shot = Actions.CaptureScreen();
                    var fullRead = await VisualTileReader.TryReadBoardAsync(shot, ct).ConfigureAwait(false);
                    if (fullRead != null)
                    {
                        board = fullRead.Value.Board;
                        activeLayout = fullRead.Value.Layout;
                        boardScreenRect = new Rectangle(vs.Left + activeLayout.FrameX, vs.Top + activeLayout.FrameY, activeLayout.FrameW, activeLayout.FrameH);
                        var rel = Rectangle.Intersect(
                            new Rectangle(activeLayout.FrameX, activeLayout.FrameY, activeLayout.FrameW, activeLayout.FrameH),
                            new Rectangle(0, 0, shot.Width, shot.Height));
                        if (rel.Width >= 40 && rel.Height >= 40)
                        {
                            using var crop = shot.Clone(rel, shot.PixelFormat);
                            before = AgentLoop.DownsampleGray(crop);
                        }
                        else before = AgentLoop.DownsampleGray(shot);
                    }
                }
                if (board == null)
                {
                    failedReads++;
                    if (failedReads >= 8) break;
                    await Task.Delay(moves == 0 ? 70 : 50, ct).ConfigureAwait(false);
                    continue;
                }
                failedReads = 0;
                maxTile = Math.Max(maxTile, TilePlayer.MaxTile(board));
                int empty = 0;
                foreach (int v in board) if (v == 0) empty++;
                bool fastNow = SpeedMode;
                int dir;
                try { dir = TilePlayer.ChooseMove(board, fast: fastNow && empty > 6, out _); }
                catch (ArgumentException)
                {
                    Program.Log("brain smart-grid ignored unsupported board values");
                    break;
                }
                if (dir < 0) break;
                string key = dir switch
                {
                    TilePlayer.Up => "up",
                    TilePlayer.Right => "right",
                    TilePlayer.Down => "down",
                    _ => "left"
                };
                if (!Actions.PressKey(key, ct)) break;
                moves++;
                if (moves == 1 || moves % 20 == 0) Overlay.I?.SetLiveAction("Playing", 10000);
                int[] waits = fastNow ? [6, 12, 18, 26] : [40, 64, 88];
                bool moved = false;
                foreach (int w in waits)
                {
                    await Task.Delay(w, ct).ConfigureAwait(false);
                    Bitmap aShot = boardScreenRect.Width >= 40 ? Actions.CaptureRegion(boardScreenRect) : Actions.CaptureScreen();
                    byte[] aGray = AgentLoop.DownsampleGray(aShot);
                    if (AgentLoop.FrameDelta(before, aGray) >= 0.004)
                    {
                        moved = true;
                        stuckMoves = 0;
                        if (boardScreenRect.Width >= 40 && activeLayout != null)
                        {
                            carryShot = aShot;
                            carryGray = aGray;
                        }
                        else aShot.Dispose();
                        break;
                    }
                    aShot.Dispose();
                }
                if (!moved)
                {
                    stuckMoves++;
                    if (stuckMoves >= 2) break;
                    int legal;
                    try { legal = TilePlayer.LegalMoveMask(TilePlayer.Pack(board)); }
                    catch (ArgumentException) { break; }
                    bool retried = false;
                    for (int alt = 0; alt < 4; alt++)
                    {
                        if (alt == dir || (legal & (1 << alt)) == 0) continue;
                        string altKey = alt switch { TilePlayer.Up => "up", TilePlayer.Right => "right", TilePlayer.Down => "down", _ => "left" };
                        if (Actions.PressKey(altKey, ct)) { await Task.Delay(fastNow ? 20 : 45, ct).ConfigureAwait(false); retried = true; break; }
                    }
                    if (!retried) break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            canceled = true;
        }
        finally
        {
            carryShot?.Dispose();
            Overlay.I?.ClearLiveAction();
        }
        if (moves > 0)
        {
            double mps = moves / Math.Max(0.05, sw.Elapsed.TotalSeconds);
            Program.Log($"brain smart-grid fast={SpeedMode} moves={moves} maxTile={maxTile} ms={sw.ElapsedMilliseconds} ({mps:0.0} moves/s) canceled={canceled}");
            string msg = canceled ? "Stopped playing." : $"Played {moves} moves" + (maxTile > 0 ? $" (max tile {maxTile})" : "") + ".";
            AgentLoop.RecordTurn(rawGoal, msg);
            if (!canceled) AnnotationBoard.I?.ShowResponse(msg);
            return;
        }
        if (!canceled)
        {
            Program.Log($"brain smart-grid miss reason={VisualTileReader.LastFailure} -> agent fallback");
            await DoAgentTask(rawGoal, ct).ConfigureAwait(false);
        }
    }

    async Task DoCloseAllTabsByNameAsync(string target, string rawGoal, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (DryRunPreview("close tabs", target)) return;
        if (Actions.ForegroundWindowOverride != null)
        {
            string none = $"Couldn't find any {target} tabs.";
            AnnotationBoard.I?.ShowResponse(none);
            AgentLoop.RecordTurn(rawGoal, none);
            return;
        }
        int closed = 0;
        var windows = new List<IntPtr>();
        IntPtr fg = Actions.ForegroundWindow();
        if (fg != IntPtr.Zero && Actions.IsBrowserWindow(fg)) windows.Add(fg);
        try
        {
            foreach (IntPtr h in Actions.EnumVisibleBrowserWindows())
            {
                if (h != IntPtr.Zero && !windows.Contains(h) && Actions.IsBrowserWindow(h)) windows.Add(h);
            }
        }
        catch { }
        for (int i = 0; i < 40; i++)
        {
            ct.ThrowIfCancellationRequested();
            bool any = false;
            foreach (IntPtr h in windows)
            {
                if (!UiaBridge.CloseBrowserTabByName(target, h, out string title, allowTies: true)) continue;
                closed++;
                any = true;
                Program.Log($"close-all-tabs '{target}' closed '{Clip(title)}'");
                break;
            }
            if (!any) break;
            await Task.Delay(80, ct).ConfigureAwait(false);
        }
        string msg = closed > 0
            ? $"Closed {closed} {target} tab{(closed == 1 ? "" : "s")}."
            : $"Couldn't find any {target} tabs.";
        Program.Log($"close-all-tabs '{target}' closed={closed} ({sw.Elapsed.TotalMilliseconds:0} ms)");
        Overlay.I?.Log(msg, sw.Elapsed.TotalMilliseconds, closed > 0);
        AnnotationBoard.I?.ShowResponse(msg);
        AgentLoop.RecordTurn(rawGoal, msg);
        Overlay.I?.Flash();
        if (closed > 0 && SpeedMode) Speak("done", true, ct);
    }

    // ---------- action implementations ----------

    static bool DryRunPreview(string action, string detail)
    {
        if (!Actions.IsDryRun) return false;
        string safe = WhitespaceRx.Replace(PrivacyRedactor.RedactText(detail ?? ""), " ").Trim();
        if (safe.Length > 80) safe = safe[..80];
        string msg = safe.Length > 0 ? $"[dry-run] {action}: {safe}" : $"[dry-run] {action}";
        Program.Log(msg);
        Overlay.I?.SetLiveAction("Dry-run: " + Clip(action, 16), 1800);
        AnnotationBoard.I?.ShowResponse(msg);
        return true;
    }

    static async Task EnsureAppVisibleAsync(string label, CancellationToken ct)
    {
        if (Actions.OpenTargetOverride != null || Actions.ForegroundWindowOverride != null || string.IsNullOrWhiteSpace(label))
            return;
        for (int i = 0; i < 16; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (Actions.FocusWindowByName(label)) return;
            if (i == 7)
            {
                // If launched minimized or only its taskbar button appeared, click the taskbar button once.
                if (await UiaBridge.ClickShellTargetAsync(label, ct).ConfigureAwait(false))
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    Actions.FocusWindowByName(label);
                    return;
                }
            }
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    async Task DoOpenAppAsync(string resolved, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        string label = resolved.Split('|')[0];
        string target = resolved.Split('|')[1];
        if (DryRunPreview("open", label)) return;

        // If already running, bring it straight to the front (avoid toggling/minimizing via taskbar click).
        if (Actions.OpenTargetOverride == null && Actions.ForegroundWindowOverride == null && !HasPageNavigationQualifier(label))
        {
            if (Actions.FocusWindowByName(label))
            {
                Program.Log($"open focused '{label}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                Overlay.I?.Log("focused " + label, sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Opened " + label);
                AgentLoop.RecordTurn("open " + label, "Opened " + label);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
            // Skydive-style: if the app icon is on the taskbar or uncovered desktop, glide the cursor there and click it!
            if (await UiaBridge.ClickShellTargetAsync(label, ct).ConfigureAwait(false))
            {
                var cursor = Actions.Cursor();
                Overlay.I?.Annotate(cursor.X, cursor.Y);
                await EnsureAppVisibleAsync(label, ct).ConfigureAwait(false);
                Overlay.I?.Log("clicked " + label, sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Opened " + label);
                AgentLoop.RecordTurn("open " + label, "Opened " + label);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
        }

        bool ok = Actions.OpenTarget(target);
        ct.ThrowIfCancellationRequested();
        if (!ok) ConversationContext.Remember("fail", "open " + label);
        Program.Log($"open launch '{label}' ok={ok} ({sw.Elapsed.TotalMilliseconds:0} ms)");
        if (ok) await EnsureAppVisibleAsync(label, ct).ConfigureAwait(false);
        Overlay.I?.Log((ok ? "opened " : "couldn't open ") + label, sw.Elapsed.TotalMilliseconds, ok);
        AnnotationBoard.I?.ShowResponse((ok ? "Opened " : "Couldn't open ") + label);
        AgentLoop.RecordTurn("open " + label, (ok ? "Opened " : "Couldn't open ") + label);
        Overlay.I?.Flash();
        if (ok && SpeedMode) Speak("done", true, ct);
    }

    static bool ShouldTryBrowserTabMatch(string name, IntPtr fg)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            if (fg == IntPtr.Zero || !Actions.IsBrowserWindow(fg)) return false;
            string terms = UiaBridge.GetOpenBrowserTabTerms();
            if (string.IsNullOrEmpty(terms)) return true;
            return UiaBridge.ScoreTabTitleMatch(terms, name) > 0;
        }
        catch { return false; }
    }

    async Task DoOpenDynamicAppAsync(string name, CancellationToken ct, bool allowSingleTokenWeb = true)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        if (DryRunPreview("open", name)) return;
        if (SoundMatch.IsPronounOrBlocked(name))
        {
            Program.Log($"open dyn ignored pronoun/blocked '{name}'");
            return;
        }
        if (Actions.OpenTargetOverride == null && Actions.ForegroundWindowOverride == null && !HasPageNavigationQualifier(name))
        {
            // 1. Open windows: exact title/process beats helper/watcher windows.
            if (Actions.FocusWindowByName(name))
            {
                Program.Log($"open dyn focus '{name}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                Overlay.I?.Log("focused " + name, sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Opened " + name);
                AgentLoop.RecordTurn("open " + name, "Opened " + name);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
            // 2. Open browser tabs (UIA) - only on the foreground browser and only when cached tab terms match.
            IntPtr tabFg = Actions.ForegroundWindow();
            if (ShouldTryBrowserTabMatch(name, tabFg) &&
                UiaBridge.FocusBrowserTabByName(name, tabFg, out string focusedTab))
            {
                Program.Log($"open dyn tab '{name}' -> '{focusedTab}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                Overlay.I?.Log("tab " + focusedTab, sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Switched to " + focusedTab);
                ConversationContext.Remember("tab", focusedTab);
                ConversationContext.Remember("task", "switch to " + focusedTab);
                AgentLoop.RecordTurn("open " + name, "Switched to " + focusedTab);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
            int wordCount = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            // 3. Installed StartApps (RAM catalog) - zero UIA/file scan on misses.
            if (wordCount <= 2 && Actions.TryOpenInstalledApp(name, out string startMatched))
            {
                string label = string.IsNullOrWhiteSpace(startMatched) ? name : startMatched;
                Program.Log($"open dyn startapp '{name}' -> '{label}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                await EnsureAppVisibleAsync(label, ct).ConfigureAwait(false);
                Overlay.I?.Log("opened " + label, sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Opened " + label);
                AgentLoop.RecordTurn("open " + name, "Opened " + label);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
            // 4. Knowledge cached discovered URL + local bookmarks (RAM only, zero network).
            string cachedUrl = null;
            bool fromBookmarks = false;
            if (Knowledge.TryResolveCachedUrl(name, out string knownUrl)) cachedUrl = knownUrl;
            else if (BrowserBookmarks.TryResolve(name, out string bookmarkUrl))
            {
                cachedUrl = bookmarkUrl;
                fromBookmarks = true;
            }
            if (!string.IsNullOrEmpty(cachedUrl) && BrowserUrlHelpers.IsSafeNavigationUrl(cachedUrl) && !PrivacyRedactor.HasSecret(cachedUrl))
            {
                bool urlOk = false;
                try { urlOk = Actions.OpenTarget(cachedUrl); } catch { urlOk = false; }
                if (urlOk)
                {
                    Program.Log($"open dyn {(fromBookmarks ? "bookmark" : "known-url")} '{name}' -> '{BrowserUrlHelpers.SanitizedTabUrl(cachedUrl)}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                    Overlay.I?.Log("opened " + name, sw.Elapsed.TotalMilliseconds, true);
                    AnnotationBoard.I?.ShowResponse("Opened " + name);
                    AgentLoop.RecordTurn("open " + name, "Opened " + name);
                    Overlay.I?.Flash();
                    if (SpeedMode) Speak("done", true, ct);
                    return;
                }
            }
            // 4.5. Phonetic snap against live apps/windows/open browser tabs (Benson SoundMatch style)
            // before blindly guessing https://<word>.com ("eggs" -> "X", "share gpt" -> "ChatGPT").
            {
                var snapPool = new List<string>(32);
                string dynTerms = Actions.GetDynamicAsrTerms();
                if (!string.IsNullOrWhiteSpace(dynTerms))
                    snapPool.AddRange(dynTerms.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                string tabTerms = UiaBridge.GetOpenBrowserTabTerms();
                if (!string.IsNullOrWhiteSpace(tabTerms))
                    snapPool.AddRange(tabTerms.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                if (SoundMatch.TrySnapTarget(name, snapPool, out string snapped, minScore: 0.72, minLead: 0.08) &&
                    !snapped.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    if (Actions.FocusWindowByName(snapped))
                    {
                        Program.Log($"open dyn phonetic-focus '{name}' -> '{snapped}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                        Overlay.I?.Log("focused " + snapped, sw.Elapsed.TotalMilliseconds, true);
                        AnnotationBoard.I?.ShowResponse("Opened " + snapped);
                        AgentLoop.RecordTurn("open " + name, "Opened " + snapped);
                        Overlay.I?.Flash();
                        if (SpeedMode) Speak("done", true, ct);
                        return;
                    }
                    if (ShouldTryBrowserTabMatch(snapped, tabFg) &&
                        UiaBridge.FocusBrowserTabByName(snapped, tabFg, out string snappedTab))
                    {
                        Program.Log($"open dyn phonetic-tab '{name}' -> '{snapped}' -> '{snappedTab}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                        Overlay.I?.Log("tab " + snappedTab, sw.Elapsed.TotalMilliseconds, true);
                        AnnotationBoard.I?.ShowResponse("Switched to " + snappedTab);
                        AgentLoop.RecordTurn("open " + name, "Switched to " + snappedTab);
                        Overlay.I?.Flash();
                        if (SpeedMode) Speak("done", true, ct);
                        return;
                    }
                    if (Actions.TryOpenInstalledApp(snapped, out string snappedApp))
                    {
                        string label = string.IsNullOrWhiteSpace(snappedApp) ? snapped : snappedApp;
                        Program.Log($"open dyn phonetic-app '{name}' -> '{label}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                        await EnsureAppVisibleAsync(label, ct).ConfigureAwait(false);
                        Overlay.I?.Log("opened " + label, sw.Elapsed.TotalMilliseconds, true);
                        AnnotationBoard.I?.ShowResponse("Opened " + label);
                        AgentLoop.RecordTurn("open " + name, "Opened " + label);
                        Overlay.I?.Flash();
                        if (SpeedMode) Speak("done", true, ct);
                        return;
                    }
                }
            }
            // 5. Universal clean web-domain fallback: explicit domain or single bare brand-like token.
            if (!Actions.IsDryRun && Actions.TryResolveDirectWebUrl(name, out string directWebUrl, allowSingleTokenWeb))
            {
                bool webOk = false;
                try { webOk = Actions.OpenTarget(directWebUrl); } catch { webOk = false; }
                if (webOk)
                {
                    Program.Log($"open dyn web '{name}' -> '{directWebUrl}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                    Overlay.I?.Log("opened " + name, sw.Elapsed.TotalMilliseconds, true);
                    AnnotationBoard.I?.ShowResponse("Opened " + name);
                    AgentLoop.RecordTurn("open " + name, "Opened " + name);
                    Overlay.I?.Flash();
                    if (SpeedMode) Speak("done", true, ct);
                    return;
                }
            }
            // 6. Direct file/executable target fallback (no Start Menu scan).
            if (wordCount <= 2 && Actions.LooksLikeDirectFileTarget(name))
            {
                bool directOk = false;
                try { directOk = Actions.OpenTarget(name); } catch { directOk = false; }
                if (directOk)
                {
                    Program.Log($"open dyn direct '{name}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                    await EnsureAppVisibleAsync(name, ct).ConfigureAwait(false);
                    Overlay.I?.Log("opened " + name, sw.Elapsed.TotalMilliseconds, true);
                    AnnotationBoard.I?.ShowResponse("Opened " + name);
                    AgentLoop.RecordTurn("open " + name, "Opened " + name);
                    Overlay.I?.Flash();
                    if (SpeedMode) Speak("done", true, ct);
                    return;
                }
            }
            Program.Log($"open dyn '{name}' -> '' ok=False ({sw.Elapsed.TotalMilliseconds:0} ms)");
            Program.Log($"open dyn fallback '{name}' -> agent (skipLocalOpen) ({sw.Elapsed.TotalMilliseconds:0} ms)");
            await DoAgentTask("open " + name, ct, skipLocalOpen: true).ConfigureAwait(false);
            return;
        }
        bool ok = false;
        string matched = "";
        if (name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2)
            ok = Actions.OpenAppDynamic(name, out matched);
        ct.ThrowIfCancellationRequested();
        Program.Log($"open dyn '{name}' -> '{matched}' ok={ok} ({sw.Elapsed.TotalMilliseconds:0} ms)");
        string label2 = string.IsNullOrWhiteSpace(matched) ? name : matched;
        if (!ok)
        {
            // Fall back to visual AgentLoop without retrying StartApps on Turn 0.
            Program.Log($"open dyn fallback '{name}' -> agent (skipLocalOpen) ({sw.Elapsed.TotalMilliseconds:0} ms)");
            await DoAgentTask("open " + name, ct, skipLocalOpen: true).ConfigureAwait(false);
            return;
        }
        await EnsureAppVisibleAsync(label2, ct).ConfigureAwait(false);
        Overlay.I?.Log("opened " + label2, sw.Elapsed.TotalMilliseconds, true);
        AnnotationBoard.I?.ShowResponse("Opened " + label2);
        AgentLoop.RecordTurn("open " + name, "Opened " + label2);
        Overlay.I?.Flash();
        if (SpeedMode) Speak("done", true, ct);
    }

    internal static string StripTrailingFiller(string s)
    {
        string r = (s ?? "").Trim().TrimEnd('.', '!', '?', ',', ' ');
        if (r.Length < 3) return r;
        int lastSpace = r.LastIndexOf(' ');
        if (lastSpace < 0) return r;
        ReadOnlySpan<char> last = r.AsSpan(lastSpace + 1);
        // Fast negative check: only run the regex when the final word can be part of a filler phrase.
        if (!(last.Equals("too".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("also".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("please".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("pls".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("now".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("already".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("thanks".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("either".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("quick".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("well".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("me".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
              last.Equals("you".AsSpan(), StringComparison.OrdinalIgnoreCase))) return r;
        r = TrailingFillerRx.Replace(r, "");
        return r.Trim().TrimEnd('.', '!', '?', ',', ' ');
    }

    async Task DoCloseSmartAsync(string name, string rawGoal, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        if (DryRunPreview("close", name)) return;
        IntPtr fg = Actions.ForegroundWindow();
        if (!Actions.IsBrowserProcessName(name) && Actions.IsBrowserWindow(fg) &&
            UiaBridge.CloseBrowserTabByName(name, fg, out string fgClosedTab))
        {
            string tabMsg = "Closed tab: " + Clip(fgClosedTab);
            Program.Log($"close smart fg-tab '{name}' -> '{Clip(fgClosedTab)}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
            Overlay.I?.Log(tabMsg, sw.Elapsed.TotalMilliseconds, true);
            AnnotationBoard.I?.ShowResponse(tabMsg);
            AgentLoop.RecordTurn(rawGoal, tabMsg);
            Overlay.I?.Flash();
            if (SpeedMode) Speak("done", true, ct);
            return;
        }
        var (count, matched) = Actions.KillApp(name, false);
        if (count > 0)
        {
            string msg = $"Closed {matched}" + (count > 1 ? $" ({count} processes)" : "");
            Overlay.I?.Log(msg, sw.Elapsed.TotalMilliseconds, true);
            AnnotationBoard.I?.ShowResponse(msg);
            AgentLoop.RecordTurn(rawGoal, msg);
            Overlay.I?.Flash();
            if (SpeedMode) Speak("done", true, ct);
            return;
        }
        if (!Actions.IsBrowserProcessName(name) &&
            UiaBridge.CloseAnyBrowserTabByName(name, fg, out string anyClosedTab))
        {
            string tabMsg = "Closed tab: " + Clip(anyClosedTab);
            Program.Log($"close smart any-tab '{name}' -> '{Clip(anyClosedTab)}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
            Overlay.I?.Log(tabMsg, sw.Elapsed.TotalMilliseconds, true);
            AnnotationBoard.I?.ShowResponse(tabMsg);
            AgentLoop.RecordTurn(rawGoal, tabMsg);
            Overlay.I?.Flash();
            if (SpeedMode) Speak("done", true, ct);
            return;
        }
        if (CdpBrowserClient.Enabled && !Actions.IsBrowserProcessName(name))
        {
            string cdpClosed = await TryCloseCdpTabByNameAsync(name, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(cdpClosed))
            {
                string tabMsg = "Closed tab: " + Clip(cdpClosed);
                Program.Log($"close smart cdp-tab '{name}' -> '{Clip(cdpClosed)}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                Overlay.I?.Log(tabMsg, sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse(tabMsg);
                AgentLoop.RecordTurn(rawGoal, tabMsg);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
        }
        // Couldn't match by UIA tab name or process — look visually on screen instead of saying "couldn't find running".
        Program.Log($"close smart visual fallback '{name}' -> agent");
        await DoAgentTask(rawGoal, ct).ConfigureAwait(false);
    }

    static async Task<string> TryCloseCdpTabByNameAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        int port = CdpBrowserClient.ConfiguredPort;
        var tabs = await CdpBrowserClient.Shared.ListTabsAsync(port, ct).ConfigureAwait(false);
        if (tabs.Count == 0) return null;
        CdpTabInfo best = null;
        int bestScore = 0, secondScore = 0;
        foreach (var tab in tabs)
        {
            int sc = UiaBridge.ScoreTabTitleMatch(tab.Title, query);
            if (sc <= 0) continue;
            if (sc > bestScore) { secondScore = bestScore; bestScore = sc; best = tab; }
            else if (sc > secondScore) secondScore = sc;
        }
        if (best == null || bestScore < 60 || (bestScore < 100 && bestScore - secondScore < 10)) return null;
        return await CdpBrowserClient.Shared.CloseTabAsync(port, best.Id, ct).ConfigureAwait(false) ? best.Title : null;
    }

    void DoKillApp(string name, bool force, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        if (DryRunPreview(force ? "kill" : "close", name)) return;
        var (count, matched) = Actions.KillApp(name, force);
        string msg = count > 0
            ? $"{(force ? "Killed" : "Closed")} {matched}" + (count > 1 ? $" ({count} processes)" : "")
            : $"Couldn't find \"{name}\" running.";
        if (count <= 0) ConversationContext.Remember("fail", (force ? "kill " : "close ") + name);
        Overlay.I?.Log(msg, sw.Elapsed.TotalMilliseconds, count > 0);
        AnnotationBoard.I?.ShowResponse(msg);
        AgentLoop.RecordTurn((force ? "kill " : "close ") + name, msg);
        Overlay.I?.Flash();
        if (count > 0 && SpeedMode) Speak("done", true, ct);
    }

    async Task DoFocusAppAsync(string name, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        if (DryRunPreview("focus", name)) return;
        bool ok = Actions.FocusWindowByName(name);
        if (!ok && Actions.ForegroundWindowOverride == null)
            ok = UiaBridge.FocusAnyBrowserTabByName(name, Actions.ForegroundWindow(), out _);
        if (!ok && Actions.ForegroundWindowOverride == null)
            ok = await UiaBridge.ClickShellTargetAsync(name, ct).ConfigureAwait(false);
        string msg = ok ? "Switched to " + name : $"Couldn't find \"{name}\" open.";
        if (!ok) ConversationContext.Remember("fail", "switch to " + name);
        Overlay.I?.Log(msg, sw.Elapsed.TotalMilliseconds, ok);
        AnnotationBoard.I?.ShowResponse(msg);
        AgentLoop.RecordTurn("switch to " + name, msg);
        Overlay.I?.Flash();
    }

    void ShowControl(IntPtr before, string target, string label, CancellationToken ct)
    {
        IntPtr fg = Actions.ForegroundWindow();
        for (int i = 0; i < 10; i++)
        {
            if (fg != IntPtr.Zero && fg != before && !Actions.WindowMatches(fg, "feather", "feather")) break;
            if (ct.WaitHandle.WaitOne(45)) throw new OperationCanceledException(ct);
            fg = Actions.ForegroundWindow();
        }
        if (fg == IntPtr.Zero || fg == before || Actions.WindowMatches(fg, "feather", "feather")) return;
        if (!Actions.WindowRect(fg, out var r)) return;
        int x = r.Left + Math.Min(140, Math.Max(24, (r.Right - r.Left) / 4));
        int y = r.Top + 18;
        Actions.GlideTo(x, y, SpeedMode ? 35 : 90, ct);
        Actions.ClickAt(x, y, false, 0, ct);
        Overlay.I?.Annotate(x, y);
    }

    void DoOpenUrl(string url, string label, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        if (DryRunPreview("open", label + " -> " + url)) return;
        IntPtr before = Actions.ForegroundWindow();
        bool ok = Actions.OpenTarget(url);
        ct.ThrowIfCancellationRequested();
        if (!ok) ConversationContext.Remember("fail", "open " + label);
        Overlay.I?.Log((ok ? "opened " : "couldn't open ") + label, sw.Elapsed.TotalMilliseconds, ok);
        AnnotationBoard.I?.ShowResponse((ok ? "Opened " : "Couldn't open ") + label);
        AgentLoop.RecordTurn("open " + label, (ok ? "Opened " : "Couldn't open ") + label);
        Overlay.I?.Flash();
        if (ok && SpeedMode) Speak("done", true, ct);
    }

    void DoQuick(string label, Action<CancellationToken> action, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        action(ct);
        ct.ThrowIfCancellationRequested();
        if (Actions.ForegroundWindowOverride == null)
        {
            AgentLoop.RecordTurn(label, "Done: " + label);
            Program.Log($"quick {label} fg='{Clip(Actions.WindowTitle(Actions.ForegroundWindow()))}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
        }
        Overlay.I?.Log(label, sw.Elapsed.TotalMilliseconds, true);
        Overlay.I?.Flash();
    }

    bool WasOpenedThisUtterance(string resolved)
    {
        lock (gate) return utteranceKeys.Contains("open:" + resolved);
    }

    void DoOpenAndType(string resolved, string text, CancellationToken ct, bool alreadyOpen = false)
    {
        var sw = Stopwatch.StartNew();
        string[] parts = resolved.Split('|', 2);
        string label = parts.Length > 1 ? parts[0] : resolved;
        string target = parts.Length > 1 ? parts[1] : resolved;
        ct.ThrowIfCancellationRequested();
        if (DryRunPreview("type", label + " <- " + text)) return;
        if (!alreadyOpen)
        {
            bool ok = Actions.OpenTarget(target);
            if (!ok)
            {
                Overlay.I?.Log("couldn't open " + label, sw.Elapsed.TotalMilliseconds, false);
                AnnotationBoard.I?.ShowResponse("Couldn't open " + label + ".");
                Speak("couldn't open " + label, SpeedMode, ct);
                return;
            }
        }
        bool focused = Actions.OpenTargetOverride != null;
        for (int i = 0; !focused && i < 40; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (Actions.WindowMatches(Actions.ForegroundWindow(), target, label)) { focused = true; break; }
            if (ct.WaitHandle.WaitOne(60)) throw new OperationCanceledException(ct);
        }
        if (!focused)
        {
            Overlay.I?.Log("opened " + label + " but couldn't confirm its window", sw.Elapsed.TotalMilliseconds, false);
            AnnotationBoard.I?.ShowResponse("Opened " + label + ", but I couldn't confirm its window, so I didn't type.");
            Speak("opened " + label + " but couldn't confirm its window", SpeedMode, ct);
            return;
        }
        if (Actions.OpenTargetOverride == null && ct.WaitHandle.WaitOne(140)) throw new OperationCanceledException(ct);
        ct.ThrowIfCancellationRequested();
        if (Actions.OpenTargetOverride == null && Actions.WindowRect(Actions.ForegroundWindow(), out var wr))
        {
            int cx = wr.Left + (wr.Right - wr.Left) / 2, cy = wr.Top + (wr.Bottom - wr.Top) / 2;
            Actions.GlideTo(cx, cy, SpeedMode ? 35 : 85, ct);
            Actions.ClickAt(cx, cy, false, 0, ct);
            Overlay.I?.Annotate(cx, cy);
        }
        Actions.TypeText(text, 0, ct);
        ct.ThrowIfCancellationRequested();
        Overlay.I?.Log("typed in " + label, sw.Elapsed.TotalMilliseconds, true);
        Overlay.I?.Heard("Typed in " + label + ": " + text, true);
        AnnotationBoard.I?.ShowResponse("Typed in " + label + ": " + text);
        AgentLoop.RecordTurn($"type {text} in {label}", "Typed in " + label);
        Overlay.I?.Flash();
        if (SpeedMode) Speak("done", true, ct);
    }

    // Executes a pure "go back" / "undo" follow-up locally instead of sending it to the Live model:
    // previous window, drawing undo, task journal (restores the pre-task app), then in-browser back / Ctrl+Z.
    bool TryHandleFollowUpBackUndo(string rawText, string t, bool direct)
    {
        bool isBack = BackCommandRx.IsMatch(t);
        bool isUndo = UndoRx.IsMatch(t);
        if (!isBack && !isUndo) return false;
        bool explicitInPage = isBack && BackInPageRx.IsMatch(t);
        if (isBack && !explicitInPage && Actions.ForegroundWindowOverride == null && Actions.TryGoBackToPreviousWindow(out string prevTitle))
        {
            MarkLocalAction();
            string backLabel = string.IsNullOrWhiteSpace(prevTitle) ? "previous window" : Clip(prevTitle);
            Program.Log($"follow-up go back -> prev window '{backLabel}'");
            Overlay.I?.Log("back " + backLabel, 0, true);
            AnnotationBoard.I?.ShowResponse("Back to " + backLabel);
            AgentLoop.RecordTurn(rawText, "Back to " + backLabel);
            Overlay.I?.Flash();
            return true;
        }
        if (isUndo && TryUndoDrawing(out string drawingMsg))
        {
            MarkLocalAction();
            AgentLoop.RecordTurn(rawText, drawingMsg);
            AnnotationBoard.I?.ShowResponse(drawingMsg);
            return true;
        }
        // After a task that navigated away (minimized the user's app, looped browser tabs), the journal
        // restores the window that was foreground when that task began.
        if (!explicitInPage && Actions.ForegroundWindowOverride == null && AgentLoop.HasRecentTurn(30_000))
        {
            var (ok, msg) = ActionJournal.TryUndoLast();
            if (ok)
            {
                MarkLocalAction();
                Program.Log("follow-up back/undo -> journal: " + msg);
                Overlay.I?.Log(msg, 0, true);
                AnnotationBoard.I?.ShowResponse(msg);
                AgentLoop.RecordTurn(rawText, msg);
                Overlay.I?.Flash();
                return true;
            }
        }
        bool inBrowserNow = Actions.ForegroundWindowOverride != null || Actions.IsBrowserWindow(Actions.ForegroundWindow());
        if (isBack && inBrowserNow)
        {
            RememberInstant("key:back", "go back", _ => Actions.PressKey("alt+left"));
            FireQuick("key:back", "go back", _ => Actions.PressKey("alt+left"), direct);
            return true;
        }
        if (isUndo)
        {
            FireQuick("key:undo", "undo", _ => Actions.Chord(0x11, 0x5A), direct);
            AgentLoop.RecordTurn(rawText, "Undid the last action.");
            AnnotationBoard.I?.ShowResponse("Undid that.");
            return true;
        }
        return isBack;
    }

    internal void StartAgentFromLive(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return;
        MarkLocalAction();
        Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct: true);
    }

    internal static bool TryExtractArrowSequence(string raw, out string[] keys)
    {
        keys = [];
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (!trimmed.Contains("left", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("less", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("right", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("up", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("down", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("enter", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("space", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("esc", StringComparison.OrdinalIgnoreCase)) return false;
        string s = trimmed.ToLowerInvariant();
        s = ArrowLeadRx.Replace(s, "");
        var mLead = ArrowLeadMatchRx.Match(s);
        bool hasLead = mLead.Success;
        string body = hasLead ? mLead.Groups[1].Value : s;
        body = ArrowPunctRx.Replace(body, " ");
        body = ArrowFillerRx.Replace(body, " ");
        body = WhitespaceRx.Replace(body, " ").Trim();
        if (body.Length == 0) return false;
        string[] parts = body.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Length > 12) return false;
        if (!hasLead && parts.Length < 2) return false;
        var outKeys = new List<string>(parts.Length);
        foreach (string p in parts)
        {
            string k = p switch
            {
                "left" or "less" => "left",
                "right" => "right",
                "up" => "up",
                "down" => "down",
                "enter" => hasLead ? "enter" : null,
                "space" => hasLead ? "space" : null,
                "esc" or "escape" => hasLead ? "esc" : null,
                _ => null
            };
            if (k == null) return false;
            outKeys.Add(k);
        }
        // Only treat "less" as ASR slip for "left" when preceded by "follow my instructions" or paired with real arrow words.
        if (parts.All(p => p == "less") && !FollowInstructionsRx.IsMatch(raw))
            return false;
        keys = outKeys.ToArray();
        return keys.Length > 0;
    }

    static bool IsFastMediaCandidate(string s) =>
        s.StartsWith("skip", StringComparison.Ordinal) ||
        s.StartsWith("next", StringComparison.Ordinal) ||
        s.StartsWith("prev", StringComparison.Ordinal) ||
        s.StartsWith("last", StringComparison.Ordinal) ||
        s.StartsWith("rewind", StringComparison.Ordinal) ||
        s.StartsWith("jump", StringComparison.Ordinal) ||
        s.StartsWith("seek", StringComparison.Ordinal) ||
        s.StartsWith("fast", StringComparison.Ordinal) ||
        s.StartsWith("go ", StringComparison.Ordinal) ||
        s.StartsWith("move", StringComparison.Ordinal) ||
        s.StartsWith("advance", StringComparison.Ordinal);

    bool TryHandleFastMedia(string raw, NormalizedText n, int start, int end, bool direct)
    {
        if (start >= end) return false;
        char c0 = n.Text[start];
        if (c0 != 's' && c0 != 'n' && c0 != 'p' && c0 != 'l' && c0 != 'r' && c0 != 'j' && c0 != 'f' && c0 != 'g' && c0 != 'm' && c0 != 'a') return false;
        string probe = Segment(n, start, end).TrimStart();
        if (probe.Length == 0 || !IsFastMediaCandidate(probe)) return false;
        int fastEnd = end;
        bool fastSpeed = TryStripSpeedSuffix(n, start, ref fastEnd);
        string t = StripTrailingFiller(Segment(n, start, fastEnd).TrimEnd('.', '!', '?', ',').Trim());
        if (t.Length == 0) return false;
        if (MediaNextRx.IsMatch(t))
        {
            ApplySpeed(fastSpeed, true, direct);
            FireQuick("media:next", "next track", _ => Actions.MediaNext(), direct);
            return true;
        }
        if (MediaPrevRx.IsMatch(t))
        {
            ApplySpeed(fastSpeed, true, direct);
            FireQuick("media:prev", "previous track", _ => Actions.MediaPrev(), direct);
            return true;
        }
        if (TryExtractSeekSpec(t, out double? ratio, out TimeSpan? abs, out TimeSpan? delta))
        {
            ApplySpeed(fastSpeed, true, direct);
            FireSeek(raw, t, direct, ratio, abs, delta);
            return true;
        }
        return false;
    }

    void FireSeek(string rawText, string tText, bool direct, double? seekRatio, TimeSpan? seekAbs, TimeSpan? seekDelta)
    {
        bool inBrowser = Actions.ForegroundWindowOverride != null || Actions.IsBrowserWindow(Actions.ForegroundWindow());
        Fire("media:seek", async ct =>
        {
            if (Actions.ForegroundWindowOverride == null)
            {
                var (ok, msg) = seekRatio.HasValue
                    ? await MediaBridge.TrySeekRatioAsync(seekRatio.Value, null, ct).ConfigureAwait(false)
                    : seekAbs.HasValue
                        ? await MediaBridge.TrySeekAbsoluteAsync(seekAbs.Value, null, ct).ConfigureAwait(false)
                        : await MediaBridge.TrySeekDeltaAsync(seekDelta.Value, null, ct).ConfigureAwait(false);
                if (ok)
                {
                    WorldState.RecordTransition(msg);
                    WorldState.RecordMediaState(msg);
                    ConversationContext.Remember("media", msg);
                    AgentLoop.RecordTurn(rawText.Trim(), msg);
                    AnnotationBoard.I?.ShowResponse(msg);
                    return;
                }
            }
            if (inBrowser && IsLikelyMediaWindow(Actions.WindowTitle(Actions.ForegroundWindow())) && TryExtractSeekDigit(tText, out char seekDigit))
            {
                Actions.PressKey(seekDigit.ToString());
                string msg = $"Skipped to {(seekDigit - '0') * 10}%.";
                AgentLoop.RecordTurn(rawText.Trim(), msg);
                AnnotationBoard.I?.ShowResponse(msg);
            }
            else
            {
                await DoAgentTask(rawText.Trim(), ct).ConfigureAwait(false);
            }
        }, direct);
    }

    static bool HasSeekVerbPrefix(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        return (s.StartsWith("skip", StringComparison.OrdinalIgnoreCase) && (s.Length == 4 || char.IsWhiteSpace(s[4]))) ||
               (s.StartsWith("jump", StringComparison.OrdinalIgnoreCase) && (s.Length == 4 || char.IsWhiteSpace(s[4]))) ||
               (s.StartsWith("seek", StringComparison.OrdinalIgnoreCase) && (s.Length == 4 || char.IsWhiteSpace(s[4]))) ||
               (s.StartsWith("go", StringComparison.OrdinalIgnoreCase) && (s.Length == 2 || char.IsWhiteSpace(s[2]))) ||
               (s.StartsWith("move", StringComparison.OrdinalIgnoreCase) && (s.Length == 4 || char.IsWhiteSpace(s[4]))) ||
               (s.StartsWith("rewind", StringComparison.OrdinalIgnoreCase) && (s.Length == 6 || char.IsWhiteSpace(s[6]))) ||
               (s.StartsWith("fast", StringComparison.OrdinalIgnoreCase) && (s.Length == 4 || char.IsWhiteSpace(s[4]))) ||
               (s.StartsWith("advance", StringComparison.OrdinalIgnoreCase) && (s.Length == 7 || char.IsWhiteSpace(s[7])));
    }

    static int ParseDeltaCount(string raw) =>
        int.TryParse(raw, out int n) ? n : raw is "a" or "an" or "one" ? 1 : 0;

    internal static bool TryExtractSeekSpec(string raw, out double? ratio, out TimeSpan? abs, out TimeSpan? delta)
    {
        ratio = null; abs = null; delta = null;
        string trimmed = (raw ?? "").Trim().TrimEnd('.', '!', '?');
        if (trimmed.Length == 0 || !HasSeekVerbPrefix(trimmed)) return false;
        string s = trimmed.ToLowerInvariant();
        if (SeekHalfwayRx.IsMatch(s))
        {
            ratio = 0.5;
            return true;
        }
        if (SeekEndRx.IsMatch(s))
        {
            ratio = 1.0;
            return true;
        }
        if (SeekStartRx.IsMatch(s))
        {
            ratio = 0.0;
            return true;
        }
        var mAbsSec = SeekAbsSecondsRx.Match(s);
        if (mAbsSec.Success && int.TryParse(mAbsSec.Groups[1].Value, out int absN) && absN >= 0 && absN <= 86400)
        {
            bool isMin = mAbsSec.Groups[2].Value.StartsWith('m');
            abs = isMin ? TimeSpan.FromMinutes(absN) : TimeSpan.FromSeconds(absN);
            return true;
        }
        var mSkipDelta = SeekDeltaShortRx.Match(s);
        if (mSkipDelta.Success)
        {
            int skipN = ParseDeltaCount(mSkipDelta.Groups[1].Value);
            if (skipN > 0 && skipN <= 600)
            {
                bool isMin = mSkipDelta.Groups[2].Value.StartsWith('m');
                delta = isMin ? TimeSpan.FromMinutes(skipN) : TimeSpan.FromSeconds(skipN);
                return true;
            }
        }
        var mPct = SeekPercentRx.Match(s);
        if (mPct.Success && int.TryParse(mPct.Groups[1].Value, out int pct) && pct >= 0 && pct <= 99)
        {
            ratio = pct / 100.0;
            return true;
        }
        var mMmSs = SeekTimestampRx.Match(s);
        if (mMmSs.Success)
        {
            int a = int.Parse(mMmSs.Groups[1].Value), b = int.Parse(mMmSs.Groups[2].Value);
            if (mMmSs.Groups[3].Success)
            {
                int c = int.Parse(mMmSs.Groups[3].Value);
                if (b >= 60 || c >= 60) return false;
                abs = new TimeSpan(a, b, c);
            }
            else
            {
                if (b >= 60) return false;
                abs = new TimeSpan(0, a, b);
            }
            return true;
        }
        var mDelta = SeekDeltaLongRx.Match(s);
        if (mDelta.Success)
        {
            int n = ParseDeltaCount(mDelta.Groups[2].Value);
            if (n > 0 && n <= 600)
            {
                bool back = mDelta.Groups[1].Value.StartsWith("rew") || mDelta.Groups[1].Value.Contains("back");
                bool isMin = mDelta.Groups[3].Value.StartsWith('m');
                var span = isMin ? TimeSpan.FromMinutes(n) : TimeSpan.FromSeconds(n);
                delta = back ? -span : span;
                return true;
            }
        }
        return false;
    }

    internal static bool TryExtractSeekDigit(string raw, out char digit)
    {
        digit = '\0';
        string s = (raw ?? "").Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
        if (s.Length == 0 || !HasSeekVerbPrefix(s)) return false;
        if (SeekHalfwayRx.IsMatch(s))
        {
            digit = '5';
            return true;
        }
        if (SeekEndRx.IsMatch(s))
        {
            digit = '9';
            return true;
        }
        if (SeekStartRx.IsMatch(s))
        {
            digit = '0';
            return true;
        }
        var mPct = SeekPercentRx.Match(s);
        if (mPct.Success && int.TryParse(mPct.Groups[1].Value, out int pct) && pct >= 0 && pct <= 95)
        {
            digit = (char)('0' + Math.Clamp((int)Math.Round(pct / 10.0), 0, 9));
            return true;
        }
        return false;
    }

    internal static bool TryFocusDirectTarget(string query, IntPtr preferredFg, out string focusedTitle, out bool isTab)
    {
        focusedTitle = "";
        isTab = false;
        if (Actions.IsDryRun || string.IsNullOrWhiteSpace(query)) return false;
        string clean = CleanAppArg(query);
        bool preferWindow = clean.Length >= 2 && Actions.IsBrowserProcessName(clean);
        if (preferWindow && Actions.FocusWindowByName(clean))
        {
            focusedTitle = Actions.WindowTitle(Actions.ForegroundWindow());
            if (string.IsNullOrWhiteSpace(focusedTitle)) focusedTitle = clean;
            ConversationContext.Remember("app", focusedTitle);
            ConversationContext.Remember("task", "switch to " + focusedTitle);
            return true;
        }
        if (UiaBridge.FocusAnyBrowserTabByName(query, preferredFg, out focusedTitle))
        {
            isTab = true;
            ConversationContext.Remember("tab", focusedTitle);
            ConversationContext.Remember("task", "switch to " + focusedTitle);
            return true;
        }
        if (clean.Length >= 2 && !preferWindow && Actions.FocusWindowByName(clean))
        {
            focusedTitle = Actions.WindowTitle(Actions.ForegroundWindow());
            if (string.IsNullOrWhiteSpace(focusedTitle)) focusedTitle = clean;
            ConversationContext.Remember("app", focusedTitle);
            ConversationContext.Remember("task", "switch to " + focusedTitle);
            return true;
        }
        return false;
    }

    internal static bool TryExtractDirectTabSwitch(string raw, out string tabQuery)
    {
        tabQuery = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (raw.IndexOf("go", StringComparison.OrdinalIgnoreCase) < 0 &&
            raw.IndexOf("switch", StringComparison.OrdinalIgnoreCase) < 0 &&
            raw.IndexOf("back", StringComparison.OrdinalIgnoreCase) < 0 &&
            raw.IndexOf("return", StringComparison.OrdinalIgnoreCase) < 0) return false;
        string s = StripTrailingFiller(raw);
        var m = TabSwitchRx.Match(s);
        if (!m.Success) return false;
        string arg = m.Groups[1].Value.Trim();
        if (arg.Length == 0 || arg.Contains('.') || TabSwitchRejectRx.IsMatch(arg))
            return false;
        tabQuery = arg;
        return true;
    }

    static bool IsCorruptedOpenCompound(string rawFull, string normalizedArg)
    {
        string raw = (rawFull ?? "").Trim();
        if (raw.Length == 0) return false;
        if (raw.IndexOf(',') < 0 && raw.IndexOf(';') < 0) return false;
        if (OpenCommaConjunctionRx.IsMatch(raw)) return false;
        string norm = WhitespaceRx.Replace((normalizedArg ?? "").Trim().ToLowerInvariant(), " ");
        if (norm.Length == 0) return true;
        string[] tokens = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length >= 2 && tokens[0] is "it" or "that" or "this" or "them" or "those" or "one" or "something" or "anything" or "the" or "a" or "an" or "uh" or "um")
            return true;
        if (ResolveApp(norm) != null || FuzzyCommands.ResolveApp(norm, Apps) != null) return false;
        if (Actions.ResolveDynamicAppFuzzy(norm) != null) return false;
        if (LooksDomainRx.IsMatch(norm) || norm.Contains('.') || norm.Contains('/') || norm.Contains(':')) return false;
        if (OpenEntityHintRx.IsMatch(norm)) return false;
        return true;
    }

    internal static bool TryExtractDirectOpenApp(string raw, Func<string, string> resolveDynamicApp, out string matchedApp)
    {
        matchedApp = null;
        if (string.IsNullOrWhiteSpace(raw) || resolveDynamicApp == null) return false;
        string s = raw.Trim().TrimEnd('.', '!', '?').Trim();
        var m = DirectOpenAppRx.Match(s);
        if (!m.Success) return false;
        string arg = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
        if (DirectOpenAppRejectRx.IsMatch(arg))
            return false;
        string clean = CleanAppArg(arg);
        if (clean.Length < 4 || clean.Contains('.')) return false;
        matchedApp = resolveDynamicApp(clean);
        return !string.IsNullOrEmpty(matchedApp);
    }

    static readonly Regex SpeedPhraseRx = new(@"\b(?:(?:turn|switch|flip|put)\s+on\s+(?:the\s+)?|(?:use|go|in)\s+)?(?:(?:lightning|lighting)\s+mode|ultra\s*fast(?:\s+mode)?|way\s+faster|in\s+light\s+mode|turbo\s+mode|max(?:imum)?\s+speed|full\s+speed|go\s+(?:super\s+|really\s+|ultra\s+)?fast(?:er|est)?|as\s+fast\s+as\s+(?:you\s+(?:possibly\s+)?can|possible)|fast\s+as\s+(?:you\s+(?:possibly\s+)?can|possible))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool HasSpeedPhrase(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        // Every speed phrase contains one of these stems; skip the regex for ordinary commands.
        if (text.IndexOf("fast", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("light", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("ultra", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("turbo", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("speed", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("way", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("max", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("full", StringComparison.OrdinalIgnoreCase) < 0) return false;
        return SpeedPhraseRx.IsMatch(text);
    }

    // Only question/politeness/mode filler; pronouns and real action words ("do it", "turn it off",
    // "go back") stay out so StripSpeedPhrases never swallows a real command.
    static readonly HashSet<string> SpeedStubWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "can", "could", "would", "will", "should", "you", "please", "kindly", "just", "now",
        "right", "for", "me", "use", "turn", "switch", "set", "put", "make", "flip", "go", "enable",
        "activate", "start", "the", "a", "an", "to", "on", "off", "mode", "in",
        "into", "of", "and", "is", "normal", "regular", "standard", "slow", "speed", "fast",
        "ok", "okay", "alright", "yes", "yeah", "yep", "sure", "thanks", "thank", "fine", "great",
        "cool", "hmm", "uh", "um", "mind"
    };
    static readonly Regex SpeedPureFillerRx = new(@"\b(?:please|kindly|can|could|would|will|you|just|now|right|for|me|the|a|an|to|on|off|it|that|this|mode|and|use|turn|switch|set|put|make|flip|go|into|in|enable|activate|start|of|is|do|back)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex SpeedPurePunctRx = new(@"[^a-z0-9]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>True when a stripped remainder carries no command, only question/politeness/mode filler ("Can you?", "use", "switch to").</summary>
    internal static bool IsMeaninglessSpeedStub(string text)
    {
        string t = WhitespaceRx.Replace((text ?? "").Trim().ToLowerInvariant(), " ");
        if (t.Length == 0) return true;
        foreach (char c in t)
            if (!char.IsLetterOrDigit(c) && c is not ('.' or '!' or '?' or ',' or ' ' or '\t')) return false;
        int words = 0;
        foreach (string w in t.Split(new[] { ' ', ',', '.', '!', '?', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!SpeedStubWords.Contains(w)) return false;
            words++;
        }
        return words > 0;
    }

    /// <summary>
    /// Detects pure speed-mode requests (repeated, embedded, or politely wrapped) such as
    /// "Ultra Fast Mode Can you use ultra fast mode?" or "switch to lightning mode" so they toggle
    /// locally with zero cloud handoff instead of leaving a meaningless stub for the planner.
    /// </summary>
    internal static bool TryHandlePureSpeedRequest(string text, out bool enable)
    {
        enable = true;
        string s = (text ?? "").Trim();
        if (s.Length == 0 || !HasSpeedPhrase(s)) return false;
        string stripped = SpeedPhraseRx.Replace(s, " ");
        string rest = SpeedPureFillerRx.Replace(stripped, " ");
        rest = SpeedPurePunctRx.Replace(rest, " ");
        rest = WhitespaceRx.Replace(rest, " ").Trim();
        if (rest.Length > 0) return false;
        string bare = s.Trim().TrimEnd('.', '!', '?', ',').ToLowerInvariant();
        enable = !(SpeedOffRx.IsMatch(bare) || PureSpeedOffRx.IsMatch(bare) || Regex.IsMatch(bare, @"\b(?:off|normal|regular|standard|slow)\b"));
        return true;
    }

    internal static string CleanSelfCorrectedGoal(string goal)
    {
        string s = (goal ?? "").Trim();
        if (s.Length == 0) return s;
        int firstComma = s.IndexOf(',');
        if (firstComma >= 0 && s.IndexOf(',', firstComma + 1) >= 0)
            s = DoubleCommaRx.Replace(s, ", ");
        // Drop abandoned self-corrected lead verbs like "open,, can you close Discord and snooze?" or "stop, stop, okay play online".
        var m = SelfCorrectedLeadRx.Match(s);
        if (m.Success) s = m.Groups[1].Value.Trim();
        var mStop = SelfCorrectedStopRx.Match(s);
        if (mStop.Success) s = mStop.Groups[1].Value.Trim();
        return s;
    }

    static bool IsPlainForSpeedStrip(string g)
    {
        if (g.Length == 0) return true;
        char c0 = g[0];
        if (char.IsWhiteSpace(c0) || c0 is '.' or '!' or '?' or ',') return false;
        bool prevSpace = false;
        for (int i = 0; i < g.Length; i++)
        {
            char c = g[i];
            if (c is ',' or '!' or '?' or '\t' or '\n' or '\r') return false;
            if (c == ' ')
            {
                if (prevSpace) return false;
                prevSpace = true;
                continue;
            }
            prevSpace = false;
            if (c == '.')
            {
                if (i == 0) return false;
                if (g[i - 1] == ' ') return false;
                if (i + 1 < g.Length && (g[i + 1] == '.' || g[i + 1] == ' ' || g[i + 1] == '\t')) return false;
            }
        }
        string t = g.TrimEnd();
        if (t.Length == 0) return true;
        // SpeedConnectorRx matches connector tokens at a word boundary followed by punctuation or end.
        // Plain input only allows '.', so scan word tokens once instead of running the regex.
        int firstWordStart = 0;
        int firstWordEnd = 0;
        int wordIndex = 0;
        int nextWordStart = -1;
        for (int i = 0; i < t.Length;)
        {
            char c = t[i];
            if (!char.IsLetter(c)) { i++; continue; }
            int j = i + 1;
            while (j < t.Length && char.IsLetter(t[j])) j++;
            int wl = j - i;
            ReadOnlySpan<char> word = t.AsSpan(i, wl);
            bool isConnector =
                (wl == 2 && word.Equals("in".AsSpan(), StringComparison.OrdinalIgnoreCase)) ||
                (wl == 3 && word.Equals("and".AsSpan(), StringComparison.OrdinalIgnoreCase)) ||
                (wl == 4 && (word.Equals("with".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                             word.Equals("using".AsSpan(), StringComparison.OrdinalIgnoreCase)));
            if (isConnector && (j == t.Length || t[j] == '.')) return false;
            if (wordIndex == 0) { firstWordStart = i; firstWordEnd = j; }
            else if (wordIndex == 1) nextWordStart = i;
            wordIndex++;
            i = j;
        }
        // SpeedLeadAfterSentenceRx strips a leading use/yes/ok phrase (optionally after can/could/would you).
        if (firstWordEnd > firstWordStart)
        {
            bool IsLeadWord(ReadOnlySpan<char> w) =>
                w.Equals("use".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                w.Equals("yes".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                w.Equals("yeah".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                w.Equals("yep".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                w.Equals("ok".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                w.Equals("okay".AsSpan(), StringComparison.OrdinalIgnoreCase);
            ReadOnlySpan<char> firstWord = t.AsSpan(firstWordStart, firstWordEnd - firstWordStart);
            bool firstIsLead = IsLeadWord(firstWord);
            if (!firstIsLead && nextWordStart >= 0 &&
                (firstWord.Equals("can".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 firstWord.Equals("could".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                 firstWord.Equals("would".AsSpan(), StringComparison.OrdinalIgnoreCase)))
            {
                int ne = nextWordStart;
                while (ne < t.Length && char.IsLetter(t[ne])) ne++;
                if (t.AsSpan(nextWordStart, ne - nextWordStart).Equals("you".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    int k = ne;
                    while (k < t.Length && !char.IsLetter(t[k])) k++;
                    if (k < t.Length)
                    {
                        int ke = k;
                        while (ke < t.Length && char.IsLetter(t[ke])) ke++;
                        firstIsLead = IsLeadWord(t.AsSpan(k, ke - k));
                    }
                }
            }
            if (firstIsLead) return false;
        }
        return true;
    }

    internal static string StripSpeedPhrases(string goal)
    {
        string g = goal ?? "";
        bool hadSpeed = HasSpeedPhrase(g);
        if (!hadSpeed && IsPlainForSpeedStrip(g))
        {
            string plain = CleanSelfCorrectedGoal(g.Trim());
            return plain.Length > 0 ? plain : CleanSelfCorrectedGoal(g.Trim());
        }
        string s = SpeedPhraseRx.Replace(g, " ");
        s = SpeedConnectorRx.Replace(s, "$1");
        s = SpaceBeforePunctRx.Replace(s, "$1");
        s = SpeedLeadAfterSentenceRx.Replace(s, " ");
        s = MultiSentencePunctRx.Replace(s, ". ");
        s = WhitespaceRx.Replace(s, " ").Trim().TrimStart('.', '!', '?', ',', ' ').Trim(',', ' ');
        s = CleanSelfCorrectedGoal(s);
        // Never leave a meaningless stub like "Can you?" / "use" / "switch to" after stripping speed phrases.
        if (hadSpeed && (s.Length == 0 || IsMeaninglessSpeedStub(s))) return "";
        return s.Length > 0 ? s : CleanSelfCorrectedGoal(g.Trim());
    }

    async Task DoAgentTask(string goal, CancellationToken ct, bool skipLocalOpen = false)
    {
        var sw = Stopwatch.StartNew();
        // Goals reaching the agent directly (e.g. Live handoff) still get duplicate-clause / stutter cleanup.
        goal = FuzzyCommands.CleanDisfluencies(goal ?? "");
        if (goal.Length == 0) return;
        bool fastPhrase = HasSpeedPhrase(goal);
        if (fastPhrase && !SpeedMode) EnableSpeed(true, true);
        bool fastNow = SpeedMode || fastPhrase;
        string rawGoal = goal;
        goal = StripSpeedPhrases(goal);
        if (goal.Length == 0 || (fastPhrase && IsMeaninglessSpeedStub(goal)))
        {
            // Pure speed request with no actionable command left: toggle locally, never hand a stub to the planner.
            if (fastPhrase && !SpeedMode) EnableSpeed(true, true);
            return;
        }
        if (fastPhrase && AgentLoop.IsIncompleteCommand(goal))
            goal = rawGoal;
        string executedGoal = goal;
        string outcome = await AgentLoop.RunAsync(goal, fastNow, ct, skipLocalOpen).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (LooksLikeFailureOutcome(outcome)) ConversationContext.Remember("fail", executedGoal);
        else ConversationContext.Remember("task", executedGoal);
        Overlay.I?.Log(outcome, sw.Elapsed.TotalMilliseconds, true);
        if (AnnotationBoard.I == null) Overlay.I?.Heard(outcome, true);
        AnnotationBoard.I?.ShowResponse(outcome);
        Speak(outcome, SpeedMode, ct);
    }

    async Task DoClick(string target, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        if (Actions.IsDryRun)
        {
            string dry = "[dry-run] click: " + Clip(PrivacyRedactor.RedactText(target ?? ""), 80);
            Program.Log(dry);
            Overlay.I?.Log("dry-run click", 0, true);
            AnnotationBoard.I?.ShowResponse(dry);
            return;
        }
        Overlay.I?.Log("looking...", 0, true);
        IntPtr foreground = Actions.ForegroundWindow();
        ct.ThrowIfCancellationRequested();
        // If user asked to click a known desktop/taskbar app ("click on brave browser"), check Taskbar/Desktop FIRST
        // so a random foreground tab mentioning the app name never hijacks the click.
        string appArg = CleanAppArg(target);
        // Check built-in apps first, then dynamic fuzzy matching against live open windows / StartApps (e.g. "healing" -> "helium").
        string resolvedApp = !UiaBridge.IsHighRisk(target) ? (ResolveApp(appArg) ?? FuzzyCommands.ResolveApp(appArg, Apps)) : null;
        string dynamicFuzzyLabel = resolvedApp == null && !UiaBridge.IsHighRisk(target)
            ? Actions.ResolveDynamicAppFuzzy(appArg)
            : null;
        if (!AgentLoop.IsSelfTestProcess && Actions.ForegroundWindowOverride == null && Actions.ClickAtOverride == null &&
            foreground != IntPtr.Zero && !PrivacyAppPolicy.IsForegroundSensitive(foreground) &&
            resolvedApp == null && dynamicFuzzyLabel == null && !UiaBridge.IsHighRisk(target) && (target ?? "").Trim().Length >= 2)
        {
            try
            {
                if (await UiaBridge.TryBackgroundInvokeAsync(foreground, target, ct).ConfigureAwait(false))
                {
                    Program.Log($"DoClick '{target}' [background-invoke] in {sw.Elapsed.TotalMilliseconds:0} ms");
                    Overlay.I?.Log("clicked " + Clip(target), sw.Elapsed.TotalMilliseconds, true);
                    AnnotationBoard.I?.ShowResponse("Clicked " + target);
                    AgentLoop.RecordTurn("click " + target, "Clicked " + target);
                    Overlay.I?.Flash();
                    if (SpeedMode) Speak("done", true, ct);
                    return;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        if (resolvedApp != null && Actions.ForegroundWindowOverride == null && Actions.OpenTargetOverride == null)
        {
            string appLabel = resolvedApp.Split('|')[0];
            if (await UiaBridge.ClickShellTargetAsync(appLabel, ct).ConfigureAwait(false))
            {
                var cursor = Actions.Cursor();
                Overlay.I?.Annotate(cursor.X, cursor.Y);
                Overlay.I?.Log("clicked " + Clip(appLabel), sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Done — switched to " + appLabel + ".");
                AgentLoop.RecordTurn("click " + appLabel, "Clicked " + appLabel);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
        }
        if (dynamicFuzzyLabel != null && Actions.ForegroundWindowOverride == null && Actions.OpenTargetOverride == null)
        {
            if (await UiaBridge.ClickShellTargetAsync(dynamicFuzzyLabel, ct).ConfigureAwait(false))
            {
                var cursor = Actions.Cursor();
                Overlay.I?.Annotate(cursor.X, cursor.Y);
                Overlay.I?.Log("clicked " + Clip(dynamicFuzzyLabel), sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Switched to " + dynamicFuzzyLabel + ".");
                AgentLoop.RecordTurn("click " + dynamicFuzzyLabel, "Clicked " + dynamicFuzzyLabel);
                Overlay.I?.Flash();
                return;
            }
        }
        try
        {
            if (await AccessibleTarget.TryInvokeAsync(foreground, target, ct).ConfigureAwait(false))
            {
                var cursor = Actions.Cursor();
                Program.Log($"DoClick '{target}' [accessible-invoke] in {sw.Elapsed.TotalMilliseconds:0} ms");
                Overlay.I?.Annotate(cursor.X, cursor.Y);
                Overlay.I?.Log("invoked " + Clip(target), sw.Elapsed.TotalMilliseconds, true);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
        }
        catch (AccessibleTarget.UncertainInvokeException)
        {
            Overlay.I?.Log("accessibility invoke uncertain — fallback suppressed", sw.Elapsed.TotalMilliseconds, false);
            return;
        }
        // Try broader foreground UIA controls (tabs, links, menu/list items) and shell (taskbar/desktop icons).
        if (Actions.ForegroundWindowOverride == null)
        {
            if (await UiaBridge.ClickByNameAsync(foreground, target, ct).ConfigureAwait(false))
            {
                var cursor = Actions.Cursor();
                Overlay.I?.Annotate(cursor.X, cursor.Y);
                Overlay.I?.Log("clicked " + Clip(target), sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Clicked " + target);
                AgentLoop.RecordTurn("click " + target, "Clicked " + target);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
            if (target.Trim().Length >= 3 && !SoundMatch.IsPronounOrBlocked(target) &&
                await UiaBridge.ClickShellTargetAsync(target, ct).ConfigureAwait(false))
            {
                var cursor = Actions.Cursor();
                Overlay.I?.Annotate(cursor.X, cursor.Y);
                Overlay.I?.Log("clicked " + Clip(target), sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Clicked " + target);
                AgentLoop.RecordTurn("click " + target, "Clicked " + target);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
        }
        // Fallback: switch to running window or launch resolved app.
        if (!UiaBridge.IsHighRisk(target))
        {
            if (target.Trim().Length >= 3 && !SoundMatch.IsPronounOrBlocked(target) && Actions.FocusWindowByName(target))
            {
                Overlay.I?.Log("focused " + Clip(target), sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Switched to " + target);
                AgentLoop.RecordTurn("click " + target, "Switched to " + target);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
            if (resolvedApp != null)
            {
                await DoOpenAppAsync(resolvedApp, ct).ConfigureAwait(false);
                return;
            }
            // Fast visual click grounding: OcrSnapper (~15 ms) -> Swooplet Q8_0 (~220 ms) -> Echo (~230 ms) -> Ollama fallback.
            // Never runs under unit-test overrides or on high-risk targets.
            if (Actions.ForegroundWindowOverride == null && Actions.ClickAtOverride == null &&
                (SwoopletClient.IsAvailable || EchoVisionClient.IsAvailable || Model.Online))
            {
                using var shot = Actions.CaptureScreen();
                AgentLoop.DownsampleGrayAndSig64(shot, out byte[] beforeThumb, out byte[] shotSig);
                (int x, int y)? pt = null;
                string gSrc = "ocr";
                string ocrNote = "";
                Rectangle? fgRoi = null;
                if (Actions.WindowRect(foreground, out var wr) && wr.Right - wr.Left > 60 && wr.Bottom - wr.Top > 60)
                {
                    var vsFg = Actions.VirtualScreen;
                    fgRoi = new Rectangle(wr.Left - vsFg.Left, wr.Top - vsFg.Top, wr.Right - wr.Left, wr.Bottom - wr.Top);
                }
                var ocrHit = await OcrSnapper.FindTextInRegionAsync(shot, target, fgRoi, null, ct).ConfigureAwait(false);
                if ((ocrHit == null || ocrHit.Score < 80) && fgRoi.HasValue && !PrivacyAppPolicy.IsForegroundSensitive(foreground) &&
                    (fgRoi.Value.Width < shot.Width * 9 / 10 || fgRoi.Value.Height < shot.Height * 9 / 10))
                {
                    var fullHit = await OcrSnapper.FindTextInRegionAsync(shot, target, null, null, ct).ConfigureAwait(false);
                    if (fullHit != null && (ocrHit == null || fullHit.Score > ocrHit.Score)) ocrHit = fullHit;
                }
                bool ocrValid = ocrHit != null && ocrHit.Score >= 80 &&
                    !AgentLoop.IsOwnCursorLabel(ocrHit.Text, target) &&
                    !UiaBridge.IsHighRisk(ocrHit.Text) &&
                    !AgentLoop.IsOnFeatherOrb(ocrHit.X, ocrHit.Y) &&
                    (Regex.IsMatch(target ?? "", @"\b(?:taskbar|start|tray|dock)\b", RegexOptions.IgnoreCase) ||
                     ocrHit.Y < System.Windows.Forms.Screen.FromPoint(new Point(ocrHit.X, ocrHit.Y)).WorkingArea.Bottom);
                if (ocrValid)
                {
                    pt = (ocrHit.X, ocrHit.Y);
                    ocrNote = $" '{Clip(ocrHit.Text)}' s={ocrHit.Score}";
                }
                if (pt == null && SwoopletClient.IsAvailable)
                {
                    byte[] warmPng = SwoopletClient.GetReusableWarmPng(shot, shotSig);
                    pt = await SwoopletClient.GroundAsync(target, shot, ct, shotSig, warmPng).ConfigureAwait(false);
                    if (pt != null) gSrc = "swooplet";
                }
                if (pt == null && EchoVisionClient.IsAvailable)
                {
                    byte[] warmJpeg = EchoVisionClient.GetReusableWarmJpeg(shot, shotSig);
                    pt = await EchoVisionClient.GroundAsync(target, shot, ct, shotSig, warmJpeg).ConfigureAwait(false);
                    if (pt != null) gSrc = "echo";
                }
                if (pt == null && !SwoopletClient.SwoopletOnly && !EchoVisionClient.EchoOnly && Model.Online)
                {
                    pt = await Model.GroundAsync(target, shot, ct).ConfigureAwait(false);
                    if (pt != null) gSrc = "qwen";
                }
                if (pt != null && gSrc is "swooplet" or "echo")
                {
                    var snap = await OcrSnapper.SnapToTextAsync(shot, target, pt.Value.x, pt.Value.y, 220, 120, ct).ConfigureAwait(false);
                    if (snap != null && snap.Score >= 78 && !AgentLoop.IsOwnCursorLabel(snap.Text, target) && !UiaBridge.IsHighRisk(snap.Text) && !AgentLoop.IsOnFeatherOrb(snap.X, snap.Y))
                        pt = (snap.X, snap.Y);
                    else if (gSrc == "swooplet" && SwoopletClient.CloseupEnabled)
                    {
                        var refPt = await SwoopletClient.RefineCropAsync(target, shot, pt.Value.x, pt.Value.y, ct).ConfigureAwait(false);
                        if (refPt != null)
                        {
                            double drift = Math.Sqrt((refPt.Value.x - pt.Value.x) * (double)(refPt.Value.x - pt.Value.x) + (refPt.Value.y - pt.Value.y) * (double)(refPt.Value.y - pt.Value.y));
                            if (drift <= 110) pt = refPt;
                            else Program.Log($"DoClick '{target}' rejected closeup drift={drift:0}px ({pt.Value.x},{pt.Value.y})->({refPt.Value.x},{refPt.Value.y})");
                        }
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (pt != null)
                {
                    bool onOrb = AgentLoop.IsOnFeatherOrb(pt.Value.x, pt.Value.y);
                    if (!onOrb)
                    {
                        FeatherCursor.Pulse("Clicking " + Clip(target), 1000, SpeedMode);
                        Actions.GlideTo(pt.Value.x, pt.Value.y, SpeedMode ? 55 : 120, ct);
                        Actions.ClickAt(pt.Value.x, pt.Value.y, false, 1, ct);
                        Overlay.I?.Annotate(pt.Value.x, pt.Value.y);
                        await Task.Delay(SpeedMode ? 60 : 100, ct).ConfigureAwait(false);
                        bool changed = true;
                        try
                        {
                            using var afterShot = Actions.CaptureScreen();
                            double delta = AgentLoop.FrameDelta(beforeThumb, AgentLoop.DownsampleGray(afterShot));
                            changed = delta >= 0.004;
                            Program.Log($"DoClick '{target}' [{gSrc}{ocrNote}] -> ({pt.Value.x},{pt.Value.y}) delta={delta:0.0000} changed={changed} in {sw.Elapsed.TotalMilliseconds:0} ms");
                        }
                        catch { Program.Log($"DoClick '{target}' [{gSrc}] -> clicked ({pt.Value.x},{pt.Value.y}) in {sw.Elapsed.TotalMilliseconds:0} ms"); }
                        if (!changed && gSrc == "ocr" && Actions.ForegroundWindowOverride == null)
                        {
                            Program.Log($"DoClick '{target}' ocr click no-op (delta<0.004) — escalating to AgentLoop");
                            await DoAgentTask("click " + target, ct).ConfigureAwait(false);
                            return;
                        }
                        string msg = changed ? "Clicked " + target : $"Clicked {target}, but nothing changed on screen.";
                        Overlay.I?.Log((changed ? "clicked " : "missed ") + Clip(target), sw.Elapsed.TotalMilliseconds, changed);
                        AnnotationBoard.I?.ShowResponse(msg);
                        AgentLoop.RecordTurn("click " + target, msg);
                        Overlay.I?.Flash();
                        if (changed && SpeedMode) Speak("done", true, ct);
                        return;
                    }
                    Program.Log($"DoClick '{target}' skipped feather orb at ({pt.Value.x},{pt.Value.y}) ({AgentLoop.DescribeFeatherOrb()})");
                }
            }
        }
        // Measured local-VLM grounding was 0/8 correct on fresh scenes, so an unverified
        // pixel click is never dispatched. Only accessibility-confirmed targets or apps are invoked.
        ConversationContext.Remember("fail", "click " + target);
        Overlay.I?.Log("couldn't find \"" + Clip(target) + "\" reliably", sw.Elapsed.TotalMilliseconds, false);
        AnnotationBoard.I?.ShowResponse("Couldn't find \"" + target + "\" reliably.");
        Speak("couldn't find it reliably", SpeedMode, ct);
    }

    // ---------- mode, speech, cancellation entry points ----------

    void ApplySpeed(bool wanted, bool final, bool direct)
    {
        if (!wanted) return;
        if (direct || TryMarkUtterance("speed:on"))
        {
            MarkLocalAction();
            EnableSpeed(true, final);
        }
    }

    void EnableSpeed(bool on, bool final)
    {
        SherpaAsr.UltrafastSpeech = on;
        if (SpeedMode == on)
        {
            if (final) Overlay.I?.Log(on ? "already in lightning mode" : "normal speed", 0, true);
            return;
        }
        SpeedMode = on;
        Overlay.I?.SetSpeed(on);
        if (on)
        {
            Overlay.I?.Log("⚡ LIGHTNING MODE — go", 0, true);
            Speak("lightning mode", true);
        }
        else
        {
            Overlay.I?.Log("normal speed", 0, true);
            Speak("normal speed", false);
        }
    }

    void Speak(string text, bool fast)
    {
        var handler = SpeakOverride;
        if (handler != null) handler(text, fast);
        else voice?.Speak(text, fast);
    }

    void SpeakNow(string text, bool fast)
    {
        var handler = SpeakOverride;
        if (handler != null) handler(text, fast);
        else AnnotationBoard.I?.ShowResponse(text);
    }

    void Speak(string text, bool fast, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!ct.Equals(cts.Token)) throw new OperationCanceledException(ct);
            Speak(text, fast);
        }
    }

    void StopSpeaking() => voice?.StopSpeaking();

    void CancelWorkOnly()
    {
        AgentLoop.ResumeSmoothScroll();
        ConversationContext.ClearRecent();
        CancellationTokenSource old;
        Task[] pending;
        lock (gate)
        {
            old = cts;
            cts = new CancellationTokenSource();
            pending = workTasks.ToArray();
        }
        try { old.Cancel(); } catch { }
        if (pending.Length == 0)
        {
            try { old.Dispose(); } catch { }
        }
        else
        {
            _ = Task.WhenAll(pending).ContinueWith(_ =>
            {
                try { old.Dispose(); } catch { }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    void CancelTask()
    {
        CancelWorkOnly();
        StopSpeaking();
    }

    bool SuppressPendingVoiceUtterance()
    {
        lock (gate)
        {
            if (!voiceUtteranceActive && voiceRouting == 0) return false;
            suppressVoiceUntilFinal = true;
            utteranceKeys.Clear();
            correctionActive = false;
            correctionAnchor = "";
            return true;
        }
    }

    void EndVoiceUtteranceLocked()
    {
        suppressVoiceUntilFinal = false;
        voiceUtteranceActive = false;
        utteranceKeys.Clear();
        correctionActive = false;
        correctionAnchor = "";
        lock (partialWarmGate)
        {
            lastPartialWarmKey = "";
            lastPartialWarmTick = 0;
        }
    }

    void EndVoiceUtterance()
    {
        lock (gate) EndVoiceUtteranceLocked();
    }

    /// <summary>Cancels active work, any partial voice utterance until its final boundary, and speech. Idle use only stops speech.</summary>
    public void Interrupt()
    {
        MarkLocalAction();
        bool hadWork = Busy;
        CancelWorkOnly();
        bool hadPartial = SuppressPendingVoiceUtterance();
        StopSpeaking();
        if (!hadWork && !hadPartial) return;
        if (SpeedMode)
        {
            SpeedMode = false;
            Overlay.I?.SetSpeed(false);
        }
        SherpaAsr.UltrafastSpeech = false;
        if (hadWork && Actions.ForegroundWindowOverride == null)
            AnnotationBoard.I?.ShowResponse("Stopped.");
        Overlay.I?.Log("stopped", 0, true);
    }

    static string FindSnaprecExe()
    {
        string cfg = FeatherConfig.Current.SnaprecPath;
        if (!string.IsNullOrWhiteSpace(cfg) && File.Exists(cfg)) return cfg;
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "snaprec.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity", "scratch", "snaprec", "target", "release", "snaprec.exe")
        ];
        foreach (string c in candidates)
            if (File.Exists(c)) return c;
        return null;
    }

    public void StopAll()
    {
        MarkLocalAction();
        CancelWorkOnly();
        SuppressPendingVoiceUtterance();
        CurrentTask = "";
        if (SpeedMode)
        {
            SpeedMode = false;
            Overlay.I?.SetSpeed(false);
        }
        SherpaAsr.UltrafastSpeech = false;
        if (Actions.ForegroundWindowOverride == null)
            AnnotationBoard.I?.ShowResponse("Stopped.");
        Overlay.I?.Log("stopped", 0, true);
        StopSpeaking();
        Stopped?.Invoke();
    }
}
