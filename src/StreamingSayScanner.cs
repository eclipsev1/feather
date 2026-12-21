// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Networking/StreamingSayScanner.cs & Brain/LiveSayStreamGate.cs).
using System.Diagnostics;
using System.Text;

namespace Lightning;

/// <summary>
/// Incremental JSON state-machine scanner streaming decoded deltas strictly from a top-level
/// "say": "..." string property (brace depth 1, outside arrays/nested objects).
/// </summary>
internal sealed class StreamingSayScanner
{
    public const int MaxSayChars = 256 * 1024;
    enum Phase { Scanning, ReadingTopLevelKey, AwaitingColon, AwaitingValue, ReadingSayString, ReadingSayEscape, ReadingSayUnicode, Finished }

    Phase phase = Phase.Scanning;
    int braceDepth, bracketDepth, unicodeDigitsRead, unicodeValue, emittedChars;
    bool expectingTopLevelKey, inString, escaped;
    readonly StringBuilder keyBuf = new(8);
    char? pendingHighSurrogate;

    internal bool IsFinished => phase == Phase.Finished;
    internal int EmittedChars => emittedChars;

    internal void Reset()
    {
        phase = Phase.Scanning;
        braceDepth = bracketDepth = unicodeDigitsRead = unicodeValue = emittedChars = 0;
        expectingTopLevelKey = inString = escaped = false;
        keyBuf.Clear();
        pendingHighSurrogate = null;
    }

    internal string Feed(string delta)
    {
        if (string.IsNullOrEmpty(delta) || phase == Phase.Finished) return "";
        StringBuilder output = null;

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

        for (int i = 0; i < delta.Length && phase != Phase.Finished; i++)
        {
            char ch = delta[i];
            switch (phase)
            {
                case Phase.Scanning:
                    ProcessScanning(ch);
                    break;
                case Phase.ReadingTopLevelKey:
                    if (escaped) { if (keyBuf.Length <= 4) keyBuf.Append(ch); escaped = false; }
                    else if (ch == '\\') escaped = true;
                    else if (ch == '"')
                    {
                        bool isSay = keyBuf.Length == 3 && keyBuf[0] == 's' && keyBuf[1] == 'a' && keyBuf[2] == 'y';
                        expectingTopLevelKey = false;
                        phase = isSay ? Phase.AwaitingColon : Phase.Scanning;
                    }
                    else if (keyBuf.Length <= 4) keyBuf.Append(ch);
                    break;
                case Phase.AwaitingColon:
                    if (char.IsWhiteSpace(ch)) break;
                    if (ch == ':') phase = Phase.AwaitingValue;
                    else { phase = Phase.Scanning; ProcessScanning(ch); }
                    break;
                case Phase.AwaitingValue:
                    if (char.IsWhiteSpace(ch)) break;
                    phase = ch == '"' ? Phase.ReadingSayString : Phase.Finished;
                    break;
                case Phase.ReadingSayString:
                    if (ch == '\\') phase = Phase.ReadingSayEscape;
                    else if (ch == '"') { FlushPendingSurrogate(); phase = Phase.Finished; }
                    else EmitChar(ch);
                    break;
                case Phase.ReadingSayEscape:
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
                case Phase.ReadingSayUnicode:
                    int hex = ch switch
                    {
                        >= '0' and <= '9' => ch - '0',
                        >= 'a' and <= 'f' => ch - 'a' + 10,
                        >= 'A' and <= 'F' => ch - 'A' + 10,
                        _ => -1,
                    };
                    if (hex < 0) { FlushPendingSurrogate(); phase = Phase.Finished; break; }
                    unicodeValue = (unicodeValue << 4) | hex;
                    if (++unicodeDigitsRead == 4) { phase = Phase.ReadingSayString; EmitChar((char)unicodeValue); }
                    break;
            }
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
                if (braceDepth == 1 && bracketDepth == 0 && expectingTopLevelKey) { keyBuf.Clear(); escaped = false; phase = Phase.ReadingTopLevelKey; }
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
    string buffer = "";
    bool blocked = !initiallyAllowed, published;
    long lastEmitTimestamp;

    internal void Block() { lock (gate) blocked = true; }
    internal bool DidPublish { get { lock (gate) return published; } }
    internal string CurrentText { get { lock (gate) return buffer; } }

    internal static bool ShouldPublish(string text)
    {
        string t = (text ?? "").Trim();
        if (t.Length < 10) return false;
        string low = t.TrimEnd('.', '!', ',', ' ').ToLowerInvariant();
        if (AckPrefixes.Contains(low, StringComparer.Ordinal)) return false;
        return t.Length >= 16 || t.Contains(' ') && t.Length >= 10;
    }

    internal string Append(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return null;
        long now = Stopwatch.GetTimestamp();
        lock (gate)
        {
            if (blocked) return null;
            buffer += delta;
            if (!published)
            {
                if (!ShouldPublish(buffer)) return null;
                published = true;
                lastEmitTimestamp = now;
                return buffer;
            }
            if (Stopwatch.GetElapsedTime(lastEmitTimestamp, now).TotalMilliseconds < MinEmitIntervalMs) return null;
            lastEmitTimestamp = now;
            return buffer;
        }
    }
}
