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
        @"|max\s+speed|maximum\s+speed|lightning\s+mode|full\s+speed|go\s+nuts|turbo\s+mode|hurry\s+up|do\s+it\s+fast";

    static readonly Regex SpeedPrefixRx = new(@"^(?:" + SpeedOnPattern + @")(?:\s+|$)", RegexOptions.Compiled);
    static readonly Regex SpeedSuffixRx = new(@"\s*(?:" + SpeedOnPattern + @")$", RegexOptions.Compiled);
    static readonly Regex RawSpeedSuffixRx = new(@"(?:^|\s+)(?:" + SpeedOnPattern + @")\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpeedOffRx = new(@"\b(normal (?:speed|mode)|slow down|slow mode|regular (?:speed|mode)|standard (?:speed|mode)|calm down|stop lightning|lightning(?: mode)? off)\b", RegexOptions.Compiled);
    static readonly Regex PureSpeedOffRx = new(@"^(?:(?:turn|switch|flip|put)\s+off\s+(?:the\s+)?lightning(?:\s+mode)?|(?:turn|switch|flip)\s+(?:the\s+)?lightning(?:\s+mode)?\s+off|(?:disable|exit|deactivate|leave|stop)\s+(?:the\s+)?lightning(?:\s+mode)?|lightning(?:\s+mode)?\s+off|normal\s+(?:speed|mode)|regular\s+(?:speed|mode)|standard\s+(?:speed|mode)|slow\s+down|slow\s+mode)$", RegexOptions.Compiled);
    static readonly Regex PureSpeedOnRx = new(@"^(?:(?:turn|switch|flip|put|make)\s+on\s+(?:the\s+)?(?:lightning|lighting|light)(?:\s+mode)?|(?:turn|switch|flip|make)\s+(?:it\s+)?(?:the\s+)?lightning(?:\s+mode)?(?:\s+on)?|(?:put\s+it\s+in|go\s+(?:into|to)?|enter|enable|activate|start|use)\s+(?:the\s+)?(?:lightning|lighting)(?:\s+mode)?|(?:lightning|lighting)(?:\s+mode)?(?:\s+on)?|go\s+(?:super\s+|really\s+|ultra\s+)?fast(?:er|est)?|speed\s+up|turbo(?:\s+mode)?)$", RegexOptions.Compiled);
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
    internal event Action QuitRequested;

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
        "yeah ", "yes ", "yep ", "ok ", "okay ", "alright ", "so ", "well ", "um ", "uh ",
        "please ", "can you ", "could you ", "would you ", "will you ", "can u ", "could u ", "would u "
    };

    static int StripPoliteness(NormalizedText n, int start, int end)
    {
        for (int guard = 0; guard < 4; guard++)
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
        // Handle bare greetings addressed directly to Feather ("Hello Feather.", "Hello? Hi, Father.").
        bool bareWakeGreeting = Regex.IsMatch(n.Text.TrimEnd('.', '!', '?'), @"^(?:(?:hey|hello|hi|yo)[.,?!\s]+)+(?:feather|father|further|finder|jarvis)$");
        if (initial.Length == 0 || bareWakeGreeting || Regex.IsMatch(initial.TrimEnd('.', '!', '?'), @"^(?:hello|hi|hey)(?:\s+(?:feather|father|further|finder|jarvis))?$"))
        {
            if ((addressed || bareWakeGreeting) && final)
            {
                const string hiReply = "Hey — what can I help with?";
                AgentLoop.RecordTurn(raw.Trim(), hiReply);
                AnnotationBoard.I?.ShowResponse(hiReply);
                Overlay.I?.Log("greeting", 0, true);
            }
            return;
        }

        // Local speaker-verification enrollment (CAM++ 29.6 MB CPU ONNX via sherpa-onnx; zero cloud/VRAM).
        if (final && Regex.IsMatch(initial.TrimEnd('.', '!', '?'), @"^(?:enroll|learn|save|register)\s+my\s+voice$"))
        {
            MarkLocalAction();
            bool ok = SpeakerGate.Enroll(SherpaAsr.LastUtteranceAudio, out string msg);
            if (!ok) msg = "Say a full sentence (2–3 seconds) and repeat \"enroll my voice\" — " + msg;
            AnnotationBoard.I?.ShowResponse(msg);
            Overlay.I?.Log(ok ? "voice enrolled" : "voice enroll needs more audio", 0, ok);
            return;
        }
        if (final && Regex.IsMatch(initial.TrimEnd('.', '!', '?'), @"^(?:forget|clear|reset|remove|delete)\s+my\s+voice(?:print)?$"))
        {
            MarkLocalAction();
            SpeakerGate.ClearVoiceprint();
            const string cleared = "Cleared voiceprint — Feather listens to all voices again.";
            AnnotationBoard.I?.ShowResponse(cleared);
            Overlay.I?.Log("voiceprint cleared", 0, true);
            return;
        }

        // Stop / quit are evaluated before command rewriting so they work mid-action.
        if (final && Regex.IsMatch(initial.TrimEnd('.'), @"^(?:close|quit|exit|shut\s*down|turn\s*off)\s+(?:yourself|feather|lightning)$"))
        {
            MarkLocalAction();
            QuitRequested?.Invoke();
            return;
        }
        // Voice approval / rejection while a high-risk click is paused under the orb.
        if (final && AgentLoop.WaitingForApproval)
        {
            string bare = initial.TrimEnd('.', '!', '?').Trim();
            if (bare is "confirm" or "yes confirm" or "approve" or "go ahead" or "yes go ahead" or "do it")
            {
                AgentLoop.TryAnswerApproval(true);
                MarkLocalAction();
                return;
            }
            if (bare is "no" or "deny" or "reject" or "dont" or "don't" or "abort" or "cancel")
            {
                AgentLoop.TryAnswerApproval(false);
                MarkLocalAction();
                return;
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
        if (IsStopText(initial))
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
            return;
        }

        // Pure Lightning on/off toggle must flip SpeedMode + golden HUD immediately — even mid-run —
        // without canceling or polluting an active AgentLoop goal.
        // Also collapse repeated toggle-stop-toggle utterances ("turn on lightning mode stop turn on lightning mode").
        string bareSpeed = Regex.Replace(initial.TrimEnd('.', '!', '?', ',').Trim(), @"\s+(?:please|now|right\s+now)$", "").Trim();
        var dupSpeed = Regex.Match(bareSpeed, @"^(turn\s+on\s+(?:the\s+)?(?:lightning|lighting|light)(?:\s+mode)?)[.,!?\s]+(?:stop|wait|no)[.,!?\s]+\1$");
        if (dupSpeed.Success) bareSpeed = dupSpeed.Groups[1].Value;
        // Handle "go super fast go fast as fast as possible lightning mode" cleanly without spawning an AgentLoop task.
        bool multiSpeedOnly = Regex.IsMatch(bareSpeed, @"^(?:(?:go\s+(?:super\s+|really\s+|ultra\s+)?fast(?:er|est)?|fast\s+as\s+(?:you\s+)?(?:possibly\s+)?can|as\s+fast\s+as\s+(?:you\s+(?:possibly\s+)?can|possible)|speed\s+up|turbo(?:\s+mode)?|(?:turn\s+on\s+)?(?:the\s+)?(?:lightning|lighting)(?:\s+mode)?)\s*[,.\s]*)+$");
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

        // Live mid-run voice steering: while AgentLoop is running, only steer on directed commands, corrections,
        // stop-conditions, or questions about Feather — never let filler/ghost/background speech pivot the run.
        if (final && AgentLoop.IsRunning && !Regex.IsMatch(initial.TrimEnd('.'), @"^(?:clear|clear log)$"))
        {
            string trimmed = raw.Trim();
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
                bool newCorrection = direct || MarkCorrection(prefixedSegment);
                // Never kill an active AgentLoop on a non-final partial utterance (e.g. "No clay.").
                if (newCorrection && (final || !AgentLoop.IsRunning)) { MarkLocalAction(); CancelTask(); }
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
        string rawPayloadCandidate = RawFrom(n, start);
        bool isQuotedType = Regex.IsMatch(rawPayloadCandidate, "^(?:type|write)\\s+[\"'“”]", RegexOptions.IgnoreCase) ||
                            Regex.IsMatch(payloadCandidate, @"^(?:type|write)\s+(?:open\s+)?quote\s+", RegexOptions.IgnoreCase);
        var mWriteIn = Regex.Match(payloadCandidate, @"^(?:type|write)\s+(.+?)\s+(?:in|into|to|on|at)\s+(.+)$");
        if (mWriteIn.Success && final && !isQuotedType)
        {
            string textToType = mWriteIn.Groups[1].Value.Trim();
            string targetPhrase = mWriteIn.Groups[2].Value.Trim();
            // Pronoun/deictic targets ("type hi in it", "type it in right there") go to the stateful AgentLoop.
            bool deicticTarget = Regex.IsMatch(targetPhrase, @"^(?:it|that|there|this|here|(?:right|over)\s+(?:there|here)|the\b|that\b|this\b|my\b)");
            bool pronounPayload = Regex.IsMatch(textToType, @"^(?:it|that|this|them|those)$");
            if (!deicticTarget && !pronounPayload)
            {
                string appArg = CleanAppArg(targetPhrase);
                string resolvedWrite = ResolveApp(appArg);
                if (resolvedWrite != null)
                {
                    bool alreadyOpenWrite = WasOpenedThisUtterance(resolvedWrite);
                    FireSync("open-type:" + resolvedWrite + ":" + textToType, ct => DoOpenAndType(resolvedWrite, textToType, ct, alreadyOpenWrite), direct);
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
            Regex.IsMatch(payloadCandidate, @"^(?:type|write)\s+(?:(?:in|into|inside|on|at)\s+\S|(?:it|that|this)\s+(?:(?:right|over)\s+)?(?:there|here)\b)"))
        {
            string goal = RawFrom(n, start);
            Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            return;
        }
        if (!Regex.IsMatch(payloadCandidate, @"^(?:what time is it|what's the time|whats the time|tell me the time)\b") &&
            (Regex.IsMatch(payloadCandidate, @"^(?:what|what's|who|which|how|where|when|why|see|hear|explain|summari[sz]e|describe|translate|read|tell me (?:about|what|why|how)|can you (?:see|hear|explain|tell|read)|do you (?:see|hear|know|think)|are you)\b") ||
             Regex.IsMatch(payloadCandidate, @"^(?:type|write|say|speak)\s+(?:using|with|via|by|through|on my|in my|properly|correctly|faster|better)\b") ||
             (raw.TrimEnd().EndsWith('?') && Regex.IsMatch(payloadCandidate, @"^(?:type|write|say|speak)\b") &&
              !Regex.IsMatch(raw, "[\"'“”]") &&
              !Regex.IsMatch(payloadCandidate, @"\b(?:in(?:\s+the)?\s+chat|to\s+the\s+model|and\s+(?:click\s+)?(?:send|say|type|press))\b"))))
        {
            if (direct || addressed || LooksLikeIntentionalQuestion(raw, payloadCandidate))
                Question?.Invoke(raw.Trim(), final);
            return;
        }
        // "say X in the chat" / "type and say X" / "say X and click send" -> AgentLoop (not TTS or Live Q&A).
        if (final && Regex.IsMatch(payloadCandidate, @"^(?:(?:type|write|say)\s+and\s+(?:say|type|send)|(?:say|tell|type|write)\b.*\b(?:in(?:\s+the)?\s+chat|to\s+the\s+(?:model|chat)|and\s+(?:click\s+)?send))\b"))
        {
            string goal = RawFrom(n, start);
            Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            return;
        }
        bool tellTime = Regex.IsMatch(payloadCandidate, @"^tell me (?:the time|what time is it|what's the time|whats the time|current time)$");
        bool isQuoted = Regex.IsMatch(rawPayloadCandidate, "^(?:say|speak|tell\\s+(?:me|them|him|her)|type|write)\\s+[\"'“”]", RegexOptions.IgnoreCase) ||
                        Regex.IsMatch(payloadCandidate, @"^(?:say|speak|tell\s+(?:me|them|him|her)|type|write)\s+(?:open\s+)?quote\s+", RegexOptions.IgnoreCase);
        if (!tellTime && TryParsePayloadCommand(n, start, end, out string payload, out bool payloadSpeed, out bool isType) &&
            (isQuoted || !raw.TrimEnd().EndsWith('?')))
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

        string preSpeed = Segment(n, start, end).TrimEnd('.', '!', '?', ',').Trim();
        if (SpeedOffRx.IsMatch(preSpeed) || PureSpeedOffRx.IsMatch(preSpeed))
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

        string t = Segment(n, start, end);
        if (speedWanted && Regex.IsMatch(t, @"^(?:(?:turn|switch|flip|put|go|enter|enable|activate|use|set|in)\s*(?:on|to|into)?|on)$")) return;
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

        // --- quick conversational "help me ..." -> AgentLoop when it mentions doing something, else LiveContext ---
        if (Regex.IsMatch(payloadCandidate, @"^help me\b"))
        {
            if (final && Regex.IsMatch(payloadCandidate, @"\b(?:open|click|type|write|close|kill|find|search|send|post|drag|scroll|fix|fill|set|switch|go to)\b"))
                Fire("agent:" + RawFrom(n, start), ct => DoAgentTask(RawFrom(n, start), ct), direct);
            else
                Question?.Invoke(raw.Trim(), final);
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

        // --- OPEN APP / URL (partial-safe for built-in OS apps; dynamic StartApps / AgentLoop otherwise) ---
        var mOpen = Regex.Match(t, @"^(?:open|launch|start|bring up|pull up|run|go to|take me to)\s+(.+)$");
        if (mOpen.Success)
        {
            string arg = CleanAppArg(mOpen.Groups[1].Value);
            // "start playing it" / "start typing" are action tasks, never app names ("open playing it").
            if (Regex.IsMatch(arg, @"^(?:playing|doing|working|talking|running|moving|typing|scrolling|clicking|searching|watching)\b"))
            {
                if (final)
                {
                    string goal = RawFrom(n, start);
                    Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                }
                return;
            }
            if (arg.Length > 0 && !Regex.IsMatch(arg, @"^(?:it|that|this|the|a|an)$"))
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
                if (arg.Contains(".com") || arg.Contains(".net") || arg.Contains(".org") || arg.Contains(".io") ||
                    arg.StartsWith("http") || arg.Contains("www."))
                {
                    string url = arg.StartsWith("http") ? arg : "https://" + Regex.Replace(arg.Replace(" ", ""), @"^(www\.)?", "www.");
                    if (!url.Contains("://")) url = "https://" + url;
                    FireSync("url:" + url, ct => DoOpenUrl(url, arg, ct), direct);
                    return;
                }
                // Non-hardcoded fallback: StartApps / taskbar UIA first, then visual AgentLoop for web apps, videos, games, etc.
                if (final && arg.Length >= 2 && !Regex.IsMatch(t, @"\b(?:and|then)\b"))
                {
                    // Multi-word web/entity requests ("openai launch video") skip StartApps and go straight to visible AgentLoop + discover.
                    if (arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3 ||
                        Regex.IsMatch(arg, @"\b(?:video|launch|latest|stream|email|inbox|post|page|channel)\b"))
                    {
                        string goal = RawFrom(n, start);
                        Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
                        return;
                    }
                    Fire("open-dyn:" + arg, ct => DoOpenDynamicAppAsync(arg, ct), direct);
                    return;
                }
            }
        }

        // --- generic kill / close / switch-to ANY running app (zero hardcoding!) ---
        if (final)
        {
            var mKill = Regex.Match(t, @"^(?:kill|force\s+close|force\s+quit|terminate|end|quit|exit)\s+(?:the\s+|my\s+)?(.+)$");
            if (mKill.Success)
            {
                string appTarget = CleanAppArg(mKill.Groups[1].Value);
                if (appTarget.Length >= 2 && appTarget is not ("yourself" or "feather" or "lightning" or "it" or "that" or "this"))
                {
                    FireSync("kill:" + appTarget, ct => DoKillApp(appTarget, true, ct), direct);
                    return;
                }
            }
            // Guard against "close chrome tab" stripping "tab" and killing the whole browser process!
            if (Regex.IsMatch(t, @"^close\s+.*\btab\b"))
            {
                FireQuick("key:closetab", "close tab", _ => Actions.PressKey("ctrl+w"), direct);
                return;
            }
            var mCloseApp = Regex.Match(t, @"^close\s+(?:the\s+|my\s+)?(.+)$");
            if (mCloseApp.Success)
            {
                string appTarget = CleanAppArg(mCloseApp.Groups[1].Value);
                if (appTarget.Length >= 2 && appTarget is not ("window" or "this" or "that" or "it" or "yourself" or "feather" or "lightning"))
                {
                    FireSync("close:" + appTarget, ct => DoKillApp(appTarget, false, ct), direct);
                    return;
                }
            }
            var mSwitchApp = Regex.Match(t, @"^(?:switch\s+to|focus|focus\s+on)\s+(?:the\s+|my\s+)?(.+)$");
            if (mSwitchApp.Success)
            {
                string appTarget = CleanAppArg(mSwitchApp.Groups[1].Value);
                if (appTarget.Length >= 2 && appTarget is not ("window" or "it" or "that"))
                {
                    Fire("focus:" + appTarget, ct => DoFocusAppAsync(appTarget, ct), direct);
                    return;
                }
            }
        }

        // Only explicit "google <query>" jumps straight to Google; "search <query>" goes to AgentLoop so it uses the active site/app's own search bar!
        var mSearch = Regex.Match(t, @"^google\s+(.+)$");
        if (mSearch.Success && final)
        {
            string q = mSearch.Groups[1].Value.Trim();
            FireSync("search:" + q, ct => DoOpenUrl("https://www.google.com/search?q=" + Uri.EscapeDataString(q), "search " + q, ct), direct);
            return;
        }

        // --- media / volume / system. Exact % and per-app audio run before generic volume/mute. ---
        var mAppVol = final ? Regex.Match(t, @"^(?:set|turn|put|change|drop|raise|lower)\s+(?:the\s+)?(this\s+app|active\s+app|current\s+app|this\s+window|the\s+browser|the\s+game|[a-z0-9][a-z0-9\-]{1,20})(?:'s)?\s+(?:volume|sound|audio)(?:\s+(?:down|up))?\s+to\s+(\d{1,3})\s*(?:%|percent)?$") : Match.Empty;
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
        var mMasterVol = final ? Regex.Match(t, @"\b(?:(?:set|turn|put|change|drop|raise|lower)\s+(?:the\s+)?(?:volume|sound|audio|it)(?:\s+(?:down|up))?\s+to|volume(?:\s+to)?)\s+(\d{1,3})\s*(?:%|percent)?\b") : Match.Empty;
        if (mMasterVol.Success && int.TryParse(mMasterVol.Groups[1].Value, out int masterPct) && masterPct <= 100)
        {
            FireQuick("vol:set:" + masterPct, $"volume {masterPct}%", _ =>
            {
                bool ok = Actions.SetMasterVolume(masterPct);
                AnnotationBoard.I?.ShowResponse(ok ? $"Volume set to {masterPct}%." : "Couldn't change volume.");
            }, direct);
            return;
        }
        var mAppMute = final ? Regex.Match(t, @"^(unmute|mute)\s+(?:the\s+)?(this\s+app|active\s+app|current\s+app|this\s+window|this|it|browser|game|[a-z0-9][a-z0-9\s\-]{1,22})$") : Match.Empty;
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
        if (final && Regex.IsMatch(t, @"^(?:unmute)$")) { FireQuick("vol:unmute", "unmute", _ => Actions.SetMasterMute(false), direct); return; }
        if (final && Regex.IsMatch(t, @"^(?:mute)$")) { FireQuick("vol:mute", "mute", _ => Actions.SetMasterMute(true), direct); return; }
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

        var mClick = !Regex.IsMatch(t, @"\b(?:and|then)\b")
            ? Regex.Match(t, @"^(?:click|tap|press)\s+(?:on\s+)?(?:the\s+)?(.+)$")
            : Match.Empty;
        if (mClick.Success)
        {
            string target = CleanClickTarget(mClick.Groups[1].Value).TrimEnd('.', '!', '?', ',').Trim();
            if (target.Length == 0) return;
            // Positional/media seek requests ("click halfway into this video", "click at 50%") need AgentLoop context, not UIA label lookup.
            if (Regex.IsMatch(target, @"\b(?:half\s*way|middle|beginning|start\s+of|end\s+of|progress\s*bar|timeline|seek\s*bar|\d{1,2}\s*(?:%|percent)|\d{1,2}:\d{2})\b"))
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
        bool inBrowser = Actions.ForegroundWindowOverride != null || Actions.IsBrowserWindow(Actions.ForegroundWindow());
        if (inBrowser && Regex.IsMatch(t, @"^(?:open\s+)?(?:a\s+)?new\s+tab$")) { FireQuick("key:newtab", "new tab", _ => Actions.PressKey("ctrl+t"), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:reopen|restore)\s+(?:the\s+|last\s+)?tab$")) { FireQuick("key:reopentab", "reopen tab", _ => Actions.PressKey("ctrl+shift+t"), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:(?:go|switch)\s+to\s+)?(?:the\s+)?next\s+tab$")) { FireQuick("key:nexttab", "next tab", _ => Actions.PressKey("ctrl+tab"), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:(?:go|switch)\s+to\s+)?(?:the\s+)?(?:prev(?:ious)?|last)\s+tab$")) { FireQuick("key:prevtab", "previous tab", _ => Actions.PressKey("ctrl+shift+tab"), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:go\s+back|navigate\s+back|back\s+a\s+page)$")) { FireQuick("key:back", "go back", _ => Actions.PressKey("alt+left"), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:go\s+forward|navigate\s+forward|forward\s+a\s+page)$")) { FireQuick("key:fwd", "go forward", _ => Actions.PressKey("alt+right"), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:refresh|reload)(?:\s+(?:the\s+|this\s+)?(?:page|tab))?$")) { FireQuick("key:refresh", "refresh", _ => Actions.PressKey("ctrl+r"), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:find(?:\s+(?:on|in)\s+(?:this\s+|the\s+)?page)?|(?:open|show)\s+(?:the\s+)?find(?:\s+bar)?)$")) { FireQuick("key:find", "find", _ => Actions.PressKey("ctrl+f"), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^zoom\s+in$")) { FireQuick("key:zoomin", "zoom in", _ => Actions.PressKey("ctrl+="), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^zoom\s+out$")) { FireQuick("key:zoomout", "zoom out", _ => Actions.PressKey("ctrl+-"), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:reset\s+zoom|zoom\s+reset)$")) { FireQuick("key:zoomreset", "reset zoom", _ => Actions.PressKey("ctrl+0"), direct); return; }
        if (Regex.IsMatch(t, @"^(?:(?:go|make\s+it|put\s+it|exit)\s+)?full\s*screen(?:\s+(?:it|this|that|the\s+(?:game|page|video|window)))?$")) { FireQuick("key:fullscreen", "fullscreen", _ => Actions.PressKey("f11"), direct); return; }
        if (Regex.IsMatch(t, @"^scroll\s+(?:down|a\s+bit\s+down)$")) { FireQuick("scroll:down", "scroll down", _ => Actions.Scroll(-480), direct); return; }
        if (Regex.IsMatch(t, @"^scroll\s+(?:up|a\s+bit\s+up)$")) { FireQuick("scroll:up", "scroll up", _ => Actions.Scroll(480), direct); return; }
        if (Regex.IsMatch(t, @"^scroll\s+to\s+(?:the\s+)?top$")) { FireQuick("key:top", "top", _ => Actions.Tap(0x24), direct); return; }
        if (Regex.IsMatch(t, @"^scroll\s+to\s+(?:the\s+)?bottom$")) { FireQuick("key:bottom", "bottom", _ => Actions.Tap(0x23), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:show|switch\s+to|focus)\s+(?:the\s+)?address\s+bar$")) { FireQuick("key:addr", "address bar", _ => Actions.PressKey("ctrl+l"), direct); return; }
        if (Regex.IsMatch(t, @"^(?:undo|undo that|delete what you (?:just )?typed)$"))
        {
            FireQuick("key:undo", "undo", _ => Actions.Chord(0x11, 0x5A), direct);
            AgentLoop.RecordTurn(raw.Trim(), "Undid the last action.");
            AnnotationBoard.I?.ShowResponse("Undid that.");
            return;
        }
        if (t == "clear" || t == "clear log") { MarkLocalAction(); AgentLoop.ClearTurns(); Overlay.I?.ClearLog(); return; }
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
            Question?.Invoke(raw.Trim(), final);
            return;
        }
        // Active 16 s follow-up window right after Feather replied or acted: accept natural continuations
        // ("In the browser, not YouTube.", "No, just a new job in general.") without requiring the wake word again.
        if (final && AgentLoop.HasRecentTurn(16_000) &&
            !SherpaAsr.IsOutroGhost(raw) && !SherpaAsr.IsBackchannelOrFiller(raw) && !SherpaAsr.IsShortCliche(raw))
        {
            int wc = t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            bool looksCorrection = Regex.IsMatch(t, @"^(?:no|nope|nah|actually|instead|not|just|in\s+the|on\s+my|on\s+the)\b");
            if (wc >= 2 && looksCorrection && LooksLikeFollowUpAction(t))
            {
                string goal = RawFrom(n, start);
                Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            }
            else if (wc >= 4 || (wc >= 2 && (raw.TrimEnd().EndsWith('?') ||
                     Regex.IsMatch(t, @"\b(?:you|your|that|this|there|here|instead|again|why|how|what|where|when|browser|tab|screen|window|page|app|video|score|game)\b"))))
            {
                Question?.Invoke(raw.Trim(), true);
            }
        }
    }

    static bool LooksLikeFollowUpAction(string t) =>
        Regex.IsMatch(t ?? "", @"\b(?:browser|tab|window|youtube|search|look\s+for|find|open|browse|play|click|type|volume|mute|skip|seek|screen|page|app|not\s+\S+)\b");

    internal static bool ShouldSteerActiveAgent(string raw, bool addressed, bool direct)
    {
        if (direct) return !string.IsNullOrWhiteSpace(raw);
        string t = (raw ?? "").Trim();
        if (t.Length < 2) return false;
        if (SherpaAsr.IsOutroGhost(t) || SherpaAsr.IsBackchannelOrFiller(t) || SherpaAsr.IsShortCliche(t))
            return false;
        if (addressed) return true;
        string lower = t.ToLowerInvariant();
        if (Regex.IsMatch(lower, @"\b(?:no|nope|nah|actually|instead|wait|hold\s+on|stop|pause|cancel|open|close|kill|focus|switch|click|tap|press|type|write|say|send|search|find|play|keep|continue|resume|faster|slower|lightning|normal|scroll|drag|hover|point|undo|refresh|reload|skip|seek|rewind|fast\s*forward|mute|unmute|volume|new\s+game|restart|reset|until|when|once|after|reach|score|thousand|hundred|\d{2,}|left|right|up|down|enter|tab|esc|full\s*screen|fullscreen|higher|lower|bigger|smaller|more|less|better|harder|that|this|there|here|chrome|brave|helium|browser|youtube|email|chat)\b"))
            return true;
        return Regex.IsMatch(lower, @"\b(?:why\s+didn'?t\s+you|why\s+did\s+you|what\s+are\s+you|did\s+you|are\s+you|can\s+you|could\s+you|do\s+you\s+see|what'?s\s+the\s+score|you\s+missed|it'?s\s+(?:at|already|over|past))\b");
    }

    internal static bool LooksLikeIntentionalQuestion(string raw, string normalized)
    {
        if (string.IsNullOrWhiteSpace(normalized)) return false;
        if (SherpaAsr.IsOutroGhost(raw) || SherpaAsr.IsBackchannelOrFiller(raw)) return false;
        string s = Regex.Replace(normalized.Trim().TrimEnd('.', '!', '?'),
            @"\b(?:feather|heather|father|further|finder|jarvis|lightning)\b", " ").Trim();
        s = Regex.Replace(s, @"\s+", " ");
        string[] words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return false;
        if (Regex.IsMatch(s, @"^(?:hello|hi|hey|yo|sup|good morning|good evening|can you hear me|you there|are you there)$"))
            return true;
        // Ignore short stray fragments and casual room chatter ("it's the", "can I eat?", "thank you", "wow").
        if (words.Length <= 2 && !raw.TrimEnd().EndsWith('?'))
            return false;
        if (raw.TrimEnd().EndsWith('?'))
            return words.Length >= 2 &&
                   Regex.IsMatch(s, @"\b(?:you|your|feather|this|that|here|screen|window|page|app|score|game|video|tab|file|code|time|date|weather|what|who|why|how|where|when|which)\b");
        return Regex.IsMatch(normalized,
            @"\b(?:screen|see|window|page|app|what|who|why|how|where|when|explain|tell me|read|help me|check|show me|look at)\b");
    }

    static bool LooksLikeActionTask(string raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return false;
        // Strip repeated conversational lead-ins, speed phrases, and confirmation prefixes.
        for (int i = 0; i < 4; i++)
        {
            string next = Regex.Replace(s,
                @"^(?:(?:yeah|yes|yep|ok|okay|alright|hey|hello|hi|dude|bro|yo|man|bruh|just|go|go ahead and|let'?s|how about|can we|um|uh|oh|so|well|now|no|nah|nope|you aren'?t|you didn'?t|you don'?t|go lightning|lightning mode|as fast as you(?: possibly)? can|i want you to|want you to|can you not)[,.\s]+)+", "");
            next = Regex.Replace(next, @"^(?:feather|heather|father|further|finder|jarvis|lightning)[,.\s]+", "");
            next = Regex.Replace(next, @"^(?:please\s+|can you\s+|could you\s+|would you\s+|will you\s+|now\s+|just\s+)+", "");
            if (next == s) break;
            s = next;
        }
        if (Regex.IsMatch(s, @"^(?:what|why|how|who|when|where|which|is|are|do|does|did|see|hear)\b")) return false;
        // Catch conversational mid-sentence requests ("Okay, oh, can you open YouTube?", "Can you skip halfway in the video?", "Can you look for ...").
        if (Regex.IsMatch(s, @"\b(?:can you|could you|please|now|want you to|go lightning|let'?s)\s+(?:open|launch|start|click|type|write|close|kill|find|search|look\s+for|browse|apply|check\s+out|pull\s+up|bring\s+up|play|go to|switch|skip|seek|jump|rewind|fast\s*forward|mute|unmute|set|turn)\b") ||
            Regex.IsMatch(s, @"\bplay\b.*\b(?:continuously|until\s+i\s+stop|for me)\b"))
            return true;
        if (s.EndsWith('?') && !Regex.IsMatch(s, @"^(?:open|launch|click|tap|type|write|press|scroll|drag|close|play|search|look\s+for|browse|go to|skip|seek|jump|rewind|fast\s*forward|mute|unmute|set|turn)\b")) return false;
        if (Regex.IsMatch(s, @"^(?:open|launch|start|create|make|write|type|press|click|double click|right click|tap|point|show me where|scroll|drag|slide|hover|check(?:\s+out)?|uncheck|toggle|move|copy|paste|save|download|upload|rename|fill|set|change|turn|enable|disable|add|remove|find(?:\s+me)?|browse|look\s+for|go to|navigate|switch|close|kill|quit|terminate|minimize|maximize|full\s*screen|fullscreen|select|delete|play|playing|build|edit|send|post|search|google|look up|call|schedule|book|order|swipe|restore|retry|reload|restart|dismiss|skip(?:\s+to)?|seek|jump|rewind|fast\s*forward|go\s+halfway|put\s+it\s+halfway|mute|unmute|accept|confirm|continue|resume|pull\s+up|bring\s+up)\b"))
            return true;
        return Regex.IsMatch(s, @"\b(?:click it|click the|click on|open it|open a new|type in|scroll down|scroll up|full\s*screen|fullscreen|start playing|keep playing)\b") ||
               Regex.IsMatch(s, @"\b(?:and then|then|and)\b.*\b(?:open|type|click|press|search|write|save|close|scroll|drag|play|playing)\b");
    }

    static readonly Regex ConditionalStopClauseRx = new(
        @"\b(?:when|once|after|until|before|if|as\s+soon\s+as|at\s+(?:score|\d)|reach(?:ing|es)?|hit(?:ting|s)?|get(?:ting|s)?\s+to)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static bool IsByeText(string raw)
    {
        string t = Regex.Replace((raw ?? "").Trim().TrimEnd('.', '!', '?', ',', ' '), @"\s+", " ").ToLowerInvariant();
        if (t.Length == 0 || ConditionalStopClauseRx.IsMatch(t)) return false;
        return Regex.IsMatch(t, @"^(?:(?:bye|by|goodbye)(?:\s+(?:bye|feather|heather|father|further|finder|lightning|saturday|now|then))?|go\s+to\s+sleep|pause(?:\s+listening)?|stop\s+(?:listening|working|completely|yourself|feather|lightning)|turn\s+off(?:\s+listening)?)$");
    }

    internal static bool IsStopText(string raw)
    {
        string t = Regex.Replace((raw ?? "").Trim().TrimEnd('.', '!', '?', ',', ' '), @"\s+", " ").ToLowerInvariant();
        if (t.Length == 0 || ConditionalStopClauseRx.IsMatch(t) || IsByeText(raw)) return false;
        return t is "stop" or "stop it" or "stop that" or "stop now" or "stop please" or
               "stop talking" or "stop playing" or "stop the task" or "stop doing that" or "stop stop" or "stop everything" or
               "cancel" or "cancel it" or "cancel that" or "abort" or "never mind" or "nevermind" or
               "shut up" or "be quiet" or "quiet" or "wait" or "hold on" or "wait wait";
    }

    static bool HasWord(string text, string word) => Regex.IsMatch(text, @"\b" + Regex.Escape(word) + @"\b");
    static string Clip(string s) => s.Length > 28 ? s.Substring(0, 27) + "…" : s;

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
            _ => ""
        };
    }

    static string CleanAppArg(string s)
    {
        s = Regex.Replace(s ?? "", @"\b(please|for me|now|right now|up|the|my|app|application|program|window|tab)\b", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim().TrimEnd('.', '!', '?', ',', ';', ':').Trim();
        var conjunction = Regex.Match(s, @"\s+and\s+");
        return conjunction.Success ? s.Substring(0, conjunction.Index).Trim() : s;
    }

    static string CleanClickTarget(string s)
    {
        s = (s ?? "").Trim();
        s = Regex.Replace(s, @"^(?:on\s+|into\s+|in\s+)?(?:the\s+|my\s+|that\s+)?", "", RegexOptions.IgnoreCase);
        // Strip spatial hints like "in the bottom left", "on the taskbar", "on my desktop" so UIA label matching stays clean.
        s = Regex.Replace(s, @"\s+(?:in|at|on)\s+(?:the\s+|my\s+)?(?:(?:top|bottom|upper|lower)\s+)?(?:left|right|center|middle|corner|taskbar|desktop|screen|bar)\b.*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+(?:button|icon)$", "", RegexOptions.IgnoreCase);
        return Regex.Replace(s, @"\s+", " ").Trim();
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
        if (Actions.ForegroundWindowOverride == null && Actions.ClickAtOverride == null)
            FeatherCursor.Pulse(FormatCursorTag(key), 950, SpeedMode);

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
            Program.Log("work canceled: " + CurrentTask);
        }
        catch (Exception ex)
        {
            Program.Log("work error (" + CurrentTask + "): " + ex);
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

    async Task DoOpenAppAsync(string resolved, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        string label = resolved.Split('|')[0];
        string target = resolved.Split('|')[1];

        // Skydive-style: if the app icon is on the taskbar or desktop, glide the Feather cursor there and click it!
        if (Actions.OpenTargetOverride == null && Actions.ForegroundWindowOverride == null)
        {
            if (await UiaBridge.ClickShellTargetAsync(label, ct).ConfigureAwait(false))
            {
                var cursor = Actions.Cursor();
                Overlay.I?.Annotate(cursor.X, cursor.Y);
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
        Overlay.I?.Log((ok ? "opened " : "couldn't open ") + label, sw.Elapsed.TotalMilliseconds, ok);
        AnnotationBoard.I?.ShowResponse((ok ? "Opened " : "Couldn't open ") + label);
        AgentLoop.RecordTurn("open " + label, (ok ? "Opened " : "Couldn't open ") + label);
        Overlay.I?.Flash();
        if (ok && SpeedMode) Speak("done", true, ct);
    }

    async Task DoOpenDynamicAppAsync(string name, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        if (Actions.OpenTargetOverride == null && Actions.ForegroundWindowOverride == null)
        {
            if (await UiaBridge.ClickShellTargetAsync(name, ct).ConfigureAwait(false))
            {
                var cursor = Actions.Cursor();
                Overlay.I?.Annotate(cursor.X, cursor.Y);
                Overlay.I?.Log("clicked " + name, sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Opened " + name);
                AgentLoop.RecordTurn("open " + name, "Opened " + name);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
        }
        bool ok = Actions.OpenAppDynamic(name, out string matched);
        ct.ThrowIfCancellationRequested();
        string label = string.IsNullOrWhiteSpace(matched) ? name : matched;
        if (!ok)
        {
            // Fall back to visual AgentLoop if not in StartApps (e.g. a website or game name).
            await DoAgentTask("open " + name, ct).ConfigureAwait(false);
            return;
        }
        Overlay.I?.Log("opened " + label, sw.Elapsed.TotalMilliseconds, true);
        AnnotationBoard.I?.ShowResponse("Opened " + label);
        AgentLoop.RecordTurn("open " + name, "Opened " + label);
        Overlay.I?.Flash();
        if (SpeedMode) Speak("done", true, ct);
    }

    void DoKillApp(string name, bool force, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        var (count, matched) = Actions.KillApp(name, force);
        string msg = count > 0
            ? $"{(force ? "Killed" : "Closed")} {matched}" + (count > 1 ? $" ({count} processes)" : "")
            : $"Couldn't find \"{name}\" running.";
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
        bool ok = Actions.FocusWindowByName(name);
        if (!ok && Actions.ForegroundWindowOverride == null)
            ok = await UiaBridge.ClickShellTargetAsync(name, ct).ConfigureAwait(false);
        string msg = ok ? "Switched to " + name : $"Couldn't find \"{name}\" open.";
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
        IntPtr before = Actions.ForegroundWindow();
        bool ok = Actions.OpenTarget(url);
        ct.ThrowIfCancellationRequested();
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

    static readonly Regex SpeedPhraseRx = new(@"\b(?:(?:go|in)\s+)?(?:(?:lightning|lighting)\s+mode|in\s+light\s+mode|turbo\s+mode|max(?:imum)?\s+speed|full\s+speed|go\s+(?:super\s+|really\s+|ultra\s+)?fast(?:er|est)?|as\s+fast\s+as\s+(?:you\s+(?:possibly\s+)?can|possible)|fast\s+as\s+(?:you\s+(?:possibly\s+)?can|possible))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool HasSpeedPhrase(string text) => !string.IsNullOrWhiteSpace(text) && SpeedPhraseRx.IsMatch(text);

    internal static string StripSpeedPhrases(string goal)
    {
        string s = SpeedPhraseRx.Replace(goal ?? "", " ");
        s = Regex.Replace(s, @"\b(?:in|with|and|using)\s*([.!?,]|$)", "$1", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+([.!?,])", "$1");
        s = Regex.Replace(s, @"\s+", " ").Trim().Trim(',', ' ');
        return s.Length > 0 ? s : (goal ?? "").Trim();
    }

    async Task DoAgentTask(string goal, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        bool fastPhrase = HasSpeedPhrase(goal);
        if (fastPhrase && !SpeedMode) EnableSpeed(true, true);
        bool fastNow = SpeedMode || fastPhrase;
        goal = StripSpeedPhrases(goal);
        string outcome = await AgentLoop.RunAsync(goal, fastNow, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        Overlay.I?.Log(outcome, sw.Elapsed.TotalMilliseconds, true);
        if (AnnotationBoard.I == null) Overlay.I?.Heard(outcome, true);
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
        // If user asked to click a known desktop/taskbar app ("click on brave browser"), check Taskbar/Desktop FIRST
        // so a random foreground tab mentioning the app name never hijacks the click.
        string appArg = CleanAppArg(target);
        // Check built-in apps first, then dynamic fuzzy matching against live open windows / StartApps (e.g. "healing" -> "helium").
        string resolvedApp = !UiaBridge.IsHighRisk(target) ? (ResolveApp(appArg) ?? FuzzyCommands.ResolveApp(appArg, Apps)) : null;
        string dynamicFuzzyLabel = resolvedApp == null && !UiaBridge.IsHighRisk(target)
            ? Actions.ResolveDynamicAppFuzzy(appArg)
            : null;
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
            if (await UiaBridge.ClickShellTargetAsync(target, ct).ConfigureAwait(false))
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
            if (Actions.FocusWindowByName(target))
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
            // Visual click grounding via 4B Qwen3-VL-Instruct (0-1000 coords, ~230 ms, ~4-5 px error).
            // Never runs under unit-test overrides or on high-risk targets.
            if (Actions.ForegroundWindowOverride == null && Actions.ClickAtOverride == null && Model.Online)
            {
                using var shot = Actions.CaptureScreen();
                byte[] beforeThumb = AgentLoop.DownsampleGray(shot);
                var pt = await Model.GroundAsync(target, shot, ct).ConfigureAwait(false);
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
                            Program.Log($"DoClick '{target}' -> ({pt.Value.x},{pt.Value.y}) delta={delta:0.0000} changed={changed} in {sw.Elapsed.TotalMilliseconds:0} ms");
                        }
                        catch { Program.Log($"DoClick '{target}' -> clicked ({pt.Value.x},{pt.Value.y}) in {sw.Elapsed.TotalMilliseconds:0} ms"); }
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
        if (hadWork && Actions.ForegroundWindowOverride == null)
            AnnotationBoard.I?.ShowResponse("Stopped.");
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
        if (Actions.ForegroundWindowOverride == null)
            AnnotationBoard.I?.ShowResponse("Stopped.");
        Overlay.I?.Log("stopped", 0, true);
        StopSpeaking();
        Stopped?.Invoke();
    }
}
