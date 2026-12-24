namespace Lightning;

/// <summary>
/// Zero-hardcode English phonetic matcher inspired by Benson's SoundMatch/NameMatcher.
/// Compares spoken targets by rough sound (so "eggs" matches "X", "share GPT" matches "ChatGPT",
/// and "Xform" matches "Xworm") combined with edit distance, refusing pronouns/stop-words or ambiguous ties.
/// </summary>
internal static class SoundMatch
{
    static readonly HashSet<string> Vowels = new() { "i", "I", "e", "A", "a", "o", "O", "u", "@", "Y", "W", "Q" };

    static readonly Dictionary<char, string> LetterNames = new()
    {
        ['a'] = "A", ['b'] = "bi", ['c'] = "si", ['d'] = "di", ['e'] = "i", ['f'] = "ef", ['g'] = "Ji",
        ['h'] = "AC", ['i'] = "Y", ['j'] = "JA", ['k'] = "kA", ['l'] = "el", ['m'] = "em", ['n'] = "en",
        ['o'] = "O", ['p'] = "pi", ['q'] = "kyu", ['r'] = "ar", ['s'] = "es", ['t'] = "ti", ['u'] = "yu",
        ['v'] = "vi", ['w'] = "d@b@lyu", ['x'] = "eks", ['y'] = "wY", ['z'] = "zi"
    };

    static readonly Dictionary<char, string> DigitNames = new()
    {
        ['0'] = "zirO", ['1'] = "wan", ['2'] = "tu", ['3'] = "Tri", ['4'] = "for",
        ['5'] = "fYv", ['6'] = "siks", ['7'] = "sev@n", ['8'] = "At", ['9'] = "nYn"
    };

    static readonly HashSet<string> BlockedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "you", "your", "yours", "it", "its", "this", "that", "these", "those",
        "me", "my", "mine", "him", "his", "her", "hers", "them", "their", "us", "our", "we", "they", "he", "she",
        "the", "and", "or", "but", "not", "yes", "yeah", "no", "nope", "ok", "okay", "stop", "wait", "back",
        "open", "close", "click", "press", "type", "scroll", "pause", "play", "resume", "unpause", "home", "page",
        "tab", "window", "app", "screen", "video", "music", "file", "folder", "search", "find", "here", "there"
    };

    internal static bool IsPronounOrBlocked(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return true;
        string t = target.Trim().Trim('.', '!', '?', ',', '"', '\'');
        return t.Length == 0 || BlockedWords.Contains(t);
    }

    /// <summary>Compact rough English phonetic encoding for short spoken names/labels.</summary>
    internal static string Encode(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var parts = SplitWords(input);
        if (parts.Count == 0) return "";
        var sb = new System.Text.StringBuilder(input.Length + 4);
        for (int p = 0; p < parts.Count; p++)
        {
            string word = parts[p];
            string low = word.ToLowerInvariant();
            string coded;
            if (AllDigits(low))
            {
                var ds = new System.Text.StringBuilder(low.Length * 3);
                foreach (char ch in low) if (DigitNames.TryGetValue(ch, out string d)) ds.Append(d);
                coded = ds.ToString();
            }
            else if (IsSpelledOut(word))
            {
                var ls = new System.Text.StringBuilder(low.Length * 3);
                foreach (char ch in low) if (LetterNames.TryGetValue(ch, out string l)) ls.Append(l);
                coded = ls.ToString();
            }
            else
            {
                coded = EncodeWord(low);
            }
            for (int i = 0; i < coded.Length; i++)
            {
                char c = coded[i];
                if (sb.Length == 0 || sb[^1] != c) sb.Append(c);
            }
        }
        return sb.ToString();
    }

    static List<string> SplitWords(string s)
    {
        var list = new List<string>(4);
        int start = -1;
        char prev = ' ';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!(char.IsAsciiLetterOrDigit(c)))
            {
                if (start >= 0 && c is not '\'' and not '’')
                {
                    list.Add(s[start..i]);
                    start = -1;
                }
                prev = c;
                continue;
            }
            if (start < 0) start = i;
            else if ((char.IsUpper(c) && char.IsLower(prev)) || (char.IsDigit(c) != char.IsDigit(prev)))
            {
                list.Add(s[start..i]);
                start = i;
            }
            prev = c;
        }
        if (start >= 0) list.Add(s[start..]);
        return list;
    }

    static bool AllDigits(string s)
    {
        for (int i = 0; i < s.Length; i++) if (!char.IsAsciiDigit(s[i])) return false;
        return s.Length > 0;
    }

    static bool IsSpelledOut(string word)
    {
        if (word.Length == 1 && char.IsAsciiLetter(word[0])) return true;
        bool allUpper = word.Length >= 2 && word.Length <= 4;
        bool hasVowel = false;
        for (int i = 0; i < word.Length; i++)
        {
            char c = word[i];
            if (!char.IsAsciiLetter(c)) return false;
            if (!char.IsUpper(c)) allUpper = false;
            char l = char.ToLowerInvariant(c);
            if (l is 'a' or 'e' or 'i' or 'o' or 'u' or 'y') hasVowel = true;
        }
        return allUpper || (!hasVowel && word.Length <= 5);
    }

    static string EncodeWord(string w)
    {
        var sb = new System.Text.StringBuilder(w.Length);
        int n = w.Length;
        for (int i = 0; i < n;)
        {
            char c = w[i];
            char next = i + 1 < n ? w[i + 1] : '\0';
            char next2 = i + 2 < n ? w[i + 2] : '\0';
            // Silent leading digraphs
            if (i == 0 && ((c == 'k' && next == 'n') || (c == 'g' && next == 'n') || (c == 'w' && next == 'r') || (c == 'p' && next == 's')))
            { i += 1; continue; }
            if (i == 0 && c == 'x') { sb.Append('z'); i++; continue; }
            if (c == 't' && next == 'i' && next2 == 'o' && i + 3 < n && w[i + 3] == 'n') { sb.Append("S@n"); i += 4; continue; }
            if (c == 'p' && next == 'h') { sb.Append('f'); i += 2; continue; }
            if (c == 'c' && next == 'h') { sb.Append(next2 == 'r' ? 'k' : 'C'); i += 2; continue; }
            if (c == 's' && next == 'h') { sb.Append('S'); i += 2; continue; }
            if (c == 't' && next == 'h') { sb.Append('T'); i += 2; continue; }
            if (c == 'w' && next == 'h') { sb.Append(next2 == 'o' ? 'h' : 'w'); i += 2; continue; }
            if (c == 'c' && next == 'k') { sb.Append('k'); i += 2; continue; }
            if (c == 'q' && next == 'u') { sb.Append("kw"); i += 2; continue; }
            if (c == 'n' && next == 'g') { sb.Append('N'); i += 2; continue; }
            if (c == 'd' && next == 'g') { sb.Append('J'); i += 2; continue; }
            if (c == 'g' && next == 'h') { i += 2; continue; }
            if (c == 'e' && i == n - 1 && n > 2) { i++; continue; }
            switch (c)
            {
                case 'a': sb.Append('a'); break;
                case 'e': sb.Append('e'); break;
                case 'i': sb.Append('I'); break;
                case 'o': sb.Append('o'); break;
                case 'u': sb.Append('@'); break;
                case 'y': sb.Append(i == 0 ? 'y' : 'i'); break;
                case 'c': sb.Append(next is 'e' or 'i' or 'y' ? 's' : 'k'); break;
                case 'q': sb.Append('k'); break;
                case 'g': sb.Append(next is 'e' or 'i' or 'y' ? 'J' : 'g'); break;
                case 'j': sb.Append('J'); break;
                case 'x': sb.Append("ks"); break;
                case 'w': if (i + 1 < n && IsVowelLetter(next)) sb.Append('w'); break;
                case 'h': if (i == 0 || IsVowelLetter(next)) sb.Append('h'); break;
                default:
                    if (char.IsAsciiLetter(c)) sb.Append(c);
                    break;
            }
            i++;
        }
        return sb.ToString();
    }

    static bool IsVowelLetter(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y';
    static bool IsVowelSound(char c) => c is 'i' or 'I' or 'e' or 'A' or 'a' or 'o' or 'O' or 'u' or '@' or 'Y' or 'W' or 'Q';

    static double SoundWeight(char c) => c == '@' ? 0.3 : IsVowelSound(c) ? 0.5 : (c is 'h' or 'y' or 'w' ? 0.6 : 1.0);

    static double SwapCost(char a, char b)
    {
        if (a == b) return 0.0;
        if ((a == 'p' && b == 'b') || (a == 'b' && b == 'p') ||
            (a == 't' && b == 'd') || (a == 'd' && b == 't') ||
            (a == 'k' && b == 'g') || (a == 'g' && b == 'k') ||
            (a == 'f' && b == 'v') || (a == 'v' && b == 'f') ||
            (a == 's' && b == 'z') || (a == 'z' && b == 's') ||
            (a == 'S' && b == 'Z') || (a == 'Z' && b == 'S') ||
            (a == 'C' && b == 'J') || (a == 'J' && b == 'C')) return 0.25;
        if ((a == 'm' && b == 'n') || (a == 'n' && b == 'm') ||
            (a == 'n' && b == 'N') || (a == 'N' && b == 'n') ||
            (a == 'm' && b == 'N') || (a == 'N' && b == 'm')) return 0.4;
        if ((a == 'f' && b == 'w') || (a == 'w' && b == 'f') ||
            (a == 'v' && b == 'w') || (a == 'w' && b == 'v') ||
            (a == 'v' && b == 'b') || (a == 'b' && b == 'v') ||
            (a == 'C' && b == 'S') || (a == 'S' && b == 'C') ||
            (a == 'T' && b == 's') || (a == 's' && b == 'T') ||
            (a == 'T' && b == 't') || (a == 't' && b == 'T') ||
            (a == 'T' && b == 'd') || (a == 'd' && b == 'T')) return 0.45;
        if ((a == 'l' && b == 'r') || (a == 'r' && b == 'l')) return 0.7;
        bool va = IsVowelSound(a), vb = IsVowelSound(b);
        if (va && vb) return 0.2;
        if (va != vb) return 1.6;
        return 0.9;
    }

    static readonly Dictionary<string, int> NumberUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4,
        ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9
    };

    static readonly Dictionary<string, int> NumberTeens = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14,
        ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19
    };

    static readonly Dictionary<string, int> NumberTens = new(StringComparer.OrdinalIgnoreCase)
    {
        ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50,
        ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90
    };

    static bool IsPointWord(string w) =>
        w.Equals("point", StringComparison.OrdinalIgnoreCase) || w.Equals("dot", StringComparison.OrdinalIgnoreCase);

    static bool IsNumericToken(string w, out int val)
    {
        val = -1;
        if (string.IsNullOrEmpty(w)) return false;
        if (AllDigits(w)) return int.TryParse(w, out val);
        return NumberUnits.TryGetValue(w, out val) || NumberTeens.TryGetValue(w, out val) || NumberTens.TryGetValue(w, out val);
    }

    static bool IsDigitOrOh(string w, out string digit)
    {
        digit = "";
        if (w.Equals("oh", StringComparison.OrdinalIgnoreCase)) { digit = "0"; return true; }
        if (NumberUnits.TryGetValue(w, out int u)) { digit = u.ToString(); return true; }
        if (w.Length == 1 && char.IsAsciiDigit(w[0])) { digit = w; return true; }
        return false;
    }

    /// <summary>
    /// Converts spoken English numbers/decimals into digits (e.g. "fifty six" -> "56", "five point six" -> "5.6")
    /// so spoken versioned labels match on-screen numeric text without hardcoding names.
    /// </summary>
    internal static string NormalizeSpokenNumbers(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var tokens = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return "";
        var outToks = new List<string>(tokens.Length);
        for (int i = 0; i < tokens.Length; i++)
        {
            string raw = tokens[i];
            string clean = raw.Trim('.', ',', '!', '?', ':', ';', '"', '\'', '(', ')');
            if (clean.Length == 0) continue;

            if (NumberTens.TryGetValue(clean, out int tens))
            {
                if (i + 1 < tokens.Length)
                {
                    string nextClean = tokens[i + 1].Trim('.', ',', '!', '?', ':', ';', '"', '\'', '(', ')');
                    if (NumberUnits.TryGetValue(nextClean, out int unit))
                    {
                        outToks.Add((tens + unit).ToString());
                        i++;
                        continue;
                    }
                }
                outToks.Add(tens.ToString());
                continue;
            }
            if (NumberTeens.TryGetValue(clean, out int teen))
            {
                outToks.Add(teen.ToString());
                continue;
            }
            if (NumberUnits.TryGetValue(clean, out int num) || (AllDigits(clean) && int.TryParse(clean, out num)))
            {
                string head = AllDigits(clean) ? clean : num.ToString();
                if (i + 1 < tokens.Length && IsPointWord(tokens[i + 1].Trim('.', ',', '!', '?')))
                {
                    int j = i + 2;
                    var dec = new System.Text.StringBuilder(head).Append('.');
                    bool anyDec = false;
                    while (j < tokens.Length)
                    {
                        string dClean = tokens[j].Trim('.', ',', '!', '?', ':', ';', '"', '\'', '(', ')');
                        if (IsDigitOrOh(dClean, out string dg)) { dec.Append(dg); anyDec = true; j++; }
                        else if (!anyDec && AllDigits(dClean)) { dec.Append(dClean); anyDec = true; j++; break; }
                        else break;
                    }
                    if (anyDec)
                    {
                        outToks.Add(dec.ToString());
                        i = j - 1;
                        continue;
                    }
                }
                if (i + 2 < tokens.Length && tokens[i + 1].Trim('.', ',').Equals("hundred", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(head, out int hVal) && hVal >= 1 && hVal <= 9)
                {
                    int total = hVal * 100;
                    string after = tokens[i + 2].Trim('.', ',', '!', '?');
                    if (NumberTens.TryGetValue(after, out int t2))
                    {
                        total += t2;
                        i += 2;
                        if (i + 1 < tokens.Length && NumberUnits.TryGetValue(tokens[i + 1].Trim('.', ',', '!', '?'), out int u2))
                        { total += u2; i++; }
                        outToks.Add(total.ToString());
                        continue;
                    }
                    if (IsNumericToken(after, out int rem) && rem >= 0 && rem < 100)
                    { outToks.Add((total + rem).ToString()); i += 2; continue; }
                    outToks.Add(total.ToString());
                    i++;
                    continue;
                }
                if (i + 1 < tokens.Length && clean.Equals(head, StringComparison.Ordinal) == false &&
                    tokens[i + 1].Trim('.', ',').Equals("hundred", StringComparison.OrdinalIgnoreCase) && num is >= 1 and <= 9)
                {
                    outToks.Add((num * 100).ToString());
                    i++;
                    continue;
                }
                outToks.Add(head);
                continue;
            }
            if (clean.Equals("oh", StringComparison.OrdinalIgnoreCase) &&
                outToks.Count > 0 && outToks[^1].Length > 0 && char.IsAsciiDigit(outToks[^1][^1]))
            {
                outToks.Add("0");
                continue;
            }
            outToks.Add(clean);
        }
        return string.Join(' ', outToks);
    }

    static string ExtractDigitSignature(string normalized)
    {
        if (string.IsNullOrEmpty(normalized)) return "";
        var sb = new System.Text.StringBuilder(16);
        bool prevWasDigit = false;
        bool inGroup = false;
        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (char.IsAsciiDigit(c))
            {
                if (!prevWasDigit && inGroup) sb.Append('|');
                sb.Append(c);
                prevWasDigit = true;
                inGroup = true;
            }
            else if (c is '.' or '-' or '_' or ' ')
            {
                // Adjacent numeric pieces like "5.6" or "5 6" or "56" merge into one version signature ("56").
            }
            else
            {
                prevWasDigit = false;
            }
        }
        return sb.ToString();
    }

    static bool HasLeadingXConsonant(string compact) =>
        compact.Length >= 2 && compact[0] == 'x' && !IsVowelLetter(compact[1]);

    static string EncodeAltLeadingX(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var parts = SplitWords(input);
        if (parts.Count == 0) return "";
        bool changed = false;
        var sb = new System.Text.StringBuilder(input.Length + 6);
        for (int p = 0; p < parts.Count; p++)
        {
            string word = parts[p];
            string low = word.ToLowerInvariant();
            string coded;
            if (low.Length >= 2 && low[0] == 'x' && !IsVowelLetter(low[1]) && !AllDigits(low) && !IsSpelledOut(word))
            {
                coded = "eks" + EncodeWord(low[1..]);
                changed = true;
            }
            else if (AllDigits(low))
            {
                var ds = new System.Text.StringBuilder(low.Length * 3);
                foreach (char ch in low) if (DigitNames.TryGetValue(ch, out string d)) ds.Append(d);
                coded = ds.ToString();
            }
            else if (IsSpelledOut(word))
            {
                var ls = new System.Text.StringBuilder(low.Length * 3);
                foreach (char ch in low) if (LetterNames.TryGetValue(ch, out string l)) ls.Append(l);
                coded = ls.ToString();
            }
            else coded = EncodeWord(low);
            for (int i = 0; i < coded.Length; i++)
            {
                char c = coded[i];
                if (sb.Length == 0 || sb[^1] != c) sb.Append(c);
            }
        }
        return changed ? sb.ToString() : "";
    }

    internal static double Likeness(string heard, string candidate)
    {
        if (string.IsNullOrWhiteSpace(heard) || string.IsNullOrWhiteSpace(candidate)) return 0.0;
        string hNorm = NormalizeSpokenNumbers(heard);
        string cNorm = NormalizeSpokenNumbers(candidate);
        string hCompact = Compact(hNorm);
        string cCompact = Compact(cNorm);
        if (hCompact.Length == 0 || cCompact.Length == 0) return 0.0;
        if (hCompact == cCompact) return 1.0;

        string hDigits = ExtractDigitSignature(hNorm);
        string cDigits = ExtractDigitSignature(cNorm);
        double maxCap = 1.0;
        if (hDigits.Length > 0 && cDigits.Length > 0)
        {
            // Never snap one version/number onto another (e.g. "56" must not match "46").
            if (!string.Equals(hDigits, cDigits, StringComparison.Ordinal)) maxCap = 0.45;
        }
        else if (hDigits.Length > 0 || cDigits.Length > 0)
        {
            maxCap = 0.50;
        }

        double best = ScoreEncodedPair(Encode(hNorm), Encode(cNorm), hCompact, cCompact);
        string hAlt = HasLeadingXConsonant(hCompact) || hNorm.Contains(" x ", StringComparison.OrdinalIgnoreCase) || hNorm.StartsWith("x ", StringComparison.OrdinalIgnoreCase)
            ? EncodeAltLeadingX(hNorm) : "";
        string cAlt = HasLeadingXConsonant(cCompact) || cNorm.Contains(" x ", StringComparison.OrdinalIgnoreCase) || cNorm.StartsWith("x ", StringComparison.OrdinalIgnoreCase)
            ? EncodeAltLeadingX(cNorm) : "";
        if (hAlt.Length > 0 || cAlt.Length > 0)
        {
            string ha = hAlt.Length > 0 ? hAlt : Encode(hNorm);
            string ca = cAlt.Length > 0 ? cAlt : Encode(cNorm);
            best = Math.Max(best, ScoreEncodedPair(ha, ca, hCompact, cCompact));
        }
        return Math.Min(best, maxCap);
    }

    static double ScoreEncodedPair(string a, string b, string hCompact, string cCompact)
    {
        double sound = 0.0;
        if (a.Length > 0 && b.Length > 0)
        {
            double maxW = Math.Max(TotalWeight(a), TotalWeight(b));
            if (maxW > 0) sound = Math.Max(0.0, 1.0 - WeightedDistance(a, b) / maxW);
        }
        double spelling = LetterLikeness(hCompact, cCompact);
        return Math.Max(sound, (sound + spelling) * 0.5);
    }

    /// <summary>
    /// Scores a spoken target against either a whole label or any matching contiguous word span inside it.
    /// Useful for UIA labels like "Claude Opus 5.6 - Default" or "Install xworm".
    /// </summary>
    internal static double BestSpanLikeness(string heardNorm, string candidate)
    {
        if (string.IsNullOrWhiteSpace(heardNorm) || string.IsNullOrWhiteSpace(candidate)) return 0.0;
        double whole = Likeness(heardNorm, candidate);
        if (whole >= 0.96) return whole;
        string cNorm = NormalizeSpokenNumbers(candidate);
        string[] hWords = heardNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] cWords = cNorm.Split(new[] { ' ', '-', '_', '/', ':', '|', '(', ')', '[', ']', '·', '—', '–' }, StringSplitOptions.RemoveEmptyEntries);
        if (hWords.Length == 0 || cWords.Length == 0 || cWords.Length > 12) return whole;
        int minLen = Math.Max(1, hWords.Length - 1);
        int maxLen = Math.Min(cWords.Length, hWords.Length + 2);
        double best = whole;
        for (int i = 0; i < cWords.Length; i++)
        {
            for (int len = minLen; len <= maxLen && i + len <= cWords.Length; len++)
            {
                if (len == cWords.Length && i == 0) continue;
                string span = string.Join(' ', cWords, i, len);
                double sc = Likeness(heardNorm, span);
                if (sc > best) best = sc;
            }
        }
        return best;
    }

    static string Compact(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    static double TotalWeight(string s)
    {
        double sum = 0.0;
        for (int i = 0; i < s.Length; i++) sum += SoundWeight(s[i]);
        return sum;
    }

    static double WeightedDistance(string a, string b)
    {
        int m = a.Length, n = b.Length;
        var prev = new double[n + 1];
        var curr = new double[n + 1];
        for (int j = 1; j <= n; j++) prev[j] = prev[j - 1] + SoundWeight(b[j - 1]);
        for (int i = 1; i <= m; i++)
        {
            double wi = SoundWeight(a[i - 1]);
            curr[0] = prev[0] + wi;
            for (int j = 1; j <= n; j++)
            {
                double sub = prev[j - 1] + SwapCost(a[i - 1], b[j - 1]);
                double del = prev[j] + wi;
                double ins = curr[j - 1] + SoundWeight(b[j - 1]);
                curr[j] = Math.Min(sub, Math.Min(del, ins));
            }
            (prev, curr) = (curr, prev);
        }
        return prev[n];
    }

    static double LetterLikeness(string a, string b)
    {
        int m = a.Length, n = b.Length;
        int maxLen = Math.Max(m, n);
        if (maxLen == 0) return 0.0;
        var prev = new int[n + 1];
        var curr = new int[n + 1];
        for (int j = 0; j <= n; j++) prev[j] = j;
        for (int i = 1; i <= m; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= n; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(prev[j - 1] + cost, Math.Min(prev[j] + 1, curr[j - 1] + 1));
            }
            (prev, curr) = (curr, prev);
        }
        return 1.0 - (double)prev[n] / maxLen;
    }

    /// <summary>
    /// Returns the single clear phonetic winner among candidates (never guesses on ties or short pronouns).
    /// </summary>
    internal static bool TrySnapTarget(
        string heard,
        IEnumerable<string> candidates,
        out string best,
        double minScore = 0.72,
        double minLead = 0.08)
    {
        best = "";
        if (IsPronounOrBlocked(heard) || candidates == null) return false;
        string trimmed = heard.Trim();
        if (trimmed.Length < 2 || trimmed.Length > 72) return false;

        string bestCand = "";
        double bestScore = 0.0;
        double secondScore = 0.0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string c = raw.Trim();
            if (c.Length < 1 || c.Length > 72 || !seen.Add(c)) continue;
            double sc = Likeness(trimmed, c);
            if (sc > bestScore)
            {
                secondScore = bestScore;
                bestScore = sc;
                bestCand = c;
            }
            else if (sc > secondScore)
            {
                secondScore = sc;
            }
        }
        if (bestCand.Length == 0 || bestScore < minScore) return false;
        if (bestScore < 0.99 && bestScore - secondScore < minLead) return false;
        best = bestCand;
        return true;
    }
}
