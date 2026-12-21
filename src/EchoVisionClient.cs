using System.Diagnostics;
using System.Drawing;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Optional local GPU vision backend powered by deegolol/echo's echo-vision-1 (GGUF) via llama-server.exe.
/// Strictly opt-in (FEATHER_ECHO=1 or config.json enableEchoVision=true) and requires user-supplied local weights
/// (never bundled in public Feather due to echo-vision-1's research-non-commercial license).
/// Implements all 3 Echo jobs with Feather upgrades:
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

    static Process serverProc;
    static long lastUseTick;
    static long lastPrewarmAttemptTick;
    static long idleTimerActive;
    static byte[] warmJpeg;
    static byte[] warmSig;
    static long warmAtTick;
    static CancellationTokenSource prewarmCts;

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

    static bool externalEchoAttached;
    static long lastExternalProbeTick;
    static readonly int EchoAppPort = 8081;

    internal sealed record EchoPlanAction(string Kind, string Label = "", string Text = "", string Key = "", (int nx, int ny)? NormPt = null, (int nx, int ny)? EndNormPt = null);

    internal static EchoPlanAction TryParsePlanStep(string raw)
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
            if (dlbl.Length > 0 && !UiaBridge.IsHighRisk(dlbl))
                return new EchoPlanAction("drag", Label: dlbl, NormPt: (dx1, dy1), EndNormPt: (dx2, dy2));
        }
        if (TryParsePlanClick(trimmed, out string lbl, out var pt))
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
        string content = cont.GetString() ?? "";
        int bar = content.LastIndexOf(" | ", StringComparison.Ordinal);
        string tail = (bar >= 0 ? content[(bar + 3)..] : content).Trim();
        if (!Regex.IsMatch(tail, @"^[0-9]{3} [0-9]{3}(?: to [0-9]{3} [0-9]{3})?$")) return null;
        if (!choice.TryGetProperty("logprobs", out var lpObj) || lpObj.ValueKind != JsonValueKind.Object ||
            !lpObj.TryGetProperty("content", out var lpArr) || lpArr.ValueKind != JsonValueKind.Array) return null;
        string expected = Regex.Replace(tail, @"[^0-9]", "");
        var probs = new List<double>();
        string seen = "";
        for (int i = lpArr.GetArrayLength() - 1; i >= 0; i--)
        {
            var entry = lpArr[i];
            if (!entry.TryGetProperty("token", out var tokEl)) continue;
            string digits = Regex.Replace(tokEl.GetString() ?? "", @"[^0-9]", "");
            if (digits.Length == 0) continue;
            if (!entry.TryGetProperty("logprob", out var lpEl) || lpEl.ValueKind != JsonValueKind.Number) return null;
            double lp = lpEl.GetDouble();
            if (lp > 0 || double.IsNaN(lp)) return null;
            probs.Add(Math.Exp(lp));
            seen = digits + seen;
            if (seen.Length >= expected.Length) break;
        }
        if (seen != expected || probs.Count == 0) return null;
        return probs.Min();
    }

    internal static bool TryParsePlanClick(string raw, out string label, out (int nx, int ny)? normPt)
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
        string t = m.Groups[1].Value.Trim().Trim('"', '\'', '.');
        // Strip verbose Echo rationale clauses ("to begin typing...", "in the bottom-left...") for clean logs/OCR snap.
        t = Regex.Replace(t, @"\s+(?:to\s+(?:begin|open|start|search|type|view|close|navigate)\b.*|in\s+the\s+(?:top|bottom|center|left|right)\b.*)$", "", RegexOptions.IgnoreCase).Trim();
        t = Regex.Replace(t, @"\s+(?:button|icon|link|tab)$", "", RegexOptions.IgnoreCase).Trim();
        if (t.Length < 2 || UiaBridge.IsHighRisk(t)) return false;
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
        _ = Task.Run(async () =>
        {
            if (!await SlotGate.WaitAsync(0).ConfigureAwait(false)) return;
            try
            {
                if (!await EnsureStartedAsync(CancellationToken.None).ConfigureAwait(false)) return;
                if (Actions.CaptureScreenOverride != null) return;
                using var shot = Actions.CaptureScreen();
                if (shot == null) return;
                byte[] sig = ClickPrewarm.ComputeThumb64x36(shot);
                byte[] jpeg = LiveContext.EncodeJpeg(shot, FrameWidth, FrameQuality, fast: true);
                var (ans, cacheN, promptMs, totalMs, _) = await ChatVisionAsync(
                    new[] { jpeg }, "Ready.", maxTokens: 1, cachePrompt: true, CancellationToken.None).ConfigureAwait(false);
                if (ans != null)
                {
                    lock (WarmGate) { warmJpeg = jpeg; warmSig = sig; warmAtTick = Environment.TickCount64; }
                    Program.Log($"EchoVisionClient startup prewarmed ({jpeg.Length / 1024} KB, cache_n={cacheN}, prompt={promptMs:0}ms, total={totalMs:0}ms)");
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

    internal static bool IsRunning
    {
        get
        {
            if (externalEchoAttached) return true;
            lock (ProcGate)
                return serverProc != null && !serverProc.HasExited;
        }
    }

    static string FirstNonEmpty(params string[] paths)
    {
        foreach (var p in paths)
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) return p;
        return paths.Length > 0 ? paths[0] ?? "" : "";
    }

    internal static (int x, int y)? ParseNormalizedPoint(string raw, int left, int top, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(raw) || width <= 0 || height <= 0) return null;
        var m = CoordRx.Match(raw);
        if (!m.Success) return null;
        int nx = int.Parse(m.Groups[1].Value);
        int ny = int.Parse(m.Groups[2].Value);
        if (nx < 0 || ny < 0 || nx > 1000 || ny > 1000) return null;
        return (left + (int)Math.Round((nx + 0.5) * width / 1000.0), top + (int)Math.Round((ny + 0.5) * height / 1000.0));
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
            using var r = await Http.GetAsync($"http://127.0.0.1:{EchoAppPort}/health", cts.Token).ConfigureAwait(false);
            if (r.IsSuccessStatusCode)
            {
                if (!externalEchoAttached)
                {
                    externalEchoAttached = true;
                    Program.Log($"EchoVisionClient reusing running Echo server at 127.0.0.1:{EchoAppPort}");
                }
                lastUseTick = Environment.TickCount64;
                return true;
            }
        }
        catch { }
        externalEchoAttached = false;
        return false;
    }

    static async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        if (!Enabled) return false;
        // Reuse Echo's own llama-server on :8081 when already running (zero duplicate 6 GB VRAM load).
        if (await TryAttachExternalEchoAsync(ct).ConfigureAwait(false)) return true;
        if (!IsAvailable) return false;
        if (IsRunning) { lastUseTick = Environment.TickCount64; return true; }
        // Evict Ollama VLM + shut down Swooplet before launching echo-vision-1 so VRAM never collides inside 8 GB.
        if (Model.Online && Environment.GetEnvironmentVariable("FEATHER_PREWARM_OLLAMA") != "1")
        {
            try { await Model.UnloadVisionAsync(ct).ConfigureAwait(false); } catch { }
        }
        if (SwoopletClient.IsRunning) SwoopletClient.Shutdown();
        lock (ProcGate)
        {
            if (serverProc != null && !serverProc.HasExited) { lastUseTick = Environment.TickCount64; return true; }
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
                JobObject.Assign(p);
                p.OutputDataReceived += (_, _) => { };
                p.ErrorDataReceived += (_, _) => { };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                serverProc = p;
                lastUseTick = Environment.TickCount64;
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
            if (!IsRunning) return false;
            try
            {
                using var r = await Http.GetAsync(ActiveBaseUrl + "/health", ct).ConfigureAwait(false);
                if (r.IsSuccessStatusCode)
                {
                    lastUseTick = Environment.TickCount64;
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
                    if (IsRunning && Environment.TickCount64 - Interlocked.Read(ref lastUseTick) > IdleUnloadMs)
                    {
                        Program.Log("EchoVisionClient idle unload (freeing ~6 GB VRAM)");
                        Shutdown();
                        break;
                    }
                }
            }
            finally { Interlocked.Exchange(ref idleTimerActive, 0); }
        });
    }

    static byte[] GetMatchingWarmJpeg(byte[] curSig64, out bool hit)
    {
        hit = false;
        if (curSig64 == null) return null;
        lock (WarmGate)
        {
            if (warmJpeg != null && warmSig != null &&
                Environment.TickCount64 - warmAtTick < 25_000 &&
                ClickPrewarm.IsVisuallySame(warmSig, curSig64))
            {
                hit = true;
                return warmJpeg;
            }
        }
        return null;
    }

    /// <summary>Prefills the current frame (1024px q=82 single ViT tile by default) into llama-server KV cache.
    /// Never cancels an already in-flight GPU prefill so slot 0 cancel rate stays at 0%.</summary>
    internal static void PrewarmFrame(Bitmap shot, byte[] sig64)
    {
        if (!IsAvailable || shot == null || sig64 == null) return;
        if (!IsRunning && !EagerPrewarmEnabled) return;
        if (SlotGate.CurrentCount == 0) return; // GPU slot busy; never cancel mid-encode
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastPrewarmAttemptTick) < 700) return;
        lock (WarmGate)
        {
            if (warmSig != null && now - warmAtTick < 15_000 &&
                ClickPrewarm.IsVisuallySame(warmSig, sig64)) return;
            prewarmCts = new CancellationTokenSource();
        }
        Interlocked.Exchange(ref lastPrewarmAttemptTick, now);
        byte[] jpeg;
        try { jpeg = LiveContext.EncodeJpeg(shot, FrameWidth, FrameQuality, fast: true); }
        catch { return; }
        CancellationToken ct;
        lock (WarmGate) ct = prewarmCts.Token;
        _ = Task.Run(async () =>
        {
            if (!await SlotGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
            try
            {
                if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return;
                var (ans, cacheN, promptMs, totalMs, _) = await ChatVisionAsync(
                    new[] { jpeg }, "Ready.", maxTokens: 1, cachePrompt: true, ct).ConfigureAwait(false);
                if (ans != null)
                {
                    lock (WarmGate) { warmJpeg = jpeg; warmSig = sig64; warmAtTick = Environment.TickCount64; }
                    Program.Log($"EchoVisionClient prewarmed ({jpeg.Length / 1024} KB, cache_n={cacheN}, prompt={promptMs:0}ms, total={totalMs:0}ms)");
                }
            }
            catch { }
            finally { SlotGate.Release(); }
        }, ct);
    }

    internal static async Task<(int x, int y)?> GroundAsync(string target, Bitmap shot, CancellationToken ct)
    {
        if (!IsAvailable || shot == null || string.IsNullOrWhiteSpace(target)) return null;
        byte[] curSig = ClickPrewarm.ComputeThumb64x36(shot);
        bool wantScores = AutoZoomEnabled || RefineEnabled;
        // Await any in-flight prewarm cleanly instead of cancelling slot 0, then reuse its warm JPEG bytes for a KV prefix hit.
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            byte[] jpeg = GetMatchingWarmJpeg(curSig, out bool warmHit) ?? LiveContext.EncodeJpeg(shot, FrameWidth, FrameQuality, fast: true);
            var (ans, cacheN, promptMs, totalMs, conf) = await ChatVisionAsync(
                new[] { jpeg }, $"Click point for: {target}", maxTokens: 12, cachePrompt: true, ct, grammar: GrammarGround, wantLogprobs: wantScores).ConfigureAwait(false);
            if (!warmHit && ans != null && curSig != null)
            {
                lock (WarmGate) { warmJpeg = jpeg; warmSig = curSig; warmAtTick = Environment.TickCount64; }
            }
            var vs = Actions.VirtualScreen;
            var pt = ParseNormalizedPoint(ans, vs.Left, vs.Top, vs.Width, vs.Height);
            Program.Log($"EchoVisionClient ground '{target}' raw='{ans?.Trim()}' -> {(pt != null ? $"({pt.Value.x},{pt.Value.y})" : "miss")} conf={(conf.HasValue ? $"{conf.Value:0.00}" : "n/a")} warm={warmHit} cache_n={cacheN} prompt={promptMs:0}ms total={totalMs:0}ms");
            if (pt != null && AutoZoomEnabled && !RefineEnabled && conf.HasValue && conf.Value < ZoomConfidence && shot.Width > 540 && shot.Height > 320)
            {
                var refined = await RefineCropUnlockedAsync(target, shot, pt.Value.x, pt.Value.y, ct, $"conf={conf.Value:0.00}").ConfigureAwait(false);
                if (refined != null) return refined;
            }
            return pt;
        }
        finally { SlotGate.Release(); }
    }

    internal static async Task<(int x, int y)?> RefineCropAsync(string target, Bitmap shot, int gx, int gy, CancellationToken ct)
    {
        if (!RefineEnabled || !IsAvailable || shot == null || shot.Width <= 540 || shot.Height <= 320 || string.IsNullOrWhiteSpace(target))
            return null;
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            return await RefineCropUnlockedAsync(target, shot, gx, gy, ct, "always").ConfigureAwait(false);
        }
        finally { SlotGate.Release(); }
    }

    static async Task<(int x, int y)?> RefineCropUnlockedAsync(string target, Bitmap shot, int gx, int gy, CancellationToken ct, string why)
    {
        var vs = Actions.VirtualScreen;
        const int cw = 480, ch = 270;
        int sx = Math.Clamp((gx - vs.Left) * shot.Width / Math.Max(1, vs.Width) - cw / 2, 0, shot.Width - cw);
        int sy = Math.Clamp((gy - vs.Top) * shot.Height / Math.Max(1, vs.Height) - ch / 2, 0, shot.Height - ch);
        byte[] cropJpeg;
        using (var crop = shot.Clone(new Rectangle(sx, sy, cw, ch), shot.PixelFormat))
            cropJpeg = LiveContext.EncodeJpeg(crop, cw, 88, fast: true);
        var (cAns, _, _, cMs, _) = await ChatVisionAsync(
            new[] { cropJpeg }, $"Click point for: {target}", maxTokens: 12, cachePrompt: false, ct, grammar: GrammarGround).ConfigureAwait(false);
        var cPt = ParseNormalizedPoint(cAns, sx, sy, cw, ch);
        if (cPt == null) return null;
        int rx = vs.Left + (int)Math.Round(cPt.Value.x * vs.Width / (double)shot.Width);
        int ry = vs.Top + (int)Math.Round(cPt.Value.y * vs.Height / (double)shot.Height);
        Program.Log($"EchoVisionClient refine '{target}' ({why}) ({gx},{gy}) -> ({rx},{ry}) ({cMs:0}ms)");
        return (rx, ry);
    }

    /// <summary>
    /// Diff-gated before/after check. Always returns false immediately when pixels didn't change
    /// (prevents echo-vision-1's identical-frame 'yes' false positive).
    /// </summary>
    internal static async Task<bool?> VerifyActionAsync(
        Bitmap before, byte[] beforeSig, Bitmap after, byte[] afterSig, string expectOrAction, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectOrAction)) return null;
        if (beforeSig != null && afterSig != null && ClickPrewarm.IsVisuallySame(beforeSig, afterSig))
            return false;
        if (!VerifyEnabled || !IsAvailable || before == null || after == null) return null;
        byte[] bJpg = LiveContext.EncodeJpeg(before, 640, 74, fast: true);
        byte[] aJpg = LiveContext.EncodeJpeg(after, 640, 74, fast: true);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            var (ans, _, _, totalMs, _) = await ChatVisionAsync(
                new[] { bJpg, aJpg },
                $"Before and after one step. Was this done: {expectOrAction}? Answer yes or no.",
                maxTokens: 5, cachePrompt: false, ct, grammar: GrammarCheck).ConfigureAwait(false);
            string norm = (ans ?? "").Trim().ToLowerInvariant();
            bool? ok = norm.StartsWith("yes") ? true : (norm.StartsWith("no") ? false : null);
            Program.Log($"EchoVisionClient verify '{expectOrAction}' -> '{norm}' ok={ok} total={totalMs:0}ms");
            return ok;
        }
        finally { SlotGate.Release(); }
    }

    internal static async Task<(string raw, double? confidence)> PlanNextStepWithConfidenceAsync(
        Bitmap shot, byte[] sig64, string goal, string stepsDone, CancellationToken ct)
    {
        if (!PlannerEnabled || !IsAvailable || shot == null || string.IsNullOrWhiteSpace(goal)) return (null, null);
        byte[] jpeg = GetMatchingWarmJpeg(sig64, out bool warmHit) ?? LiveContext.EncodeJpeg(shot, FrameWidth, FrameQuality, fast: true);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return (null, null);
            string prompt = $"Goal: {goal}\nSteps done so far: {(string.IsNullOrWhiteSpace(stepsDone) ? "nothing yet" : stepsDone)}\nWhat is the next step? Answer with one action.";
            var (ans, cacheN, promptMs, totalMs, conf) = await ChatVisionAsync(
                new[] { jpeg }, prompt, maxTokens: 64, cachePrompt: true, ct, grammar: GrammarNext, wantLogprobs: true).ConfigureAwait(false);
            if (!warmHit && ans != null && sig64 != null)
            {
                lock (WarmGate) { warmJpeg = jpeg; warmSig = sig64; warmAtTick = Environment.TickCount64; }
            }
            Program.Log($"EchoVisionClient plan -> '{ans?.Trim()}' conf={(conf.HasValue ? $"{conf.Value:0.00}" : "n/a")} warm={warmHit} cache_n={cacheN} prompt={promptMs:0}ms total={totalMs:0}ms");
            return string.IsNullOrWhiteSpace(ans) ? (null, null) : (ans.Trim(), conf);
        }
        finally { SlotGate.Release(); }
    }

    internal static async Task<string> PlanNextStepAsync(Bitmap shot, byte[] sig64, string goal, string stepsDone, CancellationToken ct)
        => (await PlanNextStepWithConfidenceAsync(shot, sig64, goal, stepsDone, ct).ConfigureAwait(false)).raw;

    static async Task<(string text, int cacheN, double promptMs, double totalMs, double? digitConf)> ChatVisionAsync(
        byte[][] jpegs, string prompt, int maxTokens, bool cachePrompt, CancellationToken ct, string grammar = null, bool wantLogprobs = false)
    {
        var parts = new List<object>(jpegs.Length + 1);
        foreach (var jpg in jpegs)
            parts.Add(new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpg) } });
        parts.Add(new { type = "text", text = prompt });
        var payload = new Dictionary<string, object>
        {
            ["model"] = "local",
            ["temperature"] = 0,
            ["max_tokens"] = maxTokens,
            ["cache_prompt"] = cachePrompt,
            ["chat_template_kwargs"] = new { enable_thinking = false },
            ["messages"] = new[] { new { role = "user", content = parts } },
        };
        if (!string.IsNullOrEmpty(grammar)) payload["grammar"] = grammar;
        if (wantLogprobs) payload["logprobs"] = true;
        var sw = Stopwatch.StartNew();
        using var body = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync(ActiveBaseUrl + "/v1/chat/completions", body, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return (null, 0, 0, sw.Elapsed.TotalMilliseconds, null);
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        lastUseTick = Environment.TickCount64;
        using var doc = JsonDocument.Parse(json);
        var choice = doc.RootElement.GetProperty("choices")[0];
        string text = choice.GetProperty("message").GetProperty("content").GetString() ?? "";
        double? conf = wantLogprobs ? ComputeDigitConfidence(choice) : null;
        int cacheN = 0;
        double promptMs = 0;
        if (doc.RootElement.TryGetProperty("timings", out var t))
        {
            if (t.TryGetProperty("cache_n", out var cn)) cacheN = cn.GetInt32();
            if (t.TryGetProperty("prompt_ms", out var pm)) promptMs = pm.GetDouble();
        }
        return (text, cacheN, promptMs, sw.Elapsed.TotalMilliseconds, conf);
    }

    internal static async Task<(string text, double ms)> AnswerQuestionAsync(string question, byte[] jpeg, CancellationToken ct)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(question)) return ("", 0);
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
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return ("", 0);
            string p = $"{question.Trim()}\nAnswer concisely in 1-2 short sentences using what you see. No markdown.";
            var (ans, _, _, ms, _) = await ChatVisionAsync(img != null ? new[] { img } : Array.Empty<byte[]>(), p, maxTokens: 96, cachePrompt: false, ct).ConfigureAwait(false);
            Program.Log($"EchoVisionClient answer ({ms:0}ms): {ans?.Trim()}");
            return ((ans ?? "").Trim(), ms);
        }
        finally { SlotGate.Release(); }
    }

    internal static void Shutdown()
    {
        externalEchoAttached = false;
        lock (WarmGate)
        {
            try { prewarmCts?.Cancel(); } catch { }
            warmJpeg = null;
            warmSig = null;
        }
        lock (ProcGate)
        {
            if (serverProc != null)
            {
                try { if (!serverProc.HasExited) serverProc.Kill(true); } catch { }
                try { serverProc.Dispose(); } catch { }
                serverProc = null;
            }
        }
    }
}
