using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Lightning;

/// <summary>
/// Zero-VRAM, zero-extra-package semantic end-of-turn detector backed by Pipecat Smart Turn v3.2
/// (8.68 MB INT8 ONNX, ~12 ms CPU) via direct P/Invoke into sherpa-onnx's bundled onnxruntime.dll 1.28.2.
/// Distinguishes finished commands ("Open the browser and search for X.") from mid-sentence pauses
/// ("Can you search for... [pause] the launch video.") so Silero doesn't cut users off early.
/// Always fails open if the model or runtime is unavailable.
/// </summary>
internal static unsafe class SmartTurnGate
{
    const string ModelFile = "smart-turn-v3.2-cpu.onnx";
    const int SampleRate = 16000;
    const int MaxSamples = 8 * SampleRate;   // 128,000 samples (8 s)
    const int NFft = 400;
    const int Hop = 160;
    const int NBins = NFft / 2 + 1;          // 201
    const int NMels = 80;
    const int NFrames = 800;                 // 8 s / 10 ms
    const int BluesteinM = 1024;             // next pow2 >= 2 * NFft - 1
    const uint OrtApiVersion = 23;

    // Verified OrtApi v1.28.2 slot indices (cross-checked directly against bundled onnxruntime.dll).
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

    static readonly object Gate = new();
    static volatile bool initAttempted;
    static bool ready;
    static bool disabled;
    static IntPtr ortLib;
    static IntPtr env, sessionOpts, session, cpuMem;
    static IntPtr* api;
    static byte[] inputNameUtf8 = Encoding.ASCII.GetBytes("input_features\0");
    static byte[] outputNameUtf8 = Encoding.ASCII.GetBytes("logits\0");

    // Precomputed Whisper STFT / Mel resources (allocated once on first use).
    static float[] melFilters;               // [201 * 80] row-major
    static (int k, float w)[][] sparseMel;   // sparse non-zero mel rows for ~40x faster matmul
    static double[] constMelPower;           // |DFT(Hann)|^2 * melFilters for constant-pad frame skip
    static float[] scratchPadded, scratchMag, scratchLogMel, scratchConstLog;
    static double[] scratchNorm, scratchARe, scratchAIm;
    static GCHandle featuresPin;
    static IntPtr cachedInputTensor;
    static bool cachedTensorFailed;
    static long lastErrorLogTick;
    // Lightweight per-call breakdown for SMART_TURN_MS audits (no allocation, ~20 ns overhead).
    internal static double LastFeatureMs;
    internal static double LastInferenceMs;
    internal static int LastComputedFrames;
    static readonly float[] Hann = BuildHann();
    static readonly double[] ChirpRe = BuildChirpRe();
    static readonly double[] ChirpIm = BuildChirpIm();
    static readonly double[] ChirpFftRe;
    static readonly double[] ChirpFftIm;
    static readonly int[] FftBitRev = BuildBitRev(BluesteinM);
    static readonly double[][] FftFwdRe = BuildStageTwiddles(inverse: false, sin: false);
    static readonly double[][] FftFwdIm = BuildStageTwiddles(inverse: false, sin: true);
    static readonly double[][] FftInvRe = BuildStageTwiddles(inverse: true, sin: false);
    static readonly double[][] FftInvIm = BuildStageTwiddles(inverse: true, sin: true);
    static readonly int[] FftSwapA;
    static readonly int[] FftSwapB;

    static SmartTurnGate()
    {
        ChirpFftRe = BuildChirpFft(out var im);
        ChirpFftIm = im;
        BuildSwaps(out int[] swapA, out int[] swapB);
        FftSwapA = swapA;
        FftSwapB = swapB;
    }

    internal static bool IsAvailable
    {
        get
        {
            if (!initAttempted) EnsureInit();
            lock (Gate) return ready && !disabled;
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

    static string FindOrtDllPath()
    {
        string baseDir = Path.GetFullPath(AppContext.BaseDirectory);
        if (!baseDir.EndsWith(Path.DirectorySeparatorChar)) baseDir += Path.DirectorySeparatorChar;
        string[] candidates =
        [
            Path.Combine(baseDir, "runtimes", "win-x64", "native", "onnxruntime.dll"),
            Path.Combine(baseDir, "onnxruntime.dll")
        ];
        foreach (string c in candidates)
        {
            string full = Path.GetFullPath(c);
            // Only load the runtime bundled under the app directory; never let a relative/current-dir or
            // PATH-resolved DLL shadow it (DLL-hijack guard). Reject empty/stub files too.
            if (!full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(full) && new FileInfo(full).Length > 50_000) return full;
        }
        return null;
    }

    static void EnsureInit()
    {
        lock (Gate)
        {
            if (initAttempted) return;
            initAttempted = true;
            disabled = Environment.GetEnvironmentVariable("FEATHER_SMART_TURN") == "0";
            if (disabled) return;
            try
            {
                string modelPath = FindModelPath();
                if (modelPath == null) return;
                melFilters = LoadMelFilters();
                if (melFilters == null) return;
                sparseMel = BuildSparseMel(melFilters);
                constMelPower = BuildConstMelPower(melFilters);

                string ortPath = FindOrtDllPath();
                if (ortPath == null || !NativeLibrary.TryLoad(ortPath, out ortLib))
                {
                    Program.Log("SmartTurnGate: onnxruntime.dll not found");
                    return;
                }
                IntPtr getBasePtr = NativeLibrary.GetExport(ortLib, "OrtGetApiBase");
                var getBase = (delegate* unmanaged[Stdcall]<OrtApiBase*>)getBasePtr;
                OrtApiBase* apiBase = getBase();
                IntPtr apiPtr = apiBase->GetApi(OrtApiVersion);
                if (apiPtr == IntPtr.Zero)
                {
                    CleanupLocked();
                    return;
                }
                api = (IntPtr*)apiPtr;

                byte[] envName = Encoding.ASCII.GetBytes("feather_st\0");
                fixed (byte* pName = envName)
                fixed (IntPtr* pEnv = &env)
                    Check(CreateEnv(3 /* WARNING */, pName, pEnv), "CreateEnv");

                fixed (IntPtr* pOpts = &sessionOpts)
                    Check(CreateSessionOptions(pOpts), "CreateSessionOptions");
                Check(SetSessionGraphOpt(sessionOpts, 99 /* ORT_ENABLE_ALL */), "SetGraphOpt");
                Check(SetIntraOpNumThreads(sessionOpts, 2), "SetIntraOp");

                fixed (char* pPath = modelPath)
                fixed (IntPtr* pSess = &session)
                    Check(CreateSession(env, pPath, sessionOpts, pSess), "CreateSession");

                fixed (IntPtr* pMem = &cpuMem)
                    Check(CreateCpuMemoryInfo(1 /* OrtArenaAllocator */, 0 /* Default */, pMem), "CreateCpuMemoryInfo");

                ready = true;
                Program.Log($"SmartTurnGate ready (v3.2 CPU, ORT API v{OrtApiVersion}) from {modelPath}");
            }
            catch (Exception ex)
            {
                Program.Log("SmartTurnGate init failed (fail-open): " + ex.Message);
                CleanupLocked();
                ready = false;
            }
        }
    }

    static void CleanupLocked()
    {
        ready = false;
        if (api != null)
        {
            if (cachedInputTensor != IntPtr.Zero) { ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseValue])(cachedInputTensor); cachedInputTensor = IntPtr.Zero; }
            if (featuresPin.IsAllocated) { featuresPin.Free(); featuresPin = default; }
            cachedTensorFailed = false;
            if (cpuMem != IntPtr.Zero) { ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseMemoryInfo])(cpuMem); cpuMem = IntPtr.Zero; }
            if (session != IntPtr.Zero) { ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseSession])(session); session = IntPtr.Zero; }
            if (sessionOpts != IntPtr.Zero) { ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseSessionOptions])(sessionOpts); sessionOpts = IntPtr.Zero; }
            if (env != IntPtr.Zero) { ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseEnv])(env); env = IntPtr.Zero; }
        }
        if (ortLib != IntPtr.Zero) { NativeLibrary.Free(ortLib); ortLib = IntPtr.Zero; }
        api = null;
    }

    /// <summary>Releases the ONNX Runtime session, environment and cached tensor; safe to call once at host shutdown.</summary>
    internal static void Shutdown()
    {
        lock (Gate)
        {
            initAttempted = true;
            disabled = true;
            CleanupLocked();
        }
    }

    static IntPtr CreateEnv(int logLevel, byte* logId, IntPtr* outEnv) =>
        ((delegate* unmanaged[Stdcall]<int, byte*, IntPtr*, IntPtr>)api[SlotCreateEnv])(logLevel, logId, outEnv);
    static IntPtr CreateSessionOptions(IntPtr* outOpts) =>
        ((delegate* unmanaged[Stdcall]<IntPtr*, IntPtr>)api[SlotCreateSessionOptions])(outOpts);
    static IntPtr SetSessionGraphOpt(IntPtr opts, int level) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr>)api[SlotSetSessionGraphOpt])(opts, level);
    static IntPtr SetIntraOpNumThreads(IntPtr opts, int threads) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr>)api[SlotSetIntraOpNumThreads])(opts, threads);
    static IntPtr CreateSession(IntPtr e, char* modelPath, IntPtr opts, IntPtr* outSess) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr, IntPtr*, IntPtr>)api[SlotCreateSession])(e, modelPath, opts, outSess);
    static IntPtr CreateCpuMemoryInfo(int allocType, int memType, IntPtr* outMem) =>
        ((delegate* unmanaged[Stdcall]<int, int, IntPtr*, IntPtr>)api[SlotCreateCpuMemoryInfo])(allocType, memType, outMem);
    static IntPtr CreateTensorWithData(IntPtr mem, void* data, nuint byteLen, long* shape, nuint rank, int elemType, IntPtr* outTensor) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, void*, nuint, long*, nuint, int, IntPtr*, IntPtr>)api[SlotCreateTensorWithData])(mem, data, byteLen, shape, rank, elemType, outTensor);
    static IntPtr Run(IntPtr sess, IntPtr runOpts, byte** inNames, IntPtr* inVals, nuint inCount, byte** outNames, nuint outCount, IntPtr* outVals) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte**, IntPtr*, nuint, byte**, nuint, IntPtr*, IntPtr>)api[SlotRun])(sess, runOpts, inNames, inVals, inCount, outNames, outCount, outVals);
    static IntPtr GetTensorMutableData(IntPtr tensor, void** outData) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, void**, IntPtr>)api[SlotGetTensorMutableData])(tensor, outData);
    static byte* GetErrorMessage(IntPtr status) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, byte*>)api[SlotGetErrorMessage])(status);
    static void ReleaseStatus(IntPtr s) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseStatus])(s);
    static void ReleaseValue(IntPtr v) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, void>)api[SlotReleaseValue])(v);

    static void Check(IntPtr status, string op)
    {
        if (status == IntPtr.Zero) return;
        string msg = Marshal.PtrToStringUTF8((IntPtr)GetErrorMessage(status)) ?? "unknown ORT error";
        ReleaseStatus(status);
        throw new InvalidOperationException($"{op}: {msg}");
    }

    /// <summary>Returns probability [0..1] that the speaker has finished their turn (fail-open returns 1.0).</summary>
    internal static float PredictEndProbability(float[] pcm16k)
    {
        if (pcm16k == null || pcm16k.Length == 0) return 1f;
        if (!initAttempted) EnsureInit();
        lock (Gate)
        {
            if (!ready || disabled) return 1f;
            try
            {
                scratchPadded ??= new float[MaxSamples];
                scratchNorm ??= new double[MaxSamples + NFft];
                scratchARe ??= new double[BluesteinM];
                scratchAIm ??= new double[BluesteinM];
                scratchMag ??= new float[NBins];
                scratchLogMel ??= new float[NMels * NFrames];
                scratchConstLog ??= new float[NMels];
                long t0 = Stopwatch.GetTimestamp();
                ComputeFeaturesInto(pcm16k, scratchPadded, scratchNorm, scratchARe, scratchAIm, scratchMag, scratchLogMel, scratchConstLog);
                long t1 = Stopwatch.GetTimestamp();
                LastFeatureMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
                EnsureCachedInputTensorLocked();
                float prob = cachedInputTensor != IntPtr.Zero
                    ? RunWithInputTensorLocked(cachedInputTensor)
                    : RunInferenceLocked(scratchLogMel);
                LastInferenceMs = (Stopwatch.GetTimestamp() - t1) * 1000.0 / Stopwatch.Frequency;
                return prob;
            }
            catch (Exception ex)
            {
                // Endpoint detection must never abort the ASR worker; fail open (commit the turn).
                long now = Stopwatch.GetTimestamp();
                if (now - lastErrorLogTick > Stopwatch.Frequency * 5)
                {
                    lastErrorLogTick = now;
                    Program.Log("SmartTurnGate predict error (fail-open): " + ex.Message);
                }
                return 1f;
            }
        }
    }

    internal static float RunInferenceOnFeaturesForTests(float[] features)
    {
        if (!initAttempted) EnsureInit();
        lock (Gate)
        {
            if (!ready || disabled) return float.NaN;
            return RunInferenceLocked(features);
        }
    }

    static void EnsureCachedInputTensorLocked()
    {
        if (cachedInputTensor != IntPtr.Zero || scratchLogMel == null || cachedTensorFailed) return;
        IntPtr t = IntPtr.Zero;
        try
        {
            long* shape = stackalloc long[3];
            shape[0] = 1; shape[1] = NMels; shape[2] = NFrames;
            featuresPin = GCHandle.Alloc(scratchLogMel, GCHandleType.Pinned);
            Check(CreateTensorWithData(cpuMem, (void*)featuresPin.AddrOfPinnedObject(), (nuint)(scratchLogMel.Length * sizeof(float)), shape, 3, 1 /* FLOAT */, &t), "CreateTensorCached");
            cachedInputTensor = t;
        }
        catch (Exception ex)
        {
            Program.Log("SmartTurnGate cached tensor init failed: " + ex.Message);
            if (t != IntPtr.Zero && api != null) ReleaseValue(t);
            if (featuresPin.IsAllocated) { featuresPin.Free(); featuresPin = default; }
            cachedInputTensor = IntPtr.Zero;
            // Avoid retrying (and re-allocating a GCHandle/logging) on every subsequent speech endpoint.
            cachedTensorFailed = true;
        }
    }

    static float RunInferenceLocked(float[] features)
    {
        if (features == null || features.Length != NMels * NFrames) return 1f;
        IntPtr inTensor = IntPtr.Zero;
        try
        {
            long* shape = stackalloc long[3];
            shape[0] = 1; shape[1] = NMels; shape[2] = NFrames;

            fixed (float* pFeat = features)
            {
                Check(CreateTensorWithData(cpuMem, pFeat, (nuint)(features.Length * sizeof(float)), shape, 3, 1 /* FLOAT */, &inTensor), "CreateTensor");
                return RunWithInputTensorLocked(inTensor);
            }
        }
        catch (Exception ex)
        {
            Program.Log("SmartTurnGate run error (fail-open): " + ex.Message);
            return 1f;
        }
        finally
        {
            if (inTensor != IntPtr.Zero) ReleaseValue(inTensor);
        }
    }

    static float RunWithInputTensorLocked(IntPtr inTensor)
    {
        IntPtr outTensor = IntPtr.Zero;
        try
        {
            fixed (byte* pInName = inputNameUtf8)
            fixed (byte* pOutName = outputNameUtf8)
            {
                byte** inNames = stackalloc byte*[1];
                byte** outNames = stackalloc byte*[1];
                IntPtr* inVals = stackalloc IntPtr[1];
                IntPtr* outVals = stackalloc IntPtr[1];
                inNames[0] = pInName;
                outNames[0] = pOutName;
                inVals[0] = inTensor;
                outVals[0] = IntPtr.Zero;

                Check(Run(session, IntPtr.Zero, inNames, inVals, 1, outNames, 1, outVals), "Run");
                outTensor = outVals[0];
                void* outData = null;
                Check(GetTensorMutableData(outTensor, &outData), "GetTensorMutableData");
                if (outData == null) return 1f;
                float prob = *(float*)outData;
                return float.IsFinite(prob) ? Math.Clamp(prob, 0f, 1f) : 1f;
            }
        }
        catch (Exception ex)
        {
            Program.Log("SmartTurnGate run error (fail-open): " + ex.Message);
            return 1f;
        }
        finally
        {
            if (outTensor != IntPtr.Zero) ReleaseValue(outTensor);
        }
    }

    /// <summary>Exact WhisperFeatureExtractor(chunk_length=8, do_normalize=True) log-mel spectrogram [80, 800].</summary>
    internal static float[] ComputeFeatures(float[] audio)
    {
        if (!initAttempted) EnsureInit();
        var logMel = new float[NMels * NFrames];
        lock (Gate)
        {
            scratchPadded ??= new float[MaxSamples];
            scratchNorm ??= new double[MaxSamples + NFft];
            scratchARe ??= new double[BluesteinM];
            scratchAIm ??= new double[BluesteinM];
            scratchMag ??= new float[NBins];
            scratchConstLog ??= new float[NMels];
            ComputeFeaturesInto(audio, scratchPadded, scratchNorm, scratchARe, scratchAIm, scratchMag, logMel, scratchConstLog);
        }
        return logMel;
    }

    static void ComputeFeaturesInto(
        float[] audio,
        float[] padded,
        double[] norm,
        double[] aRe,
        double[] aIm,
        float[] mag,
        float[] logMel,
        float[] constLog)
    {
        if (audio == null || padded == null || norm == null || aRe == null || aIm == null ||
            mag == null || logMel == null || constLog == null) return;
        LastComputedFrames = 0;
        if (sparseMel == null && melFilters == null)
        {
            Array.Clear(logMel, 0, logMel.Length);
            return;
        }
        int take = Math.Min(audio.Length, MaxSamples);
        int padStart = MaxSamples - take;
        if (padStart > 0) Array.Clear(padded, 0, padStart);
        // Sanitize non-finite / absurd samples so one bad value cannot poison the whole mel tensor.
        int srcStart = audio.Length - take;
        for (int i = 0; i < take; i++)
        {
            float v = audio[srcStart + i];
            padded[padStart + i] = float.IsFinite(v) ? Math.Clamp(v, -4f, 4f) : 0f;
        }

        // Zero-mean unit-variance normalization across the 8 s padded buffer.
        double sum = 0, sumSq = 0;
        for (int i = padStart; i < MaxSamples; i++) sum += padded[i];
        double mean = sum / MaxSamples;
        if (padStart > 0) sumSq += mean * mean * padStart;
        for (int i = padStart; i < MaxSamples; i++)
        {
            double d = padded[i] - mean;
            sumSq += d * d;
        }
        double invStd = 1.0 / (Math.Sqrt(sumSq / MaxSamples) + 1e-7);

        // Reflect-pad by 200 on each end (matches numpy np.pad(..., (200, 200), mode='reflect')).
        double constNorm = -mean * invStd;
        for (int i = 0; i < padStart; i++) norm[200 + i] = constNorm;
        for (int i = padStart; i < MaxSamples; i++)
            norm[200 + i] = (padded[i] - mean) * invStd;
        for (int i = 0; i < 200; i++)
        {
            norm[199 - i] = norm[201 + i];
            norm[200 + MaxSamples + i] = norm[200 + MaxSamples - 2 - i];
        }

        // Precompute constant-pad frame log-mel once (skips ~75% of FFTs on typical 1-2 s commands).
        // Require padStart > 200 so reflect-pad norm[0..199] mirrors only pad zeros (norm[201..400]).
        bool canSkipConst = padStart > 200 && constMelPower != null;
        float maxVal = float.NegativeInfinity;
        if (canSkipConst)
        {
            double cSq = constNorm * constNorm;
            for (int m = 0; m < NMels; m++)
            {
                double power = cSq * constMelPower[m];
                if (!double.IsFinite(power) || power < 1e-10) power = 1e-10;
                float lv = (float)Math.Log10(power);
                if (!float.IsFinite(lv)) lv = -10f;
                constLog[m] = lv;
                if (lv > maxVal) maxVal = lv;
            }
        }

        var localSparse = sparseMel;
        const double invBluestein = 1.0 / BluesteinM;
        int constEnd = 200 + padStart;
        int constFrames = 0;
        if (canSkipConst)
        {
            constFrames = (constEnd - NFft) / Hop + 1;
            if (constFrames < 0) constFrames = 0;
            else if (constFrames > NFrames) constFrames = NFrames;
            for (int m = 0; m < NMels; m++)
            {
                float lv = constLog[m];
                int rowBase = m * NFrames;
                for (int t = 0; t < constFrames; t++) logMel[rowBase + t] = lv;
            }
        }

        LastComputedFrames = NFrames - constFrames;
        for (int t = constFrames; t < NFrames; t++)
        {
            int baseIdx = t * Hop;

            Array.Clear(aRe, NFft, BluesteinM - NFft);
            Array.Clear(aIm, NFft, BluesteinM - NFft);
            for (int n = 0; n < NFft; n++)
            {
                double x = norm[baseIdx + n] * Hann[n];
                aRe[n] = x * ChirpRe[n];
                aIm[n] = x * ChirpIm[n];
            }
            Fft(aRe, aIm, false);
            for (int i = 0; i < BluesteinM; i++)
            {
                double ar = aRe[i], ai = aIm[i];
                double br = ChirpFftRe[i], bi = ChirpFftIm[i];
                aRe[i] = ar * br - ai * bi;
                aIm[i] = ar * bi + ai * br;
            }
            Fft(aRe, aIm, true);
            for (int k = 0; k < NBins; k++)
            {
                double ar = aRe[k] * invBluestein;
                double ai = aIm[k] * invBluestein;
                double cr = ar * ChirpRe[k] - ai * ChirpIm[k];
                double ci = ar * ChirpIm[k] + ai * ChirpRe[k];
                mag[k] = (float)(cr * cr + ci * ci);
            }

            if (localSparse != null)
            {
                for (int m = 0; m < NMels; m++)
                {
                    var row = localSparse[m];
                    double acc = 0;
                    for (int r = 0; r < row.Length; r++)
                        acc += mag[row[r].k] * row[r].w;
                    if (!double.IsFinite(acc) || acc < 1e-10) acc = 1e-10;
                    float lv = (float)Math.Log10(acc);
                    if (!float.IsFinite(lv)) lv = -10f;
                    if (lv > maxVal) maxVal = lv;
                    logMel[m * NFrames + t] = lv;
                }
            }
            else
            {
                for (int m = 0; m < NMels; m++)
                {
                    double acc = 0;
                    for (int k = 0; k < NBins; k++)
                    {
                        float w = melFilters[k * NMels + m];
                        if (w != 0f) acc += mag[k] * w;
                    }
                    if (!double.IsFinite(acc) || acc < 1e-10) acc = 1e-10;
                    float lv = (float)Math.Log10(acc);
                    if (!float.IsFinite(lv)) lv = -10f;
                    if (lv > maxVal) maxVal = lv;
                    logMel[m * NFrames + t] = lv;
                }
            }
        }

        if (!float.IsFinite(maxVal)) maxVal = 0f;
        float floorVal = maxVal - 8.0f;
        for (int i = 0; i < logMel.Length; i++)
        {
            float v = logMel[i] < floorVal ? floorVal : logMel[i];
            logMel[i] = (v + 4.0f) * 0.25f;
        }
    }

    static (int k, float w)[][] BuildSparseMel(float[] filters)
    {
        var rows = new (int k, float w)[NMels][];
        var tmp = new List<(int k, float w)>(16);
        for (int m = 0; m < NMels; m++)
        {
            tmp.Clear();
            for (int k = 0; k < NBins; k++)
            {
                float w = filters[k * NMels + m];
                if (w != 0f) tmp.Add((k, w));
            }
            rows[m] = tmp.ToArray();
        }
        return rows;
    }

    static double[] BuildConstMelPower(float[] filters)
    {
        var mag = new double[NBins];
        for (int k = 0; k < NBins; k++)
        {
            double re = 0, im = 0;
            double step = -2.0 * Math.PI * k / NFft;
            for (int n = 0; n < NFft; n++)
            {
                double ang = step * n;
                double w = Hann[n];
                re += w * Math.Cos(ang);
                im += w * Math.Sin(ang);
            }
            mag[k] = re * re + im * im;
        }
        var outPow = new double[NMels];
        for (int m = 0; m < NMels; m++)
        {
            double acc = 0;
            for (int k = 0; k < NBins; k++)
            {
                float w = filters[k * NMels + m];
                if (w != 0f) acc += mag[k] * w;
            }
            outPow[m] = acc;
        }
        return outPow;
    }

    static int[] BuildBitRev(int n)
    {
        var rev = new int[n];
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            rev[i] = j;
        }
        return rev;
    }

    static double[][] BuildStageTwiddles(bool inverse, bool sin)
    {
        int stages = 0;
        for (int len = 2; len <= BluesteinM; len <<= 1) stages++;
        var arr = new double[stages][];
        for (int s = 0, len = 2; len <= BluesteinM; s++, len <<= 1)
        {
            int half = len >> 1;
            var tw = new double[half];
            for (int j = 0; j < half; j++)
            {
                double ang = 2.0 * Math.PI * j / len;
                if (sin)
                {
                    double v = Math.Sin(ang);
                    tw[j] = inverse ? v : -v;
                }
                else tw[j] = Math.Cos(ang);
            }
            arr[s] = tw;
        }
        return arr;
    }

    static void BuildSwaps(out int[] a, out int[] b)
    {
        var la = new List<int>(BluesteinM / 2);
        var lb = new List<int>(BluesteinM / 2);
        for (int i = 1; i < BluesteinM; i++)
        {
            int j = FftBitRev[i];
            if (i < j) { la.Add(i); lb.Add(j); }
        }
        a = la.ToArray();
        b = lb.ToArray();
    }

    static float[] LoadMelFilters()
    {
        using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Lightning.reference.whisper_mel_201x80.f32");
        if (s == null) { Program.Log("SmartTurnGate: missing embedded whisper_mel_201x80.f32"); return null; }
        var bytes = new byte[NBins * NMels * sizeof(float)];
        int read = 0;
        while (read < bytes.Length)
        {
            int n = s.Read(bytes, read, bytes.Length - read);
            if (n <= 0) break;
            read += n;
        }
        if (read != bytes.Length) return null;
        var outArr = new float[NBins * NMels];
        Buffer.BlockCopy(bytes, 0, outArr, 0, bytes.Length);
        return outArr;
    }

    static float[] BuildHann()
    {
        var w = new float[NFft];
        for (int n = 0; n < NFft; n++)
            w[n] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * n / NFft)));
        return w;
    }

    static double[] BuildChirpRe()
    {
        var r = new double[NFft];
        for (int n = 0; n < NFft; n++)
            r[n] = Math.Cos(-Math.PI * (n * (long)n) / NFft);
        return r;
    }

    static double[] BuildChirpIm()
    {
        var im = new double[NFft];
        for (int n = 0; n < NFft; n++)
            im[n] = Math.Sin(-Math.PI * (n * (long)n) / NFft);
        return im;
    }

    static double[] BuildChirpFft(out double[] imOut)
    {
        var re = new double[BluesteinM];
        var im = new double[BluesteinM];
        re[0] = 1.0;
        for (int n = 1; n < NFft; n++)
        {
            double ang = Math.PI * (n * (long)n) / NFft;
            double c = Math.Cos(ang), s = Math.Sin(ang);
            re[n] = c; im[n] = s;
            re[BluesteinM - n] = c; im[BluesteinM - n] = s;
        }
        Fft(re, im, false);
        imOut = im;
        return re;
    }

    static void Fft(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        fixed (double* pr = re)
        fixed (double* pi = im)
        {
            int[] sa = FftSwapA, sb = FftSwapB;
            if (sa != null)
            {
                for (int s = 0; s < sa.Length; s++)
                {
                    int i = sa[s], j = sb[s];
                    double tr = pr[i]; pr[i] = pr[j]; pr[j] = tr;
                    double ti = pi[i]; pi[i] = pi[j]; pi[j] = ti;
                }
            }
            else
            {
                for (int i = 1; i < n; i++)
                {
                    int j = FftBitRev[i];
                    if (i < j)
                    {
                        double tr = pr[i]; pr[i] = pr[j]; pr[j] = tr;
                        double ti = pi[i]; pi[i] = pi[j]; pi[j] = ti;
                    }
                }
            }
            double[][] twRe = inverse ? FftInvRe : FftFwdRe;
            double[][] twIm = inverse ? FftInvIm : FftFwdIm;
            for (int s = 0, len = 2; len <= n; s++, len <<= 1)
            {
                int half = len >> 1;
                double[] wrSource = twRe[s];
                double[] wiSource = twIm[s];
                fixed (double* wrArr = wrSource)
                fixed (double* wiArr = wiSource)
                {
                    for (int i = 0; i < n; i += len)
                    {
                        int u = i, v = i + half;
                        double r0 = pr[u], i0 = pi[u];
                        double r1 = pr[v], i1 = pi[v];
                        pr[v] = r0 - r1; pi[v] = i0 - i1;
                        pr[u] = r0 + r1; pi[u] = i0 + i1;
                        for (int j = 1; j < half; j++)
                        {
                            double wr = wrArr[j], wi = wiArr[j];
                            int uu = i + j, vv = uu + half;
                            double xr = pr[vv], xi = pi[vv];
                            double tr = xr * wr - xi * wi;
                            double ti = xr * wi + xi * wr;
                            pr[vv] = pr[uu] - tr; pi[vv] = pi[uu] - ti;
                            pr[uu] += tr; pi[uu] += ti;
                        }
                    }
                }
            }
        }
    }
}
