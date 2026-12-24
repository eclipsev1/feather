using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Optional opt-in planner backed by the user's already-installed, signed-in official OpenAI Codex CLI
/// (`codex app-server` over stdio JSON-RPC). Never reads, copies, or proxies OAuth credentials.
/// Locks Codex down read-only with shell, web search, plugins, browser, and every MCP server disabled,
/// using ephemeral single-turn threads. Enabled only when FEATHER_CODEX=1.
/// </summary>
internal static class CodexClient
{
    static readonly string[] DisableFeatures =
    [
        "shell_tool", "unified_exec", "apps", "plugins", "browser_use", "browser_use_external",
        "browser_use_full_cdp_access", "computer_use", "in_app_browser", "image_generation",
        "view_image", "multi_agent", "multi_agent_v2", "memories", "hooks", "goals",
        "request_permissions_tool", "tool_search", "tool_suggest", "js_repl", "code_mode",
        "sleep_tool", "skill_mcp_dependency_install"
    ];

    static readonly HashSet<string> AllowedItems = new(StringComparer.Ordinal)
    {
        "userMessage", "agentMessage", "reasoning", "plan", "contextCompaction", "webSearch"
    };

    static string WebSearchMode
    {
        get
        {
            string m = (Environment.GetEnvironmentVariable("FEATHER_CODEX_WEB_SEARCH") ?? "").Trim().ToLowerInvariant();
            return m is "live" or "indexed" or "disabled" ? m : "cached";
        }
    }

    static readonly Regex SafeKeyRx = new(@"^[A-Za-z0-9_-]+$", RegexOptions.Compiled);
    static readonly HashSet<string> EnvKeep = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "SYSTEMROOT", "WINDIR", "COMSPEC", "USERPROFILE", "HOME", "HOMEDRIVE", "HOMEPATH",
        "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "CODEX_HOME", "USERNAME", "PATHEXT",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "ALL_PROXY",
        "LANG", "TERM"
    };

    static readonly SemaphoreSlim ClientGate = new(1, 1);
    static readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> Pending = new();
    static readonly ConcurrentDictionary<string, System.Threading.Channels.Channel<JsonElement>> ThreadQueues = new();
    static readonly Queue<string> StderrTail = new();
    static readonly object StderrGate = new();
    static readonly object SessionGate = new();
    const int MaxSessionTurns = 24;
    const long SessionIdleTimeoutMs = 300_000;
    const int MaxThreadSlots = 3;
    sealed class ThreadSlot
    {
        public string ThreadId = "";
        public int Turns;
        public long LastUsedTick;
        public bool InUse;
    }
    static readonly Dictionary<string, ThreadSlot> ThreadPool = new(StringComparer.Ordinal);
    static volatile bool modelFallbackToDefault;
    static Process proc;
    static StreamWriter stdin;
    static Task readerTask;
    static Task stderrTask;
    static int nextId;
    static int clientGen;
    static volatile bool ready;
    static string resolvedModel = "";
    static long cooldownUntil;

    internal static bool IsEnabled => Environment.GetEnvironmentVariable("FEATHER_CODEX") == "1";
    internal static bool IsSafeMcpName(string name) => !string.IsNullOrEmpty(name) && SafeKeyRx.IsMatch(name);
    internal static string ActiveModel => (Environment.GetEnvironmentVariable("FEATHER_CODEX_MODEL") ?? "").Trim();
    static string Effort
    {
        get
        {
            string e = (Environment.GetEnvironmentVariable("FEATHER_CODEX_EFFORT") ?? "").Trim().ToLowerInvariant();
            return e.Length > 0 ? e : "low";
        }
    }

    internal static string FindCodexExe()
    {
        string explicitBin = (Environment.GetEnvironmentVariable("FEATHER_CODEX_BIN") ?? "").Trim();
        if (explicitBin.Length > 0)
            return Path.IsPathRooted(explicitBin) && File.Exists(explicitBin) ? explicitBin : null;

        // Prefer explicit FEATHER_CODEX_BIN, then the newest Codex Desktop bundled CLI via PackageManager
        // (Directory.EnumerateDirectories on WindowsApps is denied to non-elevated processes, which caused silent fallback to older standalone CLI).
        try
        {
            var pm = new Windows.Management.Deployment.PackageManager();
            var pkgs = pm.FindPackagesForUser("")
                .Where(p => p?.Id?.Name != null && p.Id.Name.Equals("OpenAI.Codex", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => (p.Id.Version.Major, p.Id.Version.Minor, p.Id.Version.Build, p.Id.Version.Revision));
            foreach (var p in pkgs)
            {
                try
                {
                    string hit = Path.Combine(p.InstalledLocation.Path, "app", "resources", "codex.exe");
                    if (File.Exists(hit)) return hit;
                }
                catch { }
            }
        }
        catch { }

        try
        {
            foreach (var p in Process.GetProcessesByName("codex"))
            {
                try
                {
                    string file = p.MainModule?.FileName ?? "";
                    if (file.Contains("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) && File.Exists(file))
                        return file;
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        try
        {
            string winApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            if (Directory.Exists(winApps))
            {
                string desktopCodex = Directory.EnumerateDirectories(winApps, "OpenAI.Codex_*")
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                    .Select(d => Path.Combine(d, "app", "resources", "codex.exe"))
                    .FirstOrDefault(File.Exists);
                if (desktopCodex != null) return desktopCodex;
            }
        }
        catch { }

        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates =
        [
            Path.Combine(localApp, "Programs", "OpenAI", "Codex", "bin", "codex.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "codex.exe"),
        ];
        foreach (string c in candidates)
            if (File.Exists(c)) return c;

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = dir.Trim();
            if (!Path.IsPathRooted(trimmed)) continue;
            string hit = Path.Combine(trimmed, "codex.exe");
            if (File.Exists(hit)) return hit;
        }
        return null;
    }

    internal static Dictionary<string, string> BuildChildEnv()
    {
        var outEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            string k = entry.Key as string;
            if (k == null || !EnvKeep.Contains(k)) continue;
            outEnv[k] = entry.Value as string ?? "";
        }
        return outEnv;
    }

    internal static void ResetSession(string slotKey = null)
    {
        lock (SessionGate)
        {
            if (slotKey == null) ThreadPool.Clear();
            else ThreadPool.Remove(slotKey);
        }
    }

    internal static async Task PrewarmAsync(CancellationToken ct = default)
    {
        if (!IsEnabled) return;
        try { await EnsureReadyAsync(ct).ConfigureAwait(false); }
        catch { }
    }

    internal static async Task<(string text, double ms)> TryChatAsync(string system, string user, byte[] jpeg, CancellationToken ct, bool jsonFormat = true, Action<string> onDelta = null)
    {
        if (!IsEnabled || Environment.TickCount64 < Interlocked.Read(ref cooldownUntil))
            return ("", 0);

        var sw = Stopwatch.StartNew();
        var sb = new StringBuilder();
        string threadId = "";
        string turnId = "";
        string slotKey = "";
        bool reused = false;
        bool completed = false;
        bool ownsSlot = false;
        bool policyViolation = false;
        System.Threading.Channels.Channel<JsonElement> chan = null;
        try
        {
            if (!await EnsureReadyAsync(ct).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 30_000);
                return ("", 0);
            }

            string chosenModel = modelFallbackToDefault ? "" : (ActiveModel.Length > 0 ? ActiveModel : resolvedModel);
            string searchHint = WebSearchMode != "disabled"
                ? " Read-only web search is enabled — use it to identify unfamiliar creators, games, products, or URLs instead of guessing."
                : " You have no tools enabled.";
            string effectiveSystem = jsonFormat
                ? system + searchHint + " Reply directly with ONLY the requested single-line JSON object."
                : system + searchHint + " Reply directly in plain natural English.";
            slotKey = effectiveSystem + "\0" + chosenModel;
            int slotTurns = 1;
            lock (SessionGate)
            {
                if (ThreadPool.TryGetValue(slotKey, out var slot))
                {
                    bool fresh = Environment.TickCount64 - slot.LastUsedTick < SessionIdleTimeoutMs;
                    if (!slot.InUse && fresh && slot.ThreadId.Length > 0 && slot.Turns < MaxSessionTurns)
                    {
                        threadId = slot.ThreadId;
                        slot.Turns++;
                        slot.LastUsedTick = Environment.TickCount64;
                        slot.InUse = true;
                        ownsSlot = true;
                        slotTurns = slot.Turns;
                        reused = true;
                    }
                    else if (!slot.InUse)
                    {
                        ThreadPool.Remove(slotKey);
                    }
                }
            }

            if (!reused)
            {
                string workdir = GetWorkdir();
                var threadParams = new Dictionary<string, object>
                {
                    ["baseInstructions"] = effectiveSystem,
                    ["sandbox"] = "read-only",
                    ["approvalPolicy"] = "never",
                    ["ephemeral"] = true,
                    ["config"] = new Dictionary<string, object> { ["web_search"] = WebSearchMode },
                    ["serviceName"] = "feather",
                    ["cwd"] = workdir
                };
                if (chosenModel.Length > 0) threadParams["model"] = chosenModel;

                var started = await RequestAsync("thread/start", threadParams, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
                if (!started.TryGetProperty("thread", out var tObj) || !tObj.TryGetProperty("id", out var idEl))
                    throw new InvalidDataException("thread/start returned no thread id");
                threadId = idEl.GetString() ?? "";
                if (threadId.Length == 0) throw new InvalidDataException("empty thread id");
                lock (SessionGate)
                {
                    if (!ThreadPool.ContainsKey(slotKey))
                    {
                        if (ThreadPool.Count >= MaxThreadSlots)
                        {
                            string oldest = ThreadPool.Where(kv => !kv.Value.InUse).OrderBy(kv => kv.Value.LastUsedTick).Select(kv => kv.Key).FirstOrDefault();
                            if (oldest != null) ThreadPool.Remove(oldest);
                        }
                        if (ThreadPool.Count < MaxThreadSlots)
                        {
                            ThreadPool[slotKey] = new ThreadSlot { ThreadId = threadId, Turns = 1, LastUsedTick = Environment.TickCount64, InUse = true };
                            ownsSlot = true;
                        }
                    }
                }
            }

            chan = System.Threading.Channels.Channel.CreateUnbounded<JsonElement>();
            ThreadQueues[threadId] = chan;

            var items = new List<object>();
            if (jpeg != null && jpeg.Length > 0)
                items.Add(new Dictionary<string, object> { ["type"] = "image", ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg) });
            items.Add(new Dictionary<string, object> { ["type"] = "text", ["text"] = user, ["text_elements"] = Array.Empty<object>() });

            var turnParams = new Dictionary<string, object>
            {
                ["threadId"] = threadId,
                ["input"] = items,
            };
            if (Effort != "default") turnParams["effort"] = Effort;

            var turnRes = await RequestAsync("turn/start", turnParams, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
            if (turnRes.TryGetProperty("turn", out var trnObj) && trnObj.TryGetProperty("id", out var tidEl))
                turnId = tidEl.GetString() ?? "";

            long inTok = 0, cachedTok = 0, outTok = 0;
            double ttftMs = -1;
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadlineCts.CancelAfter(TimeSpan.FromSeconds(40));

            while (await chan.Reader.WaitToReadAsync(deadlineCts.Token).ConfigureAwait(false))
            {
                while (chan.Reader.TryRead(out var msg))
                {
                    if (!msg.TryGetProperty("method", out var mEl) || mEl.ValueKind != JsonValueKind.String) continue;
                    string method = mEl.GetString() ?? "";
                    JsonElement prms = msg.TryGetProperty("params", out var pEl) ? pEl : default;

                    if (msg.TryGetProperty("id", out var reqId))
                    {
                        // Refuse any server-initiated tool/approval request (fail closed).
                        await RefuseServerRequestAsync(reqId, method).ConfigureAwait(false);
                        policyViolation = true;
                        throw new InvalidOperationException($"Codex requested disallowed action '{method}'");
                    }

                    if (method == "item/started" && prms.ValueKind == JsonValueKind.Object &&
                        prms.TryGetProperty("item", out var itemObj) && itemObj.ValueKind == JsonValueKind.Object &&
                        itemObj.TryGetProperty("type", out var kindEl) && kindEl.ValueKind == JsonValueKind.String)
                    {
                        string kind = kindEl.GetString() ?? "";
                        if (!AllowedItems.Contains(kind))
                        {
                            policyViolation = true;
                            throw new InvalidOperationException($"Codex started disallowed item '{kind}'");
                        }
                    }
                    else if (method == "item/completed" && prms.ValueKind == JsonValueKind.Object &&
                             prms.TryGetProperty("item", out var doneItem) && doneItem.ValueKind == JsonValueKind.Object &&
                             doneItem.TryGetProperty("type", out var doneKindEl) && doneKindEl.ValueKind == JsonValueKind.String &&
                             doneKindEl.GetString() == "agentMessage" &&
                             doneItem.TryGetProperty("text", out var doneTextEl) && doneTextEl.ValueKind == JsonValueKind.String &&
                             sb.Length == 0)
                    {
                        // Fallback for CLIs that only publish the final agentMessage text on item completion.
                        string doneText = doneTextEl.GetString() ?? "";
                        if (doneText.Length > 0) sb.Append(doneText);
                    }
                    else if (method == "item/agentMessage/delta" && prms.ValueKind == JsonValueKind.Object &&
                             prms.TryGetProperty("delta", out var dEl) && dEl.ValueKind == JsonValueKind.String)
                    {
                        string piece = dEl.GetString();
                        if (!string.IsNullOrEmpty(piece))
                        {
                            if (ttftMs < 0) ttftMs = sw.Elapsed.TotalMilliseconds;
                            sb.Append(piece);
                            EmitDelta(onDelta, piece);
                        }
                    }
                    else if (method == "thread/tokenUsage/updated" && prms.ValueKind == JsonValueKind.Object &&
                             prms.TryGetProperty("tokenUsage", out var tu) && tu.ValueKind == JsonValueKind.Object &&
                             tu.TryGetProperty("last", out var last) && last.ValueKind == JsonValueKind.Object)
                    {
                        if (last.TryGetProperty("inputTokens", out var it)) inTok = it.GetInt64();
                        if (last.TryGetProperty("cachedInputTokens", out var cit)) cachedTok = cit.GetInt64();
                        if (last.TryGetProperty("outputTokens", out var ot)) outTok = ot.GetInt64();
                    }
                    else if (method == "error" && prms.ValueKind == JsonValueKind.Object)
                    {
                        bool willRetry = prms.TryGetProperty("willRetry", out var wr) && wr.ValueKind == JsonValueKind.True;
                        if (willRetry) sb.Clear();
                        else
                        {
                            string detail = prms.GetRawText();
                            if (detail.Length > 320) detail = detail[..320];
                            throw new InvalidOperationException("Codex returned an error: " + detail);
                        }
                    }
                    else if (method == "turn/completed")
                    {
                        // Ignore a stale completion from a previous turn on a reused thread.
                        if (turnId.Length > 0 && prms.ValueKind == JsonValueKind.Object &&
                            prms.TryGetProperty("turn", out var tCheck) && tCheck.ValueKind == JsonValueKind.Object &&
                            tCheck.TryGetProperty("id", out var tidCheck) &&
                            tidCheck.ValueKind == JsonValueKind.String &&
                            !string.Equals(tidCheck.GetString(), turnId, StringComparison.Ordinal))
                            continue;
                        completed = true;
                        if (prms.ValueKind == JsonValueKind.Object && prms.TryGetProperty("turn", out var tDone) &&
                            tDone.ValueKind == JsonValueKind.Object &&
                            tDone.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String &&
                            stEl.GetString() == "failed")
                        {
                            string detail = tDone.GetRawText();
                            if (detail.Length > 320) detail = detail[..320];
                            throw new InvalidOperationException("Codex turn failed: " + detail);
                        }
                        string answer = sb.ToString().Trim();
                        double ms = sw.Elapsed.TotalMilliseconds;
                        Program.Log($"codex planner ({(chosenModel.Length > 0 ? chosenModel : "default")}, effort={Effort}, ttft={(ttftMs >= 0 ? $"{ttftMs:0}" : "?")} total={ms:0} ms, cached={cachedTok}/{inTok} out={outTok} turn={slotTurns}{(reused ? " reused" : "")})");
                        if (inTok > 30_000 || (inTok > 22_000 && !AgentLoop.IsRunning)) RemoveSlotIfMatches(slotKey, threadId);
                        return (answer, ms);
                    }
                }
            }
            RemoveSlotIfMatches(slotKey, threadId);
            return ("", 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RemoveSlotIfMatches(slotKey, threadId);
            throw;
        }
        catch (Exception ex)
        {
            if (!modelFallbackToDefault && (ex.Message.Contains("model_not_found", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("model_not_in_accessible_catalog", StringComparison.OrdinalIgnoreCase)))
            {
                modelFallbackToDefault = true;
                ResetSession();
                Program.Log("codex planner: requested model unavailable in catalog; falling back to CLI default model");
                return ("", 0);
            }
            if (policyViolation)
            {
                RemoveSlotIfMatches(slotKey, threadId);
                ResetClient();
                Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 30_000);
                Program.Log("codex planner policy violation: " + ex.Message);
                return ("", 0);
            }
            if (ex.Message.Contains("auth", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("login", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
                Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 60_000);
            else if (ex.Message.Contains("rate", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("quota", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("429", StringComparison.OrdinalIgnoreCase))
                Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 15_000);
            RemoveSlotIfMatches(slotKey, threadId);
            string partial = sb.ToString().Trim();
            if (partial.Length > 0)
            {
                Program.Log($"codex planner partial after error ({partial.Length} chars): {ex.Message}");
                if (ex is IOException or InvalidDataException) ResetClient();
                return (partial, sw.Elapsed.TotalMilliseconds);
            }
            Program.Log("codex planner fallback: " + ex.Message);
            if (ex is IOException or InvalidDataException) ResetClient();
            return ("", 0);
        }
        finally
        {
            if (threadId.Length > 0 && chan != null)
                ThreadQueues.TryRemove(new KeyValuePair<string, System.Threading.Channels.Channel<JsonElement>>(threadId, chan));
            if (ownsSlot && slotKey.Length > 0)
            {
                lock (SessionGate)
                {
                    if (ThreadPool.TryGetValue(slotKey, out var slot) && slot.ThreadId == threadId)
                    {
                        if (!completed) ThreadPool.Remove(slotKey);
                        else { slot.InUse = false; slot.LastUsedTick = Environment.TickCount64; }
                    }
                }
            }
            if (threadId.Length > 0 && turnId.Length > 0 && !completed && ready)
            {
                try
                {
                    await RequestAsync("turn/interrupt", new { threadId, turnId }, TimeSpan.FromMilliseconds(900), CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    RemoveSlotIfMatches(slotKey, threadId);
                }
            }
        }
    }

    static void EmitDelta(Action<string> onDelta, string delta)
    {
        if (onDelta == null || string.IsNullOrEmpty(delta)) return;
        try { onDelta(delta); } catch { }
    }

    static void RemoveSlotIfMatches(string slotKey, string threadId)
    {
        if (string.IsNullOrEmpty(slotKey) || string.IsNullOrEmpty(threadId)) return;
        lock (SessionGate)
        {
            if (ThreadPool.TryGetValue(slotKey, out var slot) && slot.ThreadId == threadId)
                ThreadPool.Remove(slotKey);
        }
    }

    static async Task<bool> EnsureReadyAsync(CancellationToken ct)
    {
        if (ready && proc != null && !proc.HasExited) return true;
        await ClientGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ready && proc != null && !proc.HasExited) return true;
            KillLocked();

            string exe = FindCodexExe();
            if (exe == null) { Program.Log("codex planner: codex.exe not found"); return false; }

            var args = BuildLaunchArgs(exe, out var disabledMcps);
            if (args == null) return false;

            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = GetWorkdir(),
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment.Clear();
            foreach (var kv in BuildChildEnv()) psi.Environment[kv.Key] = kv.Value;
            foreach (string a in args) psi.ArgumentList.Add(a);

            var p = Process.Start(psi);
            if (p == null) return false;
            try { JobObject.Assign(p); }
            catch (Exception ex)
            {
                Program.Log("codex planner job attach failed: " + ex.Message);
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                try { p.Dispose(); } catch { }
                return false;
            }
            proc = p;
            int gen = Interlocked.Increment(ref clientGen);
            stdin = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            readerTask = Task.Run(() => ReadLoop(p.StandardOutput, gen));
            stderrTask = Task.Run(() => DrainStderr(p.StandardError));

            await RequestAsync("initialize", new
            {
                clientInfo = new { name = "feather", title = "Feather", version = "1.0" },
                capabilities = new { experimentalApi = true }
            }, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
            await SendRawAsync(new { method = "initialized" }).ConfigureAwait(false);

            var acct = await RequestAsync("account/read", new { }, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            if (!acct.TryGetProperty("account", out var acctObj) || acctObj.ValueKind != JsonValueKind.Object)
            {
                Program.Log("codex planner: not signed in (run 'codex login')");
                KillLocked();
                return false;
            }

            if (!await VerifyNoMcpAsync(disabledMcps, ct).ConfigureAwait(false))
            {
                KillLocked();
                return false;
            }

            if (ActiveModel.Length == 0)
            {
                try
                {
                    var models = await RequestAsync("model/list", new { }, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                    if (models.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                    {
                        var first = arr[0];
                        if (first.TryGetProperty("id", out var mId) && mId.ValueKind == JsonValueKind.String)
                            resolvedModel = mId.GetString() ?? "";
                    }
                }
                catch { resolvedModel = ""; }
            }

            ready = true;
            Program.Log($"codex planner ready (model={(ActiveModel.Length > 0 ? ActiveModel : resolvedModel)}, mcps disabled={disabledMcps.Count}, exe={exe})");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            KillLocked();
            throw;
        }
        catch (Exception ex)
        {
            Program.Log("codex planner start failed: " + ex.Message);
            KillLocked();
            return false;
        }
        finally { ClientGate.Release(); }
    }

    static List<string> BuildLaunchArgs(string exe, out HashSet<string> disabledMcps)
    {
        disabledMcps = new HashSet<string>(StringComparer.Ordinal);
        string featuresOut = RunQuick(exe, ["features", "list"]);
        if (featuresOut == null) { Program.Log("codex planner: features list failed"); return null; }

        var available = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in featuresOut.Split('\n'))
        {
            string tok = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (tok.Length > 0) available.Add(tok);
        }
        if (!available.Contains("shell_tool"))
        {
            Program.Log("codex planner: shell_tool disable flag unavailable (fail closed)");
            return null;
        }

        var flags = new List<string>();
        foreach (string f in DisableFeatures)
            if (available.Contains(f)) { flags.Add("--disable"); flags.Add(f); }

        var mcpArgs = new List<string>(flags) { "mcp", "list", "--json" };
        string mcpOut = RunQuick(exe, mcpArgs);
        if (mcpOut == null) { Program.Log("codex planner: mcp list failed (fail closed)"); return null; }

        try
        {
            using var doc = JsonDocument.Parse(mcpOut.Trim());
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                Program.Log("codex planner: mcp list not an array (fail closed)");
                return null;
            }
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("name", out var nEl) || nEl.ValueKind != JsonValueKind.String) return null;
                string name = nEl.GetString() ?? "";
                if (!IsSafeMcpName(name)) { Program.Log("codex planner: unsafe MCP server name (fail closed)"); return null; }
                disabledMcps.Add(name);
            }
        }
        catch { Program.Log("codex planner: mcp list parse failed (fail closed)"); return null; }

        var args = new List<string> { "app-server" };
        args.AddRange(flags);
        args.Add("-c");
        args.Add($"web_search=\"{WebSearchMode}\"");
        foreach (string m in disabledMcps)
        {
            args.Add("-c");
            args.Add($"mcp_servers.{m}.enabled=false");
        }
        return args;
    }

    static async Task<bool> VerifyNoMcpAsync(HashSet<string> disabled, CancellationToken ct)
    {
        string cursor = null;
        for (int page = 0; page < 20; page++)
        {
            var prm = new Dictionary<string, object> { ["detail"] = "toolsAndAuthOnly" };
            if (!string.IsNullOrEmpty(cursor)) prm["cursor"] = cursor;
            var res = await RequestAsync("mcpServerStatus/list", prm, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            if (!res.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                Program.Log("codex planner: mcpServerStatus/list unexpected answer");
                return false;
            }
            foreach (var srv in data.EnumerateArray())
            {
                string name = srv.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                bool hasTools = srv.TryGetProperty("tools", out var tEl) && tEl.ValueKind == JsonValueKind.Object && tEl.EnumerateObject().Any();
                if (!disabled.Contains(name) || hasTools)
                {
                    Program.Log($"codex planner: MCP server '{name}' still active or has tools (fail closed)");
                    return false;
                }
            }
            cursor = res.TryGetProperty("nextCursor", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
            if (string.IsNullOrEmpty(cursor)) return true;
        }
        return false;
    }

    static string RunQuick(string exe, List<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.Environment.Clear();
            foreach (var kv in BuildChildEnv()) psi.Environment[kv.Key] = kv.Value;
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return null;
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrDrain = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15_000))
            {
                try { p.Kill(true); } catch { }
                try { p.WaitForExit(1000); } catch { }
                return null;
            }
            string stdout = stdoutTask.Wait(1000) ? stdoutTask.Result : "";
            try { stderrDrain.Wait(500); } catch { }
            return p.ExitCode == 0 ? stdout : null;
        }
        catch { return null; }
    }

    static string GetWorkdir()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lightning", "codex-workdir");
        Directory.CreateDirectory(dir);
        return dir;
    }

    static async Task<JsonElement> RequestAsync(string method, object paramsObj, TimeSpan timeout, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[id] = tcs;
        try
        {
            using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tCts.CancelAfter(timeout);
            using var reg = tCts.Token.Register(() => tcs.TrySetCanceled(tCts.Token));
            await SendRawAsync(new { method, id, @params = paramsObj }, tCts.Token).ConfigureAwait(false);
            var msg = await tcs.Task.ConfigureAwait(false);
            if (msg.TryGetProperty("error", out var err))
                throw new InvalidOperationException($"Codex {method} failed: {err.GetRawText()}");
            return msg.TryGetProperty("result", out var res) ? res : default;
        }
        finally
        {
            Pending.TryRemove(id, out _);
        }
    }

    static readonly JsonSerializerOptions WireJsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    static readonly SemaphoreSlim SendGate = new(1, 1);
    static async Task SendRawAsync(object payload, CancellationToken ct = default)
    {
        string line = JsonSerializer.Serialize(payload, WireJsonOpts);
        await SendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (stdin == null) throw new IOException("Codex stdin closed");
            await stdin.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        }
        finally { SendGate.Release(); }
    }

    static async Task RefuseServerRequestAsync(JsonElement id, string method)
    {
        try
        {
            if (method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval")
                await SendRawAsync(new { id, result = new { decision = "cancel" } }).ConfigureAwait(false);
            else if (method is "execCommandApproval" or "applyPatchApproval")
                await SendRawAsync(new { id, result = new { decision = "abort" } }).ConfigureAwait(false);
            else
                await SendRawAsync(new { id, error = new { code = -32601, message = "not supported by Feather" } }).ConfigureAwait(false);
        }
        catch { }
    }

    static async Task ReadLoop(StreamReader reader, int gen)
    {
        try
        {
            while (true)
            {
                string line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line == null) break;
                if (line.Length == 0) continue;
                JsonElement root;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    root = doc.RootElement.Clone();
                }
                catch { continue; }

                if (root.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String)
                {
                    string method = methodEl.GetString() ?? "";
                    string tid = root.TryGetProperty("params", out var pEl) && pEl.ValueKind == JsonValueKind.Object &&
                                 pEl.TryGetProperty("threadId", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
                    if (tid.Length > 0 && ThreadQueues.TryGetValue(tid, out var ch))
                        ch.Writer.TryWrite(root);
                    else if (root.TryGetProperty("id", out var reqId))
                        _ = RefuseServerRequestAsync(reqId, method);
                }
                else if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out int id))
                {
                    if (Pending.TryRemove(id, out var tcs)) tcs.TrySetResult(root);
                }
            }
        }
        catch { }
        finally
        {
            // Only tear down shared state if this reader still belongs to the current client generation;
            // an old process's reader exiting after a restart must not clear the new session's pending calls.
            if (gen == Volatile.Read(ref clientGen))
            {
                ready = false;
                foreach (var kv in Pending) kv.Value.TrySetException(new IOException("Codex CLI stopped"));
                Pending.Clear();
                foreach (var kv in ThreadQueues) kv.Value.Writer.TryComplete();
            }
        }
    }

    static async Task DrainStderr(StreamReader reader)
    {
        try
        {
            while (true)
            {
                string line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line == null) break;
                lock (StderrGate)
                {
                    StderrTail.Enqueue(line);
                    while (StderrTail.Count > 12) StderrTail.Dequeue();
                }
            }
        }
        catch { }
    }

    static void ResetClient()
    {
        if (ClientGate.Wait(500))
        {
            try { KillLocked(); }
            finally { ClientGate.Release(); }
        }
    }

    static void KillLocked()
    {
        Interlocked.Increment(ref clientGen);
        ready = false;
        ResetSession();
        try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        try { stdin?.Dispose(); } catch { }
        stdin = null;
        try { proc?.Dispose(); } catch { }
        proc = null;
        foreach (var kv in Pending) kv.Value.TrySetCanceled();
        Pending.Clear();
        foreach (var kv in ThreadQueues) kv.Value.Writer.TryComplete();
        ThreadQueues.Clear();
    }

    internal static void Shutdown()
    {
        bool got = ClientGate.Wait(1500);
        try { KillLocked(); }
        finally { if (got) ClientGate.Release(); }
    }
}
