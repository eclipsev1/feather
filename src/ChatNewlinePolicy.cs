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

    static readonly string[] BrowserNames = ["chrome", "msedge", "brave", "firefox", "opera", "vivaldi", "arc"];
    static readonly string[] BrowserChatCues =
    [
        "chatgpt", "claude", "discord", "slack", "whatsapp", "telegram", "messenger",
        "instagram direct", "teams.microsoft", "messages.google", "chat.openai", "x.com/messages",
    ];

    internal static bool ShouldRemapNewlineToShiftEnter(string processName, string windowTitle, string browserUrl = "")
    {
        string normProc = PrivacyAppPolicy.NormalizeProcessName(processName);
        if (NativeChatApps.Contains(normProc)) return true;
        if (BrowserNames.Contains(normProc, StringComparer.OrdinalIgnoreCase))
        {
            string combined = ((windowTitle ?? "") + " " + (browserUrl ?? "")).ToLowerInvariant();
            foreach (string cue in BrowserChatCues)
                if (combined.Contains(cue, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
