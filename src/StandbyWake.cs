using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Lightning;

/// <summary>
/// Lightweight standby listener active only while Feather is Paused (not Locked/Sleeping/Quit).
/// Zero GPU, zero Whisper, zero cloud calls: runs CPU-only Parakeet wake phrases ("continue", "resume", etc.).
/// </summary>
internal static class StandbyWake
{
    const int FrameSamples = 320; // 20 ms @ 16 kHz
    const int PreRollSamples = FrameSamples * 15; // 300 ms pre-roll preserves initial consonants
    const float OnsetRms = 0.011f;
    const int MinVoicedFrames = 8; // >=160 ms voiced speech before waking CPU Parakeet
    static readonly Regex NonAlphaRx = new(@"[^a-z\s]+", RegexOptions.Compiled);
    static readonly Regex LeadFillerRx = new(@"^(?:(?:ok|okay|please|hey|yo|uh|um|yeah|yes|alright)\s+)+", RegexOptions.Compiled);
    static readonly Regex FeatherPrefixRx = new(@"^(?:(?:hey|hi|yo|ok|okay)\s+)?feather\b", RegexOptions.Compiled);
    static readonly object Gate = new();
    static WasapiCapture capture;
    static CancellationTokenSource cts;
    static Task pumpTask;
    static volatile bool active;
    static bool wanted;
    static int decodingFlag;
    static int retryDelayMs = 750;
    static long sessionId;

    internal static bool IsEnabled => Environment.GetEnvironmentVariable("FEATHER_STANDBY_WAKE") != "0";

    internal static bool IsWakePhrase(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        // Generic resume words ("go on", "proceed", "keep going", ...) are common in background
        // video/music, so only accept them while a paused task actually exists. "continue" and
        // "resume" stay unconditional standby wake words; explicit Feather phrases always wake.
        if (PausePolicy.HasPausedTask && PausePolicy.IsResumePhrase(text, requirePausedTask: true)) return true;
        string s = NonAlphaRx.Replace(text.Trim().ToLowerInvariant(), " ").Trim();
        s = LeadFillerRx.Replace(s, "").Trim();
        if (s is "continue" or "continue please" or "continue now" or "resume" or "resume please" or "resume now") return true;
        if (FeatherPrefixRx.IsMatch(s)) return true;
        return s is "wake up" or "unpause" or "start listening" or "resume listening" or
            "feather wake up" or "feather continue" or "feather resume" or "hey feather" or "listen";
    }

    internal static void Start(Action<string> onWake)
    {
        if (!IsEnabled || onWake == null) return;
        lock (Gate)
        {
            wanted = true;
            retryDelayMs = 750;
            StartSessionLocked(onWake, expectedSession: 0);
        }
    }

    // Gate must be held. Replaces any existing capture/pump without blocking on the old pump;
    // the old pump observes its canceled token and exits on its own tick.
    static void StartSessionLocked(Action<string> onWake, long expectedSession)
    {
        if (!wanted) return;
        if (expectedSession != 0 && (!active || sessionId != expectedSession)) return;
        StopLocked();
        active = true;
        long localSession = Interlocked.Increment(ref sessionId);
        var localCts = new CancellationTokenSource();
        var localToken = localCts.Token;
        cts = localCts;
        try
        {
            var cap = new WasapiCapture();
            // Publish immediately so any setup failure below is cleaned up by StopLocked.
            capture = cap;
            var source = new BufferedWaveProvider(cap.WaveFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(600),
                DiscardOnBufferOverflow = true
            };
            var pcm = SoundFeed.ConvertToMono(source);
            cap.DataAvailable += (_, e) =>
            {
                if (localToken.IsCancellationRequested || e.Buffer == null || e.BytesRecorded <= 0 || e.BytesRecorded > e.Buffer.Length) return;
                try { source.AddSamples(e.Buffer, 0, e.BytesRecorded); } catch { }
            };
            cap.RecordingStopped += (_, e) =>
            {
                if (localToken.IsCancellationRequested) return;
                if (!string.IsNullOrWhiteSpace(e.Exception?.Message))
                    Program.Log("standby wake capture stopped: " + e.Exception.Message);
                // Device loss must not leave standby deaf forever: re-arm the same session after a short backoff.
                ScheduleRecapture(onWake, localSession, localToken, Volatile.Read(ref retryDelayMs));
            };
            cap.StartRecording();
            pumpTask = Task.Run(() => RunPumpAsync(source, pcm, onWake, localSession, localToken));
            retryDelayMs = 750;
            Program.Log("standby wake armed ('continue')");
        }
        catch (Exception ex)
        {
            Program.Log("standby wake start failed: " + ex.Message);
            StopLocked();
            if (wanted)
            {
                int delay = retryDelayMs;
                retryDelayMs = Math.Min(retryDelayMs * 2, 5000);
                ScheduleRecapture(onWake, 0, CancellationToken.None, delay);
            }
        }
    }

    static void ScheduleRecapture(Action<string> onWake, long expectedSession, CancellationToken token, int delayMs)
    {
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(Math.Max(100, delayMs), token).ConfigureAwait(false); } catch { return; }
            lock (Gate)
            {
                if (!wanted) return;
                if (expectedSession != 0 && (!active || sessionId != expectedSession)) return;
                if (expectedSession == 0 && active) return;
                StartSessionLocked(onWake, expectedSession: 0);
            }
        });
    }

    internal static void Stop()
    {
        CancellationTokenSource oldCts;
        WasapiCapture oldCap;
        Task oldPump;
        lock (Gate)
        {
            wanted = false;
            (oldCts, oldCap, oldPump) = TakeHandlesLocked();
        }
        ReleaseHandles(oldCts, oldCap, oldPump);
    }

    static (CancellationTokenSource, WasapiCapture, Task) TakeHandlesLocked()
    {
        active = false;
        Interlocked.Increment(ref sessionId);
        var oldCts = cts; cts = null;
        var oldCap = capture; capture = null;
        var oldPump = pumpTask; pumpTask = null;
        return (oldCts, oldCap, oldPump);
    }

    static void ReleaseHandles(CancellationTokenSource oldCts, WasapiCapture oldCap, Task oldPump)
    {
        try { oldCts?.Cancel(); } catch { }
        if (oldCap != null)
        {
            try { oldCap.StopRecording(); } catch { }
            try { oldCap.Dispose(); } catch { }
        }
        bool pumpDone = true;
        if (oldPump != null)
        {
            try { pumpDone = oldPump.Wait(350); }
            catch { pumpDone = true; }
        }
        if (oldCts != null)
        {
            if (pumpDone) { try { oldCts.Dispose(); } catch { } }
            else _ = oldPump.ContinueWith(_ => { try { oldCts.Dispose(); } catch { } },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    static void StopLocked()
    {
        var (oldCts, oldCap, oldPump) = TakeHandlesLocked();
        try { oldCts?.Cancel(); } catch { }
        if (oldCap != null)
        {
            try { oldCap.StopRecording(); } catch { }
            try { oldCap.Dispose(); } catch { }
        }
        if (oldCts != null)
        {
            if (oldPump == null) { try { oldCts.Dispose(); } catch { } }
            else _ = oldPump.ContinueWith(_ => { try { oldCts.Dispose(); } catch { } },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    static void TriggerWake(Action<string> onWake, string reason, long expectedSession)
    {
        CancellationTokenSource oldCts;
        WasapiCapture oldCap;
        Task oldPump;
        lock (Gate)
        {
            if (!active || sessionId != expectedSession) return;
            wanted = false;
            (oldCts, oldCap, oldPump) = TakeHandlesLocked();
        }
        ReleaseHandles(oldCts, oldCap, oldPump);
        try { onWake(reason); } catch { }
    }

    static async Task RunPumpAsync(BufferedWaveProvider source, IWaveProvider pcm, Action<string> onWake, long expectedSession, CancellationToken ct)
    {
        const int frameBytes = FrameSamples * 2;
        const int maxSpeechSamples = SherpaAsr.SampleRate * 32 / 10;
        int sourceFrameBytes = Math.Max(source.WaveFormat.BlockAlign,
            (int)Math.Ceiling(source.WaveFormat.AverageBytesPerSecond * 0.02));
        var byteBuf = new byte[frameBytes];
        int carry = 0;
        var floatBuf = new float[FrameSamples];
        var preRoll = new float[PreRollSamples];
        int preRollPos = 0, preRollCount = 0;
        var speechBuf = new List<float>(SherpaAsr.SampleRate * 2);
        bool inSpeech = false;
        int silenceFrames = 0;
        int voicedFrames = 0;
        // Adaptive ambient floor: quiet mics wake at ~0.006 RMS instead of missing quiet wake words,
        // while noisy rooms raise the onset so fan/keyboard noise stops triggering Parakeet decodes.
        float noiseFloor = 0.0025f;

        int tickMs = VoicePowerPolicy.Current.WakeIntervalMs(20);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(tickMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                while (source.BufferedBytes >= sourceFrameBytes && !ct.IsCancellationRequested)
                {
                    int need = frameBytes - carry;
                    int read = 0;
                    try { read = pcm.Read(byteBuf, carry, need); } catch { read = 0; }
                    if (read > need) read = need;
                    if (read <= 0) break;
                    carry += read;
                    if (carry < frameBytes) continue;
                    carry = 0;
                    double sumSq = 0;
                    for (int i = 0; i < FrameSamples; i++)
                    {
                        float s = (short)(byteBuf[i * 2] | (byteBuf[i * 2 + 1] << 8)) / 32768f;
                        floatBuf[i] = s;
                        sumSq += s * s;
                    }

                    float rms = (float)Math.Sqrt(sumSq / FrameSamples);
                    float onset = Math.Clamp(Math.Max(0.006f, noiseFloor * 3.2f), 0.006f, 0.030f);
                    float exit = Math.Clamp(Math.Max(0.0035f, noiseFloor * 1.8f), 0.0035f, 0.020f);
                    if (rms >= onset)
                    {
                        if (!inSpeech)
                        {
                            inSpeech = true;
                            silenceFrames = 0;
                            voicedFrames = 0;
                            speechBuf.Clear();
                            if (preRollCount > 0)
                            {
                                int start = (preRollPos - preRollCount + PreRollSamples) % PreRollSamples;
                                int firstLen = Math.Min(preRollCount, PreRollSamples - start);
                                for (int i = 0; i < firstLen; i++) speechBuf.Add(preRoll[start + i]);
                                for (int i = 0; i < preRollCount - firstLen; i++) speechBuf.Add(preRoll[i]);
                                preRollCount = 0;
                                preRollPos = 0;
                            }
                        }
                        else silenceFrames = 0;
                        voicedFrames++;
                        if (speechBuf.Count < maxSpeechSamples)
                            speechBuf.AddRange(floatBuf);
                    }
                    else if (inSpeech)
                    {
                        if (speechBuf.Count < maxSpeechSamples)
                            speechBuf.AddRange(floatBuf);
                        if (rms < exit) silenceFrames++;
                        else silenceFrames = 0;
                        if (silenceFrames >= 19) // ~380 ms end silence
                        {
                            inSpeech = false;
                            bool plausibleSpeech = false;
                            int clipCount = speechBuf.Count;
                            if (clipCount >= SherpaAsr.SampleRate / 4 && clipCount <= maxSpeechSamples)
                            {
                                double clipSum = 0;
                                float clipPeak = 0F;
                                for (int i = 0; i < clipCount; i++)
                                {
                                    float v = speechBuf[i];
                                    clipSum += v * (double)v;
                                    float a = Math.Abs(v);
                                    if (a > clipPeak) clipPeak = a;
                                }
                                float clipAvg = (float)Math.Sqrt(clipSum / clipCount);
                                float clipCrest = clipPeak / Math.Max(clipAvg, 1e-5f);
                                plausibleSpeech = clipPeak >= Math.Max(0.014f, noiseFloor * 5f) &&
                                                  (clipCrest >= 2.1f || clipAvg >= 0.012f);
                                // Only stationary low-crest ambience may raise the floor. A quiet far-field
                                // voice that missed the peak gate must not desensitise the next wake word.
                                if (!plausibleSpeech && clipCrest < 2.1f && clipAvg < 0.020f)
                                    noiseFloor = Math.Clamp(Math.Max(noiseFloor, clipAvg * 1.05f), 0.0004f, 0.012f);
                            }
                            if (Volatile.Read(ref decodingFlag) == 0 && voicedFrames >= MinVoicedFrames && plausibleSpeech &&
                                Interlocked.CompareExchange(ref decodingFlag, 1, 0) == 0)
                            {
                                var clip = speechBuf.ToArray();
                                _ = Task.Run(() =>
                                {
                                    try
                                    {
                                        if (expectedSession != Interlocked.Read(ref sessionId)) return;
                                        if (SpeakerGate.IsEnrolled && !SpeakerGate.ShouldAccept(clip)) return;
                                        string txt = SherpaAsr.DecodeStandbyText(clip);
                                        if (expectedSession != Interlocked.Read(ref sessionId)) return;
                                        if (active && !string.IsNullOrWhiteSpace(txt) && IsWakePhrase(txt))
                                            TriggerWake(onWake, "voice: " + txt, expectedSession);
                                    }
                                    catch { }
                                    finally { Volatile.Write(ref decodingFlag, 0); }
                                });
                            }
                            speechBuf.Clear();
                            silenceFrames = 0;
                            voicedFrames = 0;
                        }
                    }
                    else
                    {
                        if (rms < 0.020f)
                            noiseFloor = Math.Clamp(noiseFloor * 0.98f + rms * 0.02f, 0.0004f, 0.012f);
                        for (int i = 0; i < FrameSamples; i++)
                        {
                            preRoll[preRollPos] = floatBuf[i];
                            preRollPos = (preRollPos + 1) % PreRollSamples;
                            if (preRollCount < PreRollSamples) preRollCount++;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Program.Log("standby wake pump error: " + ex.Message); }
    }
}
