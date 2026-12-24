using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;

namespace Lightning;

/// <summary>
/// Lightweight desktop social/media context classifier (&lt;1 ms, cached 1 s, zero extra packages/VRAM).
/// Distinguishes speech directed at Feather from passive video watching, music playback, and human voice calls.
/// </summary>
internal static class ConversationContext
{
    internal enum Directedness { Accept, IgnoreCall, IgnoreMedia, IgnoreAmbient }

    internal sealed record Snapshot(
        bool InCall,
        bool VideoPlaying,
        bool MusicPlaying,
        bool RecentFeatherTurn,
        string Summary);

    static readonly object Gate = new();
    static Snapshot cached;
    static long cachedTick;

    static readonly string[] MusicProcs = ["spotify", "applemusic", "itunes", "tidal", "deezer", "soundcloud", "foobar2000", "aimp", "musicbee"];
    static readonly string[] VideoProcs = ["mpv", "vlc", "potplayer", "wmplayer", "netflix", "disneyplus"];
    static readonly string[] CallProcs = ["discord", "discordptb", "discordcanary", "teams", "ms-teams", "msteams", "zoom", "slack", "skype", "whatsapp", "whatsappbusiness", "telegram", "telegramdesktop", "webex", "signal"];

    static readonly Regex VideoTitleRx = new(
        @"\b(?:youtube|twitch|netflix|vimeo|plex|tiktok|kick|bilibili|dailymotion|disney\+|prime video|hulu|max\.com|crunchyroll|mpv|vlc)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex MusicTitleRx = new(
        @"\b(?:spotify|apple music|soundcloud|tidal|deezer|youtube music|pandora)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex CallTitleRx = new(
        @"\b(?:discord|google meet|meet\.google|zoom meeting|microsoft teams|huddle|voice channel|in a call)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex CallTitleContextRx = new(
        @"\b(?:call|meeting|huddle|voice\s+channel|google\s+meet|meet\.google|zoom\s+meeting)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static bool IsCallTitle(string title) =>
        !string.IsNullOrEmpty(title) && CallTitleRx.IsMatch(title) && CallTitleContextRx.IsMatch(title);

    static readonly Regex PcOrAssistantAnchorRx = new(
        @"\b(?:feather|heather|father|further|finder|jarvis|lightning|screen|window|tab|page|browser|desktop|app|volume|mute|unmute|pause|resume|play|skip|seek|rewind|fast\s*forward|screenshot|clipboard|mouse|cursor|keyboard|scroll|click|tap|press|drag|type|open|close|launch|focus|switch\s+to|search|google|summarize|translate|read\s+(?:this|that|it|the)|timer|alarm|reminder|weather|time|date|score|game|video|song|track|music|youtube|spotify)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex StrongPcCommandRx = new(
        @"\b(?:open|close|click|tap|type|press|scroll|drag|pause|resume|mute|unmute|volume|skip|seek|rewind|feather|lightning|screen)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex HumanAddressedRx = new(
        @"^(?:hey|yo|hi)\s+(?:bro|dude|man|guys|mom|dad|sis|babe|baby|everyone|y'?all|chat|fam)\b|" +
        @"\b(?:did|does|do|is|was|will|would|could|should|why\s+did|how\s+did|what\s+did|where\s+did)\s+(?:he|she|they|him|her|that\s+guy|that\s+dude|this\s+guy|the\s+guy)\b|" +
        @"\b(?:look\s+at\s+(?:him|her|them|this\s+guy|that\s+guy)|tell\s+(?:him|her|them)|pass\s+me|grab\s+me|come\s+here|i'?m\s+coming|be\s+right\s+back|brb|good\s*night|love\s+you|you\s+want\s+(?:some|any|food|water))\b|" +
        @"^(?:oh\s+my\s+god|omg|no\s+way|what\s+the\s+(?:hell|heck|fuck)|bro\s+what|dude\s+what|holy\s+shit|that'?s\s+crazy|wait\s+what|yeah\s+right|i\s+know\s+right|for\s+real|lmao|haha)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex ScreenAnchorRx = new(
        @"\b(?:feather|jarvis|lightning|my\s+screen|on\s+screen|this\s+screen|that\s+window|this\s+window|what\s+just\s+happened)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Short contextual follow-ups that only make sense right after Feather answered ("why?", "the second one").
    static readonly Regex FollowUpCueRx = new(
        @"^(?:why|why\s+not|how|how\s+so|really|and|so|then|what\s+about(?:\s+.+)?|how\s+about(?:\s+.+)?|what\s+else|anything\s+else|what\s+next|what\s+now|now\s+what|then\s+what|keep\s+going|go\s+on|go\s+ahead|do\s+it|do\s+that|go\s+back|try\s+again|retry|once\s+more|one\s+more\s+time|keep\s+doing\s+that|continue|further|more|less|even\s+more|much\s+more|way\s+more|a\s+lot\s+more|a\s+(?:little|bit)\s+(?:more|less)|more\s+of\s+(?:that|it)|less\s+of\s+(?:that|it)|again|again\s+please|same\s+thing|that\s+one|this\s+one|(?:no[,\s]+)?the\s+other(?:\s+one)?|the\s+(?:first|second|third|fourth|fifth|sixth|last|next|previous)(?:\s+one)?|(?:first|second|third|fourth|fifth|sixth|last|next|previous)(?:\s+one)?|skip\s+(?:ahead|forward)|undo\s+(?:that|it|this)|(?:make|turn|put)\s+(?:it|that|this)\s+(?:bigger|smaller|larger|louder|quieter|faster|slower|back\s+on|on|off)|(?:pause|resume|unpause|play)\s+(?:it|that|this|the\s+(?:music|song|video|track|audio|playback|movie|stream|clip|episode))|never\s*mind[,\s]+keep\s+going|it|them|those|these|what\s+does\s+(?:it|that|this)\s+say|what\s+is\s+(?:it|that|this)|what\s+was\s+that|why\s+did\s+(?:it|that|this)\s+\w+|how\s+do\s+i\s+do\s+that|do\s+that\s+again|repeat\s+that)(?:\s+please)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsFollowUpCue(string raw)
    {
        string t = (raw ?? "").Trim().TrimEnd('.', '!', '?', ',').Trim();
        if (t.Length == 0 || t.Length > 80) return false;
        return FollowUpCueRx.IsMatch(t);
    }

    static bool ProcessNameMatches(string proc, string candidate)
    {
        if (string.IsNullOrEmpty(proc) || string.IsNullOrEmpty(candidate)) return false;
        if (proc.Equals(candidate, StringComparison.Ordinal)) return true;
        if (proc.Length <= candidate.Length) return false;
        if (proc.StartsWith(candidate, StringComparison.Ordinal))
        {
            char next = proc[candidate.Length];
            return next is '-' or '_' or '.' or ' ';
        }
        if (proc.EndsWith(candidate, StringComparison.Ordinal))
        {
            char prev = proc[proc.Length - candidate.Length - 1];
            return prev is '-' or '_' or '.' or ' ';
        }
        return false;
    }

    static bool ProcessNameMatchesAny(string proc, string[] candidates)
    {
        if (string.IsNullOrEmpty(proc) || candidates == null) return false;
        for (int i = 0; i < candidates.Length; i++)
            if (ProcessNameMatches(proc, candidates[i])) return true;
        return false;
    }

    static bool IsCallProcess(string proc)
    {
        if (string.IsNullOrEmpty(proc)) return false;
        foreach (string c in CallProcs)
        {
            if (proc.Equals(c, StringComparison.Ordinal)) return true;
            if (c == "zoom")
            {
                if (proc.StartsWith("zoom_", StringComparison.Ordinal) || proc.StartsWith("zoom.", StringComparison.Ordinal))
                    return true;
                continue;
            }
            if (ProcessNameMatches(proc, c)) return true;
        }
        return false;
    }

    static readonly Snapshot Empty = new(false, false, false, false, "");

    // Bounded, TTL-aware recent-topic memory shared across turns (fixed ring, zero growth).
    const int MaxRecentEntries = 8;
    const int MaxRecentChars = 160;
    const long RecentEntryTtlMs = 90_000;
    sealed class RecentEntry
    {
        internal string Kind = "";
        internal string Text = "";
        internal long Tick;
    }
    static readonly object RecentGate = new();
    static readonly RecentEntry[] RecentRing = new RecentEntry[MaxRecentEntries];
    static int recentNext;
    static int recentCount;

    static string CleanRecentText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string safe = PrivacyRedactor.RedactText(text.Trim());
        safe = PrivacyRedactor.SanitizeUntrustedScreenData(safe);
        safe = safe.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        if (safe.Length > MaxRecentChars)
        {
            int cut = MaxRecentChars;
            if (char.IsHighSurrogate(safe[cut - 1])) cut--;
            safe = safe[..cut];
        }
        return safe.Trim();
    }

    static void PurgeRecentLocked(long now)
    {
        for (int i = 0; i < MaxRecentEntries; i++)
        {
            var e = RecentRing[i];
            if (e != null && now - e.Tick > RecentEntryTtlMs)
            {
                e.Kind = "";
                e.Text = "";
                e.Tick = 0;
            }
        }
    }

    internal static void Remember(string kind, string text)
    {
        if (string.IsNullOrWhiteSpace(kind)) return;
        string safe = CleanRecentText(text);
        if (safe.Length == 0) return;
        long now = Environment.TickCount64;
        lock (RecentGate)
        {
            PurgeRecentLocked(now);
            if (recentCount > 0)
            {
                int newestIdx = (recentNext - 1 + MaxRecentEntries) % MaxRecentEntries;
                var newest = RecentRing[newestIdx];
                if (newest != null && newest.Kind == kind && newest.Text == safe)
                {
                    newest.Tick = now;
                    return;
                }
            }
            var slot = RecentRing[recentNext];
            if (slot == null)
            {
                slot = new RecentEntry();
                RecentRing[recentNext] = slot;
            }
            slot.Kind = kind;
            slot.Text = safe;
            slot.Tick = now;
            recentNext = (recentNext + 1) % MaxRecentEntries;
            if (recentCount < MaxRecentEntries) recentCount++;
        }
    }

    internal static bool TryGetRecent(string kind, out string text, int maxAgeMs = (int)RecentEntryTtlMs)
    {
        text = "";
        if (string.IsNullOrEmpty(kind)) return false;
        long now = Environment.TickCount64;
        long ttl = maxAgeMs > 0 ? maxAgeMs : RecentEntryTtlMs;
        lock (RecentGate)
        {
            PurgeRecentLocked(now);
            int idx = recentNext;
            for (int i = 0; i < recentCount; i++)
            {
                idx = (idx - 1 + MaxRecentEntries) % MaxRecentEntries;
                var e = RecentRing[idx];
                if (e == null || e.Kind.Length == 0 || e.Text.Length == 0) continue;
                if (now - e.Tick > ttl) continue;
                if (e.Kind == kind)
                {
                    text = e.Text;
                    return true;
                }
            }
        }
        return false;
    }

    internal static string RecentSummary(int maxAgeMs = (int)RecentEntryTtlMs, int maxEntries = 4)
    {
        if (maxEntries <= 0) return "";
        long now = Environment.TickCount64;
        long ttl = maxAgeMs > 0 ? maxAgeMs : RecentEntryTtlMs;
        lock (RecentGate)
        {
            PurgeRecentLocked(now);
            if (recentCount == 0) return "";
            var sb = new StringBuilder();
            var seen = new string[maxEntries];
            int added = 0;
            int idx = recentNext;
            for (int i = 0; i < recentCount && added < maxEntries; i++)
            {
                idx = (idx - 1 + MaxRecentEntries) % MaxRecentEntries;
                var e = RecentRing[idx];
                if (e == null || e.Kind.Length == 0 || e.Text.Length == 0) continue;
                if (now - e.Tick > ttl) continue;
                bool dup = false;
                for (int k = 0; k < added; k++)
                {
                    if (seen[k] == e.Kind) { dup = true; break; }
                }
                if (dup) continue;
                seen[added] = e.Kind;
                if (added > 0) sb.Append("; ");
                sb.Append(e.Kind).Append(": ").Append(e.Text);
                added++;
            }
            return added > 0 ? sb.ToString() : "";
        }
    }

    internal static void ClearRecent()
    {
        lock (RecentGate)
        {
            for (int i = 0; i < MaxRecentEntries; i++)
            {
                var e = RecentRing[i];
                if (e == null) continue;
                e.Kind = "";
                e.Text = "";
                e.Tick = 0;
            }
            recentNext = 0;
            recentCount = 0;
        }
    }

    internal static Snapshot Capture()
    {
        if (Actions.ForegroundWindowOverride != null) return Empty;
        long now = Environment.TickCount64;
        lock (Gate)
        {
            if (cached != null && now - cachedTick < 1000)
                return cached with { RecentFeatherTurn = AgentLoop.HasRecentTurn(16_000) };
        }

        bool inCall = false, video = false, music = false;
        var labels = new List<string>(3);
        try
        {
            IntPtr fg = Actions.ForegroundWindow();
            string fgTitle = Actions.WindowTitle(fg) ?? "";
            if (MusicTitleRx.IsMatch(fgTitle)) music = true;
            else if (VideoTitleRx.IsMatch(fgTitle)) video = true;
            if (IsCallTitle(fgTitle)) inCall = true;

            using var enumerator = new MMDeviceEnumerator();
            using var render = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = render.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                using var s = sessions[i];
                if (s.State != NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive) continue;
                try { if (s.SimpleAudioVolume.Mute) continue; } catch { }
                float peak = 0f;
                try { peak = s.AudioMeterInformation.MasterPeakValue; } catch { }
                if (peak < 0.002f) continue;

                uint pid = s.GetProcessID;
                string proc = "";
                string title = "";
                if (pid > 0)
                {
                    try
                    {
                        using var p = Process.GetProcessById((int)pid);
                        proc = (p.ProcessName ?? "").ToLowerInvariant();
                        title = p.MainWindowTitle ?? "";
                    }
                    catch { }
                }
                if (IsCallProcess(proc))
                    inCall = true;
                else if (ProcessNameMatchesAny(proc, MusicProcs) || MusicTitleRx.IsMatch(title))
                    music = true;
                else if (ProcessNameMatchesAny(proc, VideoProcs) || VideoTitleRx.IsMatch(title))
                    video = true;
                else if (Actions.IsBrowserProcessName(proc))
                {
                    if (MusicTitleRx.IsMatch(title)) music = true;
                    else if (VideoTitleRx.IsMatch(title)) video = true;
                    else if (IsCallTitle(title)) inCall = true;
                }
            }

            // Detect active mic capture by a call app even during quiet moments in a voice channel.
            if (!inCall)
            {
                try
                {
                    using var cap = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                    var capSessions = cap.AudioSessionManager.Sessions;
                    int myPid = Environment.ProcessId;
                    for (int i = 0; i < capSessions.Count; i++)
                    {
                        using var cs = capSessions[i];
                        if (cs.State != NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive) continue;
                        uint pid = cs.GetProcessID;
                        if (pid == 0 || pid == (uint)myPid) continue;
                        try
                        {
                            using var p = Process.GetProcessById((int)pid);
                            string proc = (p.ProcessName ?? "").ToLowerInvariant();
                            if (IsCallProcess(proc))
                            {
                                inCall = true;
                                break;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
        catch { }

        if (inCall) labels.Add("in active voice call");
        if (video) labels.Add("watching video");
        if (music) labels.Add("music playing");
        var snap = new Snapshot(inCall, video, music, AgentLoop.HasRecentTurn(16_000), string.Join(", ", labels));
        lock (Gate)
        {
            cached = snap;
            cachedTick = now;
        }
        return snap;
    }

    internal static Directedness Classify(string raw, string normalized, bool addressed, bool direct, Snapshot ctx)
    {
        if (direct || addressed) return Directedness.Accept;
        string t = (normalized ?? "").Trim();
        if (t.Length == 0) return Directedness.IgnoreAmbient;
        ctx ??= Empty;

        bool hasStrongCmd = StrongPcCommandRx.IsMatch(t);
        // Inside an active voice call, require the wake word, a follow-up window, or a clear PC command.
        if (ctx.InCall && !ctx.RecentFeatherTurn && !hasStrongCmd)
            return Directedness.IgnoreCall;

        // A short follow-up cue right after Feather replied belongs to the ongoing conversation.
        if (ctx.RecentFeatherTurn && IsFollowUpCue(t))
            return Directedness.Accept;

        bool hasAnchor = PcOrAssistantAnchorRx.IsMatch(t);
        bool hasScreenAnchor = ScreenAnchorRx.IsMatch(t);
        bool humanChat = HumanAddressedRx.IsMatch(raw ?? "") || HumanAddressedRx.IsMatch(t);

        if (humanChat && !ctx.RecentFeatherTurn && !hasStrongCmd && !hasScreenAnchor)
            return ctx.VideoPlaying || ctx.MusicPlaying ? Directedness.IgnoreMedia : Directedness.IgnoreAmbient;

        if (ctx.VideoPlaying && !ctx.RecentFeatherTurn && !hasAnchor)
            return Directedness.IgnoreMedia;

        if (ctx.MusicPlaying && !ctx.RecentFeatherTurn && !hasAnchor)
        {
            int wc = t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (wc <= 5) return Directedness.IgnoreMedia;
        }

        return Directedness.Accept;
    }
}
