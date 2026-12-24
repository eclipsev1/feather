using System.Text.RegularExpressions;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Lightning;

// Local read-only shortcut. Screen contents never become commands or free-form replies.
internal static class FastStatus
{
    static readonly Regex Query = new(
        @"^(?:what is|what's|read|tell me) (?:the )?(?<name>[a-z][a-z -]{0,42}?) (?:on (?:my |the )?screen|on (?:my |the )?display)\??$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex Field = new(
        @"^(?<label>[A-Za-z][A-Za-z -]{0,42}?)\s*:\s*(?<value>[A-Za-z]{2,20})[.,;]?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly HashSet<string> Values = new(StringComparer.OrdinalIgnoreCase)
    {
        "active","inactive","connected","disconnected","online","offline","muted","unmuted",
        "enabled","disabled","charging","discharging","full","low","normal","critical",
        "pending","paused","running","stopped","starting","ready","busy","waiting","idle",
        "complete","completed","failed","passed","canceled","cancelled","error","success",
        "green","red","white","blue","amber","yellow","orange","gray","grey","black"
    };
    static readonly Lazy<OcrEngine> Engine = new(() =>
    {
        try { return OcrEngine.TryCreateFromLanguage(new Language("en-US")) ?? OcrEngine.TryCreateFromUserProfileLanguages(); }
        catch { return null; }
    }, LazyThreadSafetyMode.ExecutionAndPublication);
    static readonly SemaphoreSlim Gate = new(1, 1);

    static string Label(string question)
    {
        if (string.IsNullOrEmpty(question) || question.Length > 96) return null;
        var match = Query.Match(question.Trim());
        if (!match.Success) return null;
        var key = match.Groups["name"].Value.Trim().ToLowerInvariant();
        return key is "connection" or "microphone" or "battery" or "status" or "state" ||
            key.EndsWith(" status", StringComparison.Ordinal) || key.EndsWith(" state", StringComparison.Ordinal)
            ? key : null;
    }

    static bool LabelMatches(string fieldLabel, string queryLabel)
    {
        if (fieldLabel.Equals(queryLabel, StringComparison.OrdinalIgnoreCase)) return true;
        if ((queryLabel is "connection" or "microphone" or "battery") &&
            fieldLabel.StartsWith(queryLabel + " ", StringComparison.OrdinalIgnoreCase)) return true;
        if (queryLabel is "status" or "state")
            return fieldLabel.EndsWith(" " + queryLabel, StringComparison.OrdinalIgnoreCase);
        if (queryLabel.EndsWith(" status", StringComparison.OrdinalIgnoreCase) &&
            fieldLabel.Equals(queryLabel[..^7], StringComparison.OrdinalIgnoreCase)) return true;
        if (queryLabel.EndsWith(" state", StringComparison.OrdinalIgnoreCase) &&
            fieldLabel.Equals(queryLabel[..^6], StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static string Resolve(string question, IEnumerable<string> lines)
    {
        var label = Label(question);
        if (label == null || lines == null) return null;
        string result = null;
        foreach (var line in lines)
        {
            if (line == null) continue;
            var text = line.Trim();
            if (text.Length == 0) continue;
            var m = Field.Match(text);
            if (!m.Success) continue;
            string fieldLabel = m.Groups["label"].Value.Trim();
            if (!LabelMatches(fieldLabel, label)) continue;
            if (result != null) return null;
            string value = m.Groups["value"].Value;
            if (!Values.Contains(value)) return null;
            result = value;
        }
        return result;
    }

    internal static async Task<string> TryReadAsync(string question, byte[] frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame == null || frame.Length == 0 || Label(question) == null || !Gate.Wait(0)) return null;
        try
        {
            return await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                var ocr = Engine.Value;
                if (ocr == null) return null;
                using var ms = new MemoryStream(frame, false);
                using var stream = ms.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
                if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 ||
                    decoder.PixelWidth > OcrEngine.MaxImageDimension ||
                    decoder.PixelHeight > OcrEngine.MaxImageDimension) return null;
                using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore).AsTask(ct);
                var result = await ocr.RecognizeAsync(bitmap).AsTask(ct);
                ct.ThrowIfCancellationRequested();
                return Resolve(question, result.Lines.Select(l => l.Text));
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; } // Optional Windows OCR unavailable or unreadable image.
        finally { Gate.Release(); }
    }
}
