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
    readonly VoiceTurnTiming[] history = new VoiceTurnTiming[MaxHistory];
    int historyStart;
    int historyCount;
    VoiceTurnTiming active;
    long activeStartTicks;
    int nextId = 1;

    internal void BeginTurn(string source, int wordCount, int silenceMsAlreadyElapsed = 0)
    {
        long t = Stopwatch.GetTimestamp();
        int backMs = Math.Max(0, silenceMsAlreadyElapsed);
        long backTicks = (long)Math.Round(backMs * (Stopwatch.Frequency / 1000.0));
        lock (gate)
        {
            activeStartTicks = t - backTicks;
            active = new VoiceTurnTiming(nextId++, DateTimeOffset.UtcNow.AddMilliseconds(-backMs), source ?? "", Math.Max(0, wordCount));
        }
    }

    internal void Mark(TimingStage stage, string backend = null, int? wordCount = null)
    {
        long t = Stopwatch.GetTimestamp();
        string logLine = null;
        lock (gate)
        {
            VoiceTurnTiming turn = active;
            if (turn == null) return;
            int ms = Math.Max(0, (int)Math.Round((t - activeStartTicks) * 1000.0 / Stopwatch.Frequency));
            bool changed = false;
            switch (stage)
            {
                case TimingStage.Commit when turn.CommitMs == null:
                    turn = turn with { CommitMs = ms }; changed = true; break;
                case TimingStage.SttDone when turn.SttDoneMs == null:
                    turn = turn with { SttDoneMs = ms, SttBackend = backend ?? turn.SttBackend, WordCount = wordCount ?? turn.WordCount }; changed = true; break;
                case TimingStage.Dispatch when turn.DispatchMs == null:
                    turn = turn with { DispatchMs = ms }; changed = true; break;
                case TimingStage.FirstToken when turn.FirstTokenMs == null:
                    turn = turn with { FirstTokenMs = ms }; changed = true; break;
                case TimingStage.FirstAction when turn.FirstActionMs == null:
                    turn = turn with { FirstActionMs = ms }; changed = true; break;
                case TimingStage.Done when turn.DoneMs == null:
                    turn = turn with { DoneMs = ms }; changed = true; break;
            }
            if (changed) active = turn;
            if (stage == TimingStage.Done && turn.DoneMs != null)
            {
                if (historyCount < MaxHistory)
                {
                    history[(historyStart + historyCount) % MaxHistory] = turn;
                    historyCount++;
                }
                else
                {
                    history[historyStart] = turn;
                    historyStart = (historyStart + 1) % MaxHistory;
                }
                logLine = $"timing #{turn.Id} {turn.Source} ({turn.SttBackend ?? "-"}) commit={turn.CommitMs}ms stt={turn.SttDoneMs}ms dispatch={turn.DispatchMs}ms ttft={turn.FirstTokenMs}ms act={turn.FirstActionMs}ms done={turn.DoneMs}ms";
                active = null;
            }
        }
        if (logLine != null) Program.Log(logLine);
    }

    internal IReadOnlyList<VoiceTurnTiming> Snapshot()
    {
        lock (gate)
        {
            if (historyCount == 0) return Array.Empty<VoiceTurnTiming>();
            var result = new VoiceTurnTiming[historyCount];
            for (int i = 0; i < historyCount; i++)
                result[i] = history[(historyStart + i) % MaxHistory];
            return result;
        }
    }
}
