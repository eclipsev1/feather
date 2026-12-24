using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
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

    static readonly HttpClient Http = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(30),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
            MaxConnectionsPerServer = 8,
        })
        { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(e => e.FormatID == ImageFormat.Jpeg.Guid);
    static bool CropJpegEnabled => Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_CROP_PNG") != "1";
    static readonly object ProcGate = new();
    static readonly SemaphoreSlim SlotGate = new(1, 1);

    static Process serverProc;
    static readonly Queue<string> StderrTail = new();
    static volatile string mediaMarker = "<__media__>";
    static volatile string lastPrefillList = "";
    static readonly object WarmGate = new();
    static byte[] lastWarmSig;
    static int lastWarmW, lastWarmH;
    static byte[] lastPngSig;
    static int lastPngW, lastPngH, lastPngBlocks;
    static byte[] lastPngBytes;
    static readonly object PngGate = new();
    static long lastImgWarmTick;
    static int prewarmInflight;
    static long suspendPrewarmUntilTick;

    internal static void SuspendPrewarm(int ms)
    {
        long until = Environment.TickCount64 + Math.Clamp(ms, 200, 10_000);
        while (true)
        {
            long prev = Interlocked.Read(ref suspendPrewarmUntilTick);
            if (until <= prev) return;
            if (Interlocked.CompareExchange(ref suspendPrewarmUntilTick, until, prev) == prev) return;
        }
    }

    static bool IsPrewarmSuspended => Environment.TickCount64 < Interlocked.Read(ref suspendPrewarmUntilTick);
    static long lastUseTick;
    static long idleTimerActive;

    static bool HasRecentWarmImage(long windowMs)
    {
        lock (WarmGate)
            return lastWarmSig != null && Environment.TickCount64 - Interlocked.Read(ref lastImgWarmTick) < windowMs;
    }

    static bool HasWarmImageMatching(int sw, int sh, byte[] sig)
    {
        if (sig == null) return false;
        lock (WarmGate)
            return lastWarmSig != null && lastWarmW == sw && lastWarmH == sh && ClickPrewarm.IsVisuallySame(lastWarmSig, sig);
    }

    static void SetWarmImage(byte[] sig, int w, int h)
    {
        byte[] copy = sig != null ? (byte[])sig.Clone() : null;
        lock (WarmGate)
        {
            lastWarmSig = copy;
            lastWarmW = w;
            lastWarmH = h;
            Interlocked.Exchange(ref lastImgWarmTick, Environment.TickCount64);
            lastPrefillList = "";
        }
    }

    static void ClearWarmImage()
    {
        lock (WarmGate)
        {
            lastWarmSig = null;
            lastWarmW = lastWarmH = 0;
            Interlocked.Exchange(ref lastImgWarmTick, 0);
        }
    }

    static void SetPrefillList(string prefix)
    {
        lock (WarmGate) lastPrefillList = prefix ?? "";
    }

    static void ClearPrefillList()
    {
        lock (WarmGate) lastPrefillList = "";
    }

    static readonly Regex CoordRx = new(@"^\s*(?:click|double|right|show)\s+(\d{1,3})\s+(\d{1,3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex IdxRx = new(@"^\s*(click|double|right|show)\s+(\d{1,3})\b(?!\s+\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ScrollRx = new(@"^\s*scroll\s+(up|down|top|bottom)(?:\s+(\d{1,2}))?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex KeyRx = new(@"^\s*key\s+([a-z0-9_+]+)(?:\s+(\d{1,2}))?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex WhitespaceRx = new(@"\s+", RegexOptions.Compiled);
    static readonly Regex WordRx = new(@"[\p{L}\p{N}]{2,}", RegexOptions.Compiled);
    static readonly Regex WideFieldRx = new(@"\b(?:field|input|box|bar|editor|compose|textarea|recipients)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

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

    static int ConfiguredImageMaxTokens =>
        int.TryParse(Environment.GetEnvironmentVariable("FEATHER_SWOOPLET_IMG_TOKENS"), out int it) && it >= 128 && it <= 1024
            ? it : 384;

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

    static void CleanupExitedProcess()
    {
        bool cleared = false;
        lock (ProcGate)
        {
            if (serverProc != null)
            {
                bool exited = false;
                try { exited = serverProc.HasExited; } catch { exited = true; }
                if (exited)
                {
                    try { serverProc.Dispose(); } catch { }
                    serverProc = null;
                    cleared = true;
                }
            }
        }
        if (!cleared) return;
        ClearPrefillList();
        ClearWarmImage();
        lock (PngGate) { lastPngSig = null; lastPngBytes = null; lastPngW = lastPngH = lastPngBlocks = 0; }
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
        // Match AgentLoop.NormalizedToVirtualScreen / DrawCoordRuler: scale by width/height (not width-1),
        // then clamp to the inclusive last pixel so ruler ticks land with 0-px drift.
        return (
            Math.Clamp(left + (int)Math.Round(nx * width / 1000.0), left, left + width - 1),
            Math.Clamp(top + (int)Math.Round(ny * height / 1000.0), top, top + height - 1));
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

    /// <summary>
    /// Sanitizes untrusted UI text (window titles, button labels) before it enters a model prompt:
    /// strips control characters, bidi/zero-width marks, angle brackets, backticks and pipe separators
    /// so fake chat tokens such as &lt;|im_start|&gt; or prompt-shape spoofing cannot be injected.
    /// </summary>
    internal static string SanitizeUntrustedText(string s, int maxLen = 48)
    {
        if (string.IsNullOrEmpty(s) || maxLen <= 0) return "";
        var sb = new StringBuilder(Math.Min(s.Length, maxLen));
        bool lastSpace = true;
        foreach (char c in s)
        {
            if (sb.Length >= maxLen) break;
            if (c == '\r' || c == '\n' || c == '\t' || c == '|' || c == '<' || c == '>' || c == '`')
            {
                if (!lastSpace) { sb.Append(' '); lastSpace = true; }
                continue;
            }
            if (char.IsControl(c)) continue;
            if (c == '\u2028' || c == '\u2029' || (c >= '\u202A' && c <= '\u202E') ||
                (c >= '\u2066' && c <= '\u2069') || c == '\u200B' || c == '\u200C' ||
                c == '\u200D' || c == '\u200E' || c == '\u200F' || c == '\uFEFF')
                continue;
            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace) { sb.Append(' '); lastSpace = true; }
                continue;
            }
            sb.Append(c);
            lastSpace = false;
        }
        return sb.ToString().Trim();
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
            string rawName = el.Name ?? "";
            try { rawName = PrivacyRedactor.RedactText(rawName); } catch { }
            string name = SanitizeUntrustedText(rawName, 48);
            sb.Append((i + 1).ToString("D3")).Append(' ').Append(role).Append(' ').Append(name).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    internal static (int W, int H) ComputePatchGrid(int w, int h, int blocks, double grow = 1.0)
    {
        blocks = Math.Max(4, blocks);
        double s = Math.Min(grow, Math.Sqrt(blocks * 1024.0 / Math.Max(1, w * h)));
        int W = Math.Max(2, (int)Math.Round(w * s / 32.0));
        int H = Math.Max(2, (int)Math.Round(h * s / 32.0));
        while (W * H > blocks)
        {
            // Preserve the original aspect-driven shrink order, but never break out at the 2-cell
            // floor while the other axis can still shrink (extreme panorama/tall crops).
            if (W / (double)H > w / (double)h)
            {
                if (W > 2) W--;
                else if (H > 2) H--;
                else break;
            }
            else
            {
                if (H > 2) H--;
                else if (W > 2) W--;
                else break;
            }
        }
        if (W * H < 64)
        {
            // Scale proportionally to hit >=64 patches without distorting crop aspect ratio.
            int guard = 0;
            while (W * H < 64 && guard++ < 64)
            {
                double up = Math.Sqrt(64.0 / Math.Max(1, W * H));
                int nw = Math.Max(2, (int)Math.Round(W * up));
                int nh = Math.Max(2, (int)Math.Round(H * up));
                if (nw == W && nh == H)
                {
                    if (W / (double)H <= w / (double)h) W++; else H++;
                }
                else { W = nw; H = nh; }
            }
            while (W * H > blocks && (W > 2 || H > 2))
            {
                if (W / (double)H > w / (double)h && W > 2) W--;
                else if (H > 2) H--;
                else break;
            }
        }
        return (W, H);
    }

    static Bitmap CloneRegionTo24bpp(Bitmap src, Rectangle rect)
    {
        int w = rect.Width, h = rect.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        try
        {
            PixelFormat srcPf = src.PixelFormat;
            int srcBpp;
            PixelFormat lockPf;
            Bitmap owned = null;
            Bitmap work = src;
            if (srcPf == PixelFormat.Format24bppRgb)
            {
                lockPf = PixelFormat.Format24bppRgb;
                srcBpp = 3;
            }
            else if (srcPf == PixelFormat.Format32bppArgb || srcPf == PixelFormat.Format32bppRgb)
            {
                lockPf = srcPf;
                srcBpp = 4;
            }
            else
            {
                owned = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(owned))
                    g.DrawImage(src, 0, 0, src.Width, src.Height);
                work = owned;
                lockPf = PixelFormat.Format24bppRgb;
                srcBpp = 3;
            }
            try
            {
                var sData = work.LockBits(rect, ImageLockMode.ReadOnly, lockPf);
                try
                {
                    var dData = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                    try
                    {
                        unsafe
                        {
                            byte* sBase = (byte*)sData.Scan0;
                            byte* dBase = (byte*)dData.Scan0;
                            int sStride = sData.Stride;
                            int dStride = dData.Stride;
                            for (int y = 0; y < h; y++)
                            {
                                byte* s = sBase + (long)y * sStride;
                                byte* d = dBase + (long)y * dStride;
                                if (srcBpp == 4)
                                {
                                    for (int x = 0; x < w; x++)
                                    {
                                        d[x * 3] = s[x * 4];
                                        d[x * 3 + 1] = s[x * 4 + 1];
                                        d[x * 3 + 2] = s[x * 4 + 2];
                                    }
                                }
                                else
                                {
                                    Buffer.MemoryCopy(s, d, w * 3, w * 3);
                                }
                            }
                        }
                    }
                    finally { dst.UnlockBits(dData); }
                }
                finally { work.UnlockBits(sData); }
            }
            finally { owned?.Dispose(); }
            return dst;
        }
        catch
        {
            dst.Dispose();
            throw;
        }
    }

    static byte[] EncodeResizedPngRegion(Bitmap src, Rectangle rect, int blocks, double grow = 1.0)
    {
        if (src == null) return null;
        int w = rect.Width, h = rect.Height;
        if (w <= 0 || h <= 0 || rect.Left < 0 || rect.Top < 0 || rect.Right > src.Width || rect.Bottom > src.Height)
            return null;
        // Exact 1:1 fast path when the crop already aligns to 32px patch grid (zero resampling or aspect drift).
        if (w % 32 == 0 && h % 32 == 0 && (w / 32) * (h / 32) <= blocks && (w / 32) * (h / 32) >= 64)
        {
            if (src.PixelFormat == PixelFormat.Format24bppRgb &&
                rect.X == 0 && rect.Y == 0 && w == src.Width && h == src.Height)
            {
                using var directMs = new MemoryStream(Math.Max(16 * 1024, w * h));
                src.Save(directMs, ImageFormat.Png);
                return directMs.ToArray();
            }
            using var exact = CloneRegionTo24bpp(src, rect);
            using var exactMs = new MemoryStream(Math.Max(16 * 1024, w * h));
            exact.Save(exactMs, ImageFormat.Png);
            return exactMs.ToArray();
        }
        var (W, H) = ComputePatchGrid(w, h, blocks, grow);
        int tw = W * 32, th = H * 32;
        using var resized = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(resized))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            if (rect.X == 0 && rect.Y == 0 && w == src.Width && h == src.Height)
                g.DrawImage(src, 0, 0, tw, th);
            else
                g.DrawImage(src, new Rectangle(0, 0, tw, th), rect, GraphicsUnit.Pixel);
        }
        using var ms = new MemoryStream(Math.Max(16 * 1024, tw * th));
        resized.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    static void SaveJpeg(Bitmap bmp, Stream stream, long quality = 85)
    {
        if (JpegCodec != null)
        {
            using var encParams = new EncoderParameters(1);
            using var qualityParam = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            encParams.Param[0] = qualityParam;
            bmp.Save(stream, JpegCodec, encParams);
        }
        else
        {
            bmp.Save(stream, ImageFormat.Jpeg);
        }
    }

    static byte[] EncodeResizedJpegRegion(Bitmap src, Rectangle rect, int blocks, double grow = 1.0)
    {
        if (src == null) return null;
        int w = rect.Width, h = rect.Height;
        if (w <= 0 || h <= 0 || rect.Left < 0 || rect.Top < 0 || rect.Right > src.Width || rect.Bottom > src.Height)
            return null;
        if (w % 32 == 0 && h % 32 == 0 && (w / 32) * (h / 32) <= blocks && (w / 32) * (h / 32) >= 64)
        {
            if (src.PixelFormat == PixelFormat.Format24bppRgb &&
                rect.X == 0 && rect.Y == 0 && w == src.Width && h == src.Height)
            {
                using var directMs = new MemoryStream(Math.Max(8 * 1024, w * h / 2));
                SaveJpeg(src, directMs);
                return directMs.ToArray();
            }
            using var exact = CloneRegionTo24bpp(src, rect);
            using var exactMs = new MemoryStream(Math.Max(8 * 1024, w * h / 2));
            SaveJpeg(exact, exactMs);
            return exactMs.ToArray();
        }
        var (W, H) = ComputePatchGrid(w, h, blocks, grow);
        int tw = W * 32, th = H * 32;
        using var resized = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(resized))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            if (rect.X == 0 && rect.Y == 0 && w == src.Width && h == src.Height)
                g.DrawImage(src, 0, 0, tw, th);
            else
                g.DrawImage(src, new Rectangle(0, 0, tw, th), rect, GraphicsUnit.Pixel);
        }
        using var ms = new MemoryStream(Math.Max(8 * 1024, tw * th / 2));
        SaveJpeg(resized, ms);
        return ms.ToArray();
    }

    static byte[] EncodeResizedPng(Bitmap src, int blocks, double grow = 1.0)
    {
        if (src == null) return null;
        return EncodeResizedPngRegion(src, new Rectangle(0, 0, src.Width, src.Height), blocks, grow);
    }

    static byte[] EncodeResizedJpeg(Bitmap src, int blocks, double grow = 1.0)
    {
        if (src == null) return null;
        return EncodeResizedJpegRegion(src, new Rectangle(0, 0, src.Width, src.Height), blocks, grow);
    }

    static void ClearPngCache()
    {
        lock (PngGate) { lastPngSig = null; lastPngBytes = null; lastPngW = lastPngH = lastPngBlocks = 0; }
    }

    static string RedactLog(string s, int max = 160)
    {
        if (string.IsNullOrEmpty(s)) return "";
        string r;
        try { r = PrivacyRedactor.RedactText(s); } catch { r = s; }
        if (r.Length > max) r = r.Substring(0, max) + "...";
        return r;
    }

    static async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        if (!IsAvailable) return false;
        if (IsRunning) { Interlocked.Exchange(ref lastUseTick, Environment.TickCount64); return true; }
        await EchoVisionClient.BackendStartGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsRunning) { Interlocked.Exchange(ref lastUseTick, Environment.TickCount64); return true; }
            ct.ThrowIfCancellationRequested();
            // Evict Ollama + Echo before launching Swooplet so nothing collides on VRAM.
            if (Model.Online && Environment.GetEnvironmentVariable("FEATHER_PREWARM_OLLAMA") != "1")
            {
                try { await Model.UnloadVisionAsync(ct).ConfigureAwait(false); } catch { }
            }
            if (EchoVisionClient.IsRunning) EchoVisionClient.Shutdown();
            lock (ProcGate)
            {
                if (serverProc != null)
                {
                    bool stillRunning = false;
                    try { stillRunning = !serverProc.HasExited; } catch { }
                    if (stillRunning) { Interlocked.Exchange(ref lastUseTick, Environment.TickCount64); return true; }
                    try { serverProc.Dispose(); } catch { }
                    serverProc = null;
                }
                lock (StderrTail) StderrTail.Clear();
                mediaMarker = "<__media__>";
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
                    string imgTokMax = ConfiguredImageMaxTokens.ToString();
                    foreach (var a in new[]
                    {
                        "-m", ModelPath, "-mm", MmprojPath,
                        "-ngl", "99", "-fa", "on", "-ctk", "q8_0", "-ctv", "q8_0",
                        // 8 GB card shared with whisper-server: 2048 ctx covers 384 image tokens + prompt,
                        // batch 1024 is enough for the ~450-token prefill without a 2048-token compute buffer.
                        "-c", "2048", "-np", "1", "-b", "1024", "-ub", "512", "-t", "4",
                        "--image-max-tokens", imgTokMax,
                        "--host", "127.0.0.1", "--port", Port.ToString()
                    }) psi.ArgumentList.Add(a);
                    var p = Process.Start(psi);
                    if (p == null) return false;
                    try { JobObject.Assign(p); }
                    catch
                    {
                        try { if (!p.HasExited) p.Kill(true); } catch { }
                        try { p.WaitForExit(200); } catch { }
                        try { p.Dispose(); } catch { }
                        throw;
                    }
                    try
                    {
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
                    }
                    catch
                    {
                        // A partially initialized process must not stay alive without an idle watcher.
                        try { if (!p.HasExited) p.Kill(true); } catch { }
                        try { p.WaitForExit(200); } catch { }
                        try { p.Dispose(); } catch { }
                        throw;
                    }
                    serverProc = p;
                    Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
                    StartIdleWatcher();
                    Program.Log($"SwoopletClient starting llama-server pid={p.Id} port={Port} model={Path.GetFileName(ModelPath)}");
                }
                catch (Exception ex)
                {
                    Program.Log("SwoopletClient start failed: " + ex.Message);
                    return false;
                }
            }
            // A fresh llama-server has an empty KV slot: drop warm-frame/prefill/PNG cache state
            // from any prior process so stale signatures never suppress prewarming the new server.
            ClearPrefillList();
            ClearWarmImage();
            lock (PngGate) { lastPngSig = null; lastPngBytes = null; lastPngW = lastPngH = lastPngBlocks = 0; }
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 20_000)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsRunning) { Shutdown(); return false; }
                try
                {
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probeCts.CancelAfter(1500);
                    using var r = await Http.GetAsync(BaseUrl + "/health", HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
                    if (r.IsSuccessStatusCode)
                    {
                        try
                        {
                            using var propsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            propsCts.CancelAfter(1500);
                            using var propsResp = await Http.GetAsync(BaseUrl + "/props", HttpCompletionOption.ResponseHeadersRead, propsCts.Token).ConfigureAwait(false);
                            if (propsResp.IsSuccessStatusCode)
                            {
                                string props = await ReadCappedStringAsync(propsResp, 256 * 1024, propsCts.Token).ConfigureAwait(false);
                                if (!string.IsNullOrEmpty(props))
                                {
                                    using var doc = JsonDocument.Parse(props);
                                    if (doc.RootElement.TryGetProperty("media_marker", out var mm) && mm.ValueKind == JsonValueKind.String)
                                    {
                                        string marker = mm.GetString();
                                        if (!string.IsNullOrWhiteSpace(marker) && marker.Length <= 64 && !marker.Any(char.IsControl))
                                            mediaMarker = marker;
                                    }
                                }
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { }
                        Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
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
        finally
        {
            EchoVisionClient.BackendStartGate.Release();
        }
    }

    static string DumpStderrTail()
    {
        string tail;
        lock (StderrTail) tail = StderrTail.Count == 0 ? "" : string.Join(" || ", StderrTail.TakeLast(4));
        return tail.Length == 0 ? "" : " | stderr=" + RedactLog(tail, 400);
    }

    static int QueryFreeVramMiB()
    {
        Process p = null;
        try
        {
            p = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=memory.free --format=csv,noheader,nounits")
            {
                UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
            });
            if (p == null) return -1;
            var readTask = p.StandardOutput.ReadLineAsync();
            if (!readTask.Wait(1000)) return -1;
            if (!p.WaitForExit(300)) return -1;
            string line = readTask.Result;
            return int.TryParse(line?.Trim(), out int mb) ? mb : -1;
        }
        catch { return -1; }
        finally
        {
            if (p != null)
            {
                try { if (!p.HasExited) p.Kill(true); } catch { }
                try { p.WaitForExit(300); } catch { }
                try { p.Dispose(); } catch { }
            }
        }
    }

    static void StartIdleWatcher()
    {
        if (Interlocked.Exchange(ref idleTimerActive, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                long lastGpuQueryTick = 0;
                int lastFreeMb = -1;
                while (IsRunning)
                {
                    await Task.Delay(20_000).ConfigureAwait(false);
                    long now = Environment.TickCount64;
                    long idleMs = now - Interlocked.Read(ref lastUseTick);
                    if (!IsRunning || idleMs <= IdleUnloadMs) continue;
                    // Throttle nvidia-smi spawn to once per 60s when idle.
                    if (idleMs < 1_200_000)
                    {
                        if (lastGpuQueryTick == 0 || now - lastGpuQueryTick >= 60_000)
                        {
                            lastFreeMb = QueryFreeVramMiB();
                            lastGpuQueryTick = now;
                        }
                        if (lastFreeMb >= 3000) continue;
                    }
                    Program.Log($"SwoopletClient idle unload after {idleMs / 1000}s (freeing ~3 GB VRAM)");
                    Shutdown();
                    break;
                }
                CleanupExitedProcess();
            }
            finally
            {
                Interlocked.Exchange(ref idleTimerActive, 0);
                if (IsRunning) StartIdleWatcher();
            }
        });
    }

    static bool TryGetPngSize(byte[] png, out int width, out int height)
    {
        width = height = 0;
        if (png == null || png.Length < 24) return false;
        if (png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return false;
        if (png[12] != 'I' || png[13] != 'H' || png[14] != 'D' || png[15] != 'R') return false;
        width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        return width > 0 && height > 0;
    }

    static bool PreEncodedPngMatches(Bitmap src, byte[] preEncodedPng)
    {
        if (src == null || preEncodedPng == null || preEncodedPng.Length == 0) return false;
        int w = src.Width, h = src.Height;
        if (w <= 0 || h <= 0) return false;
        int blocks = ConfiguredImageMaxTokens;
        int tw, th;
        long cells = (long)(w / 32) * (h / 32);
        if (w % 32 == 0 && h % 32 == 0 && cells <= blocks && cells >= 64)
        {
            tw = w; th = h;
        }
        else
        {
            var (W, H) = ComputePatchGrid(w, h, blocks, 1.0);
            tw = W * 32; th = H * 32;
        }
        return TryGetPngSize(preEncodedPng, out int pw, out int ph) && pw == tw && ph == th;
    }

    static byte[] GetOrEncodeFullPng(Bitmap shot, byte[] sig64, byte[] preEncodedPng = null)
    {
        if (shot == null || shot.Width <= 0 || shot.Height <= 0) return null;
        int sw = shot.Width, sh = shot.Height;
        int blocks = ConfiguredImageMaxTokens;
        if (PreEncodedPngMatches(shot, preEncodedPng))
        {
            if (sig64 != null)
            {
                byte[] preSigCopy = (byte[])sig64.Clone();
                lock (PngGate)
                {
                    lastPngSig = preSigCopy;
                    lastPngW = sw;
                    lastPngH = sh;
                    lastPngBlocks = blocks;
                    lastPngBytes = preEncodedPng;
                }
            }
            return preEncodedPng;
        }
        if (sig64 != null)
        {
            lock (PngGate)
            {
                if (lastPngSig != null && lastPngBytes != null && lastPngW == sw && lastPngH == sh && lastPngBlocks == blocks &&
                    ClickPrewarm.IsVisuallySame(lastPngSig, sig64))
                    return lastPngBytes;
            }
        }
        // Match llama-server's --image-max-tokens so we don't encode oversized PNGs only to downsample twice.
        byte[] png = EncodeResizedPng(shot, blocks);
        if (sig64 != null)
        {
            byte[] sigCopy = (byte[])sig64.Clone();
            lock (PngGate)
            {
                lastPngSig = sigCopy;
                lastPngW = sw;
                lastPngH = sh;
                lastPngBlocks = blocks;
                lastPngBytes = png;
            }
        }
        return png;
    }

    /// <summary>Continuous local-eyes pre-warm: keeps Swooplet's KV cache warm on the newest changed desktop UIA list.</summary>
    internal static void PrewarmUiaList(IReadOnlyList<UiaBridge.ElementInfo> uiElements)
    {
        if (!RouteEnabled || !IsAvailable || !IsRunning || IsPrewarmSuspended || uiElements == null || uiElements.Count == 0) return;
        if (!ScreenConsent.IsAllowed) return;
        if (IsSensitiveForeground()) return;
        // Avoid evicting a freshly warmed image frame on the single -np 1 slot.
        if (HasRecentWarmImage(1500)) return;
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
                if (!IsRunning || IsPrewarmSuspended || prefix == lastPrefillList || IsSensitiveForeground()) return;
                var (ans, _, _, _, _) = await CompleteStreamingAsync(prefix, null, 0, CancellationToken.None).ConfigureAwait(false);
                if (ans != null)
                {
                    SetPrefillList(prefix);
                    ClearWarmImage();
                }
            }
            catch { }
            finally { SlotGate.Release(); Interlocked.Exchange(ref prewarmInflight, 0); }
        });
    }

    /// <summary>Returns an already-encoded warm PNG when it matches the supplied frame signature, else null.</summary>
    internal static byte[] GetReusableWarmPng(Bitmap shot, byte[] sig64)
    {
        if (shot == null || sig64 == null) return null;
        int blocks = ConfiguredImageMaxTokens;
        lock (PngGate)
        {
            if (lastPngSig != null && lastPngBytes != null && lastPngW == shot.Width && lastPngH == shot.Height &&
                lastPngBlocks == blocks && ClickPrewarm.IsVisuallySame(lastPngSig, sig64))
                return lastPngBytes;
        }
        return null;
    }

    /// <summary>Continuous local-eyes frame pre-warm for Swooplet-Omni-2B.</summary>
    internal static void PrewarmFrame(Bitmap shot, byte[] sig64, byte[] preEncodedPng = null)
    {
        if (!EagerPrewarmEnabled || !IsAvailable || !IsRunning || IsPrewarmSuspended || shot == null || sig64 == null) return;
        if (!ScreenConsent.IsAllowed) return;
        if (IsSensitiveForeground()) return;
        if (HasRecentWarmImage(1200)) return;
        int sw = shot.Width, sh = shot.Height;
        byte[] sigCopy = (byte[])sig64.Clone();
        if (HasWarmImageMatching(sw, sh, sigCopy)) return;
        if (Interlocked.CompareExchange(ref prewarmInflight, 1, 0) != 0) return;
        byte[] png;
        try { png = GetOrEncodeFullPng(shot, sigCopy, preEncodedPng); }
        catch { Interlocked.Exchange(ref prewarmInflight, 0); return; }
        if (png == null || png.Length == 0) { Interlocked.Exchange(ref prewarmInflight, 0); return; }
        _ = Task.Run(async () =>
        {
            if (!await SlotGate.WaitAsync(0).ConfigureAwait(false)) { Interlocked.Exchange(ref prewarmInflight, 0); return; }
            try
            {
                if (!IsRunning || IsPrewarmSuspended || IsSensitiveForeground()) return;
                // Include the common ground-prompt suffix so the first click only prefills the target label.
                var (ans, _, _, _, _) = await CompleteStreamingAsync(Head + mediaMarker + "\n" + Said + " click ", png, 0, CancellationToken.None).ConfigureAwait(false);
                if (ans != null)
                    SetWarmImage(sigCopy, sw, sh);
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

    static readonly Regex GoalVerbPrefixRx = new(
        @"^(?:(?:please|can\s+you|could\s+you|hey|okay|ok|now|just|then|and)\s+)*(?:click|tap|press|select|choose|hit|double[\s-]*click|right[\s-]*click|open|toggle|check|uncheck)\s+(?:on\s+)?(?:the\s+|a\s+|an\s+|my\s+)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex LabelStopWordsRx = new(
        @"\b(?:the|a|an|this|that|button|btn|icon|link|tab|box|field|input|control|option|item|on|in|at|to|for|of|please|now)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Pure 0..100 label-match confidence between the goal's target phrase and the chosen UIA element label.</summary>
    internal static int ScoreLabelConfidence(string goal, UiaBridge.ElementInfo el)
    {
        if (el == null || string.IsNullOrWhiteSpace(el.Name)) return 0;
        string name = el.Name.Trim();
        string phrase = (goal ?? "").Trim();
        if (phrase.Length == 0) return 0;
        string stripped = TargetResolver.StripSpatialClause(phrase);
        stripped = GoalVerbPrefixRx.Replace(stripped, "").Trim().TrimEnd('.', '!', '?');
        string plain = Regex.Replace(LabelStopWordsRx.Replace(stripped, " "), @"\s+", " ").Trim();
        string nameNorm = WhitespaceRx.Replace(name.ToLowerInvariant(), " ");
        if (nameNorm.Length == 0) return 0;
        string plainLow = plain.ToLowerInvariant();
        if (string.Equals(nameNorm, stripped.ToLowerInvariant(), StringComparison.Ordinal) ||
            (plainLow.Length > 0 && string.Equals(nameNorm, plainLow, StringComparison.Ordinal)))
            return 100;
        string query = plainLow.Length > 0 ? plainLow : stripped.ToLowerInvariant();
        int score = TargetResolver.TextScore(query, name);
        int total = 0, hit = 0;
        foreach (Match tm in WordRx.Matches(query))
        {
            total++;
            if (nameNorm.Contains(tm.Value, StringComparison.Ordinal)) hit++;
        }
        if (total > 0)
        {
            int cov = (int)Math.Round(hit * 100.0 / total);
            score = Math.Max(score, cov >= 100 ? 95 : cov * 3 / 4);
        }
        return Math.Clamp(score, 0, 100);
    }

    static bool IsSensitiveForeground()
    {
        if (!ScreenConsent.IsAllowed) { ClearPrefillList(); ClearWarmImage(); ClearPngCache(); return true; }
        if (Actions.ForegroundWindowOverride != null) return false;
        if (PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
        {
            ClearPrefillList();
            ClearWarmImage();
            ClearPngCache();
            return true;
        }
        return false;
    }

    static bool IsDecisionSafeAndUnambiguous(ListDecision dec, string goal, IReadOnlyList<UiaBridge.ElementInfo> uiElements, int minLabelConfidence)
    {
        if (dec == null) return false;
        // Non-element actions: scroll/key are whitelisted by ParseListAction; look/wait/tell/write never move the pointer.
        if (dec.Kind is "scroll" or "key" or "look" or "wait" or "tell" or "write") return true;
        if (dec.Index < 0 || uiElements == null || dec.Index >= uiElements.Count) return false;
        var el = uiElements[dec.Index];
        if (el == null) return false;
        string label = (el.Name ?? "").Trim();
        if (label.Length == 0) return false;
        if (UiaBridge.IsHighRisk(label)) return false;
        if (AgentLoop.IsUnrequestedPopupOrReset(label, goal)) return false;
        // Duplicate labels: never blindly click the first one unless the goal carries a spatial/ordinal hint.
        string key = WhitespaceRx.Replace(label.ToLowerInvariant(), " ");
        int ties = 0;
        for (int i = 0; i < uiElements.Count; i++)
        {
            var other = uiElements[i];
            if (other == null) continue;
            string otherName = (other.Name ?? "").Trim();
            if (otherName.Length == 0) continue;
            string otherKey = WhitespaceRx.Replace(otherName.ToLowerInvariant(), " ");
            if (!string.Equals(otherKey, key, StringComparison.Ordinal)) continue;
            if (other.X == el.X && other.Y == el.Y && other.W == el.W && other.H == el.H) continue;
            ties++;
        }
        if (TargetResolver.IsAmbiguousMatch(new TargetResolver.Match(el, 100, ties), goal)) return false;
        int minConf = Math.Clamp(minLabelConfidence, 0, 100);
        if (minConf > 0 && ScoreLabelConfidence(goal, el) < minConf) return false;
        return true;
    }

    internal static Task<ListDecision> RouteUiaAsync(string goal, IReadOnlyList<UiaBridge.ElementInfo> uiElements, CancellationToken ct)
        => RouteUiaCoreAsync(goal, uiElements, ct, 0, null, null);

    internal static Task<ListDecision> RouteUiaStreamingAsync(string goal, IReadOnlyList<UiaBridge.ElementInfo> uiElements, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null)
        => RouteUiaCoreAsync(goal, uiElements, ct, 0, onDelta, shouldStop);

    /// <summary>
    /// Confidence-gated fast local UIA router (Swooplet-Omni-2B). Rejects sensitive windows, high-risk labels,
    /// ambiguous duplicate labels without a spatial/ordinal goal hint, unrequested popup/reset controls, and
    /// label matches below <paramref name="minLabelConfidence"/> (0..100; 0 disables the label-confidence gate).
    /// Returns null so the caller escalates to the cloud planner.
    /// </summary>
    internal static Task<ListDecision> TryRouteSafeFastAsync(string goal, IReadOnlyList<UiaBridge.ElementInfo> uiElements, CancellationToken ct, int minLabelConfidence = 0)
        => RouteUiaCoreAsync(goal, uiElements, ct, minLabelConfidence, null, null);

    internal static Task<ListDecision> TryRouteSafeFastStreamingAsync(string goal, IReadOnlyList<UiaBridge.ElementInfo> uiElements, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null, int minLabelConfidence = 0)
        => RouteUiaCoreAsync(goal, uiElements, ct, minLabelConfidence, onDelta, shouldStop);

    static async Task<ListDecision> RouteUiaCoreAsync(string goal, IReadOnlyList<UiaBridge.ElementInfo> uiElements, CancellationToken ct, int minLabelConfidence, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (!RouteEnabled || !IsAvailable || string.IsNullOrWhiteSpace(goal) || uiElements == null || uiElements.Count == 0)
            return null;
        if (IsSensitiveForeground()) return null;
        string rows = FormatUiaList(uiElements);
        if (rows.Length == 0) return null;
        string prefix = Head + "On screen:\n" + rows + "\n\n" + Said;
        SuspendPrewarm(1500);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return null;
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            if (IsSensitiveForeground()) return null;
            // Single HTTP call with cache_prompt=true (llama.cpp automatically caches shared UIA prefix).
            var (ans, cacheN, promptMs, totalMs, ttftMs) = await CompleteStreamingAsync(prefix + " " + goal.Trim() + Answer, null, 24, ct, onDelta, shouldStop).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (ans != null)
            {
                SetPrefillList(prefix);
                ClearWarmImage();
            }
            var dec = ParseListAction(ans, Math.Min(uiElements.Count, 40));
            bool safe = IsDecisionSafeAndUnambiguous(dec, goal, uiElements, minLabelConfidence);
            Program.Log($"SwoopletClient route '{RedactLog(goal)}' -> '{RedactLog(ans?.Trim())}' parsed={dec?.Kind} idx={dec?.Index} safe={safe} cache_n={cacheN} p={promptMs:0}ms ttft={ttftMs:0}ms total={totalMs:0}ms");
            return safe ? dec : null;
        }
        finally { SlotGate.Release(); }
    }

    internal static Task<(int x, int y)?> GroundAsync(string target, Bitmap shot, CancellationToken ct, byte[] sig64 = null, byte[] preEncodedPng = null)
        => GroundCoreAsync(target, shot, ct, sig64, preEncodedPng, null, null);

    internal static Task<(int x, int y)?> GroundStreamingAsync(string target, Bitmap shot, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null, byte[] sig64 = null, byte[] preEncodedPng = null)
        => GroundCoreAsync(target, shot, ct, sig64, preEncodedPng, onDelta, shouldStop);

    static async Task<(int x, int y)?> GroundCoreAsync(string target, Bitmap shot, CancellationToken ct, byte[] sig64, byte[] preEncodedPng, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (!IsAvailable || shot == null || string.IsNullOrWhiteSpace(target)) return null;
        if (IsSensitiveForeground()) return null;
        byte[] curSig = sig64 ?? ClickPrewarm.ComputeThumb64x36(shot);
        byte[] sigSnapshot = curSig != null ? (byte[])curSig.Clone() : null;
        byte[] png = GetOrEncodeFullPng(shot, curSig, preEncodedPng);
        if (png == null || png.Length == 0) return null;
        ct.ThrowIfCancellationRequested();
        SuspendPrewarm(1500);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return null;
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            if (IsSensitiveForeground()) return null;
            string prompt = Head + mediaMarker + "\n" + Said + " click " + target.Trim() + Answer;
            var (ans, cacheN, promptMs, totalMs, ttftMs) = await CompleteStreamingAsync(prompt, png, 20, ct, onDelta, shouldStop).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            ClearPrefillList();
            if (ans != null && sigSnapshot != null)
                SetWarmImage(sigSnapshot, shot.Width, shot.Height);
            var vs = Actions.VirtualScreen;
            var pt = ParseNormalizedPoint(ans, vs.Left, vs.Top, vs.Width, vs.Height);
            Program.Log($"SwoopletClient ground '{RedactLog(target)}' raw='{RedactLog(ans?.Trim())}' -> {(pt != null ? $"({pt.Value.x},{pt.Value.y})" : "miss")} cache_n={cacheN} p={promptMs:0}ms ttft={ttftMs:0}ms total={totalMs:0}ms");
            return pt;
        }
        finally { SlotGate.Release(); }
    }

    internal static Task<(int x, int y)?> RefineCropAsync(string target, Bitmap shot, int gx, int gy, CancellationToken ct)
        => RefineCropCoreAsync(target, shot, gx, gy, ct, null, null);

    internal static Task<(int x, int y)?> RefineCropStreamingAsync(string target, Bitmap shot, int gx, int gy, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null)
        => RefineCropCoreAsync(target, shot, gx, gy, ct, onDelta, shouldStop);

    static async Task<(int x, int y)?> RefineCropCoreAsync(string target, Bitmap shot, int gx, int gy, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (!CloseupEnabled || !IsAvailable || shot == null || shot.Width <= 420 || shot.Height <= 260 || string.IsNullOrWhiteSpace(target))
            return null;
        if (IsSensitiveForeground()) return null;
        var vs = Actions.VirtualScreen;
        // 512x288 (16x9 patches of 32px = 144 tokens) keeps 1:1 native screen pixels with 0% aspect-ratio stretch distortion.
        int cw = Math.Min(shot.Width, 512);
        int ch = Math.Min(shot.Height, 288);
        int sx = Math.Clamp((int)Math.Round((gx - vs.Left) * shot.Width / (double)Math.Max(1, vs.Width) - cw / 2.0), 0, shot.Width - cw);
        int sy = Math.Clamp((int)Math.Round((gy - vs.Top) * shot.Height / (double)Math.Max(1, vs.Height) - ch / 2.0), 0, shot.Height - ch);
        byte[] cropBytes = CropJpegEnabled
            ? EncodeResizedJpegRegion(shot, new Rectangle(sx, sy, cw, ch), ConfiguredImageMaxTokens, 1.0)
            : EncodeResizedPngRegion(shot, new Rectangle(sx, sy, cw, ch), ConfiguredImageMaxTokens, 1.0);
        if (cropBytes == null || cropBytes.Length == 0) return null;
        ct.ThrowIfCancellationRequested();
        SuspendPrewarm(1500);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return null;
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;
            if (IsSensitiveForeground()) return null;
            ClearPrefillList();
            ClearWarmImage();
            string prompt = Head + mediaMarker + "\n" + Said + " click " + target.Trim() + Answer;
            var (ans, _, _, ms, ttftMs) = await CompleteStreamingAsync(prompt, cropBytes, 20, ct, onDelta, shouldStop).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var local = ParseNormalizedPoint(ans, sx, sy, cw, ch);
            if (local == null) return null;
            int rx = vs.Left + (int)Math.Round(local.Value.x * vs.Width / (double)shot.Width);
            int ry = vs.Top + (int)Math.Round(local.Value.y * vs.Height / (double)shot.Height);
            double shift1 = Math.Sqrt((rx - gx) * (double)(rx - gx) + (ry - gy) * (double)(ry - gy));
            // ZoomClick (arXiv:2512.05941) stage-2 confirmation: when stage 1 shifts >42 px from coarse guess
            // on small icons/buttons (skip wide text/compose fields), confirm with a native 1:1 352x192 crop
            // (11x6 = 66 patches, exact 32px grid so no upscaling/drift).
            bool isWideField = WideFieldRx.IsMatch(target);
            if (shift1 > 42 && shift1 <= 160 && !isWideField && shot.Width > 420 && shot.Height > 260)
            {
                int cw2 = Math.Min(shot.Width, 352), ch2 = Math.Min(shot.Height, 192);
                int sx2 = Math.Clamp((int)Math.Round(local.Value.x - cw2 / 2.0), 0, shot.Width - cw2);
                int sy2 = Math.Clamp((int)Math.Round(local.Value.y - ch2 / 2.0), 0, shot.Height - ch2);
                byte[] crop2 = CropJpegEnabled
                    ? EncodeResizedJpegRegion(shot, new Rectangle(sx2, sy2, cw2, ch2), ConfiguredImageMaxTokens, 1.0)
                    : EncodeResizedPngRegion(shot, new Rectangle(sx2, sy2, cw2, ch2), ConfiguredImageMaxTokens, 1.0);
                if (crop2 == null || crop2.Length == 0)
                {
                    Program.Log($"SwoopletClient closeup '{RedactLog(target)}' ({gx},{gy}) -> ({rx},{ry}) ({ms:0}ms ttft={ttftMs:0}ms)");
                    return (rx, ry);
                }
                ct.ThrowIfCancellationRequested();
                var (ans2, _, _, ms2, ttftMs2) = await CompleteStreamingAsync(prompt, crop2, 20, ct, onDelta, shouldStop).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var local2 = ParseNormalizedPoint(ans2, sx2, sy2, cw2, ch2);
                if (local2 != null)
                {
                    int rx2 = vs.Left + (int)Math.Round(local2.Value.x * vs.Width / (double)shot.Width);
                    int ry2 = vs.Top + (int)Math.Round(local2.Value.y * vs.Height / (double)shot.Height);
                    double shift2 = Math.Sqrt((rx2 - rx) * (double)(rx2 - rx) + (ry2 - ry) * (double)(ry2 - ry));
                    // Reject a stage-2 answer that leaves the tight crop or drifts far from stage 1.
                    bool insideCrop = local2.Value.x >= sx2 && local2.Value.x < sx2 + cw2 &&
                                      local2.Value.y >= sy2 && local2.Value.y < sy2 + ch2;
                    if (insideCrop && shift2 <= 64)
                    {
                        Program.Log($"SwoopletClient zoom2 '{RedactLog(target)}' ({gx},{gy})->({rx},{ry})->({rx2},{ry2}) ({ms + ms2:0}ms ttft={ttftMs:0}/{ttftMs2:0}ms)");
                        return (rx2, ry2);
                    }
                    Program.Log($"SwoopletClient zoom2-reject '{RedactLog(target)}' jump={shift2:0}px inside={insideCrop} -> keeping ({rx},{ry})");
                }
            }
            Program.Log($"SwoopletClient closeup '{RedactLog(target)}' ({gx},{gy}) -> ({rx},{ry}) ({ms:0}ms ttft={ttftMs:0}ms)");
            return (rx, ry);
        }
        finally { SlotGate.Release(); }
    }

    static async Task<string> ReadCappedStringAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
    {
        if (resp?.Content == null) return "";
        long? declared = resp.Content.Headers.ContentLength;
        if (declared.HasValue && declared.Value > maxBytes) return null;
        using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(declared.HasValue && declared.Value > 0 && declared.Value <= maxBytes ? (int)declared.Value : 4096);
        const int BufSize = 16 * 1024;
        byte[] buf = ArrayPool<byte>.Shared.Rent(BufSize);
        try
        {
            int total = 0;
            while (true)
            {
                int n = await stream.ReadAsync(buf.AsMemory(0, BufSize), ct).ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
                if (total > maxBytes) return null;
                ms.Write(buf, 0, n);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    static async IAsyncEnumerable<string> ReadSseDataAsync(Stream stream, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024, leaveOpen: true);
        while (true)
        {
            string line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) yield break;
            if (line.Length == 0 || line[0] == ':') continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            int start = 5;
            if (start < line.Length && line[start] == ' ') start++;
            if (start >= line.Length) continue;
            string data = line.Substring(start);
            yield return data;
            if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) yield break;
        }
    }

    static bool ParseCompletionJson(string json, out string text, out int cacheN, out double promptMs)
    {
        text = "";
        cacheN = 0;
        promptMs = 0;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return false; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String) text = c.GetString() ?? "";
            if (root.TryGetProperty("timings", out var t) && t.ValueKind == JsonValueKind.Object)
            {
                if (t.TryGetProperty("cache_n", out var cn) && cn.ValueKind == JsonValueKind.Number && cn.TryGetInt32(out int cnVal)) cacheN = cnVal;
                if (t.TryGetProperty("prompt_ms", out var pm) && pm.ValueKind == JsonValueKind.Number && pm.TryGetDouble(out double pmVal)) promptMs = pmVal;
            }
            return true;
        }
    }

    static async Task<HttpResponseMessage> TrySendCompletionAsync(HttpRequestMessage req, CancellationToken ct, CancellationToken timeoutToken)
    {
        try { return await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    static byte[] BuildCompletionPayload(string promptString, byte[] imageBytes, int nPredict)
    {
        int imageBytesLen = imageBytes != null ? imageBytes.Length : 0;
        int capacity = 512 + (imageBytesLen > 0 ? imageBytesLen + imageBytesLen / 3 : 0) + (promptString?.Length ?? 0);
        using var ms = new MemoryStream(Math.Max(1024, capacity));
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            if (imageBytesLen > 0)
            {
                writer.WritePropertyName("prompt");
                writer.WriteStartObject();
                writer.WriteString("prompt_string", promptString);
                writer.WritePropertyName("multimodal_data");
                writer.WriteStartArray();
                writer.WriteBase64StringValue(imageBytes);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteString("prompt", promptString);
            }
            writer.WriteNumber("temperature", 0);
            writer.WriteNumber("n_predict", nPredict);
            writer.WriteBoolean("cache_prompt", true);
            writer.WriteBoolean("stream", true);
            writer.WriteEndObject();
            writer.Flush();
        }
        return ms.ToArray();
    }

    static async Task<(string text, int cacheN, double promptMs, double totalMs, double ttftMs)> CompleteStreamingAsync(
        string promptString, byte[] png, int nPredict, CancellationToken ct,
        Action<string> onDelta = null, Func<string, bool> shouldStop = null)
    {
        promptString = PrivacyRedactor.RedactText(promptString ?? "");
        var sw = Stopwatch.StartNew();
        byte[] payloadBytes = BuildCompletionPayload(promptString, png, nPredict);
        using var body = new ByteArrayContent(payloadBytes);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/completion") { Content = body };
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Bound header wait and then idle body reads so a stalled local server can never hold SlotGate forever.
        const int StreamIdleMs = 20_000;
        reqCts.CancelAfter(60_000);
        using var resp = await TrySendCompletionAsync(req, ct, reqCts.Token).ConfigureAwait(false);
        if (resp == null || !resp.IsSuccessStatusCode)
            return (null, 0, 0, sw.Elapsed.TotalMilliseconds, sw.Elapsed.TotalMilliseconds);
        Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
        reqCts.CancelAfter(StreamIdleMs);
        string mediaType = resp.Content.Headers.ContentType?.MediaType;
        bool sse = mediaType != null && mediaType.IndexOf("event-stream", StringComparison.OrdinalIgnoreCase) >= 0;
        if (!sse)
        {
            string json;
            try { json = await ReadCappedStringAsync(resp, 8 * 1024 * 1024, reqCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { return (null, 0, 0, sw.Elapsed.TotalMilliseconds, sw.Elapsed.TotalMilliseconds); }
            catch (Exception ex) when (ex is HttpRequestException or IOException) { return (null, 0, 0, sw.Elapsed.TotalMilliseconds, sw.Elapsed.TotalMilliseconds); }
            double total = sw.Elapsed.TotalMilliseconds;
            if (json == null || !ParseCompletionJson(json, out string text0, out int cache0, out double prompt0))
                return (null, 0, 0, total, total);
            if (!string.IsNullOrEmpty(text0))
            {
                try { onDelta?.Invoke(text0); } catch { }
            }
            Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
            return (text0, cache0, prompt0, total, total);
        }
        var sb = new StringBuilder(256);
        int cacheN = 0;
        double promptMs = 0;
        double ttftMs = -1;
        long streamBytes = 0;
        bool failed = false;
        bool earlyStopped = false;
        long lastIdleReset = Environment.TickCount64;
        try
        {
            using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token).ConfigureAwait(false);
            await foreach (string data in ReadSseDataAsync(stream, reqCts.Token).ConfigureAwait(false))
            {
                long now = Environment.TickCount64;
                if (now - lastIdleReset >= 1000)
                {
                    reqCts.CancelAfter(StreamIdleMs);
                    lastIdleReset = now;
                }
                streamBytes += data.Length;
                if (streamBytes > 8 * 1024 * 1024) { earlyStopped = true; failed = true; break; }
                if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) break;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(data); }
                catch (JsonException) { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (root.TryGetProperty("error", out var err) && err.ValueKind != JsonValueKind.Null && err.ValueKind != JsonValueKind.Undefined)
                    {
                        failed = true;
                        break;
                    }
                    if (root.TryGetProperty("timings", out var t) && t.ValueKind == JsonValueKind.Object)
                    {
                        if (t.TryGetProperty("cache_n", out var cn) && cn.ValueKind == JsonValueKind.Number && cn.TryGetInt32(out int cnVal)) cacheN = cnVal;
                        if (t.TryGetProperty("prompt_ms", out var pm) && pm.ValueKind == JsonValueKind.Number && pm.TryGetDouble(out double pmVal)) promptMs = pmVal;
                    }
                    if (root.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                    {
                        string delta = c.GetString() ?? "";
                        if (delta.Length > 0)
                        {
                            if (ttftMs < 0) ttftMs = sw.Elapsed.TotalMilliseconds;
                            if (sb.Length + delta.Length > 1_000_000) { earlyStopped = true; failed = true; break; }
                            sb.Append(delta);
                            try { onDelta?.Invoke(delta); } catch { }
                            if (shouldStop != null && shouldStop(sb.ToString())) { earlyStopped = true; break; }
                        }
                    }
                    if (root.TryGetProperty("stop", out var st) && st.ValueKind == JsonValueKind.True)
                        break;
                }
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (reqCts.IsCancellationRequested && !ct.IsCancellationRequested) { earlyStopped = true; failed = true; }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { failed = true; }
        finally
        {
            if (earlyStopped)
            {
                try { reqCts.Cancel(); } catch { }
            }
        }
        double totalMs = sw.Elapsed.TotalMilliseconds;
        if (ttftMs < 0) ttftMs = totalMs;
        if (failed || (streamBytes == 0 && sb.Length == 0)) return (null, cacheN, promptMs, totalMs, ttftMs);
        Interlocked.Exchange(ref lastUseTick, Environment.TickCount64);
        return (sb.ToString(), cacheN, promptMs, totalMs, ttftMs);
    }

    static Task<(string text, int cacheN, double promptMs, double totalMs)> CompleteAsync(
        string promptString, byte[] png, int nPredict, CancellationToken ct)
    {
        return CompleteLegacyAsync(promptString, png, nPredict, ct);
    }

    static async Task<(string text, int cacheN, double promptMs, double totalMs)> CompleteLegacyAsync(
        string promptString, byte[] png, int nPredict, CancellationToken ct)
    {
        var (text, cacheN, promptMs, totalMs, _) = await CompleteStreamingAsync(promptString, png, nPredict, ct).ConfigureAwait(false);
        return (text, cacheN, promptMs, totalMs);
    }

    internal static Task<(string text, double ms)> AnswerQuestionAsync(string question, byte[] jpeg, CancellationToken ct)
        => AnswerQuestionCoreAsync(question, jpeg, ct, null, null);

    internal static Task<(string text, double ms)> AnswerQuestionStreamingAsync(string question, byte[] jpeg, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null)
        => AnswerQuestionCoreAsync(question, jpeg, ct, onDelta, shouldStop);

    static async Task<(string text, double ms)> AnswerQuestionCoreAsync(string question, byte[] jpeg, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(question)) return ("", 0);
        if (IsSensitiveForeground()) return ("", 0);
        byte[] imageBytes = null;
        if (jpeg != null && jpeg.Length > 0)
        {
            try
            {
                using var ms = new MemoryStream(jpeg);
                using var bmp = new Bitmap(ms);
                imageBytes = CropJpegEnabled
                    ? EncodeResizedJpeg(bmp, ConfiguredImageMaxTokens)
                    : EncodeResizedPng(bmp, ConfiguredImageMaxTokens);
            }
            catch { }
        }
        ct.ThrowIfCancellationRequested();
        SuspendPrewarm(1500);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return ("", 0);
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return ("", 0);
            if (IsSensitiveForeground()) return ("", 0);
            ClearPrefillList();
            ClearWarmImage();
            string sys = "<|im_start|>system\nAnswer concisely in 1-2 short sentences using what you see. No markdown.<|im_end|>\n<|im_start|>user\n";
            string prompt = sys + (imageBytes != null ? mediaMarker + "\n" : "") + question.Trim() + Answer;
            var (ans, _, _, ms, ttftMs) = await CompleteStreamingAsync(prompt, imageBytes, 96, ct, onDelta, shouldStop).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Program.Log($"SwoopletClient answer ({ms:0}ms ttft={ttftMs:0}ms): {RedactLog(ans?.Trim(), 200)}");
            return ((ans ?? "").Trim(), ms);
        }
        finally { SlotGate.Release(); }
    }

    internal static Task<(string text, double ms)> WriteTextAsync(string instruction, CancellationToken ct)
        => WriteTextCoreAsync(instruction, ct, null, null);

    internal static Task<(string text, double ms)> WriteTextStreamingAsync(string instruction, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop = null)
        => WriteTextCoreAsync(instruction, ct, onDelta, shouldStop);

    static async Task<(string text, double ms)> WriteTextCoreAsync(string instruction, CancellationToken ct, Action<string> onDelta, Func<string, bool> shouldStop)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(instruction)) return ("", 0);
        if (IsSensitiveForeground()) return ("", 0);
        SuspendPrewarm(1500);
        await SlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsSensitiveForeground()) return ("", 0);
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return ("", 0);
            if (IsSensitiveForeground()) return ("", 0);
            ClearPrefillList();
            ClearWarmImage();
            string sys = "<|im_start|>system\nWrite only the requested text, concise, no intro, no markdown.<|im_end|>\n<|im_start|>user\n";
            var (ans, _, _, ms, ttftMs) = await CompleteStreamingAsync(sys + instruction.Trim() + Answer, null, 200, ct, onDelta, shouldStop).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Program.Log($"SwoopletClient write ({ms:0}ms ttft={ttftMs:0}ms): len={ans?.Length ?? 0}");
            return ((ans ?? "").Trim(), ms);
        }
        finally { SlotGate.Release(); }
    }

    internal static void Shutdown()
    {
        ClearPrefillList();
        ClearWarmImage();
        lock (PngGate) { lastPngSig = null; lastPngBytes = null; lastPngW = lastPngH = lastPngBlocks = 0; }
        lock (StderrTail) StderrTail.Clear();
        lock (ProcGate)
        {
            if (serverProc != null)
            {
                try { if (!serverProc.HasExited) serverProc.Kill(true); } catch { }
                try { serverProc.WaitForExit(500); } catch { }
                try { serverProc.Dispose(); } catch { }
                serverProc = null;
            }
        }
    }
}
