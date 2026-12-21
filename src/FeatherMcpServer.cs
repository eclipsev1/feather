// Adapted from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/MCP/JarvisMcpServer.cs).
using System.Text;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Zero-dependency stdio JSON-RPC 2.0 MCP server (launch with `Feather.exe --mcp`).
/// Exposes PrivacyAppPolicy- and IsHighRisk-gated Windows desktop eyes/hands to any MCP client.
/// </summary>
internal static class FeatherMcpServer
{
    public const string ProtocolVersion = "2024-11-05";

    internal static async Task<int> RunAsync(CancellationToken ct = default)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        while (!ct.IsCancellationRequested)
        {
            string line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            string reply = await HandleLineAsync(line, ct).ConfigureAwait(false);
            if (reply != null)
                await writer.WriteLineAsync(reply).ConfigureAwait(false);
        }
        return 0;
    }

    internal static async Task<string> HandleLineAsync(string line, CancellationToken ct = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string method = root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
            bool hasId = root.TryGetProperty("id", out var idEl);
            if (!hasId) return null; // notification
            object idVal = idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : (object)(idEl.GetString() ?? "");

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
                            },
                        },
                    });
                case "tools/call":
                    var p = root.TryGetProperty("params", out var pr) ? pr : default;
                    string toolName = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("name", out var tn) ? tn.GetString() ?? "" : "";
                    var args = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("arguments", out var ag) ? ag : default;
                    var (ok, text) = await CallToolAsync(toolName, args, ct).ConfigureAwait(false);
                    return JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = idVal,
                        result = new { isError = !ok, content = new[] { new { type = "text", text } } },
                    });
                default:
                    return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = idVal, error = new { code = -32601, message = "Method not found: " + method } });
            }
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = (object)null, error = new { code = -32700, message = ex.Message } });
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT pt);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    static async Task<(bool ok, string text)> CallToolAsync(string name, JsonElement args, CancellationToken ct)
    {
        IntPtr fg = Actions.ForegroundWindow();
        string proc = "";
        try { proc = Actions.ForegroundProcessName(fg); } catch { }
        if (name is not "feather_open_app" && (PrivacyAppPolicy.IsPrivacyBlocked(proc, proc) || PrivacyAppPolicy.IsSystemSecurityOrSelf(proc)))
            return (false, "Blocked by Privacy Shield on active app: " + proc);

        switch (name)
        {
            case "feather_observe":
                string title = Actions.WindowTitle(fg);
                var els = await UiaBridge.ListAsync(fg, 30, ct).ConfigureAwait(false);
                var lines = els.Select((e, i) => $"[{i + 1}] {e.Type} \"{PrivacyRedactor.RedactText(e.Name)}\" @({e.X + e.W / 2},{e.Y + e.H / 2})");
                return (true, $"Window: \"{PrivacyRedactor.RedactText(title)}\" ({proc})\n" + string.Join('\n', lines));
            case "feather_click":
                int x = args.GetProperty("x").GetInt32();
                int y = args.GetProperty("y").GetInt32();
                IntPtr hitHwnd = WindowFromPoint(new POINT { X = x, Y = y });
                if (hitHwnd != IntPtr.Zero)
                {
                    IntPtr hitRoot = GetAncestor(hitHwnd, 2); // GA_ROOT
                    string hitProc = "";
                    try { hitProc = Actions.ForegroundProcessName(hitRoot != IntPtr.Zero ? hitRoot : hitHwnd); } catch { }
                    if (PrivacyAppPolicy.IsPrivacyBlocked(hitProc, hitProc) || PrivacyAppPolicy.IsSystemSecurityOrSelf(hitProc))
                        return (false, "Blocked by Privacy Shield on target window: " + hitProc);
                }
                bool dbl = args.TryGetProperty("double", out var db) && db.ValueKind == JsonValueKind.True;
                Actions.ClickAt(x, y, false, dbl ? 2 : 1, ct);
                return (true, $"Clicked ({x},{y}).");
            case "feather_type":
                string text = args.GetProperty("text").GetString() ?? "";
                if (UiaBridge.IsHighRisk(text)) return (false, "Blocked high-risk text.");
                Actions.TypeText(text, 0, ct);
                return (true, "Typed text.");
            case "feather_hotkey":
                string key = args.GetProperty("key").GetString() ?? "";
                return (Actions.PressKey(key), $"Pressed {key}.");
            case "feather_scroll":
                int delta = args.GetProperty("delta").GetInt32();
                Actions.Scroll(Math.Clamp(delta, -2400, 2400));
                return (true, $"Scrolled {delta}.");
            case "feather_open_app":
                string rawTarget = (args.GetProperty("target").GetString() ?? "").Trim();
                if (System.Text.RegularExpressions.Regex.IsMatch(rawTarget, @"^(?:file|cmd|powershell|pwsh|ms-msdt|javascript|vbscript|data):", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    return (false, "Blocked unsafe URI scheme.");
                string target = BrowserUrlHelpers.RepairMergedDomain(rawTarget);
                bool opened = Actions.OpenAppDynamic(target, out _);
                return (opened, opened ? $"Opened {target}." : $"Could not open {target}.");
            default:
                return (false, "Unknown tool: " + name);
        }
    }
}
