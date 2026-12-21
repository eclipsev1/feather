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
                if (fg == IntPtr.Zero || Actions.WindowMatches(fg, "feather", "feather")) return;
                using var cts = new CancellationTokenSource(900);
                var wTask = WorldState.CaptureAsync(cts.Token);
                var uTask = UiaBridge.ListAsync(fg, SemanticGate.IsAvailable ? 48 : 36, null, cts.Token);
                // Echo PlannerLookahead.warm_for_speech: prefill local vision KV cache while user is still speaking.
                if (EchoVisionClient.EagerPrewarmEnabled && Actions.CaptureScreenOverride == null)
                {
                    try
                    {
                        using var shot = Actions.CaptureScreen();
                        if (shot != null)
                        {
                            var sig = ClickPrewarm.ComputeThumb64x36(shot);
                            EchoVisionClient.PrewarmFrame(shot, sig);
                        }
                    }
                    catch { }
                }
                await Task.WhenAll(wTask, uTask).ConfigureAwait(false);
                var w = await wTask.ConfigureAwait(false);
                var els = await uTask.ConfigureAwait(false);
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
