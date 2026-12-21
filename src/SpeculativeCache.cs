namespace Lightning;

/// <summary>
/// Non-destructive speculative pre-capture triggered once real speech exceeds ~400 ms.
/// Warms WorldState + foreground UIA elements into a single-slot volatile buffer (valid 2.5 s)
/// so committing an utterance skips ~120-200 ms of cold snapshot setup. Never executes any input.
/// </summary>
internal static class SpeculativeCache
{
    sealed record Slot(IntPtr Hwnd, long AtTick, WorldState.Snapshot World, List<UiaBridge.ElementInfo> Elements);

    static readonly object Gate = new();
    static volatile Slot current;
    static long lastTriggerTick;
    static int inflight;

    internal static void TriggerWarmSnapshot()
    {
        if (Actions.ForegroundWindowOverride != null || !ScreenConsent.IsAllowed) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastTriggerTick) < 1200) return;
        if (Interlocked.CompareExchange(ref inflight, 1, 0) != 0) return;
        Interlocked.Exchange(ref lastTriggerTick, now);
        _ = Task.Run(async () =>
        {
            try
            {
                IntPtr fg = Actions.ForegroundWindow();
                if (fg == IntPtr.Zero || Actions.WindowMatches(fg, "feather", "feather") || PrivacyAppPolicy.IsForegroundSensitive(fg)) return;
                using var cts = new CancellationTokenSource(900);
                var wTask = WorldState.CaptureAsync(cts.Token);
                var uTask = UiaBridge.ListAsync(fg, SemanticGate.IsAvailable ? 48 : 36, null, cts.Token);
                // Continuous local-eyes pre-warm while user is still speaking (Swooplet 3 GB or Echo 6 GB).
                if ((EchoVisionClient.EagerPrewarmEnabled || SwoopletClient.EagerPrewarmEnabled) && Actions.CaptureScreenOverride == null)
                {
                    try
                    {
                        using var shot = Actions.CaptureScreen();
                        if (shot != null)
                        {
                            var sig = ClickPrewarm.ComputeThumb64x36(shot);
                            if (EchoVisionClient.EagerPrewarmEnabled) EchoVisionClient.PrewarmFrame(shot, sig);
                            if (SwoopletClient.EagerPrewarmEnabled) SwoopletClient.PrewarmFrame(shot, sig);
                        }
                    }
                    catch { }
                }
                await Task.WhenAll(wTask, uTask).ConfigureAwait(false);
                var w = await wTask.ConfigureAwait(false);
                var els = await uTask.ConfigureAwait(false);
                if (SwoopletClient.RouteEnabled && els is { Count: > 0 })
                    SwoopletClient.PrewarmUiaList(els);
                lock (Gate) current = new Slot(fg, Environment.TickCount64, w, els);
            }
            catch { }
            finally { Interlocked.Exchange(ref inflight, 0); }
        });
    }

    internal static (WorldState.Snapshot world, List<UiaBridge.ElementInfo> elements)? ConsumeForWindow(IntPtr fg)
    {
        Slot s;
        lock (Gate)
        {
            s = current;
            current = null;
        }
        if (s == null || s.Hwnd != fg || Environment.TickCount64 - s.AtTick > 2500)
            return null;
        return (s.World, s.Elements);
    }
}
