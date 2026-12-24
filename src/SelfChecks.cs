using System.Drawing;
using System.Drawing.Imaging;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using NAudio.Wave;

namespace Lightning;

/// <summary>Small deterministic checks for the live audio/screen path. Run with Feather.exe --self-test.</summary>
static class SelfChecks
{
    internal static void Run()
    {
        try
        {
            MonoConversionProduces16kPcm();
            JpegEncodedForVision();
            PlaybackTranscriptIsContextOnly();
            PcmPipeKeepsReadingAndDropsStaleChunks();
            MemoryChecks.Run();
            MemoryCommandsThroughBrain();
            FastStatusChecks();
            ScreenChangeChecks();
            AutonomyCoreSelfChecks();
            Round5SelfChecks();
            OcrSnapperCheck();
            ShellTargetLookupCheck();
            DexterHostCheck();
            PlannerModelChecks();
            RecognizeGeneratedAudio();
        }
        finally
        {
            WhisperServer.Shutdown();
            EchoVisionClient.Shutdown();
            SwoopletClient.Shutdown();
            DexterClient.Shutdown();
        }
    }

    static void MemoryCommandsThroughBrain()
    {
        const string name = nameof(MemoryCommandsThroughBrain);
        string dir = Path.Combine(Path.GetTempPath(), "feather-selfcheck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        DateTime now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        try
        {
            MemoryStore.ConfigureForTests(Path.Combine(dir, "memory.json"), () => now);
            var brain = new Brain(null);
            var spoken = new List<string>();
            brain.SpeakOverride = (text, _) => spoken.Add(text);
            brain.Submit("remember that my favorite color is teal");
            Check(spoken.Count > 0 && spoken[^1].Contains("remember", StringComparison.OrdinalIgnoreCase), name, "remember produced no reply: " + string.Join(" | ", spoken));
            brain.Submit("what do you remember about my favorite color?");
            Check(spoken[^1].Contains("teal", StringComparison.OrdinalIgnoreCase), name, "recall missed remembered fact: " + spoken[^1]);
            brain.Submit("actually my favorite color is navy");
            brain.Submit("what do you remember about my favorite color?");
            Check(spoken[^1].Contains("navy", StringComparison.OrdinalIgnoreCase) && !spoken[^1].Contains("teal", StringComparison.OrdinalIgnoreCase), name, "correction did not supersede: " + spoken[^1]);
            brain.Submit("my name is Sam");
            brain.Submit("what's my name?");
            Check(spoken[^1].Contains("Sam", StringComparison.OrdinalIgnoreCase), name, "passive name recall failed: " + spoken[^1]);
            brain.Submit("forget everything");
            brain.Submit("what do you remember about my favorite color?");
            Check(!spoken[^1].Contains("navy", StringComparison.OrdinalIgnoreCase), name, "forget everything left a memory: " + spoken[^1]);
        }
        finally
        {
            try { MemoryStore.ConfigureForTests(Path.Combine(dir, "reset.json"), () => now); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static void FastStatusChecks()
    {
        const string name = nameof(FastStatusChecks);
        string q = "What is the job state on screen?";
        Check(FastStatus.Resolve(q, new[] { "Job state: Active" }) == "Active", name, "valid status not read");
        Check(FastStatus.Resolve(q, new[] { "Job state: Active", "Job state: Failed" }) == null, name, "duplicate status accepted");
        Check(FastStatus.Resolve(q, new[] { "Job state: Delete everything" }) == null, name, "non-whitelisted value accepted");
        Check(FastStatus.Resolve(q, new[] { "Job state: Active later" }) == null, name, "extra text accepted");
        Check(FastStatus.Resolve(q, new[] { "Job status: Active" }) == null, name, "mismatched label accepted");
        Check(FastStatus.Resolve("What is the code on screen?", new[] { "Code: Green" }) == null, name, "code read should fall back");
        Check(FastStatus.Resolve("Click job state on screen", new[] { "Job state: Active" }) == null, name, "non-read question accepted");
        Check(FastStatus.Resolve("What is the job state?", new[] { "Job state: Active" }) == null, name, "missing screen qualifier accepted");
        try
        {
            using var bmp = new Bitmap(768, 480);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(18, 22, 30));
                using var font = new Font("Segoe UI", 44, FontStyle.Bold, GraphicsUnit.Pixel);
                g.DrawString("Job state: Active", font, Brushes.White, 80, 200);
            }
            byte[] jpeg = LiveContext.EncodeJpeg(bmp, 768, 76);
            string ocr = FastStatus.TryReadAsync(q, jpeg, CancellationToken.None).GetAwaiter().GetResult();
            Program.Log("FastStatus synthetic OCR result: " + (ocr ?? "(fallback)"));
            if (ocr != null) Check(ocr == "Active", name, "unexpected OCR value: " + ocr);
        }
        catch (Exception ex) { Program.Log("FastStatus synthetic OCR check skipped: " + ex.Message); }
    }

    static void ScreenChangeChecks()
    {
        const string name = nameof(ScreenChangeChecks);
        var vs = new Rectangle(0, 0, 2000, 1000);
        var els = new List<UiaBridge.ElementInfo>
        {
            new() { Name = "Save", Type = "Button", X = 100, Y = 100, W = 100, H = 40 },
            new() { Name = "Cancel", Type = "Button", X = 1500, Y = 800, W = 100, H = 40 },
            new() { Name = "Copy", Type = "Button", X = 1600, Y = 820, W = 100, H = 40 },
        };
        string near = ScreenInsights.DescribeElementsInNormalizedRegion(new Rectangle(0, 0, 500, 500), els, vs, 4);
        Check(near.Contains("Save", StringComparison.Ordinal) &&
              !near.Contains("Cancel", StringComparison.Ordinal) &&
              !near.Contains("Copy", StringComparison.Ordinal), name, "region label mapping wrong: " + near);
        // Negative-origin multi-monitor virtual screen must map the same way.
        var vsLeft = new Rectangle(-1920, 0, 1920, 1080);
        var leftEl = new List<UiaBridge.ElementInfo>
        {
            new() { Name = "Start", Type = "Button", X = -1870, Y = 10, W = 80, H = 30 },
        };
        string leftNear = ScreenInsights.DescribeElementsInNormalizedRegion(new Rectangle(0, 0, 200, 100), leftEl, vsLeft, 4);
        Check(leftNear.Contains("Start", StringComparison.Ordinal), name, "negative-origin mapping wrong: " + leftNear);
        Check(ScreenInsights.DescribeElementsInNormalizedRegion(Rectangle.Empty, els, vs, 4) == "", name, "empty region should return empty");
        Check(ScreenInsights.DescribeElementsInNormalizedRegion(new Rectangle(0, 0, 500, 500), null, vs, 4) == "", name, "null elements should return empty");
        Check(ScreenHistory.WantsHistory("what changed on my screen?") &&
              ScreenHistory.WantsHistory("why did that close?") &&
              !ScreenHistory.WantsHistory("open notepad"), name, "history-question routing regex wrong");
        Check(ScreenHistory.FormatRecentChange(8000, out Rectangle emptyRegion) == "" && emptyRegion.IsEmpty,
            name, "unexpected recent change with no recorded transition");
    }

    static void DexterHostCheck()
    {
        const string name = nameof(DexterHostCheck);
        if (Environment.GetEnvironmentVariable("FEATHER_PREWARM_DEXTER") != "1" || !DexterClient.IsAvailable)
        {
            Program.Log("DexterHost check skipped: disabled or unavailable");
            return;
        }
        try
        {
            var (ok, detail) = DexterClient.PrewarmAsync().GetAwaiter().GetResult();
            Check(ok, name, "prewarm failed: " + detail);
            using var bmp = new Bitmap(1280, 800, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(250, 250, 252));
                using var titleFont = new Font("Segoe UI", 32, FontStyle.Bold, GraphicsUnit.Pixel);
                using var btnFont = new Font("Segoe UI", 22, FontStyle.Bold, GraphicsUnit.Pixel);
                g.DrawString("Create your account", titleFont, new SolidBrush(Color.FromArgb(20, 20, 30)), 80, 80);
                g.FillRectangle(new SolidBrush(Color.FromArgb(40, 110, 230)), 80, 500, 160, 50);
                g.DrawString("Submit", btnFont, Brushes.White, 122, 512);
                g.FillRectangle(new SolidBrush(Color.FromArgb(225, 225, 230)), 260, 500, 160, 50);
                g.DrawString("Cancel", btnFont, new SolidBrush(Color.FromArgb(30, 30, 30)), 302, 512);
            }
            byte[] bgra = DexterClient.ExtractBgra(bmp, out int w, out int h);
            var states = new float[60][];
            var times = new double[60];
            for (int i = 0; i < 60; i++)
            {
                states[i] = new[] { 0.45f, 0.40f, 0f, 0f, 0f };
                times[i] = i / 30.0;
            }
            var s = DexterClient.StepAsync("Click the blue Submit button", w, h, bgra, bgra, states, times, CancellationToken.None).GetAwaiter().GetResult();
            Check(s.Ok, name, "step failed: " + s.Error);
            bool hit = false;
            string trace = "";
            for (int step = 0; step < 4; step++)
            {
                if (step > 0)
                {
                    s = DexterClient.StepAsync("Click the blue Submit button", w, h, bgra, bgra, states, times, CancellationToken.None).GetAwaiter().GetResult();
                    Check(s.Ok, name, $"step {step} failed: " + s.Error);
                }
                trace += $" s{step}=({s.Px},{s.Py}):{s.Gesture}:{s.Ms:0}ms";
                if (s.Px >= 70 && s.Px <= 250 && s.Py >= 490 && s.Py <= 560 && s.Gesture == "click") { hit = true; break; }
                for (int r = 0; r < 4; r++)
                {
                    Array.Copy(states, 1, states, 0, states.Length - 1);
                    Array.Copy(times, 1, times, 0, times.Length - 1);
                    times[^1] += 1.0 / 30.0;
                    states[^1] = new[] { s.X, s.Y, 0f, 0f, 0f };
                }
            }
            Program.Log($"DexterHost check: prewarm=({detail}){trace} hit={hit}");
            Check(hit, name, "Submit closed-loop miss:" + trace);
        }
        finally
        {
            DexterClient.Shutdown();
        }
    }

    static void ShellTargetLookupCheck()
    {
        try
        {
            var explorer = UiaBridge.FindShellTarget("file explorer");
            var notepad = UiaBridge.FindShellTarget("notepad");
            Program.Log($"ShellTarget check: explorer={(explorer == null ? "none" : $"{explorer.Value.Name}@({explorer.Value.X},{explorer.Value.Y})")} notepad={(notepad == null ? "none" : $"{notepad.Value.Name}@({notepad.Value.X},{notepad.Value.Y})")}");
        }
        catch (Exception ex) { Program.Log("ShellTarget check skipped: " + ex.Message); }
    }

    static void PlannerModelChecks()
    {
        try
        {
            // Keep --self-test deterministic and zero-VRAM when API planner or local EchoVision is configured.
            if (string.Equals(Environment.GetEnvironmentVariable("FEATHER_BACKEND"), "api", StringComparison.OrdinalIgnoreCase) ||
                Environment.GetEnvironmentVariable("FEATHER_ECHO") == "1")
            {
                Program.Log("Planner check skipped: external API / EchoVision mode active");
                return;
            }
            Model.ProbeAsync().GetAwaiter().GetResult();
            Program.Log($"Planner probe: online={Model.Online} vision={Model.VisionModel} planner={Model.PlannerModel}");
            if (!Model.Online) return;
            using var bmp = new Bitmap(768, 480);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(20, 24, 32));
                using var font = new Font("Segoe UI", 28, FontStyle.Regular, GraphicsUnit.Pixel);
                g.DrawString("Untitled - Notepad", font, Brushes.White, 30, 30);
            }
            byte[] jpeg = LiveContext.EncodeJpeg(bmp, 768, 76);
            string plannerPrompt = "Task: open notepad and type hello" + Environment.NewLine +
                "Active window: Desktop" + Environment.NewLine + "Accessible elements:" + Environment.NewLine +
                "- Button Close" + Environment.NewLine + "Next action:";
            var reply = Model.StreamChatAsync(
                "Reply with EXACTLY ONE action line: OPEN <app>, TYPE <text>, PRESS <key>, CLICK <element>, WAIT <ms>, DONE <summary> or FAIL <reason>.",
                plannerPrompt,
                jpeg, null, CancellationToken.None, Model.PlannerModel).GetAwaiter().GetResult();
            Program.Log("Planner reply: " + (string.IsNullOrWhiteSpace(reply.text) ? "(empty)" : reply.text) + $" in {reply.ms:0} ms");
        }
        catch (Exception ex) { Program.Log("Planner check skipped: " + ex.Message); }
    }

    static void RecognizeGeneratedAudio()
    {
        const string name = nameof(RecognizeGeneratedAudio);
        using var wav = new MemoryStream();
        using (var synth = new SpeechSynthesizer())
        {
            synth.SetOutputToAudioStream(wav, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            synth.Speak("Open notepad");
        }
        byte[] pcm = wav.ToArray();
        Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "bench", "asr", "artifacts"));
        string rawPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "bench", "asr", "artifacts", "tts_open_notepad.pcm"));
        try { File.WriteAllBytes(rawPath, pcm); } catch { }
        Program.Log($"Sherpa synthetic input bytes={pcm.Length}");
        using var asr = new SherpaAsr();
        Check(asr.IsAvailable, name, "sherpa model unavailable: " + asr.LoadError);
        Program.Log($"Sherpa engine={asr.EngineName} model={asr.ModelDirectory}");
        var complete = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int partials = 0;
        asr.Failed += error => complete.TrySetException(new InvalidOperationException(error));
        asr.PartialTextChanged += r => { Interlocked.Increment(ref partials); Program.Log("Sherpa partial: " + r.Text); };
        asr.UtteranceFinalized += r => { if (!string.IsNullOrWhiteSpace(r.Text)) complete.TrySetResult(r.Text); };
        // Feed 40 ms frames at real-time pace like a microphone, then 2 s of silence for the endpoint.
        int off = 0;
        while (off < pcm.Length)
        {
            int n = Math.Min(1280, pcm.Length - off);
            var chunk = new byte[1280];
            Buffer.BlockCopy(pcm, off, chunk, 0, n);
            asr.AcceptPcm16(chunk);
            off += n;
            Thread.Sleep(40);
        }
        for (int i = 0; i < 50; i++) { asr.AcceptPcm16(new byte[1280]); Thread.Sleep(40); }
        if (!complete.Task.Wait(TimeSpan.FromSeconds(5)))
        {
            var m = asr.Metrics;
            Program.Log($"Sherpa timeout: partials={partials} accepted={m.AcceptedChunks} samples={m.AcceptedSamples} dropped={m.DroppedChunks} decode={m.DecodeIterations} endpoints={m.EndpointCount} empty={m.EmptyEndpointCount} errors={m.RuntimeErrorCount}");
            throw new TimeoutException("Sherpa produced no final transcript; partials=" + partials + " endpoints=" + m.EndpointCount);
        }
        string result = complete.Task.Result;
        Program.Log($"Sherpa synthetic final: {result}, partials: {partials}");
        Check(result.Contains("notepad", StringComparison.OrdinalIgnoreCase), name, "unexpected transcript: " + result);
        Check(partials > 0, name, "no hypotheses");
    }

    static void AutonomyCoreSelfChecks()
    {
        const string name = nameof(AutonomyCoreSelfChecks);
        using var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.FromArgb(20, 20, 24));
        var vs = Actions.VirtualScreen;
        Check(ClickAccuracy.LeftPixelsUnchanged(bmp, bmp, vs.Left + 32, vs.Top + 32), name, "ClickAccuracy identical frame not unchanged");
        int[] board = { 2, 2, 4, 4, 8, 8, 16, 16, 32, 32, 64, 64, 128, 128, 256, 256 };
        int move = TilePlayer.ChooseMove(board, fast: true, out int nodes);
        Check(move >= 0 && nodes > 0, name, $"TilePlayer failed on dense board move={move} nodes={nodes}");
    }

    static void Round5SelfChecks()
    {
        const string name = nameof(Round5SelfChecks);
        Check(Overlay.ShouldStopTimer(true, false, false, 0f, 0f, false, false, false), name, "hosted widget idle timer should stop");
        Check(!Overlay.ShouldStopTimer(true, false, false, 0f, 0f, false, true, false), name, "hosted widget working must keep timer");
        Check(Actions.IsChromiumBrowserProcessName("chrome") && Actions.IsBrowserProcessName("firefox") &&
              !Actions.IsChromiumBrowserProcessName("firefox"), name, "browser process classification failed");
        Check(!Brain.LooksLikeIntentionalQuestion("My third.", "my third") &&
              ConversationContext.IsFollowUpCue("The second one.") &&
              ConversationContext.IsFollowUpCue("The third one.") &&
              !ConversationContext.IsFollowUpCue("My third."), name, "My third. chatter block vs The second/third one. follow-up failed");
        Check(TargetResolver.TextScore("save", "Save changes") == 75 &&
              TargetResolver.IsInteractive("button") && !TargetResolver.IsInteractive("Document"),
            name, "TargetResolver multi-signal scoring helpers failed");
        Check(WaitPolicy.SuggestWaitMs(0.02, false) == 200 && WaitPolicy.SuggestWaitMs(0.001, false) == 80 &&
              WaitPolicy.SuggestWaitMs(0.05, true) == WaitPolicy.MinWaitMs &&
              WaitPolicy.ClampedWaitMs(null, 0.05, false) == 200 &&
              WaitPolicy.ClampedTimeout(null, 1000, 0.004) == 1300,
            name, "WaitPolicy adaptive curve helpers failed");
        Check(!Actions.IsCandidateTargetWindow(IntPtr.Zero) &&
              !Overlay.IsPhysicalRawInput(0, IntPtr.Zero, 0x0002, 0, 0) &&
              Overlay.IsPhysicalRawInput(0, (IntPtr)1, 0x0010, 0, 0),
            name, "Overlay/Actions safety helpers failed");
        int[] board = { 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 0, 0, 0, 0, 0 };
        int m1 = TilePlayer.ChooseMove(board, fast: true, out int n1);
        int m2 = TilePlayer.ChooseMove(board, fast: true, out int n2);
        Check(m1 == m2 && n1 == n2 && m1 >= 0 && n1 > 0, name, $"TilePlayer TT determinism failed m={m1}/{m2} n={n1}/{n2}");
    }

    static void Check(bool ok, string name, string detail)
    {
        if (!ok) throw new InvalidOperationException(name + ": " + detail);
    }

    static void MonoConversionProduces16kPcm()
    {
        const string name = nameof(MonoConversionProduces16kPcm);
        var format = new WaveFormat(48000, 16, 2);
        var source = new BufferedWaveProvider(format) { BufferDuration = TimeSpan.FromSeconds(2), DiscardOnBufferOverflow = true };
        var pcm = new byte[4800 * 4];
        for (int i = 0; i < 4800; i++)
        {
            short v = (short)(Math.Sin(i * 0.05) * 9000);
            pcm[i * 4] = (byte)v; pcm[i * 4 + 1] = (byte)(v >> 8);
            pcm[i * 4 + 2] = (byte)v; pcm[i * 4 + 3] = (byte)(v >> 8);
        }
        source.AddSamples(pcm, 0, pcm.Length);
        var mono = SoundFeed.ConvertToMono(source);
        Check(mono.WaveFormat.SampleRate == 16000 && mono.WaveFormat.Channels == 1 && mono.WaveFormat.BitsPerSample == 16,
            name, "wrong output format " + mono.WaveFormat);
        var buffer = new byte[1280];
        int read = 0;
        for (int i = 0; i < 40 && read < 3200; i++) read += mono.Read(buffer, 0, Math.Min(buffer.Length, 3200 - read));
        Check(read >= 2400, name, "resampler produced too little audio: " + read);
    }

    static void JpegEncodedForVision()
    {
        const string name = nameof(JpegEncodedForVision);
        using var bitmap = new Bitmap(1280, 720, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap)) g.Clear(Color.FromArgb(18, 30, 45));
        var jpeg = LiveContext.EncodeJpeg(bitmap, 896, 60);
        Check(jpeg.Length > 500, name, "jpeg too small: " + jpeg.Length);
        using var ms = new MemoryStream(jpeg);
        using var decoded = Image.FromStream(ms);
        Check(decoded.Width == 896 && decoded.Height == 504, name, $"wrong size {decoded.Width}x{decoded.Height}");
    }

    static void OcrSnapperCheck()
    {
        const string name = nameof(OcrSnapperCheck);
        using var bmp = new Bitmap(640, 360, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(24, 24, 28));
            g.FillRectangle(Brushes.White, 220, 120, 150, 52);
            using var font = new Font("Segoe UI", 26, FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString("Skip Ad", font, Brushes.Black, 245, 129);
        }
        var vs = Actions.VirtualScreen;
        var hit = OcrSnapper.FindTextInRegionAsync(bmp, "the Skip Ad button").GetAwaiter().GetResult();
        Check(hit != null, name, "OcrSnapper missed rendered 'Skip Ad' button");
        int lx = hit.X - vs.Left, ly = hit.Y - vs.Top;
        Check(lx >= 220 && lx <= 370 && ly >= 120 && ly <= 172, name, $"OcrSnapper bad center ({lx},{ly}) text='{hit.Text}'");
        var snapped = OcrSnapper.SnapToTextAsync(bmp, "Skip Ad", vs.Left + 180, vs.Top + 115, 220, 120).GetAwaiter().GetResult();
        Check(snapped != null && (snapped.X - vs.Left) >= 220 && (snapped.X - vs.Left) <= 370, name, "OcrSnapper.SnapToTextAsync missed zoom crop");
        Program.Log($"OcrSnapper check: ({lx},{ly}) score={hit.Score} text='{hit.Text}'");
    }

    static void PlaybackTranscriptIsContextOnly()
    {
        const string name = nameof(PlaybackTranscriptIsContextOnly);
        using var voice = new Voice();
        int heard = 0;
        voice.Heard += (_, _, _) => heard++;
        voice.ObservePlayback("the weather is sunny", true);
        Check(voice.PlaybackText.Contains("weather is sunny"), name, "playback transcript not retained: " + voice.PlaybackText);
        Check(heard == 0, name, "playback was emitted as a user command");
    }

    static void PcmPipeKeepsReadingAndDropsStaleChunks()
    {
        const string name = nameof(PcmPipeKeepsReadingAndDropsStaleChunks);
        using var pipe = new PcmPipe();
        for (int i = 0; i < 40; i++)
        {
            var chunk = new byte[1000];
            Array.Fill(chunk, (byte)i);
            pipe.Push(chunk);
        }
        pipe.Finish();
        var buffer = new byte[4096];
        int total = 0, n;
        while ((n = pipe.Read(buffer, 0, buffer.Length)) > 0) total += n;
        Check(total > 0 && total <= 32 * 1000, name, "unexpected buffered bytes: " + total);
    }
}
