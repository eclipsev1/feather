using System.Drawing;
using System.Drawing.Imaging;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>Ollama bridge: Qwen3-VL-2B (grounder) + optional text planner. Fails soft when the server is down.</summary>
public static class Model
{
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(25) };
    static readonly HttpClient ExtHttp = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            KeepAlivePingDelay = TimeSpan.FromSeconds(20),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            EnableMultipleHttp2Connections = true,
        })
        { Timeout = TimeSpan.FromSeconds(22) };
    internal readonly record struct ChatTurn(string User, string Assistant);
    const string DefaultNvidiaUrl = "https://integrate.api.nvidia.com/v1/chat/completions";
    const string DefaultNvidiaModel = "nvidia/nemotron-3.5-super-vl-120b-a12b";
    static readonly string FireworksSessionId = "feather-" + Guid.NewGuid().ToString("N")[..12];
    static long externalCooldownUntil;
    public const string Base = "http://127.0.0.1:11434";
    public static string VisionModel = "";
    public static string TextModel = "";
    public static string PlannerModel = "";
    public static bool Online;
    public static string Status = "model: checking…";

    // Internal deterministic-test seams. Null in normal operation.
    internal static Func<string, Bitmap, CancellationToken, Task<(int x, int y)?>> GroundOverride;
    internal static Func<string, string, byte[], CancellationToken, Task<(string text, double ms)>> ChatOverride;

    public static async Task ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var txt = await Http.GetStringAsync(Base + "/api/tags", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(txt);
            var names = new List<string>();
            foreach (var m in doc.RootElement.GetProperty("models").EnumerateArray())
                names.Add(m.GetProperty("name").GetString() ?? "");
            string envVision = (Environment.GetEnvironmentVariable("FEATHER_VISION_MODEL") ?? "").Trim();
            string envPlanner = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_MODEL") ?? "").Trim();
            string[] pref = { "huihui_ai/qwen3-vl-abliterated:4b-instruct", "qwen3-vl:4b-instruct", "huihui_ai/qwen3-vl-abliterated:2b-instruct", "huihui_ai/qwen2.5-vl-abliterated:3b", "qwen3-vl:2b-instruct", "qwen2.5vl:3b", "qwen3-vl:2b", "qwen3-vl:4b", "qwen3-vl", "qwen2.5vl:7b", "qwen2.5vl", "llava" };
            VisionModel = envVision.Length > 0 && names.Any(n => n.Equals(envVision, StringComparison.OrdinalIgnoreCase)) ? envVision : "";
            if (VisionModel.Length == 0)
            foreach (var p in pref)
            {
                var hit = names.FirstOrDefault(n => n.Equals(p, StringComparison.OrdinalIgnoreCase)) ??
                          names.FirstOrDefault(n => n.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                if (hit != null) { VisionModel = hit; break; }
            }
            string[] tpref = { "qwen3:4b", "qwen3.5:4b", "qwen3:1.7b", "qwen3", "llama3.1", "llama3" };
            TextModel = "";
            foreach (var p in tpref)
            {
                var hit = names.FirstOrDefault(n => n.Equals(p, StringComparison.OrdinalIgnoreCase)) ??
                          names.FirstOrDefault(n => n.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                if (hit != null) { TextModel = hit; break; }
            }
            // Use the same 4B non-thinking grounding VLM for planning so one 3.3 GB model stays hot on GPU with zero VRAM thrash.
            string[] ppref = { "huihui_ai/qwen3-vl-abliterated:4b-instruct", "qwen3-vl:4b-instruct", "qwen2.5vl:3b", "huihui_ai/qwen3-vl-abliterated:2b-instruct", "qwen2.5vl:7b", "qwen2.5vl", "llava" };
            PlannerModel = envPlanner.Length > 0 && names.Any(n => n.Equals(envPlanner, StringComparison.OrdinalIgnoreCase)) ? envPlanner : "";
            if (PlannerModel.Length == 0)
            foreach (var p in ppref)
            {
                var hit = names.FirstOrDefault(n => n.Equals(p, StringComparison.OrdinalIgnoreCase)) ??
                          names.FirstOrDefault(n => n.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                if (hit != null) { PlannerModel = hit; break; }
            }
            if (PlannerModel.Length == 0) PlannerModel = VisionModel;
            ct.ThrowIfCancellationRequested();
            Online = true;
            Status = string.Join(" + ", new[] { VisionModel, PlannerModel, TextModel }.Where(s => s.Length > 0).Distinct());
            if (Status.Length == 0) Status = "No compatible Ollama models installed";
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            Online = false;
            Status = "model: offline (ollama not reachable)";
        }
    }

    internal static string PngBase64(Bitmap bmp, int maxW = 1280)
    {
        Bitmap src = bmp;
        Bitmap scaled = null;
        if (bmp.Width > maxW)
        {
            int h = (int)Math.Round(bmp.Height * (maxW / (double)bmp.Width));
            scaled = new Bitmap(maxW, h);
            using var g = Graphics.FromImage(scaled);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            g.DrawImage(bmp, 0, 0, maxW, h);
            src = scaled;
        }
        using var ms = new MemoryStream();
        src.Save(ms, ImageFormat.Png);
        scaled?.Dispose();
        return Convert.ToBase64String(ms.ToArray());
    }

    /// <summary>Ask the VLM where an element is using 0-1000 normalized screen coordinates. Returns absolute virtual-screen pixels, or null.</summary>
    public static async Task<(int x, int y)?> GroundAsync(string target, Bitmap screen, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var overrideHandler = GroundOverride;
        if (overrideHandler != null)
            return await overrideHandler(target, screen, ct).ConfigureAwait(false);

        if (!Online) await ProbeAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!Online || string.IsNullOrEmpty(VisionModel)) return null;
        var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
        int W = Math.Max(1, vs.Width), H = Math.Max(1, vs.Height);
        // Stage 1: coarse locate at 1280 px (reuses ClickPrewarm KV-warmed JPEG bytes for ~17-50 ms prefix hit).
        byte[] stage1Jpeg = ClickPrewarm.GetMatchingWarmJpeg(screen) ?? LiveContext.EncodeJpeg(screen, 1280, 78);
        var coarse = await QueryPointAsync(
            $"Locate the center of \"{target}\" on this screen. Return JSON: {{\"point\": [x, y]}} using 0-1000 normalized coordinates.",
            stage1Jpeg, target, ct).ConfigureAwait(false);
        if (coarse == null) return null;
        int px = vs.Left + (int)Math.Round(coarse.Value.nx * W / 1000.0);
        int py = vs.Top + (int)Math.Round(coarse.Value.ny * H / 1000.0);
        Program.Log($"Model.GroundAsync '{target}' stage1 norm=({coarse.Value.nx},{coarse.Value.ny}) px=({px},{py}) vs={W}x{H}");

        // Stage 2: 1:1 native-resolution fovea crop (eliminates 1-row-off clicks on dense lists like Discord DMs).
        if (screen.Width > 420 && screen.Height > 260)
        {
            const int cw = 384, ch = 224;
            int sx = Math.Clamp((int)Math.Round(coarse.Value.nx * screen.Width / 1000.0) - cw / 2, 0, screen.Width - cw);
            int sy = Math.Clamp((int)Math.Round(coarse.Value.ny * screen.Height / 1000.0) - ch / 2, 0, screen.Height - ch);
            using var crop = screen.Clone(new Rectangle(sx, sy, cw, ch), screen.PixelFormat);
            var fine = await QueryPointAsync(
                $"This is a zoomed-in crop. Locate the EXACT center of \"{target}\". Return JSON: {{\"point\": [x, y]}} using 0-1000 normalized coordinates inside this crop.",
                LiveContext.EncodeJpeg(crop, cw, 88), target + " (crop)", ct).ConfigureAwait(false);
            if (fine != null)
            {
                double fx = sx + fine.Value.nx * cw / 1000.0;
                double fy = sy + fine.Value.ny * ch / 1000.0;
                int fpx = vs.Left + (int)Math.Round(fx * W / screen.Width);
                int fpy = vs.Top + (int)Math.Round(fy * H / screen.Height);
                Program.Log($"Model.GroundAsync '{target}' stage2 crop=({sx},{sy},{cw}x{ch}) norm=({fine.Value.nx},{fine.Value.ny}) -> px=({fpx},{fpy})");
                return (fpx, fpy);
            }
        }
        return (px, py);
    }

    static async Task<(int nx, int ny)?> QueryPointAsync(string prompt, byte[] jpeg, string label, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string b64 = Convert.ToBase64String(jpeg);
        var body = new
        {
            model = VisionModel,
            stream = false,
            format = "json",
            keep_alive = "30m",
            messages = new object[]
            {
                new { role = "user", content = prompt, images = new[] { b64 } }
            },
            options = new { temperature = 0, num_predict = 32, num_ctx = 4096 },
        };
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(Base + "/api/chat", content, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!resp.IsSuccessStatusCode) return null;
            string txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(txt);
            string ans = doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
            var m = Regex.Match(ans, @"\[?\s*(\d{1,4})\s*[, ]\s*(\d{1,4})\s*\]?");
            if (!m.Success) { Program.Log($"Model.GroundAsync '{label}' unparsed raw={ans}"); return null; }
            int nx = int.Parse(m.Groups[1].Value), ny = int.Parse(m.Groups[2].Value);
            if (nx < 0 || ny < 0 || nx > 1000 || ny > 1000) return null;
            return (nx, ny);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { return null; }
    }

    /// <summary>Evicts loaded Ollama vision model from VRAM when an external CLI planner is primary.</summary>
    public static async Task UnloadVisionAsync(CancellationToken ct = default)
    {
        try
        {
            if (!Online || string.IsNullOrEmpty(VisionModel)) return;
            var body = new { model = VisionModel, keep_alive = 0, messages = Array.Empty<object>() };
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(Base + "/api/chat", content, ct).ConfigureAwait(false);
            Program.Log($"Model evicted idle Ollama VRAM ({VisionModel}) status={(int)resp.StatusCode}");
        }
        catch { }
    }

    /// <summary>Loads the local vision/text model into memory so the first live question is warm.</summary>
    public static async Task PrewarmAsync(CancellationToken ct = default)
    {
        try
        {
            if (!Online) await ProbeAsync(ct).ConfigureAwait(false);
            if (!Online || string.IsNullOrEmpty(VisionModel)) return;
            // Prewarm ONLY the primary VisionModel so we don't pin 4.5+ GB of multiple VLMs on an 8 GB GPU.
            foreach (string modelName in new[] { VisionModel }.Where(m => m.Length > 0))
            {
                var body = new
                {
                    model = modelName,
                    stream = false,
                    keep_alive = "30m",
                    messages = new object[] { new { role = "user", content = "Reply OK." } },
                    options = new { num_predict = 1, num_ctx = 4096 },
                };
                using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                using var resp = await Http.PostAsync(Base + "/api/chat", content, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch { }
    }

    internal static bool HasExternalCli => ClaudeClient.IsEnabled || AgyClient.IsEnabled || CodexClient.IsEnabled;
    internal static bool HasExternalApiKey => ResolveExternalPlanner().url.Length > 0;

    internal static string[] ExternalBackendOrder()
    {
        string pref = (Environment.GetEnvironmentVariable("FEATHER_BACKEND") ?? "").Trim().ToLowerInvariant();
        return pref switch
        {
            "api" => ["api", "codex", "claude", "agy"],
            "claude" => ["claude", "agy", "codex", "api"],
            "agy" => ["agy", "claude", "codex", "api"],
            "codex" => ["codex", "claude", "agy", "api"],
            "ollama" => [],
            _ => ["claude", "agy", "codex", "api"],
        };
    }

    internal static async Task<(string text, long prefill, long decode, double ms)> StreamChatAsync(
        string system, string user, byte[] jpeg, Action<string> onDelta, CancellationToken ct,
        string modelOverride = null, bool jsonFormat = false, bool allowExternal = true,
        IReadOnlyList<ChatTurn> history = null, bool highDetail = false, string reasoningOverride = null,
        byte[] secondaryJpeg = null)
    {
        ct.ThrowIfCancellationRequested();
        var chatHook = ChatOverride;
        if (chatHook != null)
        {
            var r = await chatHook(system, user, jpeg, ct).ConfigureAwait(false);
            return (r.text, 0, 0, r.ms);
        }
        bool liveExternalOk = Environment.GetEnvironmentVariable("FEATHER_EXTERNAL_LIVE") == "1"
            || (string.Equals(Environment.GetEnvironmentVariable("FEATHER_BACKEND"), "api", StringComparison.OrdinalIgnoreCase) && HasExternalApiKey)
            || (Environment.GetEnvironmentVariable("FEATHER_PREFER_FIREWORKS") == "1" && HasExternalApiKey)
            || (Environment.GetEnvironmentVariable("FEATHER_PREFER_OPENROUTER") == "1" && HasExternalApiKey);
        if (allowExternal && (jsonFormat || liveExternalOk))
        {
            foreach (string backend in ExternalBackendOrder())
            {
                if (backend == "claude" && ClaudeClient.IsEnabled)
                {
                    var cl = await ClaudeClient.TryChatAsync(system, user, jpeg, ct, jsonFormat, onDelta).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(cl.text)) return (cl.text, 0, 0, cl.ms);
                }
                else if (backend == "agy" && AgyClient.IsEnabled)
                {
                    var ag = await AgyClient.TryChatAsync(system, user, jpeg, ct, jsonFormat, onDelta).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(ag.text)) return (ag.text, 0, 0, ag.ms);
                }
                else if (backend == "codex" && CodexClient.IsEnabled)
                {
                    var cdx = await CodexClient.TryChatAsync(system, user, jpeg, ct, jsonFormat, onDelta).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(cdx.text)) return (cdx.text, 0, 0, cdx.ms);
                }
                else if (backend == "api")
                {
                    var extApi = await TryExternalChatAsync(system, user, jpeg, jsonFormat, onDelta, ct, history, highDetail, reasoningOverride, secondaryJpeg).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(extApi.text))
                        return (extApi.text, 0, 0, extApi.ms);
                    if (!jsonFormat && SwoopletClient.IsAvailable)
                    {
                        var (swAns, swMs) = await SwoopletClient.AnswerQuestionAsync(user, jpeg, ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(swAns)) { onDelta?.Invoke(swAns); return (swAns, 0, 0, swMs); }
                    }
                }
            }
            if (!ExternalBackendOrder().Contains("api"))
            {
                var ext = await TryExternalChatAsync(system, user, jpeg, jsonFormat, onDelta, ct, history, highDetail, reasoningOverride, secondaryJpeg).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(ext.text))
                    return (ext.text, 0, 0, ext.ms);
            }
        }
        if (!Online) await ProbeAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        string primary = modelOverride ?? (jpeg != null ? VisionModel : (TextModel != "" ? TextModel : VisionModel));
        if (!Online || string.IsNullOrEmpty(primary)) return (null, 0, 0, 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var candidates = new List<string> { primary };
        if (!string.IsNullOrEmpty(PlannerModel) && PlannerModel != primary) candidates.Add(PlannerModel);
        long totalPrefill = 0, totalDecode = 0;
        bool anyDelta = false;
        foreach (string model in candidates)
        {
            ct.ThrowIfCancellationRequested();
            // Ollama's native /api/chat expects a string plus a sibling images array.
            var images = jpeg == null ? Array.Empty<string>()
                : (secondaryJpeg == null ? new[] { Convert.ToBase64String(jpeg) }
                    : new[] { Convert.ToBase64String(jpeg), Convert.ToBase64String(secondaryJpeg) });
            object body = jsonFormat
                ? new
                {
                    model, stream = true, keep_alive = "30m", format = "json",
                    messages = new object[]
                    {
                        new { role = "system", content = system },
                        new { role = "user", content = user, images },
                    },
                    options = new { temperature = 0, num_predict = 96, num_ctx = 4096 },
                }
                : new
                {
                    model, stream = true, keep_alive = "30m",
                    messages = new object[]
                    {
                        new { role = "system", content = system },
                        new { role = "user", content = user, images },
                    },
                    options = new { temperature = 0, num_predict = 220, num_ctx = 4096 },
                };
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, Base + "/api/chat")
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
                };
                using var resp = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                var text = new StringBuilder();
                long prefill = 0, decode = 0, thinkingChars = 0;
                string doneReason = "";
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    string line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("error", out _)) throw new InvalidDataException("Ollama could not process this input.");
                    if (root.TryGetProperty("message", out var msg))
                    {
                        if (msg.TryGetProperty("content", out var part))
                        {
                            ct.ThrowIfCancellationRequested();
                            string delta = part.GetString();
                            if (!string.IsNullOrEmpty(delta))
                            {
                                text.Append(delta);
                                anyDelta = true;
                                onDelta?.Invoke(delta);
                            }
                        }
                        if (msg.TryGetProperty("thinking", out var think) && think.ValueKind == JsonValueKind.String)
                            thinkingChars += think.GetString()?.Length ?? 0;
                    }
                    if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
                    {
                        if (root.TryGetProperty("prompt_eval_count", out var p)) prefill = p.GetInt64();
                        if (root.TryGetProperty("eval_count", out var d)) decode = d.GetInt64();
                        if (root.TryGetProperty("done_reason", out var dr)) doneReason = dr.GetString() ?? "";
                        totalPrefill += prefill;
                        totalDecode += decode;
                        string answer = text.ToString().Trim();
                        if (answer.Length > 0)
                            return (answer, totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
                        Program.Log($"model {model} returned empty content (done={doneReason}, eval={decode}, thinkingChars={thinkingChars})");
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (HttpRequestException) { Online = false; throw; }
            if (anyDelta) break;
        }
        return ("", totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
    }

    const string DefaultFireworksUrl = "https://api.fireworks.ai/inference/v1/chat/completions";
    const string DefaultFireworksModel = "accounts/fireworks/routers/deepseek-v4p1-flash-1214-ultrafast";

    static (string url, string model, string key) ResolveExternalPlanner()
    {
        string envKey = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_KEY") ?? "").Trim();
        string fwKey = (Environment.GetEnvironmentVariable("FIREWORKS_API_KEY") ?? "").Trim();
        string orKey = (Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") ?? "").Trim();
        string cbKey = (Environment.GetEnvironmentVariable("CEREBRAS_API_KEY") ?? "").Trim();
        string nvKey = (Environment.GetEnvironmentVariable("NVIDIA_API_KEY") ?? "").Trim();
        bool preferFw = Environment.GetEnvironmentVariable("FEATHER_PREFER_FIREWORKS") == "1" && fwKey.Length > 0;
        bool preferOr = !preferFw && Environment.GetEnvironmentVariable("FEATHER_PREFER_OPENROUTER") == "1" && orKey.Length > 0;
        string key = envKey.Length > 0 ? envKey : (preferFw ? fwKey : (preferOr ? orKey : (cbKey.Length > 0 ? cbKey : nvKey)));
        bool fromFireworks = (envKey.Length == 0 && preferFw) || key.StartsWith("fw_", StringComparison.OrdinalIgnoreCase);
        bool fromOpenRouter = !fromFireworks && ((envKey.Length == 0 && preferOr) || key.StartsWith("sk-or-", StringComparison.OrdinalIgnoreCase));
        bool fromCerebras = !fromFireworks && !fromOpenRouter && envKey.Length == 0 && cbKey.Length > 0;
        string keyDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lightning");
        if (key.Length == 0)
        {
            foreach (string name in new[] { "planner.key", "fireworks.key", "cerebras.key", "nvidia.key" })
            {
                string f = Path.Combine(keyDir, name);
                if (File.Exists(f))
                {
                    try { key = File.ReadAllText(f).Trim(); } catch { }
                    if (key.Length > 0)
                    {
                        if (name == "fireworks.key" || key.StartsWith("fw_", StringComparison.OrdinalIgnoreCase)) fromFireworks = true;
                        else if (name == "cerebras.key") fromCerebras = true;
                        else if (key.StartsWith("sk-or-", StringComparison.OrdinalIgnoreCase)) fromOpenRouter = true;
                        break;
                    }
                }
            }
        }
        if (key.Length == 0) return ("", "", "");
        if (key.StartsWith("csk-", StringComparison.OrdinalIgnoreCase)) fromCerebras = true;
        string url = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_URL") ?? "").Trim();
        if (url.Length == 0)
            url = fromFireworks ? DefaultFireworksUrl
                : fromOpenRouter ? "https://openrouter.ai/api/v1/chat/completions"
                : fromCerebras ? "https://api.cerebras.ai/v1/chat/completions" : DefaultNvidiaUrl;
        string model = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_API_MODEL") ?? "").Trim();
        if (model.Length == 0)
        {
            if (url.Contains("fireworks.ai", StringComparison.OrdinalIgnoreCase)) model = DefaultFireworksModel;
            else if (url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase)) model = "anthropic/claude-haiku-5.5";
            else if (url.Contains("cerebras.ai", StringComparison.OrdinalIgnoreCase)) model = "qwen-3.8-27b";
            else if (url.Contains("nvidia.com", StringComparison.OrdinalIgnoreCase)) model = DefaultNvidiaModel;
        }
        return model.Length > 0 ? (url, model, key) : ("", "", "");
    }

    internal static Dictionary<string, object> BuildExternalPayload(
        string url, string model, string system, string user, byte[] jpeg, bool jsonFormat,
        IReadOnlyList<ChatTurn> history = null, bool stream = false, bool highDetail = false, string reasoningOverride = null,
        byte[] secondaryJpeg = null)
    {
        bool noImg = Environment.GetEnvironmentVariable("FEATHER_PLANNER_NO_IMAGE") == "1";
        bool isFireworks = url.Contains("fireworks.ai", StringComparison.OrdinalIgnoreCase);
        bool isOpenRouter = url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase);
        bool isAnthropic = model.Contains("anthropic/", StringComparison.OrdinalIgnoreCase) ||
                           model.Contains("claude", StringComparison.OrdinalIgnoreCase);
        object systemMsg = isOpenRouter && isAnthropic
            ? new
            {
                role = "system",
                content = new object[]
                {
                    new { type = "text", text = system, cache_control = new { type = "ephemeral" } },
                },
            }
            : new { role = "system", content = system };

        var messages = new List<object>(2 + (history?.Count ?? 0) * 2) { systemMsg };
        if (history != null && history.Count > 0)
        {
            int start = Math.Max(0, history.Count - 16);
            for (int i = start; i < history.Count; i++)
            {
                var turn = history[i];
                if (string.IsNullOrWhiteSpace(turn.User) || string.IsNullOrWhiteSpace(turn.Assistant)) continue;
                bool isLastHistory = i == history.Count - 1;
                messages.Add(new { role = "user", content = turn.User });
                // Mark the final prior assistant turn ephemeral so Anthropic caches the whole multi-turn prefix!
                if (isOpenRouter && isAnthropic && isLastHistory)
                {
                    messages.Add(new
                    {
                        role = "assistant",
                        content = new object[]
                        {
                            new { type = "text", text = turn.Assistant, cache_control = new { type = "ephemeral" } },
                        },
                    });
                }
                else
                {
                    messages.Add(new { role = "assistant", content = turn.Assistant });
                }
            }
        }

        string imgDetail = highDetail ? "high" : "auto";
        object userContent;
        if (jpeg == null || noImg)
            userContent = user;
        else if (secondaryJpeg == null)
            userContent = new object[]
            {
                new { type = "text", text = user },
                new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg), detail = imgDetail } },
            };
        else
            userContent = new object[]
            {
                new { type = "text", text = user },
                new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg), detail = imgDetail } },
                new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(secondaryJpeg), detail = "high" } },
            };
        messages.Add(new { role = "user", content = userContent });

        string reasoningEffort = !string.IsNullOrWhiteSpace(reasoningOverride)
            ? reasoningOverride.Trim().ToLowerInvariant()
            : (Environment.GetEnvironmentVariable("FEATHER_PLANNER_REASONING") ?? (isFireworks ? "none" : "none")).Trim().ToLowerInvariant();
        bool fwNoThink = isFireworks && reasoningEffort is "off" or "none";
        var dict = new Dictionary<string, object>
        {
            ["model"] = model,
            ["stream"] = stream,
            ["temperature"] = jsonFormat ? 0 : 0.2,
            ["max_tokens"] = isFireworks ? (fwNoThink ? 512 : 2048) : (jsonFormat ? 320 : 260),
            ["messages"] = messages.ToArray(),
        };
        if (stream && (isOpenRouter || isFireworks))
            dict["stream_options"] = new { include_usage = true };
        if (isFireworks && reasoningEffort.Length > 0 && reasoningEffort != "default")
            dict["reasoning_effort"] = reasoningEffort is "off" or "none" ? "none" : reasoningEffort;
        if (isFireworks && Environment.GetEnvironmentVariable("FEATHER_FW_AFFINITY") != "0")
        {
            dict["user"] = FireworksSessionId;
            dict["prompt_cache_key"] = FireworksSessionId;
        }
        if (isFireworks && jsonFormat)
            dict["stop"] = new[] { "\nUser:", "\n<|" };
        if (jsonFormat)
        {
            // Anthropic models on OpenRouter and reasoning DeepSeek on Fireworks follow JSON prompts cleanly without strict response_format errors.
            if (!(isOpenRouter && isAnthropic) && !isFireworks)
                dict["response_format"] = new { type = "json_object" };
            if (!(isOpenRouter && isAnthropic) && !isFireworks && reasoningEffort.Length > 0 && reasoningEffort != "default")
                dict["reasoning_effort"] = reasoningEffort is "off" or "none" ? "none" : reasoningEffort;
        }
        else if (!isOpenRouter && !isFireworks && reasoningEffort.Length > 0 && reasoningEffort != "default" &&
                 (url.Contains("cerebras.ai", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(reasoningOverride)))
        {
            dict["reasoning_effort"] = reasoningEffort is "off" or "none" ? "none" : reasoningEffort;
        }
        return dict;
    }

    static long lastPrewarmPingTick;

    /// <summary>Opens/keeps the planner HTTP/2 TLS connection warm during speech onset or typed submit ($0, 0 tokens).</summary>
    internal static void PrewarmConnectionAsync()
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref lastPrewarmPingTick);
        if (prev > 0 && now - prev < 20_000) return;
        if (Interlocked.CompareExchange(ref lastPrewarmPingTick, now, prev) != prev) return;
        var (url, _, _) = ResolveExternalPlanner();
        if (url.Length == 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var uri = new Uri(url);
                string origin = uri.GetLeftPart(UriPartial.Authority) + "/";
                using var req = new HttpRequestMessage(HttpMethod.Head, origin);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var resp = await ExtHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            }
            catch { }
        });
    }

    static async Task<(string text, double ms)> TryExternalChatAsync(
        string system, string user, byte[] jpeg, bool jsonFormat, Action<string> onDelta, CancellationToken ct,
        IReadOnlyList<ChatTurn> history = null, bool highDetail = false, string reasoningOverride = null,
        byte[] secondaryJpeg = null)
    {
        if (Environment.TickCount64 < Interlocked.Read(ref externalCooldownUntil))
            return ("", 0);
        var (url, model, key) = ResolveExternalPlanner();
        if (url.Length == 0) return ("", 0);

        bool useStream = onDelta != null && Environment.GetEnvironmentVariable("FEATHER_PLANNER_NO_STREAM") != "1";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(18));
        try
        {
            var body = BuildExternalPayload(url, model, system, user, jpeg, jsonFormat, history, stream: useStream, highDetail: highDetail, reasoningOverride: reasoningOverride, secondaryJpeg: secondaryJpeg);
            string effLog = body.TryGetValue("reasoning_effort", out var reObj) ? reObj?.ToString() ?? "" : "";
            HttpResponseMessage resp = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
                };
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
                if (url.Contains("fireworks.ai", StringComparison.OrdinalIgnoreCase) && Environment.GetEnvironmentVariable("FEATHER_FW_AFFINITY") != "0")
                    req.Headers.TryAddWithoutValidation("x-session-affinity", FireworksSessionId);
                if (url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
                {
                    req.Headers.TryAddWithoutValidation("HTTP-Referer", "https://feather.local");
                    req.Headers.TryAddWithoutValidation("X-Title", "Feather");
                }
                resp = await ExtHttp.SendAsync(req, useStream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
                int status = (int)resp.StatusCode;
                if (attempt == 0 && status is 502 or 503 or 504)
                {
                    resp.Dispose();
                    await Task.Delay(260, timeoutCts.Token).ConfigureAwait(false);
                    continue;
                }
                break;
            }
            using var finalResp = resp;
            if (!finalResp.IsSuccessStatusCode)
            {
                int code = (int)finalResp.StatusCode;
                if (code == 402 || code == 429 || code >= 500)
                {
                    long cooldownMs = code == 402 ? 15_000 : 8_000;
                    if (code == 429 && finalResp.Headers.RetryAfter?.Delta is TimeSpan ra)
                        cooldownMs = Math.Clamp((long)ra.TotalMilliseconds, 2_000, 20_000);
                    Interlocked.Exchange(ref externalCooldownUntil, Environment.TickCount64 + cooldownMs);
                }
                Program.Log($"external planner HTTP {code} ({model}) — falling back");
                return ("", sw.Elapsed.TotalMilliseconds);
            }
            if (useStream)
            {
                bool isFw = url.Contains("fireworks.ai", StringComparison.OrdinalIgnoreCase);
                HttpResponseMessage curResp = finalResp;
                for (int streamTry = 0; streamTry < (isFw ? 2 : 1); streamTry++)
                {
                    if (streamTry == 1)
                    {
                        using var retryReq = new HttpRequestMessage(HttpMethod.Post, url)
                        {
                            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
                        };
                        retryReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
                        if (Environment.GetEnvironmentVariable("FEATHER_FW_AFFINITY") != "0")
                            retryReq.Headers.TryAddWithoutValidation("x-session-affinity", FireworksSessionId);
                        curResp = await ExtHttp.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                        if (!curResp.IsSuccessStatusCode)
                        {
                            Program.Log($"external planner stream retry HTTP {(int)curResp.StatusCode} ({model})");
                            curResp.Dispose();
                            break;
                        }
                    }
                    try
                    {
                        string fwReqId = isFw ? ExtractRequestId(curResp) : "";
                        await using var stream = await curResp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                        using var reader = new StreamReader(stream);
                        var sb = new StringBuilder();
                        var reasonSb = new StringBuilder();
                        int inTok = 0, cachedTok = 0, outTok = 0, reasonChars = 0;
                        string finishReason = "";
                        double firstTokMs = 0;
                        while (true)
                        {
                            timeoutCts.Token.ThrowIfCancellationRequested();
                            string line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                            if (line == null) break;
                            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                            string payload = line.Length > 5 ? line[5..].Trim() : "";
                            if (payload.Length == 0 || payload == "[DONE]") continue;
                            try
                            {
                                using var doc = JsonDocument.Parse(payload);
                                var root = doc.RootElement;
                                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                                    (inTok, cachedTok, outTok) = ExtractUsageObject(u);
                                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                                {
                                    var ch = choices[0];
                                    if (ch.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
                                        finishReason = frEl.GetString() ?? "";
                                    if (ch.TryGetProperty("delta", out var dObj) && dObj.ValueKind == JsonValueKind.Object)
                                    {
                                        if (dObj.TryGetProperty("reasoning_content", out var rcEl) && rcEl.ValueKind == JsonValueKind.String)
                                        {
                                            string rChunk = rcEl.GetString() ?? "";
                                            reasonChars += rChunk.Length;
                                            if (rChunk.Length > 0)
                                            {
                                                reasonSb.Append(rChunk);
                                                if (reasonSb.Length > 12288)
                                                    reasonSb.Remove(0, reasonSb.Length - 12288);
                                            }
                                        }
                                        if (dObj.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                                        {
                                            string chunk = cEl.GetString() ?? "";
                                            if (chunk.Length > 0)
                                            {
                                                if (firstTokMs == 0) firstTokMs = sw.Elapsed.TotalMilliseconds;
                                                sb.Append(chunk);
                                                onDelta?.Invoke(chunk);
                                            }
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                        string streamed = sb.ToString().Trim();
                        if (streamed.Length == 0 && jsonFormat && reasonSb.Length > 0)
                        {
                            string salvaged = TryExtractJsonFromReasoning(reasonSb.ToString());
                            if (salvaged.Length > 0)
                            {
                                Program.Log($"external planner stream ({model}, effort={effLog}, rchars={reasonChars}, salvaged=1, ttft={sw.Elapsed.TotalMilliseconds:0}ms, total={sw.Elapsed.TotalMilliseconds:0}ms, in={inTok}, cached={cachedTok}, out={outTok}, turns={history?.Count ?? 0})");
                                return (salvaged, sw.Elapsed.TotalMilliseconds);
                            }
                        }
                        if (streamed.Length > 0)
                        {
                            Program.Log($"external planner stream ({model}, effort={effLog}, rchars={reasonChars}, ttft={firstTokMs:0}ms, total={sw.Elapsed.TotalMilliseconds:0}ms, in={inTok}, cached={cachedTok}, out={outTok}, turns={history?.Count ?? 0}{(fwReqId.Length > 0 ? ", req=" + fwReqId : "")}{(streamTry > 0 ? ", retry=1" : "")})");
                            return (streamed, sw.Elapsed.TotalMilliseconds);
                        }
                        Program.Log($"external planner stream empty ({model}, effort={effLog}, finish={finishReason}, rchars={reasonChars}, in={inTok}, cached={cachedTok}, out={outTok}, try={streamTry + 1})");
                        if (streamTry == 0 && isFw)
                        {
                            // Retry once fast on Fireworks instead of paying a 3.3s cold fallback; drop reasoning if it exhausted max_tokens.
                            if (finishReason == "length" || reasonChars > 900)
                            {
                                body["reasoning_effort"] = "none";
                                body["max_tokens"] = 512;
                                effLog = "none";
                            }
                            continue;
                        }
                    }
                    finally
                    {
                        if (streamTry > 0) curResp.Dispose();
                    }
                }
                return ("", sw.Elapsed.TotalMilliseconds);
            }
            string raw = await finalResp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            string text = ParseOpenAiContent(raw);
            if (text.Length == 0)
            {
                Program.Log($"external planner empty ({model}) — falling back to local");
                return ("", sw.Elapsed.TotalMilliseconds);
            }
            onDelta?.Invoke(text);
            var (pTok, chTok, oTok) = ParseOpenAiUsage(raw);
            string reqId = url.Contains("fireworks.ai", StringComparison.OrdinalIgnoreCase) ? ExtractRequestId(finalResp) : "";
            Program.Log($"external planner ({model}, {sw.Elapsed.TotalMilliseconds:0} ms, in={pTok}, cached={chTok}, out={oTok}, turns={history?.Count ?? 0}{(reqId.Length > 0 ? ", req=" + reqId : "")})");
            return (text, sw.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Program.Log($"external planner fallback ({model}): {ex.Message}");
            return ("", sw.Elapsed.TotalMilliseconds);
        }
    }

    static string ExtractRequestId(HttpResponseMessage resp)
    {
        if (resp?.Headers == null) return "";
        if (resp.Headers.TryGetValues("x-request-id", out var v1))
            return (v1.FirstOrDefault() ?? "").Trim();
        if (resp.Headers.TryGetValues("request-id", out var v2))
            return (v2.FirstOrDefault() ?? "").Trim();
        return "";
    }

    internal static string TryExtractJsonFromReasoning(string reasoning)
    {
        if (string.IsNullOrWhiteSpace(reasoning)) return "";
        string bestSteps = "";
        string bestAction = "";
        int i = 0;
        while (i < reasoning.Length)
        {
            int start = reasoning.IndexOf('{', i);
            if (start < 0) break;
            int depth = 0;
            bool inStr = false, esc = false;
            int end = -1;
            for (int j = start; j < reasoning.Length; j++)
            {
                char c = reasoning[j];
                if (inStr) { if (esc) esc = false; else if (c == '\\') esc = true; else if (c == '"') inStr = false; continue; }
                if (c == '"') inStr = true;
                else if (c == '{') depth++;
                else if (c == '}') { depth--; if (depth == 0) { end = j; break; } }
            }
            if (end < 0) break;
            string cand = reasoning.Substring(start, end - start + 1).Trim();
            if (cand.Contains("\"steps\"", StringComparison.Ordinal)) bestSteps = cand;
            else if (cand.Contains("\"action\"", StringComparison.Ordinal)) bestAction = cand;
            i = end + 1;
        }
        return bestSteps.Length > 0 ? bestSteps : bestAction;
    }

    static (int prompt, int cached, int completion) ExtractUsageObject(JsonElement u)
    {
        int p = u.TryGetProperty("prompt_tokens", out var pv) && pv.TryGetInt32(out int pi) ? pi : 0;
        int c = u.TryGetProperty("completion_tokens", out var cv) && cv.TryGetInt32(out int ci) ? ci : 0;
        int ch = 0;
        if (u.TryGetProperty("prompt_tokens_details", out var pd) && pd.ValueKind == JsonValueKind.Object &&
            pd.TryGetProperty("cached_tokens", out var chv) && chv.TryGetInt32(out int chi))
            ch = chi;
        else if (u.TryGetProperty("cache_read_input_tokens", out var cr) && cr.TryGetInt32(out int cri))
            ch = cri;
        return (p, ch, c);
    }

    static (int prompt, int cached, int completion) ParseOpenAiUsage(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (0, 0, 0);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
                return (0, 0, 0);
            return ExtractUsageObject(u);
        }
        catch { return (0, 0, 0); }
    }

    internal static string ParseOpenAiContent(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return "";
            var msg = choices[0].GetProperty("message");
            if (!msg.TryGetProperty("content", out var content)) return "";
            if (content.ValueKind == JsonValueKind.String) return (content.GetString() ?? "").Trim();
            if (content.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in content.EnumerateArray())
                    if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                        sb.Append(t.GetString());
                return sb.ToString().Trim();
            }
            return "";
        }
        catch { return ""; }
    }

    /// <summary>Short text completion for the planner / unknown requests.</summary>
    public static async Task<string> ChatAsync(string system, string user, int maxTokens = 120, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Online) await ProbeAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!Online || string.IsNullOrEmpty(TextModel)) return null;
        var body = new
        {
            model = TextModel,
            stream = false,
            messages = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user },
            },
            options = new { temperature = 0.2, num_predict = maxTokens },
        };
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(Base + "/api/chat", content, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!resp.IsSuccessStatusCode) return null;
            string txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(txt);
            return doc.RootElement.GetProperty("message").GetProperty("content").GetString();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { return null; }
    }
}
