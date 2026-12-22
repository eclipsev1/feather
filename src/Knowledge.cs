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
                if (isBlocked)
                {
                    var (wikiHits, wikiBlocked) = await DiscoverWikipediaAsync(query, max, ct).ConfigureAwait(false);
                    if (wikiHits.Count > 0 || !wikiBlocked) return (wikiHits, false);
                }
                return (new List<Hit>(), isBlocked);
            }
            string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (CaptchaRx.IsMatch(html))
            {
                Program.Log($"knowledge discover captcha q='{Clip(query, 48)}'");
                var (wikiHits, wikiBlocked) = await DiscoverWikipediaAsync(query, max, ct).ConfigureAwait(false);
                if (wikiHits.Count > 0 || !wikiBlocked) return (wikiHits, false);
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

    /// <summary>Public MediaWiki search fallback when primary HTML search returns an anti-bot status (zero keys, zero challenges).</summary>
    internal static async Task<(List<Hit> hits, bool blocked)> DiscoverWikipediaAsync(string query, int max = 5, CancellationToken ct = default)
    {
        try
        {
            string url = $"https://en.wikipedia.org/w/api.php?action=query&list=search&format=json&utf8=1&srlimit={Math.Clamp(max, 1, 8)}&srsearch=" + Uri.EscapeDataString(query);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "FeatherDesktop/1.0 (https://github.com/eclipsev1/feather)");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                bool blk = resp.StatusCode is HttpStatusCode.Forbidden || (int)resp.StatusCode == 429;
                Program.Log($"knowledge wiki status={(int)resp.StatusCode} blocked={blk} q='{Clip(query, 48)}'");
                return (new List<Hit>(), blk);
            }
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var hits = ParseWikipediaSearchJson(json, max);
            Program.Log($"knowledge wiki hits={hits.Count} q='{Clip(query, 48)}'");
            return (hits, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Program.Log("knowledge wiki error: " + ex.Message);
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
                string title = el.TryGetProperty("title", out var tEl) ? (tEl.GetString() ?? "").Trim() : "";
                if (title.Length == 0) continue;
                string snippetRaw = el.TryGetProperty("snippet", out var sEl) ? (sEl.GetString() ?? "") : "";
                string href = "https://en.wikipedia.org/wiki/" + Uri.EscapeDataString(title.Replace(' ', '_'));
                results.Add(new Hit(title, href, CleanText(snippetRaw)));
                if (results.Count >= max) break;
            }
        }
        catch { }
        return results;
    }

    internal sealed record PlaceHit(string DisplayName, string Lat, string Lon, string Region, string SpanHint = "", string CountryCode = "");
    static long lastNominatimTick;

    /// <summary>Public OpenStreetMap Nominatim lookup (<= 1 req/1.1 s, zero keys) with Photon fallback for fuzzy/partial queries.</summary>
    internal static async Task<List<PlaceHit>> FindPlaceAsync(string query, int max = 3, CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        if (query.Length < 2) return new List<PlaceHit>();
        long waitMs = 1100 - (Environment.TickCount64 - Interlocked.Read(ref lastNominatimTick));
        if (waitMs > 0) await Task.Delay((int)Math.Min(waitMs, 1100), ct).ConfigureAwait(false);
        Interlocked.Exchange(ref lastNominatimTick, Environment.TickCount64);
        try
        {
            string url = $"https://nominatim.openstreetmap.org/search?format=jsonv2&addressdetails=1&accept-language=en&limit={Math.Clamp(max, 1, 5)}&q=" + Uri.EscapeDataString(query);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "FeatherDesktop/1.0 (https://github.com/eclipsev1/feather)");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Program.Log($"knowledge find_place status={(int)resp.StatusCode} q='{Clip(query, 48)}'");
                return await FindPlacePhotonAsync(query, max, ct).ConfigureAwait(false);
            }
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var hits = ParseNominatimJson(json, max);
            Program.Log($"knowledge find_place hits={hits.Count} q='{Clip(query, 48)}'");
            if (hits.Count == 0)
                hits = await FindPlacePhotonAsync(query, max, ct).ConfigureAwait(false);
            return hits;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Program.Log("knowledge find_place error: " + ex.Message);
            return await FindPlacePhotonAsync(query, max, ct).ConfigureAwait(false);
        }
    }

    static async Task<List<PlaceHit>> FindPlacePhotonAsync(string query, int max, CancellationToken ct)
    {
        try
        {
            string url = $"https://photon.komoot.io/api/?lang=en&limit={Math.Clamp(max, 1, 5)}&q=" + Uri.EscapeDataString(query);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "FeatherDesktop/1.0 (https://github.com/eclipsev1/feather)");
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Program.Log($"knowledge photon status={(int)resp.StatusCode} q='{Clip(query, 48)}'");
                return new List<PlaceHit>();
            }
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var hits = ParsePhotonJson(json, max);
            Program.Log($"knowledge photon hits={hits.Count} q='{Clip(query, 48)}'");
            return hits;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Program.Log("knowledge photon error: " + ex.Message);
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
        if (km < 2.0) return $"~{km:0.0}km/street";
        if (km < 40.0) return $"~{km:0}km/city";
        if (km < 300.0) return $"~{km:0}km/region";
        return $"~{km:0}km/wide";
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
                string name = el.TryGetProperty("display_name", out var dn) ? (dn.GetString() ?? "").Trim() : "";
                string lat = el.TryGetProperty("lat", out var lt) ? (lt.GetString() ?? "").Trim() : "";
                string lon = el.TryGetProperty("lon", out var ln) ? (ln.GetString() ?? "").Trim() : "";
                if (name.Length == 0 || lat.Length == 0 || lon.Length == 0) continue;
                var parts = new List<string>(4);
                string cc = "";
                if (el.TryGetProperty("address", out var addr) && addr.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (string k in new[] { "road", "city", "town", "village", "state", "country" })
                        if (addr.TryGetProperty(k, out var av) && av.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(av.GetString()))
                            parts.Add(av.GetString().Trim());
                    if (addr.TryGetProperty("country_code", out var ccv) && ccv.ValueKind == System.Text.Json.JsonValueKind.String)
                        cc = (ccv.GetString() ?? "").Trim().ToUpperInvariant();
                }
                string span = "";
                if (el.TryGetProperty("boundingbox", out var bb) && bb.ValueKind == System.Text.Json.JsonValueKind.Array && bb.GetArrayLength() >= 4 &&
                    double.TryParse(bb[0].GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sLat) &&
                    double.TryParse(bb[1].GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double nLat) &&
                    double.TryParse(bb[2].GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double wLon) &&
                    double.TryParse(bb[3].GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double eLon))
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
                if (!f.TryGetProperty("geometry", out var g) || !g.TryGetProperty("coordinates", out var coords) ||
                    coords.ValueKind != System.Text.Json.JsonValueKind.Array || coords.GetArrayLength() < 2)
                    continue;
                double lonV = coords[0].GetDouble(), latV = coords[1].GetDouble();
                string name = "";
                string cc = "";
                var parts = new List<string>(4);
                if (f.TryGetProperty("properties", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    name = p.TryGetProperty("name", out var nEl) && nEl.ValueKind == System.Text.Json.JsonValueKind.String ? (nEl.GetString() ?? "").Trim() : "";
                    foreach (string k in new[] { "street", "city", "county", "state", "country" })
                        if (p.TryGetProperty(k, out var pv) && pv.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(pv.GetString()))
                            parts.Add(pv.GetString().Trim());
                    if (p.TryGetProperty("countrycode", out var ccv) && ccv.ValueKind == System.Text.Json.JsonValueKind.String)
                        cc = (ccv.GetString() ?? "").Trim().ToUpperInvariant();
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
            sb.Append('[').Append(i + 1).Append("] ").Append(hits[i].DisplayName)
              .Append(" -> ").Append(hits[i].Lat).Append(", ").Append(hits[i].Lon);
            string meta = string.Join(", ", new[] { hits[i].CountryCode, hits[i].SpanHint, Clip(hits[i].Region, 52) }.Where(s => !string.IsNullOrEmpty(s)));
            if (meta.Length > 0) sb.Append(" (").Append(meta).Append(')');
            if (sb.Length > 680) break;
        }
        return sb.ToString();
    }

    static string Clip(string s, int max) =>
        s.Length <= max ? s : s[..Math.Max(0, max - 1)] + "…";
}
