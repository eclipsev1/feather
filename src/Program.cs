using System.Runtime.InteropServices;
using System.Text;

namespace Lightning;

static class Program
{
    const int MaxQueuedLogs = 4096;
    const int MaxBatchLines = 1024;
    const int MaxLogMessageChars = 4096;
    const long MaxLogBytes = 5 * 1024 * 1024;

    static readonly string LogDir = BuildLogDir();
    static readonly string LogPath = Path.Combine(LogDir, "lightning.log");

    static string BuildLogDir()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root)) root = AppContext.BaseDirectory;
        return Path.Combine(root, "Lightning");
    }

    // Enqueue is a short in-memory lock (never touches disk); the background writer owns all file I/O.
    static readonly object LogLock = new();
    static readonly Queue<string> LogQueue = new(MaxQueuedLogs);
    static readonly AutoResetEvent LogWake = new(false);
    static int logDropped;
    static long logEnqueuedSeq;
    static long logWrittenSeq;
    static int logPendingWrite;
    static int logWorkerStarted;

    static void EnsureLogWorker()
    {
        if (Volatile.Read(ref logWorkerStarted) != 0) return;
        if (Interlocked.CompareExchange(ref logWorkerStarted, 1, 0) != 0) return;
        try
        {
            var thread = new Thread(LogWorkerLoop) { IsBackground = true, Name = "FeatherLogWriter" };
            thread.Start();
        }
        catch
        {
            Volatile.Write(ref logWorkerStarted, 0);
        }
    }

    static void LogWorkerLoop()
    {
        var pending = new List<string>(256);
        bool dirReady = false;
        while (true)
        {
            int dropped = 0;
            lock (LogLock)
            {
                while (LogQueue.Count > 0 && pending.Count < MaxBatchLines)
                    pending.Add(LogQueue.Dequeue());
                if (logDropped > 0)
                {
                    dropped = logDropped;
                    logDropped = 0;
                }
            }

            if (pending.Count == 0 && dropped == 0)
            {
                LogWake.WaitOne(200);
                continue;
            }

            Volatile.Write(ref logPendingWrite, pending.Count + (dropped > 0 ? 1 : 0));
            bool wrote = TryWriteBatch(pending, dropped, ref dirReady);
            if (wrote)
            {
                Interlocked.Add(ref logWrittenSeq, pending.Count);
                pending.Clear();
                Volatile.Write(ref logPendingWrite, 0);
            }
            else
            {
                if (dropped > 0)
                {
                    lock (LogLock) logDropped += dropped;
                }
                Thread.Sleep(120);
            }
        }
    }

    static bool TryWriteBatch(List<string> lines, int dropped, ref bool dirReady)
    {
        try
        {
            if (!dirReady)
            {
                Directory.CreateDirectory(LogDir);
                dirReady = true;
            }
            try
            {
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > MaxLogBytes)
                    File.Move(LogPath, LogPath + ".1", true);
            }
            catch { }

            using var fs = new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var sw = new StreamWriter(fs, Encoding.UTF8);
            if (dropped > 0)
                sw.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [log] dropped {dropped} lines");
            for (int i = 0; i < lines.Count; i++)
                sw.WriteLine(lines[i]);
            return true;
        }
        catch
        {
            dirReady = false;
            return false;
        }
    }

    public static void Log(string msg)
    {
        try
        {
            EnsureLogWorker();
            if (msg != null && msg.Length > MaxLogMessageChars)
            {
                int cut = MaxLogMessageChars;
                if (cut > 0 && char.IsHighSurrogate(msg[cut - 1])) cut--;
                msg = msg[..cut] + "…";
            }
            string line = $"{DateTime.Now:HH:mm:ss.fff} {msg ?? ""}";
            lock (LogLock)
            {
                if (LogQueue.Count >= MaxQueuedLogs)
                {
                    logDropped++;
                    return;
                }
                LogQueue.Enqueue(line);
                Interlocked.Increment(ref logEnqueuedSeq);
            }
            LogWake.Set();
        }
        catch { }
    }

    /// <summary>Flushes all accepted log lines to disk, bounded by a 2 second timeout.</summary>
    public static void FlushLog()
    {
        FlushLogs(2000);
    }

    internal static void FlushLogs(int timeoutMs = 2000)
    {
        if (Volatile.Read(ref logWorkerStarted) == 0) return;
        long target = Interlocked.Read(ref logEnqueuedSeq);
        long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (true)
        {
            LogWake.Set();
            bool queueEmpty;
            lock (LogLock)
                queueEmpty = LogQueue.Count == 0 && logDropped == 0;
            if (Interlocked.Read(ref logWrittenSeq) >= target &&
                Volatile.Read(ref logPendingWrite) == 0 &&
                queueEmpty)
                return;
            long remain = deadline - Environment.TickCount64;
            if (remain <= 0) return;
            Thread.Sleep((int)Math.Min(remain, 4));
        }
    }

    static void ShutdownServices()
    {
        try { AnnotationBoard.I?.Dispose(); } catch { }
        try { EchoVisionClient.Shutdown(); } catch { }
        try { SwoopletClient.Shutdown(); } catch { }
        try { WhisperServer.Shutdown(); } catch { }
        try { DexterClient.Shutdown(); } catch { }
        try { CodexClient.Shutdown(); } catch { }
        try { ClaudeClient.Shutdown(); } catch { }
        try { AgyClient.Shutdown(); } catch { }
        try { DxgiCapture.Shutdown(); } catch { }
        try { CdpBrowserClient.Shared.Dispose(); } catch { }
        try { FeatherCursor.RestoreSystemCursor(); } catch { }
        FlushLog();
    }

    [STAThread]
    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { MemoryStore.FlushSharedIfLoaded(); } catch { }
            FlushLog();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log("UNHANDLED " + e.ExceptionObject);
            try { MemoryStore.FlushSharedIfLoaded(); } catch { }
            FlushLog();
        };
        TaskScheduler.UnobservedTaskException += (_, e) => Log("TASK UNHANDLED " + e.Exception);
        try
        {
            if (args.Contains("--mcp"))
            {
                FeatherConfig.ApplyEnvDefaults();
                return FeatherMcpServer.RunAsync().GetAwaiter().GetResult();
            }
            if (args.Contains("--self-test"))
            {
                int exitCode = 1;
                try
                {
                    FeatherConfig.ApplyEnvDefaults();
                    ScreenConsent.BypassForTests = true;
                    CommandChecks.Run();
                    SelfChecks.Run();
                    Log("SELF TEST PASS");
                    exitCode = 0;
                }
                catch (Exception ex)
                {
                    Log("SELF TEST FAIL " + ex);
                    exitCode = 1;
                }
                finally
                {
                    ShutdownServices();
                }
                return exitCode;
            }
            FeatherConfig.ApplyEnvDefaults();
            ApplicationConfiguration.Initialize();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) =>
            {
                Log("UI UNHANDLED " + e.Exception);
                try { MemoryStore.FlushSharedIfLoaded(); } catch { }
                FlushLog();
            };
            if (args.Contains("--reset-screen-consent")) ScreenConsent.Reset();
            if (args.Contains("--verify-ui"))
            {
                ScreenConsent.BypassForTests = true;
                try { return RunUiVerify(args); }
                finally { ShutdownServices(); }
            }
            if (args.Contains("--smoke"))
            {
                ScreenConsent.BypassForTests = true;
                try { return Smoke.Run(args.Contains("--devices")); }
                finally { ShutdownServices(); }
            }
            if (args.Contains("--bench"))
            {
                ScreenConsent.BypassForTests = true;
                try { return BenchRunner.Run(); }
                finally { ShutdownServices(); }
            }
            using var mutex = new Mutex(true, "Feather_SingleInstance", out bool first);
            if (!first) return 0;
            try
            {
                Log("start");
                using var controller = new Controller();
                controller.Start();
                Actions.StartForegroundTracker();
                Application.Run(new ApplicationContext());
                return 0;
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
        catch (Exception ex)
        {
            Log("FATAL " + ex);
            return 1;
        }
        finally
        {
            FlushLog();
        }
    }

    static int RunUiVerify(string[] args)
    {
        int idx = Array.IndexOf(args, "--verify-ui");
        string outDir = idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : Path.Combine(Path.GetTempPath(), "feather-ui-verify");
        Directory.CreateDirectory(outDir);
        string png = Path.Combine(outDir, "webview_pill.png");
        int code = 1;
        using var overlay = new Overlay();
        overlay.Show();
        overlay.SetMic(MicState.Listening, false);
        var task = overlay.Widget.IntegrationTestAsync(png, line => Log("[ui-verify] " + line));
        using var form = new Form { Opacity = 0, ShowInTaskbar = false, Size = new Size(1, 1) };
        form.Load += async (_, _) =>
        {
            try
            {
                string report = await task;
                File.WriteAllText(Path.Combine(outDir, "webview_report.txt"), report);
                Log("[ui-verify] report saved to " + outDir);
                code = report.Contains("INIT FAILED") ? 1 : 0;
            }
            catch (Exception ex) { Log("[ui-verify] FAIL " + ex); }
            finally { form.Close(); }
        };
        Application.Run(form);
        return code;
    }
}

/// <summary>Low-level keyboard hook: physical Esc cancels active work; Esc twice within 900 ms stops everything.</summary>
sealed class EscHook : IDisposable
{
    delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr GetModuleHandle(string lpModuleName);
    [StructLayout(LayoutKind.Sequential)] struct Device { public ushort page, usage; public uint flags; public IntPtr target; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(Device[] devices, uint count, uint size);

    const int WhKeyboardLl = 13;
    const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
    const int VkEscape = 0x1B;
    const int LlkhfInjected = 0x10;
    const long DoubleEscWindowMs = 900;
    const long HeldKeyStaleMs = 5000;

    readonly Action onDouble;
    readonly Action onSingle;
    readonly HookProc proc;
    IntPtr hook = IntPtr.Zero;
    IntPtr receiverHwnd;
    bool rawInputRegistered;
    long lastEsc = -10000;
    long escDownAt = -10000;
    bool escDown;

    public EscHook(Action onDouble) : this(onDouble, null) { }

    public EscHook(Action onDouble, Action onSingle)
    {
        this.onDouble = onDouble;
        this.onSingle = onSingle;
        proc = Callback;
    }

    public bool Install(IntPtr receiver)
    {
        if (hook == IntPtr.Zero)
        {
            // WH_KEYBOARD_LL runs in this process on the installing thread; the exe module handle is the
            // documented hMod for global low-level hooks (avoids ERROR_HOOK_NEEDS_HMOD / 1428).
            IntPtr module = GetModuleHandle(null);
            hook = SetWindowsHookEx(WhKeyboardLl, proc, module, 0);
            if (hook == IntPtr.Zero)
                Program.Log("EscHook SetWindowsHookEx failed err=" + Marshal.GetLastWin32Error() + " module=0x" + module.ToInt64().ToString("X"));
            else
                Program.Log("EscHook installed WH_KEYBOARD_LL hook=0x" + hook.ToInt64().ToString("X") + " module=0x" + module.ToInt64().ToString("X"));
        }
        bool validReceiver = receiver != IntPtr.Zero && IsWindow(receiver);
        if (rawInputRegistered && receiverHwnd != IntPtr.Zero && receiverHwnd != receiver) UnregisterRawInput();
        receiverHwnd = validReceiver ? receiver : IntPtr.Zero;
        if (receiverHwnd == IntPtr.Zero)
        {
            Program.Log("EscHook raw input sink skipped: receiver=0x" + receiver.ToInt64().ToString("X"));
            return hook != IntPtr.Zero;
        }
        var devices = new Device[] { new() { page = 1, usage = 2, flags = 0x100, target = receiverHwnd },
            new() { page = 1, usage = 6, flags = 0x100, target = receiverHwnd } };
        bool raw = RegisterRawInputDevices(devices, 2, (uint)Marshal.SizeOf<Device>());
        rawInputRegistered = raw;
        if (!raw)
            Program.Log("EscHook RegisterRawInputDevices failed err=" + Marshal.GetLastWin32Error() + " receiver=0x" + receiverHwnd.ToInt64().ToString("X"));
        else
            Program.Log("EscHook raw input sink registered receiver=0x" + receiverHwnd.ToInt64().ToString("X"));
        // The keyboard hook is the emergency stop; raw input (mouse/keyboard takeover) is best-effort.
        return hook != IntPtr.Zero;
    }

    void UnregisterRawInput()
    {
        rawInputRegistered = false;
        try
        {
            // RIDEV_REMOVE (0x1) with a null target unregisters the WM_INPUT sink owned by the receiver window.
            var remove = new Device[]
            {
                new() { page = 1, usage = 2, flags = 0x00000001, target = IntPtr.Zero },
                new() { page = 1, usage = 6, flags = 0x00000001, target = IntPtr.Zero }
            };
            RegisterRawInputDevices(remove, 2, (uint)Marshal.SizeOf<Device>());
        }
        catch { }
    }

    IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && lParam != IntPtr.Zero)
        {
            int msg = (int)wParam;
            if (msg == WmKeyDown || msg == WmSysKeyDown)
            {
                if (Marshal.ReadInt32(lParam) == VkEscape)
                {
                    bool injected = (Marshal.ReadInt32(lParam, 8) & LlkhfInjected) != 0;
                    long now = Environment.TickCount64;
                    // Ignore injected keystrokes and auto-repeat of a held Esc so one long press never counts as double.
                    if (!injected && !(escDown && now - escDownAt < HeldKeyStaleMs))
                    {
                        escDown = true;
                        escDownAt = now;
                        if (now - lastEsc < DoubleEscWindowMs)
                        {
                            lastEsc = -10000;
                            try { onDouble?.Invoke(); } catch (Exception ex) { Program.Log("EscHook double callback: " + ex.Message); }
                        }
                        else
                        {
                            lastEsc = now;
                            try { onSingle?.Invoke(); } catch (Exception ex) { Program.Log("EscHook single callback: " + ex.Message); }
                        }
                    }
                }
            }
            else if (msg == WmKeyUp || msg == WmSysKeyUp)
            {
                if (Marshal.ReadInt32(lParam) == VkEscape && (Marshal.ReadInt32(lParam, 8) & LlkhfInjected) == 0)
                {
                    escDown = false;
                    escDownAt = -10000;
                }
            }
        }
        return CallNextHookEx(hook, code, wParam, lParam);
    }

    public void Dispose()
    {
        escDown = false;
        escDownAt = -10000;
        lastEsc = -10000;
        IntPtr h = Interlocked.Exchange(ref hook, IntPtr.Zero);
        if (h != IntPtr.Zero && !UnhookWindowsHookEx(h))
            Program.Log("EscHook UnhookWindowsHookEx failed err=" + Marshal.GetLastWin32Error());
        Interlocked.Exchange(ref receiverHwnd, IntPtr.Zero);
        if (rawInputRegistered) UnregisterRawInput();
    }
}
