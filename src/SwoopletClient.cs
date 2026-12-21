using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Optional local GPU vision + fast UIA action-routing client powered by kareemgameel/Swooplet-Omni-2B
/// (LFM Open License v1.0 model weights only — zero code from the PolyForm app repo).
/// Runs via llama-server.exe CUDA on port 8091 (~3.0 GB VRAM in Q8_0, ~2.4 s load, ~44-83 ms UIA list route,
/// ~214-314 ms cold screenshot grounding, ~125 ms 30%x30% close-up crop).
/// Strictly opt-in (FEATHER_SWOOPLET=1 or config.json EnableSwooplet=true).
/// </summary>
internal static class SwoopletClient
{
    internal sealed record ListDecision(string Kind, int Index = -1, string Arg = "", int Count = 1);

    const string Head = "<|im_start|>system\nYou control the computer. Answer only with actions.<|im_end|>\n<|im_start|>user\n";
    const string Said = "The person said:";
    const string Answer = "<|im_end|>\n<|im_start|>assistant\n<think></think>";

    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(25) };
    static readonly object ProcGate = new();
    static readonly SemaphoreSlim SlotGate = new(1, 1);

    static Process serverProc;
    static readonly Queue<string> StderrTail = new();
    static string mediaMarker = "<__media__>";
    static string lastPrefillList = "";
    static byte[] lastWarmSig;
    static long lastWarmTick;
    static int prewarmInflight;
    static long suspendPrewarmUntilTick;

    internal static void SuspendPrewarm(int ms)
    {
        long until = Environment.TickCount64 + Math.Clamp(ms, 200, 10_000);
        long prev = Interlocked.Read(ref suspendPrewarmUntilTick);
        if (until > prev) Interlocked.Exchange(ref suspendPrewarmUntilTick, until);
    }

    static bool IsPrewarmSuspended => Environment.TickCount64 < Interlocked.Read(ref suspendPrewarmUntilTick);
    static long lastUseTick;
    static long idleTimerActive;

    static readonly Regex CoordRx = new(@"^\s*(?:click|double|right|show)\s+(\d{1,3})\s+(\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex IdxRx = new(@"^\s*(click|double|right|show)\s+(\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ScrollRx = new(@"^\s*scroll\s+(up|down|top|bottom)(?:\s+(\d{1,2}))?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex KeyRx = new(@"^\s*key\s+([a-z0-9_+]+)(?:\s+(\d{1,2}))?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static string RootDir => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));

    static string ServerPath => FirstExisting(
        Environment.GetEnvironmentVariable("FEATHER_LLAMA_SERVER"),
        Path.Combine(RootDir, "models", "llama-cpp", "llama-server.exe"),
        Path.Combine(AppContext.BaseDirectory, "models", "llama-cpp", "llama-server.exe"));

    static string ModelPath => FirstExisting(
        Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_MODEL"),
        Path.Combine(RootDir, "models", "swooplet-omni-2b", "Swooplet-Omni-2B.Q8_0.gguf"),
        Path.Combine(RootDir, "models", "swooplet-omni-2b", "Swooplet-Omni-2B.Q4_K_M.gguf"));

    static string MmprojPath => FirstExisting(
        Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_MMPROJ"),
        Path.Combine(RootDir, "models", "swooplet-omni-2b", "Swooplet-Omni-2B.mmproj-Q8_0.gguf"),
        Path.Combine(RootDir, "models", "swooplet-omni-2b", "Swooplet-Omni-2B.mmproj-Q4_K_M.gguf"));

    static int Port => int.TryParse(Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_PORT"), out int p) && p > 1024 ? p : 8091;
    static string BaseUrl => $"http://127.0.0.1:{Port}";
    static int IdleUnloadMs => int.TryParse(Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_IDLE_MS"), out int ms) && ms >= 15_000 ? ms : 300_000;

    internal static bool Enabled => Environment.GetEnvironmentVariable("FEATHER_SWOOPLET") == "1";
    internal static bool EagerPrewarmEnabled => Enabled && Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_WARM") == "1";
    internal static bool RouteEnabled => Enabled && Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_ROUTE") == "1";
    internal static bool CloseupEnabled => Enabled && Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_CLOSEUP") == "1";
    internal static bool SwoopletOnly => Enabled && Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_ONLY") == "1";

    internal static bool IsAvailable => Enabled && File.Exists(ServerPath) && File.Exists(ModelPath) && File.Exists(MmprojPath);

    internal static bool IsRunning
    {
        get { lock (ProcGate) return serverProc != null && !serverProc.HasExited; }
    }

    static string FirstExisting(params string[] paths)
    {
        foreach (var p in paths)
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) return p;
        return "";
    }

    internal static (int x, int y)? ParseNormalizedPoint(string raw, int left, int top, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(raw) || width <= 0 || height <= 0) return null;
        var m = CoordRx.Match(raw);
        if (!m.Success) return null;
        int nx = int.Parse(m.Groups[1].Value);
        int ny = int.Parse(m.Groups[2].Value);
        if (nx < 0 || ny < 0 || nx > 999 || ny > 999) return null;
        return (left + (int)Math.Round((nx + 0.5) * width / 1000.0), top + (int)Math.Round((ny + 0.5) * height / 1000.0));
    }

    internal static ListDecision ParseListAction(string raw, int elementCount)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith("look", StringComparison.OrdinalIgnoreCase)) return new ListDecision("look");
        if (s.StartsWith("wait", StringComparison.OrdinalIgnoreCase)) return new ListDecision("wait");
        if (s.StartsWith("write", StringComparison.OrdinalIgnoreCase)) return new ListDecision("write");
        if (s.StartsWith("tell", StringComparison.OrdinalIgnoreCase)) return new ListDecision("tell");
        if (s.StartsWith("window", StringComparison.OrdinalIgnoreCase)) return null;

        var mi = IdxRx.Match(s);
        if (mi.Success && int.TryParse(mi.Groups[2].Value, out int oneBased))
        {
            int idx = oneBased - 1;
            if (idx < 0 || idx >= elementCount) return null;
            return new ListDecision(mi.Groups[1].Value.ToLowerInvariant(), Index: idx);
        }

        var ms = ScrollRx.Match(s);
        if (ms.Success)
        {
            string dir = ms.Groups[1].Value.ToLowerInvariant();
            if (dir is "top" or "bottom") return null;
            int cnt = ms.Groups[2].Success && int.TryParse(ms.Groups[2].Value, out int c) ? Math.Clamp(c, 1, 8) : 1;
            return new ListDecision("scroll", Arg: dir, Count: cnt);
        }

        var mk = KeyRx.Match(s);
        if (mk.Success)
        {
            string k = mk.Groups[1].Value.ToLowerInvariant();
            k = k switch
            {
                "save" => "ctrl+s",
                "copy" => "ctrl+c",
                "paste" => "ctrl+v",
                "selectall" => "ctrl+a",
                "newtab" => "ctrl+t",
                "refresh" or "reload" => "ctrl+r",
                "undo" => "", // Handled safely by ActionJournal in Brain.cs.
                "delete" or "backspace" or "close" => "",
                _ => k
            };
            if (k is "left" or "right" or "up" or "down" or "pageup" or "pagedown" or "home" or "end" or
                "ctrl+s" or "ctrl+a" or "ctrl+t" or "ctrl+r" or "ctrl+l" or "ctrl+c" or "ctrl+f" or "f11" or "escape" or "esc")
            {
                int cnt = mk.Groups[2].Success && int.TryParse(mk.Groups[2].Value, out int kc) ? Math.Clamp(kc, 1, 5) : 1;
                return new ListDecision("key", Arg: k == "escape" ? "esc" : k, Count: cnt);
            }
        }
        return null;
    }

    internal static string FormatUiaList(IReadOnlyList<UiaBridge.ElementInfo> elements)
    {
        if (elements == null || elements.Count == 0) return "";
        var sb = new StringBuilder();
        int n = Math.Min(elements.Count, 40);
        for (int i = 0; i < n; i++)
        {
            var el = elements[i];
            string role = (el.Type ?? "button").ToLowerInvariant() switch
            {
                "edit" or "combobox" or "document" => "field",
                "checkbox" => "checkbox",
                "slider" => "slider",
                "tabitem" => "tab",
                "hyperlink" => "link",
                "menuitem" => "menu",
                _ => "button"
            };
            string name = (el.Name ?? "").Replace('<', '(').Replace('\n', ' ').Replace('\r', ' ').Trim();
            if (name.Length > 48) name = name[..48];
            sb.Append((i + 1).ToString("D3")).Append(' ').Append(role).Append(' ').Append(name).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    static byte[] EncodeResizedPng(Bitmap src, int blocks, double grow = 1.0)
    {
        int w = src.Width, h = src.Height;
        // Exact 1:1 fast path when the crop already aligns to 32px patch grid (zero resampling or aspect drift).
        if (w % 32 == 0 && h % 32 == 0 && (w / 32) * (h / 32) <= blocks && (w / 32) * (h / 32) >= 64)
        {
            using var exactMs = new MemoryStream();
            src.Save(exactMs, ImageFormat.Png);
            return exactMs.ToArray();
        }
        double s = Math.Min(grow, Math.Sqrt(blocks * 1024.0 / Math.Max(1, w * h)));
        int W = Math.Max(2, (int)Math.Round(w * s / 32.0));
        int H = Math.Max(2, (int)Math.Round(h * s / 32.0));
        while (W * H > blocks)
        {
            if (W / (double)H > w / (double)h) W--; else H--;
            if (W < 2) { W = 2; break; }
            if (H < 2) { H = 2; break; }
        }
        while (W * H < 64) { W++; H++; }
        int tw = W * 32, th = H * 32;
        using var resized = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(resized))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(src, 0, 0, tw, th);
        }
        using var ms = new MemoryStream();
        resized.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    static async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        if (!IsAvailable) return false;
        if (IsRunning) { lastUseTick = Environment.TickCount64; return true; }
        // Evict Ollama + Echo before launching Swooplet so nothing collides on VRAM.
        if (Model.Online && Environment.GetEnvironmentVariable("FEATHER_PREWARM_OLLAMA") != "1")
        {
            try { await Model.UnloadVisionAsync(ct).ConfigureAwait(false); } catch { }
        }
        if (EchoVisionClient.IsRunning) EchoVisionClient.Shutdown();
        lock (ProcGate)
        {
            if (serverProc != null && !serverProc.HasExited) { lastUseTick = Environment.TickCount64; return true; }
            try
            {
                var psi = new ProcessStartInfo(ServerPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(ServerPath) ?? AppContext.BaseDirectory,
                };
                string imgTokMax = int.TryParse(Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_IMG_TOKENS"), out int it) && it >= 128 && it <= 1024
                    ? it.ToString() : "384";
                foreach (var a in new[]
                {
                    "-m", ModelPath, "-mm", MmprojPath,
                    "-ngl", "99", "-fa", "on", "-ctk", "q8_0", "-ctv", "q8_0",
                    "-c", "2048", "-np", "1", "-b", "2048", "-ub", "512", "-t", "4",
                    "--image-max-tokens", imgTokMax,
                    "--host", "127.0.0.1", "--port", Port.ToString()
                }) psi.ArgumentList.Add(a);
                var p = Process.Start(psi);
                if (p == null) return false;
                JobObject.Assign(p);
                p.OutputDataReceived += (_, _) => { };
                p.ErrorDataReceived += (_, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    lock (StderrTail)
                    {
                        StderrTail.Enqueue(e.Data);
                        while (StderrTail.Count > 40) StderrTail.Dequeue();
                    }
                };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                serverProc = p;
                lastUseTick = Environment.TickCount64;
                StartIdleWatcher();
                Program.Log($"SwoopletClient starting llama-server pid={p.Id} port={Port} model={Path.GetFileName(ModelPath)}");
            }
            catch (Exception ex)
            {
                Program.Log("SwoopletClient start failed: " + ex.Message);
                return false;
            }
        }
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 20_000)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsRunning) return false;
            try
            {
                using var r = await Http.GetAsync(BaseUrl + "/health", ct).ConfigureAwait(false);
                if (r.IsSuccessStatusCode)
                {
                    try
                    {
                        string props = await Http.GetStringAsync(BaseUrl + "/props", ct).ConfigureAwait(false);
                        using var doc = JsonDocument.Parse(props);
                        if (doc.RootElement.TryGetProperty("media_marker", out var mm))
                            mediaMarker = mm.GetString() ?? mediaMarker;
                    }
                    catch { }
                    lastUseTick = Environment.TickCount64;
                    Program.Log($"SwoopletClient ready in {sw.ElapsedMilliseconds}ms");
                    return true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        Program.Log("SwoopletClient health timeout" + DumpStderrTail());
        Shutdown();
        return false;
    }

    static string DumpStderrTail()
    {
        lock (StderrTail) return StderrTail.Count == 0 ? "" : " | stderr=" + string.Join(" || ", StderrTail.TakeLast(4));
    }

    static int QueryFreeVramMiB()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.free --format=csv,noheader,nounits")
            {
                UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
            });
            if (p == null) return -1;
            string line = p.StandardOutput.ReadLine();
            p.WaitForExit(1000);
            return int.TryParse(line?.Trim(), out int mb) ? mb : -1;
        }
        catch { return -1; }
    }

    static void StartIdleWatcher()
    {
        if (Interlocked.Exchange(ref idleTimerActive, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (IsRunning)
                {
                    await Task.Delay(20_000).ConfigureAwait(false);
                    long idleMs = Environment.TickCount64 - Interlocked.Read(ref lastUseTick);
                    if (!IsRunning || idleMs <= IdleUnloadMs) continue;
                    // Keep Swooplet warm for up to 20 min when GPU has >= 3 GiB free (avoids 3.6 s cold reload).
                    if (idleMs < 1_200_000 && QueryFreeVramMiB() >= 3000) continue;
                    Program.Log($"SwoopletClient idle unload after {idleMs / 1000}s (freeing ~3 GB VRAM)");
                    Shutdown();
                    break;
                }
            }
            finally { Interlocked.Exchange(ref idleTimerActive, 0); }
        });
    }

    /// <summary>Continuous local-eyes pre-warm: keeps Swooplet's KV cache warm on the newest changed desktop UIA list.</summary>
    internal static void PrewarmUiaList(IReadOnlyList<UiaBridge.ElementInfo> uiElements)
    {
        if (!RouteEnabled || !IsAvailable || !IsRunning || IsPrewarmSuspended || uiElements == null || uiElements.Count == 0) return;
        string rows = FormatUiaList(uiElements);
        if (rows.Length == 0) return;
        string prefix = Head + "On screen:\n" + rows + "\n\n" + Said;
        if (prefix == lastPrefillList) return;
        if (Interlocked.CompareExchange(ref prewarmInflight, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            if (!await SlotGate.WaitAsync(0).ConfigureAwait(false)) { Interlocked.Exchange(ref prewarmInflight, 0); return; }
            try
            {
                if (!IsRunning || prefix == lastPrefillList) return;
                await CompleteAsync(prefix, null, 0, CancellationToken.None).ConfigureAwait(false);
                lastPrefillList = prefix;
                lastWarmTick = Environment.TickCount64;
            }
            catch { }
            finally { SlotGate.Release(); Interlocked.Exchange(ref prewarmInflight, 0); }
        });
    }

    /// <summary>Continuous local-eyes frame pre-warm (Echo ScreenStream pattern on 3 GB Swooplet).</summary>
    internal static void PrewarmFrame(Bitmap shot, byte[] sig64)
    {
        if (!EagerPrewarmEnabled || !IsAvailable || !IsRunning || IsPrewarmSuspended || shot == null || sig64 == null) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastWarmTick) < 1200) return;
        if (lastWarmSig != null && ClickPrewarm.IsVisuallySame(lastWarmSig, sig64)) return;
        if (Interlocked.CompareExchange(ref prewarmInflight, 1, 0) != 0) return;
        byte[] png;
        try { png = EncodeResizedPng(shot, 600); }
        catch { Interlocked.Exchange(ref prewarmInflight, 0); return; }
        _ = Task.Run(async () =>
        {
            if (!await SlotGate.WaitAsync(0).ConfigureAwait(false)) { Interlocked.Exchange(ref prewarmInflight, 0); return; }
            try
            {
                if (!IsRunning) return;
                await CompleteAsync(Head + mediaMarker + "\n", png, 0, CancellationToken.None).ConfigureAwait(false);
                lastWarmSig = sig64;
                lastWarmTick = Environment.TickCount64;
            }
            catch { }
            finally { SlotGate.Release(); Interlocked.Exchange(ref prewarmInflight, 0); }
        });
    }

    internal static void PreloadAsync()
    {
        if (!IsAvailable || !EagerPrewarmEnabled || IsRunning || IsPrewarmSuspended) return;
        _ = Task.Run(async () =>
        {
            if (!await SlotGate.WaitAsync(0).ConfigureAwait(false)) return;
            try { await EnsureStartedAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { }
            finally { SlotGate.Release(); }
        });
    }

    internal static async Task<ListDecision> RouteUiaAsync(string goal, IReadOnlyList<UiaBridge.ElementInfo> uiElements, CancellationToken ct)
    {
        if (!RouteEnabled || !IsAvailable || string.IsNullOrWhiteSpace(goal) || uiElements == null || uiElements.Count == 0)
            return null;
        string rows = FormatUiaList(uiElements);
        if (rows.Length == 0) return null;
        string prefix = Head + "On screen:\n" + rows + "\n\n" + Said;
        SuspendPrewarm(1500);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            // Single HTTP call with cache_prompt=true (llama.cpp automatically caches shared UIA prefix).
            lastPrefillList = prefix;
            var (ans, cacheN, promptMs, totalMs) = await CompleteAsync(prefix + " " + goal.Trim() + Answer, null, 24, ct).ConfigureAwait(false);
            var dec = ParseListAction(ans, Math.Min(uiElements.Count, 40));
            Program.Log($"SwoopletClient route '{goal}' -> '{ans?.Trim()}' parsed={dec?.Kind} idx={dec?.Index} cache_n={cacheN} p={promptMs:0}ms total={totalMs:0}ms");
            if (dec != null && dec.Index >= 0 && UiaBridge.IsHighRisk(uiElements[dec.Index].Name))
                return null;
            return dec;
        }
        finally { SlotGate.Release(); }
    }

    internal static async Task<(int x, int y)?> GroundAsync(string target, Bitmap shot, CancellationToken ct)
    {
        if (!IsAvailable || shot == null || string.IsNullOrWhiteSpace(target)) return null;
        byte[] png = EncodeResizedPng(shot, 600);
        SuspendPrewarm(1500);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            string prompt = Head + mediaMarker + "\n" + Said + " click " + target.Trim() + Answer;
            var (ans, cacheN, promptMs, totalMs) = await CompleteAsync(prompt, png, 20, ct).ConfigureAwait(false);
            var vs = Actions.VirtualScreen;
            var pt = ParseNormalizedPoint(ans, vs.Left, vs.Top, vs.Width, vs.Height);
            Program.Log($"SwoopletClient ground '{target}' raw='{ans?.Trim()}' -> {(pt != null ? $"({pt.Value.x},{pt.Value.y})" : "miss")} cache_n={cacheN} p={promptMs:0}ms total={totalMs:0}ms");
            return pt;
        }
        finally { SlotGate.Release(); }
    }

    internal static async Task<(int x, int y)?> RefineCropAsync(string target, Bitmap shot, int gx, int gy, CancellationToken ct)
    {
        if (!CloseupEnabled || !IsAvailable || shot == null || shot.Width <= 420 || shot.Height <= 260 || string.IsNullOrWhiteSpace(target))
            return null;
        var vs = Actions.VirtualScreen;
        // 512x288 (16x9 patches of 32px = 144 tokens) keeps 1:1 native screen pixels with 0% aspect-ratio stretch distortion.
        int cw = Math.Min(shot.Width, 512);
        int ch = Math.Min(shot.Height, 288);
        int sx = Math.Clamp((int)Math.Round((gx - vs.Left) * shot.Width / (double)Math.Max(1, vs.Width) - cw / 2.0), 0, shot.Width - cw);
        int sy = Math.Clamp((int)Math.Round((gy - vs.Top) * shot.Height / (double)Math.Max(1, vs.Height) - ch / 2.0), 0, shot.Height - ch);
        byte[] cropPng;
        using (var crop = shot.Clone(new Rectangle(sx, sy, cw, ch), shot.PixelFormat))
            cropPng = EncodeResizedPng(crop, 200, 1.0);
        SuspendPrewarm(1500);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            string prompt = Head + mediaMarker + "\n" + Said + " click " + target.Trim() + Answer;
            var (ans, _, _, ms) = await CompleteAsync(prompt, cropPng, 20, ct).ConfigureAwait(false);
            var local = ParseNormalizedPoint(ans, sx, sy, cw, ch);
            if (local == null) return null;
            int rx = vs.Left + (int)Math.Round(local.Value.x * vs.Width / (double)shot.Width);
            int ry = vs.Top + (int)Math.Round(local.Value.y * vs.Height / (double)shot.Height);
            double shift1 = Math.Sqrt((rx - gx) * (double)(rx - gx) + (ry - gy) * (double)(ry - gy));
            // ZoomClick (arXiv:2512.05941) stage-2 confirmation: when stage 1 shifts >42 px from coarse guess
            // on small icons/buttons (skip wide text/compose fields), confirm with a tight 224x128 (28-patch) crop.
            bool isWideField = System.Text.RegularExpressions.Regex.IsMatch(target, @"\b(?:field|input|box|bar|editor|compose|textarea|recipients)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (shift1 > 42 && !isWideField && shot.Width > 260 && shot.Height > 160)
            {
                int cw2 = Math.Min(shot.Width, 224), ch2 = Math.Min(shot.Height, 128);
                int sx2 = Math.Clamp((int)Math.Round(local.Value.x - cw2 / 2.0), 0, shot.Width - cw2);
                int sy2 = Math.Clamp((int)Math.Round(local.Value.y - ch2 / 2.0), 0, shot.Height - ch2);
                byte[] cropPng2;
                using (var crop2 = shot.Clone(new Rectangle(sx2, sy2, cw2, ch2), shot.PixelFormat))
                    cropPng2 = EncodeResizedPng(crop2, 200, 1.0);
                var (ans2, _, _, ms2) = await CompleteAsync(prompt, cropPng2, 20, ct).ConfigureAwait(false);
                var local2 = ParseNormalizedPoint(ans2, sx2, sy2, cw2, ch2);
                if (local2 != null)
                {
                    int rx2 = vs.Left + (int)Math.Round(local2.Value.x * vs.Width / (double)shot.Width);
                    int ry2 = vs.Top + (int)Math.Round(local2.Value.y * vs.Height / (double)shot.Height);
                    double shift2 = Math.Sqrt((rx2 - rx) * (double)(rx2 - rx) + (ry2 - ry) * (double)(ry2 - ry));
                    if (shift2 <= 64)
                    {
                        Program.Log($"SwoopletClient zoom2 '{target}' ({gx},{gy})->({rx},{ry})->({rx2},{ry2}) ({ms + ms2:0}ms)");
                        return (rx2, ry2);
                    }
                    Program.Log($"SwoopletClient zoom2-reject '{target}' jump={shift2:0}px -> keeping ({rx},{ry})");
                }
            }
            Program.Log($"SwoopletClient closeup '{target}' ({gx},{gy}) -> ({rx},{ry}) ({ms:0}ms)");
            return (rx, ry);
        }
        finally { SlotGate.Release(); }
    }

    static async Task<(string text, int cacheN, double promptMs, double totalMs)> CompleteAsync(
        string promptString, byte[] png, int nPredict, CancellationToken ct)
    {
        object promptObj = png != null
            ? new { prompt_string = promptString, multimodal_data = new[] { Convert.ToBase64String(png) } }
            : (object)promptString;
        var payload = new
        {
            prompt = promptObj,
            temperature = 0,
            n_predict = nPredict,
            cache_prompt = true,
        };
        var sw = Stopwatch.StartNew();
        using var body = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync(BaseUrl + "/completion", body, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return (null, 0, 0, sw.Elapsed.TotalMilliseconds);
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        lastUseTick = Environment.TickCount64;
        using var doc = JsonDocument.Parse(json);
        string text = doc.RootElement.TryGetProperty("content", out var c) ? (c.GetString() ?? "") : "";
        int cacheN = 0;
        double promptMs = 0;
        if (doc.RootElement.TryGetProperty("timings", out var t))
        {
            if (t.TryGetProperty("cache_n", out var cn)) cacheN = cn.GetInt32();
            if (t.TryGetProperty("prompt_ms", out var pm)) promptMs = pm.GetDouble();
        }
        return (text, cacheN, promptMs, sw.Elapsed.TotalMilliseconds);
    }

    internal static async Task<(string text, double ms)> AnswerQuestionAsync(string question, byte[] jpeg, CancellationToken ct)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(question)) return ("", 0);
        byte[] png = null;
        if (jpeg != null && jpeg.Length > 0)
        {
            try
            {
                using var ms = new MemoryStream(jpeg);
                using var bmp = new Bitmap(ms);
                png = EncodeResizedPng(bmp, 600);
            }
            catch { }
        }
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return ("", 0);
            string sys = "<|im_start|>system\nAnswer concisely in 1-2 short sentences using what you see. No markdown.<|im_end|>\n<|im_start|>user\n";
            string prompt = sys + (png != null ? mediaMarker + "\n" : "") + question.Trim() + Answer;
            var (ans, _, _, ms) = await CompleteAsync(prompt, png, 96, ct).ConfigureAwait(false);
            Program.Log($"SwoopletClient answer ({ms:0}ms): {ans?.Trim()}");
            return ((ans ?? "").Trim(), ms);
        }
        finally { SlotGate.Release(); }
    }

    internal static async Task<(string text, double ms)> WriteTextAsync(string instruction, CancellationToken ct)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(instruction)) return ("", 0);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return ("", 0);
            string sys = "<|im_start|>system\nWrite only the requested text, concise, no intro, no markdown.<|im_end|>\n<|im_start|>user\n";
            var (ans, _, _, ms) = await CompleteAsync(sys + instruction.Trim() + Answer, null, 200, ct).ConfigureAwait(false);
            Program.Log($"SwoopletClient write ({ms:0}ms): len={ans?.Length ?? 0}");
            return ((ans ?? "").Trim(), ms);
        }
        finally { SlotGate.Release(); }
    }

    internal static void Shutdown()
    {
        lastPrefillList = "";
        lock (ProcGate)
        {
            if (serverProc != null)
            {
                try { if (!serverProc.HasExited) serverProc.Kill(true); } catch { }
                try { serverProc.Dispose(); } catch { }
                serverProc = null;
            }
        }
    }
}
