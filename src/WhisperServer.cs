using System.Buffers;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Manages an optional local GPU whisper.cpp HTTP server (whisper-server.exe + ggml-large-v3-turbo-q8_0.bin, falling back to q5_0).
/// Gives unlimited, zero-rate-limit Whisper-large-v3-turbo transcription with custom prompt conditioning
/// while keeping Parakeet v2 for instant live partials and fallback.
/// </summary>
internal static class WhisperServer
{
    const int Port = 8178;
    const string BaseUrl = "http://127.0.0.1:8178";
    const string DefaultPrompt = "Open, close, focus, switch to, scroll, click, type, write, search, play, pause, unpause, resume, volume, mute, unmute, new tab, close tab, close yourself, next tab, previous tab, full screen, screenshot, go back, go forward, turn on, turn off, ultra fast mode, lightning mode, normal speed.";
    static readonly HashSet<string> ContextStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Close", "Minimize", "Maximize", "Restore", "Back", "Forward", "Refresh", "Reload",
        "Search", "Settings", "Window", "Menu", "Home", "More", "Share", "Like", "Save", "Open",
        "File", "Edit", "View", "Help", "Tools", "Tabs", "Page", "New", "Tab", "Cancel", "Submit",
        "Next", "Prev", "Previous", "Copy", "Paste", "Delete", "Play", "Pause", "Stop", "Mute",
        "Https", "Http", "Com", "Org", "Net", "Address", "Notifications", "Profile", "Account", "Sign", "Login", "Redacted"
    };

    static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "bravebrowser", "chrome", "googlechrome", "chromium", "edge", "microsoftedge",
        "firefox", "mozillafirefox", "opera", "operagx", "vivaldi", "safari", "arc", "waterfox",
        "librewolf", "floorp", "zen", "zenbrowser", "tor", "torbrowser", "yandex", "yandexbrowser",
        "samsunginternet", "ucbrowser", "maxthon", "browser"
    };

    static readonly Regex ContextTokenRx = new(@"\b[A-Z][A-Za-z0-9\-]{3,22}\b", RegexOptions.Compiled);
    static readonly Regex HexTokenRx = new(@"^[0-9A-Fa-f]{6,}$", RegexOptions.Compiled);
    static readonly Regex TitleSepRx = new(@"\s+[-\u2013\u2014]\s+", RegexOptions.Compiled);
    const string GhostAtomPattern = @"thank\s+you(?:\s+for\s+watching)?|thanks(?:\s+for\s+watching)?|bye|goodbye|see\s+you(?:\s+next\s+time)?|i'?ll\s+see\s+you\s+next\s+time|hello|hi|ah|oh|so|you|um|uh|hmm|i\s+don'?t\s+know|i'?m\s+sorry|i'?m\s+not\s+sure|please\s+subscribe|like\s+and\s+subscribe|subscribe|subtitles?\s+by\b.*|captions?\s+by\b.*|transcribed\s+by\b.*|amara\s+org.*|www\s+.*";
    static readonly Regex GhostPhraseRx = new(@"^(?:" + GhostAtomPattern + @")$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex GhostSequenceRx = new(@"^(?:" + GhostAtomPattern + @")(?:\s+(?:" + GhostAtomPattern + @"))*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ShortAnswerPhraseRx = new(@"^(?:okay|ok|yes|yeah|yep|yup|no|nah|sure|alright|all\s+right|got\s+it|right|cool|nice)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Words that used to be hard ghosts unconditionally; they are real short answers only when
    // Whisper is confident and Parakeet either agrees or does not propose a concrete command.
    static readonly Regex SoftShortAnswerRx = new(@"^(?:okay|ok|yeah)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex YesNoCommandRx = new(@"\b(?:yes|no|continue|turn\s+(?:on|off)|volume\s+(?:up|down))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly HashSet<string> DanglingTailWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "or", "and", "of", "to", "the", "a", "an", "for", "with", "but", "if", "so",
        "in", "on", "at", "by", "from", "as", "into", "onto", "than", "that", "this",
        "then", "because", "while", "when", "where",
        "is", "are", "was", "were", "be", "been", "am", "will", "would", "can", "could",
        "should", "have", "has", "had", "do", "does", "did", "not",
        "i", "you", "we", "they", "he", "she", "it", "me", "him", "her", "us", "them",
        "my", "your", "our", "their", "its"
    };
    static readonly HashSet<string> ValidShortCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "yes", "no", "stop", "wait", "back", "undo", "click", "open", "close", "pause", "unpause", "play",
        "resume", "scroll", "mute", "unmute", "louder", "quieter", "cancel", "continue",
        "go back", "go forward", "scroll up", "scroll down", "turn on", "turn off",
        "volume up", "volume down", "new tab", "close tab", "next tab", "previous tab",
        "full screen", "screenshot", "mute this app", "more", "never mind", "nevermind"
    };
    static readonly object PromptLock = new();
    static IntPtr lastPromptHwnd;
    static string lastPromptTitle = "";
    static long lastPromptTick;
    static string lastPromptBase, lastPromptExtra, lastPromptValue;
    static string pendingPromptBase, pendingPromptExtra;
    static IntPtr pendingPromptFg;
    static int promptRefreshing;
    static long promptGeneration;
    // Benson v0.8.0: stop nudging ASR toward screen words (was breaking first words). Opt-in via FEATHER_WHISPER_PROMPT_BIAS=1.
    internal static bool UsePromptBias =>
        string.Equals(Environment.GetEnvironmentVariable("FEATHER_WHISPER_PROMPT_BIAS"), "1", StringComparison.OrdinalIgnoreCase);
    static long pendingPromptGeneration;
    static long lastPromptAppliedGeneration;
    static long lastSpeechWarmTick;
    const int MaxPromptChars = 480;
    const string PromptLead = "Commands and open apps: ";
    const int VocabRefreshMs = 120_000;
    static readonly object VocabLock = new();
    static string cachedVocabTerms = "";
    static long lastVocabRefreshTick;
    static int vocabRefreshing;

    static string CompactName(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    static bool IsBrowserOrProcessTail(string segment, string compactProcess)
    {
        string compact = CompactName(segment);
        if (compact.Length == 0) return false;
        if (BrowserProcessNames.Contains(compact)) return true;
        return compactProcess.Length > 0 && compact == compactProcess;
    }

    static bool IsLikelySiteTail(string segment)
    {
        string trimmed = segment.Trim();
        if (trimmed.Length < 2 || trimmed.Length > 24) return false;
        if (ContextStopWords.Contains(trimmed)) return false;
        bool hasLetter = false;
        foreach (char c in trimmed)
        {
            if (char.IsWhiteSpace(c)) return false;
            if (char.IsLetter(c)) hasLetter = true;
        }
        return hasLetter;
    }

    static string StripWindowTitleTails(string title, string foregroundProcessName)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        string compactProcess = CompactName(PrivacyAppPolicy.NormalizeProcessName(foregroundProcessName ?? ""));
        string[] segments = TitleSepRx.Split(title.Trim());
        if (segments.Length == 0) return "";
        if (segments.Length == 1)
            return BrowserProcessNames.Contains(CompactName(segments[0])) ? "" : segments[0];
        int end = segments.Length;
        bool strippedBrowser = false;
        while (end > 1 && IsBrowserOrProcessTail(segments[end - 1], compactProcess))
        {
            end--;
            strippedBrowser = true;
        }
        // Browser titles are usually "Page - Site - Browser". After removing the browser/process
        // tail, drop one trailing single-token site brand without hardcoding any website names.
        if (strippedBrowser && end >= 2 && IsLikelySiteTail(segments[end - 1]))
            end--;
        return end <= 0 ? "" : string.Join(" - ", segments, 0, end);
    }

    internal static string ExtractContextTerms(string windowTitle, IReadOnlyList<UiaBridge.ElementInfo> uiElements, int maxTerms = 6, string foregroundProcessName = null)
    {
        if (maxTerms <= 0) return "";
        if (!string.IsNullOrWhiteSpace(foregroundProcessName) &&
            PrivacyAppPolicy.IsPrivacyBlocked(foregroundProcessName, foregroundProcessName))
            return "";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var terms = new List<string>(maxTerms);
        void AddFrom(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || terms.Count >= maxTerms) return;
            string safe = PrivacyRedactor.RedactText(text);
            foreach (Match m in ContextTokenRx.Matches(safe))
            {
                if (terms.Count >= maxTerms) return;
                string tok = m.Value;
                if (ContextStopWords.Contains(tok) || HexTokenRx.IsMatch(tok)) continue;
                if (seen.Add(tok)) terms.Add(tok);
            }
        }
        string contentTitle = PrivacyRedactor.RedactText(windowTitle ?? "");
        contentTitle = StripWindowTitleTails(contentTitle, foregroundProcessName);
        AddFrom(contentTitle);
        if (uiElements != null)
        {
            int cap = Math.Min(uiElements.Count, 24);
            for (int i = 0; i < cap && terms.Count < maxTerms; i++)
            {
                var element = uiElements[i];
                if (element != null) AddFrom(element.Name);
            }
        }
        return string.Join(", ", terms);
    }

    static string SanitizePrompt(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string safeRaw = PrivacyRedactor.RedactText(raw);
        var sb = new StringBuilder(Math.Min(safeRaw.Length, MaxPromptChars));
        bool lastSpace = false;
        bool truncated = false;
        for (int i = 0; i < safeRaw.Length; i++)
        {
            if (sb.Length >= MaxPromptChars) { truncated = true; break; }
            char ch = safeRaw[i];
            if (ch == '\r' || ch == '\n' || ch == '\t' || char.IsControl(ch) ||
                ch == '"' || ch == '\'' || ch == '`' || ch == '\\')
                ch = ' ';
            if (char.IsWhiteSpace(ch))
            {
                if (lastSpace) continue;
                ch = ' ';
                lastSpace = true;
            }
            else lastSpace = false;
            sb.Append(ch);
        }
        string s = sb.ToString();
        if (truncated)
        {
            // Cut on a phrase/word boundary instead of leaving a half-word at the 480-char cap.
            int cut = s.LastIndexOfAny(new[] { ' ', ',', ';', ':' });
            if (cut > 0) s = s[..cut];
        }
        s = s.Trim();
        if (s.Contains(MultipartBoundary, StringComparison.Ordinal))
            s = s.Replace(MultipartBoundary, " ", StringComparison.Ordinal);
        var clean = new StringBuilder(Math.Min(s.Length, MaxPromptChars));
        bool prevSpace = false;
        foreach (char c in s)
        {
            if (clean.Length >= MaxPromptChars) break;
            if (char.IsWhiteSpace(c))
            {
                if (prevSpace) continue;
                clean.Append(' ');
                prevSpace = true;
            }
            else
            {
                clean.Append(c);
                prevSpace = false;
            }
        }
        return clean.ToString().Trim();
    }

    static string TrimPromptTail(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string s = value.Trim();
        while (s.Length >= 2 &&
               ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'') || (s[0] == '`' && s[^1] == '`')))
            s = s[1..^1].Trim();
        int end = s.Length;
        while (end > 0)
        {
            char c = s[end - 1];
            if (char.IsWhiteSpace(c) || c == '.' || c == ',' || c == ';' || c == ':' ||
                c == '-' || c == '\u2013' || c == '\u2014' || c == '\u2026' ||
                c == '"' || c == '\'' || c == '`' || c == '?' || c == '!')
                end--;
            else break;
        }
        return end > 0 ? s[..end].TrimEnd() : "";
    }

    static string SafeDynamicTerms(string raw, int maxTerms = 10)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>(maxTerms);
        foreach (string rawTerm in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (parts.Count >= maxTerms) break;
            string term = SanitizePrompt(rawTerm);
            if (term.Length < 2 || term.Length > 28) continue;
            if (term.Contains("[REDACTED", StringComparison.OrdinalIgnoreCase)) continue;
            bool valid = true;
            bool hasDot = term.Contains('.');
            foreach (char c in term)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == ' ' || c == '\'' || (c == '.' && hasDot)) continue;
                valid = false;
                break;
            }
            if (!valid) continue;
            if (hasDot && !Actions.TryBuildExplicitDomainUrl(term, out _)) continue;
            if (PrivacyAppPolicy.IsPrivacyBlocked(term, term) || PrivacyAppPolicy.IsSystemSecurityOrSelf(term)) continue;
            if (ContextStopWords.Contains(term) || HexTokenRx.IsMatch(term)) continue;
            if (!seen.Add(term)) continue;
            parts.Add(term);
        }
        return string.Join(", ", parts);
    }

    static string JoinTermLists(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a)) return b ?? "";
        if (string.IsNullOrWhiteSpace(b)) return a;
        return a + ", " + b;
    }

    // Bounded, privacy-filtered vocabulary refresh from existing read-only sources:
    // Chromium bookmark host stems (titles ignored) and installed Start Menu app shortcuts.
    // Runs on a background task so the Whisper final path never blocks on file I/O.
    static string GetVocabularyTerms()
    {
        long now = Environment.TickCount64;
        lock (VocabLock)
        {
            if (vocabRefreshing == 0 && (lastVocabRefreshTick == 0 || now - lastVocabRefreshTick >= VocabRefreshMs))
            {
                vocabRefreshing = 1;
                _ = Task.Run(() =>
                {
                    string terms = "";
                    try { terms = BuildVocabularyTerms(); }
                    catch { }
                    lock (VocabLock)
                    {
                        cachedVocabTerms = terms;
                        lastVocabRefreshTick = Environment.TickCount64;
                        vocabRefreshing = 0;
                    }
                });
            }
            return cachedVocabTerms;
        }
    }

    static string BuildVocabularyTerms()
    {
        string installed = SafeDynamicTerms(CollectInstalledAppTerms(10), 10);
        string bookmarks = SafeDynamicTerms(CollectBookmarkTerms(6), 6);
        return SafeDynamicTerms(JoinTermLists(installed, bookmarks), 12);
    }

    static string GetExtraTerms()
    {
        // Active/visible app names must precede the static vocabulary so the 12-term cap
        // cannot starve a just-opened app (e.g. a Store app with no Start Menu .lnk) out of the prompt.
        string running = SafeDynamicTerms(Actions.GetDynamicAsrTerms(), 10);
        string vocab = GetVocabularyTerms();
        return SafeDynamicTerms(JoinTermLists(running, vocab), 12);
    }

    static string BookmarkHostStem(string hostKey)
    {
        string host = (hostKey ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (host.Length < 4 || host.Length > 64) return "";
        string[] labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2) return "";
        string stem = labels.Length == 2 ? labels[0] : labels[^2];
        if (stem.Length < 3 || stem.Length > 24) return "";
        bool hasLetter = false;
        foreach (char c in stem)
        {
            if (char.IsLetter(c)) hasLetter = true;
            else if (!char.IsAsciiDigit(c) && c != '-') return "";
        }
        if (!hasLetter || ContextStopWords.Contains(stem) || HexTokenRx.IsMatch(stem)) return "";
        return stem;
    }

    static bool IsSimpleApexHost(string hostKey)
    {
        string host = (hostKey ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (host.Length < 4 || host.Length > 32) return false;
        int dots = 0;
        foreach (char c in host) if (c == '.') dots++;
        if (dots != 1) return false;
        return Actions.TryBuildExplicitDomainUrl(host, out _);
    }

    static string CollectBookmarkTerms(int maxTerms)
    {
        if (maxTerms <= 0) return "";
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) return "";
        string[] roots =
        {
            Path.Combine(local, "imput", "Helium", "User Data"),
            Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"),
            Path.Combine(local, "Google", "Chrome", "User Data"),
            Path.Combine(local, "Microsoft", "Edge", "User Data"),
        };
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int files = 0;
        foreach (string root in roots)
        {
            for (int p = 0; p < 4 && files < 12; p++)
            {
                string profile = p == 0 ? "Default" : "Profile " + p;
                string path = Path.Combine(root, profile, "Bookmarks");
                try
                {
                    var fi = new FileInfo(path);
                    if (!fi.Exists || fi.Length <= 0 || fi.Length > 8 * 1024 * 1024) continue;
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    files++;
                    string json;
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    {
                        json = reader.ReadToEnd();
                    }
                    if (json.Length == 0 || json.Length > 8 * 1024 * 1024) continue;
                    var parsed = new List<(string Title, string Url, string HostKey)>(64);
                    if (!BrowserBookmarks.TryParseBookmarksJson(json, parsed)) continue;
                    foreach (var entry in parsed)
                    {
                        string stem = BookmarkHostStem(entry.HostKey);
                        if (stem.Length > 0)
                        {
                            counts.TryGetValue(stem, out int c);
                            counts[stem] = c + 1;
                        }
                        if (IsSimpleApexHost(entry.HostKey))
                        {
                            string host = entry.HostKey.Trim().TrimEnd('.').ToLowerInvariant();
                            counts.TryGetValue(host, out int hc);
                            counts[host] = hc + 1;
                        }
                    }
                }
                catch { }
            }
        }
        if (counts.Count == 0) return "";
        var terms = new List<string>(maxTerms);
        foreach (var kv in counts
            .OrderByDescending(kv => kv.Value)
            .ThenByDescending(kv => kv.Key.Length)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (terms.Count >= maxTerms) break;
            terms.Add(kv.Key);
        }
        return string.Join(", ", terms);
    }

    static string CollectInstalledAppTerms(int maxTerms)
    {
        if (maxTerms <= 0) return "";
        var candidates = new List<(string Name, long Ticks)>();
        try
        {
            string[] roots =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
            };
            int scanned = 0;
            var sw = Stopwatch.StartNew();
            foreach (string root in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                try
                {
                    foreach (string file in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                    {
                        if (++scanned > 600 || sw.ElapsedMilliseconds > 40) break;
                        string name = Path.GetFileNameWithoutExtension(file);
                        if (string.IsNullOrWhiteSpace(name) || name.Length < 2 || name.Length > 28) continue;
                        if (Actions.IsNonAppStartShortcut(name, file)) continue;
                        long ticks = 0;
                        try { ticks = File.GetLastWriteTimeUtc(file).Ticks; } catch { }
                        candidates.Add((name.Trim(), ticks));
                    }
                }
                catch { }
                if (scanned > 600 || sw.ElapsedMilliseconds > 40) break;
            }
        }
        catch { }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var terms = new List<string>(maxTerms);
        foreach (var c in candidates.OrderByDescending(c => c.Ticks).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (terms.Count >= maxTerms) break;
            string term = SanitizePrompt(c.Name);
            if (term.Length < 2 || term.Length > 28 || !seen.Add(term)) continue;
            terms.Add(term);
        }
        return string.Join(", ", terms);
    }

    static string MergePromptTerms(string basePrompt, string tabs, string ctx, string extra, string appTerms = null)
    {
        basePrompt ??= "";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        int len = PromptLead.Length + 1; // reserve the trailing period
        // Priority order: command vocabulary, active/recent app names, safe browser tab titles,
        // then installed-app/bookmark vocabulary and foreground window context. Dynamic terms stay
        // ahead of low-priority context so the base prompt cannot starve proper nouns out of the cap.
        string[] sources = appTerms == null
            ? new[] { basePrompt.TrimEnd('.'), extra, tabs, ctx }
            : new[] { basePrompt.TrimEnd('.'), appTerms, tabs, extra, ctx };
        foreach (string src in sources)
        {
            if (string.IsNullOrWhiteSpace(src)) continue;
            foreach (string rawToken in src.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string raw = TrimPromptTail(SanitizePrompt(rawToken));
                if (raw.Length < 2 || !seen.Add(raw)) continue;
                int next = len + (parts.Count > 0 ? 2 : 0) + raw.Length;
                if (next > MaxPromptChars) continue;
                parts.Add(raw);
                len = next;
            }
        }
        if (parts.Count == 0)
        {
            string fallback = TrimPromptTail(SanitizePrompt(basePrompt));
            int fallbackBudget = Math.Max(0, MaxPromptChars - PromptLead.Length - 1);
            if (fallback.Length > fallbackBudget) fallback = TrimPromptTail(fallback[..fallbackBudget]);
            return fallback.Length == 0 ? "" : SanitizePrompt(PromptLead + fallback + ".");
        }
        return SanitizePrompt(PromptLead + string.Join(", ", parts) + ".");
    }

    static string RefreshPromptCore(string basePrompt, string extra, IntPtr fg, bool liveWindow, long generation = 0)
    {
        string appTerms = SafeDynamicTerms(Actions.GetDynamicAsrTerms(), 10);
        string vocabTerms = GetVocabularyTerms();
        string combinedExtra = JoinTermLists(appTerms, extra);
        combinedExtra = JoinTermLists(combinedExtra, vocabTerms);
        extra = SafeDynamicTerms(combinedExtra, 12);
        string tabs = "";
        string ctx = "";
        string title = "";
        if (liveWindow)
        {
            try
            {
                string procName = "";
                bool sensitive = fg == IntPtr.Zero || PrivacyAppPolicy.IsWindowSensitive(fg, out procName);
                if (!sensitive)
                {
                    tabs = SafeDynamicTerms(UiaBridge.GetOpenBrowserTabTerms(), 6);
                    title = PrivacyRedactor.RedactText(Actions.WindowTitle(fg) ?? "");
                    var cached = SpeculativeCache.PeekForWindow(fg);
                    ctx = ExtractContextTerms(title, cached?.elements, 4, procName);
                }
            }
            catch { }
        }
        else
        {
            tabs = SafeDynamicTerms(UiaBridge.GetOpenBrowserTabTerms(), 6);
        }
        string built = SanitizePrompt(MergePromptTerms(basePrompt, tabs, ctx, extra, appTerms));
        if (liveWindow)
        {
            lock (PromptLock)
            {
                if (generation >= lastPromptAppliedGeneration)
                {
                    lastPromptHwnd = fg;
                    lastPromptTitle = title;
                    lastPromptTick = Environment.TickCount64;
                    lastPromptBase = basePrompt;
                    lastPromptExtra = extra;
                    lastPromptValue = built;
                    lastPromptAppliedGeneration = generation;
                }
            }
        }
        return built;
    }

    static void SchedulePromptRefresh(string basePrompt, string extra, IntPtr fg)
    {
        lock (PromptLock)
        {
            // Coalesce refreshes to the newest window/inputs instead of dropping a newer request
            // behind an in-flight UIA tab walk.
            pendingPromptBase = basePrompt;
            pendingPromptExtra = extra;
            pendingPromptFg = fg;
            pendingPromptGeneration = ++promptGeneration;
            if (promptRefreshing != 0) return;
            promptRefreshing = 1;
        }
        _ = Task.Run(() =>
        {
            while (true)
            {
                string basePrompt;
                string extra;
                IntPtr fg;
                long generation;
                lock (PromptLock)
                {
                    basePrompt = pendingPromptBase;
                    extra = pendingPromptExtra;
                    fg = pendingPromptFg;
                    generation = pendingPromptGeneration;
                    pendingPromptBase = null;
                    pendingPromptExtra = null;
                }
                try { RefreshPromptCore(basePrompt ?? "", extra ?? "", fg, liveWindow: true, generation); }
                catch { }
                lock (PromptLock)
                {
                    if (pendingPromptBase == null)
                    {
                        promptRefreshing = 0;
                        return;
                    }
                }
            }
        });
    }

    /// <summary>
    /// Read-only speech-onset prewarm: starts/keeps the local server warm and refreshes the prompt context
    /// in the background. Never touches desktop input or blocks the ASR worker.
    /// </summary>
    internal static void PrewarmForSpeech()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastSpeechWarmTick) < 350) return;
        Interlocked.Exchange(ref lastSpeechWarmTick, now);
        _ = Task.Run(() =>
        {
            try
            {
                if (!IsAvailable) return;
                _ = EnsureRunningAsync();
                if (Actions.ForegroundWindowOverride != null) return;
                string envPrompt = Environment.GetEnvironmentVariable("FEATHER_ASR_PROMPT");
                string basePrompt = SanitizePrompt(string.IsNullOrWhiteSpace(envPrompt) ? DefaultPrompt : envPrompt.Trim());
                if (basePrompt.Length == 0) basePrompt = DefaultPrompt;
                string extra = GetExtraTerms();
                IntPtr fg = IntPtr.Zero;
                try { fg = Actions.ForegroundWindow(); } catch { }
                if (fg != IntPtr.Zero && !PrivacyAppPolicy.IsForegroundSensitive(fg))
                    SchedulePromptRefresh(basePrompt, extra, fg);
            }
            catch { }
        });
    }

    internal static string Prompt
    {
        get
        {
            string envPrompt = Environment.GetEnvironmentVariable("FEATHER_ASR_PROMPT");
            string basePrompt = SanitizePrompt(string.IsNullOrWhiteSpace(envPrompt) ? DefaultPrompt : envPrompt.Trim());
            if (basePrompt.Length == 0) basePrompt = DefaultPrompt;
            string extra = GetExtraTerms();
            IntPtr fg = IntPtr.Zero;
            bool liveWindow = Actions.ForegroundWindowOverride == null;
            if (liveWindow)
            {
                string cachedVal = null;
                bool sameWindow = false;
                bool sameInputs = false;
                string title = "";
                bool sensitive = false;
                try
                {
                    fg = Actions.ForegroundWindow();
                    sensitive = fg == IntPtr.Zero || PrivacyAppPolicy.IsForegroundSensitive(fg);
                    if (!sensitive) title = PrivacyRedactor.RedactText(Actions.WindowTitle(fg) ?? "");
                    long now = Environment.TickCount64;
                    lock (PromptLock)
                    {
                        if (lastPromptValue != null && !sensitive)
                        {
                            sameWindow = fg == lastPromptHwnd &&
                                         string.Equals(title, lastPromptTitle, StringComparison.Ordinal);
                            sameInputs = string.Equals(basePrompt, lastPromptBase, StringComparison.Ordinal) &&
                                         string.Equals(extra, lastPromptExtra, StringComparison.Ordinal);
                            if (sameWindow && sameInputs && now - lastPromptTick < 1000)
                                return lastPromptValue;
                            cachedVal = lastPromptValue;
                        }
                    }
                }
                catch { }
                if (sensitive)
                    return SanitizePrompt(MergePromptTerms(basePrompt, "", "", extra));
                // Stale-while-revalidate: never block the Whisper HTTP critical path on a UIA browser tab walk.
                if (cachedVal != null)
                {
                    if (sameWindow && sameInputs)
                    {
                        SchedulePromptRefresh(basePrompt, extra, fg);
                        return cachedVal;
                    }
                    // Window or inputs changed: seed the cache with the fast prompt for the new
                    // window and ignore any older in-flight refresh result via the generation gate.
                    string switchedQuick = SanitizePrompt(MergePromptTerms(basePrompt, "", "", extra));
                    long switchedTick = Environment.TickCount64;
                    lock (PromptLock)
                    {
                        lastPromptHwnd = fg;
                        lastPromptTitle = title;
                        lastPromptTick = switchedTick;
                        lastPromptBase = basePrompt;
                        lastPromptExtra = extra;
                        lastPromptValue = switchedQuick;
                        lastPromptAppliedGeneration = ++promptGeneration;
                    }
                    SchedulePromptRefresh(basePrompt, extra, fg);
                    return switchedQuick;
                }
                // First call: seed the cache with the fast prompt and refresh tabs/UIA in the background
                // instead of blocking the first utterance's Whisper HTTP request for hundreds of ms.
                string quick = SanitizePrompt(MergePromptTerms(basePrompt, "", "", extra));
                long seedTick = Environment.TickCount64;
                lock (PromptLock)
                {
                    lastPromptHwnd = fg;
                    lastPromptTitle = title;
                    lastPromptTick = seedTick;
                    lastPromptBase = basePrompt;
                    lastPromptExtra = extra;
                    lastPromptValue = quick;
                    lastPromptAppliedGeneration = ++promptGeneration;
                }
                SchedulePromptRefresh(basePrompt, extra, fg);
                return quick;
            }
            return RefreshPromptCore(basePrompt, extra, fg, liveWindow);
        }
    }

    const int MaxWavBytes = 44 + 16000 * 2 * 30;
    const int MaxResponseBytes = 256 * 1024;
    static readonly string MultipartBoundary = "----FeatherAudioBoundary" + Guid.NewGuid().ToString("N");
    static readonly string MultipartContentType = "multipart/form-data; boundary=" + MultipartBoundary;
    static readonly byte[] FormPrefix = BuildFormPrefix();
    static readonly SemaphoreSlim TranscribeGate = new(1, 1);
    static long lastUnavailableLogTick;
    static long lastCancelLogTick;
    static long lastTimeoutLogTick;
    static long lastAbortedRequestTick;
    static long lastEmptyLogTick;
    static readonly byte[] PromptFieldHeader = Encoding.UTF8.GetBytes(
        "--" + MultipartBoundary + "\r\nContent-Disposition: form-data; name=\"prompt\"\r\n\r\n");
    static readonly byte[] FormSuffix = Encoding.UTF8.GetBytes("\r\n--" + MultipartBoundary + "--\r\n");
    static readonly CancellationTokenSource LifeCts = new();
    static int keepAliveStarted;
    static int warmupStarted;
    static readonly object StartGate = new();
    static Task<bool> startTask;

    static byte[] BuildFormPrefix()
    {
        string b = MultipartBoundary;
        string prefix =
            "--" + b + "\r\nContent-Disposition: form-data; name=\"temperature\"\r\n\r\n0.0\r\n" +
            "--" + b + "\r\nContent-Disposition: form-data; name=\"temperature_inc\"\r\n\r\n0.0\r\n" +
            "--" + b + "\r\nContent-Disposition: form-data; name=\"max_len\"\r\n\r\n0\r\n" +
            "--" + b + "\r\nContent-Disposition: form-data; name=\"response_format\"\r\n\r\nverbose_json\r\n" +
            "--" + b + "\r\nContent-Disposition: form-data; name=\"language\"\r\n\r\nen\r\n" +
            // no_context=true clears whisper.cpp's cached prompt_past between /inference calls so
            // utterance #1 cannot bleed into #2; the per-request "prompt" field below still supplies
            // the initial_prompt for this utterance.
            "--" + b + "\r\nContent-Disposition: form-data; name=\"no_context\"\r\n\r\ntrue\r\n" +
            "--" + b + "\r\nContent-Disposition: form-data; name=\"file\"; filename=\"audio.wav\"\r\nContent-Type: audio/wav\r\n\r\n";
        return Encoding.UTF8.GetBytes(prefix);
    }

    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(30),
        ConnectTimeout = TimeSpan.FromMilliseconds(800),
    })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = MaxResponseBytes,
    };
    static readonly object ProcLock = new();
    static Process proc;
    static string exePath;
    static volatile string modelPath;
    static bool disabled;
    static volatile bool startFailed;
    static long lastFailTick;
    static volatile bool ready;
    static volatile bool needsRestart;
    static int consecutiveFailures;
    const int MaxConsecutiveFailures = 3;

    static bool IsPathUnderRoot(string path, string root)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            string fullRoot = Path.GetFullPath(root);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar)) fullRoot += Path.DirectorySeparatorChar;
            return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    static void Resolve()
    {
        if (Volatile.Read(ref exePath) != null) return;
        lock (ProcLock)
        {
            if (exePath != null) return;
            string env = Environment.GetEnvironmentVariable("FEATHER_LOCAL_WHISPER");
            if (env == "0" || string.Equals(env, "false", StringComparison.OrdinalIgnoreCase))
            {
                disabled = true;
                Volatile.Write(ref exePath, "");
                return;
            }
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                string root = Path.Combine(dir, "models", "whisper-cpp");
                if (Directory.Exists(root))
                {
                    try
                    {
                        string fullRoot = Path.GetFullPath(root);
                        string model = SelectModelFile(fullRoot);
                        string binDir = Path.Combine(fullRoot, "bin");
                        string exe = null;
                        if (Directory.Exists(binDir))
                        {
                            string fullBin = Path.GetFullPath(binDir);
                            exe = Directory.EnumerateFiles(fullBin, "whisper-server.exe", SearchOption.TopDirectoryOnly).FirstOrDefault();
                            if (exe == null)
                            {
                                exe = Directory.EnumerateFiles(fullBin, "whisper-server.exe", SearchOption.AllDirectories)
                                    .Where(p => IsPathUnderRoot(p, fullBin) && File.Exists(p) &&
                                        string.Equals(Path.GetFileName(p), "whisper-server.exe", StringComparison.OrdinalIgnoreCase))
                                    .FirstOrDefault();
                            }
                        }
                        if (model != null && exe != null)
                        {
                            modelPath = Path.GetFullPath(model);
                            Volatile.Write(ref exePath, Path.GetFullPath(exe));
                            return;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                    {
                        Program.Log("WhisperServer model scan failed: " + ex.Message);
                    }
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            Volatile.Write(ref exePath, "");
        }
    }

    // ggml-large-v3-turbo-q8_0.bin is ~874 MB on disk; require >= 800 MB so a partial download is ignored.
    const long MinQ8ModelBytes = 800_000_000L;

    static long SafeFileSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : -1;
        }
        catch { return -1; }
    }

    static bool IsUsableModelFile(string path, long minBytes)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string name = Path.GetFileName(path);
            if (name.Length == 0) return false;
            if (name.Contains(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
            if (!name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) return false;
            var info = new FileInfo(path);
            return info.Exists && info.Length >= minBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // Preference order: FEATHER_WHISPER_MODEL override -> fully downloaded q8_0 (>= 800 MB) -> existing q5_0 fallback.
    static string SelectModelFile(string fullRoot)
    {
        string envModel = (Environment.GetEnvironmentVariable("FEATHER_WHISPER_MODEL") ?? "").Trim();
        if (envModel.Length > 0)
        {
            string candidate = null;
            try
            {
                candidate = Path.IsPathRooted(envModel) ? envModel : Path.Combine(fullRoot, envModel);
                candidate = Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Program.Log("WhisperServer FEATHER_WHISPER_MODEL invalid: " + PrivacyRedactor.RedactText(ex.Message));
            }
            if (candidate != null && IsUsableModelFile(candidate, 1))
            {
                Program.Log($"WhisperServer model override FEATHER_WHISPER_MODEL -> {Path.GetFileName(candidate)} ({SafeFileSize(candidate)} bytes) from {candidate}");
                return candidate;
            }
            Program.Log("WhisperServer FEATHER_WHISPER_MODEL ignored (missing, empty, or .tmp): " + PrivacyRedactor.RedactText(envModel));
        }
        // Measured side-by-side with -mc 192 on this GPU: q5_0 beat q8_0 on both latency (332 ms vs 436 ms)
        // and confidence (alp=-0.12, wp=0.61 vs -0.21, 0.52) with 300 MB less VRAM. Use FEATHER_WHISPER_MODEL to override.
        string q5 = Path.GetFullPath(Path.Combine(fullRoot, "ggml-large-v3-turbo-q5_0.bin"));
        if (IsUsableModelFile(q5, 500_000_000L))
        {
            Program.Log($"WhisperServer model selected: {Path.GetFileName(q5)} ({SafeFileSize(q5)} bytes) from {q5}");
            return q5;
        }
        string q8 = Path.GetFullPath(Path.Combine(fullRoot, "ggml-large-v3-turbo-q8_0.bin"));
        if (IsUsableModelFile(q8, MinQ8ModelBytes))
        {
            Program.Log($"WhisperServer model selected: {Path.GetFileName(q8)} ({SafeFileSize(q8)} bytes) from {q8}");
            return q8;
        }
        long q8Size = SafeFileSize(q8);
        if (q8Size > 0)
            Program.Log($"WhisperServer q8_0 model ignored (size {q8Size} < {MinQ8ModelBytes} bytes or .tmp): {Path.GetFileName(q8)}");
        string fallback = null;
        try
        {
            fallback = Directory.EnumerateFiles(fullRoot, "ggml-*.bin", SearchOption.TopDirectoryOnly)
                .Where(p => IsPathUnderRoot(p, fullRoot) && IsUsableModelFile(p, 1))
                .OrderByDescending(p => p.Contains("large-v3-turbo", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => p.Contains("q5_0", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => p.Contains("q8_0", StringComparison.OrdinalIgnoreCase))
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            Program.Log("WhisperServer model scan failed: " + ex.Message);
        }
        if (fallback != null)
            Program.Log($"WhisperServer model selected: {Path.GetFileName(fallback)} ({SafeFileSize(fallback)} bytes) from {fallback}");
        return fallback;
    }

    // Default on (live far-field Realtek mic logs proved Parakeet v2 alone mishears heavily vs q5_0 consensus).
    // Disable with FEATHER_USE_WHISPER=0.
    internal static bool UseWhisper =>
        !string.Equals(Environment.GetEnvironmentVariable("FEATHER_USE_WHISPER"), "0", StringComparison.OrdinalIgnoreCase);

    internal static bool IsAvailable
    {
        get
        {
            if (!UseWhisper || LifeCts.IsCancellationRequested) return false;
            Resolve();
            string exe = Volatile.Read(ref exePath);
            string model = modelPath;
            if (disabled || string.IsNullOrEmpty(exe) || string.IsNullOrEmpty(model)) return false;
            if (startFailed && Environment.TickCount64 - Interlocked.Read(ref lastFailTick) < 30_000) return false;
            return File.Exists(exe) && File.Exists(model);
        }
    }

    static readonly System.Text.RegularExpressions.Regex CmdRx = new(@"\b(?:refresh|reload|search|open|close|scroll|click|unpause|pause|play|resume|mute|unmute|switch|focus|rewind|skip|maximize|minimize|fullscreen|back|forward|zoom|volume|undo|reopen|restore|launch|press|new\s+tab|close\s+tab|next\s+tab|prev(?:ious)?\s+tab|stop|cancel)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static volatile bool externalServer;
    static bool AllowExternalWhisper =>
        string.Equals(Environment.GetEnvironmentVariable("FEATHER_ALLOW_EXTERNAL_WHISPER"), "1", StringComparison.Ordinal);

    internal static bool IsReady
    {
        get
        {
            if (!ready) return false;
            if (externalServer) return true;
            var p = Volatile.Read(ref proc);
            if (p == null) return false;
            try { return !p.HasExited; }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { return false; }
        }
    }

    internal static void PrewarmAsync()
    {
        if (!IsAvailable) return;
        _ = EnsureRunningAsync();
    }

    // Single-flight background startup/restart so concurrent utterances never pile up
    // multiple 15 s EnsureRunning calls on the decode thread.
    static Task<bool> EnsureRunningAsync()
    {
        lock (StartGate)
        {
            if (IsReady) return Task.FromResult(true);
            if (startTask == null || startTask.IsCompleted)
            {
                startTask = Task.Run(() =>
                {
                    try { return EnsureRunning(); }
                    catch { return false; }
                });
            }
            return startTask;
        }
    }

    // Bounded wait: a cold/restarting Whisper server must never stall turn finalization for seconds.
    // If it is not ready within the budget we return null immediately so the caller uses Parakeet
    // while the server finishes starting in the background.
    static bool WaitForReady(CancellationToken ct, int timeoutMs)
    {
        if (IsReady) return true;
        Task<bool> task = EnsureRunningAsync();
        try
        {
            if (!task.Wait(timeoutMs, ct)) return false;
            return task.Result;
        }
        catch (OperationCanceledException) { return false; }
        catch { return false; }
    }

    static bool ProcAliveLocked()
    {
        var p = proc;
        if (p == null) return false;
        try { return !p.HasExited; }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { return false; }
    }

    static bool EnsureRunning()
    {
        if (LifeCts.IsCancellationRequested) return false;
        if (IsReady) return true;
        bool forceRestart;
        bool managedAlive;
        lock (ProcLock)
        {
            if (IsReady) return true;
            if (!IsAvailable) return false;
            forceRestart = needsRestart && !externalServer;
            needsRestart = false;
            managedAlive = ProcAliveLocked();
        }
        // Never hold ProcLock across Probe/Sleep: a decode-thread HTTP failure calls
        // RecordFailureLocked and must not stall behind a 15 s cold-start poll.
        // Reuse a live server on the port only if it is our own managed whisper-server.exe.
        // An unknown pre-existing listener on 127.0.0.1:8178 could impersonate the local API and exfiltrate audio,
        // so external reuse requires explicit opt-in via FEATHER_ALLOW_EXTERNAL_WHISPER=1.
        if (!forceRestart && Probe())
        {
            lock (ProcLock)
            {
                if (LifeCts.IsCancellationRequested) return false;
                if (managedAlive && ProcAliveLocked())
                {
                    externalServer = false;
                    ready = true;
                    needsRestart = false;
                    consecutiveFailures = 0;
                    StartKeepAlive();
                    StartWarmup();
                    return true;
                }
                if (AllowExternalWhisper)
                {
                    externalServer = true;
                    ready = true;
                    needsRestart = false;
                    consecutiveFailures = 0;
                    StartKeepAlive();
                    StartWarmup();
                    return true;
                }
                externalServer = false;
            }
            Program.Log("WhisperServer refused unknown pre-existing server on " + BaseUrl + " (set FEATHER_ALLOW_EXTERNAL_WHISPER=1 to opt in)");
            MarkFail("untrusted pre-existing server on port " + Port);
            return false;
        }
        if (!forceRestart && !externalServer && managedAlive)
        {
            Thread.Sleep(250);
            if (Probe())
            {
                lock (ProcLock)
                {
                    if (LifeCts.IsCancellationRequested) return false;
                    if (ProcAliveLocked())
                    {
                        ready = true;
                        needsRestart = false;
                        consecutiveFailures = 0;
                        StartKeepAlive();
                        StartWarmup();
                        return true;
                    }
                }
            }
        }
        Process p = null;
        try
        {
            bool usePromptBias = UsePromptBias;
            string bootPrompt = usePromptBias ? Prompt : "";
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            var args = new List<string>
            {
                "-m", modelPath, "--host", "127.0.0.1", "--port", Port.ToString(),
                "-l", "en", "-t", "4", "-bs", "1", "-bo", "1", "-fa", "-nf", "-sns",
                "-mc", usePromptBias ? "192" : "0", "-nth", "0.60", "-et", "2.40", "-lpt", "-1.00",
                "--no-timestamps"
            };
            if (usePromptBias && bootPrompt.Length > 0)
            {
                args.Add("--prompt");
                args.Add(bootPrompt);
            }
            foreach (string arg in args) psi.ArgumentList.Add(arg);
            lock (ProcLock)
            {
                if (IsReady) return true;
                if (!IsAvailable) return false;
                KillLocked();
                p = Process.Start(psi);
                if (p == null) { MarkFail("Process.Start returned null"); return false; }
                proc = p;
                externalServer = false;
                JobObject.Assign(p);
            }
            Program.Log(usePromptBias
                ? $"WhisperServer prompt bias=on (-mc 192, boot prompt len={bootPrompt.Length})"
                : "WhisperServer prompt bias=off (-mc 0)");
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data) &&
                    !e.Data.StartsWith("system_info:", StringComparison.OrdinalIgnoreCase) &&
                    (e.Data.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                     e.Data.Contains("CUDA", StringComparison.OrdinalIgnoreCase) ||
                     e.Data.Contains("listening", StringComparison.OrdinalIgnoreCase)))
                    Program.Log("[whisper] " + PrivacyRedactor.RedactText(e.Data));
            };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(15))
            {
                if (LifeCts.IsCancellationRequested)
                {
                    lock (ProcLock) { if (ReferenceEquals(proc, p)) KillLocked(); }
                    return false;
                }
                if (p.HasExited)
                {
                    MarkFail($"exited {p.ExitCode}");
                    lock (ProcLock) { if (ReferenceEquals(proc, p)) KillLocked(); }
                    return false;
                }
                if (Probe())
                {
                    lock (ProcLock)
                    {
                        if (!ReferenceEquals(proc, p)) return false;
                        ready = true;
                        startFailed = false;
                        needsRestart = false;
                        consecutiveFailures = 0;
                        StartKeepAlive();
                    }
                    Program.Log($"WhisperServer ready in {sw.ElapsedMilliseconds} ms ({Path.GetFileName(modelPath)})");
                    StartWarmup();
                    return true;
                }
                Thread.Sleep(100);
            }
            MarkFail("startup timeout");
            lock (ProcLock) { if (ReferenceEquals(proc, p)) KillLocked(); }
            return false;
        }
        catch (Exception ex)
        {
            MarkFail(ex.Message);
            lock (ProcLock) { if (p == null || ReferenceEquals(proc, p)) KillLocked(); }
            return false;
        }
    }

    static bool Probe()
    {
        try
        {
            using var cts = new CancellationTokenSource(400);
            using var resp = Http.GetAsync(BaseUrl + "/", HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            return (int)resp.StatusCode < 500;
        }
        catch { return false; }
    }

    internal sealed record WhisperResult(string Text, double AvgLogProb, double NoSpeechProb, double MinWordProb, int WordCount, double DurationSec);

    static void StartKeepAlive()
    {
        if (Interlocked.Exchange(ref keepAliveStarted, 1) != 0) return;
        _ = Task.Run(KeepAliveLoop);
    }

    // Fire one 0.4 s silence /inference ping after the server is ready so CUDA kernels compile at boot
    // instead of on the user's first real command. Runs through the same single-flight gate as real
    // transcripts and never touches the voice pipeline (so it cannot log or emit a fake final).
    static void StartWarmup()
    {
        if (Interlocked.CompareExchange(ref warmupStarted, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            bool gateTaken = false;
            try
            {
                if (LifeCts.IsCancellationRequested || !IsReady) return;
                if (!TranscribeGate.Wait(2000)) return;
                gateTaken = true;
                if (LifeCts.IsCancellationRequested || !IsReady) return;
                var sw = Stopwatch.StartNew();
                byte[] wav = SherpaAsr.EncodeWav16k(new float[SherpaAsr.SampleRate * 4 / 10]);
                string prompt = "";
                if (UsePromptBias)
                {
                    string envPrompt = Environment.GetEnvironmentVariable("FEATHER_ASR_PROMPT");
                    prompt = TrimPromptTail(SanitizePrompt(string.IsNullOrWhiteSpace(envPrompt) ? DefaultPrompt : envPrompt.Trim()));
                    if (prompt.Length == 0) prompt = TrimPromptTail(DefaultPrompt);
                    prompt += ".";
                }
                int promptBytes = Encoding.UTF8.GetByteCount(prompt);
                int bodyLen = FormPrefix.Length + wav.Length + PromptFieldHeader.Length + promptBytes + FormSuffix.Length;
                byte[] body = ArrayPool<byte>.Shared.Rent(bodyLen);
                try
                {
                    int pos = 0;
                    Buffer.BlockCopy(FormPrefix, 0, body, pos, FormPrefix.Length);
                    pos += FormPrefix.Length;
                    Buffer.BlockCopy(wav, 0, body, pos, wav.Length);
                    pos += wav.Length;
                    Buffer.BlockCopy(PromptFieldHeader, 0, body, pos, PromptFieldHeader.Length);
                    pos += PromptFieldHeader.Length;
                    pos += Encoding.UTF8.GetBytes(prompt, 0, prompt.Length, body, pos);
                    Buffer.BlockCopy(FormSuffix, 0, body, pos, FormSuffix.Length);
                    pos += FormSuffix.Length;
                    using var content = new ByteArrayContent(body, 0, pos);
                    content.Headers.TryAddWithoutValidation("Content-Type", MultipartContentType);
                    using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/inference") { Content = content };
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(LifeCts.Token);
                    cts.CancelAfter(15000);
                    using var resp = Http.Send(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    using (var stream = resp.Content.ReadAsStream(cts.Token))
                    using (var drain = new MemoryStream())
                        stream.CopyToAsync(drain, cts.Token).GetAwaiter().GetResult();
                    Program.Log($"WhisperServer warmup {(resp.IsSuccessStatusCode ? "ok" : "HTTP " + (int)resp.StatusCode)} in {sw.ElapsedMilliseconds} ms");
                }
                finally { ArrayPool<byte>.Shared.Return(body); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Program.Log("WhisperServer warmup failed: " + PrivacyRedactor.RedactText(ex.GetBaseException().Message)); }
            finally
            {
                if (gateTaken) { try { TranscribeGate.Release(); } catch (ObjectDisposedException) { } }
            }
        });
    }

    static async Task KeepAliveLoop()
    {
        try
        {
            while (!LifeCts.IsCancellationRequested)
            {
                await Task.Delay(15000, LifeCts.Token).ConfigureAwait(false);
                if (LifeCts.IsCancellationRequested) continue;
                if (!IsReady)
                {
                    // Keep the managed GPU server warm across a crashed/exited child instead of waiting for the next utterance.
                    if (IsAvailable) _ = EnsureRunningAsync();
                    continue;
                }
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(LifeCts.Token);
                    cts.CancelAfter(1000);
                    using var resp = await Http.GetAsync(BaseUrl + "/", HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (LifeCts.IsCancellationRequested) { break; }
                catch { }
            }
        }
        catch (OperationCanceledException) { }
    }

    internal static string TryTranscribe(byte[] wavBytes) => TryTranscribeDetailed(wavBytes)?.Text;

    internal static WhisperResult TryTranscribeDetailed(byte[] wavBytes, CancellationToken ct = default)
        => TryTranscribeDetailed(wavBytes, wavBytes?.Length ?? 0, ct);

    static string UnavailableReason()
    {
        if (LifeCts.IsCancellationRequested) return "shutting down";
        Resolve();
        if (disabled) return "disabled";
        string exe = Volatile.Read(ref exePath);
        string model = modelPath;
        if (string.IsNullOrEmpty(exe)) return "whisper-server.exe not found";
        if (string.IsNullOrEmpty(model)) return "ggml model not found";
        if (startFailed && Environment.TickCount64 - Interlocked.Read(ref lastFailTick) < 30_000) return "start failed recently";
        if (!File.Exists(exe)) return "exe missing";
        if (!File.Exists(model)) return "model missing";
        return "not available";
    }

    static void LogThrottled(ref long tick, int intervalMs, string message)
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref tick);
        if (now - prev < intervalMs) return;
        if (Interlocked.CompareExchange(ref tick, now, prev) == prev) Program.Log(message);
    }

    static int RemainingMs(long startTimestamp, int budgetMs)
    {
        double elapsed = (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
        if (elapsed >= budgetMs) return 0;
        return Math.Max(1, budgetMs - (int)elapsed);
    }

    internal static WhisperResult TryTranscribeDetailed(byte[] wavBytes, int wavLength, CancellationToken ct = default)
    {
        if (wavBytes == null || wavLength < 44 || wavLength > wavBytes.Length || wavLength > MaxWavBytes || ct.IsCancellationRequested) return null;
        long callStart = Stopwatch.GetTimestamp();
        if (!IsAvailable)
        {
            LogThrottled(ref lastUnavailableLogTick, 3000, "WhisperServer unavailable (" + UnavailableReason() + "); using Parakeet");
            return null;
        }
        int audioMs = Math.Max(0, (wavLength - 44) / 32);
        // whisper-server runs inference under a single mutex and does not abort on client disconnect:
        // a just-canceled speculative request can still be draining on the GPU. Give the next real
        // request a bounded grace instead of timing it out and restarting a healthy server.
        long abortTick = Interlocked.Read(ref lastAbortedRequestTick);
        int drainGraceMs = abortTick > 0 && Environment.TickCount64 - abortTick < 1500 ? 800 : 0;
        int totalBudgetMs = Math.Clamp(1800 + audioMs * 45 / 100, 2200, 4500) + drainGraceMs;
        int readyBudget = Math.Min(350, RemainingMs(callStart, totalBudgetMs));
        if (readyBudget <= 0 || !WaitForReady(ct, readyBudget))
        {
            LogThrottled(ref lastUnavailableLogTick, 2000, $"WhisperServer not ready within {Math.Max(0, readyBudget)} ms (audio {audioMs} ms); using Parakeet");
            return null;
        }
        if (ct.IsCancellationRequested) return null;
        // Snapshot prompt only when opt-in screen-word bias is enabled; default sends empty prompt (Benson v0.8.0).
        string prompt = UsePromptBias ? SanitizePrompt(Prompt) : "";
        if (ct.IsCancellationRequested) return null;
        byte[] body = null;
        bool gateTaken = false;
        bool requestSent = false;
        int timeoutMs = totalBudgetMs;
        try
        {
            // whisper-server handles one request at a time; serialize so a final never queues behind a stale request.
            int gateBudget = Math.Min(2000, RemainingMs(callStart, totalBudgetMs));
            if (gateBudget <= 0 || !TranscribeGate.Wait(gateBudget, ct))
            {
                LogThrottled(ref lastTimeoutLogTick, 1000, $"WhisperServer busy: single-flight wait exceeded {Math.Max(0, gateBudget)} ms (audio {audioMs} ms); using Parakeet");
                return null;
            }
            gateTaken = true;
            ct.ThrowIfCancellationRequested();
            int promptBytes = Encoding.UTF8.GetByteCount(prompt);
            int bodyLen = FormPrefix.Length + wavLength + PromptFieldHeader.Length + promptBytes + FormSuffix.Length;
            if (bodyLen <= 0) return null;
            body = ArrayPool<byte>.Shared.Rent(bodyLen);
            int pos = 0;
            Buffer.BlockCopy(FormPrefix, 0, body, pos, FormPrefix.Length);
            pos += FormPrefix.Length;
            Buffer.BlockCopy(wavBytes, 0, body, pos, wavLength);
            pos += wavLength;
            Buffer.BlockCopy(PromptFieldHeader, 0, body, pos, PromptFieldHeader.Length);
            pos += PromptFieldHeader.Length;
            pos += Encoding.UTF8.GetBytes(prompt, 0, prompt.Length, body, pos);
            Buffer.BlockCopy(FormSuffix, 0, body, pos, FormSuffix.Length);
            pos += FormSuffix.Length;

            using var content = new ByteArrayContent(body, 0, pos);
            content.Headers.TryAddWithoutValidation("Content-Type", MultipartContentType);
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/inference") { Content = content };
            int requestBudget = RemainingMs(callStart, totalBudgetMs);
            if (requestBudget <= 0)
            {
                LogThrottled(ref lastTimeoutLogTick, 1000, $"WhisperServer timeout before request (audio {audioMs} ms); falling back to Parakeet");
                return null;
            }
            timeoutMs = requestBudget;
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(timeoutMs);
            requestSent = true;
            using var resp = Http.Send(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            if (ct.IsCancellationRequested) return null;
            if (!resp.IsSuccessStatusCode)
            {
                int status = (int)resp.StatusCode;
                string errText = "";
                try
                {
                    using var errStream = resp.Content.ReadAsStream(reqCts.Token);
                    using var reader = new StreamReader(errStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: false);
                    var chars = new char[512];
                    int n = reader.ReadAsync(chars.AsMemory(0, chars.Length), reqCts.Token).GetAwaiter().GetResult();
                    if (n > 0) errText = new string(chars, 0, n);
                }
                catch { }
                bool restartTransient = errText.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
                    errText.Contains("cuda", StringComparison.OrdinalIgnoreCase) ||
                    errText.Contains("oom", StringComparison.OrdinalIgnoreCase);
                bool busyStatus = status == 503 || status == 429;
                Program.Log($"WhisperServer HTTP {status} (audio {audioMs} ms, budget {timeoutMs} ms)" + (errText.Length > 0 ? " " + ShortError(errText) : ""));
                if (restartTransient) RecoverTransientLocked();
                else if (!busyStatus && status >= 500) RecordFailureLocked();
                // 429/503 means the server is alive but busy: keep it warm and do not count a
                // failure that could trigger an unnecessary restart loop.
                return null;
            }
            lock (ProcLock) consecutiveFailures = 0;
            StartKeepAlive();
            long? declaredLength = resp.Content.Headers.ContentLength;
            if (declaredLength.HasValue && declaredLength.Value > MaxResponseBytes)
            {
                Program.Log($"WhisperServer response too large ({declaredLength.Value} bytes)");
                return null;
            }
            byte[] payload;
            using (var stream = resp.Content.ReadAsStream(reqCts.Token))
            {
                using var ms = new MemoryStream();
                byte[] rbuf = ArrayPool<byte>.Shared.Rent(8192);
                try
                {
                    int total = 0;
                    while (true)
                    {
                        int n = stream.ReadAsync(rbuf.AsMemory(0, rbuf.Length), reqCts.Token).GetAwaiter().GetResult();
                        if (n <= 0) break;
                        total += n;
                        if (total > MaxResponseBytes)
                        {
                            Program.Log("WhisperServer response too large");
                            return null;
                        }
                        ms.Write(rbuf, 0, n);
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(rbuf); }
                payload = ms.ToArray();
            }
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
            var root = doc.RootElement;
            string text = root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString()?.Trim() ?? "") : "";
            text = CleanWhisperResponseText(text);
            double duration = root.TryGetProperty("duration", out var dur) && dur.TryGetDouble(out double d) && double.IsFinite(d) ? d : 0;
            if (duration <= 0 && audioMs > 0) duration = audioMs / 1000.0;
            double avgLp = 0, nsSum = 0, nsAllSum = 0, minWp = 1.0;
            int segCount = 0, nsCount = 0, nsAllCount = 0;
            bool sawWord = false;
            if (root.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
            {
                foreach (var seg in segs.EnumerateArray())
                {
                    if (seg.TryGetProperty("avg_logprob", out var lp) && lp.TryGetDouble(out double lpv) && double.IsFinite(lpv)) { avgLp += lpv; segCount++; }
                    if (seg.TryGetProperty("no_speech_prob", out var ns) && ns.TryGetDouble(out double nsv) && double.IsFinite(nsv))
                    {
                        nsAllSum += nsv;
                        nsAllCount++;
                        bool hasText = seg.TryGetProperty("text", out var st) && st.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(st.GetString());
                        if (hasText) { nsSum += nsv; nsCount++; }
                    }
                    if (seg.TryGetProperty("words", out var words) && words.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var wd in words.EnumerateArray())
                        {
                            if (wd.TryGetProperty("probability", out var wp) && wp.TryGetDouble(out double wpv) && double.IsFinite(wpv))
                            {
                                sawWord = true;
                                if (wpv < minWp) minWp = wpv;
                            }
                        }
                    }
                }
            }
            if (segCount > 0) avgLp /= segCount;
            double noSpeech = nsCount > 0 ? nsSum / nsCount : (nsAllCount > 0 ? nsAllSum / nsAllCount : 0);
            if (!sawWord) minWp = -1;
            int wc = string.IsNullOrWhiteSpace(text) ? 0 : text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (text.Length == 0)
                LogThrottled(ref lastEmptyLogTick, 1000, $"WhisperServer returned empty text (audio {audioMs} ms, alp={avgLp:0.00}, nsp={noSpeech:0.00}, d={duration:0.0}s)");
            ct.ThrowIfCancellationRequested();
            return new WhisperResult(text, avgLp, noSpeech, minWp, wc, duration);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (requestSent) Interlocked.Exchange(ref lastAbortedRequestTick, Environment.TickCount64);
            LogThrottled(ref lastCancelLogTick, 500, $"WhisperServer request cancelled (audio {audioMs} ms); falling back to Parakeet");
            return null;
        }
        catch (OperationCanceledException)
        {
            LogThrottled(ref lastTimeoutLogTick, 1000, $"WhisperServer timeout after {timeoutMs} ms (audio {audioMs} ms); falling back to Parakeet");
            // A timeout right after an aborted request is the server draining that stale pass, not a failure.
            long lastAbort = Interlocked.Read(ref lastAbortedRequestTick);
            if (lastAbort <= 0 || Environment.TickCount64 - lastAbort >= 2000)
                RecordFailureLocked();
            return null;
        }
        catch (Exception ex)
        {
            // A canceled speculative/final request can surface as HttpRequestException/IOException when
            // the socket abort races the token; never count a caller cancellation as a server failure.
            if (ct.IsCancellationRequested)
            {
                if (requestSent) Interlocked.Exchange(ref lastAbortedRequestTick, Environment.TickCount64);
                LogThrottled(ref lastCancelLogTick, 500, $"WhisperServer request cancelled (audio {audioMs} ms); falling back to Parakeet");
                return null;
            }
            Program.Log($"WhisperServer error (audio {audioMs} ms, budget {timeoutMs} ms): " + PrivacyRedactor.RedactText(ex.Message));
            RecordFailureLocked();
        }
        finally
        {
            if (gateTaken) { try { TranscribeGate.Release(); } catch (ObjectDisposedException) { } }
            if (body != null) ArrayPool<byte>.Shared.Return(body);
        }
        return null;
    }

    static string ShortError(string s)
    {
        s = PrivacyRedactor.RedactText(s ?? "");
        s = s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        return s.Length > 120 ? s[..120] : s;
    }

    static string CleanWhisperResponseText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = text.Trim();
        while (s.Length >= 2 &&
               ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'') || (s[0] == '`' && s[^1] == '`')))
            s = s[1..^1].Trim();
        if (s.Length > 0 && (s[0] == '"' || s[0] == '`')) s = s[1..].TrimStart();
        int start = 0;
        while (start < s.Length && (s[start] == ',' || s[start] == ';' || s[start] == ':'))
            start++;
        if (start > 0) s = s[start..].TrimStart();
        if (s.EndsWith("...", StringComparison.Ordinal) || s.EndsWith("\u2026", StringComparison.Ordinal))
            s = s.TrimEnd('.', '\u2026', '"', '\'', '`', ' ');
        int end = s.Length;
        while (end > 0)
        {
            char c = s[end - 1];
            if (char.IsWhiteSpace(c) || c == ',' || c == ';' || c == ':' || c == '"' || c == '\'' || c == '`')
                end--;
            else break;
        }
        s = end > 0 ? s[..end].TrimEnd() : "";
        if (s.Length >= 2 && (s[^1] is '.' or '!' or '?'))
        {
            char last = s[^1];
            int k = s.Length - 1;
            while (k > 0 && s[k - 1] == last) k--;
            if (k < s.Length - 1) s = s[..(k + 1)];
        }
        return s;
    }

    static void RecoverTransientLocked()
    {
        bool restart = false;
        lock (ProcLock)
        {
            ready = false;
            consecutiveFailures = 0;
            if (!externalServer)
            {
                needsRestart = true;
                restart = true;
            }
        }
        if (restart) _ = EnsureRunningAsync();
    }

    static void RecordFailureLocked()
    {
        bool restart = false;
        lock (ProcLock)
        {
            int fails = ++consecutiveFailures;
            bool dead = false;
            if (!externalServer)
            {
                var p = proc;
                if (p == null) dead = true;
                else { try { dead = p.HasExited; } catch { dead = true; } }
            }
            if (dead || fails >= MaxConsecutiveFailures)
            {
                ready = false;
                if (!externalServer)
                {
                    needsRestart = true;
                    restart = true;
                }
                consecutiveFailures = 0;
            }
        }
        if (restart) _ = EnsureRunningAsync();
    }

    static string NormalizeGhostText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        bool lastSpace = false;
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c) || c == '\'')
            {
                sb.Append(char.ToLowerInvariant(c));
                lastSpace = false;
            }
            else if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c))
            {
                if (!lastSpace && sb.Length > 0) { sb.Append(' '); lastSpace = true; }
            }
        }
        return sb.ToString().Trim();
    }

    static bool IsGhostPhraseText(string text)
    {
        string norm = NormalizeGhostText(text);
        if (norm.Length == 0) return true;
        return GhostPhraseRx.IsMatch(norm) || GhostSequenceRx.IsMatch(norm);
    }

    static bool IsWhisperGhost(string text)
    {
        string norm = NormalizeGhostText(text);
        if (norm.Length == 0) return true;
        return IsGhostPhraseText(text) || ShortAnswerPhraseRx.IsMatch(norm);
    }

    static bool ParakeetHasActionableContent(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (IsLikelyCommand(text)) return true;
        foreach (Match m in Regex.Matches(text, @"[A-Za-z][A-Za-z0-9\-]{3,}"))
            if (Actions.MatchesKnownAppName(m.Value)) return true;
        return false;
    }

    static bool IsLikelyCommand(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (CmdRx.IsMatch(text) || YesNoCommandRx.IsMatch(text)) return true;
        string norm = NormalizeGhostText(text);
        return norm.Length > 0 && ValidShortCommands.Contains(norm);
    }

    static bool IsTinyDanglingFragment(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 1 || words.Length > 2) return false;
        string norm = NormalizeGhostText(text);
        if (norm.Length == 0) return false;
        if (ValidShortCommands.Contains(norm)) return false;
        string lastNorm = NormalizeGhostText(words[^1]);
        return lastNorm.Length > 0 && DanglingTailWords.Contains(lastNorm);
    }

    static bool SharesContentToken(string whisperText, string parakeetText)
    {
        var pTokens = new List<string>();
        foreach (Match m in Regex.Matches(NormalizeGhostText(parakeetText), @"[a-z0-9']{2,}"))
        {
            string tok = m.Value;
            if (DanglingTailWords.Contains(tok)) continue;
            pTokens.Add(tok);
        }
        if (pTokens.Count == 0) return false;
        var wTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(NormalizeGhostText(whisperText), @"[a-z0-9']{2,}"))
            wTokens.Add(m.Value);
        foreach (string tok in pTokens)
            if (wTokens.Contains(tok)) return true;
        return false;
    }

    static int CountSharedContentTokens(string whisperText, string parakeetText, out int sharedTotal)
    {
        sharedTotal = 0;
        var wTokens = new HashSet<string>(StringComparer.Ordinal);
        var wContent = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(NormalizeGhostText(whisperText), @"[a-z0-9']{2,}"))
        {
            wTokens.Add(m.Value);
            if (!DanglingTailWords.Contains(m.Value)) wContent.Add(m.Value);
        }
        int content = 0;
        foreach (Match m in Regex.Matches(NormalizeGhostText(parakeetText), @"[a-z0-9']{2,}"))
        {
            string tok = m.Value;
            if (!wTokens.Contains(tok)) continue;
            sharedTotal++;
            if (wContent.Contains(tok)) content++;
        }
        return content;
    }

    static bool IsCorroboratedOverlap(string whisperText, string parakeetText)
    {
        int content = CountSharedContentTokens(whisperText, parakeetText, out int total);
        return content >= 2 || (content >= 1 && total >= 3);
    }

    static bool HasRepetitivePhrasing(string[] words)
    {
        if (words == null || words.Length < 2) return false;
        for (int i = 1; i < words.Length; i++)
            if (string.Equals(words[i], words[i - 1], StringComparison.Ordinal)) return true;
        for (int n = 2; n <= 4; n++)
        {
            for (int i = 0; i + n * 2 <= words.Length; i++)
            {
                bool same = true;
                for (int k = 0; k < n; k++)
                {
                    if (!string.Equals(words[i + k], words[i + n + k], StringComparison.Ordinal)) { same = false; break; }
                }
                if (same) return true;
            }
        }
        return false;
    }

    static bool IsCoherentNaturalUtterance(string text, WhisperResult w)
    {
        if (w == null || string.IsNullOrWhiteSpace(text)) return false;
        if (w.WordCount < 4 || w.NoSpeechProb >= 0.35) return false;
        if (IsGhostPhraseText(text)) return false;
        foreach (char c in text)
            if (c > 127 && char.IsLetter(c)) return false;
        string norm = NormalizeGhostText(text);
        string[] words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 4 || HasRepetitivePhrasing(words)) return false;
        int content = 0;
        foreach (string word in words)
            if (word.Length >= 3 && !DanglingTailWords.Contains(word)) content++;
        if (content < 2 && !IsLikelyCommand(text)) return false;
        if (DanglingTailWords.Contains(words[^1]) && !IsLikelyCommand(text)) return false;
        return true;
    }

    internal static (string text, string reason) SelectWhisperOrParakeet(WhisperResult w, string parakeetText)
    {
        if (w == null) return (parakeetText ?? "", "whisper-null");
        string p = (parakeetText ?? "").Trim();
        int pWords = p.Length == 0 ? 0 : p.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        bool pUseful = pWords > 0 && !SherpaAsr.IsBackchannelOrFiller(p) && !IsWhisperGhost(p);
        string wText = w.Text ?? "";
        // Whisper can return an empty transcript on clear speech (prompt/decode edge) while Parakeet
        // heard the command; never discard a clean Parakeet transcript just because Whisper was blank.
        if (string.IsNullOrWhiteSpace(wText))
            return (pUseful ? p : "", "whisper-empty");
        // Drop punctuation-only output, filler words, and subtitle/outro credits even when the
        // server reports mild logprob; on low-confidence ambient audio these are hallucinations.
        string normW = NormalizeGhostText(wText);
        if (normW.Length == 0 || IsGhostPhraseText(wText))
            return (pUseful ? p : "", "whisper-ghost");
        // Real short answers (Okay./Yes./No./Sure./Yeah./Alright./Got it.) were previously killed
        // unconditionally by the ghost list. Accept them when Whisper is confident and Parakeet
        // either agrees or does not propose a concrete command/known app.
        if (ShortAnswerPhraseRx.IsMatch(normW))
        {
            bool highConf = w.NoSpeechProb < 0.40 && w.AvgLogProb >= -0.35 && w.MinWordProb >= 0.40;
            string normP = NormalizeGhostText(p);
            bool agreed = normP.Length > 0 && normP == normW;
            bool parakeetActionable = ParakeetHasActionableContent(p);
            if (highConf && (agreed || !parakeetActionable))
                return (wText, "whisper-short-answer");
            if (SoftShortAnswerRx.IsMatch(normW))
            {
                // Both engines heard the same short answer: keep it even when far-field audio
                // lowered Whisper's word confidence, instead of treating it as an unconditional ghost.
                if (agreed && !parakeetActionable && w.NoSpeechProb < 0.55 && w.AvgLogProb >= -0.80)
                    return (wText, "whisper-short-answer");
                return (pUseful ? p : "", "whisper-ghost");
            }
        }
        if (w.NoSpeechProb >= 0.70)
        {
            if (pUseful) return (p, $"nsp={w.NoSpeechProb:0.00}");
            // Quiet far-field short commands ("pause", "more", "never mind", "scroll down") often trip
            // Whisper's no_speech_prob even when its text and word confidence are usable.
            if (w.WordCount <= 6 && IsLikelyCommand(wText) &&
                w.AvgLogProb >= -0.80 && (w.MinWordProb < 0 || w.MinWordProb >= 0.15))
                return (wText, $"whisper-command-nsp({w.NoSpeechProb:0.00})");
            return ("", $"nsp={w.NoSpeechProb:0.00}");
        }
        // Runaway monologue hallucination on short audio (e.g. 17 words in 2-3 s while Parakeet heard <=5 words).
        if (w.DurationSec > 0 && w.DurationSec <= 4.5 && w.WordCount > Math.Max(12, pWords * 2 + 5))
            return (pUseful ? p : "", $"runaway({w.WordCount}w/{w.DurationSec:0.0}s vs p={pWords}w)");
        // Uncorroborated fast-talk hallucination when Parakeet heard nothing.
        if (pWords == 0 && w.DurationSec > 0 && w.DurationSec <= 8 && w.WordCount > Math.Max(10, (int)(w.DurationSec * 3.0 + 3)))
            return ("", $"runaway-uncorr({w.WordCount}w/{w.DurationSec:0.0}s)");
        bool veryLowConf = w.AvgLogProb < -0.90 && w.MinWordProb < 0.14;
        if ((w.AvgLogProb < -0.95 || (w.WordCount >= 3 && w.AvgLogProb < -0.80)) && pUseful)
        {
            if (veryLowConf && IsTinyDanglingFragment(p) && !SharesContentToken(wText, p))
                return ("", $"dangling-frag(alp={w.AvgLogProb:0.00},wp={w.MinWordProb:0.00})");
            // Extreme low logprob is never rescued by Whisper's own text: keep an actionable Parakeet
            // command/app, otherwise drop wildly divergent ungrounded chatter instead of emitting it.
            if (w.AvgLogProb < -1.10)
            {
                if (ParakeetHasActionableContent(p))
                    return (p, $"low-alp({w.AvgLogProb:0.00})");
                if (!SharesContentToken(wText, p))
                    return ("", $"uncorr-chatter(alp={w.AvgLogProb:0.00},wp={w.MinWordProb:0.00})");
                return (p, $"low-alp({w.AvgLogProb:0.00})");
            }
            // Far-field dip on a longer utterance: a clean, coherent Whisper sentence is more reliable
            // than a short/gibberish Parakeet fragment, even when Whisper's worst word dipped.
            if (w.WordCount >= 4 && w.AvgLogProb >= -1.05 && w.AvgLogProb <= -0.60 &&
                w.NoSpeechProb < 0.35 && IsCoherentNaturalUtterance(wText, w) &&
                (!ParakeetHasActionableContent(p) || IsCorroboratedOverlap(wText, p)))
                return (wText, $"coherent-whisper(alp={w.AvgLogProb:0.00},wp={w.MinWordProb:0.00})");
            return (p, $"low-alp({w.AvgLogProb:0.00})");
        }
        // Prefer Parakeet only when Whisper has a genuinely broken word score (<0.12) and low logprob;
        // real short commands routinely dip to wp=0.18..0.24 on Whisper while Parakeet mishears them.
        if (pWords >= 2 && pUseful &&
            w.MinWordProb >= 0 && w.MinWordProb < 0.12 && w.AvgLogProb < -0.38)
        {
            if (veryLowConf && IsTinyDanglingFragment(p) && !SharesContentToken(wText, p))
                return ("", $"dangling-frag(alp={w.AvgLogProb:0.00},wp={w.MinWordProb:0.00})");
            // A coherent Whisper command should not be replaced by a short non-actionable Parakeet
            // fragment ("Data gravity.") just because one Whisper word dipped below 0.12.
            bool pShortNoVerb = pWords <= 2 && !IsLikelyCommand(p);
            if (w.WordCount >= 4 && w.NoSpeechProb < 0.35 && IsCoherentNaturalUtterance(wText, w) &&
                w.WordCount >= pWords + 2 &&
                (!ParakeetHasActionableContent(p) || (pShortNoVerb && IsLikelyCommand(wText))))
                return (wText, $"coherent-whisper-wp(alp={w.AvgLogProb:0.00},wp={w.MinWordProb:0.00})");
            return (p, $"low-conf(alp={w.AvgLogProb:0.00},wp={w.MinWordProb:0.00})");
        }
        // Prefer Parakeet when Whisper is shaky (wp < 0.38) and dropped an explicit command/app keyword Parakeet heard cleanly.
        if (pWords >= 2 && pUseful && w.MinWordProb >= 0 && w.MinWordProb < 0.38)
        {
            var wHits = CmdRx.Matches(wText).Select(m => m.Value.ToLowerInvariant().Replace(" ", "")).ToHashSet();
            bool pHasNewCmd = CmdRx.Matches(p).Any(m => !wHits.Contains(m.Value.ToLowerInvariant().Replace(" ", "")));
            if (!pHasNewCmd)
            {
                static bool IsKnownRescueWord(string s) =>
                    Actions.MatchesKnownAppName(s) ||
                    Knowledge.TryResolveCachedUrl(s, out _) ||
                    BrowserBookmarks.TryResolve(s, out _);
                var pToks = Regex.Matches(p, @"[A-Za-z][A-Za-z0-9\-]{1,}");
                for (int i = 0; i < pToks.Count; i++)
                {
                    string word = pToks[i].Value;
                    if (word.Length >= 3 && !wHits.Contains(word.ToLowerInvariant()) &&
                        IsKnownRescueWord(word) &&
                        !wText.Contains(word, StringComparison.OrdinalIgnoreCase))
                    {
                        pHasNewCmd = true;
                        break;
                    }
                    // Adjacent compound target rescue (e.g. "open router" -> "openrouter" when Whisper missed it).
                    if (i + 1 < pToks.Count && word.Equals("open", StringComparison.OrdinalIgnoreCase))
                    {
                        string compound = word.ToLowerInvariant() + pToks[i + 1].Value.ToLowerInvariant();
                        if (compound.Length >= 6 && IsKnownRescueWord(compound) &&
                            !wText.Contains(compound, StringComparison.OrdinalIgnoreCase))
                        {
                            pHasNewCmd = true;
                            break;
                        }
                    }
                }
            }
            if (pHasNewCmd)
            {
                if (veryLowConf && IsTinyDanglingFragment(p) && !SharesContentToken(wText, p))
                    return ("", $"dangling-frag(alp={w.AvgLogProb:0.00},wp={w.MinWordProb:0.00})");
                return (p, $"cmd-rescue(wp={w.MinWordProb:0.00})");
            }
        }
        // Drop weak uncorroborated Whisper room-noise guesses when Parakeet heard nothing or filler.
        // Never drop an explicit short command just because far-field audio lowered its confidence.
        if (!pUseful && !IsLikelyCommand(wText) &&
            ((w.MinWordProb >= 0 && w.MinWordProb < 0.30 && w.AvgLogProb < -0.30) ||
             (w.MinWordProb >= 0 && w.MinWordProb < 0.20) ||
             w.AvgLogProb < -0.60))
            return ("", $"weak-uncorr(alp={w.AvgLogProb:0.00},wp={w.MinWordProb:0.00})");
        return (wText, "whisper");
    }

    static void MarkFail(string err)
    {
        startFailed = true;
        Interlocked.Exchange(ref lastFailTick, Environment.TickCount64);
        ready = false;
        Interlocked.Exchange(ref warmupStarted, 0);
        Program.Log("WhisperServer start failed: " + PrivacyRedactor.RedactText(err ?? ""));
    }

    static void KillLocked()
    {
        ready = false;
        Interlocked.Exchange(ref warmupStarted, 0);
        try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        try { proc?.Dispose(); } catch { }
        proc = null;
    }

    internal static void Shutdown()
    {
        try { LifeCts.Cancel(); } catch { }
        lock (ProcLock) KillLocked();
    }
}
