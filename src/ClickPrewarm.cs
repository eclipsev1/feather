using System.Drawing;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Lightning;

/// <summary>
/// Ported from deegolol/echo's ScreenStream/ClickPrewarm pattern.
/// While the cloud planner is thinking, prefills the current 1280px JPEG into local Ollama's KV cache
/// (num_predict=1) ONLY if Ollama is already warm, and remembers the exact bytes + 64x36 signature so
/// Model.GroundAsync hits the KV prefix instead of re-encoding the image (~1,100 ms -> ~20-50 ms).
/// Tolerates sparse desktop noise (blinking caret, clock ticks) via Echo's 0.5% cell threshold.
/// </summary>
internal static class ClickPrewarm
{
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(10) };
    static readonly object Gate = new();
    static byte[] warmJpeg;
    static byte[] warmSig;
    static long warmAtTick;
    static CancellationTokenSource activeCts;

    internal static byte[] ComputeThumb64x36(Bitmap bmp)
    {
        if (bmp == null) return null;
        try
        {
            using var small = new Bitmap(64, 36);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.DrawImage(bmp, 0, 0, 64, 36);
            }
            var data = small.LockBits(new Rectangle(0, 0, 64, 36), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                var sig = new byte[64 * 36];
                unsafe
                {
                    byte* basePtr = (byte*)data.Scan0;
                    for (int y = 0; y < 36; y++)
                    {
                        byte* row = basePtr + y * data.Stride;
                        for (int x = 0; x < 64; x++)
                        {
                            int idx = x * 4;
                            sig[y * 64 + x] = (byte)((row[idx + 2] * 77 + row[idx + 1] * 150 + row[idx] * 29) >> 8);
                        }
                    }
                }
                return sig;
            }
            finally { small.UnlockBits(data); }
        }
        catch { return null; }
    }

    /// <summary>True when &gt;99.5% of 64x36 cells agree within 12 intensity levels (ignores carets/clock ticks).</summary>
    internal static bool IsVisuallySame(byte[] a, byte[] b, double maxChangedFrac = 0.005)
    {
        if (a == null || b == null || a.Length != b.Length || a.Length == 0) return false;
        int changed = 0;
        for (int i = 0; i < a.Length; i++)
            if (Math.Abs(a[i] - b[i]) > 12) changed++;
        return (changed / (double)a.Length) <= maxChangedFrac;
    }

    internal static void Trigger(Bitmap shot, byte[] sig64x36)
    {
        if (shot == null || sig64x36 == null || !Model.Online || string.IsNullOrEmpty(Model.VisionModel)) return;
        // Never wake Ollama if an external CLI or API planner is primary and user didn't opt into keeping Ollama warm.
        if ((Model.HasExternalCli || Model.HasExternalApiKey) && Environment.GetEnvironmentVariable("FEATHER_PREWARM_OLLAMA") != "1") return;
        lock (Gate)
        {
            if (warmSig != null && Environment.TickCount64 - warmAtTick < 10_000 && IsVisuallySame(warmSig, sig64x36))
                return;
            try { activeCts?.Cancel(); } catch { }
            activeCts = new CancellationTokenSource();
        }
        byte[] jpeg;
        try { jpeg = LiveContext.EncodeJpeg(shot, 1280, 78); }
        catch { return; }
        CancellationToken ct;
        lock (Gate) ct = activeCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                string b64 = Convert.ToBase64String(jpeg);
                var body = new
                {
                    model = Model.VisionModel,
                    stream = false,
                    keep_alive = "30m",
                    messages = new object[] { new { role = "user", content = "OK", images = new[] { b64 } } },
                    options = new { temperature = 0, num_predict = 1, num_ctx = 4096 },
                };
                using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                using var resp = await Http.PostAsync(Model.Base + "/api/chat", content, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return;
                lock (Gate)
                {
                    warmJpeg = jpeg;
                    warmSig = sig64x36;
                    warmAtTick = Environment.TickCount64;
                }
                Program.Log($"ClickPrewarm KV-warmed ({jpeg.Length / 1024} KB)");
            }
            catch { }
        }, ct);
    }

    internal static byte[] GetMatchingWarmJpeg(Bitmap currentShot)
    {
        byte[] sig = ComputeThumb64x36(currentShot);
        if (sig == null) return null;
        lock (Gate)
        {
            if (warmJpeg != null && warmSig != null &&
                Environment.TickCount64 - warmAtTick < 12_000 &&
                IsVisuallySame(warmSig, sig))
                return warmJpeg;
            return null;
        }
    }
}
