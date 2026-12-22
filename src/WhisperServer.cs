using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Manages an optional local GPU whisper.cpp HTTP server (whisper-server.exe + ggml-large-v3-turbo-q5_0.bin).
/// Gives unlimited, zero-rate-limit Whisper-large-v3-turbo transcription with custom prompt conditioning
/// while keeping Parakeet v2 for instant live partials and fallback.
/// </summary>
internal static class WhisperServer
{
    const int Port = 8178;
    const string BaseUrl = "http://127.0.0.1:8178";
    const string DefaultPrompt = "Feather, Ultrafast, ChatGPT, Brave, Chrome, Spotify, Discord, Antigravity, Notepad, Calculator, File Explorer, Settings, Terminal.";
    static readonly HashSet<string> ContextStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Close", "Minimize", "Maximize", "Restore", "Back", "Forward", "Refresh", "Reload",
        "Search", "Settings", "Window", "Menu", "Home", "More", "Share", "Like", "Save", "Open",
        "File", "Edit", "View", "Help", "Tools", "Tabs", "Page", "New", "Tab", "Cancel", "Submit",
        "Next", "Prev", "Previous", "Copy", "Paste", "Delete", "Play", "Pause", "Stop", "Mute",
        "Brave", "Chrome", "Edge", "Firefox", "Microsoft", "Windows", "Google", "Https", "Http",
        "Com", "Org", "Net", "Address", "Notifications", "Profile", "Account", "Sign", "Login"
    };

    internal static string ExtractContextTerms(string windowTitle, IReadOnlyList<UiaBridge.ElementInfo> uiElements, int maxTerms = 6)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var terms = new List<string>(maxTerms);
        void AddFrom(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || terms.Count >= maxTerms) return;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"\b[A-Z][A-Za-z0-9]{3,20}\b"))
            {
                if (terms.Count >= maxTerms) return;
                string tok = m.Value;
                if (ContextStopWords.Contains(tok) || System.Text.RegularExpressions.Regex.IsMatch(tok, @"^[0-9A-Fa-f]{6,}$")) continue;
                if (seen.Add(tok)) terms.Add(tok);
            }
        }
        AddFrom(windowTitle);
        if (uiElements != null)
        {
            int cap = Math.Min(uiElements.Count, 24);
            for (int i = 0; i < cap && terms.Count < maxTerms; i++)
                AddFrom(uiElements[i].Name);
        }
        return string.Join(", ", terms);
    }

    internal static string Prompt
    {
        get
        {
            string basePrompt = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FEATHER_ASR_PROMPT"))
                ? DefaultPrompt
                : Environment.GetEnvironmentVariable("FEATHER_ASR_PROMPT").Trim();
            string tabs = UiaBridge.GetOpenBrowserTabTerms();
            string ctx = "";
            if (Actions.ForegroundWindowOverride == null)
            {
                try
                {
                    IntPtr fg = Actions.ForegroundWindow();
                    var cached = SpeculativeCache.PeekForWindow(fg);
                    ctx = ExtractContextTerms(Actions.WindowTitle(fg), cached?.elements);
                }
                catch { }
            }
            string extra = Actions.GetDynamicAsrTerms();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var parts = new List<string>();
            int len = 0;
            foreach (string src in new[] { basePrompt.TrimEnd('.'), tabs, ctx, extra })
            {
                if (string.IsNullOrWhiteSpace(src)) continue;
                foreach (string raw in src.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (raw.Length < 2 || !seen.Add(raw)) continue;
                    int next = len + (parts.Count > 0 ? 2 : 0) + raw.Length;
                    if (next > 280) break;
                    parts.Add(raw);
                    len = next;
                }
            }
            return parts.Count == 0 ? basePrompt : string.Join(", ", parts) + ".";
        }
    }

    static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMilliseconds(2800),
    };
    static readonly object ProcLock = new();
    static Process proc;
    static string exePath;
    static string modelPath;
    static bool disabled;
    static bool startFailed;
    static long lastFailTick;
    static volatile bool ready;

    static void Resolve()
    {
        if (exePath != null) return;
        string env = Environment.GetEnvironmentVariable("FEATHER_LOCAL_WHISPER");
        if (env == "0" || string.Equals(env, "false", StringComparison.OrdinalIgnoreCase))
        {
            disabled = true;
            exePath = "";
            return;
        }
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            string root = Path.Combine(dir, "models", "whisper-cpp");
            if (Directory.Exists(root))
            {
                string model = Directory.EnumerateFiles(root, "ggml-*.bin", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(p => p.Contains("large-v3-turbo", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault();
                string binDir = Path.Combine(root, "bin");
                string exe = Directory.Exists(binDir)
                    ? Directory.EnumerateFiles(binDir, "whisper-server.exe", SearchOption.AllDirectories).FirstOrDefault()
                    : null;
                if (model != null && exe != null)
                {
                    exePath = exe;
                    modelPath = model;
                    return;
                }
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        exePath = "";
    }

    internal static bool IsAvailable
    {
        get
        {
            Resolve();
            if (disabled || string.IsNullOrEmpty(exePath) || string.IsNullOrEmpty(modelPath)) return false;
            if (startFailed && Environment.TickCount64 - lastFailTick < 30_000) return false;
            return File.Exists(exePath) && File.Exists(modelPath);
        }
    }

    internal static bool IsReady => ready && proc != null && !proc.HasExited;

    internal static void PrewarmAsync()
    {
        if (!IsAvailable) return;
        _ = Task.Run(() => EnsureRunning());
    }

    static bool EnsureRunning()
    {
        if (ready && proc != null && !proc.HasExited) return true;
        lock (ProcLock)
        {
            if (ready && proc != null && !proc.HasExited) return true;
            KillLocked();
            if (!IsAvailable) return false;
            try
            {
                // If an external whisper-server is already up on the port, reuse it cleanly.
                if (Probe()) { ready = true; return true; }
                string bootPrompt = Prompt;
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"-m \"{modelPath}\" --host 127.0.0.1 --port {Port} -l en -t 4 -bs 1 -bo 1 -fa -nf -sns -mc 0 -nth 0.60 -et 2.40 -lpt -1.00 --no-timestamps --prompt \"{bootPrompt.Replace("\"", "")}\"",
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                var p = Process.Start(psi);
                if (p == null) { MarkFail("Process.Start returned null"); return false; }
                JobObject.Assign(p);
                Program.Log($"WhisperServer boot prompt len={bootPrompt.Length}");
                p.OutputDataReceived += (_, _) => { };
                p.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data) &&
                        !e.Data.StartsWith("system_info:", StringComparison.OrdinalIgnoreCase) &&
                        (e.Data.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                         e.Data.Contains("CUDA", StringComparison.OrdinalIgnoreCase) ||
                         e.Data.Contains("listening", StringComparison.OrdinalIgnoreCase)))
                        Program.Log("[whisper] " + e.Data);
                };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                proc = p;
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(15))
                {
                    if (p.HasExited) { MarkFail($"exited {p.ExitCode}"); return false; }
                    if (Probe())
                    {
                        ready = true;
                        startFailed = false;
                        Program.Log($"WhisperServer ready in {sw.ElapsedMilliseconds} ms ({Path.GetFileName(modelPath)})");
                        return true;
                    }
                    Thread.Sleep(100);
                }
                MarkFail("startup timeout");
                KillLocked();
                return false;
            }
            catch (Exception ex)
            {
                MarkFail(ex.Message);
                KillLocked();
                return false;
            }
        }
    }

    static bool Probe()
    {
        try
        {
            using var resp = Http.GetAsync(BaseUrl + "/").GetAwaiter().GetResult();
            return (int)resp.StatusCode < 500;
        }
        catch { return false; }
    }

    internal sealed record WhisperResult(string Text, double AvgLogProb, double NoSpeechProb, double MinWordProb, int WordCount, double DurationSec);

    internal static string TryTranscribe(byte[] wavBytes) => TryTranscribeDetailed(wavBytes)?.Text;

    internal static WhisperResult TryTranscribeDetailed(byte[] wavBytes)
    {
        if (wavBytes == null || wavBytes.Length < 44 || !IsAvailable) return null;
        if (!IsReady && !EnsureRunning()) return null;
        try
        {
            using var form = new MultipartFormDataContent();
            var audio = new ByteArrayContent(wavBytes);
            audio.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/wav");
            form.Add(audio, "file", "audio.wav");
            form.Add(new StringContent("0.0"), "temperature");
            form.Add(new StringContent("verbose_json"), "response_format");
            form.Add(new StringContent("en"), "language");
            form.Add(new StringContent(Prompt), "prompt");
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/inference") { Content = form };
            using var resp = Http.Send(req);
            if (!resp.IsSuccessStatusCode)
            {
                Program.Log($"WhisperServer HTTP {(int)resp.StatusCode}");
                return null;
            }
            using var stream = resp.Content.ReadAsStream();
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            string text = root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString()?.Trim() ?? "") : "";
            double duration = root.TryGetProperty("duration", out var dur) && dur.TryGetDouble(out double d) ? d : 0;
            double avgLp = 0, noSpeech = 0, minWp = 1.0;
            int segCount = 0;
            bool sawWord = false;
            if (root.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
            {
                foreach (var seg in segs.EnumerateArray())
                {
                    if (seg.TryGetProperty("avg_logprob", out var lp) && lp.TryGetDouble(out double lpv)) { avgLp += lpv; segCount++; }
                    if (seg.TryGetProperty("no_speech_prob", out var ns) && ns.TryGetDouble(out double nsv)) noSpeech = Math.Max(noSpeech, nsv);
                    if (seg.TryGetProperty("words", out var words) && words.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var wd in words.EnumerateArray())
                        {
                            if (wd.TryGetProperty("probability", out var wp) && wp.TryGetDouble(out double wpv))
                            {
                                sawWord = true;
                                if (wpv < minWp) minWp = wpv;
                            }
                        }
                    }
                }
            }
            if (segCount > 0) avgLp /= segCount;
            if (!sawWord) minWp = -1;
            int wc = string.IsNullOrWhiteSpace(text) ? 0 : text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            return new WhisperResult(text, avgLp, noSpeech, minWp, wc, duration);
        }
        catch (Exception ex)
        {
            Program.Log("WhisperServer error: " + ex.Message);
            lock (ProcLock) { ready = false; }
        }
        return null;
    }

    internal static (string text, string reason) SelectWhisperOrParakeet(WhisperResult w, string parakeetText)
    {
        if (w == null) return (parakeetText ?? "", "whisper-null");
        string p = (parakeetText ?? "").Trim();
        int pWords = p.Length == 0 ? 0 : p.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (w.NoSpeechProb >= 0.70)
            return (pWords > 0 && !SherpaAsr.IsBackchannelOrFiller(p) ? p : "", $"nsp={w.NoSpeechProb:0.00}");
        // Runaway monologue hallucination on short audio (e.g. 17 words in 2-3 s while Parakeet heard <=5 words).
        if (w.DurationSec > 0 && w.DurationSec <= 4.5 && w.WordCount > Math.Max(12, pWords * 2 + 5))
            return (pWords > 0 && !SherpaAsr.IsBackchannelOrFiller(p) ? p : "", $"runaway({w.WordCount}w/{w.DurationSec:0.0}s vs p={pWords}w)");
        if (w.AvgLogProb < -0.75 && pWords > 0 && !SherpaAsr.IsBackchannelOrFiller(p))
            return (p, $"low-alp({w.AvgLogProb:0.00})");
        // Drop weak uncorroborated Whisper room-noise guesses when Parakeet heard nothing or filler.
        if ((pWords == 0 || SherpaAsr.IsBackchannelOrFiller(p)) &&
            ((w.MinWordProb >= 0 && w.MinWordProb < 0.25 && w.AvgLogProb < -0.45) || w.AvgLogProb < -0.65))
            return ("", $"weak-uncorr(alp={w.AvgLogProb:0.00},wp={w.MinWordProb:0.00})");
        return (w.Text ?? "", "whisper");
    }

    static void MarkFail(string err)
    {
        startFailed = true;
        lastFailTick = Environment.TickCount64;
        ready = false;
        Program.Log("WhisperServer start failed: " + err);
    }

    static void KillLocked()
    {
        ready = false;
        try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        try { proc?.Dispose(); } catch { }
        proc = null;
    }

    internal static void Shutdown()
    {
        lock (ProcLock) KillLocked();
    }
}
