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

    static readonly string VoiceprintPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lightning", "voiceprint.json");

    static readonly object Gate = new();
    static SpeakerEmbeddingExtractor extractor;
    static float[] enrolled;
    static bool initialized;
    static bool disabled;
    static float lastSimilarity = -1f;

    internal static float LastSimilarity { get { lock (Gate) return lastSimilarity; } }
    internal static bool IsEnrolled { get { EnsureLoaded(); lock (Gate) return enrolled != null && enrolled.Length > 0 && !disabled; } }
    internal static bool IsModelPresent => FindModelPath() != null;

    internal static float Threshold
    {
        get
        {
            string raw = Environment.GetEnvironmentVariable("FEATHER_SPEAKER_THRESHOLD");
            if (float.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float t))
                return Math.Clamp(t, 0.15f, 0.85f);
            return DefaultThreshold;
        }
    }

    static string FindModelPath()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.GetFullPath(Path.Combine(dir, "models", "audio", ModelFile));
            if (File.Exists(candidate) && new FileInfo(candidate).Length > 1_000_000) return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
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

    static bool EnsureExtractorLocked()
    {
        if (extractor != null) return true;
        string path = FindModelPath();
        if (path == null) return false;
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
            return false;
        }
    }

    static void TryLoadVoiceprintLocked()
    {
        try
        {
            if (!File.Exists(VoiceprintPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(VoiceprintPath));
            if (!doc.RootElement.TryGetProperty("embedding", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            var vec = new List<float>(512);
            foreach (var el in arr.EnumerateArray()) vec.Add(el.GetSingle());
            if (vec.Count >= 128)
            {
                enrolled = Normalize(vec.ToArray());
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
                return raw == null || raw.Length == 0 ? null : Normalize(raw);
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
        }
        Program.Log($"SpeakerGate enrolled voiceprint (dim={vec.Length}, samples={pcm16k.Length})");
        status = "Voiceprint saved — Feather will ignore other voices.";
        return true;
    }

    internal static void ClearVoiceprint()
    {
        lock (Gate)
        {
            enrolled = null;
            lastSimilarity = -1f;
        }
        try { if (File.Exists(VoiceprintPath)) File.Delete(VoiceprintPath); } catch { }
        Program.Log("SpeakerGate cleared voiceprint");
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
        float[] probe = ComputeEmbedding(pcm16k);
        if (probe == null || probe.Length != target.Length) return true; // fail open
        float sim = CosineNormalized(target, probe);
        lock (Gate) lastSimilarity = sim;
        bool accept = sim >= Threshold;
        if (!accept) Program.Log($"SpeakerGate rejected background voice sim={sim:0.000} (< {Threshold:0.00})");
        return accept;
    }

    internal static float CosineNormalized(float[] a, float[] b)
    {
        if (a == null || b == null || a.Length != b.Length || a.Length == 0) return 0f;
        double dot = 0;
        for (int i = 0; i < a.Length; i++) dot += a[i] * b[i];
        return (float)dot;
    }

    static float[] Normalize(float[] v)
    {
        double sum = 0;
        for (int i = 0; i < v.Length; i++) sum += v[i] * v[i];
        double norm = Math.Sqrt(sum);
        if (norm < 1e-12) return v;
        var outVec = new float[v.Length];
        for (int i = 0; i < v.Length; i++) outVec[i] = (float)(v[i] / norm);
        return outVec;
    }
}
