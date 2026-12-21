using System.Runtime.InteropServices;

namespace Lightning;

static class Program
{
    public static void Log(string msg)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lightning");
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "lightning.log");
            try
            {
                var fi = new FileInfo(logPath);
                if (fi.Exists && fi.Length > 5 * 1024 * 1024)
                    File.Move(logPath, logPath + ".1", true);
            }
            catch { }
            File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch { }
    }

    [STAThread]
    static int Main(string[] args)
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
            }
            return exitCode;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("UNHANDLED " + e.ExceptionObject);
        FeatherConfig.ApplyEnvDefaults();
        ApplicationConfiguration.Initialize();
        if (args.Contains("--reset-screen-consent")) ScreenConsent.Reset();
        if (args.Contains("--verify-ui"))
        {
            ScreenConsent.BypassForTests = true;
            return RunUiVerify(args);
        }
        if (args.Contains("--smoke")) { ScreenConsent.BypassForTests = true; return Smoke.Run(args.Contains("--devices")); }
        if (args.Contains("--bench")) { ScreenConsent.BypassForTests = true; return BenchRunner.Run(); }
        using var mutex = new Mutex(true, "Feather_SingleInstance", out bool first);
        if (!first) return 0;
        Log("start");
        using var controller = new Controller();
        controller.Start();
        Application.Run(new ApplicationContext());
        return 0;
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
        var form = new Form { Opacity = 0, ShowInTaskbar = false, Size = new Size(1, 1) };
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

/// <summary>Low-level keyboard hook: Esc twice within 600 ms stops everything.</summary>
sealed class EscHook : IDisposable
{
    delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] struct Device { public ushort page, usage; public uint flags; public IntPtr target; }
    [DllImport("user32.dll")] static extern bool RegisterRawInputDevices(Device[] devices, uint count, uint size);

    readonly Action onDouble;
    readonly HookProc proc;
    IntPtr hook = IntPtr.Zero;
    long lastEsc = -10000;

    public EscHook(Action onDouble) { this.onDouble = onDouble; proc = Callback; }

    public bool Install(IntPtr receiver)
    {
        if (hook == IntPtr.Zero)
        {
            hook = SetWindowsHookEx(13, proc, IntPtr.Zero, 0);
            if (hook == IntPtr.Zero) Program.Log("EscHook SetWindowsHookEx failed err=" + Marshal.GetLastWin32Error());
        }
        var devices = new Device[] { new() { page = 1, usage = 2, flags = 0x100, target = receiver },
            new() { page = 1, usage = 6, flags = 0x100, target = receiver } };
        bool raw = RegisterRawInputDevices(devices, 2, (uint)Marshal.SizeOf<Device>());
        if (!raw) Program.Log("EscHook RegisterRawInputDevices failed err=" + Marshal.GetLastWin32Error() + " receiver=" + receiver);
        return hook != IntPtr.Zero && raw;
    }

    IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && (wParam == (IntPtr)0x0100 || wParam == (IntPtr)0x0104))
        {
            if (Marshal.ReadInt32(lParam) == 0x1B && (Marshal.ReadInt32(lParam, 8) & 0x10) == 0)
            {
                long now = Environment.TickCount64;
                if (now - lastEsc < 600)
                {
                    lastEsc = -10000;
                    try { onDouble(); } catch (Exception ex) { Program.Log("EscHook callback: " + ex.Message); }
                }
                else lastEsc = now;
            }
        }
        return CallNextHookEx(hook, code, wParam, lParam);
    }

    public void Dispose() { if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; } }
}
