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

    static readonly string[] WrapperKeys = { "response", "plan", "result", "output", "data", "tool_call" };

    internal static string NormalizeActionName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        var sb = new System.Text.StringBuilder(s.Length + 4);
        bool prevLower = false;
        foreach (char ch in s)
        {
            if (char.IsUpper(ch))
            {
                if (prevLower) sb.Append('_');
                sb.Append(char.ToLowerInvariant(ch));
                prevLower = false;
            }
            else if (ch is '-' or ' ' or '.')
            {
                sb.Append('_');
                prevLower = false;
            }
            else
            {
                sb.Append(ch);
                prevLower = char.IsLower(ch) || char.IsDigit(ch);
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
        if (ValidActions.Contains(raw)) return raw;
        string norm = NormalizeActionName(raw);
        if (norm.Length == 0) return "";
        if (norm is "open_url" or "open_app" or "navigate") return "open";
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

    internal static JsonElement UnwrapRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return root;
        if (root.TryGetProperty("steps", out _) || root.TryGetProperty("action", out _) || root.TryGetProperty("done", out _))
            return root;
        foreach (string k in WrapperKeys)
        {
            if (root.TryGetProperty(k, out var inner) && inner.ValueKind == JsonValueKind.Object)
                return inner;
        }
        return root;
    }

    internal static int ReadLenientInt(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString()?.Trim(), out int s)) return s;
        return 0;
    }

    internal static bool ReadLenientBool(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return false;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.String)
        {
            string s = (v.GetString() ?? "").Trim();
            return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";
        }
        return false;
    }
}
