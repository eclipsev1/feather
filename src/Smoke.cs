using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net.Http;
using System.Speech.Synthesis;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>
/// Bounded end-to-end smoke for Feather's own windows, local vision path, cancellation, and optional devices.
/// Writes only deterministic artifacts and counters below the project reference directory.
/// </summary>
internal static class Smoke
{
    const int FixtureWidth = 477;
    const int FixtureHeight = 100;
    const int BadgeReferenceX = 236;
    const int BadgeReferenceY = 38;
    const int SceneWidth = 768;
    const int SceneHeight = 480;
    static readonly Color FixtureTop = Color.FromArgb(0x1c, 0x1c, 0x1c);
    static readonly Color FixtureDivider = Color.FromArgb(0x21, 0x21, 0x21);
    static readonly Color FixtureBottom = Color.FromArgb(0x18, 0x18, 0x18);

    internal static int Run(bool devices)
    {
        var report = new SmokeReport
        {
            When = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            DevicesRequested = devices,
        };
        string referenceDir = null;
        try
        {
            if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

            referenceDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "reference"));
            string screensDir = Path.Combine(referenceDir, "screens");
            Directory.CreateDirectory(screensDir);

            RunStep(report, "context", VerifyUiSynchronizationContext);
            RunStep(report, "visual", () => RunVisualSmoke(screensDir, report.Visuals));
            RunStep(report, "model", () => RunModelSmoke(screensDir, report.Model));
            RunStep(report, "cancellation", () => RunCancellationRegression(report.Regression));
            if (devices) RunStep(report, "devices", () => RunDeviceSmoke(report.Devices));
            else report.Devices.Skipped = true;
        }
        catch (Exception ex)
        {
            report.Failures.Add("fatal: " + Describe(ex));
        }

        report.Pass = report.Failures.Count == 0;
        report.FinishedWhen = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        bool written = false;
        if (referenceDir != null)
        {
            try
            {
                string json = JsonSerializer.Serialize(report, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                });
                File.WriteAllText(Path.Combine(referenceDir, "smoke.json"), json + Environment.NewLine);
                written = true;
            }
            catch (Exception ex)
            {
                report.Failures.Add("report write: " + Describe(ex));
            }
        }
        return report.Pass && written ? 0 : 1;
    }

    static void RunStep(SmokeReport report, string name, Action action)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            action();
            report.Steps[name] = "pass";
        }
        catch (Exception ex)
        {
            report.Steps[name] = "fail";
            report.Failures.Add(name + ": " + Describe(ex));
        }
        finally
        {
            report.StepMs[name] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
        }
    }

    static string Describe(Exception ex) => ex.GetType().Name + ": " + ex.Message.ReplaceLineEndings(" ");

    static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    static void PumpMs(int milliseconds)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < milliseconds)
        {
            Application.DoEvents();
            Thread.Sleep(4);
        }
        Application.DoEvents();
    }

    static void PumpUntil(Func<bool> done, int timeoutMs, string what)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            Application.DoEvents();
            if (done()) return;
            if (sw.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException(what + " timed out after " + timeoutMs + " ms");
            Thread.Sleep(5);
        }
    }

    static void RunAsyncPump(Task task)
    {
        while (!task.IsCompleted)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        task.GetAwaiter().GetResult();
    }

    static T RunAsyncPump<T>(Task<T> task)
    {
        while (!task.IsCompleted)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        return task.GetAwaiter().GetResult();
    }

    static void VerifyUiSynchronizationContext()
    {
        var context = SynchronizationContext.Current;
        Require(context is WindowsFormsSynchronizationContext,
            "current synchronization context is not the WinForms UI context");
        int ownerThread = Environment.CurrentManagedThreadId;
        int postedThread = 0;
        bool posted = false;
        context.Post(_ =>
        {
            postedThread = Environment.CurrentManagedThreadId;
            Volatile.Write(ref posted, true);
        }, null);
        PumpUntil(() => Volatile.Read(ref posted), 1000, "WinForms synchronization-context post");
        Require(postedThread == ownerThread,
            $"WinForms context posted to thread {postedThread}, expected UI thread {ownerThread}");
    }

    // ---------- own-window visual smoke ----------

    static void RunVisualSmoke(string screensDir, VisualReport report)
    {
        using (var launcher = new Launcher())
        {
            launcher.StartPosition = FormStartPosition.Manual;
            launcher.Location = new Point(-10000, -10000);
            launcher.Update(new UiState(true, MicState.Listening, true, false, false,
                true, true, true, "Mic on", "qwen2.5vl:3b", "Screen live",
                "What is the ocean status?", "GREEN"));
            launcher.Show();
            PumpMs(150);
            Require(launcher.Visible, "launcher did not become visible");
            Require(launcher.Width > 300 && launcher.Height > 400,
                $"unexpected launcher size {launcher.Width}x{launcher.Height}");
            using var bitmap = new Bitmap(launcher.Width, launcher.Height, PixelFormat.Format32bppArgb);
            launcher.DrawToBitmap(bitmap, new Rectangle(0, 0, launcher.Width, launcher.Height));
            string path = Path.Combine(screensDir, "launcher.png");
            bitmap.Save(path, ImageFormat.Png);
            report.Launcher = RelativeArtifact("launcher.png");
            report.LauncherSize = bitmap.Width + "x" + bitmap.Height;
            report.LauncherDistinctSamples = CountSampledColors(bitmap, 18, 18);
            Require(report.LauncherDistinctSamples > 20,
                "launcher capture appears blank or flat: " + report.LauncherDistinctSamples);
            launcher.Close();
            PumpMs(40);
        }

        using (var badge = new ListeningBadge())
        {
            RenderBadgeFixture(badge, false, Path.Combine(screensDir, "badge_listening.png"), report);
            RenderBadgeFixture(badge, true, Path.Combine(screensDir, "badge_lightning.png"), report);
        }

        using (var overlay = new Overlay())
        {
            overlay.Working = () => false;
            overlay.Speaking = () => false;
            overlay.SetMic(MicState.Listening, false);
            overlay.Show();
            PumpMs(150);
            Require(overlay.Visible, "real overlay did not become visible");
            overlay.SetSpeed(true);
            overlay.SetMic(MicState.Listening, true);
            PumpMs(150);
            report.RealOverlayPresented = overlay.Visible;
            overlay.Close();
            PumpMs(40);
        }
        Require(report.RealOverlayPresented, "real overlay Present/Show path did not complete");
    }

    static string RelativeArtifact(string file) => "reference/screens/" + file;

    static void RenderBadgeFixture(ListeningBadge badge, bool fast, string path, VisualReport report)
    {
        using var bitmap = new Bitmap(FixtureWidth, FixtureHeight, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using (var top = new SolidBrush(FixtureTop)) g.FillRectangle(top, 0, 0, FixtureWidth, 36);
            using (var divider = new SolidBrush(FixtureDivider)) g.FillRectangle(divider, 0, 36, FixtureWidth, 1);
            using (var bottom = new SolidBrush(FixtureBottom)) g.FillRectangle(bottom, 0, 37, FixtureWidth, FixtureHeight - 37);
            var state = g.Save();
            g.TranslateTransform(BadgeReferenceX - ListeningBadge.Size / 2f, 0);
            badge.Draw(g, 1f, fast ? "Lightning" : "Listening", false, fast, 0f, 0f, 0f, false, false);
            g.Restore(state);
        }

        Require(SameColor(bitmap.GetPixel(0, 0), FixtureTop), "fixture top is not #1c1c1c");
        Require(SameColor(bitmap.GetPixel(0, 35), FixtureTop), "fixture row 35 is not #1c1c1c");
        Require(SameColor(bitmap.GetPixel(0, 36), FixtureDivider), "fixture row 36 divider is not #212121");
        Require(SameColor(bitmap.GetPixel(0, 37), FixtureBottom), "fixture row 37 is not #181818");
        Require(SameColor(bitmap.GetPixel(FixtureWidth - 1, FixtureHeight - 1), FixtureBottom), "fixture bottom is not #181818");
        var center = bitmap.GetPixel(BadgeReferenceX, BadgeReferenceY);
        Require(ColorDistance(center, FixtureTop) > 8 && ColorDistance(center, FixtureBottom) > 8,
            $"badge center x=236 y=38 did not render distinctly: {center}");
        bitmap.Save(path, ImageFormat.Png);
        if (fast) report.BadgeLightning = RelativeArtifact("badge_lightning.png");
        else report.BadgeListening = RelativeArtifact("badge_listening.png");
    }

    static bool SameColor(Color a, Color b) => a.R == b.R && a.G == b.G && a.B == b.B;

    static int ColorDistance(Color a, Color b) =>
        Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    static int CountSampledColors(Bitmap bitmap, int columns, int rows)
    {
        var colors = new HashSet<int>();
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < columns; x++)
        {
            int px = Math.Min(bitmap.Width - 1, x * bitmap.Width / columns);
            int py = Math.Min(bitmap.Height - 1, y * bitmap.Height / rows);
            colors.Add(bitmap.GetPixel(px, py).ToArgb());
        }
        return colors.Count;
    }

    // ---------- real local-model vision smoke ----------

    static void RunModelSmoke(string screensDir, ModelReport report)
    {
        using (var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
            RunAsyncPump(Model.ProbeAsync(probeCts.Token));
        report.Online = Model.Online;
        report.Status = Model.Status;
        report.VisionModel = Model.VisionModel;
        report.TextModel = Model.TextModel;
        Require(Model.Online, "local Ollama is offline or unreachable");
        Require(!string.IsNullOrWhiteSpace(Model.VisionModel), "no compatible Ollama vision model is installed");
        report.ModelLoadedBeforeFirst = QueryModelLoaded(Model.VisionModel);
        report.FirstKind = report.ModelLoadedBeforeFirst == false ? "cold" : "cold-ish";

        string[] statuses = { "GREEN", "RED", "BLUE", "AMBER", "WHITE" };
        var scenes = new List<Bitmap>();
        var metrics = new List<InferenceMetric>();
        report.Inferences = metrics;
        Bitmap currentScene = null;
        string activeScene = "";
        long liveFrames = 0, liveAnswers = 0;
        try
        {
            foreach (string status in statuses)
            {
                var scene = MakeOceanScene(status);
                scenes.Add(scene);
                scene.Save(Path.Combine(screensDir, "ocean_" + status.ToLowerInvariant() + ".png"), ImageFormat.Png);
            }
            report.OceanScenes = statuses.Select(s => RelativeArtifact("ocean_" + s.ToLowerInvariant() + ".png")).ToList();

            using var voice = new Voice();
            var brain = new Brain(voice);
            object metricGate = new();
            Func<string, string, byte[], Action<string>, CancellationToken,
                Task<(string text, long prefill, long decode, double ms)>> timedInfer =
                async (system, user, jpeg, onDelta, ct) =>
                {
                    string sceneName = activeScene;
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        var result = await Model.StreamChatAsync(system, user, jpeg, onDelta, ct).ConfigureAwait(false);
                        lock (metricGate)
                        {
                            metrics.Add(new InferenceMetric
                            {
                                Scene = sceneName,
                                Ms = Math.Round(result.ms, 1),
                                WallMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                                Prefill = result.prefill,
                                Decode = result.decode,
                            });
                        }
                        return result;
                    }
                    catch
                    {
                        lock (metricGate)
                        {
                            metrics.Add(new InferenceMetric
                            {
                                Scene = sceneName,
                                Ms = -1,
                                WallMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                                Failed = true,
                            });
                        }
                        throw;
                    }
                };

            Bitmap Capture()
            {
                var source = Volatile.Read(ref currentScene) ?? throw new InvalidOperationException("no synthetic scene selected");
                return new Bitmap(source);
            }

            using var live = new LiveContext(brain, voice, Capture, timedInfer);
            string liveError = null;
            object errorGate = new();
            live.Failed += error => { lock (errorGate) liveError = error; };

            activeScene = statuses[0];
            Volatile.Write(ref currentScene, scenes[0]);
            live.Configure(true, false);
            PumpUntil(() => live.Frames > 0, 2500, "first synthetic screen frame");

            for (int i = 0; i < statuses.Length; i++)
            {
                if (i != 0)
                {
                    long framesBefore = live.Frames;
                    activeScene = statuses[i];
                    Volatile.Write(ref currentScene, scenes[i]);
                    PumpUntil(() => live.Frames > framesBefore, 2500, "replacement synthetic screen frame " + statuses[i]);
                }

                long answersBefore = live.Answers;
                lock (errorGate) liveError = null;
                brain.Submit("What is the ocean status? Answer with one word.");
                int timeout = i == 0 ? 34000 : 18000;
                PumpUntil(() =>
                {
                    lock (errorGate) if (liveError != null) return true;
                    return live.Answers > answersBefore;
                }, timeout, "local model answer for " + statuses[i]);
                lock (errorGate)
                    Require(liveError == null, "live context failed for " + statuses[i] + ": " + liveError);
                string answer = live.Answer;
                report.Answers.Add(new SceneAnswer
                {
                    Scene = statuses[i],
                    Answer = answer,
                    Canonical = CanonicalStatus(answer),
                });
                Require(!string.IsNullOrWhiteSpace(answer), "no local model answer for " + statuses[i]);
                Require(IsOneWordAnswer(answer, statuses[i]),
                    $"wrong or non-one-word status for {statuses[i]}: '{answer}'");
                if (i == 0)
                    Require(IsOneWordAnswer(answer, "GREEN"), "first answer was not GREEN: '" + answer + "'");
            }
            liveFrames = live.Frames;
            liveAnswers = live.Answers;
        }
        finally
        {
            report.LiveFrames = liveFrames;
            report.LiveAnswers = liveAnswers;
            ComputeInferenceStats(report);
            foreach (var scene in scenes) scene.Dispose();
        }
    }

    static bool? QueryModelLoaded(string model)
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(2),
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            string json = RunAsyncPump(http.GetStringAsync(Model.Base + "/api/ps", cts.Token));
            using var doc = JsonDocument.Parse(json);
            foreach (var entry in doc.RootElement.GetProperty("models").EnumerateArray())
            {
                string name = entry.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string modelName = entry.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "";
                if (name.Equals(model, StringComparison.OrdinalIgnoreCase) ||
                    modelName.Equals(model, StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(model, StringComparison.OrdinalIgnoreCase) ||
                    modelName.StartsWith(model, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch
        {
            return null;
        }
    }

    static Bitmap MakeOceanScene(string status)
    {
        var bitmap = new Bitmap(SceneWidth, SceneHeight, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.FromArgb(12, 18, 27));
        using var panel = new SolidBrush(Color.FromArgb(18, 28, 42));
        g.FillRoundedRectangle(panel, new Rectangle(28, 30, SceneWidth - 56, 132), new Size(18, 18));
        var accent = status switch
        {
            "GREEN" => Color.FromArgb(46, 204, 113),
            "RED" => Color.FromArgb(231, 76, 60),
            "BLUE" => Color.FromArgb(52, 152, 219),
            "AMBER" => Color.FromArgb(241, 176, 63),
            _ => Color.FromArgb(235, 240, 245),
        };
        using var accentBrush = new SolidBrush(accent);
        g.FillEllipse(accentBrush, 54, 82, 36, 36);
        using var font = new Font("Segoe UI", 32f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var white = new SolidBrush(Color.FromArgb(242, 247, 252));
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        g.DrawString("Ocean status: " + status, font, white, new PointF(108, 76));
        using var small = new Font("Segoe UI", 16f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var muted = new SolidBrush(Color.FromArgb(126, 151, 174));
        g.DrawString("Synthetic deterministic vision fixture", small, muted, new PointF(42, 178));
        using var line = new Pen(Color.FromArgb(35, 54, 75), 2);
        for (int y = 238; y < SceneHeight - 30; y += 48) g.DrawLine(line, 42, y, SceneWidth - 42, y);
        return bitmap;
    }

    static bool IsOneWordAnswer(string answer, string expected)
    {
        if (string.IsNullOrWhiteSpace(answer)) return false;
        string trimmed = answer.Trim().Trim('.', '!', '?', ';', ':');
        return trimmed.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    static string CanonicalStatus(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return "";
        var match = Regex.Match(answer, @"\b(GREEN|RED|BLUE|AMBER|WHITE|YELLOW)\b", RegexOptions.IgnoreCase);
        if (match.Success) return match.Groups[1].Value.ToUpperInvariant();
        string trimmed = answer.Trim().Trim('.', '!', '?', ';', ':');
        return Regex.IsMatch(trimmed, @"^[A-Za-z]+$") ? trimmed.ToUpperInvariant() : "";
    }

    static void ComputeInferenceStats(ModelReport report)
    {
        var successful = report.Inferences.Where(x => !x.Failed && x.Ms >= 0).OrderBy(x => x.Ms).ToList();
        report.SuccessfulInferences = successful.Count;
        report.FailedInferences = report.Inferences.Count(x => x.Failed);
        if (successful.Count == 0) return;
        var byScene = report.Inferences.Where(x => !x.Failed && x.Ms >= 0).ToList();
        if (byScene.Count > 0) report.ColdishFirstMs = byScene[0].Ms;
        var warm = byScene.Skip(1).Select(x => x.Ms).OrderBy(x => x).ToList();
        report.WarmCount = warm.Count;
        if (warm.Count == 0) return;
        report.WarmP50Ms = Percentile(warm, 0.50);
        report.WarmP95Ms = Percentile(warm, 0.95);
        report.WarmMaxMs = warm[^1];
    }

    static double Percentile(List<double> sorted, double fraction)
    {
        int index = (int)Math.Ceiling(fraction * sorted.Count) - 1;
        index = Math.Clamp(index, 0, sorted.Count - 1);
        return sorted[index];
    }

    // ---------- deterministic cancellation / dedupe regression ----------

    static void RunCancellationRegression(RegressionReport report)
    {
        var frames = new Bitmap[4];
        for (int i = 0; i < frames.Length; i++) frames[i] = MakeCancellationFrame(i);
        int frameIndex = 0;
        int inferCalls = 0;
        int delayedCompleted = 0;
        string inferMode = "delayed";
        try
        {
            using var voice = new Voice();
            var brain = new Brain(voice);
            int speakStarts = 0;
            var synthesizer = SpeechSynthesizerFor(voice);
            synthesizer.SpeakStarted += (_, _) => Interlocked.Increment(ref speakStarts);
            Bitmap Capture() => new Bitmap(frames[Volatile.Read(ref frameIndex)]);
            Func<string, string, byte[], Action<string>, CancellationToken,
                Task<(string text, long prefill, long decode, double ms)>> fakeInfer =
                async (system, user, jpeg, onDelta, ct) =>
                {
                    int call = Interlocked.Increment(ref inferCalls);
                    var sw = Stopwatch.StartNew();
                    if (Volatile.Read(ref inferMode) == "delayed")
                    {
                        // Deliberately ignore the token here: this reproduces a late backend completion.
                        onDelta("This is a deliberately long partial answer that keeps speaking while cancellation happens. ");
                        await Task.Delay(850).ConfigureAwait(false);
                        onDelta("This late fragment must never be spoken or committed. ");
                        Interlocked.Exchange(ref delayedCompleted, 1);
                        return ("late answer", 1, 1, sw.Elapsed.TotalMilliseconds);
                    }
                    await Task.Delay(35, ct).ConfigureAwait(false);
                    return ("done", 1, 1, sw.Elapsed.TotalMilliseconds);
                };

            using var live = new LiveContext(brain, voice, Capture, fakeInfer);
            live.Configure(true, true);
            PumpUntil(() => live.Frames > 0, 2000, "cancellation fixture first frame");

            // Changed frames by themselves must never start model work.
            for (int i = 1; i <= 2; i++)
            {
                long before = live.Frames;
                Volatile.Write(ref frameIndex, i);
                PumpUntil(() => live.Frames > before, 1800, "changed cancellation fixture frame");
            }
            PumpMs(240);
            report.FrameOnlyInferCalls = Volatile.Read(ref inferCalls);
            Require(report.FrameOnlyInferCalls == 0,
                "changed frame alone started inference " + report.FrameOnlyInferCalls + " time(s)");

            const string firstQuestion = "What is the ocean status?";
            brain.InjectHeard(firstQuestion, false);
            PumpMs(18);
            brain.InjectHeard(firstQuestion, true);
            PumpUntil(() => Volatile.Read(ref inferCalls) == 1, 1500, "first fake inference start");

            PumpUntil(() => Volatile.Read(ref speakStarts) > 0, 1500, "speech start before cancellation");
            report.SpeechStartedBeforeCancel = true;
            report.SpeakStartsBeforeCancel = Volatile.Read(ref speakStarts);

            long framesBeforeCancel = live.Frames;
            Volatile.Write(ref frameIndex, 3);
            PumpUntil(() => live.Frames > framesBeforeCancel, 1800, "frame change during active inference");
            PumpMs(130);
            Require(Volatile.Read(ref inferCalls) == 1,
                "frame change repeated active inference; calls=" + Volatile.Read(ref inferCalls));
            report.ActiveFrameInferCalls = Volatile.Read(ref inferCalls);

            long answersBeforeCancel = live.Answers;
            int speakStartsAtCancel = Volatile.Read(ref speakStarts);
            brain.Interrupt();
            PumpMs(1050);
            report.LateSpeakStarts = Volatile.Read(ref speakStarts) - speakStartsAtCancel;
            report.DelayedInferCompleted = Volatile.Read(ref delayedCompleted) == 1;
            report.AnswerAfterCancel = live.Answer;
            report.AnswersAfterCancel = live.Answers - answersBeforeCancel;
            report.InferCallsAfterCancel = Volatile.Read(ref inferCalls);
            Require(report.DelayedInferCompleted, "delayed fake infer did not complete after cancellation");
            Require(report.LateSpeakStarts == 0,
                "late fake infer started speech after cancellation: " + report.LateSpeakStarts);
            Require(live.Answers == answersBeforeCancel, "late fake infer committed an answer after cancellation");
            Require(live.Answer.Length == 0, "late fake infer left Answer populated: '" + live.Answer + "'");
            Require(Volatile.Read(ref inferCalls) == 1,
                "unexpected extra inference after cancellation: " + Volatile.Read(ref inferCalls));
            PumpUntil(() => !voice.Speaking, 1800, "speech did not stop after cancellation");
            report.SpeakingAfterCancel = voice.Speaking;

            // A partial followed by the identical final must commit once and must not launch duplicate work.
            live.Configure(true, false);
            Volatile.Write(ref inferMode, "quick");
            const string secondQuestion = "What is the harbor status?";
            long callsBeforeDedupe = Volatile.Read(ref inferCalls);
            long answersBeforeDedupe = live.Answers;
            brain.InjectHeard(secondQuestion, false);
            PumpMs(18);
            brain.InjectHeard(secondQuestion, true);
            PumpUntil(() => live.Answers > answersBeforeDedupe, 2500, "partial/final quick commit");
            PumpMs(220);
            report.DedupeInferCalls = Volatile.Read(ref inferCalls) - callsBeforeDedupe;
            report.DedupeCommits = live.Answers - answersBeforeDedupe;
            Require(report.DedupeInferCalls == 1,
                "same partial/final launched " + report.DedupeInferCalls + " inferences");
            Require(report.DedupeCommits == 1,
                "same partial/final committed " + report.DedupeCommits + " answers");
            report.TotalInferCalls = Volatile.Read(ref inferCalls);
            report.TotalFrames = live.Frames;
        }
        finally
        {
            foreach (var frame in frames) frame?.Dispose();
        }
    }

    static SpeechSynthesizer SpeechSynthesizerFor(Voice voice)
    {
        var field = typeof(Voice).GetField("tts",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var synthesizer = field?.GetValue(voice) as SpeechSynthesizer;
        Require(synthesizer != null, "could not inspect Voice speech synthesizer for the cancellation regression");
        return synthesizer;
    }

    static Bitmap MakeCancellationFrame(int index)
    {
        var bitmap = new Bitmap(360, 240, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bitmap);
        var colors = new[]
        {
            Color.FromArgb(20, 32, 42), Color.FromArgb(38, 24, 32),
            Color.FromArgb(24, 42, 30), Color.FromArgb(42, 34, 20),
        };
        g.Clear(colors[index % colors.Length]);
        using var brush = new SolidBrush(Color.FromArgb(80 + index * 30, 140, 220 - index * 25));
        g.FillEllipse(brush, 40 + index * 45, 60, 90, 90);
        return bitmap;
    }

    // ---------- explicit opt-in device smoke ----------

    static void RunDeviceSmoke(DeviceReport report)
    {
        int microphonePackets = 0, playbackPackets = 0;
        var errors = new List<string>();
        object gate = new();
        using var voice = new Voice();
        voice.MicrophoneSamples += _ => Interlocked.Increment(ref microphonePackets);
        voice.PlaybackSamples += _ => Interlocked.Increment(ref playbackPackets);
        voice.Error += message => { lock (gate) errors.Add(message); };

        voice.Start(true);
        bool listeningAfterStart = voice.Listening;
        string initialStatus = voice.Status;
        PumpMs(1100);
        voice.Pause();
        PumpMs(300);

        report.InitialStatus = initialStatus;
        report.ListeningAfterStart = listeningAfterStart;
        report.MicrophonePackets = microphonePackets;
        report.PlaybackPackets = playbackPackets;
        lock (gate) report.AsyncErrors = errors.ToList();
        report.BrainAttached = false;
        report.AudioPersisted = false;
        report.CommandsExecuted = false;
        report.TranscriptLogged = false;

        Require(listeningAfterStart, "Voice.Start(true) did not enter listening state; status=" + initialStatus);
        Require(microphonePackets > 0, "no microphone PCM packets observed in about 1 s");
        Require(playbackPackets > 0, "no loopback PCM packets observed in about 1 s");
        Require(report.AsyncErrors.Count == 0,
            "asynchronous audio errors: " + string.Join(" | ", report.AsyncErrors));
    }

    // ---------- report model ----------

    sealed class SmokeReport
    {
        public string When { get; set; } = "";
        public string FinishedWhen { get; set; } = "";
        public bool Pass { get; set; }
        public bool DevicesRequested { get; set; }
        public List<string> Failures { get; } = new();
        public Dictionary<string, string> Steps { get; } = new();
        public Dictionary<string, double> StepMs { get; } = new();
        public VisualReport Visuals { get; } = new();
        public ModelReport Model { get; } = new();
        public RegressionReport Regression { get; } = new();
        public DeviceReport Devices { get; } = new();
    }

    sealed class VisualReport
    {
        public string Launcher { get; set; } = "";
        public string LauncherSize { get; set; } = "";
        public int LauncherDistinctSamples { get; set; }
        public string BadgeListening { get; set; } = "";
        public string BadgeLightning { get; set; } = "";
        public bool RealOverlayPresented { get; set; }
    }

    sealed class ModelReport
    {
        public bool Online { get; set; }
        public string Status { get; set; } = "";
        public string VisionModel { get; set; } = "";
        public string TextModel { get; set; } = "";
        public bool? ModelLoadedBeforeFirst { get; set; }
        public string FirstKind { get; set; } = "cold-ish";
        public double ColdishFirstMs { get; set; }
        public int WarmCount { get; set; }
        public double WarmP50Ms { get; set; }
        public double WarmP95Ms { get; set; }
        public double WarmMaxMs { get; set; }
        public int SuccessfulInferences { get; set; }
        public int FailedInferences { get; set; }
        public long LiveFrames { get; set; }
        public long LiveAnswers { get; set; }
        public List<string> OceanScenes { get; set; } = new();
        public List<SceneAnswer> Answers { get; } = new();
        public List<InferenceMetric> Inferences { get; set; } = new();
    }

    sealed class SceneAnswer
    {
        public string Scene { get; set; } = "";
        public string Answer { get; set; } = "";
        public string Canonical { get; set; } = "";
    }

    sealed class InferenceMetric
    {
        public string Scene { get; set; } = "";
        public double Ms { get; set; }
        public double WallMs { get; set; }
        public long Prefill { get; set; }
        public long Decode { get; set; }
        public bool Failed { get; set; }
    }

    sealed class RegressionReport
    {
        public int FrameOnlyInferCalls { get; set; } = -1;
        public int ActiveFrameInferCalls { get; set; } = -1;
        public bool SpeechStartedBeforeCancel { get; set; }
        public int SpeakStartsBeforeCancel { get; set; }
        public int LateSpeakStarts { get; set; } = -1;
        public bool SpeakingAfterCancel { get; set; } = true;
        public bool DelayedInferCompleted { get; set; }
        public string AnswerAfterCancel { get; set; } = "not-run";
        public long AnswersAfterCancel { get; set; } = -1;
        public int InferCallsAfterCancel { get; set; } = -1;
        public long DedupeInferCalls { get; set; } = -1;
        public long DedupeCommits { get; set; } = -1;
        public int TotalInferCalls { get; set; }
        public long TotalFrames { get; set; }
    }

    sealed class DeviceReport
    {
        public bool Skipped { get; set; }
        public string InitialStatus { get; set; } = "";
        public bool ListeningAfterStart { get; set; }
        public int MicrophonePackets { get; set; }
        public int PlaybackPackets { get; set; }
        public List<string> AsyncErrors { get; set; } = new();
        public bool BrainAttached { get; set; } = true;
        public bool AudioPersisted { get; set; } = true;
        public bool CommandsExecuted { get; set; } = true;
        public bool TranscriptLogged { get; set; } = true;
    }
}
