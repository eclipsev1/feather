using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Lightning;

/// <summary>Raw input + desktop helpers. Everything here is synchronous and fast (SendInput is ~0.5-2 ms).</summary>
public static class Actions
{
    // ---------- SendInput ----------
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public MOUSEINPUT mi; [FieldOffset(8)] public KEYBDINPUT ki; }
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int cbSize);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint uCode, uint uMapType);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int n);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT pt);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int dwProcessId);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int pvAttribute, int cbAttribute);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool LockWorkStation();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hWinEventHook);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr hObject);
    static bool IsWindowTopMost(IntPtr hwnd)
    {
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TOPMOST = 0x00000008;
        long ex = IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64() : GetWindowLong32(hwnd, GWL_EXSTYLE);
        return (ex & WS_EX_TOPMOST) != 0;
    }
    static bool IsOwnWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == Environment.ProcessId;
    }
    const uint EVENT_SYSTEM_FOREGROUND = 0x0003, WINEVENT_OUTOFCONTEXT = 0x0000, WINEVENT_SKIPOWNPROCESS = 0x0002, GA_ROOT = 2;
    static WinEventDelegate fgHookDelegate;
    static IntPtr fgHookHandle;
    static IntPtr lastObservedFgHwnd;

    const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
               MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010,
               MOUSEEVENTF_ABSOLUTE = 0x8000, MOUSEEVENTF_VIRTUALDESK = 0x4000,
               MOUSEEVENTF_WHEEL = 0x0800,
               KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    // Internal deterministic-test seams. They stay null in normal operation.
    internal static Func<string, bool> OpenTargetOverride;
    internal static Func<string, bool, (int count, string name)> KillAppOverride;
    internal static Func<Bitmap> CaptureScreenOverride;
    internal static Action<int, int, bool, int, CancellationToken> ClickAtOverride;
    internal static Action<string, int, CancellationToken> TypeTextOverride;
    internal static Func<IntPtr> ForegroundWindowOverride;
    internal static Func<string, bool> PressKeyOverride;

    internal static void ResetTestOverrides()
    {
        OpenTargetOverride = null;
        KillAppOverride = null;
        CaptureScreenOverride = null;
        ClickAtOverride = null;
        TypeTextOverride = null;
        ForegroundWindowOverride = null;
        PressKeyOverride = null;
        ClipboardTextOverride = null;
        SetMasterVolumeOverride = null;
        SetMasterMuteOverride = null;
        SetAppAudioOverride = null;
    }

    /// <summary>FEATHER_DRY_RUN=1 suppresses every physical input/cursor mutation while still allowing read-only UIA inspection.</summary>
    internal static bool IsDryRun
    {
        get
        {
            string v = Environment.GetEnvironmentVariable("FEATHER_DRY_RUN");
            if (string.IsNullOrWhiteSpace(v)) return false;
            v = v.Trim();
            return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static bool IsExtendedKey(ushort vk) => vk is
        (>= 0x21 and <= 0x28) or 0x2C or 0x2D or 0x2E or
        0x5B or 0x5C or 0x5D or 0x6F or 0x90 or 0xA3 or 0xA5 or
        (>= 0xAD and <= 0xB3);

    static INPUT[] KeyInput(ushort vk, bool up)
    {
        uint flags = (up ? KEYEVENTF_KEYUP : 0) | (IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0);
        ushort scan = (ushort)MapVirtualKeyW(vk, 0);
        return new[] { new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } } };
    }

    static readonly int InputSize = Marshal.SizeOf<INPUT>();

    public static void KeyDown(ushort vk) { if (IsDryRun) return; SendInput(1, KeyInput(vk, false), InputSize); }
    public static void KeyUp(ushort vk) { if (IsDryRun) return; SendInput(1, KeyInput(vk, true), InputSize); }
    public static void Tap(ushort vk) => TapCore(vk, default);

    static void TapCore(ushort vk, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsDryRun) return;
        KeyDown(vk);
        try
        {
            if (ct.CanBeCanceled)
            {
                if (ct.WaitHandle.WaitOne(18)) throw new OperationCanceledException(ct);
            }
            else Thread.Sleep(18);
        }
        finally
        {
            try { KeyUp(vk); } catch { }
        }
    }

    /// <summary>Sends repeated down+up key taps in batched SendInput calls (64 taps/batch; ~0.5 ms for 200 backspaces).</summary>
    internal static void TapRepeat(ushort vk, int count, CancellationToken ct = default)
    {
        if (count <= 0 || IsDryRun) return;
        bool ext = IsExtendedKey(vk);
        uint downFlags = ext ? KEYEVENTF_EXTENDEDKEY : 0;
        uint upFlags = KEYEVENTF_KEYUP | downFlags;
        ushort scan = (ushort)MapVirtualKeyW(vk, 0);
        int remaining = count;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            int n = Math.Min(64, remaining);
            var arr = new INPUT[n * 2];
            for (int i = 0; i < n; i++)
            {
                arr[i * 2] = new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = downFlags } };
                arr[i * 2 + 1] = new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = upFlags } };
            }
            uint expected = (uint)arr.Length;
            uint sent = SendInput(expected, arr, InputSize);
            if (sent != expected)
            {
                // A partial odd send can leave one key-down without its key-up; release it before returning.
                if ((sent & 1) == 1)
                {
                    var up = new[] { new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = upFlags } } };
                    SendInput(1, up, InputSize);
                }
                Program.Log($"TapRepeat SendInput failed: sent={sent}/{expected} err={Marshal.GetLastWin32Error()}");
                return;
            }
            remaining -= n;
        }
    }
    public static void Chord(params ushort[] keys) => ChordCore(keys, default);

    static void ChordCore(ushort[] keys, CancellationToken ct)
    {
        if (keys == null || keys.Length == 0 || IsDryRun) return;
        var pressed = new List<ushort>(keys.Length);
        try
        {
            foreach (var k in keys)
            {
                ct.ThrowIfCancellationRequested();
                KeyDown(k);
                pressed.Add(k);
            }
            if (ct.CanBeCanceled)
            {
                if (ct.WaitHandle.WaitOne(15)) throw new OperationCanceledException(ct);
            }
            else Thread.Sleep(15);
        }
        finally
        {
            for (int i = pressed.Count - 1; i >= 0; i--)
            {
                try { KeyUp(pressed[i]); } catch { }
            }
        }
    }

    /// <summary>Types arbitrary Unicode text in one SendInput batch per chunk (uses 15 ms per-char gap on Win11 Notepad to prevent VK_PACKET drops, per MIT/Apache-2.0 DeskDive).</summary>
    static string NormalizeTypeText(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\r') < 0) return text;
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') continue;
                sb.Append('\n');
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public static void TypeText(string text, int delayMs = 0, CancellationToken ct = default)
    {
        if (IsDryRun) return;
        if (!string.IsNullOrEmpty(text) && text.IndexOf('\r') >= 0) text = NormalizeTypeText(text);
        var handler = TypeTextOverride;
        if (handler != null) { handler(text, delayMs, ct); return; }
        if (string.IsNullOrEmpty(text)) return;
        ct.ThrowIfCancellationRequested();
        // Central privacy guard: never type into a shielded app (password manager, security dialog, or Feather's own UI).
        IntPtr initialFg = IntPtr.Zero;
        if (ForegroundWindowOverride == null)
        {
            initialFg = GetForegroundWindow();
            if (initialFg == IntPtr.Zero || PrivacyAppPolicy.IsForegroundSensitive(initialFg)) return;
        }
        int effDelay = delayMs;
        int chunk = 64;
        bool notepadPacing = false;
        if (effDelay == 0 && ForegroundWindowOverride == null)
        {
            string fgProc = ForegroundProcessName(initialFg);
            if (fgProc.Equals("notepad", StringComparison.OrdinalIgnoreCase))
            {
                chunk = 1;
                effDelay = 15;
                notepadPacing = true;
            }
        }
        // Large unpaced strings use bigger batches (fewer SendInput syscalls, still bounded); Notepad keeps 1-char pacing.
        if (!notepadPacing && effDelay == 0 && text.Length > 512) chunk = 256;
        for (int off = 0; off < text.Length;)
        {
            ct.ThrowIfCancellationRequested();
            // Re-check every chunk: a focus change or privacy-shielded window mid-typing must stop the rest of the text.
            if (ForegroundWindowOverride == null &&
                (GetForegroundWindow() != initialFg || PrivacyAppPolicy.IsForegroundSensitive(initialFg))) return;
            int n = Math.Min(chunk, text.Length - off);
            // Never split a UTF-16 surrogate pair across a batch boundary (e.g. index 255/256 with chunk 256).
            if (off + n < text.Length && char.IsHighSurrogate(text[off + n - 1]) && char.IsLowSurrogate(text[off + n]))
                n = n == 1 ? 2 : n - 1;
            var arr = new INPUT[n * 2];
            for (int i = 0; i < n; i++)
            {
                char c = text[off + i];
                arr[i * 2] = new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE } };
                arr[i * 2 + 1] = new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } };
            }
            ct.ThrowIfCancellationRequested();
            uint expected = (uint)arr.Length;
            uint sent = SendInput(expected, arr, InputSize);
            if (sent != expected)
            {
                Program.Log($"TypeText SendInput failed: sent={sent}/{expected} err={Marshal.GetLastWin32Error()}");
                // Partial odd count can leave the last Unicode key-down without its key-up; release it.
                if (sent > 0 && (sent & 1) == 1)
                {
                    char c = text[off + (int)((sent - 1) / 2)];
                    var up = new[] { new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } };
                    SendInput(1, up, InputSize);
                }
                return;
            }
            off += n;
            if (effDelay > 0 && off < text.Length)
            {
                if (!ct.CanBeCanceled) Thread.Sleep(effDelay);
                else if (ct.WaitHandle.WaitOne(effDelay)) throw new OperationCanceledException(ct);
            }
        }
    }

    static bool IsPointOnPrivacySensitiveWindow(int x, int y)
    {
        try
        {
            IntPtr hit = WindowFromPoint(new POINT { X = x, Y = y });
            if (hit == IntPtr.Zero) return false;
            IntPtr root = GetAncestor(hit, GA_ROOT);
            return PrivacyAppPolicy.IsWindowSensitive(root != IntPtr.Zero ? root : hit, out _);
        }
        catch { return true; }
    }

    public static void ClickAt(int x, int y, bool right = false, int doubleClick = 0, CancellationToken ct = default)
    {
        if (IsDryRun) return;
        var handler = ClickAtOverride;
        if (handler != null) { handler(x, y, right, doubleClick, ct); return; }
        ct.ThrowIfCancellationRequested();
        // Privacy guard on the window actually under the click point (not the foreground window, so taskbar/desktop targets still work).
        if (ForegroundWindowOverride == null && IsPointOnPrivacySensitiveWindow(x, y)) return;
        LandCursorAt(x, y);
        // Brief settle so Chromium/React/canvas hit-testing and hover state register the arrived cursor before button press.
        if (!ct.CanBeCanceled) Thread.Sleep(8);
        else if (ct.WaitHandle.WaitOne(8)) throw new OperationCanceledException(ct);
        // The window under the point may have changed during the settle, or the cursor may have been clamped/moved;
        // never click into a shielded window or at a point other than the one requested and verified.
        if (ForegroundWindowOverride == null)
        {
            var landedAt = Cursor();
            if (Math.Abs(landedAt.X - x) > 1 || Math.Abs(landedAt.Y - y) > 1) return;
            if (IsPointOnPrivacySensitiveWindow(landedAt.X, landedAt.Y)) return;
        }
        FeatherCursor.NotifyClick(x, y, right);
        uint down = right ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
        uint up = right ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;
        int times = Math.Max(1, doubleClick);
        for (int i = 0; i < times; i++)
        {
            ct.ThrowIfCancellationRequested();
            // The point was just verified after the settle; only re-check between repeated clicks.
            if (i > 0 && ForegroundWindowOverride == null)
            {
                var at = Cursor();
                if (Math.Abs(at.X - x) > 1 || Math.Abs(at.Y - y) > 1) return;
                if (IsPointOnPrivacySensitiveWindow(at.X, at.Y)) return;
            }
            // Separate DOWN and UP with a real hold so apps/games/browsers never drop 0 ms bundled clicks.
            bool downSent = false;
            try
            {
                downSent = SendMouseFlag(down);
                if (!downSent) continue;
                if (!ct.CanBeCanceled) Thread.Sleep(12);
                else if (ct.WaitHandle.WaitOne(12)) throw new OperationCanceledException(ct);
            }
            finally
            {
                if (downSent) { try { SendMouseFlag(up); } catch { } }
            }
            if (i + 1 < times)
            {
                if (!ct.CanBeCanceled) Thread.Sleep(60);
                else if (ct.WaitHandle.WaitOne(60)) throw new OperationCanceledException(ct);
            }
        }
    }

    static bool SendMouseFlag(uint flag)
    {
        var arr = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = flag } } };
        return SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>()) > 0;
    }

    public static void Scroll(int wheelDelta, CancellationToken ct = default)
    {
        if (IsDryRun) return;
        ct.ThrowIfCancellationRequested();
        // Wheel input is routed to the window under the cursor, and falls back to the focused window when the
        // window under the cursor does not handle it: block when either target is privacy-shielded.
        if (ForegroundWindowOverride == null)
        {
            if (PrivacyAppPolicy.IsForegroundSensitive(GetForegroundWindow(), includeSelf: false)) return;
            var at = Cursor();
            if (IsPointOnPrivacySensitiveWindow(at.X, at.Y)) return;
        }
        var arr = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { mouseData = unchecked((uint)wheelDelta), dwFlags = MOUSEEVENTF_WHEEL } } };
        SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
    }

    /// <summary>Posts a fractional WM_MOUSEWHEEL delta directly to hwnd without touching the cursor (yields when Ctrl/Shift is held).</summary>
    internal static bool PostWheelToWindow(IntPtr hwnd, int wheelDelta)
    {
        if (IsDryRun || wheelDelta == 0 || hwnd == IntPtr.Zero) return false;
        if (ForegroundWindowOverride != null) return false;
        if (!IsWindow(hwnd) || IsIconic(hwnd)) return false;
        if (PrivacyAppPolicy.IsForegroundSensitive(hwnd, includeSelf: false)) return false;
        if (((GetAsyncKeyState(0x11) | GetAsyncKeyState(0x10)) & 0x8000) != 0) return false;
        if (!WindowRect(hwnd, out var wr) || wr.Right <= wr.Left || wr.Bottom <= wr.Top) return false;
        int sx = (wr.Left + wr.Right) / 2;
        int sy = wr.Top + (int)(0.6 * (wr.Bottom - wr.Top));
        IntPtr lParam = (IntPtr)(uint)(((sy & 0xFFFF) << 16) | (sx & 0xFFFF));
        IntPtr wParam = (IntPtr)(uint)((wheelDelta & 0xFFFF) << 16);
        return PostMessageW(hwnd, 0x020A /* WM_MOUSEWHEEL */, wParam, lParam);
    }

    /// <summary>Sends discrete +-120 wheel ticks spaced slightly so interactive maps/3D canvases zoom predictably instead of clamping one giant delta.</summary>
    public static void ScrollTicks(int ticks, bool up, CancellationToken ct = default)
    {
        if (IsDryRun) return;
        int n = Math.Clamp(ticks, 1, 8);
        int delta = up ? 120 : -120;
        for (int i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            Scroll(delta, ct);
            if (i + 1 < n)
            {
                if (!ct.CanBeCanceled) Thread.Sleep(38);
                else if (ct.WaitHandle.WaitOne(38)) throw new OperationCanceledException(ct);
            }
        }
    }

    /// <summary>Moves cursor out of browser chrome/edges into the active window body if needed, then sends discrete wheel ticks.</summary>
    internal static void ScrollInActiveWindow(int ticks, bool up, CancellationToken ct = default)
    {
        if (IsDryRun) return;
        if (ForegroundWindowOverride == null)
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || PrivacyAppPolicy.IsForegroundSensitive(fg, includeSelf: false)) return;
            if (WindowRect(fg, out var wr) && wr.Right - wr.Left > 200 && wr.Bottom - wr.Top > 260)
            {
                var cur = Cursor();
                if (cur.X <= wr.Left + 20 || cur.X >= wr.Right - 20 || cur.Y <= wr.Top + 140 || cur.Y >= wr.Bottom - 20)
                {
                    int cx = (wr.Left + wr.Right) / 2, cy = (wr.Top + wr.Bottom) / 2;
                    if (IsPointOnPrivacySensitiveWindow(cx, cy)) return;
                    GlideTo(cx, cy, 18, ct);
                }
            }
        }
        ScrollTicks(ticks, up, ct);
    }

    internal static void SendMoveAbsolute(int x, int y)
    {
        if (IsDryRun) return;
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        if (vw <= 0 || vh <= 0) { vx = 0; vy = 0; vw = GetSystemMetrics(0); vh = GetSystemMetrics(1); }
        int nx = Math.Clamp((int)Math.Floor(((x - vx) + 0.5) * 65536.0 / Math.Max(1, vw)), 0, 65535);
        int ny = Math.Clamp((int)Math.Floor(((y - vy) + 0.5) * 65536.0 / Math.Max(1, vh)), 0, 65535);
        var move = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dx = nx, dy = ny, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK } } };
        SendInput((uint)move.Length, move, Marshal.SizeOf<INPUT>());
    }

    static void LandCursorAt(int x, int y)
    {
        SetCursorPos(x, y);
        SendMoveAbsolute(x, y);
        if (GetCursorPos(out var landed) && (Math.Abs(landed.X - x) > 1 || Math.Abs(landed.Y - y) > 1))
        {
            SetCursorPos(x, y);
            SendMoveAbsolute(x, y);
        }
    }

    internal static void MouseButton(bool right, bool down)
    {
        if (IsDryRun) return;
        if (down && ForegroundWindowOverride == null)
        {
            var at = Cursor();
            if (IsPointOnPrivacySensitiveWindow(at.X, at.Y)) return;
        }
        uint flag = right
            ? (down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP)
            : (down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP);
        var arr = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = flag } } };
        SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
    }

    public static bool Drag(int fromX, int fromY, int toX, int toY, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (IsDryRun) return false;
        if (ForegroundWindowOverride == null &&
            (IsPointOnPrivacySensitiveWindow(fromX, fromY) || IsPointOnPrivacySensitiveWindow(toX, toY))) return false;
        GlideTo(fromX, fromY, 70, ct);
        SendMoveAbsolute(fromX, fromY);
        FeatherCursor.Pulse("Dragging", 850);
        ct.ThrowIfCancellationRequested();
        if (ct.CanBeCanceled) { if (ct.WaitHandle.WaitOne(25)) throw new OperationCanceledException(ct); }
        else Thread.Sleep(25);
        ct.ThrowIfCancellationRequested();
        if (ForegroundWindowOverride == null)
        {
            // The window under the drag start/end can change during the glide + settle; never press the button
            // onto a privacy-shielded window, and abort if the cursor was moved away from the start point.
            var at = Cursor();
            if (Math.Abs(at.X - fromX) > 2 || Math.Abs(at.Y - fromY) > 2) return false;
            if (IsPointOnPrivacySensitiveWindow(fromX, fromY) || IsPointOnPrivacySensitiveWindow(toX, toY)) return false;
        }
        bool hiRes = timeBeginPeriod(1) == 0;
        bool downSent = false;
        try
        {
            var down = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN } } };
            downSent = SendInput((uint)down.Length, down, Marshal.SizeOf<INPUT>()) > 0;
            if (!downSent) return false;
            if (ct.CanBeCanceled) { if (ct.WaitHandle.WaitOne(18)) throw new OperationCanceledException(ct); }
            else Thread.Sleep(18);
            double ddx = toX - fromX, ddy = toY - fromY;
            double dist = Math.Sqrt(ddx * ddx + ddy * ddy);
            int durationMs = Math.Clamp((int)Math.Round(110 + dist * 0.16), 120, 260);
            var sw = Stopwatch.StartNew();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                double t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / durationMs);
                // Smooth cubic ease-in-out using SendInput absolute moves so WebGL/Street View/canvas pointer handlers always receive deltas.
                double ease = t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;
                int x = fromX + (int)Math.Round((toX - fromX) * ease);
                int y = fromY + (int)Math.Round((toY - fromY) * ease);
                SendMoveAbsolute(x, y);
                if (t >= 1.0) break;
                if (ct.CanBeCanceled) { if (ct.WaitHandle.WaitOne(8)) throw new OperationCanceledException(ct); }
                else Thread.Sleep(8);
            }
            LandCursorAt(toX, toY);
            FeatherCursor.NotifyLanded(toX, toY);
            if (ct.CanBeCanceled) { if (ct.WaitHandle.WaitOne(15)) throw new OperationCanceledException(ct); }
            else Thread.Sleep(15);
        }
        finally
        {
            if (downSent)
            {
                var up = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTUP } } };
                SendInput((uint)up.Length, up, Marshal.SizeOf<INPUT>());
            }
            if (hiRes) timeEndPeriod(1);
        }
        return true;
    }

    public static bool PressKey(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (IsDryRun) return false;
        ct.ThrowIfCancellationRequested();
        var handler = PressKeyOverride;
        if (handler != null) return handler(name);
        if (ForegroundWindowOverride == null)
        {
            IntPtr fgKey = GetForegroundWindow();
            if (fgKey == IntPtr.Zero || PrivacyAppPolicy.IsForegroundSensitive(fgKey)) return false;
        }
        var parts = name.ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
        var vks = new List<ushort>();
        foreach (string part in parts)
        {
            ushort vk = KeyVirtual(part);
            if (vk == 0) return false;
            vks.Add(vk);
        }
        ct.ThrowIfCancellationRequested();
        if (vks.Count == 1) TapCore(vks[0], ct);
        else ChordCore(vks.ToArray(), ct);
        return true;
    }

    static ushort KeyVirtual(string key)
    {
        return key switch
        {
            "ctrl" or "control" => 0x11, "alt" => 0x12, "shift" => 0x10, "win" or "windows" => 0x5B,
            "enter" or "return" => 0x0D, "tab" => 0x09, "esc" or "escape" => 0x1B, "space" => 0x20,
            "backspace" => 0x08, "delete" or "del" => 0x2E, "up" => 0x26, "down" => 0x28,
            "left" => 0x25, "right" => 0x27, "home" => 0x24, "end" => 0x23,
            "pageup" or "pgup" => 0x21, "pagedown" or "pgdn" => 0x22,
            "plus" or "equal" or "equals" or "=" => 0xBB,
            "minus" or "dash" or "-" => 0xBD,
            "`" or "grave" or "backtick" or "tilde" => 0xC0,
            ";" or "semicolon" => 0xBA,
            "," or "comma" => 0xBC,
            "." or "period" => 0xBE,
            "/" or "slash" => 0xBF,
            "[" or "lbracket" => 0xDB,
            "\\" or "backslash" => 0xDC,
            "]" or "rbracket" => 0xDD,
            "'" or "quote" => 0xDE,
            "insert" or "ins" => 0x2D,
            "printscreen" or "prtsc" => 0x2C,
            "capslock" => 0x14,
            "numlock" => 0x90,
            _ when key.Length == 1 && key[0] >= 'a' && key[0] <= 'z' => (ushort)('A' + (key[0] - 'a')),
            _ when key.Length == 1 && key[0] >= '0' && key[0] <= '9' => (ushort)('0' + (key[0] - '0')),
            _ when key.StartsWith("f") && int.TryParse(key[1..], out int fn) && fn >= 1 && fn <= 24 => (ushort)(0x70 + fn - 1),
            _ => 0
        };
    }

    public static void MouseMove(int x, int y) { if (IsDryRun) return; SetCursorPos(x, y); }
    public static POINT Cursor() { GetCursorPos(out var p); return p; }

    // ---------- media / system ----------
    public static void VolumeUp() => Tap(0xAF);
    public static void VolumeDown() => Tap(0xAE);
    public static void Mute() => Tap(0xAD);

    internal static Func<int, bool> SetMasterVolumeOverride;
    internal static Func<bool, bool> SetMasterMuteOverride;
    internal static Func<string, int?, bool?, bool> SetAppAudioOverride;

    public static bool SetMasterVolume(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        if (SetMasterVolumeOverride != null) return SetMasterVolumeOverride(percent);
        try
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
            dev.AudioEndpointVolume.MasterVolumeLevelScalar = percent / 100f;
            if (percent > 0 && dev.AudioEndpointVolume.Mute) dev.AudioEndpointVolume.Mute = false;
            return true;
        }
        catch { return false; }
    }

    public static bool SetMasterMute(bool muted)
    {
        if (SetMasterMuteOverride != null) return SetMasterMuteOverride(muted);
        try
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
            dev.AudioEndpointVolume.Mute = muted;
            return true;
        }
        catch { return false; }
    }

    internal static string ForegroundProcessName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        try
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName ?? "";
        }
        catch { return ""; }
    }

    internal static string ProcessNameForPid(uint pid)
    {
        if (pid == 0) return "";
        try { using var p = Process.GetProcessById((int)pid); return p.ProcessName ?? ""; } catch { return ""; }
    }

    public static bool SetAppAudio(string appQuery, int? percent, bool? muted)
    {
        if (SetAppAudioOverride != null) return SetAppAudioOverride(appQuery ?? "", percent, muted);
        try
        {
            string q = (appQuery ?? "").Trim().ToLowerInvariant();
            q = System.Text.RegularExpressions.Regex.Replace(q, @"\s+(?:video|tab|audio|sound|music|song|stream|player|page)$", "").Trim();
            bool targetFg = q.Length == 0 || q is "this app" or "this" or "active app" or "this window" or "current app" or "it" or "the app";
            uint fgPid = 0;
            string fgProcName = "";
            if (targetFg)
            {
                IntPtr fg = ForegroundWindow();
                if (fg != IntPtr.Zero) GetWindowThreadProcessId(fg, out fgPid);
                if (fgPid > 0) fgProcName = ProcessNameForPid(fgPid);
            }
            // Match a site/tab name (e.g. "youtube") to the owning browser window's process name when no session literally says "youtube".
            string fallbackProcName = "";
            if (!targetFg && q.Length >= 3)
            {
                EnumWindows((h, _) =>
                {
                    if (!IsWindowVisible(h) || !IsBrowserWindow(h)) return true;
                    string wt = WindowTitle(h);
                    if (wt.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        GetWindowThreadProcessId(h, out uint bpid);
                        if (bpid > 0)
                        {
                            fallbackProcName = ProcessNameForPid(bpid);
                            return false;
                        }
                    }
                    return true;
                }, IntPtr.Zero);
            }
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
            var sessionCollection = dev.AudioSessionManager.Sessions;
            var sessions = new List<NAudio.CoreAudioApi.AudioSessionControl>();
            var procNames = new Dictionary<uint, string>();
            string ProcName(uint pid)
            {
                if (pid == 0) return "";
                if (procNames.TryGetValue(pid, out string cachedName)) return cachedName;
                string name = ProcessNameForPid(pid);
                procNames[pid] = name;
                return name;
            }
            int hits = 0;
            try
            {
                int count = 0;
                try { count = sessionCollection.Count; } catch { count = 0; }
                for (int i = 0; i < count; i++)
                {
                    NAudio.CoreAudioApi.AudioSessionControl session = null;
                    try
                    {
                        session = sessionCollection[i];
                        if (session != null) sessions.Add(session);
                    }
                    catch { try { session?.Dispose(); } catch { } }
                }
                for (int pass = 0; pass < 2 && hits == 0; pass++)
                {
                    string matchProc = pass == 1 ? fallbackProcName : "";
                    if (pass == 1 && matchProc.Length == 0) break;
                    foreach (var s in sessions)
                    {
                        try
                        {
                            uint pid = 0;
                            try { pid = s.GetProcessID; } catch { }
                            bool match = false;
                            if (targetFg)
                            {
                                if (fgPid > 0 && pid == fgPid) match = true;
                                else if (fgProcName.Length > 0 && pid > 0)
                                    match = ProcName(pid).Equals(fgProcName, StringComparison.OrdinalIgnoreCase);
                            }
                            else if (pass == 1)
                            {
                                if (pid > 0)
                                    match = ProcName(pid).Equals(matchProc, StringComparison.OrdinalIgnoreCase);
                            }
                            else
                            {
                                string display = s.DisplayName ?? "";
                                if (display.Contains(q, StringComparison.OrdinalIgnoreCase)) match = true;
                                else if (pid > 0)
                                {
                                    string pname = ProcName(pid);
                                    if (pname.Contains(q, StringComparison.OrdinalIgnoreCase)) match = true;
                                    else if (pname.Length > 0)
                                    {
                                        try
                                        {
                                            using var sp = Process.GetProcessById((int)pid);
                                            match = (sp.MainWindowTitle ?? "").Contains(q, StringComparison.OrdinalIgnoreCase);
                                        }
                                        catch { }
                                    }
                                }
                            }
                            if (!match) continue;
                            var vol = s.SimpleAudioVolume;
                            if (vol == null) continue;
                            if (percent.HasValue) vol.Volume = Math.Clamp(percent.Value, 0, 100) / 100f;
                            if (muted.HasValue) vol.Mute = muted.Value;
                            hits++;
                        }
                        catch { }
                    }
                }
            }
            finally
            {
                foreach (var s in sessions) try { s.Dispose(); } catch { }
                sessions.Clear();
            }
            Program.Log($"SetAppAudio target='{(targetFg ? fgProcName : (fallbackProcName.Length > 0 && hits > 0 ? $"{q}->{fallbackProcName}" : q))}' pct={percent} mute={muted} hits={hits}");
            return hits > 0;
        }
        catch (Exception ex) { Program.Log("SetAppAudio error: " + ex.Message); return false; }
    }
    public static void MediaPlayPause() => Tap(0xB3);
    public static void MediaNext() => Tap(0xB0);
    public static void MediaPrev() => Tap(0xB1);
    public static void ShowDesktop() => Chord(0x5B, 0x44);           // Win+D
    public static void SwitchWindow() => Chord(0x12, 0x09);          // Alt+Tab
    public static void CloseWindow() => Chord(0x12, 0x73);           // Alt+F4
    public static bool Lock() => LockWorkStation();

    public static void Copy() => Chord(0x11, 0x43);
    public static void Paste() => Chord(0x11, 0x56);
    public static void SelectAll() => Chord(0x11, 0x41);
    public static void Enter() => Tap(0x0D);
    public static void Escape() => Tap(0x1B);

    // ---------- apps ----------
    static string ResolveKnownExePath(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return target;
        string trimmed = target.Trim();
        if (Path.IsPathRooted(trimmed) && File.Exists(trimmed)) return trimmed;
        string fileName = Path.GetFileName(trimmed);
        if (fileName.Length == 0) return target;
        string exeName = fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? fileName : fileName + ".exe";
        try
        {
            foreach (var root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + exeName);
                if (key?.GetValue(null) is string appPath)
                {
                    appPath = appPath.Trim().Trim('"');
                    if (appPath.Length > 0 && File.Exists(appPath)) return appPath;
                }
            }
        }
        catch { }
        try
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir.Trim().Trim('"'), exeName);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch { }
        return target;
    }

    static string ResolveDefaultBrowserExePath()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            string progId = key?.GetValue("ProgId") as string;
            if (string.IsNullOrWhiteSpace(progId)) return "";
            using var cmdKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + progId + @"\shell\open\command")
                ?? Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\Classes\" + progId + @"\shell\open\command");
            string command = cmdKey?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(command)) return "";
            string trimmed = Environment.ExpandEnvironmentVariables(command.Trim());
            string exe;
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = trimmed.IndexOf('"', 1);
                exe = end > 1 ? trimmed[1..end] : "";
            }
            else
            {
                int space = trimmed.IndexOf(' ');
                exe = space > 0 ? trimmed[..space] : trimmed;
            }
            return exe.Length > 0 && File.Exists(exe) ? exe : "";
        }
        catch { return ""; }
    }

    static bool TryLaunchDefaultBrowser()
    {
        if (IsDryRun) return false;
        try
        {
            string exe = ResolveDefaultBrowserExePath();
            if (exe.Length == 0) return false;
            try { AllowSetForegroundWindow(-1); } catch { }
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    /// <summary>Brings the default HTTPS browser window to the front after ShellExecute hands a URL to an already-running instance.</summary>
    static void BringDefaultBrowserToFrontAsync(IntPtr initialFg)
    {
        if (ForegroundWindowOverride != null || OpenTargetOverride != null || IsDryRun) return;
        string exe = ResolveDefaultBrowserExePath();
        string procName = exe.Length > 0 ? Path.GetFileNameWithoutExtension(exe) : "";
        if (procName.Length == 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 14; i++)
                {
                    Thread.Sleep(60);
                    IntPtr target = FindBestBrowserWindowForProcess(procName);
                    if (target == IntPtr.Zero) continue;
                    IntPtr curFg = GetForegroundWindow();
                    if (curFg == target) return;
                    // Respect manual user switch away to an unrelated app during launch.
                    if (initialFg != IntPtr.Zero && curFg != initialFg && curFg != target && !IsBrowserWindow(curFg)) return;
                    if (ForceForegroundWindow(target))
                    {
                        Program.Log($"open url focused browser '{procName}' ({(i + 1) * 60} ms)");
                        return;
                    }
                }
            }
            catch { }
        });
    }

    static IntPtr FindBestBrowserWindowForProcess(string procName)
    {
        IntPtr best = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsWindowCloaked(h)) return true;
            try
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == 0) return true;
                using var p = Process.GetProcessById((int)pid);
                if (!p.ProcessName.Equals(procName, StringComparison.OrdinalIgnoreCase)) return true;
                if (string.IsNullOrWhiteSpace(WindowTitle(h))) return true;
                best = h;
                return false;
            }
            catch { return true; }
        }, IntPtr.Zero);
        return best;
    }

    static readonly object SwitchGate = new();
    static readonly object FgHookGate = new();
    static IntPtr prevSwitchedFromHwnd, lastSwitchedToHwnd;
    static string lastSwitchedToTitle = "";
    static long lastSwitchedTick;

    internal static bool ShouldIgnoreForegroundClass(string className) =>
        className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "MultitaskingViewFrame" or "TaskListThumbnailWnd" or "XamlExplorerHostIslandWindow" or "Chrome_RenderWidgetHostHWND" or "Intermediate D3D Window";

    internal static bool ShouldIgnoreForegroundTitle(string title)
    {
        string t = (title ?? "").Trim();
        return t.Length == 0 ||
               string.Equals(t, "Task Switching", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(t, "Chrome Legacy Window", StringComparison.OrdinalIgnoreCase);
    }

    static string WindowClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        var sb = new StringBuilder(128);
        return GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    internal static bool IsTrackableForegroundWindow(IntPtr hwnd)
    {
        if (!IsCandidateTargetWindow(hwnd)) return false;
        IntPtr root = GetAncestor(hwnd, GA_ROOT);
        if (root != IntPtr.Zero) hwnd = root;
        if (ShouldIgnoreForegroundTitle(WindowTitle(hwnd))) return false;
        if (PrivacyAppPolicy.IsForegroundSensitive(hwnd)) return false;
        return true;
    }

    internal static bool IsCandidateTargetWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsWindowCloaked(hwnd) || IsOwnWindow(hwnd)) return false;
        IntPtr root = GetAncestor(hwnd, GA_ROOT);
        if (root != IntPtr.Zero) hwnd = root;
        return !ShouldIgnoreForegroundClass(WindowClassName(hwnd));
    }

    internal static void StartForegroundTracker()
    {
        if (ForegroundWindowOverride != null) return;
        lock (FgHookGate)
        {
            if (fgHookHandle != IntPtr.Zero) return;
            IntPtr cur = GetForegroundWindow();
            if (IsTrackableForegroundWindow(cur))
            {
                IntPtr curRoot = GetAncestor(cur, GA_ROOT);
                if (curRoot != IntPtr.Zero) cur = curRoot;
                lock (SwitchGate) lastObservedFgHwnd = cur;
            }
            fgHookDelegate = (_, _, hwnd, _, _, _, _) =>
            {
                if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
                IntPtr root = GetAncestor(hwnd, GA_ROOT);
                if (root != IntPtr.Zero && root != hwnd) return;
                if (!IsTrackableForegroundWindow(hwnd)) return;
                string title = WindowTitle(hwnd);
                long now = Environment.TickCount64;
                IntPtr prev;
                bool skipDup;
                lock (SwitchGate)
                {
                    prev = lastObservedFgHwnd;
                    if (hwnd == prev) return;
                    lastObservedFgHwnd = hwnd;
                    skipDup = lastSwitchedToHwnd == hwnd && now - lastSwitchedTick >= 0 && now - lastSwitchedTick < 1000;
                }
                if (!skipDup && prev != IntPtr.Zero && IsWindow(prev) && prev != hwnd && !IsOwnWindow(prev))
                    RecordWindowSwitch(prev, hwnd, title, now);
                UiaBridge.ScheduleBrowserTabTermsRefresh(hwnd);
            };
            IntPtr hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, fgHookDelegate, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (hook == IntPtr.Zero)
            {
                fgHookDelegate = null;
                return;
            }
            fgHookHandle = hook;
        }
    }

    internal static void StopForegroundTracker()
    {
        lock (FgHookGate)
        {
            IntPtr hook = fgHookHandle;
            fgHookHandle = IntPtr.Zero;
            if (hook != IntPtr.Zero)
            {
                try { UnhookWinEvent(hook); } catch { }
            }
            fgHookDelegate = null;
        }
    }

    static bool IsWindowPrivacyShielded(IntPtr hwnd) => PrivacyAppPolicy.IsWindowSensitive(hwnd, out _);

    static string SafeTitleForLog(IntPtr hwnd) => PrivacyRedactor.RedactText(WindowTitle(hwnd).ReplaceLineEndings(" "));

    internal static void RecordWindowSwitch(IntPtr fromHwnd, IntPtr toHwnd, string toTitle, long nowTick)
    {
        if (fromHwnd == IntPtr.Zero || toHwnd == IntPtr.Zero || fromHwnd == toHwnd) return;
        // Neither endpoint of a recorded switch may be a privacy-shielded window (fail-closed on unknown process).
        if (IsWindowPrivacyShielded(fromHwnd) || IsWindowPrivacyShielded(toHwnd)) return;
        string cleanTitle = (toTitle ?? "").Trim();
        if (cleanTitle.Length == 0) cleanTitle = WindowTitle(toHwnd).Trim();
        lock (SwitchGate)
        {
            prevSwitchedFromHwnd = fromHwnd;
            lastSwitchedToHwnd = toHwnd;
            lastSwitchedToTitle = cleanTitle;
            lastSwitchedTick = nowTick;
            lastObservedFgHwnd = toHwnd;
        }
        if (ForegroundWindowOverride == null)
            Program.Log($"window switch recorded prev='{SafeTitleForLog(fromHwnd)}' -> to='{PrivacyRedactor.RedactText(lastSwitchedToTitle).ReplaceLineEndings(" ")}'");
    }

    internal static bool ShouldReturnToPreviousWindow(
        IntPtr fgNow, string fgTitleNow, long nowTick,
        IntPtr prevHwnd, IntPtr toHwnd, string toTitle, long switchedTick, long windowMs = 60_000)
    {
        if (prevHwnd == IntPtr.Zero || toHwnd == IntPtr.Zero || prevHwnd == toHwnd) return false;
        if (fgNow != toHwnd) return false;
        if (nowTick - switchedTick < 0 || nowTick - switchedTick > windowMs) return false;
        string want = (toTitle ?? "").Trim();
        if (want.Length == 0) return true;
        return string.Equals((fgTitleNow ?? "").Trim(), want, StringComparison.Ordinal);
    }

    internal static bool TryGoBackToPreviousWindow(out string previousTitle)
    {
        previousTitle = "";
        IntPtr prevHwnd, toHwnd;
        string toTitle;
        long switchedTick;
        lock (SwitchGate)
        {
            prevHwnd = prevSwitchedFromHwnd;
            toHwnd = lastSwitchedToHwnd;
            toTitle = lastSwitchedToTitle;
            switchedTick = lastSwitchedTick;
        }
        IntPtr fgNow = ForegroundWindow();
        if (fgNow != IntPtr.Zero && PrivacyAppPolicy.IsForegroundSensitive(fgNow, includeSelf: false)) return false;
        string fgTitle = WindowTitle(fgNow);
        string expectedTitle = toTitle;
        if (expectedTitle.Length == 0 && toHwnd != IntPtr.Zero) expectedTitle = WindowTitle(toHwnd).Trim();
        if (!IsWindow(prevHwnd) || !IsWindow(toHwnd) ||
            !ShouldReturnToPreviousWindow(fgNow, fgTitle, Environment.TickCount64, prevHwnd, toHwnd, expectedTitle, switchedTick))
            return false;
        previousTitle = WindowTitle(prevHwnd);
        lock (SwitchGate)
        {
            prevSwitchedFromHwnd = IntPtr.Zero;
            lastSwitchedToHwnd = IntPtr.Zero;
            lastSwitchedToTitle = "";
            lastObservedFgHwnd = prevHwnd;
        }
        bool ok = ForceForegroundWindow(prevHwnd, recordSwitch: false);
        if (!ok)
        {
            lock (SwitchGate)
            {
                if (lastObservedFgHwnd == prevHwnd) lastObservedFgHwnd = fgNow;
                prevSwitchedFromHwnd = prevHwnd;
                lastSwitchedToHwnd = toHwnd;
                lastSwitchedToTitle = expectedTitle;
                lastSwitchedTick = switchedTick;
            }
        }
        return ok;
    }

    /// <summary>
    /// Reliably transfers foreground focus from a background voice agent without triggering Windows'
    /// orange/red taskbar flash (AllowSetForegroundWindow + AttachThreadInput + temporary topmost raise + Alt-lock fallback).
    /// </summary>
    internal static bool ForceForegroundWindow(IntPtr hwnd, bool recordSwitch = true)
    {
        if (IsDryRun) return false;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        if (!IsCandidateTargetWindow(hwnd)) return false;
        IntPtr initialFg = GetForegroundWindow();
        // Never steal focus from UAC, lock screen, credential UI, or other security surfaces.
        // Feather's own launcher/widget are not security surfaces; transferring focus away from them is normal.
        if (initialFg != IntPtr.Zero && initialFg != hwnd && PrivacyAppPolicy.IsForegroundSensitive(initialFg, includeSelf: false))
            return false;
        bool FinishSwitch(bool ok)
        {
            if (ok && recordSwitch && initialFg != IntPtr.Zero && initialFg != hwnd && IsTrackableForegroundWindow(initialFg) && !IsWindowPrivacyShielded(hwnd))
                RecordWindowSwitch(initialFg, hwnd, WindowTitle(hwnd), Environment.TickCount64);
            return ok;
        }
        const int ASFW_ANY = -1;
        const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_SHOWWINDOW = 0x0040;
        try { AllowSetForegroundWindow(ASFW_ANY); } catch { }
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, 9); // SW_RESTORE
            Thread.Sleep(12);    // let the restored window become activatable (minimize/restore race)
        }
        if (initialFg == hwnd) return true;

        SetForegroundWindow(hwnd);
        if (GetForegroundWindow() == hwnd) return FinishSwitch(true);

        uint curTid = GetCurrentThreadId();
        IntPtr fg = GetForegroundWindow();
        uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        uint targetTid = GetWindowThreadProcessId(hwnd, out _);
        bool attachedFg = false, attachedTarget = false;
        try
        {
            if (fgTid != 0 && fgTid != curTid) attachedFg = AttachThreadInput(curTid, fgTid, true);
            if (targetTid != 0 && targetTid != curTid && targetTid != fgTid) attachedTarget = AttachThreadInput(curTid, targetTid, true);
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9);
            else ShowWindow(hwnd, 5); // SW_SHOW
            BringWindowToTop(hwnd);
            bool wasTopMost = IsWindowTopMost(hwnd);
            if (!wasTopMost)
                SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            try { SetForegroundWindow(hwnd); }
            finally
            {
                if (!wasTopMost)
                    try { SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW); } catch { }
            }
        }
        catch { }
        finally
        {
            if (attachedTarget) try { AttachThreadInput(curTid, targetTid, false); } catch { }
            if (attachedFg) try { AttachThreadInput(curTid, fgTid, false); } catch { }
        }
        if (GetForegroundWindow() == hwnd) return FinishSwitch(true);
        // Activation after restore/Alt-Tab can complete asynchronously; give Windows a brief settle window.
        for (int i = 0; i < 3 && GetForegroundWindow() != hwnd; i++) Thread.Sleep(8);
        if (GetForegroundWindow() == hwnd) return FinishSwitch(true);

        // Focus may have moved to a security surface while we retried; never inject into it.
        IntPtr fgBeforeAlt = GetForegroundWindow();
        if (fgBeforeAlt != IntPtr.Zero && fgBeforeAlt != hwnd && PrivacyAppPolicy.IsForegroundSensitive(fgBeforeAlt, includeSelf: false))
            return false;
        // Final Windows foreground-lock release: brief synthetic Alt tap around SetForegroundWindow.
        try
        {
            SendInput(1, KeyInput(0x12, false), Marshal.SizeOf<INPUT>()); // VK_MENU down
            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);
        }
        catch { }
        finally
        {
            try { SendInput(1, KeyInput(0x12, true), Marshal.SizeOf<INPUT>()); } catch { } // VK_MENU up
        }
        for (int i = 0; i < 8 && GetForegroundWindow() != hwnd; i++)
            Thread.Sleep(8);
        return FinishSwitch(GetForegroundWindow() == hwnd);
    }

    static bool HasUnsafeControlChars(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (char c in value)
            if (char.IsControl(c)) return true;
        return false;
    }

    static bool TryGetTargetScheme(string target, out string scheme)
    {
        scheme = "";
        int colon = target.IndexOf(':');
        if (colon <= 0) return false;
        // A single drive letter followed by a path separator is a local path, not a URI scheme.
        if (colon == 1 && char.IsAsciiLetter(target[0]) && target.Length > 2 && (target[2] == '\\' || target[2] == '/'))
            return false;
        for (int i = 0; i < colon; i++)
        {
            char c = target[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')) return false;
        }
        if (!char.IsAsciiLetter(target[0])) return false;
        scheme = target[..colon].ToLowerInvariant();
        return true;
    }

    static bool IsBlockedOpenScheme(string scheme) => scheme is
        "javascript" or "data" or "vbscript" or "ms-msdt" or "ms-msdt2" or "file" or "search-ms" or
        "ms-officecmd" or "ms-word" or "ms-excel" or "ms-powerpoint" or "ms-access" or "shell" or
        "cmd" or "powershell" or "pwsh";

    static readonly HashSet<string> GenericWebFallbackWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "settings", "files", "folder", "window", "tab", "page", "app", "video", "song", "music",
        "game", "menu", "home", "back", "email", "mail", "chat", "notes", "code", "work",
        "search", "browser", "computer", "screen", "trash", "bin", "desktop", "downloads",
        "documents", "pictures", "videos",
        "file", "open", "close", "start", "stop", "show", "hide", "minimize", "maximize",
        "restore", "refresh", "reload", "save", "copy", "paste", "delete", "cancel", "ok",
        "yes", "no", "the", "this", "that", "it", "here", "there", "now", "please", "thanks",
        "volume", "mute", "unmute", "lock", "sleep", "shutdown", "restart", "power", "my",
        "your", "new", "old", "next", "previous", "last", "first", "help", "about", "info",
        "exit", "quit", "run", "edit", "view", "tools", "tool", "windows", "system", "update",
        "install", "uninstall", "download", "upload", "send", "receive", "call", "answer",
        "play", "pause", "resume", "skip", "seek", "forward", "rewind", "up", "down", "left",
        "right", "top", "bottom", "center", "middle",
        "spreadsheet", "document", "photo", "image", "picture", "audio", "sound", "speaker",
        "microphone", "mic", "camera", "printer", "network", "wifi", "bluetooth", "battery",
        "display", "keyboard", "mouse", "touchpad", "clipboard", "history", "bookmark", "bookmarks",
        "calendar", "calculator", "clock", "weather", "news", "map", "maps", "drive", "cloud",
        "chest", "brain", "gravity", "data", "mental", "something", "anything", "nothing", "everything",
        "store", "shop", "bank", "cart", "order", "invoice", "report", "project", "terminal",
        "console", "task", "process", "manager", "control", "panel", "dialog", "popup", "button",
        "link", "field", "form", "list", "item", "text", "note", "you", "we", "they", "he",
        "she", "me", "us", "them", "his", "her", "their", "our", "and", "or", "but", "if",
        "then", "else", "for", "of", "to", "in", "on", "at", "by", "with", "from", "as",
        "is", "are", "was", "were", "be", "been", "being", "do", "does", "did", "can",
        "could", "will", "would", "should", "may", "might", "must", "not",
        "javascript", "vbscript", "data", "cmd", "powershell", "pwsh", "shell", "script",
        "localhost", "http", "https", "www"
    };

    static readonly HashSet<string> NonTldFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "exe", "dll", "sys", "bat", "cmd", "ps1", "psm1", "psd1", "vbs", "vbe", "js", "jse",
        "wsf", "wsh", "msi", "msp", "lnk", "url", "scr", "txt", "pdf", "doc", "docx", "xls",
        "xlsx", "ppt", "pptx", "png", "jpg", "jpeg", "gif", "bmp", "webp", "mp3", "mp4", "wav",
        "zip", "rar", "7z", "json", "xml", "csv", "html", "htm", "css", "md", "py", "rb", "sh",
        "apk", "iso", "img", "bin", "dat", "log", "ini", "cfg", "reg", "tmp", "bak"
    };

    static string TrimWebPunctuation(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        int start = 0, end = s.Length;
        while (start < end && s[start] is '"' or '\'' or '(' or '[' or '{' or '<') start++;
        while (end > start && s[end - 1] is '.' or ',' or '!' or '?' or ';' or ':' or ')' or ']' or '}' or '"' or '\'' or '>') end--;
        return start == 0 && end == s.Length ? s : s[start..end];
    }

    static bool IsValidWebDomainHost(string host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 253) return false;
        string[] labels = host.Split('.');
        if (labels.Length < 2) return false;
        for (int i = 0; i < labels.Length; i++)
        {
            string label = labels[i];
            if (label.Length == 0 || label.Length > 63) return false;
            if (label[0] == '-' || label[^1] == '-') return false;
            for (int j = 0; j < label.Length; j++)
            {
                char c = label[j];
                if (!(char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
            }
        }
        string tld = labels[^1].ToLowerInvariant();
        if (tld.Length < 2 || tld.Length > 24) return false;
        if (NonTldFileExtensions.Contains(tld)) return false;
        if (tld.StartsWith("xn--", StringComparison.Ordinal))
        {
            if (tld.Length < 6) return false;
            for (int j = 4; j < tld.Length; j++)
                if (!(char.IsAsciiLetterOrDigit(tld[j]) || tld[j] == '-')) return false;
            return true;
        }
        for (int j = 0; j < tld.Length; j++)
            if (!char.IsAsciiLetter(tld[j])) return false;
        return true;
    }

    /// <summary>Builds https:// URL only when the target is already an explicit syntactically valid domain (no single-token guessing).</summary>
    internal static bool TryBuildExplicitDomainUrl(string target, out string url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(target)) return false;
        string s = TrimWebPunctuation(target.Trim());
        if (s.Length < 4 || s.Length > 253) return false;
        if (HasUnsafeControlChars(s)) return false;
        if (s.IndexOfAny([' ', '\t', '\r', '\n', '\\', '/', '?', '#', '@', ':', '"', '\'']) >= 0) return false;
        if (s[0] == '.' || s[^1] == '.' || s.Contains("..", StringComparison.Ordinal)) return false;
        if (s.IndexOf('.') <= 0) return false;
        if (!IsValidWebDomainHost(s)) return false;
        string candidate = "https://" + s;
        if (!BrowserUrlHelpers.IsSafeNavigationUrl(candidate)) return false;
        if (PrivacyRedactor.HasSecret(candidate)) return false;
        url = candidate;
        return true;
    }

    /// <summary>Universal clean single-token web fallback (bare brand-like token only; rejects generic OS/English nouns).</summary>
    internal static bool TryBuildSingleTokenWebUrl(string target, out string url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(target)) return false;
        string s = TrimWebPunctuation(target.Trim());
        if (s.Length < 2 || s.Length > 31) return false;
        if (s.IndexOf('.') >= 0) return false;
        bool hasLetter = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsAsciiLetter(c)) hasLetter = true;
            else if (!(char.IsAsciiDigit(c) || c == '-')) return false;
        }
        if (!hasLetter) return false;
        if (s[0] == '-' || s[^1] == '-') return false;
        string lower = s.ToLowerInvariant();
        if (GenericWebFallbackWords.Contains(lower) || FuzzyGenericWords.Contains(lower)) return false;
        string candidate = "https://" + lower + ".com";
        if (!BrowserUrlHelpers.IsSafeNavigationUrl(candidate)) return false;
        if (PrivacyRedactor.HasSecret(candidate)) return false;
        url = candidate;
        return true;
    }

    internal static bool TryResolveDirectWebUrl(string target, out string url, bool allowSingleToken = true)
    {
        if (TryBuildExplicitDomainUrl(target, out url)) return true;
        return allowSingleToken && TryBuildSingleTokenWebUrl(target, out url);
    }

    internal static bool LooksLikeDirectFileTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        string s = target.Trim();
        if (s.IndexOf('\\') >= 0 || s.IndexOf('/') >= 0) return true;
        return s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
               s.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
               s.EndsWith(".url", StringComparison.OrdinalIgnoreCase) ||
               s.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
               s.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
    }

    public static bool OpenTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        string trimmed = target.Trim();
        if (trimmed.Length == 0 || HasUnsafeControlChars(trimmed)) return false;
        bool hasScheme = TryGetTargetScheme(trimmed, out string scheme);
        if (hasScheme)
        {
            if (IsBlockedOpenScheme(scheme)) return false;
            if (scheme == "ms-settings")
            {
                if (trimmed.Length > 240 || trimmed.IndexOfAny(['"', '\'', ';', '&', '|', '<', '>']) >= 0) return false;
            }
            else if (scheme is "http" or "https")
            {
                if (!BrowserUrlHelpers.IsSafeNavigationUrl(trimmed)) return false;
            }
            // Unknown custom handlers are refused rather than handed to ShellExecute.
            else return false;
        }
        var handler = OpenTargetOverride;
        if (handler != null) return handler(target);
        if (IsDryRun) return false;
        if (hasScheme)
        {
            if (TryOpenUrlInForegroundBrowser(trimmed)) return true;
            try
            {
                IntPtr fgBefore = GetForegroundWindow();
                try { AllowSetForegroundWindow(-1); } catch { }
                Process.Start(new ProcessStartInfo(trimmed) { UseShellExecute = true });
                if (scheme is "http" or "https") BringDefaultBrowserToFrontAsync(fgBefore);
                return true;
            }
            catch { return false; }
        }
        if (TryBuildExplicitDomainUrl(trimmed, out string explicitDomainUrl))
        {
            if (IsDryRun) return false;
            if (TryOpenUrlInForegroundBrowser(explicitDomainUrl)) return true;
            try
            {
                IntPtr fgBefore = GetForegroundWindow();
                try { AllowSetForegroundWindow(-1); } catch { }
                Process.Start(new ProcessStartInfo(explicitDomainUrl) { UseShellExecute = true });
                BringDefaultBrowserToFrontAsync(fgBefore);
                return true;
            }
            catch { return false; }
        }
        try { AllowSetForegroundWindow(-1); } catch { }
        try
        {
            string resolved = ResolveKnownExePath(trimmed);
            if (string.IsNullOrWhiteSpace(resolved) || HasUnsafeControlChars(resolved)) return false;
            var psi = new ProcessStartInfo(resolved) { UseShellExecute = true };
            Process.Start(psi);
            return true;
        }
        catch
        {
            // StartApps is the authoritative Start Menu catalog once loaded; skip recursive .lnk scanning on misses.
            if (CachedStartApps != null) return false;
            return OpenFromStartMenu(Path.GetFileNameWithoutExtension(trimmed));
        }
    }

    static bool IsWindowCloaked(IntPtr hwnd)
    {
        try { return DwmGetWindowAttribute(hwnd, 14 /*DWMWA_CLOAKED*/, out int cloaked, sizeof(int)) == 0 && cloaked != 0; }
        catch { return false; }
    }

    /// <summary>
    /// Tiered window-focus scorer (adapted from MIT/Apache-2.0 DeskDive src/desktop/focus.rs).
    /// Exact title > exact process stem > title suffix (" - Brave") > substring > token hits.
    /// </summary>
    internal static bool ContainsWholeWord(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle)) return false;
        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(haystack[idx - 1]);
            int end = idx + needle.Length;
            bool rightOk = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk) return true;
            idx = end;
        }
        return false;
    }

    // Generic secondary-window role words (not app names): helper/watcher/popup windows of the same app
    // inherit its process name and often its title prefix, so they must not outrank the main window.
    static readonly string[] HelperWindowWords =
    {
        "watcher", "helper", "updater", "extension", "overlay", "tray", "popup", "notification", "notifications",
        "splash", "widget", "mini", "background", "daemon", "preview"
    };

    internal static bool IsHelperWindowTitle(string title)
    {
        string t = (title ?? "").Trim().ToLowerInvariant();
        if (t.Length == 0) return false;
        foreach (string w in HelperWindowWords)
            if (ContainsWholeWord(t, w)) return true;
        return false;
    }

    internal static int ScoreFocusWindow(string titleRaw, string procRaw, string queryRaw)
    {
        string want = (queryRaw ?? "").Trim().ToLowerInvariant();
        if (want.Length == 0) return 0;
        want = want.Trim('.', '!', '?', ',', '"', '\'');
        foreach (string suffix in new[] { " application", " program", " window", " browser", " app" })
        {
            if (want.EndsWith(suffix, StringComparison.Ordinal) && want.Length > suffix.Length)
            {
                want = want[..^suffix.Length].Trim();
                break;
            }
        }
        if (want.Length == 0) return 0;
        string title = (titleRaw ?? "").Trim().ToLowerInvariant();
        string proc = (procRaw ?? "").Trim().ToLowerInvariant();
        if (proc.EndsWith(".exe", StringComparison.Ordinal)) proc = proc[..^4];
        if (title.Length == 0 && proc.Length == 0) return 0;
        string wantCompact = CompactAlnum(want);
        // Tier 1: exact title, then exact process name. Both strictly outrank any longer
        // prefix/substring match, so "Antigravity" never loses to "Antigravity Quota Watcher".
        if (title == want) return 120;
        if (wantCompact.Length >= 4 && CompactAlnum(title) == wantCompact) return 118;
        bool titleHasWant = ContainsWholeWord(title, want);
        int extraWords = 0;
        if (titleHasWant)
        {
            int idx = title.IndexOf(want, StringComparison.Ordinal);
            string rest = idx >= 0 ? title.Remove(idx, want.Length) : title;
            foreach (string tok in rest.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (tok.Any(char.IsLetterOrDigit)) extraWords++;
        }
        int score;
        if (proc == want)
        {
            // Same-process helper windows ("Antigravity Quota Watcher") inherit the process name too;
            // demote a title-extension window below the app's own window (whose title is usually
            // the document/project name) and below an exact title match.
            score = !titleHasWant ? 100 : Math.Max(78, 96 - extraWords * 8);
        }
        else if (wantCompact.Length >= 4 && CompactAlnum(proc) == wantCompact)
        {
            score = !titleHasWant ? 98 : Math.Max(76, 94 - extraWords * 8);
        }
        else if (TitleSuffixEquals(title, want))
        {
            score = 85;
        }
        else if (titleHasWant)
        {
            // Whole-word title match inside a longer title ("Antigravity Quota Watcher", "Wordle - NYT - Brave"):
            // the more extra words the title carries, the lower it ranks, always below exact matches.
            score = Math.Max(64, 80 - Math.Max(0, extraWords - 1) * 4);
        }
        else if (proc.Length >= 3 && ContainsWholeWord(want, proc))
        {
            score = 58;
        }
        else if (want.Length >= 3 && proc.Length >= 3 && proc.Contains(want, StringComparison.Ordinal))
        {
            score = 50;
        }
        else
        {
            string[] tokens = want.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int hits = 0;
            foreach (string tok in tokens)
            {
                if (tok.Length < 3 || tok is "app" or "window" or "browser" or "the" or "game") continue;
                if (ContainsWholeWord(title, tok) || proc.Equals(tok, StringComparison.Ordinal)) hits++;
            }
            score = hits > 0 ? Math.Min(55, 45 + hits * 5) : 0;
        }
        // Prefer the main app window over helper/watcher/popup windows of the same app unless the user
        // explicitly asked for the helper (query itself names the role).
        if (score > 0 && score < 120 && !IsHelperWindowTitle(want) && IsHelperWindowTitle(title))
            score = Math.Max(40, score - 8);
        return score;
    }

    static bool TitleSuffixEquals(string title, string want)
    {
        foreach (string sep in new[] { " - ", " — ", " – ", " | " })
        {
            int idx = title.LastIndexOf(sep, StringComparison.Ordinal);
            if (idx >= 0 && title[(idx + sep.Length)..].Trim() == want) return true;
        }
        return false;
    }

    public static bool FocusWindowByName(string query)
    {
        if (IsDryRun || ForegroundWindowOverride != null || string.IsNullOrWhiteSpace(query)) return false;
        IntPtr best = IntPtr.Zero;
        int bestScore = 0;
        bool bestIconic = false;
        bool bestHelper = false;
        long bestArea = 0;
        bool wantHelper = IsHelperWindowTitle(query);
        int selfPid = Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsWindowCloaked(h)) return true;
            if (!IsCandidateTargetWindow(h)) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == selfPid) return true;
            string title = WindowTitle(h);
            if (title.Trim().Length == 0) return true;
            string proc = "";
            try { using var p = Process.GetProcessById((int)pid); proc = p.ProcessName; } catch { }
            // Never focus a privacy-shielded app or security surface over MCP/voice; fail closed when the name is unknown.
            if (proc.Length == 0) return true;
            if (PrivacyAppPolicy.IsPrivacyBlocked(proc, proc) || PrivacyAppPolicy.IsSystemSecurityOrSelf(proc, (int)pid)) return true;
            int score = ScoreFocusWindow(title, proc, query);
            if (score <= 0) return true;
            bool iconic = IsIconic(h);
            bool helper = !wantHelper && IsHelperWindowTitle(title);
            long area = 0;
            if (WindowRect(h, out var wr) && wr.Right > wr.Left && wr.Bottom > wr.Top)
                area = (long)(wr.Right - wr.Left) * (wr.Bottom - wr.Top);
            // Deterministic preference: when the user did not ask for a helper role, a real app window
            // always beats a helper/watcher/extension/popup window (even if the main window is minimized).
            // Otherwise rank by score, then non-minimized over minimized, then larger window.
            bool better;
            if (best == IntPtr.Zero) better = true;
            else if (helper != bestHelper) better = !helper;
            else if (score > bestScore) better = true;
            else if (score == bestScore) better = (!iconic && bestIconic) || (iconic == bestIconic && area > bestArea);
            else better = false;
            if (better) { bestScore = score; best = h; bestIconic = iconic; bestHelper = helper; bestArea = area; }
            return true;
        }, IntPtr.Zero);
        if (best == IntPtr.Zero) return false;
        return ForceForegroundWindow(best);
    }

    static long dynamicTermsTick;
    static int dynamicTermsStartAppCount = -1;
    static string dynamicTermsCache = "";
    static HashSet<string> knownAppTokens = new(StringComparer.OrdinalIgnoreCase);

    static void RefreshDynamicAppTerms()
    {
        long now = Environment.TickCount64;
        int startCount;
        lock (AppsCacheGate)
        {
            startCount = CachedStartApps?.Count ?? -1;
            if (dynamicTermsTick != 0 && now - dynamicTermsTick < 60_000 && startCount == dynamicTermsStartAppCount) return;
        }
        var terms = new List<string>();
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddTerm(string raw, bool toPrompt = true)
        {
            string clean = (raw ?? "").Trim();
            if (clean.Length < 4 || clean.Length > 24) return;
            if (!System.Text.RegularExpressions.Regex.IsMatch(clean, @"^[A-Za-z][A-Za-z0-9\-]*$")) return;
            if (ProtectedProcesses.Contains(clean)) return;
            if (PrivacyAppPolicy.IsPrivacyBlocked(clean, clean) || PrivacyAppPolicy.IsSystemSecurityOrSelf(clean)) return;
            tokens.Add(clean);
            if (!toPrompt) return;
            if (System.Text.RegularExpressions.Regex.IsMatch(clean, @"(?:host|ctrl|driver|daemon|service|helper|updater|setup|uninstall|taskmgr|terminal|monitor|console|readme|license|copying|doc(?:s|umentation|ument)|dokumentation|changelog|donate|feedback|report)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return;
            if (seen.Add(clean) && terms.Count < 10) terms.Add(clean);
        }
        if (ForegroundWindowOverride == null)
        {
            int selfPid = Environment.ProcessId;
            try
            {
                EnumWindows((h, _) =>
                {
                    if (!IsWindowVisible(h)) return true;
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid == 0 || pid == selfPid || WindowTitle(h).Trim().Length == 0) return true;
                    try
                    {
                        using var p = Process.GetProcessById((int)pid);
                        string pn = p.ProcessName ?? "";
                        if (!PrivacyAppPolicy.IsPrivacyBlocked(pn, pn) && !PrivacyAppPolicy.IsSystemSecurityOrSelf(pn, (int)pid)) AddTerm(pn);
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }
        List<(string Name, string AppId)> apps;
        lock (AppsCacheGate) { apps = CachedStartApps; }
        if (apps != null)
        {
            foreach (var (name, _) in apps)
            {
                string trimmed = name.Trim();
                if (trimmed.Length == 0) continue;
                string first = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                if (first.Equals(trimmed, StringComparison.OrdinalIgnoreCase)) AddTerm(first, toPrompt: false);
                else
                {
                    if (first.Length >= 5) tokens.Add(first);
                    string compact = CompactAlnum(trimmed);
                    if (compact.Length >= 4 && compact.Length <= 24) tokens.Add(trimmed);
                }
            }
        }
        lock (AppsCacheGate)
        {
            dynamicTermsCache = string.Join(", ", terms);
            knownAppTokens = tokens;
            dynamicTermsTick = now;
            dynamicTermsStartAppCount = apps?.Count ?? -1;
        }
    }

    static string CompactAlnum(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    static string ConsonantSkeleton(string compact)
    {
        if (string.IsNullOrEmpty(compact)) return "";
        string s = compact
            .Replace("ph", "f").Replace("ck", "k").Replace("dg", "j")
            .Replace("qu", "kw").Replace("c", "k").Replace("q", "k").Replace("z", "s");
        var sb = new StringBuilder(s.Length);
        char prev = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (i > 0 && ch is 'a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'h' or 'w') continue;
            if (ch == prev) continue;
            sb.Append(ch);
            prev = ch;
        }
        return sb.ToString();
    }

    static string VowelFoldedSkeleton(string compact)
    {
        if (string.IsNullOrEmpty(compact)) return "";
        string s = compact
            .Replace("ph", "f").Replace("ck", "k").Replace("dg", "j")
            .Replace("qu", "kw").Replace("c", "k").Replace("q", "k").Replace("z", "s");
        var sb = new StringBuilder(s.Length);
        char prev = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (i == 0 && ch is 'a' or 'e' or 'i' or 'o' or 'u')
            {
                sb.Append('V');
                prev = 'V';
                continue;
            }
            if (ch is 'a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'h' or 'w') continue;
            if (ch == prev) continue;
            sb.Append(ch);
            prev = ch;
        }
        return sb.ToString();
    }

    static int SharedPrefixLen(string a, string b)
    {
        int n = Math.Min(a.Length, b.Length), i = 0;
        while (i < n && a[i] == b[i]) i++;
        return i;
    }

    static int SharedSuffixLen(string a, string b)
    {
        int n = Math.Min(a.Length, b.Length), i = 0;
        while (i < n && a[a.Length - 1 - i] == b[b.Length - 1 - i]) i++;
        return i;
    }

    internal static string GetDynamicAsrTerms()
    {
        RefreshDynamicAppTerms();
        lock (AppsCacheGate) return dynamicTermsCache;
    }

    internal static bool MatchesKnownAppName(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length < 4) return false;
        RefreshDynamicAppTerms();
        lock (AppsCacheGate) return knownAppTokens.Contains(token.Trim());
    }

    static readonly HashSet<string> FuzzyStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "this", "that", "here", "there", "what", "with", "from", "open", "click",
        "play", "stop", "close", "mute", "skip", "seek", "send", "type", "find", "help",
        "page", "window", "browser", "video", "screen", "sound", "audio", "music",
        "setting", "settings", "newtab", "closetab", "nexttab", "search", "google", "website"
    };

    internal static string PhoneticSkeleton(string compact)
    {
        if (string.IsNullOrEmpty(compact)) return "";
        string s = compact
            .Replace("ph", "f").Replace("ck", "c").Replace("sh", "s").Replace("ch", "c")
            .Replace("dg", "g").Replace("qu", "kw").Replace("x", "cs")
            .Replace("j", "g").Replace("b", "p").Replace("d", "t")
            .Replace("v", "f").Replace("z", "s").Replace("k", "c").Replace("q", "c");
        var sb = new StringBuilder(s.Length);
        char prev = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch is 'a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'h' or 'w') continue;
            if (ch == prev) continue;
            sb.Append(ch);
            prev = ch;
        }
        return sb.ToString();
    }

    // Generic words/pronouns/UI nouns that must never be treated as a fuzzy app or bookmark name.
    // No app/site names live here; this is only the safety bar against short garbage and generic requests.
    static readonly HashSet<string> FuzzyGenericWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "it", "its", "it's", "that", "this", "these", "those", "here", "there", "what", "which", "where", "when", "how", "why", "who",
        "screen", "tab", "tabs", "window", "windows", "video", "videos", "app", "apps", "application", "program", "browser", "page", "site", "website", "url",
        "something", "anything", "nothing", "everything", "thing", "stuff", "one", "some", "any", "all",
        "open", "close", "click", "play", "stop", "start", "mute", "unmute", "skip", "seek", "send", "type", "write", "press", "scroll",
        "find", "search", "help", "launch", "run", "use", "using", "get", "go", "to", "at", "on", "in", "of", "a", "an", "the", "my", "your", "our", "their", "his", "her",
        "me", "you", "we", "they", "them", "us", "i", "and", "or", "but", "if", "then", "for", "with", "from", "into", "onto", "about",
        "please", "thanks", "thank", "now", "just", "like", "ok", "okay", "yes", "no", "not", "do", "does", "did", "is", "are", "was", "were", "be", "been", "being",
        "have", "has", "had", "will", "would", "could", "should", "may", "might", "must", "can", "more", "less", "up", "down", "left", "right", "top", "bottom",
        "new", "old", "next", "previous", "prev", "last", "first", "second", "third", "audio", "sound", "music", "song", "settings", "setting",
        "file", "folder", "files", "desktop", "computer", "pc", "system", "volume", "mute", "unmute", "www", "http", "https", "com"
    };

    static double JaroWinkler(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0;
        if (string.Equals(a, b, StringComparison.Ordinal)) return 1;
        int lenA = a.Length, lenB = b.Length;
        int window = Math.Max(lenA, lenB) / 2 - 1;
        if (window < 0) window = 0;
        var aMatch = new bool[lenA];
        var bMatch = new bool[lenB];
        int matches = 0;
        for (int i = 0; i < lenA; i++)
        {
            int start = Math.Max(0, i - window);
            int end = Math.Min(i + window + 1, lenB);
            for (int j = start; j < end; j++)
            {
                if (bMatch[j] || a[i] != b[j]) continue;
                aMatch[i] = true;
                bMatch[j] = true;
                matches++;
                break;
            }
        }
        if (matches == 0) return 0;
        int transpositions = 0;
        int k = 0;
        for (int i = 0; i < lenA; i++)
        {
            if (!aMatch[i]) continue;
            while (!bMatch[k]) k++;
            if (a[i] != b[k]) transpositions++;
            k++;
        }
        double m = matches;
        double jaro = (m / lenA + m / lenB + (m - transpositions / 2.0) / m) / 3.0;
        int prefix = 0;
        int maxPrefix = Math.Min(4, Math.Min(lenA, lenB));
        while (prefix < maxPrefix && a[prefix] == b[prefix]) prefix++;
        return jaro + prefix * 0.1 * (1.0 - jaro);
    }

    /// <summary>Zero-hardcode fuzzy score: token coverage + Jaro-Winkler + normalized Levenshtein + phonetic skeleton.</summary>
    internal static double FuzzyAppNameScore(string query, string candidate)
    {
        string qClean = CleanName(query ?? "");
        string q = CompactAlnum(query ?? "");
        string c = CompactAlnum(candidate ?? "");
        if (qClean.Length < 3 || q.Length < 3 || c.Length < 3) return 0;
        if (q.Length > 36 || c.Length > 48) return 0;
        if (FuzzyGenericWords.Contains(qClean)) return 0;
        string[] qTokens = qClean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (qTokens.Length == 0) return 0;
        bool allGeneric = true;
        foreach (string tok in qTokens)
        {
            if (!FuzzyGenericWords.Contains(tok)) { allGeneric = false; break; }
        }
        if (allGeneric) return 0;
        bool multiWord = qTokens.Length >= 2;
        int maxLen = Math.Max(q.Length, c.Length);
        double jw = JaroWinkler(q, c);
        double lev = 1.0 - FuzzyCommands.Distance(q, c) / (double)maxLen;
        double score = Math.Max(jw, lev);
        string qPh = PhoneticSkeleton(q);
        string cPh = PhoneticSkeleton(c);
        if (qPh.Length >= 3 && qPh == cPh && q[0] == c[0] && (Math.Abs(q.Length - c.Length) <= 1 || qPh.Length >= 4))
            score = Math.Max(score, 0.86);
        if (multiWord)
        {
            int covered = 0;
            foreach (string tok in qTokens)
            {
                if (tok.Length < 3) continue;
                if (c.Contains(tok, StringComparison.Ordinal) || JaroWinkler(tok, c) >= 0.85) covered++;
            }
            if (covered == 1 && covered < qTokens.Length) score *= 0.85;
            int suf = SharedSuffixLen(q, c);
            if (suf >= 4 && c.Length >= 8 && suf >= (int)Math.Ceiling(c.Length * 0.5))
            {
                string qPrefix = q[..^suf];
                string cPrefix = c[..^suf];
                if (qPrefix.Length >= 2 && cPrefix.Length >= 2 && !FuzzyGenericWords.Contains(qPrefix))
                {
                    double prefixSim = JaroWinkler(qPrefix, cPrefix);
                    if (prefixSim >= 0.55)
                    {
                        double suffixCov = suf / (double)c.Length;
                        double compound = 0.5 * prefixSim + 0.5 * (0.7 + 0.3 * suffixCov);
                        if (compound >= 0.72)
                            score = Math.Max(score, 0.805 + (compound - 0.72) * 0.5);
                    }
                }
            }
        }
        return score;
    }

    static string ResolveFuzzyFallback(string raw, string want, IEnumerable<string> candidates)
    {
        if (candidates == null) return null;
        string qClean = CleanName(raw ?? "");
        if (qClean.Length < 3 || FuzzyGenericWords.Contains(qClean)) return null;
        string qComp = CompactAlnum(raw ?? "");
        if (qComp.Length < 3) return null;
        string best = null;
        double bestScore = 0, secondScore = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string cand in candidates)
        {
            if (string.IsNullOrWhiteSpace(cand)) continue;
            string cComp = CompactAlnum(cand);
            if (cComp.Length < 3 || !seen.Add(cComp)) continue;
            double score = FuzzyAppNameScore(raw, cand);
            if (score <= 0) continue;
            if (score > bestScore)
            {
                if (best != null) secondScore = Math.Max(secondScore, bestScore);
                bestScore = score;
                best = cand;
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }
        if (best == null || bestScore < 0.805) return null;
        if (secondScore > 0 && bestScore - secondScore < 0.08) return null;
        return best;
    }

    static List<string> CollectFuzzyCandidates()
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return;
            string clean = rawName.Trim();
            if (clean.Length < 3 || clean.Length > 80) return;
            string compact = CompactAlnumSafe(clean);
            if (compact.Length < 3) return;
            string norm = CleanName(clean);
            if (norm.Length == 0 || FuzzyGenericWords.Contains(norm)) return;
            if (seen.Add(compact)) list.Add(clean);
        }
        List<(string Name, string AppId)> apps = null;
        lock (AppsCacheGate) apps = CachedStartApps;
        if (apps != null)
        {
            foreach (var (name, appId) in apps)
            {
                if (IsNonAppStartShortcut(name, appId)) continue;
                if (PrivacyAppPolicy.IsPrivacyBlocked(name, name) || PrivacyAppPolicy.IsSystemSecurityOrSelf(name)) continue;
                if (ProtectedProcesses.Contains(CleanName(name))) continue;
                Add(name);
            }
        }
        if (ForegroundWindowOverride == null)
        {
            int selfPid = Environment.ProcessId;
            int winCount = 0;
            try
            {
                EnumWindows((h, _) =>
                {
                    if (!IsWindowVisible(h) || IsWindowCloaked(h)) return true;
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid == 0 || pid == selfPid) return true;
                    string proc = ProcessNameForPid(pid);
                    if (proc.Length == 0) return true;
                    string procLow = proc.Trim().ToLowerInvariant();
                    if (procLow.EndsWith(".exe", StringComparison.Ordinal)) procLow = procLow[..^4];
                    if (ProtectedProcesses.Contains(procLow) || PrivacyAppPolicy.IsPrivacyBlocked(proc, proc) || PrivacyAppPolicy.IsSystemSecurityOrSelf(proc, (int)pid))
                        return true;
                    Add(proc);
                    string title = WindowTitle(h).Trim();
                    if (title.Length > 0 && !PrivacyRedactor.HasSecret(title))
                    {
                        Add(title);
                        foreach (string sep in new[] { " - ", " | ", " — ", " – " })
                        {
                            int idx = title.LastIndexOf(sep, StringComparison.Ordinal);
                            if (idx > 0 && idx + sep.Length < title.Length)
                                Add(title[(idx + sep.Length)..].Trim());
                        }
                    }
                    winCount++;
                    return winCount < 80;
                }, IntPtr.Zero);
            }
            catch { }
        }
        lock (AppsCacheGate)
        {
            foreach (string token in knownAppTokens) Add(token);
        }
        try
        {
            foreach (var b in EnsureFuzzyBookmarks())
            {
                Add(b.Title);
                Add(b.HostKey);
            }
        }
        catch { }
        return list;
    }

    static string CompactAlnumSafe(string s) => CompactAlnum(s ?? "");

    static readonly object FuzzyBookmarksGate = new();
    static List<(string Title, string Url, string HostKey)> fuzzyBookmarkCache = new();
    static Dictionary<string, (long Ticks, long Length)> fuzzyBookmarkStamps = new(StringComparer.OrdinalIgnoreCase);
    static long fuzzyBookmarkCheckedTick;

    static bool TryOpenUrlInForegroundBrowser(string url)
    {
        if (ForegroundWindowOverride != null || OpenTargetOverride != null || IsDryRun) return false;
        if (string.IsNullOrWhiteSpace(url) || HasUnsafeControlChars(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host)) return false;
        IntPtr fg = ForegroundWindow();
        if (fg == IntPtr.Zero || !IsBrowserWindow(fg) || PrivacyAppPolicy.IsForegroundSensitive(fg)) return false;
        try
        {
            string title = WindowTitle(fg);
            // Fast path: launch the active browser's own exe with the URL arg (single-instance IPC opens a new tab in ~50 ms, zero typing).
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid != 0)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    string exe = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe))
                    {
                        try { AllowSetForegroundWindow(-1); } catch { }
                        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
                        psi.ArgumentList.Add(url);
                        Process.Start(psi);
                        Program.Log($"open url in active browser (ipc) '{title}' -> {BrowserUrlHelpers.SanitizedTabUrl(url)}");
                        return true;
                    }
                }
                catch { }
            }
            Chord(0x11, 0x54); // ctrl+t fallback if exe lookup failed
            Thread.Sleep(50);
            if (ForegroundWindow() != fg) return false;
            TypeText(url, 0);
            Thread.Sleep(15);
            if (ForegroundWindow() != fg) return false;
            Enter();
            Program.Log($"open url in active browser '{title}' -> {BrowserUrlHelpers.SanitizedTabUrl(url)}");
            return true;
        }
        catch { return false; }
    }

    static string[] FuzzyBookmarkPaths()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) return Array.Empty<string>();
        string[] roots =
        {
            Path.Combine(local, "imput", "Helium", "User Data"),
            Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"),
            Path.Combine(local, "Google", "Chrome", "User Data"),
            Path.Combine(local, "Microsoft", "Edge", "User Data"),
        };
        var paths = new List<string>(12);
        foreach (string root in roots)
        {
            paths.Add(Path.Combine(root, "Default", "Bookmarks"));
            for (int i = 1; i <= 3; i++)
            {
                string dir = Path.Combine(root, "Profile " + i);
                try { if (Directory.Exists(dir)) paths.Add(Path.Combine(dir, "Bookmarks")); } catch { }
            }
        }
        return paths.ToArray();
    }

    static bool TryReadFuzzyBookmarkFile(string path, out string text)
    {
        text = null;
        const long maxBytes = 8L * 1024 * 1024;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > maxBytes) return false;
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > maxBytes) return false;
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: false);
            text = reader.ReadToEnd();
            return text.Length > 0;
        }
        catch { text = null; return false; }
    }

    static List<(string Title, string Url, string HostKey)> EnsureFuzzyBookmarks()
    {
        lock (FuzzyBookmarksGate)
        {
            long now = Environment.TickCount64;
            if (now - fuzzyBookmarkCheckedTick < 2000) return fuzzyBookmarkCache;
            fuzzyBookmarkCheckedTick = now;
            string[] paths = FuzzyBookmarkPaths();
            bool changed = fuzzyBookmarkStamps.Count != paths.Length;
            var stamps = new Dictionary<string, (long Ticks, long Length)>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists) stamps[path] = (fi.LastWriteTimeUtc.Ticks, fi.Length);
                    else stamps[path] = (-1, -1);
                }
                catch { stamps[path] = (-1, -1); }
                if (!changed)
                {
                    if (!fuzzyBookmarkStamps.TryGetValue(path, out var old) || old != stamps[path]) changed = true;
                }
            }
            if (!changed && fuzzyBookmarkCache.Count > 0) return fuzzyBookmarkCache;
            var parsed = new List<(string Title, string Url, string HostKey)>(256);
            foreach (string path in paths)
            {
                if (!stamps.TryGetValue(path, out var st) || st.Ticks < 0) continue;
                if (TryReadFuzzyBookmarkFile(path, out string json))
                    BrowserBookmarks.TryParseBookmarksJson(json, parsed);
            }
            var list = new List<(string Title, string Url, string HostKey)>(parsed.Count);
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in parsed)
            {
                if (string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.Url)) continue;
                if (!BrowserUrlHelpers.IsSafeNavigationUrl(item.Url)) continue;
                if (PrivacyRedactor.HasSecret(item.Url) || PrivacyRedactor.HasSecret(item.Title)) continue;
                string key = item.Url + "\n" + item.Title;
                if (!seenUrls.Add(key)) continue;
                list.Add(item);
            }
            fuzzyBookmarkCache = list;
            fuzzyBookmarkStamps = stamps;
            return fuzzyBookmarkCache;
        }
    }

    /// <summary>Read-only fuzzy bookmark lookup; strictly safe http(s), unambiguous high score + margin only.</summary>
    internal static bool TryResolveFuzzyBookmark(string query, out string url, out string label)
    {
        url = null;
        label = null;
        string qClean = CleanName(query ?? "");
        if (qClean.Length < 3 || FuzzyGenericWords.Contains(qClean)) return false;
        var entries = EnsureFuzzyBookmarks();
        if (entries.Count == 0) return false;
        string bestUrl = null, bestLabel = null;
        double bestScore = 0, secondScore = 0;
        foreach (var e in entries)
        {
            if (!BrowserUrlHelpers.IsSafeNavigationUrl(e.Url) || PrivacyRedactor.HasSecret(e.Url) || PrivacyRedactor.HasSecret(e.Title)) continue;
            string host = (e.HostKey ?? "").Trim().ToLowerInvariant();
            int dot = host.IndexOf('.');
            string hostRoot = dot > 0 ? host[..dot] : host;
            double score = Math.Max(FuzzyAppNameScore(query, e.Title),
                Math.Max(FuzzyAppNameScore(query, host), FuzzyAppNameScore(query, hostRoot)));
            if (score <= 0) continue;
            string entryLabel = string.IsNullOrWhiteSpace(e.Title) ? host : e.Title;
            if (score > bestScore)
            {
                if (bestUrl != null && !string.Equals(bestUrl, e.Url, StringComparison.OrdinalIgnoreCase))
                    secondScore = Math.Max(secondScore, bestScore);
                bestScore = score;
                bestUrl = e.Url;
                bestLabel = entryLabel;
            }
            else if (score == bestScore)
            {
                if (bestUrl != null && !string.Equals(bestUrl, e.Url, StringComparison.OrdinalIgnoreCase))
                    secondScore = Math.Max(secondScore, score);
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }
        if (bestUrl == null || bestScore < 0.805) return false;
        if (secondScore > 0 && bestScore - secondScore < 0.08) return false;
        url = bestUrl;
        label = bestLabel;
        return true;
    }

    internal static string ResolveDynamicAppFuzzy(string phrase, IEnumerable<string> candidatesOverride = null)
    {
        string raw = (phrase ?? "").Trim().ToLowerInvariant();
        raw = System.Text.RegularExpressions.Regex.Replace(raw, @"^(?:the|my|your|a|an)\s+", "");
        raw = System.Text.RegularExpressions.Regex.Replace(raw, @"\s+(?:app|application|web\s+browser|browser)$", "").Trim();
        if (raw.Length < 4 || raw.Length > 36) return null;
        if (raw.Contains('.')) return null;
        if (System.Text.RegularExpressions.Regex.IsMatch(raw, @"\b(?:video|launch|latest|stream|email|inbox|post|page|channel|tab|website|site|url|search|music|movie|song|tutorial|article|how|what|why|when|where)\b"))
            return null;
        string want = CompactAlnum(raw);
        if (want.Length < 4 || want.Length > 30 || FuzzyStopWords.Contains(want)) return null;
        string wantSkel = ConsonantSkeleton(want);
        string wantVSkel = VowelFoldedSkeleton(want);
        string wantPSkel = PhoneticSkeleton(want);
        bool multiWord = raw.Contains(' ') || raw.Contains('-');
        IEnumerable<string> pool = candidatesOverride;
        bool customPool = pool != null;
        if (pool == null)
        {
            RefreshDynamicAppTerms();
            lock (AppsCacheGate) pool = knownAppTokens.ToList();
        }
        string best = null;
        int bestScore = 0;
        bool tie = false;
        foreach (string rawCand in pool)
        {
            string c = CompactAlnum(rawCand);
            if (c.Length < 4 || c.Length > 30) continue;
            if (c == want) return rawCand;
            int lenDiff = Math.Abs(c.Length - want.Length);
            int maxLen = Math.Max(c.Length, want.Length);
            if (lenDiff > (multiWord && maxLen >= 9 ? 4 : 2)) continue;
            int d = FuzzyCommands.Distance(want, c);
            int limit = maxLen <= 5 ? 1 : maxLen <= 9 ? 2 : 3;
            int pre = SharedPrefixLen(want, c);
            int suf = SharedSuffixLen(want, c);
            double sim = 1.0 - d / (double)maxLen;
            int score = 0;
            if (d <= Math.Min(1, limit)) score = 95 - d * 10;
            else if (pre >= 2 && lenDiff <= 2 && d <= limit) score = 84 - d * 8;
            else if (maxLen >= 8 && pre >= 1 && suf >= 5 && suf * 2 >= c.Length && sim >= 0.54)
            {
                // Compound-word ASR split match (e.g. "answer gravity" / "antside gravity" / "and high gravity" -> "antigravity").
                score = 62 + (int)Math.Round(sim * 20) + Math.Min(8, suf);
            }
            else if (maxLen >= 8 && pre >= 4 && lenDiff <= 3 && sim >= 0.50)
            {
                // Strong prefix ASR slip on long app names (e.g. "anti-rodi" -> "antigravity").
                score = 62 + (int)Math.Round(sim * 18) + Math.Min(6, pre);
            }
            else if (c.Length >= 5 && maxLen >= 6 && pre >= 2 && lenDiff <= 4)
            {
                string cSkel = ConsonantSkeleton(c);
                int sd = FuzzyCommands.Distance(wantSkel, cSkel);
                if (sd <= 2 && sim >= 0.55 && Math.Abs(wantSkel.Length - cSkel.Length) <= 2)
                    score = 64 + (2 - sd) * 8;
            }
            else if (wantVSkel.Length >= 5 && maxLen >= 7 && lenDiff <= 2 && sim >= 0.50)
            {
                // Initial-vowel ASR slip (e.g. "integrity" -> "antigravity").
                string cVSkel = VowelFoldedSkeleton(c);
                if (cVSkel.Length >= 5 && Math.Abs(wantVSkel.Length - cVSkel.Length) <= 1)
                {
                    int vsd = FuzzyCommands.Distance(wantVSkel, cVSkel);
                    if (vsd <= 1) score = 63 + (1 - vsd) * 8;
                }
            }
            if (score == 0 && wantPSkel.Length >= 3 && sim >= 0.34 && lenDiff <= 5)
            {
                // Voicing/affricate ASR slip (e.g. "chat jubi tea" -> "ChatGPT"; strict exact 3-consonant match "brief" -> "Brave").
                string cPSkel = PhoneticSkeleton(c);
                bool firstAligned = want[0] == c[0] || (wantPSkel.Length > 0 && cPSkel.Length > 0 && wantPSkel[0] == cPSkel[0]);
                if (firstAligned && cPSkel.Length == wantPSkel.Length && wantPSkel == cPSkel &&
                    (wantPSkel.Length >= 4 || (!multiWord && lenDiff <= 1 && want.Length >= 4 && c.Length >= 4)))
                    score = 74;
                else if (wantPSkel.Length >= 4 && cPSkel.Length >= 4 && Math.Abs(wantPSkel.Length - cPSkel.Length) <= 1 && firstAligned && FuzzyCommands.Distance(wantPSkel, cPSkel) == 1)
                    score = 64;
            }
            if (score <= 0) continue;
            if (score > bestScore) { bestScore = score; best = rawCand; tie = false; }
            else if (score == bestScore && !string.Equals(best, rawCand, StringComparison.OrdinalIgnoreCase)) tie = true;
        }
        if (tie) return null;
        if (best != null) return best;
        List<string> fuzzyPool = customPool ? new List<string>(candidatesOverride) : CollectFuzzyCandidates();
        return ResolveFuzzyFallback(raw, want, fuzzyPool);
    }

    static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "services", "lsass", "svchost",
        "winlogon", "dwm", "explorer", "sihost", "taskhostw", "ctfmon", "audiodg", "fontdrvhost",
        "feather", "ollama", "ollama app", "runtimebroker", "searchhost", "startmenuexperiencehost"
    };

    // Host/IDE processes that may have spawned or be observing Feather; never killed without explicit protected approval
    // (and never when they belong to Feather's own process tree).
    static readonly HashSet<string> HostIdeProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "antigravity", "agwatch", "code", "devenv", "cursor", "rider"
    };

    static readonly HashSet<string> CriticalDesktopShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "winlogon", "csrss", "lsass", "dwm"
    };

    static string NormalizeKillProcessName(string processName)
    {
        string low = (processName ?? "").Trim().ToLowerInvariant();
        int slash = low.LastIndexOfAny(['\\', '/']);
        if (slash >= 0) low = low[(slash + 1)..];
        if (low.EndsWith(".exe", StringComparison.Ordinal)) low = low[..^4];
        return low;
    }

    internal static bool IsCriticalDesktopShellProcess(string processName) =>
        CriticalDesktopShellProcesses.Contains(NormalizeKillProcessName(processName));

    sealed class ProcessTreeInfo
    {
        internal int Pid;
        internal int ParentPid;
        internal string Name = "";
    }

    static Dictionary<int, ProcessTreeInfo> SnapshotProcessTree()
    {
        var map = new Dictionary<int, ProcessTreeInfo>();
        IntPtr snap = IntPtr.Zero;
        try
        {
            snap = CreateToolhelp32Snapshot(0x00000002u, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
            var pe = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snap, ref pe))
            {
                do
                {
                    if (pe.th32ProcessID == 0) continue;
                    string name = (pe.szExeFile ?? "").Trim();
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                    map[(int)pe.th32ProcessID] = new ProcessTreeInfo
                    {
                        Pid = (int)pe.th32ProcessID,
                        ParentPid = (int)pe.th32ParentProcessID,
                        Name = name.ToLowerInvariant()
                    };
                } while (Process32NextW(snap, ref pe));
            }
        }
        catch { }
        finally
        {
            if (snap != IntPtr.Zero && snap != new IntPtr(-1))
                try { CloseHandle(snap); } catch { }
        }
        return map;
    }

    static HashSet<int> CollectSelfProcessTree(Dictionary<int, ProcessTreeInfo> map, int selfPid)
    {
        var set = new HashSet<int> { selfPid };
        int cur = selfPid;
        for (int depth = 0; depth < 64; depth++)
        {
            if (!map.TryGetValue(cur, out var node) || node.ParentPid <= 0 || node.ParentPid == cur) break;
            if (!set.Add(node.ParentPid)) break;
            cur = node.ParentPid;
        }
        foreach (var node in map.Values)
        {
            int p = node.Pid;
            for (int depth = 0; depth < 64 && p > 0; depth++)
            {
                if (p == selfPid) { set.Add(node.Pid); break; }
                if (!map.TryGetValue(p, out var pn) || pn.ParentPid <= 0 || pn.ParentPid == p) break;
                p = pn.ParentPid;
            }
        }
        // Protect siblings in the same host/IDE process tree when Feather was launched by a non-shell host
        // (e.g. an IDE watcher spawning both the app and Feather). Never expand to all explorer children.
        if (map.TryGetValue(selfPid, out var selfNode) && selfNode.ParentPid > 0 &&
            map.TryGetValue(selfNode.ParentPid, out var parentNode) &&
            !CriticalDesktopShellProcesses.Contains(parentNode.Name) && !ProtectedProcesses.Contains(parentNode.Name))
        {
            foreach (var node in map.Values)
                if (node.ParentPid == selfNode.ParentPid) set.Add(node.Pid);
        }
        return set;
    }

    static HashSet<string> CollectProcessNames(Dictionary<int, ProcessTreeInfo> map, HashSet<int> pids)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int pid in pids)
            if (map.TryGetValue(pid, out var node) && node.Name.Length > 0) names.Add(node.Name);
        return names;
    }

    static bool IsProtectedHostProcessCore(int pid, string processName, Dictionary<int, ProcessTreeInfo> map,
        HashSet<int> selfTree, HashSet<string> selfTreeNames, out string reason)
    {
        reason = "";
        string low = NormalizeKillProcessName(processName);
        if (low.Length == 0 && map.TryGetValue(pid, out var node)) low = node.Name;
        if (pid == Environment.ProcessId) { reason = "self"; return true; }
        if (selfTree.Contains(pid)) { reason = "feather process tree"; return true; }
        if (low.Length > 0 && selfTreeNames.Contains(low)) { reason = "feather process tree (name)"; return true; }
        if (CriticalDesktopShellProcesses.Contains(low)) { reason = "critical desktop shell"; return true; }
        if (ProtectedProcesses.Contains(low)) { reason = "protected system/self process"; return true; }
        if (HostIdeProcesses.Contains(low)) { reason = "protected host/IDE process"; return true; }
        return false;
    }

    static bool IsAncestorOfSelfOrTreeContainsSelf(int targetPid, Dictionary<int, ProcessTreeInfo> map, int selfPid)
    {
        if (targetPid == selfPid) return true;
        int cur = selfPid;
        for (int depth = 0; depth < 64; depth++)
        {
            if (!map.TryGetValue(cur, out var node) || node.ParentPid <= 0 || node.ParentPid == cur) break;
            if (node.ParentPid == targetPid) return true;
            cur = node.ParentPid;
        }
        foreach (var node in map.Values)
        {
            int p = node.Pid;
            for (int depth = 0; depth < 64 && p > 0; depth++)
            {
                if (p == targetPid) { if (node.Pid == selfPid) return true; break; }
                if (!map.TryGetValue(p, out var pn) || pn.ParentPid <= 0 || pn.ParentPid == p) break;
                p = pn.ParentPid;
            }
        }
        return false;
    }

    static bool TargetTreeContainsProtected(int targetPid, Dictionary<int, ProcessTreeInfo> map,
        HashSet<int> selfTree, HashSet<string> selfTreeNames, out string reason)
    {
        reason = "";
        foreach (var node in map.Values)
        {
            int p = node.Pid;
            bool underTarget = false;
            for (int depth = 0; depth < 64 && p > 0; depth++)
            {
                if (p == targetPid) { underTarget = true; break; }
                if (!map.TryGetValue(p, out var pn) || pn.ParentPid <= 0 || pn.ParentPid == p) break;
                p = pn.ParentPid;
            }
            if (!underTarget) continue;
            if (IsProtectedHostProcessCore(node.Pid, node.Name, map, selfTree, selfTreeNames, out string r))
            {
                reason = r + ":" + node.Name;
                return true;
            }
        }
        return false;
    }

    /// <summary>True for Feather itself, its ancestor/descendant tree, critical shell processes, or protected system processes.</summary>
    internal static bool IsProtectedHostProcess(int pid, string processName, out string reason)
    {
        var map = SnapshotProcessTree();
        int selfPid = Environment.ProcessId;
        var selfTree = CollectSelfProcessTree(map, selfPid);
        var names = CollectProcessNames(map, selfTree);
        return IsProtectedHostProcessCore(pid, processName, map, selfTree, names, out reason);
    }

    internal static bool IsProtectedHostProcess(int pid, string processName) =>
        IsProtectedHostProcess(pid, processName, out _);

    internal static bool IsProtectedHostProcess(string processName) =>
        IsProtectedHostProcess(0, processName, out _);

    static readonly object AppsCacheGate = new();
    static readonly object AppsLoadGate = new();
    static List<(string Name, string AppId)> CachedStartApps;

    internal static void PrewarmInstalledApps()
    {
        _ = Task.Run(() => EnsureStartAppsLoaded());
    }

    static List<(string Name, string AppId)> EnsureStartAppsLoaded()
    {
        lock (AppsCacheGate)
        {
            if (CachedStartApps != null) return CachedStartApps;
        }
        lock (AppsLoadGate)
        {
            lock (AppsCacheGate)
            {
                if (CachedStartApps != null) return CachedStartApps;
            }
            var loaded = new List<(string Name, string AppId)>();
            try
            {
                var psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -Command \"Get-StartApps | ForEach-Object { $_.Name + '|' + $_.AppID }\"")
                {
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p != null)
                {
                    var readTask = p.StandardOutput.ReadToEndAsync();
                    if (p.WaitForExit(4000) && readTask.Wait(500))
                    {
                        foreach (string rawLine in readTask.Result.Split('\n'))
                        {
                            string line = rawLine.Trim();
                            int sep = line.LastIndexOf('|');
                            if (sep <= 0 || sep >= line.Length - 1) continue;
                            string name = line[..sep].Trim();
                            string appId = line[(sep + 1)..].Trim();
                            if (name.Length > 0 && appId.Length > 0) loaded.Add((name, appId));
                        }
                    }
                    else
                    {
                        try { p.Kill(true); } catch { }
                    }
                }
            }
            catch (Exception ex) { Program.Log("StartApps load: " + ex.Message); }
            lock (AppsCacheGate)
            {
                if (loaded.Count > 0)
                {
                    CachedStartApps ??= loaded;
                    dynamicTermsTick = 0;
                    dynamicTermsStartAppCount = -1;
                    Program.Log($"StartApps loaded: {CachedStartApps.Count}");
                }
                return CachedStartApps ?? loaded;
            }
        }
    }

    static readonly HashSet<string> NonAppShortcutNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "homepage", "home page", "website", "web site", "documentation", "docs", "manual",
        "readme", "help", "support", "forum", "wiki", "faq", "changelog", "license",
        "donate", "about", "release notes", "user guide", "getting started",
        "reference documentation", "command line", "uninstall"
    };

    static readonly string[] NonAppShortcutSuffixes =
    {
        " on the web", " web site", " website", " documentation", " faq",
        " support center", " release notes", " howto", " wiki"
    };

    static readonly string[] NonAppExtensions = { ".txt", ".html", ".htm", ".md", ".pdf", ".chm", ".rtf", ".url" };

    internal static bool IsNonAppStartShortcut(string name, string appId)
    {
        string id = (appId ?? "").Trim();
        if (id.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (string ext in NonAppExtensions)
            if (id.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        string norm = CleanName(name ?? "");
        if (norm.Length == 0) return true;
        if (NonAppShortcutNames.Contains(norm)) return true;
        foreach (string suf in NonAppShortcutSuffixes)
            if (norm.EndsWith(suf, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Opens ANY installed Windows app dynamically via StartApps (shell:AppsFolder), App Paths, or Start Menu.</summary>
    public static bool OpenAppDynamic(string query, out string matchedName)
        => OpenAppDynamicCore(query, out matchedName, allowDirectFallback: true);

    /// <summary>StartApps-only fast path: resolves/launches an installed app from the RAM catalog without OpenTarget/file fallback.</summary>
    internal static bool TryOpenInstalledApp(string query, out string matchedName)
        => OpenAppDynamicCore(query, out matchedName, allowDirectFallback: false);

    static bool OpenAppDynamicCore(string query, out string matchedName, bool allowDirectFallback)
    {
        matchedName = (query ?? "").Trim();
        if (matchedName.Length == 0) return false;
        var handler = OpenTargetOverride;
        if (handler != null) return handler(matchedName);
        if (IsDryRun) return false;

        string want = CleanName(System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(matchedName, @"^(?:the|my|a|an)\s+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            @"\s+(?:app|application|web\s+browser|browser)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        if (want.Length < 2 || want is "new" or "tab" or "page" or "site" or "video" or "game" or "app" or "open" or "add")
            return false;
        bool userAskedUtility = System.Text.RegularExpressions.Regex.IsMatch(want, @"\b(?:add|install|uninstall|remove|update|repair)\b");
        if (!userAskedUtility && NonAppShortcutNames.Contains(want)) return false;
        if (want.Length == 0) return false;

        // Generic "browser" -> focus any already-running browser window, else launch the registered default browser.
        if (want is "browser" or "web browser" or "internet" or "the browser")
        {
            foreach (IntPtr h in EnumVisibleBrowserWindows())
            {
                if (ForceForegroundWindow(h))
                {
                    matchedName = WindowTitle(h);
                    return true;
                }
            }
            if (TryLaunchDefaultBrowser()) { matchedName = "browser"; return true; }
        }

        // 1. Dynamic Windows StartApps catalog (covers all 300+ Win32, Electron, Squirrel, and Store apps like Helium & Discord).
        var apps = EnsureStartAppsLoaded();
        (string Name, string AppId)? best = null;
        int bestScore = 0;
        string wantCompact = CompactAlnum(want);
        foreach (var app in apps)
        {
            string norm = CleanName(app.Name);
            if (norm.Length == 0) continue;
            if (!userAskedUtility &&
                (IsNonAppStartShortcut(app.Name, app.AppId) ||
                 norm.StartsWith("add a ", StringComparison.Ordinal) ||
                 norm.StartsWith("uninstall ", StringComparison.Ordinal) ||
                 norm.StartsWith("install ", StringComparison.Ordinal) ||
                 norm.StartsWith("remove ", StringComparison.Ordinal)))
                continue;
            string normCompact = CompactAlnum(norm);
            int score = 0;
            if (norm == want) score = 100;
            else if (wantCompact.Length >= 4 && normCompact == wantCompact) score = 96;
            else if (norm.StartsWith(want + " ", StringComparison.Ordinal) || norm.EndsWith(" " + want, StringComparison.Ordinal)) score = 88;
            else if (want.Length >= 5 && !want.StartsWith("new ", StringComparison.Ordinal) && ContainsWholeWord(norm, want)) score = 76;
            else if (norm.Length >= 4 && ContainsWholeWord(want, norm)) score = 70;
            else if (want.Length >= 4 && Math.Abs(norm.Length - want.Length) <= 1 && FuzzyCommands.Distance(want, norm) <= (want.Length <= 5 ? 1 : 2)) score = 62;
            if (score > bestScore) { bestScore = score; best = app; }
        }
        if (best == null || bestScore < 62)
        {
            string fuzzyName = ResolveDynamicAppFuzzy(want,
                apps.Where(a => userAskedUtility || !IsNonAppStartShortcut(a.Name, a.AppId)).Select(a => a.Name));
            if (fuzzyName != null)
            {
                var found = apps.FirstOrDefault(a => string.Equals(a.Name, fuzzyName, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(found.Name))
                {
                    Program.Log($"OpenAppDynamic fuzzy '{want}' -> '{found.Name}'");
                    best = found;
                    bestScore = 62;
                }
            }
        }
        if (best != null && bestScore >= 62)
        {
            try
            {
                string appId = (best.Value.AppId ?? "").Trim();
                if (appId.Length == 0 || appId.Length > 512 || HasUnsafeControlChars(appId) ||
                    appId.IndexOfAny(['"', '&', '|', '<', '>', '^', '%']) >= 0)
                {
                    Program.Log("OpenAppDynamic blocked unsafe AppID");
                }
                else
                {
                    try { AllowSetForegroundWindow(-1); } catch { }
                    Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{appId}") { UseShellExecute = true });
                    matchedName = best.Value.Name;
                    Program.Log($"OpenAppDynamic StartApp '{best.Value.Name}' -> {appId}");
                    return true;
                }
            }
            catch (Exception ex) { Program.Log("OpenAppDynamic StartApp launch failed: " + ex.Message); }
        }

        // 2. Try direct target / Start Menu .lnk fallback (skipped on the fast StartApps-only path).
        if (!allowDirectFallback) return false;
        // 2b. Optional read-only fuzzy bookmark fallback (strict http/https + privacy filter applied by parser).
        if (TryResolveFuzzyBookmark(want, out string fuzzyBookmarkUrl, out string fuzzyBookmarkLabel))
        {
            bool bookmarkOk = false;
            try
            {
                try { AllowSetForegroundWindow(-1); } catch { }
                bookmarkOk = OpenTarget(fuzzyBookmarkUrl);
            }
            catch { bookmarkOk = false; }
            if (bookmarkOk)
            {
                matchedName = string.IsNullOrWhiteSpace(fuzzyBookmarkLabel) ? fuzzyBookmarkUrl : fuzzyBookmarkLabel;
                Program.Log($"OpenAppDynamic fuzzy bookmark '{want}' -> '{matchedName}'");
                return true;
            }
        }
        return OpenTarget(matchedName);
    }

    internal static bool IsChromiumBrowserProcessName(string procOrName)
    {
        string p = CleanName(procOrName);
        if (p.Length == 0) return false;
        return p is "chrome" or "google chrome" or "msedge" or "edge" or "microsoft edge"
            or "brave" or "brave browser" or "helium" or "opera" or "opera gx"
            or "vivaldi" or "arc" or "chromium" or "thorium" or "floorp";
    }

    internal static bool IsBrowserProcessName(string procOrName)
    {
        if (IsChromiumBrowserProcessName(procOrName)) return true;
        string p = CleanName(procOrName);
        if (p.Length == 0) return false;
        return p is "firefox" or "mozilla firefox" or "waterfox" or "librewolf" or "zen" or "zen browser";
    }

    internal static bool KillAppMatchesProcess(string procName, string mainWindowTitle, string query)
    {
        string want = CleanName(query);
        if (want.Length < 2) return false;
        string cleanProc = CleanName(procName);
        if (cleanProc.Length == 0) return false;
        if (cleanProc == want ||
            (want.Length >= 4 && cleanProc.Contains(want, StringComparison.Ordinal)) ||
            (cleanProc.Length >= 4 && ContainsWholeWord(want, cleanProc)))
            return true;
        // Never kill a browser process solely because an active tab title mentions a website name (e.g. "Discord", "Snooze").
        if (IsBrowserProcessName(cleanProc)) return false;
        string title = CleanName(mainWindowTitle);
        return want.Length >= 4 && ContainsWholeWord(title, want);
    }

    internal static List<IntPtr> EnumVisibleBrowserWindows()
    {
        var list = new List<IntPtr>();
        if (ForegroundWindowOverride != null) return list;
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && !IsWindowCloaked(h) && IsBrowserWindow(h)) list.Add(h);
            return list.Count < 16;
        }, IntPtr.Zero);
        return list;
    }

    internal static bool HasRunningNonBrowserApp(string query)
    {
        string want = CleanName(query);
        if (want.Length < 2) return false;
        int selfPid = Environment.ProcessId;
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == selfPid) continue;
                string pname = (proc.ProcessName ?? "").ToLowerInvariant();
                if (ProtectedProcesses.Contains(pname) || IsBrowserProcessName(pname)) continue;
                string title = "";
                try { title = proc.MainWindowTitle ?? ""; } catch { }
                if (KillAppMatchesProcess(pname, title, query)) return true;
            }
            catch { }
            finally { try { proc.Dispose(); } catch { } }
        }
        return false;
    }

    /// <summary>Closes or force-kills ANY running app by process name or visible window title (zero hardcoding).</summary>
    public static (int count, string matchedName) KillApp(string query, bool force)
        => KillApp(query, force, allowProtected: false);

    /// <summary>
    /// Same as KillApp(query, force) but protected host/shell processes are refused unless allowProtected is true.
    /// Even with allowProtected, Feather itself and any target tree containing Feather/its ancestors is never killed.
    /// </summary>
    public static (int count, string matchedName) KillApp(string query, bool force, bool allowProtected)
    {
        var handler = KillAppOverride;
        if (handler != null) return handler(query, force);
        string want = CleanName(query);
        if (want.Length < 2) return (0, "");

        var treeMap = SnapshotProcessTree();
        if (treeMap.Count == 0)
        {
            treeMap = SnapshotProcessTree();
            if (treeMap.Count == 0)
            {
                Program.Log($"KillApp refused '{query}': process tree snapshot unavailable (fail-closed)");
                return (0, "");
            }
        }
        int selfPid = Environment.ProcessId;
        var selfTree = CollectSelfProcessTree(treeMap, selfPid);
        var selfTreeNames = CollectProcessNames(treeMap, selfTree);
        var targets = new List<(Process Proc, string Name)>();
        var matchedNames = new List<string>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == selfPid) { proc.Dispose(); continue; }
                string pname = (proc.ProcessName ?? "").ToLowerInvariant();
                string title = "";
                try { title = proc.MainWindowTitle ?? ""; } catch { }
                if (!KillAppMatchesProcess(pname, title, query)) { proc.Dispose(); continue; }
                bool selfProtected = IsAncestorOfSelfOrTreeContainsSelf(proc.Id, treeMap, selfPid);
                bool protectedHost = IsProtectedHostProcessCore(proc.Id, pname, treeMap, selfTree, selfTreeNames, out string reason);
                bool hardSelfTree = selfProtected || pname is "feather" or "lightning" ||
                    (protectedHost && (reason is "self" or "feather process tree" or "feather process tree (name)" or "protected host/IDE process"));
                if (hardSelfTree)
                {
                    Program.Log($"KillApp refused Feather/ancestor pid={proc.Id} name='{proc.ProcessName}' reason={reason} query='{query}' force={force}");
                    proc.Dispose(); continue;
                }
                if (protectedHost && !allowProtected)
                {
                    Program.Log($"KillApp refused protected pid={proc.Id} name='{proc.ProcessName}' reason={reason} query='{query}' force={force}");
                    proc.Dispose(); continue;
                }
                bool treeProtected = TargetTreeContainsProtected(proc.Id, treeMap, selfTree, selfTreeNames, out string treeReason);
                bool treeHardSelf = treeProtected &&
                    (treeReason.Contains("feather process tree", StringComparison.OrdinalIgnoreCase) ||
                     treeReason.Contains("protected host/IDE process", StringComparison.OrdinalIgnoreCase) ||
                     treeReason.StartsWith("self", StringComparison.OrdinalIgnoreCase));
                if (treeHardSelf || (treeProtected && !allowProtected))
                {
                    Program.Log($"KillApp refused protected tree pid={proc.Id} name='{proc.ProcessName}' reason={treeReason} query='{query}' force={force}");
                    proc.Dispose(); continue;
                }
                if (seenNames.Add(proc.ProcessName)) matchedNames.Add(proc.ProcessName);
                targets.Add((proc, pname));
            }
            catch { try { proc.Dispose(); } catch { } }
        }
        if (targets.Count == 0) return (0, "");

        int closed = 0;
        foreach (var target in targets)
        {
            var proc = target.Proc;
            int pid = 0;
            try
            {
                pid = proc.Id;
                if (proc.HasExited) continue;
                string liveName;
                try { liveName = (proc.ProcessName ?? "").ToLowerInvariant(); } catch { continue; }
                // PID reuse guard: never kill a different process that inherited the PID after enumeration.
                if (!string.Equals(liveName, target.Name, StringComparison.OrdinalIgnoreCase))
                {
                    Program.Log($"KillApp skipped pid={pid}: identity changed '{target.Name}' -> '{liveName}'");
                    continue;
                }
                if (force)
                {
                    proc.Kill(entireProcessTree: true);
                    closed++;
                }
                else
                {
                    if (proc.MainWindowHandle != IntPtr.Zero && proc.CloseMainWindow())
                    {
                        if (!proc.WaitForExit(500)) proc.Kill(entireProcessTree: true);
                        closed++;
                    }
                    else
                    {
                        proc.Kill(entireProcessTree: true);
                        closed++;
                    }
                }
            }
            catch (Exception ex)
            {
                Program.Log($"KillApp failed pid={pid} name='{target.Name}': {ex.Message}");
            }
            finally { try { proc.Dispose(); } catch { } }
        }
        string matched = string.Join(", ", matchedNames);
        Program.Log($"KillApp '{query}' force={force} -> {matched} ({closed} proc)");
        return (closed, matched);
    }

    /// <summary>Compact list of currently open visible desktop apps for AgentLoop context.</summary>
    static string cachedOpenApps = "none";
    static long cachedOpenAppsAt;

    public static string ListOpenApps()
    {
        if (ForegroundWindowOverride != null) return "none";
        long now = Environment.TickCount64;
        string cached = Volatile.Read(ref cachedOpenApps);
        if (now - Interlocked.Read(ref cachedOpenAppsAt) < 1000 && cached.Length > 0)
            return cached;
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int selfPid = Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsWindowCloaked(h)) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == selfPid) return true;
            string title = WindowTitle(h).Trim();
            if (title.Length == 0) return true;
            try
            {
                using var p = Process.GetProcessById((int)pid);
                string proc = p.ProcessName;
                if (ProtectedProcesses.Contains(proc)) return true;
                if (PrivacyAppPolicy.IsPrivacyBlocked(proc, proc) || PrivacyAppPolicy.IsSystemSecurityOrSelf(proc, (int)pid)) return true;
                if (seen.Add(proc)) names.Add(proc);
            }
            catch { }
            return names.Count < 14;
        }, IntPtr.Zero);
        string res = names.Count == 0 ? "none" : string.Join(", ", names);
        Volatile.Write(ref cachedOpenApps, res);
        Interlocked.Exchange(ref cachedOpenAppsAt, now);
        return res;
    }

    static string CleanName(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(s.Length);
        bool space = false;
        foreach (char c in s.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c)) { sb.Append(c); space = false; }
            else if (!space && sb.Length > 0) { sb.Append(' '); space = true; }
        }
        return sb.ToString().Trim();
    }

    public static bool OpenFromStartMenu(string name)
    {
        if (IsDryRun) return false;
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length < 2) return false;
        try
        {
            string[] roots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) + "\\Programs",
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu) + "\\Programs",
            };
            string want = name.ToLowerInvariant();
            var sw = Stopwatch.StartNew();
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var f in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    if (sw.ElapsedMilliseconds > 15) return false;
                    string bn = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                    if (bn == want || bn.Contains(want) || want.Contains(bn))
                    {
                        Process.Start(new ProcessStartInfo(f) { UseShellExecute = true });
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    // ---------- screen ----------
    public static Rectangle VirtualScreen => SystemInformation.VirtualScreen;

    static bool IsInsidePrimaryMonitor(Rectangle rect)
    {
        int pw = GetSystemMetrics(0), ph = GetSystemMetrics(1);
        return pw > 0 && ph > 0 && rect.Left >= 0 && rect.Top >= 0 && rect.Right <= pw && rect.Bottom <= ph;
    }

    public static Bitmap CaptureScreen()
    {
        var handler = CaptureScreenOverride;
        if (handler != null) return handler();
        if (!ScreenConsent.IsAllowed)
            return new Bitmap(16, 16, PixelFormat.Format32bppArgb);
        var vs = VirtualScreen;
        if (vs.Width <= 0 || vs.Height <= 0)
            return new Bitmap(16, 16, PixelFormat.Format32bppArgb);
        // DXGI only duplicates the primary (0,0) output; skip straight to GDI on multi-monitor spans.
        if (IsInsidePrimaryMonitor(vs))
        {
            try
            {
                var (dxBmp, fellBack) = DxgiCapture.TryCapture(vs, skipIfUnchanged: false);
                if (!fellBack && dxBmp != null) return dxBmp;
                dxBmp?.Dispose();
            }
            catch { }
        }
        var bmp = new Bitmap(vs.Width, vs.Height, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(vs.Left, vs.Top, 0, 0, vs.Size, CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }

    public static Bitmap CaptureRegion(Rectangle screenRect)
    {
        var handler = CaptureScreenOverride;
        var vs = VirtualScreen;
        var clamped = Rectangle.Intersect(screenRect, vs);
        if (handler != null)
        {
            var full = handler();
            if (full == null || full.Width <= 0 || full.Height <= 0)
            {
                full?.Dispose();
                return new Bitmap(16, 16, PixelFormat.Format32bppArgb);
            }
            try
            {
                if (clamped.Width <= 0 || clamped.Height <= 0)
                    return full.Clone(new Rectangle(0, 0, full.Width, full.Height), full.PixelFormat);
                var rel = Rectangle.Intersect(
                    new Rectangle(clamped.X - vs.Left, clamped.Y - vs.Top, clamped.Width, clamped.Height),
                    new Rectangle(0, 0, full.Width, full.Height));
                if (rel.Width <= 0 || rel.Height <= 0)
                    return full.Clone(new Rectangle(0, 0, full.Width, full.Height), full.PixelFormat);
                return full.Clone(rel, PixelFormat.Format32bppArgb);
            }
            finally { full.Dispose(); }
        }
        if (!ScreenConsent.IsAllowed)
            return new Bitmap(16, 16, PixelFormat.Format32bppArgb);
        if (clamped.Width <= 0 || clamped.Height <= 0) return CaptureScreen();
        // Tiny crops (<16x16) go straight to GDI: exact size, no DXGI staging overhead.
        if (clamped.Width >= 16 && clamped.Height >= 16 && IsInsidePrimaryMonitor(clamped))
        {
            try
            {
                var (dxBmp, fellBack) = DxgiCapture.TryCapture(clamped, skipIfUnchanged: false);
                if (!fellBack && dxBmp != null) return dxBmp;
                dxBmp?.Dispose();
            }
            catch { }
        }
        var bmp = new Bitmap(clamped.Width, clamped.Height, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(clamped.Left, clamped.Top, 0, 0, clamped.Size, CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    public static bool WindowRect(IntPtr hWnd, out RECT rect) => GetWindowRect(hWnd, out rect);

    public static bool IsBrowserWindow(IntPtr h)
    {
        if (h == IntPtr.Zero) return false;
        try
        {
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0) return false;
            using var proc = Process.GetProcessById((int)pid);
            return IsBrowserProcessName(proc.ProcessName);
        }
        catch { return false; }
    }

    public static bool IsElectronOrBrowser(IntPtr h)
    {
        if (h == IntPtr.Zero) return false;
        string proc = ForegroundProcessName(h).ToLowerInvariant();
        if (proc.Length > 0 && IsBrowserProcessName(proc)) return true;
        string cls = WindowClassName(h);
        if (cls.Contains("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("Chrome_RenderWidgetHost", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("Electron", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("MozillaWindowClass", StringComparison.OrdinalIgnoreCase))
            return true;
        try
        {
            if (FindWindowEx(h, IntPtr.Zero, "Chrome_WidgetWin_0", null) != IntPtr.Zero ||
                FindWindowEx(h, IntPtr.Zero, "Chrome_WidgetWin_1", null) != IntPtr.Zero ||
                FindWindowEx(h, IntPtr.Zero, "Chrome_RenderWidgetHostHWND", null) != IntPtr.Zero)
                return true;
        }
        catch { }
        return false;
    }

    internal static Func<string> ClipboardTextOverride;
    static readonly object ClipboardGate = new();
    static Thread clipboardReadThread;

    public static string TryGetClipboardText()
    {
        var hook = ClipboardTextOverride;
        if (hook != null) return hook() ?? "";
        if (ForegroundWindowOverride != null) return "";
        // Never read clipboard contents while a privacy-shielded app (password manager, security dialog) is focused.
        IntPtr fg = GetForegroundWindow();
        if (fg != IntPtr.Zero && PrivacyAppPolicy.IsForegroundSensitive(fg)) return "";
        string result = "";
        Thread t;
        lock (ClipboardGate)
        {
            // A previous STA read that is still blocked inside OpenClipboard must not spawn more stuck threads.
            if (clipboardReadThread != null && clipboardReadThread.IsAlive) return "";
            t = new Thread(() =>
            {
                try
                {
                    if (Clipboard.ContainsText()) result = Clipboard.GetText() ?? "";
                }
                catch { }
            })
            { IsBackground = true, Name = "Feather.ClipboardRead" };
            try { t.SetApartmentState(ApartmentState.STA); } catch { }
            clipboardReadThread = t;
            try { t.Start(); }
            catch { clipboardReadThread = null; return ""; }
        }
        try { t.Join(120); } catch { }
        return result ?? "";
    }

    /// <summary>Pastes a URL/string in one frame via Ctrl+V (only when clipboard is empty or plain text, restoring prior text afterward).</summary>
    internal static bool TryPasteTextPreservingClipboard(string text, CancellationToken ct = default)
    {
        if (IsDryRun || string.IsNullOrEmpty(text) || ForegroundWindowOverride != null || TypeTextOverride != null) return false;
        ct.ThrowIfCancellationRequested();
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || PrivacyAppPolicy.IsForegroundSensitive(fg)) return false;
        bool hasPrevText = false;
        string prevText = "";
        bool setOk = false;
        Thread tSet;
        lock (ClipboardGate)
        {
            if (clipboardReadThread != null && clipboardReadThread.IsAlive) return false;
            tSet = new Thread(() =>
            {
                try
                {
                    if (Clipboard.ContainsImage() || Clipboard.ContainsFileDropList() || Clipboard.ContainsAudio()) return;
                    if (Clipboard.ContainsText()) { hasPrevText = true; prevText = Clipboard.GetText() ?? ""; }
                    Clipboard.SetText(text);
                    setOk = true;
                }
                catch { setOk = false; }
            })
            { IsBackground = true, Name = "Feather.ClipboardPasteSet" };
            try { tSet.SetApartmentState(ApartmentState.STA); } catch { }
            clipboardReadThread = tSet;
            try { tSet.Start(); } catch { clipboardReadThread = null; return false; }
        }
        try { tSet.Join(150); } catch { }
        if (!setOk) return false;
        try
        {
            if (GetForegroundWindow() != fg || PrivacyAppPolicy.IsForegroundSensitive(fg)) return false;
            ct.ThrowIfCancellationRequested();
            Chord(0x11, 0x56); // ctrl+v
            if (!ct.CanBeCanceled) Thread.Sleep(35);
            else if (ct.WaitHandle.WaitOne(35)) throw new OperationCanceledException(ct);
            return true;
        }
        finally
        {
            var restore = new Thread(() =>
            {
                try
                {
                    if (hasPrevText) Clipboard.SetText(prevText);
                    else Clipboard.Clear();
                }
                catch { }
            })
            { IsBackground = true, Name = "Feather.ClipboardPasteRestore" };
            try { restore.SetApartmentState(ApartmentState.STA); restore.Start(); restore.Join(120); } catch { }
        }
    }

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint uPeriod);

    internal static double EaseInOutCubic(double rawT)
    {
        double u = Math.Clamp(rawT, 0.0, 1.0);
        return u < 0.5 ? 4.0 * u * u * u : 1.0 - Math.Pow(-2.0 * u + 2.0, 3.0) / 2.0;
    }

    public static void GlideTo(int x, int y, int durationMs, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (IsDryRun) return;
        FeatherCursor.Pulse(null, 950);
        POINT from = Cursor();
        int dx = x - from.X, dy = y - from.Y;
        double dist = Math.Sqrt((double)dx * dx + (double)dy * dy);
        if (durationMs <= 0 || dist < 5)
        {
            LandCursorAt(x, y);
            FeatherCursor.NotifyLanded(x, y);
            return;
        }

        // Scale glide time naturally by travel distance while honoring crisp ultrafast hops (<=25ms).
        if (durationMs <= 25)
        {
            int hopMs = Math.Max(0, durationMs);
            if (hopMs > 0)
            {
                bool hopHi = timeBeginPeriod(1) == 0;
                try
                {
                    int steps = dist > 80 ? 3 : 2;
                    for (int s = 1; s <= steps; s++)
                    {
                        ct.ThrowIfCancellationRequested();
                        double u = s / (double)steps;
                        SendMoveAbsolute(from.X + (int)Math.Round(dx * u), from.Y + (int)Math.Round(dy * u));
                        if (s < steps)
                        {
                            int stepDelay = Math.Max(1, hopMs / steps);
                            if (ct.CanBeCanceled)
                            {
                                if (ct.WaitHandle.WaitOne(stepDelay)) throw new OperationCanceledException(ct);
                            }
                            else Thread.Sleep(stepDelay);
                        }
                    }
                }
                finally { if (hopHi) timeEndPeriod(1); }
            }
            LandCursorAt(x, y);
            FeatherCursor.NotifyLanded(x, y);
            return;
        }
        bool fastHint = durationMs <= 70;
        int targetMs = fastHint
            ? Math.Clamp((int)Math.Round(Math.Max(durationMs, 42 + dist * 0.065)), 42, 115)
            : Math.Clamp((int)Math.Round(Math.Max(durationMs, 115 + dist * 0.145)), 115, 260);

        // Subtle quadratic arc perpendicular to travel (zero bow on tiny hops, zero overshoot at endpoints).
        double inv = 1.0 / dist;
        double sign = dx >= 0 ? -1.0 : 1.0;
        double bow = Math.Min(26.0, dist * 0.075) * sign;
        double ctrlX = (from.X + x) * 0.5 + (-dy * inv) * bow;
        double ctrlY = (from.Y + y) * 0.5 + (dx * inv) * bow;

        bool hiRes = timeBeginPeriod(1) == 0;
        // Share exact arc and duration with FeatherCursor so visual arrow never lags behind real pointer.
        FeatherCursor.NotifyFlight(from.X, from.Y, (float)ctrlX, (float)ctrlY, x, y, targetMs);
        try
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                double rawT = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / targetMs);
                // Continuous C1 cubic ease-in-out (fixes the 0.50 -> 0.75 mid-glide jump).
                double t = EaseInOutCubic(rawT);
                double omt = 1.0 - t;
                int px = (int)Math.Round(omt * omt * from.X + 2.0 * omt * t * ctrlX + t * t * x);
                int py = (int)Math.Round(omt * omt * from.Y + 2.0 * omt * t * ctrlY + t * t * y);
                SendMoveAbsolute(px, py);
                if (rawT >= 1.0) break;
                if (ct.CanBeCanceled) { if (ct.WaitHandle.WaitOne(7)) throw new OperationCanceledException(ct); }
                else Thread.Sleep(7);
            }
            LandCursorAt(x, y);
            FeatherCursor.NotifyLanded(x, y);
        }
        finally
        {
            if (hiRes) timeEndPeriod(1);
        }
    }

    public static string WindowTitle(IntPtr h)
    {
        try
        {
            var sb = new StringBuilder(512);
            GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }
        catch { return ""; }
    }

    public static bool WindowMatches(IntPtr h, string target, string label)
    {
        if (h == IntPtr.Zero) return false;
        try
        {
            string stem = (target ?? "").ToLowerInvariant();
            int dot = stem.LastIndexOf('.');
            if (dot > 0) stem = stem[..dot];
            string labelLow = (label ?? "").ToLowerInvariant();
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0) return false;
            // Self-window checks must use the owning PID, never a browser/page title that merely contains "feather".
            if (stem is "feather" or "lightning" || labelLow is "feather" or "lightning")
                return pid == (uint)Environment.ProcessId;
            string title = WindowTitle(h).ToLowerInvariant();
            if ((stem.Length > 0 && title.Contains(stem)) || (labelLow.Length > 0 && title.Contains(labelLow))) return true;
            using var p = Process.GetProcessById((int)pid);
            string process = p.ProcessName.ToLowerInvariant();
            return (stem.Length > 0 && process.Contains(stem)) ||
                   (labelLow.Length > 0 && process.Contains(labelLow));
        }
        catch { return false; }
    }

    internal static IntPtr ForegroundWindow()
    {
        var handler = ForegroundWindowOverride;
        return handler != null ? handler() : GetForegroundWindow();
    }

    public static string SaveScreenshot()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Lightning");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"shot_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        using var bmp = CaptureScreen();
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    public static bool IsForeground(string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName)) return false;
        var h = ForegroundWindow();
        if (h == IntPtr.Zero) return false;
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == 0) return false;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            string name = p.ProcessName ?? "";
            string expected = exeName.Trim();
            if (expected.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) expected = expected[..^4];
            return string.Equals(name, expected, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

}
