using System.Text;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Read-only, RAM-cached resolver for the user's local Chromium-family Bookmarks JSON files.
/// Reads only each profile's Bookmarks JSON; never cookies, logins, history, or token stores.
/// Refreshes only when a file's mtime/length changes, and validates every URL as safe http(s).
/// </summary>
internal static class BrowserBookmarks
{
    const int MaxBookmarksFileBytes = 8 * 1024 * 1024;
    const int MaxEntries = 5000;
    const int MaxNodes = 50000;
    const int MaxTitleChars = 256;
    const int MaxUrlChars = 2048;
    const long MtimeCheckThrottleMs = 500;

    static readonly object Gate = new();
    static volatile Snapshot snap;
    static long lastCheckTick;
    static int warmStarted;
    static int loading;

    static readonly Lazy<string[]> BookmarkPaths = new Lazy<string[]>(BuildBookmarkPaths);

    sealed class Entry
    {
        internal string Title;
        internal string Url;
        internal string HostKey;
        internal string TitleNorm;
        internal string HostRoot;
    }

    sealed class FileStamp
    {
        internal bool Exists;
        internal long Ticks;
        internal long Length;
    }

    sealed class Snapshot
    {
        internal Entry[] Entries = Array.Empty<Entry>();
        internal FileStamp[] Stamps = Array.Empty<FileStamp>();
    }

    static string[] BuildBookmarkPaths()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) return Array.Empty<string>();
        string[] roots =
        {
            Path.Combine(local, "imput", "Helium", "User Data"),
            Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"),
            Path.Combine(local, "Google", "Chrome", "User Data"),
            Path.Combine(local, "Microsoft", "Edge", "User Data"),
        };
        var paths = new List<string>(12);
        foreach (string root in roots)
        {
            string def = Path.Combine(root, "Default", "Bookmarks");
            paths.Add(def);
            for (int i = 1; i <= 3; i++)
            {
                string dir = Path.Combine(root, "Profile " + i);
                try
                {
                    if (Directory.Exists(dir)) paths.Add(Path.Combine(dir, "Bookmarks"));
                }
                catch { }
            }
        }
        return paths.ToArray();
    }

    /// <summary>Background non-blocking load for speculative voice-partial prewarm.</summary>
    internal static void WarmAsync()
    {
        if (Interlocked.Exchange(ref warmStarted, 1) != 0) return;
        try
        {
            _ = Task.Run(() =>
            {
                try { EnsureFresh(force: true); }
                catch { }
            });
        }
        catch
        {
            Interlocked.Exchange(ref warmStarted, 0);
        }
    }

    /// <summary>
    /// Resolves an unambiguous bookmark by exact title, host key/root label, or clean title/host prefix.
    /// RAM-only steady state: no network and no disk parse unless a Bookmarks file mtime changed.
    /// </summary>
    internal static bool TryResolve(string query, out string url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(query)) return false;
        string raw = query.Trim();
        if (raw.Length > 64) return false;

        Snapshot s = EnsureFresh(force: false);
        if (s == null || s.Entries.Length == 0) return false;

        string qNorm = NormalizeText(raw);
        if (qNorm.Length == 0) return false;
        string qHost = NormalizeQueryHost(raw);

        Entry best = null;
        int bestRank = 0;
        bool ambiguous = false;
        Entry[] entries = s.Entries;
        for (int i = 0; i < entries.Length; i++)
        {
            Entry e = entries[i];
            int rank = 0;
            if (e.TitleNorm == qNorm) rank = 5;
            else if (qHost.Length > 0 && e.HostKey == qHost) rank = 4;
            else if (qHost.Length > 0 && e.HostRoot == qHost) rank = 3;
            else if (qNorm.Length >= 3 && e.TitleNorm.StartsWith(qNorm + " ", StringComparison.Ordinal)) rank = 2;
            else if (qHost.Length >= 3 && e.HostRoot.StartsWith(qHost, StringComparison.Ordinal) && e.HostRoot.Length > qHost.Length) rank = 1;
            if (rank == 0) continue;
            if (rank > bestRank)
            {
                bestRank = rank;
                best = e;
                ambiguous = false;
            }
            else if (rank == bestRank)
            {
                if (best == null || !string.Equals(best.Url, e.Url, StringComparison.OrdinalIgnoreCase))
                    ambiguous = true;
            }
        }
        if (best == null || ambiguous) return false;
        url = best.Url;
        return true;
    }

    /// <summary>
    /// Pure parser/security helper: appends every valid http(s) bookmark from Chromium Bookmarks JSON.
    /// Skips malformed JSON, non-http(s) schemes, embedded credentials, and secret-bearing URLs/titles.
    /// </summary>
    internal static bool TryParseBookmarksJson(string json, List<(string Title, string Url, string HostKey)> target)
    {
        if (target == null || string.IsNullOrWhiteSpace(json)) return false;
        if (json.Length > MaxBookmarksFileBytes) return false;
        int added = 0;
        bool parsed = false;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 });
            if (doc.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return false;
            parsed = true;
            int visited = 0;
            void Walk(JsonElement el)
            {
                if (added >= MaxEntries || visited >= MaxNodes) return;
                visited++;
                if (el.ValueKind == JsonValueKind.Object)
                {
                    if (el.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String &&
                        string.Equals(typeEl.GetString(), "url", StringComparison.OrdinalIgnoreCase))
                    {
                        string title = el.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                            ? nameEl.GetString() ?? "" : "";
                        string rawUrl = el.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                            ? urlEl.GetString() ?? "" : "";
                        if (TryValidateBookmark(title, rawUrl, out string cleanTitle, out string cleanUrl, out string hostKey))
                        {
                            target.Add((cleanTitle, cleanUrl, hostKey));
                            added++;
                        }
                    }
                    foreach (var prop in el.EnumerateObject())
                    {
                        if (added >= MaxEntries || visited >= MaxNodes) break;
                        JsonElement v = prop.Value;
                        if (v.ValueKind is JsonValueKind.Object or JsonValueKind.Array) Walk(v);
                    }
                }
                else if (el.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in el.EnumerateArray())
                    {
                        if (added >= MaxEntries || visited >= MaxNodes) break;
                        if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array) Walk(item);
                    }
                }
            }
            Walk(doc.RootElement);
        }
        catch
        {
            return false;
        }
        return parsed;
    }

    static bool TryValidateBookmark(string rawTitle, string rawUrl, out string title, out string url, out string hostKey)
    {
        title = "";
        url = "";
        hostKey = "";
        string t = (rawTitle ?? "").ReplaceLineEndings(" ").Trim();
        if (t.Length == 0) return false;
        if (t.Length > MaxTitleChars) t = ClipSafe(t, MaxTitleChars);
        string u = (rawUrl ?? "").Trim();
        if (u.Length == 0 || u.Length > MaxUrlChars) return false;
        for (int i = 0; i < u.Length; i++)
        {
            char c = u[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c)) return false;
        }
        if (!Uri.TryCreate(u, UriKind.Absolute, out Uri uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        if (string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        string host = NormalizeHost(uri.Host);
        if (host.Length == 0 || host.IndexOf('.') <= 0) return false;
        if (!BrowserUrlHelpers.IsSafeNavigationUrl(u)) return false;
        if (PrivacyRedactor.HasSecret(u) || PrivacyRedactor.HasSecret(t)) return false;
        title = t;
        url = u;
        hostKey = host;
        return true;
    }

    static string NormalizeHost(string host)
    {
        string low = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (low.StartsWith("www.", StringComparison.Ordinal) && low[4..].Contains('.')) low = low[4..];
        else if (low.StartsWith("m.", StringComparison.Ordinal) && low[2..].Contains('.')) low = low[2..];
        return low;
    }

    static string NormalizeQueryHost(string raw)
    {
        string low = (raw ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (low.StartsWith("www.", StringComparison.Ordinal) && low[4..].Contains('.')) low = low[4..];
        else if (low.StartsWith("m.", StringComparison.Ordinal) && low[2..].Contains('.')) low = low[2..];
        return low;
    }

    static string NormalizeText(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        string low = s.Trim().ToLowerInvariant();
        var sb = new StringBuilder(low.Length);
        bool space = false;
        for (int i = 0; i < low.Length; i++)
        {
            char c = low[i];
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                space = false;
            }
            else if (!space && sb.Length > 0)
            {
                sb.Append(' ');
                space = true;
            }
        }
        return sb.ToString().Trim();
    }

    static string ClipSafe(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
        int cut = max;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    static Snapshot EnsureFresh(bool force)
    {
        Snapshot cur = snap;
        long now = Environment.TickCount64;
        if (!force && cur != null && now - Interlocked.Read(ref lastCheckTick) < MtimeCheckThrottleMs)
            return cur;

        if (Interlocked.Exchange(ref loading, 1) != 0)
        {
            if (cur != null) return cur;
            lock (Gate) { }
            return snap;
        }
        try
        {
            lock (Gate)
            {
                now = Environment.TickCount64;
                cur = snap;
                if (!force && cur != null && now - lastCheckTick < MtimeCheckThrottleMs)
                    return cur;

                string[] paths = BookmarkPaths.Value;
                var stamps = new FileStamp[paths.Length];
                bool changed = cur == null || cur.Stamps.Length != paths.Length;
                for (int i = 0; i < paths.Length; i++)
                {
                    FileStamp st = ReadStamp(paths[i]);
                    stamps[i] = st;
                    if (!changed)
                    {
                        FileStamp prev = cur.Stamps[i];
                        if (prev.Exists != st.Exists ||
                            (st.Exists && (prev.Ticks != st.Ticks || prev.Length != st.Length)))
                            changed = true;
                    }
                }
                Interlocked.Exchange(ref lastCheckTick, now);
                if (!changed) return cur;

                var parsed = new List<(string Title, string Url, string HostKey)>(256);
                for (int i = 0; i < paths.Length; i++)
                {
                    if (!stamps[i].Exists) continue;
                    if (TryReadFileText(paths[i], out string json))
                        TryParseBookmarksJson(json, parsed);
                }
                Entry[] entries = BuildEntries(parsed);
                var next = new Snapshot { Entries = entries, Stamps = stamps };
                snap = next;
                return next;
            }
        }
        finally
        {
            Interlocked.Exchange(ref loading, 0);
        }
    }

    static FileStamp ReadStamp(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return new FileStamp { Exists = false };
            return new FileStamp { Exists = true, Length = fi.Length, Ticks = fi.LastWriteTimeUtc.Ticks };
        }
        catch
        {
            return new FileStamp { Exists = false };
        }
    }

    static bool TryReadFileText(string path, out string text)
    {
        text = null;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxBookmarksFileBytes) return false;
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > MaxBookmarksFileBytes) return false;
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: false);
            var sb = new StringBuilder(4096);
            var buf = new char[8192];
            int total = 0;
            while (true)
            {
                int n = reader.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                total += n;
                if (total > MaxBookmarksFileBytes) return false;
                sb.Append(buf, 0, n);
            }
            text = sb.ToString();
            return true;
        }
        catch
        {
            return false;
        }
    }

    static Entry[] BuildEntries(List<(string Title, string Url, string HostKey)> parsed)
    {
        if (parsed == null || parsed.Count == 0) return Array.Empty<Entry>();
        var list = new List<Entry>(parsed.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < parsed.Count && list.Count < MaxEntries; i++)
        {
            var p = parsed[i];
            string titleNorm = NormalizeText(p.Title);
            if (titleNorm.Length == 0) continue;
            string hostKey = (p.HostKey ?? "").Trim().ToLowerInvariant();
            if (hostKey.Length == 0) continue;
            int dot = hostKey.IndexOf('.');
            string root = dot > 0 ? hostKey[..dot] : hostKey;
            if (root.Length == 0) continue;
            if (!seen.Add(p.Url + "\n" + p.Title)) continue;
            list.Add(new Entry
            {
                Title = p.Title,
                Url = p.Url,
                HostKey = hostKey,
                TitleNorm = titleNorm,
                HostRoot = root,
            });
        }
        return list.ToArray();
    }
}
