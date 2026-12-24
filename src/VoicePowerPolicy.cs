// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Audio/VoicePowerPolicy.cs).
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Lightning;

/// <summary>
/// Reads Windows Energy Saver / low-battery state (cached briefly) so Feather eases off
/// speculative work, linger timers, and wake polling when running on constrained power.
/// </summary>
internal sealed record VoicePowerPolicy(bool LowPowerMode, bool ThermalPressure)
{
    public const double DefaultLingerSeconds = 300.0;
    const double CacheWindowSeconds = 5.0;
    static readonly object CacheLock = new();
    static VoicePowerPolicy overrideForTesting;
    static double cachedAtSeconds = double.NegativeInfinity;
    static VoicePowerPolicy cachedPolicy = new(false, false);

    internal static VoicePowerPolicy Normal => new(false, false);
    internal bool IsConstrained => LowPowerMode || ThermalPressure;
    internal double LingerSeconds => IsConstrained ? 0.0 : DefaultLingerSeconds;
    internal int OpenSessionIdleSeconds(int baseSeconds) => IsConstrained ? Math.Max(20, baseSeconds / 2) : baseSeconds;
    internal int WakeIntervalMs(int baseMs) => IsConstrained
        ? (baseMs > int.MaxValue / 2 ? int.MaxValue : Math.Max(baseMs, baseMs * 2))
        : baseMs;

    internal string Summary => (LowPowerMode, ThermalPressure) switch
    {
        (false, false) => "normal",
        (true, false) => "easing off (Low Power Mode)",
        (false, true) => "easing off (thermal pressure)",
        (true, true) => "easing off (Low Power Mode, thermal pressure)",
    };

    internal static VoicePowerPolicy Current
    {
        get
        {
            double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            lock (CacheLock)
            {
                if (overrideForTesting != null) return overrideForTesting;
                if (now - cachedAtSeconds < CacheWindowSeconds) return cachedPolicy;
            }
            var sampled = SampleSystemPowerPolicy();
            lock (CacheLock)
            {
                if (overrideForTesting != null) return overrideForTesting;
                cachedPolicy = sampled;
                cachedAtSeconds = now;
                return sampled;
            }
        }
    }

    internal static void OverrideCurrentForTesting(VoicePowerPolicy policy)
    {
        lock (CacheLock)
        {
            overrideForTesting = policy;
            cachedAtSeconds = double.NegativeInfinity;
        }
    }

    internal static VoicePowerPolicy FromPowerStatus(byte acLineStatus, byte batteryFlag, byte batteryLifePercent, byte systemStatusFlag)
    {
        bool energySaverOn = systemStatusFlag == 1;
        bool onBattery = acLineStatus == 0;
        bool noBattery = (batteryFlag & 128) != 0;
        bool lowOrCriticalFlag = (batteryFlag & 6) != 0;
        bool lowPercent = batteryLifePercent <= 20 && batteryLifePercent != 255;
        bool lowPower = energySaverOn || (onBattery && !noBattery && (lowOrCriticalFlag || lowPercent));
        return new VoicePowerPolicy(lowPower, ThermalPressure: false);
    }

    static VoicePowerPolicy SampleSystemPowerPolicy()
    {
        try
        {
            if (GetSystemPowerStatus(out var s))
                return FromPowerStatus(s.ACLineStatus, s.BatteryFlag, s.BatteryLifePercent, s.SystemStatusFlag);
        }
        catch { }
        return Normal;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = false)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);
}
