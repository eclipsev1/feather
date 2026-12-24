// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Networking/StreamingSayScanner.cs & Brain/LiveSayStreamGate.cs).
using System.Diagnostics;
using System.Text;

namespace Lightning;

/// <summary>
/// Incremental JSON state-machine scanner streaming decoded deltas strictly from a top-level
/// "say": "..." string property (brace depth 1, outside arrays/nested objects).
/// Nested decoy "say" keys are ignored; split UTF-16 surrogate pairs are buffered across deltas.
/// </summary>
internal sealed class StreamingSayScanner
{
    public const int MaxSayChars = 256 * 1024;
    enum Phase { Scanning, ReadingTopLevelKey, AwaitingColon, AwaitingValue, ReadingSayString, ReadingSayEscape, ReadingSayUnicode, Finished }

    Phase phase = Phase.Scanning;
    int braceDepth, bracketDepth, unicodeDigitsRead, unicodeValue, emittedChars;
    bool expectingTopLevelKey, inString, escaped;
    readonly char[] keyBuf = new char[8];
    int keyLen;
    char? pendingHighSurrogate;
    int generation;

    internal bool IsFinished => phase == Phase.Finished;
    internal int EmittedChars => emittedChars;
    internal bool Malformed { get; private set; }

    internal void Reset()
    {
        generation++;
        phase = Phase.Scanning;
        braceDepth = bracketDepth = unicodeDigitsRead = unicodeValue = emittedChars = 0;
        expectingTopLevelKey = inString = escaped = false;
        keyLen = 0;
        pendingHighSurrogate = null;
        Malformed = false;
    }

    internal string Feed(string delta)
    {
        if (string.IsNullOrEmpty(delta) || phase == Phase.Finished || Malformed) return "";
        StringBuilder output = null;
        int gen = generation;

        void EmitChar(char c)
        {
            if (emittedChars >= MaxSayChars) { pendingHighSurrogate = null; phase = Phase.Finished; return; }
            if (pendingHighSurrogate is { } hi)
            {
                pendingHighSurrogate = null;
                if (char.IsLowSurrogate(c))
                {
                    if (emittedChars + 2 > MaxSayChars) { phase = Phase.Finished; return; }
                    output ??= new StringBuilder(delta.Length);
                    output.Append(hi).Append(c);
                    emittedChars += 2;
                    return;
                }
                output ??= new StringBuilder(delta.Length);
                output.Append('\uFFFD');
                emittedChars++;
                if (emittedChars >= MaxSayChars) { phase = Phase.Finished; return; }
            }
            if (char.IsHighSurrogate(c)) { pendingHighSurrogate = c; return; }
            output ??= new StringBuilder(delta.Length);
            output.Append(char.IsLowSurrogate(c) ? '\uFFFD' : c);
            emittedChars++;
        }

        void FlushPendingSurrogate()
        {
            if (pendingHighSurrogate != null && emittedChars < MaxSayChars)
            {
                output ??= new StringBuilder(4);
                output.Append('\uFFFD');
                emittedChars++;
            }
            pendingHighSurrogate = null;
        }

        int i = 0, len = delta.Length;
        while (i < len && phase != Phase.Finished)
        {
            switch (phase)
            {
                case Phase.Scanning:
                {
                    while (i < len && phase == Phase.Scanning)
                    {
                        char ch = delta[i++];
                        ProcessScanning(ch);
                    }
                    break;
                }
                case Phase.ReadingTopLevelKey:
                {
                    while (i < len)
                    {
                        char ch = delta[i++];
                        if (escaped)
                        {
                            if (keyLen < keyBuf.Length) keyBuf[keyLen++] = ch; else keyLen = keyBuf.Length + 1;
                            escaped = false;
                        }
                        else if (ch == '\\') escaped = true;
                        else if (ch == '"')
                        {
                            bool isSay = keyLen == 3 && keyBuf[0] == 's' && keyBuf[1] == 'a' && keyBuf[2] == 'y';
                            expectingTopLevelKey = false;
                            keyLen = 0;
                            phase = isSay ? Phase.AwaitingColon : Phase.Scanning;
                            break;
                        }
                        else if (keyLen < keyBuf.Length) keyBuf[keyLen++] = ch;
                        else keyLen = keyBuf.Length + 1;
                    }
                    break;
                }
                case Phase.AwaitingColon:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (char.IsWhiteSpace(ch)) break;
                    if (ch == ':') phase = Phase.AwaitingValue;
                    else { Malformed = true; phase = Phase.Scanning; ProcessScanning(ch); }
                    break;
                }
                case Phase.AwaitingValue:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (char.IsWhiteSpace(ch)) break;
                    if (ch == '"') phase = Phase.ReadingSayString;
                    else { Malformed = true; phase = Phase.Scanning; ProcessScanning(ch); }
                    break;
                }
                case Phase.ReadingSayString:
                {
                    if (pendingHighSurrogate == null && emittedChars < MaxSayChars)
                    {
                        int remaining = MaxSayChars - emittedChars;
                        int scanEnd = i + remaining;
                        if (scanEnd > len) scanEnd = len;
                        int start = i;
                        int j = i;
                        while (j < scanEnd)
                        {
                            char c = delta[j];
                            if (c == '\\' || c == '"' || char.IsSurrogate(c)) break;
                            j++;
                        }
                        if (j > start)
                        {
                            output ??= new StringBuilder(len);
                            output.Append(delta.AsSpan(start, j - start));
                            emittedChars += j - start;
                            i = j;
                            if (i >= len) break;
                        }
                    }
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (ch == '\\') phase = Phase.ReadingSayEscape;
                    else if (ch == '"') { FlushPendingSurrogate(); phase = Phase.Finished; }
                    else EmitChar(ch);
                    break;
                }
                case Phase.ReadingSayEscape:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (ch == 'u') { unicodeDigitsRead = 0; unicodeValue = 0; phase = Phase.ReadingSayUnicode; }
                    else
                    {
                        char decoded = ch switch
                        {
                            '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => ch,
                        };
                        phase = Phase.ReadingSayString;
                        EmitChar(decoded);
                    }
                    break;
                }
                case Phase.ReadingSayUnicode:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    int hex = ch switch
                    {
                        >= '0' and <= '9' => ch - '0',
                        >= 'a' and <= 'f' => ch - 'a' + 10,
                        >= 'A' and <= 'F' => ch - 'A' + 10,
                        _ => -1,
                    };
                    if (hex < 0) { Malformed = true; FlushPendingSurrogate(); phase = Phase.Finished; break; }
                    unicodeValue = (unicodeValue << 4) | hex;
                    if (++unicodeDigitsRead == 4) { phase = Phase.ReadingSayString; EmitChar((char)unicodeValue); }
                    break;
                }
            }
            if (generation != gen) return output is { Length: > 0 } ? output.ToString() : "";
        }
        return output is { Length: > 0 } ? output.ToString() : "";
    }

    void ProcessScanning(char ch)
    {
        if (inString)
        {
            if (escaped) escaped = false;
            else if (ch == '\\') escaped = true;
            else if (ch == '"') inString = false;
            return;
        }
        switch (ch)
        {
            case '{': braceDepth++; if (braceDepth == 1 && bracketDepth == 0) expectingTopLevelKey = true; break;
            case '}': if (braceDepth > 0) braceDepth--; if (braceDepth == 0 && bracketDepth == 0) expectingTopLevelKey = false; break;
            case '[': bracketDepth++; break;
            case ']': if (bracketDepth > 0) bracketDepth--; break;
            case ',': if (braceDepth == 1 && bracketDepth == 0) expectingTopLevelKey = true; break;
            case ':': if (braceDepth == 1 && bracketDepth == 0) expectingTopLevelKey = false; break;
            case '"':
                if (braceDepth == 1 && bracketDepth == 0 && expectingTopLevelKey) { keyLen = 0; escaped = false; phase = Phase.ReadingTopLevelKey; }
                else { inString = true; escaped = false; }
                break;
        }
    }
}

/// <summary>Anti-flicker 35 ms throttle for streamed "say" deltas; holds back tiny ack prefixes.</summary>
internal sealed class LiveSayStreamGate(bool initiallyAllowed = true)
{
    const long MinEmitIntervalMs = 35;
    static readonly string[] AckPrefixes = ["ok", "okay", "sure", "got it", "done", "alright", "on it"];
    readonly object gate = new();
    readonly StringBuilder buffer = new();
    bool blocked = !initiallyAllowed, published;
    int emittedLength;
    long lastEmitTimestamp;

    /// <summary>Stops further streaming and drops any partial text so a malformed abort never re-shows stale board text.</summary>
    internal void Block()
    {
        lock (gate)
        {
            blocked = true;
            published = false;
            buffer.Clear();
            emittedLength = 0;
            lastEmitTimestamp = 0;
        }
    }
    internal void Reset() => Block();
    internal bool DidPublish { get { lock (gate) return published; } }
    internal string CurrentText { get { lock (gate) return buffer.ToString(); } }

    internal static bool ShouldPublish(string text)
    {
        string t = (text ?? "").Trim();
        if (t.Length < 10) return false;
        string low = t.TrimEnd('.', '!', ',', ' ').ToLowerInvariant();
        for (int i = 0; i < AckPrefixes.Length; i++)
            if (string.Equals(low, AckPrefixes[i], StringComparison.Ordinal)) return false;
        return t.Length >= 16 || (t.IndexOf(' ') >= 0 && t.Length >= 10);
    }

    internal string Append(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return null;
        long now = Stopwatch.GetTimestamp();
        lock (gate)
        {
            if (blocked) return null;
            buffer.Append(delta);
            if (!published)
            {
                string snapshot = buffer.ToString();
                if (!ShouldPublish(snapshot)) return null;
                published = true;
                lastEmitTimestamp = now;
                emittedLength = buffer.Length;
                return snapshot;
            }
            if (Stopwatch.GetElapsedTime(lastEmitTimestamp, now).TotalMilliseconds < MinEmitIntervalMs) return null;
            lastEmitTimestamp = now;
            emittedLength = buffer.Length;
            return buffer.ToString();
        }
    }

    /// <summary>Returns the full current snapshot when characters arrived since the last emitted one so a final delta inside the throttle window is not dropped.</summary>
    internal string Flush()
    {
        lock (gate)
        {
            if (blocked || buffer.Length <= emittedLength) return null;
            emittedLength = buffer.Length;
            return buffer.ToString();
        }
    }
}

/// <summary>
/// FlashCUA-inspired streaming JSON scanner that emits decoded characters from the first
/// step's "text":"..." property strictly when "action":"type" is seen on that same step.
/// </summary>
internal sealed class StreamingTypeScanner
{
    const int MaxTypeChars = 32 * 1024;
    enum Phase
    {
        RootScan, RootKey, StepsColon, StepsValue, StepsArrayWaitObj,
        StepScan, StepKey, StepKeyColon, StepKeyValue,
        ActionString, ActionEscape, ActionUnicode,
        TextString, TextEscape, TextUnicode,
        Finished
    }

    Phase phase = Phase.RootScan;
    int braceDepth, bracketDepth, stepBraceDepth, stepBracketDepth;
    bool expectingKey, inStr, esc;
    bool actionConfirmed, textStarted, textClosed;
    readonly char[] keyBuf = new char[12];
    int keyLen;
    readonly char[] valBuf = new char[12];
    int valLen;
    readonly StringBuilder pendingText = new(64);
    int hexLeft, hexVal;
    char? pendingHighSurrogate;
    int generation;

    internal bool Finished => phase == Phase.Finished;
    internal int EmittedChars { get; private set; }
    internal bool Malformed { get; private set; }

    internal void Reset()
    {
        generation++;
        phase = Phase.RootScan;
        braceDepth = bracketDepth = stepBraceDepth = stepBracketDepth = 0;
        expectingKey = inStr = esc = false;
        actionConfirmed = textStarted = textClosed = false;
        keyLen = valLen = 0;
        pendingText.Clear();
        hexLeft = hexVal = 0;
        pendingHighSurrogate = null;
        EmittedChars = 0;
        Malformed = false;
    }

    internal string Feed(string delta)
    {
        if (phase == Phase.Finished || Malformed || string.IsNullOrEmpty(delta)) return "";
        StringBuilder outBuf = null;
        int gen = generation;

        void EmitTextChar(char c)
        {
            if (EmittedChars + pendingText.Length >= MaxTypeChars) { pendingHighSurrogate = null; phase = Phase.Finished; return; }
            void AppendTarget(char ch)
            {
                if (actionConfirmed)
                {
                    outBuf ??= new StringBuilder(delta.Length);
                    outBuf.Append(ch);
                    EmittedChars++;
                }
                else
                {
                    pendingText.Append(ch);
                }
            }
            if (pendingHighSurrogate is { } hi)
            {
                pendingHighSurrogate = null;
                if (char.IsLowSurrogate(c))
                {
                    if (EmittedChars + pendingText.Length + 2 > MaxTypeChars) { phase = Phase.Finished; return; }
                    AppendTarget(hi);
                    AppendTarget(c);
                    return;
                }
                AppendTarget('\uFFFD');
                if (EmittedChars + pendingText.Length >= MaxTypeChars) { phase = Phase.Finished; return; }
            }
            if (char.IsHighSurrogate(c)) { pendingHighSurrogate = c; return; }
            AppendTarget(char.IsLowSurrogate(c) ? '\uFFFD' : c);
        }

        void FlushPendingSurrogate()
        {
            if (pendingHighSurrogate != null && EmittedChars + pendingText.Length < MaxTypeChars)
            {
                if (actionConfirmed)
                {
                    outBuf ??= new StringBuilder(4);
                    outBuf.Append('\uFFFD');
                    EmittedChars++;
                }
                else pendingText.Append('\uFFFD');
            }
            pendingHighSurrogate = null;
        }

        void FlushPendingText()
        {
            if (pendingText.Length == 0) return;
            outBuf ??= new StringBuilder(pendingText.Length + delta.Length);
            outBuf.Append(pendingText);
            EmittedChars += pendingText.Length;
            pendingText.Clear();
        }

        bool IsKey(string target)
        {
            if (keyLen != target.Length) return false;
            for (int k = 0; k < target.Length; k++)
                if (keyBuf[k] != target[k]) return false;
            return true;
        }

        int i = 0, len = delta.Length;
        while (i < len && phase != Phase.Finished)
        {
            switch (phase)
            {
                case Phase.RootScan:
                {
                    while (i < len && phase == Phase.RootScan)
                    {
                        char ch = delta[i++];
                        ProcessRootScan(ch);
                    }
                    break;
                }
                case Phase.RootKey:
                {
                    while (i < len)
                    {
                        char ch = delta[i++];
                        if (esc) { if (keyLen < keyBuf.Length) keyBuf[keyLen++] = ch; else keyLen = keyBuf.Length + 1; esc = false; }
                        else if (ch == '\\') esc = true;
                        else if (ch == '"')
                        {
                            expectingKey = false;
                            bool isSteps = IsKey("steps");
                            keyLen = 0;
                            phase = isSteps ? Phase.StepsColon : Phase.RootScan;
                            break;
                        }
                        else if (keyLen < keyBuf.Length) keyBuf[keyLen++] = ch;
                        else keyLen = keyBuf.Length + 1;
                    }
                    break;
                }
                case Phase.StepsColon:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (char.IsWhiteSpace(ch)) break;
                    if (ch == ':') phase = Phase.StepsValue;
                    else { Malformed = true; phase = Phase.RootScan; ProcessRootScan(ch); }
                    break;
                }
                case Phase.StepsValue:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (char.IsWhiteSpace(ch)) break;
                    if (ch == '[') { bracketDepth++; phase = Phase.StepsArrayWaitObj; }
                    else { Malformed = true; phase = Phase.RootScan; ProcessRootScan(ch); }
                    break;
                }
                case Phase.StepsArrayWaitObj:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (char.IsWhiteSpace(ch)) break;
                    if (ch == '{') { braceDepth++; stepBraceDepth = 1; stepBracketDepth = 0; expectingKey = true; inStr = esc = false; phase = Phase.StepScan; }
                    else { Malformed = true; phase = Phase.Finished; }
                    break;
                }
                case Phase.StepScan:
                {
                    while (i < len && phase == Phase.StepScan)
                    {
                        char ch = delta[i++];
                        ProcessStepScan(ch);
                    }
                    break;
                }
                case Phase.StepKey:
                {
                    while (i < len)
                    {
                        char ch = delta[i++];
                        if (esc) { if (keyLen < keyBuf.Length) keyBuf[keyLen++] = ch; else keyLen = keyBuf.Length + 1; esc = false; }
                        else if (ch == '\\') esc = true;
                        else if (ch == '"')
                        {
                            expectingKey = false;
                            bool relevant = IsKey("action") || (!textStarted && !textClosed && IsKey("text"));
                            phase = relevant ? Phase.StepKeyColon : Phase.StepScan;
                            break;
                        }
                        else if (keyLen < keyBuf.Length) keyBuf[keyLen++] = ch;
                        else keyLen = keyBuf.Length + 1;
                    }
                    break;
                }
                case Phase.StepKeyColon:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (char.IsWhiteSpace(ch)) break;
                    if (ch == ':') phase = Phase.StepKeyValue;
                    else { Malformed = true; phase = Phase.StepScan; ProcessStepScan(ch); }
                    break;
                }
                case Phase.StepKeyValue:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (char.IsWhiteSpace(ch)) break;
                    if (ch != '"')
                    {
                        if (IsKey("action")) { Malformed = true; phase = Phase.Finished; }
                        else { phase = Phase.StepScan; ProcessStepScan(ch); }
                    }
                    else if (IsKey("action")) { valLen = 0; phase = Phase.ActionString; }
                    else { textStarted = true; phase = Phase.TextString; }
                    break;
                }
                case Phase.ActionString:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (ch == '\\') phase = Phase.ActionEscape;
                    else if (ch == '"')
                    {
                        if (valLen == 4 && AsciiLower(valBuf[0]) == 't' && AsciiLower(valBuf[1]) == 'y' &&
                            AsciiLower(valBuf[2]) == 'p' && AsciiLower(valBuf[3]) == 'e')
                        {
                            actionConfirmed = true;
                            FlushPendingText();
                            phase = textClosed ? Phase.Finished : Phase.StepScan;
                        }
                        else
                        {
                            pendingText.Clear();
                            phase = Phase.Finished;
                        }
                    }
                    else if (valLen < valBuf.Length) valBuf[valLen++] = ch;
                    else valLen = valBuf.Length + 1;
                    break;
                }
                case Phase.ActionEscape:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (ch == 'u') { hexLeft = 4; hexVal = 0; phase = Phase.ActionUnicode; }
                    else { if (valLen < valBuf.Length) valBuf[valLen++] = ch; else valLen = valBuf.Length + 1; phase = Phase.ActionString; }
                    break;
                }
                case Phase.ActionUnicode:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    int ah = HexDigit(ch);
                    if (ah < 0) { Malformed = true; phase = Phase.Finished; break; }
                    hexVal = (hexVal << 4) | ah;
                    if (--hexLeft == 0)
                    {
                        if (valLen < valBuf.Length) valBuf[valLen++] = (char)hexVal; else valLen = valBuf.Length + 1;
                        phase = Phase.ActionString;
                    }
                    break;
                }
                case Phase.TextString:
                {
                    if (pendingHighSurrogate == null && EmittedChars + pendingText.Length < MaxTypeChars)
                    {
                        int remaining = MaxTypeChars - EmittedChars - pendingText.Length;
                        int scanEnd = i + remaining;
                        if (scanEnd > len) scanEnd = len;
                        int start = i;
                        int j = i;
                        while (j < scanEnd)
                        {
                            char c = delta[j];
                            if (c == '\\' || c == '"' || char.IsSurrogate(c)) break;
                            j++;
                        }
                        if (j > start)
                        {
                            if (actionConfirmed)
                            {
                                outBuf ??= new StringBuilder(len);
                                outBuf.Append(delta.AsSpan(start, j - start));
                                EmittedChars += j - start;
                            }
                            else
                            {
                                pendingText.Append(delta.AsSpan(start, j - start));
                            }
                            i = j;
                            if (i >= len) break;
                        }
                    }
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (ch == '\\') phase = Phase.TextEscape;
                    else if (ch == '"')
                    {
                        FlushPendingSurrogate();
                        textClosed = true;
                        phase = actionConfirmed ? Phase.Finished : Phase.StepScan;
                    }
                    else EmitTextChar(ch);
                    break;
                }
                case Phase.TextEscape:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    if (ch == 'u') { hexLeft = 4; hexVal = 0; phase = Phase.TextUnicode; }
                    else
                    {
                        char dec = ch switch
                        {
                            '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b',
                            'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t',
                            _ => ch
                        };
                        phase = Phase.TextString;
                        EmitTextChar(dec);
                    }
                    break;
                }
                case Phase.TextUnicode:
                {
                    if (i >= len) break;
                    char ch = delta[i++];
                    int th = HexDigit(ch);
                    if (th < 0) { Malformed = true; FlushPendingSurrogate(); phase = Phase.Finished; break; }
                    hexVal = (hexVal << 4) | th;
                    if (--hexLeft == 0) { phase = Phase.TextString; EmitTextChar((char)hexVal); }
                    break;
                }
            }
            if (generation != gen) return outBuf is { Length: > 0 } ? outBuf.ToString() : "";
        }
        return outBuf is { Length: > 0 } ? outBuf.ToString() : "";
    }

    static char AsciiLower(char c) => (uint)(c - 'A') <= 25 ? (char)(c | 32) : c;

    static int HexDigit(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        >= 'A' and <= 'F' => ch - 'A' + 10,
        _ => -1,
    };

    void ProcessRootScan(char ch)
    {
        if (inStr)
        {
            if (esc) esc = false;
            else if (ch == '\\') esc = true;
            else if (ch == '"') inStr = false;
            return;
        }
        switch (ch)
        {
            case '{': braceDepth++; if (braceDepth == 1 && bracketDepth == 0) expectingKey = true; break;
            case '}': if (braceDepth > 0) braceDepth--; if (braceDepth == 0 && bracketDepth == 0) expectingKey = false; break;
            case '[': bracketDepth++; break;
            case ']': if (bracketDepth > 0) bracketDepth--; break;
            case ',': if (braceDepth == 1 && bracketDepth == 0) expectingKey = true; break;
            case ':': if (braceDepth == 1 && bracketDepth == 0) expectingKey = false; break;
            case '"':
                if (braceDepth == 1 && bracketDepth == 0 && expectingKey) { keyLen = 0; esc = false; phase = Phase.RootKey; }
                else { inStr = true; esc = false; }
                break;
        }
    }

    void ProcessStepScan(char ch)
    {
        if (inStr)
        {
            if (esc) esc = false;
            else if (ch == '\\') esc = true;
            else if (ch == '"') inStr = false;
            return;
        }
        switch (ch)
        {
            case '{': stepBraceDepth++; break;
            case '}':
                stepBraceDepth--;
                if (stepBraceDepth == 0) phase = Phase.Finished;
                break;
            case '[': stepBracketDepth++; break;
            case ']': if (stepBracketDepth > 0) stepBracketDepth--; break;
            case ',': if (stepBraceDepth == 1 && stepBracketDepth == 0) expectingKey = true; break;
            case ':': if (stepBraceDepth == 1 && stepBracketDepth == 0) expectingKey = false; break;
            case '"':
                if (stepBraceDepth == 1 && stepBracketDepth == 0 && expectingKey) { keyLen = 0; esc = false; phase = Phase.StepKey; }
                else { inStr = true; esc = false; }
                break;
        }
    }
}
