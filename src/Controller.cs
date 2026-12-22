using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Lightning;

internal sealed class Controller : IDisposable
{
    internal Launcher Launcher { get; } = new();
    readonly Overlay overlay = new();
    readonly Voice voice = new();
    readonly Brain brain;
    readonly LiveContext live;
    readonly EscHook interrupt;
    readonly System.Windows.Forms.Timer ui = new() { Interval = 100 };
    readonly CancellationTokenSource lifetime = new();
    Duplex duplex;
    string heard = "", feedback = "", reply = "", duplexText = "";
    volatile int playbackLevel;
    int duplexSpoken;
    long duplexEpoch, inputEpoch, feedbackAt, duplexReplyAt;
    bool screen, playback, wantsDuplex, speak = false, stopping, disposed, ready, autoStart = true;
    bool duplexUsesScreen, restoreOverlayAfterInput;
    IntPtr targetWindow;
    bool Busy => brain.Busy || live.Busy;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    const int RestoreWindow = 9;

    static readonly Regex LeadingWakeRx = new(
        @"^(?:(?:hey\s+)?(?:feather|jarvis|lightning|canary)\s+|ok\s+jarvis\s+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex LeadingCorrectionRx = new(
        @"^(?:nope|no|actually|instead|i\s+meant|i\s+mean|wait|hold\s+on|never\s+mind|cancel\s+that)\s+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex LeadingSpeedRx = new(
        @"^(?:as\s+fast\s+as\s+you\s+can|as\s+fast\s+as\s+possible|fast\s+as\s+you\s+can|fast\s+as\s+possible|max\s+speed|maximum\s+speed|(?:lightning|ultrafast|ultra\s+fast)\s+mode|full\s+speed|go\s+nuts|turbo\s+mode|hurry\s+up|do\s+it\s+fast)(?:\s+|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpeedOnAliasPrefixRx = new(
        @"^go\s+(?:faster|fastest|lightning|ultrafast|ultra\s+fast)(?:\s+|$)|^(?:lightning|ultrafast|ultra\s+fast)\s+on(?:\s+|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SpeedOnAliasSuffixRx = new(
        @"(?<lead>\s+)(?<alias>go\s+(?:faster|fastest|lightning|ultrafast|ultra\s+fast)|(?:lightning|ultrafast|ultra\s+fast)\s+on)\s*[.!?]?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex QuotedSpanRx = new(
        "\"[^\"\\r\\n]*\"|'[^'\\r\\n]*'|“[^”\\r\\n]*”",
        RegexOptions.Compiled);
    static readonly Regex TargetedInputRx = new(
        @"^(?:type|write|click|tap|press|paste|copy|cut|select\s+all|enter|escape|esc|backspace|delete|close(?:\s+(?:this\s+|the\s+)?window)?|switch(?:\s+window)?|alt\s+tab)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex BarePayloadRx = new(
        @"^(?:say|speak|tell\s+(?:me|them|him|her)|type|write)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal Controller()
    {
        AnnotationBoard.Initialize();
        FeatherCursor.Initialize();
        voice.AutoSpeak = speak;
        brain = new Brain(voice);
        brain.PlaybackTextProvider = () => voice.PlaybackText;
        live = new LiveContext(brain, voice);
        interrupt = new EscHook(() => PostUi(() => Stop()));
        overlay.Working = () => Busy;
        overlay.Speaking = () => voice.Speaking;
        overlay.Toggle += Toggle;
        overlay.OpenLauncher += Reveal;
        overlay.StopRequested += HandleOverlayStopRequested;
        overlay.ResumeRequested += HandleOverlayResumeRequested;
        overlay.CommandRequested += HandleOverlayCommandRequested;
        overlay.Result += SetFeedback;
        overlay.UserInput += () =>
        {
            inputEpoch++;
            // Hide Feather's companion cursor AND restore the OS cursor in the same moment so two cursors never appear together.
            FeatherCursor.Restore();
            if (!disposed && (Busy || voice.Speaking))
            {
                if (Busy)
                {
                    if (!string.IsNullOrWhiteSpace(brain.CurrentTask)) PausePolicy.Save(brain.CurrentTask);
                    Program.Log("physical user input interrupted active work");
                }
                brain.Interrupt();
            }
        };
        brain.LocalAction += () => PostUi(() =>
        {
            duplexSpoken = duplexText.Length;
            voice.StopSpeaking();
        });
        voice.Error += message => { if (!disposed) { Program.Log("voice.Error -> Stop: " + message); Stop(message); } };
        voice.Heard += (text, _, final) =>
        {
            if (!voice.Listening) return;
            if (text.Length > 0) heard = text;
            else if (final) heard = "";
            if (final && text.Length > 0)
            {
                try
                {
                    foreach (var item in MemoryStore.I.TriggerReminders(text))
                    {
                        string reminder = "Reminder: " + item.Text;
                        overlay.Heard(reminder, true);
                        SetFeedback(reminder);
                        if (speak) voice.Speak(reminder, brain.SpeedMode);
                    }
                }
                catch { }
            }
        };
        voice.AudioLevel += overlay.SetLevel;
        voice.PlaybackLevel += value => playbackLevel = value;
        live.Failed += message => PostUi(() =>
        {
            if (disposed) return;
            SetFeedback(message);
            overlay.Log(message, 0, false);
        });
        brain.Stopped += () => { if (!stopping && voice.Listening) Stop(); };
        brain.QuitRequested += () => PostUi(Quit);
        Launcher.StartStop += Toggle;
        Launcher.CommandSubmitted += SubmitTextCommand;
        Launcher.HideRequested += () => { if (!overlay.Visible) overlay.Show(); };
        Launcher.QuitRequested += Quit;
        Launcher.ScreenShareChanged += value => { screen = value; Configure(); Refresh(); };
        Launcher.ComputerAudioChanged += value =>
        {
            playback = value;
            playbackLevel = 0;
            if (voice.Listening) { Stop(); StartListening(); }
            else Refresh();
        };
        Launcher.SpeakChanged += value =>
        {
            speak = value;
            voice.AutoSpeak = value;
            if (!speak) duplexSpoken = duplexText.Length;
            Configure();
            Refresh();
        };
        Launcher.LightningChanged += value => live.SubmitTyped(value ? "lightning mode" : "normal speed");
        Launcher.DuplexChanged += value => { wantsDuplex = value; Configure(); Refresh(); };
        ui.Tick += (_, _) => { TrackTargetWindow(); CheckReminders(); UpdateFeatherCursor(); Refresh(); };
        live.Configure(false, speak);
    }

    internal void Start()
    {
        // Hidden launcher still needs a handle so hook/worker marshalling never targets an uncreated control.
        try { _ = Launcher.Handle; } catch { }
        overlay.SetMic(MicState.Paused, false);
        ready = interrupt.Install(overlay.Handle);
        if (!ready)
        {
            SetFeedback("Global stop unavailable. Restart Feather before listening.");
            Launcher.Show();
            ui.Start();
            Refresh();
            return;
        }
        // Compact orb is the normal view; the settings panel stays behind right-click / menu.
        overlay.Show();
        overlay.SetMic(MicState.Starting, false);
        ui.Start();
        Refresh();
        _ = Probe();
        Actions.PrewarmInstalledApps();
        if (Environment.GetEnvironmentVariable("FEATHER_UI_ONLY") == "1") return;
        try
        {
            Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }
        catch { }
        _ = Task.Run(() =>
        {
            SherpaAsr.Prewarm();
            PostUi(() => { if (autoStart && !disposed && !voice.Listening && !stopping) StartListening(); });
        });
    }

    async Task Probe()
    {
        try
        {
            bool apiPrimary = string.Equals(Environment.GetEnvironmentVariable("FEATHER_BACKEND"), "api", StringComparison.OrdinalIgnoreCase)
                && Model.HasExternalApiKey;
            if (!apiPrimary)
            {
                if (!disposed && DexterClient.IsAvailable && Environment.GetEnvironmentVariable("FEATHER_PREWARM_DEXTER") == "1")
                    _ = Task.Run(() => DexterClient.PrewarmAsync(lifetime.Token));
                if (!disposed && ClaudeClient.IsEnabled && !EchoVisionClient.EchoOnly && !SwoopletClient.SwoopletOnly)
                    _ = Task.Run(() => ClaudeClient.PrewarmAsync(lifetime.Token));
                if (!disposed && AgyClient.IsEnabled && !EchoVisionClient.EchoOnly && !SwoopletClient.SwoopletOnly)
                    _ = Task.Run(() => AgyClient.PrewarmAsync(lifetime.Token));
                if (!disposed && CodexClient.IsEnabled && !SwoopletClient.SwoopletOnly && !EchoVisionClient.EchoOnly)
                    _ = Task.Run(() => CodexClient.PrewarmAsync(lifetime.Token));
            }
            if (!disposed && WhisperServer.IsAvailable && !EchoVisionClient.EchoOnly)
                WhisperServer.PrewarmAsync();
            if (!apiPrimary || Environment.GetEnvironmentVariable("FEATHER_PREWARM_OLLAMA") == "1")
            {
                await Model.ProbeAsync(lifetime.Token);
                if (!disposed) Refresh();
            }
            // Skip pinning 3.3 GB Ollama VLM when an external API/CLI planner or EchoVision is active; free any stale VRAM load.
            if (Model.Online)
            {
                if ((apiPrimary || Model.HasExternalCli || EchoVisionClient.Enabled) &&
                    Environment.GetEnvironmentVariable("FEATHER_PREWARM_OLLAMA") != "1")
                    await Model.UnloadVisionAsync(lifetime.Token);
                else
                    await Model.PrewarmAsync(lifetime.Token);
            }
            if (!disposed && SwoopletClient.IsAvailable && SwoopletClient.EagerPrewarmEnabled)
                SwoopletClient.PreloadAsync();
            else if (!disposed && EchoVisionClient.IsAvailable && EchoVisionClient.EagerPrewarmEnabled)
                EchoVisionClient.PreloadAsync();
        }
        catch (OperationCanceledException) when (disposed) { }
    }

    // Controller endpoints for the hosted Feather widget and the native overlay fallback.
    internal void HandleOverlayStopRequested() => Stop();

    internal void HandleOverlayResumeRequested()
    {
        if (voice.Listening || Busy || voice.Speaking) return;
        bool keepLauncher = Launcher.Visible;
        StartListening();
        if (!voice.Listening && keepLauncher && !Launcher.Visible) Launcher.Show();
    }

    internal void HandleOverlayCommandRequested(string text) => SubmitTextCommand(text);

    void Toggle()
    {
        if (voice.Listening || Busy || voice.Speaking) Stop();
        else StartListening();
    }

    void StartListening()
    {
        StandbyWake.Stop();
        if (!ready)
        {
            SetFeedback("Global stop unavailable. Restart Feather before listening.");
            Refresh();
            return;
        }
        if (!ScreenConsent.EnsureAllowed(Launcher.Visible ? Launcher : null))
        {
            SetFeedback("Screen recording permission was denied.");
            Refresh();
            return;
        }
        bool keepLauncher = Launcher.Visible;
        SetFeedback("");
        voice.Start(playback);
        if (!voice.Listening)
        {
            Program.Log("audio unavailable: " + voice.Status);
            if (keepLauncher && !Launcher.Visible) Launcher.Show();
            Refresh();
            return;
        }
        Program.Log("listening: " + voice.Status);
        overlay.SetMic(MicState.Listening, screen);
        if (!overlay.Visible) overlay.Show();
        Configure();
        Refresh();
    }

    void Configure()
    {
        bool active = voice.Listening;
        bool share = active && screen;
        live.Configure(share, speak);
        overlay.SetMic(active ? MicState.Listening : MicState.Paused, share);

        bool wantDuplex = active && wantsDuplex;
        if (duplex != null && (!wantDuplex || duplexUsesScreen != share)) ClearDuplex();
        if (duplex == null) live.SetDuplexActive(false);
        if (!wantDuplex || duplex != null) return;

        var session = new Duplex(voice, share ? () => live.Frame : null);
        long epoch = ++duplexEpoch;
        duplexUsesScreen = share;
        duplex = session;
        reply = duplexText = "";
        duplexSpoken = 0;

        session.Error += message => PostUi(() =>
        {
            if (session != duplex || epoch != duplexEpoch) return;
            ClearDuplex();
            wantsDuplex = false;
            Launcher.ResetDuplex();
            string text = "Using Ollama instead. " + message;
            SetFeedback(text);
            overlay.Log(text, 0, false);
            Refresh();
        });
        session.Reply += delta => PostUi(() =>
        {
            if (session != duplex || epoch != duplexEpoch) return;
            AppendDuplexReply(delta);
        });
        session.TurnFinished += () => PostUi(() =>
        {
            if (session != duplex || epoch != duplexEpoch) return;
            FlushDuplexSpeech(true);
            if (reply.Length > 0) overlay.Heard(reply, true);
        });
        session.ReadyChanged += value => PostUi(() =>
        {
            if (session != duplex || epoch != duplexEpoch) return;
            live.SetDuplexActive(value);
        });
        _ = session.RunAsync();
    }

    void ClearDuplex()
    {
        var old = duplex;
        duplex = null;
        duplexEpoch++;
        reply = duplexText = "";
        duplexSpoken = 0;
        live.SetDuplexActive(false);
        old?.Dispose();
    }

    void AppendDuplexReply(string delta)
    {
        if (delta.Length == 0) return;
        reply += delta;
        duplexText += delta;
        if (reply.Length > 600) reply = reply[^600..];
        if (duplexText.Length > 2000)
        {
            int drop = duplexText.Length - 2000;
            duplexText = duplexText[drop..];
            duplexSpoken = Math.Max(0, duplexSpoken - drop);
        }
        duplexReplyAt = Environment.TickCount64;
        overlay.Heard(reply, false);
        FlushDuplexSpeech(false);
    }

    void FlushDuplexSpeech(bool endOfTurn)
    {
        if (!speak)
        {
            duplexSpoken = duplexText.Length;
            return;
        }
        if (duplexText.Length <= duplexSpoken) return;
        string remainder = duplexText[duplexSpoken..];
        int end = endOfTurn ? remainder.Length : remainder.LastIndexOfAny(['.', '?', '!']) + 1;
        if (end == 0) return;
        voice.Speak(remainder[..end], brain.SpeedMode, duplexSpoken != 0);
        duplexSpoken += end;
    }

    void Stop(string message = "", bool armStandby = true)
    {
        if (stopping || disposed) return;
        stopping = true;
        autoStart = false;
        inputEpoch++;
        try
        {
            StandbyWake.Stop();
            ClearDuplex();
            live.Cancel();
            live.Configure(false, speak);
            brain.StopAll();
            voice.Pause();
            FeatherCursor.Restore();
            overlay.SetMic(MicState.Paused, false);
            heard = "";
            playbackLevel = 0;
            SetFeedback(message);
            if (!Launcher.Visible && message.Length > 0) Reveal();
            if (armStandby && !disposed && !pausedBySystem)
            {
                StandbyWake.Start(reason => PostUi(() =>
                {
                    if (!disposed && !pausedBySystem && !voice.Listening && !stopping)
                    {
                        Program.Log("standby wake triggered: " + reason);
                        StartListening();
                    }
                }));
            }
            Refresh();
        }
        finally { stopping = false; }
    }

    void Quit()
    {
        Stop(armStandby: false);
        Launcher.Close();
        Application.Exit();
    }

    void Reveal()
    {
        Launcher.Show();
        Launcher.WindowState = FormWindowState.Normal;
        Launcher.Activate();
    }

    void SubmitTextCommand(string text)
    {
        if (disposed || string.IsNullOrWhiteSpace(text)) return;
        Model.PrewarmConnectionAsync();
        text = NormalizeSpeedAliases(text.Trim());
        SetFeedback("");
        heard = text;
        if (!TargetsForegroundInput(text))
        {
            live.SubmitTyped(text);
            Refresh();
            return;
        }
        _ = SubmitTargetedInputAsync(text);
    }

    async Task SubmitTargetedInputAsync(string text)
    {
        long epoch = inputEpoch;
        try
        {
            if (!await PrepareTargetForInput())
            {
                RefuseTargetedInput();
                return;
            }
            if (disposed || epoch != inputEpoch) return;
            restoreOverlayAfterInput = true;
            if (overlay.Visible) overlay.Hide();
            if (Launcher.Visible) Launcher.Hide();
            live.SubmitTyped(text);
        }
        catch (Exception ex)
        {
            string message = "Input command not run: " + ex.Message.Split('\n')[0];
            SetFeedback(message);
            overlay.Log(message, 0, false);
        }
        Refresh();
    }

    async Task<bool> PrepareTargetForInput()
    {
        var target = targetWindow;
        if (!IsTargetWindow(target)) return false;
        if (IsIconic(target)) ShowWindow(target, RestoreWindow);
        if (GetForegroundWindow() != target) Actions.ForceForegroundWindow(target);
        for (int i = 0; i < 8; i++)
        {
            if (GetForegroundWindow() == target) return true;
            await Task.Delay(25);
        }
        return false;
    }

    void RefuseTargetedInput()
    {
        const string message = "Focus the target app first; Feather will not type or click into its own UI.";
        SetFeedback(message);
        overlay.Log(message, 0, false);
        if (!Launcher.Visible && !overlay.Visible) Reveal();
        Refresh();
    }

    void TrackTargetWindow()
    {
        var foreground = GetForegroundWindow();
        if (IsTargetWindow(foreground)) targetWindow = foreground;
        if (targetWindow != IntPtr.Zero && !IsWindow(targetWindow)) targetWindow = IntPtr.Zero;
    }

    static bool IsTargetWindow(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindow(window)) return false;
        GetWindowThreadProcessId(window, out uint pid);
        return pid != Environment.ProcessId;
    }

    static string StripLeadingControl(string text)
    {
        string s = text.Trim();
        for (int i = 0; i < 8; i++)
        {
            if (s.StartsWith("hey lightning mode", StringComparison.OrdinalIgnoreCase))
            {
                s = s[4..].TrimStart();
                continue;
            }
            var match = LeadingSpeedRx.Match(s);
            if (match.Success)
            {
                s = s[match.Length..].TrimStart();
                continue;
            }
            match = LeadingWakeRx.Match(s);
            if (match.Success)
            {
                s = s[match.Length..].TrimStart();
                continue;
            }
            match = LeadingCorrectionRx.Match(s);
            if (match.Success)
            {
                s = s[match.Length..].TrimStart();
                continue;
            }
            break;
        }
        return s;
    }

    static bool TargetsForegroundInput(string text) => TargetedInputRx.IsMatch(StripLeadingControl(text));

    static string NormalizeSpeedAliases(string text)
    {
        int wakeLength = LeadingWakeLength(text);
        string rest = text[wakeLength..].TrimStart();
        string rewritten = RewriteSpeedAlias(rest);
        return rewritten == rest ? text : text[..wakeLength] + rewritten;
    }

    static int LeadingWakeLength(string text)
    {
        if (text.StartsWith("hey lightning mode", StringComparison.OrdinalIgnoreCase)) return 4;
        var match = LeadingWakeRx.Match(text);
        if (!match.Success) return 0;
        string rest = text[match.Length..];
        if (match.Value.Trim().Equals("lightning", StringComparison.OrdinalIgnoreCase) &&
            (rest.Equals("mode", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("mode ", StringComparison.OrdinalIgnoreCase) ||
             rest.Equals("on", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("on ", StringComparison.OrdinalIgnoreCase) ||
             rest.Equals("off", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("off ", StringComparison.OrdinalIgnoreCase)))
            return 0;
        return match.Length;
    }

    static string RewriteSpeedAlias(string text)
    {
        string key = Regex.Replace(text.Trim().TrimEnd('.', '!', '?'), @"\s+", " ").ToLowerInvariant();
        if (key is "go faster" or "go fastest" or "go lightning" or "lightning on") return "lightning mode";
        if (key == "lightning off") return "normal speed";

        var prefix = SpeedOnAliasPrefixRx.Match(text);
        if (prefix.Success)
        {
            string tail = text[prefix.Length..].TrimStart();
            return tail.Length == 0 ? "lightning mode" : "as fast as you can " + tail;
        }

        var suffix = SpeedOnAliasSuffixRx.Match(text);
        if (suffix.Success && !InsideQuotedSpan(text, suffix.Groups["alias"].Index))
        {
            string before = text[..suffix.Index].TrimEnd();
            if (!BarePayloadRx.IsMatch(StripLeadingControl(before))) return before + " as fast as you can";
        }
        return text;
    }

    static bool InsideQuotedSpan(string text, int index)
    {
        foreach (Match quoted in QuotedSpanRx.Matches(text))
        {
            if (index >= quoted.Index && index < quoted.Index + quoted.Length) return true;
        }
        return false;
    }

    void UpdateFeatherCursor()
    {
        bool controlling = !disposed && (brain.Busy || live.Busy);
        FeatherCursor.SetActive(controlling, brain.SpeedMode);
    }

    long lastReminderCheck;

    void CheckReminders()
    {
        long now = Environment.TickCount64;
        if (now - lastReminderCheck < 500) return;
        lastReminderCheck = now;
        IReadOnlyList<MemoryItem> due;
        try { due = MemoryStore.I.DueReminders(DateTime.UtcNow); }
        catch { return; }
        foreach (var item in due)
        {
            string text = "Reminder: " + item.Text;
            overlay.Heard(text, true);
            SetFeedback(text);
            if (speak) voice.Speak(text, brain.SpeedMode);
        }
    }

    void PostUi(Action action)
    {
        if (disposed || Launcher.IsDisposed || Launcher.Disposing) return;
        try
        {
            if (!Launcher.IsHandleCreated) Launcher.CreateControl();
            if (Launcher.InvokeRequired) Launcher.BeginInvoke(action);
            else action();
        }
        catch (InvalidOperationException) { }
    }

    void SetFeedback(string message)
    {
        feedback = message;
        feedbackAt = Environment.TickCount64;
    }

    static string Clip(string text, int width) =>
        text.Length <= width ? text : text[..Math.Max(0, width - 1)] + "…";

    void Refresh()
    {
        if (disposed) return;
        if (restoreOverlayAfterInput && !Busy)
        {
            restoreOverlayAfterInput = false;
            if (!overlay.Visible) overlay.Show();
        }
        if (duplex != null && duplexText.Length > duplexSpoken &&
            Environment.TickCount64 - duplexReplyAt > 650)
            FlushDuplexSpeech(true);
        if (!Launcher.Visible) return;

        string status = duplex == null ? live.Status : duplex.Ready ? "Duplex live" : "Connecting to MiniCPM-o";
        if (playback && voice.Listening)
        {
            status += " · computer audio " + playbackLevel + "%";
            string context = voice.PlaybackText;
            if (context.Length > 0) status += " · \"" + Clip(context, 42) + "\"";
        }

        long answerAt = live.Answer.Length > 0 ? live.AnswerAt : 0;
        long duplexAt = reply.Length > 0 ? duplexReplyAt : 0;
        long noteAt = feedback.Length > 0 ? feedbackAt : 0;
        string text;
        if (answerAt >= duplexAt && answerAt >= noteAt && answerAt > 0) text = live.Answer;
        else if (duplexAt >= noteAt && duplexAt > 0) text = reply;
        else text = feedback;

        Launcher.Update(new UiState(voice.Listening, voice.Listening ? MicState.Listening : MicState.Paused,
            brain.SpeedMode, Busy, voice.Speaking, screen, playback, speak, voice.Status, Model.Status,
            status, heard, text));
    }

    bool pausedBySystem;

    void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (disposed) return;
        if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect)
        {
            PostUi(() =>
            {
                if (voice.Listening) { pausedBySystem = true; Stop("Paused (locked)", armStandby: false); }
            });
        }
        else if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionUnlock or Microsoft.Win32.SessionSwitchReason.ConsoleConnect)
        {
            PostUi(() =>
            {
                if (pausedBySystem && !disposed && !voice.Listening && !stopping) { pausedBySystem = false; StartListening(); }
            });
        }
    }

    void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (disposed) return;
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
            PostUi(() => { if (voice.Listening) { pausedBySystem = true; Stop("Paused (sleep)", armStandby: false); } });
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            PostUi(() => { if (pausedBySystem && !disposed && !voice.Listening && !stopping) { pausedBySystem = false; StartListening(); } });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
        catch { }
        inputEpoch++;
        lifetime.Cancel();
        ui.Dispose();
        interrupt.Dispose();
        var oldDuplex = duplex;
        duplex = null;
        duplexEpoch++;
        oldDuplex?.Dispose();
        live.Dispose();
        brain.StopAll();
        DexterClient.Shutdown();
        ClaudeClient.Shutdown();
        AgyClient.Shutdown();
        CodexClient.Shutdown();
        SwoopletClient.Shutdown();
        EchoVisionClient.Shutdown();
        WhisperServer.Shutdown();
        StandbyWake.Stop();
        voice.Dispose();
        DxgiCapture.Shutdown();
        try { CdpBrowserClient.Shared.Dispose(); } catch { }
        FeatherCursor.Dispose();
        AnnotationBoard.I?.Dispose();
        overlay.Dispose();
        Launcher.Dispose();
        lifetime.Dispose();
    }
}
