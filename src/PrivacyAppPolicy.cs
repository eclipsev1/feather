// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Security/PrivacyAppPolicy.cs).
using System.Diagnostics;

namespace Lightning;

/// <summary>
/// Shared Privacy Shield app-matching policy used across UIA, ScreenHistory, screenshots, and MCP.
/// Covers Windows security/credential dialogs, password managers, private messengers, and own process.
/// </summary>
internal static class PrivacyAppPolicy
{
    static readonly string[] SystemSecurityProcessNames =
    [
        "consent", "credentialuibroker", "lockapp", "logonui", "winlogon",
        "sechealthui", "securityhealthsystray", "securityhealthservice",
        "smartscreen", "pickerhost", "windows security", "useraccountcontrolsettings",
        "bioenrollmenthost", "lsass", "lsaiso", "regedit", "taskmgr", "mmc",
    ];

    static readonly string[] SensitiveProcessPrefixes =
    [
        "consent", "credentialuibroker", "lockapp", "logonui", "winlogon",
        "sechealthui", "smartscreen", "securityhealthsystray",
        "1password", "1password7", "1password8", "onepassword",
        "bitwarden", "keepass", "keepass2", "keepassxc", "dashlane", "lastpass",
        "protonpass", "proton pass", "protonmail", "proton mail", "tutanota", "tuta",
        "enpass", "roboform", "nordpass", "keeper", "keeperpasswordmanager",
        "icloudpasswords", "authy", "ente_auth", "ente auth", "yubico authenticator",
        "pwsafe", "passwordsafe", "signal",
    ];

    static readonly int SelfPid = Environment.ProcessId;
    static readonly string SelfProcessName = ResolveSelfProcessName();

    static string ResolveSelfProcessName()
    {
        try { return Process.GetCurrentProcess().ProcessName.Trim().ToLowerInvariant(); }
        catch { return "feather"; }
    }

    internal static string NormalizeProcessName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string s = name.Trim();
        int lastSep = s.LastIndexOfAny(['/', '\\']);
        if (lastSep >= 0) s = s[(lastSep + 1)..];
        s = Path.GetFileName(s).Trim().ToLowerInvariant();
        if (s.EndsWith(".exe", StringComparison.Ordinal)) s = s[..^4];
        return s;
    }

    internal static bool IsSystemSecurityOrSelf(string processName, int? pid = null)
    {
        if (pid is > 0 && pid.Value == SelfPid) return true;
        string low = NormalizeProcessName(processName);
        if (low.Length == 0) return false;
        if (low is "feather" or "lightning" || (low == SelfProcessName && (SelfProcessName.Contains("feather") || SelfProcessName.Contains("lightning"))))
            return true;
        return SystemSecurityProcessNames.Contains(low, StringComparer.Ordinal);
    }

    static bool MatchesPolicyToken(string candidate, string prefix) =>
        candidate == prefix ||
        candidate.StartsWith(prefix + ".", StringComparison.Ordinal) ||
        candidate.StartsWith(prefix + "-", StringComparison.Ordinal) ||
        candidate.StartsWith(prefix + " ", StringComparison.Ordinal);

    internal static bool IsPrivacyBlocked(string appName, string processName, IReadOnlySet<string> userExcludedApps = null)
    {
        string nameLow = NormalizeProcessName(appName);
        string procLow = NormalizeProcessName(processName);
        if (nameLow.Length == 0 && procLow.Length == 0) return false;
        if (userExcludedApps is { Count: > 0 })
        {
            foreach (string rawBlocked in userExcludedApps)
            {
                string blocked = NormalizeProcessName(rawBlocked);
                if (blocked.Length == 0) continue;
                if ((nameLow.Length > 0 && MatchesPolicyToken(nameLow, blocked)) ||
                    (procLow.Length > 0 && MatchesPolicyToken(procLow, blocked)))
                    return true;
            }
        }
        foreach (string prefix in SensitiveProcessPrefixes)
        {
            if ((nameLow.Length > 0 && MatchesPolicyToken(nameLow, prefix)) ||
                (procLow.Length > 0 && MatchesPolicyToken(procLow, prefix)))
                return true;
        }
        return false;
    }

    internal static bool IsForegroundSensitive(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || Actions.ForegroundWindowOverride != null) return false;
        try
        {
            string proc = Actions.ForegroundProcessName(hwnd);
            return IsPrivacyBlocked(proc, proc) || IsSystemSecurityOrSelf(proc);
        }
        catch { return false; }
    }

    internal static HashSet<string> ParseExcludedAppNames(string csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv)) return set;
        foreach (string part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = part.Trim().ToLowerInvariant();
            if (trimmed.Length > 0) set.Add(trimmed);
        }
        return set;
    }
}
