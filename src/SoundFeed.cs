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
/// One live 16 kHz mono PCM feed backed by sherpa-onnx streaming recognition.
/// Microphone and loopback are independent instances; callbacks never block the device.
/// </summary>
internal sealed class SoundFeed : IDisposable
{
    readonly bool loopback;
    SherpaAsr asr;
    IWaveIn capture;
    Task pump;
    volatile bool closed;
    double hpPrevIn, hpPrevOut;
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

        asr = new SherpaAsr();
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
                Recognized?.Invoke(result.Text, 0.9f, false);
        };
        asr.UtteranceFinalized += result =>
        {
            if (!closed && !string.IsNullOrWhiteSpace(result.Text))
                Recognized?.Invoke(result.Text, 0.9f, true);
        };
        asr.Failed += message => { if (!closed) Failed?.Invoke(message); };

        try
        {
            capture = loopback ? new WasapiLoopbackCapture() : new WasapiCapture();
            Program.Log("SoundFeed " + (loopback ? "loopback" : "mic") + " format: " + capture.WaveFormat);
            var source = new BufferedWaveProvider(capture.WaveFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(700),
                DiscardOnBufferOverflow = true
            };
            var pcm = ConvertToMono(source);
            capture.DataAvailable += (_, e) =>
            {
                if (closed || e.BytesRecorded <= 0) return;
                if (loopback && muteOutput()) return;
                source.AddSamples(e.Buffer, 0, e.BytesRecorded);
            };
            capture.RecordingStopped += (_, e) =>
            {
                if (!closed) Failed?.Invoke(e.Exception?.Message ?? "Audio device disconnected.");
            };
            pump = Pump(source, pcm, muteOutput, lifetime.Token);
            capture.StartRecording();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // WASAPI delivers variable native-format packets (typically 10 ms). Pull whole 20 ms
    // frames only once the native buffer actually holds >=20 ms so BufferedWaveProvider never
    // zero-pads partial reads into silence dropouts; emit silence only during true idle gaps.
    async Task Pump(BufferedWaveProvider source, IWaveProvider pcm, Func<bool> muted, CancellationToken ct)
    {
        const int frameBytes = 640; // 20 ms of 16 kHz 16-bit mono
        int sourceFrameBytes = Math.Max(source.WaveFormat.BlockAlign,
            (int)Math.Ceiling(source.WaveFormat.AverageBytesPerSecond * 0.02));
        var silence = new byte[frameBytes];
        int idleTicks = 0;
        // 20 ms tick matches 640-byte 20 ms frames (halves idle timer wakeups from 100 Hz to 50 Hz).
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                bool mute = loopback && muted();
                if (mute)
                {
                    source.ClearBuffer();
                    idleTicks++;
                    if ((idleTicks & 1) == 0)
                    {
                        asr?.AcceptPcm16(silence);
                        Samples?.Invoke(silence);
                        Level?.Invoke(0);
                    }
                    continue;
                }
                if (source.BufferedBytes < sourceFrameBytes)
                {
                    idleTicks++;
                    // Loopback stops firing DataAvailable when desktop audio is silent; feed steady
                    // 20 ms silence after 40 ms idle so ASR endpoints finalize promptly.
                    if (idleTicks >= 4 && (idleTicks & 1) == 0)
                    {
                        asr?.AcceptPcm16(silence);
                        Samples?.Invoke(silence);
                        Level?.Invoke(0);
                    }
                    continue;
                }
                idleTicks = 0;
                int frames = 0;
                // Drain up to 100 ms per tick to catch up after scheduling jitter without overflow.
                while (frames < 5 && source.BufferedBytes >= sourceFrameBytes)
                {
                    var block = new byte[frameBytes];
                    int read = 0;
                    try { read = pcm.Read(block, 0, frameBytes); } catch { read = 0; }
                    if (read <= 0) break;
                    if (read < frameBytes)
                        Array.Clear(block, Math.Max(0, read), frameBytes - Math.Max(0, read));
                    if (!loopback)
                    {
                        int level = ConditionMic(block);
                        asr?.AcceptPcm16(block);
                        Samples?.Invoke(block);
                        Level?.Invoke(level);
                    }
                    else
                    {
                        asr?.AcceptPcm16(block);
                        Samples?.Invoke(block);
                        RaiseLevel(block);
                    }
                    frames++;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed) Failed?.Invoke(ex.Message); }
    }

    // 85 Hz 1st-order high-pass filter removes laptop fan rumble & DC offset before ASR
    // without gating or distorting speech formants.
    int ConditionMic(byte[] pcm16)
    {
        int samples = pcm16.Length / 2;
        if (samples == 0) return 0;
        const double alpha = 0.967; // RC high-pass ~85 Hz at 16 kHz
        double sum = 0;
        for (int i = 0; i < samples; i++)
        {
            double x = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8)) / 32768.0;
            double y = alpha * (hpPrevOut + x - hpPrevIn);
            hpPrevIn = x;
            hpPrevOut = y;
            short outSample = (short)Math.Clamp((int)Math.Round(y * 32768.0), short.MinValue, short.MaxValue);
            pcm16[i * 2] = (byte)(outSample & 0xFF);
            pcm16[i * 2 + 1] = (byte)((outSample >> 8) & 0xFF);
            sum += y * y;
        }
        return Math.Clamp((int)Math.Round(Math.Sqrt(sum / samples) * 1200.0), 0, 100);
    }

    void RaiseLevel(byte[] pcm16)
    {
        double sum = 0;
        int samples = pcm16.Length / 2;
        if (samples == 0) return;
        for (int i = 0; i < samples; i++)
        {
            double v = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8)) / 32768.0;
            sum += v * v;
        }
        float rms = (float)Math.Sqrt(sum / samples);
        EchoMonitor.ReportPlaybackRms(rms);
        int level = Math.Clamp((int)Math.Round(rms * 450.0), 0, 100);
        Level?.Invoke(level);
    }

    internal static IWaveProvider ConvertToMono(IWaveProvider source)
    {
        var samples = source.ToSampleProvider();
        if (samples.WaveFormat.Channels > 2)
            samples = new MultiplexingSampleProvider(new[] { samples }, 2);
        if (samples.WaveFormat.Channels == 2) samples = new StereoToMonoSampleProvider(samples);
        else if (samples.WaveFormat.Channels != 1)
            throw new NotSupportedException("Audio device has an unsupported channel layout.");
        if (samples.WaveFormat.SampleRate != SherpaAsr.SampleRate)
            samples = new WdlResamplingSampleProvider(samples, SherpaAsr.SampleRate);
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
        if (closed) return;
        closed = true;
        lifetime.Cancel();
        var oldCapture = capture;
        capture = null;
        var captureDispose = oldCapture == null ? null : Task.Run(() =>
        {
            try { oldCapture.StopRecording(); } catch { }
            try { oldCapture.Dispose(); } catch { }
        });
        var oldAsr = asr;
        asr = null;
        var recognizerDispose = oldAsr == null ? null : Task.Run(oldAsr.Dispose);
        WaitForDispose(captureDispose, "capture");
        WaitForDispose(recognizerDispose, "recognizer");

        var oldPump = pump;
        bool pumpDone = true;
        if (oldPump != null)
        {
            try { pumpDone = oldPump.Wait(300); }
            catch { pumpDone = true; }
        }
        if (pumpDone) lifetime.Dispose();
        else _ = oldPump.ContinueWith(_ => lifetime.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
