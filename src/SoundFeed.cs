using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Lightning;

// Kept for the legacy stream-format self-check; the live recognizer no longer uses a pull stream.
internal sealed class PcmPipe : Stream
{
    readonly Channel<byte[]> queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true
    });
    byte[] block;
    int offset;
    long position;
    volatile bool finished;
    public void Push(byte[] bytes) { if (!finished) queue.Writer.TryWrite(bytes); }
    public void Finish()
    {
        finished = true;
        queue.Writer.TryComplete();
    }

    bool TryReadBlock(out byte[] next)
    {
        for (;;)
        {
            if (queue.Reader.TryRead(out next)) return true;
            if (finished) return false;
            var waiting = queue.Reader.WaitToReadAsync().AsTask();
            while (!waiting.IsCompleted)
            {
                try { if (waiting.Wait(50)) break; }
                catch { return false; }
                if (finished) break;
            }
        }
    }
    public override int Read(byte[] buffer, int start, int count)
    {
        int read = 0;
        while (read < count)
        {
            if (block == null || offset == block.Length)
            {
                if (!TryReadBlock(out block)) break;
                offset = 0;
            }
            int n = Math.Min(count - read, block.Length - offset);
            Buffer.BlockCopy(block, offset, buffer, start + read, n);
            offset += n;
            read += n;
        }
        position += read;
        return read;
    }
    protected override void Dispose(bool disposing) { Finish(); base.Dispose(disposing); }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => long.MaxValue;
    public override long Position { get => position; set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin)
    {
        if ((origin == SeekOrigin.Current && offset == 0) || (origin == SeekOrigin.Begin && offset == position))
            return position;
        throw new IOException($"Cannot seek live audio: {origin} + {offset} at {position}.");
    }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
}

/// <summary>
/// Channel-aware float downmix. Loopback averages channels unless one is dead or anti-phase; microphone
/// input averages only strongly correlated, comparable channels and otherwise takes the louder capsule so
/// a dead, quiet, or anti-phase second channel cannot halve or cancel speech.
/// </summary>
internal sealed class MonoDownmixSampleProvider : ISampleProvider
{
    readonly ISampleProvider source;
    readonly int channels;
    readonly bool loopback;
    readonly double[] energy;
    readonly float[] frameCarry;
    int frameCarryCount;
    int micMode; // 0 = undecided, -1 = average, 1..channels = latched single channel (prevents mid-word L/R jumping)
    int micHoldFrames;
    float[] scratch = Array.Empty<float>();

    internal MonoDownmixSampleProvider(ISampleProvider source, bool loopback)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        this.loopback = loopback;
        channels = Math.Max(1, source.WaveFormat.Channels);
        energy = new double[channels];
        frameCarry = new float[channels];
        // Pre-size the interleaved staging buffer so steady-state reads never allocate.
        scratch = channels > 1 ? new float[channels * 2048] : Array.Empty<float>();
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        if (channels == 1) return source.Read(buffer, offset, count);
        int need = count * channels;
        if (scratch.Length < need) scratch = new float[need];
        int total;
        if (frameCarryCount > 0)
        {
            Array.Copy(frameCarry, 0, scratch, 0, frameCarryCount);
            int want = need - frameCarryCount;
            int got = want > 0 ? source.Read(scratch, frameCarryCount, want) : 0;
            if (got > want) got = want;
            if (got < 0) got = 0;
            total = frameCarryCount + got;
            frameCarryCount = 0;
        }
        else
        {
            int got = source.Read(scratch, 0, need);
            if (got > need) got = need;
            if (got < 0) got = 0;
            total = got;
        }
        int frames = total / channels;
        int remainder = total - frames * channels;
        if (remainder > 0)
        {
            Array.Copy(scratch, frames * channels, frameCarry, 0, remainder);
            frameCarryCount = remainder;
        }
        if (frames <= 0) return 0;
        bool useSingle = false;
        int bestChannel = 0;
        if (channels > 1)
        {
            Array.Clear(energy, 0, channels);
            double cross = 0;
            for (int f = 0; f < frames; f++)
            {
                int b = f * channels;
                for (int c = 0; c < channels; c++)
                {
                    float v = scratch[b + c];
                    if (!float.IsFinite(v)) continue;
                    energy[c] += (double)v * v;
                }
                if (channels == 2)
                {
                    float l = scratch[b], r = scratch[b + 1];
                    if (float.IsFinite(l) && float.IsFinite(r)) cross += (double)l * r;
                }
            }
            double maxE = 0, secondE = 0;
            for (int c = 0; c < channels; c++)
            {
                if (energy[c] > maxE) { secondE = maxE; maxE = energy[c]; bestChannel = c; }
                else if (energy[c] > secondE) secondE = energy[c];
            }
            if (maxE > 1e-12)
            {
                if (channels == 2)
                {
                    double norm = Math.Sqrt(energy[0] * energy[1]);
                    double corr = norm > 1e-12 ? cross / norm : 0.0;
                    if (loopback)
                        // Stereo playback sum stays intact, but a dead or anti-phase channel must not halve/cancel it.
                        useSingle = corr < -0.25 || secondE < maxE * 0.05;
                    else
                    {
                        // Microphone array: avoid flipping between L, R, and (L+R)/2 on every 10 ms buffer read.
                        // Latch the mode once energy is meaningful, and switch only if the latched mode degrades sharply.
                        if (micMode == 0 && maxE > 1e-4)
                        {
                            if (corr < 0.35 || secondE < maxE * 0.4) micMode = bestChannel + 1;
                            else micMode = -1;
                        }
                        else if (micMode > 0)
                        {
                            int cur = micMode - 1;
                            double curE = cur < channels ? energy[cur] : 0.0;
                            if (curE < maxE * 0.15 && maxE > 1e-4)
                            {
                                if (++micHoldFrames >= 10) { micMode = bestChannel + 1; micHoldFrames = 0; }
                            }
                            else micHoldFrames = 0;
                        }
                        else if (micMode == -1 && corr < 0.1 && maxE > 1e-4)
                        {
                            if (++micHoldFrames >= 10) { micMode = bestChannel + 1; micHoldFrames = 0; }
                        }
                        else micHoldFrames = 0;

                        if (micMode > 0 && micMode <= channels) { useSingle = true; bestChannel = micMode - 1; }
                        else useSingle = false;
                    }
                }
                else if (!loopback)
                {
                    useSingle = secondE < maxE * 0.5;
                }
            }
        }
        for (int f = 0; f < frames; f++)
        {
            int b = f * channels;
            if (useSingle)
            {
                float v = scratch[b + bestChannel];
                buffer[offset + f] = float.IsFinite(v) ? v : 0f;
            }
            else
            {
                double sum = 0;
                int used = 0;
                for (int c = 0; c < channels; c++)
                {
                    float v = scratch[b + c];
                    if (!float.IsFinite(v)) continue;
                    sum += v;
                    used++;
                }
                double avg = used > 0 ? sum / used : 0.0;
                float avgF = (float)avg;
                buffer[offset + f] = float.IsFinite(avgF) ? avgF : 0f;
            }
        }
        return frames;
    }
}

/// <summary>First-order 20 Hz DC blocker at the native capture rate before resampling.</summary>
internal sealed class DcBlockSampleProvider : ISampleProvider
{
    readonly ISampleProvider source;
    readonly double pole;
    double prevIn, prevOut;

    internal DcBlockSampleProvider(ISampleProvider source)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        double sr = source.WaveFormat.SampleRate;
        if (!double.IsFinite(sr) || sr < 8000.0) sr = 16000.0;
        pole = Math.Clamp(1.0 - 2.0 * Math.PI * 20.0 / sr, 0.90, 0.9999);
    }

    public WaveFormat WaveFormat => source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int n = source.Read(buffer, offset, count);
        for (int i = 0; i < n; i++)
        {
            double x = buffer[offset + i];
            if (!double.IsFinite(x)) { prevIn = 0; prevOut = 0; buffer[offset + i] = 0f; continue; }
            double y = x - prevIn + pole * prevOut;
            if (!double.IsFinite(y)) { prevIn = 0; prevOut = 0; y = 0; }
            else if (Math.Abs(y) < 1e-24) { y = 0; }
            prevIn = Math.Abs(x) < 1e-24 ? 0.0 : x;
            prevOut = y;
            buffer[offset + i] = (float)y;
        }
        return n;
    }
}

/// <summary>
/// Second-order Butterworth high-pass biquad (80 Hz by default) for the microphone path only.
/// Kills AC hum, fan rumble and desk bumps before resampling/VAD while leaving speech untouched.
/// Zero allocation per Read; non-finite samples reset the filter state instead of poisoning it.
/// </summary>
internal sealed class HighPassSampleProvider : ISampleProvider
{
    readonly ISampleProvider source;
    readonly double b0, b1, b2, a1, a2;
    readonly bool bypass;
    double z1, z2;

    internal HighPassSampleProvider(ISampleProvider source, double cutoffHz = 80.0)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        WaveFormat = source.WaveFormat;
        bypass = false;
        double fs = WaveFormat.SampleRate;
        if (!double.IsFinite(fs) || fs < 1000.0 || !double.IsFinite(cutoffHz) || cutoffHz <= 0.0 || cutoffHz >= fs * 0.45)
        {
            bypass = true;
            b0 = 1.0; b1 = 0.0; b2 = 0.0; a1 = 0.0; a2 = 0.0;
            return;
        }
        double k = Math.Tan(Math.PI * cutoffHz / fs);
        double q = 0.7071067811865476; // Butterworth Q = 1/sqrt(2)
        double norm = 1.0 / (1.0 + k / q + k * k);
        b0 = norm;
        b1 = -2.0 * norm;
        b2 = norm;
        a1 = 2.0 * (k * k - 1.0) * norm;
        a2 = (1.0 - k / q + k * k) * norm;
        if (!double.IsFinite(b0) || !double.IsFinite(b1) || !double.IsFinite(b2) ||
            !double.IsFinite(a1) || !double.IsFinite(a2))
        {
            bypass = true;
            b0 = 1.0; b1 = 0.0; b2 = 0.0; a1 = 0.0; a2 = 0.0;
        }
    }

    public WaveFormat WaveFormat { get; }

    internal void Reset()
    {
        z1 = 0.0;
        z2 = 0.0;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int n = source.Read(buffer, offset, count);
        if (bypass) return n;
        for (int i = 0; i < n; i++)
        {
            double x = buffer[offset + i];
            if (!double.IsFinite(x))
            {
                z1 = 0.0;
                z2 = 0.0;
                buffer[offset + i] = 0f;
                continue;
            }
            double y = b0 * x + z1;
            double nextZ1 = b1 * x - a1 * y + z2;
            double nextZ2 = b2 * x - a2 * y;
            // Flush sub-threshold state so long silences never decay into CPU-costly denormals.
            if (Math.Abs(nextZ1) < 1e-24) nextZ1 = 0.0;
            if (Math.Abs(nextZ2) < 1e-24) nextZ2 = 0.0;
            float outSample = (float)y;
            if (!float.IsFinite(outSample) || !double.IsFinite(nextZ1) || !double.IsFinite(nextZ2))
            {
                z1 = 0.0;
                z2 = 0.0;
                buffer[offset + i] = 0f;
                continue;
            }
            z1 = nextZ1;
            z2 = nextZ2;
            buffer[offset + i] = outSample;
        }
        return n;
    }
}

/// <summary>Soft-knee limiter: speech below 0.90 is untouched, loud peaks approach 0.999 asymptotically instead of clipping.</summary>
internal sealed class SoftLimiterSampleProvider : ISampleProvider
{
    readonly ISampleProvider source;

    internal SoftLimiterSampleProvider(ISampleProvider source)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
    }

    public WaveFormat WaveFormat => source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int n = source.Read(buffer, offset, count);
        const float knee = 0.90f, ceiling = 0.999f, head = ceiling - knee;
        for (int i = 0; i < n; i++)
        {
            float x = buffer[offset + i];
            if (!float.IsFinite(x)) { buffer[offset + i] = 0f; continue; }
            float a = MathF.Abs(x);
            buffer[offset + i] = a <= knee
                ? x
                : MathF.CopySign(knee + head * MathF.Tanh((a - knee) / head), x);
        }
        return n;
    }
}

/// <summary>
/// One live 16 kHz mono PCM feed backed by sherpa-onnx streaming recognition.
/// Microphone and loopback are independent instances; callbacks never block the device.
/// </summary>
internal sealed class SoundFeed : IDisposable
{
    const int FrameBytes = 640; // 20 ms of 16 kHz 16-bit mono
    static readonly byte[] SilenceFrame = new byte[FrameBytes];

    /// <summary>
    /// When false (default) the byte[] passed to <see cref="Samples"/> is a borrowed reusable buffer that is
    /// valid ONLY during the callback; subscribers must copy if they need it later. Set true to force an
    /// owned copy per real frame for subscribers that retain references.
    /// </summary>
    internal static volatile bool SamplesRequireOwnedBuffer = false;

    readonly bool loopback;
    SherpaAsr asr;
    IWaveIn capture;
    Task pump;
    volatile bool closed;
    volatile bool captureStopped;
    int closedFlag;
    HighPassSampleProvider micHighPass;
    Func<bool> muteHandler;
    int reconnectFlag;
    int pumpGeneration;
    readonly object captureGate = new();
    readonly CancellationTokenSource lifetime = new();
    internal event Action<string, float, bool> Recognized;
    internal event Action<byte[]> Samples;
    internal event Action<int> Level;
    internal event Action<string> Failed;

    internal SoundFeed(bool loopback = false)
    {
        this.loopback = loopback;
    }

    internal void Start(bool loopbackInput, Func<bool> muteOutput)
    {
        if (closed) throw new ObjectDisposedException(nameof(SoundFeed));
        if (loopbackInput != loopback) throw new ArgumentException("SoundFeed input kind mismatch", nameof(loopbackInput));

        asr = new SherpaAsr(null, 2, loopback);
        if (!asr.IsAvailable)
        {
            string error = string.IsNullOrWhiteSpace(asr.LoadError) ? "speech model unavailable" : asr.LoadError;
            asr.Dispose();
            asr = null;
            throw new InvalidOperationException("Speech model unavailable: " + error);
        }
        asr.PartialTextChanged += result =>
        {
            if (!closed && !string.IsNullOrWhiteSpace(result.Text))
                RaiseRecognized(result.Text, 0.9f, false);
        };
        asr.UtteranceFinalized += result =>
        {
            if (!closed && !string.IsNullOrWhiteSpace(result.Text))
                RaiseRecognized(result.Text, 0.9f, true);
        };
        asr.Failed += message => { if (!closed) RaiseFailed(message); };

        muteHandler = muteOutput;
        try
        {
            StartCapturePipeline();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    void StartCapturePipeline()
    {
        var muted = muteHandler;
        lock (captureGate)
        {
            if (closed) throw new ObjectDisposedException(nameof(SoundFeed));
            var cap = loopback ? new WasapiLoopbackCapture() : new WasapiCapture();
            capture = cap;
            Program.Log("SoundFeed " + (loopback ? "loopback" : "mic") + " format: " + cap.WaveFormat);
            var source = new BufferedWaveProvider(cap.WaveFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(700),
                DiscardOnBufferOverflow = true
            };
            var pcm = ConvertToMono(source, loopback, out micHighPass);
            captureStopped = false;
            cap.DataAvailable += (_, e) =>
            {
                if (closed || e.Buffer == null || e.BytesRecorded <= 0 || e.BytesRecorded > e.Buffer.Length) return;
                try
                {
                    if (loopback && muted != null && muted()) return;
                    source.AddSamples(e.Buffer, 0, e.BytesRecorded);
                }
                catch (ObjectDisposedException) { }
                catch { }
            };
            cap.RecordingStopped += (_, e) =>
            {
                if (closed) return;
                captureStopped = true;
                // A transient device/endpoint loss must not tear down Voice (its Error handler stops the mic);
                // log it and let the reconnect loop re-open the default device when it returns.
                Program.Log("SoundFeed " + (loopback ? "loopback" : "mic") + " capture stopped: " +
                    (e.Exception?.Message ?? "audio device disconnected") + "; reconnecting");
                ScheduleReconnect();
            };
            try
            {
                cap.StartRecording();
            }
            catch
            {
                if (ReferenceEquals(capture, cap)) capture = null;
                try { cap.Dispose(); } catch { }
                throw;
            }
            Volatile.Write(ref pumpGeneration, Volatile.Read(ref pumpGeneration) + 1);
            pump = Pump(source, pcm, muted, lifetime.Token);
        }
    }

    void ScheduleReconnect()
    {
        if (Interlocked.Exchange(ref reconnectFlag, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                int delayMs = 250;
                while (!closed)
                {
                    try { await Task.Delay(delayMs, lifetime.Token).ConfigureAwait(false); }
                    catch { return; }
                    if (closed) return;
                    var oldPump = pump;
                    if (oldPump != null)
                    {
                        try { await oldPump.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
                        catch { }
                    }
                    IWaveIn oldCap;
                    lock (captureGate)
                    {
                        if (closed) return;
                        oldCap = capture;
                        capture = null;
                    }
                    if (oldCap != null) { try { oldCap.Dispose(); } catch { } }
                    try
                    {
                        StartCapturePipeline();
                        if (!captureStopped)
                        {
                            Program.Log("SoundFeed " + (loopback ? "loopback" : "mic") + " reconnected");
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (closed) return;
                        Program.Log("SoundFeed reconnect failed: " + ex.GetBaseException().Message);
                    }
                    delayMs = Math.Min(delayMs * 2, 3000);
                }
            }
            finally
            {
                Volatile.Write(ref reconnectFlag, 0);
                if (!closed && captureStopped) ScheduleReconnect();
            }
        });
    }

    // WASAPI delivers variable native-format packets (typically 10 ms). Pull whole 20 ms
    // frames only once the native buffer actually holds >=20 ms so BufferedWaveProvider never
    // zero-pads partial reads into silence dropouts; emit silence only during true idle gaps.
    async Task Pump(BufferedWaveProvider source, IWaveProvider pcm, Func<bool> muted, CancellationToken ct)
    {
        int sourceFrameBytes = Math.Max(source.WaveFormat.BlockAlign,
            (int)Math.Ceiling(source.WaveFormat.AverageBytesPerSecond * 0.02));
        // One work buffer per feed lifetime; reused every tick (zero per-frame heap allocation).
        var work = new byte[FrameBytes];
        var carry = new byte[FrameBytes];
        int carryLen = 0;
        int idleTicks = 0;
        int myGeneration = Volatile.Read(ref pumpGeneration);
        bool StopRequested() => closed || captureStopped || myGeneration != Volatile.Read(ref pumpGeneration);
        void ProcessFrame(int validRead)
        {
            if (!loopback)
            {
                int level = MeasureMicLevel(work, validRead);
                if (validRead > 0) asr?.AcceptPcm16(work, validRead);
                EmitSamples(work);
                RaiseLevelEvent(level);
            }
            else
            {
                if (validRead > 0) asr?.AcceptPcm16(work, validRead);
                EmitSamples(work);
                if (validRead > 0) RaiseLevel(work, validRead);
                else EchoMonitor.ReportPlaybackRms(0F);
            }
        }
        // 20 ms tick matches 640-byte 20 ms frames (halves idle timer wakeups from 100 Hz to 50 Hz).
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (StopRequested()) break;
                bool mute = loopback && muted != null && muted();
                if (mute)
                {
                    source.ClearBuffer();
                    carryLen = 0;
                    idleTicks++;
                    ResetHighPass();
                    // Push silence immediately during mute so ASR endpoints aren't delayed.
                    asr?.AcceptPcm16(SilenceFrame);
                    EmitSamples(SilenceFrame);
                    RaiseLevelEvent(0);
                    EchoMonitor.ReportPlaybackRms(0F);
                    continue;
                }
                if (source.BufferedBytes < sourceFrameBytes)
                {
                    idleTicks++;
                    // Loopback stops firing DataAvailable when desktop audio is silent; feed steady
                    // 20 ms silence after 40 ms idle so ASR endpoints finalize promptly.
                    if (idleTicks >= 2)
                    {
                        if (carryLen > 0)
                        {
                            Array.Clear(work, 0, FrameBytes);
                            Buffer.BlockCopy(carry, 0, work, 0, carryLen);
                            int valid = carryLen & ~1;
                            carryLen = 0;
                            ProcessFrame(valid);
                        }
                        else
                        {
                            asr?.AcceptPcm16(SilenceFrame);
                            EmitSamples(SilenceFrame);
                            RaiseLevelEvent(0);
                        }
                        // Reset after flushing the carried tail so its last samples keep filter continuity.
                        if (idleTicks == 2 && !loopback) ResetHighPass();
                    }
                    // Zero EchoMonitor gaps: loopback always reports its current envelope (0 while idle).
                    if (loopback) EchoMonitor.ReportPlaybackRms(0F);
                    continue;
                }
                idleTicks = 0;
                int frames = 0;
                // Drain up to 100 ms per tick to catch up after scheduling jitter without overflow.
                while (frames < 5 && source.BufferedBytes >= sourceFrameBytes)
                {
                    if (StopRequested()) break;
                    // Accumulate short resampler reads into one whole 20 ms frame instead of
                    // waiting a full timer tick per partial chunk (prevents starvation dropouts).
                    int attempts = 0;
                    while (carryLen < FrameBytes && attempts++ < 8)
                    {
                        int want = FrameBytes - carryLen;
                        int read = 0;
                        try { read = pcm.Read(carry, carryLen, want); } catch { read = 0; }
                        if (read <= 0) break;
                        if (read > want) read = want;
                        carryLen += read;
                    }
                    if (carryLen < FrameBytes) break;
                    Buffer.BlockCopy(carry, 0, work, 0, FrameBytes);
                    carryLen = 0;
                    ProcessFrame(FrameBytes);
                    frames++;
                }
                if (loopback && frames == 0 && carryLen == 0) EchoMonitor.ReportPlaybackRms(0F);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed) RaiseFailed(ex.Message); }
        finally { if (loopback) EchoMonitor.ReportPlaybackRms(0F); }
    }

    void RaiseRecognized(string text, float confidence, bool final)
    {
        var handler = Recognized;
        if (handler == null) return;
        foreach (Action<string, float, bool> h in handler.GetInvocationList())
        {
            try { h(text, confidence, final); } catch { }
        }
    }

    void RaiseFailed(string message)
    {
        var handler = Failed;
        if (handler == null) return;
        foreach (Action<string> h in handler.GetInvocationList())
        {
            try { h(message); } catch { }
        }
    }

    void EmitSamples(byte[] frame)
    {
        var handler = Samples;
        if (handler == null) return;
        if (!SamplesRequireOwnedBuffer)
        {
            foreach (Action<byte[]> h in handler.GetInvocationList())
            {
                try { h(frame); } catch { }
            }
            return;
        }
        foreach (Action<byte[]> h in handler.GetInvocationList())
        {
            var copy = new byte[frame.Length];
            Buffer.BlockCopy(frame, 0, copy, 0, frame.Length);
            try { h(copy); } catch { }
        }
    }

    void RaiseLevelEvent(int level)
    {
        var handler = Level;
        if (handler == null) return;
        foreach (Action<int> h in handler.GetInvocationList())
        {
            try { h(level); } catch { }
        }
    }

    void ResetHighPass() => micHighPass?.Reset();

    // The mic-only 80 Hz Butterworth high-pass already ran at the native capture rate in ConvertToMono;
    // this measures the conditioned 16 kHz frame level for the UI meter without touching the samples.
    int MeasureMicLevel(byte[] pcm16, int byteCount)
    {
        int samples = byteCount / 2;
        if (samples == 0) return 0;
        double sum = 0;
        for (int i = 0; i < samples; i++)
        {
            double x = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8)) / 32768.0;
            sum += x * x;
        }
        double rms = Math.Sqrt(sum / samples);
        if (!double.IsFinite(rms)) rms = 0;
        return Math.Clamp((int)Math.Round(rms * 1200.0), 0, 100);
    }

    void RaiseLevel(byte[] pcm16, int byteCount)
    {
        double sum = 0;
        int samples = byteCount / 2;
        if (samples == 0) return;
        for (int i = 0; i < samples; i++)
        {
            double v = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8)) / 32768.0;
            sum += v * v;
        }
        float rms = (float)Math.Sqrt(sum / samples);
        if (!float.IsFinite(rms)) rms = 0F;
        EchoMonitor.ReportPlaybackRms(rms);
        int level = Math.Clamp((int)Math.Round(rms * 450.0), 0, 100);
        RaiseLevelEvent(level);
    }

    internal static IWaveProvider ConvertToMono(IWaveProvider source) => ConvertToMono(source, loopback: true);

    internal static IWaveProvider ConvertToMono(IWaveProvider source, bool loopback) => ConvertToMono(source, loopback, out _);

    internal static IWaveProvider ConvertToMono(IWaveProvider source, bool loopback, out HighPassSampleProvider highPass)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        var samples = source.ToSampleProvider();
        if (samples.WaveFormat.Channels > 1)
            samples = new MonoDownmixSampleProvider(samples, loopback);
        samples = new DcBlockSampleProvider(samples);
        // 80 Hz 2nd-order Butterworth high-pass on the microphone path only (never loopback).
        highPass = loopback ? null : new HighPassSampleProvider(samples, 80.0);
        if (highPass != null) samples = highPass;
        if (samples.WaveFormat.SampleRate != SherpaAsr.SampleRate)
            samples = new WdlResamplingSampleProvider(samples, SherpaAsr.SampleRate);
        samples = new SoftLimiterSampleProvider(samples);
        return new SampleToWaveProvider16(samples);
    }

    static void WaitForDispose(Task task, string name)
    {
        if (task == null) return;
        try
        {
            if (!task.Wait(750))
            {
                Program.Log("SoundFeed " + name + " dispose exceeded 750 ms; shutdown continues");
                _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            Program.Log("SoundFeed " + name + " dispose: " + ex.GetBaseException().Message);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closedFlag, 1) != 0) return;
        closed = true;
        Task oldPump;
        IWaveIn oldCapture;
        SherpaAsr oldAsr;
        lock (captureGate)
        {
            lifetime.Cancel();
            oldPump = pump;
            pump = null;
            oldCapture = capture;
            capture = null;
            oldAsr = asr;
            asr = null;
        }
        var captureDispose = oldCapture == null ? null : Task.Run(() =>
        {
            try { oldCapture.StopRecording(); } catch { }
            try { oldCapture.Dispose(); } catch { }
        });
        bool pumpDone = true;
        if (oldPump != null)
        {
            try { pumpDone = oldPump.Wait(450); }
            catch { pumpDone = true; }
        }
        // Dispose the native recognizer only after the pump has actually stopped calling AcceptPcm16.
        Task recognizerDispose = null;
        if (oldAsr != null)
        {
            if (pumpDone)
                recognizerDispose = Task.Run(() => { try { oldAsr.Dispose(); } catch { } });
            else
                recognizerDispose = oldPump!.ContinueWith(_ => { try { oldAsr.Dispose(); } catch { } }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        WaitForDispose(captureDispose, "capture");
        WaitForDispose(recognizerDispose, "recognizer");
        if (pumpDone) lifetime.Dispose();
        else _ = oldPump!.ContinueWith(_ => lifetime.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
