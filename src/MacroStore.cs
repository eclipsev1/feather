using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// User-verified, zero-hardcoding local workflow macro store (%LOCALAPPDATA%\Lightning\macros.json).
/// Only records safe non-destructive, non-typing, non-kill steps (press/open/focus_app/seek_media/media_cmd/set_volume/mute_app/scroll).
/// Replays via exact normalized match, parameterized template binding, or SemanticGate cosine >= 0.89 scoped to foreground app class.
/// </summary>
internal static class MacroStore
{
    internal sealed class MacroStep
    {
        public string Action { get; set; } = "";
        public string Target { get; set; } = "";
        public string Text { get; set; } = "";
        public string Key { get; set; } = "";
        public string Direction { get; set; } = "";
        public int Value { get; set; }
    }

    internal sealed class MacroEntry
    {
        public string Id { get; set; } = "";
        public string Intent { get; set; } = "";
        public string AppClass { get; set; } = "";
        public List<MacroStep> Steps { get; set; } = new();
        public int VerifiedCount { get; set; } = 1;
        public long LastUsedUnix { get; set; }
    }

    const int MaxEntries = 64;
    const int MaxStepsPerMacro = 12;
    const int MaxSlots = 3;
    const int StepGapMs = 8;

    static readonly object Gate = new();
    static List<MacroEntry> cache;
    // Immutable snapshot of `cache` used by the lock-free exact-match fast path in TryMatch.
    // Rebuilt under Gate whenever `cache` is replaced or structurally changed (exactVersion bump).
    sealed class ExactIndex
    {
        internal readonly List<MacroEntry> Source;
        internal readonly int Version;
        internal readonly int Count;
        internal readonly MacroEntry[] Entries;
        internal readonly string[] Intents;
        internal readonly string[] Apps;
        internal ExactIndex(List<MacroEntry> source, int version, int count, MacroEntry[] entries, string[] intents, string[] apps)
        {
            Source = source;
            Version = version;
            Count = count;
            Entries = entries;
            Intents = intents;
            Apps = apps;
        }
    }
    static ExactIndex exactIndex;
    static int exactVersion;
    static readonly Dictionary<string, float[]> IntentEmbeddings = new(StringComparer.Ordinal);
    static readonly Dictionary<string, Regex> TemplateRegexCache = new(StringComparer.Ordinal);
    static readonly JsonSerializerOptions SaveOptions = new() { WriteIndented = true };
    static readonly HashSet<string> SafeActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "press", "open", "focus_app", "scroll", "seek_media", "media_cmd", "set_volume", "mute_app"
    };
    static readonly HashSet<string> DestructiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "enter", "return", "delete", "del", "backspace",
        "alt+f4", "ctrl+w", "ctrl+shift+del", "ctrl+shift+delete",
        "shift+delete", "ctrl+alt+del", "ctrl+alt+delete", "win+l",
        "win+r", "win+x", "ctrl+shift+esc", "ctrl+esc"
    };

    static readonly Regex KeySpacePlusRx = new(@"\s*\+\s*", RegexOptions.CultureInvariant);
    static readonly Regex UnsafeGoalRx = new(
        @"\b(?:delete|remove|trash|erase|shred|format|reset|uninstall|clear|kill|close|pay|buy|purchase|checkout|order|transfer|approve|confirm|submit|publish|post|password|credential|secret|token|api\s+key|login|sign\s+in|send|email|message|type|write)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex UnsafeBindingRx = new(
        @"\b(?:delete|remove|trash|erase|shred|format|reset|uninstall|clear|kill|close|pay|buy|purchase|checkout|order|transfer|approve|confirm|submit|publish|post|password|credential|secret|token|api\s*key|login|sign\s*in|send|email|message|type|write|javascript|vbscript|ms-msdt|data)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly string[] BlockedSchemePrefixes =
        ["javascript:", "data:", "vbscript:", "ms-msdt:", "ms-msdt2:", "file:", "search-ms:", "ms-officecmd:", "shell:"];
    static readonly string[] ExecutableExtensions =
        [".exe", ".bat", ".cmd", ".com", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".scr", ".pif", ".msi", ".msp", ".reg", ".cpl", ".lnk", ".url", ".jar", ".py", ".pyw"];

    static bool HasUnsafeControlChars(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (char c in value)
            if (char.IsControl(c)) return true;
        return false;
    }

    static bool HasBlockedScheme(string value)
    {
        string t = (value ?? "").Trim();
        foreach (string prefix in BlockedSchemePrefixes)
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool HasPathTraversal(string value)
    {
        string t = value ?? "";
        if (t.Contains("..", StringComparison.Ordinal)) return true;
        foreach (string part in t.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            if (part == ".." || part == ".") return true;
        return false;
    }

    static bool IsUnsafeStoredTarget(string target)
    {
        string t = (target ?? "").Trim();
        if (t.Length == 0) return false;
        if (HasUnsafeControlChars(t) || HasBlockedScheme(t) || HasPathTraversal(t)) return true;
        if (t.Contains('\n') || t.Contains('\r')) return true;
        // Refuse direct execution of scripts/binaries from persisted or untrusted macros.
        string noQuery = t;
        int q = noQuery.IndexOfAny(['?', '#']);
        if (q >= 0) noQuery = noQuery[..q];
        foreach (string ext in ExecutableExtensions)
            if (noQuery.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool IsTrustedBuiltInId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 96 || HasUnsafeControlChars(id) ||
            !id.StartsWith("builtin:", StringComparison.Ordinal)) return false;
        string rest = id[8..];
        if (rest.StartsWith("settings:", StringComparison.Ordinal)) return rest.Length > 9 && rest.Length <= 80;
        return rest is "browser:close_tab" or "browser:incognito" or "browser:downloads" or
            "browser:history" or "browser:bookmarks" or "browser:open_tab_search" or "browser:github_releases" or
            "browser:new_tab" or "browser:new_window" or "browser:reopen_tab" or
            "browser:refresh" or "browser:back" or "browser:forward" or
            "vscode:palette" or "vscode:quick_open" or "vscode:terminal" or "vscode:sidebar" or "vscode:run_command" or
            "discord:switcher" or "discord:mute" or "discord:deafen" or "discord:jump_channel" or
            "spotify:like" or "spotify:play_query" or
            "explorer:new_folder" or "explorer:up" or "explorer:create_folder" or
            "notepad:quick_note";
    }

    static readonly HashSet<string> BuiltInPressKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ctrl+w", "ctrl+shift+n", "ctrl+j", "ctrl+h", "ctrl+shift+o", "ctrl+shift+p", "ctrl+p",
        "ctrl+`", "ctrl+b", "ctrl+k", "ctrl+shift+m", "ctrl+shift+d", "alt+shift+b", "alt+up",
        "ctrl+t", "ctrl+n", "ctrl+shift+t", "ctrl+r", "alt+left", "alt+right", "enter"
    };

    static bool IsBuiltInStepAllowed(string id, MacroStep s)
    {
        string action = s.Action ?? "";
        if (action is not ("press" or "type" or "wait" or "open" or "focus_app" or "scroll" or "seek_media" or "media_cmd" or "set_volume" or "mute_app"))
            return false;
        if (action == "press")
        {
            string k = KeySpacePlusRx.Replace((s.Key ?? "").Trim().ToLowerInvariant(), "+");
            if (!BuiltInPressKeys.Contains(k)) return false;
        }
        if (action == "wait" && (s.Value < 0 || s.Value > 2000)) return false;
        if (action == "type")
        {
            if (string.IsNullOrEmpty(s.Text) || s.Text.Length > 240) return false;
            // Only the code-defined workflows that actually contain a typed payload may type.
            if (id is not ("builtin:spotify:play_query" or "builtin:discord:jump_channel" or
                "builtin:vscode:run_command" or "builtin:browser:open_tab_search" or
                "builtin:notepad:quick_note" or "builtin:explorer:create_folder"))
                return false;
        }
        if (action is "open" or "focus_app")
        {
            string t = (s.Target ?? "").Trim();
            if (id.StartsWith("builtin:settings:", StringComparison.Ordinal))
            {
                if (action != "open" || !t.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase)) return false;
            }
            else if (id == "builtin:browser:github_releases")
            {
                if (action != "open" || !t.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) ||
                    !t.EndsWith("/releases", StringComparison.OrdinalIgnoreCase)) return false;
            }
            else if (t.Contains("://", StringComparison.Ordinal) || t.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    static bool IsValidPersistedStep(MacroStep s)
    {
        if (s == null) return false;
        string action = s.Action ?? "";
        if (!SafeActions.Contains(action)) return false;
        if (HasUnsafeControlChars(s.Target) || HasUnsafeControlChars(s.Text) ||
            HasUnsafeControlChars(s.Key) || HasUnsafeControlChars(s.Direction)) return false;
        if (action == "press" && IsDestructiveKey(s.Key)) return false;
        if (action is "open" or "focus_app" or "mute_app" or "set_volume" or "seek_media" or "media_cmd")
        {
            bool isSlot = ExactPlaceholderRx.IsMatch(s.Target) &&
                          int.TryParse(s.Target.AsSpan(1, s.Target.Length - 2), out int slot) && slot >= 0 && slot < MaxSlots;
            if (!isSlot && IsUnsafeStoredTarget(s.Target)) return false;
        }
        if (action == "scroll" && s.Direction.Length > 0 &&
            !s.Direction.Equals("up", StringComparison.OrdinalIgnoreCase) &&
            !s.Direction.Equals("down", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
    static readonly Regex PlaceholderRx = new(@"\{(\d+)\}", RegexOptions.CultureInvariant);
    static readonly Regex ExactPlaceholderRx = new(@"^\{(\d+)\}$", RegexOptions.CultureInvariant);

    static bool IsDestructiveKey(string key)
    {
        string k = KeySpacePlusRx.Replace((key ?? "").Trim().ToLowerInvariant(), "+");
        return k.Length == 0 || DestructiveKeys.Contains(k);
    }

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lightning", "macros.json");

    static string NormalizeIntent(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        // Fast path: already lowercase ASCII tokens separated by single spaces, no edge spaces.
        bool simple = true;
        bool prevSpace = true;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            bool keep = (uint)(c - 'a') <= 25 || (uint)(c - '0') <= 9 || c == '%';
            if (keep) { prevSpace = false; continue; }
            if (c == ' ' && !prevSpace) { prevSpace = true; continue; }
            simple = false;
            break;
        }
        if (simple && raw.Length > 0 && raw[^1] != ' ') return raw;
        string lowered = raw.Trim().ToLowerInvariant();
        if (lowered.Length == 0) return "";
        char[] rented = null;
        Span<char> buf = stackalloc char[128];
        if (lowered.Length > 128)
        {
            rented = ArrayPool<char>.Shared.Rent(lowered.Length);
            buf = rented;
        }
        int n = 0;
        bool space = false;
        for (int i = 0; i < lowered.Length; i++)
        {
            char c = lowered[i];
            bool keep = (uint)(c - 'a') <= 25 || (uint)(c - '0') <= 9 || c == '%';
            if (keep)
            {
                buf[n++] = c;
                space = false;
            }
            else if (!space && n > 0)
            {
                buf[n++] = ' ';
                space = true;
            }
        }
        while (n > 0 && buf[n - 1] == ' ') n--;
        string result = new string(buf[..n]);
        if (rented != null) ArrayPool<char>.Shared.Return(rented);
        return result;
    }

    static string LowerFast(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c > 127 || (uint)(c - 'A') <= 25) return s.ToLowerInvariant();
        }
        return s;
    }

    static List<MacroEntry> LoadLocked()
    {
        if (cache != null) return cache;
        try
        {
            string dir = Path.GetDirectoryName(FilePath);
            // Never load through a symlink/junction planted at the macro store directory either.
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) &&
                (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
            {
                cache = new List<MacroEntry>();
                exactVersion++;
                return cache;
            }
            if (File.Exists(FilePath))
            {
                // Never load through a symlink/junction planted at the macro store path.
                if ((File.GetAttributes(FilePath) & FileAttributes.ReparsePoint) != 0) { cache = new List<MacroEntry>(); exactVersion++; return cache; }
                string json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<List<MacroEntry>>(json) ?? new List<MacroEntry>();
                var clean = new List<MacroEntry>(loaded.Count);
                foreach (var m in loaded)
                {
                    if (m == null || string.IsNullOrWhiteSpace(m.Id) || string.IsNullOrWhiteSpace(m.Intent) || m.Steps == null) continue;
                    // Persisted entries must never be able to impersonate a code-defined built-in macro.
                    if (m.Id.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase)) continue;
                    if (m.Id.Length > 64 || m.Intent.Length > 200 || HasUnsafeControlChars(m.Id) || HasUnsafeControlChars(m.Intent) ||
                        HasUnsafeControlChars(m.AppClass)) continue;
                    m.AppClass = (m.AppClass ?? "").Trim().ToLowerInvariant();
                    m.Intent = m.Intent.Trim();
                    // Persisted entries must never carry secrets or oversized fields into match/replay.
                    if (m.AppClass.Length > 64 || PrivacyRedactor.HasSecret(m.Intent) || PrivacyRedactor.HasSecret(m.AppClass)) continue;
                    m.Steps = m.Steps.Where(s => s != null).ToList();
                    if (m.Steps.Count == 0 || m.Steps.Count > MaxStepsPerMacro) continue;
                    bool valid = true;
                    foreach (var s in m.Steps)
                    {
                        s.Action = s.Action ?? "";
                        s.Target = s.Target ?? "";
                        s.Text = s.Text ?? "";
                        s.Key = s.Key ?? "";
                        s.Direction = s.Direction ?? "";
                        if (s.Target.Length > 512 || s.Text.Length > 256 || s.Key.Length > 64 || s.Direction.Length > 16) { valid = false; break; }
                        if (PrivacyRedactor.HasSecret(s.Target) || PrivacyRedactor.HasSecret(s.Text)) { valid = false; break; }
                        if (!IsValidPersistedStep(s)) { valid = false; break; }
                    }
                    if (!valid) continue;
                    if (m.VerifiedCount < 1) m.VerifiedCount = 1;
                    if (m.VerifiedCount > 1_000_000) m.VerifiedCount = 1_000_000;
                    clean.Add(m);
                }
                cache = clean;
                exactVersion++;
            }
            else { cache = new List<MacroEntry>(); exactVersion++; }
        }
        catch { cache = new List<MacroEntry>(); exactVersion++; }
        return cache;
    }

    static void SaveLocked()
    {
        if (Actions.ForegroundWindowOverride != null) return;
        string tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string dir = Path.GetDirectoryName(FilePath)!;
            // Refuse to write through a redirected state directory as well as a redirected file.
            if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
            Directory.CreateDirectory(dir);
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
            // Refuse to replace a reparse point/symlink planted at the macro store path.
            if (File.Exists(FilePath) && (File.GetAttributes(FilePath) & FileAttributes.ReparsePoint) != 0) return;
            string json = JsonSerializer.Serialize(cache ?? new List<MacroEntry>(), SaveOptions);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16_384, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    static bool AnyEntryWithIntentLocked(List<MacroEntry> list, string intent)
    {
        for (int i = 0; i < list.Count; i++)
            if (string.Equals(list[i].Intent, intent, StringComparison.Ordinal)) return true;
        return false;
    }

    static void InvalidateIntentLocked(string intent)
    {
        if (string.IsNullOrEmpty(intent)) return;
        IntentEmbeddings.Remove(intent);
        TemplateRegexCache.Remove(intent);
    }

    // ---------- parameterized templates ----------

    static int FindWholePhrase(string text, string phrase, int start)
    {
        for (int i = start; ; )
        {
            int idx = text.IndexOf(phrase, i, StringComparison.Ordinal);
            if (idx < 0) return -1;
            bool leftOk = idx == 0 || text[idx - 1] == ' ';
            int end = idx + phrase.Length;
            bool rightOk = end == text.Length || text[end] == ' ';
            if (leftOk && rightOk) return idx;
            i = idx + 1;
        }
    }

    static bool ReplaceWholePhrase(StringBuilder sb, string phrase, string replacement)
    {
        string cur = sb.ToString();
        int idx = FindWholePhrase(cur, phrase, 0);
        if (idx < 0) return false;
        sb.Remove(idx, phrase.Length).Insert(idx, replacement);
        return true;
    }

    // Turns concrete safe-step literals that appear verbatim in the goal into "{n}" slots so a one-off
    // value (app name, query text) does not overfit the whole macro to that literal.
    static string BuildTemplate(string norm, IReadOnlyList<AgentLoop.StepAction> steps, out string[] slotPerStep)
    {
        slotPerStep = new string[steps.Count];
        var template = new StringBuilder(norm);
        var slotValues = new List<(string Literal, string Token)>();
        for (int i = 0; i < steps.Count && slotValues.Count < MaxSlots; i++)
        {
            var s = steps[i];
            bool canParam = s.Action is "open" or "focus_app" or "mute_app" or "set_volume" or "type";
            if (!canParam) continue;
            string literal = (s.Action == "type" ? s.Text : s.Target) ?? "";
            if (literal.Length < 2 || literal.Length > 64) continue;
            string low = literal.Trim().ToLowerInvariant();
            string normLit = NormalizeIntent(low);
            // Only clean alphanumeric literals: normalized slot extraction can then be substituted verbatim.
            if (normLit.Length < 2 || !string.Equals(normLit, low, StringComparison.Ordinal)) continue;
            string token = null;
            foreach (var (lit, tok) in slotValues)
                if (string.Equals(lit, normLit, StringComparison.Ordinal)) { token = tok; break; }
            if (token == null)
            {
                string t = "{" + slotValues.Count + "}";
                if (!ReplaceWholePhrase(template, normLit, t)) continue;
                token = t;
                slotValues.Add((normLit, t));
            }
            slotPerStep[i] = token;
        }
        if (slotValues.Count == 0) return norm;
        string result = template.ToString();
        // Require real literal anchor text beyond the slots so "{0}" never matches arbitrary goals.
        string skeleton = NormalizeIntent(PlaceholderRx.Replace(result, " "));
        if (skeleton.Length < 3 || !Regex.IsMatch(skeleton, @"[a-z0-9]{2,}"))
        {
            slotPerStep = new string[steps.Count];
            return norm;
        }
        // Every slot token must be sequential ({0}, {1}, ...) and occur exactly once in the template.
        for (int i = 0; i < slotValues.Count; i++)
        {
            string token = "{" + i + "}";
            if (!string.Equals(slotValues[i].Token, token, StringComparison.Ordinal) ||
                Regex.Matches(result, Regex.Escape(token)).Count != 1)
            {
                slotPerStep = new string[steps.Count];
                return norm;
            }
        }
        return result;
    }

    static void AppendLiteralPattern(StringBuilder sb, ReadOnlySpan<char> literal)
    {
        foreach (char c in literal)
        {
            if (c == ' ') sb.Append(@"\s+");
            else if (char.IsAsciiLetterOrDigit(c) || c == '%' || c == '-') sb.Append(c);
            else sb.Append(Regex.Escape(c.ToString()));
        }
    }

    static Regex BuildTemplateRegex(string template)
    {
        var sb = new StringBuilder(@"\A");
        int last = 0;
        foreach (Match m in PlaceholderRx.Matches(template))
        {
            AppendLiteralPattern(sb, template.AsSpan(last, m.Index - last));
            sb.Append("(.+?)");
            last = m.Index + m.Length;
        }
        AppendLiteralPattern(sb, template.AsSpan(last));
        sb.Append(@"\z");
        return new Regex(sb.ToString(), RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    }

    static Regex GetTemplateRegexLocked(string template)
    {
        if (TemplateRegexCache.TryGetValue(template, out var rx)) return rx;
        rx = BuildTemplateRegex(template);
        if (TemplateRegexCache.Count > 256) TemplateRegexCache.Clear();
        TemplateRegexCache[template] = rx;
        return rx;
    }

    static bool TryMatchTemplateLocked(string template, string norm, out Dictionary<int, string> bindings)
    {
        bindings = null;
        Regex rx = GetTemplateRegexLocked(template);
        Match m;
        try { m = rx.Match(norm); }
        catch (RegexMatchTimeoutException) { return false; }
        if (!m.Success) return false;
        var map = new Dictionary<int, string>();
        int group = 1;
        foreach (Match ph in PlaceholderRx.Matches(template))
        {
            if (!int.TryParse(ph.Groups[1].Value, out int slot)) return false;
            if (slot < 0 || slot >= MaxSlots) return false;
            if (group >= m.Groups.Count) return false;
            if (map.ContainsKey(slot)) return false;
            map[slot] = m.Groups[group].Value;
            group++;
        }
        if (map.Count == 0) return false;
        bindings = map;
        return true;
    }

    static bool ValidateBindings(Dictionary<int, string> bindings)
    {
        if (bindings == null || bindings.Count == 0) return false;
        foreach (var kv in bindings)
        {
            string v = kv.Value ?? "";
            if (v.Length == 0 || v.Length > 64) return false;
            if (v[0] == ' ' || v[v.Length - 1] == ' ') return false;
            bool hasAlnum = false;
            foreach (char c in v)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c == ' ' || c == '%')) return false;
                if (char.IsAsciiLetterOrDigit(c)) hasAlnum = true;
            }
            if (!hasAlnum) return false;
            if (v is "it" or "that" or "this" or "the" or "a" or "an" or "my" or "app" or "window" or "tab" or
                "uh" or "um" or "erm" or "er" or "ah" or "oh" or "hmm" or "huh" or "like" or "you" or "know" or
                "please" or "now" or "there" or "here" or "one" or "thing" or "stuff" or "something" or "anything") return false;
            if (UnsafeBindingRx.IsMatch(v)) return false;
            if (v.Contains("..", StringComparison.Ordinal) || v.Contains('/') || v.Contains('\\') || v.Contains(':')) return false;
            if (v.Contains("%2e", StringComparison.OrdinalIgnoreCase) || v.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
                v.Contains("%5c", StringComparison.OrdinalIgnoreCase) || v.Contains("%00", StringComparison.Ordinal)) return false;
            if (PrivacyRedactor.RedactText(v).Contains("[redacted", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    static string Substitute(string value, Dictionary<int, string> bindings)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOf('{') < 0) return value ?? "";
        Match m = ExactPlaceholderRx.Match(value);
        if (!m.Success) return value;
        return int.TryParse(m.Groups[1].Value, out int slot) && bindings.TryGetValue(slot, out string v) ? v : value;
    }

    static MacroEntry BindEntry(MacroEntry m, string norm, Dictionary<int, string> bindings)
    {
        var steps = new List<MacroStep>(m.Steps.Count);
        foreach (var s in m.Steps)
        {
            steps.Add(new MacroStep
            {
                Action = s.Action,
                Target = Substitute(s.Target, bindings),
                Text = Substitute(s.Text, bindings),
                Key = s.Key,
                Direction = s.Direction,
                Value = s.Value
            });
        }
        return new MacroEntry
        {
            Id = m.Id,
            Intent = norm,
            AppClass = m.AppClass,
            Steps = steps,
            VerifiedCount = m.VerifiedCount,
            LastUsedUnix = m.LastUsedUnix
        };
    }

    // ---------- recording ----------

    internal static bool IsEligibleForSave(string goal, IReadOnlyList<AgentLoop.StepAction> steps)
    {
        if (string.IsNullOrWhiteSpace(goal) || steps == null || steps.Count < 2 || steps.Count > 5) return false;
        string g = goal.ToLowerInvariant();
        if (UnsafeGoalRx.IsMatch(g)) return false;
        foreach (var s in steps)
        {
            if (s == null || !SafeActions.Contains(s.Action)) return false;
            if (s.Action == "press" && IsDestructiveKey(s.Key)) return false;
            if (s.Action == "media_cmd" && !AgentLoop.GoalHasMediaCue(goal)) return false;
            if (s.Action == "focus_app" && !string.IsNullOrWhiteSpace(s.Target) &&
                !s.Target.StartsWith('{') && !AgentLoop.GoalMentionsTarget(goal, s.Target))
                return false;
        }
        return true;
    }

    internal static void RecordVerified(string goal, string appClass, IReadOnlyList<AgentLoop.StepAction> steps)
    {
        if (Actions.ForegroundWindowOverride != null || !IsEligibleForSave(goal, steps)) return;
        string app = (appClass ?? "").Trim().ToLowerInvariant();
        if (PrivacyAppPolicy.IsPrivacyBlocked(app, "") ||
            (app.Length > 0 && PrivacyAppPolicy.IsSystemSecurityOrSelf(app)) ||
            PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
            return;
        string redactedGoal = PrivacyRedactor.RedactText(goal);
        if (redactedGoal.Contains("[redacted", StringComparison.OrdinalIgnoreCase)) return;
        string norm = NormalizeIntent(redactedGoal);
        if (norm.Length < 6 || norm.Length > 100 || HasNegationToken(norm)) return;
        foreach (var s in steps)
        {
            string tgt = s.Target ?? "";
            if (HasUnsafeControlChars(s.Target) || HasUnsafeControlChars(s.Text) ||
                HasUnsafeControlChars(s.Key) || HasUnsafeControlChars(s.Direction)) return;
            if (tgt.Length > 512 || (s.Text?.Length ?? 0) > 256 || (s.Key?.Length ?? 0) > 64 || (s.Direction?.Length ?? 0) > 16) return;
            if (s.Action == "open" && tgt.Length > 0 &&
                (tgt.Contains('?') || tgt.Contains('@') || tgt.Contains('#') ||
                 HasBlockedScheme(tgt) || HasPathTraversal(tgt)))
                return;
            // Never persist secrets/PII in any step field, including typed payloads.
            if (PrivacyRedactor.HasSecret(tgt) || PrivacyRedactor.HasSecret(s.Text) ||
                PrivacyRedactor.HasSecret(s.Key) || PrivacyRedactor.HasSecret(s.Direction))
                return;
            if (tgt.Length > 0 &&
                PrivacyRedactor.RedactText(tgt).Contains("[redacted", StringComparison.OrdinalIgnoreCase))
                return;
        }
        string template = BuildTemplate(norm, steps, out string[] slotPerStep);
        lock (Gate)
        {
            var list = LoadLocked();
            var existing = list.FirstOrDefault(m =>
                string.Equals(m.Intent, norm, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(m.AppClass, app, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.VerifiedCount++;
                existing.LastUsedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                SaveLocked();
                return;
            }
            if (!string.Equals(template, norm, StringComparison.Ordinal))
            {
                var templated = list.FirstOrDefault(m =>
                    string.Equals(m.Intent, template, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(m.AppClass, app, StringComparison.OrdinalIgnoreCase));
                if (templated != null)
                {
                    templated.VerifiedCount++;
                    templated.LastUsedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    SaveLocked();
                    return;
                }
            }
            var entry = new MacroEntry
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Intent = template,
                AppClass = app,
                Steps = new List<MacroStep>(steps.Count),
                VerifiedCount = 1,
                LastUsedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            for (int i = 0; i < steps.Count; i++)
            {
                var s = steps[i];
                string slot = slotPerStep[i];
                entry.Steps.Add(new MacroStep
                {
                    Action = s.Action,
                    Target = slot != null && (s.Action is "open" or "focus_app" or "mute_app" or "set_volume") ? slot : PrivacyRedactor.RedactText(s.Target ?? ""),
                    Text = slot != null && s.Action == "type" ? slot : PrivacyRedactor.RedactText(s.Text ?? ""),
                    Key = s.Key ?? "",
                    Direction = s.Direction ?? "",
                    Value = s.Ms
                });
            }
            list.Add(entry);
            exactVersion++;
            InvalidateIntentLocked(norm);
            InvalidateIntentLocked(template);
            if (list.Count > MaxEntries)
            {
                int drop = 0;
                for (int i = 1; i < list.Count; i++)
                {
                    if (list[i].VerifiedCount < list[drop].VerifiedCount ||
                        (list[i].VerifiedCount == list[drop].VerifiedCount && list[i].LastUsedUnix < list[drop].LastUsedUnix))
                        drop = i;
                }
                string droppedIntent = list[drop].Intent;
                list.RemoveAt(drop);
                exactVersion++;
                if (!AnyEntryWithIntentLocked(list, droppedIntent))
                    InvalidateIntentLocked(droppedIntent);
            }
            SaveLocked();
            Program.Log($"MacroStore saved '{template}' ({entry.Steps.Count} steps, app={entry.AppClass})");
        }
    }

    // ---------- matching ----------

    // Token-level negation scan. Written as direct char comparisons with no span/helper calls:
    // this runs on every exact match, and span IndexOf/SequenceEqual calls cost ~0.35 us per hit.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool HasNegationToken(string norm)
    {
        int n = norm.Length;
        int start = 0;
        bool prevDon = false;
        while (start < n)
        {
            int end = start;
            while (end < n && norm[end] != ' ') end++;
            int len = end - start;
            char c0 = norm[start];
            bool neg = false;
            if (len == 3 && c0 == 'n' && norm[start + 1] == 'o' && norm[start + 2] == 't') neg = true;
            else if (len == 5 && c0 == 'n' && norm[start + 1] == 'e' && norm[start + 2] == 'v' && norm[start + 3] == 'e' && norm[start + 4] == 'r') neg = true;
            else if (len == 4 && c0 == 'd' && norm[start + 1] == 'o' && norm[start + 2] == 'n' && norm[start + 3] == 't') neg = true;
            else if (len == 4 && c0 == 's' && norm[start + 1] == 't' && norm[start + 2] == 'o' && norm[start + 3] == 'p') neg = true;
            else if (len == 6 && c0 == 'c' && norm[start + 1] == 'a' && norm[start + 2] == 'n' && norm[start + 3] == 'c' && norm[start + 4] == 'e' && norm[start + 5] == 'l') neg = true;
            else if (len == 7 && c0 == 'i' && norm[start + 1] == 'n' && norm[start + 2] == 's' && norm[start + 3] == 't' && norm[start + 4] == 'e' && norm[start + 5] == 'a' && norm[start + 6] == 'd') neg = true;
            else if (len == 1 && prevDon && c0 == 't') neg = true;
            if (neg) return true;
            prevDon = len == 3 && c0 == 'd' && norm[start + 1] == 'o' && norm[start + 2] == 'n';
            if (end >= n) break;
            start = end + 1;
        }
        return false;
    }

    // Rebuilds the lock-free exact-match snapshot. Caller must hold Gate.
    static void EnsureExactIndexLocked(List<MacroEntry> list)
    {
        ExactIndex cur = exactIndex;
        if (cur != null && cur.Version == exactVersion && ReferenceEquals(cur.Source, list) && cur.Count == list.Count)
            return;
        int n = list.Count;
        var entries = new MacroEntry[n];
        var intents = new string[n];
        var apps = new string[n];
        for (int i = 0; i < n; i++)
        {
            MacroEntry m = list[i];
            entries[i] = m;
            intents[i] = m.Intent ?? "";
            apps[i] = m.AppClass ?? "";
        }
        Volatile.Write(ref exactIndex, new ExactIndex(list, exactVersion, n, entries, intents, apps));
    }

    internal static MacroEntry TryMatch(string utterance, string appClass)
    {
        string norm = utterance;
        if (string.IsNullOrEmpty(norm)) return null;
        // Inline the already-normalized check so the hot path never calls NormalizeIntent's slower trim/split branch.
        bool normalized = norm[norm.Length - 1] != ' ';
        if (normalized)
        {
            bool prevSpace = true;
            for (int i = 0; i < norm.Length; i++)
            {
                char c = norm[i];
                if ((uint)(c - 'a') <= 25 || (uint)(c - '0') <= 9 || c == '%') { prevSpace = false; continue; }
                if (c == ' ' && !prevSpace) { prevSpace = true; continue; }
                normalized = false;
                break;
            }
        }
        if (!normalized) norm = NormalizeIntent(norm);
        if (norm.Length < 6) return null;
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
            return null;
        string app = LowerFast(appClass);
        // Lock-free exact match over the immutable snapshot; template/semantic work stays in the cold path.
        List<MacroEntry> list = Volatile.Read(ref cache);
        ExactIndex idx = Volatile.Read(ref exactIndex);
        if (list != null && idx != null && idx.Version == Volatile.Read(ref exactVersion) &&
            ReferenceEquals(idx.Source, list) && idx.Count == list.Count)
        {
            MacroEntry[] entries = idx.Entries;
            string[] intents = idx.Intents;
            string[] apps = idx.Apps;
            for (int i = 0; i < entries.Length; i++)
            {
                if (intents[i] == norm && (apps[i].Length == 0 || apps[i] == app))
                {
                    MacroEntry hit = entries[i];
                    if (hit.VerifiedCount < 1) continue;
                    // A negated utterance must never replay a saved workflow ("don't play jazz on spotify").
                    return HasNegationToken(norm) ? null : hit;
                }
            }
            return TryMatchSlow(norm, app, skipExact: true);
        }
        return TryMatchSlow(norm, app, skipExact: false);
    }

    static MacroEntry TryMatchSlow(string norm, string app, bool skipExact)
    {
        List<(MacroEntry Entry, float[] Emb)> candidates;
        lock (Gate)
        {
            var list = LoadLocked();
            EnsureExactIndexLocked(list);
            if (list.Count == 0) return null;
            if (!skipExact)
            {
                MacroEntry exact = null;
                for (int i = 0; i < list.Count; i++)
                {
                    var m = list[i];
                    if (m.VerifiedCount >= 1 && m.Intent == norm && (m.AppClass.Length == 0 || m.AppClass == app))
                    {
                        exact = m;
                        break;
                    }
                }
                // A negated utterance must never replay a saved workflow ("don't play jazz on spotify").
                if (exact != null) return HasNegationToken(norm) ? null : exact;
            }

            // Deterministic parameterized match first (zero model calls); prefer the template with the most literal anchors.
            MacroEntry bestTemplate = null;
            int bestAnchor = -1;
            foreach (var m in list)
            {
                if (m.AppClass.Length > 0 && m.AppClass != app) continue;
                if (m.Intent.IndexOf('{') < 0) continue;
                if (!TryMatchTemplateLocked(m.Intent, norm, out var bindings)) continue;
                if (!ValidateBindings(bindings)) continue;
                int anchor = NormalizeIntent(PlaceholderRx.Replace(m.Intent, " ")).Length;
                if (anchor > bestAnchor)
                {
                    bestAnchor = anchor;
                    bestTemplate = BindEntry(m, norm, bindings);
                }
            }
            if (bestTemplate != null) return HasNegationToken(norm) ? null : bestTemplate;

            // Semantic paraphrase matching is skipped when the model is unavailable or the utterance is a
            // destructive/unsafe goal, so a noisy far-field phrase cannot trigger a saved safe macro.
            if (!SemanticGate.IsAvailable || UnsafeGoalRx.IsMatch(norm))
            {
                candidates = null;
            }
            else
            {
                candidates = new List<(MacroEntry, float[])>(list.Count);
                foreach (var m in list)
                {
                    if (m.AppClass.Length > 0 && m.AppClass != app) continue;
                    if (m.Intent.IndexOf('{') >= 0) continue; // templates require deterministic slot binding
                    IntentEmbeddings.TryGetValue(m.Intent, out float[] emb);
                    candidates.Add((m, emb));
                }
            }
        }
        if (candidates == null || candidates.Count == 0) return null;
        float[] qe = SemanticGate.Embed(norm);
        if (qe == null) return null;
        MacroEntry best = null;
        float bestCos = 0.89F;
        List<(string Intent, float[] Emb)> newEmbs = null;
        foreach (var (m, cachedEmb) in candidates)
        {
            float[] me = cachedEmb;
            if (me == null)
            {
                me = SemanticGate.Embed(m.Intent);
                if (me == null) continue;
                newEmbs ??= new List<(string, float[])>();
                newEmbs.Add((m.Intent, me));
            }
            float cos = SemanticGate.Cosine(qe, me);
            if (cos >= bestCos) { bestCos = cos; best = m; }
        }
        if (newEmbs != null)
        {
            lock (Gate)
            {
                var list = LoadLocked();
                foreach (var (intent, emb) in newEmbs)
                    if (intent.IndexOf('{') < 0 && AnyEntryWithIntentLocked(list, intent))
                        IntentEmbeddings[intent] = emb;
            }
        }
        if (best != null)
        {
            if (HasNegationToken(norm)) return null;
            lock (Gate)
            {
                var list = LoadLocked();
                bool present = false;
                for (int i = 0; i < list.Count; i++)
                    if (list[i].Id == best.Id) { present = true; break; }
                if (!present) return null;
            }
        }
        return best;
    }

    internal static bool ClearAll()
    {
        lock (Gate)
        {
            cache = new List<MacroEntry>();
            exactVersion++;
            Volatile.Write(ref exactIndex, null);
            IntentEmbeddings.Clear();
            TemplateRegexCache.Clear();
            SaveLocked();
            return true;
        }
    }

    internal static int Count { get { lock (Gate) return LoadLocked().Count; } }

    // Built-in zero-LLM workflows ported from upgraded Echo's workflow_library.json (instant <5 ms, 0 cloud tokens).
    static readonly Regex BrowserCloseTabRx = new(@"^close\s+(?:(?:this|the|current|active|a)\s+)?tab$", RegexOptions.CultureInvariant);
    static readonly Regex BrowserIncognitoRx = new(@"^(?:open\s+)?(?:(?:a|an|the)\s+)?(?:new\s+)?(?:incognito|private)\s+(?:window|tab|browsing(?:\s+window)?)$", RegexOptions.CultureInvariant);
    static readonly Regex BrowserNewTabRx = new(@"^(?:(?:open|create)\s+)?(?:(?:a|the)\s+)?new\s+tab$", RegexOptions.CultureInvariant);
    static readonly Regex BrowserNewWindowRx = new(@"^(?:(?:open|create)\s+)?(?:(?:a|the)\s+)?new\s+(?:browser\s+)?window$", RegexOptions.CultureInvariant);
    static readonly Regex BrowserReopenTabRx = new(@"^(?:reopen|restore)\s+(?:(?:the|my)\s+)?(?:(?:last|closed)\s+)?tab$", RegexOptions.CultureInvariant);
    static readonly Regex BrowserRefreshRx = new(@"^(?:refresh|reload)(?:\s+(?:the\s+)?(?:page|tab))?$", RegexOptions.CultureInvariant);
    static readonly Regex BrowserBackRx = new(@"^(?:go\s+back(?:\s+(?:a\s+)?(?:page|tab))?|(?:previous|back)\s+page)$", RegexOptions.CultureInvariant);
    static readonly Regex BrowserForwardRx = new(@"^(?:go\s+forward(?:\s+(?:a\s+)?(?:page|tab))?|(?:next|forward)\s+page)$", RegexOptions.CultureInvariant);
    static readonly Regex BrowserDownloadsRx = new(@"^(?:open|show|view|go\s+to|take\s+me\s+to|bring\s+up|pull\s+up)\s+(?:(?:my|the|browser)\s+)*(?:downloads|download\s+page|downloads\s+page)$", RegexOptions.CultureInvariant);
    static readonly Regex BrowserHistoryRx = new(@"^(?:open|show|view|go\s+to|take\s+me\s+to|bring\s+up|pull\s+up)\s+(?:(?:my|the|browser)\s+)*(?:history|browsing\s+history|history\s+page)$", RegexOptions.CultureInvariant);
    static readonly Regex BrowserBookmarksRx = new(@"^(?:open|show|view|go\s+to|take\s+me\s+to|bring\s+up|pull\s+up)\s+(?:(?:my|the|browser)\s+)*(?:bookmarks?|bookmarks?\s+(?:bar|page))$", RegexOptions.CultureInvariant);
    static readonly Regex VscodePaletteRx = new(@"^(?:open\s+)?(?:the\s+)?command\s+palette$", RegexOptions.CultureInvariant);
    static readonly Regex VscodeQuickOpenRx = new(@"^(?:open\s+)?(?:the\s+)?quick\s+open$", RegexOptions.CultureInvariant);
    static readonly Regex VscodeTerminalRx = new(@"^(?:open|show|toggle)\s+(?:the\s+)?terminal$", RegexOptions.CultureInvariant);
    static readonly Regex VscodeSidebarRx = new(@"^(?:hide|show|toggle)\s+(?:the\s+)?sidebar$", RegexOptions.CultureInvariant);
    static readonly Regex DiscordSwitcherRx = new(@"^(?:open\s+)?(?:the\s+)?quick\s+switcher$", RegexOptions.CultureInvariant);
    static readonly Regex DiscordMuteRx = new(@"^(?:toggle\s+)?(?:mute|unmute)(?:\s+(?:myself|me|my\s+(?:mic|microphone)|the\s+(?:mic|microphone)|mic|microphone))?$", RegexOptions.CultureInvariant);
    static readonly Regex DiscordDeafenRx = new(@"^(?:toggle\s+)?(?:deafen|undeafen)(?:\s+(?:myself|me))?$", RegexOptions.CultureInvariant);
    static readonly Regex SpotifyLikeRx = new(@"^(?:like|heart|save|favorite)\s+(?:this\s+|the\s+)?(?:song|track)$", RegexOptions.CultureInvariant);
    static readonly Regex ExplorerNewFolderRx = new(@"^(?:create|make|new)\s+(?:a\s+)?(?:new\s+)?folder$", RegexOptions.CultureInvariant);
    static readonly Regex ExplorerUpRx = new(@"^go\s+(?:up\s+)?(?:to\s+)?(?:the\s+)?parent\s+folder$", RegexOptions.CultureInvariant);
    static readonly Regex SpotifyPlayRx = new(@"^(?:open\s+spotify\s+and\s+)?play\s+([^,.;!?]{2,70}?)\s+(?:on|in)\s+spotify$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex DiscordJumpRx = new(@"^(?:in\s+discord,?\s+)?(?:go|jump|switch)\s+to\s+(?:the\s+)?([A-Za-z0-9_ .-]{2,50}?)\s+(?:channel|dm)(?:\s+(?:in|on)\s+discord)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex VscodeRunCmdRx = new(@"^(?:in\s+(?:vs\s*code|visual\s+studio\s+code),?\s+)?run\s+(?:the\s+)?command\s+([^,.;!?]{2,70}?)(?:\s+in\s+(?:vs\s*code|visual\s+studio\s+code))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex TabSearchRx = new(@"^open\s+(?:a\s+)?new\s+tab\s+and\s+search\s+(?:for\s+)?([^,.;!?]{2,80})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex QuickNoteRx = new(@"^(?:open\s+notepad\s+and\s+)?(?:write|jot\s+down|take|make)\s+(?:a\s+)?(?:quick\s+)?note\s+(?:saying\s+)?([^\n]{2,120})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex CreateFolderRx = new(@"^(?:make|create)\s+(?:a\s+)?(?:new\s+)?folder\s+(?:called|named)\s+([\w .-]{1,50})\s+(?:in|on|inside)\s+(?:my\s+)?(Desktop|Documents|Downloads|Pictures|Music|Videos)(?:\s+folder)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex GithubReleasesRx = new(@"^open\s+(?:the\s+)?([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)\s+github\s+(?:page|repo|repository)\s+(?:and\s+)?(?:go\s+to|open|show)\s+(?:its\s+)?releases$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static bool StartsWithWord(ReadOnlySpan<char> s, string word) =>
        s.Length >= word.Length && s.StartsWith(word.AsSpan(), StringComparison.Ordinal) &&
        (s.Length == word.Length || s[word.Length] == ' ');

    static ReadOnlySpan<char> TrimSpan(ReadOnlySpan<char> s)
    {
        int start = 0, end = s.Length;
        while (start < end && s[start] == ' ') start++;
        while (end > start && s[end - 1] == ' ') end--;
        return s[start..end];
    }

    static ReadOnlySpan<char> StripSettingsFillers(ReadOnlySpan<char> s)
    {
        while (true)
        {
            if (StartsWithWord(s, "the") || StartsWithWord(s, "my") || StartsWithWord(s, "our") ||
                StartsWithWord(s, "a") || StartsWithWord(s, "an") || StartsWithWord(s, "windows") ||
                StartsWithWord(s, "win") || StartsWithWord(s, "pc") || StartsWithWord(s, "computer") ||
                StartsWithWord(s, "system"))
            {
                int sp = s.IndexOf(' ');
                if (sp < 0) return ReadOnlySpan<char>.Empty;
                s = TrimSpan(s[(sp + 1)..]);
                continue;
            }
            return s;
        }
    }

    static bool TryGetSettingsUri(ReadOnlySpan<char> key, out string uri)
    {
        uri = null;
        if (key.Equals("bluetooth", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:bluetooth"; return true; }
        if (key.Equals("settings", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:"; return true; }
        if (key.Equals("wifi", StringComparison.OrdinalIgnoreCase) || key.Equals("wi fi", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:network-wifi"; return true; }
        if (key.Equals("display", StringComparison.OrdinalIgnoreCase) || key.Equals("screen", StringComparison.OrdinalIgnoreCase) || key.Equals("brightness", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:display"; return true; }
        if (key.Equals("sound", StringComparison.OrdinalIgnoreCase) || key.Equals("audio", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:sound"; return true; }
        if (key.Equals("volume", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:apps-volume"; return true; }
        if (key.Equals("network", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:network"; return true; }
        if (key.Equals("vpn", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:network-vpn"; return true; }
        if (key.Equals("windows update", StringComparison.OrdinalIgnoreCase) || key.Equals("update", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:windowsupdate"; return true; }
        if (key.Equals("apps", StringComparison.OrdinalIgnoreCase) || key.Equals("installed apps", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:appsfeatures"; return true; }
        if (key.Equals("storage", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:storagesense"; return true; }
        if (key.Equals("power", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:powersleep"; return true; }
        if (key.Equals("battery", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:batterysaver"; return true; }
        if (key.Equals("colors", StringComparison.OrdinalIgnoreCase) || key.Equals("dark mode", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:colors"; return true; }
        if (key.Equals("theme", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:themes"; return true; }
        if (key.Equals("default apps", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:defaultapps"; return true; }
        if (key.Equals("privacy", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:privacy"; return true; }
        if (key.Equals("mouse", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:mousetouchpad"; return true; }
        if (key.Equals("keyboard", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:keyboard"; return true; }
        if (key.Equals("notifications", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:notifications"; return true; }
        if (key.Equals("taskbar", StringComparison.OrdinalIgnoreCase)) { uri = "ms-settings:taskbar"; return true; }
        return false;
    }

    static ReadOnlySpan<char> StripPoliteLead(ReadOnlySpan<char> s)
    {
        s = TrimSpan(s);
        while (s.Length > 0)
        {
            switch (s[0])
            {
                case 'h':
                    if (StartsWithWord(s, "hey feather")) s = TrimSpan(s[11..]);
                    else if (StartsWithWord(s, "hey")) s = TrimSpan(s[3..]);
                    else if (StartsWithWord(s, "hi")) s = TrimSpan(s[2..]);
                    else if (StartsWithWord(s, "hello")) s = TrimSpan(s[5..]);
                    else goto Done;
                    break;
                case 'f':
                    if (StartsWithWord(s, "feather")) s = TrimSpan(s[7..]);
                    else goto Done;
                    break;
                case 'o':
                    if (StartsWithWord(s, "okay")) s = TrimSpan(s[4..]);
                    else if (StartsWithWord(s, "ok")) s = TrimSpan(s[2..]);
                    else goto Done;
                    break;
                case 'p':
                    if (StartsWithWord(s, "please")) s = TrimSpan(s[6..]);
                    else goto Done;
                    break;
                case 'c':
                    if (StartsWithWord(s, "can you")) s = TrimSpan(s[7..]);
                    else if (StartsWithWord(s, "could you")) s = TrimSpan(s[9..]);
                    else goto Done;
                    break;
                case 'w':
                    if (StartsWithWord(s, "would you")) s = TrimSpan(s[9..]);
                    else if (StartsWithWord(s, "will you")) s = TrimSpan(s[8..]);
                    else goto Done;
                    break;
                default:
                    goto Done;
            }
        }
    Done:
        if (s.EndsWith(" please", StringComparison.Ordinal))
            s = TrimSpan(s[..^7]);
        return s;
    }

    static bool TryMatchSettings(string norm, out string id, out string uri)
    {
        id = null;
        uri = null;
        ReadOnlySpan<char> s = StripPoliteLead(norm.AsSpan());
        // Optional verb: take me to / show me / open / go to ...
        if (StartsWithWord(s, "take me to")) s = TrimSpan(s[10..]);
        else if (StartsWithWord(s, "bring me to")) s = TrimSpan(s[11..]);
        else if (StartsWithWord(s, "navigate to")) s = TrimSpan(s[11..]);
        else if (StartsWithWord(s, "go to")) s = TrimSpan(s[5..]);
        else if (StartsWithWord(s, "show me")) s = TrimSpan(s[7..]);
        else if (StartsWithWord(s, "open up")) s = TrimSpan(s[7..]);
        else if (StartsWithWord(s, "open")) s = TrimSpan(s[4..]);
        else if (StartsWithWord(s, "show")) s = TrimSpan(s[4..]);
        else if (StartsWithWord(s, "launch")) s = TrimSpan(s[6..]);
        else if (StartsWithWord(s, "display")) s = TrimSpan(s[7..]);
        else if (StartsWithWord(s, "goto")) s = TrimSpan(s[4..]);
        s = StripSettingsFillers(s);
        ReadOnlySpan<char> keySpan;
        if (s.EndsWith(" settings", StringComparison.Ordinal))
            keySpan = TrimSpan(s[..^9]);
        else if (s.EndsWith(" setting", StringComparison.Ordinal))
            keySpan = TrimSpan(s[..^8]);
        else if (s.Equals("settings", StringComparison.Ordinal))
            keySpan = s;
        else if (StartsWithWord(s, "settings"))
        {
            keySpan = TrimSpan(s[8..]);
            while (true)
            {
                if (StartsWithWord(keySpan, "for") || StartsWithWord(keySpan, "to") || StartsWithWord(keySpan, "on") ||
                    StartsWithWord(keySpan, "about") || StartsWithWord(keySpan, "of") || StartsWithWord(keySpan, "the") ||
                    StartsWithWord(keySpan, "my"))
                {
                    int sp = keySpan.IndexOf(' ');
                    if (sp < 0) { keySpan = ReadOnlySpan<char>.Empty; break; }
                    keySpan = TrimSpan(keySpan[(sp + 1)..]);
                    continue;
                }
                break;
            }
        }
        else return false;
        if (keySpan.Equals("app", StringComparison.OrdinalIgnoreCase) || keySpan.Equals("application", StringComparison.OrdinalIgnoreCase))
            keySpan = "settings".AsSpan();
        if (keySpan.Length == 0 || keySpan.Length > 60) return false;
        if (!TryGetSettingsUri(keySpan, out string found)) return false;
        uri = found;
        id = string.Concat("builtin:settings:".AsSpan(), keySpan);
        return true;
    }

    internal static MacroEntry TryMatchBuiltIn(string utterance, string procName, bool isBrowser)
    {
        string norm = NormalizeIntent(utterance);
        if (norm.Length < 4) return null;
        ReadOnlySpan<char> normSpan = norm.AsSpan();
        ReadOnlySpan<char> cmdSpan = StripPoliteLead(normSpan);
        string cmd = cmdSpan.Length == normSpan.Length ? norm : cmdSpan.ToString();
        if (cmd.Length < 4) return null;

        // 1) Windows Settings deep links ("open bluetooth settings", "take me to the sound settings", ...)
        if (cmd.IndexOf("settings", StringComparison.Ordinal) >= 0 || cmd.EndsWith(" setting", StringComparison.Ordinal))
        {
            if (TryMatchSettings(cmd, out string settingsId, out string uri))
                return BuiltInSingleRaw(settingsId, norm, "open", uri);
        }

        string p = LowerFast(procName);
        if (p.EndsWith(".exe")) p = p[..^4];

        // 2) Browser instant workflows (cheap first-char/prefix/keyword gates before any regex scan)
        if (isBrowser)
        {
            char c0 = cmd[0];
            if (c0 == 'c' && cmd.StartsWith("close ", StringComparison.Ordinal) && cmd.EndsWith(" tab", StringComparison.Ordinal) &&
                BrowserCloseTabRx.IsMatch(cmd))
                return BuiltInSingle("browser:close_tab", norm, "press", "", "ctrl+w");
            if ((c0 is 'o' or 'a' or 't' or 'n' or 'i' or 'p') &&
                (cmd.Contains("incognito", StringComparison.Ordinal) || cmd.Contains("private", StringComparison.Ordinal)) &&
                BrowserIncognitoRx.IsMatch(cmd))
                return BuiltInSingle("browser:incognito", norm, "press", "", "ctrl+shift+n");
            if ((c0 is 'o' or 'c' or 'a' or 't' or 'n') && cmd.Contains("new tab", StringComparison.Ordinal) &&
                BrowserNewTabRx.IsMatch(cmd))
                return BuiltInSingle("browser:new_tab", norm, "press", "", "ctrl+t");
            if ((c0 is 'o' or 'c' or 'a' or 't' or 'n') &&
                cmd.Contains("new ", StringComparison.Ordinal) && cmd.Contains("window", StringComparison.Ordinal) &&
                BrowserNewWindowRx.IsMatch(cmd))
                return BuiltInSingle("browser:new_window", norm, "press", "", "ctrl+n");
            if (c0 == 'r' &&
                (cmd.StartsWith("reopen ", StringComparison.Ordinal) || cmd.StartsWith("restore ", StringComparison.Ordinal)) &&
                cmd.EndsWith(" tab", StringComparison.Ordinal) && BrowserReopenTabRx.IsMatch(cmd))
                return BuiltInSingle("browser:reopen_tab", norm, "press", "", "ctrl+shift+t");
            if (c0 == 'r' &&
                (cmd.StartsWith("refresh", StringComparison.Ordinal) || cmd.StartsWith("reload", StringComparison.Ordinal)) &&
                BrowserRefreshRx.IsMatch(cmd))
                return BuiltInSingle("browser:refresh", norm, "press", "", "ctrl+r");
            if ((c0 is 'g' or 'p' or 'b') &&
                (cmd.StartsWith("go back", StringComparison.Ordinal) || cmd.StartsWith("previous ", StringComparison.Ordinal) ||
                 cmd.StartsWith("back ", StringComparison.Ordinal)) && BrowserBackRx.IsMatch(cmd))
                return BuiltInSingle("browser:back", norm, "press", "", "alt+left");
            if ((c0 is 'g' or 'n' or 'f') &&
                (cmd.StartsWith("go forward", StringComparison.Ordinal) || cmd.StartsWith("next ", StringComparison.Ordinal) ||
                 cmd.StartsWith("forward ", StringComparison.Ordinal)) && BrowserForwardRx.IsMatch(cmd))
                return BuiltInSingle("browser:forward", norm, "press", "", "alt+right");
            if ((c0 is 'o' or 's' or 'v' or 'g' or 't' or 'b' or 'p') &&
                cmd.Contains("download", StringComparison.Ordinal) && BrowserDownloadsRx.IsMatch(cmd))
                return BuiltInSingle("browser:downloads", norm, "press", "", "ctrl+j");
            if ((c0 is 'o' or 's' or 'v' or 'g' or 't' or 'b' or 'p') &&
                cmd.Contains("history", StringComparison.Ordinal) && BrowserHistoryRx.IsMatch(cmd))
                return BuiltInSingle("browser:history", norm, "press", "", "ctrl+h");
            if ((c0 is 'o' or 's' or 'v' or 'g' or 't' or 'b' or 'p') &&
                cmd.Contains("bookmark", StringComparison.Ordinal) && BrowserBookmarksRx.IsMatch(cmd))
                return BuiltInSingle("browser:bookmarks", norm, "press", "", "ctrl+shift+o");
        }

        // 3) VS Code instant workflows
        if (p == "code")
        {
            if (cmd.EndsWith("command palette", StringComparison.Ordinal) && VscodePaletteRx.IsMatch(cmd))
                return BuiltInSingle("vscode:palette", norm, "press", "", "ctrl+shift+p");
            if (cmd.EndsWith("quick open", StringComparison.Ordinal) && VscodeQuickOpenRx.IsMatch(cmd))
                return BuiltInSingle("vscode:quick_open", norm, "press", "", "ctrl+p");
            if (cmd.EndsWith("terminal", StringComparison.Ordinal) && VscodeTerminalRx.IsMatch(cmd))
                return BuiltInSingle("vscode:terminal", norm, "press", "", "ctrl+`");
            if (cmd.EndsWith("sidebar", StringComparison.Ordinal) && VscodeSidebarRx.IsMatch(cmd))
                return BuiltInSingle("vscode:sidebar", norm, "press", "", "ctrl+b");
        }

        // 4) Discord instant workflows
        if (p == "discord")
        {
            if (cmd.EndsWith("quick switcher", StringComparison.Ordinal) && DiscordSwitcherRx.IsMatch(cmd))
                return BuiltInSingle("discord:switcher", norm, "press", "", "ctrl+k");
            if (cmd.Contains("mute", StringComparison.Ordinal) && DiscordMuteRx.IsMatch(cmd))
                return BuiltInSingle("discord:mute", norm, "press", "", "ctrl+shift+m");
            if (cmd.Contains("deafen", StringComparison.Ordinal) && DiscordDeafenRx.IsMatch(cmd))
                return BuiltInSingle("discord:deafen", norm, "press", "", "ctrl+shift+d");
        }

        // 5) Spotify instant like/save current track
        if (p == "spotify" && (cmd.EndsWith(" song", StringComparison.Ordinal) || cmd.EndsWith(" track", StringComparison.Ordinal)) &&
            SpotifyLikeRx.IsMatch(cmd))
            return BuiltInSingle("spotify:like", norm, "press", "", "alt+shift+b");

        // 6) File Explorer instant workflows
        if (p == "explorer")
        {
            if (cmd.EndsWith("folder", StringComparison.Ordinal) &&
                (cmd.StartsWith("create ", StringComparison.Ordinal) || cmd.StartsWith("make ", StringComparison.Ordinal) ||
                 cmd.StartsWith("new ", StringComparison.Ordinal)) && ExplorerNewFolderRx.IsMatch(cmd))
                return BuiltInSingle("explorer:new_folder", norm, "press", "", "ctrl+shift+n");
            if (cmd.EndsWith("parent folder", StringComparison.Ordinal) && ExplorerUpRx.IsMatch(cmd))
                return BuiltInSingle("explorer:up", norm, "press", "", "alt+up");
        }

        // 7) Parameterized zero-LLM workflows ported from Echo's workflow_library.json (instant, fall back to AgentLoop on any miss).
        // Cheap keyword gates keep non-matching utterances off the regex engine entirely.
        bool maybeSpotify = norm.IndexOf("spotify", StringComparison.Ordinal) >= 0;
        bool maybeDiscord = norm.IndexOf("discord", StringComparison.Ordinal) >= 0 || norm.IndexOf("channel", StringComparison.Ordinal) >= 0 || norm.IndexOf(" dm", StringComparison.Ordinal) >= 0 || norm.StartsWith("dm ", StringComparison.Ordinal);
        bool maybeVscode = norm.IndexOf("command", StringComparison.Ordinal) >= 0;
        bool maybeTabSearch = isBrowser && norm.IndexOf("search", StringComparison.Ordinal) >= 0 && norm.IndexOf("tab", StringComparison.Ordinal) >= 0;
        bool maybeNote = norm.IndexOf("note", StringComparison.Ordinal) >= 0;
        bool maybeFolder = norm.IndexOf("folder", StringComparison.Ordinal) >= 0;
        bool maybeGithub = norm.IndexOf("github", StringComparison.Ordinal) >= 0;
        if (!(maybeSpotify || maybeDiscord || maybeVscode || maybeTabSearch || maybeNote || maybeFolder || maybeGithub))
            return null;
        string rawTrim = (utterance ?? "").Trim().TrimEnd('.', '!', '?').Trim();

        if (maybeSpotify)
        {
            var mSpotPlay = SpotifyPlayRx.Match(rawTrim);
            if (mSpotPlay.Success)
            {
                string q = mSpotPlay.Groups[1].Value.Trim();
                if (PrivacyRedactor.HasSecret(q)) return null;
                return BuiltIn("spotify:play_query", $"Played {q} in Spotify.",
                    new MacroStep { Action = "open", Target = "Spotify" },
                    new MacroStep { Action = "wait", Value = 420 },
                    new MacroStep { Action = "press", Key = "ctrl+k" },
                    new MacroStep { Action = "wait", Value = 180 },
                    new MacroStep { Action = "type", Text = q },
                    new MacroStep { Action = "wait", Value = 120 },
                    new MacroStep { Action = "press", Key = "enter" });
            }
        }

        if (maybeDiscord)
        {
            var mDiscordJump = DiscordJumpRx.Match(rawTrim);
            if (mDiscordJump.Success)
            {
                string ch = mDiscordJump.Groups[1].Value.Trim();
                if (PrivacyRedactor.HasSecret(ch)) return null;
                return BuiltIn("discord:jump_channel", $"Switched to {ch} in Discord.",
                    new MacroStep { Action = "open", Target = "Discord" },
                    new MacroStep { Action = "wait", Value = 350 },
                    new MacroStep { Action = "press", Key = "ctrl+k" },
                    new MacroStep { Action = "wait", Value = 160 },
                    new MacroStep { Action = "type", Text = ch },
                    new MacroStep { Action = "wait", Value = 120 },
                    new MacroStep { Action = "press", Key = "enter" });
            }
        }

        if (maybeVscode)
        {
            var mVscodeCmd = VscodeRunCmdRx.Match(rawTrim);
            if (mVscodeCmd.Success && (p == "code" || norm.IndexOf("code", StringComparison.Ordinal) >= 0))
            {
                string vsCmd = mVscodeCmd.Groups[1].Value.Trim();
                if (PrivacyRedactor.HasSecret(vsCmd)) return null;
                return BuiltIn("vscode:run_command", $"Ran VS Code command {vsCmd}.",
                    new MacroStep { Action = "open", Target = "Visual Studio Code" },
                    new MacroStep { Action = "wait", Value = 320 },
                    new MacroStep { Action = "press", Key = "ctrl+shift+p" },
                    new MacroStep { Action = "wait", Value = 160 },
                    new MacroStep { Action = "type", Text = vsCmd },
                    new MacroStep { Action = "wait", Value = 120 },
                    new MacroStep { Action = "press", Key = "enter" });
            }
        }

        if (maybeTabSearch)
        {
            var mTabSearch = TabSearchRx.Match(rawTrim);
            if (mTabSearch.Success)
            {
                string q = mTabSearch.Groups[1].Value.Trim();
                if (PrivacyRedactor.HasSecret(q)) return null;
                return BuiltIn("browser:open_tab_search", $"Searched for {q} in a new tab.",
                    new MacroStep { Action = "press", Key = "ctrl+t" },
                    new MacroStep { Action = "wait", Value = 180 },
                    new MacroStep { Action = "type", Text = q },
                    new MacroStep { Action = "wait", Value = 60 },
                    new MacroStep { Action = "press", Key = "enter" });
            }
        }

        if (maybeNote)
        {
            var mQuickNote = QuickNoteRx.Match(rawTrim);
            if (mQuickNote.Success)
            {
                string noteText = mQuickNote.Groups[1].Value.Trim();
                if (PrivacyRedactor.HasSecret(noteText)) return null;
                return BuiltIn("notepad:quick_note", "Wrote note in Notepad.",
                    new MacroStep { Action = "open", Target = "Notepad" },
                    new MacroStep { Action = "wait", Value = 350 },
                    new MacroStep { Action = "press", Key = "ctrl+n" },
                    new MacroStep { Action = "wait", Value = 160 },
                    new MacroStep { Action = "type", Text = noteText });
            }
        }

        if (maybeFolder)
        {
            var mCreateFolder = CreateFolderRx.Match(rawTrim);
            if (mCreateFolder.Success)
            {
                string folder = mCreateFolder.Groups[1].Value.Trim().TrimEnd('.', ' ');
                if (folder.Length == 0 || folder is "." or ".." || folder.Trim('.', ' ').Length == 0 ||
                    folder.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0) return null;
                if (PrivacyRedactor.HasSecret(folder)) return null;
                string parent = mCreateFolder.Groups[2].Value.Trim();
                string parentPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), parent);
                return BuiltIn("explorer:create_folder", $"Created folder {folder} in {parent}.",
                    new MacroStep { Action = "open", Target = parentPath },
                    new MacroStep { Action = "wait", Value = 420 },
                    new MacroStep { Action = "press", Key = "ctrl+shift+n" },
                    new MacroStep { Action = "wait", Value = 220 },
                    new MacroStep { Action = "type", Text = folder },
                    new MacroStep { Action = "wait", Value = 80 },
                    new MacroStep { Action = "press", Key = "enter" });
            }
        }

        if (maybeGithub)
        {
            var mGhRel = GithubReleasesRx.Match(rawTrim);
            if (mGhRel.Success)
            {
                string repo = mGhRel.Groups[1].Value.Trim();
                string[] parts = repo.Split('/');
                if (parts.Length != 2 || parts[0] is "." or ".." || parts[1] is "." or ".." || repo.Contains("..", StringComparison.Ordinal)) return null;
                return BuiltIn("browser:github_releases", $"Opened {repo} releases on GitHub.",
                    new MacroStep { Action = "open", Target = $"https://github.com/{repo}/releases" });
            }
        }

        return null;
    }

    static MacroEntry BuiltInSingle(string id, string intent, string action, string target, string key = null) =>
        BuiltInSingleRaw("builtin:" + id, intent, action, target, key);

    static MacroEntry BuiltInSingleRaw(string fullId, string intent, string action, string target, string key = null) => new()
    {
        Id = fullId,
        Intent = intent,
        Steps = new List<MacroStep>(1)
        {
            new MacroStep { Action = action, Target = target ?? "", Key = key ?? "" }
        },
        VerifiedCount = 1,
    };

    static MacroEntry BuiltIn(string id, string intent, params MacroStep[] steps) => new()
    {
        Id = "builtin:" + id,
        Intent = intent,
        Steps = steps.ToList(),
        VerifiedCount = 1,
    };

    static string InitialExpectedAppHint(MacroEntry macro)
    {
        string id = macro.Id ?? "";
        if (id.StartsWith("builtin:browser:", StringComparison.Ordinal)) return "browser";
        if (id.StartsWith("builtin:vscode:", StringComparison.Ordinal)) return "code";
        if (id.StartsWith("builtin:discord:", StringComparison.Ordinal)) return "discord";
        if (id.StartsWith("builtin:spotify:", StringComparison.Ordinal)) return "spotify";
        if (id.StartsWith("builtin:explorer:", StringComparison.Ordinal)) return "explorer";
        if (id.StartsWith("builtin:notepad:", StringComparison.Ordinal)) return "notepad";
        if (id.StartsWith("builtin:settings:", StringComparison.Ordinal)) return "settings";
        return (macro.AppClass ?? "").Trim().ToLowerInvariant();
    }

    static bool MatchesExpectedApp(IntPtr fg, string expectedAppHint)
    {
        if (fg == IntPtr.Zero || Actions.WindowMatches(fg, "feather", "feather")) return false;
        if (string.IsNullOrEmpty(expectedAppHint)) return true;
        return expectedAppHint == "browser"
            ? Actions.IsBrowserWindow(fg)
            : Actions.WindowMatches(fg, expectedAppHint, expectedAppHint);
    }

    static bool FocusOkay(string expectedAppHint, out string reason)
    {
        reason = "";
        IntPtr fg = Actions.ForegroundWindow();
        if (PrivacyAppPolicy.IsForegroundSensitive(fg)) { reason = "focus/privacy mismatch"; return false; }
        if (!MatchesExpectedApp(fg, expectedAppHint)) { reason = "focus lost"; return false; }
        return true;
    }

    internal static async Task<(bool ok, string summary)> ReplayAsync(MacroEntry macro, CancellationToken ct)
    {
        if (macro == null || macro.Steps == null || macro.Steps.Count == 0) return (false, "empty");
        string id = macro.Id ?? "";
        bool isBuiltIn = IsTrustedBuiltInId(id);
        int ran = 0;
        bool hasMoreSteps = macro.Steps.Count > 1;
        string expectedAppHint = InitialExpectedAppHint(macro);
        for (int i = 0; i < macro.Steps.Count; i++)
        {
            var st = macro.Steps[i];
            ct.ThrowIfCancellationRequested();
            if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
            {
                Program.Log($"MacroStore aborted '{macro.Intent}' at step {ran + 1}: privacy shield");
                return (false, "privacy shield");
            }
            string action = st.Action ?? "";
            string target = st.Target ?? "";
            string key = st.Key ?? "";
            string dir = st.Direction ?? "";
            if (HasUnsafeControlChars(action) || HasUnsafeControlChars(target) || HasUnsafeControlChars(key) ||
                HasUnsafeControlChars(dir) || HasUnsafeControlChars(st.Text))
            {
                Program.Log($"MacroStore blocked control-character step in '{macro.Intent}'");
                return (false, "blocked step");
            }
            // Enforce save-policy whitelist on persisted macros in case macros.json was edited.
            if (isBuiltIn)
            {
                if (!IsBuiltInStepAllowed(id, st))
                {
                    Program.Log($"MacroStore blocked unsafe built-in step '{action}'/'{key}' in '{macro.Intent}'");
                    return (false, "blocked step");
                }
            }
            else if (!SafeActions.Contains(action) || (action == "press" && IsDestructiveKey(key)))
            {
                Program.Log($"MacroStore blocked unsafe step '{action}'/'{key}' in '{macro.Intent}'");
                return (false, "blocked step");
            }
            if (!isBuiltIn && (action is "open" or "focus_app" or "mute_app" or "set_volume" or "seek_media" or "media_cmd") && target.IndexOf('{') >= 0)
            {
                Program.Log($"MacroStore blocked unbound slot step '{action}' in '{macro.Intent}'");
                return (false, "unbound slot");
            }
            if (action is "open" or "focus_app" && IsUnsafeStoredTarget(target))
            {
                Program.Log($"MacroStore blocked unsafe target in '{macro.Intent}'");
                return (false, "blocked target");
            }
            if (action == "scroll" && dir.Length > 0 &&
                !dir.Equals("up", StringComparison.OrdinalIgnoreCase) &&
                !dir.Equals("down", StringComparison.OrdinalIgnoreCase))
                return (false, "blocked step");
            bool motor = action is "type" or "press" or "scroll";
            if (motor && Actions.ForegroundWindowOverride == null && !FocusOkay(expectedAppHint, out string focusReason))
            {
                Program.Log($"MacroStore aborted '{macro.Intent}' at step {ran + 1}: {focusReason}");
                return (false, focusReason);
            }
            bool isUrl = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                         target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase);
            bool isDir = !isUrl && target.Length > 0 && !target.StartsWith(@"\\", StringComparison.Ordinal) && Directory.Exists(target);
            bool ok = action switch
            {
                "press" => Actions.PressKey(key, ct),
                "type" => RunType(st.Text, ct),
                "wait" => await RunWaitAsync(st.Value, ct).ConfigureAwait(false),
                "open" => isUrl || isDir
                    ? Actions.OpenTarget(target)
                    : Actions.OpenAppDynamic(target, out _),
                "focus_app" => Actions.FocusWindowByName(target),
                "scroll" => RunScroll(dir, ct),
                "set_volume" => string.IsNullOrWhiteSpace(target)
                    ? Actions.SetMasterVolume(Math.Clamp(st.Value, 0, 100))
                    : Actions.SetAppAudio(target, Math.Clamp(st.Value, 0, 100), st.Value > 0 ? false : null),
                "mute_app" => Actions.SetAppAudio(target, null, !string.Equals(dir, "unmute", StringComparison.OrdinalIgnoreCase)),
                "seek_media" => (await MediaBridge.TrySeekRatioAsync(Math.Clamp(st.Value / 100.0, 0.0, 0.99), null, ct).ConfigureAwait(false)).ok,
                "media_cmd" => (await MediaBridge.TryCommandAsync(target, null, ct).ConfigureAwait(false)).ok,
                _ => false
            };
            if (!ok)
            {
                Program.Log($"MacroStore aborted '{macro.Intent}' at step {ran + 1} ({action})");
                return (false, "step failed");
            }
            // Fast live verification: input steps must not have stolen/lost foreground focus.
            if (motor && Actions.ForegroundWindowOverride == null && !FocusOkay(expectedAppHint, out _))
            {
                Program.Log($"MacroStore aborted '{macro.Intent}' at step {ran + 1}: focus lost after {action}");
                return (false, "focus lost");
            }
            if (hasMoreSteps && action == "open" && i + 1 < macro.Steps.Count)
            {
                if (isUrl)
                {
                    if (target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
                    {
                        expectedAppHint = "settings";
                        if (Actions.ForegroundWindowOverride == null)
                        {
                            ok = await WaitForWindowFocusAsync("settings", "settings", 2500, ct).ConfigureAwait(false);
                            if (!ok)
                            {
                                Program.Log($"MacroStore aborted '{macro.Intent}' at step {ran + 1}: settings focus timeout");
                                return (false, "focus lost");
                            }
                        }
                    }
                    else
                    {
                        expectedAppHint = "browser";
                        if (Actions.ForegroundWindowOverride == null)
                        {
                            ok = await WaitForFocusPredicateAsync(Actions.IsBrowserWindow, 2500, ct).ConfigureAwait(false);
                            if (!ok)
                            {
                                Program.Log($"MacroStore aborted '{macro.Intent}' at step {ran + 1}: browser focus timeout");
                                return (false, "focus lost");
                            }
                        }
                    }
                }
                else
                {
                    string waitTarget = isDir ? "explorer" : target;
                    string labelHint = waitTarget.Contains("Visual Studio Code", StringComparison.OrdinalIgnoreCase) ? "code" : waitTarget;
                    expectedAppHint = labelHint.Trim().ToLowerInvariant();
                    if (Actions.ForegroundWindowOverride == null)
                    {
                        ok = await WaitForWindowFocusAsync(waitTarget, labelHint, isDir ? 1200 : 2500, ct).ConfigureAwait(false);
                        if (!ok)
                        {
                            Program.Log($"MacroStore aborted '{macro.Intent}' at step {ran + 1}: window focus timeout");
                            return (false, "focus lost");
                        }
                    }
                }
            }
            else if (action == "focus_app" && target.Length > 0)
            {
                expectedAppHint = target.Trim().ToLowerInvariant();
                if (hasMoreSteps && Actions.ForegroundWindowOverride == null)
                {
                    ok = await WaitForWindowFocusAsync(target, target, 600, ct).ConfigureAwait(false);
                    if (!ok)
                    {
                        Program.Log($"MacroStore aborted '{macro.Intent}' at step {ran + 1}: focus_app timeout");
                        return (false, "focus lost");
                    }
                }
            }
            ran++;
            if (i + 1 < macro.Steps.Count &&
                !string.Equals(macro.Steps[i + 1].Action, "wait", StringComparison.OrdinalIgnoreCase))
                await Task.Delay(StepGapMs, ct).ConfigureAwait(false);
        }
        if (!isBuiltIn)
        {
            lock (Gate)
            {
                var hit = LoadLocked().FirstOrDefault(m => m.Id == id);
                if (hit != null) { hit.VerifiedCount++; hit.LastUsedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); SaveLocked(); }
            }
        }
        Program.Log($"MacroStore replayed '{macro.Intent}' ({ran} steps)");
        string doneMsg = isBuiltIn && macro.Intent.Length > 0 && char.IsUpper(macro.Intent[0])
            ? PrivacyRedactor.RedactText(macro.Intent)
            : $"Ran saved workflow ({ran} steps).";
        return (true, doneMsg);
    }

    static bool RunType(string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return false;
        Actions.TypeText(text, 0, ct);
        return true;
    }

    static async Task<bool> RunWaitAsync(int ms, CancellationToken ct)
    {
        await Task.Delay(Math.Clamp(ms, 20, 2000), ct).ConfigureAwait(false);
        return true;
    }

    static async Task<bool> WaitForWindowFocusAsync(string target, string label, int maxMs, CancellationToken ct)
    {
        for (int waited = 0; waited < maxMs; waited += 30)
        {
            ct.ThrowIfCancellationRequested();
            IntPtr fg = Actions.ForegroundWindow();
            if (PrivacyAppPolicy.IsForegroundSensitive(fg)) return false;
            if (Actions.WindowMatches(fg, target, label)) return true;
            await Task.Delay(30, ct).ConfigureAwait(false);
        }
        IntPtr last = Actions.ForegroundWindow();
        return !PrivacyAppPolicy.IsForegroundSensitive(last) && Actions.WindowMatches(last, target, label);
    }

    static async Task<bool> WaitForFocusPredicateAsync(Func<IntPtr, bool> matches, int maxMs, CancellationToken ct)
    {
        for (int waited = 0; waited < maxMs; waited += 30)
        {
            ct.ThrowIfCancellationRequested();
            IntPtr fg = Actions.ForegroundWindow();
            if (PrivacyAppPolicy.IsForegroundSensitive(fg)) return false;
            if (matches(fg)) return true;
            await Task.Delay(30, ct).ConfigureAwait(false);
        }
        IntPtr last = Actions.ForegroundWindow();
        return !PrivacyAppPolicy.IsForegroundSensitive(last) && matches(last);
    }

    static bool RunScroll(string dir, CancellationToken ct)
    {
        // Smooth replay: three smaller notches with short gaps instead of one large jump.
        if (Actions.ForegroundWindowOverride != null || AgentLoop.IsSelfTestProcess)
        {
            ct.ThrowIfCancellationRequested();
            return true;
        }
        bool up = dir.StartsWith("up", StringComparison.OrdinalIgnoreCase);
        int delta = up ? 120 : -120;
        for (int i = 0; i < 3; i++)
        {
            ct.ThrowIfCancellationRequested();
            Actions.Scroll(delta, ct);
            if (i < 2)
            {
                if (ct.CanBeCanceled)
                {
                    if (ct.WaitHandle.WaitOne(28)) throw new OperationCanceledException(ct);
                }
                else Thread.Sleep(28);
            }
        }
        return true;
    }
}
