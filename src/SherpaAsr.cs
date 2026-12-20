using System.Diagnostics;
using SherpaOnnx;

namespace Lightning;

/// <summary>
/// Local streaming speech recognizer backed by a sherpa-onnx online transducer.
/// Input must already be 16 kHz mono. Decode work runs on one bounded worker so
/// audio capture callbacks are not blocked by ONNX inference. Confidence is null
/// because sherpa-onnx 2.0.4 does not expose confidence for online transducers.
/// </summary>
public sealed class SherpaAsr : IDisposable
{
    static readonly object SharedGate = new();
    static readonly object DecodeGate = new();
    static readonly Dictionary<string, OnlineRecognizer> SharedRecognizers = new(StringComparer.OrdinalIgnoreCase);

    public const int SampleRate = 16000;
    public const string DefaultModelFolderName = "sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06";
    const int MaxQueuedChunks = 128;
    const int DecodeQuantumSamples = 1600; // 100 ms at 16 kHz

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
    readonly OnlineRecognizer recognizer;
    readonly Task worker;
    OnlineStream stream;
    long generation;
    volatile bool disposed;
    string partial = "";
    int samplesSinceDecode;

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

        /// <summary>Milliseconds from estimated speech onset to the first non-empty partial; -1 when unavailable.</summary>
        public double FirstPartialMs { get; }

        /// <summary>Milliseconds from the last above-threshold speech audio to endpoint finalization; -1 when unavailable.</summary>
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
    public bool IsAvailable { get; private set; }
    public string LoadError { get; private set; } = "";

    /// <summary>Minimum RMS threshold used only for latency estimation; it never gates recognition. The effective threshold adapts upward with the observed noise floor.</summary>
    public float SpeechActivityRmsThreshold = 0.006F;

    public SherpaAsr(string modelDirectory = null, int numThreads = 2)
    {
        ModelDirectory = ResolveModelDirectory(modelDirectory);
        OnlineRecognizer shared = GetOrCreateRecognizer(ModelDirectory, numThreads, out string loadError);
        if (shared == null)
        {
            IsAvailable = false;
            LoadError = loadError;
            return;
        }
        recognizer = shared;
        try
        {
            stream = recognizer.CreateStream();
            IsAvailable = true;
            worker = Task.Run(WorkerLoop);
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            LoadError = ex.GetBaseException().Message;
        }
    }

    /// <summary>Loads the recognizer once at startup so the first Start does not wait seconds.</summary>
    public static bool Prewarm(string modelDirectory = null, int numThreads = 2)
    {
        string directory = ResolveModelDirectory(modelDirectory);
        return GetOrCreateRecognizer(directory, numThreads, out _) != null;
    }

    static OnlineRecognizer GetOrCreateRecognizer(string modelDirectory, int numThreads, out string loadError)
    {
        lock (SharedGate)
        {
            int threads = Math.Clamp(numThreads, 1, Math.Max(1, Environment.ProcessorCount));
            string key = modelDirectory + "|" + threads;
            if (SharedRecognizers.TryGetValue(key, out OnlineRecognizer existing))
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
                config.Rule1MinTrailingSilence = 2.4F;
                config.Rule2MinTrailingSilence = 1.0F;
                config.Rule3MinUtteranceLength = 20.0F;

                var created = new OnlineRecognizer(config);
                SharedRecognizers[key] = created;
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
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "models", DefaultModelFolderName));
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
            if (!float.IsFinite(value))
            {
                malformed = true;
                value = 0;
            }
            else if (value > 1F)
            {
                malformed = true;
                value = 1F;
            }
            else if (value < -1F)
            {
                malformed = true;
                value = -1F;
            }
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
                // Reset-discarded audio is intentional, not overload loss.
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
        Result partialResult = default;
        Result finalResult = default;
        bool hasPartial = false;
        bool hasFinal = false;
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
                UpdateSpeechActivity(rms, chunkStart, chunkEnd);

                stream.AcceptWaveform(SampleRate, item.Samples);
                samplesSinceDecode += item.Samples.Length;
                if (samplesSinceDecode >= DecodeQuantumSamples)
                {
                    samplesSinceDecode = 0;
                    DecodeAndEndpoint(itemGeneration, ref partialResult, ref finalResult, ref hasPartial, ref hasFinal);
                }
            }
            catch (Exception ex)
            {
                lock (stateGate) runtimeErrorCount++;
                failure = ex.GetBaseException().Message;
            }
        }

        // A concurrent Reset invalidates callbacks produced by pre-reset audio.
        if (itemGeneration == Interlocked.Read(ref generation))
        {
            if (hasPartial) Raise(PartialTextChanged, partialResult);
            if (hasFinal) Raise(UtteranceFinalized, finalResult);
        }
        if (failure != null) RaiseFailed(failure);
    }

    long firstSpeechTimestamp = -1;
    long lastSpeechTimestamp = -1;
    bool firstPartialReported;
    double currentFirstPartialMs = -1;
    float noiseFloorRms = 0.0018F;
    bool speechEnergyActive;

    // Latency-only voice activity estimate. Recognition receives every chunk regardless;
    // this adaptive hysteresis tracker merely keeps quiet-room noise from becoming the
    // measured speech endpoint while still seeing soft microphone speech.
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
                else
                {
                    AdaptNoiseFloorLocked(rms);
                }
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
                    // Do not learn the noise floor while inside a candidate utterance:
                    // low-energy phonemes would otherwise drag the estimate downward and
                    // then noise alone can hold the gate open forever.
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

    void DecodeAndEndpoint(long itemGeneration, ref Result partialResult, ref Result finalResult, ref bool hasPartial, ref bool hasFinal)
    {
        long decodeStart = Stopwatch.GetTimestamp();
        int iterations = 0;
        string text;
        bool endpoint;
        lock (DecodeGate)
        {
            while (recognizer.IsReady(stream))
            {
                recognizer.Decode(stream);
                iterations++;
            }
            text = (recognizer.GetResult(stream).Text ?? "").Trim();
            endpoint = recognizer.IsEndpoint(stream);
        }
        long now = Stopwatch.GetTimestamp();
        double decodeMs = ElapsedMs(decodeStart, now);
        double firstPartialMs = -1;
        double finalMs = -1;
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
            else
            {
                firstPartialMs = currentFirstPartialMs;
            }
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
            partialResult = new Result(text, firstPartialMs, -1);
            hasPartial = true;
        }

        if (endpoint)
        {
            if (text.Length != 0)
            {
                finalResult = new Result(text, firstPartialMs, finalMs);
                hasFinal = true;
            }
            lock (DecodeGate) recognizer.Reset(stream);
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
        lock (queueGate)
        {
            pending.Clear();
            queuedChunks = 0;
        }
        lock (engineGate)
        {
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
            if (!disposed && IsAvailable && stream != null && recognizer != null)
            {
                try { lock (DecodeGate) recognizer.Reset(stream); }
                catch (Exception ex)
                {
                    lock (stateGate) runtimeErrorCount++;
                    failure = ex.GetBaseException().Message;
                }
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
        try { audioAvailable.Set(); } catch { }

        bool finished = true;
        if (worker != null && Task.CurrentId != worker.Id)
        {
            try { finished = worker.Wait(2000); }
            catch { finished = true; }
        }

        // If a native decode ever outlives the shutdown bound, leave the native handles
        // allocated rather than freeing them underneath the worker.
        if (finished)
        {
            lock (engineGate)
            {
                try { stream?.Dispose(); } catch { }
                stream = null;
            }
            lock (queueGate) pending.Clear();
            try { audioAvailable.Dispose(); } catch { }
            lifetime.Dispose();
        }
    }
}
