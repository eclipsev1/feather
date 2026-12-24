using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Lightning;

internal sealed record StreamerModeStatus(
    bool Running,
    int Port,
    int Clients,
    double Fps,
    double LastMaskMs,
    int MaskedBoxes,
    bool PrivacyCurtain,
    string Detector,
    long DroppedFrames);

/// <summary>
/// Viewer-only Streamer Mode: a strict 127.0.0.1 HTTP/MJPEG server for OBS Browser Source, Streamlabs
/// or Discord (through a virtual camera). Every frame is captured, privacy-masked in place and JPEG-encoded
/// before it is published to any client; the physical monitor is never modified. With zero clients the
/// capture loop blocks on a semaphore (no capture, no encode, no CPU/GPU work).
/// </summary>
internal sealed class StreamerModeServer : IDisposable
{
    const int MaxClients = 4;
    const int MaxConnections = 32;
    const int MaxHeaderBytes = 8 * 1024;
    const int HeaderTimeoutMs = 2000;
    const int FrameIntervalMs = 80;           // ~12.5 fps cap; capture/mask/encode time counts toward it
    const int PreviewOnlyIntervalMs = 750;    // ~1.3 fps when only local preview window is open (saves CPU & OCR gate)
    const int SmallWriteTimeoutMs = 5000;
    const int StreamWriteTimeoutMs = 10_000;
    const int StreamMaxWidth = 1280;
    const long JpegQuality = 78;
    const int CachedKeepaliveMs = 500;
    const int StopJoinWaitMs = 100;
    const string Boundary = "featherframe";

    static readonly JsonSerializerOptions HealthJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    const string CspHeader = "Content-Security-Policy: default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; script-src 'unsafe-inline'\r\n";

    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    static readonly byte[] CrlfBytes = { 13, 10 };
    static readonly byte[] StreamHeadBytes = Encoding.ASCII.GetBytes(
        "HTTP/1.1 200 OK\r\n" +
        "Content-Type: multipart/x-mixed-replace; boundary=" + Boundary + "\r\n" +
        "Cache-Control: no-store\r\n" +
        "Pragma: no-cache\r\n" +
        "Connection: close\r\n" +
        "X-Content-Type-Options: nosniff\r\n" +
        "Referrer-Policy: no-referrer\r\n" +
        "X-Frame-Options: DENY\r\n" +
        "\r\n");

    const string HtmlTemplate = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Streamer Mode</title>
        <style>
        html,body{margin:0;padding:0;width:100%;height:100%;background:#000;overflow:hidden}
        #v{display:block;width:100vw;height:100vh;object-fit:contain;background:#000}
        #st{position:fixed;left:0;right:0;bottom:14px;text-align:center;color:#8b95a5;font:600 13px/1.4 system-ui,-apple-system,"Segoe UI",sans-serif;letter-spacing:.04em;pointer-events:none;display:none}
        </style>
        </head>
        <body>
        <img id='v' alt='' src='/stream.mjpeg?t=__TOKEN__'>
        <div id='st'>Waiting for feed...</div>
        <script>
        (function(){
          var img=document.getElementById('v');
          var st=document.getElementById('st');
          var base='/stream.mjpeg?t=__TOKEN__';
          var retry=0,timer=0,last=Date.now();
          function schedule(){
            if(timer)return;
            st.style.display='block';
            var wait=Math.min(4000,300*Math.pow(2,retry));
            if(retry<4)retry++;
            timer=setTimeout(function(){
              timer=0;
              last=Date.now();
              img.src=base+'&r='+Date.now();
            },wait);
          }
          img.addEventListener('load',function(){
            last=Date.now();
            retry=0;
            st.style.display='none';
          });
          img.addEventListener('error',function(){schedule();});
          setInterval(function(){
            if(!timer&&Date.now()-last>8000)schedule();
          },2000);
        })();
        </script>
        </body>
        </html>
        """;

    readonly object gate = new();
    Session session;
    volatile bool pixelate;
    Action<Action> postUi;
    CleanShareForm previewForm;
    Rectangle previewScreenRect = Rectangle.Empty;
    volatile bool previewVisible;
    long lastPreviewTitleTick;

    internal static StreamerModeServer I { get; } = new();

    internal StreamerModeServer() { }

    internal void BindUiDispatch(Action<Action> dispatch) => postUi = dispatch;

    internal bool PreviewVisible => previewVisible;

    internal void ShowPreviewWindow()
    {
        if (postUi == null) return;
        postUi(() =>
        {
            if (Volatile.Read(ref session) == null) return;
            if (previewForm == null || previewForm.IsDisposed)
            {
                previewForm = new CleanShareForm(this);
                previewForm.FormClosed += (_, _) =>
                {
                    previewVisible = false;
                    previewScreenRect = Rectangle.Empty;
                    previewForm = null;
                };
                previewForm.Move += (_, _) => UpdatePreviewBounds();
                previewForm.Resize += (_, _) => UpdatePreviewBounds();
                previewForm.VisibleChanged += (_, _) => UpdatePreviewBounds();
            }
            if (!previewForm.Visible) previewForm.Show();
            if (previewForm.WindowState == System.Windows.Forms.FormWindowState.Minimized)
                previewForm.WindowState = System.Windows.Forms.FormWindowState.Normal;
            UpdatePreviewBounds();
            var s = Volatile.Read(ref session);
            if (s != null) SignalWake(s);
        });
    }

    internal void HidePreviewWindow()
    {
        if (postUi == null) return;
        postUi(() =>
        {
            previewVisible = false;
            previewScreenRect = Rectangle.Empty;
            var f = previewForm;
            previewForm = null;
            if (f != null && !f.IsDisposed)
            {
                try { f.Close(); } catch { }
                try { f.Dispose(); } catch { }
            }
        });
    }

    internal void TogglePreviewWindow()
    {
        if (previewVisible) HidePreviewWindow();
        else ShowPreviewWindow();
    }

    void UpdatePreviewBounds()
    {
        var f = previewForm;
        if (f == null || f.IsDisposed || !f.Visible ||
            f.WindowState == System.Windows.Forms.FormWindowState.Minimized)
        {
            previewVisible = false;
            previewScreenRect = Rectangle.Empty;
            return;
        }
        previewVisible = true;
        previewScreenRect = f.Bounds;
    }

    void PushPreviewFrame(Bitmap maskedBmp, int maskedBoxes, bool curtain, double fps)
    {
        if (!previewVisible || postUi == null || maskedBmp == null) return;
        Bitmap copy = null;
        try { copy = (Bitmap)maskedBmp.Clone(); }
        catch { return; }
        long now = Environment.TickCount64;
        bool updateTitle = now - Interlocked.Read(ref lastPreviewTitleTick) >= 500;
        if (updateTitle) Interlocked.Exchange(ref lastPreviewTitleTick, now);
        string title = updateTitle
            ? (curtain
                ? "Feather Clean Share — Protected content hidden"
                : $"Feather Clean Share — {maskedBoxes} hidden · {fps:0.0} fps (Discord / Zoom / Teams / OBS)")
            : null;
        try
        {
            postUi(() =>
            {
                var f = previewForm;
                if (f == null || f.IsDisposed || !f.Visible)
                {
                    copy.Dispose();
                    return;
                }
                f.SetFrame(copy);
                if (title != null && f.Text != title) f.Text = title;
            });
        }
        catch { copy.Dispose(); }
    }

    sealed class CleanShareForm : System.Windows.Forms.Form
    {
        readonly StreamerModeServer owner;
        readonly object frameGate = new();
        Bitmap current;

        internal CleanShareForm(StreamerModeServer owner)
        {
            this.owner = owner;
            Text = "Feather Clean Share — Discord / Zoom / Teams / OBS";
            BackColor = Color.FromArgb(12, 14, 18);
            ClientSize = new Size(1280, 720);
            MinimumSize = new Size(320, 180);
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            TopMost = false;
            DoubleBuffered = true;
            SetStyle(System.Windows.Forms.ControlStyles.AllPaintingInWmPaint |
                     System.Windows.Forms.ControlStyles.UserPaint |
                     System.Windows.Forms.ControlStyles.OptimizedDoubleBuffer, true);
        }

        internal void SetFrame(Bitmap next)
        {
            Bitmap old;
            lock (frameGate)
            {
                old = current;
                current = next;
            }
            old?.Dispose();
            Invalidate();
        }

        protected override void OnPaint(System.Windows.Forms.PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Color.FromArgb(12, 14, 18));
            Bitmap snap;
            lock (frameGate) snap = current;
            if (snap == null)
            {
                using var brush = new SolidBrush(Color.FromArgb(150, 160, 178));
                using var font = new Font("Segoe UI Semibold", 13f);
                using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("Feather Clean Share ready.\nShare THIS window in Discord, Zoom, Teams, Meet, Slack, or OBS.\nYour real monitor stays unmasked.", font, brush, ClientRectangle, fmt);
                return;
            }
            int cw = ClientSize.Width, ch = ClientSize.Height;
            if (cw <= 0 || ch <= 0) return;
            float scale = Math.Min((float)cw / snap.Width, (float)ch / snap.Height);
            int dw = Math.Max(1, (int)Math.Round(snap.Width * scale));
            int dh = Math.Max(1, (int)Math.Round(snap.Height * scale));
            int dx = (cw - dw) / 2;
            int dy = (ch - dh) / 2;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(snap, new Rectangle(dx, dy, dw, dh));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Bitmap old;
                lock (frameGate) { old = current; current = null; }
                old?.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal bool IsRunning => Volatile.Read(ref session) != null;

    internal int Port
    {
        get
        {
            var s = Volatile.Read(ref session);
            return s != null ? s.Port : 0;
        }
    }

    internal string Token
    {
        get
        {
            var s = Volatile.Read(ref session);
            return s != null ? s.Token : "";
        }
    }

    internal string ViewerUrl
    {
        get
        {
            var s = Volatile.Read(ref session);
            if (s == null) return "";
            return string.Format(CultureInfo.InvariantCulture, "http://127.0.0.1:{0}/?t={1}", s.Port, s.Token);
        }
    }

    internal bool Pixelate
    {
        get => pixelate;
        set => pixelate = value;
    }

    internal bool Start(int port = 17845, bool pixelate = false, Func<Bitmap> captureOverride = null)
    {
        if (port < 0 || port > 65535) return false;
        lock (gate)
        {
            if (Volatile.Read(ref session) != null) return false;
            TcpListener listener = null;
            Session s = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start(16);
                var ep = listener.LocalEndpoint as IPEndPoint;
                if (ep == null || ep.Address == null || !IPAddress.IsLoopback(ep.Address) || ep.Port <= 0 || ep.Port > 65535)
                {
                    try { listener.Stop(); } catch { }
                    return false;
                }
                s = new Session
                {
                    Listener = listener,
                    Port = ep.Port,
                    Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
                    CaptureOverride = captureOverride
                };
                s.Html = Encoding.UTF8.GetBytes(BuildHtml(s.Token));
                this.pixelate = pixelate;
                Volatile.Write(ref session, s);
                s.CaptureTask = Task.Run(() => CaptureLoopAsync(s));
                s.AcceptTask = Task.Run(() => AcceptLoopAsync(s));
                Program.Log("StreamerMode listening on 127.0.0.1:" + s.Port.ToString(CultureInfo.InvariantCulture));
                return true;
            }
            catch (Exception ex)
            {
                if (s != null)
                {
                    try { s.Cts.Cancel(); } catch { }
                    try { s.Listener?.Stop(); } catch { }
                    if (ReferenceEquals(Volatile.Read(ref session), s)) Volatile.Write(ref session, null);
                }
                try { listener?.Stop(); } catch { }
                Program.Log("StreamerMode start failed: " + ex.Message);
                return false;
            }
        }
    }

    internal void Stop()
    {
        Session s;
        lock (gate)
        {
            s = Volatile.Read(ref session);
            if (s == null) return;
            s.Stopping = true;
            Volatile.Write(ref session, null);
            try { s.Cts.Cancel(); } catch { }
            try { s.Listener?.Stop(); } catch { }
        }
        lock (s.Gate)
        {
            for (int i = 0; i < s.Clients.Count; i++)
            {
                try { s.Clients[i].Frames.Writer.TryComplete(); } catch { }
            }
            s.Clients.Clear();
            // Abort pending reads/writes immediately so MJPEG viewers and connection handlers unwind without waiting for timeouts.
            foreach (var ns in s.Streams)
            {
                try { ns.Dispose(); } catch { }
            }
            s.Streams.Clear();
            foreach (var tcp in s.Sockets)
            {
                try { tcp.Close(); } catch { }
            }
            s.Sockets.Clear();
        }
        SignalWake(s);
        HidePreviewWindow();
        bool joined = false;
        Task[] waitTasks = Array.Empty<Task>();
        try
        {
            var tasks = new List<Task>(2);
            if (s.AcceptTask != null) tasks.Add(s.AcceptTask);
            if (s.CaptureTask != null) tasks.Add(s.CaptureTask);
            waitTasks = tasks.ToArray();
            joined = waitTasks.Length == 0 || Task.WaitAll(waitTasks, StopJoinWaitMs);
        }
        catch { joined = false; }
        // Cts is left for GC: connection handlers may still be linking to its token while they unwind.
        if (joined)
        {
            try { s.Wake.Dispose(); } catch { }
        }
        else if (waitTasks.Length > 0)
        {
            _ = Task.WhenAll(waitTasks).ContinueWith(_ =>
            {
                try { s.Wake.Dispose(); } catch { }
            }, TaskScheduler.Default);
        }
    }

    internal StreamerModeStatus GetStatus()
    {
        var s = Volatile.Read(ref session);
        if (s == null) return new StreamerModeStatus(false, 0, 0, 0, 0, 0, false, "", 0);
        int clients;
        lock (s.Gate) clients = s.Clients.Count;
        return new StreamerModeStatus(
            Running: !s.Stopping,
            Port: s.Port,
            Clients: clients,
            Fps: Math.Round(Volatile.Read(ref s.Fps), 1),
            LastMaskMs: Volatile.Read(ref s.LastMaskMs),
            MaskedBoxes: Volatile.Read(ref s.MaskedBoxes),
            PrivacyCurtain: s.PrivacyCurtain,
            Detector: s.Detector ?? "",
            DroppedFrames: Interlocked.Read(ref s.DroppedFrames));
    }

    public void Dispose() => Stop();

    // ---------- session / client state ----------

    sealed class Session
    {
        internal readonly CancellationTokenSource Cts = new();
        internal readonly SemaphoreSlim Wake = new(0, int.MaxValue);
        internal readonly object Gate = new();
        internal readonly List<ClientState> Clients = new(MaxClients);
        internal readonly HashSet<TcpClient> Sockets = new();
        internal readonly HashSet<NetworkStream> Streams = new();
        internal TcpListener Listener;
        internal Task AcceptTask;
        internal Task CaptureTask;
        internal string Token = "";
        internal byte[] Html = Array.Empty<byte>();
        internal Func<Bitmap> CaptureOverride;
        internal int Port;
        internal long DroppedFrames;
        internal double Fps;
        internal double LastMaskMs;
        internal int MaskedBoxes;
        internal volatile bool PrivacyCurtain;
        internal volatile string Detector = "";
        internal volatile bool Stopping;
    }

    sealed class ClientState
    {
        internal readonly Channel<byte[]> Frames;
        internal int Pending;

        internal ClientState()
        {
            Frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
                AllowSynchronousContinuations = false
            });
        }
    }

    // ---------- accept loop ----------

    async Task AcceptLoopAsync(Session s)
    {
        var ct = s.Cts.Token;
        var listener = s.Listener;
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(20, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }
            catch (Exception)
            {
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(20, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }
            if (tcp == null) continue;
            bool accepted = false;
            lock (s.Gate)
            {
                if (!s.Stopping && s.Sockets.Count < MaxConnections)
                {
                    s.Sockets.Add(tcp);
                    accepted = true;
                }
            }
            if (!accepted)
            {
                try { tcp.Close(); } catch { }
                if (s.Stopping) break;
                continue;
            }
            try
            {
                _ = Task.Run(() => HandleConnectionAsync(s, tcp));
            }
            catch
            {
                lock (s.Gate) s.Sockets.Remove(tcp);
                try { tcp.Close(); } catch { }
            }
        }
    }

    // ---------- connection handling ----------

    async Task HandleConnectionAsync(Session s, TcpClient tcp)
    {
        NetworkStream stream = null;
        ClientState state = null;
        bool streamTracked = false;
        try
        {
            try { tcp.NoDelay = true; } catch { }
            stream = tcp.GetStream();
            lock (s.Gate)
            {
                if (!s.Stopping && stream != null)
                {
                    s.Streams.Add(stream);
                    streamTracked = true;
                }
            }
            if (!streamTracked) return;
            var ct = s.Cts.Token;

            var (headerText, readStatus) = await ReadHeadersAsync(stream, ct).ConfigureAwait(false);
            if (readStatus < 0) return;
            if (readStatus > 0)
            {
                await SendSimpleAsync(stream, readStatus, null, ct).ConfigureAwait(false);
                return;
            }

            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0)
            {
                await SendSimpleAsync(stream, 400, null, ct).ConfigureAwait(false);
                return;
            }
            string[] rl = lines[0].Split(' ');
            if (rl.Length != 3 || rl[0].Length == 0 || rl[1].Length == 0 || rl[2].Length == 0)
            {
                await SendSimpleAsync(stream, 400, null, ct).ConfigureAwait(false);
                return;
            }
            string method = rl[0];
            string target = rl[1];
            string version = rl[2];
            if (!version.StartsWith("HTTP/1.", StringComparison.Ordinal))
            {
                await SendSimpleAsync(stream, 400, null, ct).ConfigureAwait(false);
                return;
            }

            string host = null;
            bool hostSeen = false;
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0) continue;
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    await SendSimpleAsync(stream, 400, null, ct).ConfigureAwait(false);
                    return;
                }
                string name = line[..colon].Trim();
                if (name.Length == 0)
                {
                    await SendSimpleAsync(stream, 400, null, ct).ConfigureAwait(false);
                    return;
                }
                if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
                {
                    if (hostSeen)
                    {
                        await SendSimpleAsync(stream, 400, null, ct).ConfigureAwait(false);
                        return;
                    }
                    hostSeen = true;
                    host = line[(colon + 1)..].Trim();
                }
            }

            if (!IsAllowedHost(s, host))
            {
                await SendSimpleAsync(stream, 403, null, ct).ConfigureAwait(false);
                return;
            }
            if (!string.Equals(method, "GET", StringComparison.Ordinal))
            {
                await SendSimpleAsync(stream, 405, "Allow: GET\r\n", ct).ConfigureAwait(false);
                return;
            }
            if (target.Length > 4096)
            {
                await SendSimpleAsync(stream, 400, null, ct).ConfigureAwait(false);
                return;
            }

            string path;
            string query;
            int qIdx = target.IndexOf('?');
            if (qIdx >= 0)
            {
                path = target[..qIdx];
                query = target[(qIdx + 1)..];
            }
            else
            {
                path = target;
                query = "";
            }
            if (path.Length == 0 || path[0] != '/')
            {
                await SendSimpleAsync(stream, 400, null, ct).ConfigureAwait(false);
                return;
            }

            QueryTokenStatus tokenStatus = TryReadTokenParam(query, out string provided);
            if (tokenStatus != QueryTokenStatus.Ok)
            {
                int status = tokenStatus is QueryTokenStatus.Malformed or QueryTokenStatus.Duplicate ? 400 : 403;
                await SendSimpleAsync(stream, status, null, ct).ConfigureAwait(false);
                return;
            }
            if (!TokenMatches(s.Token, provided))
            {
                await SendSimpleAsync(stream, 403, null, ct).ConfigureAwait(false);
                return;
            }

            if (path == "/" || path == "/index.html")
            {
                byte[] resp = BuildResponse(200, "OK", "text/html; charset=utf-8", s.Html, CspHeader);
                await WriteWithTimeoutAsync(stream, resp, ct, SmallWriteTimeoutMs).ConfigureAwait(false);
                return;
            }
            if (path == "/health")
            {
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(GetStatus(), HealthJsonOptions);
                byte[] resp = BuildResponse(200, "OK", "application/json; charset=utf-8", json, null);
                await WriteWithTimeoutAsync(stream, resp, ct, SmallWriteTimeoutMs).ConfigureAwait(false);
                return;
            }
            if (path == "/stream.mjpeg")
            {
                var client = new ClientState();
                bool admitted = false;
                lock (s.Gate)
                {
                    if (!s.Stopping && s.Clients.Count < MaxClients)
                    {
                        s.Clients.Add(client);
                        admitted = true;
                    }
                }
                if (!admitted)
                {
                    await SendSimpleAsync(stream, 503, "Retry-After: 1\r\n", ct).ConfigureAwait(false);
                    return;
                }
                state = client;
                SignalWake(s);
                if (!await WriteWithTimeoutAsync(stream, StreamHeadBytes, ct, SmallWriteTimeoutMs).ConfigureAwait(false))
                    return;
                var reader = client.Frames.Reader;
                while (!ct.IsCancellationRequested)
                {
                    byte[] frame;
                    try
                    {
                        if (!await reader.WaitToReadAsync(ct).ConfigureAwait(false)) break;
                        if (!reader.TryRead(out frame)) continue;
                    }
                    catch (OperationCanceledException) { break; }
                    catch (ChannelClosedException) { break; }
                    Interlocked.Exchange(ref client.Pending, 0);
                    if (frame == null || frame.Length == 0) continue;
                    byte[] partHead = Encoding.ASCII.GetBytes(
                        "--" + Boundary + "\r\nContent-Type: image/jpeg\r\nContent-Length: " +
                        frame.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
                    if (!await WriteWithTimeoutAsync(stream, partHead, ct, StreamWriteTimeoutMs).ConfigureAwait(false)) break;
                    if (!await WriteWithTimeoutAsync(stream, frame, ct, StreamWriteTimeoutMs).ConfigureAwait(false)) break;
                    if (!await WriteWithTimeoutAsync(stream, CrlfBytes, ct, StreamWriteTimeoutMs).ConfigureAwait(false)) break;
                }
                return;
            }

            await SendSimpleAsync(stream, 404, null, ct).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            if (state != null)
            {
                lock (s.Gate) s.Clients.Remove(state);
                try { state.Frames.Writer.TryComplete(); } catch { }
                SignalWake(s);
            }
            lock (s.Gate)
            {
                if (streamTracked && stream != null) s.Streams.Remove(stream);
                s.Sockets.Remove(tcp);
            }
            try { stream?.Dispose(); } catch { }
            try { tcp.Close(); } catch { }
        }
    }

    // ---------- HTTP parsing / validation ----------

    static async Task<(string text, int status)> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buf = new byte[MaxHeaderBytes];
        int len = 0;
        int scanFrom = 0;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(HeaderTimeoutMs);
        var token = linked.Token;
        try
        {
            while (true)
            {
                int end = FindHeaderEnd(buf, len, scanFrom);
                if (end >= 0) return (Encoding.ASCII.GetString(buf, 0, end), 0);
                if (len >= buf.Length) return (null, 431);
                scanFrom = Math.Max(0, len - 3);
                int n = await stream.ReadAsync(buf.AsMemory(len, buf.Length - len), token).ConfigureAwait(false);
                if (n <= 0) return (null, 400);
                len += n;
            }
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) return (null, -1);
            return (null, 408);
        }
        catch (ObjectDisposedException) { return (null, -1); }
        catch (IOException) { return (null, -1); }
        catch (SocketException) { return (null, -1); }
        catch (Exception) { return (null, -1); }
    }

    static int FindHeaderEnd(byte[] buf, int len, int scanFrom)
    {
        int i = Math.Max(0, scanFrom);
        int last = len - 4;
        for (; i <= last; i++)
        {
            if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                return i;
        }
        return -1;
    }

    enum QueryTokenStatus { Ok, Missing, Duplicate, Malformed }

    static int HexVal(char c) => c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 : c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;

    static bool TryDecodeQueryComponent(string raw, out string decoded)
    {
        decoded = "";
        if (raw == null) return false;
        if (raw.IndexOf('%') < 0)
        {
            decoded = raw;
            return true;
        }
        var bytes = new List<byte>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '%')
            {
                if (i + 2 >= raw.Length) return false;
                int hi = HexVal(raw[i + 1]);
                int lo = HexVal(raw[i + 2]);
                if (hi < 0 || lo < 0) return false;
                bytes.Add((byte)((hi << 4) | lo));
                i += 2;
            }
            else
            {
                if (c > 0x7F) return false;
                bytes.Add((byte)c);
            }
        }
        try
        {
            decoded = StrictUtf8.GetString(bytes.ToArray());
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    static string QueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query) || string.IsNullOrEmpty(key)) return null;
        string found = null;
        bool seen = false;
        int start = 0;
        while (start <= query.Length)
        {
            int amp = query.IndexOf('&', start);
            int end = amp < 0 ? query.Length : amp;
            if (end > start)
            {
                int eq = query.IndexOf('=', start, end - start);
                string rawKey = eq < 0 ? query[start..end] : query[start..eq];
                string rawVal = eq < 0 ? "" : query[(eq + 1)..end];
                string k = null, v = null;
                if (!TryDecodeQueryComponent(rawKey, out k) || !TryDecodeQueryComponent(rawVal, out v)) return null;
                if (k == key)
                {
                    if (seen) return null;
                    seen = true;
                    found = v;
                }
            }
            if (amp < 0) break;
            start = amp + 1;
        }
        return seen ? found : null;
    }

    static QueryTokenStatus TryReadTokenParam(string query, out string token)
    {
        token = null;
        if (string.IsNullOrEmpty(query)) return QueryTokenStatus.Missing;
        bool seen = false;
        int start = 0;
        while (start <= query.Length)
        {
            int amp = query.IndexOf('&', start);
            int end = amp < 0 ? query.Length : amp;
            if (end > start)
            {
                int eq = query.IndexOf('=', start, end - start);
                string rawKey = eq < 0 ? query[start..end] : query[start..eq];
                string rawVal = eq < 0 ? "" : query[(eq + 1)..end];
                string key = null, val = null;
                if (!TryDecodeQueryComponent(rawKey, out key) || !TryDecodeQueryComponent(rawVal, out val))
                    return QueryTokenStatus.Malformed;
                if (key == "t")
                {
                    if (seen) return QueryTokenStatus.Duplicate;
                    seen = true;
                    token = val;
                }
            }
            if (amp < 0) break;
            start = amp + 1;
        }
        return seen ? QueryTokenStatus.Ok : QueryTokenStatus.Missing;
    }

    static bool TokenMatches(string expected, string provided)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(provided)) return false;
        byte[] a = Encoding.UTF8.GetBytes(expected);
        byte[] b = Encoding.UTF8.GetBytes(provided);
        if (a.Length != b.Length) return false;
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    static bool IsAllowedHost(Session s, string hostHeader)
    {
        if (string.IsNullOrEmpty(hostHeader)) return false;
        string h = hostHeader.Trim();
        if (h.Length == 0 || h.Length > 255) return false;
        for (int i = 0; i < h.Length; i++)
        {
            char c = h[i];
            if (c <= 0x20 || c >= 0x7F || c == '/' || c == '\\' || c == '@' || c == '?' || c == '#') return false;
        }
        string hostPart;
        string portPart = null;
        if (h[0] == '[')
        {
            int close = h.IndexOf(']');
            if (close < 0) return false;
            hostPart = h[1..close];
            if (close + 1 < h.Length)
            {
                if (h[close + 1] != ':') return false;
                portPart = h[(close + 2)..];
            }
            if (!hostPart.Equals("::1", StringComparison.OrdinalIgnoreCase)) return false;
        }
        else
        {
            int colon = h.IndexOf(':');
            if (colon >= 0)
            {
                hostPart = h[..colon];
                portPart = h[(colon + 1)..];
            }
            else
            {
                hostPart = h;
            }
            if (!hostPart.Equals("127.0.0.1", StringComparison.Ordinal) &&
                !hostPart.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (portPart != null)
        {
            if (portPart.Length == 0 || portPart.Length > 5) return false;
            int p = 0;
            for (int i = 0; i < portPart.Length; i++)
            {
                char c = portPart[i];
                if (c < '0' || c > '9') return false;
                p = p * 10 + (c - '0');
            }
            if (p != s.Port) return false;
        }
        return true;
    }

    static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        431 => "Request Header Fields Too Large",
        503 => "Service Unavailable",
        _ => "Error"
    };

    static byte[] BuildResponse(int status, string reason, string contentType, byte[] body, string extraHeaders)
    {
        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        if (!string.IsNullOrEmpty(contentType))
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(body != null ? body.Length : 0).Append("\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("Pragma: no-cache\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("X-Frame-Options: DENY\r\n");
        if (!string.IsNullOrEmpty(extraHeaders)) sb.Append(extraHeaders);
        sb.Append("\r\n");
        byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
        if (body == null || body.Length == 0) return head;
        byte[] all = new byte[head.Length + body.Length];
        Buffer.BlockCopy(head, 0, all, 0, head.Length);
        Buffer.BlockCopy(body, 0, all, head.Length, body.Length);
        return all;
    }

    static Task SendSimpleAsync(NetworkStream stream, int status, string extraHeaders, CancellationToken ct)
    {
        string reason = ReasonPhrase(status);
        byte[] body = Encoding.UTF8.GetBytes(reason);
        byte[] resp = BuildResponse(status, reason, "text/plain; charset=utf-8", body, extraHeaders);
        return WriteWithTimeoutAsync(stream, resp, ct, 3000);
    }

    static async Task<bool> WriteWithTimeoutAsync(NetworkStream stream, byte[] data, CancellationToken ct, int timeoutMs)
    {
        if (data == null || data.Length == 0) return true;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeoutMs);
            await stream.WriteAsync(data.AsMemory(), linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return false; }
        catch (ObjectDisposedException) { return false; }
        catch (SocketException) { return false; }
        catch (Exception) { return false; }
    }

    // ---------- hold-until-masked capture loop ----------

    async Task CaptureLoopAsync(Session s)
    {
        var ct = s.Cts.Token;
        var clock = Stopwatch.StartNew();
        long lastFrameStart = -1;
        long lastPublishMs = -CachedKeepaliveMs;
        byte[] cachedJpeg = null;
        double cachedMaskMs = 0;
        int cachedMaskedBoxes = 0;
        bool cachedCurtain = false;
        string cachedDetector = "";
        IntPtr cachedFg = IntPtr.Zero;
        bool cachedFgValid = false;
        bool cachedPixelate = false;
        bool cachedSensitive = false;
        Rectangle cachedVs = Rectangle.Empty;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!HasClients(s) && !previewVisible)
                {
                    Volatile.Write(ref s.Fps, 0.0);
                    s.PrivacyCurtain = false;
                    lastFrameStart = -1;
                    lastPublishMs = -CachedKeepaliveMs;
                    cachedJpeg = null;
                    cachedFg = IntPtr.Zero;
                    cachedFgValid = false;
                    cachedVs = Rectangle.Empty;
                    DrainWake(s);
                    // Recheck after draining: a client admitted between HasClients and DrainWake
                    // would otherwise have its signal consumed and the capture loop would sleep.
                    if (HasClients(s) || previewVisible) continue;
                    try { await s.Wake.WaitAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                    continue;
                }

                long frameStart = clock.ElapsedMilliseconds;
                Rectangle frameVs = Actions.VirtualScreen;
                bool capturedOverride = s.CaptureOverride != null;
                bool pixelateNow = Pixelate;
                byte[] jpeg = null;
                bool curtain = false;
                double maskMs = 0;
                int maskedBoxes = 0;
                string detector = "";
                string curtainReason = "capture unavailable";
                bool cacheable = false;
                Bitmap dxBmp = null;
                bool reused = false;
                IntPtr frameFg = IntPtr.Zero;
                bool frameFgValid = false;
                bool frameSensitive = false;

                // Static-desktop fast path: when DXGI reports no new frame and the privacy context
                // (foreground window, consent, pixelate mode) is unchanged, reuse the already-masked
                // JPEG and skip capture copy, OCR, masking and JPEG encoding entirely.
                if (!capturedOverride && !DxgiCapture.IsDisabled &&
                    cachedJpeg != null && cachedJpeg.Length > 0 && cachedFgValid &&
                    cachedMaskedBoxes == 0)
                {
                    IntPtr fgNow = Actions.ForegroundWindow();
                    bool consentOk = ScreenConsent.IsAllowed;
                    bool sensitiveNow = consentOk && fgNow != IntPtr.Zero && PrivacyAppPolicy.IsForegroundSensitive(fgNow);
                    var vs = Actions.VirtualScreen;
                    if (consentOk && fgNow == cachedFg && pixelateNow == cachedPixelate && sensitiveNow == cachedSensitive && vs == cachedVs)
                    {
                        if (vs.Width > 0 && vs.Height > 0)
                        {
                            var (dx, fellBack) = DxgiCapture.TryCapture(vs, skipIfUnchanged: true);
                            if (!fellBack && dx == null)
                            {
                                // Re-verify immediately before reusing cached pixels so a foreground switch or
                                // consent revoke in the middle of this check can never serve stale frames.
                                IntPtr fgCheck = Actions.ForegroundWindow();
                                bool consentCheck = ScreenConsent.IsAllowed;
                                bool sensitiveCheck = consentCheck && fgCheck != IntPtr.Zero && PrivacyAppPolicy.IsForegroundSensitive(fgCheck);
                                if (consentCheck && fgCheck == cachedFg && sensitiveCheck == cachedSensitive)
                                    reused = true;
                            }
                            else
                            {
                                dxBmp = dx;
                            }
                        }
                    }
                }

                if (reused)
                {
                    long now = clock.ElapsedMilliseconds;
                    bool publishNow = now - lastPublishMs >= CachedKeepaliveMs;
                    bool safeNow = true;
                    if (publishNow)
                    {
                        IntPtr fgFinal = Actions.ForegroundWindow();
                        bool consentFinal = ScreenConsent.IsAllowed;
                        bool sensitiveFinal = consentFinal && fgFinal != IntPtr.Zero && PrivacyAppPolicy.IsForegroundSensitive(fgFinal);
                        safeNow = consentFinal && fgFinal == cachedFg && sensitiveFinal == cachedSensitive &&
                                  Pixelate == cachedPixelate && Actions.VirtualScreen == cachedVs;
                    }
                    if (!safeNow)
                    {
                        reused = false;
                        cachedJpeg = null;
                        cachedFg = IntPtr.Zero;
                        cachedFgValid = false;
                        cachedVs = Rectangle.Empty;
                    }
                    else
                    {
                        if (publishNow)
                        {
                            Volatile.Write(ref s.LastMaskMs, cachedMaskMs);
                            Volatile.Write(ref s.MaskedBoxes, cachedMaskedBoxes);
                            s.PrivacyCurtain = cachedCurtain;
                            s.Detector = cachedDetector;
                            UpdateFps(s, now, ref lastFrameStart);
                            lastPublishMs = now;
                            PublishFrame(s, cachedJpeg);
                        }
                        long reusedSpent = clock.ElapsedMilliseconds - frameStart;
                        int reusedInterval = HasClients(s) ? FrameIntervalMs : PreviewOnlyIntervalMs;
                        int reusedWait = reusedInterval - (int)Math.Min(reusedSpent, (long)reusedInterval);
                        if (reusedWait > 0)
                        {
                            try { await Task.Delay(reusedWait, ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { break; }
                        }
                        continue;
                    }
                }

                // Any cache miss, changed frame, fallback or policy change invalidates the previous frame.
                cachedJpeg = null;
                cachedFg = IntPtr.Zero;
                cachedFgValid = false;
                cachedVs = Rectangle.Empty;

                Bitmap bmp = null;
                try
                {
                    if (dxBmp != null)
                    {
                        bmp = dxBmp;
                        dxBmp = null;
                    }
                    else
                    {
                        try
                        {
                            bmp = CaptureFrame(s);
                        }
                        catch
                        {
                            bmp = null;
                            curtainReason = "capture failed";
                        }
                    }

                    if (bmp == null)
                    {
                        curtain = true;
                    }
                    else
                    {
                        try
                        {
                            frameFg = Actions.ForegroundWindow();
                            frameFgValid = true;
                            bool checkPolicy = !capturedOverride;
                            bool consentOk = ScreenConsent.IsAllowed;
                            frameSensitive = checkPolicy && consentOk && frameFg != IntPtr.Zero &&
                                             PrivacyAppPolicy.IsForegroundSensitive(frameFg);
                            // Self-mirror shield: cover our own Clean Share window inside the captured bitmap
                            // so leaving it visible on the same monitor never causes an infinite hall of mirrors.
                            if (!capturedOverride && previewVisible)
                            {
                                var pr = previewScreenRect;
                                var local = new Rectangle(pr.X - frameVs.X, pr.Y - frameVs.Y, pr.Width, pr.Height);
                                local.Intersect(new Rectangle(0, 0, bmp.Width, bmp.Height));
                                if (local.Width > 0 && local.Height > 0)
                                {
                                    try
                                    {
                                        using var mg = Graphics.FromImage(bmp);
                                        using var mb = new SolidBrush(Color.FromArgb(255, 16, 18, 24));
                                        mg.FillRectangle(mb, local);
                                        if (local.Width >= 180 && local.Height >= 60)
                                        {
                                            using var fb = new SolidBrush(Color.FromArgb(145, 155, 175));
                                            using var ff = new Font("Segoe UI Semibold", 11f);
                                            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                                            mg.DrawString("Feather Clean Share\n(move behind active window or 2nd monitor)", ff, fb, local, sf);
                                        }
                                    }
                                    catch { }
                                }
                            }

                            var mask = await VisualPrivacyMasker.MaskInPlaceAsync(
                                bmp, frameFg, pixelateNow, checkPolicy, extraRects: null, ct: ct).ConfigureAwait(false);
                            maskMs = mask.ElapsedMs;
                            maskedBoxes = mask.MaskedBoxes;
                            curtain = mask.FullCurtain;
                            detector = mask.DetectorName ?? "";

                            if (checkPolicy)
                            {
                                // Close the policy race: consent can revoke or a sensitive window can gain
                                // focus while OCR is in flight. Never publish pixels that are not curtained.
                                bool consentNow = ScreenConsent.IsAllowed;
                                IntPtr fgAfter = Actions.ForegroundWindow();
                                bool sensitiveNow = fgAfter != IntPtr.Zero && PrivacyAppPolicy.IsForegroundSensitive(fgAfter);
                                if (!curtain && (!consentNow || sensitiveNow))
                                {
                                    curtain = true;
                                    curtainReason = !consentNow ? "Screen capture not allowed" : "Protected content hidden";
                                    maskedBoxes = 0;
                                    detector = "policy";
                                    try { bmp.Dispose(); } catch { }
                                    bmp = null;
                                }
                                else if (!consentNow)
                                {
                                    curtain = true;
                                    curtainReason = "Screen capture not allowed";
                                    maskedBoxes = 0;
                                    detector = "policy";
                                }
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            return;
                        }
                        catch
                        {
                            // Fail closed: never encode or publish pixels that were not confirmed masked.
                            curtain = true;
                            curtainReason = "mask failed";
                            maskedBoxes = 0;
                            detector = "";
                            try { bmp.Dispose(); } catch { }
                            bmp = null;
                        }

                        if (bmp != null)
                        {
                            if (previewVisible)
                                PushPreviewFrame(bmp, maskedBoxes, curtain, Volatile.Read(ref s.Fps));
                            if (HasClients(s))
                            {
                                try { jpeg = LiveContext.EncodeJpeg(bmp, StreamMaxWidth, JpegQuality, fast: true); }
                                catch { jpeg = null; }
                            }
                            cacheable = !capturedOverride && frameFgValid && ScreenConsent.IsAllowed &&
                                        HasClients(s) && jpeg != null && jpeg.Length > 0 && (!curtain || frameSensitive);
                        }
                    }
                }
                finally
                {
                    try { bmp?.Dispose(); } catch { }
                    try { dxBmp?.Dispose(); } catch { }
                }

                if (ct.IsCancellationRequested) break;

                if (HasClients(s) && (jpeg == null || jpeg.Length == 0))
                {
                    curtain = true;
                    maskedBoxes = 0;
                    jpeg = BuildCurtainJpeg(curtainReason);
                    cacheable = false;
                }
                else if (previewVisible && bmp == null && curtain)
                {
                    using var cb = new Bitmap(640, 360, PixelFormat.Format24bppRgb);
                    VisualPrivacyMasker.PaintPrivacyCurtain(cb, curtainReason);
                    PushPreviewFrame(cb, 0, true, Volatile.Read(ref s.Fps));
                }

                if ((jpeg != null && jpeg.Length > 0) || previewVisible)
                {
                    Volatile.Write(ref s.LastMaskMs, maskMs);
                    Volatile.Write(ref s.MaskedBoxes, maskedBoxes);
                    s.PrivacyCurtain = curtain;
                    s.Detector = detector;
                    long now = clock.ElapsedMilliseconds;
                    UpdateFps(s, now, ref lastFrameStart);
                    lastPublishMs = now;
                    if (jpeg != null && jpeg.Length > 0) PublishFrame(s, jpeg);

                    if (cacheable && !capturedOverride && frameFgValid)
                    {
                        cachedJpeg = jpeg;
                        cachedMaskMs = maskMs;
                        cachedMaskedBoxes = maskedBoxes;
                        cachedCurtain = curtain;
                        cachedDetector = detector;
                        cachedFg = frameFg;
                        cachedFgValid = true;
                        cachedPixelate = pixelateNow;
                        cachedSensitive = frameSensitive;
                        cachedVs = frameVs;
                    }
                }
                else
                {
                    Interlocked.Increment(ref s.DroppedFrames);
                }

                long spent = clock.ElapsedMilliseconds - frameStart;
                int loopInterval = HasClients(s) ? FrameIntervalMs : PreviewOnlyIntervalMs;
                int wait = loopInterval - (int)Math.Min(spent, (long)loopInterval);
                if (wait > 0)
                {
                    try { await Task.Delay(wait, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                Program.Log("StreamerMode capture loop error: " + ex.Message);
        }
    }

    static void UpdateFps(Session s, long now, ref long lastFrameStart)
    {
        if (lastFrameStart >= 0)
        {
            long dt = now - lastFrameStart;
            if (dt > 0)
            {
                double inst = 1000.0 / dt;
                double prev = Volatile.Read(ref s.Fps);
                Volatile.Write(ref s.Fps, prev <= 0 ? inst : prev * 0.8 + inst * 0.2);
            }
        }
        lastFrameStart = now;
    }

    static Bitmap CaptureFrame(Session s)
    {
        var capture = s.CaptureOverride;
        if (capture != null) return capture();
        var vs = Actions.VirtualScreen;
        if (vs.Width > 0 && vs.Height > 0)
        {
            var (dxBmp, fellBack) = DxgiCapture.TryCapture(vs, skipIfUnchanged: false);
            if (!fellBack && dxBmp != null) return dxBmp;
            dxBmp?.Dispose();
        }
        return Actions.CaptureScreen();
    }

    static void PublishFrame(Session s, byte[] jpeg)
    {
        ClientState[] snapshot;
        lock (s.Gate)
        {
            if (s.Clients.Count == 0) return;
            snapshot = s.Clients.ToArray();
        }
        for (int i = 0; i < snapshot.Length; i++)
        {
            var c = snapshot[i];
            if (Interlocked.Exchange(ref c.Pending, 1) == 1)
                Interlocked.Increment(ref s.DroppedFrames);
            try { c.Frames.Writer.TryWrite(jpeg); } catch { }
        }
    }

    static byte[] BuildCurtainJpeg(string reason)
    {
        Bitmap bmp = null;
        try
        {
            bmp = new Bitmap(640, 360, PixelFormat.Format24bppRgb);
            try
            {
                VisualPrivacyMasker.PaintPrivacyCurtain(bmp, reason ?? "streamer mode");
            }
            catch
            {
                try
                {
                    using var g = Graphics.FromImage(bmp);
                    g.Clear(Color.Black);
                }
                catch { }
            }
            byte[] jpg = LiveContext.EncodeJpeg(bmp, StreamMaxWidth, JpegQuality, fast: true);
            return jpg != null && jpg.Length > 0 ? jpg : null;
        }
        catch { return null; }
        finally
        {
            try { bmp?.Dispose(); } catch { }
        }
    }

    static string BuildHtml(string token)
    {
        if (string.IsNullOrEmpty(token)) return "";
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return "";
        }
        return HtmlTemplate.Replace("__TOKEN__", token);
    }

    static bool HasClients(Session s)
    {
        lock (s.Gate) return s.Clients.Count > 0;
    }

    static void DrainWake(Session s)
    {
        try
        {
            while (s.Wake.Wait(0)) { }
        }
        catch (ObjectDisposedException) { }
    }

    static void SignalWake(Session s)
    {
        try { s.Wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { }
    }
}
