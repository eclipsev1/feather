using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Zero-VRAM, zero-Python semantic UIA shortlister and intent matcher backed by fine-tuned Kinglet Gate
/// (all-MiniLM-L6-v2 bi-encoder, 90.4 MB FP32 ONNX, ~1.6 ms CPU/query) via bundled onnxruntime.dll API v23.
/// Always fails open if model or runtime is absent.
/// </summary>
internal static unsafe class SemanticGate
{
    const string ModelFile = "kinglet-gate.onnx";
    const string VocabFile = "kinglet-vocab.txt";
    const uint OrtApiVersion = 23;
    const int MaxLen = 40;
    const int ClsId = 101;
    const int SepId = 102;
    const int UnkId = 100;
    const int Dim = 384;
    const int MaxInputChars = 2048;

    // Exact ORT API v1.28.2 slots (same table verified in SmartTurnGate.cs).
    const int SlotGetErrorMessage = 2;
    const int SlotCreateEnv = 3;
    const int SlotCreateSession = 7;
    const int SlotRun = 9;
    const int SlotCreateSessionOptions = 10;
    const int SlotSetSessionGraphOpt = 23;
    const int SlotSetIntraOpNumThreads = 24;
    const int SlotCreateTensorWithData = 49;
    const int SlotGetTensorMutableData = 51;
    const int SlotCreateCpuMemoryInfo = 69;
    const int SlotReleaseEnv = 92;
    const int SlotReleaseStatus = 93;
    const int SlotReleaseMemoryInfo = 94;
    const int SlotReleaseSession = 95;
    const int SlotReleaseValue = 96;
    const int SlotReleaseSessionOptions = 100;

    [StructLayout(LayoutKind.Sequential)]
    struct OrtApiBase
    {
        public delegate* unmanaged[Stdcall]<uint, IntPtr> GetApi;
        public delegate* unmanaged[Stdcall]<IntPtr> GetVersionString;
    }

    sealed class EmbEntry
    {
        public string Key = "";
        public float[] Vec;
        public LinkedListNode<EmbEntry> Node;
    }

    sealed class ScoredComparer : IComparer<(UiaBridge.ElementInfo el, float score, int idx)>
    {
        public static readonly ScoredComparer Instance = new();

        public int Compare((UiaBridge.ElementInfo el, float score, int idx) x, (UiaBridge.ElementInfo el, float score, int idx) y)
        {
            int c = y.score.CompareTo(x.score);
            return c != 0 ? c : x.idx.CompareTo(y.idx);
        }
    }

    // InitGate guards one-time ORT/model initialization.
    // CacheGate guards the LRU embedding cache only (never held across ORT Run).
    // RunGate serializes inference on the shared ORT session.
    static readonly object InitGate = new();
    static readonly object CacheGate = new();
    static readonly object RunGate = new();
    static volatile bool initSettled;
    static volatile bool ready;
    static volatile bool disabled;
    static IntPtr ortLib, env, sessionOpts, session, cpuMem;
    static IntPtr* api;
    static Dictionary<string, int> vocab;
    static Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> vocabLookup;
    static int maxVocabTokenLen;
    // Pinned id/mask staging buffer shared by cached per-sequence-length input tensors.
    // RunGate serializes inference, so one buffer safely backs every cached tensor.
    static GCHandle inputPin;
    static long[] inputBuf;
    static readonly IntPtr[] InputIdTensors = new IntPtr[MaxLen + 1];
    static readonly IntPtr[] InputMaskTensors = new IntPtr[MaxLen + 1];
    static readonly byte[] InIdsName = Encoding.ASCII.GetBytes("input_ids\0");
    static readonly byte[] InMaskName = Encoding.ASCII.GetBytes("attention_mask\0");
    static readonly byte[] OutName = Encoding.ASCII.GetBytes("embedding\0");
    static readonly Dictionary<string, EmbEntry> EmbCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, EmbEntry>.AlternateLookup<ReadOnlySpan<char>> EmbLookup = EmbCache.GetAlternateLookup<ReadOnlySpan<char>>();
    static readonly LinkedList<EmbEntry> EmbLru = new();
    static readonly Regex WordRx = new(@"[a-z0-9]{3,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        { "the", "and", "for", "with", "that", "this", "from", "into", "click", "tap", "press", "button", "link", "tab", "icon", "please" };
    const int MaxCacheEntries = 512;

    internal static bool IsAvailable
    {
        get
        {
            if (!initSettled) EnsureInit();
            return ready && !disabled;
        }
    }

    static string FindAudioAsset(string fileName)
    {
        try
        {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                string candidate = Path.GetFullPath(Path.Combine(dir, "models", "audio", fileName));
                if (File.Exists(candidate) && new FileInfo(candidate).Length > 0) return candidate;
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        catch { }
        return null;
    }

    static int ResolveIntraOpThreads()
    {
        int cores = Math.Max(1, Environment.ProcessorCount);
        string raw = Environment.GetEnvironmentVariable("FEATHER_KINGLET_THREADS");
        if (int.TryParse(raw, out int requested)) return Math.Clamp(requested, 1, cores);
        return Math.Clamp(cores, 1, 4);
    }

    static string FindOrtDllPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "runtimes", "win-x64", "native", "onnxruntime.dll"),
            Path.Combine(baseDir, "onnxruntime.dll")
        ];
        foreach (string c in candidates)
            if (File.Exists(c)) return c;
        return "onnxruntime.dll";
    }

    static void EnsureInit()
    {
        if (initSettled) return;
        lock (InitGate)
        {
            if (initSettled) return;
            try
            {
                disabled = Environment.GetEnvironmentVariable("FEATHER_SEMANTIC_GATE") == "0";
                if (disabled) return;
                string modelPath = FindAudioAsset(ModelFile);
                string vocabPath = FindAudioAsset(VocabFile);
                if (modelPath == null || vocabPath == null) return;

                var lines = File.ReadAllLines(vocabPath, Encoding.UTF8);
                var loadedVocab = new Dictionary<string, int>(lines.Length, StringComparer.Ordinal);
                int maxTokenLen = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    string token = lines[i];
                    if (token.Length > 0 && !loadedVocab.ContainsKey(token))
                    {
                        loadedVocab[token] = i;
                        if (token.Length > maxTokenLen) maxTokenLen = token.Length;
                    }
                }
                vocab = loadedVocab;
                vocabLookup = loadedVocab.GetAlternateLookup<ReadOnlySpan<char>>();
                maxVocabTokenLen = maxTokenLen;

                if (!NativeLibrary.TryLoad(FindOrtDllPath(), out ortLib)) { ortLib = IntPtr.Zero; return; }
                IntPtr getBasePtr = NativeLibrary.GetExport(ortLib, "OrtGetApiBase");
                OrtApiBase* apiBase = ((delegate* unmanaged[Stdcall]<OrtApiBase*>)getBasePtr)();
                if (apiBase == null) throw new InvalidOperationException("OrtGetApiBase returned null");
                IntPtr apiPtr = apiBase->GetApi(OrtApiVersion);
                if (apiPtr == IntPtr.Zero) throw new InvalidOperationException($"ORT API v{OrtApiVersion} unavailable");
                api = (IntPtr*)apiPtr;

                fixed (byte* pName = Encoding.ASCII.GetBytes("feather_kg\0"))
                fixed (IntPtr* pEnv = &env)
                    Check(CreateEnv(3, pName, pEnv), "CreateEnv");
                fixed (IntPtr* pOpts = &sessionOpts)
                    Check(CreateSessionOptions(pOpts), "CreateSessionOptions");
                Check(SetSessionGraphOpt(sessionOpts, 99), "SetGraphOpt");
                Check(SetIntraOpNumThreads(sessionOpts, ResolveIntraOpThreads()), "SetIntraOp");
                fixed (char* pPath = modelPath)
                fixed (IntPtr* pSess = &session)
                    Check(CreateSession(env, pPath, sessionOpts, pSess), "CreateSession");
                fixed (IntPtr* pMem = &cpuMem)
                    Check(CreateCpuMemoryInfo(1, 0, pMem), "CreateCpuMemoryInfo");
                inputBuf = new long[2 * MaxLen];
                inputPin = GCHandle.Alloc(inputBuf, GCHandleType.Pinned);

                ready = true;
                Program.Log($"SemanticGate ready (Kinglet CPU, vocab={vocab.Count}) from {modelPath}");
            }
            catch (Exception ex)
            {
                Program.Log("SemanticGate init failed (fail-open): " + ex.Message);
                ready = false;
                CleanupLocked();
            }
            finally
            {
                initSettled = true;
            }
        }
    }

    static void CleanupLocked()
    {
        if (api != null)
        {
            for (int s = 1; s <= MaxLen; s++)
            {
                if (InputIdTensors[s] != IntPtr.Zero) { ReleaseValue(InputIdTensors[s]); InputIdTensors[s] = IntPtr.Zero; }
                if (InputMaskTensors[s] != IntPtr.Zero) { ReleaseValue(InputMaskTensors[s]); InputMaskTensors[s] = IntPtr.Zero; }
            }
            if (cpuMem != IntPtr.Zero) { ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseMemoryInfo])(cpuMem); cpuMem = IntPtr.Zero; }
            if (session != IntPtr.Zero) { ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseSession])(session); session = IntPtr.Zero; }
            if (sessionOpts != IntPtr.Zero) { ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseSessionOptions])(sessionOpts); sessionOpts = IntPtr.Zero; }
            if (env != IntPtr.Zero) { ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseEnv])(env); env = IntPtr.Zero; }
        }
        if (inputPin.IsAllocated) { inputPin.Free(); inputPin = default; }
        inputBuf = null;
        if (ortLib != IntPtr.Zero) { NativeLibrary.Free(ortLib); ortLib = IntPtr.Zero; }
        api = null;
    }

    static IntPtr CreateEnv(int logLevel, byte* logId, IntPtr* outEnv) => ((delegate* unmanaged[Stdcall]<int, byte*, IntPtr*, IntPtr>)api[SlotCreateEnv])(logLevel, logId, outEnv);
    static IntPtr CreateSessionOptions(IntPtr* outOpts) => ((delegate* unmanaged[Stdcall]<IntPtr*, IntPtr>)api[SlotCreateSessionOptions])(outOpts);
    static IntPtr SetSessionGraphOpt(IntPtr opts, int level) => ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr>)api[SlotSetSessionGraphOpt])(opts, level);
    static IntPtr SetIntraOpNumThreads(IntPtr opts, int threads) => ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr>)api[SlotSetIntraOpNumThreads])(opts, threads);
    static IntPtr CreateSession(IntPtr e, char* modelPath, IntPtr opts, IntPtr* outSess) => ((delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr, IntPtr*, IntPtr>)api[SlotCreateSession])(e, modelPath, opts, outSess);
    static IntPtr CreateCpuMemoryInfo(int allocType, int memType, IntPtr* outMem) => ((delegate* unmanaged[Stdcall]<int, int, IntPtr*, IntPtr>)api[SlotCreateCpuMemoryInfo])(allocType, memType, outMem);
    static IntPtr CreateTensorWithData(IntPtr mem, void* data, nuint byteLen, long* shape, nuint rank, int elemType, IntPtr* outTensor) => ((delegate* unmanaged[Stdcall]<IntPtr, void*, nuint, long*, nuint, int, IntPtr*, IntPtr>)api[SlotCreateTensorWithData])(mem, data, byteLen, shape, rank, elemType, outTensor);
    static IntPtr Run(IntPtr sess, IntPtr runOpts, byte** inNames, IntPtr* inVals, nuint inCount, byte** outNames, nuint outCount, IntPtr* outVals) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte**, IntPtr*, nuint, byte**, nuint, IntPtr*, IntPtr>)api[SlotRun])(sess, runOpts, inNames, inVals, inCount, outNames, outCount, outVals);
    static IntPtr GetTensorMutableData(IntPtr tensor, void** outData) => ((delegate* unmanaged[Stdcall]<IntPtr, void**, IntPtr>)api[SlotGetTensorMutableData])(tensor, outData);
    static byte* GetErrorMessage(IntPtr status) => ((delegate* unmanaged[Stdcall]<IntPtr, byte*>)api[SlotGetErrorMessage])(status);
    static void ReleaseStatus(IntPtr s) => ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseStatus])(s);
    static void ReleaseValue(IntPtr v) => ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseValue])(v);

    static void Check(IntPtr status, string op)
    {
        if (status == IntPtr.Zero) return;
        string msg = Marshal.PtrToStringUTF8((IntPtr)GetErrorMessage(status)) ?? "ORT error";
        ReleaseStatus(status);
        throw new InvalidOperationException($"{op}: {msg}");
    }

    // WordPiece tokenizer writing directly into a caller span: no List/string allocations per token.
    static int Tokenize(string text, Span<int> ids) => Tokenize((text ?? string.Empty).AsSpan(), ids);

    static int Tokenize(ReadOnlySpan<char> text, Span<int> ids)
    {
        int count = 0;
        ids[count++] = ClsId;
        int textLen = Math.Min(text.Length, MaxInputChars);
        Span<char> stackLower = stackalloc char[256];
        Span<char> piece = stackalloc char[256];
        char[] rentedLower = null;
        Span<char> lower = stackLower.Slice(0, Math.Min(textLen, stackLower.Length));
        if (textLen > stackLower.Length)
        {
            rentedLower = ArrayPool<char>.Shared.Rent(textLen);
            lower = rentedLower.AsSpan(0, textLen);
        }
        try
        {
            for (int i = 0; i < textLen; i++)
            {
                char ch = text[i];
                if ((uint)(ch - 'A') <= 25) lower[i] = (char)(ch | 32);
                else if (ch < 128) lower[i] = ch;
                else lower[i] = char.ToLowerInvariant(ch);
            }
            var lookup = vocabLookup;
            int maxToken = maxVocabTokenLen > 0 ? maxVocabTokenLen : piece.Length;
            int pos = 0;
            while (pos < textLen && count < MaxLen - 1)
            {
                char c = lower[pos];
                int start = pos;
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                {
                    pos++;
                    while (pos < textLen)
                    {
                        char next = lower[pos];
                        if ((next >= 'a' && next <= 'z') || (next >= '0' && next <= '9')) pos++;
                        else break;
                    }
                }
                else
                {
                    if (char.IsWhiteSpace(c)) { pos++; continue; }
                    pos++;
                }
                ReadOnlySpan<char> word = lower.Slice(start, pos - start);
                int exact;
                if (word.Length <= maxToken && lookup.TryGetValue(word, out exact))
                {
                    ids[count++] = exact;
                    continue;
                }
                if (word.Length > piece.Length - 2)
                {
                    ids[count++] = UnkId;
                    continue;
                }
                int startSub = 0;
                int rollback = count;
                bool ok = true;
                bool full = false;
                while (startSub < word.Length)
                {
                    int offset = startSub == 0 ? 0 : 2;
                    int maxLen = startSub == 0 ? maxToken : maxToken - 2;
                    if (maxLen < 1) maxLen = 1;
                    if (maxLen > piece.Length - offset) maxLen = piece.Length - offset;
                    int end = startSub + maxLen;
                    if (end > word.Length) end = word.Length;
                    if (offset != 0) { piece[0] = '#'; piece[1] = '#'; }
                    int found = -1;
                    while (end > startSub)
                    {
                        int len = end - startSub;
                        word.Slice(startSub, len).CopyTo(piece.Slice(offset));
                        if (lookup.TryGetValue(piece.Slice(0, offset + len), out int sid)) { found = sid; break; }
                        end--;
                    }
                    if (found < 0) { ok = false; break; }
                    if (count >= MaxLen - 1) { full = true; break; }
                    ids[count++] = found;
                    startSub = end;
                }
                if (!ok)
                {
                    count = rollback;
                    if (count < MaxLen - 1) ids[count++] = UnkId;
                }
                else if (full) break;
            }
            if (count < MaxLen) ids[count++] = SepId;
            return count;
        }
        finally
        {
            if (rentedLower != null) ArrayPool<char>.Shared.Return(rentedLower);
        }
    }

    static void TouchLocked(EmbEntry entry)
    {
        if (entry.Node == null || entry.Node.List == null || entry.Node == EmbLru.First) return;
        EmbLru.Remove(entry.Node);
        EmbLru.AddFirst(entry.Node);
    }

    static void StoreLocked(string key, float[] vec)
    {
        if (EmbCache.TryGetValue(key, out EmbEntry existing))
        {
            existing.Vec = vec;
            TouchLocked(existing);
            return;
        }
        var entry = new EmbEntry { Key = key, Vec = vec };
        entry.Node = EmbLru.AddFirst(entry);
        EmbCache[key] = entry;
        // Smart eviction: drop the least-recently-used quarter in one pass instead of clearing half blindly.
        if (EmbCache.Count > MaxCacheEntries)
        {
            int drop = Math.Max(1, (EmbCache.Count - MaxCacheEntries) + (MaxCacheEntries / 4));
            while (drop-- > 0 && EmbLru.Last is { } tail)
            {
                EmbLru.RemoveLast();
                EmbCache.Remove(tail.Value.Key);
            }
        }
    }

    internal static float[] Embed(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !IsAvailable) return null;
        if (text.Length > MaxInputChars)
        {
            ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
            if (trimmed.IsEmpty) return null;
            if (trimmed.Length > MaxInputChars) trimmed = trimmed.Slice(0, MaxInputChars);
            return EmbedCore(null, trimmed);
        }
        string key = text.Trim();
        if (key.Length == 0) return null;
        return EmbedCore(key, key.AsSpan());
    }

    static float[] EmbedLabel(ReadOnlySpan<char> label)
    {
        ReadOnlySpan<char> trimmed = label.Trim();
        if (trimmed.IsEmpty) return null;
        if (trimmed.Length > MaxInputChars) trimmed = trimmed.Slice(0, MaxInputChars);
        if (!IsAvailable) return null;
        lock (CacheGate)
        {
            if (EmbLookup.TryGetValue(trimmed, out EmbEntry hit))
            {
                TouchLocked(hit);
                return hit.Vec;
            }
        }
        return EmbedCore(null, trimmed);
    }

    static void EnsureInputTensorsLocked(int seqLen)
    {
        if (InputIdTensors[seqLen] != IntPtr.Zero) return;
        long* shape = stackalloc long[2];
        shape[0] = 1;
        shape[1] = seqLen;
        long* idsPtr = (long*)inputPin.AddrOfPinnedObject();
        long* maskPtr = idsPtr + MaxLen;
        IntPtr tIds = IntPtr.Zero, tMask = IntPtr.Zero;
        try
        {
            Check(CreateTensorWithData(cpuMem, idsPtr, (nuint)(seqLen * sizeof(long)), shape, 2, 7 /* INT64 */, &tIds), "TensorIdsCached");
            Check(CreateTensorWithData(cpuMem, maskPtr, (nuint)(seqLen * sizeof(long)), shape, 2, 7 /* INT64 */, &tMask), "TensorMaskCached");
            InputIdTensors[seqLen] = tIds;
            InputMaskTensors[seqLen] = tMask;
        }
        catch
        {
            if (tMask != IntPtr.Zero) ReleaseValue(tMask);
            if (tIds != IntPtr.Zero) ReleaseValue(tIds);
            throw;
        }
    }

    static float[] EmbedCore(string key, ReadOnlySpan<char> keySpan)
    {
        lock (CacheGate)
        {
            if (EmbLookup.TryGetValue(keySpan, out EmbEntry hit))
            {
                TouchLocked(hit);
                return hit.Vec;
            }
        }
        // Serialize inference, then re-check the cache: a concurrent caller may have produced this key while we waited.
        lock (RunGate)
        {
            lock (CacheGate)
            {
                if (EmbLookup.TryGetValue(keySpan, out EmbEntry raced))
                {
                    TouchLocked(raced);
                    return raced.Vec;
                }
            }

            if (!inputPin.IsAllocated) return null;
            Span<int> tokIds = stackalloc int[MaxLen];
            int seqLen = Tokenize(keySpan, tokIds);
            if (seqLen <= 0 || seqLen > MaxLen) return null;

            IntPtr tOut = IntPtr.Zero;
            try
            {
                long* buf = (long*)inputPin.AddrOfPinnedObject();
                long* pIds = buf;
                long* pMask = buf + MaxLen;
                for (int i = 0; i < seqLen; i++) { pIds[i] = tokIds[i]; pMask[i] = 1L; }
                EnsureInputTensorsLocked(seqLen);
                IntPtr tIds = InputIdTensors[seqLen];
                IntPtr tMask = InputMaskTensors[seqLen];
                if (tIds == IntPtr.Zero || tMask == IntPtr.Zero) return null;
                fixed (byte* pIn0 = InIdsName)
                fixed (byte* pIn1 = InMaskName)
                fixed (byte* pOutN = OutName)
                {
                    byte** inNames = stackalloc byte*[2] { pIn0, pIn1 };
                    IntPtr* inVals = stackalloc IntPtr[2] { tIds, tMask };
                    byte** outNames = stackalloc byte*[1] { pOutN };
                    IntPtr* outVals = stackalloc IntPtr[1] { IntPtr.Zero };
                    Check(Run(session, IntPtr.Zero, inNames, inVals, 2, outNames, 1, outVals), "Run");
                    tOut = outVals[0];
                    void* dataPtr = null;
                    Check(GetTensorMutableData(tOut, &dataPtr), "GetData");
                    if (dataPtr == null) return null;
                    // Single pass copy + finite check + norm; uninitialized avoids zero-fill before overwrite.
                    var vec = GC.AllocateUninitializedArray<float>(Dim);
                    ReadOnlySpan<float> src = new(dataPtr, Dim);
                    float normSq = 0F;
                    for (int i = 0; i < Dim; i++)
                    {
                        float value = src[i];
                        if (!float.IsFinite(value)) return null;
                        vec[i] = value;
                        normSq += value * value;
                    }
                    if (!float.IsFinite(normSq)) return null;
                    if (normSq > 1e-12F && MathF.Abs(normSq - 1F) > 1e-3F)
                    {
                        float inv = 1F / MathF.Sqrt(normSq);
                        for (int i = 0; i < vec.Length; i++) vec[i] *= inv;
                    }
                    lock (CacheGate) StoreLocked(key ?? keySpan.ToString(), vec);
                    return vec;
                }
            }
            catch (Exception ex)
            {
                Program.Log("SemanticGate embed err: " + ex.Message);
                return null;
            }
            finally
            {
                if (tOut != IntPtr.Zero) ReleaseValue(tOut);
            }
        }
    }

    internal static float Cosine(float[] a, float[] b) =>
        a == null || b == null ? -1F : Cosine(a.AsSpan(), b.AsSpan());

    // Zero-alloc cosine (vectors from Embed are already unit-normalized, so this is a plain dot product).
    internal static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length) return -1F;
        int len = a.Length;
        int i = 0;
        float dot = 0F;
        fixed (float* pa = a)
        fixed (float* pb = b)
        {
            if (Fma.IsSupported && Avx.IsSupported)
            {
                Vector256<float> acc0 = Vector256<float>.Zero;
                Vector256<float> acc1 = Vector256<float>.Zero;
                Vector256<float> acc2 = Vector256<float>.Zero;
                Vector256<float> acc3 = Vector256<float>.Zero;
                for (; i + 32 <= len; i += 32)
                {
                    acc0 = Fma.MultiplyAdd(Avx.LoadVector256(pa + i), Avx.LoadVector256(pb + i), acc0);
                    acc1 = Fma.MultiplyAdd(Avx.LoadVector256(pa + i + 8), Avx.LoadVector256(pb + i + 8), acc1);
                    acc2 = Fma.MultiplyAdd(Avx.LoadVector256(pa + i + 16), Avx.LoadVector256(pb + i + 16), acc2);
                    acc3 = Fma.MultiplyAdd(Avx.LoadVector256(pa + i + 24), Avx.LoadVector256(pb + i + 24), acc3);
                }
                for (; i + 8 <= len; i += 8)
                    acc0 = Fma.MultiplyAdd(Avx.LoadVector256(pa + i), Avx.LoadVector256(pb + i), acc0);
                dot = Vector256.Sum((acc0 + acc1) + (acc2 + acc3));
            }
            else if (Vector.IsHardwareAccelerated && len >= Vector<float>.Count)
            {
                var acc = Vector<float>.Zero;
                int last = len - Vector<float>.Count;
                for (; i <= last; i += Vector<float>.Count)
                    acc += new Vector<float>(a.Slice(i)) * new Vector<float>(b.Slice(i));
                dot = Vector.Dot(acc, Vector<float>.One);
            }
        }
        for (; i < len; i++) dot += a[i] * b[i];
        return float.IsFinite(dot) ? dot : -1F;
    }

    internal static List<UiaBridge.ElementInfo> RankShortlist(string goal, List<UiaBridge.ElementInfo> elements, int topK)
    {
        if (elements == null || topK <= 0 || elements.Count <= topK || string.IsNullOrWhiteSpace(goal) || !IsAvailable)
            return elements;
        if (goal.Length > MaxInputChars) goal = goal.Substring(0, MaxInputChars);
        float[] q = Embed(goal);
        // Fail open: a transient embedding failure must not silently drop controls past topK.
        if (q == null) return elements;

        string goalTrimmed = goal.Trim();
        string goalLower = goalTrimmed.ToLowerInvariant();
        int wordCapacity = Math.Max(8, (goalLower.Length + 1) / 3 + 1);
        int[] wordBuf = ArrayPool<int>.Shared.Rent(wordCapacity * 2);
        try
        {
            int goalWordCount = 0;
            var stopLookup = StopWords.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (ValueMatch wm in WordRx.EnumerateMatches(goalLower))
            {
                ReadOnlySpan<char> wordSpan = goalLower.AsSpan(wm.Index, wm.Length);
                if (stopLookup.Contains(wordSpan)) continue;
                wordBuf[goalWordCount] = wm.Index;
                wordBuf[wordCapacity + goalWordCount] = wm.Length;
                goalWordCount++;
            }

            int n = elements.Count;
            var scored = ArrayPool<(UiaBridge.ElementInfo el, float score, int idx)>.Shared.Rent(n);
            try
            {
                Span<char> labelBuf = stackalloc char[256];
                for (int i = 0; i < n; i++)
                {
                    var el = elements[i];
                    if (el == null)
                    {
                        scored[i] = (null, float.NegativeInfinity, i);
                        continue;
                    }
                    string elName = el.Name ?? "";
                    string elType = el.Type ?? "";
                    float sim = 0F;
                    if (elName.Length != 0 || elType.Length != 0)
                    {
                        float[] ce;
                        bool needSpace = elName.Length != 0 && elType.Length != 0;
                        int labelLen = elName.Length + (needSpace ? 1 : 0) + elType.Length;
                        if (labelLen <= labelBuf.Length)
                        {
                            int p = 0;
                            if (elName.Length != 0)
                            {
                                elName.AsSpan().CopyTo(labelBuf);
                                p = elName.Length;
                            }
                            if (needSpace) labelBuf[p++] = ' ';
                            if (elType.Length != 0) elType.AsSpan().CopyTo(labelBuf.Slice(p));
                            ce = EmbedLabel(labelBuf.Slice(0, labelLen));
                        }
                        else
                        {
                            string label = elType.Length == 0 ? elName : elName.Length == 0 ? elType : elName + " " + elType;
                            ce = Embed(label);
                        }
                        if (ce != null) sim = Cosine(q, ce);
                    }
                    if (!float.IsFinite(sim)) sim = 0F;
                    if (elName.Length > 0)
                    {
                        if (string.Equals(elName, goalTrimmed, StringComparison.OrdinalIgnoreCase))
                        {
                            sim += 0.35F; // exact label match
                        }
                        else
                        {
                            int shorter = Math.Min(elName.Length, goalTrimmed.Length);
                            if (shorter >= 3 &&
                                (goalTrimmed.StartsWith(elName, StringComparison.OrdinalIgnoreCase) || elName.StartsWith(goalTrimmed, StringComparison.OrdinalIgnoreCase)))
                                sim += 0.22F; // prefix match
                            if (goalWordCount > 0)
                            {
                                int hits = 0;
                                ReadOnlySpan<char> nameSpan = elName.AsSpan();
                                for (int w = 0; w < goalWordCount; w++)
                                {
                                    ReadOnlySpan<char> gw = goalLower.AsSpan(wordBuf[w], wordBuf[wordCapacity + w]);
                                    if (nameSpan.Contains(gw, StringComparison.OrdinalIgnoreCase)) hits++;
                                }
                                if (hits > 0) sim += 0.12F;
                                if (hits == goalWordCount && goalWordCount > 1) sim += 0.10F; // all goal words present
                            }
                        }
                    }
                    // Always keep text input boxes slightly boosted so search/address fields never drop out.
                    if (elType is "Edit" or "ComboBox") sim += 0.08F;
                    if (el.Selected == true) sim += 0.06F;
                    scored[i] = (el, sim, i);
                }
                Array.Sort(scored, 0, n, ScoredComparer.Instance);
                var kept = new List<UiaBridge.ElementInfo>(topK);
                for (int i = 0; i < topK && i < n; i++) kept.Add(scored[i].el);
                return kept;
            }
            finally
            {
                Array.Clear(scored, 0, n);
                ArrayPool<(UiaBridge.ElementInfo el, float score, int idx)>.Shared.Return(scored);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(wordBuf);
        }
    }
}
