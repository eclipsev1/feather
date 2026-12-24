using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Media.Ocr;

namespace Lightning;

internal interface IVisualPrivacyDetector
{
    string Name { get; }
    Task<List<Rectangle>> DetectAsync(Bitmap frame, CancellationToken ct);
}

internal readonly record struct PrivacyMaskResult(
    int MaskedBoxes,
    bool FullCurtain,
    double ElapsedMs,
    string DetectorName);

/// <summary>
/// On-device visual privacy masker. Uses Windows native OCR word boxes plus PrivacyRedactor rules,
/// a full-frame privacy curtain for sensitive foreground windows or missing consent, optional UIA
/// rectangles supplied by the caller, and an optional user-registered detector (for example ONNX).
/// </summary>
internal static class VisualPrivacyMasker
{
    static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(100);
    static readonly object HysteresisGate = new();
    static readonly Dictionary<HysteresisKey, HysteresisBucket> hysteresisBuckets = new();
    const long HysteresisMs = 500;
    const int HysteresisMaxKeys = 6;
    const int PadX = 6;
    const int PadY = 4;

    static volatile IVisualPrivacyDetector customDetector;
    static IntPtr hysteresisHwnd = IntPtr.Zero;
    static bool hysteresisHasHwnd;

    readonly record struct HysteresisKey(IntPtr Hwnd, int Width, int Height);

    sealed class HysteresisBucket
    {
        internal readonly List<LiveBox> Boxes = new();
        internal long LastTick;
    }

    sealed class LiveBox
    {
        internal Rectangle Rect;
        internal long LastSeenTick;
    }

    const string LabelPattern =
        @"password|passwd|passphrase|pwd|api[\s_\-]?key|apikey|api[\s_\-]?secret|client[\s_\-]?secret|" +
        @"access[\s_\-]?token|refresh[\s_\-]?token|id[\s_\-]?token|auth(?:entication)?[\s_\-]?token|secret[\s_\-]?key|" +
        @"private[\s_\-]?key|stream[\s_\-]?key|recovery[\s_\-]?code|backup[\s_\-]?code|verification[\s_\-]?code|" +
        @"seed[\s_\-]?phrase|mnemonic(?:\s+phrase)?|account[\s_\-]?key|shared[\s_\-]?access[\s_\-]?key|sharedaccesskey|" +
        @"aws[\s_\-]?secret[\s_\-]?access[\s_\-]?key|" +
        @"token|secret|session[\s_\-]?id|session|sid|passcode|otp|pin|authorization|proxy[\s_\-]?authorization|" +
        @"cookie|auth|signature|sig|credential|credentials|auth[\s_\-]?code";

    static readonly Regex SecretTokenRx = new(
        @"sk-(?:ant-|proj-|live-|test-|or-v1-)?[A-Za-z0-9_\-]{16,}" +
        @"|(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,}" +
        @"|whsec_[A-Za-z0-9]{16,}" +
        @"|gh[pousr]_[A-Za-z0-9]{20,}" +
        @"|github_pat_[A-Za-z0-9_]{22,}" +
        @"|glpat-[A-Za-z0-9_\-]{20,}" +
        @"|hf_[A-Za-z0-9]{20,}" +
        @"|fw_[A-Za-z0-9]{16,}" +
        @"|r8_[A-Za-z0-9]{20,}" +
        @"|csk-[A-Za-z0-9]{20,}" +
        @"|pplx-[A-Za-z0-9]{20,}" +
        @"|npm_[A-Za-z0-9]{20,}" +
        @"|pypi-[A-Za-z0-9_\-]{20,}" +
        @"|AIza[0-9A-Za-z\-_]{25,}" +
        @"|ya29\.[0-9A-Za-z\-_]{20,}" +
        @"|SG\.[A-Za-z0-9_\-]{20,}\.[A-Za-z0-9_\-]{20,}" +
        @"|dop_v1_[a-f0-9]{40,}" +
        @"|tskey-[a-z]+-[A-Za-z0-9\-]{16,}" +
        @"|shp(?:at|ca|pa)_[a-fA-F0-9]{32}" +
        @"|dapi[a-f0-9]{32}" +
        @"|age-secret-key-1[qpzry9x8gf2tvdw0s3jn54khce6mua7l]{20,}" +
        @"|vck_[A-Za-z0-9_\-]{20,}" +
        @"|nvapi-[A-Za-z0-9_\-]{16,}" +
        @"|(?:AKIA|ASIA)[0-9A-Z]{16}" +
        @"|xox[baprs]-[0-9A-Za-z\-]{12,}" +
        @"|xapp-[0-9A-Za-z\-]{12,}" +
        @"|(?i:AWS_SECRET_ACCESS_KEY)\s*[:=]\s*['""]?[A-Za-z0-9/+=]{32,}['""]?" +
        @"|gsk_[A-Za-z0-9]{20,}" +
        @"|xai-[A-Za-z0-9]{20,}" +
        @"|(?i:Bearer|Basic)\s+(?:[A-Za-z0-9\-_\.\+/=]{16,}|(?=[A-Za-z0-9\-_\.\+/=]*[0-9\-_\.\+/=])[A-Za-z0-9\-_\.\+/=]{6,})" +
        @"|eyJ[A-Za-z0-9_\-]{4,}(?:\.[A-Za-z0-9_\-]{4,}){0,2}" +
        @"|(?:postgres|postgresql|mysql|mongodb(?:\+srv)?|redis|amqp|https?)://[^:\s/@]+:[^@\s/]+@",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex UrlRx = new(
        @"\b[a-zA-Z][a-zA-Z0-9+.\-]{1,15}://[^\s<>""']+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex BearerValueRx = new(
        @"(?i:\b(?:Bearer|Basic)\s+)(?<value>[A-Za-z0-9\-_\.\+/=]{6,})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex KeyValLineRx = new(
        @"(?<prefix>(?i:\b(?:" + LabelPattern + @")\b)\s*(?::|=|(?i:is)\b)\s*['""\[\(]?\s*)(?<value>\S.*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex LabelEndingRx = new(
        @"(?i:\b(?:" + LabelPattern + @")\b)\s*[:=\-]?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex AuthPrefixOnlyRx = new(
        @"(?i:\b(?:authorization|proxy[\s_\-]?authorization|cookie|set[\s\-_]?cookie)\b)\s*[:=]\s*(?:(?i:Bearer|Basic)\s*)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex BearerPrefixOnlyRx = new(
        @"^(?:(?i:\b(?:authorization|proxy[\s_\-]?authorization|cookie|set[\s\-_]?cookie)\b)\s*[:=]\s*)?(?i:Bearer|Basic)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly string[] SecretPrefixes =
    {
        "sk-", "sk_", "rk_", "whsec_", "ghp_", "gho_", "ghu_", "ghs_", "ghr_", "github_pat_",
        "glpat-", "hf_", "fw_", "r8_", "csk-", "pplx-", "npm_", "pypi-", "AIza", "ya29.", "SG.",
        "dop_v1_", "tskey-", "shpat_", "shpca_", "shppa_", "dapi", "age-secret-key-1", "vck_",
        "nvapi-", "AKIA", "ASIA", "xox", "xapp-", "gsk_", "xai-"
    };

    static readonly HashSet<string> CommonProseValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "required", "optional", "hidden", "shown", "visible", "expired", "invalid", "incorrect", "missing", "unknown",
        "none", "never", "unset", "not set", "not configured", "not-configured", "configured", "enabled", "disabled",
        "protected", "secure", "security", "saved", "copied", "changed", "updated", "deleted", "created", "loading",
        "pending", "active", "inactive", "success", "error", "failed", "complete", "completed", "default", "custom",
        "empty", "show", "hide", "reset", "forgot", "manager", "settings", "field", "label", "status", "value",
        "enter", "your", "the", "and", "or", "click", "here", "open", "close", "cancel", "save", "apply", "ok", "yes", "no",
        "true", "false", "strong", "weak", "good", "bad", "masked", "redacted", "authentication", "authorization",
        "verification", "credentials", "credential", "configuration", "administration", "connection", "account",
        "profile", "content", "message", "address", "network", "service", "process", "browser", "version", "history",
        "library", "windows", "general", "privacy", "personal", "download", "computer", "document", "software",
        "advanced", "calendar", "contacts", "feedback", "language", "location", "messages", "notebook", "pictures",
        "policies", "products", "programs", "question", "recovery", "register", "reminder", "schedule", "searches",
        "sessions", "shortcut", "standard", "template", "terminal", "tracking", "transfer", "username", "verified",
        "websites", "not", "is", "are", "was", "were", "be", "been", "to", "of", "in", "on", "for", "with", "from", "by",
        "this", "that", "these", "those", "it", "its", "a", "an", "you", "we", "they", "he", "she",
        "at", "least", "most", "more", "less", "than", "between", "must", "should", "needs", "need", "have", "has",
        "use", "using", "any", "one", "minimum", "maximum", "length", "characters", "character", "uppercase",
        "lowercase", "number", "numbers", "digit", "digits", "letter", "letters", "symbol", "symbols", "special",
        "include", "includes", "contains", "contain", "long", "short",
        "please", "new", "confirm", "current", "old", "change", "create", "choose", "select", "repeat", "again",
        "try", "below", "above", "then", "when", "if", "valid", "sign", "login", "logon", "chars",
        "too", "very", "so", "such", "already", "correct", "wrong", "set", "ready", "available", "unavailable",
        "locked", "unlocked", "case", "sensitive", "up", "date", "safe", "unsafe", "easy", "hard",
        "strength", "rules", "rule", "hint", "hints", "guidelines", "guideline", "requirements", "requirement",
        "criteria", "policy", "format", "pattern", "example", "sample", "tips", "tip", "help",
        "started", "stopped", "running", "idle", "closed", "opened", "connected", "disconnected", "authenticated",
        "unauthenticated", "signed", "online", "offline", "busy", "waiting", "queued", "paused", "resumed",
        "canceled", "cancelled", "skipped", "blocked", "allowed", "denied", "granted", "revoked", "generated",
        "refreshed", "unverified", "processing", "done", "finished",
        "now", "before", "after", "later", "once", "twice", "first", "second", "third", "there", "where", "what", "why", "how", "who", "which",
        "bearer", "basic", "yet", "still", "currently", "anymore", "temporarily", "permanently",
        "add", "remove", "edit", "copy", "paste", "delete", "view", "manage", "refresh", "generate", "regenerate",
        "revoke", "enable", "disable", "start", "stop", "continue", "back", "next", "previous", "finish",
        "information", "details", "detail", "options", "option", "features", "feature", "usage", "instructions", "instruction",
        "troubleshooting", "overview", "introduction", "concepts", "concept", "controls", "control", "operation", "operations",
        "mode", "modes", "plan", "plans", "edition", "editions", "guide", "guides", "steps", "step", "notes", "note",
        "tools", "tool", "menu", "menus", "page", "pages", "screen", "screens", "window", "panel", "panels", "tab", "tabs",
        "button", "buttons", "link", "links", "list", "lists", "item", "items", "fields", "form", "forms", "box", "boxes",
        "dialog", "dialogs", "prompt", "prompts", "error", "errors",
        "confirmation", "match", "matches", "matching", "score", "level", "type", "types", "key", "keys",
        "management", "preferences", "preference", "properties", "property", "storage", "battery", "display", "sound",
        "notifications", "notification", "applications", "application", "apps", "app", "system", "about", "update", "updates",
        "support", "region", "time", "keyboard", "mouse", "touchpad", "printers", "printer", "bluetooth", "wifi",
        "hotspot", "airplane", "focus", "assist", "accessibility", "devices", "device",
        "normal", "positive", "negative", "mild", "moderate", "severe", "stable", "critical"
    };

    static readonly Regex LabelAdjacentValueRx = new(
        @"(?i:\b(?:" + LabelPattern + @")\b)[\s:=\-]+(?<value>\S{2,})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex SensitiveAccountRx = new(
        @"(?i:\b(?:routing|aba|sort\s*code|bank\s+account|account|acct)(?:\s+(?:number|no\.?|#))?\s*[:=#]\s*)\d[\d\- ]{5,20}\d\b" +
        @"|(?i:\b(?:mrn|medical\s+record(?:\s+(?:number|no\.?|#))?|patient\s+id|member\s+id|prescription(?:\s+(?:number|no\.?|#))?|rx(?:\s*(?:number|no\.?|#))?|dea(?:\s*(?:number|no\.?|#))?|icd-?10|diagnosis\s+code)\s*[:=#]\s*)[A-Za-z0-9\-]{4,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex EmailRx = new(
        @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex SsnRx = new(
        @"\b\d{3}-\d{2}-\d{4}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex CardRx = new(
        @"\b\d(?:[ \-]?\d){12,18}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RxTimeout);

    static readonly Regex PemBeginRx = new(
        @"-----BEGIN [A-Z0-9 ]{0,40}PRIVATE KEY-----",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RxTimeout);

    static readonly Regex PemEndRx = new(
        @"-----END [A-Z0-9 ]{0,40}PRIVATE KEY-----",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RxTimeout);

    internal static void RegisterDetector(IVisualPrivacyDetector detector)
    {
        customDetector = detector;
    }

    internal static string ActiveDetectorName
    {
        get
        {
            var d = customDetector;
            if (d == null) return "Windows OCR";
            string n;
            try { n = d.Name; } catch { return "Custom detector"; }
            return string.IsNullOrWhiteSpace(n) ? "Custom detector" : n.Trim();
        }
    }

    internal static void ResetHysteresis()
    {
        lock (HysteresisGate)
        {
            hysteresisBuckets.Clear();
            hysteresisHwnd = IntPtr.Zero;
            hysteresisHasHwnd = false;
        }
    }

    static Rectangle ClampRect(Rectangle r, int imgW, int imgH)
    {
        if (imgW <= 0 || imgH <= 0) return Rectangle.Empty;
        long left = Math.Max(0L, Math.Min((long)imgW, r.X));
        long top = Math.Max(0L, Math.Min((long)imgH, r.Y));
        long right = Math.Max(0L, Math.Min((long)imgW, (long)r.X + r.Width));
        long bottom = Math.Max(0L, Math.Min((long)imgH, (long)r.Y + r.Height));
        if (right <= left || bottom <= top) return Rectangle.Empty;
        return new Rectangle((int)left, (int)top, (int)(right - left), (int)(bottom - top));
    }

    static bool Near(Rectangle a, Rectangle b, int slack)
    {
        return (long)a.X - slack <= (long)b.X + b.Width &&
               (long)b.X - slack <= (long)a.X + a.Width &&
               (long)a.Y - slack <= (long)b.Y + b.Height &&
               (long)b.Y - slack <= (long)a.Y + a.Height;
    }

    static List<Rectangle> MergeRects(List<Rectangle> rects, int imgW, int imgH)
    {
        var result = new List<Rectangle>();
        if (rects == null || rects.Count == 0) return result;
        if (rects.Count > 1024)
        {
            for (int i = 0; i < rects.Count; i++)
            {
                var r = ClampRect(rects[i], imgW, imgH);
                if (r.Width > 0 && r.Height > 0) result.Add(r);
            }
            return result;
        }
        var current = new List<Rectangle>(rects.Count);
        for (int i = 0; i < rects.Count; i++)
        {
            var r = ClampRect(rects[i], imgW, imgH);
            if (r.Width > 0 && r.Height > 0) current.Add(r);
        }
        bool changed = true;
        while (changed && current.Count > 1)
        {
            changed = false;
            for (int i = 0; i < current.Count; i++)
            {
                for (int j = i + 1; j < current.Count; j++)
                {
                    if (!Near(current[i], current[j], 3)) continue;
                    current[i] = Rectangle.Union(current[i], current[j]);
                    current.RemoveAt(j);
                    j--;
                    changed = true;
                }
            }
        }
        for (int i = 0; i < current.Count; i++)
        {
            var r = ClampRect(current[i], imgW, imgH);
            if (r.Width > 0 && r.Height > 0) result.Add(r);
        }
        return result;
    }

    internal static List<Rectangle> FindSensitiveWordBoxes(IReadOnlyList<OcrLine> lines, double scaleX, double scaleY, int imgW, int imgH)
    {
        var result = new List<Rectangle>();
        if (lines == null || lines.Count == 0 || imgW <= 0 || imgH <= 0) return result;
        if (double.IsNaN(scaleX) || double.IsInfinity(scaleX) || scaleX <= 0) scaleX = 1.0;
        if (double.IsNaN(scaleY) || double.IsInfinity(scaleY) || scaleY <= 0) scaleY = 1.0;

        bool inPem = false;
        bool pendingSecretValue = false;
        bool pendingBearer = false;
        foreach (var line in lines)
        {
            if (line?.Words == null || line.Words.Count == 0)
            {
                pendingSecretValue = false;
                pendingBearer = false;
                continue;
            }
            var words = new List<WordSpan>(line.Words.Count);
            var sb = new StringBuilder(128);
            for (int i = 0; i < line.Words.Count; i++)
            {
                var w = line.Words[i];
                if (w == null) continue;
                string t = w.Text ?? "";
                if (t.Length == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                int start = sb.Length;
                sb.Append(t);
                words.Add(new WordSpan(w, t, start, sb.Length));
            }
            if (words.Count == 0)
            {
                pendingSecretValue = false;
                pendingBearer = false;
                continue;
            }
            string text = sb.ToString();
            var maskWords = new HashSet<int>();

            bool pemStart = PemBeginRx.IsMatch(text);
            bool pemEnd = PemEndRx.IsMatch(text);
            if (inPem || pemStart)
            {
                for (int i = 0; i < words.Count; i++) maskWords.Add(i);
                if (pemStart) inPem = true;
                if (pemEnd) inPem = false;
                pendingSecretValue = false;
                pendingBearer = false;
            }
            else
            {
                try
                {
                    if (pendingSecretValue)
                    {
                        bool maskLine = LooksSecretValueLine(text);
                        if (!maskLine && pendingBearer)
                        {
                            string pendingValue = text.Trim();
                            if (pendingValue.Length >= 6 && pendingValue.IndexOf(' ') < 0 && !IsCommonProseValue(pendingValue))
                                maskLine = true;
                        }
                        if (maskLine)
                        {
                            for (int i = 0; i < words.Count; i++) maskWords.Add(i);
                        }
                        pendingSecretValue = false;
                        pendingBearer = false;
                    }
                    ScanLineForSecrets(text, words, maskWords);
                    ScanAdjacentRuns(words, maskWords, scaleX, scaleY);
                    string trimmedLine = text.Trim();
                    if (trimmedLine.Length > 0)
                    {
                        bool labelEnd = LabelEndingRx.IsMatch(trimmedLine);
                        bool authPrefix = AuthPrefixOnlyRx.IsMatch(trimmedLine);
                        bool bearerPrefix = BearerPrefixOnlyRx.IsMatch(trimmedLine);
                        if (labelEnd || authPrefix || bearerPrefix) pendingSecretValue = true;
                        if (bearerPrefix) pendingBearer = true;
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    for (int i = 0; i < words.Count; i++) maskWords.Add(i);
                    pendingSecretValue = false;
                    pendingBearer = false;
                }
            }

            foreach (int idx in maskWords)
            {
                if (idx < 0 || idx >= words.Count) continue;
                var r = words[idx].Word.BoundingRect;
                if (double.IsNaN(r.X) || double.IsNaN(r.Y) || double.IsNaN(r.Width) || double.IsNaN(r.Height)) continue;
                if (double.IsInfinity(r.X) || double.IsInfinity(r.Y) || double.IsInfinity(r.Width) || double.IsInfinity(r.Height)) continue;
                double x0 = r.X * scaleX - PadX;
                double y0 = r.Y * scaleY - PadY;
                double x1 = (r.X + r.Width) * scaleX + PadX;
                double y1 = (r.Y + r.Height) * scaleY + PadY;
                if (double.IsNaN(x0) || double.IsNaN(y0) || double.IsNaN(x1) || double.IsNaN(y1)) continue;
                int left = (int)Math.Floor(Math.Max(0.0, x0));
                int top = (int)Math.Floor(Math.Max(0.0, y0));
                int right = (int)Math.Ceiling(Math.Min((double)imgW, x1));
                int bottom = (int)Math.Ceiling(Math.Min((double)imgH, y1));
                if (right <= left || bottom <= top) continue;
                result.Add(new Rectangle(left, top, right - left, bottom - top));
            }
        }
        return MergeRects(result, imgW, imgH);
    }

    readonly struct WordSpan
    {
        internal readonly OcrWord Word;
        internal readonly string Text;
        internal readonly int Start;
        internal readonly int End;

        internal WordSpan(OcrWord word, string text, int start, int end)
        {
            Word = word;
            Text = text;
            Start = start;
            End = end;
        }
    }

    static void ScanLineForSecrets(string text, List<WordSpan> words, HashSet<int> maskWords)
    {
        if (string.IsNullOrEmpty(text) || words == null || words.Count == 0) return;

        void MaskRange(int start, int length)
        {
            if (length <= 0 || start < 0) return;
            int end = start + length;
            for (int i = 0; i < words.Count; i++)
            {
                var wd = words[i];
                if (wd.End > start && wd.Start < end) maskWords.Add(i);
            }
        }

        void MaskFrom(int start)
        {
            if (start < 0) return;
            for (int i = 0; i < words.Count; i++)
            {
                if (words[i].End > start) maskWords.Add(i);
            }
        }

        foreach (Match m in SecretTokenRx.Matches(text))
            MaskRange(m.Index, m.Length);

        foreach (Match m in BearerValueRx.Matches(text))
        {
            var val = m.Groups["value"];
            if (!val.Success) continue;
            string v = val.Value;
            if (IsCommonProseValue(v) || IsProseCredentialWord(v)) continue;
            if (v.Length >= 8 || LooksSecretishValue(v) || LooksHighEntropy(v))
                MaskRange(m.Index, m.Length);
        }

        foreach (Match m in UrlRx.Matches(text))
            if (IsSensitiveUrl(m.Value)) MaskRange(m.Index, m.Length);

        foreach (Match m in KeyValLineRx.Matches(text))
        {
            var val = m.Groups["value"];
            if (!val.Success) continue;
            if (IsAlreadyRedacted(val.Value)) continue;
            string prefix = m.Groups["prefix"].Value;
            bool quoted = IsQuotePrefix(prefix) || StartsWithQuote(val.Value);
            if (!quoted && IsCommonProseValue(val.Value) && !IsShortDigitValue(val.Value)) continue;
            MaskFrom(val.Index);
        }

        foreach (Match m in SensitiveAccountRx.Matches(text))
            MaskRange(m.Index, m.Length);

        foreach (Match m in EmailRx.Matches(text))
            MaskRange(m.Index, m.Length);

        foreach (Match m in SsnRx.Matches(text))
            MaskRange(m.Index, m.Length);

        foreach (Match m in CardRx.Matches(text))
            if (PassesLuhn(m.Value)) MaskRange(m.Index, m.Length);

        foreach (Match m in LabelAdjacentValueRx.Matches(text))
        {
            var val = m.Groups["value"];
            if (!val.Success) continue;
            if (IsAlreadyRedacted(val.Value)) continue;
            bool shortDigits = IsShortDigitValue(val.Value);
            if (IsCommonProseValue(val.Value) && !shortDigits) continue;
            bool high = LooksHighEntropy(val.Value);
            bool multiSep = false;
            if (!high && val.Value.Length >= 10)
            {
                int seps = 0;
                for (int ci = 0; ci < val.Value.Length; ci++)
                {
                    char cc = val.Value[ci];
                    if (cc is '-' or '_') seps++;
                }
                multiSep = seps >= 2;
            }
            if (high || multiSep || shortDigits || LooksSecretishValue(val.Value)) MaskRange(val.Index, val.Length);
        }

        if (maskWords.Count == 0)
        {
            if (PrivacyRedactor.HasSecret(text))
                for (int i = 0; i < words.Count; i++) maskWords.Add(i);
        }
        else
        {
            // A line can contain both an OCR-matched value and a PrivacyRedactor-only secret
            // (for example an IBAN next to an email); check the still-unmasked words too.
            var residual = new StringBuilder(text.Length);
            for (int i = 0; i < words.Count; i++)
            {
                if (maskWords.Contains(i)) continue;
                if (residual.Length > 0) residual.Append(' ');
                residual.Append(words[i].Text);
            }
            if (residual.Length > 0 && PrivacyRedactor.HasSecret(residual.ToString()))
                for (int i = 0; i < words.Count; i++) maskWords.Add(i);
        }
    }

    static bool IsAlreadyRedacted(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        string t = value.Trim().Trim('\'', '"');
        if (t.Length == 0) return true;
        if (string.Equals(t, "[REDACTED]", StringComparison.OrdinalIgnoreCase)) return true;
        bool allStar = t.Length >= 3;
        for (int i = 0; i < t.Length && allStar; i++)
        {
            char c = t[i];
            if (c is not '*' and not '•' and not '●' and not '▪' and not '·') allStar = false;
        }
        return allStar;
    }

    static bool KeyHasSegment(string key, string word)
    {
        int start = 0;
        while (start < key.Length)
        {
            int sep = key.IndexOfAny(['_', '-', '.'], start);
            int end = sep < 0 ? key.Length : sep;
            if (end - start == word.Length && string.CompareOrdinal(key, start, word, 0, word.Length) == 0) return true;
            if (sep < 0) break;
            start = sep + 1;
        }
        return false;
    }

    static bool IsSensitiveUrlKey(string key, string val)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(val)) return false;
        if (key is "token" or "access_token" or "id_token" or "refresh_token" or "secret" or "api_key" or
            "apikey" or "key" or "password" or "passwd" or "pwd" or "pass" or "auth" or "authorization" or "sig" or
            "signature" or "session" or "sessionid" or "session_id" or "sid" or "code" or "client_secret" or
            "secret_key" or "private_key" or "stream_key" or "credential" or "credentials" or "otp" or "passcode" or "pin" or
            "recovery_code" or "backup_code" or "verification_code" or "auth_code")
            return true;
        return key.Contains("token") || key.Contains("secret") || key.Contains("password") ||
               key.Contains("passwd") || key.Contains("api_key") || key.Contains("apikey") ||
               key.Contains("authorization") || KeyHasSegment(key, "auth") ||
               KeyHasSegment(key, "sig") || key.Contains("session") ||
               key.Contains("credential");
    }

    static bool IsSensitiveUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return false;
        int scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return false;
        string rest = url[(scheme + 3)..];
        int authEnd = rest.IndexOfAny(['/', '?', '#']);
        string authority = authEnd >= 0 ? rest[..authEnd] : rest;
        if (authority.Contains('@')) return true;
        int q = rest.IndexOf('?');
        int pathEnd = authEnd >= 0 ? (q > authEnd ? q : rest.Length) : rest.Length;
        if (authEnd >= 0 && pathEnd > authEnd)
        {
            string pathOnly = rest[authEnd..pathEnd];
            int hash = pathOnly.IndexOf('#');
            if (hash >= 0) pathOnly = pathOnly[..hash];
            foreach (string seg in pathOnly.Split('/', StringSplitOptions.RemoveEmptyEntries))
                if (IsSensitiveUrlPart(seg)) return true;
        }
        int hashIndex = rest.IndexOf('#');
        if (hashIndex >= 0)
        {
            string fragment = rest[(hashIndex + 1)..];
            foreach (string part in fragment.Split('&', StringSplitOptions.RemoveEmptyEntries))
                if (IsSensitiveUrlPart(part)) return true;
        }
        if (q < 0) return false;
        string query = rest[(q + 1)..];
        int qhash = query.IndexOf('#');
        if (qhash >= 0) query = query[..qhash];
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (IsSensitiveUrlPart(part)) return true;
        return false;
    }

    static bool IsSensitiveUrlPart(string part)
    {
        if (string.IsNullOrEmpty(part)) return false;
        int eq = part.IndexOf('=');
        int sepLen = 1;
        int pct = part.IndexOf("%3d", StringComparison.OrdinalIgnoreCase);
        if (eq < 0 || (pct >= 0 && pct < eq))
        {
            eq = pct;
            sepLen = 3;
        }
        if (eq <= 0) return false;
        string key = part[..eq];
        if (key.IndexOf('%') >= 0)
        {
            try { key = Uri.UnescapeDataString(key); }
            catch { }
        }
        string val = part[(eq + sepLen)..];
        return IsSensitiveUrlKey(key.ToLowerInvariant(), val);
    }

    static bool LooksHighEntropy(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        int len = value.Length;
        if (len < 12) return false;
        int upper = 0, lower = 0, digit = 0, symbol = 0, distinct = 0;
        Span<int> freq = stackalloc int[128];
        freq.Clear();
        for (int i = 0; i < len; i++)
        {
            char c = value[i];
            if (c is >= 'A' and <= 'Z') upper++;
            else if (c is >= 'a' and <= 'z') lower++;
            else if (c is >= '0' and <= '9') digit++;
            else symbol++;
            if (c < 128)
            {
                if (freq[c] == 0) distinct++;
                freq[c]++;
            }
            else
            {
                distinct++;
            }
        }
        int classes = (upper > 0 ? 1 : 0) + (lower > 0 ? 1 : 0) + (digit > 0 ? 1 : 0) + (symbol > 0 ? 1 : 0);
        if (classes < 2 || distinct < 6) return false;
        double entropy = 0.0;
        for (int i = 0; i < 128; i++)
        {
            if (freq[i] == 0) continue;
            double p = (double)freq[i] / len;
            entropy -= p * Math.Log2(p);
        }
        if (digit == 0 && symbol == 0)
        {
            if (!(upper > 0 && lower > 0 && distinct >= 8 && entropy >= 3.2)) return false;
        }
        else if (digit == 0 && upper == 0)
        {
            return false;
        }
        double minEntropy = len >= 16 ? 2.8 : 3.1;
        return entropy >= minEntropy;
    }

    static bool IsQuotePrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return false;
        for (int i = prefix.Length - 1; i >= 0; i--)
        {
            char c = prefix[i];
            if (char.IsWhiteSpace(c)) continue;
            return c is '\'' or '"';
        }
        return false;
    }

    static bool StartsWithQuote(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        string v = value.TrimStart();
        return v.Length > 0 && v[0] is '\'' or '"';
    }

    static bool StartsWithBracket(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        string v = value.TrimStart();
        return v.Length > 0 && v[0] is '[' or '(';
    }

    static bool IsCommonProseValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string t = value.Trim().Trim('\'', '"', '[', ']', '(', ')', '<', '>', ',', ';', ':', '.', '!', '?');
        if (t.Length == 0) return false;
        if (t.Length <= 2 && IsShortDigitToken(t)) return true;
        if (CommonProseValues.Contains(t)) return true;
        int start = 0;
        int tokens = 0;
        for (int i = 0; i <= t.Length; i++)
        {
            char c = i < t.Length ? t[i] : ' ';
            if (c is ' ' or '\t' or '-' or '_' or '/' or ':' or '\r' or '\n')
            {
                if (i > start)
                {
                    string tok = t[start..i].Trim('\'', '"', '[', ']', '(', ')', '<', '>', ',', ';', ':', '.');
                    if (tok.Length > 0)
                    {
                        tokens++;
                        if (!CommonProseValues.Contains(tok) && !IsShortDigitToken(tok) && !IsProseCredentialWord(tok)) return false;
                    }
                }
                start = i + 1;
            }
        }
        return tokens >= 2;
    }

    static bool IsShortDigitToken(string tok)
    {
        if (string.IsNullOrEmpty(tok) || tok.Length > 3) return false;
        for (int i = 0; i < tok.Length; i++)
            if (!char.IsAsciiDigit(tok[i])) return false;
        return true;
    }

    static bool IsShortDigitValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string t = value.Trim().Trim('\'', '"', '[', ']', '(', ')', ',', ';', ':');
        if (t.Length == 0 || t.Length > 8) return false;
        for (int i = 0; i < t.Length; i++)
            if (!char.IsAsciiDigit(t[i])) return false;
        return true;
    }

    static bool IsProseCredentialWord(string tok) =>
        tok.Equals("password", StringComparison.OrdinalIgnoreCase) ||
        tok.Equals("passwords", StringComparison.OrdinalIgnoreCase) ||
        tok.Equals("token", StringComparison.OrdinalIgnoreCase) ||
        tok.Equals("tokens", StringComparison.OrdinalIgnoreCase);

    static bool LooksSecretishValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string t = value.Trim().Trim('\'', '"', '[', ']', '(', ')', ',', ';', '.');
        if (t.Length == 0) return false;
        if (IsAlreadyRedacted(t)) return false;
        if (IsCommonProseValue(t)) return false;
        if (SecretTokenRx.IsMatch(t)) return true;
        if (LooksHighEntropy(t)) return true;
        bool hasSpace = false;
        for (int i = 0; i < t.Length; i++)
        {
            if (char.IsWhiteSpace(t[i])) { hasSpace = true; break; }
        }
        if (hasSpace)
        {
            if (t.Length <= 256) return true;
            var compact = new StringBuilder(t.Length);
            for (int i = 0; i < t.Length; i++)
                if (!char.IsWhiteSpace(t[i])) compact.Append(t[i]);
            return LooksHighEntropy(compact.ToString());
        }
        if (t.Length >= 12) return true;
        if (t.Length >= 4)
        {
            bool digit = false, symbol = false, internalUpper = false;
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i];
                if (char.IsAsciiDigit(c)) digit = true;
                else if (char.IsAsciiLetterUpper(c) && i > 0) internalUpper = true;
                else if (!char.IsAsciiLetter(c)) symbol = true;
            }
            if (digit || internalUpper) return true;
            if (symbol && t.Length >= 8) return true;
        }
        return false;
    }

    static bool LooksSecretValueLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        string t = line.Trim();
        if (t.Length > 4096) t = t[..4096];
        if (IsAlreadyRedacted(t)) return false;
        if (StartsWithQuote(t)) return true;
        if (StartsWithBracket(t) && !IsCommonProseValue(t)) return true;
        if (AuthPrefixOnlyRx.IsMatch(t)) return false;
        if (t.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return true;
        bool hasSpace = false;
        for (int i = 0; i < t.Length; i++)
        {
            if (char.IsWhiteSpace(t[i])) { hasSpace = true; break; }
        }
        if (!hasSpace) return LooksSecretishValue(t);
        if (IsCommonProseValue(t)) return false;
        if (SecretTokenRx.IsMatch(t)) return true;
        int start = 0;
        int tokens = 0;
        for (int i = 0; i <= t.Length; i++)
        {
            char c = i < t.Length ? t[i] : ' ';
            if (!char.IsWhiteSpace(c)) continue;
            if (i > start)
            {
                string tok = t[start..i].Trim('\'', '"', '[', ']', '(', ')', ',', ';', '.');
                if (tok.Length > 0)
                {
                    tokens++;
                    if (!LooksSecretishValue(tok)) return false;
                }
            }
            start = i + 1;
        }
        if (tokens == 0) return false;
        var compact = new StringBuilder(t.Length);
        for (int i = 0; i < t.Length; i++)
            if (!char.IsWhiteSpace(t[i])) compact.Append(t[i]);
        string joined = compact.ToString();
        return LooksHighEntropy(joined) || joined.Length >= 12;
    }

    static bool IsTokenText(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+' or '/' or '=')) return false;
        }
        return true;
    }

    static bool LooksLikeSecretStart(string s)
    {
        if (string.IsNullOrEmpty(s) || s.Length < 3) return false;
        if (s.StartsWith("eyJ", StringComparison.Ordinal)) return true;
        for (int i = 0; i < SecretPrefixes.Length; i++)
            if (s.StartsWith(SecretPrefixes[i], StringComparison.Ordinal)) return true;
        return false;
    }

    static bool TryGetGapPx(OcrWord a, OcrWord b, double scaleX, double scaleY, out double gap, out double height)
    {
        gap = 0;
        height = 0;
        if (a == null || b == null) return false;
        try
        {
            var ra = a.BoundingRect;
            var rb = b.BoundingRect;
            if (double.IsNaN(ra.X) || double.IsNaN(ra.Y) || double.IsNaN(ra.Width) || double.IsNaN(ra.Height) ||
                double.IsNaN(rb.X) || double.IsNaN(rb.Y) || double.IsNaN(rb.Width) || double.IsNaN(rb.Height) ||
                double.IsInfinity(ra.X) || double.IsInfinity(ra.Y) || double.IsInfinity(ra.Width) || double.IsInfinity(ra.Height) ||
                double.IsInfinity(rb.X) || double.IsInfinity(rb.Y) || double.IsInfinity(rb.Width) || double.IsInfinity(rb.Height))
                return false;
            double gapRaw = rb.X - (ra.X + ra.Width);
            double hRaw = Math.Max(ra.Height, rb.Height);
            if (hRaw <= 0) return false;
            gap = gapRaw * scaleX;
            height = hRaw * scaleY;
            return height > 0;
        }
        catch { return false; }
    }

    static bool ShouldJoinUrlWord(string prev, string next, OcrWord prevWord, OcrWord nextWord, double scaleX, double scaleY)
    {
        if (string.IsNullOrEmpty(prev) || string.IsNullOrEmpty(next)) return false;
        if (next.StartsWith("://", StringComparison.Ordinal) || next.StartsWith("//", StringComparison.Ordinal)) return true;
        for (int i = 0; i < next.Length; i++)
        {
            char c = next[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is ':' or '/' or '?' or '#' or '[' or ']' or '@' or '!' or '$' or '&' or '\'' or '(' or ')' or '*' or '+' or ',' or ';' or '=' or '%' or '.' or '_' or '~' or '-' or '\\'))
                return false;
        }
        char first = next[0];
        char last = prev[^1];
        if (first is '@' or '?' or '#' or '&' or '=' or '%' or '+' or '~' or '[' or ']') return true;
        if (first == '/' || first == '.') return next.Length > 1;
        if (last is ':' or '@' or '?' or '&' or '=' or '#' or '%' or '+' or '~') return true;
        if (last is ':' or '/')
        {
            if (next.IndexOfAny(['.', '/', '=', '?', '#', '&', ':']) >= 0) return true;
        }
        if (last is '-' or '_')
        {
            if (next.IndexOfAny(['.', '/', '=', '?', '#', '&', ':']) >= 0) return true;
        }
        if (TryGetGapPx(prevWord, nextWord, scaleX, scaleY, out double gap, out double height))
        {
            if (height > 0 && gap >= 0 && gap <= height * 0.15) return true;
            if (height > 0 && gap < 0 && gap >= -height * 0.5) return true;
        }
        return false;
    }

    static bool ShouldJoinTokenWord(string prev, string next, OcrWord prevWord, OcrWord nextWord, double scaleX, double scaleY)
    {
        if (string.IsNullOrEmpty(prev) || string.IsNullOrEmpty(next)) return false;
        if (!IsTokenText(next)) return false;
        if (LooksLikeSecretStart(prev))
        {
            // A secret-prefixed word must only absorb visually adjacent fragments, not the next
            // words of a normal sentence ("sk- is the prefix...").
            if (TryGetGapPx(prevWord, nextWord, scaleX, scaleY, out double secretGap, out double secretHeight))
                return secretHeight > 0 && secretGap >= -secretHeight * 0.5 && secretGap <= secretHeight * 0.15;
            return false;
        }
        char last = prev[^1];
        char first = next[0];
        if (last is '-' or '_' or '.' or '+' or '/' or '=') return true;
        if (first is '.' or '-' or '_') return true;
        if (TryGetGapPx(prevWord, nextWord, scaleX, scaleY, out double gap, out double height))
            return height > 0 && gap >= 0 && gap <= height * 0.15;
        return false;
    }

    static void ScanAdjacentRuns(List<WordSpan> words, HashSet<int> maskWords, double scaleX, double scaleY)
    {
        if (words == null || words.Count < 2 || maskWords == null) return;
        for (int i = 0; i < words.Count; i++)
        {
            string first = words[i].Text;
            if (string.IsNullOrEmpty(first)) continue;
            bool looksUrlStart = first.IndexOf("://", StringComparison.Ordinal) >= 0 ||
                (first.EndsWith(':') && i + 1 < words.Count && words[i + 1].Text.StartsWith("//", StringComparison.Ordinal)) ||
                (i + 1 < words.Count && words[i + 1].Text.StartsWith("://", StringComparison.Ordinal));
            if (!looksUrlStart) continue;
            string combined = first;
            int j = i;
            bool matched = IsSensitiveUrl(combined) || SecretTokenRx.IsMatch(combined);
            while (j + 1 < words.Count && combined.Length < 2048)
            {
                if (!ShouldJoinUrlWord(combined, words[j + 1].Text, words[j].Word, words[j + 1].Word, scaleX, scaleY)) break;
                j++;
                combined += words[j].Text;
                if (IsSensitiveUrl(combined) || SecretTokenRx.IsMatch(combined)) matched = true;
            }
            if (matched)
            {
                for (int k = i; k <= j; k++) maskWords.Add(k);
            }
        }
        for (int i = 0; i < words.Count; i++)
        {
            string first = words[i].Text;
            if (string.IsNullOrEmpty(first) || !LooksLikeSecretStart(first)) continue;
            string combined = first;
            int j = i;
            bool isJwt = first.StartsWith("eyJ", StringComparison.Ordinal);
            bool masked = false;
            if (!isJwt && SecretTokenRx.IsMatch(combined))
            {
                maskWords.Add(i);
                continue;
            }
            while (j + 1 < words.Count && combined.Length < 512)
            {
                string next = words[j + 1].Text;
                if (string.IsNullOrEmpty(next) || !IsTokenText(next)) break;
                if (!ShouldJoinTokenWord(combined, next, words[j].Word, words[j + 1].Word, scaleX, scaleY)) break;
                j++;
                combined += next;
                if (SecretTokenRx.IsMatch(combined))
                {
                    for (int k = i; k <= j; k++) maskWords.Add(k);
                    masked = true;
                    break;
                }
            }
            if (!masked && SecretTokenRx.IsMatch(combined))
                maskWords.Add(i);
        }
    }

    static bool PassesLuhn(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        int sum = 0, count = 0;
        bool alt = false;
        for (int i = raw.Length - 1; i >= 0; i--)
        {
            char c = raw[i];
            if (c is < '0' or > '9') continue;
            int d = c - '0';
            if (alt) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
            alt = !alt;
            count++;
        }
        return count is >= 13 and <= 19 && sum % 10 == 0;
    }

    internal static void ApplyMasks(Bitmap bmp, IReadOnlyList<Rectangle> rects, bool pixelate = false)
    {
        if (bmp == null || rects == null || rects.Count == 0) return;
        int w = bmp.Width, h = bmp.Height;
        if (w <= 0 || h <= 0) return;
        var clamped = new List<Rectangle>(rects.Count);
        for (int i = 0; i < rects.Count; i++)
        {
            var r = ClampRect(rects[i], w, h);
            if (r.Width > 0 && r.Height > 0) clamped.Add(r);
        }
        if (clamped.Count == 0) return;

        var fmt = bmp.PixelFormat;
        if (fmt is PixelFormat.Format32bppArgb or PixelFormat.Format32bppRgb or PixelFormat.Format32bppPArgb)
        {
            if (TryLockApply(bmp, clamped, pixelate, 32, fmt)) return;
        }
        else if (fmt == PixelFormat.Format24bppRgb && TryLockApply(bmp, clamped, pixelate, 24, fmt)) return;
        ApplyMasksFallback(bmp, clamped, pixelate);
    }

    static unsafe bool TryLockApply(Bitmap bmp, List<Rectangle> rects, bool pixelate, int bpp, PixelFormat lockFmt)
    {
        BitmapData data = null;
        try
        {
            data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, lockFmt);
            if (data.Scan0 == IntPtr.Zero) return false;
            byte* basePtr = (byte*)data.Scan0;
            int stride = data.Stride;
            for (int i = 0; i < rects.Count; i++)
            {
                if (pixelate) PixelateRect(basePtr, stride, rects[i], bpp);
                else FillRect(basePtr, stride, rects[i], bpp, 12, 14, 18);
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (data != null)
            {
                try { bmp.UnlockBits(data); } catch { }
            }
        }
    }

    static unsafe void FillRect(byte* basePtr, int stride, Rectangle r, int bpp, byte blue, byte green, byte red)
    {
        if (bpp == 32)
        {
            uint px = (uint)((red << 16) | (green << 8) | blue) | 0xFF000000u;
            for (int y = r.Top; y < r.Bottom; y++)
            {
                uint* row = (uint*)(basePtr + (long)y * stride) + r.Left;
                for (int x = 0; x < r.Width; x++) row[x] = px;
            }
        }
        else
        {
            for (int y = r.Top; y < r.Bottom; y++)
            {
                byte* row = basePtr + (long)y * stride + r.Left * 3;
                for (int x = 0; x < r.Width; x++)
                {
                    row[0] = blue;
                    row[1] = green;
                    row[2] = red;
                    row += 3;
                }
            }
        }
    }

    static unsafe void PixelateRect(byte* basePtr, int stride, Rectangle r, int bpp)
    {
        int block = Math.Min(14, Math.Max(6, Math.Min(r.Width, r.Height) / 4));
        if (block < 4) block = 4;
        for (int by = r.Top; by < r.Bottom; by += block)
        {
            int yEnd = Math.Min(r.Bottom, by + block);
            for (int bx = r.Left; bx < r.Right; bx += block)
            {
                int xEnd = Math.Min(r.Right, bx + block);
                long sumB = 0, sumG = 0, sumR = 0;
                int count = 0;
                for (int y = by; y < yEnd; y++)
                {
                    if (bpp == 32)
                    {
                        uint* row = (uint*)(basePtr + (long)y * stride);
                        for (int x = bx; x < xEnd; x++)
                        {
                            uint px = row[x];
                            sumB += px & 0xFF;
                            sumG += (px >> 8) & 0xFF;
                            sumR += (px >> 16) & 0xFF;
                            count++;
                        }
                    }
                    else
                    {
                        byte* row = basePtr + (long)y * stride + bx * 3;
                        for (int x = bx; x < xEnd; x++)
                        {
                            sumB += row[0];
                            sumG += row[1];
                            sumR += row[2];
                            row += 3;
                            count++;
                        }
                    }
                }
                if (count == 0) continue;
                byte b = (byte)(sumB / count);
                byte g = (byte)(sumG / count);
                byte rd = (byte)(sumR / count);
                for (int y = by; y < yEnd; y++)
                {
                    if (bpp == 32)
                    {
                        uint px = (uint)((rd << 16) | (g << 8) | b) | 0xFF000000u;
                        uint* row = (uint*)(basePtr + (long)y * stride);
                        for (int x = bx; x < xEnd; x++) row[x] = px;
                    }
                    else
                    {
                        byte* row = basePtr + (long)y * stride + bx * 3;
                        for (int x = bx; x < xEnd; x++)
                        {
                            row[0] = b;
                            row[1] = g;
                            row[2] = rd;
                            row += 3;
                        }
                    }
                }
            }
        }
    }

    static void ApplyMasksFallback(Bitmap bmp, List<Rectangle> rects, bool pixelate)
    {
        try
        {
            using var g = Graphics.FromImage(bmp);
            if (!pixelate)
            {
                using var brush = new SolidBrush(Color.FromArgb(255, 12, 14, 18));
                for (int i = 0; i < rects.Count; i++) g.FillRectangle(brush, rects[i]);
                return;
            }
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            for (int i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                int sw = Math.Max(1, r.Width / 10);
                int sh = Math.Max(1, r.Height / 10);
                using var small = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);
                using (var sg = Graphics.FromImage(small))
                    sg.DrawImage(bmp, new Rectangle(0, 0, sw, sh), r, GraphicsUnit.Pixel);
                g.DrawImage(small, r);
            }
        }
        catch (Exception ex)
        {
            // Never leave a partially masked bitmap looking successful; MaskInPlaceAsync turns this into a curtain.
            throw new InvalidOperationException("Privacy mask fallback failed.", ex);
        }
    }

    internal static void PaintPrivacyCurtain(Bitmap bmp, string reason)
    {
        if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) return;
        string msg = string.IsNullOrWhiteSpace(reason) ? "Protected content hidden" : reason.Trim();
        if (msg.Length > 120) msg = msg[..120];
        int w = bmp.Width, h = bmp.Height;
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.FromArgb(255, 12, 14, 18));
            if (w < 48 || h < 32) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            float fontPx = Math.Clamp(Math.Min(w, h) * 0.04f, 11f, 22f);
            using var font = CreateUiFont("Segoe UI Semibold", fontPx);
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter
            };
            float maxTextW = Math.Max(10f, w - 48f);
            float maxTextH = Math.Max(10f, h - 24f);
            SizeF measured = g.MeasureString(msg, font, new SizeF(maxTextW, maxTextH), format);
            float pillW = Math.Min(w - 16f, Math.Max(120f, measured.Width + 32f));
            float pillH = Math.Min(h - 16f, Math.Max(34f, measured.Height + 18f));
            if (pillW < 8f || pillH < 8f) return;

            var pillRect = new RectangleF((w - pillW) / 2f, (h - pillH) / 2f, pillW, pillH);
            using var path = new GraphicsPath();
            AddRoundedRect(path, pillRect, Math.Min(pillH / 2f, 18f));
            using var fill = new SolidBrush(Color.FromArgb(255, 26, 30, 38));
            using var border = new Pen(Color.FromArgb(255, 58, 66, 82), 1f);
            using var textBrush = new SolidBrush(Color.FromArgb(255, 230, 234, 240));
            g.FillPath(fill, path);
            g.DrawPath(border, path);
            g.DrawString(msg, font, textBrush, pillRect, format);
        }
        catch
        {
            ApplyMasks(bmp, new[] { new Rectangle(0, 0, w, h) }, false);
        }
    }

    static Font CreateUiFont(string family, float px)
    {
        try { return new Font(family, px, FontStyle.Regular, GraphicsUnit.Pixel); }
        catch { return new Font(FontFamily.GenericSansSerif, px, FontStyle.Bold, GraphicsUnit.Pixel); }
    }

    static void AddRoundedRect(GraphicsPath path, RectangleF r, float radius)
    {
        if (path == null) return;
        float d = Math.Max(1f, radius * 2f);
        if (d > r.Width) d = r.Width;
        if (d > r.Height) d = r.Height;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
    }

    internal static async Task<PrivacyMaskResult> MaskInPlaceAsync(
        Bitmap bmp, IntPtr fgHwnd, bool pixelate, bool checkPolicy, IReadOnlyList<Rectangle> extraRects, CancellationToken ct)
    {
        if (bmp == null)
            return new PrivacyMaskResult(0, false, 0, ActiveDetectorName);
        var sw = Stopwatch.StartNew();
        string detectorName = ActiveDetectorName;

        if (checkPolicy)
        {
            bool consentDenied = !ScreenConsent.IsAllowed;
            bool sensitive = !consentDenied && fgHwnd != IntPtr.Zero && PrivacyAppPolicy.IsForegroundSensitive(fgHwnd);
            if (consentDenied || sensitive)
            {
                ResetHysteresis();
                PaintPrivacyCurtain(bmp, consentDenied ? "Screen capture not allowed" : "Protected content hidden");
                sw.Stop();
                return new PrivacyMaskResult(0, true, sw.Elapsed.TotalMilliseconds, "policy");
            }
        }

        var detector = customDetector;
        List<Rectangle> detected = null;
        if (detector != null)
        {
            string customName;
            try { customName = detector.Name; } catch { customName = "Custom detector"; }
            detectorName = string.IsNullOrWhiteSpace(customName) ? "Custom detector" : customName.Trim();
            try
            {
                detected = await detector.DetectAsync(bmp, ct).ConfigureAwait(false) ?? new List<Rectangle>();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                ResetHysteresis();
                PaintPrivacyCurtain(bmp, "Detector failed - content hidden");
                sw.Stop();
                return new PrivacyMaskResult(0, true, sw.Elapsed.TotalMilliseconds, detectorName);
            }
        }
        else
        {
            detectorName = "Windows OCR";
            try
            {
                var scan = await OcrSnapper.ScanLinesAsync(bmp, ct).ConfigureAwait(false);
                if (!scan.Ok)
                {
                    ResetHysteresis();
                    PaintPrivacyCurtain(bmp, "Protected content hidden");
                    sw.Stop();
                    return new PrivacyMaskResult(0, true, sw.Elapsed.TotalMilliseconds, detectorName);
                }
                detected = FindSensitiveWordBoxes(scan.Lines, scan.ScaleX, scan.ScaleY, bmp.Width, bmp.Height);
                // Windows UWP OcrEngine drops dark-mode white-on-black monospace tokens (e.g. DATABASE_URL, keys).
                // On dark frames, run a second inverted pass and union any extra sensitive boxes found.
                if (IsDarkFrame(bmp))
                {
                    using var inv = CreateInvertedBitmap(bmp);
                    if (inv != null)
                    {
                        var invScan = await OcrSnapper.ScanLinesAsync(inv, ct, useCache: false).ConfigureAwait(false);
                        if (invScan.Ok)
                        {
                            var invBoxes = FindSensitiveWordBoxes(invScan.Lines, invScan.ScaleX, invScan.ScaleY, bmp.Width, bmp.Height);
                            if (invBoxes.Count > 0)
                            {
                                detected ??= new List<Rectangle>(invBoxes.Count);
                                detected.AddRange(invBoxes);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                ResetHysteresis();
                PaintPrivacyCurtain(bmp, "Protected content hidden");
                sw.Stop();
                return new PrivacyMaskResult(0, true, sw.Elapsed.TotalMilliseconds, detectorName);
            }
        }

        int w = bmp.Width, h = bmp.Height;
        var current = new List<Rectangle>();
        if (detected != null)
        {
            for (int i = 0; i < detected.Count; i++)
            {
                var r = ClampRect(detected[i], w, h);
                if (r.Width > 0 && r.Height > 0) current.Add(r);
            }
        }
        if (extraRects != null)
        {
            for (int i = 0; i < extraRects.Count; i++)
            {
                var r = ClampRect(extraRects[i], w, h);
                if (r.Width > 0 && r.Height > 0) current.Add(r);
            }
        }

        var merged = UpdateHysteresis(fgHwnd, current, w, h);
        if (merged.Count > 0)
        {
            try
            {
                ApplyMasks(bmp, merged, pixelate);
            }
            catch
            {
                ResetHysteresis();
                PaintPrivacyCurtain(bmp, "Protected content hidden");
                sw.Stop();
                return new PrivacyMaskResult(0, true, sw.Elapsed.TotalMilliseconds, detectorName);
            }
        }
        sw.Stop();
        return new PrivacyMaskResult(merged.Count, false, sw.Elapsed.TotalMilliseconds, detectorName);
    }

    static bool IsDarkFrame(Bitmap bmp)
    {
        if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) return false;
        int sx = Math.Max(1, bmp.Width / 20);
        int sy = Math.Max(1, bmp.Height / 20);
        long sum = 0;
        int count = 0;
        BitmapData data = null;
        try
        {
            PixelFormat fmt = bmp.PixelFormat;
            int bpp = fmt is PixelFormat.Format32bppArgb or PixelFormat.Format32bppRgb or PixelFormat.Format32bppPArgb ? 4 :
                      fmt == PixelFormat.Format24bppRgb ? 3 : 0;
            if (bpp == 0) return false;
            data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, fmt);
            unsafe
            {
                byte* ptr = (byte*)data.Scan0;
                int stride = data.Stride;
                for (int y = sy / 2; y < bmp.Height; y += sy)
                {
                    byte* row = ptr + (long)y * stride;
                    for (int x = sx / 2; x < bmp.Width; x += sx)
                    {
                        byte* p = row + x * bpp;
                        sum += (p[2] * 299 + p[1] * 587 + p[0] * 114) / 1000;
                        count++;
                    }
                }
            }
        }
        catch { return false; }
        finally { if (data != null) try { bmp.UnlockBits(data); } catch { } }
        return count > 0 && (sum / count) < 105;
    }

    static Bitmap CreateInvertedBitmap(Bitmap src)
    {
        if (src == null || src.Width <= 0 || src.Height <= 0) return null;
        Bitmap inv = null;
        try
        {
            inv = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(inv);
            var cm = new ColorMatrix(new[]
            {
                new[] { -1f, 0f, 0f, 0f, 0f },
                new[] { 0f, -1f, 0f, 0f, 0f },
                new[] { 0f, 0f, -1f, 0f, 0f },
                new[] { 0f, 0f, 0f, 1f, 0f },
                new[] { 1f, 1f, 1f, 0f, 1f }
            });
            using var ia = new ImageAttributes();
            ia.SetColorMatrix(cm);
            g.DrawImage(src, new Rectangle(0, 0, src.Width, src.Height), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
            return inv;
        }
        catch
        {
            inv?.Dispose();
            return null;
        }
    }

    static List<Rectangle> UpdateHysteresis(IntPtr fgHwnd, List<Rectangle> current, int imgW, int imgH)
    {
        long now = Environment.TickCount64;
        var key = new HysteresisKey(fgHwnd, imgW, imgH);
        lock (HysteresisGate)
        {
            if (!hysteresisHasHwnd || hysteresisHwnd != fgHwnd)
            {
                hysteresisBuckets.Clear();
                hysteresisHwnd = fgHwnd;
                hysteresisHasHwnd = true;
            }
            List<HysteresisKey> emptyKeys = null;
            foreach (var kv in hysteresisBuckets)
            {
                var list = kv.Value.Boxes;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (now - list[i].LastSeenTick > HysteresisMs)
                        list.RemoveAt(i);
                }
                if (list.Count == 0)
                {
                    emptyKeys ??= new List<HysteresisKey>();
                    emptyKeys.Add(kv.Key);
                }
            }
            if (emptyKeys != null)
            {
                for (int i = 0; i < emptyKeys.Count; i++)
                    hysteresisBuckets.Remove(emptyKeys[i]);
            }
            if (!hysteresisBuckets.ContainsKey(key) && hysteresisBuckets.Count >= HysteresisMaxKeys)
            {
                HysteresisKey oldestKey = default;
                long oldestTick = long.MaxValue;
                bool found = false;
                foreach (var kv in hysteresisBuckets)
                {
                    if (kv.Value.LastTick < oldestTick)
                    {
                        oldestTick = kv.Value.LastTick;
                        oldestKey = kv.Key;
                        found = true;
                    }
                }
                if (found) hysteresisBuckets.Remove(oldestKey);
            }
            if (!hysteresisBuckets.TryGetValue(key, out var bucket))
            {
                bucket = new HysteresisBucket();
                hysteresisBuckets[key] = bucket;
            }
            bucket.LastTick = now;
            var boxes = bucket.Boxes;
            for (int i = 0; i < current.Count; i++)
            {
                var r = current[i];
                bool matched = false;
                for (int j = 0; j < boxes.Count; j++)
                {
                    if (!Near(boxes[j].Rect, r, 16)) continue;
                    boxes[j].Rect = r;
                    boxes[j].LastSeenTick = now;
                    matched = true;
                    break;
                }
                if (!matched)
                    boxes.Add(new LiveBox { Rect = r, LastSeenTick = now });
            }
            if (boxes.Count > 1024)
                boxes.RemoveRange(0, boxes.Count - 1024);
            var merged = new List<Rectangle>(boxes.Count);
            for (int i = 0; i < boxes.Count; i++)
            {
                var r = ClampRect(boxes[i].Rect, imgW, imgH);
                if (r.Width > 0 && r.Height > 0) merged.Add(r);
            }
            return MergeRects(merged, imgW, imgH);
        }
    }
}
