// Adapted from Apache-2.0 / MIT Rikinshah787/open-skydive (src/lessons.rs).
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Lightweight self-improving per-app mistake memory (%LOCALAPPDATA%\Lightning\lessons.json).
/// Records repeated dead clicks (delta=0) and injects at most 4 short hints for the active app only.
/// </summary>
internal static class LessonsStore
{
    internal sealed class Lesson
    {
        public string App { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Target { get; set; } = "";
        public int Count { get; set; } = 1;
        public long LastUnix { get; set; }
    }

    const int MaxLessons = 60;
    const int MaxPromptLessons = 4;
    const long LessonTtlSeconds = 3L * 24 * 60 * 60;

    static readonly object Gate = new();
    static List<Lesson> cache;
    static string storePathOverride;

    static string FilePath => storePathOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lightning", "lessons.json");

    internal static void UseTestPath(string path)
    {
        lock (Gate) { storePathOverride = path; cache = null; }
    }

    static List<Lesson> LoadLocked()
    {
        if (cache != null) return cache;
        try
        {
            if (File.Exists(FilePath))
                cache = JsonSerializer.Deserialize<List<Lesson>>(File.ReadAllText(FilePath)) ?? [];
            else
                cache = [];
        }
        catch { cache = []; }
        return cache;
    }

    static void SaveLocked(List<Lesson> list)
    {
        if (storePathOverride == null && Actions.ForegroundWindowOverride != null) return;
        try
        {
            string dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { }
    }

    static string NormApp(string app) => PrivacyAppPolicy.NormalizeProcessName(app);

    internal static bool IsTransientTarget(string target)
    {
        string t = (target ?? "").Trim();
        if (t.Length < 2) return true;
        return System.Text.RegularExpressions.Regex.IsMatch(t,
            @"^(?:map\s+at\s+|empty\s+grid\s+cell|grid\s+cell|blue\s+square|target\s+square|street\s+view|panorama|canvas\b|minimap\b|\d+\s*,\s*\d+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    internal static void RecordDeadClick(string app, string target)
    {
        string a = NormApp(app);
        string t = PrivacyRedactor.RedactText((target ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim());
        if (a.Length == 0 || t.Length < 2 || t.Length > 48 || IsTransientTarget(t)) return;
        if (PrivacyAppPolicy.IsPrivacyBlocked(a, a) || PrivacyAppPolicy.IsSystemSecurityOrSelf(a)) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (Gate)
        {
            var list = LoadLocked();
            var existing = list.FirstOrDefault(l =>
                l.App.Equals(a, StringComparison.OrdinalIgnoreCase) &&
                l.Kind == "dead_click" &&
                l.Target.Equals(t, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Count++;
                existing.LastUnix = now;
            }
            else
            {
                list.Add(new Lesson { App = a, Kind = "dead_click", Target = t, Count = 1, LastUnix = now });
            }
            if (list.Count > MaxLessons)
            {
                list.Sort((x, y) =>
                {
                    int c = y.Count.CompareTo(x.Count);
                    return c != 0 ? c : y.LastUnix.CompareTo(x.LastUnix);
                });
                list.RemoveRange(MaxLessons, list.Count - MaxLessons);
            }
            SaveLocked(list);
        }
    }

    /// <summary>Returns compact prompt lines ONLY for repeated mistakes (>=2) in the active app.</summary>
    internal static string FormatForApp(string app)
    {
        string a = NormApp(app);
        if (a.Length == 0) return "";
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (Gate)
        {
            var hits = LoadLocked()
                .Where(l => l.App.Equals(a, StringComparison.OrdinalIgnoreCase) && l.Count >= 2 &&
                            now - l.LastUnix <= LessonTtlSeconds && !IsTransientTarget(l.Target))
                .OrderByDescending(l => l.Count)
                .ThenByDescending(l => l.LastUnix)
                .Take(MaxPromptLessons)
                .ToList();
            if (hits.Count == 0) return "";
            var parts = hits.Select(h => $"clicking '{h.Target}' did nothing {h.Count}x (aim center or use shortcut)");
            return "App lessons: " + string.Join("; ", parts);
        }
    }
}
