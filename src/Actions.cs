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
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int n);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool LockWorkStation();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);

    const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
               MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010,
               MOUSEEVENTF_ABSOLUTE = 0x8000, MOUSEEVENTF_VIRTUALDESK = 0x4000,
               MOUSEEVENTF_WHEEL = 0x0800,
               KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    // Internal deterministic-test seams. They stay null in normal operation.
    internal static Func<string, bool> OpenTargetOverride;
    internal static Func<Bitmap> CaptureScreenOverride;
    internal static Action<int, int, bool, int, CancellationToken> ClickAtOverride;
    internal static Action<string, int, CancellationToken> TypeTextOverride;
    internal static Func<IntPtr> ForegroundWindowOverride;

    internal static void ResetTestOverrides()
    {
        OpenTargetOverride = null;
        CaptureScreenOverride = null;
        ClickAtOverride = null;
        TypeTextOverride = null;
        ForegroundWindowOverride = null;
    }

    static INPUT[] KeyInput(ushort vk, bool up)
    {
        return new[] { new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0 } } };
    }

    public static void KeyDown(ushort vk) => SendInput(1, KeyInput(vk, false), Marshal.SizeOf<INPUT>());
    public static void KeyUp(ushort vk) => SendInput(1, KeyInput(vk, true), Marshal.SizeOf<INPUT>());
    public static void Tap(ushort vk) { KeyDown(vk); Thread.Sleep(8); KeyUp(vk); }
    public static void Chord(params ushort[] keys)
    {
        foreach (var k in keys) KeyDown(k);
        Thread.Sleep(8);
        for (int i = keys.Length - 1; i >= 0; i--) KeyUp(keys[i]);
    }

    /// <summary>Types arbitrary Unicode text in one SendInput batch per chunk.</summary>
    public static void TypeText(string text, int delayMs = 0, CancellationToken ct = default)
    {
        var handler = TypeTextOverride;
        if (handler != null) { handler(text, delayMs, ct); return; }
        if (string.IsNullOrEmpty(text)) return;
        const int chunk = 64;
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
            if (delayMs > 0 && off + n < text.Length)
            {
                if (!ct.CanBeCanceled) Thread.Sleep(delayMs);
                else if (ct.WaitHandle.WaitOne(delayMs)) throw new OperationCanceledException(ct);
            }
        }
    }

    public static void ClickAt(int x, int y, bool right = false, int doubleClick = 0, CancellationToken ct = default)
    {
        var handler = ClickAtOverride;
        if (handler != null) { handler(x, y, right, doubleClick, ct); return; }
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

    public static void Drag(int fromX, int fromY, int toX, int toY, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        MouseMove(fromX, fromY);
        Thread.Sleep(25);
        ct.ThrowIfCancellationRequested();
        var down = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN } } };
        SendInput((uint)down.Length, down, Marshal.SizeOf<INPUT>());
        try
        {
            const int steps = 14;
            for (int i = 1; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                int x = fromX + (toX - fromX) * i / steps;
                int y = fromY + (toY - fromY) * i / steps;
                MouseMove(x, y);
                if (ct.CanBeCanceled) { if (ct.WaitHandle.WaitOne(10)) throw new OperationCanceledException(ct); }
                else Thread.Sleep(10);
            }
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
    public static bool OpenTarget(string target)
    {
        var handler = OpenTargetOverride;
        if (handler != null) return handler(target);
        try
        {
            if (target.StartsWith("ms-settings", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                return true;
            }
            var psi = new ProcessStartInfo(target) { UseShellExecute = true };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return OpenFromStartMenu(target);
        }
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
        var vs = VirtualScreen;
        var bmp = new Bitmap(vs.Width, vs.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(vs.Left, vs.Top, 0, 0, vs.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    public static bool WindowRect(IntPtr hWnd, out RECT rect) => GetWindowRect(hWnd, out rect);

    public static void GlideTo(int x, int y, int durationMs, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        POINT from = Cursor();
        int dx = x - from.X, dy = y - from.Y;
        if (durationMs <= 0 || Math.Abs(dx) + Math.Abs(dy) < 6) { MouseMove(x, y); return; }
        int steps = Math.Clamp(durationMs / 9, 4, 14);
        for (int i = 1; i <= steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            float t = i / (float)steps;
            float ease = 1f - (1f - t) * (1f - t) * (1f - t);
            MouseMove(from.X + (int)Math.Round(dx * ease), from.Y + (int)Math.Round(dy * ease));
            int wait = Math.Max(1, durationMs / steps);
            if (ct.CanBeCanceled) { if (ct.WaitHandle.WaitOne(wait)) throw new OperationCanceledException(ct); }
            else Thread.Sleep(wait);
        }
        MouseMove(x, y);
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
            string process = Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant();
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
