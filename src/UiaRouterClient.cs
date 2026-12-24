using System.Buffers;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Optional local CUDA 1-token UIA OS router client modeled on PycKamil/skyfall.
/// Runs Qwen3-1.7B-Q4_K_M (+ optional LoRA) via llama-server.exe on 127.0.0.1:8092.
/// Strictly opt-in (FEATHER_UIA_ROUTER=1).
/// </summary>
internal static class UiaRouterClient
{
    internal sealed record RouterResult(
        string Route,
        int ElementIndex,
        double RouteP,
        double DecideP,
        double VerifyPYes,
        double TotalMs);

    const string QwenAssistantPrefix = "<|im_start|>assistant\n<think>\n\n</think>\n\n";
    const string DecideSystemHeader =
        "<|im_start|>system\n" +
        "You pick the UI element for the next step of a task. " +
        "Elements of the frontmost screen, one per line as id role \"label\":\n";
    const string DecideSystemFooter =
        "\nIf no listed element fits the task, answer none.\n" +
        "Reply with only the element id (a single letter), or none.<|im_end|>\n";

    const int RouterMaxItems = 48;
    const int RouterMaxChars = 1400;
    const int RouterLabelMax = 60;
    const int DecideLabelMax = 80;
    const int RequestTimeoutMs = 10_000;
    const int HealthTimeoutMs = 20_000;
    const int MaxResponseBytes = 512 * 1024;
    const int MaxStderrTail = 40;

    internal static readonly string[] ElementIds = BuildElementIds();
    internal static readonly string[] RouteCandidates = { "c", "p", "y", "s", "o", "a", "d", "k" };
    static readonly string[] VerifyCandidates = { "yes", "no" };

    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(30),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromMilliseconds(500),
        MaxConnectionsPerServer = 4,
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    static readonly object ProcGate = new();
    static readonly SemaphoreSlim SlotGate = new(1, 1);
    static readonly Queue<string> StderrTail = new();
    static Process serverProc;

    static string RootDir => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));

    static string ServerPath => FirstExisting(
        Environment.GetEnvironmentVariable("FEATHER_LLAMA_SERVER"),
        Path.Combine(RootDir, "models", "llama-cpp", "llama-server.exe"),
        Path.Combine(AppContext.BaseDirectory, "models", "llama-cpp", "llama-server.exe"));

    static string ModelPath => FirstExisting(
        Path.Combine(RootDir, "models", "uia-router", "Qwen3-1.7B-Q4_K_M.gguf"),
        Path.Combine(AppContext.BaseDirectory, "models", "uia-router", "Qwen3-1.7B-Q4_K_M.gguf"));

    static string LoraPath => FirstExisting(
        Path.Combine(RootDir, "models", "uia-router", "uia-router-lora.gguf"),
        Path.Combine(AppContext.BaseDirectory, "models", "uia-router", "uia-router-lora.gguf"));

    static int Port =>
        int.TryParse(Environment.GetEnvironmentVariable("FEATHER_UIA_ROUTER_PORT"), out int p) && p > 1024 && p <= 65535
            ? p : 8092;

    static string BaseUrl => $"http://127.0.0.1:{Port}";

    internal static bool Enabled => Environment.GetEnvironmentVariable("FEATHER_UIA_ROUTER") == "1";

    internal static bool IsAvailable => Enabled && File.Exists(ServerPath) && File.Exists(ModelPath);

    internal static bool IsRunning
    {
        get
        {
            lock (ProcGate)
            {
                if (serverProc == null) return false;
                try { return !serverProc.HasExited; }
                catch { return false; }
            }
        }
    }

    static string[] BuildElementIds()
    {
        var ids = new List<string>(51);
        for (char c = 'A'; c <= 'Z'; c++) ids.Add(c.ToString());
        for (char c = 'a'; c <= 'z'; c++)
            if (c != 'n') ids.Add(c.ToString());
        return ids.ToArray();
    }

    static string FirstExisting(params string[] paths)
    {
        foreach (var p in paths)
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) return p;
        return "";
    }

    static string RedactSafe(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        try { return PrivacyRedactor.RedactText(s); }
        catch { return "[redacted]"; }
    }

    static string SanitizeText(string s, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(Math.Min(s.Length, maxLen));
        bool lastSpace = true;
        foreach (char c in s)
        {
            if (sb.Length >= maxLen) break;
            if (c == '\r' || c == '\n' || c == '\t' || c == '|' || c == '<' || c == '>' || c == '`')
            {
                if (!lastSpace) { sb.Append(' '); lastSpace = true; }
                continue;
            }
            if (char.IsControl(c)) continue;
            if (c == '\u2028' || c == '\u2029' || (c >= '\u202A' && c <= '\u202E') ||
                (c >= '\u2066' && c <= '\u2069') || c == '\u200B' || c == '\u200C' ||
                c == '\u200D' || c == '\u200E' || c == '\u200F' || c == '\uFEFF')
                continue;
            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace) { sb.Append(' '); lastSpace = true; }
                continue;
            }
            sb.Append(c);
            lastSpace = false;
        }
        return sb.ToString().Trim();
    }

    static string CleanLabel(string raw, int maxLen) => SanitizeText(RedactSafe(raw), maxLen);

    static string CleanRole(string rawRole)
    {
        string role = SanitizeText(RedactSafe(rawRole), 40);
        return role.Length > 0 ? role : "Control";
    }

    static string RouteName(string letter) => letter switch
    {
        "c" => "click",
        "p" => "press",
        "y" => "type",
        "s" => "scroll",
        "o" => "open",
        "a" => "answer",
        "d" => "decline",
        "k" => "ask",
        _ => ""
    };

    static bool IsSensitiveForeground()
    {
        if (!ScreenConsent.IsAllowed) return true;
        if (Actions.ForegroundWindowOverride != null) return false;
        try { return PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()); }
        catch { return true; }
    }

    static List<(string Id, string Role, string Label, int OrigIndex)> BuildCandidates(
        IReadOnlyList<UiaBridge.ElementInfo> uiElements)
    {
        var result = new List<(string, string, string, int)>();
        if (uiElements == null || uiElements.Count == 0) return result;
        for (int i = 0; i < uiElements.Count && result.Count < ElementIds.Length; i++)
        {
            var el = uiElements[i];
            if (el == null) continue;
            string label = CleanLabel(el.Name, DecideLabelMax);
            if (label.Length == 0) continue;
            string role = CleanRole(el.Type);
            result.Add((ElementIds[result.Count], role, label, i));
        }
        return result;
    }

    static string BuildPrefixLines(IReadOnlyList<(string Id, string Role, string Label, int OrigIndex)> candidates)
    {
        var sb = new StringBuilder(candidates.Count * 28);
        for (int i = 0; i < candidates.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            var c = candidates[i];
            sb.Append(c.Id).Append(' ').Append(c.Role).Append(" \"").Append(c.Label).Append('"');
        }
        return sb.ToString();
    }

    static string BuildRouterSummary(IReadOnlyList<UiaBridge.ElementInfo> uiElements)
    {
        if (uiElements == null || uiElements.Count == 0) return "";
        var sb = new StringBuilder(512);
        int count = 0;
        int total = 0;
        for (int i = 0; i < uiElements.Count && count < RouterMaxItems; i++)
        {
            var el = uiElements[i];
            if (el == null) continue;
            string role = CleanRole(el.Type);
            string label = CleanLabel(el.Name, RouterLabelMax);
            string piece = label.Length > 0 ? $"{role} \"{label}\"" : role;
            total += piece.Length + 2;
            if (total > RouterMaxChars) break;
            if (count > 0) sb.Append("; ");
            sb.Append(piece);
            count++;
        }
        return sb.ToString();
    }

    // Matches build_dataset.py router_prompt + train_qlora.py format_prompt(qwen3) byte-for-byte.
    internal static string FormatRouterPrompt(
        string appName,
        IReadOnlyList<UiaBridge.ElementInfo> uiElements,
        string goal)
    {
        string cleanApp = CleanLabel(appName, 80);
        string summary = BuildRouterSummary(uiElements);
        string cleanGoal = CleanLabel(goal, 512);

        var sb = new StringBuilder(1024);
        sb.Append("<|im_start|>system\n");
        sb.Append("You route one request to the Skyfall action that fulfils it.\n");
        if (cleanApp.Length > 0)
            sb.Append("Frontmost app: ").Append(cleanApp).Append('\n');
        if (summary.Length > 0)
            sb.Append("Screen: ").Append(summary).Append('\n');
        sb.Append(
            "Routes: click = point at an element on the screen; " +
            "press = a keyboard key or shortcut (ctrl+l focuses a browser's address or search field); " +
            "type = write text into a field; " +
            "scroll = scroll the page up or down; " +
            "open = open an app, or switch to an app the request implies " +
            "(a 'show me the X' or 'show the X' request asks about something on the screen, not for an app); " +
            "answer = answer a question about what is on the screen; " +
            "decline = the screen cannot fulfil it; " +
            "ask = unclear, ask the user.\n");
        sb.Append(
            "Answer with exactly one of the letters: " +
            "c = click, p = press, y = type, s = scroll, o = open, a = answer, d = decline, k = ask.\n");
        sb.Append("<|im_end|>\n<|im_start|>user\n");
        sb.Append(cleanGoal).Append("<|im_end|>\n");
        sb.Append(QwenAssistantPrefix);
        return sb.ToString();
    }

    // Matches build_dataset.py decide_prompt + train_qlora.py format_prompt(qwen3) byte-for-byte.
    internal static string FormatDecidePrompt(
        IReadOnlyList<UiaBridge.ElementInfo> uiElements,
        string goal)
    {
        var candidates = BuildCandidates(uiElements);
        if (candidates.Count == 0) return "";
        string cleanGoal = CleanLabel(goal, 512);
        return DecideSystemHeader
            + BuildPrefixLines(candidates)
            + DecideSystemFooter
            + "<|im_start|>user\n"
            + cleanGoal
            + "<|im_end|>\n"
            + QwenAssistantPrefix;
    }

    // Matches build_dataset.py verify_prompt + train_qlora.py format_prompt(qwen3) byte-for-byte.
    internal static string FormatVerifyPrompt(
        IReadOnlyList<UiaBridge.ElementInfo> uiElements,
        string goal,
        int targetIndex)
    {
        if (uiElements == null || targetIndex < 0 || targetIndex >= uiElements.Count) return "";
        var candidates = BuildCandidates(uiElements);
        if (candidates.Count == 0) return "";
        (string Id, string Role, string Label, int OrigIndex) target = default;
        bool found = false;
        for (int i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].OrigIndex == targetIndex)
            {
                target = candidates[i];
                found = true;
                break;
            }
        }
        if (!found) return "";
        string cleanGoal = CleanLabel(goal, 512);
        return DecideSystemHeader
            + BuildPrefixLines(candidates)
            + DecideSystemFooter
            + "<|im_start|>user\n"
            + cleanGoal
            + "\n\nThe assistant proposes to click the element labelled \""
            + target.Label
            + "\" ("
            + target.Role
            + "). Does clicking that element perform the request? Answer with one word: yes or no.<|im_end|>\n"
            + QwenAssistantPrefix;
    }

    internal static (string Candidate, double Probability) ScoreCandidatesFromLogprobs(
        string responseJson,
        IReadOnlyList<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(responseJson) || candidates == null || candidates.Count == 0)
            return ("", 0.0);

        JsonDocument doc;
        try { doc = JsonDocument.Parse(responseJson); }
        catch { return ("", 0.0); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return ("", 0.0);

            var topMap = new Dictionary<string, double>(StringComparer.Ordinal);
            if (root.TryGetProperty("completion_probabilities", out var cp) &&
                cp.ValueKind == JsonValueKind.Array && cp.GetArrayLength() > 0)
            {
                var first = cp[0];
                if (first.ValueKind == JsonValueKind.Object)
                {
                    JsonElement listEl = default;
                    bool hasList = first.TryGetProperty("top_logprobs", out listEl) && listEl.ValueKind == JsonValueKind.Array;
                    if (!hasList)
                        hasList = first.TryGetProperty("probs", out listEl) && listEl.ValueKind == JsonValueKind.Array;

                    if (hasList)
                    {
                        foreach (var item in listEl.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            string tok = null;
                            if (item.TryGetProperty("token", out var tokEl) && tokEl.ValueKind == JsonValueKind.String)
                                tok = tokEl.GetString();
                            else if (item.TryGetProperty("tok_str", out var tokStrEl) && tokStrEl.ValueKind == JsonValueKind.String)
                                tok = tokStrEl.GetString();
                            tok = tok?.Trim();
                            if (string.IsNullOrEmpty(tok)) continue;

                            double lp = double.NaN;
                            if (item.TryGetProperty("logprob", out var lpEl) && lpEl.ValueKind == JsonValueKind.Number)
                                lpEl.TryGetDouble(out lp);
                            else if (item.TryGetProperty("prob", out var pEl) && pEl.ValueKind == JsonValueKind.Number && pEl.TryGetDouble(out double prob))
                                lp = Math.Log(Math.Max(prob, 1e-12));

                            if (!double.IsFinite(lp)) continue;
                            if (!topMap.TryGetValue(tok, out double prev) || lp > prev)
                                topMap[tok] = lp;
                        }
                    }
                }
            }

            var candScores = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int i = 0; i < candidates.Count; i++)
            {
                string c = candidates[i];
                if (string.IsNullOrEmpty(c)) continue;
                bool hasScore = false;
                double bestLp = double.NegativeInfinity;

                void Consider(string key)
                {
                    if (topMap.TryGetValue(key, out double lp) && (!hasScore || lp > bestLp))
                    {
                        bestLp = lp;
                        hasScore = true;
                    }
                }

                Consider(c);
                if (c == "none")
                {
                    Consider("None");
                    Consider("NONE");
                    Consider("n");
                }
                else if (c == "yes")
                {
                    Consider("Yes");
                    Consider("YES");
                }
                else if (c == "no")
                {
                    Consider("No");
                    Consider("NO");
                }

                if (hasScore && (!candScores.TryGetValue(c, out double existing) || bestLp > existing))
                    candScores[c] = bestLp;
            }

            if (candScores.Count == 0)
            {
                string raw = "";
                if (root.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
                    raw = (contentEl.GetString() ?? "").Trim();
                if (raw.Length == 0) return ("", 0.0);
                int sp = raw.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
                string guess = sp >= 0 ? raw.Substring(0, sp) : raw;
                if (guess is "Yes" or "YES") guess = "yes";
                else if (guess is "No" or "NO") guess = "no";
                else if (guess.Equals("none", StringComparison.OrdinalIgnoreCase)) guess = "none";
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (string.Equals(candidates[i], guess, StringComparison.Ordinal))
                        return (guess, 0.0);
                }
                return ("", 0.0);
            }

            double peak = double.NegativeInfinity;
            foreach (var v in candScores.Values)
                if (v > peak) peak = v;

            double total = 0.0;
            string bestCand = "";
            double bestExp = -1.0;
            foreach (var kv in candScores)
            {
                double e = Math.Exp(kv.Value - peak);
                total += e;
                if (e > bestExp)
                {
                    bestExp = e;
                    bestCand = kv.Key;
                }
            }
            return (bestCand, total > 1e-12 ? bestExp / total : 0.0);
        }
    }

    internal static async Task<(string Route, double Prob, double Ms)> RouteAsync(
        string appName,
        IReadOnlyList<UiaBridge.ElementInfo> uiElements,
        string goal,
        CancellationToken ct = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(goal) || IsSensitiveForeground())
            return ("", 0.0, 0.0);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RouteCoreAsync(appName, uiElements, goal, ct).ConfigureAwait(false);
        }
        finally { SlotGate.Release(); }
    }

    internal static async Task<(int Index, double Prob, double Ms)> DecideAsync(
        IReadOnlyList<UiaBridge.ElementInfo> uiElements,
        string goal,
        CancellationToken ct = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(goal) || uiElements == null || uiElements.Count == 0 || IsSensitiveForeground())
            return (-1, 0.0, 0.0);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await DecideCoreAsync(uiElements, goal, ct).ConfigureAwait(false);
        }
        finally { SlotGate.Release(); }
    }

    internal static async Task<(bool Yes, double PYes, double Ms)> VerifyAsync(
        IReadOnlyList<UiaBridge.ElementInfo> uiElements,
        string goal,
        int targetIndex,
        CancellationToken ct = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(goal) || uiElements == null || targetIndex < 0 || targetIndex >= uiElements.Count || IsSensitiveForeground())
            return (false, 0.0, 0.0);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await VerifyCoreAsync(uiElements, goal, targetIndex, ct).ConfigureAwait(false);
        }
        finally { SlotGate.Release(); }
    }

    internal static async Task<RouterResult> TryRouteAndDecideAsync(
        string appName,
        IReadOnlyList<UiaBridge.ElementInfo> uiElements,
        string goal,
        CancellationToken ct = default,
        double routeThreshold = 0.80,
        double decideThreshold = 0.85,
        double verifyThreshold = 0.60)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(goal) || IsSensitiveForeground())
            return null;
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return null;
            var (route, routeP, routeMs) = await RouteCoreAsync(appName, uiElements, goal, ct).ConfigureAwait(false);
            double totalMs = routeMs;
            if (string.IsNullOrEmpty(route) || routeP < routeThreshold)
                return null;
            if (route != "click")
                return new RouterResult(route, -1, routeP, 0.0, 0.0, totalMs);
            if (uiElements == null || uiElements.Count == 0 || IsSensitiveForeground())
                return null;

            var (elemIdx, decideP, decideMs) = await DecideCoreAsync(uiElements, goal, ct).ConfigureAwait(false);
            totalMs += decideMs;
            if (elemIdx < 0 || decideP < decideThreshold || IsSensitiveForeground())
                return null;

            var (yes, pYes, verifyMs) = await VerifyCoreAsync(uiElements, goal, elemIdx, ct).ConfigureAwait(false);
            totalMs += verifyMs;
            if (!yes || pYes < verifyThreshold || IsSensitiveForeground())
                return null;

            return new RouterResult(route, elemIdx, routeP, decideP, pYes, totalMs);
        }
        finally { SlotGate.Release(); }
    }

    static async Task<(string Route, double Prob, double Ms)> RouteCoreAsync(
        string appName,
        IReadOnlyList<UiaBridge.ElementInfo> uiElements,
        string goal,
        CancellationToken ct)
    {
        if (IsSensitiveForeground()) return ("", 0.0, 0.0);
        if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return ("", 0.0, 0.0);
        if (IsSensitiveForeground()) return ("", 0.0, 0.0);

        string prompt = FormatRouterPrompt(appName, uiElements, goal);
        var (json, ms) = await PostOneTokenAsync(prompt, ct).ConfigureAwait(false);
        if (IsSensitiveForeground() || string.IsNullOrEmpty(json)) return ("", 0.0, ms);

        var (cand, prob) = ScoreCandidatesFromLogprobs(json, RouteCandidates);
        string route = RouteName(cand);
        return route.Length > 0 ? (route, prob, ms) : ("", 0.0, ms);
    }

    static async Task<(int Index, double Prob, double Ms)> DecideCoreAsync(
        IReadOnlyList<UiaBridge.ElementInfo> uiElements,
        string goal,
        CancellationToken ct)
    {
        if (IsSensitiveForeground()) return (-1, 0.0, 0.0);
        var candidates = BuildCandidates(uiElements);
        if (candidates.Count == 0) return (-1, 0.0, 0.0);
        if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return (-1, 0.0, 0.0);
        if (IsSensitiveForeground()) return (-1, 0.0, 0.0);

        string cleanGoal = CleanLabel(goal, 512);
        string prompt = DecideSystemHeader
            + BuildPrefixLines(candidates)
            + DecideSystemFooter
            + "<|im_start|>user\n"
            + cleanGoal
            + "<|im_end|>\n"
            + QwenAssistantPrefix;

        var (json, ms) = await PostOneTokenAsync(prompt, ct).ConfigureAwait(false);
        if (IsSensitiveForeground() || string.IsNullOrEmpty(json)) return (-1, 0.0, ms);

        var scoreCands = new string[candidates.Count + 1];
        for (int i = 0; i < candidates.Count; i++) scoreCands[i] = candidates[i].Id;
        scoreCands[candidates.Count] = "none";

        var (best, prob) = ScoreCandidatesFromLogprobs(json, scoreCands);
        if (string.IsNullOrEmpty(best) || best == "none") return (-1, prob, ms);
        for (int i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].Id == best)
                return (candidates[i].OrigIndex, prob, ms);
        }
        return (-1, 0.0, ms);
    }

    static async Task<(bool Yes, double PYes, double Ms)> VerifyCoreAsync(
        IReadOnlyList<UiaBridge.ElementInfo> uiElements,
        string goal,
        int targetIndex,
        CancellationToken ct)
    {
        if (IsSensitiveForeground()) return (false, 0.0, 0.0);
        string prompt = FormatVerifyPrompt(uiElements, goal, targetIndex);
        if (prompt.Length == 0) return (false, 0.0, 0.0);
        if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return (false, 0.0, 0.0);
        if (IsSensitiveForeground()) return (false, 0.0, 0.0);

        var (json, ms) = await PostOneTokenAsync(prompt, ct).ConfigureAwait(false);
        if (IsSensitiveForeground() || string.IsNullOrEmpty(json)) return (false, 0.0, ms);

        var (best, prob) = ScoreCandidatesFromLogprobs(json, VerifyCandidates);
        if (best == "yes") return (true, prob, ms);
        if (best == "no" && prob > 0.0) return (false, Math.Clamp(1.0 - prob, 0.0, 1.0), ms);
        return (false, 0.0, ms);
    }

    static async Task<(string Json, double Ms)> PostOneTokenAsync(string prompt, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            prompt,
            n_predict = 1,
            temperature = 0.0,
            n_probs = 128,
            cache_prompt = true,
            stream = false
        });
        using var body = new ByteArrayContent(payload);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/completion") { Content = body };
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(RequestTimeoutMs);
        try
        {
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (null, sw.Elapsed.TotalMilliseconds);
            string json = await ReadCappedStringAsync(resp, MaxResponseBytes, reqCts.Token).ConfigureAwait(false);
            return (json, sw.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return (null, sw.Elapsed.TotalMilliseconds); }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { return (null, sw.Elapsed.TotalMilliseconds); }
    }

    static async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        if (!IsAvailable) return false;
        if (IsRunning) return true;
        await EchoVisionClient.BackendStartGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsRunning) return true;
            ct.ThrowIfCancellationRequested();
            lock (ProcGate)
            {
                if (serverProc != null)
                {
                    bool stillRunning = false;
                    try { stillRunning = !serverProc.HasExited; } catch { }
                    if (stillRunning) return true;
                    try { serverProc.Dispose(); } catch { }
                    serverProc = null;
                }
                lock (StderrTail) StderrTail.Clear();
                try
                {
                    string serverPath = ServerPath;
                    string modelPath = ModelPath;
                    string loraPath = LoraPath;
                    var psi = new ProcessStartInfo(serverPath)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName(serverPath) ?? AppContext.BaseDirectory,
                    };
                    var args = new List<string>
                    {
                        "-m", modelPath,
                        "-ngl", "99", "-fa", "on", "-ctk", "q8_0", "-ctv", "q8_0",
                        "-c", "2048", "-np", "1",
                        "--host", "127.0.0.1", "--port", Port.ToString()
                    };
                    if (loraPath.Length > 0)
                    {
                        args.Add("--lora");
                        args.Add(loraPath);
                    }
                    foreach (var a in args) psi.ArgumentList.Add(a);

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
                        p.ErrorDataReceived += (_, e) =>
                        {
                            if (string.IsNullOrWhiteSpace(e.Data)) return;
                            lock (StderrTail)
                            {
                                StderrTail.Enqueue(e.Data);
                                while (StderrTail.Count > MaxStderrTail) StderrTail.Dequeue();
                            }
                        };
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                    }
                    catch
                    {
                        try { if (!p.HasExited) p.Kill(true); } catch { }
                        try { p.WaitForExit(200); } catch { }
                        try { p.Dispose(); } catch { }
                        throw;
                    }
                    serverProc = p;
                    Program.Log($"UiaRouterClient starting llama-server pid={p.Id} port={Port} model={Path.GetFileName(modelPath)} lora={(loraPath.Length > 0 ? Path.GetFileName(loraPath) : "none")}");
                }
                catch (Exception ex)
                {
                    Program.Log("UiaRouterClient start failed: " + ex.Message);
                    return false;
                }
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < HealthTimeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsRunning) { Stop(); return false; }
                try
                {
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probeCts.CancelAfter(1500);
                    using var r = await Http.GetAsync(BaseUrl + "/health", HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
                    if (r.IsSuccessStatusCode)
                    {
                        Program.Log($"UiaRouterClient ready in {sw.ElapsedMilliseconds}ms");
                        return true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            Program.Log("UiaRouterClient health timeout" + DumpStderrTail());
            Stop();
            return false;
        }
        finally
        {
            EchoVisionClient.BackendStartGate.Release();
        }
    }

    static string DumpStderrTail()
    {
        string tail;
        lock (StderrTail) tail = StderrTail.Count == 0 ? "" : string.Join(" || ", StderrTail.TakeLast(4));
        if (tail.Length == 0) return "";
        string safe = RedactSafe(tail);
        if (safe.Length > 400) safe = safe.Substring(0, 400) + "...";
        return " | stderr=" + safe;
    }

    static async Task<string> ReadCappedStringAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
    {
        if (resp?.Content == null) return "";
        long? declared = resp.Content.Headers.ContentLength;
        if (declared.HasValue && declared.Value > maxBytes) return null;
        using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(declared.HasValue && declared.Value > 0 && declared.Value <= maxBytes ? (int)declared.Value : 4096);
        const int BufSize = 16 * 1024;
        byte[] buf = ArrayPool<byte>.Shared.Rent(BufSize);
        try
        {
            int total = 0;
            while (true)
            {
                int n = await stream.ReadAsync(buf.AsMemory(0, BufSize), ct).ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
                if (total > maxBytes) return null;
                ms.Write(buf, 0, n);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    internal static void Stop()
    {
        lock (StderrTail) StderrTail.Clear();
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
