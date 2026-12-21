using System.Text;

namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's StreamingActionScanner.
/// Incrementally scans streamed JSON deltas and emits each complete object inside "steps":[...]
/// the instant its closing brace arrives, so safe actions start ~400-800 ms before the full reply finishes.
/// </summary>
internal sealed class StreamingActionScanner
{
    enum Phase { Root, Key, Value, StepsArray, ActionObject, Done }

    Phase phase = Phase.Root;
    readonly StringBuilder keyBuf = new();
    readonly StringBuilder objBuf = new();
    bool inStr, esc;
    int braceDepth;
    internal int EmittedCount { get; private set; }

    internal void Reset()
    {
        phase = Phase.Root;
        keyBuf.Clear();
        objBuf.Clear();
        inStr = esc = false;
        braceDepth = 0;
        EmittedCount = 0;
    }

    internal void Feed(string delta, Action<string> onStepJsonReady)
    {
        if (string.IsNullOrEmpty(delta) || phase == Phase.Done) return;
        foreach (char ch in delta)
        {
            if (phase == Phase.Done) return;
            switch (phase)
            {
                case Phase.Root:
                    if (ch == '"') { keyBuf.Clear(); esc = false; phase = Phase.Key; }
                    break;
                case Phase.Key:
                    if (esc) { keyBuf.Append(ch); esc = false; }
                    else if (ch == '\\') esc = true;
                    else if (ch == '"')
                    {
                        if (keyBuf.ToString() == "steps") phase = Phase.Value;
                        else phase = Phase.Root;
                    }
                    else if (keyBuf.Length < 24) keyBuf.Append(ch);
                    break;
                case Phase.Value:
                    if (ch == '[') phase = Phase.StepsArray;
                    else if (!char.IsWhiteSpace(ch) && ch != ':') phase = Phase.Root;
                    break;
                case Phase.StepsArray:
                    if (ch == '{')
                    {
                        objBuf.Clear().Append('{');
                        braceDepth = 1;
                        inStr = esc = false;
                        phase = Phase.ActionObject;
                    }
                    else if (ch == ']')
                    {
                        phase = Phase.Done;
                    }
                    break;
                case Phase.ActionObject:
                    objBuf.Append(ch);
                    if (inStr)
                    {
                        if (esc) esc = false;
                        else if (ch == '\\') esc = true;
                        else if (ch == '"') inStr = false;
                    }
                    else
                    {
                        if (ch == '"') inStr = true;
                        else if (ch == '{') braceDepth++;
                        else if (ch == '}')
                        {
                            braceDepth--;
                            if (braceDepth == 0)
                            {
                                EmittedCount++;
                                string complete = objBuf.ToString();
                                objBuf.Clear();
                                phase = Phase.StepsArray;
                                onStepJsonReady?.Invoke(complete);
                            }
                        }
                    }
                    break;
            }
        }
    }
}
