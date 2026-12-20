using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Zero-hardcoding live web/entity discovery + local learned alias helper.
/// Read-only HTTP lookup with zero API keys or user cookies; stops cleanly on anti-bot gates.
/// </summary>
internal static class Knowledge
{
    internal sealed record Hit(string Title, string Url, string Snippet);

    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true, UseProxy = false })
    {
        Timeout = TimeSpan.FromMilliseconds(3800),
    };

    static readonly Regex ResultBlockRx = new(
        @"<a[^>]*class=""[^""]*result__a[^""]*""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>(?:.*?<a[^>]*class=""[^""]*result__snippet[^""]*""[^>]*>(.*?)</a>|.*?<div[^>]*class=""[^""]*result__snippet[^""]*""[^>]*>(.*?)</div>)?",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    static readonly Regex TagRx = new(@"<[^>]+>", RegexOptions.Compiled);
    static readonly Regex SpaceRx = new(@"\s+", RegexOptions.Compiled);
    static readonly Regex CaptchaRx = new(@"anomaly-modal|cf-challenge|g-recaptcha|hcaptcha|verify you are human", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly object AliasGate = new();
    static Dictionary<string, string> aliases;

    static string AliasFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lightning", "aliases.json");

    internal static async Task<(List<Hit> hits, bool blocked)> DiscoverAsync(string query, int max = 5, CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) return (new List<Hit>(), false);
        try
        {
            string url = "https://html.duckduckgo.com/html/?q=" + Uri.EscapeDataString(query);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.Accepted)
            {
                bool isBlocked = resp.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.Forbidden || (int)resp.StatusCode == 429;
                Program.Log($"knowledge discover status={(int)resp.StatusCode} blocked={isBlocked} q='{Clip(query, 48)}'");
                return (new List<Hit>(), isBlocked);
            }
            string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (CaptchaRx.IsMatch(html))
            {
                Program.Log($"knowledge discover captcha q='{Clip(query, 48)}'");
                return (new List<Hit>(), true);
            }
            var parsed = ParseDuckDuckGoHtml(html, max * 2);
            Program.Log($"knowledge discover hits={parsed.Count} q='{Clip(query, 48)}'");
            return (RankResults(query, parsed).Take(max).ToList(), false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Program.Log("knowledge discover error: " + ex.Message);
            return (new List<Hit>(), false);
        }
    }

    internal static List<Hit> ParseDuckDuckGoHtml(string html, int max = 8)
    {
        var results = new List<Hit>();
        if (string.IsNullOrWhiteSpace(html)) return results;
        foreach (Match m in ResultBlockRx.Matches(html))
        {
            string href = UnwrapDuckDuckGoUrl(WebUtility.HtmlDecode(m.Groups[1].Value.Trim()));
            if (!href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !href.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                continue;
            string title = CleanText(m.Groups[2].Value);
            string snippet = CleanText(m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value);
            if (title.Length == 0) continue;
            if (results.Any(r => string.Equals(r.Url, href, StringComparison.OrdinalIgnoreCase))) continue;
            results.Add(new Hit(title, href, snippet));
            if (results.Count >= max) break;
        }
        return results;
    }

    internal static List<Hit> RankResults(string query, List<Hit> hits)
    {
        if (hits == null || hits.Count <= 1) return hits ?? new List<Hit>();
        string q = (query ?? "").ToLowerInvariant();
        bool wantVideo = Regex.IsMatch(q, @"\b(?:video|watch|launch|keynote|trailer|youtube|stream|demo|talk)\b");
        string[] tokens = Regex.Split(q, @"[^a-z0-9]+").Where(t => t.Length >= 2 && t is not ("open" or "the" or "and" or "for" or "video")).ToArray();

        return hits.OrderByDescending(h =>
        {
            string t = (h.Title ?? "").ToLowerInvariant();
            string u = (h.Url ?? "").ToLowerInvariant();
            string s = (h.Snippet ?? "").ToLowerInvariant();
            int score = 0;
            foreach (var tok in tokens)
            {
                if (t.Contains(tok)) score += 6;
                if (u.Contains(tok)) score += 4;
                if (s.Contains(tok)) score += 2;
            }
            if (wantVideo && (u.Contains("youtube.com/watch") || u.Contains("youtu.be/") || u.Contains("vimeo.com/"))) score += 10;
            if (tokens.Length > 0 && Regex.IsMatch(u, @"^https?://(?:www\.)?" + Regex.Escape(tokens[0]) + @"\.(?:com|org|io|ai|net)/?$")) score += 8;
            if (Regex.IsMatch(t, @"\bofficial\b|\bintroducing\b|\blaunch\b")) score += 3;
            return score;
        }).ToList();
    }

    internal static string FormatResults(List<Hit> hits, bool blocked)
    {
        if (blocked) return "search blocked by anti-bot challenge — open the browser and search visibly instead.";
        if (hits == null || hits.Count == 0) return "no results found.";
        var sb = new StringBuilder();
        for (int i = 0; i < hits.Count; i++)
        {
            if (i > 0) sb.Append(" | ");
            sb.Append('[').Append(i + 1).Append("] ").Append(Clip(hits[i].Title, 64))
              .Append(" -> ").Append(Clip(hits[i].Url, 90));
            if (hits[i].Snippet.Length > 0) sb.Append(" (").Append(Clip(hits[i].Snippet, 68)).Append(')');
            if (sb.Length > 680) break;
        }
        return sb.ToString();
    }

    internal static void RememberAlias(string phrase, string target)
    {
        string key = NormalizeKey(phrase);
        target = (target ?? "").Trim();
        if (key.Length < 2 || target.Length == 0) return;
        lock (AliasGate)
        {
            EnsureAliasesLoaded();
            aliases[key] = target;
            SaveAliasesLocked();
        }
    }

    internal static string ResolveAlias(string phrase)
    {
        string key = NormalizeKey(phrase);
        if (key.Length < 2) return null;
        lock (AliasGate)
        {
            EnsureAliasesLoaded();
            return aliases.TryGetValue(key, out string val) ? val : null;
        }
    }

    internal static bool ForgetAlias(string phrase)
    {
        string key = NormalizeKey(phrase);
        lock (AliasGate)
        {
            EnsureAliasesLoaded();
            if (!aliases.Remove(key)) return false;
            SaveAliasesLocked();
            return true;
        }
    }

    static string NormalizeKey(string s) => Regex.Replace((s ?? "").ToLowerInvariant(), @"[^a-z0-9 ]+", " ").Trim();

    static void EnsureAliasesLoaded()
    {
        if (aliases != null) return;
        aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(AliasFile))
            {
                var loaded = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(AliasFile));
                if (loaded != null) foreach (var kv in loaded) aliases[kv.Key] = kv.Value;
            }
        }
        catch { }
    }

    static void SaveAliasesLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AliasFile));
            File.WriteAllText(AliasFile, System.Text.Json.JsonSerializer.Serialize(aliases));
        }
        catch { }
    }

    static string UnwrapDuckDuckGoUrl(string href)
    {
        if (href.StartsWith("//")) href = "https:" + href;
        var m = Regex.Match(href, @"[?&]uddg=([^&]+)");
        return m.Success ? Uri.UnescapeDataString(m.Groups[1].Value) : href;
    }

    static string CleanText(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        string plain = WebUtility.HtmlDecode(TagRx.Replace(html, " "));
        return SpaceRx.Replace(plain, " ").Trim();
    }

    static string Clip(string s, int max) =>
        s.Length <= max ? s : s[..Math.Max(0, max - 1)] + "…";
}
