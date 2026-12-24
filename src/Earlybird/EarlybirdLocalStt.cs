#nullable enable
using System.Text;
using System.Threading.Channels;

namespace Lightning.Earlybird;

/// <summary>
/// FIFO serial streaming controller for Earlybird-29M predictive local STT.
/// Processes audio on a single sequential background consumer so <see cref="EarlybirdStream"/>
/// is never touched concurrently, while allowing lock-minimal real-time feeds from audio callbacks.
/// </summary>
public sealed class EarlybirdLocalStt : IDisposable
{
    public static EarlybirdLocalStt Shared { get; } = new();

    /// <summary>
    /// Word confidence threshold above which Earlybird's transcript is trusted without Parakeet refinement.
    /// </summary>
    public const float HighConfidenceThreshold = 0.96f;

    /// <summary>
    /// Optional explicit directory override used when resolving Earlybird model assets.
    /// </summary>
    public string? OverrideModelDirectory { get; set; }

    public static string? ResolveModelDirectory(string? overrideDir = null) =>
        EarlybirdModel.ResolveModelDirectory(overrideDir);

    public static bool IsAvailableOnDisk(string? overrideDir = null) =>
        EarlybirdModel.IsAvailableOnDisk(overrideDir);

    /// <summary>
    /// Automatic 20 s context reset only runs on idle background speech (<c>!isCommandActive</c>)
    /// so active utterances are never wiped.
    /// </summary>
    public static bool ShouldAutoResetContext(double durationSeconds, bool isCommandActive) =>
        !isCommandActive && durationSeconds >= 20.0;

    /// <summary>
    /// Handoff rule for hybrid Earlybird + Parakeet refinement:
    /// when <paramref name="alwaysRefineNonTrivial"/> is <see langword="true"/> (default), refines every
    /// non-trivial command via Parakeet so confident 4-bit mishearings are still corrected; skips trivial
    /// single-step commands only when Earlybird is near-certain (<c>&gt;= 0.98</c>).
    /// </summary>
    public static bool ShouldRefineWithParakeet(
        EarlybirdUpdate? update,
        string commandText,
        string wakeWord,
        bool capturedViaWakeWord,
        float threshold = HighConfidenceThreshold,
        bool alwaysRefineNonTrivial = true)
    {
        float minConf = update is { Words.Count: > 0 }
            ? update.MinCommandWordConfidence(wakeWord, capturedViaWakeWord)
            : 0.0f;
        if (VoiceCommandParsers.ShouldSkipCloudRefine(commandText))
            return minConf < 0.98f;
        if (alwaysRefineNonTrivial)
            return true;
        if (update is null || update.Words.Count == 0)
            return true;
        return minConf < threshold;
    }

    public bool IsLoadedInRam => Volatile.Read(ref _isLoadedInRam);

    public event Action<EarlybirdUpdate>? UpdateReceived;

    private enum StreamEventKind : byte
    {
        Samples,
        SetDormantWakeBias,
        Reset,
        Finish,
    }

    private readonly struct EarlybirdStreamEvent
    {
        public readonly StreamEventKind Kind;
        public readonly float[]? Samples;
        public readonly string? Phrase;
        public readonly ulong Generation;
        public readonly ulong NextGeneration;
        public readonly bool IsCommandActive;
        public readonly bool IncludeGuess;
        public readonly Guid RequestId;

        private EarlybirdStreamEvent(
            StreamEventKind kind,
            float[]? samples,
            string? phrase,
            ulong generation,
            ulong nextGeneration,
            bool isCommandActive,
            bool includeGuess,
            Guid requestId)
        {
            Kind = kind;
            Samples = samples;
            Phrase = phrase;
            Generation = generation;
            NextGeneration = nextGeneration;
            IsCommandActive = isCommandActive;
            IncludeGuess = includeGuess;
            RequestId = requestId;
        }

        public static EarlybirdStreamEvent CreateSamples(float[] samples, ulong generation, bool isCommandActive, bool includeGuess) =>
            new(StreamEventKind.Samples, samples, null, generation, generation, isCommandActive, includeGuess, Guid.Empty);

        public static EarlybirdStreamEvent CreateSetDormantWakeBias(string? phrase) =>
            new(StreamEventKind.SetDormantWakeBias, null, phrase, 0, 0, false, false, Guid.Empty);

        public static EarlybirdStreamEvent CreateReset(ulong generation) =>
            new(StreamEventKind.Reset, null, null, generation, generation, false, false, Guid.Empty);

        public static EarlybirdStreamEvent CreateFinish(ulong generation, ulong nextGeneration, Guid requestId) =>
            new(StreamEventKind.Finish, null, null, generation, nextGeneration, false, false, requestId);
    }

    private sealed class FeedGate
    {
        private const long MaxQueuedSamples = 16_000L * 12L;
        private readonly object _lock = new();
        private ChannelWriter<EarlybirdStreamEvent>? _writer;
        private ulong _generation;
        private long _sessionId;
        private bool _isCommandActive;
        private bool _isGuessEnabled;
        private long _queuedSamples;

        public void Configure(ChannelWriter<EarlybirdStreamEvent>? writer, ulong generation, long sessionId)
        {
            lock (_lock)
            {
                _writer = writer;
                _generation = generation;
                _sessionId = sessionId;
                _queuedSamples = 0;
            }
        }

        public void OnSamplesConsumed(long sessionId, int sampleCount)
        {
            lock (_lock)
            {
                if (_sessionId != sessionId) return;
                _queuedSamples -= sampleCount;
                if (_queuedSamples < 0) _queuedSamples = 0;
            }
        }

        public void UpdateGeneration(ulong generation)
        {
            lock (_lock)
            {
                _generation = generation;
            }
        }

        public void SetCommandActive(bool active)
        {
            lock (_lock)
            {
                _isCommandActive = active;
            }
        }

        public void SetGuessEnabled(bool enabled)
        {
            lock (_lock)
            {
                _isGuessEnabled = enabled;
            }
        }

        public void PushPcm16(ReadOnlySpan<short> pcm16k)
        {
            ChannelWriter<EarlybirdStreamEvent>? writer;
            ulong gen;
            bool active;
            bool guessOn;
            long sessionId;
            lock (_lock)
            {
                writer = _writer;
                gen = _generation;
                active = _isCommandActive;
                guessOn = _isGuessEnabled;
                sessionId = _sessionId;
                if (writer is null || pcm16k.IsEmpty || _queuedSamples >= MaxQueuedSamples) return;
            }

            float[] floats = ConvertPcm16ToFloat(pcm16k);
            lock (_lock)
            {
                if (!object.ReferenceEquals(_writer, writer) || _sessionId != sessionId ||
                    _queuedSamples + floats.Length > MaxQueuedSamples)
                    return;
                if (writer.TryWrite(EarlybirdStreamEvent.CreateSamples(floats, gen, active, active && guessOn)))
                    _queuedSamples += floats.Length;
            }
        }

        public void PushFloat16k(ReadOnlySpan<float> samples)
        {
            ChannelWriter<EarlybirdStreamEvent>? writer;
            ulong gen;
            bool active;
            bool guessOn;
            long sessionId;
            lock (_lock)
            {
                writer = _writer;
                gen = _generation;
                active = _isCommandActive;
                guessOn = _isGuessEnabled;
                sessionId = _sessionId;
                if (writer is null || samples.IsEmpty || _queuedSamples >= MaxQueuedSamples) return;
            }

            float[] copy = new float[samples.Length];
            for (int i = 0; i < samples.Length; i++)
            {
                float v = samples[i];
                copy[i] = float.IsFinite(v) ? Math.Clamp(v, -1.0f, 1.0f) : 0.0f;
            }
            lock (_lock)
            {
                if (!object.ReferenceEquals(_writer, writer) || _sessionId != sessionId ||
                    _queuedSamples + copy.Length > MaxQueuedSamples)
                    return;
                if (writer.TryWrite(EarlybirdStreamEvent.CreateSamples(copy, gen, active, active && guessOn)))
                    _queuedSamples += copy.Length;
            }
        }
    }

    private readonly object _stateLock = new();
    private readonly object _streamSync = new();
    private readonly object _pendingLock = new();
    private readonly FeedGate _feedGate = new();
    private readonly Dictionary<Guid, (long SessionId, TaskCompletionSource<EarlybirdUpdate?> Tcs)> _pendingFinishes = new();

    // Protected by _stateLock
    private ChannelWriter<EarlybirdStreamEvent>? _writer;
    private CancellationTokenSource? _consumerCts;
    private Task? _consumerTask;
    private Action<EarlybirdUpdate>? _streamCallback;
    private ulong _streamGeneration;
    private ulong? _suppressedUpdateGeneration;
    private ulong _loadGeneration;
    private long _activeSessionId;
    private string? _currentDormantWakePhrase;
    private bool _disposed;

    // Protected by _streamSync
    private EarlybirdModel? _model;
    private EarlybirdStream? _stream;
    private ulong _activeGeneration;
    private string? _dormantWakePhrase;
    private int[] _dormantWakeTokenIds = Array.Empty<int>();
    private string _lastReportedCanonical = string.Empty;
    private string _lastReportedGuess = string.Empty;
    private string _pendingStableText = string.Empty;
    private int _pendingStableCount;
    private bool _isLoadedInRam;
    private const int PartialStabilitySteps = 2;

    public EarlybirdLocalStt()
    {
    }

    /// <summary>
    /// Update whether a user command/dictation utterance is currently active
    /// (guards the 20 s background context reset).
    /// </summary>
    public void SetCommandActive(bool active) => _feedGate.SetCommandActive(active);

    /// <summary>
    /// Gate next-word guess decoding (skipped when idle, after speculative target fired, or during live dictation).
    /// </summary>
    public void SetGuessEnabled(bool enabled) => _feedGate.SetGuessEnabled(enabled);

    /// <summary>
    /// Enables or disables lightweight dormant-only logit biasing for <paramref name="phrase"/>.
    /// Pass <c>null</c> whenever the session is awake or a command is active.
    /// </summary>
    public void SetDormantWakeBias(string? phrase)
    {
        string? trimmed = phrase?.Trim();
        string? effective = string.IsNullOrEmpty(trimmed) ? null : trimmed;
        ChannelWriter<EarlybirdStreamEvent>? writer;
        lock (_stateLock)
        {
            if (_disposed || string.Equals(effective, _currentDormantWakePhrase, StringComparison.Ordinal))
            {
                return;
            }
            _currentDormantWakePhrase = effective;
            writer = _writer;
        }
        if (writer is not null)
        {
            writer.TryWrite(EarlybirdStreamEvent.CreateSetDormantWakeBias(effective));
            return;
        }
        lock (_streamSync)
        {
            ApplyDormantWakeBiasLocked(effective);
        }
    }

    /// <summary>
    /// Immediately suppress any trailing partial callbacks from the current generation.
    /// </summary>
    public void SuppressUpdatesForCurrentGeneration()
    {
        lock (_stateLock)
        {
            _suppressedUpdateGeneration = _streamGeneration;
        }
    }

    /// <summary>
    /// Warm-load Earlybird weights into RAM on a background thread without starting a streaming loop.
    /// </summary>
    public Task<bool> WarmLoadAsync(string? overrideDir = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed))
            {
                return false;
            }

            try
            {
                EnsureModelLoaded(overrideDir ?? OverrideModelDirectory);
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Program.Log("Earlybird warm load failed: " + ex.Message);
                return false;
            }
        }, ct);
    }

    /// <summary>
    /// Load weights if not yet resident and start a fresh FIFO streaming loop for <paramref name="generation"/>.
    /// Returns <c>false</c> if model assets are unavailable or fail to load.
    /// </summary>
    public bool StartStream(ulong generation, Action<EarlybirdUpdate>? onUpdate = null)
    {
        if (Volatile.Read(ref _disposed))
        {
            return false;
        }

        string? overrideDir = OverrideModelDirectory;
        if (!IsAvailableOnDisk(overrideDir))
        {
            return false;
        }

        ChannelWriter<EarlybirdStreamEvent>? prevWriter = null;
        CancellationTokenSource? prevCts = null;
        Task? prevTask = null;
        TaskCompletionSource<EarlybirdUpdate?>[]? staleFinishes = null;

        try
        {
            // Hold _streamSync across model ensure + consumer publication so a concurrent
            // UnloadFromMemoryAsync cannot null _stream between load and first event.
            lock (_streamSync)
            {
                EnsureModelLoaded(overrideDir);
                _lastReportedCanonical = string.Empty;
                _lastReportedGuess = string.Empty;
                _pendingStableText = string.Empty;
                _pendingStableCount = 0;

                lock (_stateLock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    prevWriter = _writer;
                    prevCts = _consumerCts;
                    prevTask = _consumerTask;
                    staleFinishes = TakePendingFinishes(sessionIdFilter: null);
                    long sessionId = Interlocked.Increment(ref _activeSessionId);

                    _streamGeneration = generation;
                    _suppressedUpdateGeneration = null;
                    _streamCallback = onUpdate;

                    var channel = Channel.CreateUnbounded<EarlybirdStreamEvent>(new UnboundedChannelOptions
                    {
                        SingleReader = true,
                        SingleWriter = false,
                        AllowSynchronousContinuations = false,
                    });
                    var cts = new CancellationTokenSource();

                    _writer = channel.Writer;
                    _consumerCts = cts;
                    channel.Writer.TryWrite(EarlybirdStreamEvent.CreateReset(generation));
                    channel.Writer.TryWrite(EarlybirdStreamEvent.CreateSetDormantWakeBias(_currentDormantWakePhrase));
                    _feedGate.Configure(channel.Writer, generation, sessionId);

                    ChannelReader<EarlybirdStreamEvent> reader = channel.Reader;
                    CancellationToken token = cts.Token;
                    _consumerTask = Task.Run(() => ConsumeLoopAsync(reader, sessionId, token), CancellationToken.None);
                    _loadGeneration = unchecked(_loadGeneration + 1);
                }
            }
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Program.Log("Earlybird load failed: " + ex.Message);
            return false;
        }

        prevWriter?.TryComplete();
        CancelAndDisposeAfter(prevCts, prevTask);
        CancelFinishes(staleFinishes);
        return true;
    }

    /// <summary>
    /// Feed 16 kHz mono signed 16-bit PCM samples from an audio capture callback.
    /// </summary>
    public void FeedPcm16(ReadOnlySpan<short> pcm16k) => _feedGate.PushPcm16(pcm16k);

    /// <summary>
    /// Feed 16 kHz mono Float32 samples ([-1, 1]) from an audio capture callback.
    /// </summary>
    public void FeedFloat16k(ReadOnlySpan<float> samples) => _feedGate.PushFloat16k(samples);

    /// <summary>
    /// Reset encoder/decoder streaming state cleanly in O(1) for the next utterance.
    /// </summary>
    public void ResetStream()
    {
        lock (_stateLock)
        {
            if (_disposed || _writer is null)
            {
                return;
            }

            _streamGeneration = unchecked(_streamGeneration + 1);
            ulong gen = _streamGeneration;
            _writer.TryWrite(EarlybirdStreamEvent.CreateReset(gen));
            _feedGate.UpdateGeneration(gen);
        }
    }

    /// <summary>
    /// Flush any queued audio (&lt; 80 ms tail) and return the final <see cref="EarlybirdUpdate"/>.
    /// Immediately advances generation so trailing partials cannot re-enter capture, and guarantees
    /// completion even on cancellation, stream restart, or unload.
    /// </summary>
    public async Task<EarlybirdUpdate?> FinishCurrentUtteranceAsync(CancellationToken ct = default, ulong? expectedGeneration = null)
    {
        if (ct.IsCancellationRequested || Volatile.Read(ref _disposed))
        {
            return null;
        }

        ulong finishGen;
        ulong nextGen;
        Guid reqId = Guid.NewGuid();
        var tcs = new TaskCompletionSource<EarlybirdUpdate?>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool enqueued;

        lock (_stateLock)
        {
            if (_disposed || _writer is null)
            {
                return null;
            }

            if (expectedGeneration.HasValue && _streamGeneration != expectedGeneration.Value)
            {
                return null;
            }

            finishGen = _streamGeneration;
            nextGen = unchecked(_streamGeneration + 1);
            _streamGeneration = nextGen;
            _suppressedUpdateGeneration = finishGen;

            lock (_pendingLock)
            {
                _pendingFinishes[reqId] = (Volatile.Read(ref _activeSessionId), tcs);
            }

            enqueued = _writer.TryWrite(EarlybirdStreamEvent.CreateFinish(finishGen, nextGen, reqId));
            _feedGate.UpdateGeneration(nextGen);
        }

        if (!enqueued)
        {
            lock (_stateLock)
            {
                if (_streamGeneration == nextGen)
                {
                    _streamGeneration = finishGen;
                    if (_suppressedUpdateGeneration == finishGen) _suppressedUpdateGeneration = null;
                    _feedGate.UpdateGeneration(finishGen);
                }
            }
            ResolvePendingFinish(reqId, null);
            return null;
        }

        using CancellationTokenRegistration reg = ct.Register(static state =>
        {
            var (self, id) = ((EarlybirdLocalStt, Guid))state!;
            self.ResolvePendingFinish(id, null);
        }, (this, reqId));

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Immediately stop feeding and suppress all trailing updates for the current stream without
    /// unloading model weights from RAM.
    /// </summary>
    public void StopAndSuppress()
    {
        DetachConsumer(
            out ChannelWriter<EarlybirdStreamEvent>? prevWriter,
            out CancellationTokenSource? prevCts,
            out Task? prevTask,
            out TaskCompletionSource<EarlybirdUpdate?>[]? staleFinishes);
        prevWriter?.TryComplete();
        CancelAndDisposeAfter(prevCts, prevTask);
        CancelFinishes(staleFinishes);
    }

    /// <summary>
    /// Stop streaming, await consumer shutdown, drain pending finish continuations, and unload all
    /// Earlybird weights from RAM.
    /// </summary>
    public async Task UnloadFromMemoryAsync()
    {
        ulong targetLoadGen = DetachConsumer(
            out ChannelWriter<EarlybirdStreamEvent>? prevWriter,
            out CancellationTokenSource? prevCts,
            out Task? prevTask,
            out TaskCompletionSource<EarlybirdUpdate?>[]? staleFinishes);

        prevWriter?.TryComplete();
        CancelAndDisposeAfter(prevCts, prevTask);
        CancelFinishes(staleFinishes);

        if (prevTask is not null)
        {
            try
            {
                await prevTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        lock (_streamSync)
        {
            ulong currentLoadGen;
            lock (_stateLock)
            {
                currentLoadGen = _loadGeneration;
            }

            if (currentLoadGen == targetLoadGen)
            {
                _activeGeneration = unchecked(_activeGeneration + 1);
                _stream = null;
                _model = null;
                _dormantWakeTokenIds = Array.Empty<int>();
                _lastReportedCanonical = string.Empty;
                _lastReportedGuess = string.Empty;
                _pendingStableText = string.Empty;
                _pendingStableCount = 0;
                Volatile.Write(ref _isLoadedInRam, false);
            }
        }
    }

    /// <summary>
    /// One-shot offline transcription of 16 kHz mono signed 16-bit PCM audio.
    /// Runs on a dedicated fresh <see cref="EarlybirdStream"/> so it never disturbs an active live stream.
    /// </summary>
    public Task<string> TranscribeOfflinePcm16Async(short[] pcm16k, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pcm16k);
        ct.ThrowIfCancellationRequested();

        if (pcm16k.Length == 0)
        {
            return Task.FromResult(string.Empty);
        }

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            EarlybirdModel model = EnsureModelLoaded(OverrideModelDirectory);
            ct.ThrowIfCancellationRequested();
            float[] floats = ConvertPcm16ToFloat(pcm16k);
            EarlybirdUpdate update = model.Transcribe(floats, guessWords: 0);
            return update.Text;
        }, ct);
    }

    /// <summary>
    /// Span-aligned hybrid Earlybird + Parakeet merge.
    /// Keeps high-confidence Earlybird words intact and splices Parakeet replacement words only over
    /// contiguous low-confidence Earlybird word spans.
    /// </summary>
    public static string MergeParakeetSpan(
        IReadOnlyList<EarlybirdWord> earlybirdWords,
        string parakeetText,
        float confidenceThreshold = 0.88f)
    {
        string trimmedParakeet = EarlybirdTranscript.CollapseImmediateRepeats(parakeetText);
        if (earlybirdWords is null || earlybirdWords.Count == 0)
        {
            return trimmedParakeet;
        }

        var ebWords = new List<EarlybirdWord>(earlybirdWords.Count);
        for (int idx = 0; idx < earlybirdWords.Count; idx++)
        {
            EarlybirdWord w = earlybirdWords[idx];
            if (!string.IsNullOrWhiteSpace(w.Text))
            {
                ebWords.Add(w);
            }
        }

        if (ebWords.Count == 0)
        {
            return trimmedParakeet;
        }

        string ebText = JoinWordTexts(ebWords);
        string[] pkWords = trimmedParakeet.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (pkWords.Length == 0)
        {
            return ebText;
        }

        bool hasLowConf = false;
        bool hasHighConf = false;
        for (int idx = 0; idx < ebWords.Count; idx++)
        {
            if (ebWords[idx].Confidence < confidenceThreshold)
            {
                hasLowConf = true;
            }
            else
            {
                hasHighConf = true;
            }
        }

        if (!hasLowConf)
        {
            return ebText;
        }

        if (!hasHighConf)
        {
            if (ebWords.Count >= 5 && pkWords.Length < ebWords.Count * 0.65)
            {
                return ebText;
            }

            return string.Join(" ", pkWords);
        }

        static string Norm(string word)
        {
            string lower = word.ToLowerInvariant();
            var sb = new StringBuilder(lower.Length);
            for (int cIdx = 0; cIdx < lower.Length; cIdx++)
            {
                char c = lower[cIdx];
                if (char.IsLetter(c) || char.IsNumber(c) || c == '\'')
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        var ebNorm = new string[ebWords.Count];
        for (int idx = 0; idx < ebWords.Count; idx++)
        {
            ebNorm[idx] = Norm(ebWords[idx].Text);
        }

        var pkNorm = new string[pkWords.Length];
        for (int idx = 0; idx < pkWords.Length; idx++)
        {
            pkNorm[idx] = Norm(pkWords[idx]);
        }

        int? FindSingle(string target, int cursor, bool allowGlobalFallback)
        {
            if (target.Length == 0)
            {
                return null;
            }

            int localStart = Math.Max(0, cursor - 2);
            int localEnd = Math.Min(pkNorm.Length, cursor + 8);
            int? bestIdx = null;
            int bestDist = int.MaxValue;

            for (int k = localStart; k < localEnd; k++)
            {
                if (string.Equals(pkNorm[k], target, StringComparison.Ordinal))
                {
                    int dist = Math.Abs(k - cursor);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestIdx = k;
                    }
                }
            }

            if (bestIdx.HasValue)
            {
                return bestIdx;
            }

            if (!allowGlobalFallback)
            {
                return null;
            }

            for (int k = 0; k < pkNorm.Length; k++)
            {
                if (string.Equals(pkNorm[k], target, StringComparison.Ordinal))
                {
                    int dist = Math.Abs(k - cursor);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestIdx = k;
                    }
                }
            }

            return bestIdx;
        }

        int? FindPair(string first, string second, int cursor, bool allowGlobalFallback)
        {
            if (first.Length == 0 || second.Length == 0 || pkNorm.Length < 2)
            {
                return null;
            }

            int localStart = Math.Max(0, cursor - 3);
            int localEnd = Math.Min(pkNorm.Length - 1, cursor + 8);
            int? bestIdx = null;
            int bestDist = int.MaxValue;

            for (int k = localStart; k < localEnd; k++)
            {
                if (string.Equals(pkNorm[k], first, StringComparison.Ordinal)
                    && string.Equals(pkNorm[k + 1], second, StringComparison.Ordinal))
                {
                    int dist = Math.Abs(k - cursor);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestIdx = k;
                    }
                }
            }

            if (bestIdx.HasValue)
            {
                return bestIdx;
            }

            if (!allowGlobalFallback)
            {
                return null;
            }

            for (int k = 0; k < pkNorm.Length - 1; k++)
            {
                if (string.Equals(pkNorm[k], first, StringComparison.Ordinal)
                    && string.Equals(pkNorm[k + 1], second, StringComparison.Ordinal))
                {
                    int dist = Math.Abs(k - cursor);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestIdx = k;
                    }
                }
            }

            return bestIdx;
        }

        var outWords = new List<string>(ebWords.Count + 4);
        int pkCursor = 0;
        int i = 0;

        while (i < ebWords.Count)
        {
            if (ebWords[i].Confidence >= confidenceThreshold)
            {
                outWords.Add(ebWords[i].Text);
                string target = ebNorm[i];
                if (target.Length > 0)
                {
                    int scanEnd = Math.Min(pkNorm.Length, pkCursor + 5);
                    for (int k = pkCursor; k < scanEnd; k++)
                    {
                        if (string.Equals(pkNorm[k], target, StringComparison.Ordinal))
                        {
                            pkCursor = k + 1;
                            break;
                        }
                    }
                }

                i++;
                continue;
            }

            // Contiguous low-confidence span [i, spanEnd)
            int spanEnd = i + 1;
            while (spanEnd < ebWords.Count && ebWords[spanEnd].Confidence < confidenceThreshold)
            {
                spanEnd++;
            }

            int spanLen = spanEnd - i;

            // Resolve left boundary in pkWords
            int? pkStart = null;
            if (i == 0)
            {
                pkStart = 0;
            }
            else if (i >= 2
                && ebWords[i - 2].Confidence >= confidenceThreshold
                && ebWords[i - 1].Confidence >= confidenceThreshold
                && FindPair(ebNorm[i - 2], ebNorm[i - 1], Math.Max(0, pkCursor - 2), true) is int pairIdx)
            {
                pkStart = pairIdx + 2;
            }
            else if (FindSingle(ebNorm[i - 1], Math.Max(0, pkCursor - 1), true) is int singleIdx)
            {
                pkStart = singleIdx + 1;
            }
            if (pkStart is int startClamp)
            {
                // A global fallback match must never move behind already-emitted Parakeet words.
                if (startClamp < pkCursor) pkStart = pkCursor;
                else if (startClamp > pkWords.Length) pkStart = pkWords.Length;
            }

            // Resolve right boundary in pkWords
            int? pkEnd = null;
            if (spanEnd == ebWords.Count)
            {
                pkEnd = pkWords.Length;
            }
            else
            {
                int searchFrom = pkStart ?? pkCursor;
                if (spanEnd + 1 < ebWords.Count
                    && ebWords[spanEnd + 1].Confidence >= confidenceThreshold
                    && searchFrom + 1 < pkNorm.Length)
                {
                    for (int k = searchFrom; k < pkNorm.Length - 1; k++)
                    {
                        if (string.Equals(pkNorm[k], ebNorm[spanEnd], StringComparison.Ordinal)
                            && string.Equals(pkNorm[k + 1], ebNorm[spanEnd + 1], StringComparison.Ordinal))
                        {
                            pkEnd = k;
                            break;
                        }
                    }
                }

                if (!pkEnd.HasValue && searchFrom < pkNorm.Length)
                {
                    for (int k = searchFrom; k < pkNorm.Length; k++)
                    {
                        if (string.Equals(pkNorm[k], ebNorm[spanEnd], StringComparison.Ordinal))
                        {
                            pkEnd = k;
                            break;
                        }
                    }
                }
            }

            if (pkStart is int s && pkEnd is int e && s <= e && s >= 0 && e <= pkWords.Length)
            {
                int repLen = e - s;
                int maxAllowed = Math.Max(spanLen + 4, spanLen * 3);
                if (repLen > 0 && repLen <= maxAllowed)
                {
                    for (int k = s; k < e; k++)
                    {
                        outWords.Add(pkWords[k]);
                    }

                    pkCursor = e;
                }
                else
                {
                    for (int k = i; k < spanEnd; k++)
                    {
                        outWords.Add(ebWords[k].Text);
                    }
                }
            }
            else
            {
                for (int k = i; k < spanEnd; k++)
                {
                    outWords.Add(ebWords[k].Text);
                }
            }

            i = spanEnd;
        }

        return EarlybirdTranscript.CollapseImmediateRepeats(string.Join(" ", outWords));
    }

    public void Dispose()
    {
        ChannelWriter<EarlybirdStreamEvent>? prevWriter;
        CancellationTokenSource? prevCts;
        Task? prevTask;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            Interlocked.Increment(ref _activeSessionId);
            _streamGeneration = unchecked(_streamGeneration + 1);
            _suppressedUpdateGeneration = _streamGeneration;
            _streamCallback = null;
            _feedGate.SetCommandActive(false);
            _feedGate.SetGuessEnabled(false);
            _feedGate.Configure(null, _streamGeneration, Volatile.Read(ref _activeSessionId));
            prevWriter = _writer;
            prevCts = _consumerCts;
            prevTask = _consumerTask;
            _writer = null;
            _consumerCts = null;
            _consumerTask = null;
        }

        UpdateReceived = null;
        prevWriter?.TryComplete();
        CancelAndDisposeAfter(prevCts, prevTask);
        DrainAllPendingFinishes();

        lock (_streamSync)
        {
            _stream = null;
            _model = null;
            _dormantWakeTokenIds = Array.Empty<int>();
            _lastReportedCanonical = string.Empty;
            _lastReportedGuess = string.Empty;
            _pendingStableText = string.Empty;
            _pendingStableCount = 0;
            Volatile.Write(ref _isLoadedInRam, false);
        }
    }

    private EarlybirdModel EnsureModelLoaded(string? overrideDir)
    {
        lock (_streamSync)
        {
            lock (_stateLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _loadGeneration = unchecked(_loadGeneration + 1);
            }

            if (_model is null)
            {
                EarlybirdModel loaded = EarlybirdModel.LoadDefault(overrideDir);
                _model = loaded;
                EarlybirdStream created = loaded.MakeStream(guessWords: 2);
                if (_dormantWakePhrase is not null)
                {
                    _dormantWakeTokenIds = loaded.Tokenizer.WakeBiasTokenIds(_dormantWakePhrase);
                    created.SetDormantWakeBias(_dormantWakeTokenIds);
                }
                _stream = created;
                Volatile.Write(ref _isLoadedInRam, true);
            }

            return _model;
        }
    }

    private ulong DetachConsumer(
        out ChannelWriter<EarlybirdStreamEvent>? prevWriter,
        out CancellationTokenSource? prevCts,
        out Task? prevTask,
        out TaskCompletionSource<EarlybirdUpdate?>[]? staleFinishes)
    {
        lock (_stateLock)
        {
            ulong targetLoadGen = _loadGeneration;
            Interlocked.Increment(ref _activeSessionId);
            _streamGeneration = unchecked(_streamGeneration + 1);
            _suppressedUpdateGeneration = _streamGeneration;
            _streamCallback = null;
            _feedGate.SetCommandActive(false);
            _feedGate.SetGuessEnabled(false);
            _feedGate.Configure(null, _streamGeneration, Volatile.Read(ref _activeSessionId));
            prevWriter = _writer;
            prevCts = _consumerCts;
            prevTask = _consumerTask;
            staleFinishes = TakePendingFinishes(sessionIdFilter: null);
            _writer = null;
            _consumerCts = null;
            _consumerTask = null;
            return targetLoadGen;
        }
    }

    private async Task ConsumeLoopAsync(ChannelReader<EarlybirdStreamEvent> reader, long sessionId, CancellationToken ct)
    {
        try
        {
            await foreach (EarlybirdStreamEvent ev in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _activeSessionId) != sessionId)
                {
                    break;
                }

                EarlybirdUpdate? updateToEmit = null;
                ulong updateGen = 0;
                Guid? finishReqId = null;
                EarlybirdUpdate? finishResult = null;

                lock (_streamSync)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _activeSessionId) != sessionId)
                    {
                        break;
                    }

                    switch (ev.Kind)
                    {
                        case StreamEventKind.Samples:
                        {
                            if (ev.Generation != _activeGeneration || _stream is null || ev.Samples is null)
                            {
                                break;
                            }

                            _stream.SetDormantWakeBiasEnabled(!ev.IsCommandActive);

                            if (ShouldAutoResetContext(_stream.DurationSeconds, ev.IsCommandActive))
                            {
                                _stream.Reset();
                                _lastReportedCanonical = string.Empty;
                                _lastReportedGuess = string.Empty;
                                _pendingStableText = string.Empty;
                                _pendingStableCount = 0;
                            }

                            EarlybirdUpdate? latest;
                            if (ev.Samples.Length >= EarlybirdModel.StepSamples * 2)
                            {
                                latest = _stream.FeedBatch(ev.Samples, includeGuess: ev.IncludeGuess);
                            }
                            else
                            {
                                IReadOnlyList<EarlybirdUpdate> updates = _stream.Feed(ev.Samples, includeGuess: ev.IncludeGuess);
                                latest = updates.Count > 0 ? updates[^1] : null;
                            }

                            if (latest is not null && IsPlausibleUpdate(latest))
                            {
                                string canonicalText = EarlybirdTranscript.CanonicalKey(latest.Text);
                                string guessKey = EarlybirdTranscript.CanonicalKey(JoinWordTexts(latest.Guess));
                                if (canonicalText.Length > 0)
                                {
                                    if (!string.Equals(canonicalText, _pendingStableText, StringComparison.Ordinal))
                                    {
                                        _pendingStableText = canonicalText;
                                        _pendingStableCount = 1;
                                    }
                                    else if (_pendingStableCount < PartialStabilitySteps)
                                    {
                                        _pendingStableCount++;
                                    }

                                    bool textChanged = !string.Equals(canonicalText, _lastReportedCanonical, StringComparison.Ordinal);
                                    bool guessChanged = !string.Equals(guessKey, _lastReportedGuess, StringComparison.Ordinal);
                                    bool extendsReported = _lastReportedCanonical.Length > 0 &&
                                        canonicalText.StartsWith(_lastReportedCanonical + " ", StringComparison.Ordinal);
                                    bool stable = _pendingStableCount >= PartialStabilitySteps || extendsReported;
                                    if ((textChanged || guessChanged) && stable)
                                    {
                                        _lastReportedCanonical = canonicalText;
                                        _lastReportedGuess = guessKey;
                                        updateToEmit = latest;
                                        updateGen = ev.Generation;
                                    }
                                }
                            }

                            break;
                        }

                        case StreamEventKind.SetDormantWakeBias:
                        {
                            string? trimmed = ev.Phrase?.Trim();
                            ApplyDormantWakeBiasLocked(string.IsNullOrEmpty(trimmed) ? null : trimmed);
                            break;
                        }

                        case StreamEventKind.Reset:
                            _activeGeneration = ev.Generation;
                            _stream?.Reset();
                            _lastReportedCanonical = string.Empty;
                            _lastReportedGuess = string.Empty;
                            _pendingStableText = string.Empty;
                            _pendingStableCount = 0;
                            break;

                        case StreamEventKind.Finish:
                            finishReqId = ev.RequestId;
                            if (ev.Generation == _activeGeneration)
                            {
                                if (_stream is not null && HasPendingFinish(ev.RequestId))
                                {
                                    finishResult = _stream.Finish();
                                }

                                _activeGeneration = ev.NextGeneration;
                                _stream?.Reset();
                                _lastReportedCanonical = string.Empty;
                                _lastReportedGuess = string.Empty;
                                _pendingStableText = string.Empty;
                                _pendingStableCount = 0;
                            }

                            break;
                    }
                }

                if (ev.Kind == StreamEventKind.Samples && ev.Samples is not null)
                {
                    _feedGate.OnSamplesConsumed(sessionId, ev.Samples.Length);
                }

                if (finishReqId.HasValue)
                {
                    ResolvePendingFinish(finishReqId.Value, finishResult);
                }

                if (updateToEmit is not null)
                {
                    Action<EarlybirdUpdate>? cb = null;
                    Action<EarlybirdUpdate>? evt = null;
                    lock (_stateLock)
                    {
                        if (Volatile.Read(ref _activeSessionId) == sessionId && ShouldDeliverUpdateLocked(updateGen))
                        {
                            cb = _streamCallback;
                            evt = UpdateReceived;
                        }
                    }

                    try { cb?.Invoke(updateToEmit); } catch { }
                    try { evt?.Invoke(updateToEmit); } catch { }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Program.Log("Earlybird consumer error: " + ex.Message);
        }
        finally
        {
            CancelFinishes(TakePendingFinishes(sessionIdFilter: sessionId));
        }
    }

    private void ApplyDormantWakeBiasLocked(string? effective)
    {
        if (!string.Equals(effective, _dormantWakePhrase, StringComparison.Ordinal)
            || (effective is not null && _dormantWakeTokenIds.Length == 0 && _model is not null))
        {
            _dormantWakePhrase = effective;
            _dormantWakeTokenIds = (effective is not null && _model is not null)
                ? _model.Tokenizer.WakeBiasTokenIds(effective)
                : Array.Empty<int>();
        }
        _stream?.SetDormantWakeBias(_dormantWakeTokenIds);
    }

    private bool ShouldDeliverUpdateLocked(ulong eventGen) =>
        !_disposed
        && _streamGeneration == eventGen
        && (!_suppressedUpdateGeneration.HasValue || eventGen != _suppressedUpdateGeneration.Value);

    private bool HasPendingFinish(Guid requestId)
    {
        lock (_pendingLock)
        {
            return _pendingFinishes.ContainsKey(requestId);
        }
    }

    private void ResolvePendingFinish(Guid requestId, EarlybirdUpdate? update)
    {
        TaskCompletionSource<EarlybirdUpdate?>? tcs = null;
        lock (_pendingLock)
        {
            if (_pendingFinishes.Remove(requestId, out (long SessionId, TaskCompletionSource<EarlybirdUpdate?> Tcs) entry))
            {
                tcs = entry.Tcs;
            }
        }

        tcs?.TrySetResult(update);
    }

    private void DrainAllPendingFinishes() =>
        CancelFinishes(TakePendingFinishes(sessionIdFilter: null));

    private TaskCompletionSource<EarlybirdUpdate?>[]? TakePendingFinishes(long? sessionIdFilter)
    {
        lock (_pendingLock)
        {
            if (_pendingFinishes.Count == 0)
            {
                return null;
            }

            if (!sessionIdFilter.HasValue)
            {
                var all = new TaskCompletionSource<EarlybirdUpdate?>[_pendingFinishes.Count];
                int idx = 0;
                foreach (var entry in _pendingFinishes.Values)
                {
                    all[idx++] = entry.Tcs;
                }

                _pendingFinishes.Clear();
                return all;
            }

            long target = sessionIdFilter.Value;
            List<Guid>? keysToRemove = null;
            List<TaskCompletionSource<EarlybirdUpdate?>>? matched = null;
            foreach (var kvp in _pendingFinishes)
            {
                if (kvp.Value.SessionId == target)
                {
                    keysToRemove ??= new List<Guid>();
                    matched ??= new List<TaskCompletionSource<EarlybirdUpdate?>>();
                    keysToRemove.Add(kvp.Key);
                    matched.Add(kvp.Value.Tcs);
                }
            }

            if (keysToRemove is null || matched is null)
            {
                return null;
            }

            for (int i = 0; i < keysToRemove.Count; i++)
            {
                _pendingFinishes.Remove(keysToRemove[i]);
            }

            return matched.ToArray();
        }
    }

    private static void CancelFinishes(TaskCompletionSource<EarlybirdUpdate?>[]? drained)
    {
        if (drained is null)
        {
            return;
        }

        for (int i = 0; i < drained.Length; i++)
        {
            drained[i].TrySetResult(null);
        }
    }

    private static float[] ConvertPcm16ToFloat(ReadOnlySpan<short> pcm16k)
    {
        var floats = new float[pcm16k.Length];
        const float scale = 1.0f / 32768.0f;
        for (int i = 0; i < pcm16k.Length; i++)
        {
            floats[i] = pcm16k[i] * scale;
        }

        return floats;
    }

    private static bool IsPlausibleUpdate(EarlybirdUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.Text)) return false;
        if (update.Words.Count == 0) return true;
        float maxConf = 0f;
        for (int i = 0; i < update.Words.Count; i++)
        {
            float c = update.Words[i].Confidence;
            if (float.IsFinite(c) && c > maxConf) maxConf = c;
        }

        // Drop single-token low-confidence noise partials while keeping multi-word growth and finals.
        return update.Words.Count > 1 || maxConf >= 0.35f;
    }

    private static string JoinWordTexts(IReadOnlyList<EarlybirdWord> words)
    {
        if (words.Count == 0)
        {
            return string.Empty;
        }

        if (words.Count == 1)
        {
            return words[0].Text;
        }

        var sb = new StringBuilder(words.Count * 6);
        for (int i = 0; i < words.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(words[i].Text);
        }

        return sb.ToString();
    }

    private static void CancelAndDisposeAfter(CancellationTokenSource? cts, Task? task)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (task is null || task.IsCompleted)
        {
            cts.Dispose();
            return;
        }

        _ = task.ContinueWith(
            static (_, state) =>
            {
                try { ((CancellationTokenSource)state!).Dispose(); } catch (ObjectDisposedException) { }
            },
            cts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
