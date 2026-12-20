using System.Diagnostics;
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
        "hey feather ", "feather ", "hey jarvis ", "jarvis ", "hey lightning ", "lightning ", "hey canary ", "canary ", "ok jarvis "
    };

    static readonly string[] CorrectionPrefixes =
    {
        "nope ", "no ", "actually ", "instead ", "i meant ", "i mean ", "wait ", "hold on ", "never mind ", "cancel that "
    };

    const string SpeedOnPattern =
        @"as\s+fast\s+as\s+you\s+can" +
        @"|as\s+fast\s+as\s+possible" +
        @"|fast\s+as\s+you\s+can" +
        @"|fast\s+as\s+possible" +
        @"|max\s+speed|maximum\s+speed|lightning\s+mode|full\s+speed|go\s+nuts|turbo\s+mode|hurry\s+up|do\s+it\s+fast";

    static readonly Regex SpeedPrefixRx = new(@"^(?:" + SpeedOnPattern + @")(?:\s+|$)", RegexOptions.Compiled);
    static readonly Regex SpeedSuffixRx = new(@"\s*(?:" + SpeedOnPattern + @")$", RegexOptions.Compiled);
    static readonly Regex RawSpeedSuffixRx = new(@"(?:^|\s+)(?:" + SpeedOnPattern + @")\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpeedOffRx = new(@"\b(normal speed|slow down|slow mode|regular speed|calm down|stop lightning)\b", RegexOptions.Compiled);
    static readonly Regex PayloadControlRx = new(@"^(?<verb>say|speak|tell (?:me|them|him|her)|type|write)\s+(?<rest>.+)$", RegexOptions.Compiled);
    static readonly Regex PayloadRawRx = new(@"^\s*(?:say|speak|tell\s+(?:me|them|him|her)|type|write)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex DictatedQuoteRx = new(@"^(?:open\s+quote|quote)\s+(?<body>.*?)(?:\s+(?:close\s+quote|unquote))$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    readonly Voice voice;
    readonly object gate = new();
    readonly HashSet<string> utteranceKeys = new(StringComparer.Ordinal);
    readonly List<Task> workTasks = new();
    CancellationTokenSource cts = new();
    bool suppressVoiceUntilFinal;
    bool voiceUtteranceActive;
    int voiceRouting;
    bool correctionActive;
    string correctionAnchor = "";
    int activeWork;

    public bool SpeedMode { get; private set; }
    public string CurrentTask { get; private set; } = "";
    public bool Busy => Volatile.Read(ref activeWork) > 0;
    internal event Action LocalAction;
    internal event Action<string, bool> Question;
    internal event Action Stopped;

    internal Action<string, bool> SpeakOverride;

    public Brain(Voice v)
    {
        voice = v;
        if (v != null) v.Heard += OnHeard;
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
        return rawIndex >= 0 && rawIndex < n.Raw.Length ? n.Raw.Substring(rawIndex) : "";
    }

    static int StripWake(NormalizedText n, int start, int end)
    {
        string s = Segment(n, start, end);
        if (s.StartsWith("hey lightning mode", StringComparison.Ordinal)) return start + "hey ".Length;
        foreach (var wake in WakePrefixes)
        {
            if (!s.StartsWith(wake, StringComparison.Ordinal)) continue;
            string remainder = s.Substring(wake.Length);
            if (wake == "lightning " && (remainder == "mode" || remainder.StartsWith("mode ", StringComparison.Ordinal))) continue;
            return start + wake.Length;
        }
        return start;
    }

    static readonly string[] PolitePrefixes =
    {
        "please ", "can you ", "could you ", "would you ", "will you ", "can u ", "could u ", "would u "
    };

    static int StripPoliteness(NormalizedText n, int start, int end)
    {
        for (int guard = 0; guard < 2; guard++)
        {
            string s = Segment(n, start, end);
            bool matched = false;
            foreach (string prefix in PolitePrefixes)
            {
                if (!s.StartsWith(prefix, StringComparison.Ordinal)) continue;
                start += prefix.Length;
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

    void OnHeard(string raw, float conf, bool final)
    {
        raw ??= "";
        Overlay.I?.Heard(raw.Trim(), final);
        lock (gate)
        {
            if (suppressVoiceUntilFinal)
            {
                if (final) EndVoiceUtteranceLocked();
                return;
            }
            if (!final && !string.IsNullOrWhiteSpace(raw)) voiceUtteranceActive = true;
        }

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

    internal void InjectHeard(string raw, bool final, float conf = 1f) => OnHeard(raw, conf, final);

    /// <summary>Submits one typed command through the same router. Each submission is its own final utterance.</summary>
    public void Submit(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Overlay.I?.Heard(text.Trim(), true);
        try { Route(text, true, 1f, true); }
        catch (Exception ex) { Overlay.I?.Log("error: " + ex.Message, 0, false); }
        try { MemorySkill.Observe(text, true, MemoryStore.I, "typed"); } catch { }
    }

    // ---------- routing ----------

    void Route(string raw, bool final, float conf, bool direct)
    {
        raw = FuzzyCommands.Normalize(raw);
        var n = NormalizeMap(raw);
        if (n.Text.Length == 0) return;
        int start = 0, end = n.Text.Length;
        if (!n.Text.StartsWith("lightning mode", StringComparison.Ordinal)) start = StripWake(n, start, end);
        start = StripPoliteness(n, start, end);
        bool addressed = start > 0;
        string initial = Segment(n, start, end);
        if (initial.Length == 0) return;

        // Stop is intentionally evaluated before command rewriting so it works mid-action.
        if (IsStopText(initial.TrimEnd('.')))
        {
            bool possibleCorrectionPrefix = initial == "wait" || initial == "hold on";
            if ((final || !possibleCorrectionPrefix) && (final || initial.Length <= 10 || initial.StartsWith("stop ", StringComparison.Ordinal))) StopAll();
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
                bool newCorrection = direct || MarkCorrection(prefixedSegment);
                if (newCorrection) { MarkLocalAction(); CancelTask(); }
                start += correctionLength;
                if (start >= end) return;
                continue;
            }
            if (TryStripSpeedPrefix(n, ref start, end))
            {
                speedWanted = true;
                continue;
            }
            break;
        }

        // Say/type are terminal: their payload is data, never a nested command.
        // Preserve the pre-existing "tell me the time" skill, which would otherwise look like a say payload.
        string payloadCandidate = Segment(n, start, end);
        var mWriteIn = Regex.Match(payloadCandidate, @"^(?:type|write)\s+(.+?)\s+(?:in|into|to)\s+(.+)$");
        if (mWriteIn.Success && final)
        {
            string textToType = mWriteIn.Groups[1].Value.Trim();
            string appArg = CleanAppArg(mWriteIn.Groups[2].Value);
            string resolvedWrite = ResolveApp(appArg);
            if (resolvedWrite != null)
            {
                bool alreadyOpenWrite = WasOpenedThisUtterance(resolvedWrite);
                FireSync("open-type:" + resolvedWrite + ":" + textToType, ct => DoOpenAndType(resolvedWrite, textToType, ct, alreadyOpenWrite), direct);
                return;
            }
        }
        if (!Regex.IsMatch(payloadCandidate, @"^(?:what time is it|what's the time|whats the time|tell me the time)\b") &&
            Regex.IsMatch(payloadCandidate, @"^(?:what|what's|who|which|how|where|when|why|explain|summari[sz]e|describe|translate|read|help me|tell me (?:about|what|why|how)|can you (?:see|hear|explain|tell|read))\b"))
        {
            Question?.Invoke(RawFrom(n, start), final);
            return;
        }
        bool tellTime = Regex.IsMatch(payloadCandidate, @"^tell me (?:the time|what time is it|what's the time|whats the time|current time)$");
        if (!tellTime && TryParsePayloadCommand(n, start, end, out string payload, out bool payloadSpeed, out bool isType))
        {
            speedWanted |= payloadSpeed;
            ApplySpeed(speedWanted, final, direct);
            if (!final) return;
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

        while (TryStripSpeedSuffix(n, start, ref end)) speedWanted = true;
        ApplySpeed(speedWanted, final, direct);

        string t = Segment(n, start, end);
        if (t.Length == 0) return;

        if (SpeedOffRx.IsMatch(t))
        {
            if (direct || TryMarkUtterance("speed:off"))
            {
                MarkLocalAction();
                EnableSpeed(false, final);
            }
            return;
        }

        // --- compound familiar workflows (deterministic, no model round trip) ---
        var mOpenType = Regex.Match(t, @"^(?:open|launch|start)\s+(.+?)\s+(?:and|then)\s+(?:type|write)\s+(.+)$");
        if (mOpenType.Success && final)
        {
            string appArg = CleanAppArg(mOpenType.Groups[1].Value);
            string resolvedOpen = ResolveApp(appArg);
            if (resolvedOpen != null)
            {
                string payloadText = mOpenType.Groups[2].Value.Trim();
                bool alreadyOpen = WasOpenedThisUtterance(resolvedOpen);
                FireSync("open-type:" + resolvedOpen + ":" + payloadText, ct => DoOpenAndType(resolvedOpen, payloadText, ct, alreadyOpen), direct);
                return;
            }
        }
        var mOpenSearch = Regex.Match(t, @"^(?:open|launch|start)\s+(.+?)\s+(?:and|then)\s+(?:search|look up|google)\s+(?:for\s+)?(.+)$");
        if (mOpenSearch.Success && final)
        {
            string query = mOpenSearch.Groups[2].Value.Trim();
            FireSync("open-search:" + query, ct => DoOpenUrl("https://www.google.com/search?q=" + Uri.EscapeDataString(query), "search " + query, ct), direct);
            return;
        }

        // --- OPEN APP / URL (partial-safe by design) ---
        var mOpen = Regex.Match(t, @"^(?:open|launch|start|bring up|pull up|run|go to|take me to)\s+(.+)$");
        if (mOpen.Success)
        {
            string arg = CleanAppArg(mOpen.Groups[1].Value);
            if (arg.Length > 0)
            {
                string app = ResolveApp(arg) ?? FuzzyCommands.ResolveApp(arg, Apps);
                if (app != null)
                {
                    FireSync("open:" + app, ct => DoOpenApp(app, ct), direct);
                    return;
                }
                if (arg.Contains(".com") || arg.Contains(".net") || arg.Contains(".org") || arg.Contains(".io") ||
                    arg.StartsWith("http") || arg.Contains("www.") || arg.Contains("youtube") || arg.Contains("google"))
                {
                    string url = arg.StartsWith("http") ? arg : "https://" + Regex.Replace(arg.Replace(" ", ""), @"^(www\.)?", "www.");
                    if (!url.Contains("://")) url = "https://" + url;
                    FireSync("url:" + url, ct => DoOpenUrl(url, arg, ct), direct);
                    return;
                }
            }
        }

        // --- named task skills ---
        if (HasWord(t, "2048") && Regex.IsMatch(t, @"\b(play|open|start|launch)\b"))
        {
            Fire("play:2048", DoPlay2048, direct);
            return;
        }
        if (Regex.IsMatch(t, @"\b(post (this|it|that)? ?to instagram|post on instagram|instagram post|upload to instagram)\b"))
        {
            FireSync("skill:instagram", ct => DoOpenUrl("https://www.instagram.com/", "instagram", ct), direct);
            return;
        }
        if (Regex.IsMatch(t, @"\b(tweet this|post this to (twitter|x)|post on (twitter|x)|tweet)\b"))
        {
            FireSync("skill:tweet", ct => DoOpenUrl("https://x.com/compose/post", "x", ct), direct);
            return;
        }

        var mSearch = Regex.Match(t, @"^(?:search|google|look up|search for)\s+(.+)$");
        if (mSearch.Success && final)
        {
            string q = mSearch.Groups[1].Value.Trim();
            FireSync("search:" + q, ct => DoOpenUrl("https://www.google.com/search?q=" + Uri.EscapeDataString(q), "search " + q, ct), direct);
            return;
        }

        // --- media / volume / system. Close and lock wait for a final because they can destroy or hide work. ---
        if (Regex.IsMatch(t, @"\b(volume up|turn it up|louder|turn up the volume)\b"))
        {
            FireQuick("vol:up", "volume up", token =>
            {
                int count = SpeedMode ? 8 : 3;
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    Actions.VolumeUp();
                }
            }, direct);
            return;
        }
        if (Regex.IsMatch(t, @"\b(volume down|turn it down|quieter|turn down the volume)\b"))
        {
            FireQuick("vol:dn", "volume down", token =>
            {
                int count = SpeedMode ? 8 : 3;
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    Actions.VolumeDown();
                }
            }, direct);
            return;
        }
        if (Regex.IsMatch(t, @"\b(mute|unmute|mute the volume)\b")) { FireQuick("vol:mute", "mute", _ => Actions.Mute(), direct); return; }
        if (Regex.IsMatch(t, @"\b(pause (the )?(music|video|song|it)|play (the )?(music|song)|play pause|resume)\b")) { FireQuick("media:playpause", "play/pause", _ => Actions.MediaPlayPause(), direct); return; }
        if (Regex.IsMatch(t, @"\b(next (track|song)|skip (this|the) (track|song))\b")) { FireQuick("media:next", "next track", _ => Actions.MediaNext(), direct); return; }
        if (Regex.IsMatch(t, @"\b(previous (track|song)|last (track|song))\b")) { FireQuick("media:prev", "previous track", _ => Actions.MediaPrev(), direct); return; }
        if (Regex.IsMatch(t, @"\b(show desktop|minimize everything|minimize all)\b")) { FireQuick("win:desktop", "show desktop", _ => Actions.ShowDesktop(), direct); return; }
        if (Regex.IsMatch(t, @"\b(switch window|alt tab|next window)\b")) { FireQuick("win:switch", "switch window", _ => Actions.SwitchWindow(), direct); return; }
        if (final && Regex.IsMatch(t, @"\b(close (this )?window|close the window)\b")) { FireQuick("win:close", "close window", _ => Actions.CloseWindow(), direct); return; }
        if (final && Regex.IsMatch(t, @"\b(lock (my )?(pc|computer|screen|windows)|lock it)\b")) { FireQuick("sys:lock", "lock pc", _ => Actions.Lock(), direct); return; }
        if (Regex.IsMatch(t, @"\b(take a screenshot|screenshot|screen shot|grab the screen)\b"))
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
        if (Regex.IsMatch(t, @"\b(what time is it|what's the time|whats the time|tell me the time|current time)\b"))
        {
            FireQuick("sys:time", "time", token =>
            {
                string nowText = DateTime.Now.ToString("h:mm tt", CultureInfo.InvariantCulture);
                Overlay.I?.Heard(nowText, true);
                AnnotationBoard.I?.ShowResponse(nowText);
            }, direct);
            return;
        }

        // --- final-only actions ---
        if (!final) return;

        var mClick = Regex.Match(t, @"^(?:click|tap|press)\s+(.+)$");
        if (mClick.Success)
        {
            string target = mClick.Groups[1].Value.Trim();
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
        if (t == "clear" || t == "clear log") { MarkLocalAction(); Overlay.I?.ClearLog(); return; }
        if (final && LooksLikeActionTask(raw))
        {
            string goal = RawFrom(n, start);
            if (goal.Length > 0)
            {
                Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                return;
            }
        }
        if (direct || addressed || raw.EndsWith('?') || final) Question?.Invoke(raw, true);
    }

    static bool LooksLikeActionTask(string raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0 || s.EndsWith('?')) return false;
        if (Regex.IsMatch(s, @"^(?:what|why|how|who|when|where|which|is|are|do|does|did|can you (?:see|hear|tell|explain|read)|could you (?:see|hear|tell|explain|read))\b")) return false;
        if (Regex.IsMatch(s, @"^(?:please\s+)?(?:open|launch|start|create|make|write|type|press|click|tap|scroll|drag|move|copy|paste|save|download|upload|rename|fill|set|change|turn|enable|disable|add|remove|find|go to|navigate|switch|close|minimize|maximize|select|delete|play|build|edit|send|post|search|google|look up|call|schedule|book|order)\b"))
            return true;
        return Regex.IsMatch(s, @"\b(?:and then|then)\b.*\b(?:open|type|click|press|search|write|save|close|scroll|drag)\b");
    }

    static bool IsStopText(string t)
    {
        if (t == "stop" || t == "stop it" || t == "cancel" || t == "abort" || t == "never mind" || t == "nevermind" ||
            t == "shut up" || t == "be quiet" || t == "quiet" || t == "wait" || t == "hold on" || t == "wait wait" ||
            t == "stop stop" || t == "stop everything")
            return true;
        return t.StartsWith("stop ", StringComparison.Ordinal) && t.Length < 16;
    }

    static bool HasWord(string text, string word) => Regex.IsMatch(text, @"\b" + Regex.Escape(word) + @"\b");
    static string Clip(string s) => s.Length > 28 ? s.Substring(0, 27) + "…" : s;

    static string CleanAppArg(string s)
    {
        s = Regex.Replace(s, @"\b(please|for me|now|right now|up|the|my|app|application|program|window|tab)\b", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        var conjunction = Regex.Match(s, @"\s+and\s+");
        return conjunction.Success ? s.Substring(0, conjunction.Index).Trim() : s;
    }

    static readonly (string[] aliases, string target, string label)[] Apps =
    {
        (new[] { "notepad", "note pad", "notes", "note app", "notes app", "text editor" }, "notepad.exe", "notepad"),
        (new[] { "calculator", "calc" }, "calc.exe", "calculator"),
        (new[] { "file explorer", "explorer", "files", "my files" }, "explorer.exe", "explorer"),
        (new[] { "chrome", "google chrome" }, "chrome.exe", "chrome"),
        (new[] { "edge", "microsoft edge" }, "msedge.exe", "edge"),
        (new[] { "settings", "windows settings", "setting" }, "ms-settings:", "settings"),
        (new[] { "spotify" }, "spotify.exe", "spotify"),
        (new[] { "discord" }, "discord.exe", "discord"),
        (new[] { "steam" }, "steam.exe", "steam"),
        (new[] { "vs code", "vscode", "visual studio code", "code" }, "code", "vs code"),
        (new[] { "terminal", "windows terminal", "powershell", "command prompt", "cmd" }, "wt.exe", "terminal"),
        (new[] { "task manager", "taskmgr" }, "taskmgr.exe", "task manager"),
        (new[] { "paint", "ms paint" }, "mspaint.exe", "paint"),
        (new[] { "photos", "photo app" }, "explorer.exe", "photos"),
        (new[] { "camera" }, "microsoft.windows.camera:", "camera"),
        (new[] { "store", "microsoft store" }, "ms-windows-store:", "store"),
        (new[] { "browser", "the internet", "internet", "google" }, "https://www.google.com/", "browser"),
        (new[] { "youtube" }, "https://www.youtube.com/", "youtube"),
        (new[] { "gmail", "email", "mail" }, "https://mail.google.com/", "gmail"),
        (new[] { "twitter", "x" }, "https://x.com/", "x"),
        (new[] { "instagram", "insta" }, "https://www.instagram.com/", "instagram"),
        (new[] { "chatgpt" }, "https://chatgpt.com/", "chatgpt"),
    };

    static string ResolveApp(string arg)
    {
        string a = arg.Trim();
        foreach (var (aliases, target, label) in Apps)
        {
            foreach (var al in aliases)
            {
                if (a == al || Regex.IsMatch(a, @"\b" + Regex.Escape(al) + @"\b")) return label + "|" + target;
            }
        }
        return null;
    }

    // ---------- work execution, dedupe, cancellation ----------

    bool TryMarkUtterance(string key)
    {
        lock (gate) return !suppressVoiceUntilFinal && utteranceKeys.Add(key);
    }

    bool TryMarkAndCapture(string key, bool direct, out CancellationToken ct)
    {
        lock (gate)
        {
            ct = cts.Token;
            if (direct) return true;
            return !suppressVoiceUntilFinal && utteranceKeys.Add(key);
        }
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
        if (!TryMarkAndCapture(key, direct, out CancellationToken ct)) return;
        MarkLocalAction();
        StopSpeaking();
        Interlocked.Increment(ref activeWork);
        CurrentTask = key;

        Task task;
        try
        {
            task = Task.Run(() => RunWork(act, ct));
        }
        catch
        {
            Interlocked.Decrement(ref activeWork);
            throw;
        }

        lock (gate) workTasks.Add(task);
        _ = task.ContinueWith(t =>
        {
            lock (gate) workTasks.Remove(t);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    async Task RunWork(Func<CancellationToken, Task> act, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            Overlay.I?.Flash();
            await act(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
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

    // ---------- action implementations ----------

    void DoOpenApp(string resolved, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        string label = resolved.Split('|')[0];
        string target = resolved.Split('|')[1];
        IntPtr before = Actions.ForegroundWindow();
        bool ok = Actions.OpenTarget(target);
        ct.ThrowIfCancellationRequested();
        Overlay.I?.Log((ok ? "opened " : "couldn't open ") + label, sw.Elapsed.TotalMilliseconds, ok);
        AnnotationBoard.I?.ShowResponse((ok ? "Opened " : "Couldn't open ") + label);
        Overlay.I?.Flash();
        if (ok) ShowControl(before, target, label, ct);
        if (ok && SpeedMode) Speak("done", true, ct);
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
        IntPtr before = Actions.ForegroundWindow();
        bool ok = Actions.OpenTarget(url);
        ct.ThrowIfCancellationRequested();
        Overlay.I?.Log((ok ? "opened " : "couldn't open ") + label, sw.Elapsed.TotalMilliseconds, ok);
        AnnotationBoard.I?.ShowResponse((ok ? "Opened " : "Couldn't open ") + label);
        Overlay.I?.Flash();
        if (ok) ShowControl(before, url, label, ct);
        if (ok && SpeedMode) Speak("done", true, ct);
    }

    void DoQuick(string label, Action<CancellationToken> action, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        action(ct);
        ct.ThrowIfCancellationRequested();
        Overlay.I?.Log(label, sw.Elapsed.TotalMilliseconds, true);
        Overlay.I?.Flash();
    }

    async Task DoPlay2048(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string outcome = await BrowserSkills.PlayAsync(50, () => SpeedMode, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Overlay.I?.Log(outcome, sw.Elapsed.TotalMilliseconds, true);
        Overlay.I?.Flash();
        if (SpeedMode) Speak("done", true, ct);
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
        Overlay.I?.Flash();
        if (SpeedMode) Speak("done", true, ct);
    }

    async Task DoAgentTask(string goal, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string outcome = await AgentLoop.RunAsync(goal, SpeedMode, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Overlay.I?.Log(outcome, sw.Elapsed.TotalMilliseconds, true);
        Overlay.I?.Heard(outcome, true);
        AnnotationBoard.I?.ShowResponse(outcome);
        Speak(outcome, SpeedMode, ct);
    }

    async Task DoClick(string target, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        Overlay.I?.Log("looking for: " + Clip(target), 0, true);
        IntPtr foreground = Actions.ForegroundWindow();
        ct.ThrowIfCancellationRequested();
        try
        {
            if (await AccessibleTarget.TryInvokeAsync(foreground, target, ct).ConfigureAwait(false))
            {
                var cursor = Actions.Cursor();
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
        // Measured local-VLM grounding was 0/8 correct on fresh scenes, so an unverified
        // pixel click is never dispatched. Only accessibility-confirmed targets are invoked.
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
        else voice?.SpeakNow(text, fast);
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
        CancellationTokenSource old;
        lock (gate)
        {
            old = cts;
            cts = new CancellationTokenSource();
        }
        try { old.Cancel(); } catch { }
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
        Overlay.I?.Log("stopped", 0, true);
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
        Overlay.I?.Log("stopped", 0, true);
        StopSpeaking();
        Stopped?.Invoke();
    }
}
