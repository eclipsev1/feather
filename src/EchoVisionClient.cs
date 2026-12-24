using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Optional local GPU vision backend powered by local GGUF vision weights via llama-server.exe.
/// Strictly opt-in (FEATHER_ECHO=1 or config.json enableEchoVision=true) and requires user-supplied local weights.
/// Implements:
/// 1) KV-prewarmed click grounding (cache_prompt=true, 1024px q=82 single ViT tile -> 218 tokens, ~264 ms cached)
/// 2) Diff-gated 2-frame before/after yes/no check (fixes identical-frame 'yes' false positive)
/// 3) Optional 1-step local planner helper (FEATHER_ECHO_PLAN=1) + 0.92-confidence close-up zoom refine
/// </summary>
internal static class EchoVisionClient
{
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(25) };
    static readonly object ProcGate = new();
    static readonly object WarmGate = new();
    static readonly SemaphoreSlim SlotGate = new(1, 1);
    internal static readonly SemaphoreSlim BackendStartGate = new(1, 1);
    const int MaxResponseBytes = 8 * 1024 * 1024;

    static Process serverProc;
    static long lastUseTick;
    static long lastPrewarmAttemptTick;
    static long idleTimerActive;
    static byte[] warmJpeg;
    static byte[] warmSig;
    static int warmW, warmH;
    static long warmAtTick;
    static CancellationTokenSource prewarmCts;
    static int prewarmInflight;

    static readonly Regex CoordRx = new(@"^\s*(\d{1,4})\s*[, ]\s*(\d{1,4})", RegexOptions.Compiled);
    static readonly Regex SafeClickRx = new(@"^\s*(?:double\s+click|right\s+click|move\s+mouse|click|tap|press)(?:\s+on)?\s*:\s*([^\r\n;|]+)(?:\s*\|\s*(\d{1,4})\s*[, ]\s*(\d{1,4}))?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TypeRx = new(@"^\s*type\s*:\s*([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex KeyRx = new(@"^\s*(?:press|key|hotkey)\s*:\s*([a-z0-9_+ ]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ScrollRx = new(@"^\s*scroll\s*:\s*(up|down)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex DragRx = new(@"^\s*drag\s*:\s*([^\r\n;|]+)\s*\|\s*(\d{1,4})\s*[, ]\s*(\d{1,4})\s+to\s+(\d{1,4})\s*[, ]\s*(\d{1,4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // GBNF grammars matching MIT Freefall / Echo (freefall/live/grammars.py) so echo-vision-1 emits tight 8-token replies.
    internal const string GrammarGround = "root ::= \"none\" | [0-9]{3} \" \" [0-9]{3}";
    internal const string GrammarCheck = "root ::= \"yes\" | \"no\"";
    internal const string GrammarNext =
        "root ::= point | drag | input | scroll | \"done\"\n" +
        "point ::= (\"click\" | \"double click\" | \"right click\" | \"move mouse\") \": \" text \" | \" xy\n" +
        "drag ::= \"drag: \" text \" | \" xy \" to \" xy\n" +
        "input ::= (\"type\" | \"key\") \": \" text\n" +
        "scroll ::= \"scroll: \" (\"up\" | \"down\")\n" +
        "text ::= [^\\x00-\\x1f\\x7f-\\x9f|\\u2028\\u2029]{1,200}\n" +
        "xy ::= [0-9]{3} \" \" [0-9]{3}";

    static volatile bool externalEchoAttached;
    static long lastExternalProbeTick;
    static readonly int EchoAppPort = 8081;

    internal sealed record EchoPlanAction(string Kind, string Label = "", string Text = "", string Key = "", (int nx, int ny)? NormPt = null, (int nx, int ny)? EndNormPt = null);

    internal static EchoPlanAction TryParsePlanStep(string raw, string goal = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.Contains("needs_cloud", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("delete", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("remove", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("erase", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("checkout", StringComparison.OrdinalIgnoreCase))
            return null;
        if (Regex.IsMatch(trimmed, @"^(?:done|finished|complete|nothing\s+else)\b", RegexOptions.IgnoreCase))
            return new EchoPlanAction("done");
        var tm = TypeRx.Match(trimmed);
        if (tm.Success)
        {
            string txt = tm.Groups[1].Value.Split('|')[0].Trim().Trim('"', '\'');
            if (txt.Length > 0 && txt.Length <= 120) return new EchoPlanAction("type", Text: txt);
        }
        var sm = ScrollRx.Match(trimmed);
        if (sm.Success)
            return new EchoPlanAction("scroll", Label: sm.Groups[1].Value.ToLowerInvariant());
        var km = KeyRx.Match(trimmed);
        if (km.Success)
        {
            string k = km.Groups[1].Value.Trim().ToLowerInvariant().Replace(" ", "");
            if (k is "enter" or "return" or "ctrl+t" or "ctrl+l" or "ctrl+r" or "ctrl+w" or "ctrl+s" or "ctrl+z" or "ctrl+a" or "left" or "right" or "up" or "down" or "pageup" or "pagedown" or "esc" or "escape" or "f11")
                return new EchoPlanAction("press", Key: k switch { "return" => "enter", "escape" => "esc", _ => k });
        }
        var dm = DragRx.Match(trimmed);
        if (dm.Success &&
            int.TryParse(dm.Groups[2].Value, out int dx1) && int.TryParse(dm.Groups[3].Value, out int dy1) &&
            int.TryParse(dm.Groups[4].Value, out int dx2) && int.TryParse(dm.Groups[5].Value, out int dy2) &&
            dx1 is >= 0 and <= 1000 && dy1 is >= 0 and <= 1000 &&
            dx2 is >= 0 and <= 1000 && dy2 is >= 0 and <= 1000)
        {
            string dlbl = dm.Groups[1].Value.Trim().Trim('"', '\'', '.');
            if (dlbl.Length > 0 && !UiaBridge.IsHighRisk(dlbl) && !AgentLoop.IsUnrequestedPopupOrReset(dlbl, goal ?? ""))
                return new EchoPlanAction("drag", Label: dlbl, NormPt: (dx1, dy1), EndNormPt: (dx2, dy2));
        }
        if (TryParsePlanClick(trimmed, out string lbl, out var pt, goal))
        {
            string verb = trimmed.StartsWith("double click", StringComparison.OrdinalIgnoreCase) ? "double_click"
                : trimmed.StartsWith("right click", StringComparison.OrdinalIgnoreCase) ? "right_click"
                : trimmed.StartsWith("move mouse", StringComparison.OrdinalIgnoreCase) ? "move"
                : "click";
            return new EchoPlanAction(verb, Label: lbl, NormPt: pt);
        }
        return null;
    }

    /// <summary>Port of MIT Freefall swoop.digit_confidence: weakest logprob across trailing coordinate digits.</summary>
    internal static double? ComputeDigitConfidence(JsonElement choice)
    {
        if (!choice.TryGetProperty("message", out var msg) || !msg.TryGetProperty("content", out var cont)) return null;
        string content = cont.ValueKind == JsonValueKind.String ? (cont.GetString() ?? "") : "";
        if (!choice.TryGetProperty("logprobs", out var lpObj) || lpObj.ValueKind != JsonValueKind.Object ||
            !lpObj.TryGetProperty("content", out var lpArr) || lpArr.ValueKind != JsonValueKind.Array) return null;
        var entries = new List<(string token, double logprob)>();
        for (int i = 0; i < lpArr.GetArrayLength(); i++)
        {
            var entry = lpArr[i];
            if (!entry.TryGetProperty("token", out var tokEl) || tokEl.ValueKind != JsonValueKind.String) continue;
            string tok = tokEl.GetString() ?? "";
            double lp = double.NaN;
            if (entry.TryGetProperty("logprob", out var lpEl) && lpEl.ValueKind == JsonValueKind.Number)
                lp = lpEl.GetDouble();
            entries.Add((tok, lp));
        }
        return ComputeDigitConfidenceFromEntries(content, entries);
    }

    static double? ComputeDigitConfidenceFromEntries(string content, IReadOnlyList<(string token, double logprob)> entries)
    {
        if (content == null) content = "";
        int bar = content.LastIndexOf(" | ", StringComparison.Ordinal);
        string tail = (bar >= 0 ? content[(bar + 3)..] : content).Trim();
        if (!Regex.IsMatch(tail, @"^[0-9]{3} [0-9]{3}(?: to [0-9]{3} [0-9]{3})?$")) return null;
        if (entries == null || entries.Count == 0) return null;
        string expected = Regex.Replace(tail, @"[^0-9]", "");
        var probs = new List<double>();
        string seen = "";
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            string tok = entries[i].token;
            if (tok == null) continue;
            string digits = Regex.Replace(tok, @"[^0-9]", "");
            if (digits.Length == 0) continue;
            double lp = entries[i].logprob;
            if (lp > 0 || double.IsNaN(lp)) return null;
            probs.Add(Math.Exp(lp));
            seen = digits + seen;
            if (seen.Length >= expected.Length) break;
        }
        if (seen != expected || probs.Count == 0) return null;
        return probs.Min();
    }

    internal static bool TryParsePlanClick(string raw, out string label, out (int nx, int ny)? normPt, string goal = null)
    {
        label = "";
        normPt = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (trimmed.Contains("needs_cloud", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("delete", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("remove", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("erase", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("checkout", StringComparison.OrdinalIgnoreCase))
            return false;
        var m = SafeClickRx.Match(trimmed);
        if (!m.Success) return false;
        string rawLabel = m.Groups[1].Value.Trim().Trim('"', '\'', '.');
        string t = rawLabel;
        // Strip verbose Echo rationale clauses ("to begin typing...", "in the bottom-left...") for clean logs/OCR snap.
        t = Regex.Replace(t, @"\s+(?:to\s+(?:begin|open|start|search|type|view|close|navigate)\b.*|in\s+the\s+(?:top|bottom|center|left|right)\b.*)$", "", RegexOptions.IgnoreCase).Trim();
        t = Regex.Replace(t, @"\s+(?:button|icon|link|tab)$", "", RegexOptions.IgnoreCase).Trim();
        if (t.Length < 2 || UiaBridge.IsHighRisk(rawLabel) || UiaBridge.IsHighRisk(t) ||
            AgentLoop.IsUnrequestedPopupOrReset(t, goal ?? "")) return false;
        if (m.Groups[2].Success && m.Groups[3].Success &&
            int.TryParse(m.Groups[2].Value, out int nx) && int.TryParse(m.Groups[3].Value, out int ny) &&
            nx >= 0 && ny >= 0 && nx <= 1000 && ny <= 1000)
            normPt = (nx, ny);
        label = t.Length > 60 ? t[..60].Trim() : t;
        return true;
    }

    internal static string TryParseSafeClickAction(string raw)
        => TryParsePlanClick(raw, out string label, out _) ? label : null;

    internal static void PreloadAsync()
    {
        if (!IsAvailable || !EagerPrewarmEnabled || IsRunning) return;
        if (Actions.CaptureScreenOverride != null || !ScreenConsent.IsAllowed) return;
        _ = Task.Run(async () =>
        {
            if (!await SlotGate.WaitAsync(0).ConfigureAwait(false)) return;
            try
            {
                if (!await EnsureStartedAsync(CancellationToken.None).ConfigureAwait(false)) return;
                if (Actions.CaptureScreenOverride != null || !ScreenConsent.IsAllowed) return;
                if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow())) return;
                using var shot = Actions.CaptureScreen();
                if (shot == null) return;
                if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow())) return;
                byte[] sig = ClickPrewarm.ComputeThumb64x36(shot);
                byte[] jpeg = LiveContext.EncodeJpeg(shot, FrameWidth, FrameQuality, fast: true);
                if (jpeg == null || jpeg.Length == 0) return;
                if (IsSensitiveForeground()) return;
                var (ans, cacheN, promptMs, totalMs, _, ttftMs) = await ChatVisionAsync(
                    new[] { jpeg }, "Ready.", maxTokens: 1, cachePrompt: true, CancellationToken.None).ConfigureAwait(false);
                if (ans != null)
                {
                    lock (WarmGate) { warmJpeg = jpeg; warmSig = sig; warmW = shot.Width; warmH = shot.Height; warmAtTick = Environment.TickCount64; }
                    Program.Log($"EchoVisionClient startup prewarmed ({jpeg.Length / 1024} KB, cache_n={cacheN}, prompt={promptMs:0}ms ttft={ttftMs:0}ms, total={totalMs:0}ms)");
                }
            }
            catch { }
            finally { SlotGate.Release(); }
        });
    }

    static string RootDir => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));

    static string ServerPath => FirstNonEmpty(
        Environment.GetEnvironmentVariable("FEATHER_LLAMA_SERVER"),
        Path.Combine(RootDir, "models", "llama-cpp", "llama-server.exe"),
        Path.Combine(AppContext.BaseDirectory, "models", "llama-cpp", "llama-server.exe"));

    static string ModelPath => FirstNonEmpty(
        Environment.GetEnvironmentVariable("FEATHER_ECHO_MODEL"),
        Path.Combine(RootDir, "models", "echo-vision-1", "echo-vision-1-Q4_K_M.gguf"),
        Path.Combine(AppContext.BaseDirectory, "models", "echo-vision-1", "echo-vision-1-Q4_K_M.gguf"));

    static string MmprojPath => FirstNonEmpty(
        Environment.GetEnvironmentVariable("FEATHER_ECHO_MMPROJ"),
        Path.Combine(RootDir, "models", "echo-vision-1", "echo-vision-1-mmproj-F16.gguf"),
        Path.Combine(AppContext.BaseDirectory, "models", "echo-vision-1", "echo-vision-1-mmproj-F16.gguf"));

    static int Port => int.TryParse(Environment.GetEnvironmentVariable("FEATHER_ECHO_PORT"), out int p) && p > 1024 ? p : 8089;
    static string ActiveBaseUrl => externalEchoAttached ? $"http://127.0.0.1:{EchoAppPort}" : $"http://127.0.0.1:{Port}";

    static int IdleUnloadMs => int.TryParse(Environment.GetEnvironmentVariable("FEATHER_ECHO_IDLE_MS"), out int ms) && ms >= 15_000 ? ms : (EagerPrewarmEnabled ? 300_000 : 120_000);

    internal static int FrameWidth => int.TryParse(Environment.GetEnvironmentVariable("FEATHER_ECHO_WIDTH"), out int w) ? Math.Clamp(w, 640, 1920) : 1024;
    internal static int FrameQuality => int.TryParse(Environment.GetEnvironmentVariable("FEATHER_ECHO_QUALITY"), out int q) ? Math.Clamp(q, 50, 95) : 82;
    internal static bool AutoZoomEnabled => Enabled && Environment.GetEnvironmentVariable("FEATHER_ECHO_AUTO_ZOOM") != "0";
    internal const double ZoomConfidence = 0.92;

    internal static bool Enabled => Environment.GetEnvironmentVariable("FEATHER_ECHO") == "1";
    internal static bool VerifyEnabled => Enabled && Environment.GetEnvironmentVariable("FEATHER_ECHO_VERIFY") != "0";
    internal static bool RefineEnabled => Enabled && Environment.GetEnvironmentVariable("FEATHER_ECHO_REFINE") == "1";
    internal static bool PlannerEnabled => Enabled && Environment.GetEnvironmentVariable("FEATHER_ECHO_PLAN") == "1";
    internal static bool EagerPrewarmEnabled => Enabled && Environment.GetEnvironmentVariable("FEATHER_ECHO_WARM") == "1";
    internal static bool EchoOnly => Enabled && Environment.GetEnvironmentVariable("FEATHER_ECHO_ONLY") == "1";

    internal static bool IsAvailable => Enabled && (externalEchoAttached || (File.Exists(ServerPath) && File.Exists(ModelPath) && File.Exists(MmprojPath)));

    static bool IsSensitiveForeground() =>
        !ScreenConsent.IsAllowed ||
        (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()));

    static bool IsLocalRunning
    {
        get { lock (ProcGate) return serverProc != null && !serverProc.HasExited; }
    }

    internal static bool IsRunning
    {
        get
        {
            if (externalEchoAttached) return true;
            return IsLocalRunning;
        }
    }

    static string FirstNonEmpty(params string[] paths)
    {
        foreach (var p in paths)
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) return p;
        return paths.Length > 0 ? paths[0] ?? "" : "";
    }

    internal static (int x, int y)? ParseNormalizedPoint(string raw, int left, int top, int width, int height, bool rulerExact = false)
    {
        if (string.IsNullOrWhiteSpace(raw) || width <= 0 || height <= 0) return null;
        var m = CoordRx.Match(raw);
        if (!m.Success) return null;
        int nx = int.Parse(m.Groups[1].Value);
        int ny = int.Parse(m.Groups[2].Value);
        if (nx < 0 || ny < 0 || nx > 1000 || ny > 1000) return null;
        // Default 5-arg behavior (center-of-cell mapping) is pinned by CommandChecks; keep it byte-identical.
        if (!rulerExact)
            return (
                Math.Clamp(left + (int)Math.Round((nx + 0.5) * width / 1000.0), left, left + width - 1),
                Math.Clamp(top + (int)Math.Round((ny + 0.5) * height / 1000.0), top, top + height - 1));
        // Ruler-exact: match AgentLoop.NormalizedToVirtualScreen and DrawCoordRuler ticks (n * width / 1000).
        int px = Math.Clamp(left + (int)Math.Round(nx * width / 1000.0), left, left + width - 1);
        int py = Math.Clamp(top + (int)Math.Round(ny * height / 1000.0), top, top + height - 1);
        return (px, py);
    }

    internal const double LocalStepMinConfidence = 0.85;

    /// <summary>True when a measured digit logprob meets the local-execution threshold (0..1).</summary>
    internal static bool IsConfidentLocalStep(double? confidence, double minConfidence = LocalStepMinConfidence)
    {
        if (confidence is not double c || double.IsNaN(c) || double.IsInfinity(c)) return false;
        double min = double.IsNaN(minConfidence) ? LocalStepMinConfidence : Math.Clamp(minConfidence, 0.0, 1.0);
        return c >= min;
    }

    /// <summary>
    /// Confidence gate for a parsed local 2B step: coordinate-bearing actions need measured digit logprobs
    /// at or above <paramref name="minConfidence"/>; deterministic non-coordinate actions are safe without logprobs.
    /// </summary>
    internal static bool IsConfidentLocalStep(EchoPlanAction action, double? confidence, double minConfidence = LocalStepMinConfidence)
    {
        if (action == null) return false;
        if (confidence.HasValue) return IsConfidentLocalStep(confidence, minConfidence);
        bool needsCoords = action.NormPt != null || action.EndNormPt != null;
        if (needsCoords) return false;
        return action.Kind is "press" or "scroll" or "type" or "done" or "click" or "double_click" or "right_click" or "move";
    }

    static async Task<bool> TryAttachExternalEchoAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FEATHER_ECHO_PORT"))) return false;
        long now = Environment.TickCount64;
        if (!externalEchoAttached && now - Interlocked.Read(ref lastExternalProbeTick) < 5_000) return false;
        Interlocked.Exchange(ref lastExternalProbeTick, now);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(450);
            using var r = await Http.GetAsync($"http://127.0.0.1:{EchoAppPort}/health", HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (r.IsSuccessStatusCode)
            {
                if (!externalEchoAttached)
                {
                    externalEchoAttached = true;
                    Program.Log($"EchoVisionClient reusing running Echo server at 127.0.0.1:{EchoAppPort}");
                }
                Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
                return true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        externalEchoAttached = false;
        return false;
    }

    static async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        if (!Enabled) return false;
        if (externalEchoAttached)
        {
            if (await TryAttachExternalEchoAsync(ct).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
                return true;
            }
        }
        if (IsLocalRunning) { Interlocked.Exchange(ref lastUseTick, Environment.TickCount64); return true; }
        // Serialize backend launches so Echo and Swooplet never load into VRAM at the same time.
        await BackendStartGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (externalEchoAttached)
            {
                if (await TryAttachExternalEchoAsync(ct).ConfigureAwait(false))
                {
                    Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
                    return true;
                }
            }
            if (IsLocalRunning) { Interlocked.Exchange(ref lastUseTick, Environment.TickCount64); return true; }
            // Reuse an already-running local vision server on :8081 (zero duplicate 6 GB VRAM load).
            if (await TryAttachExternalEchoAsync(ct).ConfigureAwait(false)) return true;
            if (!IsAvailable) return false;
            // Evict Ollama VLM + shut down Swooplet before launching echo-vision-1 so VRAM never collides inside 8 GB.
            if (Model.Online && Environment.GetEnvironmentVariable("FEATHER_PREWARM_OLLAMA") != "1")
            {
                try { await Model.UnloadVisionAsync(ct).ConfigureAwait(false); } catch { }
            }
            if (SwoopletClient.IsRunning) SwoopletClient.Shutdown();
            lock (ProcGate)
            {
                if (serverProc != null)
                {
                    bool stillRunning = false;
                    try { stillRunning = !serverProc.HasExited; } catch { }
                    if (stillRunning) { Interlocked.Exchange(ref lastUseTick, Environment.TickCount64); return true; }
                    try { serverProc.Dispose(); } catch { }
                    serverProc = null;
                }
                InvalidateWarmCache();
                try
                {
                    var psi = new ProcessStartInfo(ServerPath)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName(ServerPath) ?? AppContext.BaseDirectory,
                    };
                    foreach (var a in new[]
                    {
                        "-m", ModelPath, "-mm", MmprojPath,
                        "-ngl", "99", "-fa", "on", "-ctk", "q8_0", "-ctv", "q8_0",
                        "-c", "2048", "-np", "1", "-b", "2048", "-ub", "512", "-t", "4",
                        "--jinja", "--host", "127.0.0.1", "--port", Port.ToString()
                    }) psi.ArgumentList.Add(a);
                    var p = Process.Start(psi);
                    if (p == null) return false;
                    try { JobObject.Assign(p); }
                    catch
                    {
                        try { if (!p.HasExited) p.Kill(true); } catch { }
                        try { p.WaitForExit(200); } catch { }
                        try { p.Dispose(); } catch { }
                        throw;
                    }
                    try
                    {
                        p.OutputDataReceived += (_, _) => { };
                        p.ErrorDataReceived += (_, _) => { };
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                    }
                    catch
                    {
                        // A partially initialized process must not stay alive without an idle watcher.
                        try { if (!p.HasExited) p.Kill(true); } catch { }
                        try { p.WaitForExit(200); } catch { }
                        try { p.Dispose(); } catch { }
                        throw;
                    }
                    serverProc = p;
                    Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
                    StartIdleWatcher();
                    Program.Log($"EchoVisionClient starting llama-server pid={p.Id} port={Port}");
                }
                catch (Exception ex)
                {
                    Program.Log("EchoVisionClient start failed: " + ex.Message);
                    return false;
                }
            }
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 30_000)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsRunning) { Shutdown(); return false; }
                try
                {
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probeCts.CancelAfter(1500);
                    using var r = await Http.GetAsync(ActiveBaseUrl + "/health", HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
                    if (r.IsSuccessStatusCode)
                    {
                        Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
                        Program.Log($"EchoVisionClient ready in {sw.ElapsedMilliseconds}ms");
                        return true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
                await Task.Delay(350, ct).ConfigureAwait(false);
            }
            Program.Log("EchoVisionClient health timeout");
            Shutdown();
            return false;
        }
        finally
        {
            BackendStartGate.Release();
        }
    }

    static void CleanupExitedProcess()
    {
        bool cleared = false;
        lock (ProcGate)
        {
            if (serverProc != null)
            {
                bool exited = false;
                try { exited = serverProc.HasExited; } catch { exited = true; }
                if (exited)
                {
                    try { serverProc.Dispose(); } catch { }
                    serverProc = null;
                    cleared = true;
                }
            }
        }
        if (cleared) InvalidateWarmCache();
    }

    static void StartIdleWatcher()
    {
        if (Interlocked.Exchange(ref idleTimerActive, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (IsRunning)
                {
                    await Task.Delay(15_000).ConfigureAwait(false);
                    if (!IsRunning) break;
                    if (Environment.TickCount64 - Interlocked.Read(ref lastUseTick) > IdleUnloadMs)
                    {
                        Program.Log("EchoVisionClient idle unload (freeing ~6 GB VRAM)");
                        Shutdown();
                        break;
                    }
                }
                CleanupExitedProcess();
            }
            finally
            {
                Interlocked.Exchange(ref idleTimerActive, 0);
                if (IsRunning) StartIdleWatcher();
            }
        });
    }

    /// <summary>Returns an already-encoded warm JPEG when it matches the supplied frame signature, else null.</summary>
    internal static byte[] GetReusableWarmJpeg(Bitmap shot, byte[] sig64)
    {
        if (shot == null || sig64 == null) return null;
        return GetMatchingWarmJpeg(sig64, shot.Width, shot.Height, out _);
    }

    static byte[] GetMatchingWarmJpeg(byte[] curSig64, int w, int h, out bool hit)
    {
        hit = false;
        if (curSig64 == null) return null;
        lock (WarmGate)
        {
            if (warmJpeg != null && warmSig != null && warmW == w && warmH == h &&
                Environment.TickCount64 - warmAtTick < 25_000 &&
                ClickPrewarm.IsVisuallySame(warmSig, curSig64))
            {
                hit = true;
                return warmJpeg;
            }
        }
        return null;
    }

    static void InvalidateWarmCache()
    {
        lock (WarmGate)
        {
            warmJpeg = null;
            warmSig = null;
            warmW = warmH = 0;
            warmAtTick = 0;
        }
    }

    /// <summary>Prefills the current frame (1024px q=82 single ViT tile by default) into llama-server KV cache.
    /// Never cancels an already in-flight GPU prefill so slot 0 cancel rate stays at 0%.</summary>
    internal static void PrewarmFrame(Bitmap shot, byte[] sig64, byte[] preEncodedJpeg = null)
    {
        if (!IsAvailable || shot == null || sig64 == null) return;
        if (!ScreenConsent.IsAllowed) return;
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow())) return;
        if (!IsRunning && !EagerPrewarmEnabled) return;
        if (SlotGate.CurrentCount == 0) return; // GPU slot busy; never cancel mid-encode
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastPrewarmAttemptTick) < 700) return;
        int sw = shot.Width, sh = shot.Height;
        if (Interlocked.CompareExchange(ref prewarmInflight, 1, 0) != 0) return;
        CancellationTokenSource cts;
        byte[] sigSnapshot = null;
        lock (WarmGate)
        {
            if (warmSig != null && warmW == sw && warmH == sh && now - warmAtTick < 15_000 &&
                ClickPrewarm.IsVisuallySame(warmSig, sig64))
            {
                Interlocked.Exchange(ref prewarmInflight, 0);
                return;
            }
            sigSnapshot = (byte[])sig64.Clone();
            cts = new CancellationTokenSource();
            prewarmCts = cts;
        }
        Interlocked.Exchange(ref lastPrewarmAttemptTick, now);
        byte[] jpeg;
        try
        {
            jpeg = PreEncodedMatches(shot, preEncodedJpeg)
                ? preEncodedJpeg
                : LiveContext.EncodeJpeg(shot, FrameWidth, FrameQuality, fast: true);
        }
        catch
        {
            lock (WarmGate) { if (prewarmCts == cts) prewarmCts = null; }
            cts.Dispose();
            Interlocked.Exchange(ref prewarmInflight, 0);
            return;
        }
        if (jpeg == null || jpeg.Length == 0)
        {
            lock (WarmGate) { if (prewarmCts == cts) prewarmCts = null; }
            cts.Dispose();
            Interlocked.Exchange(ref prewarmInflight, 0);
            return;
        }
        CancellationToken ct = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await SlotGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
                try
                {
                    if (IsSensitiveForeground()) return;
                    if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return;
                    if (IsSensitiveForeground()) return;
                    var (ans, cacheN, promptMs, totalMs, _, ttftMs) = await ChatVisionAsync(
                        new[] { jpeg }, "Ready.", maxTokens: 1, cachePrompt: true, ct).ConfigureAwait(false);
                    if (ans != null)
                    {
                        bool published = false;
                        lock (WarmGate)
                        {
                            // Shutdown() or a newer prewarm replaces prewarmCts; never republish stale bytes after it.
                            if (prewarmCts == cts)
                            {
                                warmJpeg = jpeg; warmSig = sigSnapshot; warmW = sw; warmH = sh; warmAtTick = Environment.TickCount64;
                                published = true;
                            }
                        }
                        if (published)
                            Program.Log($"EchoVisionClient prewarmed ({jpeg.Length / 1024} KB, cache_n={cacheN}, prompt={promptMs:0}ms ttft={ttftMs:0}ms, total={totalMs:0}ms)");
                    }
                }
                finally { SlotGate.Release(); }
            }
            catch { }
            finally
            {
                lock (WarmGate) { if (prewarmCts == cts) prewarmCts = null; }
                cts.Dispose();
                Interlocked.Exchange(ref prewarmInflight, 0);
            }
        });
    }

    internal static Task<(int x, int y)?> GroundAsync(string target, Bitmap shot, CancellationToken ct, byte[] sig64 = null, byte[] preEncodedJpeg = null)
        => GroundCoreAsync(target, shot, ct, sig64, preEncodedJpeg, null, null);

    internal static Task<(int x, int y)?> GroundStreamingAsync(string target, Bitmap shot, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null, byte[] sig64 = null, byte[] preEncodedJpeg = null)
        => GroundCoreAsync(target, shot, ct, sig64, preEncodedJpeg, onDelta, shouldStop);

    static async Task<(int x, int y)?> GroundCoreAsync(string target, Bitmap shot, CancellationToken ct, byte[] sig64, byte[] preEncodedJpeg, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (!IsAvailable || shot == null || string.IsNullOrWhiteSpace(target)) return null;
        if (IsSensitiveForeground()) return null;
        byte[] curSig = sig64 ?? ClickPrewarm.ComputeThumb64x36(shot);
        byte[] sigSnapshot = curSig != null ? (byte[])curSig.Clone() : null;
        int sw = shot.Width, sh = shot.Height;
        bool wantScores = AutoZoomEnabled || RefineEnabled;
        // Await any in-flight prewarm cleanly instead of cancelling slot 0, then reuse its warm JPEG bytes for a KV prefix hit.
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return null;
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            if (IsSensitiveForeground()) return null;
            bool warmHit = false;
            byte[] jpeg;
            if (PreEncodedMatches(shot, preEncodedJpeg))
            {
                jpeg = preEncodedJpeg;
                warmHit = GetMatchingWarmJpeg(curSig, sw, sh, out _) != null;
            }
            else
            {
                jpeg = GetMatchingWarmJpeg(curSig, sw, sh, out warmHit) ?? LiveContext.EncodeJpeg(shot, FrameWidth, FrameQuality, fast: true);
            }
            if (jpeg == null || jpeg.Length == 0) return null;
            var (ans, cacheN, promptMs, totalMs, conf, ttftMs) = await ChatVisionAsync(
                new[] { jpeg }, $"Click point for: {target}", maxTokens: 12, cachePrompt: true, ct, grammar: GrammarGround, wantLogprobs: wantScores,
                onDelta: onDelta, shouldStop: shouldStop).ConfigureAwait(false);
            if (ans != null && sigSnapshot != null)
            {
                lock (WarmGate) { warmJpeg = jpeg; warmSig = sigSnapshot; warmW = sw; warmH = sh; warmAtTick = Environment.TickCount64; }
            }
            var vs = Actions.VirtualScreen;
            var pt = ParseNormalizedPoint(ans, vs.Left, vs.Top, vs.Width, vs.Height, rulerExact: true);
            Program.Log($"EchoVisionClient ground '{target}' raw='{ans?.Trim()}' -> {(pt != null ? $"({pt.Value.x},{pt.Value.y})" : "miss")} conf={(conf.HasValue ? $"{conf.Value:0.00}" : "n/a")} warm={warmHit} cache_n={cacheN} prompt={promptMs:0}ms ttft={ttftMs:0}ms total={totalMs:0}ms");
            if (pt != null && AutoZoomEnabled && !RefineEnabled && conf.HasValue && conf.Value < ZoomConfidence && shot.Width > 540 && shot.Height > 320)
            {
                var refined = await RefineCropUnlockedAsync(target, shot, pt.Value.x, pt.Value.y, ct, $"conf={conf.Value:0.00}", onDelta, shouldStop).ConfigureAwait(false);
                if (refined != null) return refined;
            }
            return pt;
        }
        finally { SlotGate.Release(); }
    }

    internal static Task<(int x, int y)?> RefineCropAsync(string target, Bitmap shot, int gx, int gy, CancellationToken ct)
        => RefineCropCoreAsync(target, shot, gx, gy, ct, null, null);

    internal static Task<(int x, int y)?> RefineCropStreamingAsync(string target, Bitmap shot, int gx, int gy, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null)
        => RefineCropCoreAsync(target, shot, gx, gy, ct, onDelta, shouldStop);

    static async Task<(int x, int y)?> RefineCropCoreAsync(string target, Bitmap shot, int gx, int gy, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (!RefineEnabled || !IsAvailable || shot == null || shot.Width <= 540 || shot.Height <= 320 || string.IsNullOrWhiteSpace(target))
            return null;
        if (IsSensitiveForeground()) return null;
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return null;
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            if (IsSensitiveForeground()) return null;
            return await RefineCropUnlockedAsync(target, shot, gx, gy, ct, "always", onDelta, shouldStop).ConfigureAwait(false);
        }
        finally { SlotGate.Release(); }
    }

    static async Task<(int x, int y)?> RefineCropUnlockedAsync(string target, Bitmap shot, int gx, int gy, CancellationToken ct, string why, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (IsSensitiveForeground()) return null;
        var vs = Actions.VirtualScreen;
        int cw = Math.Min(shot.Width, 480), ch = Math.Min(shot.Height, 270);
        int sx = Math.Clamp((gx - vs.Left) * shot.Width / Math.Max(1, vs.Width) - cw / 2, 0, shot.Width - cw);
        int sy = Math.Clamp((gy - vs.Top) * shot.Height / Math.Max(1, vs.Height) - ch / 2, 0, shot.Height - ch);
        byte[] cropJpeg;
        using (var crop = shot.Clone(new Rectangle(sx, sy, cw, ch), shot.PixelFormat))
            cropJpeg = LiveContext.EncodeJpeg(crop, cw, 88, fast: true);
        if (cropJpeg == null || cropJpeg.Length == 0) return null;
        InvalidateWarmCache();
        var (cAns, _, _, cMs, _, ttftMs) = await ChatVisionAsync(
            new[] { cropJpeg }, $"Click point for: {target}", maxTokens: 12, cachePrompt: false, ct, grammar: GrammarGround,
            onDelta: onDelta, shouldStop: shouldStop).ConfigureAwait(false);
        var cPt = ParseNormalizedPoint(cAns, sx, sy, cw, ch, rulerExact: true);
        if (cPt == null) return null;
        int rx = vs.Left + (int)Math.Round(cPt.Value.x * vs.Width / (double)shot.Width);
        int ry = vs.Top + (int)Math.Round(cPt.Value.y * vs.Height / (double)shot.Height);
        Program.Log($"EchoVisionClient refine '{target}' ({why}) ({gx},{gy}) -> ({rx},{ry}) ({cMs:0}ms ttft={ttftMs:0}ms)");
        return (rx, ry);
    }

    /// <summary>Locks in the bitmap's own pixel format when it is already 24/32-bpp so GDI+ never allocates a converted copy.</summary>
    static bool TryLockNative(Bitmap bmp, Rectangle rect, ImageLockMode mode, out BitmapData data, out int bpp)
    {
        data = null;
        bpp = 0;
        PixelFormat pf;
        switch (bmp.PixelFormat)
        {
            case PixelFormat.Format24bppRgb: pf = PixelFormat.Format24bppRgb; bpp = 3; break;
            case PixelFormat.Format32bppArgb: pf = PixelFormat.Format32bppArgb; bpp = 4; break;
            case PixelFormat.Format32bppRgb: pf = PixelFormat.Format32bppRgb; bpp = 4; break;
            case PixelFormat.Format32bppPArgb: pf = PixelFormat.Format32bppPArgb; bpp = 4; break;
            default: pf = PixelFormat.Format32bppArgb; bpp = 4; break;
        }
        try { data = bmp.LockBits(rect, mode, pf); return true; }
        catch { data = null; return false; }
    }

    /// <summary>
    /// Allocation-free full-frame diff returning the changed-pixel bounding box. RGB channels only (alpha ignored),
    /// per-pixel threshold sum(|dR|+|dG|+|dB|) >= 24 ignores 1-level dithering while catching 5x5 UI toggles.
    /// Returns false only when the bitmaps cannot be compared (null, size mismatch, lock failure).
    /// </summary>
    static bool TryFindChangedBounds(Bitmap before, Bitmap after, out Rectangle bounds, out long changedPixels)
    {
        bounds = Rectangle.Empty;
        changedPixels = 0;
        if (before == null || after == null || before.Width != after.Width || before.Height != after.Height || before.Width <= 0 || before.Height <= 0)
            return false;
        int w = before.Width, h = before.Height;
        var rect = new Rectangle(0, 0, w, h);
        BitmapData dataA = null, dataB = null;
        try
        {
            if (!TryLockNative(before, rect, ImageLockMode.ReadOnly, out dataA, out int bytesA)) return false;
            if (!TryLockNative(after, rect, ImageLockMode.ReadOnly, out dataB, out int bytesB)) return false;
            int minX = w, minY = h, maxX = -1, maxY = -1;
            long changed = 0;
            unsafe
            {
                byte* pa0 = (byte*)dataA.Scan0;
                byte* pb0 = (byte*)dataB.Scan0;
                int strideA = dataA.Stride, strideB = dataB.Stride;
                for (int y = 0; y < h; y++)
                {
                    byte* pa = pa0 + (long)y * strideA;
                    byte* pb = pb0 + (long)y * strideB;
                    bool rowChanged = false;
                    for (int x = 0; x < w; x++)
                    {
                        int ia = x * bytesA, ib = x * bytesB;
                        int dR = pa[ia] - pb[ib];
                        int dG = pa[ia + 1] - pb[ib + 1];
                        int dB = pa[ia + 2] - pb[ib + 2];
                        if (dR < 0) dR = -dR;
                        if (dG < 0) dG = -dG;
                        if (dB < 0) dB = -dB;
                        if (dR + dG + dB < 24) continue;
                        changed++;
                        rowChanged = true;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                    }
                    if (rowChanged)
                    {
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            changedPixels = changed;
            if (changed == 0) return true;
            bounds = new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
            return true;
        }
        catch { bounds = Rectangle.Empty; changedPixels = 0; return false; }
        finally
        {
            if (dataA != null) { try { before.UnlockBits(dataA); } catch { } }
            if (dataB != null) { try { after.UnlockBits(dataB); } catch { } }
        }
    }

    /// <summary>
    /// Diff-gated before/after check. Returns false immediately when full-resolution pixels are identical
    /// (prevents echo-vision-1's identical-frame 'yes' false positive). For tiny toggles (checkbox, icon, switch)
    /// the two frames are cropped around the changed-pixel bounding box and upscaled so the change stays visible
    /// to the verifier instead of being averaged away in a full-frame 640px JPEG.
    /// </summary>
    internal static Task<bool?> VerifyActionAsync(
        Bitmap before, byte[] beforeSig, Bitmap after, byte[] afterSig, string expectOrAction, CancellationToken ct)
        => VerifyActionCoreAsync(before, beforeSig, after, afterSig, expectOrAction, ct, null, null);

    internal static Task<bool?> VerifyActionStreamingAsync(
        Bitmap before, byte[] beforeSig, Bitmap after, byte[] afterSig, string expectOrAction, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null)
        => VerifyActionCoreAsync(before, beforeSig, after, afterSig, expectOrAction, ct, onDelta, shouldStop);

    static async Task<bool?> VerifyActionCoreAsync(
        Bitmap before, byte[] beforeSig, Bitmap after, byte[] afterSig, string expectOrAction, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (string.IsNullOrWhiteSpace(expectOrAction)) return null;
        bool sigSame = beforeSig != null && afterSig != null && ClickPrewarm.IsVisuallySame(beforeSig, afterSig);
        Rectangle changedBounds = Rectangle.Empty;
        long changedPx = 0;
        bool haveDiff = false;
        if (before != null && after != null)
        {
            if (before.Width == after.Width && before.Height == after.Height)
            {
                haveDiff = TryFindChangedBounds(before, after, out changedBounds, out changedPx);
                // Pixel-identical frames can never satisfy a visible action: short-circuit without JPEG encodes or a VLM call.
                if (haveDiff && changedPx == 0) return false;
            }
            // Different dimensions mean the window resized -> definitely changed, fall through to the model.
        }
        else if (sigSame) return false;
        if (IsSensitiveForeground()) return null;
        if (!VerifyEnabled || !IsAvailable || before == null || after == null) return null;
        byte[] bJpg, aJpg;
        bool smallChange = haveDiff && changedBounds.Width > 0 && changedBounds.Width <= 520 && changedBounds.Height <= 360 &&
                           (changedBounds.Width < before.Width || changedBounds.Height < before.Height);
        if (smallChange)
        {
            int pad = Math.Max(48, Math.Max(changedBounds.Width, changedBounds.Height));
            int cw = Math.Min(before.Width, Math.Min(640, Math.Max(240, changedBounds.Width + pad * 2)));
            int ch = Math.Min(before.Height, Math.Min(400, Math.Max(160, changedBounds.Height + pad * 2)));
            int cx = changedBounds.X + changedBounds.Width / 2;
            int cy = changedBounds.Y + changedBounds.Height / 2;
            int sx = Math.Clamp(cx - cw / 2, 0, Math.Max(0, before.Width - cw));
            int sy = Math.Clamp(cy - ch / 2, 0, Math.Max(0, before.Height - ch));
            using var bCrop = before.Clone(new Rectangle(sx, sy, cw, ch), before.PixelFormat);
            using var aCrop = after.Clone(new Rectangle(sx, sy, cw, ch), after.PixelFormat);
            bJpg = LiveContext.EncodeJpeg(bCrop, 640, 74, fast: true);
            aJpg = LiveContext.EncodeJpeg(aCrop, 640, 74, fast: true);
        }
        else
        {
            bJpg = LiveContext.EncodeJpeg(before, 640, 74, fast: true);
            aJpg = LiveContext.EncodeJpeg(after, 640, 74, fast: true);
        }
        if (bJpg == null || bJpg.Length == 0 || aJpg == null || aJpg.Length == 0) return null;
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return null;
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            if (IsSensitiveForeground()) return null;
            InvalidateWarmCache();
            var (ans, _, _, totalMs, _, ttftMs) = await ChatVisionAsync(
                new[] { bJpg, aJpg },
                $"Before and after one step. Was this done: {expectOrAction}? Answer yes or no.",
                maxTokens: 5, cachePrompt: false, ct, grammar: GrammarCheck,
                onDelta: onDelta, shouldStop: shouldStop).ConfigureAwait(false);
            string norm = (ans ?? "").Trim().ToLowerInvariant();
            bool? ok = norm.StartsWith("yes") ? true : (norm.StartsWith("no") ? false : null);
            Program.Log($"EchoVisionClient verify '{expectOrAction}' -> '{norm}' ok={ok} ttft={ttftMs:0}ms total={totalMs:0}ms");
            return ok;
        }
        finally { SlotGate.Release(); }
    }

    internal static Task<(string raw, double? confidence)> PlanNextStepWithConfidenceAsync(
        Bitmap shot, byte[] sig64, string goal, string stepsDone, CancellationToken ct, byte[] preEncodedJpeg = null)
        => PlanNextStepCoreAsync(shot, sig64, goal, stepsDone, ct, preEncodedJpeg, null, null);

    internal static Task<(string raw, double? confidence)> PlanNextStepStreamingAsync(
        Bitmap shot, byte[] sig64, string goal, string stepsDone, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null, byte[] preEncodedJpeg = null)
        => PlanNextStepCoreAsync(shot, sig64, goal, stepsDone, ct, preEncodedJpeg, onDelta, shouldStop);

    static async Task<(string raw, double? confidence)> PlanNextStepCoreAsync(
        Bitmap shot, byte[] sig64, string goal, string stepsDone, CancellationToken ct, byte[] preEncodedJpeg, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (!PlannerEnabled || !IsAvailable || shot == null || string.IsNullOrWhiteSpace(goal)) return (null, null);
        if (IsSensitiveForeground()) return (null, null);
        int sw = shot.Width, sh = shot.Height;
        byte[] sigSnapshot = sig64 != null ? (byte[])sig64.Clone() : null;
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return (null, null);
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return (null, null);
            if (IsSensitiveForeground()) return (null, null);
            bool warmHit = false;
            byte[] jpeg;
            if (PreEncodedMatches(shot, preEncodedJpeg))
            {
                jpeg = preEncodedJpeg;
                warmHit = GetMatchingWarmJpeg(sigSnapshot, sw, sh, out _) != null;
            }
            else
            {
                jpeg = GetMatchingWarmJpeg(sigSnapshot, sw, sh, out warmHit) ?? LiveContext.EncodeJpeg(shot, FrameWidth, FrameQuality, fast: true);
            }
            if (jpeg == null || jpeg.Length == 0) return (null, null);
            string prompt = $"Goal: {goal}\nSteps done so far: {(string.IsNullOrWhiteSpace(stepsDone) ? "nothing yet" : stepsDone)}\nWhat is the next step? Answer with one action.";
            var (ans, cacheN, promptMs, totalMs, conf, ttftMs) = await ChatVisionAsync(
                new[] { jpeg }, prompt, maxTokens: 64, cachePrompt: true, ct, grammar: GrammarNext, wantLogprobs: true,
                onDelta: onDelta, shouldStop: shouldStop).ConfigureAwait(false);
            if (ans != null && sigSnapshot != null)
            {
                lock (WarmGate) { warmJpeg = jpeg; warmSig = sigSnapshot; warmW = sw; warmH = sh; warmAtTick = Environment.TickCount64; }
            }
            Program.Log($"EchoVisionClient plan -> '{ans?.Trim()}' conf={(conf.HasValue ? $"{conf.Value:0.00}" : "n/a")} warm={warmHit} cache_n={cacheN} prompt={promptMs:0}ms ttft={ttftMs:0}ms total={totalMs:0}ms");
            if (string.IsNullOrWhiteSpace(ans) || TryParsePlanStep(ans, goal) == null) return (null, null);
            return (ans.Trim(), conf);
        }
        finally { SlotGate.Release(); }
    }

    internal static async Task<string> PlanNextStepAsync(Bitmap shot, byte[] sig64, string goal, string stepsDone, CancellationToken ct)
        => (await PlanNextStepWithConfidenceAsync(shot, sig64, goal, stepsDone, ct).ConfigureAwait(false)).raw;

    static async Task<string> ReadCappedStringAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
    {
        if (resp?.Content == null) return "";
        long? declared = resp.Content.Headers.ContentLength;
        if (declared.HasValue && declared.Value > maxBytes) return null;
        using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(declared.HasValue && declared.Value > 0 && declared.Value <= maxBytes ? (int)declared.Value : 4096);
        var buf = new byte[16 * 1024];
        int total = 0;
        while (true)
        {
            int n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
            if (total > maxBytes) return null;
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    static bool TryGetJpegSize(byte[] jpeg, out int width, out int height)
    {
        width = height = 0;
        if (jpeg == null || jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return false;
        int i = 2;
        while (i + 4 <= jpeg.Length)
        {
            if (jpeg[i] != 0xFF) { i++; continue; }
            byte marker = jpeg[i + 1];
            if (marker == 0xFF) { i++; continue; }
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { i += 2; continue; }
            if (marker == 0xD9 || marker == 0xDA) return false;
            int len = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (len < 2 || i + 2 + len > jpeg.Length) return false;
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (len < 7 || i + 9 > jpeg.Length) return false;
                height = (jpeg[i + 5] << 8) | jpeg[i + 6];
                width = (jpeg[i + 7] << 8) | jpeg[i + 8];
                return width > 0 && height > 0;
            }
            i += 2 + len;
        }
        return false;
    }

    static bool PreEncodedMatches(Bitmap shot, byte[] preEncodedJpeg)
    {
        if (shot == null || preEncodedJpeg == null || preEncodedJpeg.Length == 0 || shot.Width <= 0) return false;
        int ew = Math.Min(FrameWidth, shot.Width);
        int eh = Math.Max(1, (int)Math.Round(shot.Height * (ew / (double)shot.Width)));
        return TryGetJpegSize(preEncodedJpeg, out int jw, out int jh) && jw == ew && jh == eh;
    }

    static async IAsyncEnumerable<string> ReadSseDataAsync(Stream stream, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024, leaveOpen: true);
        while (true)
        {
            string line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) yield break;
            if (line.Length == 0 || line[0] == ':') continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line.Length > 5 ? line.Substring(5) : "";
            if (data.StartsWith(" ", StringComparison.Ordinal)) data = data.Substring(1);
            if (data.Length == 0) continue;
            yield return data;
            if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) yield break;
        }
    }

    static async Task<(string text, int cacheN, double promptMs, double totalMs, double? digitConf, double ttftMs)> ChatVisionAsync(
        byte[][] jpegs, string prompt, int maxTokens, bool cachePrompt, CancellationToken ct, string grammar = null, bool wantLogprobs = false,
        Action<string> onDelta = null, Func<string, bool> shouldStop = null)
    {
        var parts = new List<object>((jpegs?.Length ?? 0) + 1);
        if (jpegs != null)
            foreach (var jpg in jpegs)
            {
                if (jpg == null || jpg.Length == 0) continue;
                parts.Add(new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpg) } });
            }
        parts.Add(new { type = "text", text = prompt });
        var payload = new Dictionary<string, object>
        {
            ["model"] = "local",
            ["temperature"] = 0,
            ["max_tokens"] = maxTokens,
            ["cache_prompt"] = cachePrompt,
            ["stream"] = true,
            ["chat_template_kwargs"] = new { enable_thinking = false },
            ["messages"] = new[] { new { role = "user", content = parts } },
        };
        if (!string.IsNullOrEmpty(grammar)) payload["grammar"] = grammar;
        if (wantLogprobs) payload["logprobs"] = true;
        var sw = Stopwatch.StartNew();
        using var body = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // HttpClient.Timeout stops once response headers arrive; bound the streaming body too so a stalled
        // local server can never hold SlotGate forever.
        reqCts.CancelAfter(120_000);
        HttpResponseMessage resp;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, ActiveBaseUrl + "/v1/chat/completions") { Content = body };
            resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            if (externalEchoAttached) externalEchoAttached = false;
            return (null, 0, 0, sw.Elapsed.TotalMilliseconds, null, sw.Elapsed.TotalMilliseconds);
        }
        using (resp)
        {
            if (!resp.IsSuccessStatusCode) return (null, 0, 0, sw.Elapsed.TotalMilliseconds, null, sw.Elapsed.TotalMilliseconds);
            string mediaType = resp.Content.Headers.ContentType?.MediaType;
            bool sse = mediaType != null && mediaType.IndexOf("event-stream", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!sse)
            {
                string json;
                try { json = await ReadCappedStringAsync(resp, MaxResponseBytes, reqCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    if (externalEchoAttached) externalEchoAttached = false;
                    return (null, 0, 0, sw.Elapsed.TotalMilliseconds, null, sw.Elapsed.TotalMilliseconds);
                }
                double total0 = sw.Elapsed.TotalMilliseconds;
                if (json == null) return (null, 0, 0, total0, null, total0);
                Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
                JsonDocument doc;
                try { doc = JsonDocument.Parse(json); }
                catch (JsonException) { return (null, 0, 0, total0, null, total0); }
                using (doc)
                {
                    if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                        return (null, 0, 0, total0, null, total0);
                    var choice = choices[0];
                    if (!choice.TryGetProperty("message", out var msgEl) || !msgEl.TryGetProperty("content", out var contEl))
                        return (null, 0, 0, total0, null, total0);
                    string text0 = contEl.ValueKind == JsonValueKind.String ? (contEl.GetString() ?? "") : "";
                    if (!string.IsNullOrEmpty(text0)) onDelta?.Invoke(text0);
                    double? conf0 = wantLogprobs ? ComputeDigitConfidence(choice) : null;
                    int cache0 = 0;
                    double prompt0 = 0;
                    if (doc.RootElement.TryGetProperty("timings", out var t) && t.ValueKind == JsonValueKind.Object)
                    {
                        if (t.TryGetProperty("cache_n", out var cn) && cn.ValueKind == JsonValueKind.Number && cn.TryGetInt32(out int cnVal)) cache0 = cnVal;
                        if (t.TryGetProperty("prompt_ms", out var pm) && pm.ValueKind == JsonValueKind.Number && pm.TryGetDouble(out double pmVal)) prompt0 = pmVal;
                    }
                    return (text0, cache0, prompt0, total0, conf0, total0);
                }
            }
            var sb = new StringBuilder(128);
            var logprobEntries = wantLogprobs ? new List<(string token, double logprob)>() : null;
            int cacheN = 0;
            double promptMs = 0;
            double ttftMs = -1;
            long streamBytes = 0;
            bool failed = false;
            bool earlyStopped = false;
            try
            {
                using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token).ConfigureAwait(false);
                await foreach (string data in ReadSseDataAsync(stream, reqCts.Token).ConfigureAwait(false))
                {
                    streamBytes += data.Length;
                    if (streamBytes > MaxResponseBytes) { earlyStopped = true; failed = true; break; }
                    if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) break;
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(data); }
                    catch (JsonException) { continue; }
                    using (doc)
                    {
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object) continue;
                        if (root.TryGetProperty("error", out var err) && err.ValueKind != JsonValueKind.Null)
                        {
                            failed = true;
                            break;
                        }
                        if (root.TryGetProperty("timings", out var t) && t.ValueKind == JsonValueKind.Object)
                        {
                            if (t.TryGetProperty("cache_n", out var cn) && cn.ValueKind == JsonValueKind.Number && cn.TryGetInt32(out int cnVal)) cacheN = cnVal;
                            if (t.TryGetProperty("prompt_ms", out var pm) && pm.ValueKind == JsonValueKind.Number && pm.TryGetDouble(out double pmVal)) promptMs = pmVal;
                        }
                        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                            continue;
                        var choice = choices[0];
                        string delta = "";
                        if (choice.TryGetProperty("delta", out var deltaEl) && deltaEl.ValueKind == JsonValueKind.Object &&
                            deltaEl.TryGetProperty("content", out var dCont) && dCont.ValueKind == JsonValueKind.String)
                            delta = dCont.GetString() ?? "";
                        else if (choice.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.Object &&
                                 msgEl.TryGetProperty("content", out var mCont) && mCont.ValueKind == JsonValueKind.String)
                            delta = mCont.GetString() ?? "";
                        if (delta.Length > 0)
                        {
                            if (ttftMs < 0) ttftMs = sw.Elapsed.TotalMilliseconds;
                            if (sb.Length + delta.Length > 1_000_000) { earlyStopped = true; failed = true; break; }
                            sb.Append(delta);
                            onDelta?.Invoke(delta);
                            if (shouldStop != null && shouldStop(sb.ToString())) { earlyStopped = true; break; }
                        }
                        if (logprobEntries != null && choice.TryGetProperty("logprobs", out var lpObj) && lpObj.ValueKind == JsonValueKind.Object &&
                            lpObj.TryGetProperty("content", out var lpArr) && lpArr.ValueKind == JsonValueKind.Array)
                        {
                            for (int i = 0; i < lpArr.GetArrayLength(); i++)
                            {
                                var entry = lpArr[i];
                                if (!entry.TryGetProperty("token", out var tokEl) || tokEl.ValueKind != JsonValueKind.String) continue;
                                string tok = tokEl.GetString() ?? "";
                                double lp = double.NaN;
                                if (entry.TryGetProperty("logprob", out var lpEl) && lpEl.ValueKind == JsonValueKind.Number)
                                    lp = lpEl.GetDouble();
                                logprobEntries.Add((tok, lp));
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (reqCts.IsCancellationRequested && !ct.IsCancellationRequested) { earlyStopped = true; failed = true; }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                if (externalEchoAttached) externalEchoAttached = false;
                failed = true;
            }
            finally
            {
                if (earlyStopped)
                {
                    try { reqCts.Cancel(); } catch { }
                }
            }
            double totalMs = sw.Elapsed.TotalMilliseconds;
            if (ttftMs < 0) ttftMs = totalMs;
            Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
            if (failed || (streamBytes == 0 && sb.Length == 0)) return (null, cacheN, promptMs, totalMs, null, ttftMs);
            string text = sb.ToString();
            double? conf = wantLogprobs ? ComputeDigitConfidenceFromEntries(text, logprobEntries) : null;
            return (text, cacheN, promptMs, totalMs, conf, ttftMs);
        }
    }

    internal static Task<(string text, double ms)> AnswerQuestionAsync(string question, byte[] jpeg, CancellationToken ct)
        => AnswerQuestionCoreAsync(question, jpeg, ct, null, null);

    internal static Task<(string text, double ms)> AnswerQuestionStreamingAsync(string question, byte[] jpeg, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null)
        => AnswerQuestionCoreAsync(question, jpeg, ct, onDelta, shouldStop);

    static async Task<(string text, double ms)> AnswerQuestionCoreAsync(string question, byte[] jpeg, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(question)) return ("", 0);
        if (IsSensitiveForeground()) return ("", 0);
        byte[] img = null;
        if (jpeg != null && jpeg.Length > 0)
        {
            try
            {
                using var ms = new MemoryStream(jpeg);
                using var bmp = new Bitmap(ms);
                img = LiveContext.EncodeJpeg(bmp, 960, 78, fast: true);
            }
            catch { }
        }
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return ("", 0);
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return ("", 0);
            if (IsSensitiveForeground()) return ("", 0);
            InvalidateWarmCache();
            string p = $"{question.Trim()}\nAnswer concisely in 1-2 short sentences using what you see. No markdown.";
            var (ans, _, _, ms, _, ttftMs) = await ChatVisionAsync(img != null ? new[] { img } : Array.Empty<byte[]>(), p, maxTokens: 96, cachePrompt: false, ct,
                onDelta: onDelta, shouldStop: shouldStop).ConfigureAwait(false);
            Program.Log($"EchoVisionClient answer ({ms:0}ms ttft={ttftMs:0}ms): {ans?.Trim()}");
            return ((ans ?? "").Trim(), ms);
        }
        finally { SlotGate.Release(); }
    }

    internal static void Shutdown()
    {
        externalEchoAttached = false;
        CancellationTokenSource cts;
        lock (WarmGate)
        {
            cts = prewarmCts;
            prewarmCts = null;
            warmJpeg = null;
            warmSig = null;
            warmW = warmH = 0;
            warmAtTick = 0;
        }
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        lock (ProcGate)
        {
            if (serverProc != null)
            {
                try { if (!serverProc.HasExited) serverProc.Kill(true); } catch { }
                try { serverProc.WaitForExit(500); } catch { }
                try { serverProc.Dispose(); } catch { }
                serverProc = null;
            }
        }
    }
}
