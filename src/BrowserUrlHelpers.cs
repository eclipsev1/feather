// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Browser/BrowserUrlHelpers.cs).
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

internal sealed record CdpTabInfo(string Id, string Title, string Url, string Type, string WebSocketDebuggerUrl);

internal static class BrowserUrlHelpers
{
    static readonly Dictionary<string, string> SpokenBrandHostMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["youtube"] = "youtube.com", ["google"] = "google.com", ["gmail"] = "mail.google.com",
        ["github"] = "github.com", ["reddit"] = "reddit.com", ["twitter"] = "x.com",
        ["linkedin"] = "linkedin.com", ["wikipedia"] = "wikipedia.org", ["chatgpt"] = "chatgpt.com",
        ["claude"] = "claude.ai", ["openai"] = "openai.com", ["twitch"] = "twitch.tv",
        ["netflix"] = "netflix.com", ["amazon"] = "amazon.com", ["instagram"] = "instagram.com",
        ["spotify"] = "spotify.com", ["crazygames"] = "crazygames.com", ["canva"] = "canva.com",
        ["figma"] = "figma.com", ["notion"] = "notion.so", ["linear"] = "linear.app",
        ["vercel"] = "vercel.com", ["stripe"] = "stripe.com",
    };

    static readonly string[] BlankTabPrefixes =
        ["chrome://newtab", "brave://newtab", "edge://newtab", "about:blank", "about:newtab", "favorites://", "arc://newtab"];
    static readonly string[] SearchTabMarkers =
        ["google.com/search", "bing.com/search", "duckduckgo.com/?q=", "search.brave.com/search"];
    static readonly string[] MergedNavVerbPrefixes = ["open", "visit", "goto"];
    static readonly HashSet<string> OpenPrefixRealBrands = new(StringComparer.OrdinalIgnoreCase)
        { "ai", "router", "source", "streetmap", "collective", "vpn", "ssl", "jdk", "sea", "table", "office" };

    static readonly Regex BareDomainRx = new(
        @"(?<![@\w/])(?:[a-z0-9](?:[a-z0-9\-]{0,61}[a-z0-9])?\.)+(?:com|org|net|io|ai|dev|app|co|gg|tv|gov|edu|so|me|uk|de|jp|fr|ca|au|xyz|info|biz|tech|cloud|news|sh|rs|to|ly|page|site|online|store|live|fm)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static IReadOnlyDictionary<string, string> SpokenBrandHosts => SpokenBrandHostMap;
    static int ClampedPort(int port) => Math.Clamp(port, 1024, 65535);

    static string NormalizeHost(string host)
    {
        string low = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (low.StartsWith("www.", StringComparison.Ordinal) && low[4..].Contains('.')) return low[4..];
        if (low.StartsWith("m.", StringComparison.Ordinal) && low[2..].Contains('.')) return low[2..];
        return low;
    }

    /// <summary>Repairs STT-merged site commands such as "openchess.com" -> "chess.com" while keeping real "open*" brands.</summary>
    internal static string RepairMergedDomain(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw ?? "";
        try
        {
            return BareDomainRx.Replace(raw, m =>
            {
                string full = m.Value;
                int dot = full.IndexOf('.');
                if (dot <= 0) return full;
                string label = full[..dot].ToLowerInvariant();
                foreach (string verb in MergedNavVerbPrefixes)
                {
                    if (label.StartsWith(verb, StringComparison.Ordinal) && label.Length > verb.Length + 2)
                    {
                        string rest = label[verb.Length..];
                        if (verb == "open" && OpenPrefixRealBrands.Contains(rest)) return full;
                        return rest + full[dot..];
                    }
                }
                return full;
            });
        }
        catch (RegexMatchTimeoutException)
        {
            return raw;
        }
    }

    internal static bool TabUrlMatchesHost(string tabUrl, string targetUrlOrHost)
    {
        if (string.IsNullOrWhiteSpace(tabUrl) || string.IsNullOrWhiteSpace(targetUrlOrHost)) return false;
        string target = targetUrlOrHost.Trim();
        if (!target.Contains("://", StringComparison.Ordinal)) target = "https://" + target;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var tUri) || string.IsNullOrEmpty(tUri.Host)) return false;
        if (!string.IsNullOrEmpty(tUri.UserInfo)) return false;
        if (!Uri.TryCreate(tabUrl.Trim(), UriKind.Absolute, out var tabUri) || string.IsNullOrEmpty(tabUri.Host)) return false;
        if (tabUri.Scheme is not ("http" or "https")) return false;
        return string.Equals(NormalizeHost(tabUri.Host), NormalizeHost(tUri.Host), StringComparison.Ordinal);
    }

    internal static bool IsDisposableBrowserTabUrl(string url)
    {
        string low = (url ?? "").Trim().ToLowerInvariant();
        if (low.Length == 0) return true;
        foreach (string p in BlankTabPrefixes) if (low.StartsWith(p, StringComparison.Ordinal)) return true;
        foreach (string m in SearchTabMarkers) if (low.Contains(m, StringComparison.Ordinal)) return true;
        return false;
    }

    internal static bool IsValidCdpTabId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128) return false;
        foreach (char c in id) if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return false;
        return true;
    }

    internal static bool IsValidLocalCdpWebSocketUrl(string wsUrl, int expectedPort) =>
        TryParseLocalCdpWebSocketUrl(wsUrl, out int port) && port == ClampedPort(expectedPort);

    static bool TryParseLocalCdpWebSocketUrl(string wsUrl, out int port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(wsUrl)) return false;
        string trimmed = wsUrl.Trim();
        if (trimmed.Length > 512) return false;
        // No embedded whitespace/control chars: prevents header/path smuggling through Uri normalization.
        foreach (char c in trimmed)
            if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
        if (trimmed.Contains('?') || trimmed.Contains('#') || trimmed.Contains('\\')) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        string host = uri.DnsSafeHost.Trim('[', ']').ToLowerInvariant();
        string expectedAuthority;
        if (host == "127.0.0.1") expectedAuthority = "127.0.0.1:" + uri.Port;
        else if (host == "localhost") expectedAuthority = "localhost:" + uri.Port;
        else if (host == "::1") expectedAuthority = "[::1]:" + uri.Port;
        else return false;
        if (uri.Port is < 1024 or > 65535) return false;
        int sep = trimmed.IndexOf("://", StringComparison.Ordinal);
        int authEnd = sep >= 0 ? trimmed.IndexOf('/', sep + 3) : -1;
        if (authEnd < 0) return false;
        string authority = trimmed[(sep + 3)..authEnd];
        if (!string.Equals(authority, expectedAuthority, StringComparison.OrdinalIgnoreCase)) return false;
        const string pagePrefix = "/devtools/page/";
        string rawPath = trimmed[authEnd..];
        if (!rawPath.StartsWith(pagePrefix, StringComparison.Ordinal)) return false;
        if (!string.Equals(uri.AbsolutePath, rawPath, StringComparison.Ordinal)) return false;
        if (!IsValidCdpTabId(rawPath[pagePrefix.Length..])) return false;
        port = uri.Port;
        return true;
    }

    // Navigation URLs must be plain http(s) with a host and no embedded credentials.
    internal static bool IsSafeNavigationUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        string trimmed = url.Trim();
        if (trimmed.Length > 4096) return false;
        foreach (char c in trimmed)
            if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
        if (trimmed.Contains('\\') || trimmed.Contains('"') || trimmed.Contains('\'')) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        if (string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        return true;
    }

    internal static string SanitizedTabUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            int cut = url.IndexOfAny(['?', '#']);
            string clean = cut >= 0 ? url[..cut] : url;
            // Malformed URLs can still carry credentials or token parameters; redact before truncating.
            clean = WorldState.SanitizeUrl(clean);
            return ClipSafe(clean, 70);
        }
        string sanitized;
        try
        {
            if (uri.Scheme is "http" or "https" or "ws" or "wss" && !string.IsNullOrEmpty(uri.Host))
                sanitized = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
            else
            {
                // Non-HTTP schemes (e.g. ftp) can fold ?/# into AbsolutePath as %3F/%23; strip them before returning.
                sanitized = new UriBuilder(uri) { Query = "", Fragment = "", UserName = "", Password = "" }.Uri.GetLeftPart(UriPartial.Path);
                int q = sanitized.IndexOfAny(['?', '#']);
                int encQ = sanitized.IndexOf("%3F", StringComparison.OrdinalIgnoreCase);
                int encF = sanitized.IndexOf("%23", StringComparison.OrdinalIgnoreCase);
                int cut = sanitized.Length;
                if (q >= 0 && q < cut) cut = q;
                if (encQ >= 0 && encQ < cut) cut = encQ;
                if (encF >= 0 && encF < cut) cut = encF;
                if (cut < sanitized.Length) sanitized = sanitized[..cut];
            }
        }
        catch
        {
            sanitized = uri.Scheme + ":";
        }
        sanitized = WorldState.SanitizeUrl(sanitized);
        return ClipSafe(sanitized, 70);
    }

    static string ClipSafe(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
        int cut = max;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    static bool ContainsWord(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle)) return false;
        int start = 0;
        while (true)
        {
            int idx = haystack.IndexOf(needle, start, StringComparison.Ordinal);
            if (idx < 0) return false;
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(haystack[idx - 1]);
            int end = idx + needle.Length;
            bool rightOk = end == haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk) return true;
            start = idx + 1;
        }
    }

    internal static CdpTabInfo SelectBestCdpTab(IReadOnlyList<CdpTabInfo> tabs, int expectedPort, string preferredTitle = null)
    {
        if (tabs == null || tabs.Count == 0) return null;
        int port = ClampedPort(expectedPort);
        var valid = new List<CdpTabInfo>(tabs.Count);
        foreach (var tab in tabs)
        {
            if (tab == null || !string.Equals(tab.Type, "page", StringComparison.Ordinal)) continue;
            if (!IsValidLocalCdpWebSocketUrl(tab.WebSocketDebuggerUrl, port)) continue;
            string low = (tab.Url ?? "").Trim().ToLowerInvariant();
            if (low.StartsWith("chrome-extension://") || low.StartsWith("edge-extension://") ||
                low.StartsWith("brave-extension://") || low.StartsWith("devtools://")) continue;
            valid.Add(tab);
        }
        if (valid.Count == 0) return null;
        string pref = (preferredTitle ?? "").Trim().ToLowerInvariant();
        if (pref.Length > 0)
        {
            var exact = valid.FirstOrDefault(t => string.Equals((t.Title ?? "").Trim(), pref, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            var partial = valid.FirstOrDefault(t =>
            {
                string tt = (t.Title ?? "").Trim().ToLowerInvariant();
                if (tt.Length == 0) return false;
                return (tt.Length >= 3 && ContainsWord(pref, tt)) ||
                       (pref.Length >= 2 && ContainsWord(tt, pref));
            });
            if (partial != null) return partial;
        }
        return valid.FirstOrDefault(t =>
        {
            string low = (t.Url ?? "").Trim().ToLowerInvariant();
            return low.StartsWith("https://") || low.StartsWith("http://");
        });
    }

    internal static (bool Matched, bool Ok, string ValueOrError) ExtractCdpResponse(string json, int expectedId, int maxOutputChars = 3000)
    {
        if (string.IsNullOrWhiteSpace(json)) return (false, false, "");
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (false, false, "");
            if (!root.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out int msgId) || msgId != expectedId)
                return (false, false, "");
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                string msg = err.TryGetProperty("message", out var mp) && mp.ValueKind == JsonValueKind.String ? mp.GetString() ?? "" : json;
                return (true, false, "CDP error: " + Truncate(msg, 400));
            }
            if (root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("exceptionDetails", out var exc) && exc.ValueKind == JsonValueKind.Object)
            {
                string msg = exc.TryGetProperty("text", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() ?? "" : json;
                return (true, false, "JS exception: " + Truncate(msg, 400));
            }
            return (true, true, Truncate(json, Math.Max(256, maxOutputChars)));
        }
        catch (JsonException) { return (false, false, ""); }
    }

    static string Truncate(string s, int max) => ClipSafe(s, max);
}
