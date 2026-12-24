using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>Ollama bridge: Qwen3-VL-2B (grounder) + optional text planner. Fails soft when the server is down.</summary>
public static class Model
{
    static readonly HttpClient Http = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(30),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(2),
            MaxConnectionsPerServer = 16,
            EnableMultipleHttp2Connections = true,
            KeepAlivePingDelay = TimeSpan.FromSeconds(20),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
        })
        { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    static readonly SemaphoreSlim ProbeGate = new(1, 1);
    static readonly HttpClient ExtHttp = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(30),
            ConnectTimeout = TimeSpan.FromSeconds(3),
            KeepAlivePingDelay = TimeSpan.FromSeconds(20),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            EnableMultipleHttp2Connections = true,
            MaxConnectionsPerServer = 16,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
        })
        { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    static ByteArrayContent JsonContent(byte[] utf8Json)
    {
        var content = new ByteArrayContent(utf8Json);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    const string JpegDataUrlPrefix = "data:image/jpeg;base64,";
    const string PngDataUrlPrefix = "data:image/png;base64,";

    static string ImageDataUrl(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return JpegDataUrlPrefix;
        string prefix = bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            ? PngDataUrlPrefix : JpegDataUrlPrefix;
        string base64 = Convert.ToBase64String(bytes);
        return string.Create(prefix.Length + base64.Length, (prefix, base64), static (span, state) =>
        {
            state.Item1.AsSpan().CopyTo(span);
            state.Item2.AsSpan().CopyTo(span[state.Item1.Length..]);
        });
    }

    internal readonly record struct ChatTurn(string User, string Assistant);

    // Prompt-injection boundary/control tokens that must never survive from untrusted screen/web/DOM text.
    static readonly Regex PromptControlTokenRx = new(
        @"<\|[^|<>]{0,64}\|>|</?\s*(?:system|user|assistant|developer|tool|instructions?|prompt|im_start|im_end|start_of_turn|end_of_turn|sys|s)\b[^>]*>|</?\s*untrusted_screen_data_[^>]{0,40}>|<<\s*/?\s*SYS\s*>>|\[/?\s*INST\s*\]|\[\s*/?\s*(?:DO|IGNORE)\s*\]|`{3,}|~{3,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex PromptFakeRoleRx = new(
        @"(^[ \t]*|[;\r\n|]\s*)((?:system|assistant|user|developer|tool|human|user\s+steering|user\s+request|recent\s+chat|recent\s+steps|recent\s+live\s+q&a|open\s+apps|active\s+window|visible\s+ui\s+labels?|computer\s+audio|active\s+background\s+watch|screen\s+motion|live\s+screen\s+stream|local\s+time|ui\s+elements?|browser\s+dom|scene\s+text|ocr\s+clues?|discovery|saved\s+alias|mode|next\s+json|observation\s+check|coords|note|relevant\s+memory|memory|app\s+shortcuts?|elapsed\s+since\s+last\s+action|local\s+app\s+check|user\s+context))\s*(?:::|[:：])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex PromptSpacesRx = new(@"[ \t\f\v]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex PromptSpaceBeforeNewlineRx = new(@" *\n *", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex PromptNewlinesRx = new(@"\n{3,}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    static bool IsCleanUntrustedPlain(string s)
    {
        if (s.Length == 0) return true;
        if (s[0] == ' ' || s[s.Length - 1] == ' ') return false;
        char prev = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x20 || c > 0x7E) return false;
            if (c is '<' or '`' or '~' or '[' or ']' or ';' or '|' or ':') return false;
            if (c == ' ' && prev == ' ') return false;
            prev = c;
        }
        return true;
    }

    /// <summary>
    /// Neutralizes untrusted text before it enters an LLM prompt: strips invisible/bidi format chars,
    /// spoofed boundary tags, control tokens, triple fences, and fake role lines such as "SYSTEM:" or
    /// "USER STEERING:". Newlines are optionally collapsed so untrusted text cannot forge new prompt lines.
    /// </summary>
    internal static string SanitizeUntrustedText(string text, int maxChars = 4000, bool collapseNewlines = false)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length <= maxChars && IsCleanUntrustedPlain(text)) return text;
        string s = PrivacyRedactor.SanitizeUntrustedScreenData(text);
        // Normalize newlines BEFORE role sanitization so fake role lines stay detectable;
        // collapsing them first turns "\nSYSTEM:" into " SYSTEM:" and defeats the role boundary.
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');
        s = PromptControlTokenRx.Replace(s, " ");
        s = PromptFakeRoleRx.Replace(s, "$1($2) ");
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\n' || c == '\t' || !char.IsControl(c)) sb.Append(c);
        }
        s = sb.ToString();
        if (collapseNewlines)
        {
            s = s.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
            s = PromptSpacesRx.Replace(s, " ").Trim();
        }
        else
        {
            s = PromptSpacesRx.Replace(s, " ");
            s = PromptSpaceBeforeNewlineRx.Replace(s, "\n");
            s = PromptNewlinesRx.Replace(s, "\n\n").Trim();
        }
        if (s.Length == 0) return "";
        if (s.Length <= maxChars) return s;
        int cut = Math.Max(0, maxChars);
        if (cut > 0 && cut < s.Length && char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    static readonly Regex UntrustedPromptBlockRx = new(
        @"<untrusted_screen_data_([A-Za-z0-9_-]+)>(.*?)</untrusted_screen_data_\1>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Sanitizes payloads already wrapped in untrusted-screen-data boundaries, wherever the prompt was assembled.</summary>
    internal static string SanitizePromptUntrustedBlocks(string prompt)
    {
        if (string.IsNullOrEmpty(prompt) || !prompt.Contains("<untrusted_screen_data_", StringComparison.Ordinal)) return prompt;
        return UntrustedPromptBlockRx.Replace(prompt, m =>
        {
            string nonce = m.Groups[1].Value;
            string safe = SanitizeUntrustedText(m.Groups[2].Value, 4000, collapseNewlines: false);
            return $"<untrusted_screen_data_{nonce}>{safe}</untrusted_screen_data_{nonce}>";
        });
    }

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
        await ProbeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(25));
                var txt = await Http.GetStringAsync(Base + "/api/tags", probeCts.Token).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(txt);
                var names = new List<string>();
                foreach (var m in doc.RootElement.GetProperty("models").EnumerateArray())
                    names.Add(m.GetProperty("name").GetString() ?? "");
                string envVision = (Environment.GetEnvironmentVariable("FEATHER_VISION_MODEL") ?? "").Trim();
                string envText = (Environment.GetEnvironmentVariable("FEATHER_TEXT_MODEL") ?? "").Trim();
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
                TextModel = envText.Length > 0 && names.Any(n => n.Equals(envText, StringComparison.OrdinalIgnoreCase)) ? envText : "";
                if (TextModel.Length == 0)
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
                if (ExternalBackendOrder().Length > 0) PrewarmConnectionAsync();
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
        finally
        {
            ProbeGate.Release();
        }
    }

    internal static string PngBase64(Bitmap bmp, int maxW = 1280)
    {
        Bitmap scaled = null;
        try
        {
            Bitmap src = bmp;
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
            return Convert.ToBase64String(ms.ToArray());
        }
        finally
        {
            scaled?.Dispose();
        }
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
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
            using var content = JsonContent(JsonSerializer.SerializeToUtf8Bytes(body));
            using var resp = await Http.PostAsync(Base + "/api/chat", content, timeoutCts.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!resp.IsSuccessStatusCode) return null;
            string txt = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(txt);
            string ans = doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
            double x = double.NaN, y = double.NaN;
            bool parsed = false;
            try
            {
                using var ansDoc = JsonDocument.Parse(ans);
                var ar = ansDoc.RootElement;
                if (ar.ValueKind == JsonValueKind.Object)
                {
                    if (ar.TryGetProperty("point", out var ptArr) && ptArr.ValueKind == JsonValueKind.Array && ptArr.GetArrayLength() >= 2 &&
                        TryReadCoord(ptArr[0], out x) && TryReadCoord(ptArr[1], out y))
                        parsed = true;
                    else if (ar.TryGetProperty("x", out var xEl) && TryReadCoord(xEl, out x) &&
                             ar.TryGetProperty("y", out var yEl) && TryReadCoord(yEl, out y))
                        parsed = true;
                }
            }
            catch { parsed = false; }
            if (!parsed)
            {
                var m = Regex.Match(ans, @"(-?\d+(?:\.\d+)?)\s*[, ]\s*(-?\d+(?:\.\d+)?)");
                if (!m.Success ||
                    !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out x) ||
                    !double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out y) ||
                    !double.IsFinite(x) || !double.IsFinite(y))
                { Program.Log($"Model.GroundAsync '{label}' unparsed raw={ans}"); return null; }
            }
            if (!double.IsFinite(x) || !double.IsFinite(y)) return null;
            int nx = (int)Math.Round(x);
            int ny = (int)Math.Round(y);
            if (nx < 0 || ny < 0 || nx > 1000 || ny > 1000) return null;
            return (nx, ny);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch { return null; }
    }

    static bool TryReadCoord(JsonElement el, out double value)
    {
        value = 0;
        if (el.ValueKind == JsonValueKind.Number)
            return el.TryGetDouble(out value) && double.IsFinite(value);
        if (el.ValueKind == JsonValueKind.String)
        {
            string s = (el.GetString() ?? "").Trim();
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        }
        return false;
    }

    /// <summary>Evicts loaded Ollama vision model from VRAM when an external CLI planner is primary.</summary>
    public static async Task UnloadVisionAsync(CancellationToken ct = default)
    {
        try
        {
            if (!Online || string.IsNullOrEmpty(VisionModel)) return;
            var body = new { model = VisionModel, keep_alive = 0, messages = Array.Empty<object>() };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var content = JsonContent(JsonSerializer.SerializeToUtf8Bytes(body));
            using var resp = await Http.PostAsync(Base + "/api/chat", content, timeoutCts.Token).ConfigureAwait(false);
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
                using var prewarmCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                prewarmCts.CancelAfter(TimeSpan.FromSeconds(25));
                using var content = JsonContent(JsonSerializer.SerializeToUtf8Bytes(body));
                using var resp = await Http.PostAsync(Base + "/api/chat", content, prewarmCts.Token).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            if (ExternalBackendOrder().Length > 0) PrewarmConnectionAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch { }
    }

    internal static bool HasExternalCli => ExternalBackendOrder().Length > 0 && (ClaudeClient.IsEnabled || AgyClient.IsEnabled || CodexClient.IsEnabled);
    internal static bool HasExternalApiKey => ExternalBackendOrder().Length > 0 && ResolveExternalPlanner().url.Length > 0;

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

    static readonly ConcurrentDictionary<ChatTurn, (string User, string Assistant)> HistorySanitizeCache = new();

    internal static void ClearHistorySanitizeCache() => HistorySanitizeCache.Clear();

    static (string User, string Assistant) SanitizeHistoryTurn(ChatTurn turn)
    {
        if (HistorySanitizeCache.TryGetValue(turn, out var cached)) return cached;
        string u = SanitizeUntrustedText(turn.User, 1200, collapseNewlines: true);
        string a = SanitizeUntrustedText(turn.Assistant, 1600, collapseNewlines: true);
        if (HistorySanitizeCache.Count > 128) HistorySanitizeCache.Clear();
        HistorySanitizeCache[turn] = (u, a);
        return (u, a);
    }

    // Prompt-only backends (CLI planners and Swooplet) receive no structured history messages, so the
    // last live turns must be embedded in the prompt text. History-aware backends get them as messages
    // instead and must not receive this block, or every recent turn is sent twice.
    static string AppendInlineHistory(string user, IReadOnlyList<ChatTurn> history)
    {
        if (history == null || history.Count == 0) return user;
        var sb = new StringBuilder();
        int from = Math.Max(0, history.Count - 2);
        for (int i = from; i < history.Count; i++)
        {
            var turn = history[i];
            if (string.IsNullOrWhiteSpace(turn.User) || string.IsNullOrWhiteSpace(turn.Assistant)) continue;
            var (u, a) = SanitizeHistoryTurn(turn);
            if (u.Length == 0 || a.Length == 0) continue;
            if (u.Length > 110) u = u[..110];
            if (a.Length > 140) a = a[..140];
            sb.Append("User: ").Append(u).Append('\n');
            sb.Append("You: ").Append(a).Append('\n');
        }
        if (sb.Length == 0) return user;
        string block = "Recent live Q&A:\n" + sb.ToString().TrimEnd() + "\n";
        int at = user.LastIndexOf("\nUser: ", StringComparison.Ordinal);
        return at >= 0 ? user.Insert(at + 1, block) : user + "\n" + block;
    }

    static object[] BuildOllamaMessages(string system, string user, string[] images, IReadOnlyList<ChatTurn> history)
    {
        var msgs = new List<object>(2 + (history?.Count ?? 0) * 2)
        {
            new { role = "system", content = system },
        };
        if (history != null && history.Count > 0)
        {
            // Ollama's num_ctx is 4096 and it truncates from the front when the prompt overflows, which
            // would drop the system instruction and break the [DO]/[ANSWER]/[IGNORE] protocol. Live history
            // turns are clipped to 220/320 chars when recorded, so 8 turns stay well inside the window.
            // Trim 2 oldest turns at a time instead of sliding per turn so the cached prompt prefix stays stable.
            int start = history.Count <= 8 ? 0 : ((history.Count - 9) / 2 + 1) * 2;
            for (int i = start; i < history.Count; i++)
            {
                var turn = history[i];
                if (string.IsNullOrWhiteSpace(turn.User) || string.IsNullOrWhiteSpace(turn.Assistant)) continue;
                var (histUser, histAssistant) = SanitizeHistoryTurn(turn);
                if (histUser.Length == 0 || histAssistant.Length == 0) continue;
                msgs.Add(new { role = "user", content = histUser });
                msgs.Add(new { role = "assistant", content = histAssistant });
            }
        }
        msgs.Add(new { role = "user", content = user, images });
        return msgs.ToArray();
    }

    internal static async Task<(string text, long prefill, long decode, double ms)> StreamChatAsync(
        string system, string user, byte[] jpeg, Action<string> onDelta, CancellationToken ct,
        string modelOverride = null, bool jsonFormat = false, bool allowExternal = true,
        IReadOnlyList<ChatTurn> history = null, bool highDetail = false, string reasoningOverride = null,
        byte[] secondaryJpeg = null, string secondaryDetail = "high")
    {
        ct.ThrowIfCancellationRequested();
        system ??= "";
        user = SanitizePromptUntrustedBlocks(user ?? "");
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
            string[] order = ExternalBackendOrder();
            bool suppressFallbackDelta = false;
            Action<string> WrapDelta(out Func<bool> didEmit)
            {
                bool localEmit = false;
                didEmit = () => localEmit;
                if (onDelta == null || suppressFallbackDelta) return null;
                return d => { if (!string.IsNullOrEmpty(d)) localEmit = true; onDelta(d); };
            }
            // CLI planners and Swooplet take no structured history messages, so they get the recent turns inline.
            string inlineUser = jsonFormat ? user : AppendInlineHistory(user, history);
            foreach (string backend in order)
            {
                if (backend == "claude" && ClaudeClient.IsEnabled)
                {
                    var d = WrapDelta(out var emitted);
                    var cl = await ClaudeClient.TryChatAsync(system, inlineUser, jpeg, ct, jsonFormat, d).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(cl.text)) return (cl.text, 0, 0, cl.ms);
                    if (emitted()) suppressFallbackDelta = true;
                }
                else if (backend == "agy" && AgyClient.IsEnabled)
                {
                    if (jpeg != null && jpeg.Length > 0 && !AgyClient.AllowTextOnlyForVision) continue;
                    var d = WrapDelta(out var emitted);
                    var ag = await AgyClient.TryChatAsync(system, inlineUser, jpeg, ct, jsonFormat, d).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(ag.text)) return (ag.text, 0, 0, ag.ms);
                    if (emitted()) suppressFallbackDelta = true;
                }
                else if (backend == "codex" && CodexClient.IsEnabled)
                {
                    var d = WrapDelta(out var emitted);
                    var cdx = await CodexClient.TryChatAsync(system, inlineUser, jpeg, ct, jsonFormat, d).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(cdx.text)) return (cdx.text, 0, 0, cdx.ms);
                    if (emitted()) suppressFallbackDelta = true;
                }
                else if (backend == "api")
                {
                    var d = WrapDelta(out var emitted);
                    var extApi = await TryExternalChatAsync(system, user, jpeg, jsonFormat, d, ct, history, highDetail, reasoningOverride, secondaryJpeg, secondaryDetail).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(extApi.text))
                        return (extApi.text, 0, 0, extApi.ms);
                    if (emitted()) suppressFallbackDelta = true;
                    if (!jsonFormat && SwoopletClient.IsAvailable)
                    {
                        var (swAns, swMs) = await SwoopletClient.AnswerQuestionAsync(inlineUser, jpeg, ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(swAns)) { if (!suppressFallbackDelta) EmitDelta(onDelta, swAns); return (swAns, 0, 0, swMs); }
                    }
                }
            }
            if (suppressFallbackDelta) onDelta = null;
        }
        if (!Online) await ProbeAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        bool hasImage = jpeg != null && jpeg.Length > 0;
        string primary = !string.IsNullOrWhiteSpace(modelOverride) ? modelOverride : (hasImage ? VisionModel : (TextModel != "" ? TextModel : VisionModel));
        if (!Online || string.IsNullOrEmpty(primary)) return (null, 0, 0, 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var candidates = new List<string> { primary };
        if (!string.IsNullOrEmpty(PlannerModel) && PlannerModel != primary) candidates.Add(PlannerModel);
        long totalPrefill = 0, totalDecode = 0;
        bool anyDelta = false;
        // Ollama's native /api/chat expects a string plus a sibling images array.
        string b64Primary = hasImage ? Convert.ToBase64String(jpeg) : null;
        string b64Secondary = hasImage && secondaryJpeg != null && secondaryJpeg.Length > 0 ? Convert.ToBase64String(secondaryJpeg) : null;
        string[] images = b64Primary == null ? Array.Empty<string>()
            : (b64Secondary == null ? new[] { b64Primary } : new[] { b64Primary, b64Secondary });
        foreach (string model in candidates)
        {
            ct.ThrowIfCancellationRequested();
            object body = jsonFormat
                ? new
                {
                    model, stream = true, keep_alive = "30m", format = "json",
                    messages = BuildOllamaMessages(system, user, images, null),
                    options = new { temperature = 0, num_predict = 192, num_ctx = 4096 },
                }
                : new
                {
                    model, stream = true, keep_alive = "30m",
                    messages = BuildOllamaMessages(system, user, images, history),
                    options = new { temperature = 0, num_predict = 220, num_ctx = 4096 },
                };
            // Keep the partial buffer outside try so tokens already streamed are never discarded on a mid-stream error.
            var text = new StringBuilder(512);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, Base + "/api/chat")
                {
                    Content = JsonContent(JsonSerializer.SerializeToUtf8Bytes(body))
                };
                using var resp = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    // A model-specific 404/500 must not mark Ollama offline or abort the planner fallback candidate.
                    Program.Log($"model {model} HTTP {(int)resp.StatusCode}");
                    continue;
                }
                await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16_384, leaveOpen: false);
                long prefill = 0, decode = 0, thinkingChars = 0;
                long lastTimeoutReset = Environment.TickCount64;
                string doneReason = "";
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    // Reset the per-line idle timer at most once per second instead of allocating/rescheduling a timer per token.
                    if (Environment.TickCount64 - lastTimeoutReset >= 1000)
                    {
                        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                        lastTimeoutReset = Environment.TickCount64;
                    }
                    string line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (line == null) break;
                    if (line.Length == 0) continue;
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(line); }
                    catch (JsonException) { continue; }
                    using var docScope = doc;
                    var root = docScope.RootElement;
                    if (root.TryGetProperty("error", out _)) throw new InvalidDataException("Ollama could not process this input.");
                    if (root.TryGetProperty("message", out var msg))
                    {
                        if (msg.TryGetProperty("content", out var part))
                        {
                            ct.ThrowIfCancellationRequested();
                            string delta = part.ValueKind == JsonValueKind.String ? part.GetString() : null;
                            if (!string.IsNullOrEmpty(delta))
                            {
                                text.Append(delta);
                                anyDelta = true;
                                EmitDelta(onDelta, delta);
                            }
                        }
                        if (msg.TryGetProperty("thinking", out var think) && think.ValueKind == JsonValueKind.String)
                            thinkingChars += think.GetString()?.Length ?? 0;
                    }
                    if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
                    {
                        if (root.TryGetProperty("prompt_eval_count", out var p) && p.TryGetInt64(out long pv)) prefill = pv;
                        if (root.TryGetProperty("eval_count", out var d) && d.TryGetInt64(out long dv)) decode = dv;
                        if (root.TryGetProperty("done_reason", out var dr) && dr.ValueKind == JsonValueKind.String) doneReason = dr.GetString() ?? "";
                        totalPrefill += prefill;
                        totalDecode += decode;
                        string answer = text.ToString().Trim();
                        if (answer.Length > 0)
                            return (answer, totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
                        Program.Log($"model {model} returned empty content (done={doneReason}, eval={decode}, thinkingChars={thinkingChars})");
                        break;
                    }
                }
                // Stream ended without a done frame: keep any complete/partial text instead of discarding it.
                string partialAnswer = text.ToString().Trim();
                if (partialAnswer.Length > 0)
                {
                    Program.Log($"model {model} stream ended without done (chars={partialAnswer.Length})");
                    return (partialAnswer, totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                // Per-line idle timeout: keep tokens already streamed instead of failing the whole turn.
                string partial = text.ToString().Trim();
                if (partial.Length > 0)
                {
                    Program.Log($"model {model} stream timed out after {partial.Length} chars");
                    return (partial, totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
                }
                Program.Log($"model {model} timed out before any tokens");
                continue;
            }
            catch (HttpRequestException ex)
            {
                // A drop after tokens were streamed must not discard them or mark Ollama offline.
                string partial = text.ToString().Trim();
                if (partial.Length > 0)
                    return (partial, totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
                Program.Log($"model {model} connection failed: {ex.Message}");
                Online = false;
                return ("", totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
            }
            catch (IOException ex)
            {
                string partial = text.ToString().Trim();
                if (partial.Length > 0)
                    return (partial, totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
                Program.Log($"model {model} stream failed: {ex.Message}");
                Online = false;
                return ("", totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
            }
            catch (InvalidDataException ex)
            {
                Program.Log($"model {model} invalid response: {ex.Message}");
                string partial = text.ToString().Trim();
                if (partial.Length > 0)
                    return (partial, totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
                continue;
            }
            catch (Exception ex)
            {
                Program.Log($"model {model} stream parse error: {ex.Message}");
                string partial = text.ToString().Trim();
                if (partial.Length > 0)
                    return (partial, totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
                continue;
            }
            if (anyDelta) break;
        }
        return ("", totalPrefill, totalDecode, sw.Elapsed.TotalMilliseconds);
    }

    const string DefaultFireworksUrl = "https://api.fireworks.ai/inference/v1/chat/completions";
    const string DefaultFireworksModel = "accounts/fireworks/routers/deepseek-v4p1-flash-1214-ultrafast";
    static readonly object ExtResolveGate = new();
    static long extResolveTick;
    static string extResolveEnvSig = "";
    static (string url, string model, string key) extResolveCached;

    static (string url, string model, string key) ResolveExternalPlanner()
    {
        string envKey = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_KEY") ?? "").Trim();
        string fwKey = (Environment.GetEnvironmentVariable("FIREWORKS_API_KEY") ?? "").Trim();
        string orKey = (Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") ?? "").Trim();
        string cbKey = (Environment.GetEnvironmentVariable("CEREBRAS_API_KEY") ?? "").Trim();
        string nvKey = (Environment.GetEnvironmentVariable("NVIDIA_API_KEY") ?? "").Trim();
        string prefFwEnv = Environment.GetEnvironmentVariable("FEATHER_PREFER_FIREWORKS") ?? "";
        string prefOrEnv = Environment.GetEnvironmentVariable("FEATHER_PREFER_OPENROUTER") ?? "";
        string envUrl = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_URL") ?? "").Trim();
        string envModel = (Environment.GetEnvironmentVariable("FEATHER_PLANNER_API_MODEL") ?? "").Trim();
        string sig = string.Concat(envKey, "\0", fwKey, "\0", orKey, "\0", cbKey, "\0", nvKey, "\0", prefFwEnv, "\0", prefOrEnv, "\0", envUrl, "\0", envModel);
        long now = Environment.TickCount64;
        lock (ExtResolveGate)
        {
            if (extResolveEnvSig == sig && now - extResolveTick < 5_000)
                return extResolveCached;
        }
        bool preferFw = prefFwEnv == "1" && fwKey.Length > 0;
        bool preferOr = !preferFw && prefOrEnv == "1" && orKey.Length > 0;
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
        (string url, string model, string key) resolved;
        if (key.Length == 0) resolved = ("", "", "");
        else
        {
            if (key.StartsWith("csk-", StringComparison.OrdinalIgnoreCase)) fromCerebras = true;
            string url = envUrl;
            if (url.Length == 0)
                url = fromFireworks ? DefaultFireworksUrl
                    : fromOpenRouter ? "https://openrouter.ai/api/v1/chat/completions"
                    : fromCerebras ? "https://api.cerebras.ai/v1/chat/completions" : DefaultNvidiaUrl;
            string model = envModel;
            if (model.Length == 0)
            {
                if (url.Contains("fireworks.ai", StringComparison.OrdinalIgnoreCase)) model = DefaultFireworksModel;
                else if (url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase)) model = "anthropic/claude-haiku-5.5";
                else if (url.Contains("cerebras.ai", StringComparison.OrdinalIgnoreCase)) model = "qwen-3.8-27b";
                else if (url.Contains("nvidia.com", StringComparison.OrdinalIgnoreCase)) model = DefaultNvidiaModel;
            }
            resolved = model.Length > 0 ? (url, model, key) : ("", "", "");
        }
        lock (ExtResolveGate)
        {
            extResolveEnvSig = sig;
            extResolveTick = now;
            extResolveCached = resolved;
        }
        return resolved;
    }

    internal static Dictionary<string, object> BuildExternalPayload(
        string url, string model, string system, string user, byte[] jpeg, bool jsonFormat,
        IReadOnlyList<ChatTurn> history = null, bool stream = false, bool highDetail = false, string reasoningOverride = null,
        byte[] secondaryJpeg = null, bool alreadySanitized = false, string secondaryDetail = "high")
    {
        system ??= "";
        if (!alreadySanitized) user = SanitizePromptUntrustedBlocks(user ?? "");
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
            // Prefix-stable history window: keep up to 24 turns, then trim 8 oldest turns at a time.
            // A per-turn sliding window would change the message prefix on every turn past 16 and
            // invalidate the provider KV cache for the entire history.
            int start = history.Count <= 24 ? 0 : ((history.Count - 25) / 8 + 1) * 8;
            for (int i = start; i < history.Count; i++)
            {
                var turn = history[i];
                if (string.IsNullOrWhiteSpace(turn.User) || string.IsNullOrWhiteSpace(turn.Assistant)) continue;
                var (histUser, histAssistant) = SanitizeHistoryTurn(turn);
                if (histUser.Length == 0 || histAssistant.Length == 0) continue;
                bool isLastHistory = i == history.Count - 1;
                messages.Add(new { role = "user", content = histUser });
                // Mark the final prior assistant turn ephemeral so Anthropic caches the whole multi-turn prefix!
                if (isOpenRouter && isAnthropic && isLastHistory)
                {
                    messages.Add(new
                    {
                        role = "assistant",
                        content = new object[]
                        {
                            new { type = "text", text = histAssistant, cache_control = new { type = "ephemeral" } },
                        },
                    });
                }
                else
                {
                    messages.Add(new { role = "assistant", content = histAssistant });
                }
            }
        }

        string imgDetail = highDetail ? "high" : "auto";
        // Anthropic via OpenRouter: cache the current user turn too so the next request reads the whole prior prefix.
        bool cacheUserTurn = isOpenRouter && isAnthropic;
        object userTextPart = cacheUserTurn
            ? new { type = "text", text = user, cache_control = new { type = "ephemeral" } }
            : new { type = "text", text = user };
        object userContent;
        bool hasPrimaryImage = jpeg != null && jpeg.Length > 0;
        bool hasSecondaryImage = secondaryJpeg != null && secondaryJpeg.Length > 0;
        if (!hasPrimaryImage || noImg)
            userContent = cacheUserTurn ? new object[] { userTextPart } : user;
        else
        {
            // Image first, volatile text last: the system prompt is byte-identical across turns and a
            // static screen reuses the exact same JPEG bytes, so provider prefix caches (Fireworks/OpenAI/
            // Anthropic) hit on system + history + image tokens instead of stopping at the volatile text.
            var parts = new List<object>(hasSecondaryImage ? 3 : 2);
            parts.Add(new { type = "image_url", image_url = new { url = ImageDataUrl(jpeg), detail = imgDetail } });
            if (hasSecondaryImage)
                parts.Add(new { type = "image_url", image_url = new { url = ImageDataUrl(secondaryJpeg), detail = string.IsNullOrWhiteSpace(secondaryDetail) ? "high" : secondaryDetail } });
            parts.Add(userTextPart);
            userContent = parts.ToArray();
        }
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
            ["max_tokens"] = isFireworks ? (fwNoThink ? 512 : (reasoningEffort == "medium" ? 6144 : 4096)) : (jsonFormat ? 320 : 260),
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

    const string ReasoningBreakerReminder = "Decide concisely now and output JSON immediately.";

    // Desktop planner JSON turns only: cap hidden reasoning before it burns the full max_tokens
    // budget (finish=length with empty content). Non-JSON answers and high/max deep-analysis turns
    // keep their unbounded budget.
    static int RunawayReasoningCeiling(string effort) => effort switch
    {
        "low" => 3600,
        "medium" => 5500,
        _ => 0,
    };

    // Appends the retry reminder to the trailing user message text so the cached prefix
    // (system + history + screenshot) stays byte-identical and the provider cache still hits on retry.
    static void AppendRetryReminder(Dictionary<string, object> body, string reminder)
    {
        if (body == null || !body.TryGetValue("messages", out var mObj) || mObj is not object[] msgs || msgs.Length == 0) return;
        object last = msgs[^1];
        string role;
        object content;
        if (last is IDictionary<string, object> dict)
        {
            dict.TryGetValue("role", out var r);
            dict.TryGetValue("content", out var c);
            role = r as string;
            content = c;
        }
        else
        {
            var lt = last.GetType();
            role = lt.GetProperty("role")?.GetValue(last) as string;
            content = lt.GetProperty("content")?.GetValue(last);
        }
        if (!string.Equals(role, "user", StringComparison.Ordinal)) return;
        object newContent;
        if (content is string s)
        {
            if (s.Contains(reminder, StringComparison.Ordinal)) return;
            newContent = s + "\n" + reminder;
        }
        else if (content is object[] parts && parts.Length > 0)
        {
            var copy = (object[])parts.Clone();
            bool replaced = false;
            for (int i = copy.Length - 1; i >= 0; i--)
            {
                object part = copy[i];
                var pt = part.GetType();
                if (!string.Equals(pt.GetProperty("type")?.GetValue(part) as string, "text", StringComparison.Ordinal)) continue;
                string text = pt.GetProperty("text")?.GetValue(part) as string ?? "";
                if (text.Contains(reminder, StringComparison.Ordinal)) return;
                copy[i] = new { type = "text", text = text + "\n" + reminder };
                replaced = true;
                break;
            }
            if (!replaced) return;
            newContent = copy;
        }
        else return;
        var updated = (object[])msgs.Clone();
        updated[^1] = new Dictionary<string, object> { ["role"] = "user", ["content"] = newContent };
        body["messages"] = updated;
    }

    static long lastPrewarmPingTick;
    static int prewarmConnInflight;

    /// <summary>Opens/keeps the planner HTTP/2 TLS connection and streaming route warm during speech onset or typed submit.</summary>
    internal static void PrewarmConnectionAsync()
    {
        if (ExternalBackendOrder().Length == 0) return;
        if (string.Equals(Environment.GetEnvironmentVariable("FEATHER_BACKEND"), "ollama", StringComparison.OrdinalIgnoreCase)) return;
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref lastPrewarmPingTick);
        if (prev > 0 && now - prev < 12_000) return;
        if (Interlocked.CompareExchange(ref prewarmConnInflight, 1, 0) != 0) return;
        if (Interlocked.CompareExchange(ref lastPrewarmPingTick, now, prev) != prev)
        {
            Interlocked.Exchange(ref prewarmConnInflight, 0);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                // Resolve keys/URLs inside the worker so callers on the UI or audio thread never touch disk.
                var (url, model, key) = ResolveExternalPlanner();
                if (url.Length == 0 || model.Length == 0 || key.Length == 0) return;
                // Warm the exact streaming route directly: this single probe opens the TLS/HTTP2
                // connection and exercises SSE headers, with no extra HEAD round trip before it.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                // Warm the exact streaming route (TLS/HTTP2 + SSE headers) with a 1-token streamed probe.
                // Guarded by the external planner configuration; FEATHER_BACKEND=ollama returns above.
                bool isFireworks = url.Contains("fireworks.ai", StringComparison.OrdinalIgnoreCase);
                var body = new Dictionary<string, object>
                {
                    ["model"] = model,
                    ["stream"] = true,
                    ["max_tokens"] = 1,
                    ["temperature"] = 0,
                    ["messages"] = new object[] { new { role = "user", content = "OK" } },
                };
                if (isFireworks)
                {
                    body["reasoning_effort"] = "none";
                    if (Environment.GetEnvironmentVariable("FEATHER_FW_AFFINITY") != "0")
                    {
                        body["user"] = FireworksSessionId;
                        body["prompt_cache_key"] = FireworksSessionId;
                    }
                }
                using var streamReq = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = JsonContent(JsonSerializer.SerializeToUtf8Bytes(body)),
                };
                streamReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
                streamReq.Headers.Accept.ParseAdd("text/event-stream");
                if (isFireworks && Environment.GetEnvironmentVariable("FEATHER_FW_AFFINITY") != "0")
                    streamReq.Headers.TryAddWithoutValidation("x-session-affinity", FireworksSessionId);
                if (url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
                {
                    streamReq.Headers.TryAddWithoutValidation("HTTP-Referer", "https://feather.local");
                    streamReq.Headers.TryAddWithoutValidation("X-Title", "Feather");
                }
                using var streamResp = await ExtHttp.SendAsync(streamReq, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (streamResp.IsSuccessStatusCode)
                {
                    await using var stream = await streamResp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                    var buf = new byte[1024];
                    // Drain the tiny 1-token SSE response to completion so the HTTP/2 connection returns to the pool cleanly.
                    while (await stream.ReadAsync(buf.AsMemory(0, buf.Length), cts.Token).ConfigureAwait(false) > 0) { }
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref prewarmConnInflight, 0); }
        });
    }

    static async Task<(string text, double ms)> TryExternalChatAsync(
        string system, string user, byte[] jpeg, bool jsonFormat, Action<string> onDelta, CancellationToken ct,
        IReadOnlyList<ChatTurn> history = null, bool highDetail = false, string reasoningOverride = null,
        byte[] secondaryJpeg = null, string secondaryDetail = "high")
    {
        if (ExternalBackendOrder().Length == 0 || Environment.TickCount64 < Interlocked.Read(ref externalCooldownUntil))
            return ("", 0);
        var (url, model, key) = ResolveExternalPlanner();
        if (url.Length == 0) return ("", 0);

        bool useStream = onDelta != null && Environment.GetEnvironmentVariable("FEATHER_PLANNER_NO_STREAM") != "1";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // Live voice answers use a shorter idle window than planner JSON calls: a stalled primary should
        // fall back to Swooplet/Ollama quickly instead of holding the user for 18 s.
        TimeSpan idleTimeout = jsonFormat ? TimeSpan.FromSeconds(18) : TimeSpan.FromSeconds(9);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(idleTimeout);
        try
        {
            var body = BuildExternalPayload(url, model, system, user, jpeg, jsonFormat, history, stream: useStream, highDetail: highDetail, reasoningOverride: reasoningOverride, secondaryJpeg: secondaryJpeg, alreadySanitized: true, secondaryDetail: secondaryDetail);
            byte[] serializedBody = JsonSerializer.SerializeToUtf8Bytes(body);
            string effLog = body.TryGetValue("reasoning_effort", out var reObj) ? reObj?.ToString() ?? "" : "";
            HttpResponseMessage resp = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = JsonContent(serializedBody),
                };
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
                if (useStream) req.Headers.Accept.ParseAdd("text/event-stream");
                if (url.Contains("fireworks.ai", StringComparison.OrdinalIgnoreCase) && Environment.GetEnvironmentVariable("FEATHER_FW_AFFINITY") != "0")
                    req.Headers.TryAddWithoutValidation("x-session-affinity", FireworksSessionId);
                if (url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
                {
                    req.Headers.TryAddWithoutValidation("HTTP-Referer", "https://feather.local");
                    req.Headers.TryAddWithoutValidation("X-Title", "Feather");
                }
                try
                {
                    resp = await ExtHttp.SendAsync(req, useStream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException) when (attempt == 0 && !timeoutCts.IsCancellationRequested)
                {
                    await Task.Delay(180, timeoutCts.Token).ConfigureAwait(false);
                    continue;
                }
                int status = (int)resp.StatusCode;
                if (attempt == 0 && status is 502 or 503 or 504)
                {
                    resp.Dispose();
                    await Task.Delay(260, timeoutCts.Token).ConfigureAwait(false);
                    continue;
                }
                if (attempt == 0 && status == 429 && GetRetryAfterMs(resp) is > 0 and <= 1200)
                {
                    long waitMs = Math.Max(200, GetRetryAfterMs(resp));
                    resp.Dispose();
                    await Task.Delay((int)waitMs, timeoutCts.Token).ConfigureAwait(false);
                    continue;
                }
                break;
            }
            using var finalResp = resp;
            if (!finalResp.IsSuccessStatusCode)
            {
                int code = (int)finalResp.StatusCode;
                if (code is 401 or 403 or 402 or 429 || code >= 500)
                {
                    long cooldownMs = code is 401 or 403 ? 60_000 : (code == 402 ? 15_000 : 8_000);
                    if (code == 429)
                    {
                        long raMs = GetRetryAfterMs(finalResp);
                        if (raMs > 0) cooldownMs = Math.Clamp(raMs, 2_000, 20_000);
                    }
                    Interlocked.Exchange(ref externalCooldownUntil, Environment.TickCount64 + cooldownMs);
                }
                Program.Log($"external planner HTTP {code} ({model}) — falling back");
                return ("", sw.Elapsed.TotalMilliseconds);
            }
            if (useStream)
            {
                bool isFw = url.Contains("fireworks.ai", StringComparison.OrdinalIgnoreCase);
                HttpResponseMessage curResp = finalResp;
                bool bodyMutated = false;
                bool emittedAnyDelta = false;
                string partialFallback = "";
                double attemptStartMs = 0;
                for (int streamTry = 0; streamTry < (isFw ? 2 : 1); streamTry++)
                {
                    bool allowStreamDelta = !emittedAnyDelta;
                    // Per-attempt idle timer: a stalled attempt must not poison the retry's token.
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(idleTimeout);
                    if (streamTry == 1)
                    {
                        curResp = null;
                        byte[] retryJson = bodyMutated ? JsonSerializer.SerializeToUtf8Bytes(body) : serializedBody;
                        using var retryReq = new HttpRequestMessage(HttpMethod.Post, url)
                        {
                            Content = JsonContent(retryJson),
                        };
                        retryReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
                        retryReq.Headers.Accept.ParseAdd("text/event-stream");
                        if (Environment.GetEnvironmentVariable("FEATHER_FW_AFFINITY") != "0")
                            retryReq.Headers.TryAddWithoutValidation("x-session-affinity", FireworksSessionId);
                        if (url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
                        {
                            retryReq.Headers.TryAddWithoutValidation("HTTP-Referer", "https://feather.local");
                            retryReq.Headers.TryAddWithoutValidation("X-Title", "Feather");
                        }
                        attemptStartMs = sw.Elapsed.TotalMilliseconds;
                        try
                        {
                            curResp = await ExtHttp.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            Program.Log($"external planner stream retry error ({model}): {ex.Message}");
                            if (partialFallback.Length > 0) return (partialFallback, sw.Elapsed.TotalMilliseconds);
                            break;
                        }
                        if (!curResp.IsSuccessStatusCode)
                        {
                            Program.Log($"external planner stream retry HTTP {(int)curResp.StatusCode} ({model})");
                            curResp.Dispose();
                            curResp = null;
                            break;
                        }
                    }
                    var sb = new StringBuilder(1024);
                    var reasonSb = new StringBuilder(256);
                    int inTok = 0, cachedTok = 0, outTok = 0, reasonChars = 0;
                    string finishReason = "";
                    string sseError = "";
                    bool sawDone = false;
                    bool runawayAborted = false;
                    double firstTokMs = 0;
                    // Desktop planner JSON turns only: abort runaway hidden reasoning early instead of
                    // waiting for finish=length with empty content. Non-JSON answers and high/max
                    // deep-analysis turns are never truncated.
                    int reasoningCeiling = isFw && jsonFormat ? RunawayReasoningCeiling(effLog) : 0;
                    try
                    {
                        string fwReqId = isFw ? ExtractRequestId(curResp) : "";
                        await using var stream = await curResp.Content.ReadAsStreamAsync(attemptCts.Token).ConfigureAwait(false);
                        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16_384, leaveOpen: false);
                        long lastTimeoutReset = Environment.TickCount64;
                        while (true)
                        {
                            attemptCts.Token.ThrowIfCancellationRequested();
                            // Reset the idle timer at most once per second instead of every SSE line.
                            if (Environment.TickCount64 - lastTimeoutReset >= 1000)
                            {
                                attemptCts.CancelAfter(idleTimeout);
                                lastTimeoutReset = Environment.TickCount64;
                            }
                            string line = await reader.ReadLineAsync(attemptCts.Token).ConfigureAwait(false);
                            if (line == null) break;
                            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                            int pStart = 5, pEnd = line.Length;
                            while (pStart < pEnd && char.IsWhiteSpace(line[pStart])) pStart++;
                            while (pEnd > pStart && char.IsWhiteSpace(line[pEnd - 1])) pEnd--;
                            if (pStart >= pEnd) continue;
                            if (line.AsSpan(pStart, pEnd - pStart).SequenceEqual("[DONE]")) { sawDone = true; break; }
                            try
                            {
                                using var doc = JsonDocument.Parse(line.AsMemory(pStart, pEnd - pStart));
                                var root = doc.RootElement;
                                if (root.TryGetProperty("error", out var errEl) &&
                                    errEl.ValueKind != JsonValueKind.Null && errEl.ValueKind != JsonValueKind.Undefined)
                                {
                                    sseError = errEl.GetRawText();
                                    if (sseError.Length > 200) sseError = sseError[..200];
                                    break;
                                }
                                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                                {
                                    var (uPrompt, uCached, uOut) = ExtractUsageObject(u);
                                    if (uPrompt > 0) inTok = uPrompt;
                                    if (uCached > 0) cachedTok = uCached;
                                    if (uOut > 0) outTok = uOut;
                                }
                                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                                {
                                    var ch = choices[0];
                                    if (ch.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
                                        finishReason = frEl.GetString() ?? "";
                                    if (ch.TryGetProperty("delta", out var dObj) && dObj.ValueKind == JsonValueKind.Object)
                                    {
                                        string rChunk = "";
                                        if (dObj.TryGetProperty("reasoning_content", out var rcEl) && rcEl.ValueKind == JsonValueKind.String)
                                            rChunk = rcEl.GetString() ?? "";
                                        else if (dObj.TryGetProperty("reasoning", out var rEl) && rEl.ValueKind == JsonValueKind.String)
                                            rChunk = rEl.GetString() ?? "";
                                        if (rChunk.Length > 0)
                                        {
                                            reasonChars += rChunk.Length;
                                            reasonSb.Append(rChunk);
                                            if (reasonSb.Length > 16384)
                                                reasonSb.Remove(0, reasonSb.Length - 12288);
                                        }
                                        if (dObj.TryGetProperty("content", out var cEl))
                                        {
                                            string chunk = "";
                                            if (cEl.ValueKind == JsonValueKind.String)
                                                chunk = cEl.GetString() ?? "";
                                            else if (cEl.ValueKind == JsonValueKind.Array)
                                            {
                                                foreach (var part in cEl.EnumerateArray())
                                                    if (part.TryGetProperty("text", out var pt) && pt.ValueKind == JsonValueKind.String)
                                                        chunk += pt.GetString();
                                            }
                                            if (chunk.Length > 0)
                                            {
                                                if (firstTokMs == 0) firstTokMs = sw.Elapsed.TotalMilliseconds - attemptStartMs;
                                                sb.Append(chunk);
                                                if (allowStreamDelta && onDelta != null)
                                                {
                                                    emittedAnyDelta = true;
                                                    EmitDelta(onDelta, chunk);
                                                }
                                            }
                                        }
                                        if (reasoningCeiling > 0 && sb.Length == 0 && reasonChars > reasoningCeiling)
                                        {
                                            runawayAborted = true;
                                            break;
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                        if (runawayAborted)
                        {
                            Program.Log($"external planner stream reasoning-abort ({model}, effort={effLog}, rchars={reasonChars}, total={sw.Elapsed.TotalMilliseconds:0}ms, in={inTok}, cached={cachedTok}, out={outTok}, try={streamTry + 1})");
                            if (streamTry == 0 && isFw)
                            {
                                body["reasoning_effort"] = "none";
                                body["max_tokens"] = 1024;
                                effLog = "none";
                                AppendRetryReminder(body, ReasoningBreakerReminder);
                                bodyMutated = true;
                                Program.Log($"external planner stream retry after reasoning-abort ({model})");
                                continue;
                            }
                        }
                        if (sseError.Length > 0)
                        {
                            Program.Log($"external planner SSE error ({model}): {sseError}");
                            string partialErr = sb.ToString().Trim();
                            if (partialErr.Length > 0) partialFallback = partialErr;
                            if (jsonFormat && sb.Length == 0 && reasonSb.Length > 0)
                            {
                                string salvagedErr = TryExtractJsonFromReasoning(reasonSb.ToString());
                                if (salvagedErr.Length > 0)
                                {
                                    Program.Log($"external planner stream salvage-on-error ({model}, rchars={reasonChars}, total={sw.Elapsed.TotalMilliseconds:0}ms)");
                                    return (salvagedErr, sw.Elapsed.TotalMilliseconds);
                                }
                            }
                            if (streamTry == 0 && isFw)
                            {
                                body["reasoning_effort"] = "none";
                                body["max_tokens"] = 1024;
                                effLog = "none";
                                AppendRetryReminder(body, ReasoningBreakerReminder);
                                bodyMutated = true;
                                Program.Log($"external planner stream retry after SSE error ({model})");
                                continue;
                            }
                            break;
                        }
                        string streamed = sb.ToString().Trim();
                        if (streamed.Length == 0 && jsonFormat && reasonSb.Length > 0)
                        {
                            string salvaged = TryExtractJsonFromReasoning(reasonSb.ToString());
                            if (salvaged.Length > 0)
                            {
                                Program.Log($"external planner stream ({model}, effort={effLog}, rchars={reasonChars}, salvaged=1, ttft={sw.Elapsed.TotalMilliseconds - attemptStartMs:0}ms, total={sw.Elapsed.TotalMilliseconds:0}ms, in={inTok}, cached={cachedTok}, out={outTok}, turns={history?.Count ?? 0})");
                                return (salvaged, sw.Elapsed.TotalMilliseconds);
                            }
                        }
                        // Stream ended cleanly right after a closing brace (possibly with prose around it):
                        // salvage the complete planner object instead of paying for a full retry.
                        if (jsonFormat && streamed.Length > 0 && !IsValidJsonObject(streamed))
                        {
                            string salvagedInline = TryExtractJsonFromReasoning(streamed);
                            if (salvagedInline.Length > 0)
                            {
                                Program.Log($"external planner stream ({model}, effort={effLog}, rchars={reasonChars}, salvaged=1, ttft={firstTokMs:0}ms, total={sw.Elapsed.TotalMilliseconds:0}ms, in={inTok}, cached={cachedTok}, out={outTok}, turns={history?.Count ?? 0})");
                                return (salvagedInline, sw.Elapsed.TotalMilliseconds);
                            }
                        }
                        if (streamed.Length > 0)
                        {
                            bool trunc = !sawDone && finishReason.Length == 0;
                            bool incompleteJson = jsonFormat && !IsValidJsonObject(streamed);
                            partialFallback = streamed;
                            Program.Log($"external planner stream ({model}, effort={effLog}, rchars={reasonChars}, ttft={firstTokMs:0}ms, total={sw.Elapsed.TotalMilliseconds:0}ms, in={inTok}, cached={cachedTok}, out={outTok}, turns={history?.Count ?? 0}{(trunc ? ", trunc=1" : "")}{(incompleteJson ? ", badjson=1" : "")}{(fwReqId.Length > 0 ? ", req=" + fwReqId : "")}{(streamTry > 0 ? ", retry=1" : "")})");
                            // Only retry when the JSON is actually unusable or the provider hit the token limit;
                            // a complete valid object with verbose reasoning must not be paid for twice.
                            if (jsonFormat && isFw && streamTry == 0 && (incompleteJson || finishReason == "length"))
                            {
                                if (effLog is "medium" or "high" or "xhigh" or "max")
                                {
                                    body["reasoning_effort"] = "low";
                                    body["max_tokens"] = 4096;
                                    effLog = "low";
                                }
                                else
                                {
                                    body["reasoning_effort"] = "none";
                                    body["max_tokens"] = 1024;
                                    effLog = "none";
                                    AppendRetryReminder(body, ReasoningBreakerReminder);
                                }
                                bodyMutated = true;
                                Program.Log($"external planner stream retry after {(incompleteJson ? "invalid JSON" : "truncation")} ({model})");
                                continue;
                            }
                            return (streamed, sw.Elapsed.TotalMilliseconds);
                        }
                        Program.Log($"external planner stream empty ({model}, effort={effLog}, finish={finishReason}, rchars={reasonChars}, in={inTok}, cached={cachedTok}, out={outTok}, try={streamTry + 1})");
                        if (streamTry == 0 && isFw)
                        {
                            if (finishReason == "tool_calls" && body.TryGetValue("messages", out var msgObj) && msgObj is object[] origMsgs)
                            {
                                var nudged = new List<object>(origMsgs)
                                {
                                    new Dictionary<string, object>
                                    {
                                        ["role"] = "user",
                                        ["content"] = "No tool calls are enabled. Output ONLY one raw JSON object matching the Schema."
                                    }
                                };
                                body["messages"] = nudged.ToArray();
                            }
                            // Empty content means the reasoning budget was spent without an answer: retry once
                            // fast at effort=none with a concise reminder instead of paying a slow fallback.
                            body["reasoning_effort"] = "none";
                            body["max_tokens"] = 1024;
                            effLog = "none";
                            AppendRetryReminder(body, ReasoningBreakerReminder);
                            bodyMutated = true;
                            Program.Log($"external planner stream retry after empty content ({model})");
                            continue;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (OperationCanceledException) when (attemptCts.IsCancellationRequested)
                    {
                        // Idle timeout inside this stream attempt (stalled chunk or no first token).
                        string partialTimeout = sb.ToString().Trim();
                        if (partialTimeout.Length > 0) partialFallback = partialTimeout;
                        Program.Log($"external planner stream idle timeout ({model}, effort={effLog}, rchars={reasonChars}, chars={partialTimeout.Length}, try={streamTry + 1}, total={sw.Elapsed.TotalMilliseconds:0}ms)");
                        if (partialTimeout.Length > 0) return (partialTimeout, sw.Elapsed.TotalMilliseconds);
                        if (streamTry == 0 && isFw)
                        {
                            body["reasoning_effort"] = "none";
                            body["max_tokens"] = 1024;
                            effLog = "none";
                            AppendRetryReminder(body, ReasoningBreakerReminder);
                            bodyMutated = true;
                            Program.Log($"external planner stream retry after idle timeout ({model})");
                            continue;
                        }
                        break;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        string partialNow = sb.ToString().Trim();
                        if (partialNow.Length > 0) partialFallback = partialNow;
                        Program.Log($"external planner stream error ({model}): {ex.Message}");
                        if (partialFallback.Length > 0)
                        {
                            Program.Log($"external planner stream partial after error ({model}, chars={partialFallback.Length}, total={sw.Elapsed.TotalMilliseconds:0}ms)");
                            return (partialFallback, sw.Elapsed.TotalMilliseconds);
                        }
                        break;
                    }
                    finally
                    {
                        if (streamTry > 0) curResp?.Dispose();
                    }
                }
                if (partialFallback.Length > 0)
                    return (partialFallback, sw.Elapsed.TotalMilliseconds);
                return ("", sw.Elapsed.TotalMilliseconds);
            }
            string raw;
            using (var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                bodyCts.CancelAfter(idleTimeout);
                raw = await finalResp.Content.ReadAsStringAsync(bodyCts.Token).ConfigureAwait(false);
            }
            string text = ParseOpenAiContent(raw);
            if (jsonFormat && (text.Length == 0 || !IsValidJsonObject(text)))
            {
                string reasoning = ParseOpenAiReasoningContent(raw);
                if (reasoning.Length > 0)
                {
                    string salvaged = TryExtractJsonFromReasoning(reasoning);
                    if (salvaged.Length > 0)
                    {
                        Program.Log($"external planner non-stream salvage ({model}, rchars={reasoning.Length}, total={sw.Elapsed.TotalMilliseconds:0}ms)");
                        text = salvaged;
                    }
                }
            }
            if (text.Length == 0)
            {
                Program.Log($"external planner empty ({model}) — falling back to local");
                return ("", sw.Elapsed.TotalMilliseconds);
            }
            EmitDelta(onDelta, text);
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

    static long GetRetryAfterMs(HttpResponseMessage resp)
    {
        var ra = resp?.Headers?.RetryAfter;
        if (ra == null) return 0;
        if (ra.Delta is TimeSpan d) return (long)d.TotalMilliseconds;
        if (ra.Date is DateTimeOffset dt) return (long)(dt - DateTimeOffset.UtcNow).TotalMilliseconds;
        return 0;
    }

    static bool IsValidJsonObject(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch { return false; }
    }

    internal static string TryExtractJsonFromReasoning(string reasoning)
    {
        if (string.IsNullOrWhiteSpace(reasoning)) return "";
        int bestStepsStart = -1, bestStepsLen = 0;
        int bestActionStart = -1, bestActionLen = 0;
        var starts = new Stack<int>();
        bool inStr = false, esc = false;
        int n = reasoning.Length;
        for (int i = 0; i < n; i++)
        {
            char c = reasoning[i];
            if (starts.Count == 0)
            {
                // Prose quotes/braces outside an object must not derail later real JSON candidates.
                if (c == '{') starts.Push(i);
                continue;
            }
            if (inStr)
            {
                if (esc) esc = false;
                else if (c == '\\') esc = true;
                else if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') { inStr = true; continue; }
            if (c == '{') { starts.Push(i); continue; }
            if (c != '}') continue;
            int start = starts.Pop();
            if (starts.Count == 0) { inStr = false; esc = false; }
            int len = i - start + 1;
            if (len < 8 || len > 200_000) continue;
            bool maybeSteps = reasoning.IndexOf("\"steps\"", start, len, StringComparison.Ordinal) >= 0;
            bool maybeAction = !maybeSteps && reasoning.IndexOf("\"action\"", start, len, StringComparison.Ordinal) >= 0;
            if (!maybeSteps && !maybeAction) continue;
            bool hasSteps = false, hasAction = false;
            try
            {
                using var doc = JsonDocument.Parse(reasoning.AsMemory(start, len));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                hasSteps = doc.RootElement.TryGetProperty("steps", out _);
                hasAction = doc.RootElement.TryGetProperty("action", out _);
            }
            catch { continue; }
            if (hasSteps) { bestStepsStart = start; bestStepsLen = len; }
            else if (hasAction) { bestActionStart = start; bestActionLen = len; }
        }
        if (bestStepsLen > 0) return reasoning.Substring(bestStepsStart, bestStepsLen).Trim();
        if (bestActionLen > 0) return reasoning.Substring(bestActionStart, bestActionLen).Trim();
        return "";
    }

    static void EmitDelta(Action<string> onDelta, string delta)
    {
        if (onDelta == null || string.IsNullOrEmpty(delta)) return;
        try { onDelta(delta); } catch { }
    }

    static (int prompt, int cached, int completion) ExtractUsageObject(JsonElement u)
    {
        int p = u.TryGetProperty("prompt_tokens", out var pv) && pv.TryGetInt32(out int pi) ? pi : 0;
        int c = u.TryGetProperty("completion_tokens", out var cv) && cv.TryGetInt32(out int ci) ? ci : 0;
        int ch = 0;
        if (u.TryGetProperty("prompt_tokens_details", out var pd) && pd.ValueKind == JsonValueKind.Object &&
            pd.TryGetProperty("cached_tokens", out var chv) && chv.TryGetInt32(out int chi))
            ch = chi;
        if (ch == 0 && u.TryGetProperty("cache_read_input_tokens", out var cr) && cr.TryGetInt32(out int cri))
            ch = cri;
        if (ch == 0 && u.TryGetProperty("prompt_cache_hit_tokens", out var ph) && ph.TryGetInt32(out int phi))
            ch = phi;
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

    static string ParseOpenAiReasoningContent(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return "";
            if (!choices[0].TryGetProperty("message", out var msg)) return "";
            if (msg.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
                return rc.GetString() ?? "";
            if (msg.TryGetProperty("reasoning", out var r2) && r2.ValueKind == JsonValueKind.String)
                return r2.GetString() ?? "";
            return "";
        }
        catch { return ""; }
    }

    internal static string ParseOpenAiContent(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return "";
            if (!choices[0].TryGetProperty("message", out var msg)) return "";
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
        user = SanitizePromptUntrustedBlocks(user ?? "");
        system ??= "";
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
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
            using var content = JsonContent(JsonSerializer.SerializeToUtf8Bytes(body));
            using var resp = await Http.PostAsync(Base + "/api/chat", content, timeoutCts.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!resp.IsSuccessStatusCode) return null;
            string txt = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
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
