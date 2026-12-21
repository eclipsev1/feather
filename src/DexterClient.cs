using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Persistent localhost client for Dexter-1 0.8B ONNX (q8 default) over length-prefixed stdin/stdout.
/// Runs closed-loop pointer control (move/click/double_click/right_click/hold+drag/scroll/hover)
/// with 3x cursor fovea zoom, built-in completion verdict, and instant UserTookControl mouse abort.
/// </summary>
internal static class DexterClient
{
    const int HistoryRows = 60;
    const int UserDriftPx = 18;
    const double StrideSec = 0.200;

    sealed record FrameSample(byte[] Bgra, int W, int H, double T);
    internal sealed record StepResult(
        bool Ok, string Error, float X, float Y, int Px, int Py,
        string Gesture, string Status, float StatusP, string Verdict,
        float[][] Rows, float Ms);

    static readonly SemaphoreSlim Gate = new(1, 1);
    static readonly object ProcLock = new();
    static Process proc;
    static Stream stdin;
    static StreamReader stdout;
    static bool disabledByConfig;
    static bool startFailed;
    static long lastStartFailTick;
    static string resolvedPython;
    static string resolvedScript;
    static string resolvedModel;
    static string resolvedVariant;

    static void ResolvePaths()
    {
        if (resolvedScript != null) return;
        string envEnabled = Environment.GetEnvironmentVariable("FEATHER_DEXTER");
        if (envEnabled == "0" || string.Equals(envEnabled, "false", StringComparison.OrdinalIgnoreCase))
        {
            disabledByConfig = true;
            resolvedScript = "";
            return;
        }
        resolvedVariant = (Environment.GetEnvironmentVariable("FEATHER_DEXTER_VARIANT") ?? "q8").Trim().ToLowerInvariant();
        if (resolvedVariant != "fp16") resolvedVariant = "q8";

        string envScript = Environment.GetEnvironmentVariable("FEATHER_DEXTER_SCRIPT");
        string envPy = Environment.GetEnvironmentVariable("FEATHER_DEXTER_PYTHON");
        string envModel = Environment.GetEnvironmentVariable("FEATHER_DEXTER_MODEL");

        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 7 && !string.IsNullOrEmpty(dir); i++)
        {
            foreach (string rel in new[] { Path.Combine("scripts", "dexter"), Path.Combine("bench", "dexter") })
            {
                string candidate = Path.Combine(dir, rel);
                if (Directory.Exists(candidate))
                {
                    resolvedScript = envScript ?? Path.Combine(candidate, "dexter_host.py");
                    resolvedPython = envPy ?? Path.Combine(candidate, ".venv", "Scripts", "python.exe");
                    resolvedModel = envModel ?? Path.Combine(candidate, "model");
                    return;
                }
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        resolvedScript = envScript ?? "";
        resolvedPython = envPy ?? "";
        resolvedModel = envModel ?? "";
    }

    internal static bool IsAvailable
    {
        get
        {
            ResolvePaths();
            if (disabledByConfig) return false;
            if (startFailed && Environment.TickCount64 - lastStartFailTick < 30_000) return false;
            if (string.IsNullOrEmpty(resolvedScript) || !File.Exists(resolvedScript)) return false;
            if (string.IsNullOrEmpty(resolvedPython) || !File.Exists(resolvedPython)) return false;
            if (string.IsNullOrEmpty(resolvedModel) || !File.Exists(Path.Combine(resolvedModel, "onnx", $"step_{resolvedVariant}.onnx"))) return false;
            return true;
        }
    }

    static bool EnsureStartedLocked()
    {
        if (proc != null && !proc.HasExited) return true;
        KillLocked();
        if (!IsAvailable) return false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = resolvedPython,
                Arguments = $"\"{resolvedScript}\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.Environment["FEATHER_DEXTER_MODEL"] = resolvedModel;
            psi.Environment["FEATHER_DEXTER_VARIANT"] = resolvedVariant;
            psi.Environment["PYTHONUNBUFFERED"] = "1";
            var p = Process.Start(psi);
            if (p == null) { MarkStartFail("Process.Start returned null"); return false; }
            JobObject.Assign(p);
            p.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    Program.Log("[dexter] " + e.Data);
            };
            p.BeginErrorReadLine();
            proc = p;
            stdin = p.StandardInput.BaseStream;
            stdout = p.StandardOutput;
            startFailed = false;
            return true;
        }
        catch (Exception ex)
        {
            MarkStartFail(ex.Message);
            return false;
        }
    }

    static void MarkStartFail(string err)
    {
        startFailed = true;
        lastStartFailTick = Environment.TickCount64;
        Program.Log("Dexter start failed: " + err);
    }

    static void KillLocked()
    {
        try { stdin?.Dispose(); } catch { }
        try { stdout?.Dispose(); } catch { }
        try
        {
            if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { }
        try { proc?.Dispose(); } catch { }
        proc = null;
        stdin = null;
        stdout = null;
    }

    internal static void Shutdown()
    {
        lock (ProcLock)
        {
            try
            {
                if (proc != null && !proc.HasExited && stdin != null)
                {
                    byte[] hdr = Encoding.UTF8.GetBytes("{\"cmd\":\"quit\"}");
                    byte[] len = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(len, (uint)hdr.Length);
                    stdin.Write(len);
                    stdin.Write(hdr);
                    stdin.Flush();
                    proc.WaitForExit(1000);
                }
            }
            catch { }
            KillLocked();
        }
    }

    internal static async Task<(bool ok, string detail)> PrewarmAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return (false, "unavailable");
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string line = await Task.Run(() => SendRaw("{\"cmd\":\"ping\"}", null, null), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line)) return (false, "no reply");
            using var doc = JsonDocument.Parse(line);
            bool ok = doc.RootElement.TryGetProperty("ok", out var v) && v.GetBoolean();
            string info = ok
                ? $"{doc.RootElement.GetProperty("variant").GetString()} loaded in {doc.RootElement.GetProperty("load_ms").GetDouble():0} ms"
                : (doc.RootElement.TryGetProperty("error", out var err) ? err.GetString() : "error");
            Program.Log("Dexter prewarm: " + info);
            return (ok, info);
        }
        catch (Exception ex)
        {
            Program.Log("Dexter prewarm failed: " + ex.Message);
            return (false, ex.Message);
        }
        finally { Gate.Release(); }
    }

    static string SendRaw(string headerJson, byte[] f0, byte[] f1)
    {
        lock (ProcLock)
        {
            if (!EnsureStartedLocked()) return null;
            byte[] hdr = Encoding.UTF8.GetBytes(headerJson);
            byte[] len = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(len, (uint)hdr.Length);
            try
            {
                stdin.Write(len);
                stdin.Write(hdr);
                if (f0 is { Length: > 0 }) stdin.Write(f0);
                if (f1 is { Length: > 0 }) stdin.Write(f1);
                stdin.Flush();
                string reply = stdout.ReadLine();
                if (reply == null) { KillLocked(); }
                return reply;
            }
            catch (Exception ex)
            {
                Program.Log("Dexter IPC error: " + ex.Message);
                KillLocked();
                return null;
            }
        }
    }

    internal static async Task<StepResult> StepAsync(
        string task, int w, int h, byte[] f0Bgra, byte[] f1Bgra,
        float[][] states, double[] times, CancellationToken ct)
    {
        if (!IsAvailable) return new StepResult(false, "unavailable", 0, 0, 0, 0, "", "", 0, null, null, 0);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string hdr = JsonSerializer.Serialize(new
            {
                cmd = "step",
                task,
                w,
                h,
                f0 = f0Bgra.Length,
                f1 = f1Bgra.Length,
                states,
                times,
            });
            string line = await Task.Run(() => SendRaw(hdr, f0Bgra, f1Bgra), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
                return new StepResult(false, "no reply", 0, 0, 0, 0, "", "", 0, null, null, 0);
            return ParseStep(line);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new StepResult(false, ex.Message, 0, 0, 0, 0, "", "", 0, null, null, 0);
        }
        finally { Gate.Release(); }
    }

    static StepResult ParseStep(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!r.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            return new StepResult(false, r.TryGetProperty("error", out var e) ? e.GetString() : "step failed",
                0, 0, 0, 0, "", "", 0, null, null, 0);
        var rowsList = new List<float[]>(4);
        if (r.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rowsEl.EnumerateArray())
            {
                var arr = new float[5];
                int i = 0;
                foreach (var v in row.EnumerateArray()) if (i < 5) arr[i++] = v.GetSingle();
                rowsList.Add(arr);
            }
        }
        return new StepResult(
            true,
            null,
            r.GetProperty("x").GetSingle(),
            r.GetProperty("y").GetSingle(),
            (int)Math.Round(r.GetProperty("px").GetDouble()),
            (int)Math.Round(r.GetProperty("py").GetDouble()),
            r.GetProperty("gesture").GetString() ?? "move",
            r.GetProperty("status").GetString() ?? "in_progress",
            r.GetProperty("status_p").GetSingle(),
            r.TryGetProperty("verdict", out var vd) && vd.ValueKind == JsonValueKind.String ? vd.GetString() : null,
            rowsList.ToArray(),
            r.GetProperty("ms").GetSingle());
    }

    internal static byte[] ExtractBgra(Bitmap src, out int w, out int h)
    {
        w = src.Width;
        h = src.Height;
        Bitmap owned = null;
        Bitmap target = src;
        if (src.PixelFormat != PixelFormat.Format32bppArgb)
        {
            owned = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(owned);
            g.DrawImage(src, 0, 0, w, h);
            target = owned;
        }
        try
        {
            var data = new byte[w * h * 4];
            var bd = target.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                if (bd.Stride == w * 4)
                    Marshal.Copy(bd.Scan0, data, 0, data.Length);
                else
                {
                    for (int y = 0; y < h; y++)
                        Marshal.Copy(IntPtr.Add(bd.Scan0, y * bd.Stride), data, y * w * 4, w * 4);
                }
            }
            finally { target.UnlockBits(bd); }
            return data;
        }
        finally { owned?.Dispose(); }
    }

    /// <summary>
    /// Closed-loop pointer execution on the real desktop.
    /// mode: "click" | "double_click" | "right_click" | "drag" | "scroll" | "hover"
    /// </summary>
    internal static async Task<(bool ok, string how)> ExecuteAsync(
        string task, string mode, Bitmap initialShot, bool fast, CancellationToken ct)
    {
        if (!IsAvailable || Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null)
            return (false, "unavailable");

        var vs = Actions.VirtualScreen;
        if (vs.Width <= 0 || vs.Height <= 0) return (false, "bad screen bounds");

        var sw = Stopwatch.StartNew();
        var states = new float[HistoryRows][];
        var times = new double[HistoryRows];
        var startCur = Actions.Cursor();
        float curNx = Norm(startCur.X, vs.Left, vs.Width);
        float curNy = Norm(startCur.Y, vs.Top, vs.Height);
        for (int i = 0; i < HistoryRows; i++)
        {
            states[i] = new[] { curNx, curNy, 0f, 0f, 0f };
            times[i] = i / 30.0;
        }
        double simT = times[^1];

        var frameRing = new List<FrameSample>(16);
        int w0, h0;
        byte[] bgra0 = ExtractBgra(initialShot, out w0, out h0);
        frameRing.Add(new FrameSample(bgra0, w0, h0, simT));

        int lastPlacedX = startCur.X;
        int lastPlacedY = startCur.Y;
        bool leftHeld = false;
        bool rightHeld = false;
        bool isClickMode = mode is "click" or "double_click" or "right_click";
        bool isDragMode = mode == "drag";
        bool isScrollMode = mode == "scroll";
        int maxSteps = isDragMode ? 18 : (isScrollMode ? 10 : (mode == "hover" ? 6 : 10));
        bool didAct = false;
        int idleAfterAct = 0;
        int stuckMoves = 0;
        int anchorX = -1, anchorY = -1;
        int lastSx = startCur.X, lastSy = startCur.Y;

        FeatherCursor.Pulse(mode == "drag" ? "Dragging" : (mode == "scroll" ? "Scrolling" : "Dexter"), 1500, fast);

        try
        {
            for (int stepIdx = 0; stepIdx < maxSteps; stepIdx++)
            {
                ct.ThrowIfCancellationRequested();
                if (UserMovedMouse(lastPlacedX, lastPlacedY))
                    return (false, "user took control");

                FrameSample newest = frameRing[^1];
                FrameSample earlier = PickEarlierFrame(frameRing, newest.T - StrideSec);
                var res = await StepAsync(task, newest.W, newest.H, earlier.Bgra, newest.Bgra, states, times, ct).ConfigureAwait(false);
                if (!res.Ok) return (false, "dexter error: " + res.Error);

                int sx = vs.Left + (int)Math.Round(res.X * Math.Max(1, vs.Width - 1));
                int sy = vs.Top + (int)Math.Round(res.Y * Math.Max(1, vs.Height - 1));
                lastSx = sx;
                lastSy = sy;

                Program.Log($"dexter step {stepIdx} [{mode}] ({res.Ms:0}ms): ({sx},{sy}) g={res.Gesture} st={res.Status}({res.StatusP:0.00}) v={res.Verdict ?? "-"}");

                if (res.Verdict == "impossible")
                    return (false, "impossible");

                bool hitsOrb = Overlay.I != null && Overlay.I.Visible && Overlay.I.Widget != null &&
                               Overlay.I.Widget.Visible && Overlay.I.Widget.Bounds.Contains(sx, sy);
                if (hitsOrb && res.Gesture != "move")
                    return (false, "avoided feather orb");

                // Hover-only mode: glide cursor, never press mouse buttons.
                if (mode == "hover")
                {
                    if (UserMovedMouse(lastPlacedX, lastPlacedY)) return (false, "user took control");
                    Actions.MouseMove(sx, sy);
                    lastPlacedX = sx;
                    lastPlacedY = sy;
                    FeatherCursor.Pulse("Here", 1200, fast);
                    PushState(states, times, ref simT, res.X, res.Y, 0, 0, 0);
                    if (res.Verdict == "complete" || stepIdx >= 2)
                        return (true, $"dexter hover ({sx},{sy})");
                }
                else
                {
                    bool gestureMutated = false;
                    foreach (var row in res.Rows)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (UserMovedMouse(lastPlacedX, lastPlacedY))
                            return (false, "user took control");

                        int rx = vs.Left + (int)Math.Round(Math.Clamp(row[0], 0f, 1f) * Math.Max(1, vs.Width - 1));
                        int ry = vs.Top + (int)Math.Round(Math.Clamp(row[1], 0f, 1f) * Math.Max(1, vs.Height - 1));
                        bool wantLeft = row[2] > 0.5f;
                        bool wantRight = row[3] > 0.5f;
                        float scroll = row[4];

                        Actions.MouseMove(rx, ry);
                        lastPlacedX = rx;
                        lastPlacedY = ry;

                        if (wantLeft && !leftHeld) { Actions.MouseButton(false, true); leftHeld = true; gestureMutated = true; }
                        if (!wantLeft && leftHeld) { Actions.MouseButton(false, false); leftHeld = false; }
                        if (wantRight && !rightHeld) { Actions.MouseButton(true, true); rightHeld = true; gestureMutated = true; }
                        if (!wantRight && rightHeld) { Actions.MouseButton(true, false); rightHeld = false; }
                        if (Math.Abs(scroll) >= 0.5f) { Actions.Scroll((int)Math.Round(scroll * 120f), ct); gestureMutated = true; }

                        PushState(states, times, ref simT, row[0], row[1], leftHeld ? 1f : 0f, rightHeld ? 1f : 0f, scroll);
                        if (res.Rows.Length > 1)
                            await Task.Delay(fast ? 16 : 28, ct).ConfigureAwait(false);
                    }
                    didAct |= gestureMutated;

                    if (res.Gesture is "click" or "double_click" or "right_click")
                    {
                        stuckMoves = 0;
                        Overlay.I?.Annotate(sx, sy);
                        FeatherCursor.Pulse($"Dexter {res.Gesture}", 900, fast);
                        if (isClickMode)
                            return (true, $"dexter {res.Gesture} ({sx},{sy}) {sw.ElapsedMilliseconds}ms");
                        idleAfterAct = 0;
                    }
                    else if (res.Gesture == "move" && !leftHeld && !gestureMutated)
                    {
                        if (didAct)
                        {
                            idleAfterAct++;
                            if (isDragMode && idleAfterAct >= 2)
                                return (true, $"dexter drag ({sx},{sy}) {sw.ElapsedMilliseconds}ms");
                            if (isScrollMode && idleAfterAct >= 2)
                                return (true, $"dexter scroll {sw.ElapsedMilliseconds}ms");
                        }
                        else
                        {
                            if (anchorX < 0 || Math.Abs(sx - anchorX) > 14 || Math.Abs(sy - anchorY) > 14)
                            {
                                anchorX = sx; anchorY = sy; stuckMoves = 1;
                            }
                            else if (++stuckMoves >= 3)
                            {
                                return (false, $"dexter stuck at ({sx},{sy})");
                            }
                        }
                    }
                    else
                    {
                        stuckMoves = 0;
                        idleAfterAct = 0;
                    }
                }

                if (res.Verdict == "complete")
                {
                    Overlay.I?.Annotate(sx, sy);
                    return (didAct || mode == "hover", $"dexter complete ({sx},{sy}) {sw.ElapsedMilliseconds}ms");
                }

                // Capture a fresh frame for the next closed-loop step.
                await Task.Delay(fast ? 20 : 40, ct).ConfigureAwait(false);
                using Bitmap nextShot = Actions.CaptureScreen();
                byte[] nextBgra = ExtractBgra(nextShot, out int nw, out int nh);
                frameRing.Add(new FrameSample(nextBgra, nw, nh, simT));
                while (frameRing.Count > 12) frameRing.RemoveAt(0);
            }

            if (didAct)
                return (true, $"dexter {mode} ({lastSx},{lastSy}) {sw.ElapsedMilliseconds}ms");
            return (false, "dexter timeout without action");
        }
        finally
        {
            if (leftHeld) { try { Actions.MouseButton(false, false); } catch { } }
            if (rightHeld) { try { Actions.MouseButton(true, false); } catch { } }
        }
    }

    static bool UserMovedMouse(int expectedX, int expectedY)
    {
        var cur = Actions.Cursor();
        return Math.Abs(cur.X - expectedX) > UserDriftPx || Math.Abs(cur.Y - expectedY) > UserDriftPx;
    }

    static float Norm(int p, int origin, int size) =>
        Math.Clamp((p - origin) / (float)Math.Max(1, size), 0f, 1f);

    static FrameSample PickEarlierFrame(List<FrameSample> ring, double targetT)
    {
        FrameSample best = ring[0];
        for (int i = 0; i < ring.Count; i++)
        {
            if (ring[i].T <= targetT + 0.001) best = ring[i];
        }
        return best;
    }

    static void PushState(float[][] states, double[] times, ref double simT, float x, float y, float l, float r, float s)
    {
        Array.Copy(states, 1, states, 0, states.Length - 1);
        Array.Copy(times, 1, times, 0, times.Length - 1);
        simT += 1.0 / 30.0;
        states[^1] = new[] { Math.Clamp(x, 0f, 1f), Math.Clamp(y, 0f, 1f), l, r, s };
        times[^1] = simT;
    }
}
