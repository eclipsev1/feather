using System.Globalization;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Ported from MIT-licensed kenveroworks/benson (Sources/Jarvis/Brain/ToolCallRepair.swift).
/// Repairs tiny unambiguous planner JSON slips locally with zero retry round-trip:
/// casing/separator/typo action names, string-typed bools/ints, and stray outer wrapper objects.
/// Never repairs a typo into high-risk actions (kill_app, close_app, erase).
/// </summary>
internal static class ToolCallRepair
{
    static readonly HashSet<string> ValidActions = new(StringComparer.Ordinal)
    {
        "click_id", "click_label", "type_id", "click", "double_click", "right_click",
        "hover", "point", "drag", "inspect", "type", "press", "scroll", "zoom", "wait",
        "open", "focus_app", "kill_app", "close_app", "seek_media", "media_cmd",
        "set_volume", "mute_app", "track_color", "annotate", "draw", "erase", "discover", "find_place", "say", "done"
    };

    static readonly HashSet<string> ExactOnlyActions = new(StringComparer.Ordinal)
    {
        "kill_app", "close_app", "erase"
    };

    // Safe aliases only: never alias into ExactOnlyActions, so a misspelling can never become destructive.
    static readonly Dictionary<string, string> ActionAliases = new(StringComparer.Ordinal)
    {
        ["open_url"] = "open",
        ["open_app"] = "open",
        ["openapp"] = "open",
        ["navigate"] = "open",
        ["goto"] = "open",
        ["clickid"] = "click_id",
        ["clicklabel"] = "click_label",
        ["typeid"] = "type_id",
        ["doubleclick"] = "double_click",
        ["rightclick"] = "right_click",
        ["click_on"] = "click",
        ["click_element"] = "click",
        ["tap"] = "click",
        ["press_key"] = "press",
        ["key_press"] = "press",
        ["hotkey"] = "press",
        ["type_text"] = "type",
        ["write_text"] = "type",
        ["enter_text"] = "type",
        ["focusapp"] = "focus_app",
        ["media"] = "media_cmd",
        ["mediacmd"] = "media_cmd",
        ["media_command"] = "media_cmd",
        ["seek"] = "seek_media",
        ["setvolume"] = "set_volume",
        ["volume"] = "set_volume",
        ["muteapp"] = "mute_app",
        ["trackcolor"] = "track_color",
        ["findplace"] = "find_place",
        ["waitfor"] = "wait",
        ["sleep"] = "wait"
    };

    static readonly string[] WrapperKeys =
    {
        "response", "plan", "result", "output", "data", "tool_call", "tool_calls",
        "action_plan", "payload", "body", "content", "message", "arguments", "function", "tool", "json"
    };

    internal static string NormalizeActionName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        if (s.Length > 48) return "";
        var sb = new System.Text.StringBuilder(s.Length + 4);
        bool prevLower = false;
        foreach (char ch in s)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                if (prevLower) sb.Append('_');
                sb.Append((char)(ch | 32));
                prevLower = false;
            }
            else if (ch is '-' or ' ' or '.')
            {
                sb.Append('_');
                prevLower = false;
            }
            else if (char.IsAsciiLetterOrDigit(ch) || ch == '_')
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevLower = char.IsLower(ch) || char.IsDigit(ch);
            }
            else
            {
                // Drop control/boundary characters instead of smuggling them into an action name.
                prevLower = false;
            }
        }
        string outStr = sb.ToString();
        while (outStr.Contains("__", StringComparison.Ordinal))
            outStr = outStr.Replace("__", "_", StringComparison.Ordinal);
        return outStr.Trim('_');
    }

    internal static string CorrectActionName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        raw = raw.Trim().Trim('"', '\'', '`', ':', ',', ';');
        if (raw.Length == 0 || raw.Length > 48) return "";
        if (ValidActions.Contains(raw)) return raw;
        string norm = NormalizeActionName(raw);
        if (norm.Length == 0) return "";
        if (ActionAliases.TryGetValue(norm, out string alias)) return alias;
        if (ValidActions.Contains(norm)) return norm;
        if (norm.Length < 3) return norm;
        int allowed = norm.Length <= 5 ? 1 : 2;
        string best = null;
        int bestDist = int.MaxValue;
        bool tie = false;
        foreach (string cand in ValidActions)
        {
            if (ExactOnlyActions.Contains(cand)) continue;
            int d = FuzzyCommands.Distance(norm, cand);
            if (d > allowed) continue;
            if (d < bestDist) { bestDist = d; best = cand; tie = false; }
            else if (d == bestDist) tie = true;
        }
        return (!tie && best != null) ? best : norm;
    }

    static bool TryGetPropertyLenient(JsonElement el, string prop, out JsonElement value)
    {
        value = default;
        if (el.ValueKind != JsonValueKind.Object) return false;
        if (el.TryGetProperty(prop, out value)) return true;
        foreach (var p in el.EnumerateObject())
        {
            if (p.Name.Equals(prop, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        return false;
    }

    static bool LooksLikePlan(JsonElement el) =>
        el.ValueKind == JsonValueKind.Object &&
        (TryGetPropertyLenient(el, "steps", out _) ||
         TryGetPropertyLenient(el, "action", out _) ||
         TryGetPropertyLenient(el, "done", out _));

    internal static JsonElement UnwrapRoot(JsonElement root) => UnwrapRoot(root, 0);

    static int FindJsonObjectEnd(string s, int start)
    {
        int depth = 0;
        bool inStr = false, esc = false;
        for (int i = start; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (esc) esc = false;
                else if (c == '\\') esc = true;
                else if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') inStr = true;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return i;
        }
        return -1;
    }

    static JsonElement UnwrapRoot(JsonElement el, int depth)
    {
        if (depth > 4) return el;
        if (el.ValueKind == JsonValueKind.Undefined || el.ValueKind == JsonValueKind.Null) return el;
        if (LooksLikePlan(el)) return el;

        if (el.ValueKind == JsonValueKind.Array)
        {
            if (el.GetArrayLength() == 1)
            {
                var inner = UnwrapRoot(el[0], depth + 1);
                if (LooksLikePlan(inner)) return inner;
            }
            return el;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            string s = el.GetString();
            if (string.IsNullOrWhiteSpace(s)) return el;
            string trimmed = s.Trim();
            int open = trimmed.IndexOf('{');
            int close = open >= 0 ? FindJsonObjectEnd(trimmed, open) : -1;
            if (open < 0 || close <= open) return el;
            try
            {
                using var doc = JsonDocument.Parse(trimmed[open..(close + 1)]);
                var inner = UnwrapRoot(doc.RootElement, depth + 1);
                if (LooksLikePlan(inner)) return inner.Clone();
            }
            catch { }
            return el;
        }

        if (el.ValueKind != JsonValueKind.Object) return el;
        foreach (string k in WrapperKeys)
        {
            if (!TryGetPropertyLenient(el, k, out var wrapped)) continue;
            var inner = UnwrapRoot(wrapped, depth + 1);
            if (LooksLikePlan(inner)) return inner;
        }
        // Single-property wrapper: {"anything": {...plan...}}.
        int propCount = 0;
        JsonElement only = default;
        foreach (var p in el.EnumerateObject())
        {
            propCount++;
            only = p.Value;
            if (propCount > 1) break;
        }
        if (propCount == 1)
        {
            var inner = UnwrapRoot(only, depth + 1);
            if (LooksLikePlan(inner)) return inner;
        }
        return el;
    }

    internal static int ReadLenientInt(JsonElement el, string prop)
    {
        if (!TryGetPropertyLenient(el, prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt32(out int n)) return n;
            if (v.TryGetDouble(out double d) && double.IsFinite(d) && d == Math.Truncate(d) && d is >= int.MinValue and <= int.MaxValue)
                return (int)d;
        }
        if (v.ValueKind == JsonValueKind.String)
        {
            string s = (v.GetString() ?? "").Trim().Trim('"', '\'', '`');
            if (s.Length == 0) return 0;
            if (s.StartsWith('#')) s = s[1..].Trim();
            if (s.EndsWith("ms", StringComparison.OrdinalIgnoreCase) || s.EndsWith("px", StringComparison.OrdinalIgnoreCase))
                s = s[..^2].Trim();
            else if (s.EndsWith("percent", StringComparison.OrdinalIgnoreCase))
                s = s[..^7].Trim();
            else if (s.EndsWith('%'))
                s = s[..^1].Trim();
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int si)) return si;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double sd) &&
                double.IsFinite(sd) && sd == Math.Truncate(sd) && sd is >= int.MinValue and <= int.MaxValue)
                return (int)sd;
        }
        return 0;
    }

    internal static bool ReadLenientBool(JsonElement el, string prop)
    {
        if (!TryGetPropertyLenient(el, prop, out var v)) return false;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False || v.ValueKind == JsonValueKind.Null || v.ValueKind == JsonValueKind.Undefined) return false;
        if (v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt32(out int n)) return n != 0;
            if (v.TryGetDouble(out double d) && double.IsFinite(d)) return d != 0;
            return false;
        }
        if (v.ValueKind == JsonValueKind.String)
        {
            string s = (v.GetString() ?? "").Trim().Trim('"', '\'', '`', '.', ',', ';', ':').ToLowerInvariant();
            return s is "true" or "yes" or "y" or "on" or "1" or "1.0" or "enabled" or "checked" or "ok";
        }
        return false;
    }
}
