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
    const string DefaultPrompt = "Feather, browser, Notepad, Calculator, File Explorer, Settings, Terminal, open, click on, close, type, scroll down, scroll up, new tab, close tab, next tab, previous tab, refresh, go back, pause, resume, mute, unmute, volume, percent, skip, seek, rewind, fast forward, full screen, address bar, stop working, lightning mode.";
    static string Prompt
    {
        get
        {
            string basePrompt = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FEATHER_ASR_PROMPT"))
                ? DefaultPrompt
                : Environment.GetEnvironmentVariable("FEATHER_ASR_PROMPT").Trim();
            string extra = Actions.GetDynamicAsrTerms();
            if (string.IsNullOrEmpty(extra)) return basePrompt;
            string combined = basePrompt.TrimEnd('.') + ", " + extra + ".";
            return combined.Length <= 420 ? combined : combined[..420];
        }
    }

    static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMilliseconds(3500),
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

    internal static string TryTranscribe(byte[] wavBytes)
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
            form.Add(new StringContent("json"), "response_format");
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
            if (doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                return t.GetString()?.Trim();
        }
        catch (Exception ex)
        {
            Program.Log("WhisperServer error: " + ex.Message);
            lock (ProcLock) { ready = false; }
        }
        return null;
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
