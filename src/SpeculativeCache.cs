using System.Drawing;
using System.Runtime.InteropServices;

namespace Lightning;

/// <summary>
/// Non-destructive speculative pre-capture triggered during speech and right at SmartTurn commit.
/// Warms WorldState + foreground UIA elements + a ready Bitmap into a single-slot volatile buffer (valid 2.5 s)
/// so committing an utterance skips ~134-505 ms of cold snapshot setup. Never executes any input.
/// Slot identity is checked by HWND + process id + title + foreground, and any sensitive-window frame is dropped.
/// </summary>
internal static class SpeculativeCache
{
    const int SlotTtlMs = 2500;
    const int WarmBudgetMs = 900;
    const int WarmMinIntervalMs = 1200;
    const int FocusPollMs = 25;
    const int FgDebounceMs = 160;
    const int FgRetryMs = 90;
    const int FgMaxAttempts = 4;
    const uint EventSystemForeground = 0x0003;
    const uint WinEventOutOfContext = 0x0000;
    const uint WinEventSkipOwnProcess = 0x0002;

    sealed record Slot(IntPtr Hwnd, int Pid, string Title, long AtTick, WorldState.Snapshot World, List<UiaBridge.ElementInfo> Elements, Bitmap Shot, byte[] Sig64, long Epoch, byte[] Jpeg = null);

    static bool MaskAiEnabled => Environment.GetEnvironmentVariable("FEATHER_MASK_AI_SCREENSHOTS") == "1";

    static readonly object Gate = new();
    static Slot current;
    static long lastTriggerTick;
    static int inflight;
    static long epoch;

    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    static readonly object FgHookGate = new();
    static WinEventDelegate fgHookDelegate;
    static IntPtr fgHookHandle;
    static long fgSwitchEpoch;

    static int GetWindowPid(IntPtr hwnd)
    {
        try { GetWindowThreadProcessId(hwnd, out uint pid); return (int)pid; }
        catch { return 0; }
    }

    static bool IsWarmCandidate(IntPtr fg)
    {
        if (fg == IntPtr.Zero) return false;
        if (!ScreenConsent.IsAllowed) return false;
        if (Actions.ForegroundWindowOverride != null) return false;
        if (Actions.ForegroundWindow() != fg) return false;
        // PrivacyAppPolicy already treats Feather's own process/PID as sensitive.
        if (PrivacyAppPolicy.IsForegroundSensitive(fg)) return false;
        return true;
    }

    static void DropCurrent()
    {
        Slot old;
        lock (Gate)
        {
            // Bump epoch so any in-flight warm task cannot republish a dropped/stale snapshot.
            epoch++;
            old = current;
            current = null;
        }
        try { old?.Shot?.Dispose(); } catch { }
    }

    static void DropStale(long startEpoch)
    {
        Slot old = null;
        lock (Gate)
        {
            if (current != null && current.Epoch <= startEpoch)
            {
                old = current;
                current = null;
            }
        }
        try { old?.Shot?.Dispose(); } catch { }
    }

    static bool IsSlotUsable(Slot s, IntPtr fg, int maxAgeMs = SlotTtlMs)
    {
        if (s == null || fg == IntPtr.Zero || s.Hwnd != fg) return false;
        if (s.World != null && s.World.Hwnd != IntPtr.Zero && s.World.Hwnd != fg) return false;
        if (!ScreenConsent.IsAllowed) return false;
        long age = Environment.TickCount64 - s.AtTick;
        if (maxAgeMs <= 0 || age < 0 || age > Math.Min(maxAgeMs, SlotTtlMs)) return false;
        if (Actions.ForegroundWindowOverride != null) return true;
        if (!IsWindow(fg)) return false;
        if (Actions.ForegroundWindow() != fg) return false;
        if (PrivacyAppPolicy.IsForegroundSensitive(fg)) return false;
        if (GetWindowPid(fg) != s.Pid) return false;
        if (!string.Equals(Actions.WindowTitle(fg) ?? "", s.Title ?? "", StringComparison.Ordinal)) return false;
        return true;
    }

    internal static void TriggerWarmSnapshot(bool force = false)
    {
        if (Actions.ForegroundWindowOverride != null) return;
        if (!ScreenConsent.IsAllowed) { DropCurrent(); return; }
        long now = Environment.TickCount64;
        if (!force && now - Interlocked.Read(ref lastTriggerTick) < WarmMinIntervalMs) return;
        if (Interlocked.CompareExchange(ref inflight, 1, 0) != 0) return;
        Interlocked.Exchange(ref lastTriggerTick, now);
        _ = Task.Run(async () =>
        {
            Bitmap captured = null;
            byte[] sig = null;
            byte[] preEncodedJpeg = null;
            try
            {
                long startEpoch;
                lock (Gate) startEpoch = epoch;
                IntPtr fg = Actions.ForegroundWindow();
                if (!IsWarmCandidate(fg)) { DropStale(startEpoch); return; }
                string title = Actions.WindowTitle(fg) ?? "";
                int pid = GetWindowPid(fg);

                using var cts = new CancellationTokenSource(WarmBudgetMs);
                var wTask = WorldState.CaptureAsync(cts.Token);
                var uTask = UiaBridge.ListAsync(fg, SemanticGate.IsAvailable ? 48 : 40, null, cts.Token);
                var both = Task.WhenAll(wTask, uTask);
                _ = both.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                if (Actions.CaptureScreenOverride == null && IsWarmCandidate(fg) && string.Equals(Actions.WindowTitle(fg) ?? "", title, StringComparison.Ordinal))
                {
                    try
                    {
                        captured = Actions.CaptureScreen();
                        if (captured == null || captured.Width < 32 || captured.Height < 32 ||
                            !IsWarmCandidate(fg) || !string.Equals(Actions.WindowTitle(fg) ?? "", title, StringComparison.Ordinal))
                        {
                            DropStale(startEpoch);
                            cts.Cancel();
                            captured?.Dispose();
                            captured = null;
                            return;
                        }
                        sig = ClickPrewarm.ComputeThumb64x36(captured);
                        Bitmap prewarmShot = captured;
                        Bitmap maskedShot = null;
                        try
                        {
                            bool needVlmPrewarm = sig != null && (EchoVisionClient.EagerPrewarmEnabled || SwoopletClient.EagerPrewarmEnabled);
                            if (MaskAiEnabled)
                            {
                                // Never prewarm or pre-encode raw unmasked pixels: mask a clone with a short
                                // timeout and fail closed (skip prewarm and leave Jpeg null) if masking cannot finish.
                                maskedShot = (Bitmap)captured.Clone();
                                using var maskCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                                maskCts.CancelAfter(450);
                                PrivacyMaskResult maskResult = default;
                                try
                                {
                                    maskResult = await VisualPrivacyMasker.MaskInPlaceAsync(
                                        maskedShot, fg, FeatherConfig.Current.StreamerPixelate, checkPolicy: true, extraRects: null, ct: maskCts.Token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    prewarmShot = null;
                                    Program.Log("spec-warm ai-mask timed out — skipping VLM prewarm");
                                }
                                catch (Exception ex)
                                {
                                    prewarmShot = null;
                                    Program.Log("spec-warm ai-mask failed — skipping VLM prewarm: " + ex.Message);
                                }
                                if (prewarmShot != null)
                                {
                                    if (maskResult.FullCurtain || maskResult.MaskedBoxes > 0)
                                        Program.Log($"spec-warm ai-mask boxes={maskResult.MaskedBoxes} curtain={maskResult.FullCurtain} detector={maskResult.DetectorName} ms={maskResult.ElapsedMs:0.0}");
                                    if (maskResult.FullCurtain || !IsWarmCandidate(fg))
                                        prewarmShot = null;
                                    else
                                        prewarmShot = maskedShot;
                                }
                            }
                            if (prewarmShot != null)
                            {
                                if (IsWarmCandidate(fg) && string.Equals(Actions.WindowTitle(fg) ?? "", title, StringComparison.Ordinal))
                                {
                                    try { preEncodedJpeg = LiveContext.EncodeJpeg(prewarmShot, 1280, 80, fast: true); }
                                    catch { preEncodedJpeg = null; }
                                }
                                if (needVlmPrewarm && IsWarmCandidate(fg))
                                {
                                    // Both backends share one GPU slot and evict each other on start; prewarm only one.
                                    if (EchoVisionClient.EagerPrewarmEnabled && EchoVisionClient.IsAvailable)
                                        EchoVisionClient.PrewarmFrame(prewarmShot, sig);
                                    else if (SwoopletClient.EagerPrewarmEnabled && SwoopletClient.IsAvailable)
                                        SwoopletClient.PrewarmFrame(prewarmShot, sig);
                                }
                            }
                        }
                        finally
                        {
                            maskedShot?.Dispose();
                        }
                    }
                    catch
                    {
                        captured?.Dispose();
                        captured = null;
                        sig = null;
                        preEncodedJpeg = null;
                    }
                }

                // Cancel promptly on Alt-Tab instead of waiting out the full warm budget.
                while (!both.IsCompleted)
                {
                    if (Actions.ForegroundWindow() != fg ||
                        !string.Equals(Actions.WindowTitle(fg) ?? "", title, StringComparison.Ordinal))
                    {
                        DropStale(startEpoch);
                        cts.Cancel();
                        break;
                    }
                    try { await Task.Delay(FocusPollMs, cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
                if (!both.IsCompleted)
                {
                    // Give cancellation a short moment to unwind; never block on a hung provider.
                    try { await Task.WhenAny(both, Task.Delay(120)).ConfigureAwait(false); } catch { }
                }

                WorldState.Snapshot w = null;
                List<UiaBridge.ElementInfo> els = null;
                try { if (wTask.IsCompletedSuccessfully) w = wTask.Result; } catch { }
                try { if (uTask.IsCompletedSuccessfully) els = uTask.Result; } catch { }

                if (!IsWarmCandidate(fg) || !string.Equals(Actions.WindowTitle(fg) ?? "", title, StringComparison.Ordinal))
                {
                    DropStale(startEpoch);
                    return;
                }
                try
                {
                    if (SwoopletClient.RouteEnabled && els is { Count: > 0 })
                        SwoopletClient.PrewarmUiaList(els);
                }
                catch { }

                if (w == null && (els == null || els.Count == 0) && captured == null) return;

                Slot old = null;
                bool published = false;
                lock (Gate)
                {
                    if (epoch == startEpoch && IsWarmCandidate(fg))
                    {
                        old = current;
                        long newEpoch = ++epoch;
                        current = new Slot(fg, pid, title, Environment.TickCount64, w, els, captured, sig, newEpoch, preEncodedJpeg);
                        captured = null;
                        sig = null;
                        preEncodedJpeg = null;
                        published = true;
                    }
                }
                try { old?.Shot?.Dispose(); } catch { }
                if (!published) return;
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
        => StoreCore(fg, world, elements, shot, null);

    internal static void Store(IntPtr fg, WorldState.Snapshot world, List<UiaBridge.ElementInfo> elements, Bitmap shot, byte[] sig64)
        => StoreCore(fg, world, elements, shot, sig64);

    static void StoreCore(IntPtr fg, WorldState.Snapshot world, List<UiaBridge.ElementInfo> elements, Bitmap shot, byte[] sig64)
    {
        if (fg == IntPtr.Zero || (world == null && (elements == null || elements.Count == 0) && shot == null))
        {
            shot?.Dispose();
            return;
        }
        if (Actions.ForegroundWindowOverride == null)
        {
            if (!ScreenConsent.IsAllowed)
            {
                DropCurrent();
                shot?.Dispose();
                return;
            }
            IntPtr fgNow = Actions.ForegroundWindow();
            if (fgNow != fg || !IsWindow(fg) || PrivacyAppPolicy.IsForegroundSensitive(fg))
            {
                // A handoff snapshot for a window that is no longer foreground is stale; keep any
                // newer slot for the actual foreground unless that foreground itself is sensitive.
                if (fgNow == IntPtr.Zero || PrivacyAppPolicy.IsForegroundSensitive(fgNow)) DropCurrent();
                shot?.Dispose();
                return;
            }
        }
        int pid = GetWindowPid(fg);
        string title = Actions.WindowTitle(fg) ?? "";
        byte[] sig = null;
        if (shot != null)
        {
            try { sig = sig64 ?? ClickPrewarm.ComputeThumb64x36(shot); } catch { }
        }
        Slot old;
        lock (Gate)
        {
            old = current;
            long newEpoch = ++epoch;
            current = new Slot(fg, pid, title, Environment.TickCount64, world, elements, shot, sig, newEpoch);
        }
        try { old?.Shot?.Dispose(); } catch { }
    }

    internal static (WorldState.Snapshot world, List<UiaBridge.ElementInfo> elements)? PeekForWindow(IntPtr fg)
    {
        Slot s;
        bool discard = false;
        lock (Gate)
        {
            s = current;
            if (s == null) return null;
            if (!IsSlotUsable(s, fg))
            {
                current = null;
                discard = true;
            }
        }
        if (discard)
        {
            try { s.Shot?.Dispose(); } catch { }
            return null;
        }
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
        if (!IsSlotUsable(s, fg))
        {
            try { s.Shot?.Dispose(); } catch { }
            return null;
        }
        return (s.World, s.Elements, s.Shot);
    }

    /// <summary>Consumes the warm slot with its ready bitmap, 64x36 signature, and optional pre-encoded JPEG.</summary>
    internal static (WorldState.Snapshot world, List<UiaBridge.ElementInfo> elements, Bitmap shot, byte[] sig64, byte[] jpeg)? TryTakeFreshWithJpeg(IntPtr fg, int maxAgeMs = 2500)
    {
        Slot s;
        lock (Gate)
        {
            s = current;
            current = null;
        }
        if (s == null) return null;
        if (!IsSlotUsable(s, fg, maxAgeMs))
        {
            try { s.Shot?.Dispose(); } catch { }
            return null;
        }
        return (s.World, s.Elements, s.Shot, s.Sig64, s.Jpeg);
    }

    /// <summary>Consumes the warm slot with its ready bitmap and 64x36 signature so Turn 0 skips capture/UIA entirely.</summary>
    internal static (WorldState.Snapshot world, List<UiaBridge.ElementInfo> elements, Bitmap shot, byte[] sig64)? ConsumeForWindowFrame(IntPtr fg)
    {
        Slot s;
        lock (Gate)
        {
            s = current;
            current = null;
        }
        if (s == null) return null;
        if (!IsSlotUsable(s, fg))
        {
            try { s.Shot?.Dispose(); } catch { }
            return null;
        }
        return (s.World, s.Elements, s.Shot, s.Sig64);
    }

    /// <summary>
    /// Installs a lightweight foreground WinEvent hook (UI thread, out-of-context) so a debounced warm
    /// starts right after the user switches windows. Consent and privacy are checked before any work.
    /// </summary>
    internal static void StartForegroundWatcher()
    {
        if (Actions.ForegroundWindowOverride != null) return;
        lock (FgHookGate)
        {
            if (fgHookHandle != IntPtr.Zero) return;
            fgHookDelegate = OnForegroundEvent;
            IntPtr hook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero,
                fgHookDelegate, 0, 0, WinEventOutOfContext | WinEventSkipOwnProcess);
            if (hook == IntPtr.Zero)
            {
                fgHookDelegate = null;
                return;
            }
            fgHookHandle = hook;
        }
    }

    internal static void StopForegroundWatcher()
    {
        WinEventDelegate dead;
        lock (FgHookGate)
        {
            Interlocked.Increment(ref fgSwitchEpoch);
            IntPtr hook = fgHookHandle;
            fgHookHandle = IntPtr.Zero;
            dead = fgHookDelegate;
            fgHookDelegate = null;
            if (hook != IntPtr.Zero)
            {
                try { UnhookWinEvent(hook); } catch { }
            }
        }
        GC.KeepAlive(dead);
    }

    static void OnForegroundEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        try
        {
            if (hwnd == IntPtr.Zero || Actions.ForegroundWindowOverride != null) return;
            if (!ScreenConsent.IsAllowed)
            {
                DropCurrent();
                return;
            }
            if (PrivacyAppPolicy.IsForegroundSensitive(hwnd))
            {
                // Privacy shield: never pre-warm or keep a frame for a sensitive foreground window.
                DropCurrent();
                return;
            }
            if (!IsWindow(hwnd)) return;
            long switchEpoch = Interlocked.Increment(ref fgSwitchEpoch);
            _ = Task.Run(() => WarmAfterForegroundSwitchAsync(hwnd, switchEpoch));
        }
        catch { }
    }

    static bool HasFreshSlotForWindow(IntPtr fg)
    {
        lock (Gate)
            return current != null && current.Hwnd == fg && IsSlotUsable(current, fg);
    }

    static async Task WarmAfterForegroundSwitchAsync(IntPtr hwnd, long switchEpoch)
    {
        try
        {
            await Task.Delay(FgDebounceMs).ConfigureAwait(false);
            for (int attempt = 0; attempt < FgMaxAttempts; attempt++)
            {
                if (switchEpoch != Interlocked.Read(ref fgSwitchEpoch)) return;
                if (!IsWarmCandidate(hwnd)) return;
                if (HasFreshSlotForWindow(hwnd)) return;
                if (Volatile.Read(ref inflight) == 0)
                {
                    TriggerWarmSnapshot(force: true);
                    return;
                }
                await Task.Delay(FgRetryMs).ConfigureAwait(false);
            }
        }
        catch { }
    }
}
