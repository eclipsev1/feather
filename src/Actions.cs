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
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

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

    public static void KeyDown(ushort vk) => SendInput(1, KeyInput(vk, false), Marshal.SizeOf<INPUT>());
    public static void KeyUp(ushort vk) => SendInput(1, KeyInput(vk, true), Marshal.SizeOf<INPUT>());
    public static void Tap(ushort vk) { KeyDown(vk); Thread.Sleep(18); KeyUp(vk); }
    public static void Chord(params ushort[] keys)
    {
        foreach (var k in keys) KeyDown(k);
        Thread.Sleep(8);
        for (int i = keys.Length - 1; i >= 0; i--) KeyUp(keys[i]);
    }

    /// <summary>Types arbitrary Unicode text in one SendInput batch per chunk (uses 15 ms per-char gap on Win11 Notepad to prevent VK_PACKET drops, per MIT/Apache-2.0 DeskDive).</summary>
    public static void TypeText(string text, int delayMs = 0, CancellationToken ct = default)
    {
        var handler = TypeTextOverride;
        if (handler != null) { handler(text, delayMs, ct); return; }
        if (string.IsNullOrEmpty(text)) return;
        int effDelay = delayMs;
        int chunk = 64;
        if (effDelay == 0 && ForegroundWindowOverride == null)
        {
            string fgProc = ForegroundProcessName(ForegroundWindow());
            if (fgProc.Equals("notepad", StringComparison.OrdinalIgnoreCase))
            {
                chunk = 1;
                effDelay = 15;
            }
        }
        for (int off = 0; off < text.Length; off += chunk)
        {
            ct.ThrowIfCancellationRequested();
            int n = Math.Min(chunk, text.Length - off);
            var arr = new INPUT[n * 2];
            for (int i = 0; i < n; i++)
            {
                char c = text[off + i];
                arr[i * 2] = new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE } };
                arr[i * 2 + 1] = new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } };
            }
            ct.ThrowIfCancellationRequested();
            SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
            if (effDelay > 0 && off + n < text.Length)
            {
                if (!ct.CanBeCanceled) Thread.Sleep(effDelay);
                else if (ct.WaitHandle.WaitOne(effDelay)) throw new OperationCanceledException(ct);
            }
        }
    }

    public static void ClickAt(int x, int y, bool right = false, int doubleClick = 0, CancellationToken ct = default)
    {
        var handler = ClickAtOverride;
        if (handler != null) { handler(x, y, right, doubleClick, ct); return; }
        FeatherCursor.NotifyClick(x, y, right);
        ct.ThrowIfCancellationRequested();
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        if (vw <= 0 || vh <= 0) { vx = 0; vy = 0; vw = GetSystemMetrics(0); vh = GetSystemMetrics(1); }
        int nx = (int)Math.Round((x - vx) * 65535.0 / Math.Max(1, vw - 1));
        int ny = (int)Math.Round((y - vy) * 65535.0 / Math.Max(1, vh - 1));
        ct.ThrowIfCancellationRequested();
        SetCursorPos(x, y);
        uint down = right ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
        uint up = right ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;
        int times = Math.Max(1, doubleClick);
        for (int i = 0; i < times; i++)
        {
            ct.ThrowIfCancellationRequested();
            var arr = new[]
            {
                new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dx = nx, dy = ny, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK } },
                new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = down } },
                new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = up } },
            };
            SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
            if (i + 1 < times)
            {
                if (!ct.CanBeCanceled) Thread.Sleep(60);
                else if (ct.WaitHandle.WaitOne(60)) throw new OperationCanceledException(ct);
            }
        }
    }

    public static void Scroll(int wheelDelta, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var arr = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { mouseData = unchecked((uint)wheelDelta), dwFlags = MOUSEEVENTF_WHEEL } } };
        SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
    }

    /// <summary>Sends discrete +-120 wheel ticks spaced slightly so interactive maps/3D canvases zoom predictably instead of clamping one giant delta.</summary>
    public static void ScrollTicks(int ticks, bool up, CancellationToken ct = default)
    {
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
        if (ForegroundWindowOverride == null)
        {
            IntPtr fg = GetForegroundWindow();
            if (WindowRect(fg, out var wr) && wr.Right - wr.Left > 200 && wr.Bottom - wr.Top > 260)
            {
                var cur = Cursor();
                if (cur.X <= wr.Left + 20 || cur.X >= wr.Right - 20 || cur.Y <= wr.Top + 140 || cur.Y >= wr.Bottom - 20)
                    GlideTo((wr.Left + wr.Right) / 2, (wr.Top + wr.Bottom) / 2, 18, ct);
            }
        }
        ScrollTicks(ticks, up, ct);
    }

    internal static void SendMoveAbsolute(int x, int y)
    {
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        if (vw <= 0 || vh <= 0) { vx = 0; vy = 0; vw = GetSystemMetrics(0); vh = GetSystemMetrics(1); }
        int nx = (int)Math.Round((x - vx) * 65535.0 / Math.Max(1, vw - 1));
        int ny = (int)Math.Round((y - vy) * 65535.0 / Math.Max(1, vh - 1));
        var move = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dx = nx, dy = ny, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK } } };
        SendInput((uint)move.Length, move, Marshal.SizeOf<INPUT>());
    }

    internal static void MouseButton(bool right, bool down)
    {
        uint flag = right
            ? (down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP)
            : (down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP);
        var arr = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = flag } } };
        SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
    }

    public static void Drag(int fromX, int fromY, int toX, int toY, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        GlideTo(fromX, fromY, 70, ct);
        SendMoveAbsolute(fromX, fromY);
        FeatherCursor.Pulse("Dragging", 850);
        Thread.Sleep(25);
        ct.ThrowIfCancellationRequested();
        var down = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN } } };
        SendInput((uint)down.Length, down, Marshal.SizeOf<INPUT>());
        Thread.Sleep(18);
        try
        {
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
            Thread.Sleep(15);
        }
        finally
        {
            var up = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTUP } } };
            SendInput((uint)up.Length, up, Marshal.SizeOf<INPUT>());
        }
    }

    public static bool PressKey(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        ct.ThrowIfCancellationRequested();
        var handler = PressKeyOverride;
        if (handler != null) return handler(name);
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
        if (vks.Count == 1) Tap(vks[0]);
        else Chord(vks.ToArray());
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
            _ when key.Length == 1 && key[0] >= 'a' && key[0] <= 'z' => (ushort)('A' + (key[0] - 'a')),
            _ when key.Length == 1 && key[0] >= '0' && key[0] <= '9' => (ushort)('0' + (key[0] - '0')),
            _ when key.StartsWith("f") && int.TryParse(key[1..], out int fn) && fn >= 1 && fn <= 12 => (ushort)(0x70 + fn - 1),
            _ => 0
        };
    }

    public static void MouseMove(int x, int y) => SetCursorPos(x, y);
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
        catch { Mute(); return true; }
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
                if (fgPid > 0)
                {
                    try { using var fp = Process.GetProcessById((int)fgPid); fgProcName = fp.ProcessName; } catch { }
                }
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
                            try { using var bp = Process.GetProcessById((int)bpid); fallbackProcName = bp.ProcessName; } catch { }
                            return false;
                        }
                    }
                    return true;
                }, IntPtr.Zero);
            }
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
            var sessions = dev.AudioSessionManager.Sessions;
            int hits = 0;
            for (int pass = 0; pass < 2 && hits == 0; pass++)
            {
                string matchProc = pass == 1 ? fallbackProcName : "";
                if (pass == 1 && matchProc.Length == 0) break;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var s = sessions[i];
                    uint pid = s.GetProcessID;
                    bool match = false;
                    if (targetFg)
                    {
                        if (fgPid > 0 && pid == fgPid) match = true;
                        else if (fgProcName.Length > 0 && pid > 0)
                        {
                            try { using var sp = Process.GetProcessById((int)pid); match = sp.ProcessName.Equals(fgProcName, StringComparison.OrdinalIgnoreCase); } catch { }
                        }
                    }
                    else if (pass == 1)
                    {
                        if (pid > 0)
                        {
                            try { using var sp = Process.GetProcessById((int)pid); match = sp.ProcessName.Equals(matchProc, StringComparison.OrdinalIgnoreCase); } catch { }
                        }
                    }
                    else
                    {
                        string display = s.DisplayName ?? "";
                        if (display.Contains(q, StringComparison.OrdinalIgnoreCase)) match = true;
                        else if (pid > 0)
                        {
                            try
                            {
                                using var sp = Process.GetProcessById((int)pid);
                                match = sp.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                        (sp.MainWindowTitle ?? "").Contains(q, StringComparison.OrdinalIgnoreCase);
                            }
                            catch { }
                        }
                    }
                    if (!match) continue;
                    if (percent.HasValue) s.SimpleAudioVolume.Volume = Math.Clamp(percent.Value, 0, 100) / 100f;
                    if (muted.HasValue) s.SimpleAudioVolume.Mute = muted.Value;
                    hits++;
                }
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
        string lower = target.Trim().ToLowerInvariant();
        string[] candidates = lower switch
        {
            "brave.exe" => new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"BraveSoftware\Brave-Browser\Application\brave.exe"),
            },
            "chrome.exe" => new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe"),
            },
            "firefox.exe" => new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Mozilla Firefox\firefox.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Mozilla Firefox\firefox.exe"),
            },
            "spotify.exe" => new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Spotify\Spotify.exe"),
            },
            _ => Array.Empty<string>()
        };
        foreach (string path in candidates)
            if (File.Exists(path)) return path;
        return target;
    }

    /// <summary>
    /// Reliably transfers foreground focus from a background voice agent without triggering Windows'
    /// orange/red taskbar flash (AllowSetForegroundWindow + AttachThreadInput + temporary topmost raise + Alt-lock fallback).
    /// </summary>
    internal static bool ForceForegroundWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        const int ASFW_ANY = -1;
        const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_SHOWWINDOW = 0x0040;
        try { AllowSetForegroundWindow(ASFW_ANY); } catch { }
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9); // SW_RESTORE
        if (GetForegroundWindow() == hwnd) return true;

        SetForegroundWindow(hwnd);
        if (GetForegroundWindow() == hwnd) return true;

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
            SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetForegroundWindow(hwnd);
        }
        catch { }
        finally
        {
            if (attachedTarget) try { AttachThreadInput(curTid, targetTid, false); } catch { }
            if (attachedFg) try { AttachThreadInput(curTid, fgTid, false); } catch { }
        }
        if (GetForegroundWindow() == hwnd) return true;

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
        for (int i = 0; i < 4 && GetForegroundWindow() != hwnd; i++)
            Thread.Sleep(20);
        return GetForegroundWindow() == hwnd;
    }

    public static bool OpenTarget(string target)
    {
        var handler = OpenTargetOverride;
        if (handler != null) return handler(target);
        try { AllowSetForegroundWindow(-1); } catch { }
        try
        {
            if (target.StartsWith("ms-settings", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                return true;
            }
            string resolved = ResolveKnownExePath(target);
            var psi = new ProcessStartInfo(resolved) { UseShellExecute = true };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return OpenFromStartMenu(Path.GetFileNameWithoutExtension(target));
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

    internal static int ScoreFocusWindow(string titleRaw, string procRaw, string queryRaw)
    {
        string want = (queryRaw ?? "").Trim().ToLowerInvariant();
        if (want.Length == 0) return 0;
        string title = (titleRaw ?? "").Trim().ToLowerInvariant();
        string proc = (procRaw ?? "").Trim().ToLowerInvariant();
        if (proc.EndsWith(".exe", StringComparison.Ordinal)) proc = proc[..^4];
        if (title.Length == 0 && proc.Length == 0) return 0;
        if (title == want) return 120;
        if (proc == want) return 100;
        foreach (string sep in new[] { " - ", " — ", " – ", " | " })
        {
            int idx = title.LastIndexOf(sep, StringComparison.Ordinal);
            if (idx >= 0 && title[(idx + sep.Length)..].Trim() == want) return 85;
        }
        if (ContainsWholeWord(title, want) || (proc.Length >= 3 && ContainsWholeWord(want, proc)))
            return 65;
        string[] tokens = want.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int hits = 0;
        foreach (string tok in tokens)
        {
            if (tok.Length < 3 || tok is "app" or "window" or "browser" or "the" or "game") continue;
            if (ContainsWholeWord(title, tok) || proc.Equals(tok, StringComparison.Ordinal)) hits++;
        }
        return hits > 0 ? 45 + hits * 5 : 0;
    }

    public static bool FocusWindowByName(string query)
    {
        if (ForegroundWindowOverride != null || string.IsNullOrWhiteSpace(query)) return false;
        IntPtr best = IntPtr.Zero;
        int bestScore = 0;
        int selfPid = Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsWindowCloaked(h)) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == selfPid) return true;
            string title = WindowTitle(h);
            if (title.Trim().Length == 0) return true;
            string proc = "";
            try { using var p = Process.GetProcessById((int)pid); proc = p.ProcessName; } catch { }
            int score = ScoreFocusWindow(title, proc, query);
            if (score > bestScore) { bestScore = score; best = h; }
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
            if (dynamicTermsCache.Length > 0 && now - dynamicTermsTick < 60_000 && startCount == dynamicTermsStartAppCount) return;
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
                    try { AddTerm(Process.GetProcessById((int)pid).ProcessName); } catch { }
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
        return tie ? null : best;
    }

    static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "services", "lsass", "svchost",
        "winlogon", "dwm", "explorer", "sihost", "taskhostw", "ctfmon", "audiodg", "fontdrvhost",
        "feather", "ollama", "ollama app", "runtimebroker", "searchhost", "startmenuexperiencehost"
    };

    static readonly object AppsCacheGate = new();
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
        var loaded = new List<(string Name, string AppId)>();
        try
        {
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -Command \"Get-StartApps | ForEach-Object { $_.Name + '|' + $_.AppID }\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(4000);
                foreach (string rawLine in output.Split('\n'))
                {
                    string line = rawLine.Trim();
                    int sep = line.LastIndexOf('|');
                    if (sep <= 0 || sep >= line.Length - 1) continue;
                    string name = line[..sep].Trim();
                    string appId = line[(sep + 1)..].Trim();
                    if (name.Length > 0 && appId.Length > 0) loaded.Add((name, appId));
                }
            }
        }
        catch (Exception ex) { Program.Log("StartApps load: " + ex.Message); }
        lock (AppsCacheGate)
        {
            CachedStartApps ??= loaded;
            dynamicTermsTick = 0;
            dynamicTermsStartAppCount = -1;
            Program.Log($"StartApps loaded: {CachedStartApps.Count}");
            return CachedStartApps;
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
    {
        matchedName = (query ?? "").Trim();
        if (matchedName.Length == 0) return false;
        var handler = OpenTargetOverride;
        if (handler != null) return handler(matchedName);

        string want = CleanName(System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(matchedName, @"^(?:the|my|a|an)\s+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            @"\s+(?:app|application|web\s+browser|browser)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        if (want.Length < 2 || want is "new" or "tab" or "page" or "site" or "video" or "game" or "app" or "open" or "add")
            return false;
        bool userAskedUtility = System.Text.RegularExpressions.Regex.IsMatch(want, @"\b(?:add|install|uninstall|remove|update|repair)\b");
        if (!userAskedUtility && NonAppShortcutNames.Contains(want)) return false;
        if (want.Length == 0) return false;

        // Generic "browser" -> focus any already-running browser window instead of alphabetically launching Opera.
        if (want is "browser" or "web browser" or "internet" or "the browser")
        {
            foreach (string b in new[] { "brave", "chrome", "msedge", "firefox", "vivaldi", "opera" })
            {
                if (FocusWindowByName(b)) { matchedName = b; return true; }
            }
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
                string progId = (key?.GetValue("ProgId") as string ?? "").ToLowerInvariant();
                foreach (string b in new[] { "brave", "chrome", "edge", "firefox", "vivaldi", "opera" })
                    if (progId.Contains(b)) { want = b; break; }
            }
            catch { }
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
                try { AllowSetForegroundWindow(-1); } catch { }
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{best.Value.AppId}") { UseShellExecute = true });
                matchedName = best.Value.Name;
                Program.Log($"OpenAppDynamic StartApp '{best.Value.Name}' -> {best.Value.AppId}");
                return true;
            }
            catch (Exception ex) { Program.Log("OpenAppDynamic StartApp launch failed: " + ex.Message); }
        }

        // 2. Try direct target / Start Menu .lnk fallback.
        return OpenTarget(matchedName);
    }

    internal static bool IsBrowserProcessName(string procOrName)
    {
        string p = CleanName(procOrName);
        if (p.Length == 0) return false;
        return p is "chrome" or "google chrome" or "msedge" or "edge" or "microsoft edge"
            or "brave" or "brave browser" or "firefox" or "mozilla firefox"
            or "helium" or "opera" or "vivaldi" or "arc" or "chromium" or "waterfox" or "librewolf";
    }

    internal static bool KillAppMatchesProcess(string procName, string mainWindowTitle, string query)
    {
        string want = CleanName(query);
        if (want.Length < 2) return false;
        string cleanProc = CleanName(procName);
        if (cleanProc.Length == 0) return false;
        if (cleanProc == want ||
            (want.Length >= 4 && cleanProc.Contains(want, StringComparison.Ordinal)) ||
            (cleanProc.Length >= 4 && want.Contains(cleanProc, StringComparison.Ordinal)))
            return true;
        // Never kill a browser process solely because an active tab title mentions a website name (e.g. "Discord", "Snooze").
        if (IsBrowserProcessName(cleanProc)) return false;
        string title = CleanName(mainWindowTitle);
        return want.Length >= 4 && title.Contains(want, StringComparison.Ordinal);
    }

    internal static List<IntPtr> EnumVisibleBrowserWindows()
    {
        var list = new List<IntPtr>();
        if (ForegroundWindowOverride != null) return list;
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && IsBrowserWindow(h)) list.Add(h);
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
    {
        var handler = KillAppOverride;
        if (handler != null) return handler(query, force);
        string want = CleanName(query);
        if (want.Length < 2) return (0, "");

        var targets = new List<Process>();
        var matchedNames = new List<string>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int selfPid = Environment.ProcessId;
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == selfPid) { proc.Dispose(); continue; }
                string pname = (proc.ProcessName ?? "").ToLowerInvariant();
                if (ProtectedProcesses.Contains(pname)) { proc.Dispose(); continue; }
                string title = "";
                try { title = proc.MainWindowTitle ?? ""; } catch { }
                if (KillAppMatchesProcess(pname, title, query))
                {
                    if (seenNames.Add(proc.ProcessName)) matchedNames.Add(proc.ProcessName);
                    targets.Add(proc);
                }
                else proc.Dispose();
            }
            catch { try { proc.Dispose(); } catch { } }
        }
        if (targets.Count == 0) return (0, "");

        int closed = 0;
        foreach (var proc in targets)
        {
            try
            {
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
            catch { }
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
        if (now - Interlocked.Read(ref cachedOpenAppsAt) < 1000 && cachedOpenApps.Length > 0)
            return cachedOpenApps;
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int selfPid = Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0 || pid == selfPid) return true;
            string title = WindowTitle(h).Trim();
            if (title.Length == 0) return true;
            try
            {
                using var p = Process.GetProcessById((int)pid);
                string proc = p.ProcessName;
                if (ProtectedProcesses.Contains(proc)) return true;
                if (seen.Add(proc)) names.Add(proc);
            }
            catch { }
            return names.Count < 14;
        }, IntPtr.Zero);
        string res = names.Count == 0 ? "none" : string.Join(", ", names);
        cachedOpenApps = res;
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
        try
        {
            string[] roots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) + "\\Programs",
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu) + "\\Programs",
            };
            string want = name.ToLowerInvariant();
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var f in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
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

    public static Bitmap CaptureScreen()
    {
        var handler = CaptureScreenOverride;
        if (handler != null) return handler();
        if (!ScreenConsent.IsAllowed)
            return new Bitmap(16, 16, PixelFormat.Format32bppArgb);
        var vs = VirtualScreen;
        if (Actions.CaptureScreenOverride == null)
        {
            var (dxBmp, fellBack) = DxgiCapture.TryCapture(vs, skipIfUnchanged: false);
            if (!fellBack && dxBmp != null) return dxBmp;
            dxBmp?.Dispose();
        }
        var bmp = new Bitmap(vs.Width, vs.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(vs.Left, vs.Top, 0, 0, vs.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    public static Bitmap CaptureRegion(Rectangle screenRect)
    {
        var handler = CaptureScreenOverride;
        if (handler == null && !ScreenConsent.IsAllowed)
            return new Bitmap(16, 16, PixelFormat.Format32bppArgb);
        var vs = VirtualScreen;
        var clamped = Rectangle.Intersect(screenRect, vs);
        if (clamped.Width < 16 || clamped.Height < 16) return CaptureScreen();
        if (handler != null)
        {
            using var full = handler();
            var rel = Rectangle.Intersect(
                new Rectangle(clamped.X - vs.Left, clamped.Y - vs.Top, clamped.Width, clamped.Height),
                new Rectangle(0, 0, full.Width, full.Height));
            if (rel.Width < 16 || rel.Height < 16) return full.Clone(new Rectangle(0, 0, full.Width, full.Height), full.PixelFormat);
            return full.Clone(rel, PixelFormat.Format32bppArgb);
        }
        if (handler == null)
        {
            var (dxBmp, fellBack) = DxgiCapture.TryCapture(clamped, skipIfUnchanged: false);
            if (!fellBack && dxBmp != null) return dxBmp;
            dxBmp?.Dispose();
        }
        var bmp = new Bitmap(clamped.Width, clamped.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(clamped.Left, clamped.Top, 0, 0, clamped.Size, CopyPixelOperation.SourceCopy);
        return bmp;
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
            return IsBrowserProcessName(Process.GetProcessById((int)pid).ProcessName);
        }
        catch { return false; }
    }

    public static bool IsElectronOrBrowser(IntPtr h)
    {
        if (h == IntPtr.Zero) return false;
        string proc = ForegroundProcessName(h);
        if (proc.Length == 0) return false;
        return IsBrowserProcessName(proc)
            || proc is "spotify" or "discord" or "code" or "slack" or "notion" or "figma" or "electron" or "cursor" or "antigravity" or "windsurf" or "obsidian";
    }

    internal static Func<string> ClipboardTextOverride;

    public static string TryGetClipboardText()
    {
        var hook = ClipboardTextOverride;
        if (hook != null) return hook() ?? "";
        if (ForegroundWindowOverride != null) return "";
        string result = "";
        try
        {
            var t = new Thread(() =>
            {
                try
                {
                    if (Clipboard.ContainsText()) result = Clipboard.GetText() ?? "";
                }
                catch { }
            })
            { IsBackground = true, Name = "Feather.ClipboardRead" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join(120);
        }
        catch { }
        return result ?? "";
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
        FeatherCursor.Pulse(null, 950);
        POINT from = Cursor();
        int dx = x - from.X, dy = y - from.Y;
        double dist = Math.Sqrt((double)dx * dx + (double)dy * dy);
        if (durationMs <= 0 || dist < 5) { MouseMove(x, y); return; }

        // Scale glide time naturally by travel distance so short hops stay crisp and long sweeps feel fluid.
        bool fastHint = durationMs <= 70;
        int targetMs = fastHint
            ? Math.Clamp((int)Math.Round(Math.Max(durationMs, 58 + dist * 0.085)), 58, 138)
            : Math.Clamp((int)Math.Round(Math.Max(durationMs, 125 + dist * 0.165)), 125, 290);

        // Subtle quadratic arc perpendicular to travel (zero bow on tiny hops, zero overshoot at endpoints).
        double inv = 1.0 / dist;
        double sign = dx >= 0 ? -1.0 : 1.0;
        double bow = Math.Min(26.0, dist * 0.075) * sign;
        double ctrlX = (from.X + x) * 0.5 + (-dy * inv) * bow;
        double ctrlY = (from.Y + y) * 0.5 + (dx * inv) * bow;

        bool hiRes = timeBeginPeriod(1) == 0;
        FeatherCursor.NotifyFlight(from.X, from.Y, x, y, targetMs);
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
                MouseMove(px, py);
                if (rawT >= 1.0) break;
                if (ct.CanBeCanceled) { if (ct.WaitHandle.WaitOne(7)) throw new OperationCanceledException(ct); }
                else Thread.Sleep(7);
            }
            MouseMove(x, y);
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
            var sb = new StringBuilder(256);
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
            string title = WindowTitle(h).ToLowerInvariant();
            string stem = (target ?? "").ToLowerInvariant();
            int dot = stem.LastIndexOf('.');
            if (dot > 0) stem = stem[..dot];
            if (stem.Length > 0 && (title.Contains(stem) || title.Contains((label ?? "").ToLowerInvariant()))) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == 0) return false;
            using var p = Process.GetProcessById((int)pid);
            string process = p.ProcessName.ToLowerInvariant();
            return (stem.Length > 0 && process.Contains(stem)) ||
                   (label != null && label.Length > 0 && process.Contains(label.ToLowerInvariant()));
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
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return false;
        GetWindowThreadProcessId(h, out uint pid);
        try { return string.Equals(Path.GetFileName(Process.GetProcessById((int)pid).ProcessName) + ".exe", exeName, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

}
