using System.Drawing;
using System.Net.Http;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// While the cloud planner is thinking, prefills the current 1280px JPEG into local Ollama's KV cache
/// (num_predict=1) ONLY if Ollama is already warm, and remembers the exact bytes + 64x36 signature so
/// Model.GroundAsync hits the KV prefix instead of re-encoding the image (~1,100 ms -> ~20-50 ms).
/// Tolerates sparse desktop noise (blinking caret, clock ticks) via a 0.5% cell threshold.
/// </summary>
internal static class ClickPrewarm
{
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(10) };
    static readonly object Gate = new();
    static byte[] warmJpeg;
    static byte[] warmSig;
    static int warmW, warmH;
    static long warmAtTick;
    static CancellationTokenSource activeCts;

    internal static void Clear()
    {
        CancellationTokenSource cts;
        lock (Gate)
        {
            cts = activeCts;
            activeCts = null;
            warmJpeg = null;
            warmSig = null;
            warmW = warmH = 0;
            warmAtTick = 0;
        }
        try { cts?.Cancel(); } catch { }
    }

    internal static byte[] ComputeThumb64x36(Bitmap bmp)
    {
        if (bmp == null) return null;
        Bitmap owned = null;
        try
        {
            int w = bmp.Width, h = bmp.Height;
            if (w <= 0 || h <= 0) return null;
            var pf = bmp.PixelFormat;
            int bpp;
            System.Drawing.Imaging.PixelFormat lockPf;
            Bitmap src = bmp;
            if (pf == System.Drawing.Imaging.PixelFormat.Format24bppRgb)
            {
                lockPf = pf;
                bpp = 3;
            }
            else if (pf == System.Drawing.Imaging.PixelFormat.Format32bppArgb ||
                     pf == System.Drawing.Imaging.PixelFormat.Format32bppRgb)
            {
                lockPf = pf;
                bpp = 4;
            }
            else
            {
                owned = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(owned))
                    g.DrawImage(bmp, 0, 0, w, h);
                src = owned;
                lockPf = System.Drawing.Imaging.PixelFormat.Format32bppArgb;
                bpp = 4;
            }
            var data = src.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, lockPf);
            try
            {
                var sig = new byte[64 * 36];
                Span<int> xs0 = stackalloc int[64];
                Span<int> xs1 = stackalloc int[64];
                int dx = Math.Max(0, w / 256);
                int dy = Math.Max(0, h / 144);
                for (int x = 0; x < 64; x++)
                {
                    int cx = (int)((x + 0.5) * w / 64.0);
                    xs0[x] = Math.Clamp(cx - dx, 0, w - 1);
                    xs1[x] = Math.Clamp(cx + dx, 0, w - 1);
                }
                unsafe
                {
                    byte* basePtr = (byte*)data.Scan0;
                    int stride = data.Stride;
                    if (bpp == 4)
                    {
                        // Common 32bpp screen path: one 32-bit load per sample instead of three byte loads.
                        for (int y = 0; y < 36; y++)
                        {
                            int cy = (int)((y + 0.5) * h / 36.0);
                            uint* pRow0 = (uint*)(basePtr + (long)Math.Clamp(cy - dy, 0, h - 1) * stride);
                            uint* pRow1 = (uint*)(basePtr + (long)Math.Clamp(cy + dy, 0, h - 1) * stride);
                            int dst = y * 64;
                            // 4-point sub-cell average cuts thin-UI blind spots while smoothing 1px caret flicker.
                            for (int x = 0; x < 64; x++)
                            {
                                int i0 = xs0[x], i1 = xs1[x];
                                uint p0 = pRow0[i0], p1 = pRow0[i1], p2 = pRow1[i0], p3 = pRow1[i1];
                                int b0 = (int)(p0 & 0xFF), g0 = (int)((p0 >> 8) & 0xFF), r0 = (int)((p0 >> 16) & 0xFF);
                                int b1 = (int)(p1 & 0xFF), g1 = (int)((p1 >> 8) & 0xFF), r1 = (int)((p1 >> 16) & 0xFF);
                                int b2 = (int)(p2 & 0xFF), g2 = (int)((p2 >> 8) & 0xFF), r2 = (int)((p2 >> 16) & 0xFF);
                                int b3 = (int)(p3 & 0xFF), g3 = (int)((p3 >> 8) & 0xFF), r3 = (int)((p3 >> 16) & 0xFF);
                                int l0 = (r0 * 77 + g0 * 150 + b0 * 29) >> 8;
                                int l1 = (r1 * 77 + g1 * 150 + b1 * 29) >> 8;
                                int l2 = (r2 * 77 + g2 * 150 + b2 * 29) >> 8;
                                int l3 = (r3 * 77 + g3 * 150 + b3 * 29) >> 8;
                                int l = (l0 + l1 + l2 + l3) >> 2;
                                // Smooth chroma bias: luminance alone treats a gray->blue toggle of equal luma as
                                // identical, letting warm JPEG/PNG caches serve a stale frame. A continuous bias
                                // (no hard threshold to flap on noise) catches strong hue changes while small
                                // dithering stays well inside IsVisuallySame's 12-level tolerance.
                                int rb = ((r0 + r1 + r2 + r3) - (b0 + b1 + b2 + b3)) >> 2;
                                int bias = rb / 8;
                                sig[dst + x] = (byte)Math.Clamp(l + bias, 0, 255);
                            }
                        }
                    }
                    else
                    {
                        for (int y = 0; y < 36; y++)
                        {
                            int cy = (int)((y + 0.5) * h / 36.0);
                            byte* row0 = basePtr + (long)Math.Clamp(cy - dy, 0, h - 1) * stride;
                            byte* row1 = basePtr + (long)Math.Clamp(cy + dy, 0, h - 1) * stride;
                            int dst = y * 64;
                            for (int x = 0; x < 64; x++)
                            {
                                int i0 = xs0[x] * 3, i1 = xs1[x] * 3;
                                int b0 = row0[i0], g0 = row0[i0 + 1], r0 = row0[i0 + 2];
                                int b1 = row0[i1], g1 = row0[i1 + 1], r1 = row0[i1 + 2];
                                int b2 = row1[i0], g2 = row1[i0 + 1], r2 = row1[i0 + 2];
                                int b3 = row1[i1], g3 = row1[i1 + 1], r3 = row1[i1 + 2];
                                int l0 = (r0 * 77 + g0 * 150 + b0 * 29) >> 8;
                                int l1 = (r1 * 77 + g1 * 150 + b1 * 29) >> 8;
                                int l2 = (r2 * 77 + g2 * 150 + b2 * 29) >> 8;
                                int l3 = (r3 * 77 + g3 * 150 + b3 * 29) >> 8;
                                int l = (l0 + l1 + l2 + l3) >> 2;
                                int rb = ((r0 + r1 + r2 + r3) - (b0 + b1 + b2 + b3)) >> 2;
                                int bias = rb / 8;
                                sig[dst + x] = (byte)Math.Clamp(l + bias, 0, 255);
                            }
                        }
                    }
                }
                return sig;
            }
            finally { src.UnlockBits(data); }
        }
        catch { return null; }
        finally { owned?.Dispose(); }
    }

    /// <summary>True when &gt;99.5% of 64x36 cells agree within 12 intensity levels (ignores carets/clock ticks).</summary>
    internal static bool IsVisuallySame(byte[] a, byte[] b, double maxChangedFrac = 0.005)
    {
        if (a == null || b == null || a.Length != b.Length || a.Length == 0) return false;
        int len = a.Length;
        if (double.IsNaN(maxChangedFrac) || maxChangedFrac < 0) return false;
        int maxAllowed;
        if (maxChangedFrac >= 1)
        {
            maxAllowed = len;
        }
        else
        {
            maxAllowed = (int)Math.Floor(len * maxChangedFrac);
            if (maxAllowed < 0) maxAllowed = 0;
            if (maxAllowed > len) maxAllowed = len;
            while (maxAllowed < len && (maxAllowed + 1) / (double)len <= maxChangedFrac) maxAllowed++;
            while (maxAllowed > 0 && maxAllowed / (double)len > maxChangedFrac) maxAllowed--;
        }
        int changed = 0;
        int i = 0;
        int vecCount = Vector<byte>.Count;
        if (Vector.IsHardwareAccelerated && len >= vecCount)
        {
            Vector<byte> v12 = new Vector<byte>(12);
            int last = len - vecCount;
            for (; i <= last; i += vecCount)
            {
                Vector<byte> va = new Vector<byte>(a, i);
                Vector<byte> vb = new Vector<byte>(b, i);
                Vector<byte> diff = Vector.Max(va, vb) - Vector.Min(va, vb);
                Vector<byte> mask = Vector.GreaterThan(diff, v12);
                if (mask == Vector<byte>.Zero) continue;
                for (int k = 0; k < vecCount; k++)
                {
                    if (mask[k] == 0) continue;
                    if (++changed > maxAllowed) return false;
                }
            }
        }
        for (; i < len; i++)
        {
            int d = a[i] - b[i];
            if (d < 0) d = -d;
            if (d <= 12) continue;
            if (++changed > maxAllowed) return false;
        }
        return true;
    }

    internal static void Trigger(Bitmap shot, byte[] sig64x36)
        => TriggerCore(shot, sig64x36, null);

    internal static void Trigger(Bitmap shot, byte[] sig64x36, byte[] preEncodedJpeg)
        => TriggerCore(shot, sig64x36, preEncodedJpeg);

    static void TriggerCore(Bitmap shot, byte[] sig64x36, byte[] preEncodedJpeg)
    {
        if (!ScreenConsent.IsAllowed) { Clear(); return; }
        if (shot == null || sig64x36 == null || !Model.Online || string.IsNullOrEmpty(Model.VisionModel)) return;
        int sw = shot.Width, sh = shot.Height;
        if (sw <= 0 || sh <= 0) return;
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
        {
            Clear();
            return;
        }
        // Never wake Ollama if an external CLI or API planner is primary and user didn't opt into keeping Ollama warm.
        if ((Model.HasExternalCli || Model.HasExternalApiKey) && Environment.GetEnvironmentVariable("FEATHER_PREWARM_OLLAMA") != "1") return;
        CancellationTokenSource cts;
        CancellationTokenSource old;
        lock (Gate)
        {
            if (warmSig != null && warmW == sw && warmH == sh &&
                Environment.TickCount64 - warmAtTick < 10_000 && IsVisuallySame(warmSig, sig64x36))
                return;
            old = activeCts;
            cts = new CancellationTokenSource();
            activeCts = cts;
        }
        try { old?.Cancel(); } catch { }
        // Snapshot the caller's signature array before any await so a reused/pooled buffer cannot
        // mutate the signature that gets published with the warmed JPEG bytes.
        byte[] sig = (byte[])sig64x36.Clone();
        byte[] jpeg;
        try
        {
            int ew = Math.Min(1280, sw);
            int eh = Math.Max(1, (int)Math.Round(sh * (ew / (double)sw)));
            if (preEncodedJpeg != null && preEncodedJpeg.Length > 0 &&
                TryGetJpegSize(preEncodedJpeg, out int jw, out int jh) && jw == ew && jh == eh)
                jpeg = preEncodedJpeg;
            else
                jpeg = LiveContext.EncodeJpeg(shot, 1280, 78);
        }
        catch
        {
            lock (Gate) { if (activeCts == cts) activeCts = null; }
            cts.Dispose();
            return;
        }
        if (jpeg == null || jpeg.Length == 0 || cts.IsCancellationRequested)
        {
            lock (Gate) { if (activeCts == cts) activeCts = null; }
            cts.Dispose();
            return;
        }
        CancellationToken ct = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                if (ct.IsCancellationRequested) return;
                string b64 = Convert.ToBase64String(jpeg);
                var body = new
                {
                    model = Model.VisionModel,
                    stream = false,
                    keep_alive = "30m",
                    messages = new object[] { new { role = "user", content = "OK", images = new[] { b64 } } },
                    options = new { temperature = 0, num_predict = 1, num_ctx = 4096 },
                };
                if (!ScreenConsent.IsAllowed || ct.IsCancellationRequested ||
                    (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))) return;
                using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                using var req = new HttpRequestMessage(HttpMethod.Post, Model.Base + "/api/chat") { Content = content };
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode || ct.IsCancellationRequested) return;
                bool published = false;
                lock (Gate)
                {
                    // A Clear() or newer Trigger() supersedes this request; never republish stale bytes after it.
                    if (activeCts == cts)
                    {
                        warmJpeg = jpeg;
                        warmSig = sig;
                        warmW = sw;
                        warmH = sh;
                        warmAtTick = Environment.TickCount64;
                        published = true;
                    }
                }
                if (published)
                    Program.Log($"ClickPrewarm KV-warmed ({jpeg.Length / 1024} KB)");
            }
            catch { }
            finally
            {
                lock (Gate) { if (activeCts == cts) activeCts = null; }
                cts.Dispose();
            }
        });
    }

    static bool TryGetJpegSize(byte[] jpeg, out int width, out int height)
    {
        width = height = 0;
        if (jpeg == null || jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return false;
        int i = 2;
        while (i + 4 <= jpeg.Length)
        {
            if (jpeg[i] != 0xFF) { i++; continue; }
            byte marker = jpeg[i + 1];
            if (marker == 0xFF) { i++; continue; }
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { i += 2; continue; }
            if (marker == 0xD9 || marker == 0xDA) return false;
            int len = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (len < 2 || i + 2 + len > jpeg.Length) return false;
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (len < 7 || i + 9 > jpeg.Length) return false;
                height = (jpeg[i + 5] << 8) | jpeg[i + 6];
                width = (jpeg[i + 7] << 8) | jpeg[i + 8];
                return width > 0 && height > 0;
            }
            i += 2 + len;
        }
        return false;
    }

    internal static byte[] GetMatchingWarmJpeg(byte[] sig64, int width, int height)
    {
        if (sig64 == null || !ScreenConsent.IsAllowed) return null;
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
        {
            Clear();
            return null;
        }
        lock (Gate)
        {
            if (warmJpeg != null && warmSig != null && warmW == width && warmH == height &&
                Environment.TickCount64 - warmAtTick < 12_000 &&
                IsVisuallySame(warmSig, sig64))
                return warmJpeg;
            return null;
        }
    }

    internal static byte[] GetMatchingWarmJpeg(Bitmap currentShot)
    {
        if (currentShot == null || !ScreenConsent.IsAllowed) return null;
        if (Actions.ForegroundWindowOverride == null && PrivacyAppPolicy.IsForegroundSensitive(Actions.ForegroundWindow()))
        {
            Clear();
            return null;
        }
        byte[] sig = ComputeThumb64x36(currentShot);
        if (sig == null) return null;
        return GetMatchingWarmJpeg(sig, currentShot.Width, currentShot.Height);
    }
}
