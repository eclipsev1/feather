// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Browser/CdpBrowserClient.cs).
using System.Buffers;
using System.Globalization;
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
    const int WarmIdleCloseMs = 30_000;
    const int RecvBufferBytes = 16_384;
    const int MsgStreamShrinkThreshold = 262_144;

    static readonly Lazy<CdpBrowserClient> SharedLazy = new(() => new CdpBrowserClient());
    internal static CdpBrowserClient Shared => SharedLazy.Value;

    internal static bool Enabled => Environment.GetEnvironmentVariable("FEATHER_CDP") == "1";
    internal static int ConfiguredPort =>
        int.TryParse(Environment.GetEnvironmentVariable("FEATHER_CDP_PORT"), out int p) && p is >= 1024 and <= 65535 ? p : 9222;

    // One warm WebSocket + its reusable receive buffer/stream, owned as a single unit so reconnect/abort
    // never mixes buffers from one connection with another.
    sealed class WarmSession
    {
        public readonly ClientWebSocket Ws;
        public readonly string Url;
        public readonly byte[] RecvBuf = new byte[RecvBufferBytes];
        public readonly MemoryStream MsgStream = new MemoryStream(RecvBufferBytes);
        public long LastUsedTick;
        int dead;

        public WarmSession(ClientWebSocket ws, string url)
        {
            Ws = ws;
            Url = url;
            LastUsedTick = Environment.TickCount64;
        }

        public bool IsAlive => Volatile.Read(ref dead) == 0 && Ws.State == WebSocketState.Open;

        public void MarkDead()
        {
            if (Interlocked.Exchange(ref dead, 1) != 0) return;
            try { Ws.Abort(); } catch { }
            try { Ws.Dispose(); } catch { }
        }
    }

    readonly HttpClient http;
    readonly SemaphoreSlim wsGate = new(1, 1);
    readonly System.Threading.Timer idleTimer;
    WarmSession warm;
    int requestSeq;
    int disposedFlag;
    bool disposed => Volatile.Read(ref disposedFlag) != 0;
    // Short-lived tab-list cache so action sequences don't pay a GET /json round-trip per command.
    readonly object tabCacheGate = new();
    IReadOnlyList<CdpTabInfo> tabCache;
    int tabCachePort;
    long tabCacheTick;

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
        idleTimer = new System.Threading.Timer(_ => ReapIdleSocket(), null, Timeout.Infinite, Timeout.Infinite);
    }

    void ResetIdleTimer()
    {
        if (disposed) return;
        try { idleTimer.Change(WarmIdleCloseMs, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    void ReapIdleSocket()
    {
        if (disposed || !wsGate.Wait(0)) return;
        try
        {
            var cur = Volatile.Read(ref warm);
            if (cur != null && Environment.TickCount64 - cur.LastUsedTick >= WarmIdleCloseMs)
                AbortAndClearWarm();
            else if (cur != null && !disposed)
            {
                try { idleTimer.Change(WarmIdleCloseMs, Timeout.Infinite); }
                catch (ObjectDisposedException) { }
            }
        }
        finally { wsGate.Release(); }
    }

    void AbortAndClearWarm()
    {
        var session = Interlocked.Exchange(ref warm, null);
        session?.MarkDead();
        InvalidateTabCache();
    }

    void InvalidateTabCache()
    {
        lock (tabCacheGate) { tabCache = null; tabCacheTick = 0; }
    }

    async Task<IReadOnlyList<CdpTabInfo>> GetTabsCachedAsync(int safePort, CancellationToken ct, bool forceRefresh = false)
    {
        if (!forceRefresh)
        {
            lock (tabCacheGate)
            {
                if (tabCache != null && tabCachePort == safePort && Environment.TickCount64 - tabCacheTick <= 250)
                    return tabCache;
            }
        }
        var tabs = await ListTabsAsync(safePort, ct).ConfigureAwait(false);
        if (tabs.Count > 0)
        {
            lock (tabCacheGate)
            {
                tabCache = tabs;
                tabCachePort = safePort;
                tabCacheTick = Environment.TickCount64;
            }
        }
        return tabs;
    }

    int NextRequestId() => (Interlocked.Increment(ref requestSeq) & 0x7FFF_FFFF) % 900_000 + 1;

    // Parses each CDP reply once instead of twice (id extraction + BrowserUrlHelpers.ExtractCdpResponse),
    // which matters for multi-hundred-KB DOM snapshots on the hot path.
    static bool TryParseCdpResponse(string json, out int id, out bool ok, out string valueOrError, int maxOutputChars = 3000)
    {
        id = -1;
        ok = false;
        valueOrError = "";
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number || !idEl.TryGetInt32(out id)) { id = -1; return false; }
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                string msg = err.TryGetProperty("message", out var mp) && mp.ValueKind == JsonValueKind.String ? mp.GetString() ?? "" : json;
                valueOrError = "CDP error: " + ClipStr(msg, 400);
                return true;
            }
            if (root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("exceptionDetails", out var exc) && exc.ValueKind == JsonValueKind.Object)
            {
                string msg = exc.TryGetProperty("text", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() ?? "" : json;
                valueOrError = "JS exception: " + ClipStr(msg, 400);
                return true;
            }
            ok = true;
            valueOrError = ClipStr(json, Math.Max(256, maxOutputChars));
            return true;
        }
        catch (JsonException) { id = -1; return false; }
    }

    static int TryExtractCdpId(string json) => TryParseCdpResponse(json, out int id, out _, out _) ? id : -1;

    async Task<(WarmSession Session, bool Reused)> AcquireWarmSocketAsync(string wsUrl, CancellationToken ct)
    {
        // Defense in depth: only loopback CDP WebSocket URLs may ever be connected to.
        if (!Uri.TryCreate(wsUrl, UriKind.Absolute, out var wsUri) ||
            !wsUri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(wsUri.UserInfo) ||
            wsUri.Port is < 1024 or > 65535 ||
            wsUri.DnsSafeHost.Trim('[', ']').ToLowerInvariant() is not ("127.0.0.1" or "localhost" or "::1"))
            throw new InvalidOperationException("Refusing non-loopback CDP WebSocket URL.");
        if (!BrowserUrlHelpers.IsValidLocalCdpWebSocketUrl(wsUrl, wsUri.Port))
            throw new InvalidOperationException("Refusing malformed loopback CDP WebSocket URL.");
        var cur = Volatile.Read(ref warm);
        if (cur != null && cur.IsAlive && string.Equals(cur.Url, wsUrl, StringComparison.Ordinal))
        {
            cur.LastUsedTick = Environment.TickCount64;
            return (cur, true);
        }
        AbortAndClearWarm();
        var next = new ClientWebSocket();
        next.Options.Proxy = null;
        // Resolve the "localhost" alias to the literal loopback address ourselves so a hosts-file/DNS
        // redirect can never turn a loopback-only CDP connection into a remote one.
        Uri connectUri = wsUri;
        if (wsUri.DnsSafeHost.Trim('[', ']').Equals("localhost", StringComparison.OrdinalIgnoreCase))
            connectUri = new UriBuilder(wsUri) { Host = "127.0.0.1" }.Uri;
        try
        {
            await next.ConnectAsync(connectUri, ct).ConfigureAwait(false);
        }
        catch
        {
            try { next.Dispose(); } catch { }
            throw;
        }
        if (disposed)
        {
            try { next.Abort(); } catch { }
            try { next.Dispose(); } catch { }
            throw new ObjectDisposedException(nameof(CdpBrowserClient));
        }
        var session = new WarmSession(next, wsUrl);
        Volatile.Write(ref warm, session);
        if (disposed)
        {
            AbortAndClearWarm();
            throw new ObjectDisposedException(nameof(CdpBrowserClient));
        }
        return (session, false);
    }

    internal async Task<IReadOnlyList<CdpTabInfo>> ListTabsAsync(int port, CancellationToken ct = default)
    {
        if (disposed) return [];
        int safePort = Math.Clamp(port, 1024, 65535);
        byte[] buf = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            using var resp = await http.GetAsync($"http://127.0.0.1:{safePort}/json", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength is > MaxCdpJsonBytes) return [];
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream(8192);
            int read;
            while ((read = await stream.ReadAsync(buf.AsMemory(0, 8192), ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxCdpJsonBytes) return [];
                ms.Write(buf, 0, read);
            }
            return ParseTabList(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
        }
        catch { return []; }
        finally { ArrayPool<byte>.Shared.Return(buf); }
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
            string title = PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(t.Title));
            if (title.Length > 50) title = ClipStr(title, 50);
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
                if (out.length >= {{JsonSerializer.Serialize(cap)}}) break;
                if (el.disabled || el.getAttribute('aria-disabled') === 'true') continue;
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
                string trimmed = PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText((val.GetString() ?? "").Trim()));
                return trimmed.Length > 0 ? "Browser DOM (CSS px):\n" + trimmed : null;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Single-RTT DOM snapshot + readiness: one Runtime.evaluate returns viewport, scroll offsets,
    /// focus, and every visible interactive element with bounds and disabled/checked/focused state.
    /// Labels are redacted and bounded in C# before the compact JSON payload is returned (null on failure).</summary>
    internal async Task<string> SnapshotDomAsync(int port, string tabId, string preferredTitle, int maxElements = 48, CancellationToken ct = default)
    {
        int cap = Math.Clamp(maxElements, 1, 120);
        string js = $$"""
            (() => {
              const vw = window.innerWidth || 0, vh = window.innerHeight || 0;
              const SEL = 'a,button,input,textarea,select,[role="button"],[contenteditable="true"]';
              const nodes = document.querySelectorAll(SEL);
              const active = document.activeElement;
              const out = [];
              for (const el of nodes) {
                if (out.length >= {{JsonSerializer.Serialize(cap)}}) break;
                if (el.tagName === 'INPUT' && (el.type || '').toLowerCase() === 'password') continue;
                const ac = (el.getAttribute('autocomplete') || '').toLowerCase().split(/\s+/);
                if (ac.some(t => t === 'current-password' || t === 'new-password' || t === 'one-time-code' || t === 'cc-number' || t === 'cc-csc')) continue;
                const r = el.getBoundingClientRect();
                // Skip style resolution for collapsed/zero-size nodes; on control-heavy pages this avoids
                // thousands of getComputedStyle calls before the cap is reached.
                if (r.width < 2 || r.height < 2) continue;
                const st = getComputedStyle(el);
                if (st.visibility === 'hidden' || st.display === 'none' || parseFloat(st.opacity || '1') <= 0.01) continue;
                const label = (el.getAttribute('aria-label') || el.innerText || el.getAttribute('placeholder') || el.getAttribute('title') || el.name || '').replace(/\s+/g, ' ').trim().slice(0, 48);
                if (!label && el.tagName !== 'INPUT' && el.tagName !== 'TEXTAREA') continue;
                out.push({
                  tag: (el.tagName || '').toLowerCase(),
                  role: el.getAttribute('role') || '',
                  type: el.getAttribute('type') || '',
                  label,
                  x: Math.round(r.left), y: Math.round(r.top), w: Math.round(r.width), h: Math.round(r.height),
                  cx: Math.round(r.left + r.width / 2), cy: Math.round(r.top + r.height / 2),
                  disabled: el.disabled === true || el.getAttribute('aria-disabled') === 'true',
                  checked: el.checked === true || el.getAttribute('aria-checked') === 'true' || el.getAttribute('aria-pressed') === 'true',
                  focused: el === active || !!(active && el.contains(active)),
                  inView: r.left < vw && r.right > 0 && r.top < vh && r.bottom > 0
                });
              }
              const docEl = document.documentElement;
              const activeTag = active ? (active.tagName || '').toLowerCase() : '';
              const activeEditable = !!active && (active.isContentEditable || activeTag === 'input' || activeTag === 'textarea');
              const focused = active && active !== document.body && active !== document.documentElement
                ? (active.getAttribute('aria-label') || (!activeEditable ? active.innerText : '') || active.getAttribute('placeholder') || active.name || activeTag).replace(/\s+/g, ' ').trim().slice(0, 48)
                : '';
              const sensitiveField = (el) => {
                if (!el) return false;
                const tag = (el.tagName || '').toLowerCase();
                if (tag === 'input' && (el.getAttribute('type') || '').toLowerCase() === 'password') return true;
                const ac = (el.getAttribute('autocomplete') || '').toLowerCase().split(/\s+/);
                return ac.some(t => t === 'current-password' || t === 'new-password' || t === 'one-time-code' || t === 'cc-number' || t === 'cc-csc');
              };
              let focusTag = '', focusType = '', focusLabel = '', focusLen = 0, focusHash = 0, focusSensitive = false;
              if (active && active !== document.body && active !== document.documentElement) {
                focusTag = (active.tagName || '').toLowerCase();
                focusType = (active.getAttribute('type') || '').toLowerCase();
                focusLabel = (active.getAttribute('aria-label') || active.getAttribute('placeholder') || active.name || '').replace(/\s+/g, ' ').trim().slice(0, 48);
                focusSensitive = sensitiveField(active);
                if (!focusSensitive) {
                  let val = '';
                  if (typeof active.value === 'string') val = active.value;
                  else if (active.isContentEditable) val = active.innerText || '';
                  focusLen = val.length;
                  let h = 2166136261 >>> 0;
                  for (let i = 0; i < val.length; i++) { h ^= val.charCodeAt(i); h = Math.imul(h, 16777619) >>> 0; }
                  focusHash = h;
                }
              }
              const totalCount = nodes.length;
              return JSON.stringify({
                ready: document.readyState || '',
                viewport: { w: vw, h: vh },
                scroll: { x: Math.round(window.scrollX || 0), y: Math.round(window.scrollY || 0), docW: docEl ? docEl.scrollWidth : 0, docH: docEl ? docEl.scrollHeight : 0 },
                focused,
                count: out.length,
                elements: out,
                url: String(location.href || '').slice(0, 512),
                title: String(document.title || '').slice(0, 160),
                focusTag, focusType, focusLabel, focusLen, focusHash, focusSensitive, totalCount
              });
            })()
            """;
        var (ok, fullJson, _) = await SendCommandAsync(port, tabId, preferredTitle, "Runtime.evaluate",
            new { expression = js, returnByValue = true }, TimeSpan.FromMilliseconds(1500), ct).ConfigureAwait(false);
        if (!ok || string.IsNullOrEmpty(fullJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(fullJson);
            if (!doc.RootElement.TryGetProperty("result", out var res) ||
                !res.TryGetProperty("result", out var inner) ||
                !inner.TryGetProperty("value", out var val) || val.ValueKind != JsonValueKind.String) return null;
            string raw = val.GetString() ?? "";
            if (raw.Length == 0 || raw.Length > MaxCdpJsonBytes) return null;
            using var snapDoc = JsonDocument.Parse(raw);
            var root = snapDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var viewport = GetObj(root, "viewport");
            var scroll = GetObj(root, "scroll");
            var elements = new List<Dictionary<string, object>>(cap);
            if (root.TryGetProperty("elements", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (elements.Count >= cap) break;
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    string label = PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(GetStr(el, "label")));
                    elements.Add(new Dictionary<string, object>
                    {
                        ["tag"] = ClipStr(GetStr(el, "tag"), 12),
                        ["role"] = ClipStr(GetStr(el, "role"), 20),
                        ["type"] = ClipStr(GetStr(el, "type"), 20),
                        ["label"] = ClipStr(label, 48),
                        ["x"] = GetNum(el, "x"),
                        ["y"] = GetNum(el, "y"),
                        ["w"] = GetNum(el, "w"),
                        ["h"] = GetNum(el, "h"),
                        ["cx"] = GetNum(el, "cx"),
                        ["cy"] = GetNum(el, "cy"),
                        ["disabled"] = GetBool(el, "disabled"),
                        ["checked"] = GetBool(el, "checked"),
                        ["focused"] = GetBool(el, "focused"),
                        ["inView"] = GetBool(el, "inView"),
                    });
                }
            }
            string safeFocused = ClipStr(PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(GetStr(root, "focused"))), 48);
            var state = new Dictionary<string, object>
            {
                ["url"] = ClipStr(BrowserUrlHelpers.SanitizedTabUrl(GetStr(root, "url")), 512),
                ["title"] = ClipStr(PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(GetStr(root, "title"))), 160),
                ["ready"] = ClipStr(GetStr(root, "ready"), 16),
                ["focused"] = safeFocused,
                ["focusTag"] = ClipStr(GetStr(root, "focusTag"), 12),
                ["focusType"] = ClipStr(GetStr(root, "focusType"), 20),
                ["focusLabel"] = ClipStr(PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(GetStr(root, "focusLabel"))), 48),
                ["focusLen"] = GetNum(root, "focusLen"),
                ["focusHash"] = GetNum(root, "focusHash"),
                ["focusSensitive"] = GetBool(root, "focusSensitive"),
                ["count"] = GetNum(root, "totalCount"),
                ["scrollX"] = GetNum(scroll, "x"),
                ["scrollY"] = GetNum(scroll, "y"),
                ["docW"] = GetNum(scroll, "docW"),
                ["docH"] = GetNum(scroll, "docH"),
            };
            var payload = new Dictionary<string, object>
            {
                ["ready"] = ClipStr(GetStr(root, "ready"), 16),
                ["viewport"] = new Dictionary<string, object> { ["w"] = GetNum(viewport, "w"), ["h"] = GetNum(viewport, "h") },
                ["scroll"] = new Dictionary<string, object>
                {
                    ["x"] = GetNum(scroll, "x"),
                    ["y"] = GetNum(scroll, "y"),
                    ["docW"] = GetNum(scroll, "docW"),
                    ["docH"] = GetNum(scroll, "docH"),
                },
                ["focused"] = safeFocused,
                ["count"] = elements.Count,
                ["elements"] = elements,
                ["state"] = state,
            };
            return JsonSerializer.Serialize(payload);
        }
        catch { return null; }
    }

    internal async Task<(bool Ready, string SnapshotJson)> SnapshotReadyAsync(int port, string tabId, string preferredTitle, int maxElements = 48, CancellationToken ct = default)
    {
        string json = await SnapshotDomAsync(port, tabId, preferredTitle, maxElements, ct).ConfigureAwait(false);
        bool ready = false;
        if (!string.IsNullOrEmpty(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                ready = root.ValueKind == JsonValueKind.Object &&
                        string.Equals(GetStr(root, "ready"), "complete", StringComparison.OrdinalIgnoreCase) &&
                        GetNum(root, "count") > 0;
            }
            catch { }
        }
        return (ready, json);
    }

    internal async Task<bool> ActivateTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        if (disposed || !BrowserUrlHelpers.IsValidCdpTabId(tabId)) return false;
        try { using var r = await http.GetAsync($"http://127.0.0.1:{Math.Clamp(port, 1024, 65535)}/json/activate/{tabId}", ct).ConfigureAwait(false); return r.IsSuccessStatusCode; }
        catch { return false; }
    }

    internal async Task<bool> CloseTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        if (disposed || !BrowserUrlHelpers.IsValidCdpTabId(tabId)) return false;
        try
        {
            using var r = await http.GetAsync($"http://127.0.0.1:{Math.Clamp(port, 1024, 65535)}/json/close/{tabId}", ct).ConfigureAwait(false);
            bool ok = r.IsSuccessStatusCode;
            if (ok) InvalidateTabCache();
            return ok;
        }
        catch { return false; }
    }

    static bool IsActionableTab(CdpTabInfo t, int safePort)
    {
        if (t == null || !string.Equals(t.Type, "page", StringComparison.Ordinal)) return false;
        if (!BrowserUrlHelpers.IsValidLocalCdpWebSocketUrl(t.WebSocketDebuggerUrl, safePort)) return false;
        string low = (t.Url ?? "").Trim().ToLowerInvariant();
        if (low.StartsWith("chrome-extension://") || low.StartsWith("edge-extension://") ||
            low.StartsWith("brave-extension://") || low.StartsWith("devtools://")) return false;
        return true;
    }

    static CdpTabInfo ResolveTarget(IReadOnlyList<CdpTabInfo> tabs, int safePort, string tabId, string preferredTitle)
    {
        CdpTabInfo target = !string.IsNullOrEmpty(tabId)
            ? tabs.FirstOrDefault(t => t.Id == tabId && IsActionableTab(t, safePort))
            : BrowserUrlHelpers.SelectBestCdpTab(tabs, safePort, preferredTitle);
        return IsActionableTab(target, safePort) ? target : null;
    }

    static List<(string Method, object Parameters)> BuildClickCommands(double x, double y, string button, int clicks)
    {
        var cmds = new List<(string Method, object Parameters)>(1 + clicks * 2)
        {
            ("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }),
        };
        for (int n = 1; n <= clicks; n++)
        {
            cmds.Add(("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button, clickCount = n }));
            cmds.Add(("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button, clickCount = n }));
        }
        return cmds;
    }

    internal async Task<bool> DispatchClickAsync(int port, string tabId, double x, double y, bool doubleClick = false, bool rightClick = false, CancellationToken ct = default)
    {
        if (disposed || !BrowserUrlHelpers.IsValidCdpTabId(tabId) || !double.IsFinite(x) || !double.IsFinite(y)) return false;
        int safePort = Math.Clamp(port, 1024, 65535);
        var tabs = await GetTabsCachedAsync(safePort, ct).ConfigureAwait(false);
        var target = tabs.FirstOrDefault(t => t.Id == tabId && IsActionableTab(t, safePort));
        if (target == null)
        {
            tabs = await GetTabsCachedAsync(safePort, ct, forceRefresh: true).ConfigureAwait(false);
            target = tabs.FirstOrDefault(t => t.Id == tabId && IsActionableTab(t, safePort));
        }
        if (target == null) return false;
        string button = rightClick ? "right" : "left";
        int clicks = doubleClick ? 2 : 1;
        var cmds = BuildClickCommands(x, y, button, clicks);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
        try { await wsGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        WarmSession ws = null;
        bool resetSocket = false, releaseNeeded = false, batchStarted = false;
        try
        {
            if (disposed) return false;
            var (session, _) = await AcquireWarmSocketAsync(target.WebSocketDebuggerUrl, timeoutCts.Token).ConfigureAwait(false);
            ws = session;
            batchStarted = true;
            var batch = await SendBatchOnSocketAsync(session, cmds, timeoutCts.Token).ConfigureAwait(false);
            if (batch.SocketDead)
            {
                // Every frame was written before the socket dropped, so a press may have landed without
                // its release. Never retry the batch (that can double-click); release on a fresh socket.
                releaseNeeded = clicks > 0;
                AbortAndClearWarm();
                ws = null;
                resetSocket = true;
                return false;
            }
            bool ok = batch.ItemOk.Length == cmds.Count;
            for (int i = 0; i < batch.ItemOk.Length && ok; i++) if (!batch.ItemOk[i]) ok = false;
            if (!ok)
            {
                for (int n = 0; n < clicks; n++)
                {
                    int downIdx = 1 + n * 2, upIdx = downIdx + 1;
                    if (downIdx < batch.ItemOk.Length && upIdx < batch.ItemOk.Length &&
                        batch.ItemOk[downIdx] && !batch.ItemOk[upIdx]) releaseNeeded = true;
                }
                return false;
            }
            session.LastUsedTick = Environment.TickCount64;
            return true;
        }
        catch
        {
            if (batchStarted) releaseNeeded = true;
            resetSocket = true;
            return false;
        }
        finally
        {
            if (releaseNeeded && !disposed)
            {
                bool released = false, freshRelease = false;
                try
                {
                    WarmSession rel = ws != null && ws.IsAlive ? ws : null;
                    using var relCts = new CancellationTokenSource(rel != null ? 250 : 800);
                    if (rel == null)
                    {
                        var (fresh, _) = await AcquireWarmSocketAsync(target.WebSocketDebuggerUrl, relCts.Token).ConfigureAwait(false);
                        rel = fresh;
                        freshRelease = true;
                    }
                    if (rel != null)
                    {
                        var relRes = await SendMouseAsync(rel, "mouseReleased", x, y, button, 1, relCts.Token).ConfigureAwait(false);
                        released = relRes.Ok;
                        if (released)
                        {
                            rel.LastUsedTick = Environment.TickCount64;
                            if (freshRelease) { ws = rel; resetSocket = false; }
                        }
                    }
                }
                catch { }
                if (!released) resetSocket = true;
            }
            if (resetSocket) AbortAndClearWarm();
            else ResetIdleTimer();
            wsGate.Release();
        }
    }

    Task<(bool Ok, string RawJson, string Summary, bool SocketDead)> SendMouseAsync(
        WarmSession session, string type, double x, double y, string button, int clickCount, CancellationToken ct)
    {
        object payload = button == null
            ? new { type, x, y }
            : new { type, x, y, button, clickCount };
        return SendOnSocketAsync(session, "Input.dispatchMouseEvent", payload, ct);
    }

    // Single round-trip readiness probe + click: skips redundant waits when the element at (x,y) is already
    // visible, in viewport and enabled; fails fast without dispatching input when it is not.
    internal async Task<(bool Ok, string Summary)> ClickElementAsync(int port, string tabId, double x, double y, bool doubleClick = false, bool rightClick = false, CancellationToken ct = default)
    {
        if (disposed || !BrowserUrlHelpers.IsValidCdpTabId(tabId) || !double.IsFinite(x) || !double.IsFinite(y))
            return (false, "invalid click request");
        int safePort = Math.Clamp(port, 1024, 65535);
        var tabs = await GetTabsCachedAsync(safePort, ct).ConfigureAwait(false);
        var target = tabs.FirstOrDefault(t => t.Id == tabId && IsActionableTab(t, safePort));
        if (target == null)
        {
            tabs = await GetTabsCachedAsync(safePort, ct, forceRefresh: true).ConfigureAwait(false);
            target = tabs.FirstOrDefault(t => t.Id == tabId && IsActionableTab(t, safePort));
        }
        if (target == null) return (false, "No local CDP browser tab available");
        string xs = JsonSerializer.Serialize(x);
        string ys = JsonSerializer.Serialize(y);
        string probeJs = $$"""
            (() => {
              const x = {{xs}}, y = {{ys}};
              const SEL = 'a,button,input,textarea,select,[role="button"],[contenteditable="true"]';
              const top = document.elementFromPoint(x, y);
              if (!top) return { ok: false, reason: 'no-element', tag: '', label: '', cx: x, cy: y, obscured: false, scrolled: false };
              let el = top.closest ? top.closest(SEL) : null;
              let obscured = false;
              if (!el) {
                const stack = document.elementsFromPoint(x, y) || [];
                for (const e of stack) {
                  const hit = e.closest ? e.closest(SEL) : null;
                  if (hit) { el = hit; obscured = true; break; }
                }
              }
              let interactive = true;
              if (!el) { interactive = false; el = top; }
              const read = () => {
                const r = el.getBoundingClientRect();
                const st = getComputedStyle(el);
                const disabled = el.disabled === true || el.getAttribute('aria-disabled') === 'true';
                const visible = r.width >= 1 && r.height >= 1 && st.visibility !== 'hidden' && st.display !== 'none' && parseFloat(st.opacity || '1') > 0.01;
                const inView = r.left < innerWidth && r.right > 0 && r.top < innerHeight && r.bottom > 0;
                const tag = (el.tagName || '').toLowerCase();
                const label = (el.getAttribute('aria-label') || el.innerText || el.getAttribute('placeholder') || el.getAttribute('title') || el.name || '').replace(/\s+/g, ' ').trim().slice(0, 48);
                return { ok: visible && inView && !disabled, tag, label, reason: !visible ? 'hidden' : !inView ? 'offscreen' : disabled ? 'disabled' : '', r, disabled };
              };
              let info = read();
              let scrolled = false;
              if (interactive && !info.ok && !info.disabled && typeof el.scrollIntoView === 'function') {
                try { el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'auto' }); scrolled = true; info = read(); } catch (e) {}
              }
              const cx = interactive
                ? Math.max(0, Math.min(innerWidth - 1, Math.round(info.r.left + info.r.width / 2)))
                : Math.max(0, Math.min(innerWidth - 1, Math.round(x)));
              const cy = interactive
                ? Math.max(0, Math.min(innerHeight - 1, Math.round(info.r.top + info.r.height / 2)))
                : Math.max(0, Math.min(innerHeight - 1, Math.round(y)));
              let reachable = true;
              if (obscured || scrolled) {
                const hit = document.elementFromPoint(cx, cy);
                reachable = !!hit && (hit === el || el.contains(hit) || (hit.closest && hit.closest(SEL) === el));
              }
              return { ok: info.ok && reachable, tag: info.tag, label: info.label, reason: info.ok && !reachable ? 'obscured' : info.reason, cx, cy, obscured, scrolled };
            })()
            """;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
        try { await wsGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (false, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out"); }
        WarmSession session = null;
        string probeJson = null;
        bool resetSocket = false, releaseNeeded = false, batchStarted = false;
        double clickX = x, clickY = y;
        string button = rightClick ? "right" : "left";
        int clicks = doubleClick ? 2 : 1;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (disposed) return (false, "CDP client disposed");
                var (s, reused) = await AcquireWarmSocketAsync(target.WebSocketDebuggerUrl, timeoutCts.Token).ConfigureAwait(false);
                session = s;
                var probe = await SendOnSocketAsync(session, "Runtime.evaluate",
                    new { expression = probeJs, returnByValue = true }, timeoutCts.Token).ConfigureAwait(false);
                if (!probe.Ok)
                {
                    if (probe.SocketDead)
                    {
                        AbortAndClearWarm();
                        session = null;
                        if (reused && attempt == 0 && !timeoutCts.IsCancellationRequested) continue;
                        resetSocket = true;
                    }
                    return (false, probe.Summary);
                }
                probeJson = probe.RawJson;
                break;
            }
            if (session == null || resetSocket) return (false, "CDP reconnect failed");
            if (!TryParseEvalProbe(probeJson, out bool interactable, out string tag, out string label, out string reason,
                    out double altX, out double altY, out bool obscured, out bool scrolled))
                return (false, "CDP readiness probe parse failed");
            if (!interactable)
                return (false, "not interactable: " + (reason.Length > 0 ? reason : "unavailable"));
            if ((obscured || scrolled) && double.IsFinite(altX) && double.IsFinite(altY) && altX >= 0 && altY >= 0)
            {
                clickX = altX;
                clickY = altY;
            }
            // Batch move + press + release into one pipelined WebSocket burst (one round-trip).
            var cmds = BuildClickCommands(clickX, clickY, button, clicks);
            batchStarted = true;
            var batch = await SendBatchOnSocketAsync(session, cmds, timeoutCts.Token).ConfigureAwait(false);
            if (batch.SocketDead)
            {
                resetSocket = true;
                // All frames were written before the drop; any press may have landed without its release.
                if (clicks > 0) releaseNeeded = true;
            }
            else
            {
                for (int n = 0; n < clicks; n++)
                {
                    int downIdx = 1 + n * 2, upIdx = downIdx + 1;
                    if (downIdx < batch.ItemOk.Length && batch.ItemOk[downIdx] &&
                        !(upIdx < batch.ItemOk.Length && batch.ItemOk[upIdx]))
                        releaseNeeded = true;
                }
            }
            if (batch.ItemOk.Length == 0 || !batch.ItemOk[0])
                return (false, batch.Summaries.Length > 0 && !string.IsNullOrEmpty(batch.Summaries[0]) ? batch.Summaries[0] : "mouse move failed");
            for (int n = 0; n < clicks; n++)
            {
                int downIdx = 1 + n * 2, upIdx = downIdx + 1;
                if (downIdx >= batch.ItemOk.Length || !batch.ItemOk[downIdx])
                    return (false, batch.Summaries.Length > downIdx && !string.IsNullOrEmpty(batch.Summaries[downIdx]) ? batch.Summaries[downIdx] : "mouse press failed");
                if (upIdx >= batch.ItemOk.Length || !batch.ItemOk[upIdx])
                {
                    releaseNeeded = true;
                    return (false, batch.Summaries.Length > upIdx && !string.IsNullOrEmpty(batch.Summaries[upIdx]) ? batch.Summaries[upIdx] : "mouse release failed");
                }
            }
            session.LastUsedTick = Environment.TickCount64;
            string safeLabel = ClipStr(PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(label ?? "")), 48);
            return (true, $"clicked {ClipStr(tag, 12)} \"{safeLabel}\"");
        }
        catch (OperationCanceledException)
        {
            if (batchStarted) releaseNeeded = true;
            resetSocket = true;
            return (false, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out");
        }
        catch (Exception ex)
        {
            if (batchStarted) releaseNeeded = true;
            resetSocket = true;
            return (false, "CDP error: " + ex.Message);
        }
        finally
        {
            if (releaseNeeded && !disposed)
            {
                bool released = false, freshRelease = false;
                try
                {
                    WarmSession rel = session != null && session.IsAlive ? session : null;
                    using var relCts = new CancellationTokenSource(rel != null ? 250 : 800);
                    if (rel == null)
                    {
                        var (fresh, _) = await AcquireWarmSocketAsync(target.WebSocketDebuggerUrl, relCts.Token).ConfigureAwait(false);
                        rel = fresh;
                        freshRelease = true;
                    }
                    if (rel != null)
                    {
                        var relRes = await SendMouseAsync(rel, "mouseReleased", clickX, clickY, button, 1, relCts.Token).ConfigureAwait(false);
                        released = relRes.Ok;
                        if (released)
                        {
                            rel.LastUsedTick = Environment.TickCount64;
                            if (freshRelease) { session = rel; resetSocket = false; }
                        }
                    }
                }
                catch { }
                if (!released) resetSocket = true;
            }
            if (resetSocket || session == null) AbortAndClearWarm();
            else session.LastUsedTick = Environment.TickCount64;
            ResetIdleTimer();
            wsGate.Release();
        }
    }

    // Polls a JS boolean readiness expression on the warm session. The first probe runs immediately, so an
    // already-ready element returns in one round-trip with no fixed sleep; later probes back off adaptively.
    internal async Task<bool> WaitForReadyAsync(int port, string tabId, string expression, int timeoutMs = 800, CancellationToken ct = default)
    {
        if (disposed || !BrowserUrlHelpers.IsValidCdpTabId(tabId) || string.IsNullOrWhiteSpace(expression)) return false;
        if (expression.Length > 2048) return false;
        foreach (char c in expression)
            if (char.IsControl(c)) return false;
        int safePort = Math.Clamp(port, 1024, 65535);
        int budget = Math.Clamp(timeoutMs, 50, 5000);
        long deadline = Environment.TickCount64 + budget;
        var tabs = await GetTabsCachedAsync(safePort, ct).ConfigureAwait(false);
        var target = tabs.FirstOrDefault(t => t.Id == tabId && IsActionableTab(t, safePort));
        if (target == null)
        {
            tabs = await GetTabsCachedAsync(safePort, ct, forceRefresh: true).ConfigureAwait(false);
            target = tabs.FirstOrDefault(t => t.Id == tabId && IsActionableTab(t, safePort));
        }
        if (target == null) return false;
        string wrapped = "!!(" + expression + ")";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(budget + 1000);
        try { await wsGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        WarmSession session = null;
        bool resetSocket = false;
        int delayMs = 25;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (disposed) return false;
                var (s, reused) = await AcquireWarmSocketAsync(target.WebSocketDebuggerUrl, timeoutCts.Token).ConfigureAwait(false);
                session = s;
                bool dead = false;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var probe = await SendOnSocketAsync(session, "Runtime.evaluate",
                        new { expression = wrapped, returnByValue = true }, timeoutCts.Token).ConfigureAwait(false);
                    if (probe.SocketDead)
                    {
                        dead = true;
                        AbortAndClearWarm();
                        session = null;
                        break;
                    }
                    if (probe.Ok && TryParseEvalBool(probe.RawJson, out bool ready) && ready) return true;
                    long remain = deadline - Environment.TickCount64;
                    if (remain <= 0) return false;
                    int wait = (int)Math.Min(remain, delayMs);
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    delayMs = Math.Min(120, delayMs + 25);
                }
                if (dead)
                {
                    if (reused && attempt == 0 && !timeoutCts.IsCancellationRequested) continue;
                    resetSocket = true;
                }
                break;
            }
            return false;
        }
        catch (OperationCanceledException) { resetSocket = true; return false; }
        catch { resetSocket = true; return false; }
        finally
        {
            if (resetSocket || session == null) AbortAndClearWarm();
            else session.LastUsedTick = Environment.TickCount64;
            ResetIdleTimer();
            wsGate.Release();
        }
    }

    internal async Task<(bool Ok, string Summary)> NavigateAsync(int port, string tabId, string url, CancellationToken ct = default)
    {
        if (disposed || !BrowserUrlHelpers.IsValidCdpTabId(tabId) || !BrowserUrlHelpers.IsSafeNavigationUrl(url))
            return (false, "invalid navigation request");
        var result = await SendCommandAsync(port, tabId, null, "Page.navigate", new { url = url.Trim() }, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        return (result.Ok, result.Ok ? "navigated" : result.Summary);
    }

    internal async Task<bool> InsertTextAsync(int port, string tabId, string text, CancellationToken ct = default) =>
        BrowserUrlHelpers.IsValidCdpTabId(tabId) && text != null &&
        (await SendCommandAsync(port, tabId, null, "Input.insertText", new { text }, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false)).Ok;

    /// <summary>
    /// Focuses the editable control at (x,y) via one JS probe, then types with Input.insertText (zero per-key lag)
    /// on the warm CDP WebSocket session. Refuses password/sensitive fields and privacy-shielded windows.
    /// </summary>
    internal static async Task<(bool Ok, string Summary)> TypeInElementAsync(IntPtr hwnd, string text, double x, double y, bool pressEnter = false, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return (false, "empty text");
        if (text.Length > 100_000) return (false, "text too large");
        if (!double.IsFinite(x) || !double.IsFinite(y)) return (false, "invalid coordinates");
        if (hwnd != IntPtr.Zero && PrivacyAppPolicy.IsWindowSensitive(hwnd, out _)) return (false, "privacy shield");
        return await Shared.TypeInElementCoreAsync(hwnd, text, x, y, pressEnter, ct).ConfigureAwait(false);
    }

    async Task<(CdpTabInfo Target, int Port)> ResolveHwndTargetAsync(IntPtr hwnd, CancellationToken ct)
    {
        int safePort = ConfiguredPort;
        string title = hwnd != IntPtr.Zero ? (Actions.WindowTitle(hwnd) ?? "") : "";
        var tabs = await GetTabsCachedAsync(safePort, ct).ConfigureAwait(false);
        var target = ResolveTarget(tabs, safePort, null, title);
        if (target == null)
        {
            tabs = await GetTabsCachedAsync(safePort, ct, forceRefresh: true).ConfigureAwait(false);
            target = ResolveTarget(tabs, safePort, null, title);
        }
        if (target == null && title.Length == 0)
        {
            // No window title to disambiguate (headless/automation callers): use the first local page tab.
            for (int i = 0; i < tabs.Count; i++)
            {
                var t = tabs[i];
                if (t == null || !string.Equals(t.Type, "page", StringComparison.Ordinal)) continue;
                if (!BrowserUrlHelpers.IsValidLocalCdpWebSocketUrl(t.WebSocketDebuggerUrl, safePort)) continue;
                string low = (t.Url ?? "").Trim().ToLowerInvariant();
                if (low.StartsWith("chrome-extension://") || low.StartsWith("edge-extension://") || low.StartsWith("brave-extension://") || low.StartsWith("devtools://")) continue;
                target = t;
                break;
            }
        }
        return (target, safePort);
    }

    async Task<(bool Ok, string Summary)> TypeInElementCoreAsync(IntPtr hwnd, string text, double x, double y, bool pressEnter, CancellationToken ct)
    {
        if (disposed) return (false, "CDP client disposed");
        CdpTabInfo target;
        try { (target, _) = await ResolveHwndTargetAsync(hwnd, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (false, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out"); }
        if (target == null) return (false, "No local CDP browser tab available");
        string xs = JsonSerializer.Serialize(x);
        string ys = JsonSerializer.Serialize(y);
        string focusJs = $$"""
            (() => {
              const x = {{xs}}, y = {{ys}};
              const SEL = 'input,textarea,[contenteditable="true"],[role="textbox"]';
              const isSensitive = (el) => {
                if (!el) return true;
                const tag = (el.tagName || '').toLowerCase();
                const type = (el.getAttribute('type') || '').toLowerCase();
                if (tag === 'input' && type === 'password') return true;
                const ac = (el.getAttribute('autocomplete') || '').toLowerCase().split(/\s+/);
                return ac.some(t => t === 'current-password' || t === 'new-password' || t === 'one-time-code' || t === 'cc-number' || t === 'cc-csc');
              };
              const top = document.elementFromPoint(x, y);
              if (!top) return { ok: false, reason: 'no-element', tag: '', label: '', cx: x, cy: y, obscured: false, scrolled: false };
              const el = top.closest ? top.closest(SEL) : null;
              if (!el) return { ok: false, reason: 'no-input', tag: '', label: '', cx: x, cy: y, obscured: false, scrolled: false };
              const read = () => {
                const r = el.getBoundingClientRect();
                const st = getComputedStyle(el);
                const disabled = el.disabled === true || el.readOnly === true || el.getAttribute('aria-disabled') === 'true' || el.getAttribute('aria-readonly') === 'true';
                const visible = r.width >= 2 && r.height >= 2 && st.visibility !== 'hidden' && st.display !== 'none' && parseFloat(st.opacity || '1') > 0.01;
                const inView = r.left < innerWidth && r.right > 0 && r.top < innerHeight && r.bottom > 0;
                const tag = (el.tagName || '').toLowerCase();
                const label = (el.getAttribute('aria-label') || el.getAttribute('placeholder') || el.getAttribute('title') || el.name || '').replace(/\s+/g, ' ').trim().slice(0, 48);
                return { ok: visible && inView && !disabled, tag, label, reason: !visible ? 'hidden' : !inView ? 'offscreen' : disabled ? 'disabled' : '', r };
              };
              let info = read();
              let scrolled = false;
              if (!info.ok && info.reason === 'offscreen' && typeof el.scrollIntoView === 'function') {
                try { el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'auto' }); scrolled = true; info = read(); } catch (e) {}
              }
              let reason = info.reason;
              if (info.ok) {
                if (isSensitive(el)) reason = 'sensitive';
                else {
                  try { el.focus({ preventScroll: true }); } catch (e) { try { el.focus(); } catch (e2) {} }
                  const active = document.activeElement;
                  const accepted = active === el || !!(active && el.contains && el.contains(active)) || !!(el.isContentEditable && active && active.isContentEditable);
                  if (!accepted) reason = 'focus-rejected';
                  else {
                    try {
                      const tag = (el.tagName || '').toLowerCase();
                      if (tag === 'input' || tag === 'textarea') {
                        const len = (el.value || '').length;
                        if (typeof el.setSelectionRange === 'function') el.setSelectionRange(len, len);
                      } else if (el.isContentEditable) {
                        const range = document.createRange();
                        range.selectNodeContents(el);
                        range.collapse(false);
                        const sel = window.getSelection();
                        if (sel) { sel.removeAllRanges(); sel.addRange(range); }
                      }
                    } catch (e) {}
                  }
                }
              }
              const cx = Math.max(0, Math.min(innerWidth - 1, Math.round(info.r.left + info.r.width / 2)));
              const cy = Math.max(0, Math.min(innerHeight - 1, Math.round(info.r.top + info.r.height / 2)));
              return { ok: info.ok && reason === '', tag: info.tag, label: info.label, reason: reason, cx, cy, obscured: false, scrolled };
            })()
            """;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
        try { await wsGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (false, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out"); }
        WarmSession session = null;
        bool resetSocket = false;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (disposed) return (false, "CDP client disposed");
                var (s, reused) = await AcquireWarmSocketAsync(target.WebSocketDebuggerUrl, timeoutCts.Token).ConfigureAwait(false);
                session = s;
                var probe = await SendOnSocketAsync(session, "Runtime.evaluate",
                    new { expression = focusJs, returnByValue = true }, timeoutCts.Token).ConfigureAwait(false);
                if (!probe.Ok)
                {
                    if (probe.SocketDead)
                    {
                        AbortAndClearWarm();
                        session = null;
                        if (reused && attempt == 0 && !timeoutCts.IsCancellationRequested) continue;
                        resetSocket = true;
                    }
                    return (false, probe.Summary);
                }
                if (!TryParseEvalProbe(probe.RawJson, out bool focusOk, out string tag, out string label, out string reason,
                        out _, out _, out _, out _))
                    return (false, "CDP focus probe parse failed");
                if (!focusOk) return (false, "focus failed: " + (reason.Length > 0 ? reason : "unavailable"));
                var cmds = new List<(string Method, object Parameters)>(pressEnter ? 3 : 1)
                {
                    ("Input.insertText", new { text }),
                };
                if (pressEnter)
                {
                    cmds.Add(("Input.dispatchKeyEvent", new { type = "keyDown", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13, text = "\r" }));
                    cmds.Add(("Input.dispatchKeyEvent", new { type = "keyUp", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13 }));
                }
                var batch = await SendBatchOnSocketAsync(session, cmds, timeoutCts.Token).ConfigureAwait(false);
                if (batch.SocketDead) resetSocket = true;
                bool allOk = batch.ItemOk.Length == cmds.Count;
                for (int i = 0; i < batch.ItemOk.Length && allOk; i++) if (!batch.ItemOk[i]) allOk = false;
                if (!allOk)
                {
                    string err = batch.Summaries.Length > 0 && !string.IsNullOrEmpty(batch.Summaries[0]) ? batch.Summaries[0] : "insertText failed";
                    return (false, err);
                }
                session.LastUsedTick = Environment.TickCount64;
                string safeLabel = ClipStr(PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(label ?? "")), 48);
                string summary = $"typed {text.Length} chars into {tag}" + (safeLabel.Length > 0 ? $" \"{safeLabel}\"" : "") + (pressEnter ? " + Enter" : "");
                return (true, summary);
            }
            return (false, "CDP reconnect failed");
        }
        catch (OperationCanceledException)
        {
            resetSocket = true;
            return (false, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out");
        }
        catch (Exception ex)
        {
            resetSocket = true;
            return (false, "CDP error: " + ex.Message);
        }
        finally
        {
            if (resetSocket || session == null) AbortAndClearWarm();
            else session.LastUsedTick = Environment.TickCount64;
            ResetIdleTimer();
            wsGate.Release();
        }
    }

    /// <summary>
    /// Single-RTT DOM state comparison (URL/title/focus/value hash/element count) against a prior snapshot
    /// (SnapshotDomAsync payload or state JSON) without taking a screenshot. Never returns raw field values.
    /// </summary>
    internal static async Task<(bool Changed, string Summary)> VerifyActionByDomAsync(IntPtr hwnd, string beforeSnapshotJson, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(beforeSnapshotJson)) return (false, "missing before snapshot");
        if (hwnd != IntPtr.Zero && PrivacyAppPolicy.IsWindowSensitive(hwnd, out _)) return (false, "privacy shield");
        if (!TryParseDomState(beforeSnapshotJson, out DomState before)) return (false, "invalid before snapshot");
        return await Shared.VerifyActionByDomCoreAsync(hwnd, before, ct).ConfigureAwait(false);
    }

    async Task<(bool Changed, string Summary)> VerifyActionByDomCoreAsync(IntPtr hwnd, DomState before, CancellationToken ct)
    {
        if (disposed) return (false, "CDP client disposed");
        CdpTabInfo target;
        try { (target, _) = await ResolveHwndTargetAsync(hwnd, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (false, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out"); }
        if (target == null) return (false, "No local CDP browser tab available");
        string stateJs = """
            (() => {
              const active = document.activeElement;
              const isSensitive = (el) => {
                if (!el) return false;
                const tag = (el.tagName || '').toLowerCase();
                if (tag === 'input' && (el.getAttribute('type') || '').toLowerCase() === 'password') return true;
                const ac = (el.getAttribute('autocomplete') || '').toLowerCase().split(/\s+/);
                return ac.some(t => t === 'current-password' || t === 'new-password' || t === 'one-time-code' || t === 'cc-number' || t === 'cc-csc');
              };
              let focusTag = '', focusType = '', focusLabel = '', focusLen = 0, focusHash = 0, focusSensitive = false;
              if (active && active !== document.body && active !== document.documentElement) {
                focusTag = (active.tagName || '').toLowerCase();
                focusType = (active.getAttribute('type') || '').toLowerCase();
                focusLabel = (active.getAttribute('aria-label') || active.getAttribute('placeholder') || active.name || '').replace(/\s+/g, ' ').trim().slice(0, 48);
                focusSensitive = isSensitive(active);
                if (!focusSensitive) {
                  let val = '';
                  if (typeof active.value === 'string') val = active.value;
                  else if (active.isContentEditable) val = active.innerText || '';
                  focusLen = val.length;
                  let h = 2166136261 >>> 0;
                  for (let i = 0; i < val.length; i++) { h ^= val.charCodeAt(i); h = Math.imul(h, 16777619) >>> 0; }
                  focusHash = h;
                }
              }
              const SEL = 'a,button,input,textarea,select,[role="button"],[contenteditable="true"]';
              let count = 0;
              try { count = document.querySelectorAll(SEL).length; } catch (e) {}
              const docEl = document.documentElement;
              const activeTag = active ? (active.tagName || '').toLowerCase() : '';
              const activeEditable = !!active && (active.isContentEditable || activeTag === 'input' || activeTag === 'textarea');
              const focused = active && active !== document.body && active !== document.documentElement
                ? (active.getAttribute('aria-label') || (!activeEditable ? active.innerText : '') || active.getAttribute('placeholder') || active.name || activeTag).replace(/\s+/g, ' ').trim().slice(0, 48)
                : '';
              return JSON.stringify({
                url: String(location.href || '').slice(0, 512),
                title: String(document.title || '').slice(0, 160),
                ready: document.readyState || '',
                focused,
                focusTag, focusType, focusLabel, focusLen, focusHash, focusSensitive,
                count,
                scrollX: Math.round(window.scrollX || 0),
                scrollY: Math.round(window.scrollY || 0),
                docW: docEl ? docEl.scrollWidth : 0,
                docH: docEl ? docEl.scrollHeight : 0
              });
            })()
            """;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
        try { await wsGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (false, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out"); }
        WarmSession session = null;
        bool resetSocket = false;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (disposed) return (false, "CDP client disposed");
                var (s, reused) = await AcquireWarmSocketAsync(target.WebSocketDebuggerUrl, timeoutCts.Token).ConfigureAwait(false);
                session = s;
                var probe = await SendOnSocketAsync(session, "Runtime.evaluate",
                    new { expression = stateJs, returnByValue = true }, timeoutCts.Token).ConfigureAwait(false);
                if (!probe.Ok)
                {
                    if (probe.SocketDead)
                    {
                        AbortAndClearWarm();
                        session = null;
                        if (reused && attempt == 0 && !timeoutCts.IsCancellationRequested) continue;
                        resetSocket = true;
                    }
                    return (false, probe.Summary);
                }
                if (!TryParseEvalStringValue(probe.RawJson, out string stateJson) || !TryParseDomState(stateJson, out DomState cur))
                    return (false, "CDP DOM state parse failed");
                session.LastUsedTick = Environment.TickCount64;
                var diffs = new List<string>(4);
                if (before.HasUrl && !string.Equals(before.Url, cur.Url, StringComparison.Ordinal)) diffs.Add("url");
                if (before.HasTitle && !string.Equals(before.Title, cur.Title, StringComparison.Ordinal)) diffs.Add("title");
                bool focusChanged = false;
                if (before.HasFocus && !string.Equals(before.Focused, cur.Focused, StringComparison.Ordinal)) focusChanged = true;
                if (before.HasFocusDetail &&
                    (!string.Equals(before.FocusTag, cur.FocusTag, StringComparison.Ordinal) ||
                     !string.Equals(before.FocusType, cur.FocusType, StringComparison.Ordinal) ||
                     !string.Equals(before.FocusLabel, cur.FocusLabel, StringComparison.Ordinal))) focusChanged = true;
                if (focusChanged) diffs.Add("focus");
                if (before.HasValue &&
                    (before.FocusSensitive != cur.FocusSensitive || before.FocusLen != cur.FocusLen || before.FocusHash != cur.FocusHash))
                    diffs.Add("value");
                if (before.HasCount && before.Count != cur.Count)
                    diffs.Add($"elements {before.Count}->{cur.Count}");
                if (diffs.Count == 0) return (false, "DOM unchanged");
                return (true, "DOM changed: " + string.Join(", ", diffs));
            }
            return (false, "CDP reconnect failed");
        }
        catch (OperationCanceledException)
        {
            resetSocket = true;
            return (false, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out");
        }
        catch (Exception ex)
        {
            resetSocket = true;
            return (false, "CDP error: " + ex.Message);
        }
        finally
        {
            if (resetSocket || session == null) AbortAndClearWarm();
            else session.LastUsedTick = Environment.TickCount64;
            ResetIdleTimer();
            wsGate.Release();
        }
    }

    sealed class DomState
    {
        public bool HasUrl, HasTitle, HasReady, HasFocus, HasFocusDetail, HasValue, HasCount, HasScroll;
        public string Url = "", Title = "", Ready = "", Focused = "", FocusTag = "", FocusType = "", FocusLabel = "";
        public double FocusLen, FocusHash, ScrollX, ScrollY, DocW, DocH;
        public bool FocusSensitive;
        public int Count;
    }

    static bool TryGetStrProp(JsonElement obj, string prop, out string value)
    {
        value = "";
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString() ?? "";
            return true;
        }
        return false;
    }

    static bool TryGetNumProp(JsonElement obj, string prop, out double value)
    {
        value = 0;
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d))
        {
            value = d;
            return true;
        }
        return false;
    }

    static bool TryParseEvalStringValue(string rawJson, out string value)
    {
        value = null;
        if (string.IsNullOrEmpty(rawJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("result", out var res) ||
                !res.TryGetProperty("result", out var inner) ||
                !inner.TryGetProperty("value", out var val) || val.ValueKind != JsonValueKind.String) return false;
            value = val.GetString() ?? "";
            return true;
        }
        catch { return false; }
    }

    static bool TryParseDomState(string json, out DomState state)
    {
        state = null;
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxCdpJsonBytes) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            JsonElement src = root;
            bool hasState = false;
            if (root.TryGetProperty("state", out var stateEl) && stateEl.ValueKind == JsonValueKind.Object)
            {
                src = stateEl;
                hasState = true;
            }
            var s = new DomState();
            bool any = false;
            if (TryGetStrProp(src, "url", out string url))
            {
                s.Url = ClipStr(BrowserUrlHelpers.SanitizedTabUrl(url), 512);
                s.HasUrl = true;
                any = true;
            }
            if (TryGetStrProp(src, "title", out string title))
            {
                s.Title = ClipStr(PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(title)), 160);
                s.HasTitle = true;
                any = true;
            }
            if (TryGetStrProp(src, "ready", out string ready))
            {
                s.Ready = ClipStr(ready, 16);
                s.HasReady = true;
                any = true;
            }
            if (TryGetStrProp(src, "focused", out string focused))
            {
                s.Focused = ClipStr(PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(focused)), 48);
                s.HasFocus = true;
                any = true;
            }
            if (src.TryGetProperty("focusTag", out _) || src.TryGetProperty("focusType", out _) || src.TryGetProperty("focusLabel", out _))
            {
                s.FocusTag = ClipStr(GetStr(src, "focusTag"), 12);
                s.FocusType = ClipStr(GetStr(src, "focusType"), 20);
                s.FocusLabel = ClipStr(PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(GetStr(src, "focusLabel"))), 48);
                s.HasFocusDetail = true;
                any = true;
            }
            if (src.TryGetProperty("focusLen", out _) || src.TryGetProperty("focusHash", out _) || src.TryGetProperty("focusSensitive", out _))
            {
                s.FocusLen = GetNum(src, "focusLen");
                s.FocusHash = GetNum(src, "focusHash");
                s.FocusSensitive = GetBool(src, "focusSensitive");
                s.HasValue = true;
                any = true;
            }
            bool oldSnapshot = !hasState && (root.TryGetProperty("elements", out _) || root.TryGetProperty("viewport", out _));
            if (!oldSnapshot && TryGetNumProp(src, "count", out double cnt))
            {
                s.Count = cnt >= 0 && cnt <= 1_000_000 ? (int)Math.Round(cnt) : 0;
                s.HasCount = true;
                any = true;
            }
            if (TryGetNumProp(src, "scrollX", out double sx))
            {
                s.ScrollX = sx;
                TryGetNumProp(src, "scrollY", out s.ScrollY);
                TryGetNumProp(src, "docW", out s.DocW);
                TryGetNumProp(src, "docH", out s.DocH);
                s.HasScroll = true;
                any = true;
            }
            else if (root.TryGetProperty("scroll", out var scrollEl) && scrollEl.ValueKind == JsonValueKind.Object)
            {
                s.ScrollX = GetNum(scrollEl, "x");
                s.ScrollY = GetNum(scrollEl, "y");
                s.DocW = GetNum(scrollEl, "docW");
                s.DocH = GetNum(scrollEl, "docH");
                s.HasScroll = true;
                any = true;
            }
            if (!any) return false;
            state = s;
            return true;
        }
        catch { return false; }
    }

    internal async Task<(bool Ok, string FullJson, string Summary)> SendCommandAsync(
        int port, string tabId, string preferredTitle, string method, object parameters, TimeSpan timeout, CancellationToken ct)
    {
        if (disposed) return (false, null, "CDP client disposed");
        int safePort = Math.Clamp(port, 1024, 65535);
        if (timeout <= TimeSpan.Zero) timeout = TimeSpan.FromSeconds(4);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var tabs = await GetTabsCachedAsync(safePort, timeoutCts.Token).ConfigureAwait(false);
        var target = ResolveTarget(tabs, safePort, tabId, preferredTitle);
        if (target == null)
        {
            tabs = await GetTabsCachedAsync(safePort, timeoutCts.Token, forceRefresh: true).ConfigureAwait(false);
            target = ResolveTarget(tabs, safePort, tabId, preferredTitle);
        }
        if (target == null)
            return (false, null, "No local CDP browser tab available");
        try { await wsGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (false, null, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out"); }
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (disposed) return (false, null, "CDP client disposed");
                if (attempt > 0)
                {
                    tabs = await GetTabsCachedAsync(safePort, timeoutCts.Token, forceRefresh: true).ConfigureAwait(false);
                    target = ResolveTarget(tabs, safePort, tabId, preferredTitle);
                    if (target == null) return (false, null, "No local CDP browser tab available");
                }
                bool reused = false;
                try
                {
                    var (session, wasReused) = await AcquireWarmSocketAsync(target.WebSocketDebuggerUrl, timeoutCts.Token).ConfigureAwait(false);
                    reused = wasReused;
                    var result = await SendOnSocketAsync(session, method, parameters, timeoutCts.Token).ConfigureAwait(false);
                    if (result.SocketDead)
                    {
                        AbortAndClearWarm();
                        if (reused && attempt == 0 && !timeoutCts.IsCancellationRequested && !disposed) continue;
                        return (false, result.RawJson, result.Summary);
                    }
                    session.LastUsedTick = Environment.TickCount64;
                    return (result.Ok, result.RawJson, result.Summary);
                }
                catch (OperationCanceledException)
                {
                    AbortAndClearWarm();
                    return (false, null, ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out");
                }
                catch (Exception ex)
                {
                    AbortAndClearWarm();
                    if (reused && attempt == 0 && !timeoutCts.IsCancellationRequested && !disposed) continue;
                    return (false, null, "CDP error: " + ex.Message);
                }
            }
            return (false, null, "CDP reconnect failed");
        }
        finally
        {
            ResetIdleTimer();
            wsGate.Release();
        }
    }

    internal async Task<(bool Ok, string[] Results, string Summary)> SendBatchAsync(
        int port, string tabId, string preferredTitle, IReadOnlyList<(string Method, object Parameters)> commands,
        TimeSpan timeout, CancellationToken ct = default)
    {
        if (disposed) return (false, [], "CDP client disposed");
        if (commands == null || commands.Count == 0) return (false, [], "empty CDP batch");
        if (commands.Count > 64) return (false, [], "CDP batch too large");
        int safePort = Math.Clamp(port, 1024, 65535);
        if (timeout <= TimeSpan.Zero) timeout = TimeSpan.FromSeconds(4);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var tabs = await GetTabsCachedAsync(safePort, timeoutCts.Token).ConfigureAwait(false);
        var target = ResolveTarget(tabs, safePort, tabId, preferredTitle);
        if (target == null)
        {
            tabs = await GetTabsCachedAsync(safePort, timeoutCts.Token, forceRefresh: true).ConfigureAwait(false);
            target = ResolveTarget(tabs, safePort, tabId, preferredTitle);
        }
        if (target == null) return (false, [], "No local CDP browser tab available");
        try { await wsGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (false, [], ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out"); }
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (disposed) return (false, [], "CDP client disposed");
                if (attempt > 0)
                {
                    tabs = await GetTabsCachedAsync(safePort, timeoutCts.Token, forceRefresh: true).ConfigureAwait(false);
                    target = ResolveTarget(tabs, safePort, tabId, preferredTitle);
                    if (target == null) return (false, [], "No local CDP browser tab available");
                }
                bool reused = false;
                try
                {
                    var (session, wasReused) = await AcquireWarmSocketAsync(target.WebSocketDebuggerUrl, timeoutCts.Token).ConfigureAwait(false);
                    reused = wasReused;
                    var batch = await SendBatchOnSocketAsync(session, commands, timeoutCts.Token).ConfigureAwait(false);
                    if (batch.SocketDead)
                    {
                        AbortAndClearWarm();
                        if (reused && attempt == 0 && !timeoutCts.IsCancellationRequested && !disposed) continue;
                        return (false, batch.RawJsons ?? [], "CDP WebSocket closed");
                    }
                    bool ok = true;
                    for (int i = 0; i < batch.ItemOk.Length; i++) if (!batch.ItemOk[i]) { ok = false; break; }
                    session.LastUsedTick = Environment.TickCount64;
                    return (ok, batch.RawJsons ?? [], ok ? $"batch ok ({commands.Count})" : "CDP batch command failed");
                }
                catch (OperationCanceledException)
                {
                    AbortAndClearWarm();
                    return (false, [], ct.IsCancellationRequested ? "CDP cancelled" : "CDP timed out");
                }
                catch (Exception ex)
                {
                    AbortAndClearWarm();
                    if (reused && attempt == 0 && !timeoutCts.IsCancellationRequested && !disposed) continue;
                    return (false, [], "CDP error: " + ex.Message);
                }
            }
            return (false, [], "CDP reconnect failed");
        }
        finally
        {
            ResetIdleTimer();
            wsGate.Release();
        }
    }

    async Task<(bool[] ItemOk, string[] RawJsons, string[] Summaries, bool SocketDead)> SendBatchOnSocketAsync(
        WarmSession session, IReadOnlyList<(string Method, object Parameters)> commands, CancellationToken ct)
    {
        var ws = session.Ws;
        var recvBuf = session.RecvBuf;
        var msgStream = session.MsgStream;
        int n = commands.Count;
        var ids = new int[n];
        var pending = new Dictionary<int, int>(n);
        for (int i = 0; i < n; i++)
        {
            int id = NextRequestId();
            ids[i] = id;
            pending[id] = i;
        }
        // Pipeline every frame before reading any reply: one network round-trip for the whole batch.
        for (int i = 0; i < n; i++)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { id = ids[i], method = commands[i].Method, @params = commands[i].Parameters });
            await ws.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        var itemOk = new bool[n];
        var raws = new string[n];
        var sums = new string[n];
        int remaining = n;
        while (remaining > 0 && ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            msgStream.SetLength(0);
            ValueWebSocketReceiveResult recv;
            do
            {
                recv = await ws.ReceiveAsync(recvBuf.AsMemory(), ct).ConfigureAwait(false);
                if (recv.MessageType == WebSocketMessageType.Close) return (itemOk, raws, sums, true);
                if (msgStream.Length + recv.Count > MaxCdpMessageBytes) return (itemOk, raws, sums, true);
                msgStream.Write(recvBuf, 0, recv.Count);
            } while (!recv.EndOfMessage);
            if (recv.MessageType is not (WebSocketMessageType.Text or WebSocketMessageType.Binary)) continue;
            string rawText = Encoding.UTF8.GetString(msgStream.GetBuffer(), 0, (int)msgStream.Length);
            if (msgStream.Capacity > MsgStreamShrinkThreshold)
            {
                msgStream.SetLength(0);
                msgStream.Capacity = RecvBufferBytes;
            }
            if (!TryParseCdpResponse(rawText, out int msgId, out bool parsedOk, out string parsedSummary, MaxCdpMessageBytes)) continue;
            if (msgId < 0 || !pending.TryGetValue(msgId, out int idx)) continue;
            pending.Remove(msgId);
            itemOk[idx] = parsedOk;
            raws[idx] = rawText;
            sums[idx] = parsedSummary;
            remaining--;
        }
        return (itemOk, raws, sums, remaining > 0);
    }

    async Task<(bool Ok, string RawJson, string Summary, bool SocketDead)> SendOnSocketAsync(
        WarmSession session, string method, object parameters, CancellationToken ct)
    {
        var ws = session.Ws;
        var recvBuf = session.RecvBuf;
        var msgStream = session.MsgStream;
        int reqId = NextRequestId();
        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(new { id = reqId, method, @params = parameters });
        await ws.SendAsync(payloadBytes.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            msgStream.SetLength(0);
            ValueWebSocketReceiveResult recv;
            do
            {
                recv = await ws.ReceiveAsync(recvBuf.AsMemory(), ct).ConfigureAwait(false);
                if (recv.MessageType == WebSocketMessageType.Close) return (false, null, "CDP WebSocket closed", true);
                if (msgStream.Length + recv.Count > MaxCdpMessageBytes) return (false, null, "CDP response too large", true);
                msgStream.Write(recvBuf, 0, recv.Count);
            } while (!recv.EndOfMessage);
            if (recv.MessageType is not (WebSocketMessageType.Text or WebSocketMessageType.Binary)) continue;
            string rawText = Encoding.UTF8.GetString(msgStream.GetBuffer(), 0, (int)msgStream.Length);
            if (msgStream.Capacity > MsgStreamShrinkThreshold)
            {
                msgStream.SetLength(0);
                msgStream.Capacity = RecvBufferBytes;
            }
            if (!TryParseCdpResponse(rawText, out int msgId, out bool parsedOk, out string parsedSummary, MaxCdpMessageBytes) || msgId != reqId) continue;
            return (parsedOk, rawText, parsedSummary, false);
        }
        return (false, null, "CDP WebSocket closed before reply", true);
    }

    static bool TryParseEvalBool(string rawJson, out bool value)
    {
        value = false;
        if (string.IsNullOrEmpty(rawJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("result", out var res)) return false;
            if (!res.TryGetProperty("result", out var inner)) return false;
            if (!inner.TryGetProperty("value", out var val)) return false;
            if (val.ValueKind == JsonValueKind.True) { value = true; return true; }
            if (val.ValueKind == JsonValueKind.False) { value = false; return true; }
            return false;
        }
        catch { return false; }
    }

    static bool TryParseEvalProbe(string rawJson, out bool ok, out string tag, out string label, out string reason,
        out double cx, out double cy, out bool obscured, out bool scrolled)
    {
        ok = false;
        tag = "";
        label = "";
        reason = "";
        cx = double.NaN;
        cy = double.NaN;
        obscured = false;
        scrolled = false;
        if (string.IsNullOrEmpty(rawJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("result", out var res)) return false;
            if (!res.TryGetProperty("result", out var inner)) return false;
            if (!inner.TryGetProperty("value", out var val) || val.ValueKind != JsonValueKind.Object) return false;
            if (val.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True) ok = true;
            if (val.TryGetProperty("tag", out var tagEl) && tagEl.ValueKind == JsonValueKind.String) tag = tagEl.GetString() ?? "";
            if (val.TryGetProperty("label", out var labelEl) && labelEl.ValueKind == JsonValueKind.String) label = labelEl.GetString() ?? "";
            if (val.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String) reason = reasonEl.GetString() ?? "";
            if (val.TryGetProperty("cx", out var cxEl) && cxEl.ValueKind == JsonValueKind.Number && cxEl.TryGetDouble(out double cxv) && double.IsFinite(cxv)) cx = cxv;
            if (val.TryGetProperty("cy", out var cyEl) && cyEl.ValueKind == JsonValueKind.Number && cyEl.TryGetDouble(out double cyv) && double.IsFinite(cyv)) cy = cyv;
            if (val.TryGetProperty("obscured", out var obEl) && obEl.ValueKind == JsonValueKind.True) obscured = true;
            if (val.TryGetProperty("scrolled", out var scEl) && scEl.ValueKind == JsonValueKind.True) scrolled = true;
            return true;
        }
        catch { return false; }
    }

    static string ClipStr(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
        int cut = max;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    static double GetNum(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) &&
        el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d) ? d : 0;

    static bool GetBool(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.True;

    static JsonElement GetObj(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Object ? el : default;

    static string GetStr(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0) return;
        try { idleTimer.Dispose(); } catch { }
        // Abort immediately so any in-flight ReceiveAsync/SendAsync unblocks instead of deadlocking Dispose.
        AbortAndClearWarm();
        try { http.Dispose(); } catch { }
    }
}
