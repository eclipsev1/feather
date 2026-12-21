namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's BatchExecutionPolicy.
/// Stops keystrokes right after a click that left local pixels unchanged (unless a text input took focus),
/// and produces crisp OK/ERR/not-executed history lines so the planner pivots accurately on turn 2.
/// </summary>
internal static class BatchExecutionPolicy
{
    internal static bool ShouldStopBeforeKeys(bool prevClickUnchanged, bool focusIsTextInput, string keyOrAction) =>
        prevClickUnchanged && !focusIsTextInput &&
        (keyOrAction is "type" or "press" or "enter" or "return");

    internal static string Ok(string op, string detail) => $"OK {op}: {detail}";
    internal static string Err(string op, string detail) => $"ERR {op}: {detail}";
    internal const string UnchangedClickBeforeKeys =
        "ERR click: changed nothing on screen — following keys skipped (target may have missed)";
}
