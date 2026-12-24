using System.Drawing;

namespace Lightning;

/// <summary>
/// Zero-token local background watcher for "tell me when X appears".
/// Adaptive polling: fast while pixels change, exponential backoff to a slow heartbeat when static,
/// and OCR only on changed frames or to confirm a pending hit (never on unchanged frames).
/// Auto-expires after 30 minutes; strict generation/CTS ownership prevents stale loops from firing.
/// </summary>
internal static class LocalWatcher
{
    const int MinPollMs = 90;
    const int MaxPollMs = 1500;
    const int MinOcrIntervalMs = 140;
    const int StaticHeartbeatMs = 6000;
    const int ConfirmScore = 78;
    const int ImmediateScore = 88;
    const int WatchMinutes = 30;
    const double MotionThreshold = 0.0012;

    static readonly object Gate = new();
    static CancellationTokenSource activeCts;
    static string activeLabel = "";
    static long activeSinceTick;
    static long generation;

    internal static event Action StateChanged;

    internal static bool IsWatching { get { lock (Gate) return activeCts != null && !activeCts.IsCancellationRequested; } }
    internal static string ActiveLabel { get { lock (Gate) return activeLabel; } }
    internal static string ActiveSummary { get { lock (Gate) return SummaryLocked(); } }

    static string SummaryLocked()
    {
        if (activeCts == null || activeCts.IsCancellationRequested || activeLabel.Length == 0) return "";
        long elapsed = Math.Max(0, (Environment.TickCount64 - activeSinceTick) / 1000);
        return elapsed > 0 ? $"{activeLabel} ({elapsed}s elapsed)" : activeLabel;
    }

    /// <summary>Lightweight thread-safe snapshot of the active background watch, or empty when none is running.</summary>
    internal static string GetActiveStatusSummary() { lock (Gate) return SummaryLocked(); }

    static string SafeDisplayText(string value, int max)
    {
        string safe = PrivacyRedactor.SanitizeUntrustedScreenData(PrivacyRedactor.RedactText(value ?? ""));
        safe = safe.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        if (safe.Length <= max) return safe;
        int cut = max;
        if (cut > 0 && char.IsHighSurrogate(safe[cut - 1])) cut--;
        return safe[..cut];
    }

    static void RaiseStateChanged()
    {
        Action handlers = StateChanged;
        if (handlers == null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); } catch { }
        }
    }

    internal static void Stop()
    {
        CancellationTokenSource old;
        bool had;
        lock (Gate)
        {
            had = activeCts != null;
            generation++;
            old = activeCts;
            activeCts = null;
            activeLabel = "";
            activeSinceTick = 0;
        }
        try { old?.Cancel(); } catch { }
        try { old?.Dispose(); } catch { }
        if (had) RaiseStateChanged();
    }

    // Returns true only when this loop still owned the watcher and atomically claimed the trigger,
    // so a replaced or manually stopped watch can never publish an overlapping stale message.
    static bool StopIfCurrent(CancellationTokenSource cts, long gen)
    {
        bool owned;
        lock (Gate)
        {
            owned = ReferenceEquals(activeCts, cts) && generation == gen;
            if (owned)
            {
                activeCts = null;
                activeLabel = "";
                activeSinceTick = 0;
                generation++;
            }
        }
        if (!owned) return false;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
        RaiseStateChanged();
        return true;
    }

    internal static void StartForText(string targetText, Action<string> onTriggered)
    {
        string needle = (targetText ?? "").Trim();
        string displayNeedle = SafeDisplayText(needle, 120);
        if (displayNeedle.Length == 0) displayNeedle = "target";
        CancellationTokenSource old, cts = null;
        long gen = 0;
        CancellationToken token = default;
        bool stateChanged;
        lock (Gate)
        {
            // Atomic replace: a concurrent StartForText can never leave an orphaned loop owning the watcher.
            generation++;
            old = activeCts;
            activeCts = null;
            activeLabel = "";
            activeSinceTick = 0;
            if (needle.Length >= 2)
            {
                cts = new CancellationTokenSource();
                cts.CancelAfter(TimeSpan.FromMinutes(WatchMinutes));
                activeCts = cts;
                activeLabel = $"watching for '{displayNeedle}'";
                activeSinceTick = Environment.TickCount64;
                gen = generation;
                token = cts.Token;
            }
            stateChanged = old != null || cts != null;
        }
        try { old?.Cancel(); } catch { }
        try { old?.Dispose(); } catch { }
        if (stateChanged) RaiseStateChanged();
        if (cts == null) return;
        Program.Log($"LocalWatcher started: '{displayNeedle}'");
        try
        {
        _ = Task.Run(async () =>
        {
            CancellationToken ct = token;
            byte[] prevThumb = null;
            int pollMs = MinPollMs;
            long lastOcrAt = 0;
            long nextOcrAllowedAt = 0;
            long lastTileScanAt = 0;
            string pendingText = null;
            int pendingHits = 0;
            int stableFrames = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (!ScreenConsent.IsAllowed)
                    {
                        prevThumb = null;
                        pendingText = null;
                        pendingHits = 0;
                        stableFrames = 0;
                        pollMs = MaxPollMs;
                        await Task.Delay(MaxPollMs, ct).ConfigureAwait(false);
                        continue;
                    }
                    if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
                    {
                        // Privacy shield: never cache, diff, or OCR a sensitive foreground window.
                        prevThumb = null;
                        pendingText = null;
                        pendingHits = 0;
                        stableFrames = 0;
                        pollMs = MaxPollMs;
                        await Task.Delay(MaxPollMs, ct).ConfigureAwait(false);
                        continue;
                    }

                    Bitmap shot;
                    try { shot = Actions.CaptureScreen(); }
                    catch
                    {
                        prevThumb = null;
                        pendingText = null;
                        pendingHits = 0;
                        pollMs = MaxPollMs;
                        await Task.Delay(MaxPollMs, ct).ConfigureAwait(false);
                        continue;
                    }

                    using (shot)
                    {
                        if (shot == null || shot.Width < 16 || shot.Height < 16)
                        {
                            prevThumb = null;
                            pendingText = null;
                            pendingHits = 0;
                            pollMs = MaxPollMs;
                            await Task.Delay(MaxPollMs, ct).ConfigureAwait(false);
                            continue;
                        }

                        // Close the capture->process privacy race (Alt-Tab while the grab was in flight).
                        if (!ScreenConsent.IsAllowed ||
                            (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow())))
                        {
                            prevThumb = null;
                            pendingText = null;
                            pendingHits = 0;
                            stableFrames = 0;
                            pollMs = MaxPollMs;
                            await Task.Delay(MaxPollMs, ct).ConfigureAwait(false);
                            continue;
                        }

                        byte[] thumb = AgentLoop.DownsampleGray(shot);
                        bool first = prevThumb == null;
                        double delta = first ? 1.0 : AgentLoop.FrameDelta(prevThumb, thumb);
                        WaitPolicy.NoteVisualDelta(delta);
                        bool changed = first || delta >= MotionThreshold;
                        if (changed)
                        {
                            prevThumb = thumb;
                            stableFrames = 0;
                            pollMs = MinPollMs;
                        }
                        else
                        {
                            stableFrames++;
                            pollMs = Math.Min(MaxPollMs, (pollMs * 3) / 2 + 25);
                        }

                        long now = Environment.TickCount64;
                        bool settled = stableFrames >= 2;
                        bool pending = pendingText != null;
                        bool dueHeartbeat = now - lastOcrAt >= StaticHeartbeatMs;
                        bool shouldOcr = (changed || pending || dueHeartbeat) && now >= nextOcrAllowedAt;
                        if (shouldOcr)
                        {
                            long ocrStartedAt = now;
                            lastOcrAt = ocrStartedAt;
                            nextOcrAllowedAt = ocrStartedAt + MinOcrIntervalMs;
                            var hit = await OcrSnapper.FindTextInRegionAsync(shot, needle, null, null, ct).ConfigureAwait(false);
                            if (ct.IsCancellationRequested) break;
                            // On >1080p desktops the full-frame OCR pass is downscaled to MaxImageDimension and can
                            // drop 10px UI labels. Once the frame settles, fall back to overlapping native-scale
                            // quadrants (4 OCR passes, throttled) so small text on 2K/4K screens is still found.
                            bool tileEligible = stableFrames >= 2 && (shot.Width > 2000 || shot.Height > 1200);
                            bool tileSkipped = false;
                            if (hit == null && tileEligible)
                            {
                                long tileThrottle = pendingText != null ? 160 : 1000;
                                if (ocrStartedAt - lastTileScanAt >= tileThrottle)
                                {
                                    lastTileScanAt = ocrStartedAt;
                                    hit = await FindTiledAsync(shot, needle, ct).ConfigureAwait(false);
                                    if (ct.IsCancellationRequested) break;
                                }
                                else if (pendingText != null) tileSkipped = true;
                            }
                            if (!ScreenConsent.IsAllowed ||
                                (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow())))
                            {
                                prevThumb = null;
                                pendingText = null;
                                pendingHits = 0;
                                stableFrames = 0;
                                pollMs = MaxPollMs;
                                await Task.Delay(MaxPollMs, ct).ConfigureAwait(false);
                                continue;
                            }
                            if (hit != null && hit.Score >= ConfirmScore && !HitIsSelf(hit, needle))
                            {
                                // Require either a high-confidence hit or repeated agreement across frames;
                                // a settled frame confirms on the second hit, animated video needs three.
                                bool samePending = pendingText != null &&
                                    string.Equals(pendingText.Trim(), (hit.Text ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
                                bool confirmed = hit.Score >= ImmediateScore ||
                                                 (settled && samePending && pendingHits >= 1) ||
                                                 (samePending && pendingHits >= 2);
                                if (confirmed)
                                {
                                    if (!ScreenConsent.IsAllowed ||
                                        (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow())))
                                    {
                                        prevThumb = null;
                                        pendingText = null;
                                        pendingHits = 0;
                                        stableFrames = 0;
                                        pollMs = MaxPollMs;
                                        await Task.Delay(MaxPollMs, ct).ConfigureAwait(false);
                                        continue;
                                    }
                                    if (ct.IsCancellationRequested) return;
                                    if (!StopIfCurrent(cts, gen)) return;
                                    string msg = $"Spotted \"{displayNeedle}\" on screen.";
                                    Program.Log("LocalWatcher triggered: " + msg);
                                    try { AnnotationBoard.I?.ShowResponse(msg); } catch { }
                                    try { onTriggered?.Invoke(msg); } catch { }
                                    return;
                                }
                                if (samePending) pendingHits++;
                                else { pendingText = hit.Text ?? ""; pendingHits = 1; }
                                pollMs = Math.Min(pollMs, 140);
                                nextOcrAllowedAt = Environment.TickCount64 + 80;
                            }
                            else if (!tileSkipped)
                            {
                                pendingText = null;
                                pendingHits = 0;
                            }
                            else
                            {
                                // Keep the pending tiled hit alive until the throttled tile pass can re-confirm it.
                                pollMs = MinPollMs;
                                nextOcrAllowedAt = Environment.TickCount64 + 80;
                            }
                        }
                    }

                    await Task.Delay(Math.Max(MinPollMs, pollMs), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally { StopIfCurrent(cts, gen); }
        }, CancellationToken.None);
        }
        catch
        {
            StopIfCurrent(cts, gen);
        }
    }

    static async Task<OcrSnapper.OcrMatch> FindTiledAsync(Bitmap shot, string needle, CancellationToken ct)
    {
        int w = shot.Width, h = shot.Height;
        int halfW = (w + 1) / 2, halfH = (h + 1) / 2;
        int overlap = 64;
        int tileW = Math.Min(w, halfW + overlap);
        int tileH = Math.Min(h, halfH + overlap);
        OcrSnapper.OcrMatch best = null;
        for (int ty = 0; ty < 2; ty++)
        {
            int y = ty == 0 ? 0 : Math.Max(0, h - tileH);
            for (int tx = 0; tx < 2; tx++)
            {
                ct.ThrowIfCancellationRequested();
                int x = tx == 0 ? 0 : Math.Max(0, w - tileW);
                var roi = new Rectangle(x, y, Math.Min(tileW, w - x), Math.Min(tileH, h - y));
                if (roi.Width < 32 || roi.Height < 32) continue;
                var m = await OcrSnapper.FindTextInRegionAsync(shot, needle, roi, null, ct).ConfigureAwait(false);
                if (m != null && (best == null || m.Score > best.Score)) best = m;
                if (best != null && best.Score >= ImmediateScore) return best;
            }
        }
        return best;
    }

    static bool HitIsSelf(OcrSnapper.OcrMatch hit, string needle)
    {
        if (hit == null) return true;
        if (AgentLoop.IsOwnCursorLabel(hit.Text, needle)) return true;
        if (AgentLoop.IsOnFeatherOrb(hit.X, hit.Y)) return true;
        Rectangle b = hit.Bounds;
        if (b.Width > 0 && b.Height > 0)
        {
            int l = b.Left, t = b.Top, r = b.Right - 1, bot = b.Bottom - 1;
            if (AgentLoop.IsOnFeatherOrb(l, t) || AgentLoop.IsOnFeatherOrb(r, t) ||
                AgentLoop.IsOnFeatherOrb(l, bot) || AgentLoop.IsOnFeatherOrb(r, bot))
                return true;
        }
        return false;
    }
}
