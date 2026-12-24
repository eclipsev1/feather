using NAudio.Wave;

namespace Lightning;

/// <summary>
/// Lightweight, zero-ASR render-loopback RMS monitor (&lt;0.2% CPU) used for acoustic bleed guarding.
/// Keeps a 10 s timestamped 20 ms RMS envelope ring so playback speaker bleed is caught
/// by syllable-envelope cross-correlation even after SmartTurn's 500-1200 ms trailing silence pause.
/// </summary>
internal static class EchoMonitor
{
    const int BucketMs = 20;
    const int HistoryBuckets = 500; // 10 seconds of 20 ms slots
    const int MaxMicEnvFrames = 160; // 3.2 s of 20 ms microphone envelope frames
    const int MaxActiveBuckets = 120; // 2.4 s of active mic frames correlated
    const int MaxLagBuckets = 225; // up to 4500 ms acoustic / VAD / SmartTurn lag
    const int MaxSnapBuckets = MaxActiveBuckets + MaxLagBuckets;
    static readonly object Gate = new();
    static readonly long[] BucketIds = new long[HistoryBuckets];
    static readonly float[] BucketRms = new float[HistoryBuckets];
    static long lastReportTick;
    static WasapiLoopbackCapture capture;
    static volatile bool running;
    static volatile bool desired;
    static int restartScheduled;
    static long lastLoggedBleedTick;
    static long lastUnavailableLogTick;

    internal static void ReportPlaybackRms(float rms) => ReportPlaybackRmsAt(rms, Environment.TickCount64);

    internal static void ReportPlaybackRmsAt(float rms, long tickMs)
    {
        if (!float.IsFinite(rms)) rms = 0F;
        float v = Math.Clamp(rms, 0F, 1F);
        long b = tickMs / BucketMs;
        int slot = (int)(((b % HistoryBuckets) + HistoryBuckets) % HistoryBuckets);
        lock (Gate)
        {
            if (BucketIds[slot] == b)
            {
                if (v > BucketRms[slot]) BucketRms[slot] = v;
            }
            else
            {
                BucketIds[slot] = b;
                BucketRms[slot] = v;
            }
            if (tickMs >= lastReportTick) lastReportTick = tickMs;
        }
    }

    internal static float RecentPeakPlaybackRms(int lookbackMs = 1500)
    {
        long now = Environment.TickCount64;
        long nowB = now / BucketMs;
        int span = Math.Clamp(lookbackMs / BucketMs, 1, HistoryBuckets);
        float peak = 0F;
        lock (Gate)
        {
            if (now - lastReportTick > lookbackMs + 600) return 0F;
            for (int i = 0; i < span; i++)
            {
                long b = nowB - i;
                int slot = (int)(((b % HistoryBuckets) + HistoryBuckets) % HistoryBuckets);
                if (BucketIds[slot] == b && BucketRms[slot] > peak)
                    peak = BucketRms[slot];
            }
        }
        return peak;
    }

    /// <summary>Computes Pearson correlation between micEnv and spkEnv over overlapping indices (pure helper for tests).</summary>
    internal static float ComputeCorrelation(ReadOnlySpan<float> micEnv, ReadOnlySpan<float> spkEnv)
    {
        int n = Math.Min(micEnv.Length, spkEnv.Length);
        if (n < 8) return 0F;
        double sumM = 0, sumS = 0;
        for (int i = 0; i < n; i++) { sumM += micEnv[i]; sumS += spkEnv[i]; }
        double meanM = sumM / n, meanS = sumS / n;
        double num = 0, denM = 0, denS = 0;
        for (int i = 0; i < n; i++)
        {
            double dm = micEnv[i] - meanM;
            double ds = spkEnv[i] - meanS;
            num += dm * ds;
            denM += dm * dm;
            denS += ds * ds;
        }
        double den = Math.Sqrt(denM * denS);
        if (!double.IsFinite(den) || !double.IsFinite(num) || den <= 1e-8) return 0F;
        float corr = (float)(num / den);
        return float.IsFinite(corr) ? corr : 0F;
    }

    internal static float[] ComputeMicEnvelope20ms(float[] samples16k, int maxFrames = 150)
    {
        if (samples16k == null || samples16k.Length < 320 || maxFrames <= 0) return Array.Empty<float>();
        int totalFrames = samples16k.Length / 320; // 16000 Hz * 0.02 s = 320 samples
        int take = Math.Min(totalFrames, maxFrames);
        var env = new float[take];
        FillMicEnvelope20ms(samples16k, take, env);
        return env;
    }

    /// <summary>Fills the trailing 20 ms RMS envelope into dest with zero heap allocation; returns frames written.</summary>
    internal static int FillMicEnvelope20ms(float[] samples16k, int maxFrames, Span<float> dest)
    {
        if (samples16k == null || samples16k.Length < 320 || maxFrames <= 0 || dest.Length <= 0) return 0;
        int totalFrames = samples16k.Length / 320;
        int take = Math.Min(Math.Min(totalFrames, maxFrames), dest.Length);
        int startFrame = totalFrames - take;
        for (int f = 0; f < take; f++)
        {
            int off = (startFrame + f) * 320;
            double sum = 0;
            for (int i = 0; i < 320; i++)
            {
                float s = samples16k[off + i];
                if (!float.IsFinite(s)) continue;
                sum += s * (double)s;
            }
            float rms = (float)Math.Sqrt(sum / 320.0);
            dest[f] = float.IsFinite(rms) ? rms : 1F;
        }
        return take;
    }

    /// <summary>
    /// Time-aligned acoustic bleed check: scans lags 0..4500 ms backwards from endTickMs to align across
    /// SmartTurn trailing silence + speaker-to-mic acoustic latency, and compares the 20 ms syllable RMS envelope.
    /// </summary>
    internal static bool IsLikelyAcousticBleed(float[] micSamples16k, float micAvgRms, float micPeakRms, long endTickMs)
    {
        if (!float.IsFinite(micAvgRms) || !float.IsFinite(micPeakRms)) return true;
        Span<float> micEnv = stackalloc float[MaxMicEnvFrames];
        int micEnvLen = FillMicEnvelope20ms(micSamples16k, MaxMicEnvFrames, micEnv);
        if (micEnvLen < 8) return IsLikelyAcousticBleed(micAvgRms, micPeakRms);

        // Trim leading/trailing silence inside micEnv so correlation focuses on spoken syllables.
        float trimFloor = Math.Max(0.0025F, micAvgRms * 0.25F);
        float micEnvPeak = 0F;
        for (int i = 0; i < micEnvLen; i++)
            if (micEnv[i] > micEnvPeak) micEnvPeak = micEnv[i];
        if (micEnvPeak < trimFloor) return false;
        int first = 0;
        int last = micEnvLen - 1;
        while (last > 7 && micEnv[last] < trimFloor) last--;
        while (first < last - 7 && micEnv[first] < trimFloor) first++;
        int len = last - first + 1;
        if (len < 8) return false;
        int activeLen = Math.Min(len, MaxActiveBuckets);
        int activeStart = last - activeLen + 1;
        ReadOnlySpan<float> activeMic = micEnv.Slice(activeStart, activeLen);

        long endBucket = endTickMs / BucketMs;
        int snapLen = activeLen + MaxLagBuckets;
        Span<float> spkSnap = stackalloc float[MaxSnapBuckets];
        Span<byte> spkPresent = stackalloc byte[MaxSnapBuckets];

        // Copy ring slice under Gate so WasapiLoopbackCapture DataAvailable never blocks on correlation math.
        lock (Gate)
        {
            if (lastReportTick == 0 || Math.Abs(endTickMs - lastReportTick) > 8000) return false;
            for (int j = 0; j < snapLen; j++)
            {
                long b = endBucket - (snapLen - 1 - j);
                int slot = (int)(((b % HistoryBuckets) + HistoryBuckets) % HistoryBuckets);
                if (BucketIds[slot] == b)
                {
                    spkSnap[j] = BucketRms[slot];
                    spkPresent[j] = 1;
                }
                else
                {
                    spkSnap[j] = 0F;
                    spkPresent[j] = 0;
                }
            }
        }

        float bestCorr = -1F;
        int bestLagMs = 0;
        float bestSpkPeak = 0F;
        int bestSpkActive = 0;

        for (int lag = 0; lag <= MaxLagBuckets; lag++)
        {
            int startSnap = MaxLagBuckets - lag;
            ReadOnlySpan<float> spkSlice = spkSnap.Slice(startSnap, activeLen);
            ReadOnlySpan<byte> presentSlice = spkPresent.Slice(startSnap, activeLen);
            float spkPeak = 0F;
            int spkAct = 0;
            int present = 0;
            for (int i = 0; i < activeLen; i++)
            {
                float v = spkSlice[i];
                if (presentSlice[i] != 0) present++;
                if (v > spkPeak) spkPeak = v;
                if (v >= 0.008F) spkAct++;
            }
            if (present < Math.Max(6, activeLen / 3) || spkPeak < 0.015F) continue;
            float corr = ComputeCorrelation(activeMic, spkSlice);
            if (corr > bestCorr)
            {
                bestCorr = corr;
                bestLagMs = lag * BucketMs;
                bestSpkPeak = spkPeak;
                bestSpkActive = spkAct;
            }
        }

        if (bestSpkPeak < 0.015F) return false;

        // Double-talk guard: at the best speaker alignment, if the microphone carries clear
        // syllables while the loopback envelope is silent, the user is talking OVER playback
        // (or the mic is picking up a voice the speakers are not playing), not hearing bleed.
        // Requiring present loopback buckets avoids treating missing data as silence.
        int alignedStart = MaxLagBuckets - bestLagMs / BucketMs;
        int silentSpeechBuckets = 0;
        for (int i = 0; i < activeLen; i++)
        {
            int j = alignedStart + i;
            if (j < 0 || j >= snapLen) continue;
            if (spkPresent[j] != 0 && spkSnap[j] < 0.005F && activeMic[i] >= 0.010F) silentSpeechBuckets++;
        }
        if (silentSpeechBuckets >= Math.Max(10, activeLen / 8))
        {
            if (Environment.TickCount64 - Interlocked.Read(ref lastLoggedBleedTick) > 1000)
            {
                Interlocked.Exchange(ref lastLoggedBleedTick, Environment.TickCount64);
                Program.Log($"EchoMonitor double-talk override ({silentSpeechBuckets} silent-speaker mic buckets, corr={bestCorr:0.00} lag={bestLagMs}ms)");
            }
            return false;
        }

        double activeFrac = bestSpkActive / (double)activeLen;
        // A far-field user speaking over a fading speaker tail produces a weak, unstable correlation
        // while micPeak dwarfs spkPeak (live log: corr=0.34-0.40, micPeak=0.3757, spkPeak=0.1090).
        // Only a strong matched envelope (corr >= 0.70) or a mic peak consistent with bleed may suppress.
        bool strongEcho = bestCorr >= 0.70F;
        bool peakConsistent = micPeakRms <= Math.Max(bestSpkPeak * 1.75F, 0.05F);
        bool sustained = bestSpkActive >= Math.Max(6, activeLen / 4);
        bool bleed =
            (activeFrac >= 0.25 && bestCorr >= 0.55F && micAvgRms <= bestSpkPeak * 1.25F && (strongEcho || peakConsistent)) ||
            (activeFrac >= 0.45 && bestSpkPeak >= 0.055F && micAvgRms < bestSpkPeak * 0.25F && micPeakRms < 0.070F && bestCorr >= 0.22F) ||
            (sustained && bestSpkPeak >= 0.045F && micAvgRms < bestSpkPeak * 0.45F && micAvgRms < 0.040F && bestCorr >= 0.32F && peakConsistent) ||
            (bestSpkPeak >= 0.080F && micAvgRms < 0.022F && micPeakRms < 0.095F);

        if (bleed && Environment.TickCount64 - Interlocked.Read(ref lastLoggedBleedTick) > 1000)
        {
            Interlocked.Exchange(ref lastLoggedBleedTick, Environment.TickCount64);
            Program.Log($"EchoMonitor bleed-guard corr={bestCorr:0.00} lag={bestLagMs}ms act={activeFrac:0.00} micAvg={micAvgRms:0.0000} micPeak={micPeakRms:0.0000} spkPeak={bestSpkPeak:0.0000}");
        }
        return bleed;
    }

    internal static bool IsLikelyAcousticBleed(float micAvgRms, float micPeakRms)
    {
        if (!float.IsFinite(micAvgRms) || !float.IsFinite(micPeakRms)) return true;
        float spkPeak = RecentPeakPlaybackRms(4500);
        if (spkPeak < 0.035F) return false;
        bool bleed = micAvgRms < 0.032F && micPeakRms < 0.095F && micAvgRms < spkPeak * 0.38F &&
                     micPeakRms <= Math.Max(spkPeak * 1.75F, 0.05F);
        if (bleed && Environment.TickCount64 - Interlocked.Read(ref lastLoggedBleedTick) > 1000)
        {
            Interlocked.Exchange(ref lastLoggedBleedTick, Environment.TickCount64);
            Program.Log($"EchoMonitor bleed-guard (rms) micAvg={micAvgRms:0.0000} micPeak={micPeakRms:0.0000} spkPeak={spkPeak:0.0000}");
        }
        return bleed;
    }

    internal static void StartStandalone()
    {
        if (Environment.GetEnvironmentVariable("FEATHER_ECHO_MONITOR") == "0") return;
        lock (Gate)
        {
            desired = true;
            if (running || capture != null) return;
            StartCaptureLocked();
        }
    }

    static void StartCaptureLocked()
    {
        if (!desired || running || capture != null) return;
        WasapiLoopbackCapture cap = null;
        try
        {
            cap = new WasapiLoopbackCapture();
            cap.DataAvailable += (_, e) =>
            {
                if (e.Buffer == null || e.BytesRecorded <= 0 || e.BytesRecorded > e.Buffer.Length) return;
                WaveFormat format = cap.WaveFormat;
                int bytesPerSample = format.BitsPerSample / 8;
                int channels = Math.Max(1, format.Channels);
                int frameStride = Math.Max(bytesPerSample, format.BlockAlign);
                if (bytesPerSample <= 0 || frameStride <= 0) return;
                int channelBytes = channels * bytesPerSample;
                int recorded = e.BytesRecorded;
                if (recorded < channelBytes) return;
                if (bytesPerSample == 4 && format.Encoding == WaveFormatEncoding.IeeeFloat)
                {
                    double sum = 0;
                    int count = 0;
                    for (int i = 0; i + channelBytes <= recorded; i += frameStride)
                    {
                        for (int c = 0; c < channels; c++)
                        {
                            float v = BitConverter.ToSingle(e.Buffer, i + c * 4);
                            if (!float.IsFinite(v)) continue;
                            sum += v * (double)v;
                            count++;
                        }
                    }
                    if (count > 0) ReportPlaybackRms((float)Math.Sqrt(sum / count));
                }
                else if (bytesPerSample == 2 && format.Encoding == WaveFormatEncoding.Pcm)
                {
                    double sum = 0;
                    int count = 0;
                    for (int i = 0; i + channelBytes <= recorded; i += frameStride)
                    {
                        for (int c = 0; c < channels; c++)
                        {
                            float v = BitConverter.ToInt16(e.Buffer, i + c * 2) / 32768F;
                            sum += v * (double)v;
                            count++;
                        }
                    }
                    if (count > 0) ReportPlaybackRms((float)Math.Sqrt(sum / count));
                }
                else if (bytesPerSample == 4 && format.Encoding == WaveFormatEncoding.Pcm)
                {
                    double sum = 0;
                    int count = 0;
                    for (int i = 0; i + channelBytes <= recorded; i += frameStride)
                    {
                        for (int c = 0; c < channels; c++)
                        {
                            float v = BitConverter.ToInt32(e.Buffer, i + c * 4) / 2147483648F;
                            if (!float.IsFinite(v)) continue;
                            sum += v * (double)v;
                            count++;
                        }
                    }
                    if (count > 0) ReportPlaybackRms((float)Math.Sqrt(sum / count));
                }
                else if (bytesPerSample == 3 && format.Encoding == WaveFormatEncoding.Pcm)
                {
                    double sum = 0;
                    int count = 0;
                    for (int i = 0; i + channelBytes <= recorded; i += frameStride)
                    {
                        for (int c = 0; c < channels; c++)
                        {
                            int off = i + c * 3;
                            int s = e.Buffer[off] | (e.Buffer[off + 1] << 8) | ((sbyte)e.Buffer[off + 2] << 16);
                            float v = s / 8388608F;
                            sum += v * (double)v;
                            count++;
                        }
                    }
                    if (count > 0) ReportPlaybackRms((float)Math.Sqrt(sum / count));
                }
            };
            cap.RecordingStopped += (_, _) =>
            {
                bool shouldDispose = false;
                bool restart = false;
                lock (Gate)
                {
                    if (capture == cap)
                    {
                        capture = null;
                        running = false;
                        shouldDispose = true;
                        restart = desired;
                        // Old playback must never align with post-reconnect microphone audio.
                        ClearRingLocked();
                    }
                }
                if (shouldDispose) _ = Task.Run(() => { try { cap.Dispose(); } catch { } });
                if (restart) ScheduleRestart();
            };
            capture = cap;
            running = true;
            // A restarted loopback stream must never align old playback envelopes with new microphone audio.
            ClearRingLocked();
            try
            {
                cap.StartRecording();
                Program.Log("EchoMonitor started (10s envelope-correlation loopback)");
            }
            catch (Exception ex)
            {
                LogUnavailable(ex.Message);
                bool shouldDispose = false;
                bool restart = false;
                if (capture == cap)
                {
                    capture = null;
                    running = false;
                    shouldDispose = true;
                    restart = desired;
                }
                if (shouldDispose) { try { cap.Dispose(); } catch { } }
                if (restart) ScheduleRestart();
            }
        }
        catch (Exception ex)
        {
            LogUnavailable(ex.Message);
            running = false;
            if (capture == cap) capture = null;
            try { cap?.Dispose(); } catch { }
            if (desired) ScheduleRestart();
        }
    }

    static void LogUnavailable(string message)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastUnavailableLogTick) < 30000) return;
        Interlocked.Exchange(ref lastUnavailableLogTick, now);
        Program.Log("EchoMonitor unavailable: " + message);
    }

    static void ClearRingLocked()
    {
        Array.Clear(BucketIds, 0, HistoryBuckets);
        Array.Clear(BucketRms, 0, HistoryBuckets);
        lastReportTick = 0;
    }

    /// <summary>Test-only: clears the shared envelope ring and log throttles so fixtures stay isolated.</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            ClearRingLocked();
            Interlocked.Exchange(ref lastLoggedBleedTick, 0);
            Interlocked.Exchange(ref lastUnavailableLogTick, 0);
        }
    }

    static void ScheduleRestart()
    {
        if (Interlocked.Exchange(ref restartScheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(1500).ConfigureAwait(false); }
            catch { }
            finally { Volatile.Write(ref restartScheduled, 0); }
            lock (Gate)
            {
                if (desired && !running && capture == null) StartCaptureLocked();
            }
        });
    }

    internal static void StopStandalone()
    {
        WasapiLoopbackCapture cap;
        lock (Gate)
        {
            desired = false;
            cap = capture;
            capture = null;
            running = false;
        }
        try { cap?.StopRecording(); } catch { }
        try { cap?.Dispose(); } catch { }
    }
}
