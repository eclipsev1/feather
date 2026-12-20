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
    static bool initAttempted;
    static bool ready;
    static bool disabled;
    static IntPtr ortLib;
    static IntPtr env, sessionOpts, session, cpuMem;
    static IntPtr* api;
    static byte[] inputNameUtf8 = Encoding.ASCII.GetBytes("input_features\0");
    static byte[] outputNameUtf8 = Encoding.ASCII.GetBytes("logits\0");

    // Precomputed Whisper STFT / Mel resources (allocated once on first use).
    static float[] melFilters;               // [201 * 80] row-major
    static readonly float[] Hann = BuildHann();
    static readonly double[] ChirpRe = BuildChirpRe();
    static readonly double[] ChirpIm = BuildChirpIm();
    static readonly double[] ChirpFftRe;
    static readonly double[] ChirpFftIm;

    static SmartTurnGate()
    {
        ChirpFftRe = BuildChirpFft(out var im);
        ChirpFftIm = im;
    }

    internal static bool IsAvailable
    {
        get
        {
            EnsureInit();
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
            disabled = Environment.GetEnvironmentVariable("FEATHER_SMART_TURN") == "0";
            if (disabled) return;
            string modelPath = FindModelPath();
            if (modelPath == null) return;
            try
            {
                melFilters = LoadMelFilters();
                if (melFilters == null) return;

                if (!NativeLibrary.TryLoad(FindOrtDllPath(), out ortLib))
                {
                    Program.Log("SmartTurnGate: onnxruntime.dll not found");
                    return;
                }
                IntPtr getBasePtr = NativeLibrary.GetExport(ortLib, "OrtGetApiBase");
                var getBase = (delegate* unmanaged[Stdcall]<OrtApiBase*>)getBasePtr;
                OrtApiBase* apiBase = getBase();
                IntPtr apiPtr = apiBase->GetApi(OrtApiVersion);
                if (apiPtr == IntPtr.Zero) return;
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
                ready = false;
            }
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
        EnsureInit();
        float[] features;
        lock (Gate)
        {
            if (!ready || disabled) return 1f;
            features = ComputeFeatures(pcm16k);
            return RunInferenceLocked(features);
        }
    }

    internal static float RunInferenceOnFeaturesForTests(float[] features)
    {
        EnsureInit();
        lock (Gate)
        {
            if (!ready || disabled) return float.NaN;
            return RunInferenceLocked(features);
        }
    }

    static float RunInferenceLocked(float[] features)
    {
        IntPtr inTensor = IntPtr.Zero;
        IntPtr outTensor = IntPtr.Zero;
        try
        {
            long* shape = stackalloc long[3];
            shape[0] = 1; shape[1] = NMels; shape[2] = NFrames;

            fixed (float* pFeat = features)
            {
                Check(CreateTensorWithData(cpuMem, pFeat, (nuint)(features.Length * sizeof(float)), shape, 3, 1 /* FLOAT */, &inTensor), "CreateTensor");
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
                    float prob = *(float*)outData;
                    return float.IsFinite(prob) ? Math.Clamp(prob, 0f, 1f) : 1f;
                }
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
            if (inTensor != IntPtr.Zero) ReleaseValue(inTensor);
        }
    }

    /// <summary>Exact WhisperFeatureExtractor(chunk_length=8, do_normalize=True) log-mel spectrogram [80, 800].</summary>
    internal static float[] ComputeFeatures(float[] audio)
    {
        var padded = new float[MaxSamples];
        int take = Math.Min(audio.Length, MaxSamples);
        Array.Copy(audio, audio.Length - take, padded, MaxSamples - take, take);

        // Zero-mean unit-variance normalization across the 8 s padded buffer.
        double sum = 0, sumSq = 0;
        for (int i = 0; i < MaxSamples; i++) sum += padded[i];
        double mean = sum / MaxSamples;
        for (int i = 0; i < MaxSamples; i++)
        {
            double d = padded[i] - mean;
            sumSq += d * d;
        }
        double invStd = 1.0 / (Math.Sqrt(sumSq / MaxSamples) + 1e-7);

        // Reflect-pad by 200 on each end (matches numpy np.pad(..., (200, 200), mode='reflect')).
        int reflLen = MaxSamples + NFft;
        var norm = new double[reflLen];
        for (int i = 0; i < MaxSamples; i++)
            norm[200 + i] = (padded[i] - mean) * invStd;
        for (int i = 0; i < 200; i++)
        {
            norm[199 - i] = norm[201 + i];
            norm[200 + MaxSamples + i] = norm[200 + MaxSamples - 2 - i];
        }

        // Compute log-mel [80, 800] via exact 400-pt Bluestein FFT (1024-pt radix-2).
        var aRe = new double[BluesteinM];
        var aIm = new double[BluesteinM];
        var mag = new float[NBins];
        var logMel = new float[NMels * NFrames];
        float maxVal = float.NegativeInfinity;

        for (int t = 0; t < NFrames; t++)
        {
            Array.Clear(aRe);
            Array.Clear(aIm);
            int baseIdx = t * Hop;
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
                double cr = aRe[k] * ChirpRe[k] - aIm[k] * ChirpIm[k];
                double ci = aRe[k] * ChirpIm[k] + aIm[k] * ChirpRe[k];
                mag[k] = (float)(cr * cr + ci * ci);
            }

            // Matrix multiply mag[201] * melFilters[201, 80] -> col t of [80, 800].
            for (int m = 0; m < NMels; m++)
            {
                double acc = 0;
                for (int k = 0; k < NBins; k++)
                {
                    float w = melFilters[k * NMels + m];
                    if (w != 0f) acc += mag[k] * w;
                }
                float lv = (float)Math.Log10(Math.Max(acc, 1e-10));
                if (lv > maxVal) maxVal = lv;
                logMel[m * NFrames + t] = lv;
            }
        }

        float floorVal = maxVal - 8.0f;
        for (int i = 0; i < logMel.Length; i++)
        {
            float v = logMel[i] < floorVal ? floorVal : logMel[i];
            logMel[i] = (v + 4.0f) * 0.25f;
        }
        return logMel;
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
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        double dir = inverse ? 2.0 * Math.PI : -2.0 * Math.PI;
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = dir / len;
            double wlenRe = Math.Cos(ang), wlenIm = Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                double wre = 1.0, wim = 0.0;
                for (int j = 0; j < half; j++)
                {
                    int u = i + j, v = u + half;
                    double tr = re[v] * wre - im[v] * wim;
                    double ti = re[v] * wim + im[v] * wre;
                    re[v] = re[u] - tr; im[v] = im[u] - ti;
                    re[u] += tr; im[u] += ti;
                    double nre = wre * wlenRe - wim * wlenIm;
                    wim = wre * wlenIm + wim * wlenRe;
                    wre = nre;
                }
            }
        }
        if (inverse)
        {
            double invN = 1.0 / n;
            for (int i = 0; i < n; i++) { re[i] *= invN; im[i] *= invN; }
        }
    }
}
