using System.Runtime.InteropServices;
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
    const int SlotReleaseStatus = 93;
    const int SlotReleaseValue = 96;

    [StructLayout(LayoutKind.Sequential)]
    struct OrtApiBase
    {
        public delegate* unmanaged[Stdcall]<uint, IntPtr> GetApi;
        public delegate* unmanaged[Stdcall]<IntPtr> GetVersionString;
    }

    static readonly object Gate = new();
    static bool initAttempted;
    static bool ready;
    static bool disabled;
    static IntPtr ortLib, env, sessionOpts, session, cpuMem;
    static IntPtr* api;
    static Dictionary<string, int> vocab;
    static readonly byte[] InIdsName = Encoding.ASCII.GetBytes("input_ids\0");
    static readonly byte[] InMaskName = Encoding.ASCII.GetBytes("attention_mask\0");
    static readonly byte[] OutName = Encoding.ASCII.GetBytes("embedding\0");
    static readonly Dictionary<string, float[]> EmbCache = new(StringComparer.OrdinalIgnoreCase);
    const int MaxCacheEntries = 512;

    internal static bool IsAvailable
    {
        get
        {
            EnsureInit();
            lock (Gate) return ready && !disabled;
        }
    }

    static string FindAudioAsset(string fileName)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.GetFullPath(Path.Combine(dir, "models", "audio", fileName));
            if (File.Exists(candidate) && new FileInfo(candidate).Length > 0) return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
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
        lock (Gate)
        {
            if (initAttempted) return;
            initAttempted = true;
            disabled = Environment.GetEnvironmentVariable("FEATHER_SEMANTIC_GATE") == "0";
            if (disabled) return;
            string modelPath = FindAudioAsset(ModelFile);
            string vocabPath = FindAudioAsset(VocabFile);
            if (modelPath == null || vocabPath == null) return;
            try
            {
                var lines = File.ReadAllLines(vocabPath, Encoding.UTF8);
                vocab = new Dictionary<string, int>(lines.Length, StringComparer.Ordinal);
                for (int i = 0; i < lines.Length; i++)
                    if (lines[i].Length > 0 && !vocab.ContainsKey(lines[i]))
                        vocab[lines[i]] = i;

                if (!NativeLibrary.TryLoad(FindOrtDllPath(), out ortLib)) return;
                IntPtr getBasePtr = NativeLibrary.GetExport(ortLib, "OrtGetApiBase");
                OrtApiBase* apiBase = ((delegate* unmanaged[Stdcall]<OrtApiBase*>)getBasePtr)();
                IntPtr apiPtr = apiBase->GetApi(OrtApiVersion);
                if (apiPtr == IntPtr.Zero) return;
                api = (IntPtr*)apiPtr;

                fixed (byte* pName = Encoding.ASCII.GetBytes("feather_kg\0"))
                fixed (IntPtr* pEnv = &env)
                    Check(CreateEnv(3, pName, pEnv), "CreateEnv");
                fixed (IntPtr* pOpts = &sessionOpts)
                    Check(CreateSessionOptions(pOpts), "CreateSessionOptions");
                Check(SetSessionGraphOpt(sessionOpts, 99), "SetGraphOpt");
                Check(SetIntraOpNumThreads(sessionOpts, 2), "SetIntraOp");
                fixed (char* pPath = modelPath)
                fixed (IntPtr* pSess = &session)
                    Check(CreateSession(env, pPath, sessionOpts, pSess), "CreateSession");
                fixed (IntPtr* pMem = &cpuMem)
                    Check(CreateCpuMemoryInfo(1, 0, pMem), "CreateCpuMemoryInfo");

                ready = true;
                Program.Log($"SemanticGate ready (Kinglet CPU, vocab={vocab.Count}) from {modelPath}");
            }
            catch (Exception ex)
            {
                Program.Log("SemanticGate init failed (fail-open): " + ex.Message);
                ready = false;
            }
        }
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

    static int[] Tokenize(string text, out int len)
    {
        var ids = new List<int>(24) { ClsId };
        string lower = (text ?? "").ToLowerInvariant();
        foreach (Match m in Regex.Matches(lower, @"[a-z0-9]+|[^\sa-z0-9]"))
        {
            if (ids.Count >= MaxLen - 1) break;
            string word = m.Value;
            if (vocab.TryGetValue(word, out int exact))
            {
                ids.Add(exact);
                continue;
            }
            int start = 0;
            bool ok = true;
            var pieces = new List<int>(4);
            while (start < word.Length)
            {
                int end = word.Length;
                int found = -1;
                while (end > start)
                {
                    string sub = start == 0 ? word[start..end] : "##" + word[start..end];
                    if (vocab.TryGetValue(sub, out int sid)) { found = sid; break; }
                    end--;
                }
                if (found < 0) { ok = false; break; }
                pieces.Add(found);
                start = end;
            }
            if (!ok) ids.Add(UnkId);
            else
            {
                foreach (int pid in pieces)
                {
                    if (ids.Count >= MaxLen - 1) break;
                    ids.Add(pid);
                }
            }
        }
        ids.Add(SepId);
        len = ids.Count;
        return ids.ToArray();
    }

    internal static float[] Embed(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !IsAvailable) return null;
        string key = text.Trim();
        lock (Gate)
        {
            if (EmbCache.TryGetValue(key, out var hit)) return hit;
        }
        int[] tokIds = Tokenize(key, out int seqLen);
        var ids64 = new long[seqLen];
        var mask64 = new long[seqLen];
        for (int i = 0; i < seqLen; i++) { ids64[i] = tokIds[i]; mask64[i] = 1L; }
        long[] shape = [1, seqLen];

        IntPtr tIds = IntPtr.Zero, tMask = IntPtr.Zero, tOut = IntPtr.Zero;
        try
        {
            lock (Gate)
            {
                fixed (long* pIds = ids64, pMask = mask64, pShape = shape)
                fixed (byte* pIn0 = InIdsName, pIn1 = InMaskName, pOutN = OutName)
                {
                    Check(CreateTensorWithData(cpuMem, pIds, (nuint)(seqLen * 8), pShape, 2, 7 /* INT64 */, &tIds), "TensorIds");
                    Check(CreateTensorWithData(cpuMem, pMask, (nuint)(seqLen * 8), pShape, 2, 7 /* INT64 */, &tMask), "TensorMask");
                    byte** inNames = stackalloc byte*[2] { pIn0, pIn1 };
                    IntPtr* inVals = stackalloc IntPtr[2] { tIds, tMask };
                    byte** outNames = stackalloc byte*[1] { pOutN };
                    IntPtr* outVals = stackalloc IntPtr[1] { IntPtr.Zero };
                    Check(Run(session, IntPtr.Zero, inNames, inVals, 2, outNames, 1, outVals), "Run");
                    tOut = outVals[0];
                    void* dataPtr = null;
                    Check(GetTensorMutableData(tOut, &dataPtr), "GetData");
                    var vec = new float[384];
                    Marshal.Copy((IntPtr)dataPtr, vec, 0, 384);
                    if (EmbCache.Count >= MaxCacheEntries) EmbCache.Clear();
                    EmbCache[key] = vec;
                    return vec;
                }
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
            if (tMask != IntPtr.Zero) ReleaseValue(tMask);
            if (tIds != IntPtr.Zero) ReleaseValue(tIds);
        }
    }

    internal static float Cosine(float[] a, float[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return -1F;
        float dot = 0F;
        for (int i = 0; i < a.Length; i++) dot += a[i] * b[i];
        return dot;
    }

    internal static List<UiaBridge.ElementInfo> RankShortlist(string goal, List<UiaBridge.ElementInfo> elements, int topK)
    {
        if (elements == null || elements.Count <= topK || string.IsNullOrWhiteSpace(goal) || !IsAvailable)
            return elements;
        float[] q = Embed(goal);
        if (q == null) return elements.Take(topK).ToList();

        var scored = new List<(UiaBridge.ElementInfo el, float score)>(elements.Count);
        foreach (var el in elements)
        {
            string label = $"{el.Name} {el.Type}".Trim();
            float[] ce = Embed(label);
            float sim = ce != null ? Cosine(q, ce) : 0F;
            // Always keep text input boxes slightly boosted so search/address fields never drop out.
            if (el.Type is "Edit" or "ComboBox") sim += 0.08F;
            scored.Add((el, sim));
        }
        var kept = scored.OrderByDescending(x => x.score).Take(topK).Select(x => x.el).ToList();
        return kept;
    }
}
