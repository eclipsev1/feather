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
        @"^(?<label>[A-Za-z][A-Za-z -]{0,42}):\s*(?<value>[A-Za-z]{2,20})$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly HashSet<string> Values = new(StringComparer.OrdinalIgnoreCase)
    {
        "active","inactive","connected","disconnected","online","offline","muted","unmuted",
        "enabled","disabled","charging","discharging","full","low","normal","critical",
        "pending","paused","running","stopped","starting","ready","busy","waiting","idle",
        "complete","completed","failed","passed","canceled","cancelled","error","success",
        "green","red","white","blue","amber","yellow","orange","gray","grey","black"
    };
    static readonly Lazy<OcrEngine> Engine = new(() => OcrEngine.TryCreateFromLanguage(new Language("en-US")));
    static readonly SemaphoreSlim Gate = new(1,1);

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

    internal static string Resolve(string question, IEnumerable<string> lines)
    {
        var label = Label(question);
        if (label == null) return null;
        string result = null;
        foreach (var line in lines)
        {
            var text = line.Trim();
            if (!text.Contains(label, StringComparison.OrdinalIgnoreCase)) continue;
            var m = Field.Match(text);
            if (result != null || !m.Success ||
                !label.Equals(m.Groups["label"].Value,StringComparison.OrdinalIgnoreCase)) return null;
            result = m.Groups["value"].Value;
            if (!Values.Contains(result)) return null;
        }
        return result;
    }

    internal static async Task<string> TryReadAsync(string question, byte[] frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame == null || Label(question) == null || !Gate.Wait(0)) return null;
        try
        {
            return await Task.Run(async () =>
            {
                var ocr = Engine.Value;
                if (ocr == null) return null;
                using var stream = new MemoryStream(frame, false).AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
                if (decoder.PixelWidth > OcrEngine.MaxImageDimension ||
                    decoder.PixelHeight > OcrEngine.MaxImageDimension) return null;
                using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore).AsTask(ct);
                var result = await ocr.RecognizeAsync(bitmap).AsTask(ct);
                ct.ThrowIfCancellationRequested();
                return Resolve(question, result.Lines.Select(l => l.Text));
            },ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; } // Optional Windows OCR unavailable or unreadable image.
        finally { Gate.Release(); }
    }
}
