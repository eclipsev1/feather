using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>Conservative cleanup for casual/mumbled ASR output; never invents commands.</summary>
internal static class FuzzyCommands
{
    const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    static readonly (string pattern, string replacement)[] Phrases =
    {
        (@"\b(?:twenty[\s-]*(?:fourty|forty)|two[\s-]*zero[\s-]*four[\s-]*eight|twenty[\s-]*four[\s-]*eight)\b", "2048"),
        (@"\bopen\s+(?:the\s+)?(?:no|not|note|notes|nota|note\s*pad|no\s*pad|not\s*pad|notebook|notepad)(?:\s+(?:app|application))?\b", "open notepad"),
        (@"\b(?:crome|crom|chrom|google\s+chrom)\b", "chrome"),
        (@"\b(?:calcu?lator|calculater|calclator|calculater)\b", "calculator"),
        (@"\b(?:spotifi|spotifiy|spotify)\b", "spotify"),
        (@"\b(?:discored|discrod|discord)\b", "discord"),
        (@"\binsta\s*gram\b", "instagram"),
        (@"\byou\s*tube\b", "youtube"),
        (@"\b(?:inter?net|browzer|browser)\b", "browser")
    };

    internal static string Normalize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw ?? "";
        string text = raw.Trim();
        // Never rewrite the literal payload of type/write/say commands.
        if (Regex.IsMatch(text, @"^(?:please\s+)?(?:type|write|say|speak)", Rx)) return text;
        // Drop spoken fillers at the start of a request.
        text = Regex.Replace(text, @"^(?:(?:uh+|um+|erm+|hmm+|like|so|okay|ok|well)\s+)+", "", Rx).Trim();
        foreach (var (pattern, replacement) in Phrases)
            text = Regex.Replace(text, pattern, replacement, Rx);
        return text;
    }

    internal static int Distance(string a, string b)
    {
        a ??= ""; b ??= "";
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>Resolve one app argument against known aliases, tolerating small ASR slips.</summary>
    internal static string ResolveApp(string arg, (string[] aliases, string target, string label)[] apps)
    {
        if (string.IsNullOrWhiteSpace(arg)) return null;
        string want = Regex.Replace(arg.ToLowerInvariant(), @"[^a-z0-9 ]+", " ").Trim();
        want = Regex.Replace(want, @"\s+", " ");
        if (want.Length < 3) return null;
        string best = null;
        int bestDistance = int.MaxValue;
        bool tie = false;
        foreach (var app in apps)
        {
            foreach (string alias in app.aliases)
            {
                if (alias.Length < 3) continue;
                int limit = alias.Length <= 4 ? 1 : alias.Length <= 7 ? 2 : 3;
                int d = Distance(want, alias);
                if (d > limit) continue;
                if (d < bestDistance) { bestDistance = d; best = app.label + "|" + app.target; tie = false; }
                else if (d == bestDistance && best != app.label + "|" + app.target) tie = true;
            }
        }
        return tie ? null : best;
    }
}
