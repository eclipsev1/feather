using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Lightning;

/// <summary>
/// Windows Job Object with KILL_ON_JOB_CLOSE so spawned helpers (whisper-server, codex, dexter python)
/// cannot leak orphaned processes even if Feather crashes or is terminated forcibly.
/// </summary>
internal static class JobObject
{
    static readonly object Gate = new();
    static IntPtr handle = IntPtr.Zero;
    static long retryAfterTick;

    const int JobObjectExtendedLimitInformation = 9;
    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryLimit, PeakJobMemoryLimit;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int cbInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    static IntPtr EnsureHandle()
    {
        lock (Gate)
        {
            if (handle != IntPtr.Zero) return handle;
            if (Environment.TickCount64 < retryAfterTick) return IntPtr.Zero;
            IntPtr h = IntPtr.Zero;
            try
            {
                h = CreateJobObject(IntPtr.Zero, null);
                if (h == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    retryAfterTick = Environment.TickCount64 + 30_000;
                    Program.Log("JobObject create failed err=" + err);
                    return IntPtr.Zero;
                }
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    }
                };
                if (!SetInformationJobObject(h, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                {
                    int err = Marshal.GetLastWin32Error();
                    CloseHandle(h);
                    h = IntPtr.Zero;
                    retryAfterTick = Environment.TickCount64 + 30_000;
                    Program.Log("JobObject limits failed err=" + err);
                    return IntPtr.Zero;
                }
                handle = h;
                h = IntPtr.Zero;
                return handle;
            }
            catch
            {
                if (h != IntPtr.Zero) CloseHandle(h);
                retryAfterTick = Environment.TickCount64 + 30_000;
                return IntPtr.Zero;
            }
        }
    }

    internal static void Assign(Process p)
    {
        if (p == null) return;
        try
        {
            if (p.Id == Environment.ProcessId) return;
            if (p.HasExited) return;
            IntPtr h = EnsureHandle();
            if (h == IntPtr.Zero) return;
            if (!AssignProcessToJobObject(h, p.Handle))
            {
                int err = Marshal.GetLastWin32Error();
                int pid = 0;
                try { pid = p.Id; } catch { }
                if (err != 6 && err != 87) Program.Log($"JobObject assign failed pid={pid} err={err}");
            }
        }
        catch { }
    }
}
