using System.Diagnostics;
using System.Drawing;

namespace Lightning;

/// <summary>Quick local hardware microbenchmark (DXGI vs GDI, TilePlayer depth/speed, MediaBridge SMTC).</summary>
internal static class BenchRunner
{
    internal static int Run()
    {
        try
        {
            var vs = Actions.VirtualScreen;
            // Warm DXGI once.
            var (warm, fb0) = DxgiCapture.TryCapture(vs, skipIfUnchanged: false);
            warm?.Dispose();
            Program.Log($"[bench] DXGI init fellBack={fb0} vs={vs.Width}x{vs.Height}");
            Console.WriteLine($"DXGI_INIT fellBack={fb0} vs={vs.Width}x{vs.Height}");

            var sw = Stopwatch.StartNew();
            int dxOk = 0;
            for (int i = 0; i < 10; i++)
            {
                var (b, fb) = DxgiCapture.TryCapture(new Rectangle(0, 0, Math.Min(485, vs.Width), Math.Min(485, vs.Height)), skipIfUnchanged: false);
                if (!fb && b != null) dxOk++;
                b?.Dispose();
            }
            double dxRoiMs = sw.Elapsed.TotalMilliseconds / 10.0;

            sw.Restart();
            int skipCount = 0;
            for (int i = 0; i < 50; i++)
            {
                var (b, fb) = DxgiCapture.TryCapture(vs, skipIfUnchanged: true);
                if (!fb && b == null) skipCount++;
                b?.Dispose();
            }
            double dxSkipUs = (sw.Elapsed.TotalMilliseconds * 1000.0) / 50.0;
            Console.WriteLine($"DXGI_ROI_MS={dxRoiMs:0.00} ok={dxOk}/10 | DXGI_NOCHANGE_US={dxSkipUs:0.0} skipped={skipCount}/50");

            // TilePlayer synthetic 2048 search throughput.
            int[] board = [2, 4, 8, 16, 32, 64, 128, 256, 4, 8, 16, 32, 0, 0, 0, 0];
            sw.Restart();
            int totalNodes = 0;
            int lastDir = -1;
            for (int i = 0; i < 20; i++)
                lastDir = TilePlayer.ChooseMove(board, fast: true, out totalNodes);
            double tpMs = sw.Elapsed.TotalMilliseconds / 20.0;
            Console.WriteLine($"TILEPLAYER_FAST_MS={tpMs:0.00} dir={lastDir} nodes={totalNodes}");

            sw.Restart();
            var media = MediaBridge.GetSnapshotAsync().GetAwaiter().GetResult();
            double smtcMs = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine($"SMTC_MS={smtcMs:0.0} active={(media != null ? media.ToCompactLine() : "none")}");

            // SemanticGate (Kinglet ONNX CPU) accuracy + latency check.
            if (SemanticGate.IsAvailable)
            {
                float[] qWarm = SemanticGate.Embed("look for meme videos");
                string[] cands = ["Search", "Home", "Shorts", "Mute", "Close tab", "Delete", "Send", "Download"];
                sw.Restart();
                string bestLabel = "";
                float bestCos = -2F;
                foreach (string c in cands)
                {
                    float sim = SemanticGate.Cosine(qWarm, SemanticGate.Embed(c));
                    if (sim > bestCos) { bestCos = sim; bestLabel = c; }
                }
                double kgMs = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                _ = SemanticGate.Embed("mute the youtube audio right now");
                double qMs = sw.Elapsed.TotalMilliseconds;
                Console.WriteLine($"KINGLET_ONNX query_ms={qMs:0.00} rank8_cold_ms={kgMs:0.00} top1='{bestLabel}' cos={bestCos:0.000}");
            }
            else
            {
                Console.WriteLine("KINGLET_ONNX unavailable");
            }

            DxgiCapture.Shutdown();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("BENCH_FAIL=" + ex.Message);
            return 1;
        }
    }
}
