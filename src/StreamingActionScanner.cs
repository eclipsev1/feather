using System.Runtime.CompilerServices;
using System.Text;

namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's StreamingActionScanner.
/// Incrementally scans streamed JSON deltas and emits each complete object inside "steps":[...]
/// the instant its closing brace arrives, so safe actions start ~400-800 ms before the full reply finishes.
/// Zero-regex O(N) state machine with fixed key buffers, strict top-level key matching (nested decoys
/// are ignored), malformed-stream detection, and reset-generation safety for callbacks that abort.
/// </summary>
internal sealed class StreamingActionScanner
{
    enum Phase { Scanning, ReadingKey, AwaitingColon, AwaitingValue, StepsArray, ActionObject, Done }

    const int MaxStepChars = 256 * 1024;
    Phase phase = Phase.Scanning;
    readonly char[] keyBuf = new char[8];
    int keyLen;
    // Reusable char buffer instead of StringBuilder: avoids per-append virtual/interface overhead and
    // lets whole spans copy in one AsSpan().CopyTo. Complete objects that fit inside the current delta
    // bypass the buffer entirely and are sliced directly from the delta string.
    char[] objChars = new char[512];
    int objLen;
    int braceDepth, bracketDepth, objDepth, objBracketDepth;
    bool expectingTopLevelKey, inStr, esc;
    int generation;

    internal int EmittedCount { get; private set; }
    internal bool Malformed { get; private set; }
    internal bool InStepsArray => phase is Phase.StepsArray or Phase.ActionObject;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool IsWs(char c) => c < 0x80
        ? c == ' ' || (uint)(c - '\t') <= 4
        : char.IsWhiteSpace(c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void EnsureObjCap(int extra)
    {
        int need = objLen + extra;
        if (need <= objChars.Length) return;
        int cap = objChars.Length;
        while (cap < need) cap <<= 1;
        Array.Resize(ref objChars, cap);
    }

    internal void Reset()
    {
        generation++;
        phase = Phase.Scanning;
        keyLen = 0;
        objLen = 0;
        braceDepth = bracketDepth = objDepth = objBracketDepth = 0;
        expectingTopLevelKey = inStr = esc = false;
        EmittedCount = 0;
        Malformed = false;
    }

    internal unsafe void Feed(string delta, Action<string> onStepJsonReady)
    {
        if (string.IsNullOrEmpty(delta) || phase == Phase.Done) return;
        int gen = generation;
        int i = 0, len = delta.Length;
        fixed (char* basePtr = delta)
        {
            char* p = basePtr;
            while (i < len && phase != Phase.Done)
            {
                switch (phase)
                {
                    case Phase.Scanning:
                    {
                        while (i < len && phase == Phase.Scanning)
                            ProcessScanning(p[i++]);
                        break;
                    }
                    case Phase.ReadingKey:
                    {
                        while (i < len)
                        {
                            char ch = p[i++];
                            if (esc)
                            {
                                if (keyLen < keyBuf.Length) keyBuf[keyLen++] = ch; else keyLen = keyBuf.Length + 1;
                                esc = false;
                            }
                            else if (ch == '\\') esc = true;
                            else if (ch == '"')
                            {
                                bool isSteps = keyLen == 5 &&
                                               keyBuf[0] == 's' && keyBuf[1] == 't' && keyBuf[2] == 'e' && keyBuf[3] == 'p' && keyBuf[4] == 's';
                                expectingTopLevelKey = false;
                                keyLen = 0;
                                phase = isSteps ? Phase.AwaitingColon : Phase.Scanning;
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
                        char ch = p[i++];
                        if (IsWs(ch)) break;
                        if (ch == ':') phase = Phase.AwaitingValue;
                        else { Malformed = true; phase = Phase.Scanning; ProcessScanning(ch); }
                        break;
                    }
                    case Phase.AwaitingValue:
                    {
                        if (i >= len) break;
                        char ch = p[i++];
                        if (IsWs(ch)) break;
                        if (ch == '[') { bracketDepth++; phase = Phase.StepsArray; }
                        else { Malformed = true; phase = Phase.Scanning; ProcessScanning(ch); }
                        break;
                    }
                    case Phase.StepsArray:
                    {
                        char* cur = basePtr + i;
                        char* end = basePtr + len;
                        while (cur < end && phase == Phase.StepsArray)
                        {
                            char ch = *cur++;
                            if (inStr)
                            {
                                if (esc) esc = false;
                                else if (ch == '\\') esc = true;
                                else if (ch == '"') inStr = false;
                            }
                            else if (ch == '{')
                            {
                                // Fast path: scan the whole object inside this delta. If it closes here,
                                // slice it directly from delta (one allocation, zero intermediate copies).
                                char* start = cur - 1;
                                char* j = cur;
                                int depth = 1, bdepth = 0;
                                bool sIn = false, sEsc = false;
                                bool bad = false, complete = false;
                                while (j < end)
                                {
                                    char c = *j;
                                    if (sIn)
                                    {
                                        if (sEsc) { sEsc = false; j++; continue; }
                                        if (c == '\\') { sEsc = true; j++; continue; }
                                        if (c == '"') { sIn = false; j++; continue; }
                                        j++;
                                        while (j < end)
                                        {
                                            char d = *j;
                                            if (d == '"' || d == '\\') break;
                                            j++;
                                        }
                                        continue;
                                    }
                                    if (c == '"') { sIn = true; j++; continue; }
                                    if (c == '{') { depth++; j++; continue; }
                                    if (c == '}')
                                    {
                                        depth--;
                                        j++;
                                        if (depth == 0 && bdepth == 0) { complete = true; break; }
                                        continue;
                                    }
                                    if (c == '[') { bdepth++; j++; continue; }
                                    if (c == ']')
                                    {
                                        if (bdepth > 0) { bdepth--; j++; continue; }
                                        bad = true;
                                        break;
                                    }
                                    if (c == ',')
                                    {
                                        if (depth <= 0 && bdepth == 0) { bad = true; break; }
                                        j++;
                                        continue;
                                    }
                                    j++;
                                }
                                if (complete)
                                {
                                    int objLength = (int)(j - start);
                                    if (objLength > MaxStepChars)
                                    {
                                        Malformed = true;
                                        phase = Phase.Done;
                                        objLen = 0;
                                        cur = j;
                                        break;
                                    }
                                    EmittedCount++;
                                    string completeJson = delta.Substring((int)(start - basePtr), objLength);
                                    cur = j;
                                    i = (int)(cur - basePtr);
                                    onStepJsonReady?.Invoke(completeJson);
                                    if (generation != gen) return;
                                    break;
                                }
                                int prefixLen = (int)(end - start);
                                if (bad || prefixLen > MaxStepChars)
                                {
                                    Malformed = true;
                                    phase = Phase.Done;
                                    objLen = 0;
                                    break;
                                }
                                // Object continues into the next delta: copy this prefix once and resume in ActionObject.
                                EnsureObjCap(prefixLen);
                                new ReadOnlySpan<char>(start, prefixLen).CopyTo(objChars.AsSpan(0));
                                objLen = prefixLen;
                                objDepth = depth;
                                objBracketDepth = bdepth;
                                inStr = sIn;
                                esc = sEsc;
                                phase = Phase.ActionObject;
                                cur = end;
                                break;
                            }
                            else if (ch == ']')
                            {
                                if (bracketDepth > 0) bracketDepth--;
                                phase = Phase.Done;
                            }
                            else if (ch == '"') { inStr = true; esc = false; }
                            else if (ch != ',' && !IsWs(ch)) { Malformed = true; phase = Phase.Done; }
                        }
                        i = (int)(cur - basePtr);
                        break;
                    }
                    case Phase.ActionObject:
                    {
                        // Self-contained loop so a complete action object is copied in whole spans instead of
                        // bouncing through the outer phase switch for every string literal and punctuation char.
                        char* cur = basePtr + i;
                        char* end = basePtr + len;
                        while (cur < end && phase == Phase.ActionObject)
                        {
                            if (inStr)
                            {
                                if (esc)
                                {
                                    if (cur >= end) break;
                                    if (objLen + 1 > MaxStepChars) { Malformed = true; objLen = 0; phase = Phase.Done; break; }
                                    objChars[objLen++] = *cur++;
                                    esc = false;
                                }
                                char* start = cur;
                                while (cur < end)
                                {
                                    char c = *cur;
                                    if (c == '"' || c == '\\') break;
                                    cur++;
                                }
                                if (cur > start)
                                {
                                    int cnt = (int)(cur - start);
                                    if (objLen + cnt > MaxStepChars) { Malformed = true; objLen = 0; phase = Phase.Done; break; }
                                    EnsureObjCap(cnt);
                                    new ReadOnlySpan<char>(start, cnt).CopyTo(objChars.AsSpan(objLen));
                                    objLen += cnt;
                                }
                                if (cur >= end) break;
                                char q = *cur++;
                                if (objLen + 1 > MaxStepChars) { Malformed = true; objLen = 0; phase = Phase.Done; break; }
                                objChars[objLen++] = q;
                                if (q == '\\') esc = true;
                                else inStr = false;
                                continue;
                            }
                            char* segStart = cur;
                            while (cur < end)
                            {
                                char c = *cur;
                                if (c == '"' || c == '[' || c == ']' || c == '{' || c == '}' || c == ',') break;
                                cur++;
                            }
                            if (cur > segStart)
                            {
                                int cnt = (int)(cur - segStart);
                                if (objLen + cnt > MaxStepChars) { Malformed = true; objLen = 0; phase = Phase.Done; break; }
                                EnsureObjCap(cnt);
                                new ReadOnlySpan<char>(segStart, cnt).CopyTo(objChars.AsSpan(objLen));
                                objLen += cnt;
                            }
                            if (cur >= end) break;
                            char ch = *cur++;
                            if (ch == '"')
                            {
                                // Fast path: copy an entire simple string (both quotes + body) in one copy.
                                char* j = cur;
                                while (j < end)
                                {
                                    char c = *j;
                                    if (c == '"' || c == '\\') break;
                                    j++;
                                }
                                if (j < end && *j == '"')
                                {
                                    int cnt = (int)(j - cur) + 2;
                                    if (objLen + cnt > MaxStepChars) { Malformed = true; objLen = 0; phase = Phase.Done; break; }
                                    EnsureObjCap(cnt);
                                    new ReadOnlySpan<char>(cur - 1, cnt).CopyTo(objChars.AsSpan(objLen));
                                    objLen += cnt;
                                    cur = j + 1;
                                    continue;
                                }
                                // String is unterminated in this delta or contains an escape: keep the quote+body and
                                // either continue in inStr next iteration or wait for the next delta.
                                int cnt2 = (int)(j - cur) + 1;
                                if (objLen + cnt2 > MaxStepChars) { Malformed = true; objLen = 0; phase = Phase.Done; break; }
                                EnsureObjCap(cnt2);
                                new ReadOnlySpan<char>(cur - 1, cnt2).CopyTo(objChars.AsSpan(objLen));
                                objLen += cnt2;
                                cur = j;
                                if (cur >= end) { inStr = true; esc = false; break; }
                                if (objLen + 1 > MaxStepChars) { Malformed = true; objLen = 0; phase = Phase.Done; break; }
                                objChars[objLen++] = '\\';
                                cur++;
                                esc = true;
                                inStr = true;
                                continue;
                            }
                            if (objLen + 1 > MaxStepChars) { Malformed = true; objLen = 0; phase = Phase.Done; break; }
                            objChars[objLen++] = ch;
                            bool completed = false;
                            switch (ch)
                            {
                                case '[': objBracketDepth++; break;
                                case ']':
                                    if (objBracketDepth > 0) objBracketDepth--;
                                    else { Malformed = true; phase = Phase.Done; }
                                    break;
                                case '{': objDepth++; break;
                                case '}':
                                    objDepth--;
                                    if (objDepth == 0 && objBracketDepth == 0) completed = true;
                                    break;
                                case ',':
                                    if (objDepth <= 0 && objBracketDepth == 0) { Malformed = true; phase = Phase.Done; }
                                    break;
                            }
                            if (completed)
                            {
                                EmittedCount++;
                                string complete = new string(objChars, 0, objLen);
                                objLen = 0;
                                phase = Phase.StepsArray;
                                i = (int)(cur - basePtr);
                                onStepJsonReady?.Invoke(complete);
                                if (generation != gen) return;
                                break;
                            }
                        }
                        i = (int)(cur - basePtr);
                        break;
                    }
                }
            }
        }
        if (phase == Phase.ActionObject && objLen > MaxStepChars)
        {
            Malformed = true;
            objLen = 0;
            phase = Phase.Done;
        }
    }

    void ProcessScanning(char ch)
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
            case '{': braceDepth++; if (braceDepth == 1 && bracketDepth == 0) expectingTopLevelKey = true; break;
            case '}': if (braceDepth > 0) braceDepth--; if (braceDepth == 0 && bracketDepth == 0) expectingTopLevelKey = false; break;
            case '[': bracketDepth++; break;
            case ']': if (bracketDepth > 0) bracketDepth--; break;
            case ',': if (braceDepth == 1 && bracketDepth == 0) expectingTopLevelKey = true; break;
            case ':': if (braceDepth == 1 && bracketDepth == 0) expectingTopLevelKey = false; break;
            case '"':
                if (braceDepth == 1 && bracketDepth == 0 && expectingTopLevelKey) { keyLen = 0; esc = false; phase = Phase.ReadingKey; }
                else { inStr = true; esc = false; }
                break;
        }
    }
}
