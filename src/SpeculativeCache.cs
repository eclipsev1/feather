using System.Drawing;

namespace Lightning;

/// <summary>
/// Non-destructive speculative pre-capture triggered during speech and right at SmartTurn commit.
/// Warms WorldState + foreground UIA elements + a ready Bitmap into a single-slot volatile buffer (valid 2.5 s)
/// so committing an utterance skips ~134-505 ms of cold snapshot setup. Never executes any input.
/// </summary>
internal static class SpeculativeCache
{
    sealed record Slot(IntPtr Hwnd, long AtTick, WorldState.Snapshot World, List<UiaBridge.ElementInfo> Elements, Bitmap Shot);

    static readonly object Gate = new();
    static volatile Slot current;
    static long lastTriggerTick;
    static int inflight;

    internal static void TriggerWarmSnapshot(bool force = false)
    {
        if (Actions.ForegroundWindowOverride != null || !ScreenConsent.IsAllowed) return;
        long now = Environment.TickCount64;
        if (!force && now - Interlocked.Read(ref lastTriggerTick) < 1200) return;
        if (Interlocked.CompareExchange(ref inflight, 1, 0) != 0) return;
        Interlocked.Exchange(ref lastTriggerTick, now);
        _ = Task.Run(async () =>
        {
            Bitmap captured = null;
            try
            {
                IntPtr fg = Actions.ForegroundWindow();
                if (fg == IntPtr.Zero || Actions.WindowMatches(fg, "feather", "feather") || PrivacyAppPolicy.IsForegroundSensitive(fg)) return;
                using var cts = new CancellationTokenSource(900);
                var wTask = WorldState.CaptureAsync(cts.Token);
                var uTask = UiaBridge.ListAsync(fg, SemanticGate.IsAvailable ? 48 : 40, null, cts.Token);
                if (Actions.CaptureScreenOverride == null)
                {
                    try
                    {
                        captured = Actions.CaptureScreen();
                        if (captured != null && (EchoVisionClient.EagerPrewarmEnabled || SwoopletClient.EagerPrewarmEnabled))
                        {
                            var sig = ClickPrewarm.ComputeThumb64x36(captured);
                            if (EchoVisionClient.EagerPrewarmEnabled) EchoVisionClient.PrewarmFrame(captured, sig);
                            if (SwoopletClient.EagerPrewarmEnabled) SwoopletClient.PrewarmFrame(captured, sig);
                        }
                    }
                    catch { captured?.Dispose(); captured = null; }
                }
                await Task.WhenAll(wTask, uTask).ConfigureAwait(false);
                var w = await wTask.ConfigureAwait(false);
                var els = await uTask.ConfigureAwait(false);
                if (SwoopletClient.RouteEnabled && els is { Count: > 0 })
                    SwoopletClient.PrewarmUiaList(els);
                Slot old;
                lock (Gate)
                {
                    old = current;
                    current = new Slot(fg, Environment.TickCount64, w, els, captured);
                    captured = null;
                }
                old?.Shot?.Dispose();
            }
            catch { }
            finally
            {
                captured?.Dispose();
                Interlocked.Exchange(ref inflight, 0);
            }
        });
    }

    internal static void Store(IntPtr fg, WorldState.Snapshot world, List<UiaBridge.ElementInfo> elements, Bitmap shot = null)
    {
        if (fg == IntPtr.Zero || (world == null && (elements == null || elements.Count == 0) && shot == null))
        {
            shot?.Dispose();
            return;
        }
        Slot old;
        lock (Gate)
        {
            old = current;
            current = new Slot(fg, Environment.TickCount64, world, elements, shot);
        }
        old?.Shot?.Dispose();
    }

    internal static (WorldState.Snapshot world, List<UiaBridge.ElementInfo> elements)? PeekForWindow(IntPtr fg)
    {
        Slot s;
        lock (Gate) s = current;
        if (s == null || s.Hwnd != fg || Environment.TickCount64 - s.AtTick > 2500)
            return null;
        return (s.World, s.Elements);
    }

    internal static (WorldState.Snapshot world, List<UiaBridge.ElementInfo> elements, Bitmap shot)? ConsumeForWindow(IntPtr fg)
    {
        Slot s;
        lock (Gate)
        {
            s = current;
            current = null;
        }
        if (s == null) return null;
        if (s.Hwnd != fg || Environment.TickCount64 - s.AtTick > 2500)
        {
            s.Shot?.Dispose();
            return null;
        }
        return (s.World, s.Elements, s.Shot);
    }
}
