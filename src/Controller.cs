using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Lightning;

internal sealed class Controller : IDisposable
{
    internal Launcher Launcher { get; } = new();
    readonly Overlay overlay = new();
    FeatherMenu menu;
    FeatherMenuCallbacks menuCallbacks;
    readonly Voice voice = new();
    readonly Brain brain;
    readonly LiveContext live;
    readonly EscHook interrupt;
    readonly System.Windows.Forms.Timer ui = new() { Interval = 100 };
    readonly CancellationTokenSource lifetime = new();
    SynchronizationContext uiContext;
    volatile Duplex duplex;
    volatile string heard = "", feedback = "", reply = "", duplexText = "";
    bool duplexTurnClosed;
    volatile int playbackLevel;
    int targetedInputActive;
    int duplexSpoken;
    long duplexEpoch, inputEpoch, feedbackAt, duplexReplyAt, restoreOverlayNotBeforeTick;
    bool screen = true, playback, wantsDuplex, speak = false, ready, autoStart = true;
    bool wantsStreamer;
    Task streamerStopTask;
    volatile bool stopping, disposed;
    bool duplexUsesScreen, restoreOverlayAfterInput, restoreOverlaySawBusy;
    bool lastActivityBusy, lastActivitySpeaking;
    string lastActivityWatch = "";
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
        uiContext = SynchronizationContext.Current;
        wantsStreamer = FeatherConfig.Current.EnableStreamerMode ||
            string.Equals(Environment.GetEnvironmentVariable("FEATHER_STREAMER_MODE"), "1", StringComparison.OrdinalIgnoreCase);
        AnnotationBoard.Initialize();
        StreamerModeServer.I.BindUiDispatch(PostUi);
        FeatherCursor.Initialize();
        voice.AutoSpeak = speak;
        brain = new Brain(voice);
        brain.PlaybackTextProvider = () => voice.PlaybackText;
        live = new LiveContext(brain, voice);
        live.StateChanged += OnLiveStateChanged;
        LocalWatcher.StateChanged += OnLocalWatcherStateChanged;
        interrupt = new EscHook(OnDoubleEscape, OnSingleEscape);
        overlay.Working = () => Busy;
        overlay.Speaking = () => voice.Speaking;
        overlay.Toggle += Toggle;
        overlay.OpenLauncher += Reveal;
        overlay.MenuRequested += HandleOverlayMenuRequested;
        overlay.StopRequested += HandleOverlayStopRequested;
        overlay.ResumeRequested += HandleOverlayResumeRequested;
        overlay.CommandRequested += HandleOverlayCommandRequested;
        overlay.Result += SetFeedback;
        overlay.UserInput += HandlePhysicalUserInput;
        brain.LocalAction += () => PostUi(() =>
        {
            duplex?.Interrupt();
            duplexTurnClosed = true;
            duplexSpoken = duplexText.Length;
            voice.StopSpeaking();
            SyncOverlayActivity();
        });
        voice.Error += message => PostUi(() => { if (!disposed) { Program.Log("voice.Error -> Stop: " + message); Stop(message); } });
        voice.Heard += (text, _, final) =>
        {
            if (disposed || !voice.Listening) return;
            text ??= "";
            if (text.Length > 0) duplex?.Interrupt();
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
            PostUi(SyncOverlayActivity);
        };
        voice.AudioLevel += overlay.SetLevel;
        voice.PlaybackLevel += value => playbackLevel = value;
        live.Failed += message => PostUi(() =>
        {
            if (disposed) return;
            SetFeedback(message);
            overlay.Log(message, 0, false);
            SyncOverlayActivity();
        });
        brain.Stopped += () => PostUi(() =>
        {
            if (disposed) return;
            if (!stopping && voice.Listening) Stop();
            SyncOverlayActivity();
        });
        brain.Question += (_, _) => PostUi(SyncOverlayActivity);
        brain.QuitRequested += () => PostUi(Quit);
        Launcher.StartStop += Toggle;
        Launcher.CommandSubmitted += SubmitTextCommand;
        Launcher.HideRequested += () => { if (!overlay.Visible) overlay.Show(); };
        Launcher.QuitRequested += Quit;
        Launcher.ComputerAudioChanged += ApplyComputerAudio;
        Launcher.SpeakChanged += ApplyVoiceReplies;
        Launcher.LightningChanged += ApplyUltrafast;
        Launcher.DuplexChanged += value => { wantsDuplex = value; Configure(); Refresh(); };
        Launcher.StreamerModeChanged += OnStreamerModeChanged;
        Launcher.SetStreamerModeChecked(wantsStreamer);
        ui.Tick += (_, _) => { TrackTargetWindow(); CheckReminders(); UpdateFeatherCursor(); SyncOverlayActivity(); Refresh(); };
        live.Configure(false, speak);
    }

    internal void Start()
    {
        // Hidden launcher still needs a handle so worker marshalling never targets an uncreated control.
        // The emergency stop no longer depends on this handle existing.
        try { _ = Launcher.Handle; } catch (Exception ex) { Program.Log("launcher handle prewarm failed: " + ex.Message); }
        uiContext ??= SynchronizationContext.Current;
        if (wantsStreamer) StartStreamer(userToggle: false);
        Actions.StartForegroundTracker();
        SpeculativeCache.StartForegroundWatcher();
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
        catch (Exception ex) { if (!disposed) Program.Log("probe: " + ex.Message); }
    }

    // Controller endpoints for the hosted Feather widget and the native overlay fallback.
    internal void HandleOverlayStopRequested() => Stop();

    void HandleOverlayMenuRequested() => OpenFeatherMenu(System.Windows.Forms.Cursor.Position);

    void OpenFeatherMenu(Point location)
    {
        if (disposed) return;
        if (Launcher.IsDisposed || Launcher.Disposing) return;
        if (Launcher.InvokeRequired)
        {
            PostUi(() => OpenFeatherMenu(location));
            return;
        }
        try
        {
            if (menu == null || menu.IsDisposed || menu.Disposing) menu = new FeatherMenu();
            menuCallbacks ??= CreateMenuCallbacks();
            menu.Open(location, BuildMenuSnapshot(), menuCallbacks);
        }
        catch (Exception ex) { Program.Log("menu open: " + ex.Message); }
    }

    FeatherMenuCallbacks CreateMenuCallbacks() => new()
    {
        ToggleListening = Toggle,
        SetScreenAwareness = ApplyScreenShare,
        SetSystemAudio = ApplyComputerAudio,
        SetVoiceReplies = ApplyVoiceReplies,
        SetUltrafast = ApplyUltrafast,
        SetDryRun = ApplyDryRun,
        SetStreamerMode = ApplyStreamerModeFromMenu,
        SetMaskAiScreenshots = ApplyMaskAiScreenshots,
        OpenCleanShare = ToggleCleanShareWindow,
        CopyObsUrl = CopyObsViewerUrl,
        ResetResponseCard = ResetResponseCard,
        ClearDrawings = ClearDrawings,
        OpenControlPanel = Reveal,
        Quit = Quit
    };

    static bool IsEnvOn(string key) =>
        string.Equals(Environment.GetEnvironmentVariable(key), "1", StringComparison.OrdinalIgnoreCase);

    static System.Reflection.PropertyInfo DryRunProperty()
    {
        try
        {
            var prop = typeof(FeatherConfig).GetProperty("DryRunMode",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            return prop != null && prop.PropertyType == typeof(bool) && prop.CanRead && prop.CanWrite ? prop : null;
        }
        catch { return null; }
    }

    static bool IsDryRunEnabled()
    {
        string env = Environment.GetEnvironmentVariable("FEATHER_DRY_RUN");
        if (!string.IsNullOrEmpty(env)) return string.Equals(env, "1", StringComparison.OrdinalIgnoreCase);
        try
        {
            var prop = DryRunProperty();
            return prop != null && prop.GetValue(FeatherConfig.Current) is bool on && on;
        }
        catch { return false; }
    }

    static void PersistDryRunIfAvailable(bool value)
    {
        try
        {
            var prop = DryRunProperty();
            if (prop == null) return;
            var cfg = FeatherConfig.Current;
            if (prop.GetValue(cfg) is bool current && current == value) return;
            prop.SetValue(cfg, value);
            FeatherConfig.Save(cfg);
        }
        catch { }
    }

    FeatherMenuSnapshot BuildMenuSnapshot() => new(
        Listening: voice.Listening,
        Busy: Busy,
        Speaking: voice.Speaking,
        Watching: LocalWatcher.IsWatching,
        Ultrafast: brain.SpeedMode,
        ScreenAwareness: screen,
        SystemAudio: playback,
        VoiceReplies: speak,
        DryRun: IsDryRunEnabled(),
        StreamerMode: wantsStreamer,
        StreamerRunning: StreamerModeServer.I.IsRunning,
        StreamerUrl: StreamerModeServer.I.ViewerUrl ?? "",
        MaskAiScreenshots: LiveContext.MaskAiEnabled);

    void SyncMenu()
    {
        var current = menu;
        if (current == null || current.IsDisposed || current.Disposing) return;
        current.UpdateSnapshot(BuildMenuSnapshot());
    }

    void SyncLauncherToggles() => Launcher.SyncMenuToggles(screen, playback, speak, brain.SpeedMode);

    void ApplyScreenShare(bool value)
    {
        if (disposed || screen) return;
        screen = true;
        Configure();
        SyncLauncherToggles();
        SyncMenu();
        Refresh();
    }

    void ApplyComputerAudio(bool value)
    {
        if (disposed || playback == value) return;
        playback = value;
        playbackLevel = 0;
        if (voice.Listening) { Stop(); StartListening(); }
        SyncLauncherToggles();
        SyncMenu();
        Refresh();
    }

    void ApplyVoiceReplies(bool value)
    {
        if (disposed || speak == value) return;
        speak = value;
        voice.AutoSpeak = value;
        if (!speak) duplexSpoken = duplexText.Length;
        Configure();
        SyncLauncherToggles();
        SyncMenu();
        Refresh();
    }

    void ApplyUltrafast(bool value)
    {
        if (disposed) return;
        live.SubmitTyped(value ? "lightning mode" : "normal speed");
        SyncLauncherToggles();
        SyncMenu();
        Refresh();
    }

    void ApplyDryRun(bool value)
    {
        if (disposed) return;
        Environment.SetEnvironmentVariable("FEATHER_DRY_RUN", value ? "1" : "0");
        PersistDryRunIfAvailable(value);
        Program.Log("dry-run preview " + (value ? "enabled" : "disabled"));
        SyncMenu();
        Refresh();
    }

    void ApplyStreamerModeFromMenu(bool value)
    {
        if (disposed) return;
        Launcher.SetStreamerModeChecked(value);
        OnStreamerModeChanged(value);
        SyncMenu();
        Refresh();
    }

    void ApplyMaskAiScreenshots(bool value)
    {
        if (disposed) return;
        var cfg = FeatherConfig.Current;
        if (cfg.MaskAiScreenshots != value)
        {
            cfg.MaskAiScreenshots = value;
            FeatherConfig.Save(cfg);
        }
        Environment.SetEnvironmentVariable("FEATHER_MASK_AI_SCREENSHOTS", value ? "1" : "0");
        SyncMenu();
        Refresh();
    }

    void ToggleCleanShareWindow()
    {
        if (!StreamerModeServer.I.IsRunning)
        {
            ApplyStreamerModeFromMenu(true);
            return;
        }
        StreamerModeServer.I.TogglePreviewWindow();
        SyncMenu();
    }

    void CopyObsViewerUrl()
    {
        string url = StreamerModeServer.I.ViewerUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            SetFeedback("Streamer mode is not running.");
            Refresh();
            return;
        }
        try
        {
            System.Windows.Forms.Clipboard.SetText(url);
            SetFeedback("OBS viewer URL copied");
        }
        catch (Exception ex)
        {
            Program.Log("copy OBS URL: " + ex.Message);
            SetFeedback("Could not copy OBS viewer URL");
        }
        Refresh();
    }

    void ResetResponseCard()
    {
        AnnotationBoard.I?.ResetCardLayout();
        SyncMenu();
    }

    void ClearDrawings()
    {
        AnnotationBoard.I?.Clear();
        SyncMenu();
    }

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

        var session = new Duplex(voice, share ? () => live.Frame : null, share ? live : null);
        long epoch = ++duplexEpoch;
        duplexUsesScreen = share;
        duplex = session;
        reply = duplexText = "";
        duplexSpoken = 0;
        duplexTurnClosed = false;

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
            duplexTurnClosed = true;
        });
        session.ReadyChanged += value => PostUi(() =>
        {
            if (session != duplex || epoch != duplexEpoch) return;
            live.SetDuplexActive(value);
            if (!value) duplexTurnClosed = true;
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
        duplexTurnClosed = false;
        live.SetDuplexActive(false);
        old?.Dispose();
    }

    void AppendDuplexReply(string delta)
    {
        if (delta.Length == 0) return;
        if (duplexTurnClosed)
        {
            duplexTurnClosed = false;
            reply = "";
            duplexText = "";
            duplexSpoken = 0;
        }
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
        restoreOverlayAfterInput = false;
        restoreOverlaySawBusy = false;
        Interlocked.Increment(ref inputEpoch);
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
            overlay.ClearLiveAction();
            AnnotationBoard.I?.Clear();
            if (!overlay.Visible && !overlay.IsDisposed && !overlay.Disposing) overlay.Show();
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

    void OnStreamerModeChanged(bool value)
    {
        if (disposed) return;
        wantsStreamer = value;
        var cfg = FeatherConfig.Current;
        if (cfg.EnableStreamerMode != value)
        {
            cfg.EnableStreamerMode = value;
            FeatherConfig.Save(cfg);
        }
        if (value) StartStreamer(userToggle: true);
        else StopStreamer();
        Refresh();
    }

    void StartStreamer(bool userToggle)
    {
        var server = StreamerModeServer.I;
        var pendingStop = streamerStopTask;
        if (pendingStop != null && !pendingStop.IsCompleted)
        {
            // A background stop is still winding down; start as soon as it finishes instead of racing it.
            _ = pendingStop.ContinueWith(_ => PostUi(() =>
            {
                if (disposed || !wantsStreamer) return;
                StartStreamer(userToggle);
            }), TaskScheduler.Default);
            return;
        }
        try
        {
            var cfg = FeatherConfig.Current;
            int port = cfg.StreamerModePort;
            string envPort = Environment.GetEnvironmentVariable("FEATHER_STREAMER_PORT");
            if (int.TryParse(envPort, out int parsedPort) && parsedPort >= 1024 && parsedPort <= 65535) port = parsedPort;
            if (port < 1024 || port > 65535) port = 17845;
            bool pixelate = cfg.StreamerPixelate ||
                string.Equals(Environment.GetEnvironmentVariable("FEATHER_STREAMER_PIXELATE"), "1", StringComparison.OrdinalIgnoreCase);
            server.Pixelate = pixelate;
            if (!server.IsRunning)
            {
                if (!server.Start(port, pixelate))
                {
                    wantsStreamer = false;
                    if (cfg.EnableStreamerMode) { cfg.EnableStreamerMode = false; FeatherConfig.Save(cfg); }
                    Launcher.SetStreamerModeChecked(false);
                    SetFeedback("Streamer feed unavailable on 127.0.0.1:" + port);
                    Program.Log("StreamerMode start failed on port " + port);
                    return;
                }
                Program.Log("StreamerMode URL: " + server.ViewerUrl);
            }
            int activePort = server.Port > 0 ? server.Port : port;
            server.ShowPreviewWindow();
            if (userToggle)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(server.ViewerUrl))
                        System.Windows.Forms.Clipboard.SetText(server.ViewerUrl);
                }
                catch { }
            }
            SetFeedback("Clean Share ready (Discord/Zoom/Teams/OBS) + 127.0.0.1:" + activePort);
        }
        catch (Exception ex)
        {
            Program.Log("StreamerMode start error: " + ex.Message);
            wantsStreamer = false;
            var cfg = FeatherConfig.Current;
            if (cfg.EnableStreamerMode) { cfg.EnableStreamerMode = false; FeatherConfig.Save(cfg); }
            Launcher.SetStreamerModeChecked(false);
            SetFeedback("Streamer feed unavailable");
        }
    }

    void StopStreamer(bool background = true)
    {
        var server = StreamerModeServer.I;
        if (!background)
        {
            try { server.Stop(); }
            catch (Exception ex) { Program.Log("StreamerMode stop error: " + ex.Message); }
            return;
        }
        // Stopping waits up to 1.5 s for a slow MJPEG client; never block the UI thread on a toggle.
        streamerStopTask = Task.Run(() =>
        {
            try { server.Stop(); }
            catch (Exception ex) { Program.Log("StreamerMode stop error: " + ex.Message); }
        });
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
        long epoch = Interlocked.Increment(ref inputEpoch);
        Interlocked.Increment(ref targetedInputActive);
        bool hidOverlay = false;
        try
        {
            if (!await PrepareTargetForInput(epoch))
            {
                if (!disposed && epoch == Interlocked.Read(ref inputEpoch)) RefuseTargetedInput();
                return;
            }
            if (disposed || epoch != Interlocked.Read(ref inputEpoch)) return;
            restoreOverlayAfterInput = true;
            restoreOverlaySawBusy = false;
            restoreOverlayNotBeforeTick = Environment.TickCount64 + 450;
            if (overlay.Visible) { overlay.Hide(); hidOverlay = true; }
            if (Launcher.Visible) Launcher.Hide();
            live.SubmitTyped(text);
            if (Busy) restoreOverlaySawBusy = true;
        }
        catch (Exception ex)
        {
            restoreOverlayAfterInput = false;
            restoreOverlaySawBusy = false;
            if (hidOverlay && !disposed && !stopping && !overlay.Visible)
                PostUi(() => { if (!disposed && !stopping && !overlay.Visible) overlay.Show(); });
            string message = "Input command not run: " + ex.Message.Split('\n')[0];
            SetFeedback(message);
            overlay.Log(message, 0, false);
        }
        finally
        {
            Interlocked.Decrement(ref targetedInputActive);
        }
        Refresh();
    }

    async Task<bool> PrepareTargetForInput(long epoch)
    {
        if (disposed) return false;
        IntPtr current = GetForegroundWindow();
        // Fail closed when a third-party privacy-shielded app (password manager, security dialog) is focused:
        // never type into it. Feather's own launcher/widget are not a security surface, so a targeted command
        // submitted from our own UI resumes the last non-Feather target window instead of being refused.
        if (current != IntPtr.Zero && PrivacyAppPolicy.IsForegroundSensitive(current, includeSelf: false)) return false;
        IntPtr target;
        if (Actions.IsCandidateTargetWindow(current))
        {
            target = current;
            targetWindow = current;
        }
        else target = targetWindow;
        if (!IsTargetWindow(target)) return false;
        if (IsIconic(target)) ShowWindow(target, RestoreWindow);
        if (GetForegroundWindow() != target) Actions.ForceForegroundWindow(target);
        if (GetForegroundWindow() == target) return true;
        for (int i = 0; i < 8; i++)
        {
            if (disposed || epoch != Interlocked.Read(ref inputEpoch)) return false;
            await Task.Delay(15);
            if (!IsTargetWindow(target)) return false;
            if (GetForegroundWindow() == target) return true;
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
        // Skip the per-tick process lookup when the tracked target is still the foreground window.
        if (foreground != IntPtr.Zero && foreground != targetWindow && Actions.IsTrackableForegroundWindow(foreground)) targetWindow = foreground;
        if (targetWindow != IntPtr.Zero && !IsTargetWindow(targetWindow)) targetWindow = IntPtr.Zero;
    }

    static bool IsTargetWindow(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindow(window)) return false;
        GetWindowThreadProcessId(window, out uint pid);
        return pid != 0 && pid != Environment.ProcessId;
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

    void OnLocalWatcherStateChanged() => PostUi(SyncOverlayActivity);

    void OnLiveStateChanged() => PostUi(() => { SyncOverlayActivity(); Refresh(); });

    void SyncOverlayActivity()
    {
        if (disposed) return;
        bool busy = Busy;
        bool speaking = voice.Speaking;
        string watch = LocalWatcher.IsWatching ? LocalWatcher.ActiveLabel ?? "" : "";
        if (busy == lastActivityBusy && speaking == lastActivitySpeaking && watch == lastActivityWatch) return;
        lastActivityBusy = busy;
        lastActivitySpeaking = speaking;
        lastActivityWatch = watch;
        overlay.NotifyActivityChanged();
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

    void HandlePhysicalUserInput()
    {
        Interlocked.Increment(ref inputEpoch);
        try { duplex?.Interrupt(); } catch (ObjectDisposedException) { }
        if (duplex != null) { duplexTurnClosed = true; duplexSpoken = duplexText.Length; }
        // Hide Feather's companion cursor AND restore the OS cursor in the same moment so two cursors never appear together.
        FeatherCursor.Restore();
        if (disposed) return;
        bool activeWork = Busy || AgentLoop.IsRunning || Volatile.Read(ref targetedInputActive) > 0;
        if (activeWork || voice.Speaking)
        {
            if (activeWork)
            {
                if (!string.IsNullOrWhiteSpace(brain.CurrentTask)) PausePolicy.Save(brain.CurrentTask);
                Program.Log("physical user input interrupted active work");
            }
            brain.Interrupt();
        }
        SyncOverlayActivity();
    }

    // Runs on the WH_KEYBOARD_LL hook thread (the UI thread). It must only read flags and queue work:
    // any blocking call here risks LowLevelHooksTimeout, after which Windows silently removes the hook.
    void OnSingleEscape()
    {
        if (disposed) return;
        // Idle single-Esc is left alone so normal app Esc presses (exiting fullscreen video, dialogs) still work.
        if (!Busy && !AgentLoop.IsRunning && Volatile.Read(ref targetedInputActive) == 0 && !voice.Speaking) return;
        Program.Log("EscHook single-Esc while active");
        ThreadPool.UnsafeQueueUserWorkItem(_ => CancelWorkFromEscape("EscHook single-Esc interrupted active work"), null);
    }

    void OnDoubleEscape()
    {
        if (disposed) return;
        Program.Log("EscHook double-Esc emergency stop");
        // 1) Cancel active agent work immediately on a worker thread; independent of any window handle or UI pump.
        ThreadPool.UnsafeQueueUserWorkItem(_ => CancelWorkFromEscape("EscHook double-Esc canceled active work"), null);
        // 2) Queue the full Stop() to the UI thread; BeginInvoke never blocks the hook callback.
        PostEmergencyUi(() =>
        {
            if (disposed) return;
            Program.Log("EscHook double-Esc Stop() running on UI thread");
            try { Stop(); }
            catch (Exception ex) { Program.Log("EscHook double-Esc Stop error: " + ex.Message); }
        });
    }

    void CancelWorkFromEscape(string reason)
    {
        if (disposed) return;
        try
        {
            bool activeWork = Busy || AgentLoop.IsRunning || Volatile.Read(ref targetedInputActive) > 0;
            if (!activeWork && !voice.Speaking) return;
            Interlocked.Increment(ref inputEpoch);
            if (activeWork && !string.IsNullOrWhiteSpace(brain.CurrentTask)) PausePolicy.Save(brain.CurrentTask);
            try { duplex?.Interrupt(); } catch (ObjectDisposedException) { }
            brain.Interrupt();
            Program.Log(reason);
            PostEmergencyUi(() => { if (disposed) return; duplexTurnClosed = true; duplexSpoken = duplexText.Length; SyncOverlayActivity(); });
        }
        catch (Exception ex) { Program.Log("EscHook cancel error: " + ex.Message); }
    }

    // UI dispatch for the emergency stop: overlay first, then launcher, then the captured WinForms context.
    // Always asynchronous so Stop() can never execute inside the low-level hook callback.
    void PostEmergencyUi(Action action)
    {
        if (disposed) return;
        if (BeginPost(overlay, action)) return;
        if (BeginPost(Launcher, action)) return;
        var context = uiContext;
        if (context != null)
        {
            try
            {
                context.Post(_ => { if (!disposed) action(); }, null);
                Program.Log("EscHook UI dispatch via SynchronizationContext");
                return;
            }
            catch (InvalidOperationException) { }
        }
        Program.Log("EscHook UI dispatch unavailable: no overlay/launcher handle or UI context");
    }

    static bool BeginPost(System.Windows.Forms.Control control, Action action)
    {
        if (control == null || control.IsDisposed || control.Disposing || !control.IsHandleCreated) return false;
        try { control.BeginInvoke(action); return true; }
        catch (InvalidOperationException) { return false; }
    }

    void PostUi(Action action)
    {
        if (disposed) return;
        if (TryPostTo(Launcher, action)) return;
        if (TryPostTo(overlay, action)) return;
        var context = uiContext;
        if (context == null) return;
        try { context.Post(_ => { if (!disposed) action(); }, null); }
        catch (InvalidOperationException) { }
    }

    static bool TryPostTo(System.Windows.Forms.Control control, Action action)
    {
        if (control == null || control.IsDisposed || control.Disposing || !control.IsHandleCreated) return false;
        try
        {
            if (control.InvokeRequired) control.BeginInvoke(action);
            else action();
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    void SetFeedback(string message)
    {
        feedback = message ?? "";
        Interlocked.Exchange(ref feedbackAt, Environment.TickCount64);
    }

    static string Clip(string text, int width) =>
        text.Length <= width ? text : text[..Math.Max(0, width - 1)] + "…";

    void Refresh()
    {
        if (disposed) return;
        SyncOverlayActivity();
        SyncMenu();
        if (restoreOverlayAfterInput)
        {
            bool busyNow = Busy;
            if (busyNow) restoreOverlaySawBusy = true;
            if (!busyNow && (restoreOverlaySawBusy || Environment.TickCount64 >= restoreOverlayNotBeforeTick))
            {
                restoreOverlayAfterInput = false;
                restoreOverlaySawBusy = false;
                if (!stopping && !overlay.Visible) overlay.Show();
            }
        }
        if (duplex != null && duplexText.Length > duplexSpoken &&
            Environment.TickCount64 - duplexReplyAt > 650)
            FlushDuplexSpeech(true);
        if (!Launcher.Visible) return;

        string status = duplex == null ? live.Status : duplex.Ready ? "Duplex live" : "Connecting to MiniCPM-o";
        string telemetry = live.LiveTelemetrySummary;
        if (telemetry.Length > 0) status += " · " + telemetry;
        if (playback && voice.Listening)
        {
            status += " · computer audio " + playbackLevel + "%";
            string context = voice.PlaybackText;
            if (context.Length > 0) status += " · \"" + Clip(context, 42) + "\"";
        }

        string feedbackNow = feedback ?? "";
        long answerAt = live.Answer.Length > 0 ? live.AnswerAt : 0;
        long duplexAt = reply.Length > 0 ? duplexReplyAt : 0;
        long noteAt = feedbackNow.Length > 0 ? Interlocked.Read(ref feedbackAt) : 0;
        string text;
        if (answerAt >= duplexAt && answerAt >= noteAt && answerAt > 0) text = live.Answer;
        else if (duplexAt >= noteAt && duplexAt > 0) text = reply;
        else text = feedbackNow;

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
                else if (autoStart) { pausedBySystem = true; Stop("", armStandby: false); }
                else if (Busy || voice.Speaking) Stop("", armStandby: false);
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
            PostUi(() =>
            {
                if (voice.Listening) { pausedBySystem = true; Stop("Paused (sleep)", armStandby: false); }
                else if (autoStart) { pausedBySystem = true; Stop("", armStandby: false); }
                else if (Busy || voice.Speaking) Stop("", armStandby: false);
            });
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            PostUi(() => { if (pausedBySystem && !disposed && !voice.Listening && !stopping) { pausedBySystem = false; StartListening(); } });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { menu?.Dispose(); } catch { }
        menu = null;
        menuCallbacks = null;
        try
        {
            Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
        catch { }
        Interlocked.Increment(ref inputEpoch);
        lifetime.Cancel();
        ui.Dispose();
        interrupt.Dispose();
        LocalWatcher.StateChanged -= OnLocalWatcherStateChanged;
        live.StateChanged -= OnLiveStateChanged;
        Launcher.StreamerModeChanged -= OnStreamerModeChanged;
        StopStreamer(background: false);
        SpeculativeCache.StopForegroundWatcher();
        Actions.StopForegroundTracker();
        StandbyWake.Stop();
        var oldDuplex = duplex;
        duplex = null;
        duplexEpoch++;
        oldDuplex?.Dispose();
        // Stop audio capture before disposing live/brain so late callbacks never hit disposed targets.
        voice.AudioLevel -= overlay.SetLevel;
        voice.Dispose();
        live.Dispose();
        brain.StopAll();
        DexterClient.Shutdown();
        ClaudeClient.Shutdown();
        AgyClient.Shutdown();
        CodexClient.Shutdown();
        SwoopletClient.Shutdown();
        EchoVisionClient.Shutdown();
        WhisperServer.Shutdown();
        DxgiCapture.Shutdown();
        try { CdpBrowserClient.Shared.Dispose(); } catch { }
        FeatherCursor.Dispose();
        AnnotationBoard.I?.Dispose();
        overlay.Dispose();
        Launcher.Dispose();
        lifetime.Dispose();
    }
}
