using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Opt-in planner backed by the user's already-installed, signed-in official Claude Code CLI
/// (`claude -p --input-format stream-json --output-format stream-json`).
/// Never reads, copies, extracts, or proxies OAuth tokens.
/// Locks the subprocess down read-only (--tools "" --strict-mcp-config) with an allowlisted
/// child environment (stripping API keys). Enabled only when FEATHER_CLAUDE=1.
/// </summary>
internal static class ClaudeClient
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
    static string sessionSystem = "";
    static string sessionModel = "";
    static string sessionEffort = "";
    static int sessionTurns;
    static long sessionLastUsedTick;
    static long cooldownUntil;

    internal static bool IsEnabled => Environment.GetEnvironmentVariable("FEATHER_CLAUDE") == "1";
    internal static string ActiveModel
    {
        get
        {
            string m = (Environment.GetEnvironmentVariable("FEATHER_CLAUDE_MODEL") ?? "").Trim();
            return m.Length > 0 ? m : "haiku";
        }
    }
    internal static string Effort
    {
        get
        {
            string e = (Environment.GetEnvironmentVariable("FEATHER_CLAUDE_EFFORT") ?? "").Trim().ToLowerInvariant();
            return e.Length > 0 ? e : "low";
        }
    }

    internal static string FindClaudeExe()
    {
        string explicitBin = (Environment.GetEnvironmentVariable("FEATHER_CLAUDE_BIN") ?? "").Trim();
        if (explicitBin.Length > 0)
            return Path.IsPathRooted(explicitBin) && File.Exists(explicitBin) ? explicitBin : null;

        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "claude", "claude.exe"),
        ];
        foreach (string c in candidates)
            if (File.Exists(c)) return c;

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = dir.Trim();
            if (!Path.IsPathRooted(trimmed)) continue;
            string hit = Path.Combine(trimmed, "claude.exe");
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

    internal static string BuildArgs(string effectiveSystem, string model, string effort)
    {
        var sb = new StringBuilder();
        sb.Append("-p --input-format stream-json --output-format stream-json --verbose --include-partial-messages ");
        sb.Append("--tools \"\" --strict-mcp-config ");
        if (!string.IsNullOrWhiteSpace(model)) sb.Append("--model ").Append(QuoteArg(model)).Append(' ');
        if (!string.IsNullOrWhiteSpace(effort) && effort != "default") sb.Append("--effort ").Append(QuoteArg(effort)).Append(' ');
        sb.Append("--system-prompt ").Append(QuoteArg(effectiveSystem));
        return sb.ToString();
    }

    static string QuoteArg(string value)
    {
        string s = (value ?? "").Replace("\r", " ").Replace("\n", " ");
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        int backslashes = 0;
        foreach (char ch in s)
        {
            if (ch == '\\') { backslashes++; continue; }
            if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                sb.Append(ch);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    internal static string BuildUserMessageJson(string user, byte[] jpeg)
    {
        var content = new List<object>();
        if (jpeg != null && jpeg.Length > 0)
        {
            content.Add(new Dictionary<string, object>
            {
                ["type"] = "image",
                ["source"] = new Dictionary<string, object>
                {
                    ["type"] = "base64",
                    ["media_type"] = "image/jpeg",
                    ["data"] = Convert.ToBase64String(jpeg)
                }
            });
        }
        content.Add(new Dictionary<string, object> { ["type"] = "text", ["text"] = user ?? "" });
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "user",
            ["message"] = new Dictionary<string, object> { ["role"] = "user", ["content"] = content }
        });
    }

    internal static bool TryParseEvent(string jsonLine, out string textDelta, out bool isResult, out bool isError, out string resultText)
    {
        textDelta = null;
        isResult = false;
        isError = false;
        resultText = "";
        if (string.IsNullOrWhiteSpace(jsonLine)) return false;
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var tEl)) return false;
            string typ = tEl.GetString() ?? "";
            if (typ == "stream_event" && root.TryGetProperty("event", out var ev) && ev.ValueKind == JsonValueKind.Object &&
                ev.TryGetProperty("type", out var et) && et.GetString() == "content_block_delta" &&
                ev.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.Object &&
                d.TryGetProperty("type", out var dt) && dt.GetString() == "text_delta" &&
                d.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String)
            {
                textDelta = tx.GetString();
                return true;
            }
            if (typ == "result")
            {
                isResult = true;
                isError = root.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.String)
                    resultText = res.GetString() ?? "";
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

    internal static void Shutdown()
    {
        bool got = TurnGate.Wait(1500);
        try { ResetSession(); }
        finally { if (got) TurnGate.Release(); }
    }

    internal static Task PrewarmAsync(CancellationToken ct = default)
    {
        if (!IsEnabled) return Task.CompletedTask;
        return Task.Run(() =>
        {
            try
            {
                string exe = FindClaudeExe();
                if (exe != null) Program.Log($"claude planner ready (model={ActiveModel}, effort={Effort}, exe={exe})");
            }
            catch { }
        }, ct);
    }

    internal static async Task<(string text, double ms)> TryChatAsync(string system, string user, byte[] jpeg, CancellationToken ct, bool jsonFormat = true, Action<string> onDelta = null)
    {
        if (!IsEnabled || Environment.TickCount64 < Interlocked.Read(ref cooldownUntil))
            return ("", 0);

        string exe = FindClaudeExe();
        if (exe == null)
        {
            Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 30_000);
            return ("", 0);
        }

        string effectiveSystem = jsonFormat
            ? system + "\nYou have no tools enabled. Reply directly with ONLY the requested single-line JSON object."
            : system + "\nYou have no tools enabled. Reply directly in plain natural English.";
        string model = ActiveModel;
        string effort = Effort;

        bool acquired = false;
        var sw = Stopwatch.StartNew();
        var sb = new StringBuilder();
        double ttftMs = -1;
        try
        {
            acquired = await TurnGate.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if (!acquired) return ("", 0);

            sw.Restart();
            bool reused = EnsureProcess(exe, effectiveSystem, model, effort);
            string payload = BuildUserMessageJson(user, jpeg);
            StreamWriter w;
            StreamReader r;
            lock (ProcGate)
            {
                w = stdin;
                r = stdout;
            }
            if (w == null || r == null) return ("", 0);

            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadlineCts.CancelAfter(TimeSpan.FromSeconds(30));

            await w.WriteLineAsync(payload.AsMemory(), deadlineCts.Token).ConfigureAwait(false);
            await w.FlushAsync(deadlineCts.Token).ConfigureAwait(false);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (deadlineCts.IsCancellationRequested) break;
                string line = await r.ReadLineAsync(deadlineCts.Token).ConfigureAwait(false);
                if (line == null)
                {
                    ResetSession();
                    Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 10_000);
                    return ("", 0);
                }
                if (!TryParseEvent(line, out string delta, out bool isResult, out bool isError, out string resText))
                    continue;
                if (!string.IsNullOrEmpty(delta))
                {
                    if (ttftMs < 0) ttftMs = sw.Elapsed.TotalMilliseconds;
                    sb.Append(delta);
                    EmitDelta(onDelta, delta);
                }
                if (isResult)
                {
                    if (isError)
                    {
                        ResetSession();
                        if (resText.Contains("authenticate", StringComparison.OrdinalIgnoreCase) ||
                            resText.Contains("login", StringComparison.OrdinalIgnoreCase))
                        {
                            Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 60_000);
                            Program.Log("claude planner auth needed (run `claude auth login`): " + Clip(resText, 160));
                        }
                        else
                        {
                            long cd = (resText.Contains("rate", StringComparison.OrdinalIgnoreCase) ||
                                       resText.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
                                       resText.Contains("429", StringComparison.OrdinalIgnoreCase) ||
                                       resText.Contains("overload", StringComparison.OrdinalIgnoreCase)) ? 15_000 : 10_000;
                            Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + cd);
                            Program.Log("claude planner error: " + Clip(resText, 180));
                        }
                        return ("", 0);
                    }
                    string answer = sb.Length > 0 ? sb.ToString().Trim() : (resText ?? "").Trim();
                    double ms = sw.Elapsed.TotalMilliseconds;
                    lock (ProcGate) sessionLastUsedTick = Environment.TickCount64;
                    Program.Log($"claude planner ({model}, effort={effort}, ttft={(ttftMs >= 0 ? $"{ttftMs:0}" : "?")} total={ms:0} ms{(reused ? " reused" : "")})");
                    return (answer, ms);
                }
            }
            ResetSession();
            return ("", 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Only tear down the CLI process if this turn actually owned it; a waiter canceled
            // before acquiring TurnGate must not kill another turn's in-flight subprocess.
            if (acquired) ResetSession();
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (acquired) ResetSession();
            string partial = sb.ToString().Trim();
            if (partial.Length > 0)
            {
                Program.Log($"claude planner timeout partial ({model}, chars={partial.Length}, total={sw.Elapsed.TotalMilliseconds:0} ms)");
                return (partial, sw.Elapsed.TotalMilliseconds);
            }
            Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 5_000);
            Program.Log("claude planner timeout");
            return ("", 0);
        }
        catch (Exception ex)
        {
            if (acquired) ResetSession();
            string partial = sb.ToString().Trim();
            if (partial.Length > 0)
            {
                Program.Log("claude planner partial after error: " + ex.Message);
                return (partial, sw.Elapsed.TotalMilliseconds);
            }
            Interlocked.Exchange(ref cooldownUntil, Environment.TickCount64 + 10_000);
            Program.Log("claude planner fallback: " + ex.Message);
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
                sessionSystem == effectiveSystem && sessionModel == model && sessionEffort == effort)
            {
                sessionTurns++;
                sessionLastUsedTick = Environment.TickCount64;
                return true;
            }
            KillLocked();
            string workdir = Path.Combine(Path.GetTempPath(), "feather-claude-ro");
            Directory.CreateDirectory(workdir);
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = BuildArgs(effectiveSystem, model, effort),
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

            var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start claude.exe");
            try { JobObject.Assign(p); }
            catch (Exception ex)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                try { p.Dispose(); } catch { }
                throw new InvalidOperationException("Failed to attach claude.exe to job object: " + ex.Message, ex);
            }
            proc = p;
            p.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    Program.Log("[claude] " + Clip(PrivacyRedactor.RedactText(e.Data), 160));
            };
            p.BeginErrorReadLine();
            stdin = p.StandardInput;
            stdout = p.StandardOutput;
            sessionSystem = effectiveSystem;
            sessionModel = model;
            sessionEffort = effort;
            sessionTurns = 1;
            sessionLastUsedTick = Environment.TickCount64;
            return false;
        }
    }

    static void KillLocked()
    {
        try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        try { stdin?.Dispose(); } catch { }
        try { stdout?.Dispose(); } catch { }
        try { proc?.Dispose(); } catch { }
        stdin = null;
        stdout = null;
        proc = null;
        sessionSystem = "";
        sessionModel = "";
        sessionEffort = "";
        sessionTurns = 0;
        sessionLastUsedTick = 0;
    }

    static void EmitDelta(Action<string> onDelta, string delta)
    {
        if (onDelta == null || string.IsNullOrEmpty(delta)) return;
        try { onDelta(delta); } catch { }
    }

    static string Clip(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..Math.Max(0, max - 1)] + "…");
}
