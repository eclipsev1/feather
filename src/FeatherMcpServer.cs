// Adapted from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/MCP/JarvisMcpServer.cs).
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Zero-dependency stdio JSON-RPC 2.0 MCP server (launch with `Feather.exe --mcp`).
/// Exposes PrivacyAppPolicy- and IsHighRisk-gated Windows desktop eyes/hands to any MCP client.
/// </summary>
internal static class FeatherMcpServer
{
    public const string ProtocolVersion = "2024-11-05";
    const int MaxLineChars = 1_048_576;
    const int MaxTypeChars = 4000;
    const int MaxHotkeyChars = 64;
    const int MaxTargetChars = 512;
    const int MaxGoalChars = 2000;
    const int MaxTokenChars = 512;
    const string VerbTokenEnv = "FEATHER_MCP_TOKEN";
    static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(10);
    static readonly object VerbTaskGate = new();
    static CancellationTokenSource activeVerbTaskCts;
    static readonly Regex VerbDestructiveGoalRx = new(
        @"\b(?:delete|remove|erase|wipe|format|shutdown|restart|reboot|log\s*off|uninstall|install|purchase|buy|pay|checkout|order|send|post|publish|submit|share|upload|kill|terminate|close|run\s+command|open\s+(?:terminal|cmd|powershell|pwsh))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly SemaphoreSlim ToolSlots = new(4, 4);
    const string TooLongSentinel = "\u0000__FEATHER_LINE_TOO_LONG__";

    static readonly Regex UnsafeSchemeRx = new(
        @"^(?:file|cmd|powershell|pwsh|wscript|cscript|mshta|rundll32|regsvr32|certutil|bitsadmin|ms-msdt|ms-cxh|ms-appinstaller|search-ms|shell|javascript|vbscript|jscript|data|blob|ftp|smb|ldap):",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex UnsafeExtRx = new(
        @"\.(?:com|bat|cmd|ps1|psm1|psd1|vbs|vbe|js|jse|hta|scr|wsf|wsh|lnk|url|msi|msp|pif|cpl|msc|reg|inf|jar|py|pyw|sh|appref-ms)(?:[""'\s.]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex UnsafeBasenameRx = new(
        @"^(?:cmd|powershell|powershell_ise|pwsh|wscript|cscript|mshta|rundll32|regsvr32|certutil|bitsadmin|bash|sh|wsl|wt|explorer|regedit|reg|taskmgr|taskkill|cmdkey|mmc|msconfig|schtasks|netsh|icacls|takeown|attrib|forfiles|python|pythonw|py|node|java|javaw|ruby|perl|php|lua|deno|bun|npm|npx|yarn|pnpm|pip|msiexec|installutil|csc|msbuild|dotnet|curl|wget|wmic|cmstp|regasm|regsvcs|pcalua|ftp|tftp|sc|net|net1|diskpart|format|vssadmin|bcdedit|cipher|wevtutil|gpupdate|gpresult|klist|runas)(?:\.\w+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    // Display names of built-in administrative/security tools that must not be launched by name over MCP.
    static readonly Regex UnsafeDisplayNameRx = new(
        @"^(?:registry\s+editor|regedit|task\s+manager|taskmgr|command\s+prompt|cmd|windows\s+powershell|powershell|powershell\s+ise|pwsh|windows\s+terminal|terminal|wt|system\s+configuration|msconfig|group\s+policy(?:\s+editor)?|gpedit|computer\s+management|event\s+vwr|event\s+viewer|resource\s+monitor|resmon|performance\s+monitor|perfmon|disk\s+management|diskmgmt|device\s+manager|devmgmt|system\s+information|msinfo32)(?:\s+(?:app|application))?(?:\s*\([^)]*\))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static async Task<int> RunAsync(CancellationToken ct = default)
    {
        try
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        catch { }
        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var lineReader = new BoundedLineReader(reader, MaxLineChars);

        while (!ct.IsCancellationRequested)
        {
            string line = await lineReader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (ReferenceEquals(line, TooLongSentinel))
            {
                string tooLong = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = (object)null, error = new { code = -32600, message = "Request too large." } });
                await writer.WriteLineAsync(tooLong).ConfigureAwait(false);
                continue;
            }
            if (string.IsNullOrWhiteSpace(line)) continue;
            string reply = await HandleLineAsync(line, ct).ConfigureAwait(false);
            if (reply != null)
                await writer.WriteLineAsync(reply).ConfigureAwait(false);
        }
        return 0;
    }

    // Reads one line without ever buffering more than maxChars; extra bytes until the newline are discarded.
    sealed class BoundedLineReader
    {
        readonly TextReader _reader;
        readonly int _maxChars;
        readonly char[] _buffer = new char[4096];
        int _pos, _len;

        internal BoundedLineReader(TextReader reader, int maxChars)
        {
            _reader = reader;
            _maxChars = maxChars;
        }

        internal async Task<string> ReadLineAsync(CancellationToken ct)
        {
            var sb = new StringBuilder(256);
            bool tooLong = false;
            while (true)
            {
                if (_pos >= _len)
                {
                    _len = await _reader.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct).ConfigureAwait(false);
                    _pos = 0;
                    if (_len <= 0)
                    {
                        if (tooLong) return TooLongSentinel;
                        return sb.Length == 0 ? null : sb.ToString();
                    }
                }
                int nl = Array.IndexOf(_buffer, '\n', _pos, _len - _pos);
                int end = nl >= 0 ? nl : _len;
                if (!tooLong)
                {
                    int available = end - _pos;
                    int take = Math.Min(available, _maxChars - sb.Length);
                    if (take > 0) sb.Append(_buffer, _pos, take);
                    if (available > take) { tooLong = true; sb.Clear(); }
                }
                if (nl >= 0)
                {
                    _pos = nl + 1;
                    if (!tooLong && sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                    return tooLong ? TooLongSentinel : sb.ToString();
                }
                _pos = _len;
            }
        }
    }

    internal static string InvalidRequestReply()
    {
        return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = (object)null, error = new { code = -32600, message = "Invalid Request." } });
    }

    internal static async Task<string> HandleLineAsync(string line, CancellationToken ct = default)
    {
        if (line == null || line.Length > MaxLineChars)
            return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = (object)null, error = new { code = -32600, message = "Request too large." } });

        object idVal = null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = (object)null, error = new { code = -32600, message = "Invalid Request." } });
            string method = root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
            if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind == JsonValueKind.Undefined)
                return null; // notification
            idVal = idEl.Clone();
            if (method.Length > 64)
                return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = idVal, error = new { code = -32601, message = "Method not found: " + SafeUntrustedText(method, 128) } });

            switch (method)
            {
                case "initialize":
                    return JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = idVal,
                        result = new
                        {
                            protocolVersion = ProtocolVersion,
                            capabilities = new { tools = new { } },
                            serverInfo = new { name = "feather-windows", version = "1.0.0" },
                        },
                    });
                case "ping":
                    return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = idVal, result = new { } });
                case "tools/list":
                    return JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = idVal,
                        result = new
                        {
                            tools = new object[]
                            {
                                new { name = "feather_observe", description = "Return active window title, process, and visible UI labels (blocked on privacy-shielded apps).", inputSchema = new { type = "object", properties = new { } } },
                                new { name = "feather_click", description = "Click a screen point (x, y) in virtual-screen pixels.", inputSchema = new { type = "object", required = new[] { "x", "y" }, properties = new { x = new { type = "integer" }, y = new { type = "integer" }, @double = new { type = "boolean" } } } },
                                new { name = "feather_type", description = "Type text into the focused window (respects privacy shield).", inputSchema = new { type = "object", required = new[] { "text" }, properties = new { text = new { type = "string" } } } },
                                new { name = "feather_hotkey", description = "Press a keyboard chord (e.g. ctrl+l, enter, esc).", inputSchema = new { type = "object", required = new[] { "key" }, properties = new { key = new { type = "string" } } } },
                                new { name = "feather_scroll", description = "Scroll vertically (positive=up, negative=down).", inputSchema = new { type = "object", required = new[] { "delta" }, properties = new { delta = new { type = "integer" } } } },
                                new { name = "feather_open_app", description = "Open a Windows app or safe URL by name.", inputSchema = new { type = "object", required = new[] { "target" }, properties = new { target = new { type = "string" } } } },
                                new { name = "feather_focus_window", description = "Focus an existing visible desktop window by title or app name (blocked for Feather's own windows and privacy-shielded apps).", inputSchema = new { type = "object", required = new[] { "query" }, properties = new { query = new { type = "string" } } } },
                                new { name = "feather_look", description = "Read-only high-level look: returns active window title, process, and visible UI labels. Opt-in: requires FEATHER_MCP_TOKEN in the server environment and a matching token argument; requires screen consent and respects Privacy Shield.", inputSchema = new { type = "object", additionalProperties = false, required = new[] { "token" }, properties = new { token = new { type = "string", description = "Must match the FEATHER_MCP_TOKEN server environment value." } } } },
                                new { name = "feather_act", description = "Validated high-level action dispatcher (click, type, hotkey, scroll, open, focus). Opt-in token-gated; applies the same Privacy Shield, shell, URL/executable, hotkey, and high-risk text checks as the underlying tools.", inputSchema = new { type = "object", additionalProperties = false, required = new[] { "token", "action" }, properties = new { token = new { type = "string", description = "Must match the FEATHER_MCP_TOKEN server environment value." }, action = new { type = "string", @enum = new[] { "click", "type", "hotkey", "scroll", "open", "focus" } }, x = new { type = "integer" }, y = new { type = "integer" }, @double = new { type = "boolean" }, text = new { type = "string" }, key = new { type = "string" }, delta = new { type = "integer" }, target = new { type = "string" }, query = new { type = "string" } } } },
                                new { name = "feather_check", description = "Read-only high-level status check: reports screen consent, dry-run, foreground privacy status, whether an MCP task is running, and optionally validates a target without acting. Opt-in token-gated.", inputSchema = new { type = "object", additionalProperties = false, required = new[] { "token" }, properties = new { token = new { type = "string", description = "Must match the FEATHER_MCP_TOKEN server environment value." }, target = new { type = "string", description = "Optional target to validate read-only (URL, app name, or window query)." } } } },
                                new { name = "feather_task", description = "Run a natural-language desktop task through the safe AgentLoop. Opt-in token-gated; requires screen consent, rejects secrets and privacy-shielded/shell foregrounds, and requires confirm=true for high-risk goals. Use feather_stop to cancel.", inputSchema = new { type = "object", additionalProperties = false, required = new[] { "token", "goal" }, properties = new { token = new { type = "string", description = "Must match the FEATHER_MCP_TOKEN server environment value." }, goal = new { type = "string" }, fast = new { type = "boolean" }, confirm = new { type = "boolean", description = "Must be true for destructive or high-risk goals." } } } },
                                new { name = "feather_stop", description = "Stop the active MCP task and deny any pending high-risk approval. Opt-in token-gated; remains available while a privacy-shielded app is focused.", inputSchema = new { type = "object", additionalProperties = false, required = new[] { "token" }, properties = new { token = new { type = "string", description = "Must match the FEATHER_MCP_TOKEN server environment value." } } } },
                            },
                        },
                    });
                case "tools/call":
                    var p = root.TryGetProperty("params", out var pr) ? pr : default;
                    string toolName = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("name", out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() ?? "" : "";
                    toolName = SafeUntrustedText(toolName, 128);
                    var args = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("arguments", out var ag) ? ag : default;
                    var (ok, text) = await CallToolAsync(toolName, args, ct).ConfigureAwait(false);
                    return JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = idVal,
                        result = new { isError = !ok, content = new[] { new { type = "text", text } } },
                    });
                default:
                    return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = idVal, error = new { code = -32601, message = "Method not found: " + SafeUntrustedText(method, 128) } });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (JsonException ex)
        {
            Program.Log("mcp json error: " + ex.Message);
            return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = idVal, error = new { code = -32700, message = "Invalid JSON." } });
        }
        catch (Exception ex)
        {
            Program.Log("mcp request error: " + ex.Message);
            return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = idVal, error = new { code = -32603, message = "Internal error." } });
        }
    }

    static bool TryGetInt(JsonElement args, string name, out int value)
    {
        value = 0;
        return args.ValueKind == JsonValueKind.Object &&
               args.TryGetProperty(name, out var el) &&
               el.ValueKind == JsonValueKind.Number &&
               el.TryGetInt32(out value);
    }

    static bool TryGetString(JsonElement args, string name, out string value)
    {
        value = null;
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty(name, out var el) ||
            el.ValueKind != JsonValueKind.String)
            return false;
        value = el.GetString() ?? "";
        return true;
    }

    static bool TryGetOptionalBool(JsonElement args, string name, out bool value, out bool present)
    {
        value = false;
        present = false;
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var el)) return true;
        present = true;
        if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
        return false;
    }

    static bool HasOnlyAllowedKeys(JsonElement args, params string[] allowed)
    {
        if (args.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in args.EnumerateObject())
        {
            bool ok = false;
            for (int i = 0; i < allowed.Length; i++)
                if (string.Equals(prop.Name, allowed[i], StringComparison.Ordinal)) { ok = true; break; }
            if (!ok) return false;
        }
        return true;
    }

    static bool TryAuthorizeVerb(JsonElement args, out string error)
    {
        error = "";
        string configured = Environment.GetEnvironmentVariable(VerbTokenEnv);
        if (string.IsNullOrWhiteSpace(configured))
        {
            error = "High-level MCP verbs are disabled. Set " + VerbTokenEnv + " to enable them.";
            return false;
        }
        configured = configured.Trim();
        if (configured.Length > MaxTokenChars)
        {
            error = "Configured MCP token is too long.";
            return false;
        }
        if (!TryGetString(args, "token", out string token) || token.Length == 0 || token.Length > MaxTokenChars)
        {
            error = "Missing or invalid token parameter.";
            return false;
        }
        // Compare fixed-size digests so neither content nor length leaks through timing.
        byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
        byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, providedHash))
        {
            error = "Invalid token.";
            return false;
        }
        return true;
    }

    static bool IsUnsafeInvisibleCategory(UnicodeCategory cat) =>
        cat == UnicodeCategory.Format || cat == UnicodeCategory.LineSeparator || cat == UnicodeCategory.ParagraphSeparator;

    static bool HasControlOrFormatChar(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsControl(c)) return true;
            if (c >= 0x00AD)
            {
                if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    if (IsUnsafeInvisibleCategory(CharUnicodeInfo.GetUnicodeCategory(s, i))) return true;
                    i++;
                }
                else if (IsUnsafeInvisibleCategory(CharUnicodeInfo.GetUnicodeCategory(c))) return true;
            }
        }
        return false;
    }

    // Typed text may legitimately contain newlines/tabs, but no other control or invisible format characters.
    static bool HasUnsafeTypedChar(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c is '\r' or '\n' or '\t') continue;
            if (char.IsControl(c)) return true;
            if (c >= 0x00AD)
            {
                if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    if (IsUnsafeInvisibleCategory(CharUnicodeInfo.GetUnicodeCategory(s, i))) return true;
                    i++;
                }
                else if (IsUnsafeInvisibleCategory(CharUnicodeInfo.GetUnicodeCategory(c))) return true;
            }
        }
        return false;
    }

    static bool IsSafeHotkey(string key)
    {
        if (key.Length == 0 || key.Length > MaxHotkeyChars) return false;
        bool ctrl = false, alt = false, esc = false, f4 = false, del = false;
        foreach (string part in key.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("win", StringComparison.OrdinalIgnoreCase) || part.Equals("windows", StringComparison.OrdinalIgnoreCase))
                return false;
            if (part.Equals("ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("control", StringComparison.OrdinalIgnoreCase)) ctrl = true;
            else if (part.Equals("alt", StringComparison.OrdinalIgnoreCase)) alt = true;
            else if (part.Equals("esc", StringComparison.OrdinalIgnoreCase) || part.Equals("escape", StringComparison.OrdinalIgnoreCase)) esc = true;
            else if (part.Equals("f4", StringComparison.OrdinalIgnoreCase)) f4 = true;
            else if (part.Equals("delete", StringComparison.OrdinalIgnoreCase) || part.Equals("del", StringComparison.OrdinalIgnoreCase)) del = true;
        }
        if (alt && f4) return false; // never close/kill the foreground app over MCP
        if (esc && (ctrl || alt)) return false; // never open Task Manager or other secure-attention style combos
        if (ctrl && alt && del) return false;
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (char.IsAsciiLetterOrDigit(c)) continue;
            if (c is '+' or '-' or ' ' or ',' or '_' or '/') continue;
            return false;
        }
        return true;
    }

    static bool IsHttpTarget(string target) =>
        target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    static bool IsUnsafeTarget(string target)
    {
        target = (target ?? "").Trim();
        if (target.Length == 0 || target.Length > MaxTargetChars) return true;
        if (HasControlOrFormatChar(target)) return true;
        // Web URLs are opened by the default browser, never executed locally: validate them as navigation URLs only.
        if (IsHttpTarget(target))
        {
            if (target.IndexOfAny(['"', '\'', '`', '<', '>']) >= 0) return true;
            return !BrowserUrlHelpers.IsSafeNavigationUrl(target);
        }
        if (target.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        if (target.IndexOfAny([';', '|', '&', '"', '\'', '`', '<', '>', '^']) >= 0) return true;
        if (target.Contains("..", StringComparison.Ordinal)) return true;
        if (target.IndexOf('\\') >= 0 || target.IndexOf('/') >= 0) return true;
        if (target.Length >= 2 && char.IsAsciiLetter(target[0]) && target[1] == ':') return true;
        if (target.IndexOf(':') >= 0) return true;
        if (target.IndexOf('%') >= 0) return true;
        if (target is "." or "..") return true;
        if (UnsafeSchemeRx.IsMatch(target) || UnsafeExtRx.IsMatch(target) || UnsafeBasenameRx.IsMatch(target) || UnsafeDisplayNameRx.IsMatch(target)) return true;
        int space = target.IndexOf(' ');
        if (space > 0 && (UnsafeBasenameRx.IsMatch(target[..space]) || UnsafeDisplayNameRx.IsMatch(target[..space]))) return true;
        try { if (File.Exists(target) || Directory.Exists(target)) return true; } catch { }
        return false;
    }

    static string ClipText(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Length <= max) return s;
        int cut = max;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    static string SafeUntrustedText(string value, int max)
    {
        string redacted = PrivacyRedactor.RedactText(value ?? "");
        string sanitized = PrivacyRedactor.SanitizeUntrustedScreenData(redacted);
        return ClipText(sanitized, max);
    }

    static string WrapUntrustedScreenData(string payload)
    {
        string tag = "untrusted_screen_data_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        string body = PrivacyRedactor.SanitizeUntrustedScreenData(payload ?? "");
        body = body.Replace("<" + tag + ">", "", StringComparison.Ordinal)
                   .Replace("</" + tag + ">", "", StringComparison.Ordinal);
        return "trust: untrusted_screen_data\n<" + tag + ">\n" + body + "\n</" + tag + ">";
    }

    static bool IsForegroundPrivacyBlocked(out string proc)
    {
        return PrivacyAppPolicy.IsWindowSensitive(Actions.ForegroundWindow(), out proc);
    }

    static bool IsShellProcess(string proc)
    {
        string p = PrivacyAppPolicy.NormalizeProcessName(proc);
        return p is "cmd" or "powershell" or "powershell_ise" or "pwsh" or "windowsterminal" or "wt" or "conhost" or "openconsole"
            or "bash" or "wsl" or "mintty" or "putty" or "ssh" or "telnet" or "ftp"
            or "python" or "py" or "node" or "irb" or "php" or "lua" or "rscript" or "deno" or "bun" or "gdb"
            or "wscript" or "cscript" or "mshta" or "conemu" or "conemu64" or "cmder" or "wezterm" or "alacritty";
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT pt);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    static async Task<(bool ok, string text)> CallToolAsync(string name, JsonElement args, CancellationToken ct)
    {
        JsonElement safeArgs = args.ValueKind == JsonValueKind.Object ? args.Clone() : default;
        if (!ToolSlots.Wait(0))
            return (false, "Server busy: a previous tool call is still running.");
        CancellationTokenSource timeoutCts;
        try
        {
            timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ToolTimeout);
        }
        catch
        {
            ToolSlots.Release();
            throw;
        }
        CancellationToken callCt = timeoutCts.Token;
        Task<(bool ok, string text)> task;
        try
        {
            task = Task.Run(async () =>
            {
                try { return await ExecuteToolAsync(name, safeArgs, callCt, ct).ConfigureAwait(false); }
                finally { ToolSlots.Release(); }
            }, CancellationToken.None);
        }
        catch
        {
            ToolSlots.Release();
            timeoutCts.Dispose();
            throw;
        }
        // Dispose the linked source only once the worker (which may still be finishing after a timeout) is done.
        _ = task.ContinueWith(t => { _ = t.Exception; timeoutCts.Dispose(); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            return await task.WaitAsync(ToolTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { timeoutCts.Cancel(); } catch { }
            return (false, $"Tool '{name}' timed out after {(int)ToolTimeout.TotalSeconds}s.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, $"Tool '{name}' timed out after {(int)ToolTimeout.TotalSeconds}s.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Program.Log($"mcp tool '{name}' failed: {ex.Message}");
            return (false, $"Tool '{name}' failed.");
        }
    }

    static async Task<(bool ok, string text)> ExecuteToolAsync(string name, JsonElement args, CancellationToken callCt, CancellationToken outerCt)
    {
        try
        {
            IntPtr fg = Actions.ForegroundWindow();
            string proc = "";
            // Window management and stop tools may run while a shielded app is focused; they never read its contents.
            // feather_act delegates each concrete action to the underlying tool, which re-checks Privacy Shield itself.
            bool windowSafeTool = name is "feather_open_app" or "feather_focus_window" or "feather_stop" or "feather_act" or "feather_check";
            if (!windowSafeTool && PrivacyAppPolicy.IsWindowSensitive(fg, out proc))
                return (false, "Blocked by Privacy Shield on active app: " + (proc.Length != 0 ? proc : "unknown"));
            if ((name is "feather_observe" or "feather_look") && IsShellProcess(proc))
                return (false, "Blocked high-risk observation of a command shell.");

            switch (name)
            {
                case "feather_observe":
                    string title = SafeUntrustedText(Actions.WindowTitle(fg), 2000);
                    string safeProc = SafeUntrustedText(proc, 128);
                    var els = await UiaBridge.ListAsync(fg, 30, callCt).ConfigureAwait(false) ?? [];
                    var lines = els.Select((e, i) => $"[{i + 1}] {SafeUntrustedText(e.Type, 64)} \"{SafeUntrustedText(e.Name, 2000)}\" @({e.X + e.W / 2},{e.Y + e.H / 2})");
                    string observePayload = $"Window: \"{title}\" ({safeProc})\n" + string.Join('\n', lines);
                    return (true, WrapUntrustedScreenData(observePayload));
                case "feather_click":
                    if (!TryGetInt(args, "x", out int x) || !TryGetInt(args, "y", out int y))
                        return (false, "Missing or invalid integer parameters x, y.");
                    if (!SystemInformation.VirtualScreen.Contains(x, y))
                        return (false, $"Point ({x},{y}) is outside the virtual screen.");
                    IntPtr hitHwnd = WindowFromPoint(new POINT { X = x, Y = y });
                    if (hitHwnd != IntPtr.Zero)
                    {
                        IntPtr hitRoot = GetAncestor(hitHwnd, 2); // GA_ROOT
                        IntPtr hitWindow = hitRoot != IntPtr.Zero ? hitRoot : hitHwnd;
                        GetWindowThreadProcessId(hitWindow, out uint hitPid);
                        if (hitPid == (uint)Environment.ProcessId)
                            return (false, "Blocked: point is on Feather's own interface.");
                        if (PrivacyAppPolicy.IsWindowSensitive(hitWindow, out string hitProc))
                            return (false, "Blocked by Privacy Shield on target window: " + (hitProc.Length != 0 ? hitProc : "unknown"));
                    }
                    if (IsForegroundPrivacyBlocked(out string clickFg))
                        return (false, "Blocked by Privacy Shield on active app: " + (clickFg.Length != 0 ? clickFg : "unknown"));
                    bool dbl = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("double", out var db) && db.ValueKind == JsonValueKind.True;
                    Actions.ClickAt(x, y, false, dbl ? 2 : 1, callCt);
                    return (true, $"Clicked ({x},{y}).");
                case "feather_type":
                    if (!TryGetString(args, "text", out string text))
                        return (false, "Missing or invalid string parameter text.");
                    if (text.Length > MaxTypeChars)
                        return (false, $"Text exceeds max length ({MaxTypeChars}).");
                    if (HasUnsafeTypedChar(text)) return (false, "Blocked unsafe control or format characters in text.");
                    if (UiaBridge.IsHighRisk(text)) return (false, "Blocked high-risk text.");
                    if (IsForegroundPrivacyBlocked(out string typeFg))
                        return (false, "Blocked by Privacy Shield on active app: " + (typeFg.Length != 0 ? typeFg : "unknown"));
                    if (IsShellProcess(typeFg)) return (false, "Blocked high-risk typing into a command shell.");
                    Actions.TypeText(text, 0, callCt);
                    return (true, "Typed text.");
                case "feather_hotkey":
                    if (!TryGetString(args, "key", out string key))
                        return (false, "Missing or invalid string parameter key.");
                    key = key.Trim();
                    if (!IsSafeHotkey(key))
                        return (false, "Invalid hotkey.");
                    if (IsForegroundPrivacyBlocked(out string keyFg))
                        return (false, "Blocked by Privacy Shield on active app: " + (keyFg.Length != 0 ? keyFg : "unknown"));
                    if (IsShellProcess(keyFg)) return (false, "Blocked high-risk hotkey in a command shell.");
                    return (Actions.PressKey(key, callCt), $"Pressed {key}.");
                case "feather_scroll":
                    if (!TryGetInt(args, "delta", out int delta))
                        return (false, "Missing or invalid integer parameter delta.");
                    if (IsForegroundPrivacyBlocked(out string scrollFg))
                        return (false, "Blocked by Privacy Shield on active app: " + (scrollFg.Length != 0 ? scrollFg : "unknown"));
                    var cursorAt = Actions.Cursor();
                    IntPtr wheelHwnd = WindowFromPoint(new POINT { X = cursorAt.X, Y = cursorAt.Y });
                    if (wheelHwnd != IntPtr.Zero)
                    {
                        IntPtr wheelRoot = GetAncestor(wheelHwnd, 2); // GA_ROOT
                        IntPtr wheelWindow = wheelRoot != IntPtr.Zero ? wheelRoot : wheelHwnd;
                        GetWindowThreadProcessId(wheelWindow, out uint wheelPid);
                        if (wheelPid == (uint)Environment.ProcessId)
                            return (false, "Blocked: cursor is on Feather's own interface.");
                        if (PrivacyAppPolicy.IsWindowSensitive(wheelWindow, out string wheelProc))
                            return (false, "Blocked by Privacy Shield on window under cursor: " + (wheelProc.Length != 0 ? wheelProc : "unknown"));
                    }
                    int clampedDelta = Math.Clamp(delta, -2400, 2400);
                    Actions.Scroll(clampedDelta, callCt);
                    return (true, $"Scrolled {clampedDelta}.");
                case "feather_open_app":
                    if (!TryGetString(args, "target", out string rawTarget))
                        return (false, "Missing or invalid string parameter target.");
                    rawTarget = rawTarget.Trim();
                    if (IsUnsafeTarget(rawTarget))
                        return (false, "Blocked unsafe target or URI scheme.");
                    string target = BrowserUrlHelpers.RepairMergedDomain(rawTarget);
                    if (IsUnsafeTarget(target))
                        return (false, "Blocked unsafe target or URI scheme.");
                    if (!IsHttpTarget(target) &&
                        (PrivacyAppPolicy.IsPrivacyBlocked(target, target) || PrivacyAppPolicy.IsSystemSecurityOrSelf(target)))
                        return (false, "Blocked by Privacy Shield on target app.");
                    callCt.ThrowIfCancellationRequested();
                    bool opened = Actions.OpenAppDynamic(target, out _);
                    string shownTarget = SafeUntrustedText(target, 200);
                    return (opened, opened ? $"Opened {shownTarget}." : $"Could not open {shownTarget}.");
                case "feather_focus_window":
                    if (!TryGetString(args, "query", out string focusQuery))
                        return (false, "Missing or invalid string parameter query.");
                    focusQuery = focusQuery.Trim();
                    if (focusQuery.Length < 2 || focusQuery.Length > 200 || HasControlOrFormatChar(focusQuery))
                        return (false, "Invalid window query.");
                    if (PrivacyAppPolicy.IsPrivacyBlocked(focusQuery, focusQuery) ||
                        PrivacyAppPolicy.IsSystemSecurityOrSelf(focusQuery) ||
                        IsShellProcess(focusQuery) || IsUnsafeTarget(focusQuery))
                        return (false, "Blocked by Privacy Shield on target app.");
                    if (PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow(), includeSelf: false))
                        return (false, "Blocked by Privacy Shield on active app.");
                    bool focused = Actions.FocusWindowByName(focusQuery);
                    if (focused && PrivacyAppPolicy.IsWindowSensitive(Actions.ForegroundWindow(), out string focusedProc))
                        return (false, "Blocked by Privacy Shield on target window: " + (focusedProc.Length != 0 ? focusedProc : "unknown"));
                    string shownQuery = SafeUntrustedText(focusQuery, 80);
                    return (focused, focused ? $"Focused window matching '{shownQuery}'." : $"No focusable visible window matched '{shownQuery}'.");
                case "feather_look":
                    if (!TryAuthorizeVerb(args, out string lookAuth)) return (false, lookAuth);
                    if (!HasOnlyAllowedKeys(args, "token")) return (false, "Unknown or unsupported parameter for feather_look.");
                    if (!ScreenConsent.IsAllowed) return (false, "Screen consent is required for feather_look.");
                    return await ExecuteToolAsync("feather_observe", default, callCt, outerCt).ConfigureAwait(false);
                case "feather_act":
                    if (!TryAuthorizeVerb(args, out string actAuth)) return (false, actAuth);
                    if (!HasOnlyAllowedKeys(args, "token", "action", "x", "y", "double", "text", "key", "delta", "target", "query"))
                        return (false, "Unknown or unsupported parameter for feather_act.");
                    if (!TryGetString(args, "action", out string actionName) || string.IsNullOrWhiteSpace(actionName))
                        return (false, "Missing or invalid string parameter action.");
                    string verbTool;
                    switch (actionName.Trim().ToLowerInvariant())
                    {
                        case "click": case "tap": verbTool = "feather_click"; break;
                        case "type": case "write": verbTool = "feather_type"; break;
                        case "hotkey": case "key": case "press": verbTool = "feather_hotkey"; break;
                        case "scroll": verbTool = "feather_scroll"; break;
                        case "open": case "open_app": verbTool = "feather_open_app"; break;
                        case "focus": case "focus_window": verbTool = "feather_focus_window"; break;
                        default: return (false, "Invalid action. Use click, type, hotkey, scroll, open, or focus.");
                    }
                    return await ExecuteToolAsync(verbTool, args, callCt, outerCt).ConfigureAwait(false);
                case "feather_check":
                    if (!TryAuthorizeVerb(args, out string checkAuth)) return (false, checkAuth);
                    if (!HasOnlyAllowedKeys(args, "token", "target")) return (false, "Unknown or unsupported parameter for feather_check.");
                    bool hasCheckTarget = false;
                    string checkTarget = "";
                    if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("target", out var checkTargetEl))
                    {
                        hasCheckTarget = true;
                        if (checkTargetEl.ValueKind != JsonValueKind.String)
                            return (false, "Invalid string parameter target.");
                        checkTarget = (checkTargetEl.GetString() ?? "").Trim();
                        if (checkTarget.Length == 0 || checkTarget.Length > MaxTargetChars || HasControlOrFormatChar(checkTarget))
                            return (false, "Invalid target parameter.");
                    }
                    bool taskRunning;
                    lock (VerbTaskGate) taskRunning = activeVerbTaskCts != null;
                    string consent = ScreenConsent.IsAllowed ? "allowed" : (ScreenConsent.HasDecision ? "denied" : "undecided");
                    bool checkFgSensitive = PrivacyAppPolicy.IsWindowSensitive(fg, out string checkProc);
                    var checkResult = new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["screenConsent"] = consent,
                        ["dryRun"] = Actions.IsDryRun,
                        ["foregroundPrivacyBlocked"] = checkFgSensitive,
                        ["foregroundProcess"] = checkFgSensitive ? "" : SafeUntrustedText(checkProc, 128),
                        ["foregroundTitle"] = checkFgSensitive ? "" : SafeUntrustedText(Actions.WindowTitle(fg), 200),
                        ["mcpVerbsEnabled"] = true,
                        ["taskRunning"] = taskRunning,
                    };
                    if (hasCheckTarget)
                    {
                        bool unsafeTarget = IsUnsafeTarget(checkTarget);
                        string repairedTarget = unsafeTarget ? checkTarget : BrowserUrlHelpers.RepairMergedDomain(checkTarget);
                        bool targetSafe = !unsafeTarget && !IsUnsafeTarget(repairedTarget);
                        bool targetPrivacyBlocked = targetSafe && !IsHttpTarget(repairedTarget) &&
                            (PrivacyAppPolicy.IsPrivacyBlocked(repairedTarget, repairedTarget) || PrivacyAppPolicy.IsSystemSecurityOrSelf(repairedTarget));
                        checkResult["targetSafe"] = targetSafe && !targetPrivacyBlocked;
                        checkResult["targetPrivacyBlocked"] = targetPrivacyBlocked;
                        checkResult["targetHighRisk"] = targetSafe && UiaBridge.IsHighRisk(repairedTarget);
                        checkResult["targetSecretLike"] = PrivacyRedactor.HasSecret(checkTarget);
                    }
                    return (true, JsonSerializer.Serialize(checkResult));
                case "feather_task":
                    if (!TryAuthorizeVerb(args, out string taskAuth)) return (false, taskAuth);
                    if (!HasOnlyAllowedKeys(args, "token", "goal", "fast", "confirm"))
                        return (false, "Unknown or unsupported parameter for feather_task.");
                    if (!TryGetString(args, "goal", out string goal))
                        return (false, "Missing or invalid string parameter goal.");
                    goal = goal.Trim();
                    if (goal.Length < 2 || goal.Length > MaxGoalChars)
                        return (false, $"Goal must be between 2 and {MaxGoalChars} characters.");
                    if (HasControlOrFormatChar(goal))
                        return (false, "Blocked unsafe control or format characters in goal.");
                    if (PrivacyRedactor.HasSecret(goal))
                        return (false, "Blocked: goal contains secret or sensitive data.");
                    if (!TryGetOptionalBool(args, "fast", out bool fast, out _))
                        return (false, "Invalid boolean parameter fast.");
                    if (!TryGetOptionalBool(args, "confirm", out bool confirm, out bool confirmPresent))
                        return (false, "Invalid boolean parameter confirm.");
                    if (IsShellProcess(proc))
                        return (false, "Blocked high-risk task in a command shell.");
                    if (PrivacyAppPolicy.IsWindowSensitive(fg, out _))
                        return (false, "Blocked by Privacy Shield on active app.");
                    if ((UiaBridge.IsHighRisk(goal) || VerbDestructiveGoalRx.IsMatch(goal)) && !(confirmPresent && confirm))
                        return (false, "Confirmation required: pass confirm=true for high-risk goals.");
                    if (!ScreenConsent.IsAllowed)
                        return (false, "Screen consent is required for feather_task.");
                    CancellationTokenSource taskCts = null;
                    lock (VerbTaskGate)
                    {
                        if (activeVerbTaskCts != null)
                            return (false, "A task is already running. Call feather_stop first.");
                        taskCts = CancellationTokenSource.CreateLinkedTokenSource(callCt);
                        activeVerbTaskCts = taskCts;
                    }
                    try
                    {
                        string outcome = await AgentLoop.RunAsync(goal, fast, taskCts.Token).ConfigureAwait(false);
                        if (taskCts.IsCancellationRequested && !callCt.IsCancellationRequested)
                            return (true, "Task stopped.");
                        string safeOutcome = SafeUntrustedText(outcome ?? "", 2000);
                        if (safeOutcome.Length == 0) return (false, "Task did not run.");
                        return (true, WrapUntrustedScreenData("Task result: " + safeOutcome));
                    }
                    catch (OperationCanceledException) when (taskCts.IsCancellationRequested && !callCt.IsCancellationRequested)
                    {
                        return (true, "Task stopped.");
                    }
                    finally
                    {
                        lock (VerbTaskGate)
                        {
                            if (ReferenceEquals(activeVerbTaskCts, taskCts)) activeVerbTaskCts = null;
                        }
                        try { taskCts.Dispose(); } catch { }
                    }
                case "feather_stop":
                    if (!TryAuthorizeVerb(args, out string stopAuth)) return (false, stopAuth);
                    if (!HasOnlyAllowedKeys(args, "token")) return (false, "Unknown or unsupported parameter for feather_stop.");
                    bool stoppedTask = false;
                    lock (VerbTaskGate)
                    {
                        if (activeVerbTaskCts != null)
                        {
                            try { activeVerbTaskCts.Cancel(); stoppedTask = true; } catch { }
                        }
                    }
                    bool deniedApproval = AgentLoop.TryAnswerApproval(false);
                    return (true, (stoppedTask || deniedApproval) ? "Stopped." : "No active MCP task.");
                default:
                    return (false, "Unknown tool: " + name);
            }
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            return (false, $"Tool '{name}' timed out after {(int)ToolTimeout.TotalSeconds}s.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Program.Log($"mcp tool '{name}' failed: {ex.Message}");
            return (false, $"Tool '{name}' failed.");
        }
    }
}
