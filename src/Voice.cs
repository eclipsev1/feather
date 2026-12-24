using System.Speech.Synthesis;

namespace Lightning;

/// <summary>Only the microphone can issue commands. Playback is a separate, short-lived context.</summary>
public sealed class Voice : IDisposable
{
    static readonly System.Text.RegularExpressions.Regex BargeInRx = new(
        @"^(?:(?:hey |ok )?(?:feather|jarvis) )?(?:stop(?: (?:that|it|stop|wait|now|playing|listening))?|cancel(?: (?:that|it))?|wait(?: (?:a (?:second|minute)|up))?|hold on|no|actually|never ?mind|shut up|be quiet|quiet|enough|pause)(?: please)?[.!]?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    volatile SoundFeed mic, playback;
    readonly SpeechSynthesizer tts = null; // TTS output permanently removed; silent visual cards only.
    readonly bool hasUiContext = SynchronizationContext.Current != null;
    readonly SynchronizationContext ui = SynchronizationContext.Current ?? new SynchronizationContext();
    readonly object dispatchGate = new();
    readonly object drainGate = new();
    readonly object speechGate = new();
    readonly object lifecycleGate = new();
    readonly object playbackGate = new();
    readonly Queue<Action> dispatchQueue = new();
    readonly AutoResetEvent dispatchSignal = new(false);
    volatile bool dispatchScheduled;
    int dispatchPumpStarted;
    int disposeFlag;
    long lastPartialLogTick;
    readonly HashSet<Prompt> activePrompts = new();
    long quietUntil, heardAt;
    volatile string previous = "", partial = "";
    volatile string playbackSnapshot = "";
    volatile string lastMicPartial = "";
    volatile bool disposed;
    volatile bool listening;
    public bool Listening { get => listening; private set => listening = value; }
    public bool Speaking { get { lock (speechGate) return activePrompts.Count > 0; } }
    bool Muted => Speaking || Environment.TickCount64 < Interlocked.Read(ref quietUntil);
    public string Status = "Mic off";
    public string PlaybackText
    {
        get
        {
            long at = Interlocked.Read(ref heardAt);
            if (at == 0 || Environment.TickCount64 - at > 20000) return "";
            return playbackSnapshot;
        }
    }
    public event Action<string, float, bool> Heard;   // text, confidence, isFinal
    public event Action<string> Error;
    public event Action<int> AudioLevel;
    internal event Action<byte[]> MicrophoneSamples, PlaybackSamples;
    internal event Action<string> PlaybackChanged;
    internal event Action<int> PlaybackLevel;

    public Voice() { }

    public void Start(bool computerAudio = false)
    {
        lock (lifecycleGate)
        {
            if (Listening || disposed) return;
            try
            {
                mic = new SoundFeed();
                Attach(mic, false);
                mic.Start(false, () => false);
                if (computerAudio)
                {
                    EchoMonitor.StopStandalone();
                    playback = new SoundFeed(loopback: true);
                    Attach(playback, true);
                    playback.Start(true, () => Muted);
                }
                else
                {
                    EchoMonitor.StartStandalone();
                }
                ClearPlaybackText();
                lastMicPartial = "";
                Listening = true;
                Status = computerAudio ? "Mic + computer audio" : "Mic on";
            }
            catch (Exception ex)
            {
                Pause();
                Status = "Audio unavailable: " + ex.Message.Split('\n')[0];
                SafeInvoke(Error, Status);
            }
        }
    }

    static void SafeInvoke<T>(Action<T> handler, T value)
    {
        if (handler == null) return;
        foreach (Action<T> h in handler.GetInvocationList())
        {
            try { h(value); } catch { }
        }
    }

    static void SafeInvoke<T1, T2, T3>(Action<T1, T2, T3> handler, T1 a, T2 b, T3 c)
    {
        if (handler == null) return;
        foreach (Action<T1, T2, T3> h in handler.GetInvocationList())
        {
            try { h(a, b, c); } catch { }
        }
    }

    void DispatchOrdered(Action action)
    {
        if (action == null) return;
        lock (dispatchGate)
        {
            dispatchQueue.Enqueue(action);
            if (dispatchScheduled) return;
            dispatchScheduled = true;
        }
        if (hasUiContext)
        {
            try
            {
                ui.Post(_ => DrainDispatchQueue(), null);
                ArmDispatchWatchdog();
            }
            catch
            {
                // A dead/disposed UI context must never drop a final transcript; fall back to the ordered pump.
                if (EnsureDispatchPump())
                {
                    try { dispatchSignal.Set(); } catch { }
                }
                else DrainDispatchQueue();
            }
            return;
        }
        // Without a real UI SynchronizationContext, Posting to bare SynchronizationContext fans out
        // onto ThreadPool workers and can deliver final before partial. Drain on a dedicated ordered
        // pump instead of inline so a slow handler can never block the ASR worker thread.
        if (EnsureDispatchPump())
        {
            try { dispatchSignal.Set(); } catch { }
        }
        else DrainDispatchQueue();
    }

    bool EnsureDispatchPump()
    {
        if (Volatile.Read(ref dispatchPumpStarted) != 0) return true;
        if (Interlocked.CompareExchange(ref dispatchPumpStarted, 1, 0) != 0) return true;
        try
        {
            new Thread(DispatchPump) { IsBackground = true, Name = "VoiceDispatch" }.Start();
            return true;
        }
        catch
        {
            // Thread creation failed: clear the flag so the next message can retry.
            Volatile.Write(ref dispatchPumpStarted, 0);
            return false;
        }
    }

    void DispatchPump()
    {
        while (true)
        {
            try { dispatchSignal.WaitOne(); } catch { return; }
            if (disposed) return;
            DrainDispatchQueue();
        }
    }

    void ArmDispatchWatchdog()
    {
        // If the UI SynchronizationContext is blocked (modal menu, hidden message loop) the posted
        // drain never runs and dispatchScheduled stays true forever, stalling every later partial/final.
        // A delayed ordered-pump fallback drains the same queue under drainGate so ordering is preserved.
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(250).ConfigureAwait(false); } catch { return; }
            if (disposed || !dispatchScheduled) return;
            if (EnsureDispatchPump())
            {
                try { dispatchSignal.Set(); } catch (ObjectDisposedException) { }
            }
            else DrainDispatchQueue();
        });
    }

    void DrainDispatchQueue()
    {
        lock (drainGate)
        {
            while (true)
            {
                Action next;
                lock (dispatchGate)
                {
                    if (dispatchQueue.Count == 0)
                    {
                        dispatchScheduled = false;
                        return;
                    }
                    next = dispatchQueue.Dequeue();
                }
                try { next(); } catch { }
            }
        }
    }

    void Attach(SoundFeed feed, bool output)
    {
        bool Active() => !disposed && feed == (output ? playback : mic);
        feed.Failed += message => DispatchOrdered(() =>
        {
            if (!Active()) return;
            Program.Log("Voice " + (output ? "playback" : "mic") + " feed failed: " + message);
            SafeInvoke(Error, message);
        });
        feed.Samples += bytes =>
        {
            if (!Active()) return;
            if (output) SafeInvoke(PlaybackSamples, bytes);
            else SafeInvoke(MicrophoneSamples, bytes);
        };
        if (output) feed.Level += value => { if (Active()) SafeInvoke(PlaybackLevel, value); };
        else feed.Level += value => { if (Active()) SafeInvoke(AudioLevel, value); };
        feed.Recognized += (text, confidence, final) =>
        {
            // Instant barge-in: stop playback on the ASR callback thread before the ordered UI
            // dispatch queue (which can be blocked or delayed by its watchdog).
            if (!output && Muted && Active() && BargeInRx.IsMatch((text ?? "").Trim()))
                StopSpeaking();
            DispatchOrdered(() =>
            {
                if (!Active()) return;
                string safeText = text ?? "";
                if (output)
                {
                    if (!Muted) ObservePlayback(safeText, final);
                    return;
                }
                if (!string.IsNullOrWhiteSpace(safeText))
                {
                    bool logLine = final;
                    if (!logLine)
                    {
                        long nowTick = Environment.TickCount64;
                        if (nowTick - Interlocked.Read(ref lastPartialLogTick) >= 250)
                        {
                            Interlocked.Exchange(ref lastPartialLogTick, nowTick);
                            logLine = true;
                        }
                    }
                    if (logLine) Program.Log("voice " + (final ? "final" : "partial") + ": " + safeText);
                }
                // While speaking, only a short complete barge-in phrase is accepted. Partial or
                // sentence-like self-transcription of Feather's own TTS is discarded.
                if (Muted)
                {
                    bool bargeIn = BargeInRx.IsMatch(safeText.Trim());
                    if (!bargeIn)
                    {
                        if (final) { lastMicPartial = ""; SafeInvoke(Heard, "", 0f, true); }
                        return;
                    }
                    // Instant local barge-in: stop TTS on the very first matching partial.
                    if (Speaking) StopSpeaking();
                }
                if (!output)
                {
                    if (final) lastMicPartial = "";
                    else
                    {
                        if (string.IsNullOrWhiteSpace(safeText)) return;
                        if (string.Equals(safeText, lastMicPartial, StringComparison.Ordinal)) return;
                        lastMicPartial = safeText;
                    }
                }
                SafeInvoke(Heard, safeText, confidence, final);
            });
        };
    }

    void ClearPlaybackText()
    {
        lock (playbackGate)
        {
            previous = "";
            partial = "";
            playbackSnapshot = "";
            Interlocked.Exchange(ref heardAt, 0);
        }
    }

    internal void ObservePlayback(string text, bool final)
    {
        string snapshot;
        lock (playbackGate)
        {
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref heardAt) > 20000) previous = "";
            Interlocked.Exchange(ref heardAt, now);
            if (final)
            {
                string next = (previous + " " + text).Trim();
                previous = next.Length > 600 ? next[^600..] : next;
                partial = "";
            }
            else
            {
                partial = text;
            }
            playbackSnapshot = (previous + " " + partial).Trim();
            snapshot = playbackSnapshot;
        }
        SafeInvoke(PlaybackChanged, snapshot);
    }

    /// <summary>TTS output is permanently disabled; Feather replies with on-screen text only.</summary>
    public bool AutoSpeak { get => false; set { } }

    public void Speak(string text, bool fast = false, bool append = false) { }

    /// <summary>TTS output is permanently disabled; Feather never speaks aloud.</summary>
    public void SpeakNow(string text, bool fast = false, bool append = false) { }

    public void StopSpeaking()
    {
        lock (speechGate)
        {
            activePrompts.Clear();
            Interlocked.Exchange(ref quietUntil, 0);
        }
    }

    public void Pause()
    {
        lock (lifecycleGate)
        {
            Listening = false;
            Status = "Mic off";
            var oldMic = mic;
            var oldPlayback = playback;
            mic = playback = null;
            EchoMonitor.StopStandalone();
            ClearPlaybackText();
            lastMicPartial = "";
            StopSpeaking();
            var disposals = new List<Task>();
            if (oldMic != null) disposals.Add(Task.Run(oldMic.Dispose));
            if (oldPlayback != null) disposals.Add(Task.Run(oldPlayback.Dispose));
            if (disposals.Count > 0)
            {
                try
                {
                    if (!Task.WaitAll(disposals.ToArray(), 1600))
                        Program.Log("Voice audio dispose exceeded 1600 ms; shutdown continues");
                }
                catch (Exception ex) { Program.Log("Voice audio dispose: " + ex.GetBaseException().Message); }
            }
            SafeInvoke(AudioLevel, 0);
            SafeInvoke(PlaybackLevel, 0);
            SafeInvoke(PlaybackChanged, "");
            SafeInvoke(Heard, "", 0f, true);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposeFlag, 1) != 0) return;
        // Deliver anything already accepted (especially a final transcript) before tearing the feeds down.
        try { DrainDispatchQueue(); } catch { }
        disposed = true;
        Pause();
        try { dispatchSignal.Set(); } catch { }
        tts?.Dispose();
    }
}
