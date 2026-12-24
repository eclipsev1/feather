using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Lightning;

/// <summary>Small per-pixel-alpha layered window. Bounds are physical screen pixels.</summary>
public class LayerWindow : Form
{
    const int WS_EX_TOPMOST = 0x00000008;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;
    const int ULW_ALPHA = 0x00000002;
    const byte AC_SRC_OVER = 0x00;
    const byte AC_SRC_ALPHA = 0x01;
    const int BI_RGB = 0;
    const uint DIB_RGB_COLORS = 0;

    readonly bool clickThrough;
    LayeredSurface surface;
    Rectangle frameBounds;
    byte alpha = 255;
    bool hasFrame;

    public LayerWindow(bool clickThrough = true)
    {
        this.clickThrough = clickThrough;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // Form.TopMost uses SetWindowPos without SWP_NOACTIVATE, so keep topmost in the window style instead.
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            if (clickThrough) cp.ExStyle |= WS_EX_TRANSPARENT;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    internal void Present(Rectangle bounds, Action<Graphics> paint, byte opacity = 255)
    {
        ArgumentNullException.ThrowIfNull(paint);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(bounds), bounds, "Width and height must be positive physical pixels.");
        ThrowIfDisposed();

        if (!IsHandleCreated) CreateHandle();
        EnsureSurface(bounds.Width, bounds.Height);

        var target = surface;
        target.ClearTransparent();
        Graphics g = target.Graphics;
        ResetGraphics(g);
        try
        {
            paint(g);
            g.Flush(FlushIntention.Sync);
        }
        finally
        {
            g.ResetTransform();
            g.ResetClip();
        }

        frameBounds = bounds;
        alpha = opacity;
        hasFrame = true;
        PushFrame(bounds, opacity);
    }

    internal void SetAlpha(byte opacity)
    {
        ThrowIfDisposed();
        if (!hasFrame || surface == null || !IsHandleCreated || opacity == alpha) return;
        PushFrame(frameBounds, opacity);
        alpha = opacity;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)MA_NOACTIVATE;
            return;
        }
        base.WndProc(ref m);
    }

    protected override void CreateHandle()
    {
        base.CreateHandle();
        // Keep our own HUD out of the frames shared with the local model (Windows 10 2004+).
        if (Environment.GetEnvironmentVariable("FEATHER_CAPTURE_HUD") != "1") SetWindowDisplayAffinity(Handle, 0x11);
        if (hasFrame && surface != null) PushFrame(frameBounds, alpha);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && hasFrame && surface != null && IsHandleCreated) PushFrame(frameBounds, alpha);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        // Present() bounds are authoritative physical pixels; cancel WinForms' DPI rectangle scaling.
        e.Cancel = true;
        base.OnDpiChanged(e);
        if (hasFrame && surface != null && IsHandleCreated) PushFrame(frameBounds, alpha);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            surface?.Dispose();
            surface = null;
            hasFrame = false;
        }
        base.Dispose(disposing);
    }

    void EnsureSurface(int width, int height)
    {
        if (surface != null && surface.Width == width && surface.Height == height) return;
        var next = new LayeredSurface(width, height);
        var previous = surface;
        surface = next;
        previous?.Dispose();
    }

    void PushFrame(Rectangle bounds, byte opacity)
    {
        var target = surface ?? throw new InvalidOperationException("The layered surface has not been created.");
        var destination = new POINT { X = bounds.Left, Y = bounds.Top };
        var size = new SIZE { cx = bounds.Width, cy = bounds.Height };
        var source = new POINT { X = 0, Y = 0 };
        var blend = new BLENDFUNCTION
        {
            BlendOp = AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = opacity,
            AlphaFormat = AC_SRC_ALPHA,
        };

        if (!UpdateLayeredWindow(Handle, IntPtr.Zero, ref destination, ref size,
                target.DeviceContext, ref source, 0, ref blend, ULW_ALPHA))
        {
            int err = Marshal.GetLastWin32Error();
            if ((err is 1400 or 87) && (IsDisposed || Disposing || !IsHandleCreated)) return;
            throw new Win32Exception(err);
        }
    }

    static void ResetGraphics(Graphics g)
    {
        g.ResetTransform();
        g.ResetClip();
        g.CompositingMode = CompositingMode.SourceOver;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.PageUnit = GraphicsUnit.Pixel;
        g.PageScale = 1f;
    }

    void ThrowIfDisposed()
    {
        if (IsDisposed || Disposing) throw new ObjectDisposedException(nameof(LayerWindow));
    }

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>Returns the effective DPI scale (96 = 1.0) of the monitor containing the physical point, or 0 when unavailable.</summary>
    internal static float DpiScaleAt(float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return 0f;
        try
        {
            IntPtr mon = MonitorFromPoint(new POINT { X = RoundToInt(x), Y = RoundToInt(y) }, 2);
            if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out uint dpiX, out _) == 0 && dpiX > 0)
                return Math.Clamp(dpiX / 96f, 0.5f, 4f);
        }
        catch { }
        return 0f;
    }

    static int RoundToInt(float value)
    {
        double rounded = Math.Round((double)value);
        if (rounded <= int.MinValue) return int.MinValue;
        if (rounded >= int.MaxValue) return int.MaxValue;
        return (int)rounded;
    }

    sealed class LayeredSurface : IDisposable
    {
        public int Width { get; }
        public int Height { get; }
        public IntPtr DeviceContext { get; private set; }
        public Graphics Graphics { get; private set; }

        readonly int byteCount;
        IntPtr bits;
        Bitmap bitmap;
        IntPtr bitmapHandle;
        IntPtr previousBitmap;

        public LayeredSurface(int width, int height)
        {
            Width = width;
            Height = height;
            int stride = checked(width * 4);
            byteCount = checked(stride * height);

            try
            {
                DeviceContext = CreateCompatibleDC(IntPtr.Zero);
                if (DeviceContext == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

                var info = new BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB,
                    biSizeImage = byteCount,
                };
                bitmapHandle = CreateDIBSection(DeviceContext, ref info, DIB_RGB_COLORS, out bits, IntPtr.Zero, 0);
                if (bitmapHandle == IntPtr.Zero || bits == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                previousBitmap = SelectObject(DeviceContext, bitmapHandle);
                if (previousBitmap == IntPtr.Zero || previousBitmap == new IntPtr(-1))
                    throw new InvalidOperationException("Selecting the layered DIB into its device context failed.");

                bitmap = new Bitmap(width, height, stride, PixelFormat.Format32bppPArgb, bits);
                Graphics = System.Drawing.Graphics.FromImage(bitmap);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public unsafe void ClearTransparent()
        {
            new Span<byte>((void*)bits, byteCount).Clear();
        }

        public void Dispose()
        {
            Graphics?.Dispose();
            Graphics = null;
            bitmap?.Dispose();
            bitmap = null;

            if (DeviceContext != IntPtr.Zero && previousBitmap != IntPtr.Zero && previousBitmap != new IntPtr(-1))
            {
                SelectObject(DeviceContext, previousBitmap);
                previousBitmap = IntPtr.Zero;
            }
            if (bitmapHandle != IntPtr.Zero)
            {
                DeleteObject(bitmapHandle);
                bitmapHandle = IntPtr.Zero;
            }
            if (DeviceContext != IntPtr.Zero)
            {
                DeleteDC(DeviceContext);
                DeviceContext = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [DllImport("user32.dll")]
    static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    [DllImport("gdi32.dll", SetLastError = true)]
    static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bitmapInfo, uint usage,
        out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(IntPtr hdc);
}
