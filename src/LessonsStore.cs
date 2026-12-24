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
            {
                var info = new FileInfo(FilePath);
                if (info.Length > 512 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    cache = [];
                    return cache;
                }
                var loaded = JsonSerializer.Deserialize<List<Lesson>>(File.ReadAllText(FilePath));
                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                long cutoff = nowUnix - LessonTtlSeconds;
                cache = [];
                if (loaded != null)
                {
                    foreach (var lesson in loaded)
                    {
                        if (lesson == null) continue;
                        lesson.App = (lesson.App ?? "").Trim();
                        if (lesson.App.Length > 128) lesson.App = lesson.App[..128];
                        lesson.Kind = (lesson.Kind ?? "").Trim();
                        if (lesson.Kind.Length > 32) lesson.Kind = lesson.Kind[..32];
                        // A tampered/stale file must not inject secrets, newlines, or control chars into prompts.
                        lesson.Target = PrivacyRedactor.RedactText((lesson.Target ?? "").ReplaceLineEndings(" ").Trim());
                        if (lesson.Target.Length > 48) lesson.Target = lesson.Target[..48];
                        if (lesson.App.Length == 0 || lesson.Target.Length < 2) continue;
                        if (HasControlChars(lesson.App) || HasControlChars(lesson.Kind) || HasControlChars(lesson.Target)) continue;
                        if (lesson.Target.Contains("[REDACTED", StringComparison.OrdinalIgnoreCase) || lesson.Target.Contains("***", StringComparison.Ordinal)) continue;
                        if (lesson.Count < 1) lesson.Count = 1;
                        if (lesson.Count > 1_000_000) lesson.Count = 1_000_000;
                        if (lesson.LastUnix <= 0) continue;
                        // Future timestamps would otherwise outlive the TTL forever (and overflow-safe checks below).
                        if (lesson.LastUnix > nowUnix) lesson.LastUnix = nowUnix;
                        // Prune stale entries and never surface lessons for privacy-blocked apps.
                        if (lesson.LastUnix < cutoff) continue;
                        if (PrivacyAppPolicy.IsPrivacyBlocked(lesson.App, "") || PrivacyAppPolicy.IsSystemSecurityOrSelf(lesson.App)) continue;
                        // Merge duplicate entries left by a merged/edited file so one target cannot crowd the prompt.
                        Lesson merged = null;
                        for (int i = 0; i < cache.Count; i++)
                        {
                            var existingLesson = cache[i];
                            if (existingLesson.Kind == lesson.Kind &&
                                existingLesson.App.Equals(lesson.App, StringComparison.OrdinalIgnoreCase) &&
                                existingLesson.Target.Equals(lesson.Target, StringComparison.OrdinalIgnoreCase))
                            {
                                merged = existingLesson;
                                break;
                            }
                        }
                        if (merged != null)
                        {
                            merged.Count = Math.Min(1_000_000, merged.Count + lesson.Count);
                            if (lesson.LastUnix > merged.LastUnix) merged.LastUnix = lesson.LastUnix;
                            continue;
                        }
                        cache.Add(lesson);
                    }
                    if (cache.Count > MaxLessons)
                    {
                        cache.Sort((x, y) =>
                        {
                            int c = y.Count.CompareTo(x.Count);
                            return c != 0 ? c : y.LastUnix.CompareTo(x.LastUnix);
                        });
                        cache.RemoveRange(MaxLessons, cache.Count - MaxLessons);
                    }
                }
            }
            else
                cache = [];
        }
        catch { cache = []; }
        return cache;
    }

    static bool HasControlChars(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        for (int i = 0; i < value.Length; i++)
            if (char.IsControl(value[i])) return true;
        return false;
    }

    static void SaveLocked(List<Lesson> list)
    {
        if (storePathOverride == null && Actions.ForegroundWindowOverride != null) return;
        string path = FilePath;
        string dir = Path.GetDirectoryName(path);
        string tmp = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (!string.IsNullOrEmpty(dir))
            {
                // Refuse a redirected state directory as well as a redirected store file.
                if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
                Directory.CreateDirectory(dir);
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
            }
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(list);
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16_384, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            try
            {
                if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    File.Delete(path);
            }
            catch { }
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    static string NormApp(string app) => PrivacyAppPolicy.NormalizeProcessName(app);

    internal static bool IsTransientTarget(string target)
    {
        string t = (target ?? "").Trim();
        if (t.Length < 2) return true;
        return System.Text.RegularExpressions.Regex.IsMatch(t,
            @"^(?:map\s+at\s+|empty\s+grid\s+cell|grid\s+cell|blue\s+square|target\s+square|street\s+view|panorama|canvas\b|minimap\b|\d+\s*,\s*\d+|[a-h][1-8]\s+(?:square|pawn|knight|bishop|rook|queen|king)\b|(?:send|submit|pause|resume)(?:\s+(?:message|button|now))?$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    internal static void RecordDeadClick(string app, string target, string windowTitle = "")
    {
        string a = NormApp(app);
        string title = string.IsNullOrWhiteSpace(windowTitle) ? a : windowTitle;
        string t = PrivacyRedactor.RedactText((target ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim());
        if (a.Length == 0 || t.Length < 2 || t.Length > 48 || HasControlChars(t) || IsTransientTarget(t)) return;
        if (t.Contains("[redacted", StringComparison.OrdinalIgnoreCase) || t.Contains("***", StringComparison.Ordinal)) return;
        if (PrivacyAppPolicy.IsPrivacyBlocked(a, title) || PrivacyAppPolicy.IsSystemSecurityOrSelf(a)) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long cutoff = now - LessonTtlSeconds;
        lock (Gate)
        {
            var list = LoadLocked();
            list.RemoveAll(l => l.LastUnix < cutoff);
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
        long cutoff = now - LessonTtlSeconds;
        lock (Gate)
        {
            var hits = LoadLocked()
                .Where(l => l.App.Equals(a, StringComparison.OrdinalIgnoreCase) && l.Count >= 2 &&
                            l.LastUnix >= cutoff && l.Target.Length is >= 2 and <= 48 &&
                            !HasControlChars(l.Target) && !IsTransientTarget(l.Target) &&
                            !l.Target.Contains("[redacted", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(l => l.Count)
                .ThenByDescending(l => l.LastUnix)
                .Take(MaxPromptLessons)
                .ToList();
            if (hits.Count == 0) return "";
            var parts = new List<string>(hits.Count);
            foreach (var h in hits)
            {
                // Redact defensively on the way out so a cache populated by any path cannot leak a secret.
                string safeTarget = PrivacyRedactor.RedactText(h.Target);
                if (safeTarget.Length == 0 || safeTarget.Contains("[redacted", StringComparison.OrdinalIgnoreCase)) continue;
                parts.Add($"clicking '{safeTarget}' did nothing {h.Count}x (aim center or use shortcut)");
            }
            if (parts.Count == 0) return "";
            return "App lessons: " + string.Join("; ", parts);
        }
    }
}
