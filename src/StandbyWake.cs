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
    static readonly object Gate = new();
    static WasapiCapture capture;
    static CancellationTokenSource cts;
    static Task pumpTask;
    static volatile bool active;
    static volatile bool decoding;

    internal static bool IsEnabled => Environment.GetEnvironmentVariable("FEATHER_STANDBY_WAKE") != "0";

    internal static bool IsWakePhrase(string text)
    {
        if (PausePolicy.IsResumePhrase(text)) return true;
        string s = Regex.Replace((text ?? "").Trim().ToLowerInvariant(), @"[^a-z\s]+", " ").Trim();
        s = Regex.Replace(s, @"^(?:(?:ok|okay|please|hey|yo|uh|um|yeah|yes|alright)\s+)+", "").Trim();
        if (Regex.IsMatch(s, @"^(?:(?:hey|hi|yo|ok|okay)\s+)?feather\b")) return true;
        return s is "wake up" or "unpause" or "start listening" or "resume listening" or
            "feather wake up" or "feather continue" or "feather resume" or "hey feather" or "listen";
    }

    internal static void Start(Action<string> onWake)
    {
        if (!IsEnabled || onWake == null) return;
        Stop();
        lock (Gate)
        {
            if (active) return;
            active = true;
            var localCts = new CancellationTokenSource();
            cts = localCts;
            try
            {
                var cap = new WasapiCapture();
                var source = new BufferedWaveProvider(cap.WaveFormat)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(600),
                    DiscardOnBufferOverflow = true
                };
                var pcm = SoundFeed.ConvertToMono(source);
                cap.DataAvailable += (_, e) =>
                {
                    if (active && e.BytesRecorded > 0)
                        source.AddSamples(e.Buffer, 0, e.BytesRecorded);
                };
                cap.RecordingStopped += (_, _) => { };
                capture = cap;
                pumpTask = Task.Run(() => RunPumpAsync(source, pcm, onWake, localCts.Token));
                cap.StartRecording();
                Program.Log("standby wake armed ('continue')");
            }
            catch (Exception ex)
            {
                Program.Log("standby wake start failed: " + ex.Message);
                StopLocked();
            }
        }
    }

    internal static void Stop()
    {
        lock (Gate) StopLocked();
    }

    static void StopLocked()
    {
        active = false;
        var oldCts = cts; cts = null;
        var oldCap = capture; capture = null;
        var oldPump = pumpTask; pumpTask = null;
        try { oldCts?.Cancel(); } catch { }
        if (oldCap != null)
        {
            try { oldCap.StopRecording(); } catch { }
            try { oldCap.Dispose(); } catch { }
        }
        try { oldPump?.Wait(250); } catch { }
        try { oldCts?.Dispose(); } catch { }
    }

    static void TriggerWake(Action<string> onWake, string reason)
    {
        lock (Gate)
        {
            if (!active) return;
            StopLocked();
        }
        try { onWake(reason); } catch { }
    }

    static async Task RunPumpAsync(BufferedWaveProvider source, IWaveProvider pcm, Action<string> onWake, CancellationToken ct)
    {
        const int frameBytes = FrameSamples * 2;
        int sourceFrameBytes = Math.Max(source.WaveFormat.BlockAlign,
            (int)Math.Ceiling(source.WaveFormat.AverageBytesPerSecond * 0.02));
        var byteBuf = new byte[frameBytes];
        var floatBuf = new float[FrameSamples];
        var speechBuf = new List<float>(SherpaAsr.SampleRate * 2);
        bool inSpeech = false;
        int silenceFrames = 0;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                while (source.BufferedBytes >= sourceFrameBytes && !ct.IsCancellationRequested)
                {
                    int read = pcm.Read(byteBuf, 0, frameBytes);
                    if (read < frameBytes) break;
                    double sumSq = 0;
                    for (int i = 0; i < FrameSamples; i++)
                    {
                        float s = (short)(byteBuf[i * 2] | (byteBuf[i * 2 + 1] << 8)) / 32768f;
                        floatBuf[i] = s;
                        sumSq += s * s;
                    }

                    float rms = (float)Math.Sqrt(sumSq / FrameSamples);
                    if (rms >= 0.015f)
                    {
                        if (!inSpeech) { inSpeech = true; silenceFrames = 0; speechBuf.Clear(); }
                        else silenceFrames = 0;
                        if (speechBuf.Count < SherpaAsr.SampleRate * 22 / 10)
                            speechBuf.AddRange(floatBuf);
                    }
                    else if (inSpeech)
                    {
                        speechBuf.AddRange(floatBuf);
                        silenceFrames++;
                        if (silenceFrames >= 19) // ~380 ms end silence
                        {
                            inSpeech = false;
                            if (!decoding && speechBuf.Count >= SherpaAsr.SampleRate / 4 && speechBuf.Count <= SherpaAsr.SampleRate * 25 / 10)
                            {
                                var clip = speechBuf.ToArray();
                                decoding = true;
                                _ = Task.Run(() =>
                                {
                                    try
                                    {
                                        string txt = SherpaAsr.DecodeStandbyText(clip);
                                        if (active && !string.IsNullOrWhiteSpace(txt) && IsWakePhrase(txt))
                                            TriggerWake(onWake, "voice: " + txt);
                                    }
                                    catch { }
                                    finally { decoding = false; }
                                });
                            }
                            speechBuf.Clear();
                            silenceFrames = 0;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Program.Log("standby wake pump error: " + ex.Message); }
    }
}
