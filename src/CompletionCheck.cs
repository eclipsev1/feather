using System.Drawing;

namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's CompletionCheck.
/// Checks an optional "expect" visible-text condition locally via UIA + Windows OCR (0 cloud tokens),
/// eliminating the extra pendingVerify cloud round-trip (~1.5 s saved per multi-step task).
/// </summary>
internal static class CompletionCheck
{
    internal static async Task<bool?> VerifyLocalAsync(
        IntPtr hwnd, Bitmap shot, IReadOnlyList<UiaBridge.ElementInfo> elements, string expectText, CancellationToken ct)
    {
        string want = (expectText ?? "").Trim();
        if (want.Length < 2) return null;
        // 1. Instant UIA element text check (~0 ms).
        if (elements != null)
        {
            foreach (var el in elements)
                if ((el.Name ?? "").Contains(want, StringComparison.OrdinalIgnoreCase))
                    return true;
        }
        // 2. Check active window title (~0 ms).
        if (Actions.ForegroundWindowOverride == null && hwnd != IntPtr.Zero)
        {
            string title = Actions.WindowTitle(hwnd) ?? "";
            if (title.Contains(want, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        // 3. Free local Windows OCR check (~15 ms CPU, 0 MB VRAM).
        if (shot != null)
        {
            var hit = await OcrSnapper.FindTextInRegionAsync(shot, want, null, null, ct).ConfigureAwait(false);
            if (hit != null && hit.Score >= 65) return true;
        }
        return false;
    }
}
