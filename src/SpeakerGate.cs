using System.Text.Json;
using SherpaOnnx;

namespace Lightning;

/// <summary>
/// Zero-VRAM CPU speaker verification gate powered by 3D-Speaker CAM++ (29.6 MB ONNX)
/// through the already-bundled org.k2fsa.sherpa.onnx 2.0.4 runtime (zero extra packages).
///
/// Safety / UX contract:
/// - If no voiceprint is enrolled (%LOCALAPPDATA%\Lightning\voiceprint.json), passes all speech through unchanged.
/// - Once enrolled ("enroll my voice" or --enroll-voice), verifies utterances against the user's 512-d embedding
///   and silently drops background voices (YouTube/Discord/room chatter) below threshold.
/// - Always fails open on runtime error so the user is never locked out of Feather.
/// </summary>
internal static class SpeakerGate
{
    const string ModelFile = "3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx";
    const int SampleRate = 16000;
    const int MinVerifySamples = 6400; // ~0.4 s; shorter bursts ("stop", "yes") bypass verification so fast commands stay instant.
    const float DefaultThreshold = 0.36f;

    const string VoxLockModelFolder = "sherpa-onnx-voxlock-int8";
    const string VoxLockEnrollFile = "enroll.onnx";
    const string VoxLockChunkFile = "chunk_int8.onnx";
    const int VoxLockSampleRate = 16000;
    const int VoxLockMaxSamples = VoxLockSampleRate * 6; // 6 s -> 192,000 bytes PCM16
    const int VoxLockMaxWavBytes = 44 + VoxLockMaxSamples * 2;

    static readonly string VoiceprintPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lightning", "voiceprint.json");
    static readonly string VoiceprintWavPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lightning", "voiceprint.wav");
    static readonly string VoiceprintWavTmpPath = VoiceprintWavPath + ".tmp";

    static readonly object Gate = new();
    static SpeakerEmbeddingExtractor extractor;
    static bool extractorLoadFailed;
    static float[] enrolled;
    static bool initialized;
    static bool disabled;
    static float lastSimilarity = -1f;
    static long lastAcceptLogTick;

    static readonly object VoxLockGate = new();
    static OfflineSpeechDenoiser voxLockDenoiser;
    static long voxLockGeneration;
    static long voxLockLoadedGeneration = -1;
    static long voxLockLoadedWriteTicks = -1;
    static long voxLockLoadedLength = -1;
    static bool voxLockFailed;

    internal static float LastSimilarity { get { lock (Gate) return lastSimilarity; } }
    internal static bool IsEnrolled { get { EnsureLoaded(); lock (Gate) return enrolled != null && enrolled.Length > 0 && !disabled; } }
    internal static bool IsModelPresent => FindModelPath() != null;
    internal static bool VoxLockEnabled => Environment.GetEnvironmentVariable("FEATHER_VOXLOCK") == "1";
    internal static string VoxLockModelDirectory => FindVoxLockModelDirectory();
    internal static bool IsVoxLockPresent => !string.IsNullOrEmpty(VoxLockModelDirectory);

    internal static float Threshold
    {
        get
        {
            string raw = Environment.GetEnvironmentVariable("FEATHER_SPEAKER_THRESHOLD");
            if (float.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float t)
                && float.IsFinite(t))
                return Math.Clamp(t, 0.15f, 0.85f);
            return DefaultThreshold;
        }
    }

    static string FindModelPath()
    {
        try
        {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                string candidate = Path.GetFullPath(Path.Combine(dir, "models", "audio", ModelFile));
                if (File.Exists(candidate) && new FileInfo(candidate).Length > 1_000_000) return candidate;
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        catch { }
        return null;
    }

    static string FindVoxLockModelDirectory()
    {
        try
        {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                string candidate = Path.GetFullPath(Path.Combine(dir, "models", "audio", VoxLockModelFolder));
                if (Directory.Exists(candidate) &&
                    IsUsableModelFile(Path.Combine(candidate, VoxLockEnrollFile)) &&
                    IsUsableModelFile(Path.Combine(candidate, VoxLockChunkFile)))
                    return candidate;
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        catch { }
        return null;
    }

    static bool IsUsableModelFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch { return false; }
    }

    static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (initialized) return;
            initialized = true;
            disabled = Environment.GetEnvironmentVariable("FEATHER_SPEAKER_VERIFY") == "0";
            if (disabled) return;
            TryLoadVoiceprintLocked();
        }
    }

    internal static void Prewarm()
    {
        EnsureLoaded();
        lock (Gate)
        {
            if (disabled || enrolled == null || enrolled.Length == 0) return;
            EnsureExtractorLocked();
        }
    }

    static bool EnsureExtractorLocked()
    {
        if (extractor != null) return true;
        if (extractorLoadFailed) return false;
        string path = FindModelPath();
        if (path == null)
        {
            Program.Log("SpeakerGate model file missing; speaker verification fails open");
            extractorLoadFailed = true;
            return false;
        }
        try
        {
            var cfg = new SpeakerEmbeddingExtractorConfig
            {
                Model = path,
                NumThreads = 2,
                Debug = 0,
                Provider = "cpu"
            };
            extractor = new SpeakerEmbeddingExtractor(cfg);
            Program.Log($"SpeakerGate loaded CAM++ (dim={extractor.Dim}, cpu) from {path}");
            return true;
        }
        catch (Exception ex)
        {
            Program.Log("SpeakerGate load failed: " + ex.GetBaseException().Message);
            extractor = null;
            extractorLoadFailed = true;
            return false;
        }
    }

    static void TryLoadVoiceprintLocked()
    {
        try
        {
            if (!File.Exists(VoiceprintPath)) return;
            var info = new FileInfo(VoiceprintPath);
            if (info.Length <= 0 || info.Length > 2_000_000) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(VoiceprintPath));
            if (!doc.RootElement.TryGetProperty("embedding", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            var vec = new List<float>(512);
            foreach (var el in arr.EnumerateArray())
            {
                if (vec.Count >= 4096) { enrolled = null; return; }
                float v = el.GetSingle();
                if (!float.IsFinite(v)) { enrolled = null; return; }
                vec.Add(v);
            }
            if (vec.Count >= 128)
            {
                float[] normed = Normalize(vec.ToArray());
                if (normed == null) { enrolled = null; return; }
                enrolled = normed;
                Program.Log($"SpeakerGate loaded local voiceprint (dim={enrolled.Length})");
            }
        }
        catch (Exception ex)
        {
            Program.Log("SpeakerGate voiceprint load failed: " + ex.Message);
            enrolled = null;
        }
    }

    internal static float[] ComputeEmbedding(float[] pcm16k)
    {
        if (pcm16k == null || pcm16k.Length < 1600) return null;
        lock (Gate)
        {
            if (!EnsureExtractorLocked()) return null;
            OnlineStream stream = null;
            try
            {
                stream = extractor.CreateStream();
                stream.AcceptWaveform(SampleRate, pcm16k);
                stream.InputFinished();
                if (!extractor.IsReady(stream)) return null;
                float[] raw = extractor.Compute(stream);
                if (raw == null || raw.Length == 0) return null;
                return Normalize(raw);
            }
            catch (Exception ex)
            {
                Program.Log("SpeakerGate embed failed: " + ex.GetBaseException().Message);
                return null;
            }
            finally
            {
                try { stream?.Dispose(); } catch { }
            }
        }
    }

    internal static bool Enroll(float[] pcm16k, out string status)
    {
        if (pcm16k == null || pcm16k.Length < SampleRate)
        {
            status = "Need at least 1 second of clear speech to enroll.";
            return false;
        }
        for (int i = 0; i < pcm16k.Length; i++)
        {
            if (!float.IsFinite(pcm16k[i]))
            {
                status = "Audio contained invalid samples; enrollment skipped.";
                return false;
            }
        }
        float[] vec = ComputeEmbedding(pcm16k);
        if (vec == null)
        {
            status = "CAM++ speaker model is unavailable.";
            return false;
        }
        lock (Gate)
        {
            enrolled = vec;
            initialized = true;
            disabled = false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(VoiceprintPath));
                string tmp = VoiceprintPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new { dim = vec.Length, updatedUtc = DateTime.UtcNow, embedding = vec }));
                File.Move(tmp, VoiceprintPath, true);
            }
            catch (Exception ex)
            {
                status = "Enrolled in memory, save failed: " + ex.Message;
                return true;
            }
            // Serialize the reference-clip replace with VoxLock load/run so the native loader never
            // reads the file mid-replacement (which would fail open on a transient sharing violation).
            lock (VoxLockGate)
            {
                if (TrySaveVoiceprintWavLocked(pcm16k, out int savedSamples))
                {
                    Interlocked.Increment(ref voxLockGeneration);
                    Program.Log($"SpeakerGate saved VoxLock reference clip ({savedSamples} samples, {savedSamples * 2} bytes)");
                }
                else
                {
                    Program.Log("SpeakerGate VoxLock reference clip save failed");
                }
            }
        }
        Program.Log($"SpeakerGate enrolled voiceprint (dim={vec.Length}, samples={pcm16k.Length})");
        status = "Voiceprint saved — Feather will ignore other voices.";
        return true;
    }

    static bool TrySaveVoiceprintWavLocked(float[] pcm16k, out int savedSamples)
    {
        savedSamples = 0;
        if (pcm16k == null || pcm16k.Length == 0) return false;
        int count = Math.Min(pcm16k.Length, VoxLockMaxSamples);
        if (count <= 0) return false;
        int dataBytes = count * 2;
        var wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BitConverter.TryWriteBytes(wav.AsSpan(4, 4), 36 + dataBytes);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
        BitConverter.TryWriteBytes(wav.AsSpan(16, 4), 16);
        BitConverter.TryWriteBytes(wav.AsSpan(20, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(22, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(24, 4), VoxLockSampleRate);
        BitConverter.TryWriteBytes(wav.AsSpan(28, 4), VoxLockSampleRate * 2);
        BitConverter.TryWriteBytes(wav.AsSpan(32, 2), (short)2);
        BitConverter.TryWriteBytes(wav.AsSpan(34, 2), (short)16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BitConverter.TryWriteBytes(wav.AsSpan(40, 4), dataBytes);
        for (int i = 0; i < count; i++)
        {
            float s = pcm16k[i];
            if (!float.IsFinite(s)) s = 0f;
            s = Math.Clamp(s, -1f, 1f);
            short pcm = (short)Math.Clamp((int)MathF.Round(s * 32767f), short.MinValue, short.MaxValue);
            wav[44 + i * 2] = (byte)(pcm & 0xFF);
            wav[45 + i * 2] = (byte)((pcm >> 8) & 0xFF);
        }
        try
        {
            string dir = Path.GetDirectoryName(VoiceprintWavPath);
            if (string.IsNullOrEmpty(dir)) return false;
            Directory.CreateDirectory(dir);
            try { if (File.Exists(VoiceprintWavTmpPath)) File.Delete(VoiceprintWavTmpPath); } catch { }
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough
            };
            using (var fs = new FileStream(VoiceprintWavTmpPath, options))
            {
                fs.Write(wav, 0, wav.Length);
                fs.Flush(true);
            }
            File.Move(VoiceprintWavTmpPath, VoiceprintWavPath, true);
            savedSamples = count;
            return true;
        }
        catch
        {
            try { if (File.Exists(VoiceprintWavTmpPath)) File.Delete(VoiceprintWavTmpPath); } catch { }
            return false;
        }
    }

    internal static void ClearVoiceprint()
    {
        lock (Gate)
        {
            enrolled = null;
            lastSimilarity = -1f;
            // Delete under Gate so a concurrent Enroll() cannot write a new voiceprint between
            // the memory clear and the file removal (which would then be deleted immediately).
            // Hold VoxLockGate across invalidation + deletion so an in-flight load cannot open the
            // reference clip while it is being removed.
            lock (VoxLockGate)
            {
                InvalidateVoxLock();
                try { if (File.Exists(VoiceprintPath)) File.Delete(VoiceprintPath); } catch { }
                try { if (File.Exists(VoiceprintWavPath)) File.Delete(VoiceprintWavPath); } catch { }
                try { if (File.Exists(VoiceprintWavTmpPath)) File.Delete(VoiceprintWavTmpPath); } catch { }
            }
        }
        Program.Log("SpeakerGate cleared voiceprint");
    }

    static void InvalidateVoxLock()
    {
        lock (VoxLockGate)
        {
            Interlocked.Increment(ref voxLockGeneration);
            var old = voxLockDenoiser;
            voxLockDenoiser = null;
            voxLockLoadedGeneration = -1;
            voxLockLoadedWriteTicks = -1;
            voxLockLoadedLength = -1;
            voxLockFailed = false;
            try { old?.Dispose(); } catch { }
        }
    }

    internal static float[] ExtractTargetSpeaker(float[] samples, int sampleRate = 16000)
    {
        if (samples == null || samples.Length == 0) return samples;
        if (!VoxLockEnabled) return samples;
        if (sampleRate <= 0) return samples;
        // VoxLock models are 16 kHz only; passing another rate would mislabel the input/output.
        // Fail open to the raw samples instead of resampling or corrupting the stream.
        if (sampleRate != VoxLockSampleRate) return samples;
        if (samples.Length < 1600) return samples;
        try { if (!File.Exists(VoiceprintWavPath)) return samples; } catch { return samples; }
        string modelDir = VoxLockModelDirectory;
        if (modelDir == null) return samples;
        lock (VoxLockGate)
        {
            try
            {
                var info = new FileInfo(VoiceprintWavPath);
                if (!info.Exists || info.Length <= 44 || info.Length > VoxLockMaxWavBytes) return samples;
                long gen = Interlocked.Read(ref voxLockGeneration);
                long writeTicks = info.LastWriteTimeUtc.Ticks;
                long length = info.Length;
                bool sameAttempt = voxLockLoadedGeneration == gen &&
                                   voxLockLoadedWriteTicks == writeTicks &&
                                   voxLockLoadedLength == length;
                if (voxLockDenoiser == null || !sameAttempt)
                {
                    if (voxLockFailed && sameAttempt) return samples;
                    var old = voxLockDenoiser;
                    voxLockDenoiser = null;
                    voxLockLoadedGeneration = -1;
                    voxLockLoadedWriteTicks = -1;
                    voxLockLoadedLength = -1;
                    voxLockFailed = false;
                    try { old?.Dispose(); } catch { }
                    try
                    {
                        var cfg = new OfflineSpeechDenoiserConfig();
                        cfg.Model.Voxlock.EnrollModel = Path.Combine(modelDir, VoxLockEnrollFile);
                        cfg.Model.Voxlock.ChunkModel = Path.Combine(modelDir, VoxLockChunkFile);
                        cfg.Model.Voxlock.VoiceSample = VoiceprintWavPath;
                        cfg.Model.NumThreads = 2;
                        cfg.Model.Provider = "cpu";
                        cfg.Model.Debug = 0;
                        voxLockDenoiser = new OfflineSpeechDenoiser(cfg);
                        voxLockLoadedGeneration = gen;
                        voxLockLoadedWriteTicks = writeTicks;
                        voxLockLoadedLength = length;
                        Program.Log("SpeakerGate VoxLock loaded (2t, cpu)");
                    }
                    catch (Exception ex)
                    {
                        voxLockDenoiser = null;
                        voxLockFailed = true;
                        voxLockLoadedGeneration = gen;
                        voxLockLoadedWriteTicks = writeTicks;
                        voxLockLoadedLength = length;
                        Program.Log("SpeakerGate VoxLock load failed (" + ex.GetType().Name + ")");
                        return samples;
                    }
                }
                if (voxLockDenoiser == null) return samples;
                for (int i = 0; i < samples.Length; i++)
                    if (!float.IsFinite(samples[i])) return samples;
                var output = voxLockDenoiser.Run(samples, sampleRate);
                try
                {
                    float[] result = output?.Samples;
                    if (result == null || result.Length == 0) return samples;
                    for (int i = 0; i < result.Length; i++)
                        if (!float.IsFinite(result[i])) return samples;
                    return result;
                }
                finally { output?.Dispose(); }
            }
            catch (Exception ex)
            {
                Program.Log("SpeakerGate VoxLock extract failed (" + ex.GetType().Name + ")");
                return samples;
            }
        }
    }

    /// <summary>Returns true if speech should proceed, false only when an enrolled voiceprint rejects it.</summary>
    internal static bool ShouldAccept(float[] pcm16k)
    {
        EnsureLoaded();
        float[] target;
        lock (Gate)
        {
            if (disabled || enrolled == null || enrolled.Length == 0) return true;
            target = enrolled;
        }
        // Let short instant commands ("stop", "cancel", "pause") pass immediately without speaker latency.
        if (pcm16k == null || pcm16k.Length < MinVerifySamples) return true;
        for (int i = 0; i < pcm16k.Length; i++)
        {
            if (!float.IsFinite(pcm16k[i]))
            {
                Program.Log("SpeakerGate skipped non-finite audio (fail-open)");
                return true;
            }
        }
        float[] trimmed = TrimSilenceForEmbedding(pcm16k);
        if (trimmed == null) return true; // too quiet to judge: fail open so a real user is never dropped
        float[] probe = ComputeEmbedding(trimmed);
        if (probe == null || probe.Length != target.Length) return true; // fail open
        float sim = CosineNormalized(target, probe);
        if (!float.IsFinite(sim)) return true; // fail open on corrupt math
        lock (Gate) lastSimilarity = sim;
        float threshold = Threshold;
        bool accept = sim >= threshold;
        if (!accept) Program.Log($"SpeakerGate rejected background voice sim={sim:0.000} (< {threshold:0.00})");
        else if (sim < threshold + 0.06f)
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref lastAcceptLogTick);
            if (now - prev >= 2000 && Interlocked.CompareExchange(ref lastAcceptLogTick, now, prev) == prev)
                Program.Log($"SpeakerGate borderline accept sim={sim:0.000} (>= {threshold:0.00})");
        }
        return accept;
    }

    // Focus verification on the voiced part of the utterance: leading/trailing room noise dilutes CAM++
    // embeddings and can drop the real user below threshold. Returns null when the clip is essentially silence.
    static float[] TrimSilenceForEmbedding(float[] pcm16k)
    {
        if (pcm16k == null || pcm16k.Length == 0) return null;
        if (pcm16k.Length <= MinVerifySamples) return pcm16k;
        double totalSq = 0;
        for (int i = 0; i < pcm16k.Length; i++) totalSq += (double)pcm16k[i] * pcm16k[i];
        float totalRms = (float)Math.Sqrt(totalSq / pcm16k.Length);
        if (!float.IsFinite(totalRms) || totalRms < 0.0005f) return null;
        const int win = 320; // 20 ms at 16 kHz
        float thr = MathF.Max(0.0010f, totalRms * 0.18f);
        int first = -1, last = -1;
        for (int i = 0; i + win <= pcm16k.Length; i += win)
        {
            double s = 0;
            for (int j = 0; j < win; j++) { float v = pcm16k[i + j]; s += (double)v * v; }
            float r = (float)Math.Sqrt(s / win);
            if (r >= thr)
            {
                if (first < 0) first = i;
                last = i + win;
            }
        }
        if (first < 0 || last <= first) return null;
        int pad = SampleRate / 10; // 100 ms each side keeps soft onsets/offsets
        int start = Math.Max(0, first - pad);
        int end = Math.Min(pcm16k.Length, last + pad);
        // Too little voiced audio to judge: fail open (short commands stay instant, quiet users are never dropped)
        // instead of feeding the whole noisy clip to CAM++ and spiking latency.
        if (end - start < MinVerifySamples) return null;
        if (start == 0 && end == pcm16k.Length) return pcm16k;
        var trimmed = new float[end - start];
        Array.Copy(pcm16k, start, trimmed, 0, trimmed.Length);
        return trimmed;
    }

    internal static float CosineNormalized(float[] a, float[] b)
    {
        if (a == null || b == null || a.Length != b.Length || a.Length == 0) return 0f;
        double dot = 0, normA = 0, normB = 0;
        for (int i = 0; i < a.Length; i++)
        {
            double x = a[i], y = b[i];
            dot += x * y;
            normA += x * x;
            normB += y * y;
        }
        if (!double.IsFinite(dot) || !double.IsFinite(normA) || !double.IsFinite(normB)) return 0f;
        double denom = Math.Sqrt(normA * normB);
        if (!double.IsFinite(denom) || denom < 1e-12) return 0f;
        float cos = (float)(dot / denom);
        return float.IsFinite(cos) ? cos : 0f;
    }

    static float[] Normalize(float[] v)
    {
        if (v == null || v.Length == 0) return null;
        double sum = 0;
        for (int i = 0; i < v.Length; i++)
        {
            float x = v[i];
            if (!float.IsFinite(x)) return null;
            sum += x * x;
        }
        if (!double.IsFinite(sum)) return null;
        double norm = Math.Sqrt(sum);
        if (!double.IsFinite(norm) || norm < 1e-12) return null;
        var outVec = new float[v.Length];
        for (int i = 0; i < v.Length; i++) outVec[i] = (float)(v[i] / norm);
        return outVec;
    }
}
