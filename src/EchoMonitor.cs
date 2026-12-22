using NAudio.Wave;

namespace Lightning;

/// <summary>
/// Lightweight, zero-ASR render-loopback RMS monitor (&lt;0.2% CPU) used for acoustic bleed guarding.
/// Keeps a 10 s timestamped 20 ms RMS envelope ring so YouTube/Spotify/Discord speaker bleed is caught
/// by syllable-envelope cross-correlation even after SmartTurn's 500-1200 ms trailing silence pause.
/// </summary>
internal static class EchoMonitor
{
    const int BucketMs = 20;
    const int HistoryBuckets = 500; // 10 seconds of 20 ms slots
    static readonly object Gate = new();
    static readonly long[] BucketIds = new long[HistoryBuckets];
    static readonly float[] BucketRms = new float[HistoryBuckets];
    static long lastReportTick;
    static WasapiLoopbackCapture capture;
    static volatile bool running;
    static long lastLoggedBleedTick;

    internal static void ReportPlaybackRms(float rms) => ReportPlaybackRmsAt(rms, Environment.TickCount64);

    internal static void ReportPlaybackRmsAt(float rms, long tickMs)
    {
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
        return den > 1e-8 ? (float)(num / den) : 0F;
    }

    internal static float[] ComputeMicEnvelope20ms(float[] samples16k, int maxFrames = 150)
    {
        if (samples16k == null || samples16k.Length < 320) return Array.Empty<float>();
        int totalFrames = samples16k.Length / 320; // 16000 Hz * 0.02 s = 320 samples
        int take = Math.Min(totalFrames, maxFrames);
        int startFrame = totalFrames - take;
        var env = new float[take];
        for (int f = 0; f < take; f++)
        {
            int off = (startFrame + f) * 320;
            double sum = 0;
            for (int i = 0; i < 320; i++)
            {
                float s = samples16k[off + i];
                sum += s * (double)s;
            }
            env[f] = (float)Math.Sqrt(sum / 320.0);
        }
        return env;
    }

    /// <summary>
    /// Time-aligned acoustic bleed check: scans lags 0..1500 ms backwards from endTickMs to align across
    /// SmartTurn trailing silence + speaker-to-mic acoustic latency, and compares the 20 ms syllable RMS envelope.
    /// </summary>
    internal static bool IsLikelyAcousticBleed(float[] micSamples16k, float micAvgRms, float micPeakRms, long endTickMs)
    {
        float[] micEnv = ComputeMicEnvelope20ms(micSamples16k, 160);
        if (micEnv.Length < 8) return IsLikelyAcousticBleed(micAvgRms, micPeakRms);

        // Trim trailing silence inside micEnv so correlation focuses on spoken syllables.
        int endIdx = micEnv.Length - 1;
        float trimFloor = Math.Max(0.0025F, micAvgRms * 0.25F);
        while (endIdx > 8 && micEnv[endIdx] < trimFloor) endIdx--;
        int len = endIdx + 1;
        if (len < 8) return false;
        int startIdx = Math.Max(0, len - 120);
        int activeLen = len - startIdx;
        var activeMic = micEnv.AsSpan(startIdx, activeLen);

        long endBucket = endTickMs / BucketMs;
        int maxLagBuckets = 75; // up to 1500 ms (covers SmartTurn hold + audio pipeline lag)
        float bestCorr = -1F;
        int bestLagMs = 0;
        float bestSpkPeak = 0F;
        int bestSpkActive = 0;
        var spkBuf = new float[activeLen];

        lock (Gate)
        {
            if (endTickMs - lastReportTick > 2200) return false;
            for (int lag = 0; lag <= maxLagBuckets; lag++)
            {
                long winEndB = endBucket - lag;
                float spkPeak = 0F;
                int spkAct = 0;
                int present = 0;
                for (int i = 0; i < activeLen; i++)
                {
                    long b = winEndB - (activeLen - 1 - i);
                    int slot = (int)(((b % HistoryBuckets) + HistoryBuckets) % HistoryBuckets);
                    float v = BucketIds[slot] == b ? BucketRms[slot] : 0F;
                    if (BucketIds[slot] == b) present++;
                    spkBuf[i] = v;
                    if (v > spkPeak) spkPeak = v;
                    if (v >= 0.008F) spkAct++;
                }
                if (present < Math.Max(6, activeLen / 3) || spkPeak < 0.015F) continue;
                float corr = ComputeCorrelation(activeMic, spkBuf);
                if (corr > bestCorr)
                {
                    bestCorr = corr;
                    bestLagMs = lag * BucketMs;
                    bestSpkPeak = spkPeak;
                    bestSpkActive = spkAct;
                }
            }
        }

        if (bestSpkPeak < 0.015F) return false;
        double activeFrac = bestSpkActive / (double)activeLen;
        bool bleed =
            (activeFrac >= 0.25 && bestCorr >= 0.55F) ||
            (activeFrac >= 0.45 && bestSpkPeak >= 0.055F && micAvgRms < bestSpkPeak * 0.25F && micPeakRms < 0.070F && bestCorr >= 0.22F) ||
            (bestSpkPeak >= 0.045F && micAvgRms < bestSpkPeak * 0.45F && micAvgRms < 0.040F && bestCorr >= 0.32F) ||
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
        float spkPeak = RecentPeakPlaybackRms(1500);
        if (spkPeak < 0.035F) return false;
        bool bleed = micAvgRms < 0.032F && micPeakRms < 0.095F && micAvgRms < spkPeak * 0.38F;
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
            if (running) return;
            try
            {
                var cap = new WasapiLoopbackCapture();
                cap.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded <= 0) return;
                    int bytesPerSample = cap.WaveFormat.BitsPerSample / 8;
                    if (bytesPerSample == 4 && cap.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat)
                    {
                        double sum = 0;
                        int count = 0;
                        for (int i = 0; i + 3 < e.BytesRecorded; i += 8)
                        {
                            float v = BitConverter.ToSingle(e.Buffer, i);
                            sum += v * (double)v;
                            count++;
                        }
                        if (count > 0) ReportPlaybackRms((float)Math.Sqrt(sum / count));
                    }
                    else if (bytesPerSample == 2 && cap.WaveFormat.Encoding == WaveFormatEncoding.Pcm)
                    {
                        double sum = 0;
                        int count = 0;
                        for (int i = 0; i + 1 < e.BytesRecorded; i += 4)
                        {
                            float v = BitConverter.ToInt16(e.Buffer, i) / 32768F;
                            sum += v * (double)v;
                            count++;
                        }
                        if (count > 0) ReportPlaybackRms((float)Math.Sqrt(sum / count));
                    }
                };
                cap.RecordingStopped += (_, _) => { lock (Gate) { running = false; } };
                cap.StartRecording();
                capture = cap;
                running = true;
                Program.Log("EchoMonitor started (10s envelope-correlation loopback)");
            }
            catch (Exception ex)
            {
                Program.Log("EchoMonitor unavailable: " + ex.Message);
                running = false;
            }
        }
    }

    internal static void StopStandalone()
    {
        WasapiLoopbackCapture cap;
        lock (Gate)
        {
            cap = capture;
            capture = null;
            running = false;
        }
        try { cap?.StopRecording(); } catch { }
        try { cap?.Dispose(); } catch { }
    }
}
