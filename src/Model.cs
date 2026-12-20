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
    static readonly HttpClient ExtHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(10) };
    const string DefaultNvidiaUrl = "https://integrate.api.nvidia.com/v1/chat/completions";
    const string DefaultNvidiaModel = "nvidia/nemotron-3.5-super-vl-120b-a12b";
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
        // Stage 1: coarse locate at 1280 px (much sharper small text than 896 px).
        var coarse = await QueryPointAsync(
            $"Locate the center of \"{target}\" on this screen. Return JSON: {{\"point\": [x, y]}} using 0-1000 normalized coordinates.",
            LiveContext.EncodeJpeg(screen, 1280, 78), target, ct).ConfigureAwait(false);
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

    internal static string[] ExternalBackendOrder()
    {
        string pref = (Environment.GetEnvironmentVariable("FEATHER_BACKEND") ?? "").Trim().ToLowerInvariant();
        return pref switch
        {
            "claude" => ["claude", "agy", "codex"],
            "agy" => ["agy", "claude", "codex"],
            "codex" => ["codex", "claude", "agy"],
            "ollama" => [],
            _ => ["claude", "agy", "codex"],
        };
    }

    internal static async Task<(string text, long prefill, long decode, double ms)> StreamChatAsync(
        string system, string user, byte[] jpeg, Action<string> onDelta, CancellationToken ct, string modelOverride = null, bool jsonFormat = false, bool allowExternal = true)
    {
        ct.ThrowIfCancellationRequested();
        var chatHook = ChatOverride;
        if (chatHook != null)
        {
            var r = await chatHook(system, user, jpeg, ct).ConfigureAwait(false);
            return (r.text, 0, 0, r.ms);
        }
        if (allowExternal && (jsonFormat || Environment.GetEnvironmentVariable("FEATHER_EXTERNAL_LIVE") == "1"))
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
            }
            var ext = await TryExternalChatAsync(system, user, jpeg, jsonFormat, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(ext.text))
            {
                onDelta?.Invoke(ext.text);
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
            var images = jpeg == null ? Array.Empty<string>() : new[] { Convert.ToBase64String(jpeg) };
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

    static (string url, string model, string key) ResolveExternalPlanner()
    {
        string envKey = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_KEY") ?? "").Trim();
        string nvKey = (Environment.GetEnvironmentVariable("NVIDIA_API_KEY") ?? "").Trim();
        string key = envKey.Length > 0 ? envKey : nvKey;
        string keyDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lightning");
        if (key.Length == 0)
        {
            foreach (string name in new[] { "planner.key", "nvidia.key" })
            {
                string f = Path.Combine(keyDir, name);
                if (File.Exists(f))
                {
                    try { key = File.ReadAllText(f).Trim(); } catch { }
                    if (key.Length > 0) break;
                }
            }
        }
        if (key.Length == 0) return ("", "", "");
        string url = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_URL") ?? "").Trim();
        if (url.Length == 0) url = DefaultNvidiaUrl;
        string model = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_API_MODEL") ?? "").Trim();
        if (model.Length == 0) model = url.Contains("nvidia.com", StringComparison.OrdinalIgnoreCase) ? DefaultNvidiaModel : "";
        return model.Length > 0 ? (url, model, key) : ("", "", "");
    }

    static async Task<(string text, double ms)> TryExternalChatAsync(
        string system, string user, byte[] jpeg, bool jsonFormat, CancellationToken ct)
    {
        if (Environment.TickCount64 < Interlocked.Read(ref externalCooldownUntil))
            return ("", 0);
        var (url, model, key) = ResolveExternalPlanner();
        if (url.Length == 0) return ("", 0);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(9));
        try
        {
            bool noImg = Environment.GetEnvironmentVariable("FEATHER_PLANNER_NO_IMAGE") == "1";
            object userContent = jpeg == null || noImg
                ? user
                : new object[]
                {
                    new { type = "text", text = user },
                    new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg), detail = "low" } },
                };
            string reasoningEffort = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_REASONING") ?? "none").Trim().ToLowerInvariant();
            object body;
            if (jsonFormat)
            {
                var dict = new Dictionary<string, object>
                {
                    ["model"] = model,
                    ["stream"] = false,
                    ["temperature"] = 0,
                    ["max_tokens"] = 120,
                    ["response_format"] = new { type = "json_object" },
                    ["messages"] = new object[]
                    {
                        new { role = "system", content = system },
                        new { role = "user", content = userContent },
                    },
                };
                if (reasoningEffort.Length > 0 && reasoningEffort != "default")
                    dict["reasoning_effort"] = reasoningEffort;
                body = dict;
            }
            else
            {
                body = new
                {
                    model,
                    temperature = 0.2,
                    max_tokens = 220,
                    messages = new object[]
                    {
                        new { role = "system", content = system },
                        new { role = "user", content = userContent },
                    },
                };
            }
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            using var resp = await ExtHttp.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                if (code == 429 || code >= 500)
                    Interlocked.Exchange(ref externalCooldownUntil, Environment.TickCount64 + 30_000);
                Program.Log($"external planner HTTP {code} ({model}) — falling back to local");
                return ("", sw.Elapsed.TotalMilliseconds);
            }
            string raw = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            string text = ParseOpenAiContent(raw);
            if (text.Length == 0)
            {
                Program.Log($"external planner empty ({model}) — falling back to local");
                return ("", sw.Elapsed.TotalMilliseconds);
            }
            Program.Log($"external planner ({model}, {sw.Elapsed.TotalMilliseconds:0} ms)");
            return (text, sw.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref externalCooldownUntil, Environment.TickCount64 + 30_000);
            Program.Log($"external planner fallback ({model}): {ex.Message}");
            return ("", sw.Elapsed.TotalMilliseconds);
        }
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
