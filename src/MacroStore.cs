using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// User-verified, zero-hardcoding local workflow macro store (%LOCALAPPDATA%\Lightning\macros.json).
/// Only records safe non-destructive, non-typing, non-kill steps (press/open/seek_media/media_cmd/set_volume/mute_app/scroll).
/// Replays via exact normalized match or SemanticGate cosine >= 0.89 scoped to foreground app class.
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

    static readonly object Gate = new();
    static List<MacroEntry> cache;
    static readonly HashSet<string> SafeActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "press", "open", "focus_app", "scroll", "seek_media", "media_cmd", "set_volume", "mute_app"
    };

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lightning", "macros.json");

    static string NormalizeIntent(string raw) =>
        Regex.Replace((raw ?? "").Trim().ToLowerInvariant(), @"[^a-z0-9\s%]+", " ").Trim() is var s
            ? Regex.Replace(s, @"\s+", " ")
            : "";

    static List<MacroEntry> LoadLocked()
    {
        if (cache != null) return cache;
        try
        {
            if (File.Exists(FilePath))
            {
                string json = File.ReadAllText(FilePath);
                cache = JsonSerializer.Deserialize<List<MacroEntry>>(json) ?? new List<MacroEntry>();
            }
            else cache = new List<MacroEntry>();
        }
        catch { cache = new List<MacroEntry>(); }
        return cache;
    }

    static void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(cache ?? new List<MacroEntry>(), new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    internal static bool IsEligibleForSave(string goal, IReadOnlyList<AgentLoop.StepAction> steps)
    {
        if (string.IsNullOrWhiteSpace(goal) || steps == null || steps.Count < 2 || steps.Count > 5) return false;
        string g = goal.ToLowerInvariant();
        if (Regex.IsMatch(g, @"\b(?:delete|remove|trash|kill|close|pay|buy|order|password|login|sign\s+in|send|email|message|type|write)\b"))
            return false;
        foreach (var s in steps)
        {
            if (!SafeActions.Contains(s.Action)) return false;
            if (s.Action == "press" && s.Key is "enter" or "return" or "delete" or "backspace") return false;
        }
        return true;
    }

    internal static void RecordVerified(string goal, string appClass, IReadOnlyList<AgentLoop.StepAction> steps)
    {
        if (!IsEligibleForSave(goal, steps)) return;
        string norm = NormalizeIntent(goal);
        if (norm.Length < 6 || norm.Length > 100) return;
        lock (Gate)
        {
            var list = LoadLocked();
            var existing = list.FirstOrDefault(m =>
                string.Equals(m.Intent, norm, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(m.AppClass, appClass ?? "", StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.VerifiedCount++;
                existing.LastUsedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                SaveLocked();
                return;
            }
            var entry = new MacroEntry
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Intent = norm,
                AppClass = (appClass ?? "").ToLowerInvariant(),
                Steps = steps.Select(s => new MacroStep
                {
                    Action = s.Action,
                    Target = s.Target ?? "",
                    Key = s.Key ?? "",
                    Direction = s.Direction ?? "",
                    Value = s.Ms
                }).ToList(),
                VerifiedCount = 1,
                LastUsedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };
            list.Add(entry);
            if (list.Count > 64) list.RemoveAt(0);
            SaveLocked();
            Program.Log($"MacroStore saved '{norm}' ({entry.Steps.Count} steps, app={entry.AppClass})");
        }
    }

    internal static MacroEntry TryMatch(string utterance, string appClass)
    {
        string norm = NormalizeIntent(utterance);
        if (norm.Length < 6) return null;
        List<MacroEntry> snapshot;
        lock (Gate) snapshot = LoadLocked().ToList();
        if (snapshot.Count == 0) return null;
        string app = (appClass ?? "").ToLowerInvariant();
        var exact = snapshot.FirstOrDefault(m =>
            m.VerifiedCount >= 1 &&
            m.Intent == norm &&
            (m.AppClass.Length == 0 || m.AppClass == app));
        if (exact != null) return exact;
        if (!SemanticGate.IsAvailable) return null;
        float[] qe = SemanticGate.Embed(norm);
        if (qe == null) return null;
        MacroEntry best = null;
        float bestCos = 0.89F;
        foreach (var m in snapshot)
        {
            if (m.AppClass.Length > 0 && m.AppClass != app) continue;
            float[] me = SemanticGate.Embed(m.Intent);
            if (me == null) continue;
            float cos = SemanticGate.Cosine(qe, me);
            if (cos >= bestCos) { bestCos = cos; best = m; }
        }
        return best;
    }

    internal static bool ClearAll()
    {
        lock (Gate)
        {
            cache = new List<MacroEntry>();
            SaveLocked();
            return true;
        }
    }

    internal static int Count { get { lock (Gate) return LoadLocked().Count; } }

    // Built-in zero-LLM workflows ported from upgraded Echo's workflow_library.json (instant <5 ms, 0 cloud tokens).
    static readonly Dictionary<string, string> SettingsDeepLinks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["display"] = "ms-settings:display", ["screen"] = "ms-settings:display", ["brightness"] = "ms-settings:display",
        ["sound"] = "ms-settings:sound", ["audio"] = "ms-settings:sound", ["volume"] = "ms-settings:apps-volume",
        ["bluetooth"] = "ms-settings:bluetooth", ["wifi"] = "ms-settings:network-wifi", ["wi fi"] = "ms-settings:network-wifi",
        ["network"] = "ms-settings:network", ["vpn"] = "ms-settings:network-vpn",
        ["windows update"] = "ms-settings:windowsupdate", ["update"] = "ms-settings:windowsupdate",
        ["apps"] = "ms-settings:appsfeatures", ["installed apps"] = "ms-settings:appsfeatures",
        ["storage"] = "ms-settings:storagesense", ["power"] = "ms-settings:powersleep", ["battery"] = "ms-settings:batterysaver",
        ["colors"] = "ms-settings:colors", ["dark mode"] = "ms-settings:colors", ["theme"] = "ms-settings:themes",
        ["default apps"] = "ms-settings:defaultapps", ["privacy"] = "ms-settings:privacy",
        ["mouse"] = "ms-settings:mousetouchpad", ["keyboard"] = "ms-settings:keyboard",
        ["notifications"] = "ms-settings:notifications", ["taskbar"] = "ms-settings:taskbar",
    };

    internal static MacroEntry TryMatchBuiltIn(string utterance, string procName, bool isBrowser)
    {
        string norm = NormalizeIntent(utterance);
        if (norm.Length < 4) return null;
        string p = (procName ?? "").ToLowerInvariant();
        if (p.EndsWith(".exe")) p = p[..^4];

        // 1) Windows Settings deep links ("open bluetooth settings", "sound settings", "open wifi settings")
        var sm = Regex.Match(norm, @"^(?:open\s+|go\s+to\s+|show\s+)?(?:windows\s+)?([a-z\s]+?)\s+settings$|^open\s+settings\s+(?:for\s+)?([a-z\s]+)$");
        if (sm.Success)
        {
            string key = (sm.Groups[1].Success ? sm.Groups[1].Value : sm.Groups[2].Value).Trim();
            if (SettingsDeepLinks.TryGetValue(key, out string uri))
                return BuiltIn("settings:" + key, norm, new MacroStep { Action = "open", Target = uri });
        }

        // 2) Browser instant workflows
        if (isBrowser)
        {
            if (Regex.IsMatch(norm, @"^close\s+(?:this\s+|the\s+|current\s+)?tab$"))
                return BuiltIn("browser:close_tab", norm, new MacroStep { Action = "press", Key = "ctrl+w" });
            if (Regex.IsMatch(norm, @"^(?:open\s+)?(?:new\s+)?(?:incognito|private)\s+(?:window|tab)$"))
                return BuiltIn("browser:incognito", norm, new MacroStep { Action = "press", Key = "ctrl+shift+n" });
            if (Regex.IsMatch(norm, @"^(?:open|show)\s+(?:browser\s+)?downloads$"))
                return BuiltIn("browser:downloads", norm, new MacroStep { Action = "press", Key = "ctrl+j" });
            if (Regex.IsMatch(norm, @"^(?:open|show)\s+(?:browser\s+)?history$"))
                return BuiltIn("browser:history", norm, new MacroStep { Action = "press", Key = "ctrl+h" });
            if (Regex.IsMatch(norm, @"^(?:open|show)\s+(?:browser\s+)?bookmarks$"))
                return BuiltIn("browser:bookmarks", norm, new MacroStep { Action = "press", Key = "ctrl+shift+o" });
        }

        // 3) VS Code instant workflows
        if (p == "code")
        {
            if (Regex.IsMatch(norm, @"^(?:open\s+)?command\s+palette$"))
                return BuiltIn("vscode:palette", norm, new MacroStep { Action = "press", Key = "ctrl+shift+p" });
            if (Regex.IsMatch(norm, @"^(?:open\s+)?quick\s+open$"))
                return BuiltIn("vscode:quick_open", norm, new MacroStep { Action = "press", Key = "ctrl+p" });
            if (Regex.IsMatch(norm, @"^(?:open|show|toggle)\s+(?:the\s+)?terminal$"))
                return BuiltIn("vscode:terminal", norm, new MacroStep { Action = "press", Key = "ctrl+`" });
            if (Regex.IsMatch(norm, @"^(?:hide|show|toggle)\s+(?:the\s+)?sidebar$"))
                return BuiltIn("vscode:sidebar", norm, new MacroStep { Action = "press", Key = "ctrl+b" });
        }

        // 4) Discord instant workflows
        if (p == "discord")
        {
            if (Regex.IsMatch(norm, @"^(?:open\s+)?quick\s+switcher$"))
                return BuiltIn("discord:switcher", norm, new MacroStep { Action = "press", Key = "ctrl+k" });
            if (Regex.IsMatch(norm, @"^(?:toggle\s+)?(?:mute|unmute)(?:\s+(?:myself|my\s+mic|mic))?$"))
                return BuiltIn("discord:mute", norm, new MacroStep { Action = "press", Key = "ctrl+shift+m" });
            if (Regex.IsMatch(norm, @"^(?:toggle\s+)?(?:deafen|undeafen)(?:\s+myself)?$"))
                return BuiltIn("discord:deafen", norm, new MacroStep { Action = "press", Key = "ctrl+shift+d" });
        }

        // 5) Spotify instant like/save current track
        if (p == "spotify" && Regex.IsMatch(norm, @"^(?:like|heart|save|favorite)\s+(?:this\s+|the\s+)?(?:song|track)$"))
            return BuiltIn("spotify:like", norm, new MacroStep { Action = "press", Key = "alt+shift+b" });

        // 6) File Explorer instant workflows
        if (p == "explorer")
        {
            if (Regex.IsMatch(norm, @"^(?:create|make|new)\s+(?:a\s+)?(?:new\s+)?folder$"))
                return BuiltIn("explorer:new_folder", norm, new MacroStep { Action = "press", Key = "ctrl+shift+n" });
            if (Regex.IsMatch(norm, @"^go\s+(?:up\s+)?(?:to\s+)?(?:the\s+)?parent\s+folder$"))
                return BuiltIn("explorer:up", norm, new MacroStep { Action = "press", Key = "alt+up" });
        }

        // 7) Parameterized zero-LLM workflows ported from Echo's workflow_library.json (instant, fall back to AgentLoop on any miss).
        string rawTrim = (utterance ?? "").Trim().TrimEnd('.', '!', '?').Trim();

        var mSpotPlay = Regex.Match(rawTrim, @"^(?:open\s+spotify\s+and\s+)?play\s+([^,.;!?]{2,70}?)\s+(?:on|in)\s+spotify$", RegexOptions.IgnoreCase);
        if (mSpotPlay.Success)
        {
            string q = mSpotPlay.Groups[1].Value.Trim();
            return BuiltIn("spotify:play_query", $"Played {q} in Spotify.",
                new MacroStep { Action = "open", Target = "Spotify" },
                new MacroStep { Action = "wait", Value = 420 },
                new MacroStep { Action = "press", Key = "ctrl+k" },
                new MacroStep { Action = "wait", Value = 180 },
                new MacroStep { Action = "type", Text = q },
                new MacroStep { Action = "wait", Value = 120 },
                new MacroStep { Action = "press", Key = "enter" });
        }

        var mDiscordJump = Regex.Match(rawTrim, @"^(?:in\s+discord,?\s+)?(?:go|jump|switch)\s+to\s+(?:the\s+)?([A-Za-z0-9_ .-]{2,50}?)\s+(?:channel|dm)(?:\s+(?:in|on)\s+discord)?$", RegexOptions.IgnoreCase);
        if (mDiscordJump.Success)
        {
            string ch = mDiscordJump.Groups[1].Value.Trim();
            return BuiltIn("discord:jump_channel", $"Switched to {ch} in Discord.",
                new MacroStep { Action = "open", Target = "Discord" },
                new MacroStep { Action = "wait", Value = 350 },
                new MacroStep { Action = "press", Key = "ctrl+k" },
                new MacroStep { Action = "wait", Value = 160 },
                new MacroStep { Action = "type", Text = ch },
                new MacroStep { Action = "wait", Value = 120 },
                new MacroStep { Action = "press", Key = "enter" });
        }

        var mVscodeCmd = Regex.Match(rawTrim, @"^(?:in\s+(?:vs\s*code|visual\s+studio\s+code),?\s+)?run\s+(?:the\s+)?command\s+([^,.;!?]{2,70}?)(?:\s+in\s+(?:vs\s*code|visual\s+studio\s+code))?$", RegexOptions.IgnoreCase);
        if (mVscodeCmd.Success && (p == "code" || rawTrim.Contains("code", StringComparison.OrdinalIgnoreCase)))
        {
            string cmd = mVscodeCmd.Groups[1].Value.Trim();
            return BuiltIn("vscode:run_command", $"Ran VS Code command {cmd}.",
                new MacroStep { Action = "open", Target = "Visual Studio Code" },
                new MacroStep { Action = "wait", Value = 320 },
                new MacroStep { Action = "press", Key = "ctrl+shift+p" },
                new MacroStep { Action = "wait", Value = 160 },
                new MacroStep { Action = "type", Text = cmd },
                new MacroStep { Action = "wait", Value = 120 },
                new MacroStep { Action = "press", Key = "enter" });
        }

        var mTabSearch = Regex.Match(rawTrim, @"^open\s+(?:a\s+)?new\s+tab\s+and\s+search\s+(?:for\s+)?([^,.;!?]{2,80})$", RegexOptions.IgnoreCase);
        if (mTabSearch.Success && isBrowser)
        {
            string q = mTabSearch.Groups[1].Value.Trim();
            return BuiltIn("browser:open_tab_search", $"Searched for {q} in a new tab.",
                new MacroStep { Action = "press", Key = "ctrl+t" },
                new MacroStep { Action = "wait", Value = 180 },
                new MacroStep { Action = "type", Text = q },
                new MacroStep { Action = "wait", Value = 60 },
                new MacroStep { Action = "press", Key = "enter" });
        }

        var mQuickNote = Regex.Match(rawTrim, @"^(?:open\s+notepad\s+and\s+)?(?:write|jot\s+down|take)\s+(?:a\s+)?(?:quick\s+)?note\s+(?:saying\s+)?([^\n]{2,120})$", RegexOptions.IgnoreCase);
        if (mQuickNote.Success)
        {
            string noteText = mQuickNote.Groups[1].Value.Trim();
            return BuiltIn("notepad:quick_note", "Wrote note in Notepad.",
                new MacroStep { Action = "open", Target = "Notepad" },
                new MacroStep { Action = "wait", Value = 350 },
                new MacroStep { Action = "press", Key = "ctrl+n" },
                new MacroStep { Action = "wait", Value = 160 },
                new MacroStep { Action = "type", Text = noteText });
        }

        var mCreateFolder = Regex.Match(rawTrim, @"^(?:make|create)\s+(?:a\s+)?(?:new\s+)?folder\s+(?:called|named)\s+([\w .-]{1,50})\s+in\s+(?:my\s+)?(Desktop|Documents|Downloads|Pictures|Music|Videos)(?:\s+folder)?$", RegexOptions.IgnoreCase);
        if (mCreateFolder.Success)
        {
            string folder = mCreateFolder.Groups[1].Value.Trim();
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

        var mGhRel = Regex.Match(rawTrim, @"^open\s+(?:the\s+)?([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)\s+github\s+(?:page|repo|repository)\s+(?:and\s+)?(?:go\s+to|open|show)\s+(?:its\s+)?releases$", RegexOptions.IgnoreCase);
        if (mGhRel.Success)
        {
            string repo = mGhRel.Groups[1].Value.Trim();
            return BuiltIn("browser:github_releases", $"Opened {repo} releases on GitHub.",
                new MacroStep { Action = "open", Target = $"https://github.com/{repo}/releases" });
        }

        return null;
    }

    static MacroEntry BuiltIn(string id, string intent, params MacroStep[] steps) => new()
    {
        Id = "builtin:" + id,
        Intent = intent,
        Steps = steps.ToList(),
        VerifiedCount = 1,
    };

    internal static async Task<(bool ok, string summary)> ReplayAsync(MacroEntry macro, CancellationToken ct)
    {
        if (macro == null || macro.Steps == null || macro.Steps.Count == 0) return (false, "empty");
        int ran = 0;
        foreach (var st in macro.Steps)
        {
            ct.ThrowIfCancellationRequested();
            bool ok = st.Action switch
            {
                "press" => Actions.PressKey(st.Key, ct),
                "type" => RunType(st.Text, ct),
                "wait" => await RunWaitAsync(st.Value, ct).ConfigureAwait(false),
                "open" => st.Target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                          st.Target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                          st.Target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase) ||
                          Directory.Exists(st.Target)
                    ? Actions.OpenTarget(st.Target)
                    : Actions.OpenAppDynamic(st.Target, out _),
                "focus_app" => Actions.FocusWindowByName(st.Target),
                "scroll" => RunScroll(st.Direction, ct),
                "set_volume" => string.IsNullOrWhiteSpace(st.Target)
                    ? Actions.SetMasterVolume(Math.Clamp(st.Value, 0, 100))
                    : Actions.SetAppAudio(st.Target, Math.Clamp(st.Value, 0, 100), st.Value > 0 ? false : null),
                "mute_app" => Actions.SetAppAudio(st.Target, null, !string.Equals(st.Direction, "unmute", StringComparison.OrdinalIgnoreCase)),
                "seek_media" => (await MediaBridge.TrySeekRatioAsync(Math.Clamp(st.Value / 100.0, 0.0, 0.99), null, ct).ConfigureAwait(false)).ok,
                "media_cmd" => (await MediaBridge.TryCommandAsync(st.Target, null, ct).ConfigureAwait(false)).ok,
                _ => false
            };
            if (!ok)
            {
                Program.Log($"MacroStore aborted '{macro.Intent}' at step {ran + 1} ({st.Action})");
                return (false, "step failed");
            }
            ran++;
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
        lock (Gate)
        {
            var hit = LoadLocked().FirstOrDefault(m => m.Id == macro.Id);
            if (hit != null) { hit.VerifiedCount++; hit.LastUsedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); SaveLocked(); }
        }
        Program.Log($"MacroStore replayed '{macro.Intent}' ({ran} steps)");
        string doneMsg = macro.Id.StartsWith("builtin:", StringComparison.Ordinal) && macro.Intent.Length > 0 && char.IsUpper(macro.Intent[0])
            ? macro.Intent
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

    static bool RunScroll(string dir, CancellationToken ct)
    {
        Actions.Scroll(dir.StartsWith("up", StringComparison.OrdinalIgnoreCase) ? 360 : -360, ct);
        return true;
    }
}
