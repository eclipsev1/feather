using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Opt-in planner backed by the user's already-installed, signed-in official Antigravity CLI
/// (`agy --input-format stream-json --output-format stream-json`).
/// Never reads, copies, extracts, or proxies OAuth tokens.
/// Per official docs, stream-json input supports text blocks only (no inline images), so by default
/// vision turns (jpeg != null) skip AgyClient unless FEATHER_AGY_TEXT_ONLY=1 (UIA-only mode).
/// Aborts and resets if the CLI attempts any tool call. Enabled only when FEATHER_AGY=1.
/// </summary>
internal static class AgyClient
{
    static readonly HashSet<string> EnvKeep = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "SYSTEMROOT", "WINDIR", "COMSPEC", "USERPROFILE", "HOME", "HOMEDRIVE", "HOMEPATH",
        "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "USERNAME", "PATHEXT",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "ALL_PROXY",
        "LANG", "TERM"
    };

    const int MaxSessionTurns = 12;
    const long SessionIdleTimeoutMs = 90_000;

    static readonly SemaphoreSlim TurnGate = new(1, 1);
    static readonly object ProcGate = new();
    static Process proc;
    static StreamWriter stdin;
    static StreamReader stdout;
    static string sessionModel = "";
    static string sessionEffort = "";
    static int sessionTurns;
    static bool sentSystemHeader;
    static long sessionLastUsedTick;
    static string lastSystem = "";
    static long cooldownUntil;

    internal static bool IsEnabled => Environment.GetEnvironmentVariable("FEATHER_AGY") == "1";
    internal static bool AllowTextOnlyForVision => Environment.GetEnvironmentVariable("FEATHER_AGY_TEXT_ONLY") == "1";
    internal static string ActiveModel => (Environment.GetEnvironmentVariable("FEATHER_AGY_MODEL") ?? "").Trim();
    internal static string Effort
    {
        get
        {
            string e = (Environment.GetEnvironmentVariable("FEATHER_AGY_EFFORT") ?? "").Trim().ToLowerInvariant();
            return e.Length > 0 ? e : "low";
        }
    }

    internal static string FindAgyExe()
    {
        string explicitBin = (Environment.GetEnvironmentVariable("FEATHER_AGY_BIN") ?? "").Trim();
        if (explicitBin.Length > 0)
            return Path.IsPathRooted(explicitBin) && File.Exists(explicitBin) ? explicitBin : null;

        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "agy.exe"),
        ];
        foreach (string c in candidates)
            if (File.Exists(c)) return c;

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = dir.Trim();
            if (!Path.IsPathRooted(trimmed)) continue;
            string hit = Path.Combine(trimmed, "agy.exe");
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

    internal static string BuildArgs(string model, string effort)
    {
        var sb = new StringBuilder("--input-format stream-json --output-format stream-json --disable-slash-commands");
        if (!string.IsNullOrWhiteSpace(model)) sb.Append(" --model ").Append(QuoteArg(model));
        if (!string.IsNullOrWhiteSpace(effort) && effort != "default") sb.Append(" --effort ").Append(QuoteArg(effort));
        return sb.ToString();
    }

    static string QuoteArg(string value) =>
        "\"" + (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    internal static string BuildUserMessageJson(string prompt) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["event"] = "user",
            ["message"] = new Dictionary<string, object> { ["content"] = prompt ?? "" }
        });

    internal static bool TryParseEvent(string jsonLine, out string textDelta, out bool isTool, out bool isResult, out bool isError, out string resultText)
    {
        textDelta = null;
        isTool = false;
        isResult = false;
        isError = false;
        resultText = "";
        if (string.IsNullOrWhiteSpace(jsonLine)) return false;
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("event", out var evEl)) return false;
            string ev = evEl.GetString() ?? "";
            if (ev == "step_update" && root.TryGetProperty("step_update", out var su) && su.ValueKind == JsonValueKind.Object)
            {
                string st = su.TryGetProperty("step_type", out var stEl) ? (stEl.GetString() ?? "") : "";
                if (st == "tool") { isTool = true; return true; }
                if (st == "agent_response" && su.TryGetProperty("text_delta", out var td) && td.ValueKind == JsonValueKind.String)
                {
                    textDelta = td.GetString();
                    return true;
                }
            }
            else if (ev == "result" && root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object)
            {
                isResult = true;
                string status = res.TryGetProperty("status", out var sEl) ? (sEl.GetString() ?? "") : "";
                isError = !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase);
                if (isError && res.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                    resultText = err.GetString() ?? status;
                else if (res.TryGetProperty("response", out var resp) && resp.ValueKind == JsonValueKind.String)
                    resultText = resp.GetString() ?? "";
                return true;
            }
        }
        catch { }
        return false;
    }

    internal static void ResetSession()
    {
        lock (ProcGate) KillLocked();
    }

    internal static void Shutdown() => ResetSession();

    internal static Task PrewarmAsync(CancellationToken ct = default)
    {
        if (!IsEnabled) return Task.CompletedTask;
        return Task.Run(() =>
        {
            try
            {
                string exe = FindAgyExe();
                if (exe != null) Program.Log($"agy planner ready (model={(ActiveModel.Length > 0 ? ActiveModel : "default")}, effort={Effort}, exe={exe})");
            }
            catch { }
        }, ct);
    }

    internal static async Task<(string text, double ms)> TryChatAsync(string system, string user, byte[] jpeg, CancellationToken ct, bool jsonFormat = true, Action<string> onDelta = null)
    {
        if (!IsEnabled || Environment.TickCount64 < Interlocked.Read(ref cooldownUntil))
            return ("", 0);
        // Per official Antigravity CLI docs, stream-json input supports text blocks only.
        if (jpeg != null && jpeg.Length > 0 && !AllowTextOnlyForVision)
            return ("", 0);

        string exe = FindAgyExe();
        if (exe == null)
        {
            Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 30_000);
            return ("", 0);
        }

        string effectiveSystem = jsonFormat
            ? system + "\nDo not call any tools. Reply directly with ONLY the requested single-line JSON object."
            : system + "\nDo not call any tools. Reply directly in plain natural English.";
        string model = ActiveModel;
        string effort = Effort;

        bool acquired = false;
        try
        {
            acquired = await TurnGate.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if (!acquired) return ("", 0);

            var sw = Stopwatch.StartNew();
            bool reused = EnsureProcess(exe, effectiveSystem, model, effort);
            string prompt = !sentSystemHeader ? effectiveSystem + "\n\n" + (user ?? "") : (user ?? "");
            string payload = BuildUserMessageJson(prompt);
            StreamWriter w;
            StreamReader r;
            lock (ProcGate)
            {
                w = stdin;
                r = stdout;
            }
            if (w == null || r == null) return ("", 0);

            await w.WriteLineAsync(payload.AsMemory(), ct).ConfigureAwait(false);
            await w.FlushAsync(ct).ConfigureAwait(false);
            lock (ProcGate) sentSystemHeader = true;

            var sb = new StringBuilder();
            double ttftMs = -1;
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadlineCts.CancelAfter(TimeSpan.FromSeconds(30));

            while (!deadlineCts.IsCancellationRequested)
            {
                string line = await r.ReadLineAsync(deadlineCts.Token).ConfigureAwait(false);
                if (line == null) { ResetSession(); return ("", 0); }
                if (!TryParseEvent(line, out string delta, out bool isTool, out bool isResult, out bool isError, out string resText))
                    continue;
                if (isTool)
                {
                    ResetSession();
                    Program.Log("agy planner aborted disallowed tool call (read-only mode)");
                    return ("", 0);
                }
                if (!string.IsNullOrEmpty(delta))
                {
                    if (ttftMs < 0) ttftMs = sw.Elapsed.TotalMilliseconds;
                    sb.Append(delta);
                    onDelta?.Invoke(delta);
                }
                if (isResult)
                {
                    if (isError)
                    {
                        ResetSession();
                        if (resText.Contains("auth", StringComparison.OrdinalIgnoreCase))
                            Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 60_000);
                        Program.Log("agy planner error: " + Clip(resText, 180));
                        return ("", 0);
                    }
                    string answer = sb.Length > 0 ? sb.ToString().Trim() : (resText ?? "").Trim();
                    double ms = sw.Elapsed.TotalMilliseconds;
                    lock (ProcGate) sessionLastUsedTick = Environment.TickCount64;
                    Program.Log($"agy planner ({(model.Length > 0 ? model : "default")}, effort={effort}, ttft={(ttftMs >= 0 ? $"{ttftMs:0}" : "?")} total={ms:0} ms{(reused ? " reused" : "")})");
                    return (answer, ms);
                }
            }
            ResetSession();
            return ("", 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ResetSession();
            throw;
        }
        catch (Exception ex)
        {
            ResetSession();
            Program.Log("agy planner fallback: " + ex.Message);
            return ("", 0);
        }
        finally
        {
            if (acquired) TurnGate.Release();
        }
    }

    static bool EnsureProcess(string exe, string effectiveSystem, string model, string effort)
    {
        lock (ProcGate)
        {
            bool fresh = Environment.TickCount64 - sessionLastUsedTick < SessionIdleTimeoutMs;
            if (proc != null && !proc.HasExited && fresh && sessionTurns < MaxSessionTurns &&
                sessionModel == model && sessionEffort == effort && lastSystem == effectiveSystem)
            {
                sessionTurns++;
                sessionLastUsedTick = Environment.TickCount64;
                return true;
            }
            KillLocked();
            string workdir = Path.Combine(Path.GetTempPath(), "feather-agy-ro");
            Directory.CreateDirectory(workdir);
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = BuildArgs(model, effort),
                WorkingDirectory = workdir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            psi.Environment.Clear();
            foreach (var kv in BuildChildEnv()) psi.Environment[kv.Key] = kv.Value;

            var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start agy.exe");
            JobObject.Assign(p);
            p.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    Program.Log("[agy] " + Clip(e.Data, 160));
            };
            p.BeginErrorReadLine();
            proc = p;
            stdin = p.StandardInput;
            stdout = p.StandardOutput;
            sessionModel = model;
            sessionEffort = effort;
            lastSystem = effectiveSystem;
            sentSystemHeader = false;
            sessionTurns = 1;
            sessionLastUsedTick = Environment.TickCount64;
            return false;
        }
    }

    static void KillLocked()
    {
        try { stdin?.Dispose(); } catch { }
        try { stdout?.Dispose(); } catch { }
        try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        try { proc?.Dispose(); } catch { }
        stdin = null;
        stdout = null;
        proc = null;
        sessionModel = "";
        sessionEffort = "";
        lastSystem = "";
        sentSystemHeader = false;
        sessionTurns = 0;
        sessionLastUsedTick = 0;
    }

    static string Clip(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..Math.Max(0, max - 1)] + "…");
}
