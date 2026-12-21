// Ported from MIT-licensed kenveroworks/benson (windows/src/Benson.Core/State/StageTimingRecorder.cs).
using System.Diagnostics;

namespace Lightning;

internal enum TimingStage { Commit, SttDone, Dispatch, FirstToken, FirstAction, Done }

internal sealed record VoiceTurnTiming(
    int Id, DateTimeOffset EndedAt, string Source, int WordCount, string SttBackend = null,
    int? CommitMs = null, int? SttDoneMs = null, int? DispatchMs = null,
    int? FirstTokenMs = null, int? FirstActionMs = null, int? DoneMs = null);

/// <summary>Thread-safe per-stage latency telemetry (never stores spoken text).</summary>
internal sealed class StageTimingRecorder
{
    internal static StageTimingRecorder Shared { get; } = new();
    const int MaxHistory = 50;
    readonly object gate = new();
    readonly List<VoiceTurnTiming> history = [];
    VoiceTurnTiming active;
    double activeStart;
    int nextId = 1;

    static double NowS() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    internal void BeginTurn(string source, int wordCount, int silenceMsAlreadyElapsed = 0)
    {
        double t = NowS();
        double back = Math.Max(0, silenceMsAlreadyElapsed) / 1000.0;
        lock (gate)
        {
            activeStart = t - back;
            active = new VoiceTurnTiming(nextId++, DateTimeOffset.UtcNow.AddSeconds(-back), source ?? "", Math.Max(0, wordCount));
        }
    }

    internal void Mark(TimingStage stage, string backend = null, int? wordCount = null)
    {
        double t = NowS();
        lock (gate)
        {
            if (active == null) return;
            int ms = Math.Max(0, (int)Math.Round((t - activeStart) * 1000.0));
            active = stage switch
            {
                TimingStage.Commit when active.CommitMs == null => active with { CommitMs = ms },
                TimingStage.SttDone when active.SttDoneMs == null => active with { SttDoneMs = ms, SttBackend = backend ?? active.SttBackend, WordCount = wordCount ?? active.WordCount },
                TimingStage.Dispatch when active.DispatchMs == null => active with { DispatchMs = ms },
                TimingStage.FirstToken when active.FirstTokenMs == null => active with { FirstTokenMs = ms },
                TimingStage.FirstAction when active.FirstActionMs == null => active with { FirstActionMs = ms },
                TimingStage.Done when active.DoneMs == null => active with { DoneMs = ms },
                _ => active,
            };
            if (stage == TimingStage.Done)
            {
                history.Add(active);
                if (history.Count > MaxHistory) history.RemoveAt(0);
                Program.Log($"timing #{active.Id} {active.Source} ({active.SttBackend ?? "-"}) commit={active.CommitMs}ms stt={active.SttDoneMs}ms dispatch={active.DispatchMs}ms ttft={active.FirstTokenMs}ms act={active.FirstActionMs}ms done={active.DoneMs}ms");
                active = null;
            }
        }
    }

    internal IReadOnlyList<VoiceTurnTiming> Snapshot()
    {
        lock (gate) return [.. history];
    }
}
