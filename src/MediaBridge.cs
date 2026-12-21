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
    static GlobalSystemMediaTransportControlsSessionManager manager;
    static long initFailUntil;

    static async Task<GlobalSystemMediaTransportControlsSessionManager> GetManagerAsync(CancellationToken ct = default)
    {
        if (manager != null) return manager;
        if (Environment.TickCount64 < Interlocked.Read(ref initFailUntil)) return null;
        await MgrGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (manager != null) return manager;
            if (Environment.TickCount64 < Interlocked.Read(ref initFailUntil)) return null;
            manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(ct).ConfigureAwait(false);
            return manager;
        }
        catch (Exception ex)
        {
            Program.Log("MediaBridge init failed: " + ex.Message);
            Interlocked.Exchange(ref initFailUntil, Environment.TickCount64 + 30_000);
            return null;
        }
        finally { MgrGate.Release(); }
    }

    static GlobalSystemMediaTransportControlsSession PickSession(GlobalSystemMediaTransportControlsSessionManager mgr, string appHint = null)
    {
        if (mgr == null) return null;
        if (!string.IsNullOrWhiteSpace(appHint))
        {
            string q = appHint.Trim().ToLowerInvariant();
            try
            {
                foreach (var s in mgr.GetSessions())
                {
                    string id = (s.SourceAppUserModelId ?? "").ToLowerInvariant();
                    if (id.Contains(q)) return s;
                }
            }
            catch { }
        }
        try
        {
            var cur = mgr.GetCurrentSession();
            if (cur != null) return cur;
            var all = mgr.GetSessions();
            return all.Count > 0 ? all[0] : null;
        }
        catch { return null; }
    }

    internal static async Task<MediaSnapshot> GetSnapshotAsync(string appHint = null, CancellationToken ct = default)
    {
        try
        {
            var mgr = await GetManagerAsync(ct).ConfigureAwait(false);
            var s = PickSession(mgr, appHint);
            if (s == null) return null;
            var props = await s.TryGetMediaPropertiesAsync().AsTask(ct).ConfigureAwait(false);
            var pb = s.GetPlaybackInfo();
            var tl = s.GetTimelineProperties();
            bool playing = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            bool canSeek = pb?.Controls?.IsPlaybackPositionEnabled ?? true;
            string src = s.SourceAppUserModelId ?? "";
            int bang = src.IndexOf('!');
            if (bang > 0) src = src[..bang];
            src = Path.GetFileNameWithoutExtension(src);
            return new MediaSnapshot(
                src,
                (props?.Title ?? "").Trim(),
                (props?.Artist ?? "").Trim(),
                playing,
                tl?.Position ?? TimeSpan.Zero,
                tl?.StartTime ?? TimeSpan.Zero,
                tl?.EndTime ?? TimeSpan.Zero,
                canSeek);
        }
        catch { return null; }
    }

    internal static async Task<(bool ok, string summary)> TrySeekRatioAsync(double ratio, string appHint = null, CancellationToken ct = default)
    {
        ratio = Math.Clamp(ratio, 0.0, 0.995);
        var sw = Stopwatch.StartNew();
        try
        {
            var mgr = await GetManagerAsync(ct).ConfigureAwait(false);
            var s = PickSession(mgr, appHint);
            if (s == null) return (false, "no media session");
            var tl = s.GetTimelineProperties();
            if (tl == null) return (false, "no timeline");
            TimeSpan dur = tl.EndTime - tl.StartTime;
            if (dur.TotalSeconds < 2) return (false, "no duration");
            TimeSpan target = tl.StartTime + TimeSpan.FromTicks((long)(dur.Ticks * ratio));
            bool ok = await s.TryChangePlaybackPositionAsync(target.Ticks).AsTask(ct).ConfigureAwait(false);
            Program.Log($"MediaBridge seek ratio={ratio:0.00} -> {target:mm\\:ss} ok={ok} ({sw.ElapsedMilliseconds} ms)");
            return (ok, ok ? $"Skipped to {FormatTime(target)}." : "seek rejected");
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
            if (tl == null || tl.EndTime <= tl.StartTime) return (false, "no duration");
            long ticks = Math.Clamp(tl.StartTime.Ticks + position.Ticks, tl.StartTime.Ticks, tl.EndTime.Ticks - TimeSpan.TicksPerSecond);
            bool ok = await s.TryChangePlaybackPositionAsync(ticks).AsTask(ct).ConfigureAwait(false);
            var actual = TimeSpan.FromTicks(ticks - tl.StartTime.Ticks);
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
            if (tl == null || tl.EndTime <= tl.StartTime) return (false, "no duration");
            long ticks = Math.Clamp(tl.Position.Ticks + delta.Ticks, tl.StartTime.Ticks, tl.EndTime.Ticks - TimeSpan.TicksPerSecond);
            bool ok = await s.TryChangePlaybackPositionAsync(ticks).AsTask(ct).ConfigureAwait(false);
            var actual = TimeSpan.FromTicks(ticks - tl.StartTime.Ticks);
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
        try
        {
            var mgr = await GetManagerAsync(ct).ConfigureAwait(false);
            var s = PickSession(mgr, appHint);
            if (s == null) return (false, "no media session");
            bool ok = cmd.ToLowerInvariant() switch
            {
                "pause" => await s.TryPauseAsync().AsTask(ct).ConfigureAwait(false),
                "play" or "resume" => await s.TryPlayAsync().AsTask(ct).ConfigureAwait(false),
                "toggle" or "playpause" => await s.TryTogglePlayPauseAsync().AsTask(ct).ConfigureAwait(false),
                "next" => await s.TrySkipNextAsync().AsTask(ct).ConfigureAwait(false),
                "prev" or "previous" => await s.TrySkipPreviousAsync().AsTask(ct).ConfigureAwait(false),
                _ => false
            };
            return (ok, ok ? $"Media {cmd}." : $"media {cmd} failed");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    static string FormatTime(TimeSpan ts) => ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
}
