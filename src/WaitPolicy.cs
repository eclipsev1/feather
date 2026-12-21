// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/Brain/WaitPolicy.cs).
namespace Lightning;

/// <summary>Safe bounded clamps for wait sleeps and expect/wait_for condition polling.</summary>
internal static class WaitPolicy
{
    internal const int MinWaitMs = 50;
    internal const int DefaultWaitMs = 500;
    internal const int MaxWaitMs = 2000;
    internal const int DefaultWaitForTimeoutMs = 3000;
    internal const int DefaultExpectTimeoutMs = 2500;
    internal const int MinTimeoutMs = 200;
    internal const int MaxTimeoutMs = 15000;
    internal const int PollIntervalMs = 200;

    internal static int ClampedWaitMs(int? requestedMs) =>
        Math.Clamp(requestedMs ?? DefaultWaitMs, MinWaitMs, MaxWaitMs);

    internal static int ClampedTimeout(int? requestedMs, int defaultMs) =>
        Math.Clamp(requestedMs ?? defaultMs, MinTimeoutMs, MaxTimeoutMs);
}
