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

    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromMilliseconds(3800),
    };

    static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(100);
    static readonly Regex ResultAnchorRx = new(
        @"<a[^>]*class=""[^""]*result__a[^""]*""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);
    static readonly Regex ResultSnippetRx = new(
        @"<(?:a|div)[^>]*class=""[^""]*result__snippet[^""]*""[^>]*>(.*?)</(?:a|div)>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex TagRx = new(@"<[^>]+>", RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);
    static readonly Regex SpaceRx = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex CaptchaRx = new(@"anomaly-modal|cf-challenge|g-recaptcha|hcaptcha|verify you are human", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex WantVideoRx = new(@"\b(?:video|watch|launch|keynote|trailer|youtube|stream|demo|talk)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex SplitTokensRx = new(@"[^a-z0-9]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex OfficialRx = new(@"\bofficial\b|\bintroducing\b|\blaunch\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex AliasKeyRx = new(@"[^a-z0-9 ]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex UddgRx = new(@"[?&]uddg=([^&]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly string[] NominatimAddressKeys = ["road", "city", "town", "village", "state", "country"];
    static readonly string[] PhotonAddressKeys = ["street", "city", "county", "state", "country"];

    const int MaxAliases = 500;
    const int MaxAliasLen = 256;
    const int MaxQueryChars = 512;
    const int MaxHtmlChars = 2_000_000;
    static readonly object AliasGate = new();
    static readonly string AliasFile = BuildAliasFile();
    static Dictionary<string, string> aliases;
    sealed class CachedUrl
    {
        internal string Url = "";
        internal long Tick;
    }
    static readonly object UrlCacheGate = new();
    static readonly Dictionary<string, CachedUrl> discoveredUrls = new(StringComparer.OrdinalIgnoreCase);
    const int MaxCachedUrls = 256;
    const long DiscoveredUrlTtlMs = 24 * 60 * 60 * 1000L;

    static void PruneDiscoveredUrlsLocked(long now)
    {
        List<string> expired = null;
        foreach (var kv in discoveredUrls)
        {
            if (now - kv.Value.Tick > DiscoveredUrlTtlMs)
            {
                expired ??= new List<string>();
                expired.Add(kv.Key);
            }
        }
        if (expired == null) return;
        for (int i = 0; i < expired.Count; i++) discoveredUrls.Remove(expired[i]);
    }

    static string BuildAliasFile()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root)) root = AppContext.BaseDirectory;
        return Path.Combine(root, "Lightning", "aliases.json");
    }

    internal static async Task<(List<Hit> hits, bool blocked)> DiscoverAsync(string query, int max = 5, CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        query = Cut(query, MaxQueryChars);
        max = Math.Clamp(max, 1, 10);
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
                Program.Log($"knowledge discover status={(int)resp.StatusCode} blocked={isBlocked} q='{SafeQueryForLog(query)}'");
                if (isBlocked)
                {
                    var (wikiHits, _) = await DiscoverWikipediaAsync(query, max, ct).ConfigureAwait(false);
                    if (wikiHits.Count > 0)
                    {
                        RememberDiscoveredUrl(query, wikiHits[0].Url);
                        return (wikiHits, false);
                    }
                }
                return (new List<Hit>(), isBlocked);
            }
            string html = await ReadBoundedStringAsync(resp.Content, MaxHtmlChars, ct).ConfigureAwait(false);
            if (html == null)
                return (new List<Hit>(), false);
            if (CaptchaRx.IsMatch(html))
            {
                Program.Log($"knowledge discover captcha q='{SafeQueryForLog(query)}'");
                var (wikiHits, wikiBlocked) = await DiscoverWikipediaAsync(query, max, ct).ConfigureAwait(false);
                if (wikiHits.Count > 0) RememberDiscoveredUrl(query, wikiHits[0].Url);
                if (wikiHits.Count > 0 || !wikiBlocked) return (wikiHits, false);
                return (new List<Hit>(), true);
            }
            var parsed = ParseDuckDuckGoHtml(html, max * 2);
            Program.Log($"knowledge discover hits={parsed.Count} q='{SafeQueryForLog(query)}'");
            var ranked = RankResults(query, parsed).Take(max).ToList();
            if (ranked.Count > 0) RememberDiscoveredUrl(query, ranked[0].Url);
            return (ranked, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Program.Log("knowledge discover error: " + PrivacyRedactor.RedactText(ex.Message ?? ""));
            return (new List<Hit>(), false);
        }
    }

    internal static List<Hit> ParseDuckDuckGoHtml(string html, int max = 8)
    {
        var results = new List<Hit>();
        if (string.IsNullOrWhiteSpace(html) || max <= 0) return results;
        MatchCollection anchors;
        try { anchors = ResultAnchorRx.Matches(html); }
        catch (RegexMatchTimeoutException) { return results; }

        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < anchors.Count && results.Count < max; i++)
        {
            var m = anchors[i];
            string href = UnwrapDuckDuckGoUrl(WebUtility.HtmlDecode(m.Groups[1].Value.Trim()));
            if (!href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !href.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                continue;
            href = Clip(href, 2048);
            string title = Clip(CleanText(m.Groups[2].Value), 300);
            if (title.Length == 0) continue;
            if (!seenUrls.Add(href)) continue;

            int afterStart = m.Index + m.Length;
            int afterEnd = i + 1 < anchors.Count ? anchors[i + 1].Index : Math.Min(html.Length, afterStart + 3000);
            string snippet = "";
            if (afterEnd > afterStart)
            {
                try
                {
                    var sm = ResultSnippetRx.Match(html, afterStart, Math.Min(3000, afterEnd - afterStart));
                    if (sm.Success) snippet = Clip(CleanText(sm.Groups[1].Value), 1000);
                }
                catch (RegexMatchTimeoutException) { }
            }
            results.Add(new Hit(title, href, snippet));
        }
        return results;
    }

    internal static List<Hit> RankResults(string query, List<Hit> hits)
    {
        if (hits == null || hits.Count <= 1) return hits ?? new List<Hit>();
        string q = (query ?? "").ToLowerInvariant();
        bool wantVideo = WantVideoRx.IsMatch(q);
        string[] tokens = SplitTokensRx.Split(q).Where(t => t.Length >= 2 && t is not ("open" or "the" or "and" or "for" or "video")).ToArray();
        string firstTok = tokens.Length > 0 ? tokens[0] : null;

        return hits.OrderByDescending(h =>
        {
            string t = (h.Title ?? "").ToLowerInvariant();
            string u = (h.Url ?? "").ToLowerInvariant();
            string s = (h.Snippet ?? "").ToLowerInvariant();
            int score = 0;
            foreach (var tok in tokens)
            {
                if (t.Contains(tok, StringComparison.Ordinal)) score += 6;
                if (u.Contains(tok, StringComparison.Ordinal)) score += 4;
                if (s.Contains(tok, StringComparison.Ordinal)) score += 2;
            }
            if (wantVideo && (u.Contains("youtube.com/watch", StringComparison.Ordinal) || u.Contains("youtu.be/", StringComparison.Ordinal) || u.Contains("vimeo.com/", StringComparison.Ordinal))) score += 10;
            if (firstTok != null && Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.AbsolutePath == "/")
            {
                string host = uri.Host;
                if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
                if (host.StartsWith(firstTok + ".", StringComparison.Ordinal))
                {
                    string tld = host[(firstTok.Length + 1)..];
                    if (tld is "com" or "org" or "io" or "ai" or "net") score += 8;
                }
            }
            if (OfficialRx.IsMatch(t)) score += 3;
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
            string title = PrivacyRedactor.RedactText(hits[i].Title ?? "");
            string url = PrivacyRedactor.RedactText(hits[i].Url ?? "");
            string snip = PrivacyRedactor.RedactText(hits[i].Snippet ?? "");
            sb.Append('[').Append(i + 1).Append("] ").Append(Clip(title, 64))
              .Append(" -> ").Append(Clip(url, 90));
            if (snip.Length > 0) sb.Append(" (").Append(Clip(snip, 68)).Append(')');
            if (sb.Length > 680) break;
        }
        return sb.ToString();
    }

    /// <summary>RAM-caches a discovered http(s) URL for zero-network repeat opens; rejects secrets and unsafe schemes.</summary>
    internal static void RememberDiscoveredUrl(string query, string url)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(url)) return;
        if (query.Length > MaxAliasLen * 4) return;
        string key = NormalizeKey(query);
        if (key.Length < 2 || key.Length > MaxAliasLen) return;
        url = url.Trim();
        if (url.Length == 0 || url.Length > 2048) return;
        if (!BrowserUrlHelpers.IsSafeNavigationUrl(url)) return;
        if (PrivacyRedactor.HasSecret(url)) return;
        long now = Environment.TickCount64;
        lock (UrlCacheGate)
        {
            PruneDiscoveredUrlsLocked(now);
            if (!discoveredUrls.ContainsKey(key) && discoveredUrls.Count >= MaxCachedUrls)
            {
                string evict = null;
                long oldest = long.MaxValue;
                foreach (var kv in discoveredUrls)
                {
                    if (kv.Value.Tick < oldest)
                    {
                        oldest = kv.Value.Tick;
                        evict = kv.Key;
                    }
                }
                if (evict != null) discoveredUrls.Remove(evict);
            }
            discoveredUrls[key] = new CachedUrl { Url = url, Tick = now };
        }
    }

    /// <summary>Zero-network URL lookup: RAM-discovered cache first, then a persisted alias only when it is a safe http(s) URL.</summary>
    internal static bool TryResolveCachedUrl(string query, out string url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(query) || query.Length > MaxAliasLen * 4) return false;
        string key = NormalizeKey(query);
        if (key.Length < 2 || key.Length > MaxAliasLen) return false;
        long now = Environment.TickCount64;
        lock (UrlCacheGate)
        {
            if (discoveredUrls.TryGetValue(key, out var hit) && hit != null)
            {
                bool fresh = now - hit.Tick <= DiscoveredUrlTtlMs;
                bool safe = !string.IsNullOrWhiteSpace(hit.Url) && BrowserUrlHelpers.IsSafeNavigationUrl(hit.Url) && !PrivacyRedactor.HasSecret(hit.Url);
                if (fresh && safe)
                {
                    hit.Tick = now;
                    url = hit.Url;
                    return true;
                }
                if (!fresh || !safe) discoveredUrls.Remove(key);
            }
        }
        string alias = ResolveAlias(query);
        if (string.IsNullOrWhiteSpace(alias)) return false;
        alias = alias.Trim();
        if (alias.Length == 0 || alias.Length > 2048) return false;
        if (!BrowserUrlHelpers.IsSafeNavigationUrl(alias) || PrivacyRedactor.HasSecret(alias)) return false;
        url = alias;
        return true;
    }

    internal static void RememberAlias(string phrase, string target)
    {
        if (string.IsNullOrWhiteSpace(phrase) || phrase.Length > MaxAliasLen * 4) return;
        string key = NormalizeKey(phrase);
        target = (target ?? "").Trim();
        if (key.Length < 2 || key.Length > MaxAliasLen || target.Length == 0 || target.Length > MaxAliasLen) return;
        if (MemoryStore.ContainsSecret(phrase, out _) || MemoryStore.ContainsSecret(target, out _) ||
            PrivacyRedactor.HasSecret(phrase) || PrivacyRedactor.HasSecret(target)) return;
        lock (AliasGate)
        {
            EnsureAliasesLoaded();
            if (!aliases.ContainsKey(key) && aliases.Count >= MaxAliases)
            {
                string evict = aliases.Keys.FirstOrDefault();
                if (evict != null) aliases.Remove(evict);
            }
            aliases[key] = target;
            SaveAliasesLocked();
        }
    }

    internal static string ResolveAlias(string phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase) || phrase.Length > MaxAliasLen * 4) return null;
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
        if (string.IsNullOrWhiteSpace(phrase) || phrase.Length > MaxAliasLen * 4) return false;
        string key = NormalizeKey(phrase);
        lock (AliasGate)
        {
            EnsureAliasesLoaded();
            if (!aliases.Remove(key)) return false;
            SaveAliasesLocked();
            return true;
        }
    }

    static string NormalizeKey(string s) => AliasKeyRx.Replace((s ?? "").ToLowerInvariant(), " ").Trim();

    static void EnsureAliasesLoaded()
    {
        if (aliases != null) return;
        aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!TryLoadAliases(AliasFile, out var loaded))
            TryLoadAliases(AliasFile + ".bak", out loaded);
        if (loaded != null)
        {
            foreach (var kv in loaded)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value)) continue;
                string key = NormalizeKey(kv.Key);
                string value = kv.Value.Trim();
                if (key.Length < 2 || key.Length > MaxAliasLen || value.Length == 0 || value.Length > MaxAliasLen) continue;
                if (MemoryStore.ContainsSecret(key, out _) || MemoryStore.ContainsSecret(value, out _) ||
                    PrivacyRedactor.HasSecret(key) || PrivacyRedactor.HasSecret(value)) continue;
                aliases[key] = value;
                if (aliases.Count >= MaxAliases) break;
            }
        }
    }

    static bool TryLoadAliases(string path, out Dictionary<string, string> loaded)
    {
        loaded = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 1_000_000 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            loaded = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            return loaded != null;
        }
        catch { return false; }
    }

    static void SaveAliasesLocked()
    {
        string temp = AliasFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string backup = AliasFile + ".bak";
        try
        {
            string dir = Path.GetDirectoryName(AliasFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            byte[] bytes = new UTF8Encoding(false).GetBytes(System.Text.Json.JsonSerializer.Serialize(aliases));
            if (bytes.Length > 1_000_000) return;
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            RemoveReparsePointIfPresent(AliasFile);
            RemoveReparsePointIfPresent(backup);
            bool moved = false;
            for (int attempt = 0; attempt < 3 && !moved; attempt++)
            {
                try { File.Move(temp, AliasFile, overwrite: true); moved = true; }
                catch (IOException) { if (attempt == 2) break; Thread.Sleep(15); }
                catch (UnauthorizedAccessException) { if (attempt == 2) break; Thread.Sleep(15); }
            }
            if (!moved) File.Copy(temp, AliasFile, overwrite: true);
            try { File.Copy(AliasFile, backup, overwrite: true); } catch { }
        }
        catch (Exception ex)
        {
            Program.Log("alias save failed: " + ex.Message);
        }
        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
    }

    static string UnwrapDuckDuckGoUrl(string href)
    {
        if (href.StartsWith("//")) href = "https:" + href;
        var m = UddgRx.Match(href);
        if (!m.Success) return href;
        try { return Uri.UnescapeDataString(m.Groups[1].Value); }
        catch { return href; }
    }

    static string CleanText(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        string plain = WebUtility.HtmlDecode(TagRx.Replace(html, " "));
        return SpaceRx.Replace(plain, " ").Trim();
    }

    /// <summary>Public MediaWiki search fallback when primary HTML search returns an anti-bot status (zero keys, zero challenges).</summary>
    internal static async Task<(List<Hit> hits, bool blocked)> DiscoverWikipediaAsync(string query, int max = 5, CancellationToken ct = default)
    {
        try
        {
            query = (query ?? "").Trim();
            query = Cut(query, MaxQueryChars);
            string url = $"https://en.wikipedia.org/w/api.php?action=query&list=search&format=json&utf8=1&srlimit={Math.Clamp(max, 1, 8)}&srsearch=" + Uri.EscapeDataString(query);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "FeatherDesktop/1.0 (https://github.com/eclipsev1/feather)");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                bool blk = resp.StatusCode is HttpStatusCode.Forbidden || (int)resp.StatusCode == 429;
                Program.Log($"knowledge wiki status={(int)resp.StatusCode} blocked={blk} q='{SafeQueryForLog(query)}'");
                return (new List<Hit>(), blk);
            }
            string json = await ReadBoundedStringAsync(resp.Content, MaxHtmlChars, ct).ConfigureAwait(false);
            if (json == null) return (new List<Hit>(), false);
            var hits = ParseWikipediaSearchJson(json, max);
            Program.Log($"knowledge wiki hits={hits.Count} q='{SafeQueryForLog(query)}'");
            return (hits, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Program.Log("knowledge wiki error: " + PrivacyRedactor.RedactText(ex.Message ?? ""));
            return (new List<Hit>(), false);
        }
    }

    internal static List<Hit> ParseWikipediaSearchJson(string json, int max = 5)
    {
        var results = new List<Hit>();
        if (string.IsNullOrWhiteSpace(json)) return results;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("query", out var qObj) ||
                !qObj.TryGetProperty("search", out var arr) ||
                arr.ValueKind != System.Text.Json.JsonValueKind.Array)
                return results;
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                string title = el.TryGetProperty("title", out var tEl) && tEl.ValueKind == System.Text.Json.JsonValueKind.String ? (tEl.GetString() ?? "").Trim() : "";
                title = Clip(title, 200);
                if (title.Length == 0) continue;
                string snippetRaw = el.TryGetProperty("snippet", out var sEl) && sEl.ValueKind == System.Text.Json.JsonValueKind.String ? (sEl.GetString() ?? "") : "";
                string href = "https://en.wikipedia.org/wiki/" + Uri.EscapeDataString(title.Replace(' ', '_'));
                results.Add(new Hit(title, href, Clip(CleanText(snippetRaw), 1000)));
                if (results.Count >= max) break;
            }
        }
        catch { }
        return results;
    }

    internal sealed record PlaceHit(string DisplayName, string Lat, string Lon, string Region, string SpanHint = "", string CountryCode = "");
    static readonly SemaphoreSlim NominatimGate = new(1, 1);
    static long lastNominatimTick;

    /// <summary>Public OpenStreetMap Nominatim lookup (<= 1 req/1.1 s, zero keys) with Photon fallback for fuzzy/partial queries.</summary>
    internal static async Task<List<PlaceHit>> FindPlaceAsync(string query, int max = 3, CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        query = Cut(query, MaxQueryChars);
        if (query.Length < 2) return new List<PlaceHit>();
        await NominatimGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long last = Interlocked.Read(ref lastNominatimTick);
            if (last > 0)
            {
                long waitMs = 1100 - (Environment.TickCount64 - last);
                if (waitMs > 0) await Task.Delay((int)Math.Min(waitMs, 1100), ct).ConfigureAwait(false);
            }
            Interlocked.Exchange(ref lastNominatimTick, Environment.TickCount64);
            string url = $"https://nominatim.openstreetmap.org/search?format=jsonv2&addressdetails=1&accept-language=en&limit={Math.Clamp(max, 1, 5)}&q=" + Uri.EscapeDataString(query);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "FeatherDesktop/1.0 (https://github.com/eclipsev1/feather)");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Program.Log($"knowledge find_place status={(int)resp.StatusCode} q='{SafeQueryForLog(query)}'");
                return await FindPlacePhotonAsync(query, max, ct).ConfigureAwait(false);
            }
            string json = await ReadBoundedStringAsync(resp.Content, MaxHtmlChars, ct).ConfigureAwait(false);
            if (json == null) return new List<PlaceHit>();
            var hits = ParseNominatimJson(json, max);
            Program.Log($"knowledge find_place hits={hits.Count} q='{SafeQueryForLog(query)}'");
            if (hits.Count == 0)
                hits = await FindPlacePhotonAsync(query, max, ct).ConfigureAwait(false);
            return hits;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Program.Log("knowledge find_place error: " + PrivacyRedactor.RedactText(ex.Message ?? ""));
            return await FindPlacePhotonAsync(query, max, ct).ConfigureAwait(false);
        }
        finally
        {
            NominatimGate.Release();
        }
    }

    static async Task<List<PlaceHit>> FindPlacePhotonAsync(string query, int max, CancellationToken ct)
    {
        try
        {
            query = (query ?? "").Trim();
            query = Cut(query, MaxQueryChars);
            string url = $"https://photon.komoot.io/api/?lang=en&limit={Math.Clamp(max, 1, 5)}&q=" + Uri.EscapeDataString(query);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "FeatherDesktop/1.0 (https://github.com/eclipsev1/feather)");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Program.Log($"knowledge photon status={(int)resp.StatusCode} q='{SafeQueryForLog(query)}'");
                return new List<PlaceHit>();
            }
            string json = await ReadBoundedStringAsync(resp.Content, MaxHtmlChars, ct).ConfigureAwait(false);
            if (json == null) return new List<PlaceHit>();
            var hits = ParsePhotonJson(json, max);
            Program.Log($"knowledge photon hits={hits.Count} q='{SafeQueryForLog(query)}'");
            return hits;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Program.Log("knowledge photon error: " + PrivacyRedactor.RedactText(ex.Message ?? ""));
            return new List<PlaceHit>();
        }
    }

    internal static double HaversineKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371.0;
        double dLat = (lat2 - lat1) * Math.PI / 180.0;
        double dLon = (lon2 - lon1) * Math.PI / 180.0;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                   Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                   Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return R * 2.0 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(Math.Max(0, 1.0 - a)));
    }

    internal static string FormatSpanHint(double km)
    {
        if (km <= 0) return "";
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (km < 2.0) return $"~{km.ToString("0.0", inv)}km/street";
        if (km < 40.0) return $"~{km.ToString("0", inv)}km/city";
        if (km < 300.0) return $"~{km.ToString("0", inv)}km/region";
        return $"~{km.ToString("0", inv)}km/wide";
    }

    internal static List<PlaceHit> ParseNominatimJson(string json, int max = 3)
    {
        var list = new List<PlaceHit>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return list;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                string name = el.TryGetProperty("display_name", out var dn) && dn.ValueKind == System.Text.Json.JsonValueKind.String ? (dn.GetString() ?? "").Trim() : "";
                string lat = el.TryGetProperty("lat", out var lt) && lt.ValueKind == System.Text.Json.JsonValueKind.String ? (lt.GetString() ?? "").Trim() : "";
                string lon = el.TryGetProperty("lon", out var ln) && ln.ValueKind == System.Text.Json.JsonValueKind.String ? (ln.GetString() ?? "").Trim() : "";
                if (name.Length == 0 || lat.Length == 0 || lon.Length == 0) continue;
                if (lat.Length > 32 || lon.Length > 32 ||
                    !double.TryParse(lat, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double latV) ||
                    !double.TryParse(lon, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lonV) ||
                    !double.IsFinite(latV) || !double.IsFinite(lonV) || latV < -90 || latV > 90 || lonV < -180 || lonV > 180)
                    continue;
                var parts = new List<string>(4);
                string cc = "";
                if (el.TryGetProperty("address", out var addr) && addr.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    for (int k = 0; k < NominatimAddressKeys.Length; k++)
                    {
                        string key = NominatimAddressKeys[k];
                        if (addr.TryGetProperty(key, out var av) && av.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(av.GetString()))
                            parts.Add(Clip(av.GetString().Trim(), 64));
                    }
                    if (addr.TryGetProperty("country_code", out var ccv) && ccv.ValueKind == System.Text.Json.JsonValueKind.String)
                        cc = Clip((ccv.GetString() ?? "").Trim().ToUpperInvariant(), 8);
                }
                string span = "";
                if (el.TryGetProperty("boundingbox", out var bb) && bb.ValueKind == System.Text.Json.JsonValueKind.Array && bb.GetArrayLength() >= 4 &&
                    bb[0].ValueKind == System.Text.Json.JsonValueKind.String && bb[1].ValueKind == System.Text.Json.JsonValueKind.String &&
                    bb[2].ValueKind == System.Text.Json.JsonValueKind.String && bb[3].ValueKind == System.Text.Json.JsonValueKind.String &&
                    double.TryParse(bb[0].GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sLat) &&
                    double.TryParse(bb[1].GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double nLat) &&
                    double.TryParse(bb[2].GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double wLon) &&
                    double.TryParse(bb[3].GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double eLon) &&
                    double.IsFinite(sLat) && double.IsFinite(nLat) && double.IsFinite(wLon) && double.IsFinite(eLon))
                {
                    span = FormatSpanHint(HaversineKm(sLat, wLon, nLat, eLon));
                }
                list.Add(new PlaceHit(Clip(name, 88), lat, lon, string.Join(" / ", parts.Distinct(StringComparer.OrdinalIgnoreCase)), span, cc));
                if (list.Count >= max) break;
            }
        }
        catch { }
        return list;
    }

    internal static List<PlaceHit> ParsePhotonJson(string json, int max = 3)
    {
        var list = new List<PlaceHit>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("features", out var feats) || feats.ValueKind != System.Text.Json.JsonValueKind.Array)
                return list;
            foreach (var f in feats.EnumerateArray())
            {
                if (f.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                if (!f.TryGetProperty("geometry", out var g) || !g.TryGetProperty("coordinates", out var coords) ||
                    coords.ValueKind != System.Text.Json.JsonValueKind.Array || coords.GetArrayLength() < 2)
                    continue;
                if (!coords[0].TryGetDouble(out double lonV) || !coords[1].TryGetDouble(out double latV) ||
                    !double.IsFinite(lonV) || !double.IsFinite(latV) || latV < -90 || latV > 90 || lonV < -180 || lonV > 180)
                    continue;
                string name = "";
                string cc = "";
                var parts = new List<string>(4);
                if (f.TryGetProperty("properties", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    name = p.TryGetProperty("name", out var nEl) && nEl.ValueKind == System.Text.Json.JsonValueKind.String ? (nEl.GetString() ?? "").Trim() : "";
                    for (int k = 0; k < PhotonAddressKeys.Length; k++)
                    {
                        string key = PhotonAddressKeys[k];
                        if (p.TryGetProperty(key, out var pv) && pv.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(pv.GetString()))
                            parts.Add(Clip(pv.GetString().Trim(), 64));
                    }
                    if (p.TryGetProperty("countrycode", out var ccv) && ccv.ValueKind == System.Text.Json.JsonValueKind.String)
                        cc = Clip((ccv.GetString() ?? "").Trim().ToUpperInvariant(), 8);
                }
                string display = name.Length > 0 ? name : string.Join(", ", parts.Distinct(StringComparer.OrdinalIgnoreCase));
                if (display.Length == 0) continue;
                list.Add(new PlaceHit(
                    Clip(display, 88),
                    latV.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture),
                    lonV.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture),
                    string.Join(" / ", parts.Distinct(StringComparer.OrdinalIgnoreCase)),
                    "",
                    cc));
                if (list.Count >= max) break;
            }
        }
        catch { }
        return list;
    }

    internal static string FormatPlaceResults(List<PlaceHit> hits)
    {
        if (hits == null || hits.Count == 0) return "no matching place found — try broader town/road/region wording.";
        var sb = new StringBuilder();
        for (int i = 0; i < hits.Count; i++)
        {
            if (i > 0) sb.Append(" | ");
            string name = PrivacyRedactor.RedactText(hits[i].DisplayName ?? "");
            string region = PrivacyRedactor.RedactText(hits[i].Region ?? "");
            sb.Append('[').Append(i + 1).Append("] ").Append(Clip(name, 88))
              .Append(" -> ").Append(hits[i].Lat).Append(", ").Append(hits[i].Lon);
            string meta = string.Join(", ", new[] { hits[i].CountryCode, hits[i].SpanHint, Clip(region, 52) }.Where(s => !string.IsNullOrEmpty(s)));
            if (meta.Length > 0) sb.Append(" (").Append(meta).Append(')');
            if (sb.Length > 680) break;
        }
        return sb.ToString();
    }

    static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxChars, CancellationToken ct)
    {
        if (content == null || maxChars <= 0) return null;
        if (content.Headers.ContentLength.HasValue && content.Headers.ContentLength.Value > (long)maxChars * 4) return null;
        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: false);
        var sb = new StringBuilder(Math.Min(maxChars, 8192));
        var buf = new char[8192];
        while (true)
        {
            int n = await reader.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            if (sb.Length + n > maxChars) return null;
            sb.Append(buf, 0, n);
        }
        return sb.ToString();
    }

    static void RemoveReparsePointIfPresent(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) File.Delete(path);
        }
        catch { }
    }

    static string Cut(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || max <= 0) return "";
        if (s.Length <= max) return s;
        int cut = max;
        if (char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    static string Clip(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || max <= 0) return "";
        if (s.Length <= max) return s;
        int cut = max - 1;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
        if (cut <= 0) return "…";
        return s[..cut] + "…";
    }

    static string SafeQueryForLog(string query) => Clip(PrivacyRedactor.RedactText(query ?? ""), 48);
}
