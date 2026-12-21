using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Fast local secret/PII redactor (ported from MIT-licensed Benson's PrivacyRedactor).
/// O(n) prefilter skips normal UI text in sub-microsecond time before running the fused regex or Luhn card scan.
/// </summary>
internal static class PrivacyRedactor
{
    static readonly Regex SecretRx = new(
        @"(?s:-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----.*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|$))" +
        @"|(?:postgres|postgresql|mysql|mongodb(?:\+srv)?|redis|amqp|https?)://[^:\s/@]+:[^@\s/]+@" +
        @"|sk-(?:ant-|proj-|live-|test-|or-v1-)?[A-Za-z0-9_\-]{16,}" +
        @"|(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,}" +
        @"|whsec_[A-Za-z0-9]{16,}" +
        @"|gh[pousr]_[A-Za-z0-9]{20,}" +
        @"|github_pat_[A-Za-z0-9_]{22,}" +
        @"|glpat-[A-Za-z0-9_\-]{20,}" +
        @"|hf_[A-Za-z0-9]{20,}" +
        @"|npm_[A-Za-z0-9]{20,}" +
        @"|pypi-[A-Za-z0-9_\-]{20,}" +
        @"|AIza[0-9A-Za-z\-_]{25,}" +
        @"|vck_[A-Za-z0-9_\-]{20,}" +
        @"|nvapi-[A-Za-z0-9_\-]{16,}" +
        @"|AWS_SECRET_ACCESS_KEY\s*[:=]\s*['""]?[A-Za-z0-9/+=]{32,}['""]?" +
        @"|(?:AKIA|ASIA)[0-9A-Z]{16}" +
        @"|xox[baprs]-[0-9A-Za-z\-]{12,}" +
        @"|gsk_[A-Za-z0-9]{20,}" +
        @"|xai-[A-Za-z0-9]{20,}" +
        @"|(?:Bearer|Basic)\s+[A-Za-z0-9\-_\.\+/=]{16,}" +
        @"|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}" +
        @"|\b\d{3}-\d{2}-\d{4}\b",
        RegexOptions.Compiled);

    static readonly Regex CardRx = new(@"\b\d(?:[ \-]?\d){12,15}\b", RegexOptions.Compiled);

    internal static string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 11) return text ?? "";

        int digits = 0;
        bool hasDash = false, hasScheme = false, hasAt = false, maySecret = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is >= '0' and <= '9') digits++;
            else if (c == '-') { hasDash = true; if (!maySecret && text.AsSpan(i).StartsWith("-----BEGIN ")) maySecret = true; }
            else if (c == '@') hasAt = true;
            else if (c == ':' && !hasScheme && text.AsSpan(i).StartsWith("://")) hasScheme = true;
            else if (!maySecret && (c is 's' or 'r' or 'w' or 'g' or 'h' or 'n' or 'p' or 'A' or 'v' or 'x' or 'B' or 'e'))
            {
                var rest = text.AsSpan(i);
                if (rest.StartsWith("sk-") || rest.StartsWith("sk_live_") || rest.StartsWith("sk_test_") ||
                    rest.StartsWith("rk_live_") || rest.StartsWith("rk_test_") || rest.StartsWith("whsec_") ||
                    rest.StartsWith("ghp_") || rest.StartsWith("gho_") || rest.StartsWith("ghu_") ||
                    rest.StartsWith("ghs_") || rest.StartsWith("ghr_") || rest.StartsWith("github_pat_") ||
                    rest.StartsWith("glpat-") || rest.StartsWith("hf_") || rest.StartsWith("npm_") ||
                    rest.StartsWith("pypi-") || rest.StartsWith("AIza") || rest.StartsWith("vck_") ||
                    rest.StartsWith("nvapi-") || rest.StartsWith("AWS_SECRET_ACCESS_KEY") ||
                    rest.StartsWith("AKIA") || rest.StartsWith("ASIA") || rest.StartsWith("xox") ||
                    rest.StartsWith("gsk_") || rest.StartsWith("xai-") || rest.StartsWith("Bearer ") ||
                    rest.StartsWith("Basic ") || rest.StartsWith("eyJ"))
                    maySecret = true;
            }
        }
        bool maySsn = hasDash && digits >= 9;
        bool mayUrlCreds = hasScheme && hasAt;
        bool mayCard = digits >= 13;
        if (!maySecret && !maySsn && !mayUrlCreds && !mayCard) return text;

        string outText = (maySecret || maySsn || mayUrlCreds) ? SecretRx.Replace(text, "[REDACTED]") : text;
        if (mayCard && outText.Length >= 13)
            outText = CardRx.Replace(outText, m => PassesLuhn(m.Value) ? "[REDACTED]" : m.Value);
        return outText;
    }

    static bool PassesLuhn(string raw)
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
        return count is >= 13 and <= 16 && sum % 10 == 0;
    }

    static readonly Regex UntrustedTagRx = new(@"<\s*/?\s*untrusted_screen_data[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Strips invisible Unicode format/bidi characters and neutralizes spoofed boundary tags (ported from MIT Benson).
    /// </summary>
    internal static string SanitizeUntrustedScreenData(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(text, i) != System.Globalization.UnicodeCategory.Format)
                { sb.Append(c); sb.Append(text[i + 1]); }
                i++;
                continue;
            }
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
                continue;
            sb.Append(c);
        }
        string cleaned = sb.ToString();
        cleaned = UntrustedTagRx.Replace(cleaned, "[tag]");
        if (cleaned.Contains("&lt;", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned.Replace("&lt;", "<", StringComparison.OrdinalIgnoreCase);
        cleaned = UntrustedTagRx.Replace(cleaned, "[tag]");
        return cleaned;
    }

    internal static string WrapUntrusted(string label, string payload, string nonce)
    {
        string safe = SanitizeUntrustedScreenData(payload);
        string tag = $"untrusted_screen_data_{nonce}";
        return $"{label}: <{tag}>{safe}</{tag}>";
    }
}
