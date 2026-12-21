using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SherpaOnnx;

namespace Lightning;

/// <summary>
/// Local + optional Groq Whisper speech recognizer backed by sherpa-onnx 2.0.4.
/// Pipeline:
/// 1. Neural Silero VAD (models/audio/silero_vad.onnx) cleanly segments human speech from fan/key/room noise.
/// 2. Neural GTCRN speech denoiser (models/audio/gtcrn_simple.onnx) strips laptop fan hum and room hiss.
/// 3. Final transcription uses Groq Whisper-large-v3-turbo (when GROQ_API_KEY or %LOCALAPPDATA%\Lightning\groq.key is set)
///    with custom vocabulary prompting, falling back seamlessly to 100% local English-only Parakeet TDT v2 (or v3/Kroko).
/// </summary>
public sealed class SherpaAsr : IDisposable
{
    static readonly object SharedGate = new();
    static readonly object DecodeGate = new();
    static readonly object DenoiseGate = new();
    static readonly Dictionary<string, OnlineRecognizer> SharedOnline = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, OfflineRecognizer> SharedOffline = new(StringComparer.OrdinalIgnoreCase);
    static OfflineSpeechDenoiser SharedDenoiser;
    static bool DenoiserChecked;

    static readonly HttpClient GroqHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(6) };
    static long groqCooldownUntil;

    const string GroqUrl = "https://api.groq.com/openai/v1/audio/transcriptions";
    const string GroqModel = "whisper-large-v3-turbo";
    // Empty default prompt prevents Whisper from echoing prompt words ("Brows, Notepad, Calculator") on quiet room noise.
    const string DefaultGroqPrompt = "";
    static string GroqPrompt
    {
        get
        {
            string custom = Environment.GetEnvironmentVariable("FEATHER_ASR_PROMPT");
            return !string.IsNullOrWhiteSpace(custom) ? custom.Trim() : DefaultGroqPrompt;
        }
    }

    public const int SampleRate = 16000;
    public const string DefaultModelFolderName = "sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06";
    public static readonly string ParakeetV2RelativePath = Path.Combine("parakeet", "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8");
    public static readonly string ParakeetModelRelativePath = Path.Combine("parakeet", "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8");

    const int MaxQueuedChunks = 160;
    const int DecodeQuantumSamples = 1600;       // 100 ms for streaming Kroko
    const int SileroWindowSamples = 512;         // 32 ms at 16 kHz (required by Silero VAD)
    const int PreRollCapacity = 7200;            // 450 ms fallback energy-VAD pre-roll
    const int MinSpeechSamples = 2240;           // 140 ms voiced minimum
    const int ShortCommandSilenceSamples = 5760; // 360 ms silence endpoint (matches Echo adaptive complete cutoff)
    const int EndpointSilenceSamples = 7680;     // 480 ms silence endpoint for quiet/longer speech
    const int PartialIntervalSamples = 12800;    // ~800 ms progressive partial cadence (saves heavy CPU while speaking)
    const int MinPartialSpeechSamples = 8000;    // 500 ms before first partial
    const int MaxUtteranceSamples = 10 * SampleRate;
    const int TailPadSamples = 2560;             // 160 ms zero tail for clean TDT final token

    struct QueuedAudio
    {
        public float[] Samples;
        public long Generation;
        public long EnqueuedTimestamp;
    }

    readonly object queueGate = new();
    readonly object engineGate = new();
    readonly object stateGate = new();
    readonly Queue<QueuedAudio> pending = new();
    readonly AutoResetEvent audioAvailable = new(false);
    readonly CancellationTokenSource lifetime = new();
    readonly OnlineRecognizer onlineRecognizer;
    readonly OfflineRecognizer offlineRecognizer;
    readonly OfflineSpeechDenoiser denoiser;
    readonly bool isOffline;
    readonly Task worker;
    OnlineStream onlineStream;
    VoiceActivityDetector sileroVad;
    long generation;
    long groqSeq;
    CancellationTokenSource groqCts;
    volatile bool disposed;
    string partial = "";
    int samplesSinceDecode;

    // Silero VAD framing buffer + Smart Turn continuation hold buffer
    readonly float[] vadFrame = new float[SileroWindowSamples];
    int vadFrameFill;
    bool sileroWasSpeaking;
    readonly List<float> activeSpeech = new(SampleRate * 4);
    readonly List<float> pendingTurn = new(SampleRate * 4);
    int pendingSilenceSamples;
    const int SmartTurnHoldSamples = 7680; // 480 ms max extra wait when Smart Turn says speaker paused mid-sentence
    const int SmartTurnMaxMergeSamples = SampleRate * 4; // 4.0 s max merged hold (prevents 6+ s stalls)
    const float SmartTurnEndThreshold = 0.50F;
    int sileroSamplesSincePartial;
    bool partialEmittedForUtterance;
    bool lastParakeetCorroborated;

    // Energy-VAD fallback state (used only if silero_vad.onnx is missing)
    readonly float[] preRoll = new float[PreRollCapacity];
    int preRollPos;
    int preRollCount;
    readonly List<float> utterance = new(SampleRate * 4);
    bool inUtterance;
    int onsetHits;
    int voicedSamples;
    int silenceSamples;
    int samplesSincePartial;
    int noiseInitCount;
    float uttMinRms = 1F;
    float uttMaxRms;
    double uttRmsSum;
    int uttRmsCount;

    long acceptedChunks;
    long acceptedSamples;
    long malformedChunks;
    long droppedChunks;
    long decodeIterations;
    long endpointCount;
    long emptyEndpointCount;
    long runtimeErrorCount;
    long speechActivityChunks;
    int queuedChunks;
    double lastFirstPartialMs = -1;
    double lastFinalMs = -1;
    double lastDecodeMs;
    double maxDecodeMs;

    public readonly struct Result
    {
        internal Result(string text, double firstPartialMs, double finalMs)
        {
            Text = text;
            Confidence = null;
            FirstPartialMs = firstPartialMs;
            FinalMs = finalMs;
        }

        public string Text { get; }
        public float? Confidence { get; }
        public bool IsEmpty => string.IsNullOrWhiteSpace(Text);
        public double FirstPartialMs { get; }
        public double FinalMs { get; }
    }

    public readonly struct MetricsSnapshot
    {
        internal MetricsSnapshot(SherpaAsr owner)
        {
            AcceptedChunks = owner.acceptedChunks;
            AcceptedSamples = owner.acceptedSamples;
            MalformedChunks = owner.malformedChunks;
            DroppedChunks = owner.droppedChunks;
            DecodeIterations = owner.decodeIterations;
            EndpointCount = owner.endpointCount;
            EmptyEndpointCount = owner.emptyEndpointCount;
            RuntimeErrorCount = owner.runtimeErrorCount;
            SpeechActivityChunks = owner.speechActivityChunks;
            FirstPartialMs = owner.lastFirstPartialMs;
            FinalMs = owner.lastFinalMs;
            LastDecodeMs = owner.lastDecodeMs;
            MaxDecodeMs = owner.maxDecodeMs;
            QueuedChunks = owner.queuedChunks;
            NoiseFloorRms = owner.noiseFloorRms;
        }

        public long AcceptedChunks { get; }
        public long AcceptedSamples { get; }
        public long MalformedChunks { get; }
        public long DroppedChunks { get; }
        public long DecodeIterations { get; }
        public long EndpointCount { get; }
        public long EmptyEndpointCount { get; }
        public long RuntimeErrorCount { get; }
        public long SpeechActivityChunks { get; }
        public int QueuedChunks { get; }
        public double FirstPartialMs { get; }
        public double FinalMs { get; }
        public double LastDecodeMs { get; }
        public double MaxDecodeMs { get; }
        public float NoiseFloorRms { get; }
    }

    public event Action<Result> PartialTextChanged;
    public event Action<Result> UtteranceFinalized;
    public event Action<string> Failed;

    public string ModelDirectory { get; }
    public string EngineName { get; }
    public bool UsingSileroVad => sileroVad != null;
    public bool UsingDenoiser => denoiser != null;
    public bool UsingGroq => !string.IsNullOrEmpty(ResolveGroqApiKey());
    public bool UsingEarlybird { get; }
    bool earlybirdStreamActive;
    string earlybirdLastPartial = "";
    public bool IsAvailable { get; private set; }
    public string LoadError { get; private set; } = "";

    public float SpeechActivityRmsThreshold = 0.0018F;

    public SherpaAsr(string modelDirectory = null, int numThreads = 2)
    {
        ModelDirectory = ResolveModelDirectory(modelDirectory);
        isOffline = IsParakeetDirectory(ModelDirectory);
        string baseName = !isOffline ? "kroko-streaming"
            : ModelDirectory.Contains("v2", StringComparison.OrdinalIgnoreCase) ? "parakeet-tdt-v2" : "parakeet-tdt-v3";

        if (isOffline)
        {
            OfflineRecognizer shared = GetOrCreateOfflineRecognizer(ModelDirectory, numThreads, out string loadError);
            if (shared == null)
            {
                EngineName = baseName;
                IsAvailable = false;
                LoadError = loadError;
                return;
            }
            offlineRecognizer = shared;
            // Real-mic benchmark on this laptop proved Adaptive Energy VAD (450 ms pre-roll, 8x gain cap)
            // + raw 85 Hz high-passed Parakeet v2 scored 24/25 words (0.04 WER) in 70-226 ms, whereas
            // Silero clipped quiet speech onsets and GTCRN degraded accuracy. Keep both opt-in via env vars.
            bool wantSilero = Environment.GetEnvironmentVariable("FEATHER_SILERO_VAD") != "0";
            bool wantGtcrn = Environment.GetEnvironmentVariable("FEATHER_GTCRN") == "1";
            denoiser = wantGtcrn ? GetOrCreateDenoiser() : null;
            sileroVad = wantSilero ? CreateSileroVad() : null;
            UsingEarlybird = Environment.GetEnvironmentVariable("FEATHER_EARLYBIRD") == "1" && Earlybird.EarlybirdLocalStt.IsAvailableOnDisk();
            if (UsingEarlybird)
            {
                Earlybird.EarlybirdLocalStt.Shared.SetCommandActive(true);
                _ = Task.Run(async () =>
                {
                    var swEb = Stopwatch.StartNew();
                    bool okEb = await Earlybird.EarlybirdLocalStt.Shared.WarmLoadAsync().ConfigureAwait(false);
                    Program.Log($"Earlybird-29M loaded={okEb} in {swEb.ElapsedMilliseconds} ms from {Earlybird.EarlybirdLocalStt.ResolveModelDirectory()}");
                });
            }
            EngineName = baseName
                + (sileroVad != null ? "+silero" : "")
                + (denoiser != null ? "+gtcrn" : "")
                + (UsingEarlybird ? "+earlybird" : "")
                + (WhisperServer.IsAvailable ? "+whisper-local" : "")
                + (Environment.GetEnvironmentVariable("FEATHER_GROQ") == "1" && UsingGroq ? "+groq" : "");
            IsAvailable = true;
            worker = Task.Run(WorkerLoop);
            return;
        }

        EngineName = baseName;
        OnlineRecognizer sharedOnline = GetOrCreateOnlineRecognizer(ModelDirectory, Math.Min(numThreads, 2), out string onlineError);
        if (sharedOnline == null)
        {
            IsAvailable = false;
            LoadError = onlineError;
            return;
        }
        onlineRecognizer = sharedOnline;
        try
        {
            onlineStream = onlineRecognizer.CreateStream();
            IsAvailable = true;
            worker = Task.Run(WorkerLoop);
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            LoadError = ex.GetBaseException().Message;
        }
    }

    public static bool Prewarm(string modelDirectory = null, int numThreads = 4)
    {
        string directory = ResolveModelDirectory(modelDirectory);
        if (IsParakeetDirectory(directory))
        {
            return GetOrCreateOfflineRecognizer(directory, numThreads, out _) != null;
        }
        return GetOrCreateOnlineRecognizer(directory, Math.Min(numThreads, 2), out _) != null;
    }

    static bool IsParakeetDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return false;
        return File.Exists(Path.Combine(directory, "encoder.int8.onnx")) ||
               File.Exists(Path.Combine(directory, "bpe.vocab"));
    }

    static string FindAudioAsset(string fileName)
    {
        string dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(dir); depth++)
        {
            string candidate = Path.GetFullPath(Path.Combine(dir, "models", "audio", fileName));
            if (File.Exists(candidate) && new FileInfo(candidate).Length > 0) return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    static VoiceActivityDetector CreateSileroVad()
    {
        string path = FindAudioAsset("silero_vad.onnx");
        if (path == null) return null;
        try
        {
            var cfg = new VadModelConfig();
            float vadThreshold = 0.58F;
            if (float.TryParse(Environment.GetEnvironmentVariable("FEATHER_VAD_THRESHOLD"), out float customThr))
                vadThreshold = Math.Clamp(customThr, 0.30F, 0.85F);
            cfg.SileroVad.Model = path;
            cfg.SileroVad.Threshold = vadThreshold;
            cfg.SileroVad.MinSilenceDuration = SmartTurnGate.IsAvailable ? 0.25F : 0.34F;
            cfg.SileroVad.MinSpeechDuration = 0.14F;
            cfg.SileroVad.WindowSize = SileroWindowSamples;
            cfg.SileroVad.MaxSpeechDuration = 4.0F;
            cfg.SampleRate = SampleRate;
            cfg.NumThreads = 1;
            cfg.Provider = "cpu";
            cfg.Debug = 0;
            return new VoiceActivityDetector(cfg, 30.0F);
        }
        catch (Exception ex)
        {
            Program.Log("Silero VAD init failed (falling back to energy VAD): " + ex.GetBaseException().Message);
            return null;
        }
    }

    static OfflineSpeechDenoiser GetOrCreateDenoiser()
    {
        lock (SharedGate)
        {
            if (DenoiserChecked) return SharedDenoiser;
            DenoiserChecked = true;
            string path = FindAudioAsset("gtcrn_simple.onnx");
            if (path == null) return null;
            try
            {
                var cfg = new OfflineSpeechDenoiserConfig();
                cfg.Model.Gtcrn.Model = path;
                cfg.Model.NumThreads = 2;
                cfg.Model.Provider = "cpu";
                cfg.Model.Debug = 0;
                SharedDenoiser = new OfflineSpeechDenoiser(cfg);
                Program.Log("SherpaAsr loaded GTCRN neural speech denoiser from " + path);
            }
            catch (Exception ex)
            {
                Program.Log("GTCRN denoiser load failed: " + ex.GetBaseException().Message);
                SharedDenoiser = null;
            }
            return SharedDenoiser;
        }
    }

    static OfflineRecognizer GetOrCreateOfflineRecognizer(string modelDirectory, int numThreads, out string loadError)
    {
        lock (SharedGate)
        {
            int threads = Math.Clamp(numThreads, 1, Math.Max(1, Math.Min(8, Environment.ProcessorCount)));
            string key = modelDirectory + "|" + threads;
            if (SharedOffline.TryGetValue(key, out OfflineRecognizer existing))
            {
                loadError = "";
                return existing;
            }
            try
            {
                string encoder = FirstExistingModelFile(modelDirectory, "encoder.int8.onnx", "encoder.onnx");
                string decoder = FirstExistingModelFile(modelDirectory, "decoder.int8.onnx", "decoder.onnx");
                string joiner = FirstExistingModelFile(modelDirectory, "joiner.int8.onnx", "joiner.onnx");
                string tokens = RequiredModelFile(modelDirectory, "tokens.txt");

                var config = new OfflineRecognizerConfig();
                config.FeatConfig.SampleRate = SampleRate;
                config.FeatConfig.FeatureDim = 80;
                config.ModelConfig.Transducer.Encoder = encoder;
                config.ModelConfig.Transducer.Decoder = decoder;
                config.ModelConfig.Transducer.Joiner = joiner;
                config.ModelConfig.Tokens = tokens;
                config.ModelConfig.ModelType = "nemo_transducer";
                config.ModelConfig.Provider = "cpu";
                config.ModelConfig.NumThreads = threads;
                config.ModelConfig.Debug = 0;
                config.DecodingMethod = "greedy_search";

                var sw = Stopwatch.StartNew();
                var created = new OfflineRecognizer(config);
                SharedOffline[key] = created;
                string tag = modelDirectory.Contains("v2", StringComparison.OrdinalIgnoreCase) ? "parakeet-tdt-v2" : "parakeet-tdt-v3";
                Program.Log($"SherpaAsr loaded {tag} ({threads}t) in {sw.ElapsedMilliseconds} ms from {modelDirectory}");
                loadError = "";
                return created;
            }
            catch (Exception ex)
            {
                loadError = ex.GetBaseException().Message;
                Program.Log("SherpaAsr parakeet load failed: " + loadError);
                return null;
            }
        }
    }

    static OnlineRecognizer GetOrCreateOnlineRecognizer(string modelDirectory, int numThreads, out string loadError)
    {
        lock (SharedGate)
        {
            int threads = Math.Clamp(numThreads, 1, Math.Max(1, Environment.ProcessorCount));
            string key = modelDirectory + "|" + threads;
            if (SharedOnline.TryGetValue(key, out OnlineRecognizer existing))
            {
                loadError = "";
                return existing;
            }
            try
            {
                string encoder = RequiredModelFile(modelDirectory, "encoder.onnx");
                string decoder = RequiredModelFile(modelDirectory, "decoder.onnx");
                string joiner = RequiredModelFile(modelDirectory, "joiner.onnx");
                string tokens = RequiredModelFile(modelDirectory, "tokens.txt");

                var config = new OnlineRecognizerConfig();
                config.FeatConfig.SampleRate = SampleRate;
                config.FeatConfig.FeatureDim = 80;
                config.ModelConfig.Transducer.Encoder = encoder;
                config.ModelConfig.Transducer.Decoder = decoder;
                config.ModelConfig.Transducer.Joiner = joiner;
                config.ModelConfig.Tokens = tokens;
                config.ModelConfig.Provider = "cpu";
                config.ModelConfig.NumThreads = threads;
                config.ModelConfig.Debug = 0;
                config.DecodingMethod = "greedy_search";
                config.MaxActivePaths = 4;
                config.EnableEndpoint = 1;
                config.Rule1MinTrailingSilence = 2.0F;
                config.Rule2MinTrailingSilence = 0.85F;
                config.Rule3MinUtteranceLength = 20.0F;

                var created = new OnlineRecognizer(config);
                SharedOnline[key] = created;
                Program.Log($"SherpaAsr loaded kroko-streaming ({threads}t) from {modelDirectory}");
                loadError = "";
                return created;
            }
            catch (Exception ex)
            {
                loadError = ex.GetBaseException().Message;
                return null;
            }
        }
    }

    public static string ResolveModelDirectory(string modelDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(modelDirectory)) return Path.GetFullPath(modelDirectory);
        if (Environment.GetEnvironmentVariable("FEATHER_PARAKEET_V3") == "1")
        {
            string v3Forced = FindModelsSubdir(ParakeetModelRelativePath);
            if (v3Forced != null) return v3Forced;
        }
        string parakeetV2 = FindModelsSubdir(ParakeetV2RelativePath);
        if (parakeetV2 != null) return parakeetV2;
        string parakeetV3 = FindModelsSubdir(ParakeetModelRelativePath);
        if (parakeetV3 != null) return parakeetV3;
        string kroko = FindModelsSubdir(DefaultModelFolderName);
        if (kroko != null) return kroko;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "models", DefaultModelFolderName));
    }

    static string FindModelsSubdir(string relativeUnderModels)
    {
        string dir = AppContext.BaseDirectory;
        for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(dir); depth++)
        {
            string candidate = Path.GetFullPath(Path.Combine(dir, "models", relativeUnderModels));
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "tokens.txt")))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    static string FirstExistingModelFile(string directory, params string[] names)
    {
        foreach (string name in names)
        {
            string path = Path.Combine(directory, name);
            if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
        }
        return RequiredModelFile(directory, names[0]);
    }

    static string RequiredModelFile(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        if (!File.Exists(path)) throw new FileNotFoundException("sherpa-onnx model file is missing: " + path, path);
        if (new FileInfo(path).Length == 0) throw new InvalidDataException("sherpa-onnx model file is empty: " + path);
        return path;
    }

    public bool AcceptPcm16(byte[] pcm) => AcceptPcm16(pcm, pcm?.Length ?? 0);

    public bool AcceptPcm16(byte[] pcm, int count)
    {
        if (pcm == null || count < 0 || count > pcm.Length)
        {
            MarkMalformed();
            return false;
        }
        return AcceptPcm16(pcm.AsSpan(0, count));
    }

    public bool AcceptPcm16(ReadOnlySpan<byte> pcm)
    {
        if ((pcm.Length & 1) != 0) MarkMalformed();
        int sampleCount = pcm.Length / 2;
        if (sampleCount == 0) return true;
        var samples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            short value = unchecked((short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8)));
            samples[i] = value / 32768F;
        }
        return AcceptFloat32(samples);
    }

    public bool AcceptFloat32(float[] samples) => AcceptFloat32(samples, samples?.Length ?? 0);

    public bool AcceptFloat32(float[] samples, int count)
    {
        if (samples == null || count < 0 || count > samples.Length)
        {
            MarkMalformed();
            return false;
        }
        return AcceptFloat32(samples.AsSpan(0, count));
    }

    public bool AcceptFloat32(ReadOnlySpan<float> input)
    {
        if (input.Length == 0) return true;
        var samples = new float[input.Length];
        bool malformed = false;
        for (int i = 0; i < input.Length; i++)
        {
            float value = input[i];
            if (!float.IsFinite(value)) { malformed = true; value = 0; }
            else if (value > 1F) { malformed = true; value = 1F; }
            else if (value < -1F) { malformed = true; value = -1F; }
            samples[i] = value;
        }
        if (malformed) MarkMalformed();
        return QueueSamples(samples);
    }

    void MarkMalformed()
    {
        lock (stateGate) malformedChunks++;
    }

    bool QueueSamples(float[] samples)
    {
        if (disposed || !IsAvailable) return false;
        var item = new QueuedAudio
        {
            Samples = samples,
            Generation = Interlocked.Read(ref generation),
            EnqueuedTimestamp = Stopwatch.GetTimestamp()
        };
        lock (queueGate)
        {
            if (pending.Count >= MaxQueuedChunks)
            {
                pending.Dequeue();
                lock (stateGate) droppedChunks++;
            }
            pending.Enqueue(item);
            queuedChunks = pending.Count;
        }
        lock (stateGate)
        {
            acceptedChunks++;
            acceptedSamples += samples.Length;
        }
        audioAvailable.Set();
        return true;
    }

    bool TryDequeue(out QueuedAudio item)
    {
        long current = Interlocked.Read(ref generation);
        lock (queueGate)
        {
            while (pending.Count != 0)
            {
                item = pending.Dequeue();
                if (item.Generation == current)
                {
                    queuedChunks = pending.Count;
                    return true;
                }
            }
            queuedChunks = pending.Count;
        }
        item = default;
        return false;
    }

    void WorkerLoop()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                if (!TryDequeue(out QueuedAudio item))
                {
                    try { audioAvailable.WaitOne(100); } catch (ObjectDisposedException) { return; }
                    continue;
                }
                Process(item);
            }
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            if (!disposed) RaiseFailed("sherpa worker stopped: " + ex.GetBaseException().Message);
        }
    }

    void Process(QueuedAudio item)
    {
        var partialsToRaise = new List<Result>();
        var finalsToRaise = new List<Result>();
        string failure = null;
        long itemGeneration = item.Generation;

        lock (engineGate)
        {
            if (disposed || !IsAvailable || lifetime.IsCancellationRequested) return;
            if (itemGeneration != Interlocked.Read(ref generation)) return;
            try
            {
                float rms = Rms(item.Samples);
                long chunkEnd = item.EnqueuedTimestamp;
                long chunkStart = chunkEnd - item.Samples.Length * Stopwatch.Frequency / SampleRate;
                if (isOffline)
                {
                    if (sileroVad != null)
                        ProcessSileroOffline(item.Samples, chunkStart, chunkEnd, partialsToRaise, finalsToRaise);
                    else
                        ProcessEnergyOffline(item.Samples, rms, chunkStart, chunkEnd, partialsToRaise, finalsToRaise);
                }
                else
                {
                    UpdateSpeechActivity(rms, chunkStart, chunkEnd);
                    onlineStream.AcceptWaveform(SampleRate, item.Samples);
                    samplesSinceDecode += item.Samples.Length;
                    if (samplesSinceDecode >= DecodeQuantumSamples)
                    {
                        samplesSinceDecode = 0;
                        DecodeOnlineAndEndpoint(partialsToRaise, finalsToRaise);
                    }
                }
            }
            catch (Exception ex)
            {
                lock (stateGate) runtimeErrorCount++;
                failure = ex.GetBaseException().Message;
            }
        }

        if (itemGeneration == Interlocked.Read(ref generation))
        {
            foreach (var p in partialsToRaise) Raise(PartialTextChanged, p);
            foreach (var f in finalsToRaise) Raise(UtteranceFinalized, f);
        }
        if (failure != null) RaiseFailed(failure);
    }

    // ---------- Neural Silero VAD + GTCRN Denoiser + Groq/Parakeet path ----------

    void ProcessSileroOffline(float[] samples, long chunkStart, long chunkEnd, List<Result> partials, List<Result> finals)
    {
        int offset = 0;
        while (offset < samples.Length)
        {
            int take = Math.Min(SileroWindowSamples - vadFrameFill, samples.Length - offset);
            Array.Copy(samples, offset, vadFrame, vadFrameFill, take);
            vadFrameFill += take;
            offset += take;
            if (vadFrameFill < SileroWindowSamples) break;

            vadFrameFill = 0;
            sileroVad.AcceptWaveform(vadFrame);
            bool detected = sileroVad.IsSpeechDetected();

            if (detected)
            {
                if (!sileroWasSpeaking)
                {
                    sileroWasSpeaking = true;
                    activeSpeech.Clear();
                    if (pendingTurn.Count > 0)
                    {
                        activeSpeech.AddRange(pendingTurn);
                        pendingTurn.Clear();
                        pendingSilenceSamples = 0;
                    }
                    else
                    {
                        CopyPreRollTo(activeSpeech);
                    }
                    sileroSamplesSincePartial = 0;
                    partial = "";
                    partialEmittedForUtterance = false;
                    earlybirdLastPartial = "";
                    if (UsingEarlybird && Earlybird.EarlybirdLocalStt.Shared.IsLoadedInRam)
                    {
                        earlybirdStreamActive = Earlybird.EarlybirdLocalStt.Shared.StartStream(
                            (ulong)Math.Max(1, Interlocked.Read(ref generation)),
                            upd =>
                            {
                                string ebTxt = (upd?.Text ?? "").Trim();
                                if (ebTxt.Length == 0 || ebTxt == earlybirdLastPartial || disposed) return;
                                earlybirdLastPartial = ebTxt;
                                partial = ebTxt;
                                partialEmittedForUtterance = true;
                                Raise(PartialTextChanged, new Result(ebTxt, -1, -1));
                            });
                    }
                    else earlybirdStreamActive = false;
                    lock (stateGate)
                    {
                        firstSpeechTimestamp = chunkStart;
                        firstPartialReported = false;
                        currentFirstPartialMs = -1;
                    }
                }
                AppendSamples(activeSpeech, vadFrame);
                if (earlybirdStreamActive) Earlybird.EarlybirdLocalStt.Shared.FeedFloat16k(vadFrame);
                sileroSamplesSincePartial += SileroWindowSamples;
                lock (stateGate)
                {
                    speechActivityChunks++;
                    lastSpeechTimestamp = chunkEnd;
                }
                if (activeSpeech.Count >= MinPartialSpeechSamples &&
                    sileroSamplesSincePartial >= PartialIntervalSamples &&
                    activeSpeech.Count <= SampleRate * 9 / 2)
                {
                    sileroSamplesSincePartial = 0;
                    float[] partialBuf = activeSpeech.ToArray();
                    if (!HasSpeechEnergy(partialBuf, out _, out _)) continue;
                    // Speculatively warm WorldState + UIA + Swooplet once real speech reaches >= 240 ms.
                    if (partialBuf.Length >= SampleRate * 6 / 25) SpeculativeCache.TriggerWarmSnapshot();
                    if (earlybirdStreamActive) continue;
                    string draft = DecodeFinalOrPartial(partialBuf, allowCloud: false);
                    if (draft.Length > 0 && draft != partial)
                    {
                        long now = Stopwatch.GetTimestamp();
                        double firstMs;
                        lock (stateGate)
                        {
                            if (!firstPartialReported)
                            {
                                firstPartialReported = true;
                                currentFirstPartialMs = firstSpeechTimestamp >= 0 ? ElapsedMs(firstSpeechTimestamp, now) : -1;
                                lastFirstPartialMs = currentFirstPartialMs;
                            }
                            firstMs = currentFirstPartialMs;
                        }
                        partial = draft;
                        partialEmittedForUtterance = true;
                        partials.Add(new Result(draft, firstMs, -1));
                    }
                }
            }
            else
            {
                lock (stateGate)
                {
                    float frameRms = Rms(vadFrame);
                    if (frameRms < 0.015F) AdaptNoiseFloorLocked(frameRms);
                }
                PushPreRoll(vadFrame);
                if (pendingTurn.Count > 0 && !sileroWasSpeaking)
                {
                    pendingSilenceSamples += SileroWindowSamples;
                    if (pendingSilenceSamples >= SmartTurnHoldSamples)
                    {
                        float[] flushSeg = pendingTurn.ToArray();
                        pendingTurn.Clear();
                        pendingSilenceSamples = 0;
                        EmitFinalizedSegment(flushSeg, partial, partials, finals);
                    }
                }
            }

            while (!sileroVad.IsEmpty())
            {
                float[] segmentSamples;
                try
                {
                    var seg = sileroVad.Front();
                    segmentSamples = seg.Samples;
                }
                finally
                {
                    sileroVad.Pop();
                }

                // Merge with any held mid-sentence continuation segment.
                float[] combined = segmentSamples;
                if (pendingTurn.Count > 0 && segmentSamples != null && segmentSamples.Length > 0)
                {
                    var merged = new float[pendingTurn.Count + segmentSamples.Length];
                    pendingTurn.CopyTo(0, merged, 0, pendingTurn.Count);
                    Array.Copy(segmentSamples, 0, merged, pendingTurn.Count, segmentSamples.Length);
                    pendingTurn.Clear();
                    pendingSilenceSamples = 0;
                    combined = merged;
                }

                // Drop ultra-quiet noise pops BEFORE SmartTurn / Parakeet / Whisper (kills idle CPU + hallucinated holds).
                float segAvg = 0F, segPeak = 0F;
                if (combined == null || combined.Length < MinSpeechSamples || !HasSpeechEnergy(combined, out segAvg, out segPeak))
                {
                    if (combined != null && combined.Length >= MinSpeechSamples)
                        Program.Log($"SNR skipped quiet seg rms={segAvg:0.0000} peak={segPeak:0.0000} floor={noiseFloorRms:0.0000}");
                    if (earlybirdStreamActive) { earlybirdStreamActive = false; earlybirdLastPartial = ""; try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { } }
                    sileroWasSpeaking = false;
                    activeSpeech.Clear();
                    sileroSamplesSincePartial = 0;
                    partial = "";
                    partialEmittedForUtterance = false;
                    continue;
                }

                // Smart Turn v3.2 semantic endpoint check (~12-16 ms CPU):
                // Hold mid-sentence pauses up to 720 ms instead of cutting users off.
                bool canHold = SmartTurnGate.IsAvailable &&
                               combined.Length >= SampleRate / 2 &&
                               combined.Length < SmartTurnMaxMergeSamples &&
                               !(!string.IsNullOrWhiteSpace(partial) && IsInstantExactCommand(partial, Actions.MatchesKnownAppName));
                if (canHold)
                {
                    float endProb = SmartTurnGate.PredictEndProbability(combined);
                    bool incompleteClause = !string.IsNullOrWhiteSpace(partial) && EndsWithIncompleteClause(partial);
                    if (endProb < SmartTurnEndThreshold || incompleteClause)
                    {
                        pendingTurn.AddRange(combined);
                        pendingSilenceSamples = 0;
                        sileroWasSpeaking = false;
                        activeSpeech.Clear();
                        sileroSamplesSincePartial = 0;
                        Program.Log($"SmartTurn hold ({combined.Length / (float)SampleRate:0.00}s, endProb={endProb:0.000}{(incompleteClause ? ", incomplete" : "")})");
                        continue;
                    }
                    Program.Log($"SmartTurn commit ({combined.Length / (float)SampleRate:0.00}s, endProb={endProb:0.000})");
                }

                EmitFinalizedSegment(combined, partial, partials, finals);
                sileroWasSpeaking = false;
                activeSpeech.Clear();
                sileroSamplesSincePartial = 0;
                partial = "";
                partialEmittedForUtterance = false;
            }
        }
    }

    void EmitFinalizedSegment(float[] segmentSamples, string parakeetDraft, List<Result> partials, List<Result> finals)
    {
        if (segmentSamples != null && segmentSamples.Length >= MinSpeechSamples && UsingEarlybird && !WhisperServer.IsAvailable)
        {
            if (TryDispatchEarlybirdHybrid(segmentSamples, parakeetDraft, partialEmittedForUtterance))
            {
                earlybirdStreamActive = false;
                partialEmittedForUtterance = false;
                return;
            }
        }
        earlybirdStreamActive = false;
        if (segmentSamples != null && segmentSamples.Length >= MinSpeechSamples &&
            !WhisperServer.IsAvailable && Environment.GetEnvironmentVariable("FEATHER_GROQ") == "1" &&
            !string.IsNullOrEmpty(ResolveGroqApiKey()))
        {
            if (TryDispatchGroqAsync(segmentSamples, parakeetDraft, partialEmittedForUtterance))
            {
                partialEmittedForUtterance = false;
                return;
            }
        }
        string finalText = segmentSamples != null && segmentSamples.Length >= MinSpeechSamples
            ? DecodeFinalOrPartial(segmentSamples, allowCloud: true, lastParakeet: parakeetDraft)
            : "";

        long endNow = Stopwatch.GetTimestamp();
        double finalFirstMs, finalLatencyMs = -1;
        lock (stateGate)
        {
            endpointCount++;
            if (lastSpeechTimestamp >= 0) finalLatencyMs = ElapsedMs(lastSpeechTimestamp, endNow);
            if (finalText.Length > 0)
            {
                if (!firstPartialReported)
                {
                    firstPartialReported = true;
                    currentFirstPartialMs = firstSpeechTimestamp >= 0 ? ElapsedMs(firstSpeechTimestamp, endNow) : -1;
                    lastFirstPartialMs = currentFirstPartialMs;
                }
                lastFinalMs = finalLatencyMs;
            }
            else
            {
                emptyEndpointCount++;
            }
            finalFirstMs = currentFirstPartialMs;
            firstSpeechTimestamp = -1;
            lastSpeechTimestamp = -1;
            firstPartialReported = false;
            currentFirstPartialMs = -1;
        }

        if (finalText.Length > 0)
        {
            int wc = finalText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            StageTimingRecorder.Shared.BeginTurn("voice", wc);
            StageTimingRecorder.Shared.Mark(TimingStage.Commit);
            StageTimingRecorder.Shared.Mark(TimingStage.SttDone, WhisperServer.IsAvailable ? "whisper-local" : "parakeet", wc);
            if (!partialEmittedForUtterance)
                partials.Add(new Result(finalText, finalFirstMs, -1));
            finals.Add(new Result(finalText, finalFirstMs, finalLatencyMs));
        }
        partialEmittedForUtterance = false;
    }

    bool TryDispatchGroqAsync(float[] rawSamples, string parakeetDraft, bool partialAlreadyEmitted)
    {
        if (!HasSpeechEnergy(rawSamples, out float rawAvgGate, out float rawPeakGate))
        {
            Program.Log($"SNR skipped final rms={rawAvgGate:0.0000} peak={rawPeakGate:0.0000} floor={noiseFloorRms:0.0000}");
            return true;
        }
        bool hasWakeOverride = !string.IsNullOrWhiteSpace(parakeetDraft) &&
            System.Text.RegularExpressions.Regex.IsMatch(parakeetDraft, @"\b(?:feather|lightning|stop|pause|mute|quiet|shut\s+up|volume|cancel)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!SpeakerGate.IsEnrolled && !hasWakeOverride &&
            EchoMonitor.IsLikelyAcousticBleed(rawSamples, rawAvgGate, rawPeakGate, Environment.TickCount64))
            return true;
        if (rawSamples.Length >= SampleRate)
            LastUtteranceAudio = (float[])rawSamples.Clone();
        if (SpeakerGate.IsEnrolled && !SpeakerGate.ShouldAccept(rawSamples))
            return true;
        float[] prepared = PrepareAudio(rawSamples);
        if (prepared == null) return true;

        // Instant 0 ms Parakeet fast path for crisp known commands.
        if (!string.IsNullOrWhiteSpace(parakeetDraft) && rawAvgGate >= 0.008F &&
            IsInstantExactCommand(parakeetDraft, Actions.MatchesKnownAppName))
        {
            string fast = parakeetDraft.Trim();
            lastParakeetCorroborated = true;
            Program.Log($"Parakeet fast (0 ms): '{fast}' rms={rawAvgGate:0.0000}");
            EmitAsyncFinal(fast, "parakeet-fast", partialAlreadyEmitted, firstSpeechTimestamp, lastSpeechTimestamp, firstPartialReported, currentFirstPartialMs);
            ResetTurnTimestamps();
            return true;
        }

        float floorSnap = noiseFloorRms;
        float adaptiveQuiet = Math.Clamp(Math.Max(0.0028F, floorSnap * 4.0F), 0.0028F, 0.010F);
        if (rawAvgGate < adaptiveQuiet && string.IsNullOrWhiteSpace(parakeetDraft))
        {
            Program.Log($"Groq Whisper skipped quiet uncorroborated rms={rawAvgGate:0.0000} floor={floorSnap:0.0000}");
            lock (stateGate) emptyEndpointCount++;
            ResetTurnTimestamps();
            return true;
        }

        string groqKey = ResolveGroqApiKey();
        if (string.IsNullOrEmpty(groqKey)) return false;

        long gen = Interlocked.Read(ref generation);
        long seq = Interlocked.Increment(ref groqSeq);
        long firstTs = firstSpeechTimestamp, lastTs = lastSpeechTimestamp;
        bool firstRep = firstPartialReported;
        double firstMsSnap = currentFirstPartialMs;
        ResetTurnTimestamps();

        CancellationTokenSource oldCts;
        CancellationTokenSource reqCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        lock (stateGate)
        {
            oldCts = groqCts;
            groqCts = reqCts;
        }
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }

        _ = Task.Run(async () =>
        {
            long sw0 = Stopwatch.GetTimestamp();
            string backend = "groq";
            try
            {
                StageTimingRecorder.Shared.BeginTurn("voice", 0);
                StageTimingRecorder.Shared.Mark(TimingStage.Commit);
                // Overlap CPU Parakeet corroboration with Groq HTTP when no live partial was captured (0 ms extra latency).
                Task<string> pTask = string.IsNullOrWhiteSpace(parakeetDraft) && offlineRecognizer != null
                    ? Task.Run(() => DecodeOfflineParakeet(prepared))
                    : Task.FromResult(parakeetDraft ?? "");
                string cloudText = await TryTranscribeGroqAsync(prepared, groqKey, reqCts.Token).ConfigureAwait(false);
                if (reqCts.IsCancellationRequested || gen != Interlocked.Read(ref generation) || seq != Volatile.Read(ref groqSeq))
                    return;
                string pText = await pTask.ConfigureAwait(false);
                if (reqCts.IsCancellationRequested || gen != Interlocked.Read(ref generation) || seq != Volatile.Read(ref groqSeq))
                    return;

                string finalText;
                if (!string.IsNullOrEmpty(cloudText))
                {
                    double ms = ElapsedMs(sw0, Stopwatch.GetTimestamp());
                    lock (stateGate)
                    {
                        decodeIterations++;
                        lastDecodeMs = ms;
                        if (ms > maxDecodeMs) maxDecodeMs = ms;
                    }
                    lastParakeetCorroborated = !string.IsNullOrWhiteSpace(pText) && TranscriptsAgree(cloudText, pText);
                    bool quietUncorroborated = rawAvgGate < 0.0085F && string.IsNullOrWhiteSpace(pText);
                    finalText = quietUncorroborated ? "" : FuseTranscripts(cloudText, pText, Actions.MatchesKnownAppName);
                    Program.Log($"Groq Whisper ({ms:0} ms): '{cloudText}' | parakeet='{pText}' rms={rawAvgGate:0.0000} -> '{finalText}'");
                }
                else
                {
                    backend = "parakeet-fallback";
                    finalText = pText ?? "";
                }
                EmitAsyncFinal(finalText, backend, partialAlreadyEmitted, firstTs, lastTs, firstRep, firstMsSnap);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Program.Log("Groq async fallback: " + ex.Message);
            }
        });
        return true;
    }

    void ResetTurnTimestamps()
    {
        lock (stateGate)
        {
            endpointCount++;
            firstSpeechTimestamp = -1;
            lastSpeechTimestamp = -1;
            firstPartialReported = false;
            currentFirstPartialMs = -1;
        }
    }

    void EmitAsyncFinal(string finalText, string backend, bool partialAlreadyEmitted, long firstTs, long lastTs, bool firstRep, double firstMsSnap)
    {
        long endNow = Stopwatch.GetTimestamp();
        double finalLatencyMs = lastTs >= 0 ? ElapsedMs(lastTs, endNow) : -1;
        double finalFirstMs = firstMsSnap;
        lock (stateGate)
        {
            if (finalText.Length > 0)
            {
                if (!firstRep)
                {
                    finalFirstMs = firstTs >= 0 ? ElapsedMs(firstTs, endNow) : -1;
                    lastFirstPartialMs = finalFirstMs;
                }
                lastFinalMs = finalLatencyMs;
            }
            else emptyEndpointCount++;
        }
        if (finalText.Length == 0) return;
        int wc = finalText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        StageTimingRecorder.Shared.Mark(TimingStage.SttDone, backend, wc);
        if (!partialAlreadyEmitted) Raise(PartialTextChanged, new Result(finalText, finalFirstMs, -1));
        Raise(UtteranceFinalized, new Result(finalText, finalFirstMs, finalLatencyMs));
    }

    bool TryDispatchEarlybirdHybrid(float[] rawSamples, string draft, bool partialAlreadyEmitted)
    {
        if (!HasSpeechEnergy(rawSamples, out float rawAvgGate, out float rawPeakGate))
        {
            if (earlybirdStreamActive) Earlybird.EarlybirdLocalStt.Shared.ResetStream();
            Program.Log($"SNR skipped final rms={rawAvgGate:0.0000} peak={rawPeakGate:0.0000} floor={noiseFloorRms:0.0000}");
            return true;
        }
        bool hasWakeOverride = !string.IsNullOrWhiteSpace(draft) &&
            System.Text.RegularExpressions.Regex.IsMatch(draft, @"\b(?:feather|lightning|stop|pause|mute|quiet|shut\s+up|volume|cancel)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!SpeakerGate.IsEnrolled && !hasWakeOverride &&
            EchoMonitor.IsLikelyAcousticBleed(rawSamples, rawAvgGate, rawPeakGate, Environment.TickCount64))
        {
            if (earlybirdStreamActive) Earlybird.EarlybirdLocalStt.Shared.ResetStream();
            return true;
        }
        if (rawSamples.Length >= SampleRate)
            LastUtteranceAudio = (float[])rawSamples.Clone();
        if (SpeakerGate.IsEnrolled && !SpeakerGate.ShouldAccept(rawSamples))
        {
            if (earlybirdStreamActive) Earlybird.EarlybirdLocalStt.Shared.ResetStream();
            return true;
        }
        float[] prepared = PrepareAudio(rawSamples);
        if (prepared == null)
        {
            if (earlybirdStreamActive) Earlybird.EarlybirdLocalStt.Shared.ResetStream();
            return true;
        }

        long gen = Interlocked.Read(ref generation);
        long firstTs = firstSpeechTimestamp, lastTs = lastSpeechTimestamp;
        bool firstRep = firstPartialReported;
        double firstMsSnap = currentFirstPartialMs;
        bool hadStream = earlybirdStreamActive;
        string ebPartialSnap = earlybirdLastPartial;
        earlybirdLastPartial = "";
        ResetTurnTimestamps();

        _ = Task.Run(async () =>
        {
            try
            {
                long sw0 = Stopwatch.GetTimestamp();
                string ebText = ebPartialSnap;
                float ebConf = 0f;
                if (hadStream && Earlybird.EarlybirdLocalStt.Shared.IsLoadedInRam)
                {
                    using var ebCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    ebCts.CancelAfter(1200);
                    var upd = await Earlybird.EarlybirdLocalStt.Shared.FinishCurrentUtteranceAsync(ebCts.Token).ConfigureAwait(false);
                    if (upd != null && !string.IsNullOrWhiteSpace(upd.Text))
                    {
                        ebText = CleanTranscript(upd.Text);
                        ebConf = upd.MinWordConfidence;
                    }
                }
                double ebMs = ElapsedMs(sw0, Stopwatch.GetTimestamp());
                if (gen != Interlocked.Read(ref generation)) return;

                // Ultra-fast Earlybird-only path for exact trivial commands when near-certain (>= 0.96).
                if (ebText.Length > 0 && ebConf >= Earlybird.EarlybirdLocalStt.HighConfidenceThreshold &&
                    IsInstantExactCommand(ebText, Actions.MatchesKnownAppName))
                {
                    Program.Log($"Earlybird fast ({ebMs:0} ms, conf={ebConf:0.00}): '{ebText}' rms={rawAvgGate:0.0000}");
                    EmitAsyncFinal(ebText, "earlybird-fast", partialAlreadyEmitted, firstTs, lastTs, firstRep, firstMsSnap);
                    return;
                }

                // Refine with English-only Parakeet TDT v2 for high accuracy; fall back to confident Earlybird if Parakeet misses.
                long p0 = Stopwatch.GetTimestamp();
                string pText = DecodeOfflineParakeet(prepared);
                double pMs = ElapsedMs(p0, Stopwatch.GetTimestamp());
                if (gen != Interlocked.Read(ref generation)) return;

                string finalText = pText.Length > 0 ? pText : (ebConf >= 0.80f ? ebText : "");
                if (rawAvgGate < 0.0030F && rawPeakGate < 0.015F && ebConf < 0.85f) finalText = "";
                Program.Log($"Earlybird ({ebMs:0} ms, conf={ebConf:0.00}): '{ebText}' | parakeet-v2 ({pMs:0} ms): '{pText}' rms={rawAvgGate:0.0000} -> '{finalText}'");
                EmitAsyncFinal(finalText, pText.Length > 0 ? "earlybird+parakeet-v2" : "earlybird", partialAlreadyEmitted, firstTs, lastTs, firstRep, firstMsSnap);
            }
            catch (Exception ex)
            {
                Program.Log("Earlybird hybrid fallback: " + ex.Message);
            }
        });
        return true;
    }

    internal static float[] LastUtteranceAudio { get; private set; }

    string DecodeFinalOrPartial(float[] rawSamples, bool allowCloud, string lastParakeet = "")
    {
        if (rawSamples == null || rawSamples.Length < MinSpeechSamples) return "";
        if (!HasSpeechEnergy(rawSamples, out float rawAvgGate, out float rawPeakGate))
        {
            if (allowCloud) Program.Log($"SNR skipped final rms={rawAvgGate:0.0000} peak={rawPeakGate:0.0000} floor={noiseFloorRms:0.0000}");
            return "";
        }
        // Always-on time-aligned loopback envelope bleed guard (runs across SmartTurn's trailing silence lag).
        // Explicit wake/stop/mute phrases pass through so users can shout commands over loud video playback.
        bool hasWakeOverride = !string.IsNullOrWhiteSpace(lastParakeet) &&
            System.Text.RegularExpressions.Regex.IsMatch(lastParakeet, @"\b(?:feather|lightning|stop|pause|mute|quiet|shut\s+up|volume|cancel)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (allowCloud && !SpeakerGate.IsEnrolled && !hasWakeOverride &&
            EchoMonitor.IsLikelyAcousticBleed(rawSamples, rawAvgGate, rawPeakGate, Environment.TickCount64))
            return "";
        if (allowCloud && rawSamples.Length >= SampleRate)
            LastUtteranceAudio = (float[])rawSamples.Clone();
        // Zero-VRAM CAM++ speaker verification: silent no-op until user enrolls a voiceprint ("enroll my voice").
        // Runs before Whisper/Parakeet fast-path so background YouTube/Discord voices never trigger commands.
        if (allowCloud && SpeakerGate.IsEnrolled && !SpeakerGate.ShouldAccept(rawSamples))
            return "";
        float[] prepared = PrepareAudio(rawSamples);
        if (prepared == null) return "";

        // Option A0: zero-latency Parakeet-first fast path for exact, unambiguous local commands already decoded
        // during speech (saves the entire Whisper call). Whisper remains default for free-form speech.
        if (allowCloud && !string.IsNullOrWhiteSpace(lastParakeet) && rawAvgGate >= 0.008F &&
            IsInstantExactCommand(lastParakeet, Actions.MatchesKnownAppName))
        {
            string fast = lastParakeet.Trim();
            lastParakeetCorroborated = true;
            Program.Log($"Parakeet fast (0 ms): '{fast}' rms={rawAvgGate:0.0000}");
            return fast;
        }

        // Option A (primary): 100% local GPU whisper.cpp large-v3-turbo-q5_0 (unlimited, greedy -bs 1, prompted, zero 429).
        if (allowCloud && WhisperServer.IsAvailable)
        {
            // Adaptive quiet-mic gate: catches soft speech on quiet mics (floor=0.0005 -> 0.0028) while blocking idle hiss.
            float adaptiveQuiet = Math.Clamp(Math.Max(0.0028F, noiseFloorRms * 4.0F), 0.0028F, 0.010F);
            if (rawAvgGate < adaptiveQuiet && string.IsNullOrWhiteSpace(lastParakeet))
            {
                Program.Log($"Whisper skipped quiet uncorroborated rms={rawAvgGate:0.0000} floor={noiseFloorRms:0.0000}");
                return "";
            }
            float[] whisperInput = prepared.Length > SampleRate * 10
                ? prepared[(prepared.Length - SampleRate * 10)..]
                : prepared;
            long sw0 = Stopwatch.GetTimestamp();
            string localWhisper = WhisperServer.TryTranscribe(EncodeWav16k(whisperInput));
            if (!string.IsNullOrEmpty(localWhisper))
            {
                double ms = ElapsedMs(sw0, Stopwatch.GetTimestamp());
                lock (stateGate)
                {
                    decodeIterations++;
                    lastDecodeMs = ms;
                    if (ms > maxDecodeMs) maxDecodeMs = ms;
                }
                string pText = lastParakeet ?? "";
                bool cliche = IsShortCliche(localWhisper);
                bool nonAscii = HasNonAsciiLetter(localWhisper);
                bool ultraQuiet = rawAvgGate < 0.0018F;
                if (string.IsNullOrWhiteSpace(pText) && (rawAvgGate < 0.012F || cliche || nonAscii || ultraQuiet) && offlineRecognizer != null)
                    pText = DecodeOfflineParakeet(prepared);
                lastParakeetCorroborated = !string.IsNullOrWhiteSpace(pText) && TranscriptsAgree(localWhisper, pText);
                bool quietUncorroborated = rawAvgGate < 0.0080F && string.IsNullOrWhiteSpace(pText);
                bool quietDisagree = rawAvgGate < 0.0055F && !string.IsNullOrWhiteSpace(pText) && !TranscriptsAgree(localWhisper, pText);
                // Any quiet room noise where Parakeet hears nothing (or completely disagrees) is a Whisper hallucination.
                string fused = ((ultraQuiet || quietUncorroborated) && string.IsNullOrWhiteSpace(pText)) || quietDisagree
                    ? "" : FuseTranscripts(localWhisper, pText, Actions.MatchesKnownAppName);
                Program.Log($"Whisper Local ({ms:0} ms): '{localWhisper}' | parakeet='{pText}' rms={rawAvgGate:0.0000} -> '{fused}'");
                return fused;
            }
        }

        // Option B (opt-in via FEATHER_GROQ=1): Groq Whisper-large-v3-turbo, fused with local Parakeet so non-ASCII/loop/outro hallucinations never win.
        if (allowCloud && Environment.GetEnvironmentVariable("FEATHER_GROQ") == "1")
        {
            string groqKey = ResolveGroqApiKey();
            if (!string.IsNullOrEmpty(groqKey))
            {
                float adaptiveQuiet = Math.Clamp(Math.Max(0.0028F, noiseFloorRms * 4.0F), 0.0028F, 0.010F);
                if (rawAvgGate < adaptiveQuiet && string.IsNullOrWhiteSpace(lastParakeet))
                {
                    Program.Log($"Groq Whisper skipped quiet uncorroborated rms={rawAvgGate:0.0000} floor={noiseFloorRms:0.0000}");
                    return "";
                }
                long sw0 = Stopwatch.GetTimestamp();
                string cloudText = TryTranscribeGroq(prepared, groqKey);
                if (!string.IsNullOrEmpty(cloudText))
                {
                    double ms = ElapsedMs(sw0, Stopwatch.GetTimestamp());
                    lock (stateGate)
                    {
                        decodeIterations++;
                        lastDecodeMs = ms;
                        if (ms > maxDecodeMs) maxDecodeMs = ms;
                    }
                    string pText = lastParakeet ?? "";
                    bool nonAscii = HasNonAsciiLetter(cloudText);
                    bool cliche = IsShortCliche(cloudText);
                    bool outro = IsOutroGhost(cloudText);
                    bool repeated = HasRepeatedPhrase(cloudText);
                    if (string.IsNullOrWhiteSpace(pText) && (rawAvgGate < 0.012F || nonAscii || cliche || outro || repeated) && offlineRecognizer != null)
                        pText = DecodeOfflineParakeet(prepared);
                    lastParakeetCorroborated = !string.IsNullOrWhiteSpace(pText) && TranscriptsAgree(cloudText, pText);
                    bool quietUncorroborated = rawAvgGate < 0.0085F && string.IsNullOrWhiteSpace(pText);
                    string fused = quietUncorroborated ? "" : FuseTranscripts(cloudText, pText, Actions.MatchesKnownAppName);
                    Program.Log($"Groq Whisper ({ms:0} ms): '{cloudText}' | parakeet='{pText}' rms={rawAvgGate:0.0000} -> '{fused}'");
                    return fused;
                }
            }
        }

        // Option A: 100% local Parakeet TDT v2/v3 with tail padding.
        return DecodeOfflineParakeet(prepared);
    }

    string DecodeOfflineParakeet(float[] prepared)
    {
        if (offlineRecognizer == null) return "";
        var padded = new float[prepared.Length + TailPadSamples];
        Array.Copy(prepared, padded, prepared.Length);

        long decodeStart = Stopwatch.GetTimestamp();
        string raw;
        lock (DecodeGate)
        {
            using var s = offlineRecognizer.CreateStream();
            s.AcceptWaveform(SampleRate, padded);
            offlineRecognizer.Decode(s);
            raw = s.Result.Text ?? "";
        }
        double decodeMs = ElapsedMs(decodeStart, Stopwatch.GetTimestamp());
        lock (stateGate)
        {
            decodeIterations++;
            lastDecodeMs = decodeMs;
            if (decodeMs > maxDecodeMs) maxDecodeMs = decodeMs;
        }
        return CleanTranscript(raw);
    }

    float[] PrepareAudio(float[] input)
    {
        float[] working = input;
        if (denoiser != null)
        {
            try
            {
                lock (DenoiseGate)
                {
                    var clean = denoiser.Run(input, SampleRate);
                    try
                    {
                        if (clean?.Samples != null && clean.Samples.Length > 0)
                            working = clean.Samples;
                    }
                    finally { clean?.Dispose(); }
                }
            }
            catch { }
        }
        float peak = 0F;
        double sumSq = 0;
        for (int i = 0; i < working.Length; i++)
        {
            float v = working[i];
            float a = MathF.Abs(v);
            if (a > peak) peak = a;
            sumSq += v * (double)v;
        }
        if (peak < 1e-5F) return null;
        float rms = (float)Math.Sqrt(sumSq / working.Length);
        float maxGain = rms >= 0.0010F ? 28.0F : 8.0F;
        float gain = MathF.Min(0.80F / peak, 0.12F / MathF.Max(rms, 1e-5F));
        gain = Math.Clamp(gain, 1.0F, maxGain);
        var normalized = new float[working.Length];
        for (int i = 0; i < working.Length; i++)
            normalized[i] = Math.Clamp(working[i] * gain, -0.98F, 0.98F);
        return normalized;
    }

    static string ResolveGroqApiKey()
    {
        string env = (Environment.GetEnvironmentVariable("GROQ_API_KEY") ?? "").Trim();
        if (env.Length > 0) return env;
        try
        {
            string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lightning", "groq.key");
            if (File.Exists(file))
            {
                string key = File.ReadAllText(file).Trim();
                if (key.Length > 0) return key;
            }
        }
        catch { }
        return "";
    }

    static string TryTranscribeGroq(float[] samples, string apiKey) =>
        TryTranscribeGroqAsync(samples, apiKey, CancellationToken.None).GetAwaiter().GetResult();

    static async Task<string> TryTranscribeGroqAsync(float[] samples, string apiKey, CancellationToken ct)
    {
        if (Environment.TickCount64 < Interlocked.Read(ref groqCooldownUntil))
            return "";
        try
        {
            byte[] wav = EncodeWav16k(samples);
            using var form = new MultipartFormDataContent();
            var audioContent = new ByteArrayContent(wav);
            audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(audioContent, "file", "speech.wav");
            form.Add(new StringContent(GroqModel), "model");
            form.Add(new StringContent("en"), "language");
            form.Add(new StringContent("0"), "temperature");
            form.Add(new StringContent("json"), "response_format");
            string prompt = GroqPrompt;
            if (prompt.Length > 0) form.Add(new StringContent(prompt), "prompt");

            using var req = new HttpRequestMessage(HttpMethod.Post, GroqUrl) { Content = form };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var resp = await GroqHttp.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                if (code == 429)
                {
                    long waitMs = 30_000;
                    if (resp.Headers.RetryAfter?.Delta is TimeSpan ra)
                        waitMs = Math.Clamp((long)ra.TotalMilliseconds, 5_000, 60_000);
                    Interlocked.Exchange(ref groqCooldownUntil, Environment.TickCount64 + waitMs);
                }
                Program.Log($"Groq Whisper HTTP {code} — falling back to local Parakeet" + (code == 429 ? " (30s cooldown)" : ""));
                return "";
            }
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("text", out var txt))
                return CleanTranscript(txt.GetString() ?? "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Program.Log("Groq Whisper fallback: " + ex.Message);
        }
        return "";
    }

    internal static byte[] EncodeWav16k(float[] samples)
    {
        int dataBytes = samples.Length * 2;
        var wav = new byte[44 + dataBytes];
        Encoding.ASCII.GetBytes("RIFF", 0, 4, wav, 0);
        BitConverter.TryWriteBytes(wav.AsSpan(4, 4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVEfmt ", 0, 8, wav, 8);
        BitConverter.TryWriteBytes(wav.AsSpan(16, 4), 16);
        BitConverter.TryWriteBytes(wav.AsSpan(20, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(22, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(24, 4), SampleRate);
        BitConverter.TryWriteBytes(wav.AsSpan(28, 4), SampleRate * 2);
        BitConverter.TryWriteBytes(wav.AsSpan(32, 2), (short)2);
        BitConverter.TryWriteBytes(wav.AsSpan(34, 2), (short)16);
        Encoding.ASCII.GetBytes("data", 0, 4, wav, 36);
        BitConverter.TryWriteBytes(wav.AsSpan(40, 4), dataBytes);
        for (int i = 0; i < samples.Length; i++)
        {
            short v = (short)Math.Clamp((int)Math.Round(samples[i] * 32767F), short.MinValue, short.MaxValue);
            wav[44 + i * 2] = (byte)(v & 0xFF);
            wav[45 + i * 2] = (byte)((v >> 8) & 0xFF);
        }
        return wav;
    }

    // ---------- Fallback Energy-VAD offline path (if silero_vad.onnx unavailable) ----------

    void PushPreRoll(float[] samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            preRoll[preRollPos] = samples[i];
            preRollPos = (preRollPos + 1) % PreRollCapacity;
            if (preRollCount < PreRollCapacity) preRollCount++;
        }
    }

    void CopyPreRollTo(List<float> dest)
    {
        if (preRollCount == 0) return;
        int start = (preRollPos - preRollCount + PreRollCapacity) % PreRollCapacity;
        int firstLen = Math.Min(preRollCount, PreRollCapacity - start);
        for (int i = 0; i < firstLen; i++) dest.Add(preRoll[start + i]);
        int rem = preRollCount - firstLen;
        for (int i = 0; i < rem; i++) dest.Add(preRoll[i]);
        preRollCount = 0;
        preRollPos = 0;
    }

    void ProcessEnergyOffline(float[] samples, float rms, long chunkStart, long chunkEnd, List<Result> partials, List<Result> finals)
    {
        float minimum = Math.Clamp(SpeechActivityRmsThreshold, 0.0012F, 0.05F);
        float enter = Math.Max(minimum, noiseFloorRms * 2.4F);
        float exit = Math.Max(minimum * 0.65F, noiseFloorRms * 1.6F);

        if (!inUtterance)
        {
            if (rms >= enter)
            {
                onsetHits++;
                if (onsetHits >= 2 || rms >= enter * 1.8F)
                {
                    inUtterance = true;
                    speechEnergyActive = true;
                    utterance.Clear();
                    CopyPreRollTo(utterance);
                    AppendSamples(utterance, samples);
                    voicedSamples = samples.Length;
                    silenceSamples = 0;
                    samplesSincePartial = 0;
                    partial = "";
                    partialEmittedForUtterance = false;
                    uttMinRms = rms;
                    uttMaxRms = rms;
                    uttRmsSum = rms;
                    uttRmsCount = 1;
                    lock (stateGate)
                    {
                        speechActivityChunks++;
                        firstSpeechTimestamp = chunkStart;
                        lastSpeechTimestamp = chunkEnd;
                        firstPartialReported = false;
                        currentFirstPartialMs = -1;
                    }
                    return;
                }
                PushPreRoll(samples);
                return;
            }
            onsetHits = 0;
            PushPreRoll(samples);
            lock (stateGate) AdaptNoiseFloorOfflineLocked(rms);
            return;
        }

        AppendSamples(utterance, samples);
        samplesSincePartial += samples.Length;
        if (rms < uttMinRms) uttMinRms = rms;
        if (rms > uttMaxRms) uttMaxRms = rms;
        uttRmsSum += rms;
        uttRmsCount++;
        if (rms >= exit)
        {
            voicedSamples += samples.Length;
            silenceSamples = 0;
            lock (stateGate) { speechActivityChunks++; lastSpeechTimestamp = chunkEnd; }
        }
        else silenceSamples += samples.Length;

        float uttAvgRms = uttRmsCount > 0 ? (float)(uttRmsSum / uttRmsCount) : rms;
        float crest = uttMaxRms / Math.Max(uttMinRms, 1e-5F);
        // Steady fan/room hum stuck above exit: raise noise floor immediately and discard instead of looping 10s.
        bool steadyNoiseLoop = utterance.Count >= SampleRate * 2 && crest < 2.1F && uttAvgRms < 0.015F;
        bool hitMax = utterance.Count >= MaxUtteranceSamples;
        int neededSilence = uttMaxRms >= 0.025F && voicedSamples >= 4800 && utterance.Count <= SampleRate * 3
            ? ShortCommandSilenceSamples
            : EndpointSilenceSamples;
        if (VoiceSmartHelpers.HasTrailingContinuationWord(partial))
            neededSilence = Math.Max(neededSilence, (int)(SampleRate * 0.90F));
        bool hitEndpoint = silenceSamples >= neededSilence;

        if (!hitEndpoint && !hitMax && !steadyNoiseLoop)
        {
            if (voicedSamples >= MinPartialSpeechSamples &&
                samplesSincePartial >= PartialIntervalSamples &&
                utterance.Count <= SampleRate * 9 / 2)
            {
                samplesSincePartial = 0;
                string draft = DecodeFinalOrPartial(utterance.ToArray(), allowCloud: false);
                if (draft.Length > 0 && draft != partial)
                {
                    long now = Stopwatch.GetTimestamp();
                    double firstMs;
                    lock (stateGate)
                    {
                        if (!firstPartialReported)
                        {
                            firstPartialReported = true;
                            currentFirstPartialMs = firstSpeechTimestamp >= 0 ? ElapsedMs(firstSpeechTimestamp, now) : -1;
                            lastFirstPartialMs = currentFirstPartialMs;
                        }
                        firstMs = currentFirstPartialMs;
                    }
                    partial = draft;
                    partialEmittedForUtterance = true;
                    partials.Add(new Result(draft, firstMs, -1));
                }
            }
            return;
        }

        if (steadyNoiseLoop || (hitMax && crest < 2.6F && uttAvgRms < 0.020F))
        {
            lock (stateGate)
                noiseFloorRms = Math.Clamp(Math.Max(noiseFloorRms, uttAvgRms * 1.05F), 0.0002F, 0.025F);
            Program.Log($"asr noise-floor raised={noiseFloorRms:0.0000} (min={uttMinRms:0.0000} avg={uttAvgRms:0.0000} max={uttMaxRms:0.0000} crest={crest:0.00})");
            lock (stateGate)
            {
                emptyEndpointCount++;
                firstSpeechTimestamp = -1;
                lastSpeechTimestamp = -1;
                firstPartialReported = false;
                currentFirstPartialMs = -1;
                speechEnergyActive = false;
            }
            ResetOfflineUtteranceState();
            return;
        }

        int trim = hitEndpoint ? Math.Max(0, silenceSamples - SampleRate / 10) : 0;
        int len = Math.Max(0, utterance.Count - trim);
        var slice = new float[len];
        if (len > 0) utterance.CopyTo(0, slice, 0, len);
        lastParakeetCorroborated = false;
        string finalText = voicedSamples >= MinSpeechSamples ? DecodeFinalOrPartial(slice, allowCloud: true, lastParakeet: partial) : "";
        bool parakeetCorroborated = lastParakeetCorroborated && uttMaxRms >= 0.010F;
        if (finalText.Length > 0 && !parakeetCorroborated && uttAvgRms < 0.0030F && uttMaxRms < 0.015F)
        {
            Program.Log($"asr dropped faint rms=({uttMinRms:0.0000}/{uttAvgRms:0.0000}/{uttMaxRms:0.0000}) floor={noiseFloorRms:0.0000} text='{finalText}'");
            finalText = "";
        }
        if (finalText.Length > 0 && !parakeetCorroborated && IsLikelyHallucination(finalText, uttAvgRms, uttMaxRms, noiseFloorRms))
        {
            Program.Log($"asr dropped hallucination rms=({uttMinRms:0.0000}/{uttAvgRms:0.0000}/{uttMaxRms:0.0000}) floor={noiseFloorRms:0.0000} text='{finalText}'");
            finalText = "";
        }
        if (finalText.Length > 0)
            Program.Log($"asr utt {len / (float)SampleRate:0.00}s rms=({uttMinRms:0.0000}/{uttAvgRms:0.0000}/{uttMaxRms:0.0000}) floor={noiseFloorRms:0.0000} text='{finalText}'");
        if (hitMax && (finalText.Length == 0 || finalText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2))
        {
            lock (stateGate)
                noiseFloorRms = Math.Clamp(Math.Max(noiseFloorRms, uttMinRms * 1.15F), 0.0002F, 0.025F);
        }

        long endNow = Stopwatch.GetTimestamp();
        double finalFirstMs, finalLatencyMs = -1;
        lock (stateGate)
        {
            endpointCount++;
            if (lastSpeechTimestamp >= 0) finalLatencyMs = ElapsedMs(lastSpeechTimestamp, endNow);
            if (finalText.Length > 0)
            {
                if (!firstPartialReported)
                {
                    firstPartialReported = true;
                    currentFirstPartialMs = firstSpeechTimestamp >= 0 ? ElapsedMs(firstSpeechTimestamp, endNow) : -1;
                    lastFirstPartialMs = currentFirstPartialMs;
                }
                lastFinalMs = finalLatencyMs;
            }
            else emptyEndpointCount++;
            finalFirstMs = currentFirstPartialMs;
            firstSpeechTimestamp = -1;
            lastSpeechTimestamp = -1;
            firstPartialReported = false;
            currentFirstPartialMs = -1;
            speechEnergyActive = false;
        }

        if (finalText.Length > 0)
        {
            if (!partialEmittedForUtterance) partials.Add(new Result(finalText, finalFirstMs, -1));
            finals.Add(new Result(finalText, finalFirstMs, finalLatencyMs));
        }

        ResetOfflineUtteranceState();
    }

    void AdaptNoiseFloorOfflineLocked(float rms)
    {
        if (rms <= 1e-6F) return;
        if (noiseInitCount < 15)
        {
            noiseInitCount++;
            float alpha = noiseInitCount == 1 ? 0.8F : 0.2F;
            noiseFloorRms = Math.Clamp(noiseFloorRms * (1F - alpha) + rms * alpha, 0.0002F, 0.025F);
            return;
        }
        float rate = rms > noiseFloorRms ? 0.012F : 0.04F;
        noiseFloorRms = Math.Clamp(noiseFloorRms * (1F - rate) + rms * rate, 0.0002F, 0.025F);
    }

    static string CleanTranscript(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string t = raw.Trim();
        bool hasAlnum = false;
        for (int i = 0; i < t.Length; i++)
            if (char.IsLetterOrDigit(t[i])) { hasAlnum = true; break; }
        if (!hasAlnum) return "";
        if (System.Text.RegularExpressions.Regex.IsMatch(t, @"^(?:\[[^\]]*\]|\([^)]*\)|\*[^*]*\*)+$"))
            return "";
        if (System.Text.RegularExpressions.Regex.IsMatch(t, @"^(?:uh|um|ah|eh|er|hmm+|mm+|mhm|mm-hmm)[.!?]*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "";
        return t;
    }

    internal static bool HasNonAsciiLetter(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
            if (c > 0x7F && char.IsLetter(c)) return true;
        return false;
    }

    static bool HasAnyLetterOrDigit(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char c in s) if (char.IsLetterOrDigit(c)) return true;
        return false;
    }

    internal static bool EndsWithIncompleteClause(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(
            text.Trim(),
            @"\b(?:is|are|was|were|and(?:\s+then)?|then|so|but|because|if|when|while|that|to|for|with|of|the|a|an|my|your|um+|uh+|like|wait|also|or)\s*[.,…]*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    internal static string FuseTranscripts(string whisperText, string parakeetText, Func<string, bool> matchesKnownApp = null)
    {
        string w = (whisperText ?? "").Trim();
        string p = (parakeetText ?? "").Trim();
        if (w.Length == 0 || !HasAnyLetterOrDigit(w)) return (IsOutroGhost(p) || !HasAnyLetterOrDigit(p)) ? "" : p;
        bool cliche = IsShortCliche(w);
        bool outro = IsOutroGhost(w);
        bool nonAscii = HasNonAsciiLetter(w);
        if (nonAscii && p.Length > 0 && !HasNonAsciiLetter(p)) return p;
        if (outro && (p.Length == 0 || !System.Text.RegularExpressions.Regex.IsMatch(p, @"\b(?:see you|subscribe|watching|next time)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
            return "";
        if ((cliche || nonAscii) && (p.Length == 0 || (cliche && IsBackchannelOrFiller(p)))) return "";
        string wBare = StripPunctLower(w);
        if (wBare.Length == 1 && wBare != "i" && !TranscriptsAgree(w, p)) return "";
        if ((wBare is "thank you" or "thanks" or "bye" or "goodbye" || IsRepeatedCliche(w)) && !TranscriptsAgree(w, p)) return "";
        if (cliche && !TranscriptsAgree(w, p) && p.Length <= 12) return "";
        if (HasRepeatedPhrase(w) && !HasRepeatedPhrase(p)) return IsBackchannelOrFiller(p) ? "" : p;
        if (wBare == "you" && StripPunctLower(p) != "you") return "";
        if (p.Length == 0 && (w.Contains('\n') || w.Contains('\r'))) return "";
        // Repair single-utterance Whisper phonetic slips even when Parakeet missed the word.
        if (p.Length == 0)
        {
            if (wBare is "im" or "i" or "ive" or "id" or "ill" or "youre" or "thats" or "its" or "and" or "but" or "so" or "the") return "";
            return RepairCommandPhonetics(w);
        }

        // If Parakeet heard a crisp directed request while Whisper drifted into self-monologue on the same tail
        // (e.g. "Can you actually go to Brave Browser and open YouTube?" vs "I think I should go to Brave browser..."), keep Parakeet.
        if (TranscriptsAgree(w, p) &&
            System.Text.RegularExpressions.Regex.IsMatch(p, @"^(?:(?:can|could|would|will)\s+you|please\s+(?:open|go|type|write|click|search|play|close|scroll|switch)|(?:open|go\s+to|type|write|click|search|play|close|scroll|switch\s+to))\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
            System.Text.RegularExpressions.Regex.IsMatch(w, @"^(?:i\s+(?:think|should|guess|just|want|mean)|you\s+think|maybe\s+i)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return p;

        // If Parakeet clearly heard an app name installed/open on this PC while Whisper misheard a command verb/object
        // (e.g. "I'll be in helium." vs Whisper "Open kill him.", or "Open helium." vs "You can kill him."), prefer Parakeet
        // (repairing the leading verb when Parakeet dropped it).
        if (matchesKnownApp != null)
        {
            // Only substitute known app names on app-launch/focus verbs — NEVER on "click on" (prevents "Click on the Jades." -> "Click on Clock").
            bool pHasAction = System.Text.RegularExpressions.Regex.IsMatch(p, @"\b(?:open|close|kill|focus|switch\s+to|launch)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var wVerb = System.Text.RegularExpressions.Regex.Match(w, @"^(open|launch|focus|switch\s+to)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (pHasAction || wVerb.Success)
            {
                foreach (System.Text.RegularExpressions.Match tok in System.Text.RegularExpressions.Regex.Matches(p, @"\b[A-Za-z][A-Za-z0-9\-]{3,}\b"))
                {
                    string word = tok.Value;
                    if (word.Equals("open", StringComparison.OrdinalIgnoreCase) || word.Equals("close", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("kill", StringComparison.OrdinalIgnoreCase) || word.Equals("click", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("focus", StringComparison.OrdinalIgnoreCase) || word.Equals("launch", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("play", StringComparison.OrdinalIgnoreCase) || word.Equals("with", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("from", StringComparison.OrdinalIgnoreCase) || word.Equals("that", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("this", StringComparison.OrdinalIgnoreCase) || word.Equals("browser", StringComparison.OrdinalIgnoreCase) ||
                        word.Equals("window", StringComparison.OrdinalIgnoreCase) || word.Equals("switch", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (matchesKnownApp(word) && !w.Contains(word, StringComparison.OrdinalIgnoreCase))
                        return pHasAction ? p : $"{wVerb.Value} {word}";
                }
                // Check joined adjacent pairs (e.g. "anti gravity" -> "antigravity").
                var pWords = System.Text.RegularExpressions.Regex.Matches(p, @"[A-Za-z][A-Za-z0-9\-]*").Select(m => m.Value).ToArray();
                for (int i = 0; i + 1 < pWords.Length; i++)
                {
                    string joined = (pWords[i] + pWords[i + 1]).Replace("-", "");
                    if (joined.Length >= 6 && matchesKnownApp(joined) && !w.Replace(" ", "").Replace("-", "").Contains(joined, StringComparison.OrdinalIgnoreCase))
                        return pHasAction ? p : $"{wVerb.Value} {joined}";
                }
            }
        }

        // Repair Whisper "Hope and <app>" when Parakeet clearly heard "Open <app>".
        if (System.Text.RegularExpressions.Regex.IsMatch(p, @"^open\s+\S", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
            System.Text.RegularExpressions.Regex.IsMatch(w, @"^hope\s+and\s+\S", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            w = System.Text.RegularExpressions.Regex.Replace(w, @"^hope\s+and\s+", "Open ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        // Repair Whisper "Note/Know/Not <target>" when Parakeet clearly heard a "No, ..." correction.
        if (System.Text.RegularExpressions.Regex.IsMatch(p, @"^(?:no|nope)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
            System.Text.RegularExpressions.Regex.IsMatch(w, @"^(?:note|know|not)\b(?=\s+\S)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            w = System.Text.RegularExpressions.Regex.Replace(w, @"^(?:note|know|not)\b", "No,", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        // Repair Whisper split/dropped-zero digits (e.g. "24-8", "248gamelink", "24A") using Parakeet's spoken pair number ("twenty forty eight" -> "2048").
        {
            string digits = TryExtractFourDigitSpoken(p);
            if (digits != null && digits.Length == 4)
            {
                string collapsed = digits[1] == '0' ? $"{digits[0]}{digits[2]}{digits[3]}" : digits;
                string rxSplit = $@"\b\d{{1,2}}-\d\b|\b{System.Text.RegularExpressions.Regex.Escape(collapsed)}(?=[a-zA-Z\s.,!?]|$)|\b{digits[0]}{digits[2]}[aA]\b";
                if (System.Text.RegularExpressions.Regex.IsMatch(w, rxSplit))
                    w = System.Text.RegularExpressions.Regex.Replace(w, rxSplit, digits);
            }
        }
        // Keep Whisper's 4-digit numbers (e.g. "2048 game") instead of letting Parakeet truncate them to "240 game".
        var w4 = System.Text.RegularExpressions.Regex.Match(w, @"\b\d{4}\b");
        var pShort = System.Text.RegularExpressions.Regex.Match(p, @"\b\d{2,3}\b");
        if (w4.Success && pShort.Success && !p.Contains(w4.Value, StringComparison.Ordinal) && TranscriptsAgree(w, p))
            return RepairCommandPhonetics(w);
        // Smart command-clarity comparison + phonetic repair for misheard UI nouns (e.g. "Nintab" / "new tub" / "new top").
        int wScore = ScoreCommandClarity(w, matchesKnownApp);
        int pScore = ScoreCommandClarity(p, matchesKnownApp);
        if ((TranscriptsAgree(w, p) && pScore > wScore) || pScore >= wScore + 3)
            return RepairCommandPhonetics(p);
        // Word-level splice: if Parakeet has a clean command bigram ("new tab") or trailing "close ... tab" where Whisper garbled "tab" (e.g. "up"/"two").
        if (System.Text.RegularExpressions.Regex.IsMatch(p, @"\b(new|close|next|previous|prev|reopen)\s+tab\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
            !System.Text.RegularExpressions.Regex.IsMatch(w, @"\b(?:new|close|next|previous|prev|reopen)\s+tab\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
            System.Text.RegularExpressions.Regex.IsMatch(w, @"\b(?:open|close|next|previous|prev|reopen|new|nin|in\s+a)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            string spliced = RepairCommandPhonetics(w);
            if (System.Text.RegularExpressions.Regex.IsMatch(spliced, @"\b(?:new|close|next|previous|prev|reopen)\s+tab\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return spliced;
            return p;
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(p, @"\bclose\s+.+\btab\.?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
            System.Text.RegularExpressions.Regex.IsMatch(w, @"\bclose\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
            !System.Text.RegularExpressions.Regex.IsMatch(w, @"\btab\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return p;
        return RepairCommandPhonetics(w);
    }

    internal static string RepairCommandPhonetics(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text ?? "";
        string s = text.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^(?:please\s+)?(?:type|write|say|speak)\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return s;
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\b(open|reopen|close)\s+(?:the\s+|a\s+)?(?:nintab|newtab|new\s+(?:tub|top|tap|tag|cab|dub|sub|lab)|nude\s+tab)\b", "$1 a new tab", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\b(new|close|next|previous|prev|last|reopen|restore|this|that)\s+(?:tub|top|tap|tag|cab|dub|sub|tabe)\b", "$1 tab", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\b(?:nintab|newtab)\b", "new tab", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\b(open)\s+a\s+new\s+tab\b", "$1 a new tab", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\b(reopen|close)\s+a\s+new\s+tab\b", "$1 the tab", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return s;
    }

    internal bool HasSpeechEnergy(float[] samples, out float avgRms, out float peakRms)
    {
        avgRms = 0F;
        peakRms = 0F;
        if (samples == null || samples.Length == 0) return false;
        double sumSq = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            float v = samples[i];
            float a = MathF.Abs(v);
            if (a > peakRms) peakRms = a;
            sumSq += v * (double)v;
        }
        avgRms = (float)Math.Sqrt(sumSq / samples.Length);
        float envMin = 0F;
        if (float.TryParse(Environment.GetEnvironmentVariable("FEATHER_SNR_MIN_RMS"), out float customMin))
            envMin = Math.Clamp(customMin, 0.001F, 0.05F);
        float floor = Math.Clamp(noiseFloorRms, 0.0003F, 0.012F);
        float minAvg = envMin > 0F ? envMin : Math.Clamp(Math.Max(0.0020F, floor * 2.8F), 0.0020F, 0.010F);
        float minPeak = Math.Clamp(Math.Max(0.0060F, floor * 4.5F), 0.0060F, 0.025F);
        // Quiet-mic speech rescue: real quiet speech on low-floor mics (floor ~0.0005-0.0008) often has
        // rms=0.0012..0.0019 with strong syllable peaks (peak=0.04..0.13); flat room hiss stays peak <0.010.
        if (envMin <= 0F && peakRms >= Math.Max(0.022F, floor * 14.0F) &&
            avgRms >= Math.Clamp(Math.Max(0.0011F, floor * 2.0F), 0.0011F, 0.008F))
            return true;
        return peakRms >= minPeak && avgRms >= minAvg;
    }

    static readonly string[] CommonCommandPhrases =
    {
        "new tab", "close tab", "next tab", "previous tab", "reopen tab", "address bar", "search bar",
        "go back", "go forward", "full screen", "scroll down", "scroll up", "scroll to top", "scroll to bottom",
        "lightning mode", "normal speed", "stop working", "stop listening", "turn on", "turn off",
        "volume up", "volume down", "mute this app", "unmute", "skip halfway", "click on",
        "turn on lightning", "turn off lightning", "ultrafast", "ultra fast", "turn on ultrafast", "turn off ultrafast", "go faster", "speed up"
    };

    static int ScoreCommandClarity(string text, Func<string, bool> matchesKnownApp)
    {
        string low = StripPunctLower(text);
        if (low.Length == 0) return -10;
        int score = 0;
        foreach (string phrase in CommonCommandPhrases)
            if (low.Contains(phrase, StringComparison.Ordinal)) score += 3;
        if (matchesKnownApp != null)
        {
            foreach (System.Text.RegularExpressions.Match tok in System.Text.RegularExpressions.Regex.Matches(low, @"\b[a-z][a-z0-9\-]{3,}\b"))
                if (matchesKnownApp(tok.Value)) score += 4;
        }
        // Penalize probable ASR garbage tokens containing unlikely glued consonants/capital shifts mid-sentence.
        foreach (System.Text.RegularExpressions.Match tok in System.Text.RegularExpressions.Regex.Matches(text, @"\b[A-Za-z]{6,}\b"))
        {
            string word = tok.Value;
            if (matchesKnownApp != null && matchesKnownApp(word)) continue;
            // Skip CamelCase proper/brand names (e.g. "FooBarBaz") and require 5+ consecutive consonants so real compound words aren't penalized as ASR noise.
            if (System.Text.RegularExpressions.Regex.IsMatch(word[1..], "[A-Z]")) continue;
            if (System.Text.RegularExpressions.Regex.IsMatch(word, @"[bcdfghjklmnpqrstvwxz]{5,}", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                score -= 2;
        }
        if (text.Contains('\n')) score -= 1;
        return score;
    }

    static string TryExtractFourDigitSpoken(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(
            (text ?? "").ToLowerInvariant(),
            @"\b(twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety)\s+(twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety)(?:[\s-]+(one|two|three|four|five|six|seven|eight|nine))?\b");
        if (!m.Success) return null;
        static int Tens(string s) => s switch
        {
            "twenty" => 20, "thirty" => 30, "forty" => 40, "fifty" => 50,
            "sixty" => 60, "seventy" => 70, "eighty" => 80, "ninety" => 90, _ => -1
        };
        static int Ones(string s) => s switch
        {
            "one" => 1, "two" => 2, "three" => 3, "four" => 4, "five" => 5,
            "six" => 6, "seven" => 7, "eight" => 8, "nine" => 9, _ => 0
        };
        int a = Tens(m.Groups[1].Value);
        int b = Tens(m.Groups[2].Value) + Ones(m.Groups[3].Value);
        return a >= 20 && b >= 20 ? $"{a:00}{b:00}" : null;
    }

    static bool TranscriptsAgree(string a, string b)
    {
        string sa = StripPunctLower(a), sb = StripPunctLower(b);
        if (sa.Length == 0 || sb.Length == 0) return false;
        if (sa == sb) return true;
        var wa = sa.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var wb = new HashSet<string>(sb.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (wa.Length == 0 || wb.Count == 0) return false;
        int hits = 0;
        foreach (string tok in wa) if (wb.Contains(tok)) hits++;
        return hits * 2 >= Math.Max(wa.Length, wb.Count);
    }

    internal static bool HasRepeatedPhrase(string text)
    {
        string bare = StripPunctLower(text);
        if (bare.Length < 8) return false;
        string[] w = bare.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int n = 1; n <= 12; n++)
        {
            for (int i = 0; i + n * 3 <= w.Length; i++)
            {
                bool same = true;
                for (int k = 0; k < n && same; k++)
                    same = w[i + k] == w[i + n + k] && w[i + k] == w[i + n * 2 + k];
                if (same) return true;
            }
            if (n >= 2)
            {
                for (int i = 0; i + n * 2 <= w.Length; i++)
                {
                    bool same2 = true;
                    for (int k = 0; k < n && same2; k++)
                        same2 = w[i + k] == w[i + n + k];
                    if (same2)
                    {
                        if (n == 2 && w[i] == w[i + 1]) continue; // allow "no no", "go go", "wait wait"
                        return true;
                    }
                }
            }
        }
        return false;
    }

    internal static bool IsInstantExactCommand(string text, Func<string, bool> matchesKnownApp = null)
    {
        string t = StripPunctLower(text);
        if (t.Length == 0 || t.Length > 64) return false;
        // Strip polite / conversational lead-ins ("Okay, can you open a new tab?" -> "open a new tab")
        // without stripping conditionals or negations ("don't", "if", "when", "unless").
        t = StripPoliteLead(t);
        if (t.Length == 0 || t.Length > 36) return false;
        if (t is "scroll up" or "scroll down" or "scroll to top" or "scroll to the top" or "scroll to bottom" or "scroll to the bottom" or
            "new tab" or "open new tab" or "open a new tab" or "open the new tab" or "reopen tab" or "reopen the tab" or "next tab" or "previous tab" or "prev tab" or
            "go back" or "go forward" or "refresh" or "reload" or "find" or "zoom in" or "zoom out" or "reset zoom" or
            "full screen" or "fullscreen" or "undo" or "undo that" or "copy" or "paste" or "select all" or
            "enter" or "press enter" or "escape" or "esc" or
            "play it" or "play the game" or "keep playing" or "go lightning" or "lightning mode" or
            "turn on lightning mode" or "turn on lightning" or "turn lightning mode on" or "turn lightning on" or
            "turn off lightning mode" or "turn off lightning" or "turn lightning mode off" or "turn lightning off" or
            "normal speed" or "normal mode" or "go faster" or "go fastest" or "speed up" or "slow down" or
            "volume up" or "volume down" or "turn it up" or "turn it down" or "louder" or "quieter" or
            "mute" or "unmute" or "mute this app" or "unmute this app" or "mute youtube" or "mute the youtube video" or "unmute youtube" or "pause" or "resume" or
            "pause the video" or "pause the music" or "next track" or "next song" or "previous track" or "previous song" or
            "skip halfway" or "skip halfway through" or "skip exactly halfway" or "skip exactly halfway through" or "skip halfway in the video" or "go halfway" or "take a screenshot" or "screenshot" or
            "show desktop" or "switch window" or "alt tab" or "close tab" or "close the tab" or "close video" or "close the video" or
            "stop" or "stop it" or "stop that" or "stop playing" or "cancel" or "cancel that" or
            "stop working" or "stop listening" or "pause listening" or "go to sleep")
            return true;
        if (System.Text.RegularExpressions.Regex.IsMatch(t, @"^(?:set|turn|put)\s+(?:the\s+)?volume(?:\s+(?:down|up))?\s+to\s+\d{1,3}(?:\s*percent)?$"))
            return true;
        if (matchesKnownApp != null)
        {
            var m = System.Text.RegularExpressions.Regex.Match(t, @"^(?:open|launch|focus|switch\s+to|close|kill)\s+([a-z0-9][a-z0-9\s\-]{2,20})$");
            if (m.Success && matchesKnownApp(m.Groups[1].Value.Trim())) return true;
        }
        return false;
    }

    internal static string StripPoliteLead(string t)
    {
        if (string.IsNullOrEmpty(t)) return "";
        string cur = t.Trim();
        for (int i = 0; i < 4; i++)
        {
            string next = System.Text.RegularExpressions.Regex.Replace(
                cur,
                @"^(?:(?:hey|hi|yo)\s+feather|(?:okay|ok|alright|well|so|uh+|um+|yeah|yes|yep)|(?:can|could|would|will)\s+you|please|go\s+ahead\s+and)\s+",
                "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
            if (next == cur) break;
            cur = next;
        }
        return cur;
    }

    static bool IsRepeatedCliche(string text)
    {
        string[] lines = (text ?? "").Split(['\r', '\n', '.', '!', '?'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return false;
        foreach (string line in lines)
            if (!IsShortCliche(line) && !IsBackchannelOrFiller(line)) return false;
        return true;
    }

    static string StripPunctLower(string text)
    {
        string s = (text ?? "").Trim().ToLowerInvariant();
        s = System.Text.RegularExpressions.Regex.Replace(s, @"['’]+", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[.!?,;:\""]+", " ");
        return System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
    }

    internal static bool IsOutroGhost(string text)
    {
        string bare = StripPunctLower(text);
        return bare.Contains("subtitles by") || bare.Contains("amara.org") || bare.Contains("thanks for watching") ||
               bare.Contains("thank you for watching") || bare.Contains("please subscribe") ||
               bare.Contains("dont forget to subscribe") || bare.Contains("like and subscribe") ||
               bare.Contains("ill see you next time") || bare.Contains("see you next time") ||
               bare.Contains("see you in the next video") || bare.Contains("see you soon");
    }

    internal static bool IsBackchannelOrFiller(string text)
    {
        string bare = StripPunctLower(text);
        if (bare.Length == 0) return true;
        return bare is "oh" or "yeah" or "oh yeah" or "yep" or "yup" or "nah" or "uh" or "um" or "hmm" or
            "ah" or "er" or "mm" or "mhm" or "ok" or "okay" or "well" or "so" or "right" or "huh" or
            "wow" or "whoa" or "you" or "thanks" or "thank you" or "thank you so much" or "alright" or
            "all right" or "cool" or "nice" or "oh okay" or "oh ok" or "yeah yeah";
    }

    internal static bool IsShortCliche(string text)
    {
        string bare = StripPunctLower(text);
        if (bare.Length == 0) return false;
        if (bare is "thank you" or "thanks" or "thank you so much" or "you" or "bye" or "goodbye" or "bye bye" or
            "subscribe" or "okay" or "ok" or "yeah" or "yes" or "no" or "huh" or "oh" or "ah" or "uh" or "um" or
            "hmm" or "wow" or "whoa" or "hello" or "hey" or "hi" or "music" or "silence" or "applause" or
            "ill see you next time" or "see you next time" or "see you in the next video" or "see you soon" or
            "take care" or "have a good one" or "i dont know" or "im not sure" or "im sorry" or "sorry")
            return true;
        return text != null && text.Contains('\n') && IsRepeatedCliche(text);
    }

    internal static bool IsLikelyHallucination(string text, float avgRms, float maxRms, float floorRms)
    {
        string bare = StripPunctLower(text);
        if (bare.Length == 0) return true;
        if (IsOutroGhost(bare)) return true;
        if (!IsShortCliche(bare)) return false;
        // Absolute + relative gate: quiet rooms drive floorRms down to 0.0005-0.0012 where ratio alone leaks ghosts.
        bool quiet = avgRms < 0.0042F || maxRms < 0.022F;
        bool faint = avgRms < floorRms * 2.1F || (avgRms < floorRms * 2.5F && maxRms < 0.022F);
        return quiet || faint;
    }

    void ResetOfflineUtteranceState()
    {
        inUtterance = false;
        onsetHits = 0;
        voicedSamples = 0;
        silenceSamples = 0;
        samplesSincePartial = 0;
        partial = "";
        partialEmittedForUtterance = false;
        uttMinRms = 1F;
        uttMaxRms = 0;
        uttRmsSum = 0;
        uttRmsCount = 0;
        utterance.Clear();
        if (utterance.Capacity > SampleRate * 16) utterance.TrimExcess();
    }

    static void AppendSamples(List<float> dest, float[] src)
    {
        for (int i = 0; i < src.Length; i++) dest.Add(src[i]);
    }

    // ---------- Kroko streaming fallback path ----------

    long firstSpeechTimestamp = -1;
    long lastSpeechTimestamp = -1;
    bool firstPartialReported;
    double currentFirstPartialMs = -1;
    float noiseFloorRms = 0.0018F;
    bool speechEnergyActive;

    void UpdateSpeechActivity(float rms, long chunkStart, long chunkEnd)
    {
        lock (stateGate)
        {
            float minimum = Math.Clamp(SpeechActivityRmsThreshold, 0.001F, 0.05F);
            float enter = Math.Max(minimum, noiseFloorRms * 2.1F);
            float exit = Math.Max(minimum * 0.75F, noiseFloorRms * 1.5F);
            if (!speechEnergyActive)
            {
                if (rms >= enter)
                {
                    speechEnergyActive = true;
                    speechActivityChunks++;
                    if (firstSpeechTimestamp < 0) firstSpeechTimestamp = chunkStart;
                    lastSpeechTimestamp = chunkEnd;
                }
                else AdaptNoiseFloorLocked(rms);
            }
            else
            {
                if (rms >= exit)
                {
                    speechActivityChunks++;
                    if (firstSpeechTimestamp < 0) firstSpeechTimestamp = chunkStart;
                    lastSpeechTimestamp = chunkEnd;
                }
                else
                {
                    long quietLimit = Stopwatch.Frequency * 300 / 1000;
                    if (lastSpeechTimestamp >= 0 && chunkEnd - lastSpeechTimestamp > quietLimit) speechEnergyActive = false;
                }
            }
        }
    }

    void AdaptNoiseFloorLocked(float rms)
    {
        float alpha = rms > noiseFloorRms ? 0.01F : 0.03F;
        noiseFloorRms = Math.Clamp(noiseFloorRms * (1F - alpha) + rms * alpha, 0.0002F, 0.03F);
    }

    void DecodeOnlineAndEndpoint(List<Result> partials, List<Result> finals)
    {
        long decodeStart = Stopwatch.GetTimestamp();
        int iterations = 0;
        string text;
        bool endpoint;
        lock (DecodeGate)
        {
            while (onlineRecognizer.IsReady(onlineStream))
            {
                onlineRecognizer.Decode(onlineStream);
                iterations++;
            }
            text = (onlineRecognizer.GetResult(onlineStream).Text ?? "").Trim();
            endpoint = onlineRecognizer.IsEndpoint(onlineStream);
        }
        long now = Stopwatch.GetTimestamp();
        double decodeMs = ElapsedMs(decodeStart, now);
        double firstPartialMs = -1, finalMs = -1;
        bool reportPartial = text.Length != 0 && text != partial;

        lock (stateGate)
        {
            decodeIterations += iterations;
            lastDecodeMs = decodeMs;
            if (decodeMs > maxDecodeMs) maxDecodeMs = decodeMs;
            if (reportPartial)
            {
                if (!firstPartialReported)
                {
                    firstPartialReported = true;
                    currentFirstPartialMs = firstSpeechTimestamp >= 0 ? ElapsedMs(firstSpeechTimestamp, now) : -1;
                    lastFirstPartialMs = currentFirstPartialMs;
                }
                firstPartialMs = currentFirstPartialMs;
            }
            else firstPartialMs = currentFirstPartialMs;
            if (endpoint)
            {
                endpointCount++;
                if (lastSpeechTimestamp >= 0) finalMs = ElapsedMs(lastSpeechTimestamp, now);
                if (text.Length != 0) lastFinalMs = finalMs;
                else emptyEndpointCount++;
            }
        }

        if (reportPartial)
        {
            partial = text;
            partials.Add(new Result(text, firstPartialMs, -1));
        }

        if (endpoint)
        {
            if (text.Length != 0) finals.Add(new Result(text, firstPartialMs, finalMs));
            lock (DecodeGate) onlineRecognizer.Reset(onlineStream);
            partial = "";
            samplesSinceDecode = 0;
            lock (stateGate)
            {
                firstSpeechTimestamp = -1;
                lastSpeechTimestamp = -1;
                firstPartialReported = false;
                currentFirstPartialMs = -1;
                speechEnergyActive = false;
            }
        }
    }

    static float Rms(float[] samples)
    {
        if (samples.Length == 0) return 0;
        double sum = 0;
        for (int i = 0; i < samples.Length; i++) sum += samples[i] * (double)samples[i];
        return (float)Math.Sqrt(sum / samples.Length);
    }

    static double ElapsedMs(long start, long end) => (end - start) * 1000.0 / Stopwatch.Frequency;

    static void Raise(Action<Result> handlers, Result result)
    {
        if (handlers == null) return;
        foreach (Action<Result> handler in handlers.GetInvocationList())
        {
            try { handler(result); } catch { }
        }
    }

    void RaiseFailed(string message)
    {
        var handlers = Failed;
        if (handlers == null) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try { handler(message); } catch { }
        }
    }

    public MetricsSnapshot Metrics
    {
        get { lock (stateGate) return new MetricsSnapshot(this); }
    }

    public void Reset()
    {
        string failure = null;
        Interlocked.Increment(ref generation);
        Interlocked.Increment(ref groqSeq);
        CancellationTokenSource oldGroq;
        lock (stateGate) { oldGroq = groqCts; groqCts = null; }
        try { oldGroq?.Cancel(); oldGroq?.Dispose(); } catch { }
        lock (queueGate) { pending.Clear(); queuedChunks = 0; }
        lock (engineGate)
        {
            partial = "";
            samplesSinceDecode = 0;
            vadFrameFill = 0;
            sileroWasSpeaking = false;
            activeSpeech.Clear();
            pendingTurn.Clear();
            pendingSilenceSamples = 0;
            sileroSamplesSincePartial = 0;
            preRollCount = 0;
            preRollPos = 0;
            ResetOfflineUtteranceState();
            try { sileroVad?.Reset(); } catch { }
            if (UsingEarlybird) { earlybirdStreamActive = false; earlybirdLastPartial = ""; try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { } }
            lock (stateGate)
            {
                firstSpeechTimestamp = -1;
                lastSpeechTimestamp = -1;
                firstPartialReported = false;
                currentFirstPartialMs = -1;
                speechEnergyActive = false;
            }
            if (!disposed && IsAvailable && !isOffline && onlineStream != null && onlineRecognizer != null)
            {
                try { lock (DecodeGate) onlineRecognizer.Reset(onlineStream); }
                catch (Exception ex) { lock (stateGate) runtimeErrorCount++; failure = ex.GetBaseException().Message; }
            }
        }
        if (failure != null) RaiseFailed(failure);
    }

    public void Dispose()
    {
        lock (stateGate)
        {
            if (disposed) return;
            disposed = true;
            IsAvailable = false;
        }
        lifetime.Cancel();
        Interlocked.Increment(ref groqSeq);
        CancellationTokenSource oldGroq;
        lock (stateGate) { oldGroq = groqCts; groqCts = null; }
        try { oldGroq?.Cancel(); oldGroq?.Dispose(); } catch { }
        try { audioAvailable.Set(); } catch { }

        bool finished = true;
        if (worker != null && Task.CurrentId != worker.Id)
        {
            try { finished = worker.Wait(2000); }
            catch { finished = true; }
        }

        if (finished)
        {
            lock (engineGate)
            {
                try { onlineStream?.Dispose(); } catch { }
                onlineStream = null;
                try { sileroVad?.Dispose(); } catch { }
                sileroVad = null;
            }
            lock (queueGate) pending.Clear();
            try { audioAvailable.Dispose(); } catch { }
            lifetime.Dispose();
        }
    }
}
