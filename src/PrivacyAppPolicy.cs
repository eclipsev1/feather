// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Security/PrivacyAppPolicy.cs).
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Lightning;

/// <summary>
/// Shared Privacy Shield app-matching policy used across UIA, ScreenHistory, screenshots, and MCP.
/// Covers Windows security/credential dialogs, password managers, private messengers, and own process.
/// </summary>
internal static class PrivacyAppPolicy
{
    static readonly HashSet<string> SystemSecurityProcessNames = new(StringComparer.Ordinal)
    {
        "consent", "credentialuibroker", "lockapp", "logonui", "winlogon",
        "sechealthui", "securityhealthsystray", "securityhealthservice",
        "smartscreen", "pickerhost", "windows security", "useraccountcontrolsettings",
        "bioenrollmenthost", "lsass", "lsaiso", "regedit", "taskmgr", "mmc",
    };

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
    static readonly HashSet<string> SensitiveProcessSet = new(SensitiveProcessPrefixes, StringComparer.Ordinal);
    static readonly HashSet<string> SensitiveCompactSet = BuildSensitiveCompactSet();
    static readonly string[] SensitiveDistinctivePrefixes = BuildDistinctivePrefixes();
    static readonly string[] SensitiveCompactPrefixes = BuildSensitiveCompactPrefixes();
    static readonly string[] SensitiveEmbeddedCompacts = BuildSensitiveEmbeddedCompacts();
    static readonly SearchValues<char> TokenSeparators = SearchValues.Create(".-_ ");

    // Single-word names shorter than this ("signal", "keeper", "consent", "tuta", "authy") are ordinary
    // English words / short brands that appear inside unrelated app names (SignalRGB, KeeperRL, ConsentManager).
    // They match only as a whole name or on a separator boundary; longer or multi-token/digit names are distinctive
    // enough to also match an unseparated suffix (e.g. "1passwordhelper", "bitwardenhelper").
    static bool IsDistinctivePrefix(string prefix)
    {
        if (prefix.Length >= 8) return true;
        for (int i = 0; i < prefix.Length; i++)
        {
            char c = prefix[i];
            if (char.IsAsciiDigit(c) || c is ' ' or '-' or '_' or '.') return true;
        }
        return false;
    }

    static string CompactToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
            if (char.IsAsciiLetterOrDigit(value[i])) sb.Append(value[i]);
        return sb.ToString();
    }

    static HashSet<string> BuildSensitiveCompactSet()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string prefix in SensitiveProcessPrefixes)
        {
            string compact = CompactToken(prefix);
            if (compact.Length >= 4) set.Add(compact);
        }
        return set;
    }

    static string[] BuildDistinctivePrefixes()
    {
        var list = new List<string>();
        foreach (string prefix in SensitiveProcessPrefixes)
            if (IsDistinctivePrefix(prefix)) list.Add(prefix);
        return list.ToArray();
    }

    static string[] BuildSensitiveCompactPrefixes()
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string prefix in SensitiveDistinctivePrefixes)
        {
            string compact = CompactToken(prefix);
            if (compact.Length >= 6 && seen.Add(compact)) list.Add(compact);
        }
        return list.ToArray();
    }

    static string[] BuildSensitiveEmbeddedCompacts()
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string prefix in SensitiveProcessPrefixes)
        {
            string compact = CompactToken(prefix);
            if ((compact.Length >= 8 || compact == "keepass" || compact == "pwsafe") && seen.Add(compact)) list.Add(compact);
        }
        return list.ToArray();
    }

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
        ReadOnlySpan<char> s = name.AsSpan().Trim();
        int lastSep = s.LastIndexOfAny('/', '\\');
        if (lastSep >= 0) s = s[(lastSep + 1)..].Trim();
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4].Trim();
        string cleaned = CleanProcessName(s.ToString());
        bool needsLower = false;
        for (int i = 0; i < cleaned.Length; i++)
            if (char.IsUpper(cleaned[i])) { needsLower = true; break; }
        return needsLower ? cleaned.ToLowerInvariant() : cleaned;
    }

    static string CleanProcessName(string s)
    {
        if (s.Length == 0) return s;
        bool nonAscii = false;
        for (int i = 0; i < s.Length; i++)
            if (s[i] >= 0x00A0) { nonAscii = true; break; }
        if (!nonAscii) return s;
        string normalized;
        try { normalized = s.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { normalized = s; }
        var sb = new StringBuilder(normalized.Length);
        bool changed = !string.Equals(normalized, s, StringComparison.Ordinal);
        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (char.IsHighSurrogate(c) && i + 1 < normalized.Length && char.IsLowSurrogate(normalized[i + 1]))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(normalized, i) == UnicodeCategory.Format) changed = true;
                else { sb.Append(c); sb.Append(normalized[i + 1]); }
                i++;
                continue;
            }
            if (c >= 0x00AD && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format) { changed = true; continue; }
            sb.Append(c);
        }
        if (!changed) return s;
        string result = sb.ToString();
        return result.Length == 0 ? s : result;
    }

    internal static bool IsSystemSecurityOrSelf(string processName, int? pid = null)
    {
        if (pid is > 0 && pid.Value == SelfPid) return true;
        string low = NormalizeProcessName(processName);
        if (low.Length == 0) return false;
        if (low is "feather" or "lightning" || (low == SelfProcessName && (SelfProcessName.Contains("feather") || SelfProcessName.Contains("lightning"))))
            return true;
        return SystemSecurityProcessNames.Contains(low);
    }

    static bool MatchesPolicyToken(string candidate, string prefix) =>
        candidate == prefix ||
        candidate.StartsWith(prefix + ".", StringComparison.Ordinal) ||
        candidate.StartsWith(prefix + "-", StringComparison.Ordinal) ||
        candidate.StartsWith(prefix + " ", StringComparison.Ordinal);

    static bool MatchesSensitivePrefix(string candidate)
    {
        if (string.IsNullOrEmpty(candidate)) return false;
        if (SensitiveProcessSet.Contains(candidate)) return true;
        ReadOnlySpan<char> span = candidate.AsSpan();
        int start = 0;
        while (start < span.Length)
        {
            int offset = span[start..].IndexOfAny(TokenSeparators);
            int end = offset < 0 ? span.Length : start + offset;
            if (end > start && SensitiveProcessSet.Contains(candidate[start..end])) return true;
            if (offset < 0) break;
            start = end + 1;
        }
        // Distinctive vendor names stay blocked even when followed by an unseparated suffix (e.g. "1passwordhelper").
        foreach (string prefix in SensitiveDistinctivePrefixes)
        {
            if (candidate.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        // Separator-evasion: "proton-pass", "proton-mail", "proton_pass" collapse to the same compact name.
        // Whole-name compact equality applies to every entry (so "signal" still blocks "s.i.g.n.a.l"), but
        // compact prefix matching is limited to distinctive entries so "signalrgb"/"keeperrl" stay allowed.
        string compactValue = CompactToken(candidate);
        if (compactValue.Length >= 4)
        {
            if (SensitiveCompactSet.Contains(compactValue)) return true;
            foreach (string prefix in SensitiveCompactPrefixes)
                if (compactValue.StartsWith(prefix, StringComparison.Ordinal)) return true;
            // Wrapped vendor names such as "MyProtonPass" stay blocked, while ordinary names like
            // "ProtonVPN", "SignalRGB", "KeeperRL", and "ConsentManager" do not contain these long brand tokens.
            foreach (string embedded in SensitiveEmbeddedCompacts)
                if (compactValue.Contains(embedded, StringComparison.Ordinal)) return true;
        }
        return false;
    }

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
        return MatchesSensitivePrefix(nameLow) || MatchesSensitivePrefix(procLow);
    }

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    static bool IsSystemSecurityName(string processName)
    {
        string low = NormalizeProcessName(processName);
        return low.Length > 0 && SystemSecurityProcessNames.Contains(low);
    }

    internal static bool IsWindowSensitive(IntPtr hwnd, out string proc, bool includeSelf = true)
    {
        proc = "";
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            // Fast path: our own overlay/widget is hit constantly by point-based guards; skip the process open.
            if (includeSelf && pid != 0 && pid == (uint)SelfPid)
            {
                proc = SelfProcessName;
                return true;
            }
            proc = pid != 0 ? Actions.ProcessNameForPid(pid) ?? "" : "";
            if (proc.Length == 0) return Actions.ForegroundWindowOverride == null;
            if (IsPrivacyBlocked(proc, proc)) return true;
            if (includeSelf)
            {
                int? pidValue = pid > 0 && pid <= int.MaxValue ? (int)pid : (int?)null;
                return IsSystemSecurityOrSelf(proc, pidValue);
            }
            return IsSystemSecurityName(proc);
        }
        catch { return true; }
    }

    internal static bool IsForegroundSensitive(IntPtr hwnd, bool includeSelf = true)
    {
        if (hwnd == IntPtr.Zero || Actions.ForegroundWindowOverride != null) return false;
        return IsWindowSensitive(hwnd, out _, includeSelf);
    }

    internal static HashSet<string> ParseExcludedAppNames(string csv)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv)) return set;
        foreach (string part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string normalized = NormalizeProcessName(part);
            if (normalized.Length > 0) set.Add(normalized);
        }
        return set;
    }
}
