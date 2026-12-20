using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>Deterministic natural-language memory commands. No model calls and no desktop side effects.</summary>
public static class MemorySkill
{
    const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static bool TryHandle(string text, bool final, MemoryStore store, out string spokenReply, out string overlayText)
    {
        spokenReply = "";
        overlayText = "";
        if (!final || string.IsNullOrWhiteSpace(text)) return false;
        store ??= MemoryStore.I;
        string input = Clean(text);

        if (TryCorrection(input, store, out spokenReply, out overlayText)) return true;
        if (TryReminder(input, store, out spokenReply, out overlayText)) return true;
        if (TryRemember(input, store, out spokenReply, out overlayText)) return true;
        if (TryForget(input, store, out spokenReply, out overlayText)) return true;
        if (TryRecall(input, store, out spokenReply, out overlayText)) return true;
        return false;
    }

    public static MemoryEncodeResult Observe(string text, bool final, MemoryStore store, string source, string context = null)
    {
        if (!final || string.IsNullOrWhiteSpace(text)) return MemoryEncodeResult.NotObserved();
        store ??= MemoryStore.I;
        string input = TrimTerminal(Clean(text));
        if (LooksLikeQuestionOrCommand(input)) return MemoryEncodeResult.NotObserved();
        if (MemoryStore.ContainsSecret(input, out _)) return store.Remember(input, source: source ?? "passive", context: context);

        bool personalFact =
            Regex.IsMatch(input, @"^my\s+name\s+is\s+.{2,}$", Rx) ||
            Regex.IsMatch(input, @"^my\s+(?!name\b)(?:[a-z]+(?:\s+[a-z]+){0,2}?)(?:'s)?\s+name\s+is\s+.{2,}$", Rx) ||
            Regex.IsMatch(input, @"^i\s+(?:prefer|like|love|hate)\s+.{2,}$", Rx) ||
            Regex.IsMatch(input, @"^i\s+work\s+(?:at|for)\s+.{2,}$", Rx) ||
            Regex.IsMatch(input, @"^i\s+live\s+in\s+.{2,}$", Rx) ||
            Regex.IsMatch(input, @"^(?:i\s+am|i'm)\s+working\s+on\s+.{2,}$", Rx);
        if (personalFact)
        {
            return store.Remember(input, MemoryKind.Semantic, importance: 0.58, confidence: 0.72,
                source: string.IsNullOrWhiteSpace(source) ? "passive" : source, context: context);
        }

        bool completedEpisode =
            Regex.IsMatch(input, @"^i\s+(?:just\s+)?(?:finished|completed)\s+.{2,}$", Rx) ||
            Regex.IsMatch(input, @"^i'm\s+done\s+(?:with\s+)?.{2,}$", Rx) ||
            Regex.IsMatch(input, @"^i\s+am\s+done\s+(?:with\s+)?.{2,}$", Rx);
        if (completedEpisode)
        {
            return store.Remember(input, MemoryKind.Episodic, importance: 0.5, confidence: 0.68,
                source: string.IsNullOrWhiteSpace(source) ? "passive" : source, context: context);
        }

        return MemoryEncodeResult.NotObserved();
    }

    static bool TryCorrection(string input, MemoryStore store, out string spoken, out string overlay)
    {
        spoken = "";
        overlay = "";
        var match = Regex.Match(input, @"^(?:(?:actually|wait|no)\s*[,:;\-]?\s+|correction\s*[,:;\-]?\s+|correct\s+that\s*[,:;\-]?\s+)(.+)$", Rx);
        if (!match.Success) return false;
        string payload = TrimTerminal(match.Groups[1].Value);
        if (payload.Length != 0 && MemoryStore.ContainsSecret(payload, out _))
        {
            spoken = MemoryStore.SecretRejectionMessage;
            overlay = "memory: correction refused";
            return true;
        }
        string subject = MemoryStore.InferSubject(payload);
        if (payload.Length == 0 || subject.Length == 0) return false;
        bool hasStoredSubject = store.Snapshot(includeArchived: true)
            .Any(i => i.Subject == subject && string.IsNullOrEmpty(i.SupersededBy));
        if (!hasStoredSubject) return false;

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
        if (Regex.IsMatch(bareInput, @"^(?:please\s+)?(?:remember(?:\s+that)?|don'?t\s+forget(?:\s+that)?|do\s+not\s+forget(?:\s+that)?|make\s+a\s+note|note\s+that)$", Rx))
        {
            spoken = "What should I remember?";
            overlay = "memory: missing payload";
            return true;
        }
        var patterns = new[]
        {
            @"^(?:please\s+)?remember\s+(?:that\s+)?(.+)$",
            @"^(?:please\s+)?don'?t\s+forget\s+(?:that\s+)?(.+)$",
            @"^(?:please\s+)?do\s+not\s+forget\s+(?:that\s+)?(.+)$",
            @"^(?:please\s+)?make\s+a\s+note\s+that\s+(.+)$",
            @"^(?:please\s+)?note\s+that\s+(.+)$"
        };
        foreach (string pattern in patterns)
        {
            var match = Regex.Match(input, pattern, Rx);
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

        if (Regex.IsMatch(bare, @"^(?:please\s+)?forget(?:\s+about)?$", Rx))
        {
            spoken = "What should I forget?";
            overlay = "memory: missing forget query";
            return true;
        }

        if (Regex.IsMatch(bare, @"^(?:please\s+)?forget\s+(?:that|this|it)$", Rx))
        {
            int count = store.ForgetLast();
            spoken = count == 0 ? "There isn't a recent memory for me to forget." : count == 1 ? "Forgotten." : "I forgot " + count + " memories.";
            overlay = count == 0 ? "memory: nothing recent" : "memory: forgot last";
            return true;
        }

        if (Regex.IsMatch(bare, @"^(?:please\s+)?(?:forget\s+everything|forget\s+all\s+(?:memories|memory)|clear\s+(?:all\s+)?(?:memories|memory))$", Rx))
        {
            int count = store.ForgetAllNonPinned();
            spoken = count == 0 ? "There were no unpinned memories to clear." :
                count == 1 ? "I cleared 1 unpinned memory." : "I cleared " + count + " unpinned memories.";
            overlay = "memory: cleared " + count;
            return true;
        }

        var match = Regex.Match(bare, @"^(?:please\s+)?forget\s+(?:about\s+|the\s+memory\s+about\s+)(.+)$", Rx);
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
        bool nameQuestion = Regex.IsMatch(bare, @"^(?:what's|whats|what\s+is)\s+my\s+name$", Rx) ||
                            Regex.IsMatch(bare, @"^who\s+am\s+i$", Rx);
        bool aboutMe = Regex.IsMatch(bare, @"^(?:what\s+do\s+you\s+(?:remember|know)\s+about\s+me)$", Rx);
        string query = null;

        if (!nameQuestion && !aboutMe)
        {
            var patterns = new[]
            {
                @"^what\s+do\s+you\s+remember\s+about\s+(.+)$",
                @"^what\s+did\s+i\s+tell\s+you\s+about\s+(.+)$",
                @"^what\s+do\s+you\s+know\s+about\s+(.+)$",
                @"^what(?:'s|\s+is)\s+my\s+(.+)$",
                @"^do\s+you\s+remember\s+(?:about\s+)?(.+)$"
            };
            foreach (string pattern in patterns)
            {
                var match = Regex.Match(bare, pattern, Rx);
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
                spoken = "You told me " + MemoryStore.DescribeAge(nameItem.CreatedUtc, store.NowUtc) + " that " + SecondPerson(nameItem.Text) + ".";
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
                         ": " + SecondPerson(related.Item.Text) + ".";
                overlay = "memory: associative recall";
                return true;
            }
            spoken = nameQuestion ? "You haven't told me your name yet." : "I don't have anything stored about that yet.";
            overlay = "memory: no recall";
            return true;
        }

        if (direct.Count == 1)
        {
            spoken = "You told me " + direct[0].Age + " that " + SecondPerson(direct[0].Item.Text) + ".";
        }
        else
        {
            spoken = "I remember a few things: " + string.Join("; ", direct.Select(h => h.Age + ", " + SecondPerson(h.Item.Text))) + ".";
        }
        overlay = "memory: recall " + direct.Count;
        return true;
    }

    static bool TryReminder(string input, MemoryStore store, out string spoken, out string overlay)
    {
        spoken = "";
        overlay = "";
        var start = Regex.Match(input, @"^remind\s+me\b\s*(.*)$", Rx);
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
        if (parsed.BadTime)
        {
            spoken = "I heard the reminder, but I couldn't understand the time. Try 'at 3 PM', 'in 10 minutes', or 'tomorrow at 9'.";
            overlay = "memory: reminder time unclear";
            return true;
        }
        if (parsed.MissingSchedule)
        {
            spoken = "When should I remind you to " + parsed.Task + "?";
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

        if (parsed.Trigger.Length != 0)
        {
            string app = parsed.Trigger.StartsWith("open:", StringComparison.Ordinal) ? parsed.Trigger.Substring(5) : parsed.Trigger;
            spoken = "I'll remind you to " + parsed.Task + " when you open " + app + ".";
            overlay = "memory: trigger reminder";
        }
        else
        {
            string when = FormatLocalTime(parsed.DueLocal.Value, store.NowLocal);
            spoken = "I'll remind you to " + parsed.Task + " " + when + ".";
            overlay = "memory: timed reminder";
        }
        return true;
    }

    static ParsedReminder ParseReminder(string rest, DateTime nowLocal)
    {
        string input = TrimTerminal(rest);

        var trigger = Regex.Match(input, @"\bwhen\s+i\s+open\s+(.+)$", Rx);
        if (trigger.Success)
        {
            string task = TrimTerminal(input.Substring(0, trigger.Index));
            string app = TrimTerminal(trigger.Groups[1].Value);
            if (task.Length == 0) return ParsedReminder.NeedsTask();
            if (app.Length == 0) return ParsedReminder.NeedsTask();
            return new ParsedReminder(task, null, "open:" + TriggerKey(app), false, false, false);
        }

        var relative = Regex.Match(input, @"^(.*?)\s+in\s+(a|an|\d+)\s*(minutes?|mins?|hours?|hrs?)\s*$", Rx);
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

        var tomorrow = Regex.Match(input, @"^(.*?)\s+tomorrow\s+at\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)?\s*$", Rx);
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

        var at = Regex.Match(input, @"^(.*?)\s+at\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)?\s*$", Rx);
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

        var tonight = Regex.Match(input, @"^(.*?)\s+tonight\s*$", Rx);
        if (tonight.Success)
        {
            string task = TrimTerminal(tonight.Groups[1].Value);
            if (task.Length == 0) return ParsedReminder.NeedsTask();
            DateTime due = nowLocal.Date.AddHours(20);
            if (due <= nowLocal) due = due.AddDays(1);
            return new ParsedReminder(task, StripKind(due), "", false, false, false);
        }

        bool timeCue = Regex.IsMatch(input, @"\b(?:at|in|tomorrow|tonight)\b", Rx);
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
        string key = Regex.Replace((app ?? "").ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        return key.Length == 0 ? "application" : key;
    }

    static string SecondPerson(string text)
    {
        string value = TrimTerminal(text ?? "");
        if (value.Length == 0) return value;
        value = Regex.Replace(value, @"^my\s+name\s+is\s+", "your name is ", Rx);
        value = Regex.Replace(value, @"^i\s+prefer\s+", "you prefer ", Rx);
        value = Regex.Replace(value, @"^i\s+(like|love|hate)\s+", m => "you " + m.Groups[1].Value.ToLowerInvariant() + " ", Rx);
        value = Regex.Replace(value, @"^i\s+work\s+", "you work ", Rx);
        value = Regex.Replace(value, @"^i\s+live\s+", "you live ", Rx);
        value = Regex.Replace(value, @"^i\s+am\s+working\s+on\s+", "you're working on ", Rx);
        value = Regex.Replace(value, @"^i'm\s+working\s+on\s+", "you're working on ", Rx);
        value = Regex.Replace(value, @"^i\s+am\s+", "you are ", Rx);
        value = Regex.Replace(value, @"^i'm\s+", "you're ", Rx);
        value = Regex.Replace(value, @"^i\s+just\s+", "you just ", Rx);
        value = Regex.Replace(value, @"^i\s+", "you ", Rx);
        value = Regex.Replace(value, @"^my\s+", "your ", Rx);
        return value;
    }

    static bool LooksLikeQuestionOrCommand(string input)
    {
        if (input.EndsWith("?", StringComparison.Ordinal)) return true;
        return Regex.IsMatch(input,
            @"^(?:what|when|where|who|why|how|do|does|did|can|could|would|should|is|are|was|were|please|open|launch|start|close|click|type|press|scroll|play|pause|search|find|go|remind|remember|forget|say|write|create|make)\b",
            Rx);
    }

    static string Clean(string text)
    {
        return Regex.Replace((text ?? "").Replace('’', '\''), "\\s+", " ").Trim();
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
