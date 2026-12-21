using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Lightning;

/// <summary>
/// Zero-dependency DXGI Desktop Duplication backend for primary monitor (matching snaprec's GPU crop design).
/// Provides &lt;0.05 ms no-change polls (DXGI_ERROR_WAIT_TIMEOUT) and &lt;0.5 ms GPU ROI reads via CopySubresourceRegion.
/// Transparently falls back to GDI if unavailable, locked, RDP, or UAC-elevated.
/// </summary>
internal static class DxgiCapture
{
    const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);
    const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    const uint D3D11_SDK_VERSION = 7;
    const int D3D_DRIVER_TYPE_UNKNOWN = 0;
    const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    const uint D3D11_USAGE_STAGING = 3;
    const uint D3D11_CPU_ACCESS_READ = 0x20000;
    const uint D3D11_MAP_READ = 1;

    static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_SAMPLE_DESC { public uint Count, Quality; }

    [StructLayout(LayoutKind.Sequential)]
    struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct D3D11_BOX { public uint left, top, front, right, bottom, back; }

    [StructLayout(LayoutKind.Sequential)]
    struct D3D11_MAPPED_SUBRESOURCE { public IntPtr pData; public uint RowPitch, DepthPitch; }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_OUTDUPL_POINTER_POSITION { public int x, y; public int Visible; }

    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime, LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced, ProtectedContentMaskedOut;
        public DXGI_OUTDUPL_POINTER_POSITION PointerPosition;
        public uint TotalMetadataBufferSize, PointerShapeBufferSize;
    }

    [DllImport("dxgi.dll")]
    static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(
        IntPtr pAdapter, int driverType, IntPtr software, uint flags,
        IntPtr featureLevels, uint featureLevelsCount, uint sdkVersion,
        out IntPtr ppDevice, out int pFeatureLevel, out IntPtr ppContext);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint ReleaseFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int QueryInterfaceFn(IntPtr self, ref Guid riid, out IntPtr ppv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumAdapters1Fn(IntPtr self, uint idx, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumOutputsFn(IntPtr self, uint idx, out IntPtr output);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetOutputDescFn(IntPtr self, out DXGI_OUTPUT_DESC desc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DuplicateOutputFn(IntPtr self, IntPtr device, out IntPtr dupl);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AcquireNextFrameFn(IntPtr self, uint timeoutMs, out DXGI_OUTDUPL_FRAME_INFO info, out IntPtr resource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ReleaseFrameFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateTex2DFn(IntPtr self, ref D3D11_TEXTURE2D_DESC desc, IntPtr initData, out IntPtr tex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void CopySubresourceRegionFn(IntPtr self, IntPtr dst, uint dstSub, uint dstX, uint dstY, uint dstZ, IntPtr src, uint srcSub, ref D3D11_BOX box);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int MapFn(IntPtr self, IntPtr res, uint sub, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void UnmapFn(IntPtr self, IntPtr res, uint sub);

    static unsafe T Vtbl<T>(IntPtr obj, int slot) where T : Delegate
    {
        IntPtr vt = *(IntPtr*)obj;
        IntPtr fn = *((IntPtr*)vt + slot);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    static void SafeRelease(ref IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        try { Vtbl<ReleaseFn>(obj, 2)(obj); } catch { }
        obj = IntPtr.Zero;
    }

    static readonly object Gate = new();
    static IntPtr device, ctx, dupl, staging;
    static int monX, monY, monW, monH;
    static int stagingW, stagingH;
    static long disabledUntil;
    static long lastPresentTime;
    static bool hasAcquiredOnce;

    internal static bool IsDisabled =>
        Environment.GetEnvironmentVariable("FEATHER_DXGI") == "0" ||
        Environment.TickCount64 < Interlocked.Read(ref disabledUntil);

    static bool EnsureInitLocked()
    {
        if (dupl != IntPtr.Zero) return true;
        if (IsDisabled) return false;
        IntPtr factory = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero, output1 = IntPtr.Zero;
        try
        {
            var fid = IID_IDXGIFactory1;
            if (CreateDXGIFactory1(ref fid, out factory) < 0 || factory == IntPtr.Zero) { Disable(60_000, "factory"); return false; }
            var enumAdapters = Vtbl<EnumAdapters1Fn>(factory, 12);
            for (uint a = 0; enumAdapters(factory, a, out adapter) >= 0 && adapter != IntPtr.Zero; a++)
            {
                var enumOutputs = Vtbl<EnumOutputsFn>(adapter, 7);
                for (uint o = 0; enumOutputs(adapter, o, out output) >= 0 && output != IntPtr.Zero; o++)
                {
                    if (Vtbl<GetOutputDescFn>(output, 7)(output, out var desc) >= 0 && desc.AttachedToDesktop != 0)
                    {
                        var r = desc.DesktopCoordinates;
                        if (r.left == 0 && r.top == 0 && r.right > 0 && r.bottom > 0)
                        {
                            if (D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                IntPtr.Zero, 0, D3D11_SDK_VERSION, out device, out _, out ctx) < 0)
                            {
                                SafeRelease(ref output);
                                continue;
                            }
                            var oid = IID_IDXGIOutput1;
                            if (Vtbl<QueryInterfaceFn>(output, 0)(output, ref oid, out output1) < 0 || output1 == IntPtr.Zero)
                            {
                                ShutdownLocked();
                                SafeRelease(ref output);
                                continue;
                            }
                            int hr = Vtbl<DuplicateOutputFn>(output1, 22)(output1, device, out dupl);
                            SafeRelease(ref output1);
                            SafeRelease(ref output);
                            SafeRelease(ref adapter);
                            SafeRelease(ref factory);
                            if (hr < 0 || dupl == IntPtr.Zero)
                            {
                                ShutdownLocked();
                                Disable(20_000, $"DuplicateOutput hr=0x{hr:X8}");
                                return false;
                            }
                            monX = r.left; monY = r.top; monW = r.right - r.left; monH = r.bottom - r.top;
                            hasAcquiredOnce = false;
                            lastPresentTime = 0;
                            Program.Log($"DxgiCapture ready ({monW}x{monH})");
                            return true;
                        }
                    }
                    SafeRelease(ref output);
                }
                SafeRelease(ref adapter);
            }
            Disable(60_000, "no primary output");
            return false;
        }
        catch (Exception ex)
        {
            ShutdownLocked();
            Disable(60_000, ex.Message);
            return false;
        }
        finally
        {
            SafeRelease(ref output1);
            SafeRelease(ref output);
            SafeRelease(ref adapter);
            SafeRelease(ref factory);
        }
    }

    static void EnsureStagingLocked(int w, int h)
    {
        if (staging != IntPtr.Zero && stagingW == w && stagingH == h) return;
        SafeRelease(ref staging);
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0
        };
        int hr = Vtbl<CreateTex2DFn>(device, 5)(device, ref desc, IntPtr.Zero, out staging);
        if (hr < 0 || staging == IntPtr.Zero) { staging = IntPtr.Zero; stagingW = 0; stagingH = 0; return; }
        stagingW = w;
        stagingH = h;
    }

    static void Disable(int ms, string reason)
    {
        Interlocked.Exchange(ref disabledUntil, Environment.TickCount64 + ms);
        Program.Log($"DxgiCapture fallback->GDI ({ms / 1000}s): {reason}");
    }

    static void ShutdownLocked()
    {
        SafeRelease(ref staging);
        SafeRelease(ref dupl);
        SafeRelease(ref ctx);
        SafeRelease(ref device);
        stagingW = stagingH = 0;
        hasAcquiredOnce = false;
    }

    internal static void Shutdown()
    {
        lock (Gate) ShutdownLocked();
    }

    /// <summary>
    /// Zero-allocation GPU ROI pixel reader: invokes <paramref name="reader"/> directly over D3D11_MAPPED_SUBRESOURCE
    /// inside Map/Unmap with zero Bitmap allocation or 7 MB Buffer.MemoryCopy.
    /// Returns false when DXGI is unavailable (caller may fall back to GDI) or true when handled (check <paramref name="gotFrame"/>).
    /// </summary>
    internal static unsafe bool TryInspectRegion(Rectangle screenRect, bool skipIfUnchanged, out bool gotFrame, Action<IntPtr, int, int, int> reader)
    {
        gotFrame = false;
        if (IsDisabled || !ScreenConsent.IsAllowed || reader == null) return false;
        lock (Gate)
        {
            if (!EnsureInitLocked()) return false;
            if (screenRect.Left < monX || screenRect.Top < monY ||
                screenRect.Right > monX + monW || screenRect.Bottom > monY + monH ||
                screenRect.Width < 4 || screenRect.Height < 4)
                return false;

            IntPtr resource = IntPtr.Zero, tex = IntPtr.Zero;
            bool frameAcquired = false;
            try
            {
                int hr = Vtbl<AcquireNextFrameFn>(dupl, 8)(dupl, 0, out var info, out resource);
                if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                {
                    if (hasAcquiredOnce) return true;
                    return false;
                }
                if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL)
                {
                    ShutdownLocked();
                    return false;
                }
                if (hr < 0 || resource == IntPtr.Zero) return false;
                frameAcquired = true;

                if (skipIfUnchanged && hasAcquiredOnce && info.AccumulatedFrames == 0 && info.LastPresentTime == lastPresentTime)
                    return true;
                if (info.LastPresentTime != 0) lastPresentTime = info.LastPresentTime;

                var tid = IID_ID3D11Texture2D;
                if (Vtbl<QueryInterfaceFn>(resource, 0)(resource, ref tid, out tex) < 0 || tex == IntPtr.Zero)
                    return false;

                int w = screenRect.Width, h = screenRect.Height;
                EnsureStagingLocked(w, h);
                if (staging == IntPtr.Zero) return false;

                var box = new D3D11_BOX
                {
                    left = (uint)(screenRect.Left - monX),
                    top = (uint)(screenRect.Top - monY),
                    front = 0,
                    right = (uint)(screenRect.Right - monX),
                    bottom = (uint)(screenRect.Bottom - monY),
                    back = 1
                };
                Vtbl<CopySubresourceRegionFn>(ctx, 46)(ctx, staging, 0, 0, 0, 0, tex, 0, ref box);

                hr = Vtbl<MapFn>(ctx, 14)(ctx, staging, 0, D3D11_MAP_READ, 0, out var mapped);
                if (hr < 0 || mapped.pData == IntPtr.Zero) return false;
                try
                {
                    hasAcquiredOnce = true;
                    gotFrame = true;
                    reader(mapped.pData, (int)mapped.RowPitch, w, h);
                    return true;
                }
                finally
                {
                    Vtbl<UnmapFn>(ctx, 15)(ctx, staging, 0);
                }
            }
            catch
            {
                ShutdownLocked();
                return false;
            }
            finally
            {
                SafeRelease(ref tex);
                SafeRelease(ref resource);
                if (frameAcquired && dupl != IntPtr.Zero)
                {
                    try { Vtbl<ReleaseFrameFn>(dupl, 14)(dupl); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// Grabs a primary-monitor region via GPU CopySubresourceRegion.
    /// When skipIfUnchanged=true and the compositor has not presented a new frame since last grab, returns (null, false).
    /// Returns (bitmap, true) on fresh frame, or (null, true) when DXGI is unavailable (caller uses GDI).
    /// </summary>
    internal static (Bitmap bmp, bool fellBack) TryCapture(Rectangle screenRect, bool skipIfUnchanged = false)
    {
        if (IsDisabled || !ScreenConsent.IsAllowed) return (null, true);
        lock (Gate)
        {
            if (!EnsureInitLocked()) return (null, true);
            if (screenRect.Left < monX || screenRect.Top < monY ||
                screenRect.Right > monX + monW || screenRect.Bottom > monY + monH ||
                screenRect.Width < 4 || screenRect.Height < 4)
                return (null, true);

            IntPtr resource = IntPtr.Zero, tex = IntPtr.Zero;
            bool frameAcquired = false;
            try
            {
                int hr = Vtbl<AcquireNextFrameFn>(dupl, 8)(dupl, 0, out var info, out resource);
                if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                {
                    if (skipIfUnchanged && hasAcquiredOnce) return (null, false);
                    return (null, true);
                }
                if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL)
                {
                    ShutdownLocked();
                    return (null, true);
                }
                if (hr < 0 || resource == IntPtr.Zero) return (null, true);
                frameAcquired = true;

                if (skipIfUnchanged && hasAcquiredOnce && info.AccumulatedFrames == 0 && info.LastPresentTime == lastPresentTime)
                {
                    return (null, false);
                }
                if (info.LastPresentTime != 0) lastPresentTime = info.LastPresentTime;

                var tid = IID_ID3D11Texture2D;
                if (Vtbl<QueryInterfaceFn>(resource, 0)(resource, ref tid, out tex) < 0 || tex == IntPtr.Zero)
                    return (null, true);

                int w = screenRect.Width, h = screenRect.Height;
                EnsureStagingLocked(w, h);
                if (staging == IntPtr.Zero) return (null, true);

                var box = new D3D11_BOX
                {
                    left = (uint)(screenRect.Left - monX),
                    top = (uint)(screenRect.Top - monY),
                    front = 0,
                    right = (uint)(screenRect.Right - monX),
                    bottom = (uint)(screenRect.Bottom - monY),
                    back = 1
                };
                Vtbl<CopySubresourceRegionFn>(ctx, 46)(ctx, staging, 0, 0, 0, 0, tex, 0, ref box);

                hr = Vtbl<MapFn>(ctx, 14)(ctx, staging, 0, D3D11_MAP_READ, 0, out var mapped);
                if (hr < 0 || mapped.pData == IntPtr.Zero) return (null, true);

                Bitmap bmp = null;
                try
                {
                    bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                    var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        int copyBytes = w * 4;
                        for (int y = 0; y < h; y++)
                        {
                            unsafe
                            {
                                Buffer.MemoryCopy(
                                    (byte*)mapped.pData + (long)y * mapped.RowPitch,
                                    (byte*)data.Scan0 + (long)y * data.Stride,
                                    data.Stride,
                                    copyBytes);
                            }
                        }
                    }
                    finally { bmp.UnlockBits(data); }
                    hasAcquiredOnce = true;
                    return (bmp, false);
                }
                catch
                {
                    bmp?.Dispose();
                    return (null, true);
                }
                finally
                {
                    Vtbl<UnmapFn>(ctx, 15)(ctx, staging, 0);
                }
            }
            catch
            {
                ShutdownLocked();
                return (null, true);
            }
            finally
            {
                SafeRelease(ref tex);
                SafeRelease(ref resource);
                if (frameAcquired && dupl != IntPtr.Zero)
                {
                    try { Vtbl<ReleaseFrameFn>(dupl, 14)(dupl); } catch { }
                }
            }
        }
    }
}
