using System.Speech.Synthesis;

namespace Lightning;

/// <summary>Only the microphone can issue commands. Playback is a separate, short-lived context.</summary>
public sealed class Voice : IDisposable
{
    SoundFeed mic, playback;
    readonly SpeechSynthesizer tts = new();
    readonly SynchronizationContext ui = SynchronizationContext.Current ?? new SynchronizationContext();
    readonly object speechGate = new();
    readonly HashSet<Prompt> activePrompts = new();
    long quietUntil, heardAt;
    string previous = "", partial = "";
    bool disposed;
    public bool Listening { get; private set; }
    public bool Speaking { get { lock (speechGate) return activePrompts.Count > 0; } }
    bool Muted => Speaking || Environment.TickCount64 < Interlocked.Read(ref quietUntil);
    public string Status = "Mic off";
    public string PlaybackText => Environment.TickCount64 - heardAt > 20000 ? "" : (previous + " " + partial).Trim();
    public event Action<string, float, bool> Heard;   // text, confidence, isFinal
    public event Action<string> Error;
    public event Action<int> AudioLevel;
    internal event Action<byte[]> MicrophoneSamples, PlaybackSamples;
    internal event Action<string> PlaybackChanged;
    internal event Action<int> PlaybackLevel;

    public Voice()
    {
        tts.SpeakCompleted += (_, e) =>
        {
            lock (speechGate) activePrompts.Remove(e.Prompt);
            Interlocked.Exchange(ref quietUntil, Environment.TickCount64 + 300);
        };
        try
        {
            tts.SetOutputToDefaultAudioDevice();
            tts.Rate = 0;
            tts.Volume = 100;
        }
        catch { }
    }

    public void Start(bool computerAudio = false)
    {
        if (Listening) return;
        try
        {
            mic = new SoundFeed();
            Attach(mic, false);
            mic.Start(false, () => false);
            if (computerAudio)
            {
                playback = new SoundFeed(loopback: true);
                Attach(playback, true);
                playback.Start(true, () => Muted);
            }
            Listening = true;
            Status = computerAudio ? "Mic + computer audio" : "Mic on";
        }
        catch (Exception ex)
        {
            Pause();
            Status = "Audio unavailable: " + ex.Message.Split('\n')[0];
            Error?.Invoke(Status);
        }
    }

    void Attach(SoundFeed feed, bool output)
    {
        bool Active() => !disposed && feed == (output ? playback : mic);
        feed.Failed += message => ui.Post(_ => { if (Active()) Error?.Invoke(message); }, null);
        feed.Samples += bytes =>
        {
            if (!Active()) return;
            if (output) PlaybackSamples?.Invoke(bytes);
            else MicrophoneSamples?.Invoke(bytes);
        };
        if (output) feed.Level += value => { if (Active()) PlaybackLevel?.Invoke(value); };
        else feed.Level += value => { if (Active()) AudioLevel?.Invoke(value); };
        feed.Recognized += (text, confidence, final) => ui.Post(_ =>
        {
            if (!Active()) return;
            if (output)
            {
                if (!Muted) ObservePlayback(text, final);
                return;
            }
            if (!string.IsNullOrWhiteSpace(text))
                Program.Log("voice " + (final ? "final" : "partial") + ": " + text);
            // While speaking, only a short complete barge-in phrase is accepted. Partial or
            // sentence-like self-transcription of Feather's own TTS is discarded.
            if (Muted && !System.Text.RegularExpressions.Regex.IsMatch(text.Trim(),
                @"^(?:(?:hey |ok )?(?:feather|jarvis) )?(?:stop|cancel|wait|hold on|no|actually)(?: (?:that|it|stop|wait|now))?[.!]?$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                if (final) Heard?.Invoke("", 0, true);
                return;
            }
            Heard?.Invoke(text, confidence, final);
        }, null);
    }

    internal void ObservePlayback(string text, bool final)
    {
        if (Environment.TickCount64 - heardAt > 20000) previous = "";
        heardAt = Environment.TickCount64;
        partial = text;
        if (final)
        {
            previous = (previous + " " + text).Trim();
            if (previous.Length > 600) previous = previous[^600..];
            partial = "";
        }
        PlaybackChanged?.Invoke(PlaybackText);
    }

    /// <summary>Off by default: Feather answers with on-screen text unless the user enables speech.</summary>
    public bool AutoSpeak { get; set; }

    public void Speak(string text, bool fast = false, bool append = false)
    {
        if (!AutoSpeak) return;
        SpeakCore(text, fast, append);
    }

    /// <summary>Explicit "say ..." command, which always speaks regardless of the AutoSpeak setting.</summary>
    public void SpeakNow(string text, bool fast = false, bool append = false)
    {
        SpeakCore(text, fast, append);
    }

    void SpeakCore(string text, bool fast, bool append)
    {
        if (disposed || string.IsNullOrWhiteSpace(text)) return;
        lock (speechGate)
        {
            if (disposed) return;
            try
            {
                tts.Rate = fast ? 4 : 0;
                if (!append)
                {
                    tts.SpeakAsyncCancelAll();
                    activePrompts.Clear();
                }
                var prompt = new Prompt(text, SynthesisTextFormat.Text);
                activePrompts.Add(prompt);
                try { tts.SpeakAsync(prompt); }
                catch
                {
                    activePrompts.Remove(prompt);
                    throw;
                }
            }
            catch (Exception ex)
            {
                ui.Post(_ => { if (!disposed) Error?.Invoke("Speech output: " + ex.Message); }, null);
            }
        }
    }

    public void StopSpeaking()
    {
        lock (speechGate)
        {
            try { tts.SpeakAsyncCancelAll(); } catch { }
            activePrompts.Clear();
            Interlocked.Exchange(ref quietUntil, Environment.TickCount64 + 300);
        }
    }

    public void Pause()
    {
        Listening = false;
        Status = "Mic off";
        var oldMic = mic;
        var oldPlayback = playback;
        mic = playback = null;
        previous = partial = "";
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
        AudioLevel?.Invoke(0);
        PlaybackLevel?.Invoke(0);
        PlaybackChanged?.Invoke("");
        Heard?.Invoke("", 0, true);
    }

    public void Dispose()
    {
        disposed = true;
        Pause();
        tts.Dispose();
    }
}
