using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SherpaOnnx;

namespace Lightning;

/// <summary>
/// 100% local speech recognizer backed by sherpa-onnx 2.0.4 + local GPU whisper.cpp.
/// Pipeline:
/// 1. Neural Silero VAD (models/audio/silero_vad.onnx) cleanly segments human speech from fan/key/room noise.
/// 2. Optional neural speech denoiser: DPDFNet8 (models/audio/dpdfnet8.onnx, FEATHER_DENOISER=dpdfnet) or GTCRN
///    (models/audio/gtcrn_simple.onnx, FEATHER_DENOISER=gtcrn / legacy FEATHER_GTCRN=1); default off until A/B benchmarked.
/// 3. Final transcription uses local GPU whisper.cpp large-v3-turbo fused with local English-only Parakeet TDT v2 (or v3/Kroko).
/// </summary>
public sealed class SherpaAsr : IDisposable
{
    static readonly object SharedGate = new();
    static readonly object DecodeGate = new();
    static readonly object DenoiseGate = new();
    static readonly Dictionary<string, OnlineRecognizer> SharedOnline = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, OfflineRecognizer> SharedOffline = new(StringComparer.OrdinalIgnoreCase);
    static OfflineSpeechDenoiser SharedDenoiser;
    static string SharedDenoiserMode = "";
    static bool DenoiserChecked;
    const float DefaultDpdfAttenuationLimitDb = 12F; // gentle attenuation: strips room noise/music without distorting quiet speech

    public const int SampleRate = 16000;
    public const string DefaultModelFolderName = "sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06";
    public static readonly string ParakeetV2RelativePath = Path.Combine("parakeet", "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8");
    public static readonly string ParakeetModelRelativePath = Path.Combine("parakeet", "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8");

    const int MaxQueuedChunks = 300;             // 6.0 s headroom so a 2.8 s Whisper timeout never drops next utterance
    const int DecodeQuantumSamples = 1600;       // 100 ms for streaming Kroko
    const int SileroWindowSamples = 512;         // 32 ms at 16 kHz (required by Silero VAD)
    const int PreRollCapacity = 7200;            // 450 ms fallback energy-VAD pre-roll
    const int MinSpeechSamples = 2240;           // 140 ms voiced minimum
    const int ShortCommandSilenceSamples = 5760; // 360 ms silence endpoint (matches Echo adaptive complete cutoff)
    const int EndpointSilenceSamples = 7680;     // 480 ms silence endpoint for quiet/longer speech
    const int PartialIntervalSamples = 6400;     // ~400 ms progressive partial cadence for live streaming
    const int MinPartialSpeechSamples = 4800;    // 300 ms before first live partial
    const int FirstPartialSpeechSamples = 4096;  // 256 ms voiced before first live partial (cuts onset->partial without opening on a single click/syllable)
    const int MaxUtteranceSamples = 10 * SampleRate;
    const int TailPadSamples = 2560;             // 160 ms zero tail for clean TDT final token
    const float MinNoiseFloorRms = 0.0010F;      // floor never collapses below 1.0e-3 (0.0005 collapse stays fixed)
    const float MaxNoiseFloorRms = 0.0060F;      // playback/music can never ratchet the floor toward 0.013
    const float StationaryRoomToneCrest = 2.6F;  // only low-crest room tone may raise the tracked floor
    const int NoiseFloorHistoryFrames = 96;      // ~3 s of 32 ms frames for the quiet-percentile tracker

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
    CancellationTokenSource activeWhisperCts;
    long activeItemGeneration;
    volatile TaskCompletionSource<bool> processEmitBarrier;
    readonly OnlineRecognizer onlineRecognizer;
    readonly OfflineRecognizer offlineRecognizer;
    readonly OfflineSpeechDenoiser denoiser;
    readonly bool isOffline;
    // Opt-in (FEATHER_KROKO_PARTIALS=1) streaming partials alongside the Parakeet+Whisper final path.
    OnlineRecognizer krokoPartialRecognizer;
    OnlineStream krokoPartialStream;
    int krokoPartialSamplesSinceDecode;
    bool krokoResetPending;
    string krokoLastPartial = "";
    readonly Task worker;
    OnlineStream onlineStream;
    VoiceActivityDetector sileroVad;
    long generation;
    long utteranceSerial;
    volatile bool disposed;
    string partial = "";
    int samplesSinceDecode;
    readonly bool playbackFeed;
    readonly object partialResultGate = new();
    string pendingPartialText;
    long pendingPartialGen;
    long pendingPartialSerial;
    long pendingPartialEpoch;
    int pendingPartialBufferLen = -1;
    long partialEpoch;
    int partialDecodeBusy;
    volatile bool partialCadenceRetry;
    volatile bool partialDecodeGateSkipped;
    readonly List<Result> chunkPartials = new();
    readonly List<Result> chunkFinals = new();

    // Silero VAD framing buffer + Smart Turn continuation hold buffer
    readonly float[] vadFrame = new float[SileroWindowSamples];
    readonly float[] vadNormScratch = new float[SileroWindowSamples];
    int vadFrameFill;
    bool sileroWasSpeaking;
    readonly List<float> activeSpeech = new(SampleRate * 4);
    readonly List<float> pendingTurn = new(SampleRate * 4);
    readonly List<float> sileroMirror = new(SampleRate * 4);
    bool sileroMirrorActive;
    int sileroTrailingSilenceSamples;
    bool sileroTrailingSpeculativeStarted;
    long sileroLastSpeculativeStartTicks;
    int sileroVoicedSamplesAtLastSpeculative;
    bool energyTrailingSpeculativeStarted;
    int sileroVoicedSamples;
    int pendingSilenceSamples;
    int pendingTurnAgeSamples;
    int sileroFalseSpeechSamples;
    int sileroOnsetConfirmSamples;
    int sileroIdleCalmFrames;
    internal const int SileroIdleCalmResetFrames = 30; // ~960 ms of uninterrupted silence resets Silero LSTM state (TerpPilot ears.py)
    long lastSileroIdleResetLogTicks;
    int suppressedSileroIdleResets;
    internal static bool UseRawAudio =>
        !string.Equals(Environment.GetEnvironmentVariable("FEATHER_ASR_RAW_AUDIO"), "0", StringComparison.OrdinalIgnoreCase);
    const int SmartTurnHoldSamples = 11200; // 700 ms max extra wait so mid-sentence pauses aren't cut off (matches Benson v0.8.0)
    const int SpeculativeTrailingSilenceSamples = SileroWindowSamples * 6; // 192 ms trailing silence (Benson v0.8.0 speculativeDraftMs=180 ms)
    const int SileroHeldAuditStrideFrames = 6; // run O(n) held-speech RMS/peak audits every ~192 ms instead of every 32 ms frame
    const int SileroSilentEndpointSamples = SileroWindowSamples * 10; // 320 ms sub-floor silence after voiced speech runs the SmartTurn endpoint
    const int SpeculativeRelaunchVoicedSamples = SampleRate * 256 / 1000; // 256 ms new voiced speech before re-speculating on the same utterance
    const int SpeculativeRelaunchCooldownMs = 320;
    const int SileroOnsetConfirmSamples = SileroWindowSamples * 3; // 96 ms consecutive raw-voiced confirmation before opening an utterance
    const int SpeculativeMinVoicedSamples = SampleRate * 35 / 100; // only speculate after >= 0.35 s of voiced speech
    const int SileroDropoutMinSamples = SampleRate * 18 / 10; // 1.8 s held before the low-energy dropout breaker applies
    const int SileroDropoutWindowSamples = SampleRate * 6 / 10; // last 600 ms must stay below genuine speech RMS
    const int SmartTurnAmbiguousHoldSamples = 3840; // 240 ms hold when endProb is only mildly uncertain
    const int SmartTurnMaxMergeSamples = SampleRate * 4; // 4.0 s max merged hold (prevents 6+ s stalls)
    int pendingTurnHoldSamples = SmartTurnHoldSamples;
    const float SmartTurnEndThreshold = 0.50F;
    const float SmartTurnUltrafastThreshold = 0.38F;
    internal static volatile bool UltrafastSpeech;
    int sileroSamplesSincePartial;
    int speechSamplesAfterPartial;
    volatile bool partialEmittedForUtterance;
    long partialSerial = -1;
    bool utteranceConstrainedPower;

    sealed class FinalOrderTicket
    {
        public readonly long Serial;
        public readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Superseded;
        public FinalOrderTicket(long serial) { Serial = serial; }
    }

    sealed class SpeculativeEntry
    {
        public float[] RawSamples;
        public long Generation;
        public long Serial;
        public CancellationTokenSource Cts;
        public Task StartTask;
        public volatile float[] Prepared;
        public volatile Task<WhisperServer.WhisperResult> WhisperTask;
        public volatile Task<string> ParakeetTask;
        public int Disposed;
    }

    sealed class DecodeMetrics
    {
        public double WhisperMs = -1;
        public string Backend = "";
        public float AvgRms;
        public float PeakRms;
        public float Floor;
    }

    readonly object finalOrderGate = new();
    readonly List<FinalOrderTicket> finalOrder = new();
    long finalSequenceCounter;
    long lastDeliveredFinalSerial = -1;
    readonly object speculativeGate = new();
    SpeculativeEntry speculativeEntry;

    static readonly Regex WakeNameRx = new(@"\b(?:feather|lightning)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex WakeStopRx = new(@"\b(?:stop|pause|mute|quiet|shut\s+up|volume|cancel)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex UfLeadRx = new(@"^(?:(?:um|uh|er|okay|ok|please|can you|could you|hey|yo)[,.\s]+)+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex UfAppVerbRx = new(@"^(?:open|launch|close|focus|switch\s+to)\s+(?:the\s+|my\s+|a\s+)?(.+?)[.!]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex UfSimpleCmdRx = new(@"^(?:pause|unpause(?:\s+(?:it|the\s+(?:video|music|song)))?|play|resume(?:\s+(?:it|the\s+(?:video|music|song)))?|mute|unmute|stop|cancel|undo|redo|refresh|reload|full\s*screen|fullscreen|volume\s+(?:up|down)|scroll\s+(?:up|down|(?:to\s+)?(?:the\s+)?(?:top|bottom))|new\s+tab|close\s+(?:the\s+)?tab|open\s+(?:a\s+|the\s+)?new\s+tab|reopen\s+(?:the\s+)?tab|next\s+tab|prev(?:ious)?\s+tab|go\s+back|go\s+forward)[.!]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex BracketedOnlyRx = new(@"^(?:\[[^\]]*\]|\([^)]*\)|\*[^*]*\*)+$", RegexOptions.Compiled);
    static readonly Regex FillerOnlyRx = new(@"^(?:uh|um|ah|eh|er|hmm+|mm+|mhm|mm-hmm)[.!?]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex IncompleteClauseRx = new(@"\b(?:is|are|was|were|and(?:\s+then)?|then|so|but|because|if|when|while|that|to|for|with|of|the|a|an|my|your|um+|uh+|like|wait|also|or)\s*[.,…]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex SentenceSplitRx = new(@"(?<=[.!?])\s+", RegexOptions.Compiled);
    static readonly Regex OutroCueRx = new(@"\b(?:see you|subscribe|watching|next time)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ParakeetRequestRx = new(@"^(?:(?:can|could|would|will)\s+you|please\s+(?:open|go|type|write|click|search|play|close|scroll|switch)|(?:open|go\s+to|type|write|click|search|play|close|scroll|switch\s+to))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex WhisperMonologueRx = new(@"^(?:i\s+(?:think|should|guess|just|want|mean)|you\s+think|maybe\s+i)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex WhisperMisheardLeadRx = new(@"^(?:then|and|so|but)\s+you\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ActionVerbRx = new(@"\b(?:open|close|kill|focus|switch\s+to|launch)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex LaunchVerbStartRx = new(@"^(open|launch|focus|switch\s+to)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex WordTok4Rx = new(@"\b[A-Za-z][A-Za-z0-9\-]{3,}\b", RegexOptions.Compiled);
    static readonly Regex WordTokRx = new(@"[A-Za-z][A-Za-z0-9\-]*", RegexOptions.Compiled);
    static readonly Regex AnyCmdVerbRx = new(@"\b(?:open|launch|close|kill|focus|switch|go|click|play|search|type|write|press|scroll|mute|unmute|pause|resume)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex IveBeenStartRx = new(@"^(?:ive been|i have been|hope and)\b", RegexOptions.Compiled);
    static readonly Regex OpenAppSimpleRx = new(@"^(open|launch|focus|switch\s+to)\s+([a-z0-9]{3,20})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ParakeetLeadStripRx = new(@"^(?:(?:uh|um|okay|ok|please|can you|could you)\s+)+", RegexOptions.Compiled);
    static readonly Regex ParakeetCleanCmdRx = new(@"^(?:open|launch|close|kill|focus|switch\s+to|click|play|scroll)\s+\S+", RegexOptions.Compiled);
    static readonly Regex OpenStartRx = new(@"^open\s+\S", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex HopeAndStartRx = new(@"^hope\s+and\s+\S", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex HopeAndPrefixRx = new(@"^hope\s+and\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex NoStartRx = new(@"^(?:no|nope)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex NoteStartRx = new(@"^(?:note|know|not)\b(?=\s+\S)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex NotePrefixRx = new(@"^(?:note|know|not)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex FourDigitsRx = new(@"\b(\d{4})\b", RegexOptions.Compiled);
    static readonly Regex TwoOrThreeDigitsRx = new(@"\b\d{2,3}\b", RegexOptions.Compiled);
    static readonly Regex TabBigramRx = new(@"\b(new|close|next|previous|prev|reopen)\s+tab\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TabCueRx = new(@"\b(?:open|close|next|previous|prev|reopen|new|nin|in\s+a)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex CloseTrailingTabRx = new(@"\bclose\s+.+\btab\.?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex CloseVerbRx = new(@"\bclose\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TabWordRx = new(@"\btab\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex LiteralTypeRx = new(@"^(?:please\s+)?(?:type|write|say|speak)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RepairOpenTabRx = new(@"\b(open|reopen|close)\s+(?:the\s+|a\s+)?(?:nintab|newtab|new\s+(?:tub|top|tap|tag|cab|dub|sub|lab)|nude\s+tab)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RepairAdjTabRx = new(@"\b(new|close|next|previous|prev|last|reopen|restore|this|that)\s+(?:tub|top|tap|tag|cab|dub|sub|tabe)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RepairAndTabRx = new(@"\b(close|open|reopen)\s+and\s+(?:tub|top|tap|tag|cab|dub|sub|tabe)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RepairTheTabRx = new(@"\b(close|open|reopen)\s+the\s+(?:tub|top|tap|tag|cab|dub|sub|tabe)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RepairNewTabCompoundRx = new(@"\b(?:nintab|newtab)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RepairReopenNewTabRx = new(@"\b(reopen|close)\s+a\s+new\s+tab\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RepairUnPauseRx = new(@"\bun[\s-]+pause\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex LowerAppTokRx = new(@"\b[a-z][a-z0-9\-]{3,}\b", RegexOptions.Compiled);
    static readonly Regex WordTok6Rx = new(@"\b[A-Za-z]{6,}\b", RegexOptions.Compiled);
    static readonly Regex UpperCharRx = new("[A-Z]", RegexOptions.Compiled);
    static readonly Regex ConsonantClusterRx = new(@"[bcdfghjklmnpqrstvwxz]{5,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex FourDigitSpokenRx = new(@"\b(twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety)\s+(twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety)(?:[\s-]+(one|two|three|four|five|six|seven|eight|nine))?\b", RegexOptions.Compiled);
    static readonly Regex SetVolumeRx = new(@"^(?:set|turn|put)\s+(?:the\s+)?volume(?:\s+(?:down|up))?\s+to\s+\d{1,3}(?:\s*percent)?$", RegexOptions.Compiled);
    static readonly Regex InstantAppVerbRx = new(@"^(?:open|launch|focus|switch\s+to|close|kill)\s+([a-z0-9][a-z0-9\s\-]{2,20})$", RegexOptions.Compiled);
    static readonly Regex PoliteLeadRx = new(@"^(?:(?:hey|hi|yo)\s+feather|(?:okay|ok|alright|well|so|uh+|um+|yeah|yes|yep)|(?:can|could|would|will)\s+you|please|go\s+ahead\s+and)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ApostropheRx = new(@"['’]+", RegexOptions.Compiled);
    static readonly Regex PunctRx = new(@"[.!?,;:\""]+", RegexOptions.Compiled);
    static readonly Regex WhitespaceRx = new(@"\s+", RegexOptions.Compiled);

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
    public bool UsingEarlybird { get; }
    volatile bool earlybirdStreamActive;
    volatile string earlybirdLastPartial = "";
    long earlybirdStreamId;
    long earlybirdStreamGen;
    long earlybirdStreamSerial;
    long earlybirdStreamEpoch;
    public bool IsAvailable { get; private set; }
    public string LoadError { get; private set; } = "";

    public float SpeechActivityRmsThreshold = 0.0018F;

    public SherpaAsr(string modelDirectory = null, int numThreads = 2)
        : this(modelDirectory, numThreads, false)
    {
    }

    internal SherpaAsr(string modelDirectory, int numThreads, bool playbackFeed)
    {
        this.playbackFeed = playbackFeed;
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
            // FEATHER_DENOISER=dpdfnet|gtcrn|off (legacy FEATHER_GTCRN=1 still enables GTCRN).
            // Default stays off until raw vs dpdfnet8 is A/B benchmarked on noisy far-field speech.
            string denoiserMode = ResolveDenoiserMode();
            denoiser = denoiserMode != "off" ? GetOrCreateDenoiser(denoiserMode) : null;
            sileroVad = wantSilero ? CreateSileroVad() : null;
            UsingEarlybird = !playbackFeed && Environment.GetEnvironmentVariable("FEATHER_EARLYBIRD") == "1" && Earlybird.EarlybirdLocalStt.IsAvailableOnDisk();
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
            if (!playbackFeed && Environment.GetEnvironmentVariable("FEATHER_KROKO_PARTIALS") == "1")
            {
                try
                {
                    string krokoDir = FindModelsSubdir(DefaultModelFolderName);
                    if (krokoDir == null)
                    {
                        Program.Log("Kroko streaming partials disabled: model folder not found");
                    }
                    else
                    {
                        var krokoRec = GetOrCreateOnlineRecognizer(krokoDir, 1, out string krokoError);
                        if (krokoRec != null)
                        {
                            var krokoStream = krokoRec.CreateStream();
                            if (krokoStream != null)
                            {
                                krokoPartialRecognizer = krokoRec;
                                krokoPartialStream = krokoStream;
                                Program.Log("Kroko streaming partials enabled from " + krokoDir);
                            }
                        }
                        else Program.Log("Kroko streaming partials disabled: " + krokoError);
                    }
                }
                catch (Exception ex)
                {
                    krokoPartialRecognizer = null;
                    krokoPartialStream = null;
                    Program.Log("Kroko streaming partials disabled: " + ex.GetBaseException().Message);
                }
            }
            EngineName = baseName
                + (sileroVad != null ? "+silero" : "")
                + (denoiser != null ? "+" + denoiserMode : "")
                + (UsingEarlybird ? "+earlybird" : "")
                + (WhisperServer.IsAvailable ? "+whisper-local" : "")
                + (krokoPartialStream != null ? "+kroko-partials" : "");
            IsAvailable = true;
            if (!playbackFeed && Qwen3AsrEngine.Enabled && Qwen3AsrEngine.IsModelPresent)
                Qwen3AsrEngine.WarmupAsync(BuildQwen3Hotwords());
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

    public static bool Prewarm(string modelDirectory = null, int numThreads = 2)
    {
        string directory = ResolveModelDirectory(modelDirectory);
        bool ok = IsParakeetDirectory(directory)
            ? GetOrCreateOfflineRecognizer(directory, numThreads, out _) != null
            : GetOrCreateOnlineRecognizer(directory, Math.Min(numThreads, 2), out _) != null;
        if (ok)
        {
            if (Qwen3AsrEngine.Enabled && Qwen3AsrEngine.IsModelPresent)
                Qwen3AsrEngine.WarmupAsync(BuildQwen3Hotwords());
            if (Environment.GetEnvironmentVariable("FEATHER_SMART_TURN") != "0")
            {
                // Load and warm the SmartTurn ONNX session off the live path so the first speech
                // endpoint never pays the first-run graph optimization inside the ASR worker.
                _ = Task.Run(() =>
                {
                    try
                    {
                        if (SmartTurnGate.IsAvailable)
                            SmartTurnGate.PredictEndProbability(new float[1600]);
                    }
                    catch { }
                });
            }
            SpeakerGate.Prewarm();
        }
        return ok;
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

    internal static float[] NormalizeChunkForVad(float[] chunk)
    {
        if (chunk == null || chunk.Length == 0) return chunk;
        float gain = ComputeVadGain(chunk);
        if (gain <= 1.05F) return chunk;
        var output = new float[chunk.Length];
        for (int i = 0; i < chunk.Length; i++)
            output[i] = Math.Clamp(chunk[i] * gain, -1.0F, 1.0F);
        return output;
    }

    // One pass over the 32 ms Silero frame: RMS + peak for the energy gates, plus the quiet-speech
    // normalization gain (previously three separate scans per frame).
    float[] NormalizeFrameForVad(float[] chunk, out float rms, out float peak)
    {
        double sumSq = 0.0;
        float maxAbs = 0.0F;
        for (int i = 0; i < chunk.Length; i++)
        {
            float v = chunk[i];
            if (!float.IsFinite(v)) continue;
            float a = MathF.Abs(v);
            if (a > maxAbs) maxAbs = a;
            sumSq += (double)v * v;
        }
        rms = MathF.Sqrt((float)(sumSq / chunk.Length));
        peak = maxAbs;
        if (!float.IsFinite(rms) || !float.IsFinite(maxAbs) || rms <= 0F) return chunk;
        // Only lift genuinely quiet speech above the adaptive room floor; never amplify fan/room noise
        // into Silero's speech range (that held the VAD open for 3.6-20 s in live logs).
        // Live log regression: rms=0.0067 crest=5.80 noise was boosted 4x and latched Silero for 10 s.
        float floor = Math.Clamp(noiseFloorRms, MinNoiseFloorRms, MaxNoiseFloorRms);
        // Absolute quiet floor: sub-0.010 RMS is never boosted, regardless of how low the adaptive floor is.
        if (rms < 0.010F || rms >= 0.06F || maxAbs <= 0.002F) return chunk;
        float crest = maxAbs / rms;
        // Leave steady low-crest fan rumble and spiky high-crest clicks/desk bumps at unity gain.
        if (crest < 2.2F || crest > 5.0F) return chunk;
        float gate = Math.Max(0.010F, floor * 2.5F);
        if (rms <= gate) return chunk;
        float gain = MathF.Max(1.0F, MathF.Min(4.0F, MathF.Min(0.06F / rms, 0.85F / maxAbs)));
        if (!float.IsFinite(gain) || gain <= 1.05F) return chunk;
        for (int i = 0; i < chunk.Length; i++)
            vadNormScratch[i] = Math.Clamp(chunk[i] * gain, -1.0F, 1.0F);
        return vadNormScratch;
    }

    bool IsVoicedSileroFrame(float frameRms, float framePeak)
    {
        if (!float.IsFinite(frameRms) || !float.IsFinite(framePeak)) return false;
        // Dead-zero / sub-audible frames must never open or hold an utterance.
        if (framePeak < 0.0015F || frameRms < 0.0004F) return false;
        // Absolute real-speech floor: Silero already asserted speech, so voiced audio at rms >= 0.015
        // must never be rejected because a stale adaptive floor raised the relative gate.
        if (frameRms >= 0.015F && framePeak >= 0.025F) return true;
        float floor = Math.Clamp(noiseFloorRms, MinNoiseFloorRms, MaxNoiseFloorRms);
        // Quiet-room hum/clicks peaked at 0.0076-0.0127 in live logs while real speech syllables
        // peak well above 0.02. Keep an absolute peak floor so low-crest room noise cannot latch.
        float rmsGate = Math.Clamp(Math.Max(0.0016F, floor * 1.8F), 0.0016F, 0.022F);
        float peakGate = Math.Clamp(Math.Max(0.016F, floor * 6.5F), 0.016F, 0.070F);
        if (framePeak >= peakGate && frameRms >= rmsGate) return true;
        // Quiet-mic / whispered speech rescue: strong syllable peak with modest RMS (never steady hiss).
        float rescuePeak = Math.Clamp(Math.Max(0.032F, floor * 10.0F), 0.032F, 0.090F);
        float rescueRms = Math.Clamp(Math.Max(0.0011F, floor * 1.2F), 0.0011F, 0.010F);
        return framePeak >= rescuePeak && frameRms >= rescueRms;
    }

    bool ShouldLogSileroIdleReset()
    {
        long now = Stopwatch.GetTimestamp();
        long interval = Stopwatch.Frequency * 5;
        if (lastSileroIdleResetLogTicks != 0 && now - lastSileroIdleResetLogTicks < interval) return false;
        lastSileroIdleResetLogTicks = now;
        return true;
    }

    static float ComputeVadGain(float[] chunk)
    {
        double sumSq = 0.0;
        float maxAbs = 0.0F;
        for (int i = 0; i < chunk.Length; i++)
        {
            float v = chunk[i];
            if (!float.IsFinite(v)) continue;
            float a = MathF.Abs(v);
            if (a > maxAbs) maxAbs = a;
            sumSq += (double)v * v;
        }
        float rms = MathF.Sqrt((float)(sumSq / chunk.Length));
        if (!float.IsFinite(rms) || !float.IsFinite(maxAbs)) return 1.0F;
        if (rms <= 0.002F || rms >= 0.08F || maxAbs <= 0.002F) return 1.0F;
        float gain = MathF.Max(1.0F, MathF.Min(6.0F, MathF.Min(0.08F / rms, 0.90F / maxAbs)));
        return float.IsFinite(gain) ? gain : 1.0F;
    }

    static VoiceActivityDetector CreateSileroVad()
    {
        string path = FindAudioAsset("silero_vad.onnx");
        if (path == null) return null;
        try
        {
            var cfg = new VadModelConfig();
            float vadThreshold = 0.50F;
            if (float.TryParse(Environment.GetEnvironmentVariable("FEATHER_VAD_THRESHOLD"), out float customThr))
                vadThreshold = Math.Clamp(customThr, 0.25F, 0.85F);
            cfg.SileroVad.Model = path;
            cfg.SileroVad.Threshold = vadThreshold;
            // 220 ms when SmartTurn can rescue mid-phrase breaths with a semantic hold; 480 ms otherwise.
            cfg.SileroVad.MinSilenceDuration = SmartTurnGate.IsAvailable ? 0.22F : 0.48F;
            cfg.SileroVad.MinSpeechDuration = 0.14F;
            cfg.SileroVad.WindowSize = SileroWindowSamples;
            cfg.SileroVad.MaxSpeechDuration = 8.0F;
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

    internal static string ResolveDenoiserMode()
    {
        string raw = (Environment.GetEnvironmentVariable("FEATHER_DENOISER") ?? "").Trim().ToLowerInvariant();
        if (raw.Length > 0)
        {
            if (raw is "off" or "none" or "0" or "false") return "off";
            if (raw is "dpdfnet" or "dpdfnet8" or "dpdf") return "dpdfnet";
            if (raw is "dpdfnet-base" or "dpdfnet_baseline" or "dpdf-base") return "dpdfnet-base";
            if (raw is "gtcrn") return "gtcrn";
            Program.Log($"FEATHER_DENOISER='{raw}' not recognized (use dpdfnet|gtcrn|off); falling back to legacy/default");
        }
        // Legacy switch kept working: FEATHER_GTCRN=1 enables GTCRN when FEATHER_DENOISER is unset.
        if (Environment.GetEnvironmentVariable("FEATHER_GTCRN") == "1") return "gtcrn";
        if (Environment.GetEnvironmentVariable("FEATHER_GTCRN") == "0") return "off";
        // Default off: live far-field mic showed GTCRN smears consonants and doubles CPU latency
        // across overlapping speculative+final passes. Opt in via FEATHER_DENOISER=gtcrn|dpdfnet or FEATHER_GTCRN=1.
        return "off";
    }

    static OfflineSpeechDenoiser GetOrCreateDenoiser(string mode)
    {
        lock (SharedGate)
        {
            if (DenoiserChecked && SharedDenoiserMode == mode) return SharedDenoiser;
            DenoiserChecked = true;
            SharedDenoiserMode = mode;
            // Never dispose a previously loaded denoiser here: live SherpaAsr instances may still
            // reference it. In practice the mode only changes between runs via env vars.
            SharedDenoiser = null;
            try
            {
                var cfg = new OfflineSpeechDenoiserConfig();
                cfg.Model.NumThreads = 2;
                cfg.Model.Provider = "cpu";
                cfg.Model.Debug = 0;
                if (mode is "dpdfnet" or "dpdfnet-base")
                {
                    string file = mode == "dpdfnet-base" ? "dpdfnet_baseline.onnx" : "dpdfnet8.onnx";
                    string path = FindAudioAsset(file);
                    if (path == null)
                    {
                        Program.Log($"{mode} denoiser unavailable: models/audio/{file} not found or empty");
                        return null;
                    }
                    float limitDb = DefaultDpdfAttenuationLimitDb;
                    string rawLimit = Environment.GetEnvironmentVariable("FEATHER_DPDF_LIMIT_DB");
                    if (!string.IsNullOrWhiteSpace(rawLimit))
                    {
                        if (float.TryParse(rawLimit.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) && float.IsFinite(parsed))
                            limitDb = Math.Clamp(parsed, 0F, 30F);
                        else
                            Program.Log($"FEATHER_DPDF_LIMIT_DB='{rawLimit}' is not a finite number; using default {DefaultDpdfAttenuationLimitDb}");
                    }
                    cfg.Model.Dpdfnet.Model = path;
                    cfg.Model.Dpdfnet.AttenuationLimitDb = limitDb;
                    SharedDenoiser = new OfflineSpeechDenoiser(cfg);
                    var warmDenoiser = SharedDenoiser;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            var wsw = System.Diagnostics.Stopwatch.StartNew();
                            lock (DenoiseGate)
                            {
                                var w = warmDenoiser.Run(new float[SampleRate / 4], SampleRate);
                                w?.Dispose();
                            }
                            Program.Log($"{mode} warmup ok in {wsw.ElapsedMilliseconds} ms");
                        }
                        catch { }
                    });
                    Program.Log($"SherpaAsr loaded {mode} neural speech denoiser from {path} (attenuation_limit_db={limitDb:0.#}, 2t, cpu)");
                }
                else
                {
                    string path = FindAudioAsset("gtcrn_simple.onnx");
                    if (path == null)
                    {
                        Program.Log("GTCRN denoiser unavailable: models/audio/gtcrn_simple.onnx not found or empty");
                        return null;
                    }
                    cfg.Model.Gtcrn.Model = path;
                    SharedDenoiser = new OfflineSpeechDenoiser(cfg);
                    var warmGtcrn = SharedDenoiser;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            var wsw = System.Diagnostics.Stopwatch.StartNew();
                            lock (DenoiseGate)
                            {
                                var w = warmGtcrn.Run(new float[SampleRate / 4], SampleRate);
                                w?.Dispose();
                            }
                            Program.Log($"GTCRN warmup ok in {wsw.ElapsedMilliseconds} ms");
                        }
                        catch { }
                    });
                    Program.Log("SherpaAsr loaded GTCRN neural speech denoiser from " + path);
                }
            }
            catch (Exception ex)
            {
                Program.Log($"{mode} denoiser load failed: " + ex.GetBaseException().Message);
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
            // Share one 622 MB ONNX recognizer per model directory regardless of caller thread hint (saves ~630 MB RAM & ~2 s boot).
            string key = modelDirectory;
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
        // FEATHER_PARAKEET_MODEL=v3|v2 lets us A/B benchmark Parakeet models without touching config.json.
        string requested = (Environment.GetEnvironmentVariable("FEATHER_PARAKEET_MODEL") ?? "").Trim().ToLowerInvariant();
        if (requested is "v3" or "3")
        {
            string v3Requested = FindModelsSubdir(ParakeetModelRelativePath);
            if (v3Requested != null) return v3Requested;
            Program.Log("FEATHER_PARAKEET_MODEL=v3 requested but Parakeet v3 folder was not found; using default order");
        }
        else if (requested is "v2" or "2")
        {
            string v2Requested = FindModelsSubdir(ParakeetV2RelativePath);
            if (v2Requested != null) return v2Requested;
            Program.Log("FEATHER_PARAKEET_MODEL=v2 requested but Parakeet v2 folder was not found; using default order");
        }
        else if (requested.Length > 0)
        {
            Program.Log($"FEATHER_PARAKEET_MODEL='{requested}' not recognized (use v3|v2); using default order");
        }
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
        return QueueSamples(samples);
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
        bool dropped = false;
        lock (queueGate)
        {
            if (pending.Count >= MaxQueuedChunks)
            {
                pending.Dequeue();
                dropped = true;
            }
            pending.Enqueue(item);
            queuedChunks = pending.Count;
        }
        lock (stateGate)
        {
            if (dropped) droppedChunks++;
            acceptedChunks++;
            acceptedSamples += samples.Length;
        }
        try { if (!disposed) audioAvailable.Set(); }
        catch (ObjectDisposedException) { }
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

    long InvalidatePartialEpoch()
    {
        lock (partialResultGate)
        {
            partialEpoch++;
            pendingPartialText = null;
            return partialEpoch;
        }
    }

    long ReadPartialEpoch()
    {
        lock (partialResultGate) return partialEpoch;
    }

    void QueuePartialResult(string text, long gen, long serial, long epoch, int bufferLen)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (partialResultGate)
        {
            if (epoch != partialEpoch) return;
            pendingPartialText = text;
            pendingPartialGen = gen;
            pendingPartialSerial = serial;
            pendingPartialEpoch = epoch;
            pendingPartialBufferLen = bufferLen;
        }
    }

    void QueueEarlybirdPartial(string text, long gen, long serial, long epoch)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (partialResultGate)
        {
            if (epoch != partialEpoch) return;
            if (text == earlybirdLastPartial) return;
            earlybirdLastPartial = text;
            pendingPartialText = text;
            pendingPartialGen = gen;
            pendingPartialSerial = serial;
            pendingPartialEpoch = epoch;
            pendingPartialBufferLen = -1;
        }
    }

    void ClearEarlybirdPartial()
    {
        lock (partialResultGate) earlybirdLastPartial = "";
    }

    void SetEarlybirdTarget(long streamId, long gen, long serial, long epoch)
    {
        lock (partialResultGate)
        {
            earlybirdStreamId = streamId;
            earlybirdStreamGen = gen;
            earlybirdStreamSerial = serial;
            earlybirdStreamEpoch = epoch;
        }
    }

    void RetargetEarlybirdStream(long gen, long serial, long epoch)
    {
        lock (partialResultGate)
        {
            earlybirdStreamGen = gen;
            earlybirdStreamSerial = serial;
            earlybirdStreamEpoch = epoch;
        }
    }

    void ConsumePendingPartial(List<Result> partials, long itemGen)
    {
        string text;
        long pg, ps;
        int pBufLen;
        lock (partialResultGate)
        {
            if (pendingPartialText == null) return;
            if (pendingPartialEpoch != partialEpoch)
            {
                pendingPartialText = null;
                return;
            }
            text = pendingPartialText;
            pg = pendingPartialGen;
            ps = pendingPartialSerial;
            pBufLen = pendingPartialBufferLen;
            pendingPartialText = null;
        }
        if (string.IsNullOrEmpty(text) || disposed) return;
        if (pg != Interlocked.Read(ref generation) || pg != itemGen) return;
        if (ps != Volatile.Read(ref utteranceSerial)) return;
        if (text == partial) return;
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
        partial = text;
        partialEmittedForUtterance = true;
        Volatile.Write(ref partialSerial, ps);
        // Count voiced audio appended after this partial's snapshot (not zero): a partial that
        // finishes late must not make the fast path think the snapshot covered the utterance tail.
        int currentBuffered = Math.Max(Math.Max(activeSpeech.Count, utterance.Count), pendingTurn.Count);
        speechSamplesAfterPartial = pBufLen >= 0 ? Math.Max(0, currentBuffered - pBufLen) : 0;
        partials.Add(new Result(text, firstMs, -1));
    }

    bool SchedulePartialDecode(float[] buffer, long gen, long serial, long epoch, float floor)
    {
        if (disposed || buffer == null || buffer.Length < MinSpeechSamples) return false;
        if (Interlocked.CompareExchange(ref partialDecodeBusy, 1, 0) != 0) return false;
        lock (partialResultGate)
        {
            if (pendingPartialText != null)
            {
                Interlocked.Exchange(ref partialDecodeBusy, 0);
                return false;
            }
        }
        int bufferLen = buffer.Length;
        _ = Task.Run(() =>
        {
            try
            {
                if (disposed || gen != Interlocked.Read(ref generation) ||
                    serial != Volatile.Read(ref utteranceSerial) || epoch != ReadPartialEpoch()) return;
                partialDecodeGateSkipped = false;
                string draft = DecodeFinalOrPartial(buffer, false, out _, partial, expectedGeneration: gen,
                    itemGenerationOverride: gen, speechSamplesAfterPartialOverride: 0,
                    noiseFloorOverride: floor, nonBlockingDecode: true, partialEpochGuard: epoch);
                if (partialDecodeGateSkipped)
                {
                    // The Parakeet gate was busy with a speculative/final pass; restore the cadence so the
                    // next voiced frame retries instead of waiting a whole extra PartialIntervalSamples.
                    if (gen == Interlocked.Read(ref generation) && serial == Volatile.Read(ref utteranceSerial) &&
                        epoch == ReadPartialEpoch())
                        partialCadenceRetry = true;
                    return;
                }
                if (string.IsNullOrEmpty(draft) || disposed) return;
                if (gen != Interlocked.Read(ref generation) || serial != Volatile.Read(ref utteranceSerial)) return;
                QueuePartialResult(draft, gen, serial, epoch, bufferLen);
            }
            catch (Exception ex)
            {
                Program.Log("partial decode failed: " + ex.GetBaseException().Message);
            }
            finally
            {
                Interlocked.Exchange(ref partialDecodeBusy, 0);
            }
        });
        return true;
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
        var partialsToRaise = chunkPartials;
        var finalsToRaise = chunkFinals;
        partialsToRaise.Clear();
        finalsToRaise.Clear();
        string failure = null;
        long itemGeneration = item.Generation;
        var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        processEmitBarrier = barrier;
        try
        {
            lock (engineGate)
            {
                if (disposed || !IsAvailable || lifetime.IsCancellationRequested) return;
                if (itemGeneration != Interlocked.Read(ref generation)) return;
                activeItemGeneration = itemGeneration;
                ConsumePendingPartial(partialsToRaise, itemGeneration);
                try
                {
                    long chunkEnd = item.EnqueuedTimestamp;
                    long chunkStart = chunkEnd - item.Samples.Length * Stopwatch.Frequency / SampleRate;
                    if (isOffline)
                    {
                        if (sileroVad != null)
                            ProcessSileroOffline(item.Samples, chunkStart, chunkEnd, partialsToRaise, finalsToRaise);
                        else
                            ProcessEnergyOffline(item.Samples, Rms(item.Samples), chunkStart, chunkEnd, partialsToRaise, finalsToRaise);
                    }
                    else
                    {
                        UpdateSpeechActivity(Rms(item.Samples), Peak(item.Samples), chunkStart, chunkEnd);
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
        finally
        {
            barrier.TrySetResult(true);
        }
    }

    // ---------- Neural Silero VAD + GTCRN Denoiser + Local Whisper/Parakeet path ----------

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
            float[] vadInput = NormalizeFrameForVad(vadFrame, out float frameRms, out float framePeak);
            sileroVad.AcceptWaveform(vadInput);
            bool sileroDetected = sileroVad.IsSpeechDetected();
            if (sileroDetected)
            {
                if (!sileroMirrorActive)
                {
                    sileroMirror.Clear();
                    // Include the pre-roll ring so speculative/endpoint candidates keep the onset word
                    // (activeSpeech gets the same pre-roll at onset confirmation).
                    CopyPreRollToMirror(sileroMirror);
                    sileroMirrorActive = true;
                }
                sileroMirror.AddRange(vadFrame.AsSpan());
            }
            else if (sileroMirrorActive)
            {
                sileroMirror.AddRange(vadFrame.AsSpan());
            }
            bool deadZero = framePeak < 0.0002F && frameRms < 0.0001F;
            bool voiced = !deadZero && sileroDetected && IsVoicedSileroFrame(frameRms, framePeak);
            if (pendingTurn.Count > 0) pendingTurnAgeSamples += SileroWindowSamples;
            if (voiced)
            {
                sileroFalseSpeechSamples = 0;
                sileroIdleCalmFrames = 0;
            }
            else if (sileroDetected)
            {
                sileroOnsetConfirmSamples = 0;
                sileroIdleCalmFrames = 0;
                sileroFalseSpeechSamples += SileroWindowSamples;
                // Silero can latch onto steady fan/room noise; keep the ambient floor tracking so the
                // raw-energy confirmation converges instead of holding the VAD open for 20 s.
                lock (stateGate)
                {
                    if (!deadZero && frameRms < 0.015F && framePeak < 0.040F) AdaptNoiseFloorLocked(frameRms, framePeak);
                }
                if (sileroWasSpeaking && sileroFalseSpeechSamples >= SileroSilentEndpointSamples &&
                    TryHandleSileroSilentEndpoint(partials, finals))
                    continue;
                if (!sileroWasSpeaking && sileroFalseSpeechSamples >= SampleRate / 2)
                {
                    // Idle steady noise made Silero think speech started, but raw energy never confirmed it.
                    // Reset Silero instead of letting the latch accumulate for its full 8 s max-speech window.
                    sileroFalseSpeechSamples = 0;
                    sileroMirror.Clear();
                    sileroMirrorActive = false;
                    sileroTrailingSilenceSamples = 0;
                    sileroTrailingSpeculativeStarted = false;
                    try { sileroVad.Reset(); } catch { }
                }
                if (sileroWasSpeaking && sileroFalseSpeechSamples >= SampleRate / 2)
                {
                    // Only finalize a held tail when raw voicing actually confirmed real speech; otherwise a
                    // short utterance's trailing breath/noise produces a ghost segment right after commit.
                    bool voicedLevelFrame = frameRms >= 0.015F && framePeak >= 0.025F;
                    bool genuineFalseHoldSpeech = voicedLevelFrame ||
                                                  sileroVoicedSamples >= MinSpeechSamples ||
                                                  !string.IsNullOrWhiteSpace(partial) ||
                                                  partialEmittedForUtterance;
                    float[] falseSeg = null;
                    float[] endpointCandidate = genuineFalseHoldSpeech ? BuildSileroEndpointCandidate() : null;
                    if (endpointCandidate != null && endpointCandidate.Length >= MinSpeechSamples &&
                        HasSpeechEnergy(endpointCandidate, out _, out _))
                        falseSeg = endpointCandidate;
                    if (falseSeg != null)
                        Program.Log($"Silero false-speech hold reset (rms={frameRms:0.0000} peak={framePeak:0.0000} floor={noiseFloorRms:0.0000}) — finalizing");
                    else
                    {
                        if (!deadZero && ShouldLogSileroIdleReset())
                        {
                            string extra = suppressedSileroIdleResets > 0 ? $" suppressed={suppressedSileroIdleResets}" : "";
                            Program.Log($"Silero false-speech hold reset (rms={frameRms:0.0000} peak={framePeak:0.0000} floor={noiseFloorRms:0.0000}) — discarding{extra}");
                            suppressedSileroIdleResets = 0;
                        }
                        else if (!deadZero) suppressedSileroIdleResets++;
                        Interlocked.Increment(ref utteranceSerial);
                        InvalidatePartialEpoch();
                        partial = "";
                        partialEmittedForUtterance = false;
                        Volatile.Write(ref partialSerial, -1);
                        sileroVoicedSamples = 0;
                        lock (stateGate)
                        {
                            firstSpeechTimestamp = -1;
                            lastSpeechTimestamp = -1;
                            firstPartialReported = false;
                            currentFirstPartialMs = -1;
                        }
                    }
                    if (falseSeg == null) CancelSpeculativeWhisper();
                    sileroMirror.Clear();
                    sileroMirrorActive = false;
                    sileroTrailingSilenceSamples = 0;
                    sileroTrailingSpeculativeStarted = false;
                    sileroFalseSpeechSamples = 0;
                    ResetSileroSpeculativeDebounce();
                    if (earlybirdStreamActive) { earlybirdStreamActive = false; ClearEarlybirdPartial(); try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { } }
                    activeSpeech.Clear();
                    pendingTurn.Clear();
                    pendingTurnAgeSamples = 0;
                    pendingSilenceSamples = 0;
                    pendingTurnHoldSamples = SmartTurnHoldSamples;
                    preRollCount = 0;
                    preRollPos = 0;
                    sileroWasSpeaking = false;
                    sileroSamplesSincePartial = 0;
                    sileroOnsetConfirmSamples = 0;
                    try { sileroVad.Reset(); } catch { }
                    if (falseSeg != null)
                    {
                        EmitFinalizedSegment(falseSeg, partial, partials, finals);
                        partial = "";
                        partialEmittedForUtterance = false;
                        Volatile.Write(ref partialSerial, -1);
                    }
                    speechSamplesAfterPartial = 0;
                }
            }
            else
            {
                sileroFalseSpeechSamples = 0;
                sileroOnsetConfirmSamples = 0;
                if (!sileroWasSpeaking && pendingTurn.Count == 0)
                {
                    sileroIdleCalmFrames++;
                    if (sileroIdleCalmFrames >= SileroIdleCalmResetFrames)
                    {
                        sileroIdleCalmFrames = 0;
                        try { sileroVad.Reset(); } catch { }
                    }
                }
                else sileroIdleCalmFrames = 0;
            }

            bool tentativeOnset = false;
            if (voiced && !sileroWasSpeaking)
            {
                if (sileroOnsetConfirmSamples == 0) ResetKrokoPartialStream();
                sileroOnsetConfirmSamples += SileroWindowSamples;
                if (sileroOnsetConfirmSamples < SileroOnsetConfirmSamples)
                {
                    // Pre-onset hysteresis: keep the raw pre-roll ring intact and delay opening
                    // activeSpeech until consecutive voiced frames confirm real speech. The pre-roll
                    // flush on confirmation preserves the onset syllable with zero clipping.
                    PushPreRoll(vadFrame);
                    FeedKrokoPartial(vadInput, partials);
                    tentativeOnset = true;
                }
            }
            else if (!voiced)
            {
                sileroOnsetConfirmSamples = 0;
            }

            if (voiced && !tentativeOnset)
            {
                if (!sileroWasSpeaking)
                {
                    // A held SmartTurn prefix older than 500 ms belongs to the previous utterance:
                    // finalize it on its own instead of merging it with new speech (cross-utterance bleed).
                    if (pendingTurn.Count > 0 && pendingTurnAgeSamples >= SampleRate / 2)
                    {
                        float[] stalePrefix = pendingTurn.ToArray();
                        pendingTurn.Clear();
                        pendingTurnAgeSamples = 0;
                        pendingSilenceSamples = 0;
                        pendingTurnHoldSamples = SmartTurnHoldSamples;
                        activeSpeech.Clear();
                        if (!playbackFeed) SpeculativeCache.TriggerWarmSnapshot(force: true);
                        EmitFinalizedSegment(stalePrefix, partial, partials, finals, genuineSpeech: true);
                        partial = "";
                        partialEmittedForUtterance = false;
                        Volatile.Write(ref partialSerial, -1);
                        sileroSamplesSincePartial = 0;
                        speechSamplesAfterPartial = 0;
                    }
                    int confirmedOnsetSamples = sileroOnsetConfirmSamples;
                    sileroOnsetConfirmSamples = 0;
                    sileroWasSpeaking = true;
                    sileroTrailingSilenceSamples = 0;
                    sileroTrailingSpeculativeStarted = false;
                    if (pendingTurn.Count == 0) ResetSileroSpeculativeDebounce();
                    sileroVoicedSamples = (pendingTurn.Count > 0 ? pendingTurn.Count : 0) +
                                          Math.Max(0, confirmedOnsetSamples - SileroWindowSamples);
                    long onsetSerial = Interlocked.Increment(ref utteranceSerial);
                    long onsetEpoch = InvalidatePartialEpoch();
                    CancelSpeculativeWhisper();
                    if (!playbackFeed)
                    {
                        SwoopletClient.SuspendPrewarm(2500);
                        Model.PrewarmConnectionAsync();
                        WhisperServer.PrewarmForSpeech();
                    }
                    activeSpeech.Clear();
                    if (pendingTurn.Count > 0)
                    {
                        // Keep pendingTurn until Silero commits or flushes the segment so segment 1 isn't lost on onset.
                        activeSpeech.AddRange(pendingTurn);
                        pendingSilenceSamples = 0;
                        preRollCount = 0;
                        preRollPos = 0;
                    }
                    else
                    {
                        CopyPreRollTo(activeSpeech);
                        partial = "";
                        partialEmittedForUtterance = false;
                        Volatile.Write(ref partialSerial, -1);
                        speechSamplesAfterPartial = 0;
                    }
                    sileroSamplesSincePartial = Math.Max(0, confirmedOnsetSamples - SileroWindowSamples);
                    partialCadenceRetry = false;
                    utteranceConstrainedPower = VoicePowerPolicy.Current.IsConstrained;
                    ClearEarlybirdPartial();
                    bool earlybirdWanted = UsingEarlybird && !WhisperServer.IsAvailable;
                    if (!earlybirdWanted)
                    {
                        if (earlybirdStreamActive)
                        {
                            earlybirdStreamActive = false;
                            try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { }
                        }
                    }
                    else if (pendingTurn.Count == 0)
                    {
                        if (Earlybird.EarlybirdLocalStt.Shared.IsLoadedInRam)
                        {
                            long ebGen = Interlocked.Read(ref generation);
                            long ebSerial = onsetSerial;
                            long ebEpoch = onsetEpoch;
                            long streamId = Interlocked.Increment(ref earlybirdStreamId);
                            SetEarlybirdTarget(streamId, ebGen, ebSerial, ebEpoch);
                            earlybirdStreamActive = Earlybird.EarlybirdLocalStt.Shared.StartStream(
                                (ulong)(ebGen + 1),
                                upd =>
                                {
                                    string ebTxt = (upd?.Text ?? "").Trim();
                                    if (ebTxt.Length == 0 || disposed || !earlybirdStreamActive) return;
                                    long g, s, e;
                                    bool sameStream;
                                    lock (partialResultGate)
                                    {
                                        sameStream = earlybirdStreamId == streamId;
                                        g = earlybirdStreamGen;
                                        s = earlybirdStreamSerial;
                                        e = earlybirdStreamEpoch;
                                    }
                                    if (!sameStream || g != Interlocked.Read(ref generation) ||
                                        s != Volatile.Read(ref utteranceSerial)) return;
                                    QueueEarlybirdPartial(ebTxt, g, s, e);
                                });
                        }
                        else earlybirdStreamActive = false;
                    }
                    else if (earlybirdStreamActive && Earlybird.EarlybirdLocalStt.Shared.IsLoadedInRam)
                    {
                        // SmartTurn held the previous segment; keep the same Earlybird stream alive
                        // and retarget it to this merged utterance so live partials continue.
                        RetargetEarlybirdStream(Interlocked.Read(ref generation), onsetSerial, onsetEpoch);
                    }
                    else
                    {
                        if (earlybirdStreamActive)
                        {
                            earlybirdStreamActive = false;
                            try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { }
                        }
                    }
                    lock (stateGate)
                    {
                        firstSpeechTimestamp = chunkStart;
                        firstPartialReported = false;
                        currentFirstPartialMs = -1;
                    }
                    StageTimingRecorder.Shared.BeginTurn("voice", 0);
                }
                else if (sileroTrailingSpeculativeStarted)
                {
                    CancelSpeculativeWhisper();
                    sileroTrailingSpeculativeStarted = false;
                }
                sileroTrailingSilenceSamples = 0;
                sileroVoicedSamples += SileroWindowSamples;
                AppendSamples(activeSpeech, vadFrame);
                // Sustained low-energy dropout breaker: spiky fan/room noise can keep Silero latched
                // for its full 10 s cap and swallow the user's real commands. If the last 600 ms stayed
                // below genuine speech RMS (relative to floor and an absolute 0.010 floor), reset Silero
                // cleanly after 1.8 s. Real quiet speech (>= 0.012 RMS or non-empty corroborated partial)
                // is finalized instead of discarded.
                if (activeSpeech.Count >= SileroDropoutMinSamples && activeSpeech.Count < MaxUtteranceSamples &&
                    (activeSpeech.Count / SileroWindowSamples) % SileroHeldAuditStrideFrames == 0)
                {
                    float recentRms = TailRms(activeSpeech, SileroDropoutWindowSamples);
                    float dropFloor = Math.Clamp(noiseFloorRms, MinNoiseFloorRms, MaxNoiseFloorRms);
                    float quietGate = Math.Clamp(Math.Max(0.010F, dropFloor * 2.5F), 0.010F, 0.015F);
                    float heldRms = Rms(activeSpeech);
                    float heldPeak = PeakList(activeSpeech);
                    float heldCrest = heldPeak / Math.Max(heldRms, 1e-5F);
                    // Real voiced audio at rms >= 0.015 (e.g. 21:13:26 rms=0.0295 crest=6.20) must never be
                    // cut mid-sentence as a low-energy dropout; the breaker is only for quiet/noise tails.
                    bool realVoicedAudio = heldRms >= 0.015F;
                    if (recentRms < quietGate && !realVoicedAudio)
                    {
                        bool corroborated = !string.IsNullOrWhiteSpace(partial);
                        bool genuine = heldRms >= 0.012F || corroborated;
                        float[] heldSegment = null;
                        if (genuine)
                        {
                            float[] candidate = activeSpeech.ToArray();
                            if (HasSpeechEnergy(candidate, out _, out _)) heldSegment = candidate;
                        }
                        bool logBreaker = heldSegment != null || ShouldLogSileroIdleReset();
                        if (logBreaker)
                        {
                            string extra = suppressedSileroIdleResets > 0 ? $" suppressed={suppressedSileroIdleResets}" : "";
                            Program.Log(heldSegment != null
                                ? $"Silero low-energy dropout breaker (held={activeSpeech.Count * 1000 / SampleRate}ms recentRms={recentRms:0.0000} rms={heldRms:0.0000} crest={heldCrest:0.00} floor={dropFloor:0.0000}) — finalizing"
                                : $"Silero low-energy dropout breaker (held={activeSpeech.Count * 1000 / SampleRate}ms recentRms={recentRms:0.0000} rms={heldRms:0.0000} crest={heldCrest:0.00} floor={dropFloor:0.0000}) — resetting{extra}");
                            suppressedSileroIdleResets = 0;
                        }
                        else suppressedSileroIdleResets++;
                        if (heldSegment == null)
                        {
                            Interlocked.Increment(ref utteranceSerial);
                            InvalidatePartialEpoch();
                            partial = "";
                            partialEmittedForUtterance = false;
                            Volatile.Write(ref partialSerial, -1);
                            sileroVoicedSamples = 0;
                            lock (stateGate)
                            {
                                firstSpeechTimestamp = -1;
                                lastSpeechTimestamp = -1;
                                firstPartialReported = false;
                                currentFirstPartialMs = -1;
                            }
                            CancelSpeculativeWhisper();
                        }
                        sileroMirror.Clear();
                        sileroMirrorActive = false;
                        sileroTrailingSilenceSamples = 0;
                        sileroTrailingSpeculativeStarted = false;
                        ResetSileroSpeculativeDebounce();
                        if (earlybirdStreamActive) { earlybirdStreamActive = false; ClearEarlybirdPartial(); try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { } }
                        activeSpeech.Clear();
                        pendingTurn.Clear();
                        pendingTurnAgeSamples = 0;
                        pendingSilenceSamples = 0;
                        pendingTurnHoldSamples = SmartTurnHoldSamples;
                        preRollCount = 0;
                        preRollPos = 0;
                        sileroWasSpeaking = false;
                        sileroSamplesSincePartial = 0;
                        try { sileroVad.Reset(); } catch { }
                        if (heldSegment != null)
                        {
                            EmitFinalizedSegment(heldSegment, partial, partials, finals);
                            partial = "";
                            partialEmittedForUtterance = false;
                            Volatile.Write(ref partialSerial, -1);
                        }
                        speechSamplesAfterPartial = 0;
                        continue;
                    }
                }
                if (activeSpeech.Count >= MaxUtteranceSamples)
                {
                    float capAvg = Rms(activeSpeech);
                    float capPeak = PeakList(activeSpeech);
                    float capCrest = capPeak / Math.Max(capAvg, 1e-5F);
                    bool capSteadyNoise = capAvg < 0.015F && capCrest < 2.2F;
                    float[] capSegment = null;
                    if (capSteadyNoise)
                    {
                        lock (stateGate) RaiseNoiseFloorBoundedLocked(capAvg * 1.05F);
                        Program.Log($"Silero activeSpeech 10s steady-noise cap (rms={capAvg:0.0000} peak={capPeak:0.0000} crest={capCrest:0.00}) — raised floor={noiseFloorRms:0.0000}");
                    }
                    else
                    {
                        capSegment = activeSpeech.ToArray();
                        Program.Log($"Silero activeSpeech hit 10s safety cap (rms={capAvg:0.0000} crest={capCrest:0.00}) — finalizing");
                    }
                    if (capSteadyNoise)
                    {
                        Interlocked.Increment(ref utteranceSerial);
                        InvalidatePartialEpoch();
                        partial = "";
                        partialEmittedForUtterance = false;
                        Volatile.Write(ref partialSerial, -1);
                        sileroVoicedSamples = 0;
                        lock (stateGate)
                        {
                            firstSpeechTimestamp = -1;
                            lastSpeechTimestamp = -1;
                            firstPartialReported = false;
                            currentFirstPartialMs = -1;
                        }
                    }
                    if (capSegment == null) CancelSpeculativeWhisper();
                    sileroMirror.Clear();
                    sileroMirrorActive = false;
                    sileroTrailingSilenceSamples = 0;
                    sileroTrailingSpeculativeStarted = false;
                    sileroFalseSpeechSamples = 0;
                    ResetSileroSpeculativeDebounce();
                    if (earlybirdStreamActive) { earlybirdStreamActive = false; ClearEarlybirdPartial(); try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { } }
                    activeSpeech.Clear();
                    pendingTurn.Clear();
                    pendingTurnAgeSamples = 0;
                    pendingSilenceSamples = 0;
                    pendingTurnHoldSamples = SmartTurnHoldSamples;
                    preRollCount = 0;
                    preRollPos = 0;
                    sileroWasSpeaking = false;
                    sileroSamplesSincePartial = 0;
                    try { sileroVad.Reset(); } catch { }
                    if (capSegment != null && capSegment.Length >= MinSpeechSamples)
                    {
                        EmitFinalizedSegment(capSegment, partial, partials, finals);
                        partial = "";
                        partialEmittedForUtterance = false;
                        Volatile.Write(ref partialSerial, -1);
                    }
                    speechSamplesAfterPartial = 0;
                    continue;
                }
                if (activeSpeech.Count >= SampleRate * 3 / 2 &&
                    (activeSpeech.Count / SileroWindowSamples) % SileroHeldAuditStrideFrames == 0)
                {
                    float holdAvg = Rms(activeSpeech);
                    float holdPeak = PeakList(activeSpeech);
                    float holdCrest = holdPeak / Math.Max(holdAvg, 1e-5F);
                    if (holdAvg < 0.015F && holdCrest < 2.2F)
                    {
                        lock (stateGate) RaiseNoiseFloorBoundedLocked(holdAvg * 1.05F);
                        Program.Log($"Silero steady-noise hold reset (rms={holdAvg:0.0000} peak={holdPeak:0.0000} crest={holdCrest:0.00}) — raised floor={noiseFloorRms:0.0000}");
                        Interlocked.Increment(ref utteranceSerial);
                        InvalidatePartialEpoch();
                        CancelSpeculativeWhisper();
                        sileroMirror.Clear();
                        sileroMirrorActive = false;
                        sileroTrailingSilenceSamples = 0;
                        sileroTrailingSpeculativeStarted = false;
                        sileroVoicedSamples = 0;
                        if (earlybirdStreamActive) { earlybirdStreamActive = false; ClearEarlybirdPartial(); try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { } }
                        activeSpeech.Clear();
                        pendingTurn.Clear();
                        pendingTurnAgeSamples = 0;
                        pendingSilenceSamples = 0;
                        pendingTurnHoldSamples = SmartTurnHoldSamples;
                        preRollCount = 0;
                        preRollPos = 0;
                        sileroWasSpeaking = false;
                        sileroSamplesSincePartial = 0;
                        speechSamplesAfterPartial = 0;
                        partial = "";
                        partialEmittedForUtterance = false;
                        Volatile.Write(ref partialSerial, -1);
                        lock (stateGate)
                        {
                            firstSpeechTimestamp = -1;
                            lastSpeechTimestamp = -1;
                            firstPartialReported = false;
                            currentFirstPartialMs = -1;
                        }
                        try { sileroVad.Reset(); } catch { }
                        continue;
                    }
                }
                // Start speculative read-only warm at ~240 ms of real speech, independent of partial cadence.
                if (!playbackFeed && activeSpeech.Count >= SampleRate * 6 / 25 &&
                    activeSpeech.Count < SampleRate * 6 / 25 + SileroWindowSamples)
                {
                    SpeculativeCache.TriggerWarmSnapshot();
                    WhisperServer.PrewarmForSpeech();
                }
                if (!playbackFeed && activeSpeech.Count % (SampleRate * 4 / 5) < SileroWindowSamples)
                    SwoopletClient.SuspendPrewarm(1500);
                if (earlybirdStreamActive) Earlybird.EarlybirdLocalStt.Shared.FeedFloat16k(vadFrame);
                FeedKrokoPartial(vadInput, partials);
                sileroSamplesSincePartial += SileroWindowSamples;
                // Count voiced frames after a partial so Silero's 360 ms silence tail does not
                // defeat the 0 ms Parakeet fast path, while real trailing speech still blocks truncation.
                // Use a relative-to-floor threshold so quiet trailing words still block the fast path.
                float frameRmsForTail = frameRms;
                float tailFloor = Math.Clamp(noiseFloorRms, MinNoiseFloorRms, MaxNoiseFloorRms);
                if (partialEmittedForUtterance && frameRmsForTail >= Math.Max(0.0009F, tailFloor * 1.35F))
                    speechSamplesAfterPartial += SileroWindowSamples;
                lock (stateGate)
                {
                    speechActivityChunks++;
                    lastSpeechTimestamp = chunkEnd;
                }
                if (partialCadenceRetry)
                {
                    partialCadenceRetry = false;
                    int retryNeeded = partialEmittedForUtterance ? PartialIntervalSamples : FirstPartialSpeechSamples;
                    if (utteranceConstrainedPower) retryNeeded *= 2;
                    if (sileroSamplesSincePartial < retryNeeded) sileroSamplesSincePartial = retryNeeded;
                }
                int neededPartial = partialEmittedForUtterance ? PartialIntervalSamples : FirstPartialSpeechSamples;
                if (utteranceConstrainedPower) neededPartial *= 2;
                if (activeSpeech.Count >= FirstPartialSpeechSamples &&
                    sileroSamplesSincePartial >= neededPartial &&
                    activeSpeech.Count <= SampleRate * 9 / 2)
                {
                    if (earlybirdStreamActive)
                    {
                        if (activeSpeech.Count >= SampleRate * 6 / 25) SpeculativeCache.TriggerWarmSnapshot();
                        sileroSamplesSincePartial = 0;
                        continue;
                    }
                    if (Volatile.Read(ref partialDecodeBusy) != 0) continue;
                    float[] partialBuf = activeSpeech.ToArray();
                    if (!HasSpeechEnergy(partialBuf, out _, out _))
                    {
                        sileroSamplesSincePartial = 0;
                        continue;
                    }
                    // Speculatively warm WorldState + UIA + Swooplet once real speech reaches >= 240 ms.
                    if (!playbackFeed && partialBuf.Length >= SampleRate * 6 / 25) SpeculativeCache.TriggerWarmSnapshot();
                    long pGen = Interlocked.Read(ref generation);
                    long pSerial = Volatile.Read(ref utteranceSerial);
                    long pEpoch = ReadPartialEpoch();
                    float pFloor = noiseFloorRms;
                    if (SchedulePartialDecode(partialBuf, pGen, pSerial, pEpoch, pFloor))
                        sileroSamplesSincePartial = 0;
                }
            }
            else if (!tentativeOnset)
            {
                lock (stateGate)
                {
                    if (!deadZero && frameRms < 0.015F) AdaptNoiseFloorLocked(frameRms, framePeak);
                }
                PushPreRoll(vadFrame);
                // Trigger on any non-voiced frame while speaking: Silero's IsSpeechDetected can stay
                // asserted through the silence tail until the endpoint fires, so requiring !sileroDetected
                // here made trailing-silence speculation unreachable and pushed Whisper after commit.
                if (sileroWasSpeaking)
                {
                    sileroTrailingSilenceSamples += SileroWindowSamples;
                    if (!sileroTrailingSpeculativeStarted &&
                        sileroTrailingSilenceSamples >= SpeculativeTrailingSilenceSamples &&
                        sileroVoicedSamples >= SpeculativeMinVoicedSamples &&
                        SileroSpeculativeAllowed())
                    {
                        float[] specCandidate = BuildSileroSpeculativeCandidate();
                        if (specCandidate != null && StartSpeculativeWhisper(specCandidate, partial, 1.0F))
                        {
                            sileroTrailingSpeculativeStarted = true;
                            sileroLastSpeculativeStartTicks = Stopwatch.GetTimestamp();
                            sileroVoicedSamplesAtLastSpeculative = sileroVoicedSamples;
                            Program.Log($"Speculative Whisper overlap started (trailing={sileroTrailingSilenceSamples * 1000 / SampleRate}ms, voiced={sileroVoicedSamples / (float)SampleRate:0.00}s)");
                        }
                    }
                }
                if (pendingTurn.Count > 0 && !sileroWasSpeaking)
                {
                    pendingSilenceSamples += SileroWindowSamples;
                    if (pendingSilenceSamples >= pendingTurnHoldSamples)
                    {
                        // If new speech resumed while the hold was pending, activeSpeech holds the
                        // held prefix plus the new voiced frames; emit that instead of dropping the tail.
                        float[] flushSeg = activeSpeech.Count > pendingTurn.Count ? activeSpeech.ToArray() : pendingTurn.ToArray();
                        pendingTurn.Clear();
                        pendingTurnAgeSamples = 0;
                        pendingTurnHoldSamples = SmartTurnHoldSamples;
                        activeSpeech.Clear();
                        pendingSilenceSamples = 0;
                        preRollCount = 0;
                        preRollPos = 0;
                        if (!playbackFeed) SpeculativeCache.TriggerWarmSnapshot(force: true);
                        EmitFinalizedSegment(flushSeg, partial, partials, finals, genuineSpeech: true);
                        partial = "";
                        partialEmittedForUtterance = false;
                        Volatile.Write(ref partialSerial, -1);
                        sileroSamplesSincePartial = 0;
                        speechSamplesAfterPartial = 0;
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
                // Silero was fed frame-normalized audio for detection; its segment output carries that
                // frame-by-frame gain (timbre pumping) and never matches the raw speculative snapshot.
                // Use the raw mirror captured from the same frames so decoding gets true microphone audio
                // and the speculative Prepared buffer can be reused instead of running AGC/denoiser twice.
                if (sileroMirrorActive && segmentSamples != null)
                {
                    float[] rawMirror = sileroMirror.ToArray();
                    if (rawMirror.Length >= MinSpeechSamples &&
                        rawMirror.Length >= segmentSamples.Length * 8 / 10 &&
                        rawMirror.Length <= segmentSamples.Length + PreRollCapacity + SileroWindowSamples * 8)
                        segmentSamples = rawMirror;
                }
                sileroMirror.Clear();
                sileroMirrorActive = false;
                sileroTrailingSilenceSamples = 0;
                sileroTrailingSpeculativeStarted = false;

                // Merge with any held mid-sentence continuation segment.
                float[] combined = segmentSamples;
                if (pendingTurn.Count > 0 && segmentSamples != null && segmentSamples.Length > 0)
                {
                    var merged = new float[pendingTurn.Count + segmentSamples.Length];
                    pendingTurn.CopyTo(0, merged, 0, pendingTurn.Count);
                    Array.Copy(segmentSamples, 0, merged, pendingTurn.Count, segmentSamples.Length);
                    pendingTurn.Clear();
                    pendingTurnAgeSamples = 0;
                    pendingTurnHoldSamples = SmartTurnHoldSamples;
                    pendingSilenceSamples = 0;
                    combined = merged;
                }

                // Drop ultra-quiet noise pops BEFORE SmartTurn / Parakeet / Whisper (kills idle CPU + hallucinated holds).
                float segAvg = 0F, segPeak = 0F;
                if (combined == null || combined.Length < MinSpeechSamples || !HasSpeechEnergy(combined, out segAvg, out segPeak))
                {
                    if (combined != null && combined.Length >= MinSpeechSamples)
                        Program.Log($"SNR skipped quiet seg rms={segAvg:0.0000} peak={segPeak:0.0000} floor={noiseFloorRms:0.0000}");
                    if (pendingTurn.Count == 0) CancelSpeculativeWhisper();
                    InvalidatePartialEpoch();
                    if (earlybirdStreamActive) { earlybirdStreamActive = false; ClearEarlybirdPartial(); try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { } }
                    sileroWasSpeaking = false;
                    sileroVoicedSamples = 0;
                    activeSpeech.Clear();
                    pendingTurn.Clear();
                    pendingTurnAgeSamples = 0;
                    pendingTurnHoldSamples = SmartTurnHoldSamples;
                    pendingSilenceSamples = 0;
                    preRollCount = 0;
                    preRollPos = 0;
                    sileroSamplesSincePartial = 0;
                    speechSamplesAfterPartial = 0;
                    partial = "";
                    partialEmittedForUtterance = false;
                    Volatile.Write(ref partialSerial, -1);
                    continue;
                }

                // Always have a speculative decode in flight by endpoint time (reuses any trailing-silence pass).
                if (!playbackFeed) StartSpeculativeWhisper(combined, partial, 1.0F);

                // Smart Turn v3.2 semantic endpoint check (~2-5 ms CPU after sparse mel + const-pad skip):
                // Hold mid-sentence pauses instead of cutting users off.
                // A clean short imperative only skips the SmartTurn hold while the partial is fresh:
                // if voiced speech followed the partial (<=160 ms budget), the partial may be a prefix
                // of a longer command and the semantic endpoint check must still run.
                bool cleanShortImperative = !string.IsNullOrWhiteSpace(partial) &&
                                            speechSamplesAfterPartial <= 2560 &&
                                            VoiceSmartHelpers.IsCleanShortImperativeCommand(partial);
                bool canHold = SmartTurnGate.IsAvailable &&
                               combined.Length >= SampleRate / 2 &&
                               combined.Length < SmartTurnMaxMergeSamples &&
                               !(!string.IsNullOrWhiteSpace(partial) && speechSamplesAfterPartial <= 2560 && IsInstantExactCommand(partial, Actions.MatchesKnownAppName)) &&
                               !cleanShortImperative;
                if (canHold)
                {
                    float endProb = SmartTurnGate.PredictEndProbability(combined);
                    float threshold = UltrafastSpeech ? SmartTurnUltrafastThreshold : SmartTurnEndThreshold;
                    bool incompleteClause = !string.IsNullOrWhiteSpace(partial) &&
                                            endProb >= 0.35f && endProb < threshold + 0.15f &&
                                            (EndsWithIncompleteClause(partial) || VoiceSmartHelpers.HasTrailingContinuationWord(partial));
                    if (endProb < threshold || incompleteClause)
                    {
                        StartSpeculativeWhisper(combined, partial, endProb);
                        pendingTurn.AddRange(combined);
                        pendingTurnAgeSamples = 0;
                        pendingTurnHoldSamples = incompleteClause || endProb < 0.25f
                            ? SmartTurnHoldSamples
                            : SmartTurnAmbiguousHoldSamples;
                        pendingSilenceSamples = 0;
                        sileroWasSpeaking = false;
                        activeSpeech.Clear();
                        sileroSamplesSincePartial = 0;
                        speechSamplesAfterPartial = 100_000; // held segments must never take the 0 ms partial fast path
                        Program.Log($"SmartTurn hold ({combined.Length / (float)SampleRate:0.00}s, endProb={endProb:0.000}{(incompleteClause ? ", incomplete" : "")}, hold={pendingTurnHoldSamples * 1000 / SampleRate}ms)");
                        continue;
                    }
                    Program.Log($"SmartTurn commit ({combined.Length / (float)SampleRate:0.00}s, endProb={endProb:0.000})");
                }
                // Overlap full Bitmap + UIA + WorldState capture with Whisper's ~500 ms CUDA pass (0 ms Turn-0 wait!).
                if (!playbackFeed) SpeculativeCache.TriggerWarmSnapshot(force: true);

                EmitFinalizedSegment(combined, partial, partials, finals);
                sileroWasSpeaking = false;
                activeSpeech.Clear();
                preRollCount = 0;
                preRollPos = 0;
                sileroSamplesSincePartial = 0;
                speechSamplesAfterPartial = 0;
                partial = "";
                partialEmittedForUtterance = false;
            }
        }
    }

    bool TryHandleSileroSilentEndpoint(List<Result> partials, List<Result> finals)
    {
        if (!SmartTurnGate.IsAvailable) return false;
        bool genuineSpeech = sileroVoicedSamples >= MinSpeechSamples ||
                             !string.IsNullOrWhiteSpace(partial) ||
                             partialEmittedForUtterance;
        if (!genuineSpeech) return false;
        float[] combined = BuildSileroEndpointCandidate();
        if (combined == null || combined.Length < MinSpeechSamples) return false;
        if (!HasSpeechEnergy(combined, out _, out _)) return false;

        if (!playbackFeed) StartSpeculativeWhisper(combined, partial, 1.0F);

        bool cleanShortImperative = !string.IsNullOrWhiteSpace(partial) &&
                                    speechSamplesAfterPartial <= 2560 &&
                                    VoiceSmartHelpers.IsCleanShortImperativeCommand(partial);
        bool canHold = combined.Length >= SampleRate / 2 &&
                       combined.Length < SmartTurnMaxMergeSamples &&
                       !(!string.IsNullOrWhiteSpace(partial) && speechSamplesAfterPartial <= 2560 && IsInstantExactCommand(partial, Actions.MatchesKnownAppName)) &&
                       !cleanShortImperative;
        if (canHold)
        {
            float endProb = SmartTurnGate.PredictEndProbability(combined);
            float threshold = UltrafastSpeech ? SmartTurnUltrafastThreshold : SmartTurnEndThreshold;
            bool incompleteClause = !string.IsNullOrWhiteSpace(partial) &&
                                    endProb >= 0.35f && endProb < threshold + 0.15f &&
                                    (EndsWithIncompleteClause(partial) || VoiceSmartHelpers.HasTrailingContinuationWord(partial));
            if (endProb < threshold || incompleteClause)
            {
                pendingTurn.Clear();
                pendingTurn.AddRange(combined);
                pendingTurnAgeSamples = 0;
                pendingTurnHoldSamples = incompleteClause || endProb < 0.25f
                    ? SmartTurnHoldSamples
                    : SmartTurnAmbiguousHoldSamples;
                pendingSilenceSamples = 0;
                sileroWasSpeaking = false;
                activeSpeech.Clear();
                sileroMirror.Clear();
                sileroMirrorActive = false;
                sileroTrailingSilenceSamples = 0;
                sileroTrailingSpeculativeStarted = false;
                sileroFalseSpeechSamples = 0;
                sileroOnsetConfirmSamples = 0;
                sileroIdleCalmFrames = 0;
                sileroSamplesSincePartial = 0;
                speechSamplesAfterPartial = 100_000;
                try { sileroVad.Reset(); } catch { }
                Program.Log($"SmartTurn hold ({combined.Length / (float)SampleRate:0.00}s, endProb={endProb:0.000}{(incompleteClause ? ", incomplete" : "")}, hold={pendingTurnHoldSamples * 1000 / SampleRate}ms)");
                return true;
            }
            Program.Log($"SmartTurn commit ({combined.Length / (float)SampleRate:0.00}s, endProb={endProb:0.000})");
        }
        if (!playbackFeed) SpeculativeCache.TriggerWarmSnapshot(force: true);
        EmitFinalizedSegment(combined, partial, partials, finals);
        sileroWasSpeaking = false;
        activeSpeech.Clear();
        pendingTurn.Clear();
        pendingTurnAgeSamples = 0;
        pendingSilenceSamples = 0;
        pendingTurnHoldSamples = SmartTurnHoldSamples;
        sileroMirror.Clear();
        sileroMirrorActive = false;
        sileroTrailingSilenceSamples = 0;
        sileroTrailingSpeculativeStarted = false;
        sileroFalseSpeechSamples = 0;
        sileroOnsetConfirmSamples = 0;
        sileroIdleCalmFrames = 0;
        sileroSamplesSincePartial = 0;
        preRollCount = 0;
        preRollPos = 0;
        ResetSileroSpeculativeDebounce();
        try { sileroVad.Reset(); } catch { }
        partial = "";
        partialEmittedForUtterance = false;
        Volatile.Write(ref partialSerial, -1);
        speechSamplesAfterPartial = 0;
        return true;
    }

    void EmitFinalizedSegment(float[] segmentSamples, string parakeetDraft, List<Result> partials, List<Result> finals, bool genuineSpeech = false)
    {
        ResetKrokoPartialStream();
        bool sustainedSpeech = genuineSpeech || sileroVoicedSamples >= SampleRate / 5;
        sileroVoicedSamples = 0;
        // Adopt a partial that completed just before endpoint commit instead of dropping it with the epoch.
        // This keeps the newest live text visible and feeds the 0 ms Parakeet fast path its freshest draft.
        if (partials != null) ConsumePendingPartial(partials, activeItemGeneration);
        if (!string.IsNullOrWhiteSpace(partial)) parakeetDraft = partial;
        InvalidatePartialEpoch();
        if (segmentSamples != null && segmentSamples.Length >= MinSpeechSamples && UsingEarlybird && !WhisperServer.IsAvailable)
        {
            long ebSerial = Volatile.Read(ref utteranceSerial);
            if (TryDispatchEarlybirdHybrid(segmentSamples, parakeetDraft, partialEmittedForUtterance, ebSerial))
            {
                CancelSpeculativeWhisper();
                earlybirdStreamActive = false;
                partialEmittedForUtterance = false;
                return;
            }
        }
        if (earlybirdStreamActive)
        {
            earlybirdStreamActive = false;
            try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { }
        }
        bool partialAlready = partialEmittedForUtterance;
        partialEmittedForUtterance = false;
        if (segmentSamples == null || segmentSamples.Length < MinSpeechSamples)
        {
            ResetEndpointAsEmpty();
            return;
        }

        long gen = Interlocked.Read(ref generation);
        long itemGen = activeItemGeneration;
        long serial = Volatile.Read(ref utteranceSerial);
        long firstTs, lastTs;
        bool firstRep;
        double firstMsSnap;
        int speechAfter;
        float floor;
        lock (stateGate)
        {
            firstTs = firstSpeechTimestamp;
            lastTs = lastSpeechTimestamp;
            firstRep = firstPartialReported;
            firstMsSnap = currentFirstPartialMs;
            endpointCount++;
            firstSpeechTimestamp = -1;
            lastSpeechTimestamp = -1;
            firstPartialReported = false;
            currentFirstPartialMs = -1;
            speechAfter = speechSamplesAfterPartial;
            floor = noiseFloorRms;
        }
        string draft = parakeetDraft ?? "";
        float[] segmentCopy = segmentSamples;
        var barrier = processEmitBarrier;
        var metrics = new DecodeMetrics();
        var ticket = RegisterFinal(Interlocked.Increment(ref finalSequenceCounter));
        StageTimingRecorder.Shared.Mark(TimingStage.Commit);
        _ = Task.Run(async () =>
        {
            bool delivered = false;
            try
            {
                string finalText = "";
                string backend = WhisperServer.IsAvailable ? "whisper-local" : "parakeet";
                try
                {
                    if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                    finalText = DecodeFinalOrPartial(segmentCopy, true, out _, draft, gen, itemGen, speechAfter, floor, serial, metrics: metrics, genuineSpeech: sustainedSpeech);
                    if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                }
                catch (Exception ex)
                {
                    Program.Log("final decode failed: " + ex.GetBaseException().Message);
                    if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                    finalText = "";
                }
                finally
                {
                    CancelSpeculativeMatching(gen, serial, segmentCopy);
                }
                if (barrier != null)
                {
                    try { await barrier.Task.ConfigureAwait(false); } catch { }
                }
                if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                delivered = await EmitAsyncFinalAsync(finalText, backend, partialAlready, firstTs, lastTs, firstRep, firstMsSnap, serial, ticket, metrics, metrics.AvgRms, metrics.Floor).ConfigureAwait(false);
            }
            finally
            {
                CompleteFinalTurn(ticket, delivered);
            }
        });
    }

    void ResetEndpointAsEmpty()
    {
        lock (stateGate)
        {
            endpointCount++;
            emptyEndpointCount++;
            firstSpeechTimestamp = -1;
            lastSpeechTimestamp = -1;
            firstPartialReported = false;
            currentFirstPartialMs = -1;
        }
    }

    void MarkEmptyEndpoint()
    {
        lock (stateGate) emptyEndpointCount++;
    }

    bool StaleFinalSuperseded(long? utteranceSerialSnapshot)
    {
        if (!utteranceSerialSnapshot.HasValue) return false;
        long current = Volatile.Read(ref utteranceSerial);
        return utteranceSerialSnapshot.Value != current && Volatile.Read(ref partialSerial) == current;
    }

    async Task<bool> EmitAsyncFinalAsync(string finalText, string backend, bool partialAlreadyEmitted, long firstTs, long lastTs, bool firstRep, double firstMsSnap, long? utteranceSerialSnapshot, FinalOrderTicket ticket, DecodeMetrics metrics = null, float avgRms = 0F, float floor = 0F)
    {
        if (ticket != null && !await WaitForFinalTurnAsync(ticket).ConfigureAwait(false)) return false;
        // A slow final from an older utterance must never land after the newer utterance has already
        // emitted a partial, or Brain's final boundary would wipe the new utterance's dedupe/steering state.
        if (StaleFinalSuperseded(utteranceSerialSnapshot))
        {
            Program.Log("dropped stale final after newer live partial");
            return false;
        }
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
        if (finalText.Length == 0 || disposed) return true;
        double totalMs = firstTs >= 0 ? ElapsedMs(firstTs, endNow) : -1;
        double whisperMs = metrics != null ? metrics.WhisperMs : -1;
        float logRms = metrics != null ? metrics.AvgRms : avgRms;
        float logFloor = metrics != null ? metrics.Floor : floor;
        Program.Log($"voice-lat onset->partial={finalFirstMs:0}ms tail->commit={finalLatencyMs:0}ms whisper={whisperMs:0}ms total={totalMs:0}ms rms={logRms:0.0000} floor={logFloor:0.0000}");
        int wc = finalText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        StageTimingRecorder.Shared.Mark(TimingStage.SttDone, backend, wc);
        if (!partialAlreadyEmitted &&
            (!utteranceSerialSnapshot.HasValue || utteranceSerialSnapshot.Value == Volatile.Read(ref utteranceSerial)))
            Raise(PartialTextChanged, new Result(finalText, finalFirstMs, -1));
        // Re-check after the await chain: if a newer utterance began during delivery ordering, drop the stale final.
        if (StaleFinalSuperseded(utteranceSerialSnapshot)) return false;
        Raise(UtteranceFinalized, new Result(finalText, finalFirstMs, finalLatencyMs));
        StageTimingRecorder.Shared.Mark(TimingStage.Dispatch);
        return true;
    }

    bool TryDispatchEarlybirdHybrid(float[] rawSamples, string draft, bool partialAlreadyEmitted, long utteranceSerialSnapshot = 0)
    {
        if (!HasSpeechEnergy(rawSamples, out float rawAvgGate, out float rawPeakGate))
        {
            if (earlybirdStreamActive) Earlybird.EarlybirdLocalStt.Shared.ResetStream();
            Program.Log($"SNR skipped final rms={rawAvgGate:0.0000} peak={rawPeakGate:0.0000} floor={noiseFloorRms:0.0000}");
            ResetEndpointAsEmpty();
            return true;
        }
        bool hasWakeOverride = !string.IsNullOrWhiteSpace(draft) &&
            (WakeNameRx.IsMatch(draft) || (rawAvgGate >= 0.018F && WakeStopRx.IsMatch(draft)));
        if (!playbackFeed && !hasWakeOverride &&
            EchoMonitor.IsLikelyAcousticBleed(rawSamples, rawAvgGate, rawPeakGate, Environment.TickCount64))
        {
            if (earlybirdStreamActive) Earlybird.EarlybirdLocalStt.Shared.ResetStream();
            ResetEndpointAsEmpty();
            return true;
        }

        long gen = Interlocked.Read(ref generation);
        long firstTs, lastTs;
        bool firstRep;
        double firstMsSnap;
        lock (stateGate)
        {
            firstTs = firstSpeechTimestamp;
            lastTs = lastSpeechTimestamp;
            firstRep = firstPartialReported;
            firstMsSnap = currentFirstPartialMs;
            endpointCount++;
            firstSpeechTimestamp = -1;
            lastSpeechTimestamp = -1;
            firstPartialReported = false;
            currentFirstPartialMs = -1;
        }
        bool hadStream = earlybirdStreamActive;
        string ebPartialSnap;
        lock (partialResultGate)
        {
            ebPartialSnap = earlybirdLastPartial;
            earlybirdLastPartial = "";
        }
        var barrier = processEmitBarrier;
        var ebMetrics = new DecodeMetrics { WhisperMs = 0, Backend = "earlybird", AvgRms = rawAvgGate, PeakRms = rawPeakGate, Floor = noiseFloorRms };
        long finalSerial = utteranceSerialSnapshot > 0 ? utteranceSerialSnapshot : Volatile.Read(ref utteranceSerial);
        var ticket = RegisterFinal(Interlocked.Increment(ref finalSequenceCounter));
        StageTimingRecorder.Shared.Mark(TimingStage.Commit);

        _ = Task.Run(async () =>
        {
            bool delivered = false;
            try
            {
                if (gen != Interlocked.Read(ref generation)) return;
                if (StaleFinalSuperseded(finalSerial)) return;
                // Speaker verification and GTCRN/AGC prep run on this task, not the ASR worker thread.
                // The Earlybird finish request is started first so it overlaps both.
                CancellationTokenSource ebCts = null;
                Task<Earlybird.EarlybirdUpdate> ebFinishTask = null;
                string ebText = ebPartialSnap;
                float ebConf = 0f;
                string pText = "";
                bool validated = false;
                try
                {
                    if (hadStream && Earlybird.EarlybirdLocalStt.Shared.IsLoadedInRam)
                    {
                        ebCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken());
                        ebCts.CancelAfter(1200);
                        ebFinishTask = Earlybird.EarlybirdLocalStt.Shared.FinishCurrentUtteranceAsync(ebCts.Token, (ulong)(gen + 1));
                    }
                    if (!playbackFeed && SpeakerGate.IsEnrolled && !SpeakerGate.ShouldAccept(rawSamples))
                    {
                        MarkEmptyEndpoint();
                        try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { }
                        return;
                    }
                    if (!playbackFeed && rawSamples.Length >= SampleRate)
                        LastUtteranceAudio = (float[])rawSamples.Clone();
                    float[] prepared = PrepareAudio(rawSamples);
                    if (prepared == null)
                    {
                        MarkEmptyEndpoint();
                        try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { }
                        return;
                    }
                    validated = true;
                    long sw0 = Stopwatch.GetTimestamp();
                    if (ebFinishTask != null)
                    {
                        var upd = await ebFinishTask.ConfigureAwait(false);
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
                        if (barrier != null)
                        {
                            try { await barrier.Task.ConfigureAwait(false); } catch { }
                        }
                        if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                        delivered = await EmitAsyncFinalAsync(ebText, "earlybird-fast", partialAlreadyEmitted, firstTs, lastTs, firstRep, firstMsSnap, finalSerial, ticket, ebMetrics).ConfigureAwait(false);
                        return;
                    }

                    // Refine with English-only Parakeet TDT v2 for high accuracy; fall back to confident Earlybird if Parakeet misses.
                    long p0 = Stopwatch.GetTimestamp();
                    pText = DecodeOfflineParakeet(prepared);
                    double pMs = ElapsedMs(p0, Stopwatch.GetTimestamp());
                    if (gen != Interlocked.Read(ref generation)) return;
                    Program.Log($"Earlybird ({ebMs:0} ms, conf={ebConf:0.00}): '{ebText}' | parakeet-v2 ({pMs:0} ms): '{pText}' rms={rawAvgGate:0.0000}");
                }
                catch (Exception ex)
                {
                    Program.Log("Earlybird hybrid decode fallback: " + ex.GetBaseException().Message);
                    if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                }
                finally
                {
                    if (ebCts != null)
                    {
                        if (ebFinishTask == null || ebFinishTask.IsCompleted)
                        {
                            try { ebCts.Dispose(); } catch { }
                        }
                        else
                        {
                            var ctsToDispose = ebCts;
                            _ = ebFinishTask.ContinueWith(_ => { try { ctsToDispose.Dispose(); } catch { } }, CancellationToken.None,
                                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        }
                    }
                }
                if (!validated || gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;

                string finalText = pText.Length > 0 ? pText : (ebConf >= 0.80f ? ebText : "");
                if (rawAvgGate < 0.0030F && rawPeakGate < 0.015F && ebConf < 0.85f) finalText = "";
                Program.Log($"Earlybird final: '{ebText}' | parakeet-v2: '{pText}' rms={rawAvgGate:0.0000} -> '{finalText}'");
                if (barrier != null)
                {
                    try { await barrier.Task.ConfigureAwait(false); } catch { }
                }
                if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                delivered = await EmitAsyncFinalAsync(finalText, pText.Length > 0 ? "earlybird+parakeet-v2" : "earlybird", partialAlreadyEmitted, firstTs, lastTs, firstRep, firstMsSnap, finalSerial, ticket, ebMetrics).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Program.Log("Earlybird hybrid fallback: " + ex.GetBaseException().Message);
            }
            finally
            {
                CompleteFinalTurn(ticket, delivered);
            }
        });
        return true;
    }

    internal static bool CanUseUltrafastParakeet(string text, float rms, Func<string, bool> matchesKnownApp = null)
    {
        if (string.IsNullOrWhiteSpace(text) || rms < 0.014F) return false;
        string s = text.Trim();
        if (s.Length < 4 || s.Length > 48 || s.EndsWith('?') || HasNonAsciiLetter(s)) return false;
        s = UfLeadRx.Replace(s, "").Trim();
        int words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (words is < 1 or > 6) return false;
        if (UfSimpleCmdRx.IsMatch(s)) return true;
        var mAppVerb = UfAppVerbRx.Match(s);
        if (mAppVerb.Success)
        {
            string arg = mAppVerb.Groups[1].Value.Trim();
            var check = matchesKnownApp ?? Actions.MatchesKnownAppName;
            return check(arg);
        }
        return false;
    }

    internal static float[] LastUtteranceAudio { get; private set; }

    string DecodeFinalOrPartial(float[] rawSamples, bool allowCloud, out bool parakeetCorroborated, string lastParakeet = "",
        long? expectedGeneration = null, long? itemGenerationOverride = null,
        int? speechSamplesAfterPartialOverride = null, float? noiseFloorOverride = null,
        long? finalSerial = null, bool nonBlockingDecode = false, long? partialEpochGuard = null,
        DecodeMetrics metrics = null, bool genuineSpeech = false)
    {
        parakeetCorroborated = false;
        if (rawSamples == null || rawSamples.Length < MinSpeechSamples) return "";
        if (StaleFinalSuperseded(finalSerial)) return "";
        if (partialEpochGuard.HasValue && ReadPartialEpoch() != partialEpochGuard.Value) return "";
        long itemGen = itemGenerationOverride ?? activeItemGeneration;
        long expectedGen = expectedGeneration ?? itemGen;
        int speechAfterPartial = speechSamplesAfterPartialOverride ?? speechSamplesAfterPartial;
        float rawFloor = noiseFloorOverride ?? noiseFloorRms;
        float floor = Math.Clamp(rawFloor, MinNoiseFloorRms, MaxNoiseFloorRms);
        if (!HasSpeechEnergy(rawSamples, out float rawAvgGate, out float rawPeakGate, floor))
        {
            if (allowCloud) Program.Log($"SNR skipped final rms={rawAvgGate:0.0000} peak={rawPeakGate:0.0000} floor={floor:0.0000}");
            return "";
        }
        if (metrics != null)
        {
            metrics.Floor = floor;
            metrics.AvgRms = rawAvgGate;
            metrics.PeakRms = rawPeakGate;
        }
        bool whisperConfident = false;
        // Always-on time-aligned loopback envelope bleed guard (runs across SmartTurn's trailing silence lag).
        // Applies to live partials too so speaker bleed never reaches partial-safe routes before the final guard.
        // Explicit wake/stop/mute phrases pass through so users can shout commands over loud video playback.
        bool hasWakeOverride = !string.IsNullOrWhiteSpace(lastParakeet) &&
            (WakeNameRx.IsMatch(lastParakeet) || (rawAvgGate >= 0.018F && WakeStopRx.IsMatch(lastParakeet)));
        if (!playbackFeed && !hasWakeOverride &&
            EchoMonitor.RecentPeakPlaybackRms(5000) >= 0.015F &&
            EchoMonitor.IsLikelyAcousticBleed(rawSamples, rawAvgGate, rawPeakGate, Environment.TickCount64))
            return "";
        // Zero-VRAM CAM++ speaker verification: silent no-op until user enrolls a voiceprint ("enroll my voice").
        // Started here and awaited only when returning text, so embedding overlaps Whisper/Parakeet decode.
        Task<bool> speakerTask = null;
        if (allowCloud && !playbackFeed && SpeakerGate.IsEnrolled)
            speakerTask = Task.Run(() => { try { return SpeakerGate.ShouldAccept(rawSamples); } catch { return true; } });
        bool audioStored = false;
        string Gate(string text, bool corroborated)
        {
            if (string.IsNullOrEmpty(text)) return "";
            text = CollapseRepeatedAdjacentPhrase(text);
            if (string.IsNullOrEmpty(text)) return "";
            if (IsOutroGhost(text)) return "";
            bool shortAnswerActive = VoiceSmartHelpers.IsAnswerWindowOpen() && VoiceSmartHelpers.IsShortAnswer(text);
            if (!shortAnswerActive && IsLikelyHallucination(text, rawAvgGate, rawPeakGate, floor))
            {
                // Both engines agreeing on a real quiet phrase with a real syllable peak is not a ghost.
                // A high-confidence standalone short answer ("Yes.", "No.", "Okay.", "Sure.", "Stop.", "Wait.")
                // spoken cleanly above the noise floor is real speech, not an ambient noise cliche.
                bool confidentShortAnswer = IsStandaloneShortAnswer(text) &&
                    (corroborated || whisperConfident) &&
                    rawPeakGate >= 0.022F &&
                    rawAvgGate >= Math.Max(0.0040F, floor * 2.5F);
                if (!(corroborated && rawPeakGate >= 0.022F) && !confidentShortAnswer) return "";
            }
            if (rawAvgGate < 0.0032F && rawPeakGate < 0.018F && !corroborated && !whisperConfident) return "";
            float quietGate = Math.Clamp(Math.Max(0.0085F, floor * 4.2F), 0.0085F, 0.012F);
            if (rawAvgGate < quietGate && rawPeakGate < 0.022F &&
                text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 3 &&
                !corroborated && !whisperConfident)
            {
                if (allowCloud)
                    Program.Log($"asr dropped quiet uncorroborated long text rms={rawAvgGate:0.0000} peak={rawPeakGate:0.0000} floor={floor:0.0000}");
                return "";
            }
            if (speakerTask != null && !speakerTask.GetAwaiter().GetResult()) return "";
            if (allowCloud && !playbackFeed && rawSamples.Length >= SampleRate && !audioStored)
            {
                audioStored = true;
                LastUtteranceAudio = (float[])rawSamples.Clone();
            }
            return text;
        }

        // Option A0: zero-latency Parakeet-first fast path for exact commands, ONLY when <=160 ms of voiced
        // audio followed the decoded partial so compound tails (verb + app + follow-up) never truncate.
        bool partialFresh = !string.IsNullOrWhiteSpace(lastParakeet) && speechAfterPartial <= 2560;
        if (allowCloud && partialFresh &&
            ((rawAvgGate >= 0.008F && IsInstantExactCommand(lastParakeet, Actions.MatchesKnownAppName)) ||
             (UltrafastSpeech && CanUseUltrafastParakeet(lastParakeet, rawAvgGate))))
        {
            string fast = lastParakeet.Trim();
            parakeetCorroborated = true;
            if (metrics != null) { metrics.WhisperMs = 0; metrics.Backend = "parakeet-fast"; }
            Program.Log($"Parakeet fast (0 ms{(UltrafastSpeech ? ", uf" : "")}): '{fast}' rms={rawAvgGate:0.0000}");
            return Gate(fast, parakeetCorroborated);
        }

        // Adaptive quiet-mic gate: check fast CPU Parakeet before dropping quiet commands with no partial yet
        // (short 500-790 ms utterances might not have emitted a partial), while still skipping GPU Whisper on room noise.
        float adaptiveQuiet = Math.Clamp(Math.Max(0.009F, floor * 4.5F), 0.009F, 0.012F);
        // A strong syllable peak over the room floor is real far-field speech even when its average RMS
        // is quiet; do not skip Whisper for it just because the fast Parakeet draft came back empty.
        bool strongQuietPeak = rawPeakGate >= Math.Max(0.028F, floor * 10.0F);
        bool skipQuietUncorroborated = rawAvgGate < adaptiveQuiet && string.IsNullOrWhiteSpace(lastParakeet) && !strongQuietPeak;
        bool superseded = StaleFinalSuperseded(finalSerial);

        // Consume a speculative pause-hold decode only if it was prepared for this exact utterance audio.
        SpeculativeEntry spec = allowCloud && !playbackFeed && WhisperServer.IsAvailable && !superseded
            ? TakeSpeculative(rawSamples, expectedGen, finalSerial, floor)
            : null;

        float[] prepared = null;
        if (spec != null)
        {
            try { spec.StartTask?.GetAwaiter().GetResult(); } catch { }
            prepared = spec.Prepared;
            if (prepared == null || spec.WhisperTask == null || spec.ParakeetTask == null)
            {
                DisposeSpeculativeEntry(spec);
                spec = null;
                prepared = null;
            }
        }
        if (prepared == null)
        {
            // Raw audio default (Benson v0.8.0: 12.9% -> 4.0% WER): skip TrimDeadAir unless FEATHER_ASR_RAW_AUDIO=0.
            float[] audioForPrep = !UseRawAudio && allowCloud && !playbackFeed && WhisperServer.IsAvailable
                ? TrimDeadAir(rawSamples, floor)
                : rawSamples;
            prepared = PrepareAudio(audioForPrep, skipIfBusy: !allowCloud);
            if (prepared == null)
            {
                if (spec != null) DisposeSpeculativeEntry(spec);
                return "";
            }
        }

        // Unlimited local GPU whisper.cpp large-v3-turbo-q5_0 (mic only; loopback uses fast CPU Parakeet).
        if (allowCloud && WhisperServer.IsAvailable && !superseded && !playbackFeed)
        {
            Task<string> fullParakeetTask;
            WhisperServer.WhisperResult wRes = null;
            bool whisperCancelled = false;
            bool canPreempt = genuineSpeech || HasSustainedVoicedSpeech(rawSamples, floor);
            long sw0 = Stopwatch.GetTimestamp();
            if (spec != null)
            {
                if (skipQuietUncorroborated)
                {
                    string quietPrecheck = "";
                    try { quietPrecheck = spec.ParakeetTask.GetAwaiter().GetResult() ?? ""; } catch { }
                    if (string.IsNullOrWhiteSpace(quietPrecheck) || IsBackchannelOrFiller(quietPrecheck))
                    {
                        Program.Log($"Whisper skipped quiet uncorroborated rms={rawAvgGate:0.0000} floor={floor:0.0000}");
                        CancelSpeculativeEntry(spec);
                        return "";
                    }
                    lastParakeet = quietPrecheck;
                }
                fullParakeetTask = spec.ParakeetTask;
                if (CanConsiderParakeetFastPath(rawAvgGate, rawPeakGate, floor, spec.RawSamples.Length))
                {
                    try
                    {
                        if (!spec.ParakeetTask.IsCompleted)
                            _ = Task.WhenAny(spec.ParakeetTask, spec.WhisperTask, Task.Delay(140)).GetAwaiter().GetResult();
                        if (spec.ParakeetTask.IsCompleted)
                        {
                            string pFast = "";
                            try { pFast = spec.ParakeetTask.GetAwaiter().GetResult() ?? ""; } catch { }
                            if (IsSafeParakeetFastPath(pFast, rawAvgGate, rawPeakGate, floor, spec.RawSamples.Length, lastParakeet))
                            {
                                parakeetCorroborated = true;
                                if (metrics != null) { metrics.WhisperMs = 0; metrics.Backend = "parakeet-fast"; }
                                Program.Log($"Parakeet fast (spec): '{pFast.Trim()}' rms={rawAvgGate:0.0000} floor={floor:0.0000}");
                                try { spec.Cts.Cancel(); } catch (ObjectDisposedException) { }
                                DisposeSpeculativeEntry(spec);
                                return Gate(pFast.Trim(), parakeetCorroborated);
                            }
                        }
                    }
                    catch { }
                }
                SwoopletClient.SuspendPrewarm(1500);
                var prevCts = RegisterActiveWhisper(spec.Cts, canPreempt);
                if (prevCts != null && canPreempt) { try { prevCts.Cancel(); } catch (ObjectDisposedException) { } }
                try
                {
                    if (expectedGen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested ||
                        StaleFinalSuperseded(finalSerial))
                    {
                        try { spec.Cts.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    if (expectedGen == Interlocked.Read(ref generation) && !lifetime.IsCancellationRequested)
                    {
                        try { wRes = spec.WhisperTask.GetAwaiter().GetResult(); } catch { wRes = null; }
                    }
                    whisperCancelled = spec.Cts.IsCancellationRequested || expectedGen != Interlocked.Read(ref generation) ||
                        lifetime.IsCancellationRequested ||
                        StaleFinalSuperseded(finalSerial);
                }
                finally
                {
                    Interlocked.CompareExchange(ref activeWhisperCts, null, spec.Cts);
                }
                DisposeSpeculativeEntry(spec);
                spec = null;
            }
            else
            {
                string quietPrecheck = null;
                if (skipQuietUncorroborated)
                {
                    quietPrecheck = offlineRecognizer != null ? SafeDecodeOfflineParakeet(prepared) : "";
                    if (string.IsNullOrWhiteSpace(quietPrecheck) || IsBackchannelOrFiller(quietPrecheck))
                    {
                        Program.Log($"Whisper skipped quiet uncorroborated rms={rawAvgGate:0.0000} floor={floor:0.0000}");
                        return "";
                    }
                    lastParakeet = quietPrecheck;
                }
                float[] whisperInput = prepared.Length > SampleRate * 8
                    ? prepared[(prepared.Length - SampleRate * 8)..]
                    : prepared;
                // Overlap full-utterance CPU Parakeet TDT v2 with GPU Whisper (0 ms extra wall-clock!)
                // so stale partials never poison consensus or hide hallucinations.
                fullParakeetTask = quietPrecheck != null && prepared.Length <= SampleRate * 8
                    ? Task.FromResult(quietPrecheck)
                    : offlineRecognizer != null && whisperInput.Length >= MinSpeechSamples
                        ? Task.Run(() => SafeDecodeOfflineParakeet(whisperInput))
                        : Task.FromResult(lastParakeet ?? "");
                sw0 = Stopwatch.GetTimestamp();
                SwoopletClient.SuspendPrewarm(1500);
                var whisperCts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken());
                var prevCts = RegisterActiveWhisper(whisperCts, canPreempt);
                if (prevCts != null && canPreempt) { try { prevCts.Cancel(); } catch (ObjectDisposedException) { } }
                Task<WhisperServer.WhisperResult> whisperTask = null;
                try
                {
                    if (expectedGen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested)
                        return "";
                    int wavLen = 44 + whisperInput.Length * 2;
                    byte[] wavRented = ArrayPool<byte>.Shared.Rent(wavLen);
                    bool wavOwnedByTask = false;
                    try
                    {
                        EncodeWav16k(whisperInput, wavRented);
                        var rentedForTask = wavRented;
                        wavOwnedByTask = true;
                        whisperTask = Task.Run(() =>
                        {
                            try { return WhisperServer.TryTranscribeDetailed(rentedForTask, wavLen, whisperCts.Token); }
                            finally { ArrayPool<byte>.Shared.Return(rentedForTask); }
                        });
                    }
                    finally
                    {
                        if (!wavOwnedByTask) ArrayPool<byte>.Shared.Return(wavRented);
                    }
                    if (CanConsiderParakeetFastPath(rawAvgGate, rawPeakGate, floor, prepared.Length))
                    {
                        try
                        {
                            if (!fullParakeetTask.IsCompleted)
                                _ = Task.WhenAny(fullParakeetTask, whisperTask, Task.Delay(140)).GetAwaiter().GetResult();
                            if (fullParakeetTask.IsCompleted)
                            {
                                string pFast = "";
                                try { pFast = fullParakeetTask.GetAwaiter().GetResult() ?? ""; } catch { }
                                if (IsSafeParakeetFastPath(pFast, rawAvgGate, rawPeakGate, floor, prepared.Length, lastParakeet))
                                {
                                    parakeetCorroborated = true;
                                    if (metrics != null) { metrics.WhisperMs = 0; metrics.Backend = "parakeet-fast"; }
                                    Program.Log($"Parakeet fast (pre-whisper): '{pFast.Trim()}' rms={rawAvgGate:0.0000} floor={floor:0.0000}");
                                    try { whisperCts.Cancel(); } catch (ObjectDisposedException) { }
                                    return Gate(pFast.Trim(), parakeetCorroborated);
                                }
                            }
                        }
                        catch { }
                    }
                    try { wRes = whisperTask.GetAwaiter().GetResult(); } catch { wRes = null; }
                    whisperCancelled = whisperCts.IsCancellationRequested || expectedGen != Interlocked.Read(ref generation);
                }
                finally
                {
                    Interlocked.CompareExchange(ref activeWhisperCts, null, whisperCts);
                    if (whisperTask == null || whisperTask.IsCompleted)
                    {
                        try { whisperCts.Dispose(); } catch { }
                    }
                    else
                    {
                        var ctsToDispose = whisperCts;
                        _ = whisperTask.ContinueWith(_ => { try { ctsToDispose.Dispose(); } catch { } }, CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
            if (whisperCancelled)
            {
                if (expectedGen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return "";
                // Superseded by a newer utterance: finish instantly with the full-utterance Parakeet pass.
                try
                {
                    string pCancelled = fullParakeetTask.GetAwaiter().GetResult() ?? "";
                    if (pCancelled.Length > 0)
                    {
                        parakeetCorroborated = true;
                        if (metrics != null) { metrics.WhisperMs = ElapsedMs(sw0, Stopwatch.GetTimestamp()); metrics.Backend = "parakeet-cancelled"; }
                        return Gate(pCancelled, parakeetCorroborated);
                    }
                }
                catch { }
                return "";
            }
            if (wRes != null)
            {
                double ms = ElapsedMs(sw0, Stopwatch.GetTimestamp());
                if (metrics != null) { metrics.WhisperMs = ms; metrics.Backend = "whisper-local"; }
                whisperConfident = wRes.AvgLogProb >= -0.55 && wRes.NoSpeechProb < 0.50 &&
                    (wRes.MinWordProb < 0 || wRes.MinWordProb >= 0.45);
                lock (stateGate)
                {
                    decodeIterations++;
                    lastDecodeMs = ms;
                    if (ms > maxDecodeMs) maxDecodeMs = ms;
                }
                string pText = "";
                try { pText = fullParakeetTask.GetAwaiter().GetResult() ?? ""; } catch { pText = lastParakeet ?? ""; }
                string rawW = wRes.Text ?? "";
                bool ultraQuiet = rawAvgGate < 0.0018F;
                var (picked, pickReason) = WhisperServer.SelectWhisperOrParakeet(wRes, pText);
                string fused;
                if (pickReason != "whisper")
                {
                    string cleanPicked = string.IsNullOrWhiteSpace(picked) ? "" : RepairCommandPhonetics(picked);
                    if (cleanPicked.Length > 0 && IsOutroGhost(cleanPicked)) cleanPicked = "";
                    // Do not blindly let Parakeet win when Whisper confidence is awful AND the floor
                    // was stale high (VAD onset clipping, e.g. 21:13:23 floor=0.0132 alp=-1.51).
                    bool whisperAwful = wRes.AvgLogProb < -0.90F || (wRes.MinWordProb >= 0F && wRes.MinWordProb < 0.10F);
                    bool staleHighFloor = rawFloor > MaxNoiseFloorRms + 0.0025F;
                    if (whisperAwful && staleHighFloor && cleanPicked.Length > 0)
                    {
                        int pickedWords = cleanPicked.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                        if (pickedWords > 3 && !IsInstantExactCommand(cleanPicked, Actions.MatchesKnownAppName) &&
                            !TranscriptsAgree(lastParakeet, cleanPicked))
                        {
                            Program.Log($"Whisper low-alp + stale floor guard dropped uncorroborated Parakeet: '{cleanPicked}' alp={wRes.AvgLogProb:0.00} wp={wRes.MinWordProb:0.00} floor={rawFloor:0.0000}");
                            cleanPicked = "";
                        }
                    }
                    fused = cleanPicked;
                    parakeetCorroborated = !string.IsNullOrWhiteSpace(picked) && picked == pText;
                }
                else
                {
                    parakeetCorroborated = !string.IsNullOrWhiteSpace(pText) && TranscriptsAgree(rawW, pText);
                    bool quietUncorroborated = rawAvgGate < 0.0080F && string.IsNullOrWhiteSpace(pText);
                    bool quietDisagree = rawAvgGate < 0.0055F && !string.IsNullOrWhiteSpace(pText) && !TranscriptsAgree(rawW, pText);
                    // Any quiet room noise where Parakeet hears nothing (or completely disagrees) is a Whisper hallucination.
                    fused = ((ultraQuiet || quietUncorroborated) && string.IsNullOrWhiteSpace(pText)) || quietDisagree
                        ? "" : FuseTranscripts(rawW, pText, Actions.MatchesKnownAppName, (float)wRes.AvgLogProb, (float)wRes.MinWordProb, (float)wRes.NoSpeechProb);
                    if (!string.IsNullOrWhiteSpace(fused) && !string.IsNullOrWhiteSpace(pText))
                    {
                        string preferred = PreferKnownNavTarget(fused, pText);
                        if (!ReferenceEquals(preferred, fused))
                        {
                            Program.Log($"nav-homophone tiebreak: '{fused}' -> '{preferred}' (parakeet matched known/letter target)");
                            fused = preferred;
                            parakeetCorroborated = true;
                        }
                    }
                }
                // Opt-in local Qwen3-ASR third-engine tiebreaker (FEATHER_QWEN3_ASR=1). Final path only,
                // far-field-capable speech gate, and only when Whisper is weak/empty or differs from
                // Parakeet. Default off: zero overhead when disabled.
                bool qwenGate = rawAvgGate >= 0.008F || rawPeakGate >= 0.035F;
                bool whisperWeak = wRes.AvgLogProb < -0.55 || wRes.MinWordProb < 0.25;
                if (string.IsNullOrWhiteSpace(rawW))
                    whisperWeak = !IsInstantExactCommand(pText, Actions.MatchesKnownAppName);
                bool transcriptsDiffer = string.IsNullOrWhiteSpace(rawW) || string.IsNullOrWhiteSpace(pText) ||
                    !string.Equals(StripPunctLower(rawW), StripPunctLower(pText), StringComparison.Ordinal);
                bool substantiveDisagree = !string.IsNullOrWhiteSpace(rawW) && !string.IsNullOrWhiteSpace(pText) &&
                    !TranscriptsAgree(rawW, pText) &&
                    !IsBackchannelOrFiller(rawW) && !IsBackchannelOrFiller(pText) &&
                    SharedContentTokenCount(rawW, pText) < Math.Max(1, Math.Min(ContentTokenCount(rawW), ContentTokenCount(pText)));
                if (qwenGate && transcriptsDiffer && (whisperWeak || substantiveDisagree) &&
                    TryQwen3Decode(prepared, out string qNorm, out long qMs, out string qHotwords))
                {
                    string wNorm = string.IsNullOrWhiteSpace(rawW) ? "" : RepairCommandPhonetics(rawW.Trim());
                    string pNorm = string.IsNullOrWhiteSpace(pText) ? "" : RepairCommandPhonetics(pText.Trim());
                    int wScore = TiebreakAgreementScore(wNorm, pNorm, qNorm);
                    int pScore = TiebreakAgreementScore(pNorm, wNorm, qNorm);
                    int qScore = TiebreakAgreementScore(qNorm, wNorm, pNorm);
                    bool useQwen3 = qScore > wScore && qScore > pScore;
                    bool useParakeet = !useQwen3 && pScore > wScore && pScore > qScore &&
                                       pNorm.Length > 0 && !TranscriptsAgree(fused, pNorm);
                    if (useQwen3)
                    {
                        fused = qNorm;
                        parakeetCorroborated = TranscriptsAgree(qNorm, pNorm) || TranscriptsAgree(qNorm, wNorm);
                    }
                    else if (useParakeet)
                    {
                        fused = pNorm;
                        parakeetCorroborated = true;
                    }
                    string pick = useQwen3 ? "picked=qwen3" : useParakeet ? "picked=parakeet" : "kept=current";
                    Program.Log($"qwen3-tiebreak ({qMs} ms, hotwords={qHotwords.Length}, w={wScore} p={pScore} q={qScore}, {pick}): whisper='{rawW}' | parakeet='{pText}' | qwen3='{qNorm}' -> '{fused}'");
                }
                Program.Log($"Whisper Local ({ms:0} ms, {pickReason}, alp={wRes.AvgLogProb:0.00}, nsp={wRes.NoSpeechProb:0.00}, wp={wRes.MinWordProb:0.00}, d={wRes.DurationSec:0.0}s): '{rawW}' | parakeet='{pText}' rms={rawAvgGate:0.0000} floor={floor:0.0000} -> '{fused}'");
                return Gate(fused, parakeetCorroborated);
            }
            // Whisper failed/timed out: reuse the already-computed full-utterance Parakeet transcript without decoding twice.
            try
            {
                string pFallback = fullParakeetTask.GetAwaiter().GetResult() ?? "";
                bool qwenRescued = false;
                if (string.IsNullOrWhiteSpace(pFallback) &&
                    (rawAvgGate >= 0.008F || rawPeakGate >= 0.035F) &&
                    TryQwen3Decode(prepared, out string qRescue, out long qRescueMs, out _))
                {
                    pFallback = qRescue;
                    qwenRescued = true;
                    Program.Log($"qwen3-rescue after whisper miss ({qRescueMs} ms): '{pFallback}' rms={rawAvgGate:0.0000} floor={floor:0.0000}");
                }
                parakeetCorroborated = !qwenRescued && !string.IsNullOrWhiteSpace(pFallback);
                if (pFallback.Length > 0 || prepared.Length <= SampleRate * 8)
                {
                    if (metrics != null) { metrics.WhisperMs = ElapsedMs(sw0, Stopwatch.GetTimestamp()); metrics.Backend = qwenRescued ? "qwen3-rescue" : "parakeet-fallback"; }
                    if (pFallback.Length > 0 && !qwenRescued)
                        Program.Log($"Whisper fallback -> parakeet: '{pFallback}' rms={rawAvgGate:0.0000} floor={floor:0.0000}");
                    return Gate(pFallback, parakeetCorroborated);
                }
            }
            catch { }
        }
        if (spec != null) DisposeSpeculativeEntry(spec);

        // Final local CPU safety net: Parakeet TDT v2/v3 with tail padding.
        string parakeetOnly = DecodeOfflineParakeet(prepared, nonBlocking: nonBlockingDecode, requiredEpoch: partialEpochGuard);
        bool qwenOnly = false;
        if (allowCloud && !playbackFeed && string.IsNullOrWhiteSpace(parakeetOnly) &&
            (rawAvgGate >= 0.008F || rawPeakGate >= 0.035F) &&
            TryQwen3Decode(prepared, out string qOnly, out long qOnlyMs, out _))
        {
            parakeetOnly = qOnly;
            qwenOnly = true;
            Program.Log($"qwen3-rescue (no whisper): ({qOnlyMs} ms): '{parakeetOnly}' rms={rawAvgGate:0.0000} floor={floor:0.0000}");
        }
        if (metrics != null) { metrics.WhisperMs = 0; metrics.Backend = qwenOnly ? "qwen3-rescue" : "parakeet"; }
        if (allowCloud && !playbackFeed && !qwenOnly && !string.IsNullOrWhiteSpace(parakeetOnly))
            Program.Log($"Parakeet final (no whisper): '{parakeetOnly}' rms={rawAvgGate:0.0000} floor={floor:0.0000}");
        return Gate(parakeetOnly, qwenOnly ? false : parakeetCorroborated);
    }

    /// <summary>Runs the already-loaded CPU Parakeet offline model for low-power standby wake words (no GPU, no cloud).</summary>
    internal static string DecodeStandbyText(float[] samples)
    {
        if (samples == null || samples.Length < SampleRate / 5) return "";
        OfflineRecognizer rec;
        lock (SharedGate) rec = SharedOffline.Values.FirstOrDefault();
        if (rec == null) return "";
        var padded = new float[samples.Length + TailPadSamples];
        Array.Copy(samples, padded, samples.Length);
        string raw;
        lock (DecodeGate)
        {
            using var s = rec.CreateStream();
            s.AcceptWaveform(SampleRate, padded);
            rec.Decode(s);
            raw = s.Result.Text ?? "";
        }
        return CleanTranscript(raw);
    }

    string DecodeOfflineParakeet(float[] prepared, bool recordMetrics = true, bool nonBlocking = false, long? requiredEpoch = null)
    {
        if (disposed || offlineRecognizer == null) return "";
        if (requiredEpoch.HasValue && ReadPartialEpoch() != requiredEpoch.Value) return "";
        var padded = new float[prepared.Length + TailPadSamples];
        Array.Copy(prepared, padded, prepared.Length);

        long decodeStart = Stopwatch.GetTimestamp();
        string raw;
        bool lockTaken = false;
        try
        {
            if (nonBlocking)
            {
                // Background partial decodes must never queue behind a final/speculative decode.
                lockTaken = Monitor.TryEnter(DecodeGate, 0);
                if (!lockTaken) { partialDecodeGateSkipped = true; return ""; }
            }
            else
            {
                Monitor.Enter(DecodeGate);
                lockTaken = true;
            }
            if (requiredEpoch.HasValue && ReadPartialEpoch() != requiredEpoch.Value) return "";
            using var s = offlineRecognizer.CreateStream();
            s.AcceptWaveform(SampleRate, padded);
            offlineRecognizer.Decode(s);
            raw = s.Result.Text ?? "";
        }
        finally
        {
            if (lockTaken) Monitor.Exit(DecodeGate);
        }
        if (recordMetrics)
        {
            double decodeMs = ElapsedMs(decodeStart, Stopwatch.GetTimestamp());
            lock (stateGate)
            {
                decodeIterations++;
                lastDecodeMs = decodeMs;
                if (decodeMs > maxDecodeMs) maxDecodeMs = decodeMs;
            }
        }
        return CleanTranscript(raw);
    }

    string SafeDecodeOfflineParakeet(float[] prepared)
    {
        try { return DecodeOfflineParakeet(prepared, recordMetrics: false); }
        catch (Exception ex)
        {
            Program.Log("parakeet decode failed: " + ex.GetBaseException().Message);
            return "";
        }
    }

    static long lastVoxLockFallbackLogTick;

    static void LogVoxLockFallback()
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref lastVoxLockFallbackLogTick);
        if (now - prev < 10_000) return;
        if (Interlocked.CompareExchange(ref lastVoxLockFallbackLogTick, now, prev) == prev)
            Program.Log("VoxLock output unusable (short/silent/non-finite); falling back to raw audio");
    }

    static bool IsUsableVoxLockAudio(float[] extracted, float[] raw)
    {
        if (extracted == null || extracted.Length < MinSpeechSamples) return false;
        if (raw != null && (extracted.Length * 2 < raw.Length || extracted.Length > raw.Length + SampleRate)) return false;
        float peak = 0F;
        for (int i = 0; i < extracted.Length; i++)
        {
            float v = extracted[i];
            if (!float.IsFinite(v)) return false;
            float a = MathF.Abs(v);
            if (a > peak) peak = a;
        }
        if (peak <= 1e-4F)
        {
            // Dead-silent extraction on a clip that clearly had audio means VoxLock produced nothing
            // usable (broken/short reference); fail open to raw audio instead of dropping the command.
            float rawPeak = 0F;
            if (raw != null)
            {
                for (int i = 0; i < raw.Length; i++)
                {
                    float a = MathF.Abs(raw[i]);
                    if (a > rawPeak) rawPeak = a;
                }
            }
            return rawPeak <= 0.002F;
        }
        return true;
    }

    float[] PrepareAudio(float[] input, CancellationToken ct = default, bool skipIfBusy = false)
    {
        float[] working = input;
        // Opt-in VoxLock target-speaker extraction (FEATHER_VOXLOCK=1 + enrolled voiceprint): speculative/final
        // passes only, never partials, and never loopback playback audio. When it actually returns extracted
        // audio we skip GTCRN/DPDFNet on the same clip so the two denoisers never stack on one pass.
        bool voxLockApplied = false;
        if (!skipIfBusy && !playbackFeed && !ct.IsCancellationRequested && input != null &&
            input.Length >= MinSpeechSamples && SpeakerGate.VoxLockEnabled && SpeakerGate.IsEnrolled)
        {
            try
            {
                float[] extracted = SpeakerGate.ExtractTargetSpeaker(input, SampleRate);
                if (!ReferenceEquals(extracted, input))
                {
                    if (IsUsableVoxLockAudio(extracted, input))
                    {
                        working = extracted;
                        voxLockApplied = true;
                    }
                    else LogVoxLockFallback();
                }
            }
            catch (Exception ex)
            {
                Program.Log("VoxLock extract failed; using raw audio: " + ex.GetBaseException().Message);
            }
        }
        // Skip neural denoising on partials (skipIfBusy=true) to keep onset->partial instant while speculative/final passes get full DPDFNet8 clarity.
        if (denoiser != null && !skipIfBusy && !voxLockApplied && !ct.IsCancellationRequested)
        {
            bool lockTaken = false;
            try
            {
                while (!(lockTaken = Monitor.TryEnter(DenoiseGate, 25)))
                {
                    if (ct.IsCancellationRequested) break;
                }
                if (lockTaken && !ct.IsCancellationRequested)
                {
                    var dsw = System.Diagnostics.Stopwatch.StartNew();
                    var clean = denoiser.Run(working, SampleRate);
                    long dms = dsw.ElapsedMilliseconds;
                    if (dms >= 80) Program.Log($"Denoiser run {dms} ms ({working.Length * 1000 / SampleRate} ms audio)");
                    try
                    {
                        if (clean?.Samples != null && clean.Samples.Length >= MinSpeechSamples)
                            working = clean.Samples;
                    }
                    finally { clean?.Dispose(); }
                }
            }
            catch { }
            finally
            {
                if (lockTaken) Monitor.Exit(DenoiseGate);
            }
        }
        return UseRawAudio ? SanitizeRawAudio(working) : ApplyRobustAgcSoftClip(working);
    }

    // Benson v0.8.0 raw-audio feeding: zero gain boost, zero tanh soft-clipping, zero allocation when finite.
    internal static float[] SanitizeRawAudio(float[] working)
    {
        if (working == null || working.Length == 0) return null;
        float peak = 0F;
        bool hasNonFinite = false;
        for (int i = 0; i < working.Length; i++)
        {
            float v = working[i];
            if (!float.IsFinite(v)) { hasNonFinite = true; continue; }
            float a = MathF.Abs(v);
            if (a > peak) peak = a;
        }
        if (peak < 1e-5F) return null;
        if (!hasNonFinite) return working;
        var clean = new float[working.Length];
        for (int i = 0; i < working.Length; i++)
            clean[i] = float.IsFinite(working[i]) ? working[i] : 0F;
        return clean;
    }

    internal static float[] TrimDeadAir(float[] samples, float floorRms = 0.001F)
    {
        if (samples == null || samples.Length <= SampleRate / 2) return samples;
        const int win = 320; // 20 ms
        const int pad = 5120; // 320 ms each side so quiet consonant onsets/tails ("chess", "tab", "Antigravity") are never clipped.
        // Floor-relative threshold kept low: a capped 0.018 threshold cut quiet far-field tails (rms 0.012-0.018).
        float thr = Math.Clamp(Math.Max(0.006F, floorRms * 2.2F), 0.006F, 0.014F);
        int first = -1, last = -1;
        for (int i = 0; i + win <= samples.Length; i += win)
        {
            double sum = 0;
            for (int j = 0; j < win; j++) sum += (double)samples[i + j] * samples[i + j];
            if (Math.Sqrt(sum / win) >= thr)
            {
                if (first < 0) first = i;
                last = i + win;
            }
        }
        if (first < 0 || last <= first) return samples;
        int start = Math.Max(0, first - pad);
        int end = Math.Min(samples.Length, last + pad);
        if (end - start < SampleRate * 4 / 10 || (start == 0 && end == samples.Length)) return samples;
        var outArr = new float[end - start];
        Array.Copy(samples, start, outArr, 0, outArr.Length);
        return outArr;
    }

    // Benson MIT 99.5th-percentile AGC + tanh soft-clipping: prevents a single key click/plosive from crushing quiet speech gain.
    internal static float[] ApplyRobustAgcSoftClip(float[] working)
    {
        if (working == null || working.Length == 0) return null;
        const int bins = 1024;
        Span<int> hist = stackalloc int[bins];
        float peak = 0F;
        double sumSq = 0;
        for (int i = 0; i < working.Length; i++)
        {
            float v = working[i];
            if (!float.IsFinite(v)) continue;
            float a = MathF.Abs(v);
            if (a > peak) peak = a;
            sumSq += (double)v * v;
            int bin = Math.Min(bins - 1, (int)(Math.Clamp(a, 0F, 1F) * bins));
            if (bin < 0) bin = 0;
            hist[bin]++;
        }
        if (peak < 1e-5F) return null;
        int targetRank = Math.Max(1, (int)Math.Ceiling(working.Length * 0.995));
        int cum = 0;
        float p995 = peak;
        for (int b = 0; b < bins; b++)
        {
            cum += hist[b];
            if (cum >= targetRank) { p995 = Math.Max(0.0015F, (b + 1) / (float)bins); break; }
        }
        // Clamp transient outliers to p995 when computing effective RMS (matching Benson MIT SttAudioHelpers).
        double robustSqSum = 0;
        for (int b = 0; b < bins; b++)
        {
            int c = hist[b];
            if (c <= 0) continue;
            float mag = MathF.Min(p995, (b + 0.5F) / bins);
            robustSqSum += (double)(mag * mag) * c;
        }
        float rms = (float)Math.Sqrt(robustSqSum / working.Length);
        float maxGain = rms >= 0.0010F ? 16.0F : 8.0F;
        float desiredGain = 0.12F / MathF.Max(rms, 1e-5F);
        float ceilingGain = 0.88F / p995;
        float gain = Math.Clamp(MathF.Min(desiredGain, ceilingGain), 1.0F, maxGain);
        const float knee = 0.85F, headroom = 1.0F - knee;
        var normalized = new float[working.Length];
        for (int i = 0; i < working.Length; i++)
        {
            float raw = working[i];
            if (!float.IsFinite(raw)) { normalized[i] = 0F; continue; }
            float x = raw * gain;
            float a = MathF.Abs(x);
            normalized[i] = a <= knee ? x : MathF.CopySign(knee + headroom * MathF.Tanh((a - knee) / headroom), x);
        }
        return normalized;
    }

    internal static byte[] EncodeWav16k(float[] samples)
    {
        int dataBytes = samples.Length * 2;
        var wav = new byte[44 + dataBytes];
        EncodeWav16k(samples, wav);
        return wav;
    }

    internal static unsafe void EncodeWav16k(float[] samples, byte[] wav)
    {
        int dataBytes = samples.Length * 2;
        if (wav == null || wav.Length < 44 + dataBytes)
            throw new ArgumentException("Destination WAV buffer is too small.", nameof(wav));
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BitConverter.TryWriteBytes(wav.AsSpan(4, 4), 36 + dataBytes);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8, 8));
        BitConverter.TryWriteBytes(wav.AsSpan(16, 4), 16);
        BitConverter.TryWriteBytes(wav.AsSpan(20, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(22, 2), (short)1);
        BitConverter.TryWriteBytes(wav.AsSpan(24, 4), SampleRate);
        BitConverter.TryWriteBytes(wav.AsSpan(28, 4), SampleRate * 2);
        BitConverter.TryWriteBytes(wav.AsSpan(32, 2), (short)2);
        BitConverter.TryWriteBytes(wav.AsSpan(34, 2), (short)16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BitConverter.TryWriteBytes(wav.AsSpan(40, 4), dataBytes);
        if (samples.Length > 0)
        {
            if (BitConverter.IsLittleEndian)
            {
                fixed (byte* wavPtr = wav)
                fixed (float* srcPtr = samples)
                {
                    short* dst = (short*)(wavPtr + 44);
                    for (int i = 0; i < samples.Length; i++)
                    {
                        float v = srcPtr[i];
                        if (!float.IsFinite(v)) v = 0F;
                        dst[i] = (short)Math.Clamp((int)MathF.Round(v * 32767F), short.MinValue, short.MaxValue);
                    }
                }
            }
            else
            {
                for (int i = 0; i < samples.Length; i++)
                {
                    float fv = samples[i];
                    if (!float.IsFinite(fv)) fv = 0F;
                    short v = (short)Math.Clamp((int)MathF.Round(fv * 32767F), short.MinValue, short.MaxValue);
                    wav[44 + i * 2] = (byte)(v & 0xFF);
                    wav[45 + i * 2] = (byte)((v >> 8) & 0xFF);
                }
            }
        }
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
        dest.AddRange(preRoll.AsSpan(start, firstLen));
        int rem = preRollCount - firstLen;
        dest.AddRange(preRoll.AsSpan(0, rem));
        preRollCount = 0;
        preRollPos = 0;
    }

    void CopyPreRollToMirror(List<float> dest)
    {
        if (preRollCount == 0) return;
        int start = (preRollPos - preRollCount + PreRollCapacity) % PreRollCapacity;
        int firstLen = Math.Min(preRollCount, PreRollCapacity - start);
        dest.AddRange(preRoll.AsSpan(start, firstLen));
        int rem = preRollCount - firstLen;
        dest.AddRange(preRoll.AsSpan(0, rem));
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
                    energyTrailingSpeculativeStarted = false;
                    Interlocked.Increment(ref utteranceSerial);
                    InvalidatePartialEpoch();
                    CancelSpeculativeWhisper();
                    if (!playbackFeed)
                    {
                        SwoopletClient.SuspendPrewarm(2500);
                        Model.PrewarmConnectionAsync();
                        WhisperServer.PrewarmForSpeech();
                    }
                    utterance.Clear();
                    CopyPreRollTo(utterance);
                    AppendSamples(utterance, samples);
                    voicedSamples = samples.Length;
                    silenceSamples = 0;
                    samplesSincePartial = 0;
                    speechSamplesAfterPartial = 0;
                    partial = "";
                    partialEmittedForUtterance = false;
                    Volatile.Write(ref partialSerial, -1);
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
                    StageTimingRecorder.Shared.BeginTurn("voice", 0);
                    return;
                }
                PushPreRoll(samples);
                return;
            }
            onsetHits = 0;
            PushPreRoll(samples);
            lock (stateGate) AdaptNoiseFloorOfflineLocked(rms, Peak(samples));
            return;
        }

        AppendSamples(utterance, samples);
        if (!playbackFeed && utterance.Count >= SampleRate * 6 / 25 &&
            utterance.Count < SampleRate * 6 / 25 + samples.Length)
        {
            SpeculativeCache.TriggerWarmSnapshot();
            WhisperServer.PrewarmForSpeech();
        }
        samplesSincePartial += samples.Length;
        if (rms < uttMinRms) uttMinRms = rms;
        if (rms > uttMaxRms) uttMaxRms = rms;
        uttRmsSum += rms;
        uttRmsCount++;
        if (rms >= exit)
        {
            voicedSamples += samples.Length;
            silenceSamples = 0;
            if (energyTrailingSpeculativeStarted)
            {
                CancelSpeculativeWhisper();
                energyTrailingSpeculativeStarted = false;
            }
            if (partialEmittedForUtterance) speechSamplesAfterPartial += samples.Length;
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
            if (!playbackFeed && !energyTrailingSpeculativeStarted &&
                silenceSamples >= SampleRate / 10 && voicedSamples >= MinSpeechSamples)
            {
                float[] specBuf = utterance.ToArray();
                if (StartSpeculativeWhisper(specBuf, partial, 1.0F))
                    energyTrailingSpeculativeStarted = true;
            }
            if (voicedSamples >= MinPartialSpeechSamples &&
                samplesSincePartial >= PartialIntervalSamples &&
                utterance.Count <= SampleRate * 9 / 2 &&
                Volatile.Read(ref partialDecodeBusy) == 0)
            {
                float[] partialBuf = utterance.ToArray();
                long pGen = Interlocked.Read(ref generation);
                long pSerial = Volatile.Read(ref utteranceSerial);
                long pEpoch = ReadPartialEpoch();
                if (SchedulePartialDecode(partialBuf, pGen, pSerial, pEpoch, noiseFloorRms))
                    samplesSincePartial = 0;
            }
            return;
        }

        if (steadyNoiseLoop || (hitMax && crest < 2.6F && uttAvgRms < 0.020F))
        {
            lock (stateGate) RaiseNoiseFloorBoundedLocked(uttAvgRms * 1.05F);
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
            InvalidatePartialEpoch();
            CancelSpeculativeWhisper();
            energyTrailingSpeculativeStarted = false;
            ResetOfflineUtteranceState();
            return;
        }

        int trim = hitEndpoint ? Math.Max(0, silenceSamples - SampleRate / 10) : 0;
        int len = Math.Max(0, utterance.Count - trim);
        float[] slice = new float[len];
        if (len > 0) utterance.CopyTo(0, slice, 0, len);
        if (partials != null) ConsumePendingPartial(partials, activeItemGeneration);
        string draft = partial;
        bool partialAlready = partialEmittedForUtterance;
        int speechAfter = speechSamplesAfterPartial;
        float uttMinSnap = uttMinRms, uttAvgSnap = uttAvgRms, uttMaxSnap = uttMaxRms, floorSnap = noiseFloorRms;
        bool hadSpeech = voicedSamples >= MinSpeechSamples;
        bool genuineSpeech = voicedSamples >= SampleRate / 5;
        bool hitMaxSnap = hitMax;
        long gen = Interlocked.Read(ref generation);
        long itemGen = activeItemGeneration;
        long serial = Volatile.Read(ref utteranceSerial);
        long firstTs, lastTs;
        bool firstRep;
        double firstMsSnap;
        lock (stateGate)
        {
            firstTs = firstSpeechTimestamp;
            lastTs = lastSpeechTimestamp;
            firstRep = firstPartialReported;
            firstMsSnap = currentFirstPartialMs;
            endpointCount++;
            firstSpeechTimestamp = -1;
            lastSpeechTimestamp = -1;
            firstPartialReported = false;
            currentFirstPartialMs = -1;
            speechEnergyActive = false;
        }
        var barrier = processEmitBarrier;
        InvalidatePartialEpoch();
        ResetOfflineUtteranceState();
        if (!hadSpeech)
        {
            lock (stateGate) emptyEndpointCount++;
            return;
        }
        if (!playbackFeed) SpeculativeCache.TriggerWarmSnapshot(force: true);
        var metrics = new DecodeMetrics();
        var ticket = RegisterFinal(Interlocked.Increment(ref finalSequenceCounter));
        StageTimingRecorder.Shared.Mark(TimingStage.Commit);
        _ = Task.Run(async () =>
        {
            bool delivered = false;
            try
            {
                string finalText = "";
                string backend = WhisperServer.IsAvailable ? "whisper-local" : "parakeet";
                bool decodedCorroborated = false;
                try
                {
                    if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                    finalText = DecodeFinalOrPartial(slice, true, out decodedCorroborated, draft, gen, itemGen, speechAfter, floorSnap, serial, metrics: metrics, genuineSpeech: genuineSpeech);
                    if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                }
                catch (Exception ex)
                {
                    Program.Log("final decode failed: " + ex.GetBaseException().Message);
                    if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                    finalText = "";
                }
                bool parakeetCorroborated = decodedCorroborated && uttMaxSnap >= 0.010F;
                if (finalText.Length > 0 && !parakeetCorroborated && uttAvgSnap < 0.0030F && uttMaxSnap < 0.015F)
                {
                    Program.Log($"asr dropped faint rms=({uttMinSnap:0.0000}/{uttAvgSnap:0.0000}/{uttMaxSnap:0.0000}) floor={floorSnap:0.0000} text='{finalText}'");
                    finalText = "";
                }
                bool shortAnswerOk = VoiceSmartHelpers.IsAnswerWindowOpen() && VoiceSmartHelpers.IsShortAnswer(finalText);
                if (finalText.Length > 0 && !parakeetCorroborated && !shortAnswerOk && IsLikelyHallucination(finalText, uttAvgSnap, uttMaxSnap, floorSnap))
                {
                    Program.Log($"asr dropped hallucination rms=({uttMinSnap:0.0000}/{uttAvgSnap:0.0000}/{uttMaxSnap:0.0000}) floor={floorSnap:0.0000} text='{finalText}'");
                    finalText = "";
                }
                if (finalText.Length > 0)
                    Program.Log($"asr utt {len / (float)SampleRate:0.00}s rms=({uttMinSnap:0.0000}/{uttAvgSnap:0.0000}/{uttMaxSnap:0.0000}) floor={floorSnap:0.0000} text='{finalText}'");
                if (hitMaxSnap && (finalText.Length == 0 || finalText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2))
                {
                    lock (stateGate) RaiseNoiseFloorBoundedLocked(uttMinSnap * 1.15F);
                }
                if (barrier != null)
                {
                    try { await barrier.Task.ConfigureAwait(false); } catch { }
                }
                if (gen != Interlocked.Read(ref generation) || lifetime.IsCancellationRequested) return;
                delivered = await EmitAsyncFinalAsync(finalText, backend, partialAlready, firstTs, lastTs, firstRep, firstMsSnap, serial, ticket, metrics, uttAvgSnap, floorSnap).ConfigureAwait(false);
            }
            finally
            {
                CompleteFinalTurn(ticket, delivered);
            }
        });
    }

    void AdaptNoiseFloorOfflineLocked(float rms, float peak = 0F) => AdaptNoiseFloorCoreLocked(rms, peak);

    void AdaptNoiseFloorLocked(float rms, float peak = 0F) => AdaptNoiseFloorCoreLocked(rms, peak);

    void AdaptNoiseFloorCoreLocked(float rms, float peak)
    {
        if (!float.IsFinite(rms) || rms <= 0.00015F) return;
        float crest = peak > 0F ? peak / Math.Max(rms, 1e-5F) : 0F;
        // Only stationary low-crest room tone enters the quiet-percentile history. Loud speech,
        // music and playback transients therefore cannot pin the floor high.
        bool stationary = peak <= 0F || crest <= StationaryRoomToneCrest;
        if (stationary)
        {
            noiseFloorHistory[noiseFloorHistoryPos] = rms;
            noiseFloorHistoryPos = (noiseFloorHistoryPos + 1) % NoiseFloorHistoryFrames;
            if (noiseFloorHistoryCount < NoiseFloorHistoryFrames) noiseFloorHistoryCount++;
        }
        float quiet = rms;
        if (noiseFloorHistoryCount > 0)
        {
            Span<float> sorted = stackalloc float[noiseFloorHistoryCount];
            for (int i = 0; i < noiseFloorHistoryCount; i++) sorted[i] = noiseFloorHistory[i];
            sorted.Sort();
            int idx = Math.Clamp((int)(noiseFloorHistoryCount * 0.20F), 0, noiseFloorHistoryCount - 1);
            quiet = sorted[idx];
        }
        if (noiseInitCount < 15)
        {
            noiseInitCount++;
            if (stationary && rms <= MaxNoiseFloorRms * 1.5F)
            {
                float alpha = noiseInitCount == 1 ? 0.5F : 0.15F;
                noiseFloorRms = Math.Clamp(noiseFloorRms * (1F - alpha) + Math.Min(rms, MaxNoiseFloorRms) * alpha, MinNoiseFloorRms, MaxNoiseFloorRms);
            }
            return;
        }
        if (stationary && quiet > noiseFloorRms && rms <= MaxNoiseFloorRms * 1.5F)
        {
            // Rise very conservatively toward the quiet percentile, capped at 0.0060.
            float target = Math.Clamp(quiet, MinNoiseFloorRms, MaxNoiseFloorRms);
            noiseFloorRms += (target - noiseFloorRms) * 0.002F;
        }
        else if (quiet < noiseFloorRms || rms < noiseFloorRms)
        {
            // Ambient dropped below the tracked floor: decay faster so a playback burst cannot
            // keep quiet speech gated out for minutes.
            float target = Math.Clamp(Math.Min(quiet, rms), MinNoiseFloorRms, MaxNoiseFloorRms);
            float decay = rms < noiseFloorRms ? 0.025F : 0.008F;
            noiseFloorRms += (target - noiseFloorRms) * decay;
        }
        noiseFloorRms = Math.Clamp(noiseFloorRms, MinNoiseFloorRms, MaxNoiseFloorRms);
    }

    void RaiseNoiseFloorBoundedLocked(float targetRms, float blend = 0.25F)
    {
        if (!float.IsFinite(targetRms) || targetRms <= 0F) return;
        float target = Math.Clamp(targetRms, MinNoiseFloorRms, MaxNoiseFloorRms);
        if (target <= noiseFloorRms) return;
        noiseFloorRms += (target - noiseFloorRms) * Math.Clamp(blend, 0.01F, 1F);
        noiseFloorRms = Math.Clamp(noiseFloorRms, MinNoiseFloorRms, MaxNoiseFloorRms);
    }

    static string CleanTranscript(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string t = raw.Trim();
        bool hasAlnum = false;
        for (int i = 0; i < t.Length; i++)
            if (char.IsLetterOrDigit(t[i])) { hasAlnum = true; break; }
        if (!hasAlnum) return "";
        if (BracketedOnlyRx.IsMatch(t))
            return "";
        if (FillerOnlyRx.IsMatch(t))
            return "";
        t = SplitKnownGluedCommandVerb(t);
        return CollapseRepeatedAdjacentPhrase(t);
    }

    static readonly Regex GluedCommandVerbRx = new(@"\b(Open|Close|Play|Focus|Launch)([A-Z][a-zA-Z0-9]{1,24})\b", RegexOptions.Compiled);

    internal static string SplitKnownGluedCommandVerb(string text, Func<string, bool> isKnown = null)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length < 6) return text ?? "";
        isKnown ??= IsKnownNavWord;
        return GluedCommandVerbRx.Replace(text, m =>
        {
            string whole = m.Value;
            string tail = m.Groups[2].Value;
            if (isKnown(whole)) return whole;
            return isKnown(tail) ? m.Groups[1].Value + " " + tail : whole;
        });
    }

    static readonly Regex NavTargetRx = new(
        @"^(?:(?:uh|um|hey|ok|okay|can\s+you|could\s+you|please)[,.\s]+)*(?<v>go\s+to|open|launch|switch\s+to)\s+(?:the\s+|my\s+)?(?<t>[a-zA-Z0-9][a-zA-Z0-9,\s\-]{0,28}?)[.!?,]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static bool IsKnownNavWord(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        return Actions.MatchesKnownAppName(target) ||
               Knowledge.TryResolveCachedUrl(target, out _) ||
               BrowserBookmarks.TryResolve(target, out _);
    }

    static bool IsKnownNavTargetOrCompound(string verb, string target, Func<string, bool> isKnown)
    {
        string clean = Regex.Replace(target ?? "", @"[,\s]+", " ").Trim();
        if (clean.Length == 0) return false;
        if (clean.Length == 1 && char.IsAsciiLetter(clean[0])) return true;
        if (isKnown(clean)) return true;
        string compact = Regex.Replace(clean, @"[\s\-]+", "").ToLowerInvariant();
        if (compact.Length >= 3 && compact != clean.ToLowerInvariant() && isKnown(compact)) return true;
        if (verb.Equals("open", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string tail = parts.Length == 1 ? parts[0].ToLowerInvariant()
                : parts.Length == 2 && parts[0].Equals("open", StringComparison.OrdinalIgnoreCase) ? parts[1].ToLowerInvariant()
                : "";
            if (tail.Length >= 2)
            {
                string joined = "open" + tail;
                if (isKnown(joined)) return true;
                // Common web-brand spelling drops the vowel before final 'r' (e.g. "guesser"->"guessr", "tumbler"->"tumblr").
                if (tail.Length >= 5 && tail.EndsWith("er", StringComparison.Ordinal) &&
                    isKnown("open" + tail[..^2] + "r"))
                    return true;
            }
        }
        return false;
    }

    // When Whisper transcribes a homophone for a known app/bookmark, compound "open<word>", or single-letter site
    // ("eggs" vs "X") while Parakeet hits the actual known target, prefer Parakeet's transcript.
    internal static string PreferKnownNavTarget(string fused, string parakeet, Func<string, bool> isKnown = null)
    {
        if (string.IsNullOrWhiteSpace(fused) || string.IsNullOrWhiteSpace(parakeet)) return fused;
        var mf = NavTargetRx.Match(fused.Trim());
        var mp = NavTargetRx.Match(parakeet.Trim());
        if (!mf.Success || !mp.Success) return fused;
        string fv = mf.Groups["v"].Value.Trim();
        string pv = mp.Groups["v"].Value.Trim();
        string wt = Regex.Replace(mf.Groups["t"].Value, @"[,\s]+", " ").Trim();
        string pt = Regex.Replace(mp.Groups["t"].Value, @"[,\s]+", " ").Trim();
        if (wt.Equals(pt, StringComparison.OrdinalIgnoreCase)) return fused;
        if (SoundMatch.Likeness(wt, pt) < 0.72) return fused;
        isKnown ??= IsKnownNavWord;
        if (!IsKnownNavTargetOrCompound(pv, pt, isKnown)) return fused;
        return IsKnownNavTargetOrCompound(fv, wt, isKnown) ? fused : parakeet.Trim();
    }

    internal static string CollapseRepeatedAdjacentPhrase(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text ?? "";
        string trimmed = text.Trim();
        string[] tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int n = tokens.Length;
        if (n < 4) return trimmed;
        string[] norm = new string[n];
        for (int i = 0; i < n; i++) norm[i] = StripPunctLower(tokens[i]);
        for (int period = 2; period * 2 <= n; period++)
        {
            bool repeats = true;
            for (int i = 0; i + period < n; i++)
            {
                if (!string.Equals(norm[i], norm[i + period], StringComparison.Ordinal)) { repeats = false; break; }
            }
            if (!repeats) continue;
            var kept = new List<string>(period);
            for (int i = 0; i < period; i++) kept.Add(tokens[i]);
            char tail = tokens[n - 1][^1];
            string last = kept[period - 1];
            if (last.Length > 0 && char.IsLetterOrDigit(last[^1]) && (tail is '.' or '!' or '?'))
                kept[period - 1] = last + tail;
            return string.Join(" ", kept);
        }
        return trimmed;
    }

    internal static bool HasNonAsciiLetter(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
            if (c > 0x7F && char.IsLetter(c)) return true;
        return false;
    }

    static bool HasHighNonAsciiRatio(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        int asciiLetters = 0, nonAsciiLetters = 0;
        foreach (char c in text)
        {
            if (c <= 0x7F) { if (char.IsLetter(c)) asciiLetters++; }
            else if (char.IsLetter(c)) nonAsciiLetters++;
        }
        int total = asciiLetters + nonAsciiLetters;
        return nonAsciiLetters > 0 && (total == 0 || nonAsciiLetters * 5 > total);
    }

    // Safe, redacted dynamic hotwords for Qwen3-ASR: cached open-app terms plus cached browser tab
    // terms only. Never passes window titles, secrets, or anything longer than Qwen3's 180-char cap.
    static string BuildQwen3Hotwords()
    {
        try
        {
            string apps = Actions.GetDynamicAsrTerms() ?? "";
            string tabs = "";
            try { tabs = UiaBridge.GetOpenBrowserTabTerms() ?? ""; } catch { }
            string combined = string.IsNullOrWhiteSpace(apps) ? tabs
                : string.IsNullOrWhiteSpace(tabs) ? apps : apps + ", " + tabs;
            if (string.IsNullOrWhiteSpace(combined)) return "";
            string redacted;
            try { redacted = PrivacyRedactor.RedactText(combined) ?? ""; }
            catch { return ""; }
            if (redacted.Length == 0 || PrivacyRedactor.HasSecret(redacted) ||
                redacted.IndexOf("[REDACTED", StringComparison.OrdinalIgnoreCase) >= 0) return "";
            redacted = redacted.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
            int cap = Qwen3AsrEngine.MaxHotwordsChars;
            if (redacted.Length > cap)
            {
                // Keep whole leading phrases that fit the 180-char cap; never send a chopped word.
                var kept = new List<string>();
                int len = 0;
                foreach (string rawPart in redacted.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string part = rawPart.Trim();
                    if (part.Length == 0) continue;
                    int next = len + (kept.Count > 0 ? 2 : 0) + part.Length;
                    if (next > cap) break;
                    kept.Add(part);
                    len = next;
                }
                redacted = kept.Count == 0 ? "" : string.Join(", ", kept);
            }
            return redacted;
        }
        catch { return ""; }
    }

    static bool TryQwen3Decode(float[] prepared, out string qNorm, out long qMs, out string qHotwords)
    {
        qNorm = "";
        qMs = 0;
        qHotwords = "";
        if (prepared == null || prepared.Length == 0) return false;
        if (!Qwen3AsrEngine.Enabled || !Qwen3AsrEngine.IsModelPresent) return false;
        qHotwords = BuildQwen3Hotwords();
        var (qRaw, ms) = Qwen3AsrEngine.Transcribe(prepared, SampleRate, qHotwords);
        qMs = ms;
        string qText = (qRaw ?? "").Trim();
        if (qText.Length == 0) return false;
        if (HasNonAsciiLetter(qText) || HasHighNonAsciiRatio(qText))
        {
            Program.Log($"qwen3-tiebreak rejected non-ascii ({qMs} ms): '{qText}'");
            return false;
        }
        qText = CleanTranscript(qText);
        if (qText.Length > 0 && IsOutroGhost(qText)) qText = "";
        if (qText.Length == 0) return false;
        qNorm = RepairCommandPhonetics(qText);
        return qNorm.Length > 0;
    }

    static readonly HashSet<string> TiebreakStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "you", "your", "are", "was", "were", "but", "not",
        "have", "has", "had", "can", "could", "will", "would", "should", "from", "into", "onto", "about",
        "then", "than", "them", "they", "she", "her", "his", "its", "our", "out", "off", "over", "under",
        "please", "just", "now", "like", "okay", "ok", "yeah", "yes", "no"
    };

    static int ContentTokenCount(string a)
    {
        string sa = StripPunctLower(a);
        if (sa.Length == 0) return 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string tok in sa.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (tok.Length >= 2 && !TiebreakStopWords.Contains(tok)) seen.Add(tok);
        return seen.Count;
    }

    static int SharedContentTokenCount(string a, string b)
    {
        string sa = StripPunctLower(a), sb = StripPunctLower(b);
        if (sa.Length == 0 || sb.Length == 0) return 0;
        var bTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (string tok in sb.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (tok.Length >= 2 && !TiebreakStopWords.Contains(tok)) bTokens.Add(tok);
        if (bTokens.Count == 0) return 0;
        int shared = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string tok in sa.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (tok.Length >= 2 && !TiebreakStopWords.Contains(tok) && seen.Add(tok) && bTokens.Contains(tok)) shared++;
        return shared;
    }

    static int TiebreakAgreementScore(string candidate, string otherA, string otherB)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return 0;
        int score = SharedContentTokenCount(candidate, otherA) + SharedContentTokenCount(candidate, otherB);
        if (TranscriptsAgree(candidate, otherA)) score += 2;
        if (TranscriptsAgree(candidate, otherB)) score += 2;
        return score;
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
        return IncompleteClauseRx.IsMatch(text.Trim());
    }

    static string DedupeRepeatedSentences(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var parts = SentenceSplitRx.Split(text.Trim());
        // Collapse strictly 2x identical multi-word sentences ("Okay, now scroll down. Okay, now scroll down.")
        // so 3x+ hallucination loops and short 2-word cliches ("Thank you. Thank you.") remain blocked.
        if (parts.Length != 2) return text.Trim();
        string a = parts[0].Trim(), b = parts[1].Trim();
        string na = StripPunctLower(a), nb = StripPunctLower(b);
        if (na.Length > 0 && na == nb && na.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3)
            return a;
        return text.Trim();
    }

    static readonly HashSet<string> RepeatableSingleWordCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "more", "left", "right", "up", "down", "scroll", "wait", "stop", "back",
        "zoom", "louder", "quieter", "skip", "next", "undo", "no", "yes", "go"
    };

    static bool IsIntentionalRepeatedSingleWordCommand(string text, out string word)
    {
        word = "";
        string bare = StripPunctLower(text);
        if (bare.Length == 0) return false;
        string[] words = bare.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 3) return false;
        string first = words[0];
        if (!RepeatableSingleWordCommands.Contains(first)) return false;
        for (int i = 1; i < words.Length; i++)
            if (!string.Equals(words[i], first, StringComparison.Ordinal)) return false;
        word = first;
        return true;
    }

    internal static string FuseTranscripts(string whisperText, string parakeetText, Func<string, bool> matchesKnownApp = null,
        float avgLogProb = float.NaN, float minWordProb = float.NaN, float noSpeechProb = float.NaN)
    {
        string rawW = (whisperText ?? "").Trim();
        string rawP = (parakeetText ?? "").Trim();
        // Intentional repeated single-word commands ("More, more, more...") are real user input,
        // not Whisper repeat-loop hallucinations. Trust them only with solid Whisper confidence
        // and when Parakeet disagrees or produced garbage.
        bool repeatSolid = avgLogProb >= -0.45F && minWordProb >= 0.18F && noSpeechProb < 0.40F;
        if (repeatSolid && IsIntentionalRepeatedSingleWordCommand(rawW, out _) && !TranscriptsAgree(rawW, rawP))
            return rawW;
        // Reject uncorroborated Whisper repeat-loop hallucinations BEFORE collapsing duplicate phrases.
        if (rawP.Length == 0 && HasRepeatedPhrase(rawW)) return "";
        if (HasRepeatedPhrase(rawW) && !HasRepeatedPhrase(rawP))
        {
            string collapsedP = CollapseRepeatedAdjacentPhrase(rawP);
            // Backchannel-only Parakeet ("Yeah.", "Okay.") is not corroboration for a repeated
            // Whisper sentence: reject the repeat-loop hallucination instead of returning a
            // deduped Whisper command.
            if (collapsedP.Length == 0 || IsBackchannelOrFiller(collapsedP)) return "";
            string dedupRawW = DedupeRepeatedSentences(rawW);
            bool whisperDeduped = dedupRawW.Length < rawW.Length && !HasRepeatedPhrase(dedupRawW);
            if (!whisperDeduped)
            {
                // Exactly two identical 2-word Whisper sentences are not collapsed by
                // DedupeRepeatedSentences (>=3 word guard); recover only an
                // exact two-sentence repeat when the sentence is a real command, never a 3x loop.
                var sentenceParts = SentenceSplitRx.Split(rawW.Trim());
                if (sentenceParts.Length == 2)
                {
                    string first = sentenceParts[0].Trim();
                    string second = sentenceParts[1].Trim();
                    string nf = StripPunctLower(first), ns = StripPunctLower(second);
                    if (nf.Length > 0 && nf == ns &&
                        !HasRepeatedPhrase(first) &&
                        !IsShortCliche(first) &&
                        !IsBackchannelOrFiller(first) &&
                        !IsOutroGhost(first))
                    {
                        dedupRawW = first;
                        whisperDeduped = true;
                    }
                }
            }
            if (collapsedP.Length > 0 && whisperDeduped)
                return dedupRawW;
            string collapsedW2 = CollapseRepeatedAdjacentPhrase(rawW);
            if (collapsedP.Length > 0 && TranscriptsAgree(collapsedW2, collapsedP))
                return RepairCommandPhonetics(collapsedP);
            return collapsedP;
        }
        string w = CollapseRepeatedAdjacentPhrase(rawW);
        string p = CollapseRepeatedAdjacentPhrase(rawP);
        int pWordCount = p.Length == 0 ? 0 : p.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (w.Length == 0 || !HasAnyLetterOrDigit(w)) return (IsOutroGhost(p) || !HasAnyLetterOrDigit(p)) ? "" : p;
        bool cliche = IsShortCliche(w);
        bool outro = IsOutroGhost(w);
        bool nonAscii = HasNonAsciiLetter(w);
        if (nonAscii && p.Length > 0 && !HasNonAsciiLetter(p)) return p;
        if (outro && (p.Length == 0 || !OutroCueRx.IsMatch(p)))
            return (p.Length > 0 && !IsOutroGhost(p) && !IsBackchannelOrFiller(p)) ? RepairCommandPhonetics(p) : "";
        bool shortAnswerActive = (VoiceSmartHelpers.IsAnswerWindowOpen() || AgentLoop.HasRecentTurn(16_000)) && VoiceSmartHelpers.IsShortAnswer(w);
        string wBare = StripPunctLower(w);
        bool standaloneAnswer = IsStandaloneShortAnswer(wBare);
        if ((cliche && !shortAnswerActive && !standaloneAnswer || nonAscii) && (p.Length == 0 || (cliche && !shortAnswerActive && IsBackchannelOrFiller(p)))) return "";
        if (wBare.Length == 1 && !TranscriptsAgree(w, p))
            return (!string.IsNullOrWhiteSpace(p) && !IsBackchannelOrFiller(p) && !IsShortCliche(p) && !IsOutroGhost(p) &&
                    (IsRescuableShortCommand(p, matchesKnownApp) || ScoreCommandClarity(p, matchesKnownApp) >= 3))
                ? RepairCommandPhonetics(p) : "";
        if (wBare == "you" && StripPunctLower(p) != "you")
            return (!string.IsNullOrWhiteSpace(p) && !IsBackchannelOrFiller(p) && !IsShortCliche(p) &&
                    (IsRescuableShortCommand(p, matchesKnownApp) || ScoreCommandClarity(p, matchesKnownApp) >= 3)) ? RepairCommandPhonetics(p) : "";
        if ((wBare is "thank you" or "thanks" or "bye" or "goodbye" || IsRepeatedCliche(w)) && !TranscriptsAgree(w, p))
            return (!string.IsNullOrWhiteSpace(p) && !IsBackchannelOrFiller(p) && !IsShortCliche(p) && !IsOutroGhost(p) &&
                    (ScoreCommandClarity(p, matchesKnownApp) >= 3 || IsRescuableShortCommand(p, matchesKnownApp))) ? RepairCommandPhonetics(p) : "";
        if (standaloneAnswer && !TranscriptsAgree(w, p) && p.Length > 0 &&
            !IsBackchannelOrFiller(p) && !IsShortCliche(p) && !IsOutroGhost(p) &&
            (IsRescuableShortCommand(p, matchesKnownApp) || ScoreCommandClarity(p, matchesKnownApp) >= 3))
            return RepairCommandPhonetics(p);
        if (cliche && !standaloneAnswer && !TranscriptsAgree(w, p) && pWordCount <= 4 && p.Length <= 32)
            return (!string.IsNullOrWhiteSpace(p) && !IsBackchannelOrFiller(p) && !IsShortCliche(p) && !IsOutroGhost(p) &&
                    (IsRescuableShortCommand(p, matchesKnownApp) || ScoreCommandClarity(p, matchesKnownApp) >= 3)) ? RepairCommandPhonetics(p) : "";
        // Collapse exact duplicate consecutive sentences from Whisper (e.g. "Okay, now scroll down. Okay, now scroll down.")
        // BEFORE HasRepeatedPhrase so valid Whisper transcripts aren't discarded for truncated Parakeet drafts.
        string dedupW = DedupeRepeatedSentences(w);
        if (dedupW.Length > 0 && dedupW.Length < w.Length) w = dedupW;
        if (HasRepeatedPhrase(w) && !HasRepeatedPhrase(p)) return IsBackchannelOrFiller(p) ? "" : p;
        if (p.Length == 0 && (w.Contains('\n') || w.Contains('\r'))) return "";
        // Repair single-utterance Whisper phonetic slips even when Parakeet missed the word.
        if (p.Length == 0)
        {
            if (wBare is "im" or "i" or "ive" or "id" or "ill" or "youre" or "thats" or "its" or "and" or "but" or "so" or "the") return "";
            return RepairCommandPhonetics(w);
        }

        // If Parakeet heard a crisp directed request while Whisper drifted into self-monologue or a
        // misheard lead-in ("Can you open YouTube?" -> "Then you open YouTube.") on the same tail, keep Parakeet.
        if (TranscriptsAgree(w, p) && ParakeetRequestRx.IsMatch(p) &&
            (WhisperMonologueRx.IsMatch(w) || WhisperMisheardLeadRx.IsMatch(w)))
            return p;

        // If Parakeet clearly heard an app name installed/open on this PC while Whisper misheard a command verb/object
        // (e.g. a misheard app name in Whisper vs a clean app name in Parakeet), prefer Parakeet
        // (repairing the leading verb when Parakeet dropped it).
        if (matchesKnownApp != null)
        {
            // Only substitute known app names on app-launch/focus verbs — NEVER on "click on" (prevents "Click on the Jades." -> "Click on Clock").
            bool pHasAction = ActionVerbRx.IsMatch(p);
            var wVerb = LaunchVerbStartRx.Match(w);
            if (pHasAction || wVerb.Success)
            {
                foreach (Match tok in WordTok4Rx.Matches(p))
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
                var pWords = WordTokRx.Matches(p).Select(m => m.Value).ToArray();
                for (int i = 0; i + 1 < pWords.Length; i++)
                {
                    string joined = (pWords[i] + pWords[i + 1]).Replace("-", "");
                    if (joined.Length >= 6 && matchesKnownApp(joined) && !w.Replace(" ", "").Replace("-", "").Contains(joined, StringComparison.OrdinalIgnoreCase))
                        return pHasAction ? p : $"{wVerb.Value} {joined}";
                }
            }
            // Rescue a non-command Whisper phrase vs a clean Parakeet app-launch command when Whisper dropped the action verb.
            if (IsInstantExactCommand(p, matchesKnownApp) && !AnyCmdVerbRx.IsMatch(w))
            {
                return RepairCommandPhonetics(p);
            }
            if (!AnyCmdVerbRx.IsMatch(w) && IveBeenStartRx.IsMatch(wBare))
            {
                var mp = OpenAppSimpleRx.Match(p.Trim().TrimEnd('.', '!', '?'));
                if (mp.Success)
                {
                    string fuzzy = Actions.ResolveDynamicAppFuzzy(mp.Groups[2].Value.Trim());
                    if (!string.IsNullOrEmpty(fuzzy))
                        return $"{mp.Groups[1].Value} {fuzzy}";
                }
            }
        }

        // Rescue jammed single-word Whisper slips like "OpenX" when Parakeet cleanly separated "Uh open X.".
        if (!wBare.Contains(' ') && wBare.Length >= 4 && p.Length > w.Length)
        {
            string pClean = ParakeetLeadStripRx.Replace(StripPunctLower(p), "").Trim();
            if (ParakeetCleanCmdRx.IsMatch(pClean) && pClean.Replace(" ", "") == wBare)
                return RepairCommandPhonetics(p);
        }

        // Repair Whisper "Hope and <app>" when Parakeet clearly heard "Open <app>".
        if (OpenStartRx.IsMatch(p) && HopeAndStartRx.IsMatch(w))
        {
            w = HopeAndPrefixRx.Replace(w, "Open ");
        }

        // Repair Whisper "Note/Know/Not <target>" when Parakeet clearly heard a "No, ..." correction.
        if (NoStartRx.IsMatch(p) && NoteStartRx.IsMatch(w))
        {
            w = NotePrefixRx.Replace(w, "No,");
        }

        // Repair Whisper split/dropped-zero digits (e.g. "24-8", "248gamelink", "24A") using Parakeet's spoken pair OR literal 4-digit number ("2048").
        {
            string digits = TryExtractFourDigitSpoken(p);
            if (digits == null)
            {
                var p4 = FourDigitsRx.Match(p);
                if (p4.Success) digits = p4.Groups[1].Value;
            }
            if (digits != null && digits.Length == 4)
            {
                string collapsed = digits[1] == '0' ? $"{digits[0]}{digits[2]}{digits[3]}" : digits;
                string splitA = Regex.Escape($"{collapsed[0..Math.Min(2, collapsed.Length)]}-{collapsed[Math.Min(2, collapsed.Length)..]}");
                string splitB = Regex.Escape($"{digits[0..2]}-{digits[2..4]}");
                string rxSplit = $@"\b(?:{splitA}|{splitB})\b|\b{Regex.Escape(collapsed)}(?=[a-zA-Z\s.,!?]|$)|\b{digits[0]}{digits[2]}[aA]\b";
                if (Regex.IsMatch(w, rxSplit))
                    w = Regex.Replace(w, rxSplit, digits);
            }
        }
        // Keep Whisper's 4-digit numbers instead of letting Parakeet truncate them to 2-3 digits.
        var w4 = FourDigitsRx.Match(w);
        var pShort = TwoOrThreeDigitsRx.Match(p);
        if (w4.Success && pShort.Success && !p.Contains(w4.Value, StringComparison.Ordinal) && TranscriptsAgree(w, p))
            return RepairCommandPhonetics(w);
        // Smart command-clarity comparison + phonetic repair for misheard UI nouns (e.g. "Nintab" / "new tub" / "new top").
        int wScore = ScoreCommandClarity(w, matchesKnownApp);
        int pScore = ScoreCommandClarity(p, matchesKnownApp);
        if (TranscriptsAgree(w, p) && (pScore > wScore || pScore >= wScore + 3))
            return RepairCommandPhonetics(p);
        // Word-level splice: if Parakeet has a clean command bigram ("new tab") or trailing "close ... tab" where Whisper garbled "tab" (e.g. "up"/"two").
        if (TabBigramRx.IsMatch(p) && !TabBigramRx.IsMatch(w) && TabCueRx.IsMatch(w))
        {
            string spliced = RepairCommandPhonetics(w);
            if (TabBigramRx.IsMatch(spliced))
                return spliced;
            return p;
        }
        if (CloseTrailingTabRx.IsMatch(p) && CloseVerbRx.IsMatch(w) && !TabWordRx.IsMatch(w))
            return p;
        return RepairCommandPhonetics(w);
    }

    static bool IsRescuableShortCommand(string text, Func<string, bool> matchesKnownApp)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (IsBackchannelOrFiller(text) || IsShortCliche(text) || IsOutroGhost(text)) return false;
        if (IsInstantExactCommand(text, matchesKnownApp)) return true;
        string bare = StripPunctLower(text);
        if (bare.Length == 0) return false;
        if (bare is "never mind" or "nevermind") return true;
        string[] words = bare.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is < 1 or > 3) return false;
        return words[0] is "stop" or "wait" or "back" or "go" or "undo" or "redo" or "click" or "tap" or
            "press" or "open" or "close" or "play" or "pause" or "unpause" or "resume" or "mute" or "unmute" or "more" or
            "cancel" or "yes" or "no" or "enter" or "escape" or "scroll" or "type" or "switch" or
            "focus" or "launch" or "select" or "copy" or "paste" or "delete" or "refresh" or "reload" or
            "next" or "previous" or "finish" or "done";
    }

    internal static string RepairCommandPhonetics(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text ?? "";
        string s = text.Trim();
        if (LiteralTypeRx.IsMatch(s))
            return s;
        s = RepairOpenTabRx.Replace(s, "$1 a new tab");
        s = RepairAndTabRx.Replace(s, "$1 the tab");
        s = RepairTheTabRx.Replace(s, "$1 the tab");
        s = RepairAdjTabRx.Replace(s, "$1 tab");
        s = RepairNewTabCompoundRx.Replace(s, "new tab");
        s = RepairReopenNewTabRx.Replace(s, "$1 the tab");
        s = RepairUnPauseRx.Replace(s, "unpause");
        if (s.EndsWith("...", StringComparison.Ordinal) || s.EndsWith("\u2026", StringComparison.Ordinal))
            s = s.TrimEnd('.', '\u2026', ' ').TrimEnd();
        return s;
    }

    internal bool HasSpeechEnergy(float[] samples, out float avgRms, out float peakRms, float? noiseFloorOverride = null)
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
        float crest = peakRms / Math.Max(avgRms, 1e-5F);
        if (samples.Length >= SampleRate * 3 / 2 && avgRms < 0.015F && crest < 2.2F)
            return false;
        // Long low-RMS buffers with high peak-to-RMS crest are transient clicks on steady hiss
        // (live noise rms=0.0067, peak~0.038). Quiet speech rescue (rms<0.003, peak 0.04+) and
        // normal speech (rms>0.012) stay outside this band.
        if (samples.Length >= SampleRate * 3 / 2 && avgRms >= 0.0030F && avgRms < 0.012F &&
            peakRms < 0.060F && crest > 5.0F)
        {
            const int frame = 512;
            double frameSum = 0;
            float frameMax = 0F;
            int frameCount = 0;
            for (int off = 0; off + frame <= samples.Length; off += frame)
            {
                double fs = 0;
                for (int i = 0; i < frame; i++)
                {
                    float v = samples[off + i];
                    fs += (double)v * v;
                }
                float fr = (float)Math.Sqrt(fs / frame);
                frameSum += fr;
                if (fr > frameMax) frameMax = fr;
                frameCount++;
            }
            float frameAvg = frameCount > 0 ? (float)(frameSum / frameCount) : 0F;
            // Periodic clicks on steady hiss keep every 32 ms frame near the same RMS; real plosive
            // consonants and quiet speech create clear syllable peaks over quieter frames.
            if (frameMax <= 0F || frameAvg >= 0.80F * frameMax) return false;
        }
        float envMin = 0F;
        if (float.TryParse(Environment.GetEnvironmentVariable("FEATHER_SNR_MIN_RMS"), out float customMin))
            envMin = Math.Clamp(customMin, 0.001F, 0.05F);
        float floor = Math.Clamp(noiseFloorOverride ?? noiseFloorRms, MinNoiseFloorRms, 0.012F);
        float minAvg = envMin > 0F ? envMin : Math.Clamp(Math.Max(0.0020F, floor * 2.8F), 0.0020F, 0.010F);
        float minPeak = Math.Clamp(Math.Max(0.0060F, floor * 4.5F), 0.0060F, 0.025F);
        // Quiet-mic speech rescue: real quiet speech on low-floor mics (floor ~0.0005-0.0008) often has
        // rms=0.0012..0.0019 with strong syllable peaks (peak=0.04..0.13); flat room hiss stays peak <0.010.
        // Thresholds match IsVoicedSileroFrame's rescue gates so a quiet far-field short command that
        // opened the VAD is never dropped later by a stricter energy gate.
        if (envMin <= 0F && peakRms >= Math.Max(0.022F, floor * 10.0F) &&
            avgRms >= Math.Clamp(Math.Max(0.0011F, floor * 1.2F), 0.0011F, 0.008F))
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
            foreach (Match tok in LowerAppTokRx.Matches(low))
                if (matchesKnownApp(tok.Value)) score += 4;
        }
        // Penalize probable ASR garbage tokens containing unlikely glued consonants/capital shifts mid-sentence.
        foreach (Match tok in WordTok6Rx.Matches(text))
        {
            string word = tok.Value;
            if (matchesKnownApp != null && matchesKnownApp(word)) continue;
            // Skip CamelCase proper/brand names (e.g. "FooBarBaz") and require 5+ consecutive consonants so real compound words aren't penalized as ASR noise.
            if (UpperCharRx.IsMatch(word[1..])) continue;
            if (ConsonantClusterRx.IsMatch(word))
                score -= 2;
        }
        if (text.Contains('\n')) score -= 1;
        return score;
    }

    static string TryExtractFourDigitSpoken(string text)
    {
        var m = FourDigitSpokenRx.Match((text ?? "").ToLowerInvariant());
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
        if (t is "scroll up" or "scroll down" or "scroll up a bit" or "scroll down a bit" or "scroll a bit up" or "scroll a bit down" or "scroll back up" or
            "scroll to top" or "scroll to the top" or "scroll to bottom" or "scroll to the bottom" or
            "new tab" or "open new tab" or "open a new tab" or "open the new tab" or "reopen tab" or "reopen the tab" or "next tab" or "previous tab" or "prev tab" or
            "go back" or "go forward" or "refresh" or "reload" or "find" or "zoom in" or "zoom out" or "reset zoom" or
            "full screen" or "fullscreen" or "undo" or "undo that" or "copy" or "paste" or "select all" or
            "enter" or "press enter" or "escape" or "esc" or
            "play it" or "play the game" or "keep playing" or "go lightning" or "lightning mode" or "ultrafast mode" or "ultra fast mode" or
            "turn on lightning mode" or "turn on lightning" or "turn lightning mode on" or "turn lightning on" or
            "turn on ultrafast mode" or "turn on ultra fast mode" or "turn on ultrafast" or "turn on ultra fast" or
            "turn off lightning mode" or "turn off lightning" or "turn lightning mode off" or "turn lightning off" or
            "turn off ultrafast mode" or "turn off ultra fast mode" or "turn off ultrafast" or "turn off ultra fast" or
            "normal speed" or "normal mode" or "go faster" or "go fastest" or "speed up" or "slow down" or
            "volume up" or "volume down" or "turn it up" or "turn it down" or "louder" or "quieter" or
            "mute" or "unmute" or "mute this app" or "unmute this app" or "mute the video" or "unmute the video" or "pause" or "resume" or
            "play" or "more" or "back" or "close" or "never mind" or "nevermind" or
            "pause the video" or "pause the music" or
            "unpause" or "unpause it" or "unpause the video" or "unpause the music" or "unpause the song" or
            "resume it" or "resume the video" or "resume the music" or
            "next track" or "next song" or "previous track" or "previous song" or
            "skip halfway" or "skip halfway in" or "skip halfway through" or "skip exactly halfway" or "skip exactly halfway through" or "skip halfway in the video" or "go halfway" or "take a screenshot" or "screenshot" or
            "show desktop" or "switch window" or "alt tab" or "close tab" or "close the tab" or "close video" or "close the video" or
            "stop" or "stop it" or "stop that" or "stop playing" or "cancel" or "cancel that" or
            "stop working" or "stop listening" or "pause listening" or "go to sleep")
            return true;
        if (SetVolumeRx.IsMatch(t))
            return true;
        if (matchesKnownApp != null)
        {
            var m = InstantAppVerbRx.Match(t);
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
            string next = PoliteLeadRx.Replace(cur, "").Trim();
            if (next == cur) break;
            cur = next;
        }
        return cur;
    }

    static bool IsRepeatedCliche(string text)
    {
        string[] lines = (text ?? "").Split(['\r', '\n', '.', '!', '?'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2) return false;
        foreach (string line in lines)
            if (!IsShortCliche(line) && !IsBackchannelOrFiller(line)) return false;
        return true;
    }

    static string StripPunctLower(string text)
    {
        string s = (text ?? "").Trim().ToLowerInvariant();
        s = ApostropheRx.Replace(s, "");
        s = PunctRx.Replace(s, " ");
        return WhitespaceRx.Replace(s, " ").Trim();
    }

    internal static bool IsOutroGhost(string text)
    {
        string bare = StripPunctLower(text);
        return bare.Contains("subtitles by") || bare.Contains("amara.org") || bare.Contains("thanks for watching") ||
               bare.Contains("thank you for watching") || bare.Contains("please subscribe") ||
               bare.Contains("dont forget to subscribe") || bare.Contains("like and subscribe") ||
               bare.Contains("ill see you next time") || bare.Contains("see you next time") ||
               bare.Contains("see you in the next video") || bare.Contains("see you soon") ||
               bare.Contains("well be right back") || bare.Contains("thanks for listening") ||
               bare.Contains("thank you for listening");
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

    static readonly HashSet<string> StandaloneShortAnswers = new(StringComparer.OrdinalIgnoreCase)
    {
        "yes", "yeah", "yep", "yup", "no", "nope", "nah", "ok", "okay", "sure",
        "stop", "wait", "done", "cancel", "continue"
    };

    static bool IsStandaloneShortAnswer(string text)
    {
        string bare = StripPunctLower(text);
        return bare.Length > 0 && StandaloneShortAnswers.Contains(bare);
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
        // Spiky transient noise (live rms=0.0067, peak~0.038, crest>5) at low tracked floor: keep the
        // real "Hello." 0.0055/0.032 fixture out of the band while rejecting click-hiss ghosts.
        float crest = maxRms / Math.Max(avgRms, 1e-5F);
        bool spikyNoise = avgRms >= 0.0060F && avgRms < 0.012F && maxRms < 0.060F && crest > 5.0F;
        return quiet || faint || spikyNoise;
    }

    void ResetOfflineUtteranceState()
    {
        inUtterance = false;
        energyTrailingSpeculativeStarted = false;
        onsetHits = 0;
        voicedSamples = 0;
        silenceSamples = 0;
        samplesSincePartial = 0;
        speechSamplesAfterPartial = 0;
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
        dest.AddRange(src.AsSpan());
    }

    // ---------- Kroko streaming fallback path ----------

    long firstSpeechTimestamp = -1;
    long lastSpeechTimestamp = -1;
    bool firstPartialReported;
    double currentFirstPartialMs = -1;
    float noiseFloorRms = 0.0018F;
    readonly float[] noiseFloorHistory = new float[NoiseFloorHistoryFrames];
    int noiseFloorHistoryCount;
    int noiseFloorHistoryPos;
    bool speechEnergyActive;

    void UpdateSpeechActivity(float rms, float peak, long chunkStart, long chunkEnd)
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
                else AdaptNoiseFloorLocked(rms, peak);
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

    static float Rms(List<float> samples)
    {
        if (samples == null || samples.Count == 0) return 0F;
        double sum = 0;
        for (int i = 0; i < samples.Count; i++) sum += samples[i] * (double)samples[i];
        return (float)Math.Sqrt(sum / samples.Count);
    }

    static float TailRms(List<float> samples, int count)
    {
        if (samples == null || samples.Count == 0 || count <= 0) return 0F;
        int start = Math.Max(0, samples.Count - count);
        int n = samples.Count - start;
        if (n <= 0) return 0F;
        double sum = 0;
        for (int i = start; i < samples.Count; i++)
        {
            float v = samples[i];
            if (float.IsFinite(v)) sum += (double)v * v;
        }
        return (float)Math.Sqrt(sum / n);
    }

    static float Peak(float[] samples)
    {
        if (samples == null || samples.Length == 0) return 0F;
        float peak = 0F;
        for (int i = 0; i < samples.Length; i++)
        {
            float a = MathF.Abs(samples[i]);
            if (a > peak) peak = a;
        }
        return float.IsFinite(peak) ? peak : 0F;
    }

    static float PeakList(List<float> samples)
    {
        if (samples == null || samples.Count == 0) return 0F;
        float peak = 0F;
        for (int i = 0; i < samples.Count; i++)
        {
            float a = MathF.Abs(samples[i]);
            if (a > peak) peak = a;
        }
        return float.IsFinite(peak) ? peak : 0F;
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

    void CancelActiveWhisper()
    {
        var cts = Volatile.Read(ref activeWhisperCts);
        if (cts != null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    CancellationTokenSource RegisterActiveWhisper(CancellationTokenSource cts, bool canPreempt)
    {
        // A short/noisy new endpoint must not steal or cancel the cancellation handle of a real in-flight final.
        if (!canPreempt && Volatile.Read(ref activeWhisperCts) != null) return null;
        return Interlocked.Exchange(ref activeWhisperCts, cts);
    }

    FinalOrderTicket RegisterFinal(long serial)
    {
        var ticket = new FinalOrderTicket(serial);
        lock (finalOrderGate)
        {
            if (serial <= lastDeliveredFinalSerial)
            {
                ticket.Superseded = true;
                return ticket;
            }
            int i = finalOrder.Count;
            while (i > 0 && finalOrder[i - 1].Serial > serial) i--;
            finalOrder.Insert(i, ticket);
        }
        return ticket;
    }

    async Task<bool> WaitForFinalTurnAsync(FinalOrderTicket ticket)
    {
        if (ticket == null) return true;
        while (true)
        {
            Task waitTask = null;
            lock (finalOrderGate)
            {
                if (ticket.Superseded || ticket.Serial <= lastDeliveredFinalSerial) return false;
                int idx = finalOrder.IndexOf(ticket);
                if (idx < 0) return false;
                if (idx == 0) return true;
                waitTask = finalOrder[idx - 1].Done.Task;
            }
            if (waitTask == null) return true;
            await waitTask.ConfigureAwait(false);
        }
    }

    void CompleteFinalTurn(FinalOrderTicket ticket, bool delivered)
    {
        if (ticket == null) return;
        lock (finalOrderGate)
        {
            finalOrder.Remove(ticket);
            if (delivered && ticket.Serial > lastDeliveredFinalSerial)
                lastDeliveredFinalSerial = ticket.Serial;
        }
        ticket.Done.TrySetResult(true);
    }

    CancellationToken LifetimeToken()
    {
        try { return lifetime.Token; }
        catch (ObjectDisposedException) { return new CancellationToken(canceled: true); }
    }

    static bool SamplesEqual(float[] a, float[] b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Length != b.Length) return false;
        return a.AsSpan().SequenceEqual(b);
    }

    static bool RegionEqual(float[] a, int aOff, float[] b, int bOff, int len)
    {
        if (len <= 0) return true;
        if (a == null || b == null) return false;
        if (aOff < 0 || bOff < 0 || aOff + len > a.Length || bOff + len > b.Length) return false;
        for (int i = 0; i < len; i++)
            if (a[aOff + i] != b[bOff + i]) return false;
        return true;
    }

    static bool IsQuietRegion(float[] samples, int start, int length, float floor)
    {
        if (length <= 0) return true;
        if (samples == null || start < 0 || start + length > samples.Length) return false;
        double sumSq = 0;
        for (int i = 0; i < length; i++)
        {
            float v = samples[start + i];
            if (!float.IsFinite(v)) continue;
            sumSq += (double)v * v;
        }
        float rms = (float)Math.Sqrt(sumSq / length);
        float limit = Math.Clamp(Math.Max(0.006F, floor * 4.0F), 0.006F, 0.018F);
        return rms < limit;
    }

    static bool MatchAtOffset(float[] shorter, float[] longer, int off, float floor)
    {
        int overlap = shorter.Length;
        if (off < 0 || off + overlap > longer.Length) return false;
        if (!RegionEqual(shorter, 0, longer, off, overlap)) return false;
        bool quietTail = off == 0 || IsQuietRegion(longer, 0, off, floor);
        int tailStart = off + overlap;
        bool quietHead = tailStart >= longer.Length || IsQuietRegion(longer, tailStart, longer.Length - tailStart, floor);
        return quietTail && quietHead;
    }

    static bool SpeechCoreBounds(float[] samples, float floor, out int start, out int end)
    {
        start = 0;
        end = 0;
        if (samples == null || samples.Length == 0) return false;
        const int win = 160; // 10 ms frames: tolerant of leading/trailing silence padding differences
        int first = -1, last = -1;
        for (int off = 0; off < samples.Length; off += win)
        {
            int len = Math.Min(win, samples.Length - off);
            if (IsQuietRegion(samples, off, len, floor)) continue;
            if (first < 0) first = off;
            last = off + len;
        }
        if (first < 0 || last <= first) return false;
        start = first;
        end = last;
        return true;
    }

    static bool SpeechCoresEqual(float[] a, float[] b, float floor)
    {
        if (!SpeechCoreBounds(a, floor, out int a0, out int a1)) return false;
        if (!SpeechCoreBounds(b, floor, out int b0, out int b1)) return false;
        int alen = a1 - a0, blen = b1 - b0;
        if (alen <= 0 || alen != blen) return false;
        return RegionEqual(a, a0, b, b0, alen);
    }

    static bool SamplesMatchForSpeculative(float[] snapshot, float[] finalSamples, float floor)
    {
        if (SamplesEqual(snapshot, finalSamples)) return true;
        if (snapshot == null || finalSamples == null) return false;
        // Same voiced speech core with different trailing/leading silence (e.g. trailing-silence
        // speculative snapshot at 96 ms vs Silero's ~260 ms endpoint segment) must reuse the pass.
        if (SpeechCoresEqual(snapshot, finalSamples, floor)) return true;
        int minLen = Math.Min(snapshot.Length, finalSamples.Length);
        if (minLen < MinSpeechSamples) return false;
        int diff = Math.Abs(snapshot.Length - finalSamples.Length);
        if (diff > SampleRate) return false;
        float[] shorter = snapshot.Length <= finalSamples.Length ? snapshot : finalSamples;
        float[] longer = snapshot.Length <= finalSamples.Length ? finalSamples : snapshot;
        for (int off = 0; off <= diff; off += SileroWindowSamples)
            if (MatchAtOffset(shorter, longer, off, floor)) return true;
        if (diff % SileroWindowSamples != 0 && MatchAtOffset(shorter, longer, diff, floor)) return true;
        return false;
    }

    static bool HasSustainedVoicedSpeech(float[] samples, float floor)
    {
        if (samples == null || samples.Length < SampleRate / 5) return false;
        float f = Math.Clamp(floor, MinNoiseFloorRms, 0.012F);
        float rmsGate = Math.Clamp(Math.Max(0.0011F, f * 1.5F), 0.0011F, 0.020F);
        float peakGate = Math.Clamp(Math.Max(0.008F, f * 5.0F), 0.008F, 0.060F);
        float rescuePeak = Math.Clamp(Math.Max(0.025F, f * 8.0F), 0.025F, 0.080F);
        int voiced = 0;
        for (int off = 0; off + SileroWindowSamples <= samples.Length; off += SileroWindowSamples)
        {
            double sumSq = 0;
            float peak = 0;
            for (int i = 0; i < SileroWindowSamples; i++)
            {
                float v = samples[off + i];
                if (!float.IsFinite(v)) continue;
                float a = MathF.Abs(v);
                if (a > peak) peak = a;
                sumSq += (double)v * v;
            }
            float rms = (float)Math.Sqrt(sumSq / SileroWindowSamples);
            bool frameVoiced = (peak >= peakGate && rms >= rmsGate) || peak >= rescuePeak;
            if (!frameVoiced) continue;
            voiced += SileroWindowSamples;
            if (voiced >= SampleRate / 5) return true;
        }
        return false;
    }

    static bool CanConsiderParakeetFastPath(float rms, float peak, float floor, int audioSamples)
    {
        if (audioSamples <= 0 || audioSamples > SampleRate * 4) return false;
        float minRms = Math.Clamp(Math.Max(0.008F, floor * 4.0F), 0.008F, 0.014F);
        float minPeak = Math.Clamp(Math.Max(0.022F, floor * 12.0F), 0.022F, 0.060F);
        return rms >= minRms && peak >= minPeak;
    }

    static bool IsSafeParakeetFastPath(string text, float rms, float peak, float floor, int audioSamples, string partialText = null)
    {
        if (!CanConsiderParakeetFastPath(rms, peak, floor, audioSamples)) return false;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.Length < 2 || s.Length > 48 || s.EndsWith('?') || HasNonAsciiLetter(s)) return false;
        if (IsBackchannelOrFiller(s) || IsOutroGhost(s)) return false;
        string stripped = StripPunctLower(s);
        if (stripped.Length == 0 || stripped.Length > 36) return false;
        string[] words = stripped.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is < 1 or > 6) return false;
        if (stripped is "open" or "close" or "launch" or "focus" or "switch to" or "go to" or "click" or "play" or "scroll") return false;
        bool exactCommand = IsInstantExactCommand(s, Actions.MatchesKnownAppName);
        if (!exactCommand && !(UltrafastSpeech && CanUseUltrafastParakeet(s, rms)))
            return false;
        if (!string.IsNullOrWhiteSpace(partialText))
        {
            string ps = StripPunctLower(partialText);
            int partialWords = ps.Length == 0 ? 0 : ps.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (partialWords > words.Length) return false;
            if (ps.Length > 0 &&
                !stripped.Equals(ps, StringComparison.Ordinal) &&
                !stripped.StartsWith(ps + " ", StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    void ResetKrokoPartialStream()
    {
        krokoLastPartial = "";
        krokoPartialSamplesSinceDecode = 0;
        if (krokoPartialStream == null || krokoPartialRecognizer == null) { krokoResetPending = false; return; }
        bool lockTaken = false;
        try
        {
            Monitor.TryEnter(DecodeGate, 0, ref lockTaken);
            if (!lockTaken) { krokoResetPending = true; return; }
            try { krokoPartialRecognizer.Reset(krokoPartialStream); krokoResetPending = false; }
            catch (Exception ex) { krokoResetPending = false; Program.Log("Kroko partial reset failed: " + ex.GetBaseException().Message); }
        }
        finally
        {
            if (lockTaken) Monitor.Exit(DecodeGate);
        }
    }

    // Display-only streaming partials from the opt-in Kroko Zipformer. Never mutates the
    // Parakeet/Whisper draft (partial) or final-decode state, so the default path is unchanged.
    void FeedKrokoPartial(float[] frame, List<Result> partials)
    {
        if (partials == null || krokoPartialStream == null || krokoPartialRecognizer == null || frame == null || frame.Length == 0) return;
        try
        {
            if (krokoResetPending)
            {
                bool resetLock = false;
                Monitor.TryEnter(DecodeGate, 0, ref resetLock);
                if (!resetLock) return;
                try
                {
                    krokoPartialRecognizer.Reset(krokoPartialStream);
                    krokoResetPending = false;
                }
                catch (Exception ex)
                {
                    krokoResetPending = false;
                    Program.Log("Kroko partial reset failed: " + ex.GetBaseException().Message);
                }
                finally
                {
                    if (resetLock) Monitor.Exit(DecodeGate);
                }
            }
            krokoPartialStream.AcceptWaveform(SampleRate, frame);
            krokoPartialSamplesSinceDecode += frame.Length;
            if (krokoPartialSamplesSinceDecode < DecodeQuantumSamples) return;
            bool lockTaken = false;
            string text;
            try
            {
                // Never stall the ASR worker behind a Parakeet/Whisper decode; retry on the next voiced frame.
                Monitor.TryEnter(DecodeGate, 0, ref lockTaken);
                if (!lockTaken) return;
                while (krokoPartialRecognizer.IsReady(krokoPartialStream))
                    krokoPartialRecognizer.Decode(krokoPartialStream);
                text = (krokoPartialRecognizer.GetResult(krokoPartialStream).Text ?? "").Trim();
            }
            finally
            {
                if (lockTaken) Monitor.Exit(DecodeGate);
            }
            krokoPartialSamplesSinceDecode = 0;
            if (text.Length == 0) return;
            text = CleanTranscript(text);
            if (text.Length == 0 || text == krokoLastPartial) return;
            krokoLastPartial = text;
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
            partials.Add(new Result(text, firstMs, -1));
        }
        catch (Exception ex)
        {
            Program.Log("Kroko partial error: " + ex.GetBaseException().Message);
        }
    }

    float[] BuildSileroEndpointCandidate()
    {
        if (sileroMirror.Count == 0)
            return pendingTurn.Count >= MinSpeechSamples ? pendingTurn.ToArray() : null;
        int pendingCount = pendingTurn.Count;
        if (pendingCount == 0)
            return sileroMirror.Count >= MinSpeechSamples ? sileroMirror.ToArray() : null;
        var merged = new float[pendingCount + sileroMirror.Count];
        pendingTurn.CopyTo(0, merged, 0, pendingCount);
        sileroMirror.CopyTo(merged, pendingCount);
        return merged.Length >= MinSpeechSamples ? merged : null;
    }

    float[] BuildSileroSpeculativeCandidate() => BuildSileroEndpointCandidate();

    bool SileroSpeculativeAllowed()
    {
        if (sileroLastSpeculativeStartTicks == 0) return true;
        if (sileroVoicedSamples - sileroVoicedSamplesAtLastSpeculative >= SpeculativeRelaunchVoicedSamples) return true;
        return ElapsedMs(sileroLastSpeculativeStartTicks, Stopwatch.GetTimestamp()) >= SpeculativeRelaunchCooldownMs;
    }

    void ResetSileroSpeculativeDebounce()
    {
        sileroLastSpeculativeStartTicks = 0;
        sileroVoicedSamplesAtLastSpeculative = 0;
    }

    bool StartSpeculativeWhisper(float[] combined, string draft, float endProb)
    {
        if (disposed || playbackFeed || !WhisperServer.IsAvailable || offlineRecognizer == null) return false;
        // On battery/energy-saver or thermal pressure, skip speculative GPU passes and pay
        // the decode only once the endpoint actually commits.
        if (VoicePowerPolicy.Current.IsConstrained) return false;
        if (combined == null || combined.Length < MinSpeechSamples) return false;
        if (!HasSpeechEnergy(combined, out float specAvgRms, out float specPeakRms)) return false;
        bool hasWakeOverride = !string.IsNullOrWhiteSpace(draft) &&
            (WakeNameRx.IsMatch(draft) || (specAvgRms >= 0.018F && WakeStopRx.IsMatch(draft)));
        if (!hasWakeOverride &&
            EchoMonitor.RecentPeakPlaybackRms(5000) >= 0.015F &&
            EchoMonitor.IsLikelyAcousticBleed(combined, specAvgRms, specPeakRms, Environment.TickCount64))
            return false;
        long gen = Interlocked.Read(ref generation);
        long serial = Volatile.Read(ref utteranceSerial);
        float floor;
        lock (stateGate) floor = noiseFloorRms;
        lock (speculativeGate)
        {
            if (speculativeEntry != null && speculativeEntry.Generation == gen &&
                speculativeEntry.Serial == serial &&
                SamplesMatchForSpeculative(speculativeEntry.RawSamples, combined, floor))
                return true;
        }
        // Callers pass freshly-built immutable snapshots (ToArray or merged segment buffers), so
        // taking the reference avoids cloning up to 10 s of float samples on every speculative launch.
        var snapshot = combined;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken());
        var token = cts.Token;
        var entry = new SpeculativeEntry
        {
            RawSamples = snapshot,
            Generation = gen,
            Serial = serial,
            Cts = cts
        };
        entry.StartTask = Task.Run(() => RunSpeculativeDecode(entry, draft ?? "", floor, token), CancellationToken.None);
        SpeculativeEntry prev;
        lock (speculativeGate)
        {
            prev = speculativeEntry;
            speculativeEntry = entry;
        }
        CancelSpeculativeEntry(prev);
        return true;
    }

    void RunSpeculativeDecode(SpeculativeEntry entry, string draft, float floor, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || entry.Generation != Interlocked.Read(ref generation) || disposed) return;
            float[] audioForPrep = TrimDeadAir(entry.RawSamples, floor);
            float[] prepared = PrepareAudio(audioForPrep, ct);
            if (prepared == null || prepared.Length < MinSpeechSamples) return;
            if (ct.IsCancellationRequested || entry.Generation != Interlocked.Read(ref generation) || disposed) return;
            entry.Prepared = prepared;
            float[] whisperInput = prepared.Length > SampleRate * 8
                ? prepared[(prepared.Length - SampleRate * 8)..]
                : prepared;
            entry.ParakeetTask = offlineRecognizer != null && whisperInput.Length >= MinSpeechSamples
                ? Task.Run(() => SafeDecodeOfflineParakeet(whisperInput), CancellationToken.None)
                : Task.FromResult(draft ?? "");
            entry.WhisperTask = Task.Run(() => RunSpeculativeWhisper(whisperInput, ct), CancellationToken.None);
        }
        catch (Exception ex)
        {
            Program.Log("Speculative prepare error: " + ex.GetBaseException().Message);
        }
    }

    WhisperServer.WhisperResult RunSpeculativeWhisper(float[] whisperInput, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || whisperInput == null || whisperInput.Length == 0) return null;
        try
        {
            int wavLen = 44 + whisperInput.Length * 2;
            byte[] wavRented = ArrayPool<byte>.Shared.Rent(wavLen);
            try
            {
                EncodeWav16k(whisperInput, wavRented);
                return WhisperServer.TryTranscribeDetailed(wavRented, wavLen, ct);
            }
            finally { ArrayPool<byte>.Shared.Return(wavRented); }
        }
        catch (Exception ex)
        {
            Program.Log("Speculative Whisper error: " + ex.GetBaseException().Message);
            return null;
        }
    }

    SpeculativeEntry TakeSpeculative(float[] rawSamples, long expectedGen, long? expectedSerial, float floor)
    {
        SpeculativeEntry entry;
        lock (speculativeGate)
        {
            entry = speculativeEntry;
            if (entry == null) return null;
            bool serialOk = !expectedSerial.HasValue || entry.Serial == expectedSerial.Value;
            if (entry.Generation != expectedGen || !serialOk ||
                !SamplesMatchForSpeculative(entry.RawSamples, rawSamples, floor))
            {
                speculativeEntry = null;
            }
            else
            {
                speculativeEntry = null;
                return entry;
            }
        }
        CancelSpeculativeEntry(entry);
        return null;
    }

    void CancelSpeculativeWhisper()
    {
        SpeculativeEntry entry;
        lock (speculativeGate)
        {
            entry = speculativeEntry;
            speculativeEntry = null;
        }
        CancelSpeculativeEntry(entry);
    }

    void CancelSpeculativeMatching(long gen, long serial, float[] samples)
    {
        SpeculativeEntry entry = null;
        lock (speculativeGate)
        {
            if (speculativeEntry != null && speculativeEntry.Generation == gen &&
                speculativeEntry.Serial == serial && SamplesEqual(speculativeEntry.RawSamples, samples))
            {
                entry = speculativeEntry;
                speculativeEntry = null;
            }
        }
        CancelSpeculativeEntry(entry);
    }

    void CancelSpeculativeEntry(SpeculativeEntry entry)
    {
        if (entry == null) return;
        try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
        Task start = entry.StartTask;
        if (start == null || start.IsCompleted)
        {
            DisposeSpeculativeEntry(entry);
            return;
        }
        _ = start.ContinueWith(_ => DisposeSpeculativeEntry(entry), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    void DisposeSpeculativeEntry(SpeculativeEntry entry)
    {
        if (entry == null || Interlocked.Exchange(ref entry.Disposed, 1) != 0) return;
        Task w = entry.WhisperTask;
        Task p = entry.ParakeetTask;
        Task both = w == null ? p : p == null ? w : Task.WhenAll(w, p);
        if (both == null || both.IsCompleted)
        {
            try { entry.Cts.Dispose(); } catch { }
            return;
        }
        _ = both.ContinueWith(_ => { try { entry.Cts.Dispose(); } catch { } }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public void Reset()
    {
        string failure = null;
        Interlocked.Increment(ref generation);
        Interlocked.Increment(ref utteranceSerial);
        InvalidatePartialEpoch();
        CancelActiveWhisper();
        CancelSpeculativeWhisper();
        lock (queueGate) { pending.Clear(); queuedChunks = 0; }
        lock (engineGate)
        {
            CancelSpeculativeWhisper();
            partial = "";
            samplesSinceDecode = 0;
            vadFrameFill = 0;
            sileroWasSpeaking = false;
            sileroOnsetConfirmSamples = 0;
            sileroFalseSpeechSamples = 0;
            sileroIdleCalmFrames = 0;
            sileroMirror.Clear();
            sileroMirrorActive = false;
            sileroTrailingSilenceSamples = 0;
            sileroTrailingSpeculativeStarted = false;
            ResetSileroSpeculativeDebounce();
            sileroVoicedSamples = 0;
            activeSpeech.Clear();
            pendingTurn.Clear();
            pendingTurnAgeSamples = 0;
            pendingSilenceSamples = 0;
            pendingTurnHoldSamples = SmartTurnHoldSamples;
            sileroSamplesSincePartial = 0;
            speechSamplesAfterPartial = 0;
            partialEmittedForUtterance = false;
            Volatile.Write(ref partialSerial, -1);
            preRollCount = 0;
            preRollPos = 0;
            ResetOfflineUtteranceState();
            try { sileroVad?.Reset(); } catch { }
            ResetKrokoPartialStream();
            if (UsingEarlybird) { earlybirdStreamActive = false; ClearEarlybirdPartial(); try { Earlybird.EarlybirdLocalStt.Shared.ResetStream(); } catch { } }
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
        Interlocked.Increment(ref generation);
        Interlocked.Increment(ref utteranceSerial);
        InvalidatePartialEpoch();
        lifetime.Cancel();
        CancelActiveWhisper();
        CancelSpeculativeWhisper();
        try { audioAvailable.Set(); } catch { }

        bool finished = true;
        if (worker != null && Task.CurrentId != worker.Id)
        {
            try { finished = worker.Wait(2000); }
            catch { finished = true; }
        }
        CancelSpeculativeWhisper();

        if (finished)
        {
            CleanupAfterWorker();
        }
        else if (worker != null)
        {
            // The worker is still inside a native decode: defer disposing the native stream/VAD
            // and the wait handle until it exits instead of leaking them for the process lifetime.
            _ = worker.ContinueWith(_ => CleanupAfterWorker(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    void CleanupAfterWorker()
    {
        lock (engineGate)
        {
            if (earlybirdStreamActive)
            {
                earlybirdStreamActive = false;
                ClearEarlybirdPartial();
                try { Earlybird.EarlybirdLocalStt.Shared.StopAndSuppress(); } catch { }
            }
            try { onlineStream?.Dispose(); } catch { }
            onlineStream = null;
            try { krokoPartialStream?.Dispose(); } catch { }
            krokoPartialStream = null;
            krokoPartialRecognizer = null;
            krokoResetPending = false;
            try { sileroVad?.Dispose(); } catch { }
            sileroVad = null;
        }
        lock (queueGate) pending.Clear();
        try { audioAvailable.Dispose(); } catch { }
        try { lifetime.Dispose(); } catch { }
    }
}
