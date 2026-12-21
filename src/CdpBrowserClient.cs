// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Browser/CdpBrowserClient.cs).
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Hardened loopback-only (127.0.0.1) Chrome DevTools Protocol client for Chrome/Brave/Edge.
/// Opt-in via Config.EnableCdpBrowser / FEATHER_CDP_PORT (default 9222). Zero overhead when closed.
/// </summary>
internal sealed class CdpBrowserClient : IDisposable
{
    public const int MaxCdpJsonBytes = 2 * 1024 * 1024;
    public const int MaxCdpMessageBytes = 8 * 1024 * 1024;

    static readonly Lazy<CdpBrowserClient> SharedLazy = new(() => new CdpBrowserClient());
    internal static CdpBrowserClient Shared => SharedLazy.Value;

    internal static bool Enabled => Environment.GetEnvironmentVariable("FEATHER_CDP") == "1";
    internal static int ConfiguredPort =>
        int.TryParse(Environment.GetEnvironmentVariable("FEATHER_CDP_PORT"), out int p) && p is >= 1024 and <= 65535 ? p : 9222;

    readonly HttpClient http;
    int requestSeq;
    bool disposed;

    public CdpBrowserClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(350),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
    }

    internal async Task<IReadOnlyList<CdpTabInfo>> ListTabsAsync(int port, CancellationToken ct = default)
    {
        int safePort = Math.Clamp(port, 1024, 65535);
        try
        {
            using var resp = await http.GetAsync($"http://127.0.0.1:{safePort}/json", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength is > MaxCdpJsonBytes) return [];
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream(8192);
            var buf = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxCdpJsonBytes) return [];
                ms.Write(buf, 0, read);
            }
            return ParseTabList(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
        }
        catch { return []; }
    }

    internal static IReadOnlyList<CdpTabInfo> ParseTabList(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var tabs = new List<CdpTabInfo>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                if (!string.Equals(GetStr(el, "type"), "page", StringComparison.Ordinal)) continue;
                string id = GetStr(el, "id");
                if (!BrowserUrlHelpers.IsValidCdpTabId(id)) continue;
                string ws = el.TryGetProperty("webSocketDebuggerUrl", out var wp) && wp.ValueKind == JsonValueKind.String ? wp.GetString() : null;
                tabs.Add(new CdpTabInfo(id, GetStr(el, "title"), GetStr(el, "url"), "page", ws));
            }
            return tabs;
        }
        catch { return []; }
    }

    internal async Task<string> SummaryAsync(int port, CancellationToken ct = default)
    {
        var tabs = await ListTabsAsync(port, ct).ConfigureAwait(false);
        if (tabs.Count == 0) return null;
        var sb = new StringBuilder();
        sb.AppendLine($"Browser CDP Tabs (port {Math.Clamp(port, 1024, 65535)}):");
        for (int i = 0; i < Math.Min(12, tabs.Count); i++)
        {
            var t = tabs[i];
            string title = PrivacyRedactor.RedactText(t.Title);
            if (title.Length > 50) title = title[..50];
            sb.AppendLine($"  Tab {i + 1}: \"{title}\" ({BrowserUrlHelpers.SanitizedTabUrl(t.Url)})");
        }
        return sb.ToString().TrimEnd();
    }

    internal async Task<string> CaptureInteractiveDomAsync(int port, string preferredTitle, int maxElements = 36, CancellationToken ct = default)
    {
        int cap = Math.Clamp(maxElements, 5, 60);
        string js = $$"""
            (() => {
              const vw = window.innerWidth || 1280, vh = window.innerHeight || 800;
              const nodes = document.querySelectorAll('a,button,input,textarea,select,[role="button"],[contenteditable="true"]');
              const out = [];
              for (const el of nodes) {
                if (out.length >= {{cap}}) break;
                if (el.tagName === 'INPUT' && (el.type || '').toLowerCase() === 'password') continue;
                const ac = (el.getAttribute('autocomplete') || '').toLowerCase().split(/\s+/);
                if (ac.some(t => t === 'current-password' || t === 'new-password' || t === 'one-time-code' || t === 'cc-number' || t === 'cc-csc')) continue;
                const r = el.getBoundingClientRect();
                if (r.width < 6 || r.height < 6 || r.bottom < 0 || r.top > vh || r.right < 0 || r.left > vw) continue;
                const st = window.getComputedStyle(el);
                if (st.visibility === 'hidden' || st.display === 'none' || parseFloat(st.opacity) === 0) continue;
                const label = (el.getAttribute('aria-label') || el.innerText || el.getAttribute('placeholder') || el.getAttribute('title') || el.name || '').replace(/\s+/g, ' ').trim().slice(0, 48);
                if (!label && el.tagName !== 'INPUT' && el.tagName !== 'TEXTAREA') continue;
                out.push(`${el.tagName.toLowerCase()} "${label}" @(${Math.round(r.left + r.width/2)},${Math.round(r.top + r.height/2)})`);
              }
              return out.join('\n');
            })()
            """;
        var (ok, fullJson, _) = await SendCommandAsync(port, null, preferredTitle, "Runtime.evaluate",
            new { expression = js, returnByValue = true }, TimeSpan.FromMilliseconds(1200), ct).ConfigureAwait(false);
        if (!ok || string.IsNullOrEmpty(fullJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(fullJson);
            if (doc.RootElement.TryGetProperty("result", out var res) &&
                res.TryGetProperty("result", out var inner) &&
                inner.TryGetProperty("value", out var val) && val.ValueKind == JsonValueKind.String)
            {
                string trimmed = PrivacyRedactor.RedactText((val.GetString() ?? "").Trim());
                return trimmed.Length > 0 ? "Browser DOM (CSS px):\n" + trimmed : null;
            }
        }
        catch { }
        return null;
    }

    internal async Task<bool> ActivateTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        if (!BrowserUrlHelpers.IsValidCdpTabId(tabId)) return false;
        try { using var r = await http.GetAsync($"http://127.0.0.1:{Math.Clamp(port, 1024, 65535)}/json/activate/{tabId}", ct).ConfigureAwait(false); return r.IsSuccessStatusCode; }
        catch { return false; }
    }

    internal async Task<bool> CloseTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        if (!BrowserUrlHelpers.IsValidCdpTabId(tabId)) return false;
        try { using var r = await http.GetAsync($"http://127.0.0.1:{Math.Clamp(port, 1024, 65535)}/json/close/{tabId}", ct).ConfigureAwait(false); return r.IsSuccessStatusCode; }
        catch { return false; }
    }

    internal async Task<bool> DispatchClickAsync(int port, string tabId, double x, double y, bool doubleClick = false, bool rightClick = false, CancellationToken ct = default)
    {
        if (!BrowserUrlHelpers.IsValidCdpTabId(tabId) || !double.IsFinite(x) || !double.IsFinite(y)) return false;
        string button = rightClick ? "right" : "left";
        int clicks = doubleClick ? 2 : 1;
        _ = await SendCommandAsync(port, tabId, null, "Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        for (int n = 1; n <= clicks; n++)
        {
            if (!(await SendCommandAsync(port, tabId, null, "Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button, clickCount = n }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false)).Ok) return false;
            if (!(await SendCommandAsync(port, tabId, null, "Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button, clickCount = n }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false)).Ok) return false;
        }
        return true;
    }

    internal async Task<bool> InsertTextAsync(int port, string tabId, string text, CancellationToken ct = default) =>
        BrowserUrlHelpers.IsValidCdpTabId(tabId) && text != null &&
        (await SendCommandAsync(port, tabId, null, "Input.insertText", new { text }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false)).Ok;

    internal async Task<(bool Ok, string FullJson, string Summary)> SendCommandAsync(
        int port, string tabId, string preferredTitle, string method, object parameters, TimeSpan timeout, CancellationToken ct)
    {
        int safePort = Math.Clamp(port, 1024, 65535);
        var tabs = await ListTabsAsync(safePort, ct).ConfigureAwait(false);
        CdpTabInfo target = !string.IsNullOrEmpty(tabId)
            ? tabs.FirstOrDefault(t => t.Id == tabId && BrowserUrlHelpers.IsValidLocalCdpWebSocketUrl(t.WebSocketDebuggerUrl, safePort))
            : BrowserUrlHelpers.SelectBestCdpTab(tabs, safePort, preferredTitle);
        if (target == null || !BrowserUrlHelpers.IsValidLocalCdpWebSocketUrl(target.WebSocketDebuggerUrl, safePort))
            return (false, null, "No local CDP browser tab available");
        int reqId = (Interlocked.Increment(ref requestSeq) & 0x7FFF_FFFF) % 900_000 + 1;
        byte[] payloadBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id = reqId, method, @params = parameters }));
        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await ws.ConnectAsync(new Uri(target.WebSocketDebuggerUrl), timeoutCts.Token).ConfigureAwait(false);
            await ws.SendAsync(payloadBytes, WebSocketMessageType.Text, true, timeoutCts.Token).ConfigureAwait(false);
            var recvBuf = new byte[16_384];
            using var msgStream = new MemoryStream(16_384);
            while (ws.State == WebSocketState.Open && !timeoutCts.IsCancellationRequested)
            {
                msgStream.SetLength(0);
                WebSocketReceiveResult recv;
                do
                {
                    recv = await ws.ReceiveAsync(recvBuf, timeoutCts.Token).ConfigureAwait(false);
                    if (recv.MessageType == WebSocketMessageType.Close) return (false, null, "CDP WebSocket closed");
                    if (msgStream.Length + recv.Count > MaxCdpMessageBytes) return (false, null, "CDP response too large");
                    msgStream.Write(recvBuf, 0, recv.Count);
                } while (!recv.EndOfMessage);
                if (recv.MessageType is not (WebSocketMessageType.Text or WebSocketMessageType.Binary)) continue;
                string rawText = Encoding.UTF8.GetString(msgStream.GetBuffer(), 0, (int)msgStream.Length);
                var parsed = BrowserUrlHelpers.ExtractCdpResponse(rawText, reqId, MaxCdpMessageBytes);
                if (!parsed.Matched) continue;
                try { using var cc = new CancellationTokenSource(200); await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cc.Token).ConfigureAwait(false); } catch { }
                return (parsed.Ok, rawText, parsed.ValueOrError);
            }
            return (false, null, "CDP WebSocket closed before reply");
        }
        catch (OperationCanceledException) { return (false, null, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out"); }
        catch (Exception ex) { return (false, null, "CDP error: " + ex.Message); }
    }

    static string GetStr(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

    public void Dispose() { if (!disposed) { disposed = true; http.Dispose(); } }
}
