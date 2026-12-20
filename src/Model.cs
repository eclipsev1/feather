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
        string prompt =
            $"Locate the center of \"{target}\" on this screen. Return JSON: {{\"point\": [x, y]}} using 0-1000 normalized coordinates.";
        ct.ThrowIfCancellationRequested();
        byte[] jpeg = LiveContext.EncodeJpeg(screen, 896, 76);
        string b64 = Convert.ToBase64String(jpeg);
        ct.ThrowIfCancellationRequested();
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
            if (!m.Success) { Program.Log($"Model.GroundAsync '{target}' unparsed raw={ans}"); return null; }
            int nx = int.Parse(m.Groups[1].Value), ny = int.Parse(m.Groups[2].Value);
            if (nx < 0 || ny < 0 || nx > 1000 || ny > 1000) return null;
            int px = vs.Left + (int)Math.Round(nx * W / 1000.0);
            int py = vs.Top + (int)Math.Round(ny * H / 1000.0);
            Program.Log($"Model.GroundAsync '{target}' raw={ans.ReplaceLineEndings(" ")} -> norm=({nx},{ny}) px=({px},{py}) vs={W}x{H}");
            return (px, py);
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

    internal static async Task<(string text, long prefill, long decode, double ms)> StreamChatAsync(
        string system, string user, byte[] jpeg, Action<string> onDelta, CancellationToken ct, string modelOverride = null, bool jsonFormat = false)
    {
        ct.ThrowIfCancellationRequested();
        var chatHook = ChatOverride;
        if (chatHook != null)
        {
            var r = await chatHook(system, user, jpeg, ct).ConfigureAwait(false);
            return (r.text, 0, 0, r.ms);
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
                    options = new { temperature = 0, num_predict = 180, num_ctx = 4096 },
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
