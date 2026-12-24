using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Lightning;

/// <summary>
/// High-refresh click-through, capture-excluded companion cursor adapting Echo's MIT animation system
/// (deegolol/echo overlay.rs, MIT License) in Feather's sleek black/white/gold palette:
/// - Damped spring companion, quadratic arc flights, tangent-aligned banking tilt, 12-dot comet trail
/// - Dual concentric landing ripple, completion green burst ring, dampened error shake, resting breath
/// - Glossy gradient body + dark outer hairline + diagonal bevel + sweeping Thinking shimmer band
/// - 40 playful rotating Thinking words ("Connecting dots…", "Mapping it out…") with 0.28s alpha crossfade + text shimmer
/// - Typewriter speech bubble beside the cursor (22 ms/char, capped 0.9 s, edge-flip, lift fade, question persistence)
/// - Single clean bubble-or-pill rule; scoped timeBeginPeriod(1) at ~120 Hz + unconditional SPI_SETCURSORS restore.
/// </summary>
internal static class FeatherCursor
{
    const uint SPI_SETCURSORS = 0x0057;
    // Hide ALL 16 standard Windows cursor IDs while Feather's companion cursor is visible so hover/link/resize pointers never double up.
    static readonly uint[] HiddenCursorIds =
    {
        32512, 32513, 32514, 32515, 32516,
        32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651, 32652, 32653
    };
    static readonly object SystemCursorGate = new();
    static readonly byte[] BlankAndMask = Enumerable.Repeat((byte)0xFF, 128).ToArray();
    static readonly byte[] BlankXorMask = new byte[128];

    [DllImport("user32.dll")]
    static extern IntPtr CreateCursor(IntPtr hInst, int xHotSpot, int yHotSpot, int nWidth, int nHeight, byte[] pvANDPlane, byte[] pvXORPlane);

    [DllImport("user32.dll")]
    static extern bool SetSystemCursor(IntPtr hcur, uint id);

    [DllImport("user32.dll")]
    static extern bool DestroyCursor(IntPtr hCursor);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint uPeriod);

    internal static readonly string[] ThinkingWords =
    {
        "Thinking…", "Pondering…", "Scheming…", "Tinkering…", "Plotting…",
        "Brewing…", "Noodling…", "Figuring…", "Mapping it out…", "Connecting dots…",
        "Sketching…", "Untangling…", "Cooking…", "Wrangling…", "Calibrating…",
        "Crunching…", "Assembling…", "Hatching a plan…", "Sleuthing…", "Mulling…",
        "Conjuring…", "Orchestrating…", "Juggling…", "Decoding…", "Weaving…",
        "Puzzling…", "Polishing…", "Charting…", "Spinning up…", "Lining up shots…",
        "Sifting clues…", "Checking angles…", "Tracing paths…", "Connecting wires…", "Tuning gears…",
        "Reading the room…", "Sorting pieces…", "Focusing in…", "Drafting moves…", "Setting the stage…",
    };

    enum CursorState { Idle, Thinking, Working, Waiting, Done, Error }

    internal readonly record struct FlightData(PointF Start, PointF Control, PointF End, double DurationS, double StartS)
    {
        internal static FlightData Plan(PointF start, PointF end, double nowS, double durationS, double dpiScale)
        {
            double dx = end.X - start.X, dy = end.Y - start.Y;
            double dist = Math.Max(0.001, Math.Sqrt(dx * dx + dy * dy));
            double midX = (start.X + end.X) * 0.5, midY = (start.Y + end.Y) * 0.5;
            double nx = -dy / dist, ny = dx / dist;
            if (ny > 0 || (ny == 0 && nx > 0)) { nx = -nx; ny = -ny; }
            double pts = dist / Math.Max(0.5, dpiScale);
            double lift = Math.Min(pts * 0.22, 95.0) * dpiScale;
            return new FlightData(
                start,
                new PointF((float)(midX + nx * lift), (float)(midY + ny * lift)),
                end,
                Math.Max(0.09, durationS),
                nowS);
        }

        internal double Progress(double tS) => Math.Clamp((tS - StartS) / DurationS, 0.0, 1.0);
        internal bool Finished(double tS) => tS >= StartS + DurationS;

        internal PointF PointAt(double e)
        {
            double omt = 1.0 - e;
            return new PointF(
                (float)(omt * omt * Start.X + 2.0 * omt * e * Control.X + e * e * End.X),
                (float)(omt * omt * Start.Y + 2.0 * omt * e * Control.Y + e * e * End.Y));
        }

        internal (float tx, float ty) TangentAt(double e) =>
            ((float)(2.0 * (1.0 - e) * (Control.X - Start.X) + 2.0 * e * (End.X - Control.X)),
             (float)(2.0 * (1.0 - e) * (Control.Y - Start.Y) + 2.0 * e * (End.Y - Control.Y)));

        internal List<(PointF pt, float size, float alpha)> Trail(double tS)
        {
            var dots = new List<(PointF, float, float)>(12);
            FillTrail(tS, dots);
            return dots;
        }

        internal void FillTrail(double tS, List<(PointF pt, float size, float alpha)> dots)
        {
            dots.Clear();
            if (Finished(tS)) return;
            const int n = 12;
            for (int i = 1; i <= n; i++)
            {
                double at = tS - i * 0.022;
                if (at <= StartS) break;
                double k = (i - 1) / (double)(n - 1);
                dots.Add((PointAt(Actions.EaseInOutCubic(Progress(at))), (float)(7.5 - 6.2 * k), (float)(0.52 * (1.0 - k))));
            }
        }
    }

    const int FadeInMs = 110;
    const int FadeOutMs = 280;
    const int ClickAnimMs = 560;
    const double ThinkCycleS = 1.8;
    const double ThinkFadeS = 0.28;

    static int systemCursorHidden;
    static int exitHooksRegistered;
    static int cursorWatchdogStarted;
    static readonly AutoResetEvent cursorWatchdogWake = new(false);
    static long lastTickAtMs;
    static long lastRenderErrorLogAt;
    static bool hiResTimerActive;

    static readonly object Gate = new();
    static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    static Control marshal;
    static System.Windows.Forms.Timer timer;
    static LayerWindow window;
    static bool initialized;
    static bool disposed;
    static bool active;
    static bool speedMode;
    static CursorState state = CursorState.Idle;
    static string statusLabel = "";
    static long showStartAt;
    static long holdUntil;
    static double stateChangedS;
    static double thinkStartedS;
    static ulong thinkSeed = 0x9E3779B97F4A7C15UL;

    static FlightData? flight;
    static PointF? snapTarget;
    static double clickAtS = -10;
    static bool clickRight;
    static PointF clickOrigin;
    static double burstAtS = -10;
    static double errorAtS = -10;

    static string bubbleText = "";
    static double bubbleStartS;
    static double bubbleExpireS = double.PositiveInfinity;
    static bool bubblePersistent;

    // UI-thread physics state.
    static double lastTickS;
    static PointF springTip = new(float.NaN, float.NaN);
    static PointF springVel;
    static float tiltDeg;
    static float arrowScale = 1f;
    static Font pillFont;
    static Font bubbleFont;
    static float cachedFontDpi;
    static volatile float lastDpi = 1f;
    static GraphicsPath cachedArrowPath;
    static float cachedArrowDpi;
    static readonly List<(PointF pt, float size, float alpha)> trailBuf = new(12);
    static int lastRenderKey;
    static bool hasLastRender;
    static volatile bool timerEnabledFlag;

    internal static bool Active
    {
        get
        {
            lock (Gate)
                return active || Environment.TickCount64 < holdUntil || (bubbleText.Length > 0 && (bubblePersistent || Clock.Elapsed.TotalSeconds < bubbleExpireS + 0.45));
        }
    }

    internal static int ThinkingWordIndex(ulong seed, int slot, int len)
    {
        if (len <= 1) return 0;
        ulong h = seed + (ulong)slot * 0x9E3779B97F4A7C15UL;
        h ^= h >> 30;
        h *= 0xBF58476D1CE4E5B9UL;
        h ^= h >> 27;
        h *= 0x94D049BB133111EBUL;
        h ^= h >> 31;
        int idx = (int)(h % (ulong)len);
        if (slot > 0 && idx == ThinkingWordIndex(seed, slot - 1, len))
            idx = (idx + 1) % len;
        return idx;
    }

    internal static bool SameWords(string a, string b)
    {
        string Norm(string s) => new string((s ?? "").ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Trim();
        string na = Norm(a), nb = Norm(b);
        return na.Length > 0 && nb.Length > 0 && (na == nb || na.StartsWith(nb) || nb.StartsWith(na));
    }

    internal static (float x, float y, bool flipped) PlaceBubble(
        float gx, float gy, float bw, float bh, float gap, float tail, float margin, Rectangle work)
    {
        float minX = work.Left + margin;
        float maxX = Math.Max(minX, work.Right - margin - bw);
        float minY = work.Top + margin;
        float maxY = Math.Max(minY, work.Bottom - margin - bh);
        float rightX = gx + gap + tail;
        float leftX = gx - gap - tail - bw;
        bool flip = rightX + bw > work.Right - margin && leftX >= minX;
        float bx = Math.Clamp(flip ? leftX : rightX, minX, maxX);
        float cy = gy - bh * 0.5f;
        float rawY = cy + bh > work.Bottom - margin ? Math.Min(gy - bh - gap * 0.5f, maxY)
            : cy < minY ? Math.Max(gy + gap * 0.5f, minY) : cy;
        float by = Math.Clamp(rawY, minY, maxY);
        return (bx, by, flip || bx + bw * 0.5f < gx);
    }

    static (float x, float y) PlacePill(float gx, float gy, float pw, float ph, float belowDy, float aboveDy, float margin, Rectangle work)
    {
        float minX = work.Left + margin;
        float maxX = Math.Max(minX, work.Right - margin - pw);
        float minY = work.Top + margin;
        float maxY = Math.Max(minY, work.Bottom - margin - ph);
        float px = Math.Clamp(gx - pw * 0.5f, minX, maxX);
        float belowY = gy + belowDy - ph * 0.5f;
        float py = belowY + ph > work.Bottom - margin
            ? Math.Clamp(gy - aboveDy - ph * 0.5f, minY, maxY)
            : Math.Clamp(belowY, minY, maxY);
        return (px, py);
    }

    internal static void Initialize()
    {
        lock (Gate)
        {
            if (initialized || disposed) return;
            initialized = true;
        }
        try
        {
            try { SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0); } catch { }
            if (Interlocked.CompareExchange(ref exitHooksRegistered, 1, 0) == 0)
            {
                AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreSystemCursor();
                AppDomain.CurrentDomain.UnhandledException += (_, _) => RestoreSystemCursor();
                Application.ApplicationExit += (_, _) => RestoreSystemCursor();
            }
            marshal = new Control();
            marshal.CreateControl();
            timer = new System.Windows.Forms.Timer { Interval = 8 };
            timer.Tick += (_, _) => TickUi();
        }
        catch (Exception ex)
        {
            Program.Log("FeatherCursor init: " + ex.Message);
        }
    }

    static void PostUi(Action action)
    {
        if (disposed || !initialized) return;
        var host = marshal;
        if (host == null || host.IsDisposed || !host.IsHandleCreated) return;
        try
        {
            if (host.InvokeRequired) host.BeginInvoke(action);
            else action();
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    static void HideSystemCursor()
    {
        // Never blank the 16 global OS cursors by default: any crash or force-kill leaves the user with an invisible pointer.
        if (Environment.GetEnvironmentVariable("FEATHER_HIDE_OS_CURSOR") != "1") return;
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        lock (SystemCursorGate)
        {
            if (Interlocked.CompareExchange(ref systemCursorHidden, 1, 0) != 0) return;
            bool anySet = false;
            foreach (uint id in HiddenCursorIds)
            {
                IntPtr h = CreateCursor(IntPtr.Zero, 0, 0, 32, 32, BlankAndMask, BlankXorMask);
                if (h == IntPtr.Zero) continue;
                if (SetSystemCursor(h, id)) anySet = true;
                else DestroyCursor(h);
            }
            if (!anySet) Interlocked.Exchange(ref systemCursorHidden, 0);
            else
            {
                Interlocked.Exchange(ref lastTickAtMs, Environment.TickCount64);
                StartCursorWatchdog();
                cursorWatchdogWake.Set();
            }
        }
    }

    static void StartCursorWatchdog()
    {
        if (Interlocked.CompareExchange(ref cursorWatchdogStarted, 1, 0) != 0) return;
        try
        {
            var thread = new Thread(CursorWatchdogLoop) { IsBackground = true, Name = "Feather.CursorWatchdog" };
            thread.Start();
        }
        catch { Interlocked.Exchange(ref cursorWatchdogStarted, 0); }
    }

    // The 16 standard system cursors are blanked while the companion arrow is visible. If the UI thread stalls or dies
    // without running cleanup, the user would be left with no visible pointer: restore the real cursors after 2.5 s of silence.
    static void CursorWatchdogLoop()
    {
        while (true)
        {
            // Sleep with no timeout while no system cursor is hidden: zero idle wakeups.
            if (Volatile.Read(ref systemCursorHidden) != 1)
            {
                cursorWatchdogWake.WaitOne();
                continue;
            }
            if (cursorWatchdogWake.WaitOne(250)) continue;
            if (Volatile.Read(ref systemCursorHidden) != 1) continue;
            long lastTick = Interlocked.Read(ref lastTickAtMs);
            if (Environment.TickCount64 - lastTick <= 2500) continue;
            RestoreSystemCursor();
            Program.Log("cursor watchdog restored system cursors after UI stall");
        }
    }

    internal static void RestoreSystemCursor()
    {
        lock (SystemCursorGate)
        {
            if (Interlocked.Exchange(ref systemCursorHidden, 0) != 1) return;
            try { SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0); } catch { }
            // Wake the watchdog so it drops back to its no-timeout wait immediately instead of polling once more.
            cursorWatchdogWake.Set();
        }
    }

    internal static void SetActive(bool on, bool fast = false, string tag = null)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        bool startNeeded = false;
        double nowS = Clock.Elapsed.TotalSeconds;
        long nowMs = Environment.TickCount64;
        lock (Gate)
        {
            if (disposed) return;
            speedMode = fast;
            if (on)
            {
                bool wasActive = active;
                string prevLabel = statusLabel;
                CursorState prevState = state;
                if (!active && nowMs >= holdUntil + FadeOutMs) showStartAt = nowMs;
                active = true;
                holdUntil = Math.Max(holdUntil, nowMs + 900);
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    SetStateLocked(CursorState.Working, tag.Trim(), nowS);
                }
                else if (state is CursorState.Idle or CursorState.Done or CursorState.Error)
                {
                    SetStateLocked(CursorState.Thinking, "", nowS);
                }
                startNeeded = !wasActive || !timerEnabledFlag || prevState != state || prevLabel != statusLabel;
            }
            else if (active)
            {
                active = false;
                if (state is CursorState.Thinking or CursorState.Working)
                    SetStateLocked(CursorState.Idle, "", nowS);
                holdUntil = Math.Max(holdUntil, nowMs + (bubbleText.Length > 0 ? 450 : 600));
            }
        }
        if (startNeeded) PostUi(EnsureRunningUi);
        // Never restore the OS cursor here while the companion arrow is still fading out / showing a bubble;
        // HideUi() restores it cleanly the moment the companion window hides (and Restore() restores immediately on user takeover).
    }

    static void SetStateLocked(CursorState next, string label, double nowS)
    {
        if (next != state)
        {
            state = next;
            stateChangedS = nowS;
            if (next == CursorState.Thinking)
            {
                thinkStartedS = nowS;
                thinkSeed = thinkSeed * 6364136223846793005UL + (1442695040888963407UL ^ (ulong)BitConverter.DoubleToInt64Bits(nowS));
            }
        }
        statusLabel = label ?? "";
    }

    internal static void Pulse(string tag = null, int holdMs = 950, bool? fast = null)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        double nowS = Clock.Elapsed.TotalSeconds;
        long nowMs = Environment.TickCount64;
        lock (Gate)
        {
            if (disposed || !initialized) return;
            if (!active && nowMs >= holdUntil + FadeOutMs) showStartAt = nowMs;
            if (fast.HasValue) speedMode = fast.Value;
            if (!string.IsNullOrWhiteSpace(tag))
            {
                bubbleText = "";
                bubblePersistent = false;
                bubbleExpireS = double.PositiveInfinity;
                SetStateLocked(CursorState.Working, tag.Trim(), nowS);
            }
            holdUntil = Math.Max(holdUntil, nowMs + Math.Clamp(holdMs, 260, 2600));
        }
        PostUi(EnsureRunningUi);
    }

    internal static void NotifyFlight(int fromX, int fromY, int toX, int toY, int durationMs)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        double nowS = Clock.Elapsed.TotalSeconds;
        long nowMs = Environment.TickCount64;
        lock (Gate)
        {
            if (disposed || !initialized) return;
            if (!active && nowMs >= holdUntil + FadeOutMs) showStartAt = nowMs;
            bubbleText = "";
            bubblePersistent = false;
            bubbleExpireS = double.PositiveInfinity;
            float dpi = lastDpi;
            flight = FlightData.Plan(new PointF(fromX, fromY), new PointF(toX, toY), nowS, Math.Max(0.01, durationMs / 1000.0), dpi);
            snapTarget = null;
            holdUntil = Math.Max(holdUntil, nowMs + Math.Max(900, durationMs + 500));
        }
        PostUi(EnsureRunningUi);
    }

    internal static void NotifyFlight(int fromX, int fromY, float ctrlX, float ctrlY, int toX, int toY, int durationMs)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        double nowS = Clock.Elapsed.TotalSeconds;
        long nowMs = Environment.TickCount64;
        lock (Gate)
        {
            if (disposed || !initialized) return;
            if (!active && nowMs >= holdUntil + FadeOutMs) showStartAt = nowMs;
            bubbleText = "";
            bubblePersistent = false;
            bubbleExpireS = double.PositiveInfinity;
            flight = new FlightData(new PointF(fromX, fromY), new PointF(ctrlX, ctrlY), new PointF(toX, toY), Math.Max(0.01, durationMs / 1000.0), nowS);
            snapTarget = null;
            holdUntil = Math.Max(holdUntil, nowMs + Math.Max(900, durationMs + 500));
        }
        PostUi(EnsureRunningUi);
    }

    internal static void NotifyLanded(int x, int y)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        long nowMs = Environment.TickCount64;
        lock (Gate)
        {
            if (disposed || !initialized) return;
            flight = null;
            snapTarget = new PointF(x, y);
            holdUntil = Math.Max(holdUntil, nowMs + 850);
        }
        PostUi(EnsureRunningUi);
    }

    internal static void NotifyClick(int x, int y, bool right = false)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        double nowS = Clock.Elapsed.TotalSeconds;
        long nowMs = Environment.TickCount64;
        lock (Gate)
        {
            if (disposed || !initialized) return;
            if (!active && nowMs >= holdUntil + FadeOutMs) showStartAt = nowMs;
            // End any in-flight animation and snap arrow to click origin so the visual cursor never clicks halfway there.
            flight = null;
            snapTarget = new PointF(x, y);
            clickAtS = nowS;
            clickRight = right;
            clickOrigin = new PointF(x, y);
            holdUntil = Math.Max(holdUntil, nowMs + 850);
        }
        PostUi(EnsureRunningUi);
    }

    /// <summary>Echo-style typewriter speech bubble beside the cursor. Persistent when ending with '?'.</summary>
    internal static void Say(string text)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        string trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > 260) return;
        double nowS = Clock.Elapsed.TotalSeconds;
        long nowMs = Environment.TickCount64;
        lock (Gate)
        {
            if (disposed || !initialized) return;
            if (!active && nowMs >= holdUntil + FadeOutMs) showStartAt = nowMs;
            bool isQ = trimmed.EndsWith('?') || trimmed.EndsWith('？');
            if (bubbleText.Length > 0 && SameWords(bubbleText, trimmed))
            {
                if (trimmed.Length > bubbleText.Length) bubbleText = trimmed;
            }
            else
            {
                bubbleText = trimmed;
                bubbleStartS = nowS;
            }
            bubblePersistent = isQ;
            if (isQ)
            {
                SetStateLocked(CursorState.Waiting, "", nowS);
                bubbleExpireS = double.PositiveInfinity;
                holdUntil = Math.Max(holdUntil, nowMs + 12_000);
            }
            else
            {
                bubbleExpireS = nowS + 5.2;
                if (state is CursorState.Idle or CursorState.Done or CursorState.Thinking)
                    SetStateLocked(CursorState.Idle, "", nowS);
                holdUntil = Math.Max(holdUntil, nowMs + 5600);
            }
        }
        PostUi(EnsureRunningUi);
    }

    internal static void Finish(bool ok)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        double nowS = Clock.Elapsed.TotalSeconds;
        long nowMs = Environment.TickCount64;
        lock (Gate)
        {
            if (disposed || !initialized) return;
            if (bubblePersistent) return;
            if (ok)
            {
                burstAtS = nowS;
                if (bubbleText.Length == 0) SetStateLocked(CursorState.Done, "Done", nowS);
                holdUntil = Math.Max(holdUntil, nowMs + (bubbleText.Length > 0 ? 5400 : 950));
            }
            else
            {
                errorAtS = nowS;
                SetStateLocked(CursorState.Error, "Stopped", nowS);
                holdUntil = Math.Max(holdUntil, nowMs + 1250);
            }
        }
        PostUi(EnsureRunningUi);
    }

    internal static void Restore()
    {
        RestoreSystemCursor();
        lock (Gate)
        {
            active = false;
            holdUntil = 0;
            flight = null;
            bubbleText = "";
            bubblePersistent = false;
            bubbleExpireS = double.PositiveInfinity;
            state = CursorState.Idle;
            statusLabel = "";
        }
        PostUi(HideUi);
    }

    internal static void Dispose()
    {
        RestoreSystemCursor();
        lock (Gate)
        {
            if (disposed) return;
            disposed = true;
            active = false;
            holdUntil = 0;
        }
        try
        {
            var host = marshal;
            if (host != null && !host.IsDisposed && host.IsHandleCreated)
            {
                if (host.InvokeRequired) host.BeginInvoke(DisposeUi);
                else DisposeUi();
            }
            else DisposeUi();
        }
        catch { }
    }

    static void EnsureRunningUi()
    {
        if (disposed || timer == null) return;
        if (!timer.Enabled)
        {
            if (!hiResTimerActive && timeBeginPeriod(1) == 0) hiResTimerActive = true;
            lastTickS = Clock.Elapsed.TotalSeconds;
            hasLastRender = false;
            timerEnabledFlag = true;
            timer.Start();
        }
        TickUi();
    }

    static void HideUi()
    {
        try
        {
            RestoreSystemCursor();
            timerEnabledFlag = false;
            hasLastRender = false;
            timer?.Stop();
            if (hiResTimerActive) { timeEndPeriod(1); hiResTimerActive = false; }
            if (window != null && !window.IsDisposed && window.Visible) window.Hide();
            tiltDeg = 0;
            arrowScale = 1f;
            springTip = new PointF(float.NaN, float.NaN);
            springVel = PointF.Empty;
        }
        catch { }
    }

    static void DisposeUi()
    {
        if (hiResTimerActive) { try { timeEndPeriod(1); } catch { } hiResTimerActive = false; }
        try { timer?.Stop(); timer?.Dispose(); timer = null; } catch { }
        try { window?.Dispose(); window = null; } catch { }
        try { pillFont?.Dispose(); pillFont = null; } catch { }
        try { bubbleFont?.Dispose(); bubbleFont = null; } catch { }
        try { cachedArrowPath?.Dispose(); cachedArrowPath = null; cachedArrowDpi = 0; } catch { }
        cachedFontDpi = 0;
        hasLastRender = false;
        timerEnabledFlag = false;
        try { marshal?.Dispose(); marshal = null; } catch { }
    }

    /// <summary>Builds the rounded boomerang pointer silhouette (tip at 0,0).</summary>
    internal static GraphicsPath BuildPointerPath(float scale)
    {
        float s = scale;
        var path = new GraphicsPath();
        var tip = new PointF(0f, 0f);
        var topWing = new PointF(21.5f * s, 9.2f * s);
        var notch = new PointF(12.2f * s, 13.8f * s);
        var botWing = new PointF(8.6f * s, 22.8f * s);

        path.AddBezier(
            new PointF(tip.X + 0.6f * s, tip.Y + 4.4f * s),
            new PointF(tip.X - 0.8f * s, tip.Y - 0.6f * s),
            new PointF(tip.X - 0.6f * s, tip.Y - 0.8f * s),
            new PointF(tip.X + 4.4f * s, tip.Y + 1.4f * s));
        path.AddLine(new PointF(tip.X + 4.4f * s, tip.Y + 1.4f * s), new PointF(topWing.X - 2.6f * s, topWing.Y - 1.1f * s));
        path.AddBezier(
            new PointF(topWing.X - 2.6f * s, topWing.Y - 1.1f * s),
            new PointF(topWing.X + 2.2f * s, topWing.Y + 0.9f * s),
            new PointF(topWing.X + 1.6f * s, topWing.Y + 3.0f * s),
            new PointF(topWing.X - 2.6f * s, topWing.Y + 3.6f * s));
        path.AddBezier(
            new PointF(topWing.X - 2.6f * s, topWing.Y + 3.6f * s),
            new PointF(notch.X + 2.0f * s, notch.Y - 0.6f * s),
            new PointF(notch.X + 0.5f * s, notch.Y - 0.1f * s),
            new PointF(notch.X - 0.5f * s, notch.Y + 1.8f * s));
        path.AddBezier(
            new PointF(notch.X - 0.5f * s, notch.Y + 1.8f * s),
            new PointF(botWing.X + 2.4f * s, botWing.Y - 3.6f * s),
            new PointF(botWing.X + 2.2f * s, botWing.Y + 1.4f * s),
            new PointF(botWing.X - 1.6f * s, botWing.Y + 0.7f * s));
        path.AddBezier(
            new PointF(botWing.X - 1.6f * s, botWing.Y + 0.7f * s),
            new PointF(botWing.X - 3.2f * s, botWing.Y + 0.3f * s),
            new PointF(botWing.X - 4.0f * s, botWing.Y - 2.6f * s),
            new PointF(tip.X + 0.6f * s, tip.Y + 4.4f * s));
        path.CloseFigure();
        return path;
    }

    static GraphicsPath RoundedRect(RectangleF r, float rad)
    {
        float d = Math.Min(rad * 2f, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void TickUi()
    {
        if (disposed) { HideUi(); return; }
        bool isActive, fast, isRightClick, bPersist;
        CursorState st;
        string sLabel, bText;
        long startAt, until;
        double stChS, thStartS, cAtS, bAtS, eAtS, bubStartS, bubExpS;
        ulong thSeed;
        PointF cOrigin;
        FlightData? curFlight;
        PointF? pendingSnap;

        double nowS = Clock.Elapsed.TotalSeconds;
        long nowMs = Environment.TickCount64;
        lock (Gate)
        {
            isActive = active;
            fast = speedMode;
            st = state;
            sLabel = statusLabel;
            startAt = showStartAt;
            until = holdUntil;
            stChS = stateChangedS;
            thStartS = thinkStartedS;
            thSeed = thinkSeed;
            cAtS = clickAtS;
            isRightClick = clickRight;
            cOrigin = clickOrigin;
            bAtS = burstAtS;
            eAtS = errorAtS;
            curFlight = flight;
            pendingSnap = snapTarget;
            snapTarget = null;
            bText = bubbleText;
            bubStartS = bubbleStartS;
            bubExpS = bubbleExpireS;
            bPersist = bubblePersistent;
            if (!bPersist && bText.Length > 0 && nowS >= bubExpS + 0.4)
            {
                bubbleText = "";
                bText = "";
            }
        }

        float dt = lastTickS > 0 ? Math.Clamp((float)(nowS - lastTickS), 0.004f, 0.05f) : 0.008f;
        lastTickS = nowS;

        bool hasBubble = bText.Length > 0;
        byte alpha;
        if (isActive || hasBubble || nowMs < until)
        {
            float inT = Math.Clamp((nowMs - startAt) / (float)FadeInMs, 0f, 1f);
            float easeIn = 1f - (1f - inT) * (1f - inT) * (1f - inT);
            alpha = (byte)Math.Clamp((int)Math.Round(255f * easeIn), 0, 255);
        }
        else
        {
            long over = nowMs - until;
            if (over >= FadeOutMs) { HideUi(); return; }
            float outT = Math.Clamp(over / (float)FadeOutMs, 0f, 1f);
            alpha = (byte)Math.Clamp((int)Math.Round(255f * (1f - outT * outT)), 0, 255);
            if (alpha == 0) { HideUi(); return; }
        }

        var rawPt = Actions.Cursor();
        PointF tipPos;
        bool hasTrail = false;
        if (curFlight is FlightData fl)
        {
            double u = fl.Progress(nowS);
            double e = Actions.EaseInOutCubic(u);
            tipPos = fl.PointAt(e);
            var (tx, ty) = fl.TangentAt(e);
            double deg = Math.Atan2(ty, tx) * (180.0 / Math.PI) + 135.0;
            while (deg > 180.0) deg -= 360.0;
            while (deg < -180.0) deg += 360.0;
            double w = Math.Sin(Math.PI * u);
            tiltDeg = (float)Math.Clamp(deg * w, -40.0, 40.0);
            arrowScale = (float)(1.0 + 0.12 * w);
            fl.FillTrail(nowS, trailBuf);
            hasTrail = trailBuf.Count > 0;
            springTip = tipPos;
            springVel = PointF.Empty;
            if (fl.Finished(nowS))
            {
                lock (Gate) { if (flight.HasValue && flight.Value.StartS == fl.StartS) flight = null; }
                tiltDeg = 0f;
                arrowScale = 1f;
            }
        }
        else
        {
            double recentClickAge = nowS - cAtS;
            if (pendingSnap is PointF snapPt)
            {
                springTip = snapPt;
                springVel = PointF.Empty;
                tiltDeg = 0f;
                arrowScale = 1f;
            }
            else if (float.IsNaN(springTip.X)) springTip = new PointF(rawPt.X, rawPt.Y);
            else if ((isActive && st is CursorState.Working) || (recentClickAge >= 0 && recentClickAge < 0.35))
            {
                // Snap tightly while actively clicking/dragging (or just after a click) so visual tip == real hotspot.
                springTip = new PointF(rawPt.X, rawPt.Y);
                springVel = PointF.Empty;
            }
            else
            {
                // Damped spring companion following cursor smoothly.
                const float k = 120f;
                float damp = 2f * MathF.Sqrt(k) * 0.72f;
                float ax = k * (rawPt.X - springTip.X) - damp * springVel.X;
                float ay = k * (rawPt.Y - springTip.Y) - damp * springVel.Y;
                springVel = new PointF(springVel.X + ax * dt, springVel.Y + ay * dt);
                springTip = new PointF(springTip.X + springVel.X * dt, springTip.Y + springVel.Y * dt);
            }
            tipPos = springTip;
            float targetTilt = Math.Clamp(springVel.X * 0.012f, -12f, 12f);
            tiltDeg += (targetTilt - tiltDeg) * (1f - MathF.Exp(-dt * 14f));
            arrowScale += (1f - arrowScale) * (1f - MathF.Exp(-dt * 16f));
        }

        // Tactile click squish & spring bounce.
        double clickAge = nowS - cAtS;
        bool clicking = clickAge >= 0 && clickAge < ClickAnimMs / 1000.0;
        float pressScale = 1f;
        if (clicking)
        {
            float ct = (float)(clickAge / (ClickAnimMs / 1000.0));
            if (ct < 0.18f)
            {
                float k = ct / 0.18f;
                pressScale = 1f - 0.15f * (1f - (1f - k) * (1f - k));
            }
            else
            {
                float k = (ct - 0.18f) / 0.82f;
                pressScale = 0.85f + 0.15f * (1f - MathF.Exp(-5.5f * k) * MathF.Cos(7.5f * k));
            }
        }

        // Resting breath & error shake.
        double restT = nowS - stChS - 1.6;
        float breath = (curFlight == null && restT > 0) ? (float)((1.0 - Math.Cos(Math.PI * 2.0 * restT / 3.6)) * 0.5) : 0f;
        double errAge = nowS - eAtS;
        float shakeX = (errAge >= 0 && errAge < 0.4)
            ? (float)(6.0 * Math.Sin(errAge / 0.4 * 3.0 * Math.PI * 2.0) * (1.0 - errAge / 0.4))
            : 0f;

        try
        {
            window ??= new LayerWindow(clickThrough: true);
            float dpi = LayerWindow.DpiScaleAt(tipPos.X, tipPos.Y);
            if (dpi <= 0f) dpi = Math.Clamp(window.DeviceDpi / 96f, 1f, 3f);
            lastDpi = dpi;
            if (pillFont == null || bubbleFont == null || Math.Abs(dpi - cachedFontDpi) > 0.01f)
            {
                pillFont?.Dispose();
                bubbleFont?.Dispose();
                pillFont = new Font("Segoe UI Semibold", 11.5f * dpi, GraphicsUnit.Pixel);
                bubbleFont = new Font("Segoe UI", 12.8f * dpi, GraphicsUnit.Pixel);
                cachedFontDpi = dpi;
                hasLastRender = false;
            }
            if (cachedArrowPath == null || Math.Abs(dpi - cachedArrowDpi) > 0.01f)
            {
                cachedArrowPath?.Dispose();
                cachedArrowPath = BuildPointerPath(dpi * 1.12f);
                cachedArrowDpi = dpi;
                hasLastRender = false;
            }

            bool showPill = !hasBubble && st != CursorState.Idle;
            bool wide = hasBubble || showPill || hasTrail;
            int winW = (int)Math.Round((wide ? 540 : 120) * dpi);
            int winH = (int)Math.Round((wide ? 300 : 120) * dpi);
            int anchorX = (int)Math.Round(tipPos.X - winW * 0.5f);
            int anchorY = (int)Math.Round(tipPos.Y - winH * 0.5f);
            var bounds = new Rectangle(anchorX, anchorY, winW, winH);
            double burstAge = nowS - bAtS;
            bool bursting = burstAge >= 0 && burstAge < 0.6;
            bool shaking = errAge >= 0 && errAge < 0.4;
            bool shimmer = showPill && st == CursorState.Thinking && string.IsNullOrEmpty(sLabel);
            bool typing = hasBubble && (nowS - bubStartS) < Math.Min(0.9, Math.Max(1, bText.Length) * 0.022) + 0.05;
            bool fadingBubble = hasBubble && !bPersist && nowS >= bubExpS;
            bool moving = curFlight.HasValue || MathF.Abs(springVel.X) > 0.5f || MathF.Abs(springVel.Y) > 0.5f || MathF.Abs(tiltDeg) > 0.1f;
            bool animated = moving || hasTrail || clicking || bursting || shaking || alpha < 255 || fadingBubble || breath > 0.001f || shimmer || typing;
            int desiredInterval = (moving || hasTrail || clicking || bursting || shaking || alpha < 255 || fadingBubble) ? 8
                : (shimmer || typing) ? 16 : 33;
            if (timer != null && timer.Interval != desiredInterval) timer.Interval = desiredInterval;
            int renderKey = HashCode.Combine(bounds, alpha, fast, st, sLabel, bText, (int)(breath * 200), (int)(arrowScale * 200));
            if (!animated && hasLastRender && renderKey == lastRenderKey && window.Visible)
            {
                Interlocked.Exchange(ref lastTickAtMs, Environment.TickCount64);
                return;
            }
            lastRenderKey = renderKey;
            hasLastRender = !animated;
            var work = Screen.FromPoint(new Point((int)tipPos.X, (int)tipPos.Y)).WorkingArea;

            Color accentA = fast ? Color.FromArgb(255, 232, 148) : Color.FromArgb(148, 224, 255);
            Color accentB = fast ? Color.FromArgb(245, 178, 52) : Color.FromArgb(52, 172, 235);
            Color accentDeep = fast ? Color.FromArgb(182, 112, 14) : Color.FromArgb(24, 112, 186);
            Color rippleCol = isRightClick ? Color.FromArgb(165, 198, 255) : accentB;

            window.Present(bounds, g =>
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                // 1) 12-dot gradient comet trail connecting flight path to cursor tip.
                if (hasTrail)
                {
                    int n = trailBuf.Count;
                    for (int i = 0; i < n; i++)
                    {
                        var (pt, sz, a) = trailBuf[i];
                        float u = n > 1 ? i / (float)(n - 1) : 0f;
                        int cr = (int)(accentA.R + (accentDeep.R - accentA.R) * u);
                        int cg = (int)(accentA.G + (accentDeep.G - accentA.G) * u);
                        int cb = (int)(accentA.B + (accentDeep.B - accentA.B) * u);
                        float lx = pt.X - bounds.Left;
                        float ly = pt.Y - bounds.Top;
                        float r = sz * dpi * 0.5f;
                        using var dotB = new SolidBrush(Color.FromArgb(Math.Clamp((int)(a * 255), 0, 255), cr, cg, cb));
                        g.FillEllipse(dotB, lx - r, ly - r, r * 2f, r * 2f);
                    }
                }

                // 2) Dual concentric landing ripple.
                if (clicking)
                {
                    float q = Math.Clamp((float)(clickAge / (ClickAnimMs / 1000.0)), 0f, 1f);
                    float rx = cOrigin.X - bounds.Left;
                    float ry = cOrigin.Y - bounds.Top;
                    float easeOut = 1f - MathF.Pow(1f - q, 3f);
                    float r1 = (5f + 28f * easeOut) * dpi;
                    int a1 = (int)Math.Round(205f * (1f - q) * (1f - q));
                    if (a1 > 2)
                    {
                        using var p1 = new Pen(Color.FromArgb(a1, rippleCol), Math.Max(1.2f, 2.3f * (1f - 0.5f * easeOut) * dpi));
                        g.DrawEllipse(p1, rx - r1, ry - r1, r1 * 2f, r1 * 2f);
                    }
                    if (q > 0.14f)
                    {
                        float k2 = Math.Clamp((q - 0.14f) / 0.86f, 0f, 1f);
                        float r2 = (3f + 16f * (1f - MathF.Pow(1f - k2, 3f))) * dpi;
                        int a2 = (int)Math.Round(155f * (1f - k2));
                        if (a2 > 2)
                        {
                            using var p2 = new Pen(Color.FromArgb(a2, Color.White), Math.Max(1f, 1.3f * dpi));
                            g.DrawEllipse(p2, rx - r2, ry - r2, r2 * 2f, r2 * 2f);
                        }
                    }
                }

                // 3) Completion green burst ring.
                if (bursting)
                {
                    float q = (float)(burstAge / 0.6);
                    float lx = tipPos.X - bounds.Left;
                    float ly = tipPos.Y - bounds.Top;
                    float r = (10f + 26f * q) * dpi;
                    int a = (int)Math.Round(155f * (1f - q));
                    if (a > 2)
                    {
                        using var bp = new Pen(Color.FromArgb(a, 74, 222, 128), 2.1f * dpi);
                        g.DrawEllipse(bp, lx - r, ly - r, r * 2f, r * 2f);
                    }
                }

                // 4) Glossy gradient companion arrow (dark hairline + white rim + bevel + Thinking shimmer).
                float tipX = tipPos.X - bounds.Left + shakeX * dpi;
                float tipY = tipPos.Y - bounds.Top - 1.5f * breath * dpi;
                var saved = g.Save();
                g.TranslateTransform(tipX, tipY);
                g.RotateTransform(tiltDeg);
                float fullScale = arrowScale * pressScale * (1f + 0.03f * breath);
                g.ScaleTransform(fullScale, fullScale);
                var path = cachedArrowPath;

                // Soft contact shadow.
                var sh = g.Save();
                g.TranslateTransform(0.7f * dpi, 2.2f * dpi);
                using (var shB = new SolidBrush(Color.FromArgb(98, 12, 12, 18))) g.FillPath(shB, path);
                g.Restore(sh);

                // Dark outer hairline so arrow stays crisp on both pure white and pure black.
                using (var outer = new Pen(Color.FromArgb(115, 16, 16, 24), 3.3f * dpi) { LineJoin = LineJoin.Round })
                    g.DrawPath(outer, path);

                // Smooth diagonal body gradient.
                using (var body = new LinearGradientBrush(
                    new PointF(0f, 0f), new PointF(22f * dpi, 24f * dpi), accentA, accentDeep))
                {
                    var cb = new ColorBlend(3)
                    {
                        Colors = new[] { accentA, accentB, accentDeep },
                        Positions = new[] { 0f, 0.5f, 1f },
                    };
                    body.InterpolationColors = cb;
                    g.FillPath(body, path);
                }

                // Glossy diagonal specular bevel.
                using (var gloss = new LinearGradientBrush(
                    new PointF(2f * dpi, 2f * dpi), new PointF(16f * dpi, 18f * dpi),
                    Color.FromArgb(128, 255, 255, 255), Color.FromArgb(0, 255, 255, 255)))
                    g.FillPath(gloss, path);

                // Sweeping light-band shimmer while Thinking.
                if (st == CursorState.Thinking)
                {
                    float phase = (float)((nowS % 1.1) / 1.1);
                    float bx = -10f * dpi + 44f * dpi * phase;
                    using var shim = new LinearGradientBrush(
                        new PointF(bx - 8f * dpi, 0f), new PointF(bx + 8f * dpi, 6f * dpi),
                        Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255));
                    shim.InterpolationColors = new ColorBlend(3)
                    {
                        Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(155, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) },
                        Positions = new[] { 0f, 0.5f, 1f },
                    };
                    g.FillPath(shim, path);
                }

                using (var rim = new Pen(Color.FromArgb(245, 255, 255, 255), 1.75f * dpi) { LineJoin = LineJoin.Round })
                    g.DrawPath(rim, path);
                g.Restore(saved);

                // 5) SINGLE bubble OR pill rule: typewriter speech bubble beside arrow, else rotating Thinking/step pill.
                float edgeMargin = 14f * dpi;
                float gx = tipPos.X + 10f * dpi;
                float gy = tipPos.Y + 12f * dpi;

                if (hasBubble)
                {
                    int totalChars = Math.Max(1, bText.Length);
                    double perChar = Math.Min(0.022, 0.9 / totalChars);
                    int vis = Math.Clamp((int)((nowS - bubStartS) / perChar), 1, totalChars);
                    string shown = bText[..vis];
                    float bo = bPersist ? 1f : (nowS < bubExpS ? 1f : Math.Clamp((float)(1.0 - (nowS - bubExpS) / 0.4), 0f, 1f));
                    if (bo > 0.02f)
                    {
                        float maxW = 228f * dpi;
                        var measured = g.MeasureString(shown.Length == 0 ? " " : shown, bubbleFont, (int)maxW);
                        float padH = 12f * dpi, padV = 8f * dpi, tail = 8f * dpi, gap = 14f * dpi;
                        float bw = Math.Max(32f * dpi, measured.Width) + padH * 2f;
                        float bh = measured.Height + padV * 2f;
                        float lift = 4f * dpi * (1f - bo);
                        var (gbx, gby, flip) = PlaceBubble(gx, gy, bw, bh, gap, tail, edgeMargin, work);
                        float bx = Math.Clamp(gbx - bounds.Left, 4f, Math.Max(4f, bounds.Width - bw - 4f));
                        float by = Math.Clamp(gby - bounds.Top - lift, 4f, Math.Max(4f, bounds.Height - bh - 4f));
                        int a = (int)Math.Round(bo * 244);
                        using var shRect = RoundedRect(new RectangleF(bx, by + 2f * dpi, bw, bh), 13f * dpi);
                        using (var sb = new SolidBrush(Color.FromArgb((int)(bo * 86), 0, 0, 0))) g.FillPath(sb, shRect);
                        using var box = RoundedRect(new RectangleF(bx, by, bw, bh), 13f * dpi);
                        using (var bg = new SolidBrush(Color.FromArgb(a, 18, 20, 26))) g.FillPath(bg, box);
                        // Bubble pointer tail.
                        float sideX = flip ? bx + bw : bx;
                        float tipTailX = flip ? bx + bw + tail : bx - tail;
                        float tailY = Math.Clamp(gy - bounds.Top - lift, by + 13f * dpi, Math.Max(by + 13f * dpi, by + bh - 13f * dpi));
                        using (var tb = new SolidBrush(Color.FromArgb(a, 18, 20, 26)))
                            g.FillPolygon(tb, new[] { new PointF(sideX, tailY - 5f * dpi), new PointF(tipTailX, tailY), new PointF(sideX, tailY + 5f * dpi) });
                        using (var br = new Pen(Color.FromArgb((int)(bo * (fast ? 150 : 72)), fast ? accentB.R : 255, fast ? accentB.G : 255, fast ? accentB.B : 255), 1.1f * dpi))
                            g.DrawPath(br, box);
                        using (var ink = new SolidBrush(Color.FromArgb((int)(bo * 250), 245, 247, 252)))
                            g.DrawString(shown, bubbleFont, ink, new RectangleF(bx + padH, by + padV, bw - padH * 2f + 2f, bh - padV * 2f + 2f));
                    }
                }
                else if (showPill)
                {
                    string curText = sLabel;
                    string prevText = null;
                    float xfade = 1f;
                    bool shimmerText = false;
                    if (st == CursorState.Thinking && string.IsNullOrEmpty(sLabel))
                    {
                        shimmerText = true;
                        double elapsed = Math.Max(0.0, nowS - thStartS);
                        int slot = (int)(elapsed / ThinkCycleS);
                        double within = elapsed - slot * ThinkCycleS;
                        curText = ThinkingWords[ThinkingWordIndex(thSeed, slot, ThinkingWords.Length)];
                        if (slot > 0 && within < ThinkFadeS)
                        {
                            prevText = ThinkingWords[ThinkingWordIndex(thSeed, slot - 1, ThinkingWords.Length)];
                            xfade = Math.Clamp((float)(within / ThinkFadeS), 0f, 1f);
                        }
                    }
                    if (!string.IsNullOrEmpty(curText))
                    {
                        var curSz = g.MeasureString(curText, pillFont);
                        float prevW = prevText != null ? g.MeasureString(prevText, pillFont).Width : 0f;
                        float padX = 12f * dpi, ph = 24f * dpi;
                        float pw = Math.Max(curSz.Width, prevW) + padX * 2f;
                        var (gpx, gpy) = PlacePill(gx, gy, pw, ph, 38f * dpi, 30f * dpi, edgeMargin, work);
                        float px = Math.Clamp(gpx - bounds.Left, 4f, Math.Max(4f, bounds.Width - pw - 4f));
                        float py = Math.Clamp(gpy - bounds.Top, 4f, Math.Max(4f, bounds.Height - ph - 4f));
                        using var shP = RoundedRect(new RectangleF(px, py + 2f * dpi, pw, ph), ph * 0.5f);
                        using (var sb = new SolidBrush(Color.FromArgb(88, 0, 0, 0))) g.FillPath(sb, shP);
                        using var pill = RoundedRect(new RectangleF(px, py, pw, ph), ph * 0.5f);
                        using (var bg = new SolidBrush(Color.FromArgb(236, 18, 20, 26))) g.FillPath(bg, pill);
                        Color rimC = st == CursorState.Error ? Color.FromArgb(180, 255, 128, 128)
                            : st == CursorState.Done ? Color.FromArgb(170, 74, 222, 128)
                            : fast ? Color.FromArgb(155, 245, 198, 86) : Color.FromArgb(72, 255, 255, 255);
                        using (var rp = new Pen(rimC, 1.1f * dpi)) g.DrawPath(rp, pill);
                        if (prevText != null)
                        {
                            float pa = Math.Clamp(1f - xfade, 0f, 1f);
                            float plx = px + (pw - prevW) * 0.5f;
                            float ply = py + (ph - curSz.Height) * 0.5f;
                            using var pb = new SolidBrush(Color.FromArgb((int)(pa * 245), 240, 244, 252));
                            g.DrawString(prevText, pillFont, pb, plx, ply);
                        }
                        float lx = px + (pw - curSz.Width) * 0.5f;
                        float ly = py + (ph - curSz.Height) * 0.5f;
                        int ca = (int)(xfade * 250);
                        if (shimmerText && curSz.Width > 6f)
                        {
                            float phs = (float)((nowS % 1.1) / 1.1);
                            float at = lx + curSz.Width * phs;
                            using var tb = new LinearGradientBrush(
                                new PointF(at - curSz.Width * 0.4f, ly), new PointF(at + curSz.Width * 0.4f, ly),
                                Color.FromArgb(ca, 232, 236, 244), Color.FromArgb(ca, 232, 236, 244));
                            tb.InterpolationColors = new ColorBlend(3)
                            {
                                Colors = new[] { Color.FromArgb(ca, 228, 234, 244), Color.FromArgb(ca, accentA.R, accentA.G, accentA.B), Color.FromArgb(ca, 228, 234, 244) },
                                Positions = new[] { 0f, 0.5f, 1f },
                            };
                            g.DrawString(curText, pillFont, tb, lx, ly);
                        }
                        else
                        {
                            using var tb = new SolidBrush(Color.FromArgb(ca, 242, 245, 252));
                            g.DrawString(curText, pillFont, tb, lx, ly);
                        }
                    }
                }
            }, alpha);

            bool stillVisible;
            lock (Gate) stillVisible = !disposed && (active || holdUntil > 0 || bubbleText.Length > 0);
            if (!stillVisible) { HideUi(); return; }
            if (!window.Visible) window.Show();
            // Only a successfully presented frame counts as UI liveness for the cursor watchdog.
            Interlocked.Exchange(ref lastTickAtMs, Environment.TickCount64);
            if (alpha > 0) HideSystemCursor();
        }
        catch (Exception ex)
        {
            long errNowMs = Environment.TickCount64;
            if (errNowMs - lastRenderErrorLogAt >= 5000)
            {
                lastRenderErrorLogAt = errNowMs;
                Program.Log("FeatherCursor render: " + ex.Message);
            }
        }
    }
}
