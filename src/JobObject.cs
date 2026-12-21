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
    static bool failed;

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

    static IntPtr EnsureHandle()
    {
        if (handle != IntPtr.Zero || failed) return handle;
        lock (Gate)
        {
            if (handle != IntPtr.Zero || failed) return handle;
            try
            {
                IntPtr h = CreateJobObject(IntPtr.Zero, null);
                if (h == IntPtr.Zero) { failed = true; return IntPtr.Zero; }
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    }
                };
                if (!SetInformationJobObject(h, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                {
                    failed = true;
                    return IntPtr.Zero;
                }
                handle = h;
                return handle;
            }
            catch
            {
                failed = true;
                return IntPtr.Zero;
            }
        }
    }

    internal static void Assign(Process p)
    {
        if (p == null) return;
        try
        {
            if (p.HasExited) return;
            IntPtr h = EnsureHandle();
            if (h != IntPtr.Zero) AssignProcessToJobObject(h, p.Handle);
        }
        catch { }
    }
}
