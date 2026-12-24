#nullable enable
using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Lightning.Earlybird;

/// <summary>
/// A decoded word from Earlybird-29M along with its exact model probability
/// (product of its subword token probabilities).
/// </summary>
public sealed record EarlybirdWord(string Text, float Confidence);

/// <summary>
/// Shared transcript hygiene for Earlybird updates: whitespace/punctuation normalization, canonical
/// comparison keys for partial stability, and immediate n-gram repeat collapse for window overlap.
/// </summary>
internal static class EarlybirdTranscript
{
    private static readonly HashSet<string> AllowedSingleWordRepeats = new(StringComparer.OrdinalIgnoreCase)
    {
        "no", "nope", "wait", "go", "bye", "ha", "very", "really", "yes", "yeah", "ok", "okay",
        "again", "stop", "please", "so", "too", "right", "well", "now", "there", "one", "more",
    };

    internal static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        bool pendingSpace = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                bool attachesToPrevious = c is '.' or ',' or '!' or '?' or ';' or ':' or ')' or ']' or '}' || c == '\'' || c == '\u2019';
                if (!attachesToPrevious) sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(c);
        }

        return sb.ToString().Trim();
    }

    internal static string CanonicalKey(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        bool pendingSpace = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c))
            {
                if (pendingSpace && sb.Length > 0) sb.Append(' ');
                sb.Append(char.ToLowerInvariant(c));
                pendingSpace = false;
            }
            else if (c == '\'' || c == '\u2019')
            {
                continue;
            }
            else
            {
                pendingSpace = true;
            }
        }

        return sb.ToString();
    }

    internal static string CollapseImmediateRepeats(string? text)
    {
        string normalized = Normalize(text);
        if (normalized.Length == 0) return string.Empty;
        string[] raw = normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (raw.Length < 2) return normalized;
        var tokens = new List<string>(raw.Length);
        var keys = new List<string>(raw.Length);
        for (int idx = 0; idx < raw.Length; idx++)
        {
            string tok = raw[idx];
            string key = CanonicalKey(tok);
            if (key.Length == 0)
            {
                if (tokens.Count > 0) tokens[^1] += tok;
                continue;
            }

            tokens.Add(tok);
            keys.Add(key);
        }

        if (tokens.Count < 2) return Normalize(string.Join(" ", tokens));
        bool changed = true;
        while (changed)
        {
            changed = false;
            int count = keys.Count;
            int maxRun = Math.Min(12, count / 2);
            for (int n = maxRun; n >= 1 && !changed; n--)
            {
                for (int i = 0; i + n * 2 <= count; i++)
                {
                    bool same = true;
                    for (int k = 0; k < n; k++)
                    {
                        if (!string.Equals(keys[i + k], keys[i + n + k], StringComparison.Ordinal))
                        {
                            same = false;
                            break;
                        }
                    }

                    if (!same) continue;
                    if (n == 1 && AllowedSingleWordRepeats.Contains(keys[i])) continue;
                    tokens.RemoveRange(i + n, n);
                    keys.RemoveRange(i + n, n);
                    changed = true;
                    break;
                }
            }
        }

        return Normalize(string.Join(" ", tokens));
    }

    internal static IReadOnlyList<EarlybirdWord> DeduplicateWords(IReadOnlyList<EarlybirdWord> words)
    {
        if (words is null || words.Count == 0) return Array.Empty<EarlybirdWord>();
        var tokens = new List<EarlybirdWord>(words.Count);
        var keys = new List<string>(words.Count);
        for (int idx = 0; idx < words.Count; idx++)
        {
            EarlybirdWord word = words[idx];
            if (string.IsNullOrWhiteSpace(word.Text)) continue;
            string key = CanonicalKey(word.Text);
            if (key.Length == 0)
            {
                if (tokens.Count > 0)
                {
                    EarlybirdWord prev = tokens[^1];
                    tokens[^1] = new EarlybirdWord(prev.Text + word.Text, prev.Confidence);
                }
                continue;
            }

            tokens.Add(word);
            keys.Add(key);
        }

        if (tokens.Count < 2) return tokens;
        bool changed = true;
        while (changed)
        {
            changed = false;
            int count = keys.Count;
            int maxRun = Math.Min(12, count / 2);
            for (int n = maxRun; n >= 1 && !changed; n--)
            {
                for (int i = 0; i + n * 2 <= count; i++)
                {
                    bool same = true;
                    for (int k = 0; k < n; k++)
                    {
                        if (!string.Equals(keys[i + k], keys[i + n + k], StringComparison.Ordinal))
                        {
                            same = false;
                            break;
                        }
                    }

                    if (!same) continue;
                    if (n == 1 && AllowedSingleWordRepeats.Contains(keys[i])) continue;
                    for (int k = 0; k < n; k++)
                    {
                        EarlybirdWord first = tokens[i + k];
                        EarlybirdWord dup = tokens[i + n + k];
                        if (dup.Confidence > first.Confidence)
                            tokens[i + k] = new EarlybirdWord(first.Text, dup.Confidence);
                    }

                    tokens.RemoveRange(i + n, n);
                    keys.RemoveRange(i + n, n);
                    changed = true;
                    break;
                }
            }
        }

        return tokens;
    }

    internal static string JoinWords(IReadOnlyList<EarlybirdWord> words)
    {
        if (words is null || words.Count == 0) return string.Empty;
        var parts = new string[words.Count];
        for (int i = 0; i < words.Count; i++) parts[i] = words[i].Text;
        return Normalize(string.Join(" ", parts));
    }
}

/// <summary>
/// Snapshot emitted after each 80 ms (1,280-sample) incremental audio step or utterance finish.
/// </summary>
public sealed record EarlybirdUpdate(
    double Time,
    string Text,
    IReadOnlyList<EarlybirdWord> Words,
    IReadOnlyList<EarlybirdWord> Guess)
{
    /// <summary>
    /// Minimum word confidence across all words in this update (1.0 when empty).
    /// </summary>
    public float MinWordConfidence
    {
        get
        {
            if (Words.Count == 0)
            {
                return 1.0f;
            }

            float min = Words[0].Confidence;
            for (int i = 1; i < Words.Count; i++)
            {
                float c = Words[i].Confidence;
                if (c < min)
                {
                    min = c;
                }
            }

            return min;
        }
    }

    /// <summary>
    /// Returns only the command words, stripping any leading wake word (or custom phonetic wake
    /// variant when captured via wake word).
    /// </summary>
    public IReadOnlyList<EarlybirdWord> CommandWords(string wakeWord, bool capturedViaWakeWord)
    {
        if (Words.Count == 0)
        {
            return Array.Empty<EarlybirdWord>();
        }

        string safeWake = wakeWord ?? string.Empty;
        string[] wakeParts = safeWake.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string wakeTail = wakeParts.Length > 0 ? wakeParts[^1] : safeWake;

        int startIdx = 0;
        bool matchedWake = false;

        if (capturedViaWakeWord)
        {
            int wakeIdx = -1;
            for (int i = Words.Count - 1; i >= 0; i--)
            {
                string norm = TrimWhitespaceAndPunctuation(Words[i].Text.ToLowerInvariant());
                if (WakeWordMatcher.MatchesWakeToken(norm, wakeTail, true))
                {
                    wakeIdx = i;
                    break;
                }
            }

            if (wakeIdx >= 0)
            {
                matchedWake = true;
                int nextIdx = wakeIdx + 1;
                if (nextIdx < Words.Count)
                {
                    startIdx = nextIdx;
                }
            }
        }

        if (!matchedWake)
        {
            string norm = TrimWhitespaceAndPunctuation(Words[0].Text.ToLowerInvariant());
            if (WakeWordMatcher.MatchesWakeToken(norm, wakeTail, false) && Words.Count > 1)
            {
                startIdx = 1;
            }
        }

        var result = new List<EarlybirdWord>(Words.Count - startIdx);
        for (int i = startIdx; i < Words.Count; i++)
        {
            if (TrimWhitespaceAndPunctuation(Words[i].Text).Length > 0)
            {
                result.Add(Words[i]);
            }
        }

        return result;
    }

    /// <summary>
    /// Minimum confidence across only the command words (skipping any leading wake word so a
    /// lower-probability wake token does not needlessly trigger fallback refinement on a clear command).
    /// </summary>
    public float MinCommandWordConfidence(string wakeWord, bool capturedViaWakeWord)
    {
        IReadOnlyList<EarlybirdWord> meaningful = CommandWords(wakeWord, capturedViaWakeWord);
        if (meaningful.Count == 0)
        {
            return 1.0f;
        }

        float min = meaningful[0].Confidence;
        for (int i = 1; i < meaningful.Count; i++)
        {
            float c = meaningful[i].Confidence;
            if (c < min)
            {
                min = c;
            }
        }

        return min;
    }

    public bool Equals(EarlybirdUpdate? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return Time.Equals(other.Time)
            && string.Equals(Text, other.Text, StringComparison.Ordinal)
            && Words.SequenceEqual(other.Words)
            && Guess.SequenceEqual(other.Guess);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Time);
        hash.Add(Text, StringComparer.Ordinal);
        for (int i = 0; i < Words.Count; i++)
        {
            hash.Add(Words[i]);
        }

        for (int i = 0; i < Guess.Count; i++)
        {
            hash.Add(Guess[i]);
        }

        return hash.ToHashCode();
    }

    private static string TrimWhitespaceAndPunctuation(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        int start = 0;
        int end = value.Length - 1;
        while (start <= end && IsWhitespaceOrPunctuation(value[start]))
        {
            start++;
        }

        while (end >= start && IsWhitespaceOrPunctuation(value[end]))
        {
            end--;
        }

        return start > end ? string.Empty : value.Substring(start, end - start + 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWhitespaceOrPunctuation(char c) =>
        char.IsWhiteSpace(c) || char.IsPunctuation(c);
}

public enum EarlybirdErrorKind
{
    AssetsNotFound,
    InvalidSafetensors,
    MissingTensor,
    InvalidTokenizer,
}

/// <summary>
/// Exception thrown when loading Earlybird-29M assets, weights, or tokenizer fails.
/// </summary>
public sealed class EarlybirdException : Exception
{
    public EarlybirdErrorKind Kind { get; }

    public EarlybirdException(EarlybirdErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public EarlybirdException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = EarlybirdErrorKind.InvalidSafetensors;
    }

    public static EarlybirdException AssetsNotFound() =>
        new(EarlybirdErrorKind.AssetsNotFound, "Earlybird-29M assets not found in Resources/Earlybird.");

    public static EarlybirdException InvalidSafetensors(string detail, Exception? innerException = null) =>
        new(EarlybirdErrorKind.InvalidSafetensors, $"Invalid earlybird.safetensors: {detail}", innerException);

    public static EarlybirdException MissingTensor(string name) =>
        new(EarlybirdErrorKind.MissingTensor, $"Missing Earlybird tensor: {name}");

    public static EarlybirdException InvalidTokenizer(string detail, Exception? innerException = null) =>
        new(EarlybirdErrorKind.InvalidTokenizer, $"Invalid Earlybird tokenizer.json: {detail}", innerException);
}

/// <summary>
/// Pure C# SentencePiece BPE decoder matching Moonshine/Earlybird's tokenizer.
/// </summary>
public sealed class EarlybirdTokenizer
{
    private const char SentencePieceSpace = '\u2581'; // 'â–'

    private readonly string[] _idToToken;
    private readonly bool[] _isWordStart;

    public IReadOnlyList<string> IdToToken => _idToToken;
    public IReadOnlyList<bool> IsWordStart => _isWordStart;
    public int VocabSize { get; }

    public EarlybirdTokenizer(string tokenizerJsonPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(tokenizerJsonPath);

        JsonDocument doc;
        try
        {
            using FileStream fs = File.OpenRead(tokenizerJsonPath);
            doc = JsonDocument.Parse(fs);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw EarlybirdException.InvalidTokenizer(ex.Message, ex);
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("model", out JsonElement model)
                || model.ValueKind != JsonValueKind.Object
                || !model.TryGetProperty("vocab", out JsonElement vocab)
                || vocab.ValueKind != JsonValueKind.Object)
            {
                throw EarlybirdException.InvalidTokenizer("missing model.vocab dictionary");
            }

            int maxId = -1;
            foreach (JsonProperty prop in vocab.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number
                    && prop.Value.TryGetInt32(out int id)
                    && id > maxId)
                {
                    maxId = id;
                }
            }

            if (maxId < 2)
            {
                throw EarlybirdException.InvalidTokenizer("empty vocab");
            }

            var tokens = new string[maxId + 1];
            Array.Fill(tokens, string.Empty);
            var starts = new bool[maxId + 1];

            foreach (JsonProperty prop in vocab.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number
                    && prop.Value.TryGetInt32(out int id)
                    && id >= 0
                    && id <= maxId)
                {
                    string piece = prop.Name;
                    tokens[id] = piece;
                    starts[id] = piece.Length > 0 && piece[0] == SentencePieceSpace;
                }
            }

            _idToToken = tokens;
            _isWordStart = starts;
            VocabSize = maxId + 1;
        }
    }

    /// <summary>
    /// Initializer for unit testing without disk I/O.
    /// </summary>
    public EarlybirdTokenizer(IReadOnlyList<string> idToToken)
    {
        ArgumentNullException.ThrowIfNull(idToToken);

        int count = idToToken.Count;
        var tokens = new string[count];
        var starts = new bool[count];
        for (int i = 0; i < count; i++)
        {
            string piece = idToToken[i] ?? string.Empty;
            tokens[i] = piece;
            starts[i] = piece.Length > 0 && piece[0] == SentencePieceSpace;
        }

        _idToToken = tokens;
        _isWordStart = starts;
        VocabSize = count;
    }

    public static EarlybirdTokenizer Load(string tokenizerJsonPath) => new(tokenizerJsonPath);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsStart(int tokenId) =>
        (uint)tokenId < (uint)_isWordStart.Length && _isWordStart[tokenId];

    /// <summary>
    /// Alias for <see cref="DecodeTokens(ReadOnlySpan{int})"/>.
    /// </summary>
    public string Decode(ReadOnlySpan<int> tokenIds) => DecodeTokens(tokenIds);

    /// <summary>
    /// Alias for <see cref="DecodeTokens(IReadOnlyList{int})"/>.
    /// </summary>
    public string Decode(IReadOnlyList<int> tokenIds) => DecodeTokens(tokenIds);

    /// <summary>
    /// Decode Moonshine/Earlybird SentencePiece BPE token IDs: skips special IDs 0/1/2,
    /// replaces 'â–' with space, decodes &lt;0xHH&gt; UTF-8 byte fallback tokens, and trims outer whitespace.
    /// </summary>
    public string DecodeTokens(ReadOnlySpan<int> tokenIds)
    {
        if (tokenIds.IsEmpty)
        {
            return string.Empty;
        }

        string[] table = _idToToken;
        int initial = Math.Clamp(tokenIds.Length * 4, 64, 4096);
        byte[] rented = ArrayPool<byte>.Shared.Rent(initial);
        Span<char> chars = stackalloc char[256];
        int length = 0;

        try
        {
            for (int i = 0; i < tokenIds.Length; i++)
            {
                int id = tokenIds[i];
                if (id <= 2 || id >= table.Length)
                {
                    continue;
                }

                string piece = table[id];
                if (piece.Length == 0)
                {
                    continue;
                }

                if (piece.Length == 6
                    && piece[0] == '<'
                    && piece[1] == '0'
                    && piece[2] == 'x'
                    && piece[5] == '>'
                    && byte.TryParse(piece.AsSpan(3, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte byteVal))
                {
                    rented = EnsureDecodeCapacity(rented, length, length + 1);
                    rented[length++] = byteVal;
                    continue;
                }

                int maxBytes = Encoding.UTF8.GetMaxByteCount(piece.Length);
                rented = EnsureDecodeCapacity(rented, length, length + maxBytes);
                if (piece.Length <= chars.Length)
                {
                    int charCount = 0;
                    for (int c = 0; c < piece.Length; c++)
                    {
                        char ch = piece[c];
                        chars[charCount++] = ch == SentencePieceSpace ? ' ' : ch;
                    }

                    length += Encoding.UTF8.GetBytes(chars.Slice(0, charCount), rented.AsSpan(length));
                }
                else
                {
                    string replaced = piece.Replace(SentencePieceSpace, ' ');
                    length += Encoding.UTF8.GetBytes(replaced.AsSpan(), rented.AsSpan(length));
                }
            }

            if (length == 0)
            {
                return string.Empty;
            }

            return EarlybirdTranscript.Normalize(Encoding.UTF8.GetString(rented, 0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static byte[] EnsureDecodeCapacity(byte[] rented, int length, int required)
    {
        if (required <= rented.Length)
        {
            return rented;
        }

        int nextSize = Math.Max(required, Math.Max(256, rented.Length * 2));
        byte[] next = ArrayPool<byte>.Shared.Rent(nextSize);
        if (length > 0)
        {
            rented.AsSpan(0, length).CopyTo(next);
        }

        ArrayPool<byte>.Shared.Return(rented);
        return next;
    }

    /// <summary>
    /// Decode Moonshine/Earlybird SentencePiece BPE token IDs from a list.
    /// </summary>
    public string DecodeTokens(IReadOnlyList<int> tokenIds)
    {
        ArgumentNullException.ThrowIfNull(tokenIds);

        if (tokenIds.Count == 0)
        {
            return string.Empty;
        }

        if (tokenIds is int[] arr)
        {
            return DecodeTokens((ReadOnlySpan<int>)arr);
        }

        if (tokenIds is List<int> list)
        {
            return DecodeTokens((ReadOnlySpan<int>)CollectionsMarshal.AsSpan(list));
        }

        int[] copy = new int[tokenIds.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            copy[i] = tokenIds[i];
        }

        return DecodeTokens((ReadOnlySpan<int>)copy);
    }

    /// <summary>
    /// Group subword tokens into words using 'â–' word-start markers and multiply each word's
    /// constituent token probabilities into a single word confidence.
    /// </summary>
    public IReadOnlyList<EarlybirdWord> DecodeWordsWithConfidences(
        ReadOnlySpan<int> tokenIds,
        ReadOnlySpan<float> confidences)
    {
        if (tokenIds.IsEmpty)
        {
            return Array.Empty<EarlybirdWord>();
        }

        if (confidences.Length < tokenIds.Length)
        {
            throw new ArgumentException("Confidence span length must be at least tokenIds length.", nameof(confidences));
        }

        var result = new List<EarlybirdWord>();
        var wordIds = new List<int>(8);
        var wordProbs = new List<float>(8);

        void FlushWord()
        {
            if (wordIds.Count == 0) return;
            string word = DecodeTokens(wordIds);
            if (word.Length > 0)
            {
                float prod = 1.0f;
                for (int k = 0; k < wordProbs.Count; k++)
                {
                    float c = wordProbs[k];
                    if (!float.IsFinite(c)) c = 0.0f;
                    prod *= Math.Clamp(c, 0.0f, 1.0f);
                }

                result.Add(new EarlybirdWord(word, prod));
            }

            wordIds.Clear();
            wordProbs.Clear();
        }

        for (int i = 0; i < tokenIds.Length; i++)
        {
            int id = tokenIds[i];
            if (id <= 2 || id >= _idToToken.Length) continue;
            if (IsStart(id) && wordIds.Count > 0) FlushWord();
            wordIds.Add(id);
            float c = confidences[i];
            if (!float.IsFinite(c)) c = 0.0f;
            wordProbs.Add(Math.Clamp(c, 0.0f, 1.0f));
        }

        FlushWord();
        return result;
    }

    /// <summary>
    /// Group subword tokens into words with per-word confidence products.
    /// </summary>
    public IReadOnlyList<EarlybirdWord> DecodeWordsWithConfidences(
        IReadOnlyList<int> tokenIds,
        IReadOnlyList<float> confidences)
    {
        ArgumentNullException.ThrowIfNull(tokenIds);
        ArgumentNullException.ThrowIfNull(confidences);

        if (tokenIds.Count == 0)
        {
            return Array.Empty<EarlybirdWord>();
        }

        if (confidences.Count < tokenIds.Count)
        {
            throw new ArgumentException("Confidence list count must be at least tokenIds count.", nameof(confidences));
        }

        ReadOnlySpan<int> tokSpan = tokenIds switch
        {
            int[] a => a,
            List<int> l => CollectionsMarshal.AsSpan(l),
            _ => CopyToArray(tokenIds),
        };

        ReadOnlySpan<float> confSpan = confidences switch
        {
            float[] a => a,
            List<float> l => CollectionsMarshal.AsSpan(l),
            _ => CopyToArray(confidences),
        };

        return DecodeWordsWithConfidences(tokSpan, confSpan);
    }

    /// <summary>
    /// Encodes a short wake-word phrase into target SentencePiece BPE token IDs for lightweight
    /// dormant-only logit biasing. Matches lowercase, title-case, and original-case <c>â–word</c>
    /// greedy longest-prefix pieces, skipping special tokens (&lt;= 2), <c>&lt;0xHH&gt;</c> byte
    /// fallbacks, and single-character pieces.
    /// </summary>
    public int[] WakeBiasTokenIds(string phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase) || _idToToken.Length <= 3)
        {
            return Array.Empty<int>();
        }

        string trimmed = WakeWordMatcher.TrimWhitespaceAndPunctuation(phrase);
        if (trimmed.Length == 0)
        {
            return Array.Empty<int>();
        }

        string[] words = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var pieceToId = new Dictionary<string, int>(_idToToken.Length, StringComparer.Ordinal);
        for (int id = 3; id < _idToToken.Length; id++)
        {
            string piece = _idToToken[id];
            if (piece.Length == 0 || (piece.Length == 6 && piece.StartsWith("<0x", StringComparison.Ordinal) && piece[5] == '>'))
            {
                continue;
            }
            pieceToId.TryAdd(piece, id);
        }

        var seen = new HashSet<int>();
        var result = new List<int>();
        var forms = new List<string>(3);

        foreach (string word in words)
        {
            if (word.Length < 2) continue;
            string lower = word.ToLowerInvariant();
            string titled = char.ToUpperInvariant(lower[0]) + lower[1..];
            forms.Clear();
            forms.Add(SentencePieceSpace + lower);
            if (!string.Equals(titled, lower, StringComparison.Ordinal))
            {
                forms.Add(SentencePieceSpace + titled);
            }
            if (!string.Equals(word, lower, StringComparison.Ordinal) && !string.Equals(word, titled, StringComparison.Ordinal))
            {
                forms.Add(SentencePieceSpace + word);
            }

            foreach (string form in forms)
            {
                int idx = 0;
                while (idx < form.Length)
                {
                    int remaining = form.Length - idx;
                    int maxLen = Math.Min(remaining, 24);
                    int matchedId = -1;
                    int matchedLen = 0;
                    for (int len = maxLen; len >= 1; len--)
                    {
                        if (pieceToId.TryGetValue(form.Substring(idx, len), out int id))
                        {
                            matchedId = id;
                            matchedLen = len;
                            break;
                        }
                    }
                    if (matchedId >= 0)
                    {
                        string stripped = _idToToken[matchedId].Replace("\u2581", string.Empty, StringComparison.Ordinal);
                        if (stripped.Length >= 2 && seen.Add(matchedId))
                        {
                            result.Add(matchedId);
                        }
                        idx += matchedLen;
                    }
                    else
                    {
                        idx++;
                    }
                }
            }
        }

        return result.Count == 0 ? Array.Empty<int>() : result.ToArray();
    }

    private static T[] CopyToArray<T>(IReadOnlyList<T> source)
    {
        var arr = new T[source.Count];
        for (int i = 0; i < arr.Length; i++)
        {
            arr[i] = source[i];
        }

        return arr;
    }
}

/// <summary>
/// Configuration parsed from Earlybird-29M <c>config.json</c> with exact Swift reference defaults.
/// </summary>
public sealed class EarlybirdConfig
{
    public int SampleRate { get; init; } = 16_000;
    public int StepSamples { get; init; } = 1_280; // 80 ms
    public int FrameLen { get; init; } = 80;       // 5 ms
    public int HiddenSize { get; init; } = 320;
    public int IntermediateSize { get; init; } = 1_280;
    public int NumEncoderLayers { get; init; } = 6;
    public int NumDecoderLayers { get; init; } = 6;
    public int NumHeads { get; init; } = 8;
    public int HeadDim { get; init; } = 40;
    public double PartialRotaryFactor { get; init; } = 0.8;
    public int RotaryDim { get; init; } = 32;      // 0.8 * 40
    public int BosTokenId { get; init; } = 1;
    public int EosTokenId { get; init; } = 2;
    public int PadTokenId { get; init; } = 0;
    public int VocabSize { get; init; } = 19_007;
    public int MaxPositionEmbeddings { get; init; } = 4_096;
    public int MaxPosEmb { get; init; } = 1_024;
    public double RopeTheta { get; init; } = 10_000.0;
    public int[] EncoderBack { get; init; } = [16, 16, 16, 16, 16, 16];
    public int[] EncoderAhead { get; init; } = [3, 3, 0, 0, 3, 3];

    public static EarlybirdConfig Default => new();

    /// <summary>
    /// Load <c>config.json</c>, applying defaults for any omitted fields.
    /// </summary>
    public static EarlybirdConfig Load(string configJsonPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(configJsonPath);
        using FileStream fs = File.OpenRead(configJsonPath);
        using JsonDocument doc = JsonDocument.Parse(fs);
        return Parse(doc.RootElement);
    }

    /// <summary>
    /// Load <c>config.json</c> if present and valid; otherwise return exact defaults (matching Swift's <c>try?</c>).
    /// </summary>
    public static EarlybirdConfig LoadOrDefault(string configJsonPath)
    {
        if (string.IsNullOrWhiteSpace(configJsonPath) || !File.Exists(configJsonPath))
        {
            return Default;
        }

        try
        {
            return Load(configJsonPath);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return Default;
        }
    }

    private static EarlybirdConfig Parse(JsonElement root)
    {
        var defaults = Default;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return defaults;
        }

        int sampleRate = defaults.SampleRate;
        int hiddenSize = TryGetInt(root, "hidden_size", defaults.HiddenSize);
        int intermediateSize = TryGetInt(root, "intermediate_size", defaults.IntermediateSize);
        int numEncLayers = defaults.NumEncoderLayers;
        int numDecLayers = TryGetInt(root, "num_hidden_layers", defaults.NumDecoderLayers);
        int numHeads = TryGetInt(root, "num_attention_heads", defaults.NumHeads);
        int headDim = TryGetInt(root, "head_dim", defaults.HeadDim);
        int bos = TryGetInt(root, "bos_token_id", defaults.BosTokenId);
        int eos = TryGetInt(root, "eos_token_id", defaults.EosTokenId);
        int pad = TryGetInt(root, "pad_token_id", defaults.PadTokenId);
        int vocabSize = TryGetInt(root, "vocab_size", defaults.VocabSize);
        int maxPos = TryGetInt(root, "max_position_embeddings", defaults.MaxPositionEmbeddings);
        double ropeTheta = defaults.RopeTheta;
        double partialRotary = defaults.PartialRotaryFactor;
        int[] back = (int[])defaults.EncoderBack.Clone();
        int[] ahead = (int[])defaults.EncoderAhead.Clone();

        if (root.TryGetProperty("encoder_config", out JsonElement encCfg) && encCfg.ValueKind == JsonValueKind.Object)
        {
            sampleRate = TryGetInt(encCfg, "sample_rate", sampleRate);
            numEncLayers = TryGetInt(encCfg, "num_hidden_layers", numEncLayers);

            if (encCfg.TryGetProperty("sliding_windows", out JsonElement windows)
                && windows.ValueKind == JsonValueKind.Array
                && windows.GetArrayLength() == 6)
            {
                var parsedBack = new int[6];
                var parsedAhead = new int[6];
                bool valid = true;
                int idx = 0;
                foreach (JsonElement w in windows.EnumerateArray())
                {
                    if (w.ValueKind != JsonValueKind.Array)
                    {
                        valid = false;
                        break;
                    }

                    int len = w.GetArrayLength();
                    int b = len > 0 && w[0].TryGetInt32(out int bv) ? bv : 16;
                    int aRaw = len > 1 && w[1].TryGetInt32(out int av) ? av : 0;
                    parsedBack[idx] = b;
                    parsedAhead[idx] = Math.Max(0, aRaw - 1);
                    idx++;
                }

                if (valid)
                {
                    back = parsedBack;
                    ahead = parsedAhead;
                }
            }
        }

        if (root.TryGetProperty("rope_parameters", out JsonElement ropeCfg) && ropeCfg.ValueKind == JsonValueKind.Object)
        {
            if (ropeCfg.TryGetProperty("rope_theta", out JsonElement thetaEl)
                && thetaEl.ValueKind == JsonValueKind.Number
                && thetaEl.TryGetDouble(out double theta))
            {
                ropeTheta = theta;
            }

            if (ropeCfg.TryGetProperty("partial_rotary_factor", out JsonElement prEl)
                && prEl.ValueKind == JsonValueKind.Number
                && prEl.TryGetDouble(out double pr)
                && pr > 0.0
                && pr <= 1.0)
            {
                partialRotary = pr;
            }
        }

        int rotaryDim = (int)Math.Round(headDim * partialRotary, MidpointRounding.AwayFromZero);
        if (rotaryDim <= 0 || (rotaryDim & 1) != 0)
        {
            rotaryDim = defaults.RotaryDim;
        }

        return new EarlybirdConfig
        {
            SampleRate = sampleRate,
            StepSamples = defaults.StepSamples,
            FrameLen = defaults.FrameLen,
            HiddenSize = hiddenSize,
            IntermediateSize = intermediateSize,
            NumEncoderLayers = numEncLayers,
            NumDecoderLayers = numDecLayers,
            NumHeads = numHeads,
            HeadDim = headDim,
            PartialRotaryFactor = partialRotary,
            RotaryDim = rotaryDim,
            BosTokenId = bos,
            EosTokenId = eos,
            PadTokenId = pad,
            VocabSize = vocabSize,
            MaxPositionEmbeddings = maxPos,
            MaxPosEmb = defaults.MaxPosEmb,
            RopeTheta = ropeTheta,
            EncoderBack = back,
            EncoderAhead = ahead,
        };
    }

    private static int TryGetInt(JsonElement obj, string name, int fallback)
    {
        if (obj.TryGetProperty(name, out JsonElement el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt32(out int value))
        {
            return value;
        }

        return fallback;
    }
}
