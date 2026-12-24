using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>Deterministic natural-language memory commands. No model calls and no desktop side effects.</summary>
public static class MemorySkill
{
    const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    const RegexOptions RxExact = RegexOptions.CultureInvariant | RegexOptions.Compiled;
    const int MaxInputChars = 4000;

    static readonly Regex CorrectionRx = new(@"^(?:(?:actually|wait|no)\s*[,:;\-]?\s+|correction\s*[,:;\-]?\s+|correct\s+that\s*[,:;\-]?\s+)(.+)$", Rx);
    static readonly Regex RememberBareRx = new(@"^(?:please\s+)?(?:remember(?:\s+that)?|don'?t\s+forget(?:\s+that)?|do\s+not\s+forget(?:\s+that)?|make\s+a\s+note|note\s+that)$", Rx);
    static readonly Regex RememberRx1 = new(@"^(?:please\s+)?remember\s+(?:that\s+)?(.+)$", Rx);
    static readonly Regex RememberRx2 = new(@"^(?:please\s+)?don'?t\s+forget\s+(?:that\s+)?(.+)$", Rx);
    static readonly Regex RememberRx3 = new(@"^(?:please\s+)?do\s+not\s+forget\s+(?:that\s+)?(.+)$", Rx);
    static readonly Regex RememberRx4 = new(@"^(?:please\s+)?make\s+a\s+note\s+that\s+(.+)$", Rx);
    static readonly Regex RememberRx5 = new(@"^(?:please\s+)?note\s+that\s+(.+)$", Rx);
    static readonly Regex[] RememberPatterns = [RememberRx1, RememberRx2, RememberRx3, RememberRx4, RememberRx5];

    static readonly Regex ForgetBareRx = new(@"^(?:please\s+)?forget(?:\s+about)?$", Rx);
    static readonly Regex ForgetLastRx = new(@"^(?:please\s+)?forget\s+(?:that|this|it)$", Rx);
    static readonly Regex ForgetAllRx = new(@"^(?:please\s+)?(?:forget\s+everything|forget\s+all\s+(?:memories|memory)|clear\s+(?:all\s+)?(?:memories|memory))$", Rx);
    static readonly Regex ForgetQueryRx = new(@"^(?:please\s+)?forget\s+(?:about\s+|the\s+memory\s+about\s+)(.+)$", Rx);

    static readonly Regex NameQuestionRx1 = new(@"^(?:what's|whats|what\s+is)\s+my\s+name$", Rx);
    static readonly Regex NameQuestionRx2 = new(@"^who\s+am\s+i$", Rx);
    static readonly Regex AboutMeRx = new(@"^(?:what\s+do\s+you\s+(?:remember|know)\s+about\s+me)$", Rx);
    static readonly Regex RecallRx1 = new(@"^what\s+do\s+you\s+remember\s+about\s+(.+)$", Rx);
    static readonly Regex RecallRx2 = new(@"^what\s+did\s+i\s+tell\s+you\s+about\s+(.+)$", Rx);
    static readonly Regex RecallRx3 = new(@"^what\s+do\s+you\s+know\s+about\s+(.+)$", Rx);
    static readonly Regex RecallRx4 = new(@"^what(?:'s|\s+is)\s+my\s+(.+)$", Rx);
    static readonly Regex RecallRx5 = new(@"^do\s+you\s+remember\s+(?:about\s+)?(.+)$", Rx);
    static readonly Regex[] RecallPatterns = [RecallRx1, RecallRx2, RecallRx3, RecallRx4, RecallRx5];

    static readonly Regex RemindStartRx = new(@"^remind\s+me\b\s*(.*)$", Rx);
    static readonly Regex TriggerRx = new(@"\bwhen\s+i\s+open\s+(.+)$", Rx);
    static readonly Regex RelativeRx = new(@"^(.*?)\s+in\s+(a|an|\d+)\s*(minutes?|mins?|hours?|hrs?)\s*$", Rx);
    static readonly Regex TomorrowRx = new(@"^(.*?)\s+tomorrow\s+at\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)?\s*$", Rx);
    static readonly Regex AtRx = new(@"^(.*?)\s+at\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)?\s*$", Rx);
    static readonly Regex TonightRx = new(@"^(.*?)\s+tonight\s*$", Rx);
    static readonly Regex TimeCueRx = new(@"\b(?:at|in|tomorrow|tonight)\b", Rx);

    static readonly Regex NonSlugRx = new(@"[^a-z0-9]+", RxExact);
    static readonly Regex SecondMyNameRx = new(@"^my\s+name\s+is\s+", Rx);
    static readonly Regex SecondPreferRx = new(@"^i\s+prefer\s+", Rx);
    static readonly Regex SecondLikeRx = new(@"^i\s+(like|love|hate)\s+", Rx);
    static readonly Regex SecondWorkRx = new(@"^i\s+work\s+", Rx);
    static readonly Regex SecondLiveRx = new(@"^i\s+live\s+", Rx);
    static readonly Regex SecondAmWorkingRx = new(@"^i\s+am\s+working\s+on\s+", Rx);
    static readonly Regex SecondImWorkingRx = new(@"^i'm\s+working\s+on\s+", Rx);
    static readonly Regex SecondAmRx = new(@"^i\s+am\s+", Rx);
    static readonly Regex SecondImRx = new(@"^i'm\s+", Rx);
    static readonly Regex SecondJustRx = new(@"^i\s+just\s+", Rx);
    static readonly Regex SecondIx = new(@"^i\s+", Rx);
    static readonly Regex SecondMyRx = new(@"^my\s+", Rx);
    static readonly Regex QuestionOrCommandRx = new(@"^(?:what|when|where|who|why|how|do|does|did|can|could|would|should|is|are|was|were|please|open|launch|start|close|click|type|press|scroll|play|pause|search|find|go|remind|remember|forget|say|write|create|make)\b", Rx);
    static readonly Regex WhitespaceRx = new(@"\s+", RxExact);

    static readonly Regex ObserveMyNameRx = new(@"^my\s+name\s+is\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveRelationNameRx = new(@"^my\s+(?!name\b)(?:[a-z]+(?:\s+[a-z]+){0,2}?)(?:'s)?\s+name\s+is\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObservePreferenceRx = new(@"^i\s+(?:prefer|like|love|hate)\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveFavoriteRx = new(@"^my\s+(?:favorite|favourite|preferred)\s+.{2,}\s+is\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveCallMeRx = new(@"^(?:call\s+me|address\s+me\s+as|i\s+go\s+by|my\s+nickname\s+is)\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveWorkRx = new(@"^i\s+work\s+(?:at|for)\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveLiveRx = new(@"^i\s+live\s+in\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveWorkingRx = new(@"^(?:i\s+am|i'm)\s+working\s+on\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveAlwaysRx = new(@"^i\s+(?:always|usually|normally|often|tend\s+to)\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveEveryRx = new(@"^every\s+(?:day|morning|evening|night|week|weekend)\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveUseForRx = new(@"^i\s+use\s+(?<tail>.{2,})\s+for\s+(?<tail2>.{2,})$", Rx);
    static readonly Regex ObserveFinishedRx = new(@"^i\s+(?:just\s+)?(?:finished|completed)\s+(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveImDoneRx = new(@"^i'm\s+done\s+(?:with\s+)?(?<tail>.{2,})$", Rx);
    static readonly Regex ObserveAmDoneRx = new(@"^i\s+am\s+done\s+(?:with\s+)?(?<tail>.{2,})$", Rx);

    static readonly Regex NoiseOnlyRx = new(@"^(?:yeah|yep|yup|ok|okay|alright|sure|thanks|thank\s+you|uh|um|uhh|umm|er|erm|hmm|hm|mm|mhm|huh|oh|ah|more|stop|open|close|next|back|again|repeat|wait|cancel|no|yes|nope|nah|maybe|fine|cool|nice|right|got\s+it|you\s+know|whatever|anyway|hello|hi|hey|goodbye|bye|pause|play|resume|continue|go|done|good|great|awesome|perfect|exactly|correct|wrong|what|why|how|who|when|where|which|there|here|this|that|it|one|same|too|also|please)$", Rx);
    static readonly Regex RepeatedTokenRx = new(@"^(?<w>[a-z0-9']+)(?:[\s,.;!?\-]+\k<w>)+$", Rx);
    static readonly Regex UrlWithQueryRx = new(@"(?:\b(?:https?|ftp)://|\bwww\.)[^\s<>""']+[?&][^\s<>""']*|\b[a-z0-9-]+(?:\.[a-z0-9-]+)+(?:/[^\s<>""']*)?\?[^\s<>""']*", Rx);
    static readonly Regex NonWordRx = new(@"[^a-z0-9']+", RxExact);
    static readonly HashSet<string> LowSignalTokens = new(StringComparer.Ordinal)
    {
        "a","an","the","it","its","that","this","these","those","them","they","he","she","him","her","his","hers","i","me","my","we","us","our","you","your","yours",
        "one","ones","more","less","again","now","here","there","then","so","very","really","just","like","ok","okay","yeah","yes","no","nope","nah","uh","um","uhh","umm",
        "er","erm","ah","oh","hmm","hm","mm","mhm","huh","stuff","thing","things","something","anything","nothing","everything","someone","anyone","everyone","somebody",
        "anybody","somewhere","anywhere","somehow","anyway","whatever","please","thanks","thank","done","finished","same","too","also","and","or","but","if","of","to","in",
        "on","at","for","with","from","by","about","into","over","under","up","down","out","off","all","some","any","each","every","much","many","lot","lots","bit","little",
        "kind","sort","part","way","time","day","morning","evening","night","week","weekend","today","tomorrow","yesterday","good","bad","fine","cool","nice","great","awesome",
        "perfect","right","wrong","correct","sure","alright","open","close","stop","start","play","pause","resume","continue","go","back","next","previous","wait","cancel",
        "repeat","do","does","did","make","made","get","got","have","has","had","be","is","are","was","were","am","will","would","can","could","should","may","might","must",
        "not","dont","don't","never","always","usually","normally","often","tend","prefer","love","hate","want","need","work","working","live","living","use","using",
        "favorite","favourite","preferred","name","called","call","address","nickname","completed","project","app","application","computer","pc","windows","feather",
        "lightning","memory","remember","tell","told","know","think","feel"
    };

    public static bool TryHandle(string text, bool final, MemoryStore store, out string spokenReply, out string overlayText)
    {
        spokenReply = "";
        overlayText = "";
        if (!final || string.IsNullOrWhiteSpace(text)) return false;
        if (text.Length > MaxInputChars) return false;
        store ??= MemoryStore.I;
        string input = Clean(text);

        if (TryCorrection(input, store, out spokenReply, out overlayText)) return true;
        if (TryReminder(input, store, out spokenReply, out overlayText)) return true;
        if (TryRemember(input, store, out spokenReply, out overlayText)) return true;
        if (TryForget(input, store, out spokenReply, out overlayText)) return true;
        if (TryRecall(input, store, out spokenReply, out overlayText)) return true;
        return false;
    }

    public static MemoryEncodeResult Observe(string text, bool final, MemoryStore store, string source, string context = null, bool untrustedSource = false)
    {
        if (!final || string.IsNullOrWhiteSpace(text)) return MemoryEncodeResult.NotObserved();
        if (text.Length > MaxInputChars) return MemoryEncodeResult.NotObserved();
        if (!untrustedSource && MemoryStore.IsUntrustedMemorySource(source))
            return MemoryEncodeResult.Rejected(MemoryEncodeStatus.RejectedUntrustedSource, MemoryStore.UntrustedSourceRejectionMessage);
        store ??= MemoryStore.I;
        string input = TrimTerminal(Clean(text));
        if (input.Length == 0) return MemoryEncodeResult.NotObserved();
        IntPtr fg = Actions.ForegroundWindow();
        if (fg != IntPtr.Zero && PrivacyAppPolicy.IsForegroundSensitive(fg, includeSelf: false))
            return MemoryEncodeResult.NotObserved();
        if (LooksLikeQuestionOrCommand(input)) return MemoryEncodeResult.NotObserved();
        if (ContainsSensitiveMemoryText(input))
            return MemoryEncodeResult.Rejected(MemoryEncodeStatus.RejectedSecret, MemoryStore.SecretRejectionMessage);
        if (IsLowSignalObservation(input)) return MemoryEncodeResult.NotObserved();
        string normalizedSource = string.IsNullOrWhiteSpace(source) ? "passive" : source;

        bool personalFact =
            MatchesWithContent(ObserveMyNameRx, input) ||
            MatchesWithContent(ObserveRelationNameRx, input) ||
            MatchesWithContent(ObservePreferenceRx, input) ||
            MatchesWithContent(ObserveFavoriteRx, input) ||
            MatchesWithContent(ObserveCallMeRx, input) ||
            MatchesWithContent(ObserveWorkRx, input) ||
            MatchesWithContent(ObserveLiveRx, input) ||
            MatchesWithContent(ObserveWorkingRx, input);
        if (personalFact)
        {
            return store.Remember(input, MemoryKind.Semantic, importance: 0.58, confidence: 0.72,
                source: normalizedSource, context: context, untrustedSource: untrustedSource);
        }

        bool habit =
            MatchesWithContent(ObserveAlwaysRx, input) ||
            MatchesWithContent(ObserveEveryRx, input) ||
            (ObserveUseForRx.Match(input) is { Success: true } useFor &&
             HasSubstantiveContent(useFor.Groups["tail"].Value) &&
             HasSubstantiveContent(useFor.Groups["tail2"].Value));
        if (habit)
        {
            return store.Remember(input, MemoryKind.Procedural, importance: 0.62, confidence: 0.74,
                source: normalizedSource, context: context, untrustedSource: untrustedSource);
        }

        bool completedEpisode =
            MatchesWithContent(ObserveFinishedRx, input) ||
            MatchesWithContent(ObserveImDoneRx, input) ||
            MatchesWithContent(ObserveAmDoneRx, input);
        if (completedEpisode)
        {
            return store.Remember(input, MemoryKind.Episodic, importance: 0.5, confidence: 0.68,
                source: normalizedSource, context: context, untrustedSource: untrustedSource);
        }

        return MemoryEncodeResult.NotObserved();
    }

    static bool HasUrlWithQuery(string input)
    {
        if (string.IsNullOrEmpty(input) || input.IndexOf('?') < 0) return false;
        return UrlWithQueryRx.IsMatch(input);
    }

    static bool ContainsSensitiveMemoryText(string input) =>
        MemoryStore.ContainsSecret(input, out _) || PrivacyRedactor.HasSecret(input) || HasUrlWithQuery(input);

    static bool IsLowSignalObservation(string input)
    {
        if (input.Length < 8) return true;
        if (NoiseOnlyRx.IsMatch(input)) return true;
        if (RepeatedTokenRx.IsMatch(input)) return true;
        string[] words = NonWordRx.Replace(input.ToLowerInvariant(), " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 3) return true;
        if (words.Length % 2 == 0)
        {
            int half = words.Length / 2;
            bool halfSame = true;
            for (int i = 0; i < half; i++)
            {
                if (words[i] == words[i + half]) continue;
                halfSame = false;
                break;
            }
            if (halfSame) return true;
        }
        // Reject repeated short phrases (e.g. "I like tea I like tea I like tea") that evade the half-repeat check.
        for (int period = 1; period <= 8 && period * 2 <= words.Length; period++)
        {
            bool periodic = true;
            for (int i = period; i < words.Length; i++)
            {
                if (words[i] == words[i % period]) continue;
                periodic = false;
                break;
            }
            if (periodic) return true;
        }
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        int max = 0;
        foreach (string w in words)
        {
            int c = counts.TryGetValue(w, out int existing) ? existing + 1 : 1;
            counts[w] = c;
            if (c > max) max = c;
        }
        return max * 5 >= words.Length * 3;
    }

    static bool HasSubstantiveContent(string tail)
    {
        if (string.IsNullOrWhiteSpace(tail)) return false;
        foreach (string token in NonWordRx.Replace(tail.ToLowerInvariant(), " ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length < 2 || LowSignalTokens.Contains(token)) continue;
            for (int i = 0; i < token.Length; i++)
                if (char.IsLetter(token[i])) return true;
        }
        return false;
    }

    static bool MatchesWithContent(Regex rx, string input, string group = "tail")
    {
        var match = rx.Match(input);
        return match.Success && HasSubstantiveContent(match.Groups[group].Value);
    }

    static bool TryCorrection(string input, MemoryStore store, out string spoken, out string overlay)
    {
        spoken = "";
        overlay = "";
        var match = CorrectionRx.Match(input);
        if (!match.Success) return false;
        string payload = TrimTerminal(match.Groups[1].Value);
        if (payload.Length != 0 && ContainsSensitiveMemoryText(payload))
        {
            spoken = MemoryStore.SecretRejectionMessage;
            overlay = "memory: correction refused";
            return true;
        }
        string subject = MemoryStore.InferSubject(payload);
        if (payload.Length == 0 || subject.Length == 0) return false;
        if (!store.HasLiveSubject(subject)) return false;

        var result = store.Remember(payload, MemoryKind.Semantic, importance: 0.88, confidence: 0.92,
            source: "correction", correction: true);
        if (result.Status == MemoryEncodeStatus.RejectedSecret)
        {
            spoken = result.Message;
            overlay = "memory: correction refused";
            return true;
        }
        if (!result.Accepted) return false;
        spoken = result.Status == MemoryEncodeStatus.Superseded
            ? "Got it — I've corrected what I had."
            : result.Status == MemoryEncodeStatus.Reinforced
                ? "That matches what I already had, so I've strengthened it."
                : "Got it — I've noted that.";
        overlay = result.Status == MemoryEncodeStatus.Superseded ? "memory: corrected" : "memory: noted";
        return true;
    }

    static bool TryRemember(string input, MemoryStore store, out string spoken, out string overlay)
    {
        spoken = "";
        overlay = "";
        string payload = null;
        string bareInput = TrimTerminal(input);
        if (RememberBareRx.IsMatch(bareInput))
        {
            spoken = "What should I remember?";
            overlay = "memory: missing payload";
            return true;
        }
        for (int i = 0; i < RememberPatterns.Length; i++)
        {
            var match = RememberPatterns[i].Match(input);
            if (match.Success)
            {
                payload = TrimTerminal(match.Groups[1].Value);
                break;
            }
        }
        if (payload == null) return false;
        if (payload.StartsWith("that ", StringComparison.OrdinalIgnoreCase)) payload = payload.Substring(5).Trim();
        if (payload.Length == 0)
        {
            spoken = "What should I remember?";
            overlay = "memory: missing payload";
            return true;
        }
        if (ContainsSensitiveMemoryText(payload))
        {
            spoken = MemoryStore.SecretRejectionMessage;
            overlay = "memory: secret refused";
            return true;
        }

        MemoryKind kind = MemoryKind.Semantic;
        if (payload.StartsWith("when ", StringComparison.OrdinalIgnoreCase)) kind = MemoryKind.Episodic;
        else if (payload.StartsWith("how ", StringComparison.OrdinalIgnoreCase)) kind = MemoryKind.Procedural;

        var result = store.Remember(payload, kind, importance: 0.86, confidence: 0.9, source: "explicit-memory");
        if (!result.Accepted)
        {
            spoken = result.Message;
            overlay = result.Status == MemoryEncodeStatus.RejectedSecret ? "memory: secret refused" : "memory: not stored";
            return true;
        }

        spoken = result.Status switch
        {
            MemoryEncodeStatus.Reinforced => "I already had that; I've strengthened it.",
            MemoryEncodeStatus.Superseded => "Got it — I've updated what I had.",
            _ => "Got it, I'll remember that."
        };
        overlay = "memory: " + result.Status.ToString().ToLowerInvariant() + " " + kind.ToString().ToLowerInvariant();
        return true;
    }

    static bool TryForget(string input, MemoryStore store, out string spoken, out string overlay)
    {
        spoken = "";
        overlay = "";
        string bare = TrimTerminal(input);

        if (ForgetBareRx.IsMatch(bare))
        {
            spoken = "What should I forget?";
            overlay = "memory: missing forget query";
            return true;
        }

        if (ForgetLastRx.IsMatch(bare))
        {
            int count = store.ForgetLast();
            spoken = count == 0 ? "There isn't a recent memory for me to forget." : count == 1 ? "Forgotten." : "I forgot " + count + " memories.";
            overlay = count == 0 ? "memory: nothing recent" : "memory: forgot last";
            return true;
        }

        if (ForgetAllRx.IsMatch(bare))
        {
            int count = store.ForgetAllNonPinned();
            spoken = count == 0 ? "There were no unpinned memories to clear." :
                count == 1 ? "I cleared 1 unpinned memory." : "I cleared " + count + " unpinned memories.";
            overlay = "memory: cleared " + count;
            return true;
        }

        var match = ForgetQueryRx.Match(bare);
        if (!match.Success) return false;
        string query = TrimTerminal(match.Groups[1].Value);
        if (query.Length == 0)
        {
            spoken = "What should I forget?";
            overlay = "memory: missing forget query";
            return true;
        }
        int forgotten = store.ForgetByQuery(query, maxResults: 1);
        spoken = forgotten == 0
            ? "I couldn't find a matching memory."
            : forgotten == 1
                ? "I forgot 1 matching memory."
                : "I forgot " + forgotten + " matching memories.";
        overlay = "memory: forgot " + forgotten;
        return true;
    }

    static bool TryRecall(string input, MemoryStore store, out string spoken, out string overlay)
    {
        spoken = "";
        overlay = "";
        string bare = TrimTerminal(input);
        bool nameQuestion = NameQuestionRx1.IsMatch(bare) || NameQuestionRx2.IsMatch(bare);
        bool aboutMe = AboutMeRx.IsMatch(bare);
        string query = null;

        if (!nameQuestion && !aboutMe)
        {
            for (int i = 0; i < RecallPatterns.Length; i++)
            {
                var match = RecallPatterns[i].Match(bare);
                if (match.Success)
                {
                    query = TrimTerminal(match.Groups[1].Value);
                    break;
                }
            }
        }
        if (!nameQuestion && !aboutMe && query == null) return false;

        if (nameQuestion)
        {
            var nameItem = store.Snapshot()
                .Where(i => i.Subject == "user:name")
                .OrderByDescending(i => i.LastReinforcedUtc)
                .FirstOrDefault();
            if (nameItem != null)
            {
                spoken = "You told me " + MemoryStore.DescribeAge(nameItem.CreatedUtc, store.NowUtc) + " that " + SafeRecallText(nameItem.Text) + ".";
                overlay = "memory: name recall";
                return true;
            }
            query = "my name";
        }
        else if (aboutMe)
        {
            query = "user name preference work home family project";
        }

        var hits = store.Recall(query, 4).ToList();
        var direct = hits.Where(h => !h.ViaAssociation).Take(2).ToList();
        if (direct.Count == 0)
        {
            if (hits.Count != 0)
            {
                var related = hits[0];
                spoken = "I don't have that exactly, but it makes me think of something you mentioned " + related.Age +
                         ": " + SafeRecallText(related.Item.Text) + ".";
                overlay = "memory: associative recall";
                return true;
            }
            spoken = nameQuestion ? "You haven't told me your name yet." : "I don't have anything stored about that yet.";
            overlay = "memory: no recall";
            return true;
        }

        if (direct.Count == 1)
        {
            spoken = "You told me " + direct[0].Age + " that " + SafeRecallText(direct[0].Item.Text) + ".";
        }
        else
        {
            spoken = "I remember a few things: " + string.Join("; ", direct.Select(h => h.Age + ", " + SafeRecallText(h.Item.Text))) + ".";
        }
        overlay = "memory: recall " + direct.Count;
        return true;
    }

    static bool TryReminder(string input, MemoryStore store, out string spoken, out string overlay)
    {
        spoken = "";
        overlay = "";
        var start = RemindStartRx.Match(input);
        if (!start.Success) return false;
        string rest = TrimTerminal(start.Groups[1].Value);
        if (rest.StartsWith("to ", StringComparison.OrdinalIgnoreCase)) rest = rest.Substring(3).Trim();
        if (rest.Length == 0)
        {
            spoken = "What should I remind you to do?";
            overlay = "memory: missing reminder";
            return true;
        }

        var parsed = ParseReminder(rest, store.NowLocal);
        if (parsed.MissingTask)
        {
            spoken = "What should I remind you to do?";
            overlay = "memory: missing reminder task";
            return true;
        }
        if (ContainsSensitiveMemoryText(parsed.Task))
        {
            spoken = MemoryStore.SecretRejectionMessage;
            overlay = "memory: secret refused";
            return true;
        }
        if (parsed.BadTime)
        {
            spoken = "I heard the reminder, but I couldn't understand the time. Try 'at 3 PM', 'in 10 minutes', or 'tomorrow at 9'.";
            overlay = "memory: reminder time unclear";
            return true;
        }
        if (parsed.MissingSchedule)
        {
            spoken = "When should I remind you to " + PrivacyRedactor.RedactText(parsed.Task) + "?";
            overlay = "memory: reminder needs time";
            return true;
        }

        DateTime? dueUtc = null;
        if (parsed.DueLocal != null)
        {
            DateTime local = DateTime.SpecifyKind(parsed.DueLocal.Value, DateTimeKind.Local);
            dueUtc = local.ToUniversalTime();
        }
        var result = store.AddReminder(parsed.Task, dueUtc, parsed.Trigger, source: "explicit-reminder");
        if (!result.Accepted)
        {
            spoken = result.Message;
            overlay = result.Status == MemoryEncodeStatus.RejectedSecret ? "memory: secret refused" : "memory: reminder not stored";
            return true;
        }

        string safeTask = PrivacyRedactor.RedactText(parsed.Task);
        if (parsed.Trigger.Length != 0)
        {
            string app = parsed.Trigger.StartsWith("open:", StringComparison.Ordinal) ? parsed.Trigger.Substring(5) : parsed.Trigger;
            spoken = "I'll remind you to " + safeTask + " when you open " + PrivacyRedactor.RedactText(app) + ".";
            overlay = "memory: trigger reminder";
        }
        else
        {
            string when = FormatLocalTime(parsed.DueLocal.Value, store.NowLocal);
            spoken = "I'll remind you to " + safeTask + " " + when + ".";
            overlay = "memory: timed reminder";
        }
        return true;
    }

    static ParsedReminder ParseReminder(string rest, DateTime nowLocal)
    {
        string input = TrimTerminal(rest);

        var trigger = TriggerRx.Match(input);
        if (trigger.Success)
        {
            string task = TrimTerminal(input.Substring(0, trigger.Index));
            string app = TrimTerminal(trigger.Groups[1].Value);
            if (task.Length == 0) return ParsedReminder.NeedsTask();
            if (app.Length == 0) return ParsedReminder.NeedsTask();
            return new ParsedReminder(task, null, "open:" + TriggerKey(app), false, false, false);
        }

        var relative = RelativeRx.Match(input);
        if (relative.Success)
        {
            string task = TrimTerminal(relative.Groups[1].Value);
            if (task.Length == 0) return ParsedReminder.NeedsTask();
            string amountText = relative.Groups[2].Value.ToLowerInvariant();
            int amount;
            if (amountText is "a" or "an") amount = 1;
            else if (!int.TryParse(amountText, out amount)) return ParsedReminder.BadTimeResult();
            string unit = relative.Groups[3].Value.ToLowerInvariant();
            bool hours = unit.StartsWith("hour", StringComparison.Ordinal) || unit.StartsWith("hr", StringComparison.Ordinal);
            if (amount < 1 || (hours && amount > 8760) || (!hours && amount > 525600)) return ParsedReminder.BadTimeResult();
            DateTime due = hours ? nowLocal.AddHours(amount) : nowLocal.AddMinutes(amount);
            return new ParsedReminder(task, StripKind(due), "", false, false, false);
        }

        var tomorrow = TomorrowRx.Match(input);
        if (tomorrow.Success)
        {
            string task = TrimTerminal(tomorrow.Groups[1].Value);
            if (task.Length == 0) return ParsedReminder.NeedsTask();
            if (!TryClockParts(tomorrow.Groups, out int hour, out int minute)) return ParsedReminder.BadTimeResult();
            string meridiem = tomorrow.Groups[4].Success ? tomorrow.Groups[4].Value : "";
            hour = ResolveHour(hour, meridiem, tomorrow: true);
            if (hour < 0) return ParsedReminder.BadTimeResult();
            DateTime due = nowLocal.Date.AddDays(1).AddHours(hour).AddMinutes(minute);
            return new ParsedReminder(task, StripKind(due), "", false, false, false);
        }

        var at = AtRx.Match(input);
        if (at.Success)
        {
            string task = TrimTerminal(at.Groups[1].Value);
            if (task.Length == 0) return ParsedReminder.NeedsTask();
            if (!TryClockParts(at.Groups, out int hour, out int minute)) return ParsedReminder.BadTimeResult();
            string meridiem = at.Groups[4].Success ? at.Groups[4].Value : "";
            DateTime? resolved = ResolveAtTime(nowLocal, hour, minute, meridiem);
            if (resolved == null) return ParsedReminder.BadTimeResult();
            return new ParsedReminder(task, StripKind(resolved.Value), "", false, false, false);
        }

        var tonight = TonightRx.Match(input);
        if (tonight.Success)
        {
            string task = TrimTerminal(tonight.Groups[1].Value);
            if (task.Length == 0) return ParsedReminder.NeedsTask();
            DateTime due = nowLocal.Date.AddHours(20);
            if (due <= nowLocal) due = due.AddDays(1);
            return new ParsedReminder(task, StripKind(due), "", false, false, false);
        }

        bool timeCue = TimeCueRx.IsMatch(input);
        if (timeCue) return new ParsedReminder(input, null, "", false, true, false);
        return new ParsedReminder(input, null, "", true, false, false);
    }

    static bool TryClockParts(GroupCollection groups, out int hour, out int minute)
    {
        hour = -1;
        minute = 0;
        if (!int.TryParse(groups[2].Value, out hour)) return false;
        if (groups[3].Success && !int.TryParse(groups[3].Value, out minute)) return false;
        return minute >= 0 && minute <= 59;
    }

    static DateTime? ResolveAtTime(DateTime nowLocal, int hour, int minute, string meridiem)
    {
        meridiem = (meridiem ?? "").ToLowerInvariant();
        bool explicitClock = meridiem.Length != 0 || hour > 12 || hour == 0;
        if (explicitClock)
        {
            int resolvedHour = ResolveHour(hour, meridiem, tomorrow: false);
            if (resolvedHour < 0 || resolvedHour > 23) return null;
            DateTime exact = nowLocal.Date.AddHours(resolvedHour).AddMinutes(minute);
            if (exact <= nowLocal) exact = exact.AddDays(1);
            return exact;
        }
        if (hour < 1 || hour > 12) return null;
        int[] candidates = hour == 12 ? new[] { 12, 0 } : new[] { hour, hour + 12 };
        foreach (int candidate in candidates)
        {
            DateTime due = nowLocal.Date.AddHours(candidate).AddMinutes(minute);
            if (due > nowLocal) return due;
        }
        return nowLocal.Date.AddDays(1).AddHours(candidates[0]).AddMinutes(minute);
    }

    static int ResolveHour(int hour, string meridiem, bool tomorrow)
    {
        meridiem = (meridiem ?? "").ToLowerInvariant();
        if (meridiem == "am" || meridiem == "pm")
        {
            if (hour < 1 || hour > 12) return -1;
            if (meridiem == "am") return hour == 12 ? 0 : hour;
            return hour == 12 ? 12 : hour + 12;
        }
        if (hour > 23) return -1;
        if (hour > 12) return hour;
        if (hour == 0) return 0;
        if (hour == 12) return 12;
        if (tomorrow) return hour <= 6 ? hour + 12 : hour;
        return hour;
    }

    static DateTime StripKind(DateTime value)
    {
        return new DateTime(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, DateTimeKind.Unspecified);
    }

    static string FormatLocalTime(DateTime value, DateTime referenceLocal)
    {
        var local = DateTime.SpecifyKind(value, DateTimeKind.Local);
        var reference = DateTime.SpecifyKind(referenceLocal, DateTimeKind.Local);
        string clock = local.ToString("h:mm tt").ToLowerInvariant();
        if (local.Date == reference.Date) return "at " + clock;
        if (local.Date == reference.Date.AddDays(1)) return "tomorrow at " + clock;
        return "on " + local.ToString("MMMM d") + " at " + clock;
    }

    static string TriggerKey(string app)
    {
        string key = NonSlugRx.Replace((app ?? "").ToLowerInvariant(), "-").Trim('-');
        return key.Length == 0 ? "application" : key;
    }

    static string SafeRecallText(string text) => PrivacyRedactor.RedactText(SecondPerson(text));

    static string SecondPerson(string text)
    {
        string value = TrimTerminal(text ?? "");
        if (value.Length == 0) return value;
        value = SecondMyNameRx.Replace(value, "your name is ");
        value = SecondPreferRx.Replace(value, "you prefer ");
        value = SecondLikeRx.Replace(value, m => "you " + m.Groups[1].Value.ToLowerInvariant() + " ");
        value = SecondWorkRx.Replace(value, "you work ");
        value = SecondLiveRx.Replace(value, "you live ");
        value = SecondAmWorkingRx.Replace(value, "you're working on ");
        value = SecondImWorkingRx.Replace(value, "you're working on ");
        value = SecondAmRx.Replace(value, "you are ");
        value = SecondImRx.Replace(value, "you're ");
        value = SecondJustRx.Replace(value, "you just ");
        value = SecondIx.Replace(value, "you ");
        value = SecondMyRx.Replace(value, "your ");
        return value;
    }

    static bool LooksLikeQuestionOrCommand(string input)
    {
        if (input.EndsWith("?", StringComparison.Ordinal)) return true;
        return QuestionOrCommandRx.IsMatch(input);
    }

    static string Clean(string text)
    {
        return WhitespaceRx.Replace((text ?? "").Replace('’', '\''), " ").Trim();
    }

    static string TrimTerminal(string text)
    {
        return (text ?? "").Trim().TrimEnd('.', '!', '?').Trim();
    }

    sealed class ParsedReminder
    {
        public ParsedReminder(string task, DateTime? dueLocal, string trigger, bool missingSchedule, bool badTime, bool missingTask)
        {
            Task = task ?? "";
            DueLocal = dueLocal;
            Trigger = trigger ?? "";
            MissingSchedule = missingSchedule;
            BadTime = badTime;
            MissingTask = missingTask;
        }

        public string Task { get; }
        public DateTime? DueLocal { get; }
        public string Trigger { get; }
        public bool MissingSchedule { get; }
        public bool BadTime { get; }
        public bool MissingTask { get; }

        public static ParsedReminder NeedsTask() => new("", null, "", false, false, true);
        public static ParsedReminder BadTimeResult() => new("", null, "", false, true, false);
    }
}
