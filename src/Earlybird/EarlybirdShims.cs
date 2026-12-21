#nullable enable
namespace Lightning.Earlybird;

internal static class WakeWordMatcher
{
    internal static string TrimWhitespaceAndPunctuation(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        int start = 0, end = text.Length - 1;
        while (start <= end && (char.IsWhiteSpace(text[start]) || char.IsPunctuation(text[start]))) start++;
        while (end >= start && (char.IsWhiteSpace(text[end]) || char.IsPunctuation(text[end]))) end--;
        return start > end ? string.Empty : text.Substring(start, end - start + 1);
    }

    internal static bool MatchesWakeToken(string token, string wakeTail, bool allowFuzzy)
    {
        string a = TrimWhitespaceAndPunctuation(token).ToLowerInvariant();
        string b = TrimWhitespaceAndPunctuation(wakeTail).ToLowerInvariant();
        if (a.Length == 0 || b.Length == 0) return false;
        if (a == b) return true;
        if (!allowFuzzy || Math.Abs(a.Length - b.Length) > 1 || a.Length < 4) return false;
        int diff = 0, i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j]) { i++; j++; continue; }
            if (++diff > 1) return false;
            if (a.Length > b.Length) i++;
            else if (b.Length > a.Length) j++;
            else { i++; j++; }
        }
        return diff + (a.Length - i) + (b.Length - j) <= 1;
    }
}

internal static class VoiceCommandParsers
{
    internal static bool ShouldSkipCloudRefine(string commandText) =>
        Lightning.SherpaAsr.IsInstantExactCommand(commandText, Lightning.Actions.MatchesKnownAppName);
}
