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
        @"|max\s+speed|maximum\s+speed|(?:lightning|ultrafast|ultra\s+fast)\s+mode|full\s+speed|go\s+nuts|turbo\s+mode|hurry\s+up|do\s+it\s+fast";

    static readonly Regex SpeedPrefixRx = new(@"^(?:" + SpeedOnPattern + @")(?:\s+|$)", RegexOptions.Compiled);
    static readonly Regex SpeedSuffixRx = new(@"\s*(?:" + SpeedOnPattern + @")$", RegexOptions.Compiled);
    static readonly Regex RawSpeedSuffixRx = new(@"(?:^|\s+)(?:" + SpeedOnPattern + @")\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpeedOffRx = new(@"\b(normal (?:speed|mode)|slow down|slow mode|regular (?:speed|mode)|standard (?:speed|mode)|calm down|stop (?:lightning|ultrafast|ultra fast)|(?:lightning|ultrafast|ultra fast)(?: mode)? off)\b", RegexOptions.Compiled);
    static readonly Regex PureSpeedOffRx = new(@"^(?:(?:turn|switch|flip|put)\s+off\s+(?:the\s+)?(?:lightning|ultrafast|ultra\s+fast)(?:\s+mode)?|(?:turn|switch|flip)\s+(?:the\s+)?(?:lightning|ultrafast|ultra\s+fast)(?:\s+mode)?\s+off|(?:disable|exit|deactivate|leave|stop)\s+(?:the\s+)?(?:lightning|ultrafast|ultra\s+fast)(?:\s+mode)?|(?:lightning|ultrafast|ultra\s+fast)(?:\s+mode)?\s+off|normal\s+(?:speed|mode)|regular\s+(?:speed|mode)|standard\s+(?:speed|mode)|slow\s+down|slow\s+mode)$", RegexOptions.Compiled);
    static readonly Regex PureSpeedOnRx = new(@"^(?:(?:turn|switch|flip|put|make)\s+on\s+(?:the\s+)?(?:lightning|lighting|light|ultrafast|ultra\s+fast)(?:\s+mode)?|(?:turn|switch|flip|make)\s+(?:it\s+)?(?:the\s+)?(?:lightning|ultrafast|ultra\s+fast)(?:\s+mode)?(?:\s+on)?|(?:put\s+it\s+in|go\s+(?:into|to)?|enter|enable|activate|start|use)\s+(?:the\s+)?(?:lightning|lighting|ultrafast|ultra\s+fast)(?:\s+mode)?|(?:lightning|lighting|ultrafast|ultra\s+fast)(?:\s+mode)?(?:\s+on)?|go\s+(?:super\s+|really\s+|ultra\s+)?fast(?:er|est)?|speed\s+up|turbo(?:\s+mode)?)$", RegexOptions.Compiled);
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
        return rawIndex >= 0 && rawIndex < n.Raw.Length ? n.Raw.Substring(rawIndex).TrimStart(',', '.', ';', ':', '-', '—', ' ') : "";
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
        "hey ", "hi ", "yeah ", "yes ", "yep ", "ok ", "okay ", "alright ", "so ", "well ", "um ", "uh ",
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

    internal Func<string> PlaybackTextProvider;

    internal static bool IsLikelySpeakerEcho(string heard, string playbackText)
    {
        if (string.IsNullOrWhiteSpace(heard) || string.IsNullOrWhiteSpace(playbackText)) return false;
        string h = heard.Trim().ToLowerInvariant();
        if (Regex.IsMatch(h, @"\b(?:feather|heather|father|further|finder|jarvis|lightning|stop|cancel|bye)\b")) return false;
        var hWords = Regex.Matches(h, @"[a-z0-9']{2,}").Select(m => m.Value).ToList();
        if (hWords.Count < 3) return false;
        var pSet = new HashSet<string>(Regex.Matches(playbackText.ToLowerInvariant(), @"[a-z0-9']{2,}").Select(m => m.Value), StringComparer.Ordinal);
        if (pSet.Count < 4) return false;
        int matched = 0;
        foreach (string w in hWords) if (pSet.Contains(w)) matched++;
        return matched * 5 >= hWords.Count * 3; // >= 60% overlap with live speaker transcript
    }

    void OnHeard(string raw, float conf, bool final)
    {
        raw ??= "";
        if (final && !string.IsNullOrWhiteSpace(raw) && PlaybackTextProvider != null &&
            IsLikelySpeakerEcho(raw, PlaybackTextProvider()))
        {
            Program.Log("echo guard dropped speaker bleed: " + Clip(raw));
            EndVoiceUtterance();
            return;
        }
        // Do not echo the user's spoken words into a floating top caption (clean Skydive surface).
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
            if (bare is "confirm" or "confirmed" or "yes confirm" or "yes confirmed" or "yes i confirm" or "i confirm" or "yep confirm" or "approve" or "approved" or "allow" or "go ahead" or "yes go ahead" or "do it" or "yes do it")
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
                return;
            }
            if (final && IsContextualTaskStop(initial))
            {
                var lastTurn = AgentLoop.LastRecentTurn();
                bool mediaStop = Regex.IsMatch(initial, @"\bplaying\b", RegexOptions.IgnoreCase)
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

        // Pure Lightning on/off toggle must flip SpeedMode + golden HUD immediately — even mid-run —
        // without canceling or polluting an active AgentLoop goal.
        // Collapse stuttered leading verb/phrase repeats ("turn on, turn on ultra fast mode" -> "turn on ultra fast mode")
        // and repeated toggle-stop-toggle utterances ("turn on ultrafast mode stop turn on ultrafast mode").
        string bareSpeed = Regex.Replace(initial.TrimEnd('.', '!', '?', ',').Trim(), @"\s+(?:please|now|right\s+now)$", "").Trim();
        bareSpeed = Regex.Replace(bareSpeed, @"^((?:turn|switch|flip|put|make|go)\s+(?:on|off|into|to))\b(?:[.,!?\s]+\1\b)+", "$1", RegexOptions.IgnoreCase);
        bareSpeed = Regex.Replace(bareSpeed, @"^(turn\s+(?:on|off))\b(?:[.,!?\s]+\1\b)+", "$1", RegexOptions.IgnoreCase);
        var dupSpeed = Regex.Match(bareSpeed, @"^(turn\s+on\s+(?:the\s+)?(?:lightning|lighting|light|ultrafast|ultra\s+fast)(?:\s+mode)?)[.,!?\s]+(?:stop|wait|no)[.,!?\s]+\1$");
        if (dupSpeed.Success) bareSpeed = dupSpeed.Groups[1].Value;
        // Handle "go super fast go fast as fast as possible lightning mode" and "turn on lightning mode? lightning" cleanly.
        bool multiSpeedOnly = Regex.IsMatch(bareSpeed, @"^(?:(?:go\s+(?:super\s+|really\s+|ultra\s+)?fast(?:er|est)?|fast\s+as\s+(?:you\s+)?(?:possibly\s+)?can|as\s+fast\s+as\s+(?:you\s+(?:possibly\s+)?can|possible)|speed\s+up|turbo(?:\s+mode)?|(?:turn\s+on\s+)?(?:the\s+)?(?:lightning|lighting|ultrafast|ultra\s+fast)(?:\s+mode)?)\s*[,.\?!\s]*)+$");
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
            string bareSteer = initial.TrimEnd('.', '!', '?').Trim();
            if (Actions.ForegroundWindowOverride == null &&
                Regex.IsMatch(bareSteer, @"^(?:pause|pause\s+it|pause\s+(?:the\s+)?(?:music|song|video|track|audio))$"))
            {
                MarkLocalAction();
                CancelWorkOnly();
                StopSpeaking();
                Fire("media:pause", async ct =>
                {
                    var (ok, msg) = await MediaBridge.TryCommandAsync("pause", null, ct).ConfigureAwait(false);
                    if (ok) { WorldState.RecordTransition(msg); AnnotationBoard.I?.ShowResponse(msg); AgentLoop.RecordTurn(trimmed, msg); }
                    else Actions.PressKey("space", ct);
                }, direct);
                return;
            }
            if (Actions.ForegroundWindowOverride == null &&
                TryExtractDirectOpenApp(trimmed, p => Actions.ResolveDynamicAppFuzzy(p), out string dynApp))
            {
                MarkLocalAction();
                CancelWorkOnly();
                StopSpeaking();
                Fire("open-dyn:" + dynApp, ct => DoOpenDynamicAppAsync(dynApp, ct), direct);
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
            if (isType && !isQuoted && Regex.IsMatch(payload.Trim().TrimEnd('.', '!', '?'), @"^(?:it|that|this|them|those)$", RegexOptions.IgnoreCase))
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

        string t = Segment(n, start, end).TrimEnd('.', '!', '?').Trim();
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

        // --- OPEN NEW TAB (must run before mOpen, because CleanAppArg strips "tab" -> "a new"!) ---
        if (Regex.IsMatch(t.TrimEnd('.', '!', '?'), @"^(?:open|start|launch|make|add)\s+(?:a\s+|one\s+)?new\s+tab$"))
        {
            FireQuick("key:newtab", "new tab", _ => Actions.PressKey("ctrl+t"), direct);
            return;
        }

        // --- OPEN APP / URL (partial-safe for built-in OS apps; compound "open X and play/search..." & built-in macros go first!) ---
        if (final && Actions.ForegroundWindowOverride == null &&
            Regex.IsMatch(t, @"^open\s+.+\s+(?:settings|page)\.?$"))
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
        if (final && Regex.IsMatch(t, @"^(?:open|launch|go\s+to)\s+.+\s+and\s+(?:play|search|look\s+for|find|type|write|click|go|watch|open|message|send)\b"))
        {
            string goal = RawFrom(n, start);
            Fire("agent:" + goal, ct => DoAgentTask(goal, ct), direct);
            return;
        }
        var mOpen = Regex.Match(t, @"^(?:open|launch|start|bring up|pull up|run|go to|take me to)\s+(.+)$");
        if (mOpen.Success)
        {
            string arg = CleanAppArg(mOpen.Groups[1].Value);
            // "start playing it" / "start typing" / "start a new game" are action tasks, never app names ("open new game").
            if (Regex.IsMatch(arg, @"^(?:playing|doing|working|talking|running|moving|typing|scrolling|clicking|searching|watching)\b") ||
                Regex.IsMatch(t, @"^start\s+(?:a\s+|the\s+|my\s+)?(?:new\s+|another\s+)?(?:game|match|round|level|run|quiz|test|timer|stopwatch|recording|over|again)\b"))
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
                if (final && arg.Length >= 2 && !Regex.IsMatch(t, @"\b(?:and|then)\b"))
                {
                    // Multi-word web/entity search requests skip StartApps; app/tab names try window & tab switch first.
                    if (Regex.IsMatch(arg, @"\b(?:video|launch|latest|stream|email|inbox|post|page|channel|first|second|third|new)\b"))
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
            if (Regex.IsMatch(tClose, @"^close\s+(?:the\s+|my\s+)?(?:other|previous|prev|last)\s+(?:tab|page)\b"))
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
            else if (Regex.IsMatch(tClose, @"^close\s+(?:(?:the|this|that|my|current|active|browser|chrome|google\s+chrome|brave|edge|microsoft\s+edge|firefox|opera|arc|helium|safari)\s+)?(?:tab|video|page|stream)$"))
            {
                FireQuick("key:closetab", "close tab", _ => Actions.PressKey("ctrl+w"), direct);
                return;
            }
            var mNamedTab = Regex.Match(tClose, @"^close\s+(?:the\s+|my\s+)?(.+?)\s+(?:tab|page|video|stream)$");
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
            var mCloseApp = Regex.Match(tClose, @"^close\s+(?:the\s+|my\s+)?(.+)$");
            if (mCloseApp.Success)
            {
                string rawTarget = StripTrailingFiller(Regex.Replace(mCloseApp.Groups[1].Value, @"\s+in\s+\S.*$", ""));
                string appTarget = StripTrailingFiller(CleanAppArg(rawTarget));
                string rawGoal = RawFrom(n, start);
                if (fgIsBrowser && appTarget.Length >= 3 && !IsDeicticOrNonAppTarget(appTarget) &&
                    Actions.WindowTitle(Actions.ForegroundWindow()).Contains(appTarget, StringComparison.OrdinalIgnoreCase))
                {
                    FireQuick("key:closetab", "close tab", _ => Actions.PressKey("ctrl+w"), direct);
                    return;
                }
                if (appTarget.Contains(" and ", StringComparison.OrdinalIgnoreCase) || appTarget.Contains(',', StringComparison.Ordinal))
                {
                    Fire("agent:" + rawGoal, ct => DoAgentTask(rawGoal, ct), direct);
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
            var mSwitchApp = Regex.Match(t, @"^(?:switch\s+to|focus|focus\s+on)\s+(?:the\s+|my\s+)?(.+)$");
            if (mSwitchApp.Success)
            {
                string appTarget = CleanAppArg(mSwitchApp.Groups[1].Value);
                if (appTarget.Length >= 2 && !IsDeicticOrNonAppTarget(appTarget))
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
                int count = SpeedMode ? 5 : 3;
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
                int count = SpeedMode ? 5 : 3;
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
        if (Regex.IsMatch(t.TrimEnd('.', '!', '?'), @"^(?:(?:now|ok|okay|alright|please|just)[,.\s]+)*(?:follow\s+my\s+instructions|listen\s+to\s+my\s+moves)$"))
        {
            const string readyMsg = "Ready — call out your moves (left, right, up, down).";
            AnnotationBoard.I?.ShowResponse(readyMsg);
            AgentLoop.RecordTurn(raw.Trim(), readyMsg);
            Overlay.I?.Log("ready for key commands", 0, true);
            return;
        }

        var mClick = !Regex.IsMatch(t, @"\b(?:and|then)\b")
            ? Regex.Match(t, @"^(?:click|tap|press)\s+(?:on\s+)?(?:the\s+)?(.+)$")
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
            if (Regex.IsMatch(rawTarget, @"\b(?:half\s*way|middle|beginning|start\s+of|end\s+of|progress\s*bar|timeline|seek\s*bar|\d{1,2}\s*(?:%|percent)|\d{1,2}:\d{2})\b", RegexOptions.IgnoreCase) ||
                (!isKnownAppClick && (target.Equals("copy", StringComparison.OrdinalIgnoreCase) ||
                 Regex.IsMatch(rawTarget, @"^(?:any|some|one)\s+|\b(?:second|third|fourth|first|other|another|lower|upper|next\s+to|under|below|above|beside|inside|prompt|ai'?s?|assistant|reply|response|code\s*block|that\s+one|this\s+one|wrong\s+one|right\s+one|playlist|for\s+the|of\s+the|bottom\s+(?:copy|button|one)|about|without|containing|mentioning|matching|called|named|where|which|latest|newest|oldest|random|highest|lowest|biggest|smallest|cool|best|good|favo(?:u)?rite|video|post|article|email|message|tweet|comment|thread|channel|song|track|album|episode|short|reel|clip|result|thumbnail|stream|card|story|photo|image|picture)\b", RegexOptions.IgnoreCase))))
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
        if (final && Regex.IsMatch(t.TrimEnd('.', '!', '?'), @"^(?:again|do (?:it|that) again|once more|one more time|same again|a (?:little|bit) more|keep scrolling)$") &&
            lastInstantAction != null && Environment.TickCount64 - lastInstantTick <= 15_000)
        {
            bool half = Regex.IsMatch(t, @"little|bit");
            string repKey = lastInstantKey;
            string repLabel = lastInstantLabel;
            Action<CancellationToken> repAct = half && lastInstantScrollDelta != 0
                ? _ => Actions.Scroll(lastInstantScrollDelta / 2)
                : lastInstantAction;
            FireQuick(repKey, half ? repLabel + " (a bit)" : repLabel, repAct, direct);
            return;
        }
        if (inBrowser && Regex.IsMatch(t, @"^zoom\s+in$")) { RememberInstant("key:zoomin", "zoom in", _ => Actions.PressKey("ctrl+=")); FireQuick("key:zoomin", "zoom in", _ => Actions.PressKey("ctrl+="), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^zoom\s+out$")) { RememberInstant("key:zoomout", "zoom out", _ => Actions.PressKey("ctrl+-")); FireQuick("key:zoomout", "zoom out", _ => Actions.PressKey("ctrl+-"), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:reset\s+zoom|zoom\s+reset)$")) { FireQuick("key:zoomreset", "reset zoom", _ => Actions.PressKey("ctrl+0"), direct); return; }
        if (Regex.IsMatch(t, @"^(?:(?:go|make\s+it|put\s+it|exit)\s+)?full\s*screen(?:\s+(?:it|this|that|the\s+(?:game|page|video|window)))?$")) { FireQuick("key:fullscreen", "fullscreen", _ => Actions.PressKey("f11"), direct); return; }
        if (TryExtractSeekSpec(t, out double? seekRatio, out TimeSpan? seekAbs, out TimeSpan? seekDelta))
        {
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
                        AgentLoop.RecordTurn(raw.Trim(), msg);
                        AnnotationBoard.I?.ShowResponse(msg);
                        return;
                    }
                }
                if (inBrowser && IsLikelyMediaWindow(Actions.WindowTitle(Actions.ForegroundWindow())) && TryExtractSeekDigit(t, out char seekDigit))
                {
                    Actions.PressKey(seekDigit.ToString());
                    string msg = $"Skipped to {(seekDigit - '0') * 10}%.";
                    AgentLoop.RecordTurn(raw.Trim(), msg);
                    AnnotationBoard.I?.ShowResponse(msg);
                }
                else
                {
                    await DoAgentTask(raw.Trim(), ct).ConfigureAwait(false);
                }
            }, direct);
            return;
        }
        if (inBrowser && IsLikelyMediaWindow(Actions.WindowTitle(Actions.ForegroundWindow())) && TryExtractSeekDigit(t, out char fallbackDigit))
        {
            string key = fallbackDigit.ToString();
            FireQuick("key:seek:" + key, $"seek {((fallbackDigit - '0') * 10)}%", _ => Actions.PressKey(key), direct);
            return;
        }
        var mScroll = Regex.Match(t, @"^scroll\s+(?:a\s+bit\s+|back\s+)?(up|down)(?:\s+(?:a\s+bit|more|slightly))?$");
        if (mScroll.Success)
        {
            bool up = mScroll.Groups[1].Value == "up";
            int ticks = Regex.IsMatch(t, @"\b(?:bit|slightly)\b") ? 2 : 3;
            int delta = (up ? 120 : -120) * ticks;
            string dir = up ? "up" : "down";
            RememberInstant("scroll:" + dir, "scroll " + dir, ct => Actions.ScrollInActiveWindow(ticks, up, ct), delta);
            FireQuick("scroll:" + dir, "scroll " + dir, ct => { Program.Log($"instant scroll {dir} x{ticks}"); Actions.ScrollInActiveWindow(ticks, up, ct); }, direct);
            return;
        }
        if (Regex.IsMatch(t, @"^scroll\s+to\s+(?:the\s+)?top$")) { FireQuick("key:top", "top", _ => Actions.Tap(0x24), direct); return; }
        if (Regex.IsMatch(t, @"^scroll\s+to\s+(?:the\s+)?bottom$")) { FireQuick("key:bottom", "bottom", _ => Actions.Tap(0x23), direct); return; }
        if (inBrowser && Regex.IsMatch(t, @"^(?:show|switch\s+to|focus)\s+(?:the\s+)?address\s+bar$")) { FireQuick("key:addr", "address bar", _ => Actions.PressKey("ctrl+l"), direct); return; }
        if (Regex.IsMatch(t, @"^(?:undo|undo that|delete what you (?:just )?typed)$"))
        {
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
        if (final && Regex.IsMatch(t, @"^(?:stop\s+watching|cancel\s+watcher(?:s)?)$"))
        {
            LocalWatcher.Stop();
            MarkLocalAction();
            AnnotationBoard.I?.ShowResponse("Stopped watching.");
            return;
        }
        var watchMatch = final ? Regex.Match(t, @"^(?:tell\s+me\s+when|let\s+me\s+know\s+when|watch\s+for)\s+(.+?)(?:\s+appears?|\s+shows?\s+up|\s+pops?\s+up)?$") : Match.Empty;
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
        if (t == "clear" || t == "clear log") { MarkLocalAction(); AgentLoop.ClearTurns(); Overlay.I?.ClearLog(); return; }
        if (final && Regex.IsMatch(t, @"^(?:clear|forget|reset)\s+(?:all\s+)?(?:saved\s+)?macros$"))
        {
            MacroStore.ClearAll();
            MarkLocalAction();
            AnnotationBoard.I?.ShowResponse("Cleared saved macros.");
            return;
        }
        // Optional snaprec companion integration (zero bundled bloat when absent).
        if (final && Regex.IsMatch(t, @"^(?:start\s+)?record(?:\s+(?:my|the))?\s+(?:screen|region|area)$"))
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
        if (final && !direct && !addressed)
        {
            var convCtx = ConversationContext.Capture();
            var dir = ConversationContext.Classify(raw, t, addressed, direct, convCtx);
            if (dir != ConversationContext.Directedness.Accept)
            {
                Program.Log($"context guard dropped ({dir}{(convCtx.Summary.Length > 0 ? ", " + convCtx.Summary : "")}): {Clip(raw)}");
                return;
            }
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
            if (final && !LooksLikeIntentionalQuestion(raw, t) &&
                !Regex.IsMatch(t, @"^(?:what|why|how|who|when|where|which|is|are|do|does|did|can\s+you\s+see|do\s+you\s+see|read|summarize|explain)\b") &&
                Regex.IsMatch(t, @"\b(?:open|click|close|place|put|play|scroll|drag|type(?:\s+(?:it|that)\s+in)?|send|search|find|move|press|switch|start|go\s+(?:to|into|in|back)|try\s+(?:it\s+)?again|do\s+(?:it|that)\s+again|complete\s+(?:it|this|that)|finish\s+(?:it|this|that)|tell\s+(?:it|them)\s+to)\b"))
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

    internal static bool LooksLikeActionTaskForTests(string raw) => LooksLikeActionTask(raw);

    static bool LooksLikeActionTask(string raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return false;
        // Strip repeated conversational lead-ins, speed phrases, and confirmation prefixes.
        for (int i = 0; i < 4; i++)
        {
            string next = Regex.Replace(s,
                @"^(?:(?:yeah|yes|yep|ok|okay|alright|hey|hello|hi|dude|bro|yo|man|bruh|just|actually|go\s+(?:ahead\s+and|lightning)|let'?s|how about|can we|um|uh|oh|so|well|now|no|nah|nope|you aren'?t|you didn'?t|you don'?t|lightning mode|ultrafast|ultra\s+fast|as fast as you(?: possibly)? can|i want you to|want you to|can you not)[,.\s]+)+", "");
            next = Regex.Replace(next, @"^(?:feather|heather|father|further|finder|jarvis|lightning)[,.\s]+", "");
            next = Regex.Replace(next, @"^(?:please\s+|can you\s+(?:actually\s+|just\s+|also\s+)?|could you\s+(?:actually\s+|just\s+|also\s+)?|would you\s+(?:actually\s+|just\s+|also\s+)?|will you\s+|try\s+to\s+|actually\s+|also\s+|now\s+|just\s+)+", "");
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
        if (Regex.IsMatch(s, @"^(?:what|why|how|who|when|where|which|is|are|do|does|did|see|hear)\b")) return false;
        // Catch conversational mid-sentence requests ("Okay, oh, can you open YouTube?", "Can you skip halfway in the video?", "Can you look for ...").
        if (Regex.IsMatch(s, @"\b(?:can you|could you|please|now|want you to|go lightning|let'?s)\s+(?:(?:actually|just)\s+)?(?:open|launch|start|click|type|write|close|kill|find|search|look\s+for|browse|apply|check\s+out|pull\s+up|bring\s+up|play|go\s+(?:to|into)|jump\s+(?:to|into)|switch\s+(?:to|into)|head\s+to|skip|seek|jump|rewind|fast\s*forward|mute|unmute|set|turn|place|put|try\s+again)\b") ||
            Regex.IsMatch(s, @"\bplay\b.*\b(?:continuously|until\s+i\s+stop|for me)\b") ||
            Regex.IsMatch(s, @"\b(?:win\s+the\s+game|move\s+the\s+tiles|beat\s+(?:my|the)\s+(?:high\s+score|best)|try\s+again|do\s+(?:it|that)\s+again|keep\s+going)\b"))
            return true;
        if (s.EndsWith('?') && !Regex.IsMatch(s, @"^(?:open|launch|click|tap|type|write|press|scroll|drag|close|play|search|look\s+for|browse|go\s+(?:to|into)|jump\s+(?:to|into)|switch\s+(?:to|into)|head\s+to|skip|seek|jump|rewind|fast\s*forward|mute|unmute|set|turn|place|put)\b")) return false;
        if (Regex.IsMatch(s, @"^(?:(?:open|launch|start|create|make|write|type|press|click|double click|right click|tap|point|show me where|scroll|drag|slide|hover|check(?:\s+out)?|uncheck|toggle|move|copy|paste|save|download|upload|rename|fill|set|change|turn|enable|disable|add|remove|find(?:\s+me)?|browse|look\s+for|go\s+(?:to|into)|jump\s+(?:to|into)|head\s+to|navigate|switch(?:\s+(?:to|into))?|close|kill|quit|terminate|minimize|maximize|full\s*screen|fullscreen|select|delete|play|playing|place|put|build|edit|send|post|search|google|look up|call|schedule|book|order|swipe|restore|retry|reload|restart|dismiss|skip(?:\s+to)?|seek|rewind|fast\s*forward|go\s+halfway|put\s+it\s+halfway|mute|unmute|accept|confirm|continue|resume|follow|watch|walk|zoom|pan|submit|reply|pull\s+up|bring\s+up)\b|tell\s+(?!me\b))"))
            return true;
        return Regex.IsMatch(s, @"\b(?:click it|click the|click on|open it|play it|open a new|type in|scroll down|scroll up|full\s*screen|fullscreen|start playing|keep playing|keep\s+(?:[a-z]+\s+)?[a-z]{3,}ing)\b") ||
               Regex.IsMatch(s, @"\b(?:and then|then|and)\b.*\b(?:open|type|click|press|search|write|save|close|scroll|drag|play|playing|place|put)\b");
    }

    internal static bool IsLikelyMediaWindow(string title) =>
        !string.IsNullOrWhiteSpace(title) &&
        Regex.IsMatch(title, @"\b(?:youtube|twitch|vimeo|netflix|plex|bilibili|dailymotion|spotify|soundcloud|video|player|watch|mpv|vlc)\b", RegexOptions.IgnoreCase);

    static readonly Regex ConditionalStopClauseRx = new(
        @"\b(?:when|once|after|until|before|if|as\s+soon\s+as|at\s+(?:score|\d)|reach(?:ing|es)?|hit(?:ting|s)?|get(?:ting|s)?\s+to)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static bool IsByeText(string raw)
    {
        string t = Regex.Replace((raw ?? "").Trim().TrimEnd('.', '!', '?', ',', ' '), @"\s+", " ").ToLowerInvariant();
        if (t.Length == 0 || ConditionalStopClauseRx.IsMatch(t)) return false;
        return Regex.IsMatch(t, @"^(?:(?:bye|by|goodbye)(?:\s+(?:bye|feather|heather|father|further|finder|lightning|saturday|now|then))?|go\s+to\s+sleep|pause\s+listening|stop\s+(?:listening|working|completely|yourself|feather|lightning)|turn\s+off(?:\s+listening)?)$");
    }

    static readonly Regex MediaTaskRx = new(@"\b(?:play|playing|song|track|music|video|youtube|spotify|watch|listen)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsContextualTaskStop(string raw)
    {
        string t = Regex.Replace((raw ?? "").Trim().TrimEnd('.', '!', '?', ',', ' '), @"\s+", " ").ToLowerInvariant();
        return t is "stop" or "stop it" or "stop that" or "stop playing" or "stop the task" or "stop doing that" or "cancel it" or "cancel that";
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

    internal static bool IsDeicticOrNonAppTarget(string target)
    {
        string s = (target ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return true;
        return Regex.IsMatch(s, @"^(?:it|that|this|one|other|another|previous|prev|last|first|second|third|new|old|current|active|same|window|tab|page|yourself|feather|lightning|ultrafast)$")
            || Regex.IsMatch(s, @"^(?:this|that|the|other|another|previous|prev|last|first|second|third|new|old|current|active)\s+one$")
            || Regex.IsMatch(s, @"^(?:other|another|previous|prev|last|first|second|third)\s+(?:window|tab|page|app)$");
    }

    static string CleanAppArg(string s)
    {
        s = Regex.Replace(s ?? "", @"\b(please|for me|now|right now|up|the|a|an|my|your|app|application|program|window|tab)\b", " ");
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

    // open-skydive instant.rs: 15 s repeat window for scroll/zoom commands ("again", "a little more").
    string lastInstantKey = "", lastInstantLabel = "";
    Action<CancellationToken> lastInstantAction;
    int lastInstantScrollDelta;
    long lastInstantTick;

    void RememberInstant(string key, string label, Action<CancellationToken> action, int scrollDelta = 0)
    {
        lastInstantKey = key;
        lastInstantLabel = label;
        lastInstantAction = action;
        lastInstantScrollDelta = scrollDelta;
        lastInstantTick = Environment.TickCount64;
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

        // If already running, bring it straight to the front (avoid toggling/minimizing via taskbar click).
        if (Actions.OpenTargetOverride == null && Actions.ForegroundWindowOverride == null)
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
        Program.Log($"open launch '{label}' ok={ok} ({sw.Elapsed.TotalMilliseconds:0} ms)");
        if (ok) await EnsureAppVisibleAsync(label, ct).ConfigureAwait(false);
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
            if (UiaBridge.FocusAnyBrowserTabByName(name, Actions.ForegroundWindow(), out string focusedTab))
            {
                Program.Log($"open dyn tab '{name}' -> '{focusedTab}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                Overlay.I?.Log("tab " + focusedTab, sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Switched to " + focusedTab);
                AgentLoop.RecordTurn("open " + name, "Switched to " + focusedTab);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
            if (name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2 &&
                await UiaBridge.ClickShellTargetAsync(name, ct).ConfigureAwait(false))
            {
                Program.Log($"open dyn shell '{name}' ({sw.Elapsed.TotalMilliseconds:0} ms)");
                var cursor = Actions.Cursor();
                Overlay.I?.Annotate(cursor.X, cursor.Y);
                await EnsureAppVisibleAsync(name, ct).ConfigureAwait(false);
                Overlay.I?.Log("clicked " + name, sw.Elapsed.TotalMilliseconds, true);
                AnnotationBoard.I?.ShowResponse("Opened " + name);
                AgentLoop.RecordTurn("open " + name, "Opened " + name);
                Overlay.I?.Flash();
                if (SpeedMode) Speak("done", true, ct);
                return;
            }
        }
        bool ok = false;
        string matched = "";
        if (name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2)
            ok = Actions.OpenAppDynamic(name, out matched);
        ct.ThrowIfCancellationRequested();
        Program.Log($"open dyn '{name}' -> '{matched}' ok={ok} ({sw.Elapsed.TotalMilliseconds:0} ms)");
        string label = string.IsNullOrWhiteSpace(matched) ? name : matched;
        if (!ok)
        {
            // Fall back to visual AgentLoop without retrying StartApps on Turn 0.
            await DoAgentTask("open " + name, ct, skipLocalOpen: true).ConfigureAwait(false);
            return;
        }
        await EnsureAppVisibleAsync(label, ct).ConfigureAwait(false);
        Overlay.I?.Log("opened " + label, sw.Elapsed.TotalMilliseconds, true);
        AnnotationBoard.I?.ShowResponse("Opened " + label);
        AgentLoop.RecordTurn("open " + name, "Opened " + label);
        Overlay.I?.Flash();
        if (SpeedMode) Speak("done", true, ct);
    }

    internal static string StripTrailingFiller(string s)
    {
        string r = (s ?? "").Trim().TrimEnd('.', '!', '?', ',', ' ');
        r = Regex.Replace(r, @"(?:\s+(?:too|also|as\s+well|either|please|pls|now|already|for\s+me|right\s+now|real\s+quick|thanks|thank\s+you))+$", "", RegexOptions.IgnoreCase);
        return r.Trim().TrimEnd('.', '!', '?', ',', ' ');
    }

    async Task DoCloseSmartAsync(string name, string rawGoal, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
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
            ok = UiaBridge.FocusAnyBrowserTabByName(name, Actions.ForegroundWindow(), out _);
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
        string s = raw.Trim().ToLowerInvariant();
        s = Regex.Replace(s, @"^(?:(?:ok|okay|alright|now|yeah|yes|so|just|well|um|uh|hey|feather)[,.\s]+)+", "");
        var mLead = Regex.Match(s, @"^(?:follow\s+my\s+instructions|listen\s+to\s+(?:me|my\s+moves)|do\s+this|press|hit|tap|move|go)[,.\s]+(.+)$");
        bool hasLead = mLead.Success;
        string body = hasLead ? mLead.Groups[1].Value : s;
        body = Regex.Replace(body, @"[.,!?;:]+", " ");
        body = Regex.Replace(body, @"\b(?:and\s+then|and|then|arrow|key|keys)\b", " ");
        body = Regex.Replace(body, @"\s+", " ").Trim();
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
        if (parts.All(p => p == "less") && !Regex.IsMatch(raw, @"\bfollow\s+my\s+instructions\b", RegexOptions.IgnoreCase))
            return false;
        keys = outKeys.ToArray();
        return keys.Length > 0;
    }

    internal static bool TryExtractSeekSpec(string raw, out double? ratio, out TimeSpan? abs, out TimeSpan? delta)
    {
        ratio = null; abs = null; delta = null;
        string s = (raw ?? "").Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
        if (s.Length == 0) return false;
        if (Regex.IsMatch(s, @"^(?:skip|jump|seek|go|move)(?:\s+(?:it|the\s+video|video|ahead|forward))?(?:\s+to)?(?:\s+exactly)?\s+(?:half\s*way|the\s+middle|middle)(?:\s+(?:through|in|of\s+(?:the|this)\s+video|in\s+(?:the|this)\s+video))?$"))
        {
            ratio = 0.5;
            return true;
        }
        var mPct = Regex.Match(s, @"^(?:skip|jump|seek|go|move)(?:\s+(?:it|the\s+video|video))?\s+(?:to|at)\s+(?:exactly\s+)?(\d{1,2})\s*(?:%|percent)(?:\s+(?:through|in|of\s+(?:the|this)\s+video))?$");
        if (mPct.Success && int.TryParse(mPct.Groups[1].Value, out int pct) && pct >= 0 && pct <= 99)
        {
            ratio = pct / 100.0;
            return true;
        }
        var mMmSs = Regex.Match(s, @"^(?:skip|jump|seek|go)\s+(?:to|at)\s+(\d{1,2}):(\d{2})(?::(\d{2}))?$");
        if (mMmSs.Success)
        {
            int a = int.Parse(mMmSs.Groups[1].Value), b = int.Parse(mMmSs.Groups[2].Value);
            abs = mMmSs.Groups[3].Success ? new TimeSpan(a, b, int.Parse(mMmSs.Groups[3].Value)) : new TimeSpan(0, a, b);
            return true;
        }
        var mDelta = Regex.Match(s, @"^(rewind|go\s+back|skip\s+back|skip\s+forward|skip\s+ahead|fast\s+forward)\s+(\d{1,3})\s*(s|sec|secs|second|seconds|m|min|mins|minute|minutes)$");
        if (mDelta.Success && int.TryParse(mDelta.Groups[2].Value, out int n) && n > 0 && n <= 600)
        {
            bool back = mDelta.Groups[1].Value.StartsWith("rew") || mDelta.Groups[1].Value.Contains("back");
            bool isMin = mDelta.Groups[3].Value.StartsWith('m');
            var span = isMin ? TimeSpan.FromMinutes(n) : TimeSpan.FromSeconds(n);
            delta = back ? -span : span;
            return true;
        }
        return false;
    }

    internal static bool TryExtractSeekDigit(string raw, out char digit)
    {
        digit = '\0';
        string s = (raw ?? "").Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
        if (s.Length == 0) return false;
        if (Regex.IsMatch(s, @"^(?:skip|jump|seek|go|move)(?:\s+(?:it|the\s+video|video|ahead|forward))?(?:\s+to)?(?:\s+exactly)?\s+(?:half\s*way|the\s+middle|middle)(?:\s+(?:through|in|of\s+(?:the|this)\s+video|in\s+(?:the|this)\s+video))?$"))
        {
            digit = '5';
            return true;
        }
        var mPct = Regex.Match(s, @"^(?:skip|jump|seek|go|move)(?:\s+(?:it|the\s+video|video))?\s+(?:to|at)\s+(?:exactly\s+)?(\d{1,2})\s*(?:%|percent)(?:\s+(?:through|in|of\s+(?:the|this)\s+video))?$");
        if (mPct.Success && int.TryParse(mPct.Groups[1].Value, out int pct) && pct >= 0 && pct <= 95)
        {
            digit = (char)('0' + Math.Clamp((int)Math.Round(pct / 10.0), 0, 9));
            return true;
        }
        return false;
    }

    internal static bool TryExtractDirectOpenApp(string raw, Func<string, string> resolveDynamicApp, out string matchedApp)
    {
        matchedApp = null;
        if (string.IsNullOrWhiteSpace(raw) || resolveDynamicApp == null) return false;
        string s = raw.Trim().TrimEnd('.', '!', '?').Trim();
        var m = Regex.Match(s, @"^(?:(?:no|nope|nah|actually|instead|now|stop|wait|hold\s+on)[,.\s]+)*(?:(?:open|launch|switch\s+to|focus)\s+(.+)|((?:the\s+)?[a-z0-9][a-z0-9\s\-]{2,32}\s+(?:app|application)))$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        string arg = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
        if (Regex.IsMatch(arg, @"\b(?:then|in\s+a|new\s+tab|tab|website|site|url|video)\b|\band\s+(?:type|write|search|click|press|scroll|play|close|open|send|go|navigate|find|look|mute|set|turn)\b", RegexOptions.IgnoreCase))
            return false;
        string clean = CleanAppArg(arg);
        if (clean.Length < 4 || clean.Contains('.')) return false;
        matchedApp = resolveDynamicApp(clean);
        return !string.IsNullOrEmpty(matchedApp);
    }

    static readonly Regex SpeedPhraseRx = new(@"\b(?:(?:turn|switch|flip|put)\s+on\s+(?:the\s+)?|(?:use|go|in)\s+)?(?:(?:lightning|lighting)\s+mode|ultra\s*fast(?:\s+mode)?|way\s+faster|in\s+light\s+mode|turbo\s+mode|max(?:imum)?\s+speed|full\s+speed|go\s+(?:super\s+|really\s+|ultra\s+)?fast(?:er|est)?|as\s+fast\s+as\s+(?:you\s+(?:possibly\s+)?can|possible)|fast\s+as\s+(?:you\s+(?:possibly\s+)?can|possible))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool HasSpeedPhrase(string text) => !string.IsNullOrWhiteSpace(text) && SpeedPhraseRx.IsMatch(text);

    internal static string CleanSelfCorrectedGoal(string goal)
    {
        string s = (goal ?? "").Trim();
        if (s.Length == 0) return s;
        s = Regex.Replace(s, @",\s*,+", ", ");
        // Drop abandoned self-corrected lead verbs like "open,, can you close Discord and snooze?" or "open, uh, can you close ...".
        var m = Regex.Match(s, @"^(?:(?:open|close|click|play|search|find|type|focus|go\s+to|switch\s+to)[,.\s]+)+(?:(?:uh|um|er|wait|no|sorry|actually)[,.\s]+)*(?:(?:can|could|would)\s+(?:you|u)\s+(?:please\s+)?)?((?:open|close|click|play|search|find|type|focus|go\s+to|switch\s+to)\b.+)$", RegexOptions.IgnoreCase);
        if (m.Success) s = m.Groups[1].Value.Trim();
        return s;
    }

    internal static string StripSpeedPhrases(string goal)
    {
        string s = SpeedPhraseRx.Replace(goal ?? "", " ");
        s = Regex.Replace(s, @"\b(?:in|with|and|using)\s*([.!?,]|$)", "$1", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+([.!?,])", "$1");
        s = Regex.Replace(s, @"(?:^|[.!?]\s+)(?:(?:can|could|would)\s+you\s+)?(?:use|yes|yeah|yep|ok|okay)[.!?,\s]+", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"(?:[.!?]\s*){2,}", ". ");
        s = Regex.Replace(s, @"\s+", " ").Trim().TrimStart('.', '!', '?', ',', ' ').Trim(',', ' ');
        s = CleanSelfCorrectedGoal(s);
        return s.Length > 0 ? s : CleanSelfCorrectedGoal((goal ?? "").Trim());
    }

    async Task DoAgentTask(string goal, CancellationToken ct, bool skipLocalOpen = false)
    {
        var sw = Stopwatch.StartNew();
        bool fastPhrase = HasSpeedPhrase(goal);
        if (fastPhrase && !SpeedMode) EnableSpeed(true, true);
        bool fastNow = SpeedMode || fastPhrase;
        goal = StripSpeedPhrases(goal);
        string outcome = await AgentLoop.RunAsync(goal, fastNow, ct, skipLocalOpen).ConfigureAwait(false);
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
            // Fast visual click grounding: OcrSnapper (~15 ms) -> Swooplet Q8_0 (~220 ms) -> Echo (~230 ms) -> Ollama fallback.
            // Never runs under unit-test overrides or on high-risk targets.
            if (Actions.ForegroundWindowOverride == null && Actions.ClickAtOverride == null &&
                (SwoopletClient.IsAvailable || EchoVisionClient.IsAvailable || Model.Online))
            {
                using var shot = Actions.CaptureScreen();
                byte[] beforeThumb = AgentLoop.DownsampleGray(shot);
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
                if (ocrHit != null && ocrHit.Score >= 80 && !AgentLoop.IsOwnCursorLabel(ocrHit.Text, target) && !UiaBridge.IsHighRisk(ocrHit.Text) && !AgentLoop.IsOnFeatherOrb(ocrHit.X, ocrHit.Y))
                {
                    pt = (ocrHit.X, ocrHit.Y);
                    ocrNote = $" '{Clip(ocrHit.Text)}' s={ocrHit.Score}";
                }
                if (pt == null && SwoopletClient.IsAvailable)
                {
                    pt = await SwoopletClient.GroundAsync(target, shot, ct).ConfigureAwait(false);
                    if (pt != null) gSrc = "swooplet";
                }
                if (pt == null && EchoVisionClient.IsAvailable)
                {
                    pt = await EchoVisionClient.GroundAsync(target, shot, ct).ConfigureAwait(false);
                    if (pt != null) gSrc = "echo";
                }
                if (pt == null && !SwoopletClient.SwoopletOnly && !EchoVisionClient.EchoOnly && (!Model.HasExternalCli || Model.Online) && Model.Online)
                {
                    pt = await Model.GroundAsync(target, shot, ct).ConfigureAwait(false);
                    if (pt != null) gSrc = "qwen";
                }
                if (pt != null && gSrc is "swooplet" or "echo")
                {
                    var snap = await OcrSnapper.SnapToTextAsync(shot, target, pt.Value.x, pt.Value.y, 220, 120, ct).ConfigureAwait(false);
                    if (snap != null && snap.Score >= 78 && !UiaBridge.IsHighRisk(snap.Text))
                        pt = (snap.X, snap.Y);
                    else if (gSrc == "swooplet" && SwoopletClient.CloseupEnabled)
                    {
                        var refPt = await SwoopletClient.RefineCropAsync(target, shot, pt.Value.x, pt.Value.y, ct).ConfigureAwait(false);
                        if (refPt != null) pt = refPt;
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
        SherpaAsr.UltrafastSpeech = on;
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
        SherpaAsr.UltrafastSpeech = false;
            Overlay.I?.SetSpeed(false);
        }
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
        SherpaAsr.UltrafastSpeech = false;
            Overlay.I?.SetSpeed(false);
        }
        if (Actions.ForegroundWindowOverride == null)
            AnnotationBoard.I?.ShowResponse("Stopped.");
        Overlay.I?.Log("stopped", 0, true);
        StopSpeaking();
        Stopped?.Invoke();
    }
}
