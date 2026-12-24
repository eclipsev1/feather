namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's BatchExecutionPolicy.
/// Stops keystrokes right after a click that left local pixels unchanged (unless a text input took focus),
/// and produces crisp OK/ERR/not-executed history lines so the planner pivots accurately on turn 2.
/// </summary>
internal static class BatchExecutionPolicy
{
    static bool IsDestructiveOrNavigation(string action) => action is
        "kill_app" or "close_app" or "erase" or "delete" or "remove" or "open" or "open_url" or "open_app" or
        "focus_app" or "navigate" or "ctrl+w" or "ctrl+f4" or "ctrl+shift+w" or "alt+f4" or
        "ctrl+t" or "ctrl+l" or "ctrl+tab" or "ctrl+shift+tab" or "alt+tab" or "alt+left" or "browser_back" or "win";

    static bool IsTypingOrKeyAction(string action) => action is
        "type" or "press" or "key" or "enter" or "return" or
        "type_id" or "type_text" or "write" or "hotkey";

    internal static bool ShouldStopBeforeKeys(bool prevClickUnchanged, bool focusIsTextInput, string keyOrAction)
    {
        if (string.IsNullOrWhiteSpace(keyOrAction)) return false;
        string action = keyOrAction.Trim().ToLowerInvariant();
        // A click that focused a text input does not make tab-closing/destructive/navigation batching safe.
        if (IsDestructiveOrNavigation(action))
            return prevClickUnchanged || focusIsTextInput;
        if (!prevClickUnchanged || focusIsTextInput) return false;
        return IsTypingOrKeyAction(action);
    }

    internal static string Ok(string op, string detail) => $"OK {op ?? string.Empty}: {detail ?? string.Empty}";
    internal static string Err(string op, string detail) => $"ERR {op ?? string.Empty}: {detail ?? string.Empty}";
    internal const string UnchangedClickBeforeKeys =
        "ERR click: changed nothing on screen — following keys skipped (target may have missed)";
}
