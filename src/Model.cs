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

    // Internal deterministic-test seam. Null in normal operation.
    internal static Func<string, Bitmap, CancellationToken, Task<(int x, int y)?>> GroundOverride;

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
            string[] pref = { "qwen3-vl:2b", "qwen3-vl:4b", "qwen3-vl", "qwen2.5vl:3b", "qwen2.5vl:7b", "qwen2.5vl", "llava" };
            VisionModel = "";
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
            // Planning needs a non-thinking vision model; Qwen3-VL spends the whole token
            // budget on hidden reasoning and returns empty content for action prompts.
            string[] ppref = { "qwen2.5vl:3b", "qwen2.5vl:7b", "qwen2.5vl", "llava" };
            PlannerModel = "";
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

    /// <summary>Ask the VLM where an element is. Returns absolute virtual-screen coordinates, or null.</summary>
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
        int W = screen.Width, H = screen.Height;
        string prompt =
            $"You are a GUI grounding model. Look at the screenshot ({W}x{H} pixels). " +
            $"Find the element described as: \"{target}\". Reply with ONLY the pixel coordinates of its center in the form x,y (numbers in 0..{W} and 0..{H}). Nothing else.";
        ct.ThrowIfCancellationRequested();
        string png = PngBase64(screen);
        ct.ThrowIfCancellationRequested();
        var body = new
        {
            model = VisionModel,
            stream = false,
            messages = new object[]
            {
                new { role = "user", content = prompt, images = new[] { png } }
            },
            options = new { temperature = 0, num_predict = 12 },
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
            var m = Regex.Match(ans, @"(-?\d+)\s*[, ]\s*(-?\d+)");
            if (!m.Success) return null;
            int x = int.Parse(m.Groups[1].Value), y = int.Parse(m.Groups[2].Value);
            if (x < 0 || y < 0 || x > W || y > H) return null;
            return (vs.Left + x, vs.Top + y);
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
            foreach (string modelName in new[] { VisionModel, PlannerModel }.Where(m => m.Length > 0).Distinct())
            {
                var body = new
                {
                    model = modelName,
                    stream = false,
                    keep_alive = "30m",
                    messages = new object[] { new { role = "user", content = "Reply OK." } },
                    options = new { num_predict = 1, num_ctx = 2048 },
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
        string system, string user, byte[] jpeg, Action<string> onDelta, CancellationToken ct, string modelOverride = null)
    {
        ct.ThrowIfCancellationRequested();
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
            var body = new
            {
                model, stream = true, keep_alive = "30m",
                messages = new object[]
                {
                    new { role = "system", content = system },
                    new { role = "user", content = user, images },
                },
                options = new { temperature = 0, num_predict = 96, num_ctx = 2048 },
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
