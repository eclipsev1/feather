using System.Diagnostics;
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
    static readonly string[] CallProcs = ["discord", "teams", "ms-teams", "zoom", "slack", "skype", "whatsapp", "telegram", "webex", "signal"];

    static readonly Regex VideoTitleRx = new(
        @"\b(?:youtube|twitch|netflix|vimeo|plex|tiktok|kick|bilibili|dailymotion|disney\+|prime video|hulu|max\.com|crunchyroll|mpv|vlc)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex MusicTitleRx = new(
        @"\b(?:spotify|apple music|soundcloud|tidal|deezer|youtube music|pandora)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex CallTitleRx = new(
        @"\b(?:discord|google meet|meet\.google|zoom meeting|microsoft teams|huddle|voice channel|in a call)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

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

    static readonly Snapshot Empty = new(false, false, false, false, "");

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
            if (VideoTitleRx.IsMatch(fgTitle)) video = true;
            if (MusicTitleRx.IsMatch(fgTitle)) music = true;
            if (CallTitleRx.IsMatch(fgTitle) && fgTitle.Contains("call", StringComparison.OrdinalIgnoreCase)) inCall = true;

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
                if (Array.Exists(CallProcs, c => proc.Contains(c, StringComparison.Ordinal)))
                    inCall = true;
                else if (Array.Exists(MusicProcs, m => proc.Contains(m, StringComparison.Ordinal)) || MusicTitleRx.IsMatch(title))
                    music = true;
                else if (Array.Exists(VideoProcs, v => proc.Contains(v, StringComparison.Ordinal)) || VideoTitleRx.IsMatch(title))
                    video = true;
                else if (proc is "chrome" or "brave" or "msedge" or "firefox" or "helium")
                {
                    if (VideoTitleRx.IsMatch(title)) video = true;
                    else if (MusicTitleRx.IsMatch(title)) music = true;
                    else if (CallTitleRx.IsMatch(title)) inCall = true;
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
                            if (Array.Exists(CallProcs, c => proc.Contains(c, StringComparison.Ordinal)))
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

        // Inside an active voice call, require the wake word (or an active Feather follow-up window).
        if (ctx.InCall && !ctx.RecentFeatherTurn)
            return Directedness.IgnoreCall;

        bool hasAnchor = PcOrAssistantAnchorRx.IsMatch(t);
        bool hasStrongCmd = StrongPcCommandRx.IsMatch(t);
        bool humanChat = HumanAddressedRx.IsMatch(raw ?? "") || HumanAddressedRx.IsMatch(t);

        if (humanChat && !ctx.RecentFeatherTurn && !hasStrongCmd)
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
