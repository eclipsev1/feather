using System.Diagnostics;
using Windows.Media.Control;

namespace Lightning;

/// <summary>
/// Zero-hardcoding Windows native SMTC bridge (GlobalSystemMediaTransportControls).
/// Gives exact title/duration/position and &lt;5 ms mathematical seeking for browsers, Spotify, VLC, etc.
/// </summary>
internal static class MediaBridge
{
    internal sealed record MediaSnapshot(
        string SourceApp,
        string Title,
        string Artist,
        bool Playing,
        TimeSpan Position,
        TimeSpan StartTime,
        TimeSpan EndTime,
        bool CanSeek)
    {
        internal TimeSpan Duration => EndTime > StartTime ? EndTime - StartTime : TimeSpan.Zero;
        internal bool HasDuration => Duration.TotalSeconds >= 1;
        internal string ToCompactLine()
        {
            string state = Playing ? "playing" : "paused";
            string dur = HasDuration ? $"{Fmt(Position)}/{Fmt(Duration)}" : Fmt(Position);
            string label = string.IsNullOrWhiteSpace(Artist) ? Title : $"{Title} - {Artist}";
            return $"{state} [{SourceApp}] {label} ({dur}, seek={(CanSeek ? "yes" : "no")})";
        }
        static string Fmt(TimeSpan ts) => ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss")
            : ts.ToString(@"m\:ss");
    }

    static readonly SemaphoreSlim MgrGate = new(1, 1);
    static volatile GlobalSystemMediaTransportControlsSessionManager manager;
    static long initFailUntil;
    const int SnapshotCacheMs = 150;
    static readonly TimeSpan SmtcInitTimeout = TimeSpan.FromMilliseconds(3000);
    static readonly TimeSpan SmtcCallTimeout = TimeSpan.FromMilliseconds(1500);
    static readonly object SnapshotGate = new();
    static MediaSnapshot cachedSnapshot;
    static string cachedSnapshotHint;
    static long cachedSnapshotTick;

    static void InvalidateSnapshotCache()
    {
        lock (SnapshotGate)
        {
            cachedSnapshot = null;
            cachedSnapshotHint = null;
            cachedSnapshotTick = 0;
        }
    }

    static async Task<GlobalSystemMediaTransportControlsSessionManager> GetManagerAsync(CancellationToken ct = default)
    {
        if (manager != null) return manager;
        if (Environment.TickCount64 < Interlocked.Read(ref initFailUntil)) return null;
        bool acquired = false;
        try
        {
            await MgrGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            if (manager != null) return manager;
            if (Environment.TickCount64 < Interlocked.Read(ref initFailUntil)) return null;
            var created = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(ct).WaitAsync(SmtcInitTimeout, ct).ConfigureAwait(false);
            if (created == null)
            {
                Interlocked.Exchange(ref initFailUntil, Environment.TickCount64 + 30_000);
                return null;
            }
            manager = created;
            return created;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            Program.Log("MediaBridge init failed: " + ex.Message);
            Interlocked.Exchange(ref initFailUntil, Environment.TickCount64 + 30_000);
            return null;
        }
        finally
        {
            if (acquired) MgrGate.Release();
        }
    }

    // Ranks a session by live playback state, then by the freshness of its timeline, then by being the OS current session.
    // This keeps a dead/closed tab session from winning over the browser or app that is actually playing.
    static (int score, long recency) ProbeSession(GlobalSystemMediaTransportControlsSession s, string currentId)
    {
        int score = 0;
        long recency = 0;
        try
        {
            var status = s.GetPlaybackInfo()?.PlaybackStatus;
            if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) score += 1000;
            else if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused) score += 300;
            else if (status.HasValue && status.Value != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed &&
                     status.Value != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped) score += 100;
            try
            {
                var tl = s.GetTimelineProperties();
                if (tl != null)
                {
                    recency = tl.LastUpdatedTime.UtcDateTime.Ticks;
                    if (tl.EndTime > tl.StartTime) score += 20;
                }
            }
            catch { }
            if (!string.IsNullOrEmpty(currentId) && string.Equals(s.SourceAppUserModelId, currentId, StringComparison.OrdinalIgnoreCase)) score += 60;
        }
        catch { }
        return (score, recency);
    }

    static GlobalSystemMediaTransportControlsSession PickSession(GlobalSystemMediaTransportControlsSessionManager mgr, string appHint = null)
    {
        if (mgr == null) return null;
        GlobalSystemMediaTransportControlsSession current = null;
        try { current = mgr.GetCurrentSession(); } catch { }
        string currentId = current?.SourceAppUserModelId ?? "";
        string q = string.IsNullOrWhiteSpace(appHint) ? null : appHint.Trim().ToLowerInvariant();
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> all = null;
        try { all = mgr.GetSessions(); } catch { }
        if (all != null && all.Count > 0)
        {
            GlobalSystemMediaTransportControlsSession best = null;
            int bestScore = int.MinValue;
            long bestRecency = long.MinValue;
            for (int i = 0; i < all.Count; i++)
            {
                var s = all[i];
                if (s == null) continue;
                if (q != null)
                {
                    string id = (s.SourceAppUserModelId ?? "").ToLowerInvariant();
                    if (!id.Contains(q, StringComparison.Ordinal))
                    {
                        string file = "";
                        try { file = Path.GetFileNameWithoutExtension(id); } catch { }
                        if (!file.Contains(q, StringComparison.Ordinal)) continue;
                    }
                }
                var (score, recency) = ProbeSession(s, currentId);
                if (best == null || score > bestScore || (score == bestScore && recency > bestRecency))
                {
                    best = s;
                    bestScore = score;
                    bestRecency = recency;
                }
            }
            if (best != null) return best;
            if (q != null) return null;
        }
        if (current != null)
        {
            if (q == null) return current;
            string cid = (current.SourceAppUserModelId ?? "").ToLowerInvariant();
            if (cid.Contains(q, StringComparison.Ordinal)) return current;
        }
        if (q == null && all != null && all.Count > 0) return all[0];
        return null;
    }

    internal static async Task<MediaSnapshot> GetSnapshotAsync(string appHint = null, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return null;
        string hintKey = appHint ?? "";
        long cacheNow = Environment.TickCount64;
        lock (SnapshotGate)
        {
            if (cachedSnapshot != null && cachedSnapshotTick != 0 &&
                string.Equals(cachedSnapshotHint, hintKey, StringComparison.OrdinalIgnoreCase) &&
                cacheNow - cachedSnapshotTick >= 0 && cacheNow - cachedSnapshotTick < SnapshotCacheMs)
                return cachedSnapshot;
        }
        try
        {
            var mgr = await GetManagerAsync(ct).ConfigureAwait(false);
            var s = PickSession(mgr, appHint);
            if (s == null) return null;
            var props = await s.TryGetMediaPropertiesAsync().AsTask(ct).WaitAsync(SmtcCallTimeout, ct).ConfigureAwait(false);
            var pb = s.GetPlaybackInfo();
            var tl = s.GetTimelineProperties();
            bool playing = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            bool canSeek = pb?.Controls?.IsPlaybackPositionEnabled ?? true;
            string src = s.SourceAppUserModelId ?? "";
            int bang = src.IndexOf('!');
            if (bang > 0) src = src[..bang];
            src = Path.GetFileNameWithoutExtension(src);
            var snap = new MediaSnapshot(
                src,
                (props?.Title ?? "").Trim(),
                (props?.Artist ?? "").Trim(),
                playing,
                tl?.Position ?? TimeSpan.Zero,
                tl?.StartTime ?? TimeSpan.Zero,
                tl?.EndTime ?? TimeSpan.Zero,
                canSeek);
            lock (SnapshotGate)
            {
                cachedSnapshot = snap;
                cachedSnapshotHint = hintKey;
                cachedSnapshotTick = Environment.TickCount64;
            }
            return snap;
        }
        catch { return null; }
    }

    internal static async Task<(bool ok, string summary)> TrySeekRatioAsync(double ratio, string appHint = null, CancellationToken ct = default)
    {
        if (!double.IsFinite(ratio)) return (false, "invalid ratio");
        ratio = Math.Clamp(ratio, 0.0, 0.995);
        var sw = Stopwatch.StartNew();
        try
        {
            var mgr = await GetManagerAsync(ct).ConfigureAwait(false);
            var s = PickSession(mgr, appHint);
            if (s == null) return (false, "no media session");
            var tl = s.GetTimelineProperties();
            if (tl == null) return (false, "no timeline");
            double durTicks = (double)tl.EndTime.Ticks - (double)tl.StartTime.Ticks;
            if (!double.IsFinite(durTicks) || durTicks < TimeSpan.TicksPerSecond * 2.0) return (false, "no duration");
            long offsetTicks = (long)Math.Round(durTicks * ratio);
            offsetTicks = Math.Clamp(offsetTicks, 0, (long)durTicks);
            TimeSpan target = tl.StartTime + TimeSpan.FromTicks(offsetTicks);
            bool ok = await s.TryChangePlaybackPositionAsync(target.Ticks).AsTask(ct).WaitAsync(SmtcCallTimeout, ct).ConfigureAwait(false);
            InvalidateSnapshotCache();
            Program.Log($"MediaBridge seek ratio={ratio:0.00} -> {FormatTime(target - tl.StartTime)} ok={ok} ({sw.ElapsedMilliseconds} ms)");
            return (ok, ok ? $"Skipped to {FormatTime(target - tl.StartTime)}." : "seek rejected");
        }
        catch (Exception ex)
        {
            Program.Log("MediaBridge seek error: " + ex.Message);
            return (false, ex.Message);
        }
    }

    internal static async Task<(bool ok, string summary)> TrySeekAbsoluteAsync(TimeSpan position, string appHint = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var mgr = await GetManagerAsync(ct).ConfigureAwait(false);
            var s = PickSession(mgr, appHint);
            if (s == null) return (false, "no media session");
            var tl = s.GetTimelineProperties();
            if (tl == null) return (false, "no timeline");
            double minTickD = tl.StartTime.Ticks;
            double durTicks = (double)tl.EndTime.Ticks - minTickD;
            if (!double.IsFinite(durTicks) || durTicks < TimeSpan.TicksPerSecond) return (false, "no duration");
            double maxTickD = Math.Max(minTickD, (double)tl.EndTime.Ticks - TimeSpan.TicksPerSecond);
            double wanted = position.Ticks <= 0 ? minTickD : minTickD + position.Ticks;
            long ticks = (long)Math.Round(Math.Clamp(wanted, minTickD, maxTickD));
            bool ok = await s.TryChangePlaybackPositionAsync(ticks).AsTask(ct).WaitAsync(SmtcCallTimeout, ct).ConfigureAwait(false);
            InvalidateSnapshotCache();
            var actual = TimeSpan.FromTicks((long)Math.Max(0, ticks - minTickD));
            Program.Log($"MediaBridge seek abs -> {FormatTime(actual)} ok={ok} ({sw.ElapsedMilliseconds} ms)");
            return (ok, ok ? $"Skipped to {FormatTime(actual)}." : "seek rejected");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    internal static async Task<(bool ok, string summary)> TrySeekDeltaAsync(TimeSpan delta, string appHint = null, CancellationToken ct = default)
    {
        try
        {
            var mgr = await GetManagerAsync(ct).ConfigureAwait(false);
            var s = PickSession(mgr, appHint);
            if (s == null) return (false, "no media session");
            var tl = s.GetTimelineProperties();
            if (tl == null) return (false, "no timeline");
            double minTickD = tl.StartTime.Ticks;
            double durTicks = (double)tl.EndTime.Ticks - minTickD;
            if (!double.IsFinite(durTicks) || durTicks < TimeSpan.TicksPerSecond) return (false, "no duration");
            double maxTickD = Math.Max(minTickD, (double)tl.EndTime.Ticks - TimeSpan.TicksPerSecond);
            double pos = Math.Clamp((double)tl.Position.Ticks, minTickD, maxTickD);
            double wanted = pos + delta.Ticks;
            long ticks = (long)Math.Round(Math.Clamp(wanted, minTickD, maxTickD));
            bool ok = await s.TryChangePlaybackPositionAsync(ticks).AsTask(ct).WaitAsync(SmtcCallTimeout, ct).ConfigureAwait(false);
            InvalidateSnapshotCache();
            var actual = TimeSpan.FromTicks((long)Math.Max(0, ticks - minTickD));
            Program.Log($"MediaBridge seek delta={delta.TotalSeconds:+0;-0}s -> {FormatTime(actual)} ok={ok}");
            return (ok, ok ? $"Skipped to {FormatTime(actual)}." : "seek rejected");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    internal static async Task<(bool ok, string summary)> TryCommandAsync(string cmd, string appHint = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return (false, "empty command");
        try
        {
            string verb = cmd.Trim().ToLowerInvariant();
            bool explicitPlay = verb is "play" or "resume" or "unpause" or "start";
            var mgr = await GetManagerAsync(ct).ConfigureAwait(false);
            var s = PickSession(mgr, appHint);
            if (s == null)
            {
                // Never hand an explicit play/resume to Brain's blind play/pause fallback:
                // if media is already playing, that toggle would pause it instead.
                if (explicitPlay) return (true, "Media play requested (no SMTC session).");
                return (false, "no media session");
            }
            if (verb is "pause" or "play" or "resume" or "unpause" or "start" or "stop")
            {
                bool wantPlaying = verb is not ("pause" or "stop");
                bool? isPlaying = null;
                try
                {
                    var status = s.GetPlaybackInfo()?.PlaybackStatus;
                    if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) isPlaying = true;
                    else if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused) isPlaying = false;
                }
                catch { }
                if (isPlaying.HasValue && isPlaying.Value == wantPlaying)
                {
                    InvalidateSnapshotCache();
                    return (true, wantPlaying ? "Media already playing." : "Media already paused.");
                }
                bool ok = wantPlaying
                    ? await s.TryPlayAsync().AsTask(ct).WaitAsync(SmtcCallTimeout, ct).ConfigureAwait(false)
                    : await s.TryPauseAsync().AsTask(ct).WaitAsync(SmtcCallTimeout, ct).ConfigureAwait(false);
                // Only fall back to toggle from the opposite KNOWN state, so an explicit play/resume
                // can never toggle a currently playing session into pause (and vice versa).
                if (!ok && isPlaying.HasValue && isPlaying.Value != wantPlaying)
                    ok = await s.TryTogglePlayPauseAsync().AsTask(ct).WaitAsync(SmtcCallTimeout, ct).ConfigureAwait(false);
                if (ok) InvalidateSnapshotCache();
                if (!ok && explicitPlay && !isPlaying.HasValue)
                    return (true, "Media play requested (state unverified).");
                return (ok, ok ? (wantPlaying ? "Media playing." : "Media paused.") : $"media {verb} failed");
            }
            bool skipped = verb switch
            {
                "toggle" or "playpause" or "play/pause" => await s.TryTogglePlayPauseAsync().AsTask(ct).WaitAsync(SmtcCallTimeout, ct).ConfigureAwait(false),
                "next" => await s.TrySkipNextAsync().AsTask(ct).WaitAsync(SmtcCallTimeout, ct).ConfigureAwait(false),
                "prev" or "previous" => await s.TrySkipPreviousAsync().AsTask(ct).WaitAsync(SmtcCallTimeout, ct).ConfigureAwait(false),
                _ => false
            };
            if (skipped) InvalidateSnapshotCache();
            return (skipped, skipped ? $"Media {cmd}." : $"media {cmd} failed");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    static string FormatTime(TimeSpan ts) => ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
}
