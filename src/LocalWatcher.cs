namespace Lightning;

/// <summary>
/// Ported from MIT-licensed Benson's LocalWatcherManager.
/// Zero-token local background watcher polling DXGI/OCR every 1.5 s (auto-expires after 30 min).
/// Example: "tell me when download complete appears".
/// </summary>
internal static class LocalWatcher
{
    static readonly object Gate = new();
    static CancellationTokenSource activeCts;
    static string activeLabel = "";

    internal static bool IsWatching { get { lock (Gate) return activeCts != null && !activeCts.IsCancellationRequested; } }
    internal static string ActiveLabel { get { lock (Gate) return activeLabel; } }

    internal static void Stop()
    {
        CancellationTokenSource old;
        lock (Gate)
        {
            old = activeCts;
            activeCts = null;
            activeLabel = "";
        }
        try { old?.Cancel(); } catch { }
        try { old?.Dispose(); } catch { }
    }

    internal static void StartForText(string targetText, Action<string> onTriggered)
    {
        Stop();
        string needle = (targetText ?? "").Trim();
        if (needle.Length < 2) return;
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        lock (Gate)
        {
            activeCts = cts;
            activeLabel = $"watching for '{needle}'";
        }
        Program.Log($"LocalWatcher started: '{needle}'");
        _ = Task.Run(async () =>
        {
            var ct = cts.Token;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                    if (!ScreenConsent.IsAllowed) continue;
                    using var shot = Actions.CaptureScreen();
                    var hit = await OcrSnapper.FindTextInRegionAsync(shot, needle, null, null, ct).ConfigureAwait(false);
                    if (hit != null && hit.Score >= 78)
                    {
                        string msg = $"Spotted \"{needle}\" on screen.";
                        Program.Log("LocalWatcher triggered: " + msg);
                        Stop();
                        AnnotationBoard.I?.ShowResponse(msg);
                        onTriggered?.Invoke(msg);
                        return;
                    }
                }
            }
            catch { }
            finally { Stop(); }
        }, cts.Token);
    }
}
