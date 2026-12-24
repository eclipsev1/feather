using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Fast local secret/PII redactor (ported from MIT-licensed Benson's PrivacyRedactor).
/// O(n) prefilter skips normal UI text in sub-microsecond time before running compiled regexes, Luhn, or IBAN mod-97 checks.
/// </summary>
internal static class PrivacyRedactor
{
    static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(50);

    static readonly HashSet<string> CommonProseValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "required", "optional", "hidden", "shown", "visible", "expired", "invalid", "incorrect", "missing", "unknown",
        "none", "never", "unset", "not set", "not configured", "not-configured", "configured", "enabled", "disabled",
        "protected", "secure", "security", "saved", "copied", "changed", "updated", "deleted", "created", "loading",
        "pending", "active", "inactive", "success", "error", "failed", "complete", "completed", "default", "custom",
        "empty", "show", "hide", "reset", "forgot", "manager", "settings", "field", "label", "status", "value",
        "enter", "your", "the", "and", "or", "click", "here", "open", "close", "cancel", "save", "apply", "ok", "yes", "no",
        "true", "false", "strong", "weak", "good", "bad", "masked", "redacted", "authentication", "authorization",
        "verification", "credentials", "credential", "configuration", "administration", "connection", "account",
        "profile", "content", "message", "address", "network", "service", "process", "browser", "version", "history",
        "library", "windows", "general", "privacy", "personal", "download", "computer", "document", "software",
        "advanced", "calendar", "contacts", "feedback", "language", "location", "messages", "notebook", "pictures",
        "policies", "products", "programs", "question", "recovery", "register", "reminder", "schedule", "searches",
        "sessions", "shortcut", "standard", "template", "terminal", "tracking", "transfer", "username", "verified",
        "websites", "not", "is", "are", "was", "were", "be", "been", "to", "of", "in", "on", "for", "with", "from", "by",
        "this", "that", "these", "those", "it", "its", "a", "an", "you", "we", "they", "he", "she",
        "at", "least", "most", "more", "less", "than", "between", "must", "should", "needs", "need", "have", "has",
        "use", "using", "any", "one", "minimum", "maximum", "length", "characters", "character", "uppercase",
        "lowercase", "number", "numbers", "digit", "digits", "letter", "letters", "symbol", "symbols", "special",
        "include", "includes", "contains", "contain", "long", "short",
        "please", "new", "confirm", "current", "old", "change", "create", "choose", "select", "repeat", "again",
        "try", "below", "above", "then", "when", "if", "valid", "sign", "login", "logon", "chars",
        "too", "very", "so", "such", "already", "correct", "wrong", "set", "ready", "available", "unavailable",
        "locked", "unlocked", "case", "sensitive", "up", "date", "safe", "unsafe", "easy", "hard",
        "strength", "rules", "rule", "hint", "hints", "guidelines", "guideline", "requirements", "requirement",
        "criteria", "policy", "format", "pattern", "example", "sample", "tips", "tip", "help",
        "started", "stopped", "running", "idle", "closed", "opened", "connected", "disconnected", "authenticated",
        "unauthenticated", "signed", "online", "offline", "busy", "waiting", "queued", "paused", "resumed",
        "canceled", "cancelled", "skipped", "blocked", "allowed", "denied", "granted", "revoked", "generated",
        "refreshed", "unverified", "processing", "done", "finished",
        "now", "before", "after", "later", "once", "twice", "first", "second", "third", "there", "where", "what", "why", "how", "who", "which",
        "bearer", "basic", "yet", "still", "currently", "anymore", "temporarily", "permanently",
        "add", "remove", "edit", "copy", "paste", "delete", "view", "manage", "refresh", "generate", "regenerate",
        "revoke", "enable", "disable", "start", "stop", "continue", "back", "next", "previous", "finish",
        "information", "details", "detail", "options", "option", "features", "feature", "usage", "instructions", "instruction",
        "troubleshooting", "overview", "introduction", "concepts", "concept", "controls", "control", "operation", "operations",
        "mode", "modes", "plan", "plans", "edition", "editions", "guide", "guides", "steps", "step", "notes", "note",
        "tools", "tool", "menu", "menus", "page", "pages", "screen", "screens", "window", "panel", "panels", "tab", "tabs",
        "button", "buttons", "link", "links", "list", "lists", "item", "items", "fields", "form", "forms", "box", "boxes",
        "dialog", "dialogs", "prompt", "prompts", "error", "errors",
        "confirmation", "match", "matches", "matching", "score", "level", "type", "types", "key", "keys",
        "management", "preferences", "preference", "properties", "property", "storage", "battery", "display", "sound",
        "notifications", "notification", "applications", "application", "apps", "app", "system", "about", "update", "updates",
        "support", "region", "time", "keyboard", "mouse", "touchpad", "printers", "printer", "bluetooth", "wifi",
        "hotspot", "airplane", "focus", "assist", "accessibility", "devices", "device",
        "normal", "positive", "negative", "mild", "moderate", "severe", "stable", "critical"
    };

    static bool IsCommonProseValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string t = value.Trim().Trim('\'', '"', '[', ']', '(', ')', '<', '>', ',', ';', ':', '.', '!', '?');
        if (t.Length == 0) return false;
        if (t.Length <= 2 && IsShortDigitToken(t)) return true;
        if (CommonProseValues.Contains(t)) return true;
        int start = 0;
        int tokens = 0;
        for (int i = 0; i <= t.Length; i++)
        {
            char c = i < t.Length ? t[i] : ' ';
            if (c is ' ' or '\t' or '-' or '_' or '/' or ':' or '\r' or '\n')
            {
                if (i > start)
                {
                    string tok = t[start..i].Trim('\'', '"', '[', ']', '(', ')', '<', '>', ',', ';', ':', '.');
                    if (tok.Length > 0)
                    {
                        tokens++;
                        if (!CommonProseValues.Contains(tok) && !IsShortDigitToken(tok) && !IsProseCredentialWord(tok)) return false;
                    }
                }
                start = i + 1;
            }
        }
        return tokens >= 2;
    }

    static bool IsShortDigitToken(string tok)
    {
        if (string.IsNullOrEmpty(tok) || tok.Length > 3) return false;
        for (int i = 0; i < tok.Length; i++)
            if (!char.IsAsciiDigit(tok[i])) return false;
        return true;
    }

    static bool IsProseCredentialWord(string tok) =>
        tok.Equals("password", StringComparison.OrdinalIgnoreCase) ||
        tok.Equals("passwords", StringComparison.OrdinalIgnoreCase) ||
        tok.Equals("token", StringComparison.OrdinalIgnoreCase) ||
        tok.Equals("tokens", StringComparison.OrdinalIgnoreCase);

    const string KeyLabels =
        @"password|passwd|passphrase|pwd|passcode|otp|pin|api[\s_-]?key|apikey|api[\s_-]?secret|client[\s_-]?secret|" +
        @"access[\s_-]?token|refresh[\s_-]?token|id[\s_-]?token|auth(?:entication)?[\s_-]?token|secret[\s_-]?key|private[\s_-]?key|stream[\s_-]?key|" +
        @"token|secret|session(?:[\s_-]?id)?|sid|cookie|set[-_ ]?cookie|authorization|proxy[-_ ]?authorization|" +
        @"recovery[-_ ]?code|backup[-_ ]?code|verification[-_ ]?code|auth[-_ ]?code|seed[-_ ]?phrase|mnemonic(?:[-_ ]phrase)?|" +
        @"account[-_ ]?key|shared[-_ ]?access[-_ ]?key|sharedaccesskey|" +
        @"signature|sig|credential|credentials|auth";

    static readonly Regex SecretRx = new(
        @"(?si:-----BEGIN [A-Z0-9 ]{0,40}PRIVATE KEY-----.*?(?:-----END [A-Z0-9 ]{0,40}PRIVATE KEY-----|$))" +
        @"|(?:[a-zA-Z][a-zA-Z0-9+.\-]{1,15})://(?!\[(?i:redacted)\]@)[^\s/@]+@" +
        @"|sk-(?:ant-|proj-|live-|test-|or-v1-)?[A-Za-z0-9_\-]{16,}" +
        @"|(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,}" +
        @"|whsec_[A-Za-z0-9]{16,}" +
        @"|gh[pousr]_[A-Za-z0-9]{20,}" +
        @"|github_pat_[A-Za-z0-9_]{22,}" +
        @"|glpat-[A-Za-z0-9_\-]{20,}" +
        @"|hf_[A-Za-z0-9]{20,}" +
        @"|fw_[A-Za-z0-9]{16,}" +
        @"|r8_[A-Za-z0-9]{20,}" +
        @"|csk-[A-Za-z0-9]{20,}" +
        @"|pplx-[A-Za-z0-9]{20,}" +
        @"|npm_[A-Za-z0-9]{20,}" +
        @"|pypi-[A-Za-z0-9_\-]{20,}" +
        @"|AIza[0-9A-Za-z\-_]{25,}" +
        @"|ya29\.[0-9A-Za-z\-_]{20,}" +
        @"|SG\.[A-Za-z0-9_\-]{20,}\.[A-Za-z0-9_\-]{20,}" +
        @"|dop_v1_[a-f0-9]{40,}" +
        @"|tskey-[a-z]+-[A-Za-z0-9\-]{16,}" +
        @"|shp(?:at|ca|pa)_[a-fA-F0-9]{32}" +
        @"|dapi[a-f0-9]{32}" +
        @"|age-secret-key-1[qpzry9x8gf2tvdw0s3jn54khce6mua7l]{20,}" +
        @"|vck_[A-Za-z0-9_\-]{20,}" +
        @"|nvapi-[A-Za-z0-9_\-]{16,}" +
        @"|(?i:AWS_SECRET_ACCESS_KEY)\s*[:=]\s*['""]?[A-Za-z0-9/+=]{32,}['""]?" +
        @"|(?:AKIA|ASIA)[0-9A-Z]{16}" +
        @"|xox[baprs]-[0-9A-Za-z\-]{12,}" +
        @"|xapp-[0-9A-Za-z\-]{12,}" +
        @"|gsk_[A-Za-z0-9]{20,}" +
        @"|xai-[A-Za-z0-9]{20,}" +
        @"|(?i:Bearer|Basic)\s+(?:[A-Za-z0-9\-_\.\+/=]{16,}|(?=[A-Za-z0-9\-_\.\+/=]*[0-9\-_\.\+/=])[A-Za-z0-9\-_\.\+/=]{6,})" +
        @"|eyJ[A-Za-z0-9_\-]{4,}(?:\.[A-Za-z0-9_\-]{4,}){0,2}" +
        @"|\b\d{3}-\d{2}-\d{4}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex BearerValueRx = new(
        @"(?<prefix>(?i:\b(?:Bearer|Basic)\s+))(?<value>[A-Za-z0-9\-_\.\+/=]{6,})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    // Labeled passwords/tokens, bank routing/account numbers, and medical record identifiers.
    static readonly Regex KeyValRx = new(
        @"(?<prefix>(?i:\b(?:" + KeyLabels + @")\b)\s*[:=]\s*)(?:(?<quote>['""])(?<value>(?:(?!\k<quote>)[^\r\n]){1,512})\k<quote>|['""]?(?:(?:\[REDACTED\]|\*{3,})\s+)?[^\r\n]{3,})" +
        @"|(?<prefix>(?i:\b(?:routing|aba|sort\s*code|bank\s+account|account|acct)(?:\s+(?:number|no\.?|#))?)\s*[:=#]\s*)\d[\d\- ]{5,20}\d\b" +
        @"|(?<prefix>(?i:\b(?:mrn|medical\s+record(?:\s+(?:number|no\.?|#))?|patient\s+id|member\s+id|prescription(?:\s+(?:number|no\.?|#))?|rx(?:\s*(?:number|no\.?|#))?|dea(?:\s*(?:number|no\.?|#))?|icd-?10|diagnosis\s+code))\s*[:=#]\s*)[A-Za-z0-9\-]{4,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex IsValRx = new(
        @"(?<prefix>(?i:\b(?:" + KeyLabels + @"|passcode|otp|pin)\b)\s+(?i:is)\s+)(?:(?<quote>['""])(?<value>(?:(?!\k<quote>)[^\r\n]){1,512})\k<quote>|['""]?(?:(?:\[REDACTED\]|\*{3,})\s+)?[^\r\n]{3,})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex EmailRx = new(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);
    static readonly Regex CardRx = new(@"\b\d(?:[ \t\-]?\d){12,18}\b", RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);
    static readonly Regex IbanRx = new(@"\b[A-Za-z]{2}\d{2}[ ]?(?:[A-Za-z0-9]{4}[ ]?){2,7}[A-Za-z0-9]{1,4}\b", RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);
    // Video watch URLs use ?v=<id>; the single-letter v parameter is not a secret label and
    // its opaque id must not be mistaken for an IBAN/card/token by the broad value checks.
    static readonly Regex VideoParamRx = new(@"(?i)(?<prefix>[?&]v=)(?<value>[A-Za-z0-9_\-]{6,64})(?=&|#|\s|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);
    static readonly Regex HeaderRx = new(
        @"(?<prefix>(?i:\b(?:cookie|set-cookie|authorization|proxy-authorization)[ \t]*:[ \t]*))[^\r\n]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);
    static readonly Regex SeedPhraseRx = new(
        @"(?<prefix>(?i:\b(?:seed\s+phrase|mnemonic(?:\s+phrase)?|recovery\s+phrase|secret\s+recovery\s+phrase)\b\s*[:=]\s*))(?:[A-Za-z]{3,}\s+){0,23}[A-Za-z]{3,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static (bool maySecret, bool maySsn, bool mayUrlCreds, bool mayCard, bool mayIban, bool mayAssign, bool mayEmail) ScanFlags(string text)
    {
        int digits = 0;
        bool hasDash = false, hasScheme = false, hasAt = false, hasAssign = false, maySecret = false, mayIban = false, mayEmail = false;
        int len = text.Length;
        ReadOnlySpan<char> span = text.AsSpan();
        for (int i = 0; i < len; i++)
        {
            char c = span[i];
            if ((c == 'i' || c == 'I') && i + 1 < len && (span[i + 1] == 's' || span[i + 1] == 'S') &&
                (i == 0 || char.IsWhiteSpace(span[i - 1])) && (i + 2 == len || char.IsWhiteSpace(span[i + 2])))
                hasAssign = true;
            if (c is >= '0' and <= '9') { digits++; continue; }
            if (c == '-')
            {
                hasDash = true;
                if (!maySecret && span[i..].StartsWith("-----BEGIN ", StringComparison.OrdinalIgnoreCase)) maySecret = true;
                continue;
            }
            if (c == '@') { hasAt = true; mayEmail = true; continue; }
            if (c == ':')
            {
                hasAssign = true;
                if (!hasScheme && span[i..].StartsWith("://")) hasScheme = true;
                continue;
            }
            if (c is '=' or '#') { hasAssign = true; continue; }
            if (!maySecret && IsSecretGateChar(c))
            {
                var rest = span[i..];
                if (StartsSecretPrefix(rest)) maySecret = true;
            }
            if (!mayIban && i + 14 < len && char.IsAsciiLetter(c) && char.IsAsciiLetter(span[i + 1]) && char.IsAsciiDigit(span[i + 2]) && char.IsAsciiDigit(span[i + 3]))
                mayIban = true;
        }
        return (maySecret, hasDash && digits >= 9, hasScheme && hasAt, digits >= 13, mayIban && digits >= 2, hasAssign, mayEmail);
    }

    static bool IsSecretGateChar(char c) =>
        c is 's' or 'r' or 'w' or 'g' or 'h' or 'f' or 'c' or 'p' or 'n' or 'd' or 't' or 'a' or 'A' or 'S' or 'v' or 'x' or 'B' or 'b' or 'e' or 'y';

    static bool StartsSecretPrefix(ReadOnlySpan<char> rest)
    {
        if (rest.Length < 3) return false;
        switch (rest[0])
        {
            case 's':
                return rest.StartsWith("sk-") || rest.StartsWith("sk_live_") || rest.StartsWith("sk_test_") ||
                       rest.StartsWith("shpat_") || rest.StartsWith("shpca_") || rest.StartsWith("shppa_");
            case 'S':
                return rest.StartsWith("SG.");
            case 'r':
                return rest.StartsWith("rk_live_") || rest.StartsWith("rk_test_") || rest.StartsWith("r8_");
            case 'w':
                return rest.StartsWith("whsec_");
            case 'g':
                return rest.StartsWith("ghp_") || rest.StartsWith("gho_") || rest.StartsWith("ghu_") ||
                       rest.StartsWith("ghs_") || rest.StartsWith("ghr_") || rest.StartsWith("github_pat_") ||
                       rest.StartsWith("glpat-") || rest.StartsWith("gsk_");
            case 'h':
                return rest.StartsWith("hf_");
            case 'f':
                return rest.StartsWith("fw_");
            case 'c':
                return rest.StartsWith("csk-");
            case 'p':
                return rest.StartsWith("pplx-") || rest.StartsWith("pypi-");
            case 'n':
                return rest.StartsWith("npm_") || rest.StartsWith("nvapi-");
            case 'd':
                return rest.StartsWith("dop_v1_") || rest.StartsWith("dapi");
            case 't':
                return rest.StartsWith("tskey-");
            case 'a':
                return rest.StartsWith("age-secret-key-1") ||
                       rest.StartsWith("AWS_SECRET_ACCESS_KEY", StringComparison.OrdinalIgnoreCase);
            case 'A':
                return rest.StartsWith("AIza") || rest.StartsWith("AWS_SECRET_ACCESS_KEY", StringComparison.OrdinalIgnoreCase) ||
                       rest.StartsWith("AKIA") || rest.StartsWith("ASIA");
            case 'v':
                return rest.StartsWith("vck_");
            case 'x':
                return rest.StartsWith("xox") || rest.StartsWith("xapp-") || rest.StartsWith("xai_") || rest.StartsWith("xai-");
            case 'B':
            case 'b':
                return StartsBearerOrBasic(rest);
            case 'e':
                return rest.StartsWith("eyJ");
            case 'y':
                return rest.StartsWith("ya29.");
            default:
                return false;
        }
    }

    static bool StartsBearerOrBasic(ReadOnlySpan<char> rest)
    {
        if (rest.StartsWith("Bearer", StringComparison.OrdinalIgnoreCase))
            return rest.Length == 6 || char.IsWhiteSpace(rest[6]);
        if (rest.StartsWith("Basic", StringComparison.OrdinalIgnoreCase))
            return rest.Length == 5 || char.IsWhiteSpace(rest[5]);
        return false;
    }

    // Normalizes text before secret scanning so zero-width/bidi characters, fullwidth lookalikes,
    // and percent/HTML-encoded ASCII cannot split or disguise a secret. Returns the original
    // reference when nothing changed so ordinary UI text is untouched.
    internal static string NormalizeForScan(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        bool hasNonAscii = false, hasEncoded = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c >= 0x00A0) { hasNonAscii = true; if (hasEncoded) break; }
            else if (c == '%' || (c == '&' && i + 1 < text.Length && text[i + 1] == '#')) { hasEncoded = true; if (hasNonAscii) break; }
        }
        if (!hasNonAscii && !hasEncoded) return text;
        string result = text;
        if (hasNonAscii)
        {
            try { result = text.Normalize(NormalizationForm.FormKC); }
            catch (ArgumentException) { result = text; }
            result = StripFormatChars(result);
        }
        string decoded = DecodeForScan(result);
        if (!ReferenceEquals(decoded, result))
        {
            for (int pass = 0; pass < 2; pass++)
            {
                if (decoded.IndexOf('%') < 0 && decoded.IndexOf("&#", StringComparison.Ordinal) < 0) break;
                string next = DecodeForScan(decoded);
                if (ReferenceEquals(next, decoded)) break;
                decoded = next;
            }
            result = decoded;
        }
        return string.Equals(result, text, StringComparison.Ordinal) ? text : result;
    }

    static string StripFormatChars(string value)
    {
        bool hasFormat = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(value, i) == UnicodeCategory.Format) { hasFormat = true; break; }
                i++;
                continue;
            }
            if (c >= 0x00AD && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format) { hasFormat = true; break; }
        }
        if (!hasFormat) return value;
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(value, i) != UnicodeCategory.Format)
                {
                    sb.Append(c);
                    sb.Append(value[i + 1]);
                }
                i++;
                continue;
            }
            if (c >= 0x00AD && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format) continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    static string DecodeForScan(string text)
    {
        bool hasPercent = text.IndexOf('%') >= 0;
        bool hasEntity = text.IndexOf("&#", StringComparison.Ordinal) >= 0;
        if (!hasPercent && !hasEntity) return text;
        var sb = new StringBuilder(text.Length);
        bool changed = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (hasPercent && c == '%' && i + 2 < text.Length && TryHex(text[i + 1], out int hi) && TryHex(text[i + 2], out int lo))
            {
                int v = (hi << 4) | lo;
                if (v < 0x80) { sb.Append((char)v); i += 2; changed = true; continue; }
            }
            else if (hasEntity && c == '&' && i + 2 < text.Length && text[i + 1] == '#')
            {
                int j = i + 2;
                bool hex = j < text.Length && (text[j] == 'x' || text[j] == 'X');
                if (hex) j++;
                long value = 0;
                int digits = 0;
                while (j < text.Length)
                {
                    int d = hex ? HexValue(text[j]) : (text[j] >= '0' && text[j] <= '9' ? text[j] - '0' : -1);
                    if (d < 0) break;
                    if (value <= 0x10FFFF) value = value * (hex ? 16 : 10) + d;
                    if (value > 0x10FFFF) value = 0x110000;
                    j++;
                    digits++;
                }
                if (digits > 0 && j < text.Length && text[j] == ';' && value < 0x80)
                {
                    sb.Append((char)value);
                    i = j;
                    changed = true;
                    continue;
                }
            }
            sb.Append(c);
        }
        return changed ? sb.ToString() : text;
    }

    static int HexValue(char c) => c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 : c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
    static bool TryHex(char c, out int value) { value = HexValue(c); return value >= 0; }

    static bool IsAllDigits(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        for (int i = 0; i < value.Length; i++)
            if (!char.IsAsciiDigit(value[i])) return false;
        return true;
    }

    static bool LooksLikeRealSecretValue(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (StartsSecretPrefix(value.AsSpan())) return true;
        try
        {
            if (SecretRx.IsMatch(value) || EmailRx.IsMatch(value)) return true;
            foreach (Match m in CardRx.Matches(value))
                if (PassesLuhn(m.ValueSpan)) return true;
            foreach (Match m in IbanRx.Matches(value))
                if (PassesIbanMod97(m.ValueSpan)) return true;
            return false;
        }
        catch (RegexMatchTimeoutException) { return true; }
    }

    // Masks only benign ?v=<video id> query values before scanning. Values that look like a
    // real secret (token prefix, JWT/Bearer, SSN, Luhn card, etc.) stay unmasked and are caught.
    static string MaskBenignVideoParams(string scan, out List<(string placeholder, string value)> saved)
    {
        saved = null;
        if (string.IsNullOrEmpty(scan) || scan.IndexOf("v=", StringComparison.OrdinalIgnoreCase) < 0) return scan;
        try
        {
            var matches = VideoParamRx.Matches(scan);
            if (matches.Count == 0) return scan;
            var sb = new StringBuilder(scan.Length);
            int last = 0;
            int idx = 0;
            foreach (Match m in matches)
            {
                string value = m.Groups["value"].Value;
                if (value.Length == 0) continue;
                if (LooksLikeRealSecretValue(value)) continue;
                if (value.Length is >= 13 and <= 19 && IsAllDigits(value) && PassesLuhn(value.AsSpan())) continue;
                saved ??= new List<(string placeholder, string value)>();
                string placeholder = "\uE000" + idx.ToString(CultureInfo.InvariantCulture) + "\uE001";
                idx++;
                sb.Append(scan, last, m.Index - last);
                sb.Append(m.Groups["prefix"].Value);
                sb.Append(placeholder);
                last = m.Index + m.Length;
                saved.Add((placeholder, value));
            }
            if (saved == null) return scan;
            sb.Append(scan, last, scan.Length - last);
            return sb.ToString();
        }
        catch (RegexMatchTimeoutException) { return scan; }
    }

    internal static bool HasSecret(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 6) return false;
        string scan = NormalizeForScan(text);
        scan = MaskBenignVideoParams(scan, out _);
        var (maySecret, maySsn, mayUrlCreds, mayCard, mayIban, mayAssign, mayEmail) = ScanFlags(scan);
        if (!maySecret && !maySsn && !mayUrlCreds && !mayCard && !mayIban && !mayAssign && !mayEmail) return false;
        try
        {
            if ((maySecret || maySsn || mayUrlCreds) && SecretRx.IsMatch(scan)) return true;
            if (mayEmail && EmailRx.IsMatch(scan)) return true;
            if (maySecret)
            {
                foreach (Match m in BearerValueRx.Matches(scan))
                    if (BearerValueWouldRedact(m)) return true;
            }
            if (mayAssign)
            {
                if (scan.Contains("seed", StringComparison.OrdinalIgnoreCase) ||
                    scan.Contains("mnemonic", StringComparison.OrdinalIgnoreCase) ||
                    scan.Contains("recovery", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (Match m in SeedPhraseRx.Matches(scan))
                        if (PrefixedMatchWouldRedact(m)) return true;
                }
                if (scan.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
                    scan.Contains("authorization", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (Match m in HeaderRx.Matches(scan))
                        if (HeaderMatchWouldRedact(m)) return true;
                }
                foreach (Match m in IsValRx.Matches(scan))
                    if (KeyValMatchWouldRedact(m)) return true;
                foreach (Match m in KeyValRx.Matches(scan))
                    if (KeyValMatchWouldRedact(m)) return true;
            }
            if (mayCard)
            {
                foreach (Match m in CardRx.Matches(scan))
                    if (PassesLuhn(m.ValueSpan)) return true;
            }
            if (mayIban)
            {
                foreach (Match m in IbanRx.Matches(scan))
                    if (PassesIbanMod97(m.ValueSpan)) return true;
            }
            return false;
        }
        catch (RegexMatchTimeoutException) { return true; }
    }

    internal static string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 6) return text ?? "";
        string scan = NormalizeForScan(text);
        string masked = MaskBenignVideoParams(scan, out var savedVideoParams);
        var (maySecret, maySsn, mayUrlCreds, mayCard, mayIban, mayAssign, mayEmail) = ScanFlags(masked);
        if (!maySecret && !maySsn && !mayUrlCreds && !mayCard && !mayIban && !mayAssign && !mayEmail) return text;

        try
        {
            string outText = (maySecret || maySsn || mayUrlCreds) ? SecretRx.Replace(masked, "[REDACTED]") : masked;
            if (mayEmail) outText = EmailRx.Replace(outText, "[REDACTED]");
            if (maySecret)
                outText = BearerValueRx.Replace(outText, RedactBearerMatch);
            if (mayAssign)
            {
                if (outText.Contains("seed", StringComparison.OrdinalIgnoreCase) ||
                    outText.Contains("mnemonic", StringComparison.OrdinalIgnoreCase) ||
                    outText.Contains("recovery", StringComparison.OrdinalIgnoreCase))
                    outText = SeedPhraseRx.Replace(outText, RedactPrefixedMatch);
                if (outText.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
                    outText.Contains("authorization", StringComparison.OrdinalIgnoreCase))
                    outText = HeaderRx.Replace(outText, RedactHeaderMatch);
                outText = KeyValRx.Replace(outText, RedactKeyValMatch);
                outText = IsValRx.Replace(outText, RedactKeyValMatch);
            }
            if (mayCard && outText.Length >= 13)
                outText = CardRx.Replace(outText, m => PassesLuhn(m.ValueSpan) ? "[REDACTED]" : m.Value);
            if (mayIban && outText.Length >= 15)
                outText = IbanRx.Replace(outText, m => PassesIbanMod97(m.ValueSpan) ? "[REDACTED]" : m.Value);
            if (savedVideoParams != null)
            {
                for (int i = 0; i < savedVideoParams.Count; i++)
                    outText = outText.Replace(savedVideoParams[i].placeholder, savedVideoParams[i].value, StringComparison.Ordinal);
            }
            if (!ReferenceEquals(scan, text) && string.Equals(outText, scan, StringComparison.Ordinal))
                return text;
            return outText;
        }
        catch (RegexMatchTimeoutException) { return "[REDACTED]"; }
    }

    static bool IsAlreadyRedactedValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        string t = value.Trim();
        if (t.Length == 0) return true;
        if (string.Equals(t, "[REDACTED]", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.Length >= 2 && ((t[0] == '\'' && t[^1] == '\'') || (t[0] == '"' && t[^1] == '"')))
            t = t[1..^1].Trim();
        if (string.Equals(t, "[REDACTED]", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.Length >= 3)
        {
            bool allStar = true;
            for (int i = 0; i < t.Length && allStar; i++)
            {
                char c = t[i];
                if (c is not '*' and not '•' and not '●' and not '▪' and not '·') allStar = false;
            }
            if (allStar) return true;
        }
        return false;
    }

    static bool PrefixedMatchWouldRedact(Match m)
    {
        var prefix = m.Groups["prefix"];
        if (!prefix.Success) return true;
        string raw = m.Value.Length > prefix.Length ? m.Value[prefix.Length..] : "";
        return !IsAlreadyRedactedValue(raw);
    }

    static string RedactPrefixedMatch(Match m)
    {
        var prefix = m.Groups["prefix"];
        if (!prefix.Success) return "[REDACTED]";
        string raw = m.Value.Length > prefix.Length ? m.Value[prefix.Length..] : "";
        if (IsAlreadyRedactedValue(raw)) return m.Value;
        return prefix.Value + "[REDACTED]";
    }

    static bool BearerValueWouldRedact(Match m)
    {
        var val = m.Groups["value"];
        if (!val.Success) return false;
        string v = val.Value;
        if (v.Length < 8) return false;
        if (IsAlreadyRedactedValue(v)) return false;
        if (IsProseCredentialWord(v)) return false;
        return !IsCommonProseValue(v);
    }

    static string RedactBearerMatch(Match m)
    {
        var val = m.Groups["value"];
        if (!val.Success) return m.Value;
        string v = val.Value;
        if (v.Length < 8 || IsAlreadyRedactedValue(v) || IsCommonProseValue(v) || IsProseCredentialWord(v)) return m.Value;
        return "[REDACTED]";
    }

    static bool HeaderMatchWouldRedact(Match m)
    {
        var prefix = m.Groups["prefix"];
        if (!prefix.Success) return true;
        string raw = m.Value.Length > prefix.Length ? m.Value[prefix.Length..] : "";
        return !IsAlreadyRedactedValue(raw) && !IsCommonProseValue(raw);
    }

    static string RedactHeaderMatch(Match m)
    {
        var prefix = m.Groups["prefix"];
        if (!prefix.Success) return "[REDACTED]";
        string raw = m.Value.Length > prefix.Length ? m.Value[prefix.Length..] : "";
        if (IsAlreadyRedactedValue(raw) || IsCommonProseValue(raw)) return m.Value;
        return prefix.Value + "[REDACTED]";
    }

    static bool KeyValMatchWouldRedact(Match m)
    {
        var prefix = m.Groups["prefix"];
        if (!prefix.Success) return true;
        var quote = m.Groups["quote"];
        if (quote.Success)
        {
            var val = m.Groups["value"];
            return !IsAlreadyRedactedValue(val.Success ? val.Value : "");
        }
        string raw = m.Value.Length > prefix.Length ? m.Value[prefix.Length..] : "";
        return !IsAlreadyRedactedValue(raw) && !IsCommonProseValue(raw);
    }

    static string RedactKeyValMatch(Match m)
    {
        var prefix = m.Groups["prefix"];
        if (!prefix.Success) return "[REDACTED]";
        var quote = m.Groups["quote"];
        if (quote.Success)
        {
            var val = m.Groups["value"];
            string v = val.Success ? val.Value : "";
            if (IsAlreadyRedactedValue(v)) return m.Value;
            return prefix.Value + quote.Value + "[REDACTED]" + quote.Value;
        }
        string raw = m.Value.Length > prefix.Length ? m.Value[prefix.Length..] : "";
        if (IsAlreadyRedactedValue(raw)) return m.Value;
        if (IsCommonProseValue(raw)) return m.Value;
        return prefix.Value + "[REDACTED]";
    }

    static bool PassesLuhn(ReadOnlySpan<char> raw)
    {
        int sum = 0, count = 0;
        bool alt = false;
        for (int i = raw.Length - 1; i >= 0; i--)
        {
            char c = raw[i];
            if (c is < '0' or > '9') continue;
            int d = c - '0';
            if (alt) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
            alt = !alt;
            count++;
        }
        return count is >= 13 and <= 19 && sum % 10 == 0;
    }

    static bool PassesIbanMod97(ReadOnlySpan<char> raw)
    {
        int compactLen = 0;
        for (int i = 0; i < raw.Length; i++)
            if (raw[i] != ' ') compactLen++;
        if (compactLen is < 15 or > 34) return false;

        Span<char> buf = stackalloc char[34];
        int p = 0;
        for (int i = 0; i < raw.Length; i++)
            if (raw[i] != ' ') buf[p++] = raw[i];
        if (!char.IsAsciiLetter(buf[0]) || !char.IsAsciiLetter(buf[1]) || !char.IsAsciiDigit(buf[2]) || !char.IsAsciiDigit(buf[3]))
            return false;

        int rem = 0;
        for (int i = 0; i < p; i++)
        {
            char c = buf[(i + 4) % p];
            if (c is >= '0' and <= '9')
                rem = (rem * 10 + (c - '0')) % 97;
            else if (char.IsAsciiLetter(c))
            {
                int val = char.ToUpperInvariant(c) - 'A' + 10;
                rem = (rem * 100 + val) % 97;
            }
            else return false;
        }
        return rem == 1;
    }

    /// <summary>
    /// Strips invisible Unicode format/bidi characters and neutralizes spoofed boundary tags (ported from MIT Benson).
    /// </summary>
    static bool IsStrippedCategory(UnicodeCategory cat) =>
        cat == UnicodeCategory.Format || cat == UnicodeCategory.LineSeparator || cat == UnicodeCategory.ParagraphSeparator;

    const string UntrustedTagLiteral = "untrusted_screen_data";
    const string UntrustedTagPrefix = "untrusted_screen_data_";

    internal static string SanitizeUntrustedScreenData(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        int len = text.Length;
        bool hasFormat = false;
        bool hasAngle = false;
        bool hasEntity = false;
        for (int i = 0; i < len; i++)
        {
            char c = text[i];
            if (c == '<') hasAngle = true;
            else if (c == '&') hasEntity = true;
            if (c >= 0x00AD)
            {
                if (char.IsHighSurrogate(c) && i + 1 < len && char.IsLowSurrogate(text[i + 1]))
                {
                    if (IsStrippedCategory(CharUnicodeInfo.GetUnicodeCategory(text, i))) hasFormat = true;
                    i++;
                    continue;
                }
                if (IsStrippedCategory(CharUnicodeInfo.GetUnicodeCategory(c))) hasFormat = true;
            }
        }
        if (!hasFormat && !hasAngle && !hasEntity) return text;
        return SanitizeUntrustedSlow(text, hasFormat);
    }

    // Fuses format stripping, tag neutralization, angle-entity decoding, and the second tag pass into
    // at most two reusable character buffers and one final string allocation (instead of up to four strings).
    static string SanitizeUntrustedSlow(string text, bool hasFormat)
    {
        int len = text.Length;
        if (len <= 512)
        {
            Span<char> b1 = stackalloc char[512];
            Span<char> b2 = stackalloc char[512];
            return SanitizeUntrustedCore(text, b1, b2, hasFormat);
        }
        char[] rented1 = ArrayPool<char>.Shared.Rent(len);
        char[] rented2 = ArrayPool<char>.Shared.Rent(len);
        try
        {
            return SanitizeUntrustedCore(text, rented1, rented2, hasFormat);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented1);
            ArrayPool<char>.Shared.Return(rented2);
        }
    }

    static string SanitizeUntrustedCore(string text, Span<char> b1, Span<char> b2, bool hasFormat)
    {
        ReadOnlySpan<char> cur;
        bool useB1 = true;
        bool changed = hasFormat;
        if (hasFormat)
        {
            int strippedLen = StripFormatInto(text, b1);
            cur = b1[..strippedLen];
            useB1 = true;
        }
        else
        {
            cur = text.AsSpan();
        }

        if (cur.IndexOf('<') >= 0)
        {
            Span<char> dst = useB1 ? b2 : b1;
            if (NeutralizeUntrustedTags(cur, dst, out int newLen))
            {
                useB1 = !useB1;
                cur = (useB1 ? b1 : b2)[..newLen];
                changed = true;
            }
        }
        if (cur.IndexOf('&') >= 0)
        {
            Span<char> dst = useB1 ? b2 : b1;
            if (DecodeAngleEntities(cur, dst, out int newLen))
            {
                useB1 = !useB1;
                cur = (useB1 ? b1 : b2)[..newLen];
                changed = true;
            }
        }
        if (cur.IndexOf('<') >= 0)
        {
            Span<char> dst = useB1 ? b2 : b1;
            if (NeutralizeUntrustedTags(cur, dst, out int newLen))
            {
                useB1 = !useB1;
                cur = (useB1 ? b1 : b2)[..newLen];
                changed = true;
            }
        }
        return changed ? cur.ToString() : text;
    }

    static int StripFormatInto(string src, Span<char> dst)
    {
        int n = src.Length;
        int w = 0;
        for (int i = 0; i < n; i++)
        {
            char c = src[i];
            if (c >= 0x00AD)
            {
                if (char.IsHighSurrogate(c) && i + 1 < n && char.IsLowSurrogate(src[i + 1]))
                {
                    if (IsStrippedCategory(CharUnicodeInfo.GetUnicodeCategory(src, i))) { i++; continue; }
                    dst[w++] = c;
                    dst[w++] = src[i + 1];
                    i++;
                    continue;
                }
                if (IsStrippedCategory(CharUnicodeInfo.GetUnicodeCategory(c))) continue;
            }
            dst[w++] = c;
        }
        return w;
    }

    // Single-pass equivalent of the old full-tag then dangling-prefix regex replaces.
    static bool NeutralizeUntrustedTags(ReadOnlySpan<char> src, Span<char> dst, out int dstLen)
    {
        dstLen = 0;
        int n = src.Length;
        int search = 0;
        int last = 0;
        int w = 0;
        bool changed = false;
        while (search < n)
        {
            int rel = src[search..].IndexOf('<');
            if (rel < 0) break;
            int idx = search + rel;
            int p = idx + 1;
            while (p < n && char.IsWhiteSpace(src[p])) p++;
            if (p < n && src[p] == '/')
            {
                p++;
                while (p < n && char.IsWhiteSpace(src[p])) p++;
            }
            if (p + UntrustedTagLiteral.Length <= n &&
                src.Slice(p, UntrustedTagLiteral.Length).Equals(UntrustedTagLiteral.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                int end = p + UntrustedTagLiteral.Length;
                int gtRel = src[end..].IndexOf('>');
                int matchEnd = gtRel >= 0 ? end + gtRel + 1 : end;
                changed = true;
                int segLen = idx - last;
                if (segLen > 0)
                {
                    src.Slice(last, segLen).CopyTo(dst[w..]);
                    w += segLen;
                }
                "[tag]".AsSpan().CopyTo(dst[w..]);
                w += 5;
                last = matchEnd;
                search = matchEnd;
            }
            else
            {
                search = idx + 1;
            }
        }
        if (!changed) return false;
        int tail = n - last;
        if (tail > 0)
        {
            src.Slice(last, tail).CopyTo(dst[w..]);
            w += tail;
        }
        dstLen = w;
        return true;
    }

    // Single-pass decoder for &#60;/&#62; (decimal and hex) plus &lt;/&gt;, matching the old regexes.
    static bool DecodeAngleEntities(ReadOnlySpan<char> src, Span<char> dst, out int dstLen)
    {
        dstLen = 0;
        if (src.IndexOf('&') < 0) return false;
        int n = src.Length;
        int w = 0;
        bool changed = false;
        for (int i = 0; i < n;)
        {
            char c = src[i];
            if (c == '&' && TryDecodeAngleEntity(src, i, out char replacement, out int matchLen))
            {
                dst[w++] = replacement;
                i += matchLen;
                changed = true;
            }
            else
            {
                dst[w++] = c;
                i++;
            }
        }
        if (!changed) return false;
        dstLen = w;
        return true;
    }

    static bool TryDecodeAngleEntity(ReadOnlySpan<char> s, int idx, out char replacement, out int matchLen)
    {
        replacement = '\0';
        matchLen = 0;
        int n = s.Length;
        if (idx + 2 < n && s[idx + 1] == '#')
        {
            int j = idx + 2;
            while (j < n && s[j] == '0') j++;
            if (j + 2 < n && s[j] == '6' && s[j + 2] == ';' && (s[j + 1] == '0' || s[j + 1] == '2'))
            {
                replacement = s[j + 1] == '0' ? '<' : '>';
                matchLen = j + 3 - idx;
                return true;
            }
            j = idx + 2;
            if (j < n && (s[j] == 'x' || s[j] == 'X'))
            {
                j++;
                while (j < n && s[j] == '0') j++;
                if (j + 2 < n && s[j] == '3' && s[j + 2] == ';' &&
                    (s[j + 1] is 'c' or 'C' or 'e' or 'E'))
                {
                    replacement = (s[j + 1] is 'c' or 'C') ? '<' : '>';
                    matchLen = j + 3 - idx;
                    return true;
                }
            }
        }
        if (idx + 3 < n && s[idx + 3] == ';')
        {
            char c1 = s[idx + 1], c2 = s[idx + 2];
            if ((c1 == 'l' || c1 == 'L') && (c2 == 't' || c2 == 'T'))
            {
                replacement = '<';
                matchLen = 4;
                return true;
            }
            if ((c1 == 'g' || c1 == 'G') && (c2 == 't' || c2 == 'T'))
            {
                replacement = '>';
                matchLen = 4;
                return true;
            }
        }
        return false;
    }

    internal static string WrapUntrusted(string label, string payload, string nonce)
    {
        string safe = SanitizeUntrustedScreenData(payload);
        int rawNonceLen = 0;
        if (!string.IsNullOrEmpty(nonce))
        {
            for (int i = 0; i < nonce.Length && rawNonceLen < 40; i++)
            {
                char c = nonce[i];
                if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-') rawNonceLen++;
            }
        }
        bool useX = rawNonceLen == 0;
        int nonceLen = useX ? 1 : rawNonceLen;
        label ??= "";
        int tagLen = UntrustedTagPrefix.Length + nonceLen;
        int total = label.Length + 2 + (tagLen + 2) + safe.Length + (tagLen + 3);
        return string.Create(total, (label, safe, nonce, nonceLen, useX), static (dest, state) =>
        {
            int pos = 0;
            state.label.AsSpan().CopyTo(dest);
            pos += state.label.Length;
            dest[pos++] = ':';
            dest[pos++] = ' ';
            dest[pos++] = '<';
            UntrustedTagPrefix.AsSpan().CopyTo(dest[pos..]);
            pos += UntrustedTagPrefix.Length;
            WriteNonce(dest, ref pos, state.nonce, state.nonceLen, state.useX);
            dest[pos++] = '>';
            state.safe.AsSpan().CopyTo(dest[pos..]);
            pos += state.safe.Length;
            dest[pos++] = '<';
            dest[pos++] = '/';
            UntrustedTagPrefix.AsSpan().CopyTo(dest[pos..]);
            pos += UntrustedTagPrefix.Length;
            WriteNonce(dest, ref pos, state.nonce, state.nonceLen, state.useX);
            dest[pos++] = '>';
        });
    }

    static void WriteNonce(Span<char> dest, ref int pos, string nonce, int nonceLen, bool useX)
    {
        if (useX)
        {
            dest[pos++] = 'x';
            return;
        }
        int written = 0;
        for (int i = 0; i < nonce.Length && written < nonceLen; i++)
        {
            char c = nonce[i];
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            {
                dest[pos++] = c;
                written++;
            }
        }
    }
}
