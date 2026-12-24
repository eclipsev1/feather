#nullable enable
using System.Runtime.CompilerServices;

namespace Lightning.Earlybird;

internal sealed class EarlybirdEncoderLayerWeights
{
    public required float[] InputLnGammaBaked { get; init; }     // [320] (unit_offset +1.0 pre-baked at load)
    public required float[] PostAttnLnGammaBaked { get; init; }  // [320] (unit_offset +1.0 pre-baked at load)
    public required EarlybirdPackedMatrix QProj { get; init; }   // [320, 320]
    public required EarlybirdPackedMatrix KProj { get; init; }   // [320, 320]
    public required EarlybirdPackedMatrix VProj { get; init; }   // [320, 320]
    public required EarlybirdPackedMatrix OProj { get; init; }   // [320, 320]
    public required EarlybirdPackedMatrix Fc1Weight { get; init; } // [1280, 320]
    public required float[] Fc1Bias { get; init; }               // [1280]
    public required EarlybirdPackedMatrix Fc2Weight { get; init; } // [320, 1280]
    public required float[] Fc2Bias { get; init; }               // [320]
}

internal sealed class EarlybirdDecoderLayerWeights
{
    public required float[] InputLnWeight { get; init; }           // [320] (no +1.0 offset)
    public required float[] PostAttnLnWeight { get; init; }        // [320]
    public required float[] FinalLnWeight { get; init; }           // [320]
    public required EarlybirdPackedMatrix SelfQProj { get; init; } // [320, 320]
    public required EarlybirdPackedMatrix SelfKProj { get; init; } // [320, 320]
    public required EarlybirdPackedMatrix SelfVProj { get; init; } // [320, 320]
    public required EarlybirdPackedMatrix SelfOProj { get; init; } // [320, 320]
    public required EarlybirdPackedMatrix EncQProj { get; init; }  // [320, 320]
    public required EarlybirdPackedMatrix EncKProj { get; init; }  // [320, 320]
    public required EarlybirdPackedMatrix EncVProj { get; init; }  // [320, 320]
    public required EarlybirdPackedMatrix EncOProj { get; init; }  // [320, 320]
    public required EarlybirdPackedMatrix Fc1Weight { get; init; } // [2560, 320]
    public required float[] Fc1Bias { get; init; }                 // [2560]
    public required EarlybirdPackedMatrix Fc2Weight { get; init; } // [320, 1280]
    public required float[] Fc2Bias { get; init; }                 // [320]
}

/// <summary>
/// Immutable, thread-safe in-memory Earlybird-29M model weights, config, and tokenizer
/// (~17.5 MB packed Q4/Q8).
/// </summary>
public sealed class EarlybirdModel
{
    public const int SampleRate = 16_000;
    public const int StepSamples = 1_280; // 80 ms
    public const int FrameLen = 80;       // 5 ms
    public const int HiddenSize = 320;
    public const int IntermediateSize = 1_280;
    public const int NumHeads = 8;
    public const int HeadDim = 40;
    public const int RotaryDim = 32;      // partial_rotary_factor = 0.8 * 40
    public const int NumLayers = 6;
    public const int BosTokenId = 1;
    public const int EosTokenId = 2;

    /// <summary>
    /// Sliced to 1,024 frames (~20.48 s max stream duration), saving ~3.9 MB vs full 4,096-frame table.
    /// </summary>
    public const int MaxPosEmb = 1_024;

    public EarlybirdConfig Config { get; }
    public EarlybirdTokenizer Tokenizer { get; }
    public int VocabSize { get; }
    public IReadOnlyList<int> EncoderBack => EncoderBackArray;
    public IReadOnlyList<int> EncoderAhead => EncoderAheadArray;

    /// <summary>
    /// Tied token embedding / output projection matrix <c>[vocabSize, 320]</c>.
    /// </summary>
    public EarlybirdPackedMatrix EmbedTokens { get; }

    internal readonly int[] EncoderBackArray;
    internal readonly int[] EncoderAheadArray;

    // Audio frontend
    internal readonly float CompK;                     // exp(log_k)
    internal readonly EarlybirdPackedMatrix EmbedLinear; // [320, 80] (no bias)
    internal readonly EarlybirdPackedMatrix Conv1Weight; // [640, 1600] ([640, 320, 5])
    internal readonly float[] Conv1Bias;               // [640]
    internal readonly EarlybirdPackedMatrix Conv2Weight; // [320, 3200] ([320, 640, 5])
    internal readonly float[] Conv2Bias;               // [320]

    // Encoder
    internal readonly EarlybirdEncoderLayerWeights[] EncoderLayers;
    internal readonly float[] EncoderFinalNormGammaBaked; // [320] (unit_offset +1.0 pre-baked at load)

    // Decoder
    internal readonly float[] PosEmb;                  // [posEmbFrames, 320] (<= 1024 frames)
    internal readonly int PosEmbFrames;
    internal readonly EarlybirdDecoderLayerWeights[] DecoderLayers;
    internal readonly float[] DecoderNormWeight;       // [320] (no +1.0 offset)

    // Precomputed RoPE inv_freq (16 frequencies for rotaryDim = 32)
    internal readonly double[] RopeInvFreq;

    /// <summary>
    /// Resolve the <c>Earlybird</c> resource directory checking <paramref name="overrideDir"/>,
    /// <c>AppContext.BaseDirectory</c>, <c>Environment.CurrentDirectory</c>, and walking up parent directories
    /// (for test runners executing out of <c>bin/Debug/net9.0</c>).
    /// </summary>
    public static string? ResolveModelDirectory(string? overrideDir = null)
    {
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var candidates = new List<string>(24);

        void AddCandidate(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                return;
            }

            try
            {
                string full = Path.GetFullPath(dir);
                if (seen.Add(full))
                {
                    candidates.Add(full);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore malformed candidate paths.
            }
        }

        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            AddCandidate(overrideDir);
        }

        string baseDir = AppContext.BaseDirectory;
        string cwd = Environment.CurrentDirectory;

        AddCandidate(Path.Combine(baseDir, "models", "earlybird"));
        AddCandidate(Path.Combine(baseDir, "Resources", "Earlybird"));
        AddCandidate(Path.Combine(baseDir, "resources", "Earlybird"));
        AddCandidate(Path.Combine(cwd, "models", "earlybird"));
        AddCandidate(Path.Combine(cwd, "resources", "Earlybird"));
        AddCandidate(Path.Combine(cwd, "Resources", "Earlybird"));

        void AddParentWalk(string startDir)
        {
            if (string.IsNullOrWhiteSpace(startDir))
            {
                return;
            }

            DirectoryInfo? current = new DirectoryInfo(Path.GetFullPath(startDir)).Parent;
            for (int depth = 0; depth < 8 && current is not null; depth++)
            {
                AddCandidate(Path.Combine(current.FullName, "models", "earlybird"));
                AddCandidate(Path.Combine(current.FullName, "Resources", "Earlybird"));
                AddCandidate(Path.Combine(current.FullName, "resources", "Earlybird"));
                current = current.Parent;
            }
        }

        AddParentWalk(baseDir);
        AddParentWalk(cwd);

        foreach (string dir in candidates)
        {
            if (HasRequiredAssets(dir))
            {
                return dir;
            }
        }

        return null;
    }

    public static bool IsAvailableOnDisk(string? overrideDir = null) =>
        ResolveModelDirectory(overrideDir) is not null;

    public static EarlybirdModel Load(string directory) => new(directory);

    public static EarlybirdModel LoadDefault(string? overrideDir = null)
    {
        string? dir = ResolveModelDirectory(overrideDir);
        if (dir is null)
        {
            throw EarlybirdException.AssetsNotFound();
        }

        return new EarlybirdModel(dir);
    }

    public EarlybirdModel(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);

        string tokPath = Path.Combine(directory, "tokenizer.json");
        string cfgPath = Path.Combine(directory, "config.json");
        string weightsPath = Path.Combine(directory, "earlybird.safetensors");

        if (!File.Exists(tokPath) || !File.Exists(weightsPath))
        {
            throw EarlybirdException.AssetsNotFound();
        }

        Tokenizer = new EarlybirdTokenizer(tokPath);
        VocabSize = Tokenizer.VocabSize;
        Config = EarlybirdConfig.LoadOrDefault(cfgPath);

        EncoderBackArray = Config.EncoderBack.Length == NumLayers
            ? (int[])Config.EncoderBack.Clone()
            : [16, 16, 16, 16, 16, 16];
        EncoderAheadArray = Config.EncoderAhead.Length == NumLayers
            ? (int[])Config.EncoderAhead.Clone()
            : [3, 3, 0, 0, 3, 3];

        double ropeTheta = Config.RopeTheta;
        int halfRot = RotaryDim / 2; // 16
        RopeInvFreq = new double[halfRot];
        for (int k = 0; k < halfRot; k++)
        {
            RopeInvFreq[k] = 1.0 / Math.Pow(ropeTheta, (2.0 * k) / RotaryDim);
        }

        Dictionary<string, EarlybirdPackedMatrix> rawTensors = SafetensorsLoader.LoadPacked(weightsPath, MaxPosEmb);

        float[] ReqVec(string key)
        {
            if (!rawTensors.TryGetValue(key, out EarlybirdPackedMatrix? t))
            {
                throw EarlybirdException.MissingTensor(key);
            }

            return t.UnpackAllCodes();
        }

        float[] ReqBakedGamma(string key)
        {
            float[] raw = ReqVec(key);
            var baked = new float[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                baked[i] = raw[i] + 1.0f;
            }

            return baked;
        }

        EarlybirdPackedMatrix ReqMat(string key, int rows, int cols)
        {
            if (!rawTensors.TryGetValue(key, out EarlybirdPackedMatrix? t))
            {
                throw EarlybirdException.MissingTensor(key);
            }

            return t.WithShape(rows, cols);
        }

        const int d = HiddenSize;
        const int mid = IntermediateSize;

        float[] logKArr = ReqVec("model.encoder.embedder.comp.log_k");
        if (logKArr.Length == 0)
        {
            throw EarlybirdException.MissingTensor("model.encoder.embedder.comp.log_k");
        }

        CompK = MathF.Exp(logKArr[0]);
        EmbedLinear = ReqMat("model.encoder.embedder.linear.weight", d, FrameLen);
        Conv1Weight = ReqMat("model.encoder.embedder.conv1.weight", 2 * d, d * 5);
        Conv1Bias = ReqVec("model.encoder.embedder.conv1.bias");
        Conv2Weight = ReqMat("model.encoder.embedder.conv2.weight", d, 2 * d * 5);
        Conv2Bias = ReqVec("model.encoder.embedder.conv2.bias");

        EncoderLayers = new EarlybirdEncoderLayerWeights[NumLayers];
        for (int l = 0; l < NumLayers; l++)
        {
            string p = $"model.encoder.layers.{l}";
            EncoderLayers[l] = new EarlybirdEncoderLayerWeights
            {
                InputLnGammaBaked = ReqBakedGamma($"{p}.input_layernorm.gamma"),
                PostAttnLnGammaBaked = ReqBakedGamma($"{p}.post_attention_layernorm.gamma"),
                QProj = ReqMat($"{p}.self_attn.q_proj.weight", d, d),
                KProj = ReqMat($"{p}.self_attn.k_proj.weight", d, d),
                VProj = ReqMat($"{p}.self_attn.v_proj.weight", d, d),
                OProj = ReqMat($"{p}.self_attn.o_proj.weight", d, d),
                Fc1Weight = ReqMat($"{p}.mlp.fc1.weight", mid, d),
                Fc1Bias = ReqVec($"{p}.mlp.fc1.bias"),
                Fc2Weight = ReqMat($"{p}.mlp.fc2.weight", d, mid),
                Fc2Bias = ReqVec($"{p}.mlp.fc2.bias"),
            };
        }

        EncoderFinalNormGammaBaked = ReqBakedGamma("model.encoder.final_norm.gamma");

        EmbedTokens = ReqMat("model.decoder.embed_tokens.weight", VocabSize, d);

        float[] posRaw = ReqVec("model.decoder.pos_emb.weight");
        int maxElems = MaxPosEmb * d;
        if (posRaw.Length > maxElems)
        {
            PosEmb = new float[maxElems];
            Array.Copy(posRaw, PosEmb, maxElems);
        }
        else
        {
            PosEmb = posRaw;
        }

        PosEmbFrames = Math.Max(1, PosEmb.Length / d);
        DecoderNormWeight = ReqVec("model.decoder.norm.weight");

        DecoderLayers = new EarlybirdDecoderLayerWeights[NumLayers];
        for (int l = 0; l < NumLayers; l++)
        {
            string p = $"model.decoder.layers.{l}";
            DecoderLayers[l] = new EarlybirdDecoderLayerWeights
            {
                InputLnWeight = ReqVec($"{p}.input_layernorm.weight"),
                PostAttnLnWeight = ReqVec($"{p}.post_attention_layernorm.weight"),
                FinalLnWeight = ReqVec($"{p}.final_layernorm.weight"),
                SelfQProj = ReqMat($"{p}.self_attn.q_proj.weight", d, d),
                SelfKProj = ReqMat($"{p}.self_attn.k_proj.weight", d, d),
                SelfVProj = ReqMat($"{p}.self_attn.v_proj.weight", d, d),
                SelfOProj = ReqMat($"{p}.self_attn.o_proj.weight", d, d),
                EncQProj = ReqMat($"{p}.encoder_attn.q_proj.weight", d, d),
                EncKProj = ReqMat($"{p}.encoder_attn.k_proj.weight", d, d),
                EncVProj = ReqMat($"{p}.encoder_attn.v_proj.weight", d, d),
                EncOProj = ReqMat($"{p}.encoder_attn.o_proj.weight", d, d),
                Fc1Weight = ReqMat($"{p}.mlp.fc1.weight", mid * 2, d),
                Fc1Bias = ReqVec($"{p}.mlp.fc1.bias"),
                Fc2Weight = ReqMat($"{p}.mlp.fc2.weight", d, mid),
                Fc2Bias = ReqVec($"{p}.mlp.fc2.bias"),
            };
        }
    }

    public EarlybirdStream MakeStream(int guessWords = 2) => new(this, guessWords);

    /// <summary>
    /// One-shot non-streaming transcription of 16 kHz mono Float32 samples (identical output to streaming).
    /// </summary>
    public EarlybirdUpdate Transcribe(ReadOnlySpan<float> pcm16kFloat, int guessWords = 0)
    {
        var stream = MakeStream(guessWords);
        if (!pcm16kFloat.IsEmpty)
        {
            // Feed in 80 ms steps so the decoder stays bounded and Finish() can flush the encoder tail.
            stream.Feed(pcm16kFloat, includeGuess: guessWords > 0);
        }

        return stream.Finish();
    }

    private static bool HasRequiredAssets(string dir) =>
        File.Exists(Path.Combine(dir, "earlybird.safetensors"))
        && File.Exists(Path.Combine(dir, "tokenizer.json"))
        && File.Exists(Path.Combine(dir, "config.json"));
}

/// <summary>
/// Incremental streaming Earlybird-29M session (exact port of <c>EarlybirdEngine.swift</c> / <c>earlybird.py:Stream</c>).
/// Not thread-safe; wrap with <see cref="EarlybirdLocalStt"/> or invoke sequentially from a single consumer.
/// </summary>
public sealed class EarlybirdStream
{
    private sealed class FloatBuffer
    {
        private float[] _data = Array.Empty<float>();
        public int Count { get; private set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Clear() => Count = 0;

        public void ClearAndShrink(int maxCapacity)
        {
            Count = 0;
            if (_data.Length > maxCapacity)
            {
                _data = Array.Empty<float>();
            }
        }

        public void Append(ReadOnlySpan<float> src)
        {
            if (src.IsEmpty)
            {
                return;
            }

            int needed = Count + src.Length;
            if (_data.Length < needed)
            {
                int nextCap = Math.Max(needed, _data.Length == 0 ? 256 : _data.Length * 2);
                var next = new float[nextCap];
                if (Count > 0)
                {
                    Array.Copy(_data, next, Count);
                }

                _data = next;
            }

            src.CopyTo(_data.AsSpan(Count, src.Length));
            Count = needed;
        }

        public void RemovePrefix(int count)
        {
            if (count <= 0)
            {
                return;
            }

            if (count >= Count)
            {
                Count = 0;
                return;
            }

            int remaining = Count - count;
            Array.Copy(_data, count, _data, 0, remaining);
            Count = remaining;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<float> AsSpan(int start, int length) => _data.AsSpan(start, length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float[] ToArray()
        {
            if (Count == 0)
            {
                return Array.Empty<float>();
            }

            var copy = new float[Count];
            Array.Copy(_data, copy, Count);
            return copy;
        }
    }

    private sealed class HeadKV
    {
        public readonly float[][] K; // [numHeads][cap * headDim]
        public readonly float[][] V; // [numHeads][cap * headDim]
        public int Len;

        public HeadKV(int numHeads)
        {
            K = new float[numHeads][];
            V = new float[numHeads][];
            for (int h = 0; h < numHeads; h++)
            {
                K[h] = Array.Empty<float>();
                V[h] = Array.Empty<float>();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Reset() => Len = 0;

        public void ResetAndShrink(int maxFrames, int headDim)
        {
            Len = 0;
            int maxElems = maxFrames * headDim;
            for (int h = 0; h < K.Length; h++)
            {
                if (K[h].Length > maxElems) K[h] = Array.Empty<float>();
                if (V[h].Length > maxElems) V[h] = Array.Empty<float>();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Trim(int newLen)
        {
            if (newLen < Len)
            {
                Len = newLen;
            }
        }

        private void EnsureCapacity(int targetFrames, int headDim)
        {
            int needed = targetFrames * headDim;
            if (needed <= 0)
            {
                return;
            }

            int used = Len * headDim;
            for (int h = 0; h < K.Length; h++)
            {
                if (K[h].Length < needed)
                {
                    int nextCap = Math.Max(needed, Math.Max(64 * headDim, K[h].Length * 2));
                    var nk = new float[nextCap];
                    var nv = new float[nextCap];
                    if (used > 0)
                    {
                        Array.Copy(K[h], nk, used);
                        Array.Copy(V[h], nv, used);
                    }

                    K[h] = nk;
                    V[h] = nv;
                }
            }
        }

        public void AppendFlatProjected(float[] kFlat, float[] vFlat, int frames, int numHeads, int headDim)
        {
            if (frames <= 0)
            {
                return;
            }

            int d = numHeads * headDim;
            if (numHeads != K.Length ||
                kFlat.Length < (long)frames * d || vFlat.Length < (long)frames * d)
            {
                return;
            }
            int startFrame = Len;
            EnsureCapacity(startFrame + frames, headDim);

            for (int h = 0; h < numHeads; h++)
            {
                int hColOff = h * headDim;
                float[] kh = K[h];
                float[] vh = V[h];
                for (int t = 0; t < frames; t++)
                {
                    int srcOff = t * d + hColOff;
                    int dstOff = (startFrame + t) * headDim;
                    Array.Copy(kFlat, srcOff, kh, dstOff, headDim);
                    Array.Copy(vFlat, srcOff, vh, dstOff, headDim);
                }
            }

            Len = startFrame + frames;
        }
    }

    public const float DormantWakeLogitBias = 1.65f;

    private readonly EarlybirdModel _model;
    private readonly int _nGuess;
    private readonly double _tokPerSecond;
    private readonly double _minSeconds;
    private readonly EarlybirdWorkspace _workspace = new();
    private int[] _dormantWakeTokenIds = Array.Empty<int>();
    private bool _dormantWakeBiasEnabled = true;

    // Cached RoPE tables (grown lazily if sequence exceeds initial capacity)
    private readonly List<float[]> _ropeCos = new();
    private readonly List<float[]> _ropeSin = new();

    // Streaming audio & incremental model state
    private int _nSamples;
    private int _voicedSamples;
    private int _silenceSinceVoiced;
    private float _utterancePeak;
    private const float SpeechRmsFloor = 0.0012f;
    private const float SpeechPeakFloor = 0.010f;
    private const int TailFlushSamples = EarlybirdModel.SampleRate * 300 / 1000;
    private const int MaxTrailingSilenceSamples = EarlybirdModel.SampleRate * 400 / 1000;
    private readonly FloatBuffer _buf = new(); // audio short of a whole 80 ms (1280-sample) step
    private readonly FloatBuffer _rem = new(); // audio short of a whole 5 ms (80-sample) frame
    private float[] _c0 = Array.Empty<float>(); // time-major [T, 320]
    private int _c0Len;
    private int _c0Seen;
    private float[] _c1 = Array.Empty<float>(); // time-major [T, 640]
    private int _c1Len;
    private int _c1Seen;
    private readonly FloatBuffer[] _fin;        // 7 buffers, each time-major [T, 320]
    private readonly int[] _finLen;
    private readonly FloatBuffer[] _encFinK;    // 6 layers, cached K projections for finalized fin[l] frames
    private readonly FloatBuffer[] _encFinV;    // 6 layers, cached V projections for finalized fin[l] frames
    private readonly int[] _encFinKVLen;
    private readonly HeadKV[] _cross;           // 6 decoder layers (reused zero-CoW across steps)
    private readonly HeadKV[] _decCache;        // 6 decoder layers (reused across steps)
    private readonly List<int> _hyp = new();
    private readonly List<float> _probs = new();
    private readonly List<int> _guessToks = new();
    private readonly List<float> _guessProbs = new();

    public EarlybirdStream(
        EarlybirdModel model,
        int guessWords = 2,
        double tokPerSecond = 6.5,
        double minSeconds = 0.24)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _nGuess = guessWords;
        _tokPerSecond = tokPerSecond;
        _minSeconds = minSeconds;

        _fin = new FloatBuffer[7];
        _finLen = new int[7];
        for (int i = 0; i < 7; i++)
        {
            _fin[i] = new FloatBuffer();
        }

        _encFinK = new FloatBuffer[EarlybirdModel.NumLayers];
        _encFinV = new FloatBuffer[EarlybirdModel.NumLayers];
        _encFinKVLen = new int[EarlybirdModel.NumLayers];
        _cross = new HeadKV[EarlybirdModel.NumLayers];
        _decCache = new HeadKV[EarlybirdModel.NumLayers];
        for (int i = 0; i < EarlybirdModel.NumLayers; i++)
        {
            _encFinK[i] = new FloatBuffer();
            _encFinV[i] = new FloatBuffer();
            _cross[i] = new HeadKV(EarlybirdModel.NumHeads);
            _decCache[i] = new HeadKV(EarlybirdModel.NumHeads);
        }

        EnsureRoPE(256);
        Reset();
    }

    public double DurationSeconds => (double)_nSamples / EarlybirdModel.SampleRate;

    /// <summary>
    /// Configures lightweight dormant-only logit bias for the given wake phrase (<c>null</c> disables).
    /// </summary>
    public void SetDormantWakeBias(string? phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase))
        {
            _dormantWakeTokenIds = Array.Empty<int>();
            return;
        }
        SetDormantWakeBias(_model.Tokenizer.WakeBiasTokenIds(phrase));
    }

    public void SetDormantWakeBias(IReadOnlyList<int> tokenIds)
    {
        if (tokenIds is null || tokenIds.Count == 0)
        {
            _dormantWakeTokenIds = Array.Empty<int>();
            return;
        }
        int vocab = _model.VocabSize;
        var filtered = new List<int>(tokenIds.Count);
        for (int i = 0; i < tokenIds.Count; i++)
        {
            int id = tokenIds[i];
            if (id > 2 && id < vocab) filtered.Add(id);
        }
        _dormantWakeTokenIds = filtered.Count == 0 ? Array.Empty<int>() : filtered.ToArray();
    }

    internal void SetDormantWakeBiasEnabled(bool enabled)
    {
        _dormantWakeBiasEnabled = enabled;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ApplyDormantWakeBias(float[] logits, int rowOffset)
    {
        if (!_dormantWakeBiasEnabled || _dormantWakeTokenIds.Length == 0) return;
        int vocab = _model.VocabSize;
        int[] ids = _dormantWakeTokenIds;
        for (int i = 0; i < ids.Length; i++)
        {
            int id = ids[i];
            if (id < vocab) logits[rowOffset + id] += DormantWakeLogitBias;
        }
    }

    /// <summary>
    /// Current lookahead guess words emitted after EOS on the most recent step.
    /// </summary>
    public IReadOnlyList<EarlybirdWord> LookaheadGuess =>
        _model.Tokenizer.DecodeWordsWithConfidences(_guessToks, _guessProbs);

    public void Reset()
    {
        _nSamples = 0;
        _voicedSamples = 0;
        _silenceSinceVoiced = 0;
        _utterancePeak = 0f;
        _buf.Clear();
        _rem.Clear();
        _c0 = Array.Empty<float>();
        _c0Len = 0;
        _c0Seen = 0;
        _c1 = Array.Empty<float>();
        _c1Len = 0;
        _c1Seen = 0;

        const int MaxRetainedFrames = 256;
        const int MaxRetainedHidden = MaxRetainedFrames * EarlybirdModel.HiddenSize;
        for (int i = 0; i < 7; i++)
        {
            _fin[i].ClearAndShrink(MaxRetainedHidden);
            _finLen[i] = 0;
        }

        for (int i = 0; i < EarlybirdModel.NumLayers; i++)
        {
            _encFinK[i].ClearAndShrink(MaxRetainedHidden);
            _encFinV[i].ClearAndShrink(MaxRetainedHidden);
            _encFinKVLen[i] = 0;
            _cross[i].ResetAndShrink(MaxRetainedFrames, EarlybirdModel.HeadDim);
            _decCache[i].ResetAndShrink(MaxRetainedFrames, EarlybirdModel.HeadDim);
        }

        _hyp.Clear();
        _probs.Clear();
        _guessToks.Clear();
        _guessProbs.Clear();
    }

    /// <summary>
    /// Feed 16 kHz mono Float32 samples; emits one <see cref="EarlybirdUpdate"/> per completed 80 ms step.
    /// </summary>
    public IReadOnlyList<EarlybirdUpdate> Feed(ReadOnlySpan<float> samples, bool includeGuess = true)
    {
        if (samples.IsEmpty)
        {
            return Array.Empty<EarlybirdUpdate>();
        }

        _buf.Append(samples);
        List<EarlybirdUpdate>? updates = null;
        const int step = EarlybirdModel.StepSamples;
        int consumed = 0;

        while (_buf.Count - consumed >= step)
        {
            ReadOnlySpan<float> chunk = _buf.AsSpan(consumed, step);
            consumed += step;
            bool isLastStep = (_buf.Count - consumed) < step;
            StepRaw(chunk, includeGuess: includeGuess && isLastStep);
            updates ??= new List<EarlybirdUpdate>(1);
            updates.Add(CurrentUpdate());
        }

        if (consumed > 0)
        {
            _buf.RemovePrefix(consumed);
        }

        return updates ?? (IReadOnlyList<EarlybirdUpdate>)Array.Empty<EarlybirdUpdate>();
    }

    /// <summary>
    /// Feed a multi-step onset pre-roll burst in one batched encode + single decode pass.
    /// </summary>
    public EarlybirdUpdate? FeedBatch(ReadOnlySpan<float> samples, bool includeGuess = true)
    {
        if (samples.IsEmpty)
        {
            return null;
        }

        _buf.Append(samples);
        const int step = EarlybirdModel.StepSamples;
        int fullSteps = _buf.Count / step;
        if (fullSteps <= 0)
        {
            return null;
        }

        int consumed = fullSteps * step;
        StepRaw(_buf.AsSpan(0, consumed), includeGuess: includeGuess);
        _buf.RemovePrefix(consumed);
        return CurrentUpdate();
    }

    /// <summary>
    /// Decode any remaining samples (&lt; 80 ms), flush the encoder's provisional lookahead tail,
    /// and return the final <see cref="EarlybirdUpdate"/> (skips guess decoding).
    /// </summary>
    public EarlybirdUpdate Finish()
    {
        if (_buf.Count > 0)
        {
            StepRaw(_buf.AsSpan(0, _buf.Count), includeGuess: false);
            _buf.Clear();
        }

        FlushEncoderTailAndDecode();
        _guessToks.Clear();
        _guessProbs.Clear();
        return CurrentUpdate();
    }

    private void FlushEncoderTailAndDecode()
    {
        if (_nSamples <= 0) return;
        var zeros = new float[TailFlushSamples];
        (float[] embedded, int embLen) = Embed(zeros);
        if (embLen <= 0) return;
        (int nFin, float[] prov, int provLen) = Encode(embedded, embLen);
        const int d = EarlybirdModel.HiddenSize;
        int finAllLen = _finLen[6];
        if (nFin > 0)
        {
            int startFrame = finAllLen - nFin;
            AppendCrossKVInPlace(_fin[6].AsSpan(startFrame * d, nFin * d), nFin, startFrame);
        }

        if (!HasSpeechEnergy()) return;
        int savedCrossLen = _cross[0].Len;
        try
        {
            if (provLen > 0) AppendCrossKVInPlace(prov.AsSpan(0, provLen * d), provLen, finAllLen);
            double t = (double)_nSamples / EarlybirdModel.SampleRate;
            int maxNew = Math.Max(_hyp.Count + 2, (int)(t * _tokPerSecond) + 8);
            if (maxNew < 1) maxNew = 1;
            Decode(maxNew, includeGuess: false);
        }
        finally
        {
            if (provLen > 0)
            {
                for (int i = 0; i < EarlybirdModel.NumLayers; i++)
                {
                    _cross[i].Trim(savedCrossLen);
                }
            }
        }
    }

    private bool HasSpeechEnergy() =>
        _utterancePeak >= SpeechPeakFloor &&
        _voicedSamples >= EarlybirdModel.SampleRate / 10 &&
        _silenceSinceVoiced <= MaxTrailingSilenceSamples;

    public EarlybirdUpdate CurrentUpdate()
    {
        double roundedTime = Math.Round(
            (double)_nSamples / EarlybirdModel.SampleRate * 1000.0,
            MidpointRounding.AwayFromZero) / 1000.0;

        IReadOnlyList<EarlybirdWord> rawWords = _model.Tokenizer.DecodeWordsWithConfidences(_hyp, _probs);
        IReadOnlyList<EarlybirdWord> words = EarlybirdTranscript.DeduplicateWords(rawWords);
        string text = words.Count > 0
            ? EarlybirdTranscript.JoinWords(words)
            : EarlybirdTranscript.CollapseImmediateRepeats(_model.Tokenizer.DecodeTokens(_hyp));
        IReadOnlyList<EarlybirdWord> rawGuess = _model.Tokenizer.DecodeWordsWithConfidences(_guessToks, _guessProbs);
        IReadOnlyList<EarlybirdWord> guess = EarlybirdTranscript.DeduplicateWords(rawGuess);

        return new EarlybirdUpdate(roundedTime, text, words, guess);
    }

    // MARK: - Core Step

    internal void StepRaw(ReadOnlySpan<float> chunk, bool includeGuess = true)
    {
        _guessToks.Clear();
        _guessProbs.Clear();
        float stepPeak = 0f;
        double sumSq = 0;
        for (int i = 0; i < chunk.Length; i++)
        {
            float v = chunk[i];
            if (!float.IsFinite(v)) continue;
            float a = MathF.Abs(v);
            if (a > stepPeak) stepPeak = a;
            sumSq += (double)v * v;
        }

        float stepRms = chunk.Length > 0 ? (float)Math.Sqrt(sumSq / chunk.Length) : 0f;
        if (stepPeak > _utterancePeak) _utterancePeak = stepPeak;
        if (stepRms >= SpeechRmsFloor && stepPeak >= SpeechPeakFloor * 0.5f)
        {
            _voicedSamples += chunk.Length;
            _silenceSinceVoiced = 0;
        }
        else
        {
            _silenceSinceVoiced += chunk.Length;
        }
        _nSamples += chunk.Length;
        (float[] embedded, int embLen) = Embed(chunk);
        (int nFin, float[] prov, int provLen) = Encode(embedded, embLen);
        int finAllLen = _finLen[6];
        const int d = EarlybirdModel.HiddenSize;

        if (nFin > 0)
        {
            int startFrame = finAllLen - nFin;
            AppendCrossKVInPlace(_fin[6].AsSpan(startFrame * d, nFin * d), nFin, startFrame);
        }

        double t = (double)_nSamples / EarlybirdModel.SampleRate;
        if (t < _minSeconds || (finAllLen + provLen) == 0 || !HasSpeechEnergy())
        {
            return;
        }

        int savedCrossLen = _cross[0].Len;
        try
        {
            if (provLen > 0)
            {
                AppendCrossKVInPlace(prov.AsSpan(0, provLen * d), provLen, finAllLen);
            }

            int maxNew = (int)(t * _tokPerSecond) + 4;
            Decode(maxNew, includeGuess);
        }
        finally
        {
            if (provLen > 0)
            {
                for (int i = 0; i < EarlybirdModel.NumLayers; i++)
                {
                    _cross[i].Trim(savedCrossLen);
                }
            }
        }
    }

    // MARK: - Audio Frontend (CMVN -> asinh -> linear+SiLU -> causal conv1+SiLU -> causal conv2)

    private (float[] Frames, int Count) Embed(ReadOnlySpan<float> chunk)
    {
        const int frameLen = EarlybirdModel.FrameLen;
        const int d = EarlybirdModel.HiddenSize;

        _rem.Append(chunk);
        int n = _rem.Count / frameLen;
        if (n == 0)
        {
            return (Array.Empty<float>(), 0);
        }

        var feats = new float[n * frameLen];
        EarlybirdMath.ApplyFrameCmvnAndAsinh(_rem.AsSpan(0, n * frameLen), n, frameLen, _model.CompK, feats, 1e-6f);
        _rem.RemovePrefix(n * frameLen);

        // Linear [n, 80] -> [n, 320] + SiLU
        float[] h = EarlybirdMath.LinearPacked(feats, n, frameLen, _model.EmbedLinear, null, _workspace);
        EarlybirdMath.SiluInPlace(h);

        // Causal conv1 (320 -> 640, k=5, s=2) + SiLU
        var r1 = EarlybirdMath.CausalConv1D(
            _model.Conv1Weight,
            _model.Conv1Bias,
            d,
            2 * d,
            5,
            2,
            _c0,
            _c0Len,
            _c0Seen,
            h,
            n,
            _workspace);
        _c0 = r1.NextBuf;
        _c0Len = r1.NextBufLen;
        _c0Seen = r1.NextSeen;
        if (r1.OutLen == 0)
        {
            return (Array.Empty<float>(), 0);
        }

        EarlybirdMath.SiluInPlace(r1.Output);

        // Causal conv2 (640 -> 320, k=5, s=2)
        var r2 = EarlybirdMath.CausalConv1D(
            _model.Conv2Weight,
            _model.Conv2Bias,
            2 * d,
            d,
            5,
            2,
            _c1,
            _c1Len,
            _c1Seen,
            r1.Output,
            r1.OutLen,
            _workspace);
        _c1 = r2.NextBuf;
        _c1Len = r2.NextBufLen;
        _c1Seen = r2.NextSeen;
        return (r2.Output, r2.OutLen);
    }

    private (float[] Frames, int Count) PadFrames()
    {
        const int d = EarlybirdModel.HiddenSize;
        const int k1 = 5;
        const int s1 = 2;

        int i0 = (_c0Seen + s1 - 1) / s1;
        int i1 = (_c0Seen + k1 - 2) / s1 + 1;
        if (_c0Seen == 0 || i1 <= i0)
        {
            return (Array.Empty<float>(), 0);
        }

        int need1 = Math.Max(0, s1 * (i1 - 1) + 1 - _c0Seen);
        float[] zeros1 = need1 > 0 ? new float[need1 * d] : Array.Empty<float>();
        var r1 = EarlybirdMath.CausalConv1D(
            _model.Conv1Weight,
            _model.Conv1Bias,
            d,
            2 * d,
            k1,
            s1,
            _c0,
            _c0Len,
            _c0Seen,
            zeros1,
            need1,
            _workspace);

        EarlybirdMath.SiluInPlace(r1.Output);

        const int k2 = 5;
        const int s2 = 2;
        int n1 = _c1Seen + r1.OutLen;
        int j1 = (n1 + k2 - 2) / s2 + 1;
        int need2 = Math.Max(0, s2 * (j1 - 1) + 1 - n1);

        float[] y;
        if (need2 > 0)
        {
            int r1Elems = r1.OutLen * 2 * d;
            y = new float[(r1.OutLen + need2) * 2 * d];
            if (r1Elems > 0)
            {
                Array.Copy(r1.Output, y, r1Elems);
            }
        }
        else
        {
            y = r1.Output;
        }

        var r2 = EarlybirdMath.CausalConv1D(
            _model.Conv2Weight,
            _model.Conv2Bias,
            2 * d,
            d,
            k2,
            s2,
            _c1,
            _c1Len,
            _c1Seen,
            y,
            r1.OutLen + need2,
            _workspace);

        return (r2.Output, r2.OutLen);
    }

    // MARK: - Sliding-Window Streaming Encoder (Cached Finalized K/V + Baked Norm Gammas)

    private unsafe float[] RunEncoderLayer(
        int l,
        float[] xQ,
        int nq,
        int nFinIn,
        int done,
        int lo,
        int provLen,
        int back,
        int ahead)
    {
        if (nq <= 0)
        {
            return Array.Empty<float>();
        }

        EarlybirdEncoderLayerWeights layer = _model.EncoderLayers[l];
        const int d = EarlybirdModel.HiddenSize;
        const int H = EarlybirdModel.NumHeads;
        const int hd = EarlybirdModel.HeadDim;
        int sliceT = (nFinIn + provLen) - lo;
        int q0 = done - lo;

        float[] hQ = EarlybirdMath.ApplyLayerNorm(xQ, nq, d, layer.InputLnGammaBaked, unitOffset: 0.0f);
        float[] Q = EarlybirdMath.LinearPacked(hQ, nq, d, layer.QProj, null, _workspace);

        var K = new float[sliceT * d];
        var V = new float[sliceT * d];
        int finCount = Math.Max(0, nFinIn - lo);
        if (finCount > 0)
        {
            int copyElems = finCount * d;
            _encFinK[l].AsSpan(lo * d, copyElems).CopyTo(K.AsSpan(0, copyElems));
            _encFinV[l].AsSpan(lo * d, copyElems).CopyTo(V.AsSpan(0, copyElems));
        }

        if (provLen > 0)
        {
            int provInHQStart = Math.Max(0, nFinIn - done) * d;
            float[] hProv;
            if (provInHQStart == 0)
            {
                hProv = hQ;
            }
            else
            {
                int remElems = hQ.Length - provInHQStart;
                hProv = new float[remElems];
                Array.Copy(hQ, provInHQStart, hProv, 0, remElems);
            }

            float[] kProv = EarlybirdMath.LinearPacked(hProv, provLen, d, layer.KProj, null, _workspace);
            float[] vProv = EarlybirdMath.LinearPacked(hProv, provLen, d, layer.VProj, null, _workspace);
            int provElems = provLen * d;
            Array.Copy(kProv, 0, K, finCount * d, provElems);
            Array.Copy(vProv, 0, V, finCount * d, provElems);
        }

        float scale = 1.0f / MathF.Sqrt(hd);
        var attnOut = new float[nq * d];
        _workspace.EnsureScoresCapacity(sliceT);
        float[] scores = _workspace.Scores;

        fixed (float* qBase = Q)
        fixed (float* kBase = K)
        fixed (float* vBase = V)
        fixed (float* aBase = attnOut)
        fixed (float* scBase = scores)
        {
            for (int qi = 0; qi < nq; qi++)
            {
                int qGlobal = q0 + qi;
                int kStart = Math.Max(0, qGlobal - back + 1);
                int kEnd = Math.Min(sliceT, qGlobal + ahead + 1);
                int winLen = kEnd - kStart;
                if (winLen <= 0)
                {
                    continue;
                }

                int rowOff = qi * d;
                for (int head = 0; head < H; head++)
                {
                    int hOff = head * hd;
                    float* qPtr = qBase + rowOff + hOff;

                    for (int idx = 0; idx < winLen; idx++)
                    {
                        int ki = kStart + idx;
                        scBase[idx] = EarlybirdMath.DotPtr(qPtr, kBase + ki * d + hOff, hd) * scale;
                    }

                    EarlybirdMath.SoftmaxInPlace(new Span<float>(scBase, winLen));
                    float* oPtr = aBase + rowOff + hOff;
                    for (int idx = 0; idx < winLen; idx++)
                    {
                        float w = scBase[idx];
                        if (w == 0.0f) continue;
                        int ki = kStart + idx;
                        EarlybirdMath.AxpyInPlacePtr(oPtr, w, vBase + ki * d + hOff, hd);
                    }
                }
            }
        }

        float[] proj = EarlybirdMath.LinearPacked(attnOut, nq, d, layer.OProj, null, _workspace);
        var y = new float[nq * d];
        EarlybirdMath.Add(xQ, proj, y);

        float[] mlpIn = EarlybirdMath.ApplyLayerNorm(y, nq, d, layer.PostAttnLnGammaBaked, unitOffset: 0.0f);
        float[] fc1 = EarlybirdMath.LinearPacked(mlpIn, nq, d, layer.Fc1Weight, layer.Fc1Bias, _workspace);
        EarlybirdMath.GeluInPlace(fc1);
        float[] fc2 = EarlybirdMath.LinearPacked(fc1, nq, EarlybirdModel.IntermediateSize, layer.Fc2Weight, layer.Fc2Bias, _workspace);
        EarlybirdMath.AddInPlace(y, fc2);
        return y;
    }

    private (int NNewFin, float[] Prov, int ProvLen) Encode(float[] newFrames, int newLen)
    {
        const int d = EarlybirdModel.HiddenSize;
        if (newLen > 0)
        {
            _fin[0].Append(newFrames.AsSpan(0, newLen * d));
            _finLen[0] += newLen;
        }

        (float[] prov, int provLen) = PadFrames();
        int nNewFin = 0;

        for (int l = 0; l < EarlybirdModel.NumLayers; l++)
        {
            int nFinIn = _finLen[l];
            if (nFinIn > _encFinKVLen[l])
            {
                int oldKV = _encFinKVLen[l];
                int addKV = nFinIn - oldKV;
                EarlybirdEncoderLayerWeights layer = _model.EncoderLayers[l];
                float[] hAdd = EarlybirdMath.ApplyLayerNorm(
                    _fin[l].AsSpan(oldKV * d, addKV * d),
                    addKV,
                    d,
                    layer.InputLnGammaBaked,
                    unitOffset: 0.0f);
                float[] kAdd = EarlybirdMath.LinearPacked(hAdd, addKV, d, layer.KProj, null, _workspace);
                float[] vAdd = EarlybirdMath.LinearPacked(hAdd, addKV, d, layer.VProj, null, _workspace);
                _encFinK[l].Append(kAdd);
                _encFinV[l].Append(vAdd);
                _encFinKVLen[l] = nFinIn;
            }

            int done = _finLen[l + 1];
            int totalT = nFinIn + provLen;
            if (totalT <= done)
            {
                nNewFin = 0;
                prov = Array.Empty<float>();
                provLen = 0;
                continue;
            }

            int back = _model.EncoderBackArray[l];
            int ahead = _model.EncoderAheadArray[l];
            int lo = Math.Max(0, done - (back - 1));
            int nq = totalT - done;

            var xQ = new float[nq * d];
            if (done < nFinIn)
            {
                int finElems = (nFinIn - done) * d;
                _fin[l].AsSpan(done * d, finElems).CopyTo(xQ.AsSpan(0, finElems));
                if (provLen > 0)
                {
                    prov.AsSpan(0, provLen * d).CopyTo(xQ.AsSpan(finElems, provLen * d));
                }
            }
            else
            {
                int provStart = done - nFinIn;
                if (provStart < provLen)
                {
                    int takeElems = (provLen - provStart) * d;
                    prov.AsSpan(provStart * d, takeElems).CopyTo(xQ.AsSpan(0, takeElems));
                }
            }

            float[] y = RunEncoderLayer(l, xQ, nq, nFinIn, done, lo, provLen, back, ahead);
            int yFrames = totalT - done;
            nNewFin = Math.Min(yFrames, Math.Max(0, nFinIn - ahead - done));
            if (nNewFin > 0)
            {
                _fin[l + 1].Append(y.AsSpan(0, nNewFin * d));
                _finLen[l + 1] += nNewFin;
            }

            int remFrames = yFrames - nNewFin;
            if (remFrames > 0)
            {
                int remElems = remFrames * d;
                prov = new float[remElems];
                Array.Copy(y, nNewFin * d, prov, 0, remElems);
                provLen = remFrames;
            }
            else
            {
                prov = Array.Empty<float>();
                provLen = 0;
            }
        }

        return (nNewFin, prov, provLen);
    }

    // MARK: - Encoder -> Decoder Cross-KV Adapter

    private void AppendCrossKVInPlace(ReadOnlySpan<float> x, int frames, int startPos)
    {
        if (frames <= 0)
        {
            return;
        }

        const int d = EarlybirdModel.HiddenSize;
        const int H = EarlybirdModel.NumHeads;
        const int hd = EarlybirdModel.HeadDim;

        float[] normed = EarlybirdMath.ApplyLayerNorm(x, frames, d, _model.EncoderFinalNormGammaBaked, unitOffset: 0.0f);
        float[] posEmb = _model.PosEmb;
        if (posEmb.Length >= d)
        {
            int maxIdx = Math.Max(0, _model.PosEmbFrames - 1);
            for (int t = 0; t < frames; t++)
            {
                int posIdx = Math.Min(Math.Max(0, startPos + t), maxIdx);
                if ((posIdx + 1) * d <= posEmb.Length)
                    EarlybirdMath.AddInPlace(normed.AsSpan(t * d, d), posEmb.AsSpan(posIdx * d, d));
            }
        }

        for (int i = 0; i < EarlybirdModel.NumLayers; i++)
        {
            EarlybirdDecoderLayerWeights layer = _model.DecoderLayers[i];
            float[] kFlat = EarlybirdMath.LinearPacked(normed, frames, d, layer.EncKProj, null, _workspace);
            float[] vFlat = EarlybirdMath.LinearPacked(normed, frames, d, layer.EncVProj, null, _workspace);
            _cross[i].AppendFlatProjected(kFlat, vFlat, frames, H, hd);
        }
    }

    // MARK: - Decoder + Parallel Check Greedy Decode + Gated Next-Word Guess

    private void EnsureRoPE(int maxPos)
    {
        if (_ropeCos.Count > maxPos)
        {
            return;
        }

        int target = Math.Max(maxPos + 32, _ropeCos.Count * 2);
        double[] invFreq = _model.RopeInvFreq;
        int pairs = invFreq.Length;
        _ropeCos.EnsureCapacity(target);
        _ropeSin.EnsureCapacity(target);

        for (int p = _ropeCos.Count; p < target; p++)
        {
            var cRow = new float[pairs];
            var sRow = new float[pairs];
            double fp = p;
            for (int k = 0; k < pairs; k++)
            {
                double angle = fp * invFreq[k];
                cRow[k] = (float)Math.Cos(angle);
                sRow[k] = (float)Math.Sin(angle);
            }

            _ropeCos.Add(cRow);
            _ropeSin.Add(sRow);
        }
    }

    private float[] RunDecoder(ReadOnlySpan<int> ids, int pos0)
    {
        int L = ids.Length;
        const int d = EarlybirdModel.HiddenSize;
        const int H = EarlybirdModel.NumHeads;
        const int hd = EarlybirdModel.HeadDim;
        const int rotaryPairs = EarlybirdModel.RotaryDim / 2;
        float scale = 1.0f / MathF.Sqrt(hd);

        EnsureRoPE(pos0 + L);

        var x = new float[L * d];
        int maxTokenId = _model.VocabSize - 1;
        for (int t = 0; t < L; t++)
        {
            int id = Math.Clamp(ids[t], 0, maxTokenId);
            _model.EmbedTokens.DequantizeRow(id, x.AsSpan(t * d, d));
        }

        for (int i = 0; i < EarlybirdModel.NumLayers; i++)
        {
            EarlybirdDecoderLayerWeights layer = _model.DecoderLayers[i];

            // 1. Causal Self-Attention with Interleaved Partial RoPE
            float[] h1 = EarlybirdMath.ApplyLayerNorm(x, L, d, layer.InputLnWeight, unitOffset: 0.0f);
            float[] Q = EarlybirdMath.LinearPacked(h1, L, d, layer.SelfQProj, null, _workspace);
            float[] K = EarlybirdMath.LinearPacked(h1, L, d, layer.SelfKProj, null, _workspace);
            float[] V = EarlybirdMath.LinearPacked(h1, L, d, layer.SelfVProj, null, _workspace);

            int pastLen = _decCache[i].Len;
            for (int t = 0; t < L; t++)
            {
                int pos = pos0 + t;
                float[] cRow = _ropeCos[pos];
                float[] sRow = _ropeSin[pos];
                int rowOff = t * d;
                for (int head = 0; head < H; head++)
                {
                    int off = rowOff + head * hd;
                    EarlybirdMath.ApplyInterleavedRoPE(Q, off, rotaryPairs, cRow, sRow);
                    EarlybirdMath.ApplyInterleavedRoPE(K, off, rotaryPairs, cRow, sRow);
                }
            }

            _decCache[i].AppendFlatProjected(K, V, L, H, hd);
            int totalK = _decCache[i].Len;

            var selfOut = new float[L * d];
            _workspace.EnsureScoresCapacity(totalK);
            ComputeCausalSelfAttention(Q, _decCache[i], selfOut, _workspace.Scores, L, pastLen, d, H, hd, scale);

            float[] selfProj = EarlybirdMath.LinearPacked(selfOut, L, d, layer.SelfOProj, null, _workspace);
            EarlybirdMath.AddInPlace(x, selfProj);

            // 2. Encoder-Decoder Cross-Attention
            float[] h2 = EarlybirdMath.ApplyLayerNorm(x, L, d, layer.PostAttnLnWeight, unitOffset: 0.0f);
            float[] Qc = EarlybirdMath.LinearPacked(h2, L, d, layer.EncQProj, null, _workspace);
            int encLen = _cross[i].Len;
            var crossOut = new float[L * d];
            if (encLen > 0)
            {
                _workspace.EnsureScoresCapacity(encLen);
                ComputeCrossAttention(Qc, _cross[i], crossOut, _workspace.Scores, L, encLen, d, H, hd, scale);
            }

            float[] crossProj = EarlybirdMath.LinearPacked(crossOut, L, d, layer.EncOProj, null, _workspace);
            EarlybirdMath.AddInPlace(x, crossProj);

            // 3. Gated SiLU MLP (val = 0..<1280, gate = 1280..<2560, silu(gate) * val)
            float[] h3 = EarlybirdMath.ApplyLayerNorm(x, L, d, layer.FinalLnWeight, unitOffset: 0.0f);
            float[] up = EarlybirdMath.LinearPacked(h3, L, d, layer.Fc1Weight, layer.Fc1Bias, _workspace);
            float[] gated = EarlybirdMath.ApplyDecoderGatedSiLU(up, L, EarlybirdModel.IntermediateSize);
            float[] down = EarlybirdMath.LinearPacked(gated, L, EarlybirdModel.IntermediateSize, layer.Fc2Weight, layer.Fc2Bias, _workspace);
            EarlybirdMath.AddInPlace(x, down);
        }

        float[] normed = EarlybirdMath.ApplyLayerNorm(x, L, d, _model.DecoderNormWeight, unitOffset: 0.0f);
        // Tied output projection (proj_out.weight == embed_tokens.weight)
        return EarlybirdMath.LinearPacked(normed, L, d, _model.EmbedTokens, null, _workspace);
    }

    private static unsafe void ComputeCausalSelfAttention(
        float[] Q,
        HeadKV cache,
        float[] output,
        float[] scores,
        int L,
        int pastLen,
        int d,
        int H,
        int hd,
        float scale)
    {
        fixed (float* qBase = Q)
        fixed (float* oBase = output)
        fixed (float* scBase = scores)
        {
            for (int head = 0; head < H; head++)
            {
                int hOff = head * hd;
                fixed (float* hkPtr = cache.K[head])
                fixed (float* hvPtr = cache.V[head])
                {
                    for (int qi = 0; qi < L; qi++)
                    {
                        int validK = pastLen + qi + 1;
                        float* qPtr = qBase + qi * d + hOff;

                        for (int ki = 0; ki < validK; ki++)
                        {
                            scBase[ki] = EarlybirdMath.DotPtr(hkPtr + ki * hd, qPtr, hd) * scale;
                        }

                        EarlybirdMath.SoftmaxInPlace(new Span<float>(scBase, validK));
                        float* oPtr = oBase + qi * d + hOff;
                        for (int ki = 0; ki < validK; ki++)
                        {
                            float w = scBase[ki];
                            if (w == 0.0f) continue;
                            EarlybirdMath.AxpyInPlacePtr(oPtr, w, hvPtr + ki * hd, hd);
                        }
                    }
                }
            }
        }
    }

    private static unsafe void ComputeCrossAttention(
        float[] Qc,
        HeadKV cross,
        float[] output,
        float[] scores,
        int L,
        int encLen,
        int d,
        int H,
        int hd,
        float scale)
    {
        fixed (float* qBase = Qc)
        fixed (float* oBase = output)
        fixed (float* scBase = scores)
        {
            for (int head = 0; head < H; head++)
            {
                int hOff = head * hd;
                fixed (float* ekPtr = cross.K[head])
                fixed (float* evPtr = cross.V[head])
                {
                    for (int qi = 0; qi < L; qi++)
                    {
                        float* qPtr = qBase + qi * d + hOff;

                        for (int ki = 0; ki < encLen; ki++)
                        {
                            scBase[ki] = EarlybirdMath.DotPtr(ekPtr + ki * hd, qPtr, hd) * scale;
                        }

                        EarlybirdMath.SoftmaxInPlace(new Span<float>(scBase, encLen));
                        float* oPtr = oBase + qi * d + hOff;
                        for (int ki = 0; ki < encLen; ki++)
                        {
                            float w = scBase[ki];
                            if (w == 0.0f) continue;
                            EarlybirdMath.AxpyInPlacePtr(oPtr, w, evPtr + ki * hd, hd);
                        }
                    }
                }
            }
        }
    }

    private void Decode(int maxNew, bool includeGuess)
    {
        int prevLen = _hyp.Count;
        int V = _model.VocabSize;
        for (int i = 0; i < EarlybirdModel.NumLayers; i++)
        {
            _decCache[i].Reset();
        }

        // Check all prior hypothesis tokens in one batched parallel pass
        var inputIds = new int[1 + prevLen];
        inputIds[0] = EarlybirdModel.BosTokenId;
        for (int i = 0; i < prevLen; i++)
        {
            inputIds[i + 1] = _hyp[i];
        }

        float[] logits = RunDecoder(inputIds, pos0: 0);

        int keep = 0;
        int lastBiasedRow = -1;
        (int Token, float Prob)? mismatchedChoice = null;
        var keptProbs = new List<float>(prevLen);
        while (keep < prevLen && keep < maxNew)
        {
            ApplyDormantWakeBias(logits, keep * V);
            lastBiasedRow = keep;
            (int bestTok, float prob) = EarlybirdMath.ArgmaxAndProb(logits, keep * V, V, _workspace);
            if (bestTok != _hyp[keep])
            {
                mismatchedChoice = (bestTok, prob);
                break;
            }

            keptProbs.Add(prob);
            keep++;
        }

        var toks = new List<int>(keep + 8);
        for (int i = 0; i < keep; i++)
        {
            toks.Add(_hyp[i]);
        }

        List<float> tokProbs = keptProbs;
        for (int i = 0; i < EarlybirdModel.NumLayers; i++)
        {
            _decCache[i].Trim(keep + 1);
        }

        if (toks.Count < maxNew)
        {
            (int Token, float Prob) nextChoice;
            if (mismatchedChoice.HasValue)
            {
                nextChoice = mismatchedChoice.Value;
            }
            else
            {
                if (lastBiasedRow < keep)
                {
                    ApplyDormantWakeBias(logits, keep * V);
                }
                nextChoice = EarlybirdMath.ArgmaxAndProb(logits, keep * V, V, _workspace);
            }
            Span<int> singleTok = stackalloc int[1];
            while (toks.Count < maxNew)
            {
                int t = nextChoice.Token;
                if (t == EarlybirdModel.EosTokenId)
                {
                    break;
                }

                toks.Add(t);
                tokProbs.Add(nextChoice.Prob);
                if (toks.Count >= maxNew)
                {
                    break;
                }

                singleTok[0] = t;
                float[] stepLogits = RunDecoder(singleTok, pos0: toks.Count);
                ApplyDormantWakeBias(stepLogits, 0);
                nextChoice = EarlybirdMath.ArgmaxAndProb(stepLogits, 0, V, _workspace);
            }
        }

        _hyp.Clear();
        _hyp.AddRange(toks);
        _probs.Clear();
        _probs.AddRange(tokProbs);
        _guessToks.Clear();
        _guessProbs.Clear();

        if (includeGuess && _nGuess > 0 && toks.Count < maxNew)
        {
            DecodeGuess(toks.Count + 1);
        }
    }

    private void DecodeGuess(int startPos)
    {
        int words = 0;
        int t = EarlybirdModel.EosTokenId;
        int pos = startPos;
        int V = _model.VocabSize;
        int maxSteps = 4 * _nGuess + 2;
        Span<int> singleTok = stackalloc int[1];

        for (int step = 0; step < maxSteps; step++)
        {
            singleTok[0] = t;
            float[] stepLogits = RunDecoder(singleTok, pos0: pos);
            pos++;
            (int Token, float Prob) choice = EarlybirdMath.ArgmaxAndProb(stepLogits, 0, V, _workspace);
            t = choice.Token;
            if (t == EarlybirdModel.EosTokenId)
            {
                break;
            }

            if (_model.Tokenizer.IsStart(t))
            {
                words++;
                if (words > _nGuess)
                {
                    break;
                }
            }

            _guessToks.Add(t);
            _guessProbs.Add(choice.Prob);
        }
    }
}
