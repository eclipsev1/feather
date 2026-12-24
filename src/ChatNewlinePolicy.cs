// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Abstractions/ChatNewlinePolicy.cs).
namespace Lightning;

/// <summary>
/// Chat apps submit on Enter, so typed newlines should become Shift+Enter there.
/// Plain editors and mail compose keep raw Enter.
/// </summary>
internal static class ChatNewlinePolicy
{
    static readonly HashSet<string> NativeChatApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "slack", "discord", "whatsapp", "whatsapp.root", "telegram", "telegram desktop",
        "microsoft teams", "teams", "ms-teams", "msteams", "chatgpt", "messages",
        "signal", "messenger", "wechat", "line", "beeper", "element", "google chat",
    };

    static readonly string[] BrowserChatCues =
    [
        "chatgpt", "claude", "discord", "slack", "whatsapp", "telegram", "messenger",
        "instagram direct", "teams.microsoft", "messages.google", "chat.openai", "x.com/messages",
    ];

    internal static bool ShouldRemapNewlineToShiftEnter(string processName, string windowTitle, string browserUrl = "")
    {
        string normProc = PrivacyAppPolicy.NormalizeProcessName(processName);
        if (normProc.Length == 0) return false;
        if (NativeChatApps.Contains(normProc)) return true;
        if (!Actions.IsBrowserProcessName(normProc)) return false;

        string title = windowTitle ?? "";
        for (int i = 0; i < BrowserChatCues.Length; i++)
        {
            if (ContainsCue(title, BrowserChatCues[i])) return true;
        }
        return BrowserUrlMatchesChat(browserUrl);
    }

    static bool ContainsCue(string haystack, string cue)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(cue)) return false;
        int index = 0;
        while ((index = haystack.IndexOf(cue, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = index + cue.Length;
            bool leftOk = index == 0 || !char.IsLetterOrDigit(haystack[index - 1]);
            bool rightOk = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk) return true;
            index = end;
        }
        return false;
    }

    static bool BrowserUrlMatchesChat(string browserUrl)
    {
        if (string.IsNullOrWhiteSpace(browserUrl)) return false;
        if (!Uri.TryCreate(browserUrl.Trim(), UriKind.Absolute, out Uri uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

        string host = uri.Host;
        string path = uri.AbsolutePath;
        for (int i = 0; i < BrowserChatCues.Length; i++)
        {
            string cue = BrowserChatCues[i];
            if (cue == "x.com/messages")
            {
                if ((host.Equals("x.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".x.com", StringComparison.OrdinalIgnoreCase)) &&
                    path.StartsWith("/messages", StringComparison.OrdinalIgnoreCase)) return true;
                continue;
            }
            if (cue == "instagram direct")
            {
                if ((host.Equals("instagram.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".instagram.com", StringComparison.OrdinalIgnoreCase)) &&
                    path.StartsWith("/direct", StringComparison.OrdinalIgnoreCase)) return true;
                continue;
            }
            if (cue == "discord")
            {
                if (HostHasLabel(host, "discord") || HostHasLabel(host, "discordapp")) return true;
                continue;
            }
            if (cue.Contains('.'))
            {
                if (host.Equals(cue, StringComparison.OrdinalIgnoreCase) ||
                    host.StartsWith(cue + ".", StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("." + cue, StringComparison.OrdinalIgnoreCase)) return true;
                continue;
            }
            if (HostHasLabel(host, cue)) return true;
        }
        return false;
    }

    static bool HostHasLabel(string host, string label)
    {
        int start = 0;
        while (start < host.Length)
        {
            int dot = host.IndexOf('.', start);
            int end = dot < 0 ? host.Length : dot;
            if (end - start == label.Length &&
                string.Compare(host, start, label, 0, label.Length, StringComparison.OrdinalIgnoreCase) == 0)
                return true;
            if (dot < 0) break;
            start = dot + 1;
        }
        return false;
    }
}
