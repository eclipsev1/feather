using System.Diagnostics;
using System.Globalization;
using System.Text;
using SherpaOnnx;

namespace Lightning;

/// <summary>
/// Opt-in local Qwen3-ASR-0.6B-int8 wrapper over sherpa-onnx 2.0.4.
/// Zero startup cost: nothing is loaded until FEATHER_QWEN3_ASR=1 and a caller explicitly invokes
/// EnsureLoaded, Transcribe, or SelfCheckAndBench. Decoding is serialized under one gate and never throws.
/// </summary>
internal static class Qwen3AsrEngine
{
    const int SampleRateHz = 16000;
    const int DefaultThreads = 4;
    internal const int MaxHotwordsChars = 180;
    const int MaxHotwordsInputChars = 4096;
    const float MaxAudioSeconds = 20F;
    const int MaxAudioSamples = (int)(SampleRateHz * MaxAudioSeconds);
    const int MaxWavBytes = 128 * 1024 * 1024;
    const string ModelFolderName = "sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25";

    // Lock order everywhere: DecodeGate -> LoadGate.
    static readonly object LoadGate = new();
    static readonly object DecodeGate = new();
    static OfflineRecognizer recognizer;
    static string loadedHotwords = "";
    static int warmupStarted;

    internal static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("FEATHER_QWEN3_ASR"), "1", StringComparison.Ordinal);

    internal static bool IsModelPresent => ResolveModelDirectory() != null;

    /// <summary>
    /// Walks up from AppContext.BaseDirectory looking for models\sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25.
    /// Returns null unless conv_frontend.onnx, encoder.int8.onnx, decoder.int8.onnx and vocab.json are present and non-empty.
    /// </summary>
    internal static string ResolveModelDirectory()
    {
        try
        {
            string dir = AppContext.BaseDirectory;
            for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.GetFullPath(Path.Combine(dir, "models", ModelFolderName));
                if (IsCompleteModelDirectory(candidate)) return candidate;
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        catch { }
        return null;
    }

    static bool IsCompleteModelDirectory(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        if (!NonEmptyFile(Path.Combine(dir, "conv_frontend.onnx"))) return false;
        if (!NonEmptyFile(Path.Combine(dir, "encoder.int8.onnx"))) return false;
        if (!NonEmptyFile(Path.Combine(dir, "decoder.int8.onnx"))) return false;
        return ResolveTokenizerDirectory(dir) != null;
    }

    // On-disk layout verified for the 2026-03-25 release: tokenizer\vocab.json, tokenizer\merges.txt,
    // tokenizer\tokenizer_config.json. Also accept a flat model root in case the folder is repacked.
    static string ResolveTokenizerDirectory(string modelDir)
    {
        string nested = Path.Combine(modelDir, "tokenizer");
        if (NonEmptyFile(Path.Combine(nested, "vocab.json"))) return nested;
        if (NonEmptyFile(Path.Combine(modelDir, "vocab.json"))) return modelDir;
        return null;
    }

    static bool NonEmptyFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length > 0;
        }
        catch { return false; }
    }

    internal static bool EnsureLoaded(out string error)
    {
        if (Volatile.Read(ref recognizer) != null)
        {
            error = "";
            return true;
        }
        lock (LoadGate)
        {
            if (recognizer != null)
            {
                error = "";
                return true;
            }
            return LoadLocked("", out error);
        }
    }

    // Caller must hold LoadGate. When called from Decode it also holds DecodeGate, so swapping
    // and disposing the previous recognizer cannot race an active stream.
    static bool LoadLocked(string hotwords, out string error)
    {
        hotwords ??= "";
        if (recognizer != null)
        {
            // Dynamic app/tab hotwords change frequently; reloading the 0.6B model on every
            // drift costs hundreds of ms on the live path. Keep the loaded recognizer once
            // hotwords are set (allow a single empty->non-empty enrichment reload).
            if (loadedHotwords.Length != 0 || hotwords.Length == 0)
            {
                error = "";
                return true;
            }
        }
        try
        {
            string modelDir = ResolveModelDirectory();
            if (modelDir == null)
            {
                error = "model directory not found or incomplete (expected models\\" + ModelFolderName + ")";
                Program.Log("Qwen3-ASR unavailable: " + error);
                return false;
            }
            string tokenizerDir = ResolveTokenizerDirectory(modelDir);
            if (tokenizerDir == null)
            {
                error = "tokenizer files are missing";
                Program.Log("Qwen3-ASR unavailable: " + error);
                return false;
            }

            int threads = ResolveThreads();
            var config = new OfflineRecognizerConfig();
            config.FeatConfig.SampleRate = SampleRateHz;
            config.ModelConfig.Qwen3Asr.ConvFrontend = Path.Combine(modelDir, "conv_frontend.onnx");
            config.ModelConfig.Qwen3Asr.Encoder = Path.Combine(modelDir, "encoder.int8.onnx");
            config.ModelConfig.Qwen3Asr.Decoder = Path.Combine(modelDir, "decoder.int8.onnx");
            config.ModelConfig.Qwen3Asr.Tokenizer = tokenizerDir;
            config.ModelConfig.Qwen3Asr.MaxTotalLen = 512;
            config.ModelConfig.Qwen3Asr.MaxNewTokens = 128;
            config.ModelConfig.Qwen3Asr.Temperature = 0F;
            config.ModelConfig.Qwen3Asr.Seed = 42;
            config.ModelConfig.Qwen3Asr.Hotwords = hotwords;
            config.ModelConfig.Provider = "cpu";
            config.ModelConfig.NumThreads = threads;
            config.ModelConfig.Debug = 0;
            config.DecodingMethod = "greedy_search";

            var sw = Stopwatch.StartNew();
            var created = new OfflineRecognizer(config);
            var previous = recognizer;
            recognizer = created;
            loadedHotwords = hotwords;
            if (previous != null)
            {
                try { previous.Dispose(); } catch { }
            }
            Program.Log($"Qwen3-ASR loaded ({threads}t, cpu) in {sw.ElapsedMilliseconds} ms from {modelDir}");
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            Program.Log("Qwen3-ASR load failed: " + error);
            return false;
        }
    }

    static int ResolveThreads()
    {
        string raw = (Environment.GetEnvironmentVariable("FEATHER_QWEN3_THREADS") ?? "").Trim();
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int threads))
            return DefaultThreads;
        return Math.Clamp(threads, 1, 8);
    }

    /// <summary>
    /// Transcribes 16 kHz mono float samples. Returns empty text with 0 ms when disabled, unloaded,
    /// or on any failure; never throws. Audio longer than 20 s is trimmed to its most recent 20 s.
    /// When englishOnly is true (default), outputs that are mostly non-ASCII/CJK, bare "language",
    /// or punctuation-only noise are rejected and returned as empty text.
    /// </summary>
    internal static (string Text, long Ms) Transcribe(float[] samples, int sampleRate = SampleRateHz, string hotwords = null, bool englishOnly = true)
    {
        if (!Enabled) return ("", 0);
        var r = Decode(samples, sampleRate, hotwords);
        if (englishOnly && r.Text.Length > 0 && !IsUsableEnglish(r.Text))
        {
            Program.Log("Qwen3-ASR output rejected: non-English script or junk (chars=" + r.Text.Length.ToString(CultureInfo.InvariantCulture) + ")");
            return ("", r.Ms);
        }
        return (r.Text, r.Ms);
    }

    /// <summary>Multilingual benchmark entry point: same as Transcribe with englishOnly disabled.</summary>
    internal static (string Text, long Ms) TranscribeRaw(float[] samples, int sampleRate = SampleRateHz, string hotwords = null)
        => Transcribe(samples, sampleRate, hotwords, englishOnly: false);

    // Pure guard for English transcription: rejects empty/punctuation-only noise, the bare Qwen3
    // language-detection artifact "language", any CJK/kana/Hangul script, and outputs whose
    // letters are mostly non-ASCII. Plain digits are allowed.
    internal static bool IsUsableEnglish(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        string bare = span.ToString().Trim(' ', '\t', '\r', '\n', '.', ',', '!', '?', ';', ':', '"', '\'', '(', ')', '[', ']', '{', '}', '-', '_', '*', '\u2026', '\u2014', '\u2013');
        if (bare.Length == 0) return false;
        if (bare.Equals("language", StringComparison.OrdinalIgnoreCase)) return false;

        int letters = 0, asciiLetters = 0, nonAsciiLetters = 0, cjk = 0, digits = 0;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (char.IsHighSurrogate(c) && i + 1 < span.Length && char.IsLowSurrogate(span[i + 1]))
            {
                int cp = char.ConvertToUtf32(c, span[i + 1]);
                letters++;
                nonAsciiLetters++;
                if (IsCjkCodePoint(cp)) cjk++;
                i++;
                continue;
            }
            if (char.IsAsciiLetter(c)) { letters++; asciiLetters++; }
            else if (char.IsLetter(c))
            {
                letters++;
                nonAsciiLetters++;
                if (IsCjkCodePoint(c)) cjk++;
            }
            else if (char.IsAsciiDigit(c)) digits++;
        }
        if (cjk > 0) return false;
        if (letters == 0) return digits > 0;
        if (nonAsciiLetters * 2 > letters) return false;
        return asciiLetters > 0;
    }

    static bool IsCjkCodePoint(int cp) =>
        (cp >= 0x2E80 && cp <= 0x9FFF) ||   // CJK radicals, kana, bopomofo, unified ideographs
        (cp >= 0xAC00 && cp <= 0xD7AF) ||   // Hangul syllables
        (cp >= 0xF900 && cp <= 0xFAFF) ||   // CJK compatibility ideographs
        (cp >= 0xFF00 && cp <= 0xFFEF) ||   // fullwidth/halfwidth forms
        (cp >= 0x20000 && cp <= 0x2FA1F);   // CJK extension planes

    static (bool Ok, string Text, long Ms, string Error) Decode(float[] samples, int sampleRate, string hotwords)
    {
        try
        {
            if (samples == null || samples.Length == 0) return (true, "", 0, "");
            if (sampleRate <= 0) return (false, "", 0, "invalid sample rate");

            // Hard cap: never feed more than MaxAudioSeconds into a max_total_len=512 decoder.
            // Keep the tail (most recent audio) so long recordings still transcribe their ending.
            if (sampleRate != SampleRateHz)
            {
                long maxInput = (long)MaxAudioSamples * sampleRate / SampleRateHz;
                if (maxInput < 1) maxInput = 1;
                if (samples.Length > maxInput)
                {
                    int drop = samples.Length - (int)Math.Min((long)samples.Length, maxInput);
                    Program.Log(string.Format(CultureInfo.InvariantCulture,
                        "Qwen3-ASR audio trimmed: {0:0.0}s exceeds {1:0}s cap; keeping last {1:0}s",
                        samples.Length / (double)sampleRate, MaxAudioSeconds));
                    samples = samples[drop..];
                }
                samples = ResampleLinear(samples, sampleRate, SampleRateHz);
            }
            if (samples.Length == 0) return (true, "", 0, "");
            if (samples.Length > MaxAudioSamples)
            {
                Program.Log(string.Format(CultureInfo.InvariantCulture,
                    "Qwen3-ASR audio trimmed: {0:0.0}s exceeds {1:0}s cap; keeping last {1:0}s",
                    samples.Length / (double)SampleRateHz, MaxAudioSeconds));
                samples = samples[^MaxAudioSamples..];
            }

            samples = SanitizeSamples(samples);
            string safeHotwords = SanitizeHotwords(hotwords);

            lock (DecodeGate)
            {
                lock (LoadGate)
                {
                    if (!LoadLocked(safeHotwords, out string loadError))
                        return (false, "", 0, loadError);
                }
                var rec = Volatile.Read(ref recognizer);
                if (rec == null) return (false, "", 0, "recognizer not loaded");

                var sw = Stopwatch.StartNew();
                try
                {
                    using var stream = rec.CreateStream();
                    stream.AcceptWaveform(SampleRateHz, samples);
                    rec.Decode(stream);
                    string text = (stream.Result.Text ?? "").Trim();
                    return (true, text, sw.ElapsedMilliseconds, "");
                }
                catch (Exception ex)
                {
                    string msg = ex.GetBaseException().Message;
                    Program.Log("Qwen3-ASR decode failed; resetting recognizer: " + msg);
                    ResetLocked();
                    return (false, "", sw.ElapsedMilliseconds, msg);
                }
            }
        }
        catch (Exception ex)
        {
            string msg = ex.GetBaseException().Message;
            Program.Log("Qwen3-ASR transcribe failed: " + msg);
            return (false, "", 0, msg);
        }
    }

    static float[] SanitizeSamples(float[] input)
    {
        bool clean = true;
        for (int i = 0; i < input.Length; i++)
        {
            float v = input[i];
            if (!float.IsFinite(v) || v > 1F || v < -1F) { clean = false; break; }
        }
        if (clean) return input;
        var output = new float[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            float v = input[i];
            output[i] = float.IsFinite(v) ? Math.Clamp(v, -1F, 1F) : 0F;
        }
        return output;
    }

    /// <summary>Pure linear resampler; used for non-16 kHz callers and WAV files.</summary>
    internal static float[] ResampleLinear(float[] input, int fromRate, int toRate)
    {
        if (input == null || input.Length == 0 || fromRate <= 0 || toRate <= 0) return Array.Empty<float>();
        if (fromRate == toRate) return input;
        long outLenLong = ((long)input.Length * toRate + fromRate / 2) / fromRate;
        int outLen = (int)Math.Min(outLenLong, (long)MaxAudioSamples + SampleRateHz);
        var output = new float[outLen];
        double step = (double)fromRate / toRate;
        for (int i = 0; i < outLen; i++)
        {
            double pos = i * step;
            int i0 = (int)pos;
            if (i0 < 0) i0 = 0;
            if (i0 >= input.Length) i0 = input.Length - 1;
            int i1 = Math.Min(i0 + 1, input.Length - 1);
            float frac = (float)(pos - i0);
            float a = float.IsFinite(input[i0]) ? input[i0] : 0F;
            float b = float.IsFinite(input[i1]) ? input[i1] : 0F;
            output[i] = a + (b - a) * frac;
        }
        return output;
    }

    // Rejects any hotword text that is over 180 chars (after cleanup/dedupe), carries a secret,
    // names a privacy-blocked app, or would be altered by redaction. Never logs the rejected content.
    static string SanitizeHotwords(string hotwords)
    {
        if (string.IsNullOrWhiteSpace(hotwords)) return "";
        string raw = hotwords.Trim();
        if (raw.Length > MaxHotwordsInputChars)
        {
            Program.Log("Qwen3-ASR hotwords ignored: input longer than " + MaxHotwordsInputChars.ToString(CultureInfo.InvariantCulture) + " chars");
            return "";
        }

        // Strip control chars, collapse whitespace, split on phrase separators, and dedupe
        // both phrases and repeated words case-insensitively (order preserved).
        var seenWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPhrases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var phrases = new List<string>();
        var wordSb = new StringBuilder();
        var phraseSb = new StringBuilder();

        void FlushWord()
        {
            if (wordSb.Length == 0) return;
            string word = wordSb.ToString();
            wordSb.Clear();
            if (!seenWords.Add(word)) return;
            if (phraseSb.Length > 0) phraseSb.Append(' ');
            phraseSb.Append(word);
        }

        void FlushPhrase()
        {
            FlushWord();
            if (phraseSb.Length == 0) return;
            string phrase = phraseSb.ToString();
            phraseSb.Clear();
            if (seenPhrases.Add(phrase)) phrases.Add(phrase);
        }

        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c is ',' or ';' or '|' or '\n' or '\r')
            {
                FlushPhrase();
                continue;
            }
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                FlushWord();
                continue;
            }
            wordSb.Append(c);
        }
        FlushPhrase();
        string normalized = string.Join(", ", phrases);
        if (normalized.Length == 0) return "";
        if (PrivacyRedactor.HasSecret(normalized))
        {
            Program.Log("Qwen3-ASR hotwords rejected: sensitive content");
            return "";
        }
        for (int i = 0; i < phrases.Count; i++)
        {
            bool blocked;
            try { blocked = PrivacyAppPolicy.IsPrivacyBlocked(phrases[i], phrases[i]); }
            catch { blocked = true; }
            if (blocked)
            {
                Program.Log("Qwen3-ASR hotwords rejected: privacy-blocked app name");
                return "";
            }
        }
        string redacted;
        try { redacted = PrivacyRedactor.RedactText(normalized) ?? ""; }
        catch { redacted = "[REDACTED]"; }
        if (!string.Equals(redacted, normalized, StringComparison.Ordinal) ||
            redacted.IndexOf("[REDACTED", StringComparison.OrdinalIgnoreCase) >= 0 ||
            PrivacyRedactor.HasSecret(redacted))
        {
            Program.Log("Qwen3-ASR hotwords rejected: sensitive content");
            return "";
        }
        if (normalized.Length > MaxHotwordsChars)
        {
            // Keep whole leading phrases that fit the 180-char cap instead of discarding the
            // entire dynamic app/tab hotword list whenever it grows past the limit.
            var kept = new List<string>();
            int len = 0;
            for (int i = 0; i < phrases.Count; i++)
            {
                string phrase = phrases[i];
                int next = len + (kept.Count > 0 ? 2 : 0) + phrase.Length;
                if (next > MaxHotwordsChars) break;
                kept.Add(phrase);
                len = next;
            }
            if (kept.Count == 0)
            {
                Program.Log("Qwen3-ASR hotwords ignored: longer than " + MaxHotwordsChars.ToString(CultureInfo.InvariantCulture) + " chars");
                return "";
            }
            string truncated = string.Join(", ", kept);
            if (truncated.Length == 0 || truncated.Length > MaxHotwordsChars) return "";
            return truncated;
        }
        return redacted;
    }

    /// <summary>
    /// Fire-and-forget background warmup: loads the model if needed and runs a tiny 0.25 s silence
    /// decode under DecodeGate so the first real tiebreak call has no ONNX cold-start jitter.
    /// Safe to call repeatedly; never throws and does nothing when FEATHER_QWEN3_ASR is not 1.
    /// </summary>
    internal static void WarmupAsync(string hotwords = null)
    {
        try
        {
            if (!Enabled) return;
            if (Interlocked.CompareExchange(ref warmupStarted, 1, 0) != 0) return;
            var thread = new Thread(() => WarmupWorker(hotwords)) { IsBackground = true, Name = "FeatherQwen3Warmup" };
            thread.Start();
        }
        catch
        {
            Volatile.Write(ref warmupStarted, 0);
        }
    }

    static void WarmupWorker(string hotwords)
    {
        try
        {
            if (!Enabled) { Volatile.Write(ref warmupStarted, 0); return; }
            string safeHotwords = SanitizeHotwords(hotwords);
            lock (DecodeGate)
            {
                lock (LoadGate)
                {
                    if (!LoadLocked(safeHotwords, out _))
                    {
                        Volatile.Write(ref warmupStarted, 0);
                        return;
                    }
                }
                var rec = Volatile.Read(ref recognizer);
                if (rec == null) { Volatile.Write(ref warmupStarted, 0); return; }
                var silence = new float[SampleRateHz / 4];
                var sw = Stopwatch.StartNew();
                try
                {
                    using var stream = rec.CreateStream();
                    stream.AcceptWaveform(SampleRateHz, silence);
                    rec.Decode(stream);
                    Program.Log("Qwen3-ASR warmup decode done in " + sw.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms");
                }
                catch (Exception ex)
                {
                    Program.Log("Qwen3-ASR warmup decode failed; resetting recognizer: " + ex.GetBaseException().Message);
                    lock (LoadGate) ResetLocked();
                }
            }
        }
        catch
        {
            Volatile.Write(ref warmupStarted, 0);
        }
    }

    /// <summary>
    /// Manual benchmark helper; never called during startup. Uses the provided WAV, or
    /// test_wavs\noise1-en.wav inside the model folder when present. Runs one warmup decode plus one timed decode.
    /// </summary>
    internal static (bool Ok, string Summary) SelfCheckAndBench(string wavPath = null)
    {
        try
        {
            string path = string.IsNullOrWhiteSpace(wavPath) ? null : wavPath.Trim();
            if (path == null)
            {
                string modelDir = ResolveModelDirectory();
                if (modelDir == null) return (false, "model directory not found or incomplete");
                string defaultWav = Path.Combine(modelDir, "test_wavs", "noise1-en.wav");
                if (File.Exists(defaultWav)) path = defaultWav;
            }
            if (path == null || !File.Exists(path))
                return (false, "no test wav found (pass wavPath or place test_wavs\\noise1-en.wav in the model folder)");
            if (!TryReadWavMono16k(path, out float[] samples, out string wavError))
                return (false, "wav read failed: " + wavError);
            if (samples.Length == 0) return (false, "wav is empty");
            if (samples.Length > MaxAudioSamples)
            {
                Program.Log(string.Format(CultureInfo.InvariantCulture,
                    "Qwen3-ASR self-check audio trimmed: {0:0.0}s exceeds {1:0}s cap; keeping last {1:0}s",
                    samples.Length / (double)SampleRateHz, MaxAudioSeconds));
                samples = samples[^MaxAudioSamples..];
            }

            var warm = Decode(samples, SampleRateHz, null);
            if (!warm.Ok) return (false, "warmup decode failed: " + warm.Error);
            var timed = Decode(samples, SampleRateHz, null);
            if (!timed.Ok) return (false, "timed decode failed: " + timed.Error);

            long audioMs = samples.Length * 1000L / SampleRateHz;
            double rtf = audioMs > 0 ? (double)timed.Ms / audioMs : 0;
            string snippet = RedactedSnippet(timed.Text, 80);
            string summary = string.Format(CultureInfo.InvariantCulture,
                "ms={0} audio_ms={1} rtf={2:0.000} chars={3} text='{4}'",
                timed.Ms, audioMs, rtf, timed.Text.Length, snippet);
            Program.Log("Qwen3-ASR self-check: " + summary);
            return (!string.IsNullOrWhiteSpace(timed.Text), summary);
        }
        catch (Exception ex)
        {
            string msg = ex.GetBaseException().Message;
            Program.Log("Qwen3-ASR self-check failed: " + msg);
            return (false, "self-check failed: " + msg);
        }
    }

    static string RedactedSnippet(string text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string safe;
        try { safe = PrivacyRedactor.RedactText(text) ?? ""; }
        catch { safe = "[REDACTED]"; }
        var sb = new StringBuilder(Math.Min(safe.Length, maxChars + 1));
        for (int i = 0; i < safe.Length; i++)
        {
            char c = safe[i];
            char outC = char.IsControl(c) || char.IsWhiteSpace(c) ? ' ' : c;
            if (outC == ' ' && sb.Length > 0 && sb[^1] == ' ') continue;
            sb.Append(outC);
        }
        string collapsed = sb.ToString().Trim();
        return collapsed.Length <= maxChars ? collapsed : collapsed[..maxChars] + "…";
    }

    // Minimal RIFF/WAVE reader: PCM 8/16/24/32-bit and IEEE float 32-bit, any channel count up to 8,
    // downmixed to mono and linearly resampled to 16 kHz.
    static bool TryReadWavMono16k(string path, out float[] samples, out string error)
    {
        samples = null;
        error = "";
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) { error = "file not found"; return false; }
            if (fi.Length < 44) { error = "file too small"; return false; }
            if (fi.Length > MaxWavBytes) { error = "file too large"; return false; }
            byte[] bytes = File.ReadAllBytes(path);
            if (!TagMatches(bytes, 0, "RIFF") || !TagMatches(bytes, 8, "WAVE"))
            { error = "not a RIFF/WAVE file"; return false; }

            int format = 0, channels = 0, rate = 0, bits = 0;
            int dataOffset = -1, dataLength = 0;
            int pos = 12;
            while (pos + 8 <= bytes.Length)
            {
                int chunkSize = BitConverter.ToInt32(bytes, pos + 4);
                int body = pos + 8;
                if (chunkSize < 0) { error = "invalid chunk size"; return false; }
                if (TagMatches(bytes, pos, "fmt "))
                {
                    if (chunkSize < 16 || (long)body + chunkSize > bytes.Length) { error = "truncated fmt chunk"; return false; }
                    format = BitConverter.ToUInt16(bytes, body);
                    channels = BitConverter.ToUInt16(bytes, body + 2);
                    rate = BitConverter.ToInt32(bytes, body + 4);
                    bits = BitConverter.ToUInt16(bytes, body + 14);
                    if (format == 0xFFFE && chunkSize >= 40)
                        format = BitConverter.ToUInt16(bytes, body + 24);
                }
                else if (TagMatches(bytes, pos, "data"))
                {
                    dataOffset = body;
                    dataLength = (int)Math.Min((long)chunkSize, bytes.Length - body);
                    break;
                }
                long next = (long)body + chunkSize + (chunkSize & 1);
                if (next > bytes.Length) break;
                pos = (int)next;
            }
            if (format == 0 || channels <= 0 || channels > 8 || rate <= 0 || bits <= 0)
            { error = "missing or invalid fmt chunk"; return false; }
            if (dataOffset < 0 || dataLength <= 0) { error = "missing data chunk"; return false; }

            int bytesPerSample = bits / 8;
            if (bytesPerSample <= 0) { error = "invalid bit depth"; return false; }
            int frameBytes = bytesPerSample * channels;
            bool isFloat = format == 3 && bits == 32;
            bool isPcm = format == 1 && (bits == 8 || bits == 16 || bits == 24 || bits == 32);
            if (!isFloat && !isPcm) { error = $"unsupported wav format {format}/{bits}-bit"; return false; }

            int frames = dataLength / frameBytes;
            if (frames <= 0) { error = "no audio frames"; return false; }
            var mono = new float[frames];
            for (int f = 0; f < frames; f++)
            {
                int baseOff = dataOffset + f * frameBytes;
                float sum = 0F;
                for (int c = 0; c < channels; c++)
                {
                    int off = baseOff + c * bytesPerSample;
                    float v;
                    if (isFloat)
                        v = BitConverter.ToSingle(bytes, off);
                    else if (bits == 8)
                        v = (bytes[off] - 128) / 128F;
                    else if (bits == 16)
                        v = BitConverter.ToInt16(bytes, off) / 32768F;
                    else if (bits == 24)
                    {
                        int raw = bytes[off] | (bytes[off + 1] << 8) | ((sbyte)bytes[off + 2] << 16);
                        v = raw / 8388608F;
                    }
                    else
                        v = BitConverter.ToInt32(bytes, off) / 2147483648F;
                    if (!float.IsFinite(v)) v = 0F;
                    sum += v;
                }
                mono[f] = sum / channels;
            }
            if (rate != SampleRateHz)
            {
                long maxInput = (long)MaxAudioSamples * rate / SampleRateHz;
                if (mono.Length > maxInput)
                    mono = mono[(mono.Length - (int)maxInput)..];
                samples = ResampleLinear(mono, rate, SampleRateHz);
            }
            else samples = mono;
            if (samples.Length == 0) { error = "resampled audio is empty"; return false; }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    static bool TagMatches(byte[] bytes, int offset, string tag)
    {
        if (offset < 0 || offset + tag.Length > bytes.Length) return false;
        for (int i = 0; i < tag.Length; i++)
            if (bytes[offset + i] != (byte)tag[i]) return false;
        return true;
    }

    static void ResetLocked()
    {
        try { recognizer?.Dispose(); } catch { }
        recognizer = null;
        loadedHotwords = "";
        Volatile.Write(ref warmupStarted, 0);
    }

    /// <summary>Releases the loaded recognizer. Safe to call repeatedly; a later EnsureLoaded reloads it.</summary>
    internal static void Dispose()
    {
        lock (DecodeGate)
        {
            lock (LoadGate) ResetLocked();
        }
    }
}
