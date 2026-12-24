using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Lightning;

/// <summary>
/// Zero-dependency DXGI Desktop Duplication backend with a lightweight per-monitor output pool (up to 4 outputs).
/// Each pooled output owns its own duplication/staging/cache state keyed by RECT DesktopCoordinates, while the
/// requested ROI is copied directly on the GPU via CopySubresourceRegion. Handles BGRA8 and 10-bit HDR10 desktops;
/// falls back cleanly to GDI for spanning multi-monitor rects, unsupported formats (e.g. FP16 HDR), rotation, RDP,
/// locked, or elevated desktops.
/// </summary>
internal static class DxgiCapture
{
    const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);
    const int DXGI_ERROR_UNSUPPORTED = unchecked((int)0x887A0004);
    const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
    const int DXGI_ERROR_SESSION_DISCONNECTED = unchecked((int)0x887A0028);
    const int DXGI_ERROR_ACCESS_DENIED = unchecked((int)0x887A002B);
    const int DXGI_ERROR_MORE_DATA = unchecked((int)0x887A0003);
    const int MaxMetadataBytes = 4 * 1024 * 1024;
    const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    const uint D3D11_SDK_VERSION = 7;
    const int D3D_DRIVER_TYPE_UNKNOWN = 0;
    const uint DXGI_FORMAT_R10G10B10A2_UNORM = 24;
    const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    const uint D3D11_USAGE_STAGING = 3;
    const uint D3D11_CPU_ACCESS_READ = 0x20000;
    const uint D3D11_MAP_READ = 1;
    const int MaxOutputs = 4;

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

    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_OUTDUPL_MOVE_RECT { public int srcX, srcY; public RECT dest; }

    internal readonly record struct DirtyFrameMetadata(
        bool Valid, bool AllDirty, bool Coalesced, int DirtyRectCount, int MoveRectCount, Rectangle Bounds);

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct DXGI_OUTPUT_DESC
    {
        public fixed char DeviceName[32];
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

    /// <summary>One D3D11 device/context shared by every desktop output on the same DXGI adapter.</summary>
    sealed class AdapterDevice
    {
        public IntPtr device, ctx;
        public int refs;
    }

    /// <summary>Per-output duplication state keyed by the output's RECT DesktopCoordinates.</summary>
    sealed class OutputEntry
    {
        public IntPtr dupl, staging;
        public AdapterDevice adapter;
        public IntPtr device => adapter != null ? adapter.device : IntPtr.Zero;
        public IntPtr ctx => adapter != null ? adapter.ctx : IntPtr.Zero;
        public int monX, monY, monW, monH;
        public int stagingW, stagingH;
        public uint stagingFormat;
        public bool hasAcquiredOnce;
        public long lastPresentTime;
        public long disabledUntil;
        public byte[] lastCachedBytes;
        public Rectangle lastCachedRect;
        public byte[] roiConvertBuf;
        public byte[] dirtyBuf, moveBuf;
        public DirtyFrameMetadata lastDirtyMeta;
        public bool hasDirtyMeta;
    }

    [DllImport("dxgi.dll")]
    static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(
        IntPtr pAdapter, int driverType, IntPtr software, uint flags,
        IntPtr featureLevels, uint featureLevelsCount, uint sdkVersion,
        out IntPtr ppDevice, out int pFeatureLevel, out IntPtr ppContext);

    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int nIndex);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe IntPtr VtblSlot(IntPtr obj, int slot) => *(*(IntPtr**)obj + slot);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe uint ReleaseCom(IntPtr obj) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)VtblSlot(obj, 2))(obj);

    static unsafe int QueryInterface(IntPtr obj, ref Guid riid, out IntPtr ppv)
    {
        ppv = IntPtr.Zero;
        fixed (Guid* g = &riid)
        fixed (IntPtr* p = &ppv)
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)VtblSlot(obj, 0))(obj, g, p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool IsResetError(int hr) =>
        hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL ||
        hr == DXGI_ERROR_UNSUPPORTED || hr == DXGI_ERROR_DEVICE_REMOVED ||
        hr == DXGI_ERROR_DEVICE_RESET || hr == DXGI_ERROR_SESSION_DISCONNECTED ||
        hr == DXGI_ERROR_ACCESS_DENIED;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool RectContains(in Rectangle outer, in Rectangle inner) =>
        outer.Width > 0 && outer.Height > 0 &&
        inner.Left >= outer.Left && inner.Top >= outer.Top &&
        inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void SafeRelease(ref IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        try { ReleaseCom(obj); } catch { }
        obj = IntPtr.Zero;
    }

    static readonly object Gate = new();
    static readonly bool DisabledByEnv = Environment.GetEnvironmentVariable("FEATHER_DXGI") == "0";
    static readonly List<OutputEntry> outputs = new(MaxOutputs);
    static long disabledUntil;
    static int poolMonCount, poolVx, poolVy, poolVw, poolVh;

    internal static bool IsDisabled
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (DisabledByEnv) return true;
            long until = Volatile.Read(ref disabledUntil);
            return until != 0 && Environment.TickCount64 < until;
        }
    }

    static void Disable(int ms, string reason)
    {
        Interlocked.Exchange(ref disabledUntil, Environment.TickCount64 + ms);
        Program.Log($"DxgiCapture fallback->GDI ({ms / 1000}s): {reason}");
    }

    static unsafe int GetOutputDesc(IntPtr output, out DXGI_OUTPUT_DESC desc)
    {
        DXGI_OUTPUT_DESC d = default;
        // IDXGIOutput::GetDesc is slot 7 (0..2 IUnknown, 3..6 IDXGIObject, 7 GetDesc).
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTPUT_DESC*, int>)VtblSlot(output, 7))(output, &d);
        desc = d;
        return hr;
    }

    static unsafe int DuplicateOutput(IntPtr output1, IntPtr device, out IntPtr dup)
    {
        IntPtr d = IntPtr.Zero;
        // Windows SDK 10.0.26100.0 dxgi1_2.h: IDXGIOutput has slots 7..18; IDXGIOutput1 adds
        // Verified against Windows SDK 10.0.26100.0 shared\dxgi1_2.h (IDXGIOutput1Vtbl, 23 slots total: 0..22):
        // GetFrameStatistics=18, GetDisplayModeList1=19, FindClosestMatchingMode1=20,
        // GetDisplaySurfaceData1=21, DuplicateOutput=22.
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)VtblSlot(output1, 22))(output1, device, &d);
        dup = d;
        return hr;
    }

    static unsafe bool EnsureInitLocked()
    {
        if (outputs.Count > 0) return true;
        if (IsDisabled) return false;
        IntPtr factory = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero, output1 = IntPtr.Zero;
        try
        {
            var fid = IID_IDXGIFactory1;
            if (CreateDXGIFactory1(ref fid, out factory) < 0 || factory == IntPtr.Zero) { Disable(60_000, "factory"); return false; }
            // IDXGIFactory1::EnumAdapters1 is slot 12 (7..11 IDXGIFactory, 12 EnumAdapters1, 13 IsCurrent).
            var enumAdapters = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VtblSlot(factory, 12);
            for (uint a = 0; a < 32 && outputs.Count < MaxOutputs; a++)
            {
                IntPtr adp = IntPtr.Zero;
                if (enumAdapters(factory, a, &adp) < 0 || adp == IntPtr.Zero) { SafeRelease(ref adp); break; }
                adapter = adp;
                AdapterDevice shared = null;
                try
                {
                    // IDXGIAdapter::EnumOutputs is slot 7 (7 EnumOutputs, 8 GetDesc, 9 CheckInterfaceSupport).
                    var enumOutputs = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VtblSlot(adapter, 7);
                    for (uint o = 0; o < 32 && outputs.Count < MaxOutputs; o++)
                    {
                        IntPtr outp = IntPtr.Zero;
                        if (enumOutputs(adapter, o, &outp) < 0 || outp == IntPtr.Zero) { SafeRelease(ref outp); break; }
                        output = outp;
                        if (GetOutputDesc(output, out DXGI_OUTPUT_DESC desc) >= 0 &&
                            desc.AttachedToDesktop != 0 && desc.Rotation <= 1)
                        {
                            var r = desc.DesktopCoordinates;
                            if (r.right > r.left && r.bottom > r.top)
                            {
                                // One device/context per adapter, created lazily for the first usable output.
                                if (shared == null)
                                {
                                    IntPtr dev = IntPtr.Zero, context = IntPtr.Zero;
                                    if (D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                            IntPtr.Zero, 0, D3D11_SDK_VERSION, out dev, out _, out context) >= 0 &&
                                        dev != IntPtr.Zero && context != IntPtr.Zero)
                                    {
                                        shared = new AdapterDevice { device = dev, ctx = context };
                                    }
                                    else
                                    {
                                        SafeRelease(ref context);
                                        SafeRelease(ref dev);
                                    }
                                }
                                if (shared != null)
                                {
                                    IntPtr dup = IntPtr.Zero;
                                    bool dupOk = false;
                                    try
                                    {
                                        var oid = IID_IDXGIOutput1;
                                        if (QueryInterface(output, ref oid, out output1) >= 0 && output1 != IntPtr.Zero &&
                                            DuplicateOutput(output1, shared.device, out dup) >= 0 && dup != IntPtr.Zero)
                                            dupOk = true;
                                    }
                                    finally
                                    {
                                        SafeRelease(ref output1);
                                    }
                                    if (dupOk)
                                    {
                                        try
                                        {
                                            outputs.Add(new OutputEntry
                                            {
                                                dupl = dup,
                                                adapter = shared,
                                                monX = r.left,
                                                monY = r.top,
                                                monW = r.right - r.left,
                                                monH = r.bottom - r.top,
                                                lastCachedRect = Rectangle.Empty
                                            });
                                            shared.refs++;
                                            dup = IntPtr.Zero;
                                        }
                                        finally { SafeRelease(ref dup); }
                                    }
                                    else SafeRelease(ref dup);
                                }
                            }
                        }
                        SafeRelease(ref output);
                    }
                }
                finally
                {
                    if (shared != null && shared.refs == 0)
                    {
                        SafeRelease(ref shared.ctx);
                        SafeRelease(ref shared.device);
                    }
                    SafeRelease(ref output);
                    SafeRelease(ref adapter);
                }
            }
            if (outputs.Count == 0)
            {
                Disable(60_000, "no desktop output");
                return false;
            }
            poolMonCount = GetSystemMetrics(80);
            poolVx = GetSystemMetrics(76);
            poolVy = GetSystemMetrics(77);
            poolVw = GetSystemMetrics(78);
            poolVh = GetSystemMetrics(79);
            Program.Log($"DxgiCapture pool ready ({outputs.Count} output{(outputs.Count == 1 ? "" : "s")})");
            return true;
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

    static void ReleaseEntryLocked(OutputEntry e)
    {
        SafeRelease(ref e.staging);
        SafeRelease(ref e.dupl);
        var ad = e.adapter;
        e.adapter = null;
        if (ad != null && --ad.refs <= 0)
        {
            SafeRelease(ref ad.ctx);
            SafeRelease(ref ad.device);
        }
        e.stagingW = e.stagingH = 0;
        e.stagingFormat = 0;
        e.hasAcquiredOnce = false;
        e.lastPresentTime = 0;
        e.lastCachedBytes = null;
        e.lastCachedRect = Rectangle.Empty;
        e.roiConvertBuf = null;
        e.dirtyBuf = null;
        e.moveBuf = null;
        e.lastDirtyMeta = default;
        e.hasDirtyMeta = false;
    }

    static void ShutdownLocked()
    {
        for (int i = 0; i < outputs.Count; i++) ReleaseEntryLocked(outputs[i]);
        outputs.Clear();
    }

    static void RemoveEntryLocked(OutputEntry e)
    {
        ReleaseEntryLocked(e);
        outputs.Remove(e);
        // Any surviving output means the pool is now partial: drop the rest so the next call
        // re-enumerates every output instead of leaving the lost monitor permanently on GDI.
        if (outputs.Count > 0) ShutdownLocked();
        if (outputs.Count == 0) Disable(1500, "all outputs lost");
    }

    static void RemoveAdapterEntriesLocked(OutputEntry e)
    {
        var adapter = e.adapter;
        if (adapter == null) { RemoveEntryLocked(e); return; }
        for (int i = outputs.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(outputs[i].adapter, adapter)) continue;
            var o = outputs[i];
            ReleaseEntryLocked(o);
            outputs.RemoveAt(i);
        }
        if (outputs.Count > 0) ShutdownLocked();
        if (outputs.Count == 0) Disable(1500, "all outputs lost");
    }

    static void HandleOutputResetLocked(OutputEntry e, int hr)
    {
        if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)
            RemoveAdapterEntriesLocked(e);
        else
            RemoveEntryLocked(e);
    }

    internal static void Shutdown()
    {
        lock (Gate) ShutdownLocked();
    }

    static OutputEntry FindEntryLocked(Rectangle screenRect)
    {
        if (outputs.Count == 1)
        {
            var only = outputs[0];
            if (screenRect.Left < only.monX || screenRect.Top < only.monY ||
                screenRect.Right > only.monX + only.monW || screenRect.Bottom > only.monY + only.monH)
                return null;
            if (only.disabledUntil != 0 && Environment.TickCount64 < only.disabledUntil) return null;
            return only;
        }
        long now = 0;
        bool haveNow = false;
        for (int i = 0; i < outputs.Count; i++)
        {
            var e = outputs[i];
            if (screenRect.Left < e.monX || screenRect.Top < e.monY ||
                screenRect.Right > e.monX + e.monW || screenRect.Bottom > e.monY + e.monH)
                continue;
            if (e.disabledUntil != 0)
            {
                if (!haveNow) { now = Environment.TickCount64; haveNow = true; }
                if (now < e.disabledUntil) continue;
            }
            return e;
        }
        return null;
    }

    static unsafe bool IsDesktopTextureCompatible(OutputEntry e, IntPtr tex, in D3D11_BOX box, out uint format, out bool resetEntry)
    {
        format = 0;
        resetEntry = false;
        D3D11_TEXTURE2D_DESC srcDesc;
        ((delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, void>)VtblSlot(tex, 10))(tex, &srcDesc);
        if ((srcDesc.Format != DXGI_FORMAT_B8G8R8A8_UNORM && srcDesc.Format != DXGI_FORMAT_R10G10B10A2_UNORM) ||
            srcDesc.SampleDesc.Count != 1)
        {
            // Skip only this output for a minute; other monitors may still be BGRA8/10-bit and stay fast.
            // Drop cached pixels/signature state so a later re-enable can never serve pre-disable stale frames.
            e.disabledUntil = Environment.TickCount64 + 60_000;
            e.lastCachedBytes = null;
            e.lastCachedRect = Rectangle.Empty;
            e.lastDirtyMeta = default;
            e.hasDirtyMeta = false;
            e.hasAcquiredOnce = false;
            e.lastPresentTime = 0;
            Program.Log($"DxgiCapture output ({e.monW}x{e.monH}) fallback->GDI: unsupported format {srcDesc.Format} samples={srcDesc.SampleDesc.Count}");
            return false;
        }
        if (srcDesc.Width == 0 || srcDesc.Height == 0 || box.right <= box.left || box.bottom <= box.top ||
            box.right > srcDesc.Width || box.bottom > srcDesc.Height)
        {
            // Resolution/DPI shrink or layout change invalidated the pooled output bounds: re-enumerate
            // after the current frame/resource are released instead of failing every call forever.
            resetEntry = true;
            return false;
        }
        format = srcDesc.Format;
        return true;
    }

    static unsafe void EnsureStagingLocked(OutputEntry e, int w, int h, uint format)
    {
        // Reuse existing staging texture whenever it is at least as large and has the same pixel format.
        if (e.staging != IntPtr.Zero && e.stagingW >= w && e.stagingH >= h && e.stagingFormat == format) return;
        int allocW = Math.Max(w, e.stagingW);
        int allocH = Math.Max(h, e.stagingH);
        SafeRelease(ref e.staging);
        e.stagingW = e.stagingH = 0;
        e.stagingFormat = 0;
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)allocW,
            Height = (uint)allocH,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0
        };
        IntPtr tex = IntPtr.Zero;
        // ID3D11Device::CreateTexture2D is slot 5.
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)VtblSlot(e.device, 5))(e.device, &desc, IntPtr.Zero, &tex);
        if (hr < 0 || tex == IntPtr.Zero) return;
        e.staging = tex;
        e.stagingW = allocW;
        e.stagingH = allocH;
        e.stagingFormat = format;
    }

    static unsafe void ReleaseDuplicationFrame(IntPtr duplication)
    {
        if (duplication == IntPtr.Zero) return;
        // IDXGIOutputDuplication::ReleaseFrame is slot 14 (0..6=IDXGIObject, 7=GetDesc, 8=AcquireNextFrame, 9=DirtyRects, 10=MoveRects, 11=PointerShape, 12=Map, 13=UnMap, 14=ReleaseFrame).
        try { ((delegate* unmanaged[Stdcall]<IntPtr, int>)VtblSlot(duplication, 14))(duplication); } catch { }
    }

    static bool EnsureMetadataBuffer(ref byte[] buf, int minBytes)
    {
        if (minBytes <= 0 || minBytes > MaxMetadataBytes) return false;
        if (buf != null && buf.Length >= minBytes) return true;
        int size = minBytes;
        if (buf != null)
        {
            long doubled = (long)buf.Length * 2;
            if (doubled > size) size = (int)Math.Min(doubled, MaxMetadataBytes);
        }
        if (size < minBytes) size = minBytes;
        try { buf = new byte[size]; return true; }
        catch { return false; }
    }

    static unsafe bool QueryDirtyRectsLocked(OutputEntry e, int totalMetadataBytes, out int count)
    {
        count = 0;
        // TotalMetadataBufferSize already includes every dirty/move rect for this frame; sizing the
        // reusable buffer from it avoids the DXGI_ERROR_MORE_DATA retry round-trip on busy frames.
        int initial = Math.Max(256, totalMetadataBytes);
        if (!EnsureMetadataBuffer(ref e.dirtyBuf, initial)) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            uint required = 0;
            int hr;
            fixed (byte* p = e.dirtyBuf)
            {
                // Verified against Windows SDK 10.0.26100.0 shared\dxgi1_2.h (IDXGIOutputDuplicationVtbl):
                // GetFrameDirtyRects is slot 9.
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint*, int>)VtblSlot(e.dupl, 9))(
                    e.dupl, (uint)e.dirtyBuf.Length, (IntPtr)p, &required);
            }
            if (hr == DXGI_ERROR_MORE_DATA)
            {
                if (required == 0 || required > (uint)MaxMetadataBytes) return false;
                if (!EnsureMetadataBuffer(ref e.dirtyBuf, (int)required)) return false;
                continue;
            }
            if (hr < 0) return false;
            if (required % (uint)sizeof(RECT) != 0) return false;
            int n = (int)(required / (uint)sizeof(RECT));
            if (n < 0 || n > e.dirtyBuf.Length / sizeof(RECT)) return false;
            count = n;
            return true;
        }
        return false;
    }

    static unsafe bool QueryMoveRectsLocked(OutputEntry e, int totalMetadataBytes, out int count)
    {
        count = 0;
        int initial = Math.Max(256, totalMetadataBytes);
        if (!EnsureMetadataBuffer(ref e.moveBuf, initial)) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            uint required = 0;
            int hr;
            fixed (byte* p = e.moveBuf)
            {
                // Verified against Windows SDK 10.0.26100.0 shared\dxgi1_2.h (IDXGIOutputDuplicationVtbl):
                // GetFrameMoveRects is slot 10.
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint*, int>)VtblSlot(e.dupl, 10))(
                    e.dupl, (uint)e.moveBuf.Length, (IntPtr)p, &required);
            }
            if (hr == DXGI_ERROR_MORE_DATA)
            {
                if (required == 0 || required > (uint)MaxMetadataBytes) return false;
                if (!EnsureMetadataBuffer(ref e.moveBuf, (int)required)) return false;
                continue;
            }
            if (hr < 0) return false;
            if (required % (uint)sizeof(DXGI_OUTDUPL_MOVE_RECT) != 0) return false;
            int n = (int)(required / (uint)sizeof(DXGI_OUTDUPL_MOVE_RECT));
            if (n < 0 || n > e.moveBuf.Length / sizeof(DXGI_OUTDUPL_MOVE_RECT)) return false;
            count = n;
            return true;
        }
        return false;
    }

    static unsafe DirtyFrameMetadata ReadFrameMetadataLocked(OutputEntry e, in DXGI_OUTDUPL_FRAME_INFO info, Rectangle roi, Rectangle cacheRect, out bool roiTouched, out bool cacheTouched)
    {
        roiTouched = false;
        cacheTouched = false;
        DirtyFrameMetadata meta;
        if (info.RectsCoalesced != 0)
        {
            meta = new DirtyFrameMetadata(false, true, true, 0, 0, Rectangle.Empty);
            e.lastDirtyMeta = meta;
            e.hasDirtyMeta = true;
            return meta;
        }
        if (info.TotalMetadataBufferSize == 0)
        {
            bool clean = info.AccumulatedFrames == 0 &&
                         (info.LastPresentTime == 0 || info.LastPresentTime == e.lastPresentTime);
            meta = new DirtyFrameMetadata(clean, !clean, false, 0, 0, Rectangle.Empty);
            e.lastDirtyMeta = meta;
            e.hasDirtyMeta = true;
            return meta;
        }
        int total = info.TotalMetadataBufferSize > (uint)int.MaxValue ? int.MaxValue : (int)info.TotalMetadataBufferSize;
        int dirtyCount = 0, moveCount = 0;
        bool dirtyOk, moveOk;
        try
        {
            if (total < sizeof(RECT))
            {
                dirtyOk = true;
                moveOk = true;
            }
            else
            {
                dirtyOk = QueryDirtyRectsLocked(e, total, out dirtyCount);
                if (!dirtyOk)
                {
                    moveOk = false;
                }
                else
                {
                    int dirtyBytes = dirtyCount * sizeof(RECT);
                    // TotalMetadataBufferSize covers dirty + move rects, so the remainder is the exact move-rect budget.
                    int moveBytes = total - dirtyBytes;
                    if (moveBytes < sizeof(DXGI_OUTDUPL_MOVE_RECT))
                        moveOk = true;
                    else
                        moveOk = QueryMoveRectsLocked(e, moveBytes, out moveCount);
                }
            }
        }
        catch { dirtyOk = moveOk = false; }
        if (!dirtyOk || !moveOk)
        {
            meta = new DirtyFrameMetadata(false, true, false, dirtyCount, moveCount, Rectangle.Empty);
            e.lastDirtyMeta = meta;
            e.hasDirtyMeta = true;
            return meta;
        }
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        int lx = roi.Left - e.monX, ly = roi.Top - e.monY, rx = roi.Right - e.monX, ry = roi.Bottom - e.monY;
        bool hasCacheRect = cacheRect.Width > 0 && cacheRect.Height > 0;
        int clx = cacheRect.Left - e.monX, cly = cacheRect.Top - e.monY, crx = cacheRect.Right - e.monX, cry = cacheRect.Bottom - e.monY;
        int validRects = 0;
        if (dirtyCount > 0 && e.dirtyBuf != null)
        {
            fixed (byte* p = e.dirtyBuf)
            {
                RECT* rects = (RECT*)p;
                int n = Math.Min(dirtyCount, e.dirtyBuf.Length / sizeof(RECT));
                for (int i = 0; i < n; i++)
                {
                    var r = rects[i];
                    if (r.right <= r.left || r.bottom <= r.top) continue;
                    validRects++;
                    int l = e.monX + r.left, t = e.monY + r.top;
                    int rr = e.monX + r.right, bb = e.monY + r.bottom;
                    if (l < minX) minX = l;
                    if (t < minY) minY = t;
                    if (rr > maxX) maxX = rr;
                    if (bb > maxY) maxY = bb;
                    if (!roiTouched && r.right > lx && r.left < rx && r.bottom > ly && r.top < ry) roiTouched = true;
                    if (hasCacheRect && !cacheTouched && r.right > clx && r.left < crx && r.bottom > cly && r.top < cry) cacheTouched = true;
                }
            }
        }
        if (moveCount > 0 && e.moveBuf != null)
        {
            fixed (byte* p = e.moveBuf)
            {
                DXGI_OUTDUPL_MOVE_RECT* rects = (DXGI_OUTDUPL_MOVE_RECT*)p;
                int n = Math.Min(moveCount, e.moveBuf.Length / sizeof(DXGI_OUTDUPL_MOVE_RECT));
                for (int i = 0; i < n; i++)
                {
                    var m = rects[i];
                    int mw = m.dest.right - m.dest.left, mh = m.dest.bottom - m.dest.top;
                    if (mw <= 0 || mh <= 0) continue;
                    validRects++;
                    int dl = e.monX + m.dest.left, dt = e.monY + m.dest.top;
                    int drr = e.monX + m.dest.right, dbb = e.monY + m.dest.bottom;
                    if (dl < minX) minX = dl;
                    if (dt < minY) minY = dt;
                    if (drr > maxX) maxX = drr;
                    if (dbb > maxY) maxY = dbb;
                    int sl = e.monX + m.srcX, st = e.monY + m.srcY;
                    int srr = sl + mw, sbb = st + mh;
                    if (sl < minX) minX = sl;
                    if (st < minY) minY = st;
                    if (srr > maxX) maxX = srr;
                    if (sbb > maxY) maxY = sbb;
                    if (!roiTouched &&
                        ((m.dest.right > lx && m.dest.left < rx && m.dest.bottom > ly && m.dest.top < ry) ||
                         (m.srcX + mw > lx && m.srcX < rx && m.srcY + mh > ly && m.srcY < ry)))
                        roiTouched = true;
                    if (hasCacheRect && !cacheTouched &&
                        ((m.dest.right > clx && m.dest.left < crx && m.dest.bottom > cly && m.dest.top < cry) ||
                         (m.srcX + mw > clx && m.srcX < crx && m.srcY + mh > cly && m.srcY < cry)))
                        cacheTouched = true;
                }
            }
        }
        Rectangle bounds = maxX > minX && maxY > minY
            ? Rectangle.FromLTRB(minX, minY, maxX, maxY)
            : Rectangle.Empty;
        bool allDirty = validRects == 0 && info.AccumulatedFrames > 0;
        meta = new DirtyFrameMetadata(!allDirty, allDirty, false, dirtyCount, moveCount, bounds);
        e.lastDirtyMeta = meta;
        e.hasDirtyMeta = true;
        return meta;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool CacheCovers(OutputEntry e, Rectangle rect)
    {
        var cr = e.lastCachedRect;
        if (e.lastCachedBytes == null || cr.Width <= 0 || cr.Height <= 0) return false;
        if (e.lastCachedBytes.LongLength < (long)cr.Width * 4 * cr.Height) return false;
        return RectContains(cr, rect);
    }

    static void InvalidateCacheIfTouched(OutputEntry e, in DirtyFrameMetadata meta, bool frameChanged, bool cacheTouched)
    {
        if (!frameChanged || e.lastCachedRect.Width <= 0) return;
        if (meta.AllDirty || !meta.Valid || cacheTouched)
            e.lastCachedRect = Rectangle.Empty;
    }

    static bool InvokeReader(Action<IntPtr, int, int, int> reader, IntPtr ptr, int stride, int w, int h)
    {
        try { reader(ptr, stride, w, h); return true; }
        catch { return false; }
    }

    /// <summary>
    /// Returns the GPU dirty/move-rect metadata captured with the most recent frame on the output containing
    /// <paramref name="screenRect"/>. Does not acquire a new frame; rect counts and bounds are advisory and
    /// <see cref="DirtyFrameMetadata.Valid"/> is false when the driver coalesced or omitted metadata.
    /// </summary>
    internal static bool TryGetLastDirtyMetadata(Rectangle screenRect, out DirtyFrameMetadata meta)
    {
        meta = default;
        if (!ScreenConsent.IsAllowed) return false;
        lock (Gate)
        {
            var entry = FindEntryLocked(screenRect);
            if (entry == null || !entry.hasDirtyMeta) return false;
            meta = entry.lastDirtyMeta;
            return true;
        }
    }

    static unsafe void CopyBgraRows(byte* srcBase, uint srcPitch, int w, int h, byte* dstBase, int dstStride)
    {
        int copyBytes = w * 4;
        if ((int)srcPitch == copyBytes && dstStride == copyBytes)
        {
            Buffer.MemoryCopy(srcBase, dstBase, (long)copyBytes * h, (long)copyBytes * h);
            return;
        }
        for (int y = 0; y < h; y++)
            Buffer.MemoryCopy(srcBase + (long)y * srcPitch, dstBase + (long)y * dstStride, dstStride, copyBytes);
    }

    static unsafe void CopyToBoth(byte* src, byte* dstA, byte* dstB, long bytes)
    {
        // One source read feeds both the returned Bitmap and the reusable cache buffer.
        long i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i + 32 <= bytes; i += 32)
            {
                var v = Vector256.Load(src + i);
                Vector256.Store(v, dstA + i);
                Vector256.Store(v, dstB + i);
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            for (; i + 16 <= bytes; i += 16)
            {
                var v = Vector128.Load(src + i);
                Vector128.Store(v, dstA + i);
                Vector128.Store(v, dstB + i);
            }
        }
        for (; i + 8 <= bytes; i += 8)
        {
            ulong v = *(ulong*)(src + i);
            *(ulong*)(dstA + i) = v;
            *(ulong*)(dstB + i) = v;
        }
        for (; i < bytes; i++)
        {
            byte b = src[i];
            dstA[i] = b;
            dstB[i] = b;
        }
    }

    static unsafe void UnpackR10Rows(byte* srcBase, uint srcPitch, int w, int h, byte* dstBase, int dstStride)
    {
        for (int y = 0; y < h; y++)
        {
            uint* s = (uint*)(srcBase + (long)y * srcPitch);
            uint* d = (uint*)(dstBase + (long)y * dstStride);
            int x = w;
            // DXGI_FORMAT_R10G10B10A2_UNORM: R=bits 0..9, G=10..19, B=20..29, A=30..31.
            // Output is BGRA [B, G, R, 255], taking the top 8 bits of each 10-bit channel in one 32-bit store.
            while (x-- > 0)
            {
                uint p = *s++;
                *d++ = ((p >> 22) & 0xFF) | (((p >> 12) & 0xFF) << 8) | (((p >> 2) & 0xFF) << 16) | 0xFF000000u;
            }
        }
    }

    static void HandleOutOfBoundsLocked()
    {
        // Detect resolution, monitor-count or negative-origin layout changes so stale duplication bounds
        // are re-enumerated on the next call.
        int monCount = GetSystemMetrics(80);
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77);
        int vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        if (monCount <= 0 || vw <= 0 || vh <= 0) return;
        if (monCount != poolMonCount || vx != poolVx || vy != poolVy || vw != poolVw || vh != poolVh)
            ShutdownLocked();
    }

    /// <summary>
    /// Zero-allocation GPU ROI pixel reader: invokes <paramref name="reader"/> directly over D3D11_MAPPED_SUBRESOURCE
    /// inside Map/Unmap with zero Bitmap allocation or full-frame copy. Works for any rect contained in a pooled output.
    /// Uses GetFrameDirtyRects/GetFrameMoveRects metadata so an unchanged ROI skips CopySubresourceRegion/Map/Unmap
    /// entirely when skipIfUnchanged is set, and a clean ROI can be served from the last cached GPU capture when not.
    /// For 10-bit desktops the ROI is converted into a reusable BGRA buffer before invoking the reader.
    /// Returns false when DXGI is unavailable (caller may fall back to GDI) or true when handled (check <paramref name="gotFrame"/>).
    /// </summary>
    internal static bool TryInspectRegion(Rectangle screenRect, bool skipIfUnchanged, out bool gotFrame, Action<IntPtr, int, int, int> reader)
        => TryInspectRegionCore(screenRect, skipIfUnchanged, out gotFrame, reader, null);

    internal static bool TryInspectRegion(Rectangle screenRect, bool skipIfUnchanged, out bool gotFrame, Action<IntPtr, int, int, int> reader, Action<DirtyFrameMetadata> onMetadata)
        => TryInspectRegionCore(screenRect, skipIfUnchanged, out gotFrame, reader, onMetadata);

    static unsafe bool TryInspectRegionCore(Rectangle screenRect, bool skipIfUnchanged, out bool gotFrame, Action<IntPtr, int, int, int> reader, Action<DirtyFrameMetadata> onMetadata)
    {
        gotFrame = false;
        if (reader == null || IsDisabled || !ScreenConsent.IsAllowed) return false;
        lock (Gate)
        {
            if (!EnsureInitLocked()) return false;
            var entry = FindEntryLocked(screenRect);
            if (entry == null)
            {
                HandleOutOfBoundsLocked();
                return false;
            }
            if (screenRect.Width < 4 || screenRect.Height < 4) return false;

            IntPtr resource = IntPtr.Zero, tex = IntPtr.Zero;
            bool frameAcquired = false;
            bool pendingReset = false;
            try
            {
                DXGI_OUTDUPL_FRAME_INFO info;
                IntPtr res = IntPtr.Zero;
                uint inspectTimeout = entry.hasAcquiredOnce ? 0u : 16u;
                // IDXGIOutputDuplication::AcquireNextFrame is slot 8.
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, DXGI_OUTDUPL_FRAME_INFO*, IntPtr*, int>)VtblSlot(entry.dupl, 8))(entry.dupl, inspectTimeout, &info, &res);
                resource = res;
                if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                    return entry.hasAcquiredOnce;
                if (IsResetError(hr))
                {
                    HandleOutputResetLocked(entry, hr);
                    return false;
                }
                if (hr < 0) return false;
                frameAcquired = true;

                bool unchanged = entry.hasAcquiredOnce &&
                                 info.AccumulatedFrames == 0 &&
                                 (info.LastPresentTime == 0 || info.LastPresentTime == entry.lastPresentTime);
                if (skipIfUnchanged && unchanged)
                {
                    var cleanMeta = new DirtyFrameMetadata(true, false, false, 0, 0, Rectangle.Empty);
                    entry.lastDirtyMeta = cleanMeta;
                    entry.hasDirtyMeta = true;
                    if (onMetadata != null)
                    {
                        try { onMetadata(cleanMeta); } catch { }
                    }
                    return true;
                }
                DirtyFrameMetadata meta;
                bool roiTouched = false, cacheTouched = false;
                if (unchanged)
                {
                    meta = new DirtyFrameMetadata(true, false, false, 0, 0, Rectangle.Empty);
                    entry.lastDirtyMeta = meta;
                    entry.hasDirtyMeta = true;
                }
                else if (skipIfUnchanged || onMetadata != null)
                {
                    meta = ReadFrameMetadataLocked(entry, in info, screenRect, entry.lastCachedRect, out roiTouched, out cacheTouched);
                }
                else
                {
                    // Unconditional fresh pixel read: skip the compositor dirty/move-rect round-trips
                    // (the dominant cost under video load) and take a fresh GPU copy directly.
                    meta = new DirtyFrameMetadata(false, true, false, 0, 0, Rectangle.Empty);
                    roiTouched = true;
                    cacheTouched = true;
                    entry.lastDirtyMeta = meta;
                    entry.hasDirtyMeta = true;
                }
                if (onMetadata != null)
                {
                    try { onMetadata(meta); } catch { }
                }
                bool frameChanged = info.AccumulatedFrames != 0 ||
                                    (info.LastPresentTime != 0 && info.LastPresentTime != entry.lastPresentTime);
                bool cacheContains = false;
                bool regionClean = false;
                if (entry.hasAcquiredOnce && meta.Valid && !meta.AllDirty)
                {
                    cacheContains = CacheCovers(entry, screenRect);
                    if ((skipIfUnchanged || cacheContains) && !roiTouched)
                        regionClean = true;
                }
                if (skipIfUnchanged && entry.hasAcquiredOnce)
                {
                    if (regionClean)
                    {
                        InvalidateCacheIfTouched(entry, in meta, frameChanged, cacheTouched);
                        if (info.LastPresentTime != 0) entry.lastPresentTime = info.LastPresentTime;
                        return true;
                    }
                }
                if (resource == IntPtr.Zero)
                {
                    InvalidateCacheIfTouched(entry, in meta, frameChanged, cacheTouched);
                    return false;
                }

                if (!skipIfUnchanged && entry.hasAcquiredOnce && cacheContains && regionClean)
                {
                    int cacheW = entry.lastCachedRect.Width;
                    if (cacheW > 0)
                    {
                        bool readOk = false;
                        fixed (byte* cachePtr = entry.lastCachedBytes)
                        {
                            byte* start = cachePtr + (long)(screenRect.Top - entry.lastCachedRect.Top) * cacheW * 4 +
                                          (long)(screenRect.Left - entry.lastCachedRect.Left) * 4;
                            if (info.LastPresentTime != 0) entry.lastPresentTime = info.LastPresentTime;
                            entry.hasAcquiredOnce = true;
                            gotFrame = true;
                            readOk = InvokeReader(reader, (IntPtr)start, cacheW * 4, screenRect.Width, screenRect.Height);
                        }
                        if (!readOk) { gotFrame = false; entry.hasAcquiredOnce = false; return false; }
                        InvalidateCacheIfTouched(entry, in meta, frameChanged, cacheTouched);
                        return true;
                    }
                }
                InvalidateCacheIfTouched(entry, in meta, frameChanged, cacheTouched);

                var tid = IID_ID3D11Texture2D;
                if (QueryInterface(resource, ref tid, out tex) < 0 || tex == IntPtr.Zero)
                    return false;

                int w = screenRect.Width, h = screenRect.Height;
                var box = new D3D11_BOX
                {
                    left = (uint)(screenRect.Left - entry.monX),
                    top = (uint)(screenRect.Top - entry.monY),
                    front = 0,
                    right = (uint)(screenRect.Right - entry.monX),
                    bottom = (uint)(screenRect.Bottom - entry.monY),
                    back = 1
                };
                if (!IsDesktopTextureCompatible(entry, tex, in box, out uint format, out bool resetEntry))
                {
                    if (resetEntry) pendingReset = true;
                    return false;
                }
                EnsureStagingLocked(entry, w, h, format);
                if (entry.staging == IntPtr.Zero) return false;
                // Verified against Windows SDK 10.0.26100.0 um\d3d11.h: ID3D11DeviceContext::CopySubresourceRegion is slot 46 (Map=14, Unmap=15, CopyResource=47, ClearUAVUint=51).
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, D3D11_BOX*, void>)VtblSlot(entry.ctx, 46))(entry.ctx, entry.staging, 0, 0, 0, 0, tex, 0, &box);

                D3D11_MAPPED_SUBRESOURCE mapped;
                // ID3D11DeviceContext::Map is slot 14, Unmap is slot 15.
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)VtblSlot(entry.ctx, 14))(entry.ctx, entry.staging, 0, D3D11_MAP_READ, 0, &mapped);
                if (hr < 0 || mapped.pData == IntPtr.Zero || mapped.RowPitch < (uint)w * 4u)
                {
                    if (hr >= 0) ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)VtblSlot(entry.ctx, 15))(entry.ctx, entry.staging, 0);
                    return false;
                }
                try
                {
                    if (info.LastPresentTime != 0) entry.lastPresentTime = info.LastPresentTime;
                    entry.hasAcquiredOnce = true;
                    gotFrame = true;
                    entry.lastCachedRect = Rectangle.Empty;
                    if (format == DXGI_FORMAT_B8G8R8A8_UNORM)
                    {
                        if (!InvokeReader(reader, mapped.pData, (int)mapped.RowPitch, w, h)) { gotFrame = false; entry.hasAcquiredOnce = false; return false; }
                    }
                    else
                    {
                        long neededLong = (long)w * h * 4;
                        if (neededLong > int.MaxValue) { gotFrame = false; entry.hasAcquiredOnce = false; return false; }
                        int needed = (int)neededLong;
                        if (entry.roiConvertBuf == null || entry.roiConvertBuf.Length < needed) entry.roiConvertBuf = new byte[needed];
                        fixed (byte* conv = entry.roiConvertBuf)
                        {
                            UnpackR10Rows((byte*)mapped.pData, mapped.RowPitch, w, h, conv, w * 4);
                            if (!InvokeReader(reader, (IntPtr)conv, w * 4, w, h)) { gotFrame = false; entry.hasAcquiredOnce = false; return false; }
                        }
                    }
                    return true;
                }
                finally
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)VtblSlot(entry.ctx, 15))(entry.ctx, entry.staging, 0);
                }
            }
            catch
            {
                gotFrame = false;
                SafeRelease(ref tex);
                SafeRelease(ref resource);
                if (frameAcquired && entry.dupl != IntPtr.Zero)
                {
                    ReleaseDuplicationFrame(entry.dupl);
                    frameAcquired = false;
                }
                if (outputs.Contains(entry)) RemoveEntryLocked(entry);
                return false;
            }
            finally
            {
                SafeRelease(ref tex);
                SafeRelease(ref resource);
                if (frameAcquired && entry.dupl != IntPtr.Zero)
                    ReleaseDuplicationFrame(entry.dupl);
                if (pendingReset && outputs.Contains(entry)) RemoveEntryLocked(entry);
            }
        }
    }

    /// <summary>
    /// Grabs a region contained in any pooled monitor output via GPU CopySubresourceRegion.
    /// When skipIfUnchanged=true and the compositor has not presented a new frame since last grab, returns (null, false).
    /// Returns (bitmap, false) on fresh frame, or (null, true) when DXGI is unavailable / rect spans outputs (caller uses GDI).
    /// </summary>
    internal static unsafe (Bitmap bmp, bool fellBack) TryCapture(Rectangle screenRect, bool skipIfUnchanged = false)
    {
        if (IsDisabled || !ScreenConsent.IsAllowed) return (null, true);
        lock (Gate)
        {
            if (!EnsureInitLocked()) return (null, true);
            var entry = FindEntryLocked(screenRect);
            if (entry == null)
            {
                HandleOutOfBoundsLocked();
                return (null, true);
            }
            if (screenRect.Width < 4 || screenRect.Height < 4) return (null, true);

            IntPtr resource = IntPtr.Zero, tex = IntPtr.Zero;
            bool frameAcquired = false;
            bool pendingReset = false;
            try
            {
                bool haveCache = !skipIfUnchanged && entry.hasAcquiredOnce && CacheCovers(entry, screenRect);
                uint timeoutMs = (!entry.hasAcquiredOnce || (!skipIfUnchanged && !haveCache)) ? 16u : 0u;
                DXGI_OUTDUPL_FRAME_INFO info;
                IntPtr res = IntPtr.Zero;
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, DXGI_OUTDUPL_FRAME_INFO*, IntPtr*, int>)VtblSlot(entry.dupl, 8))(entry.dupl, timeoutMs, &info, &res);
                resource = res;
                if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                {
                    if (skipIfUnchanged && entry.hasAcquiredOnce) return (null, false);
                    if (entry.hasAcquiredOnce && CacheCovers(entry, screenRect))
                    {
                        var cachedBmp = BuildSubBitmapFromCache(entry.lastCachedBytes, entry.lastCachedRect, screenRect);
                        if (cachedBmp != null) return (cachedBmp, false);
                    }
                    return (null, true);
                }
                if (IsResetError(hr))
                {
                    HandleOutputResetLocked(entry, hr);
                    return (null, true);
                }
                if (hr < 0) return (null, true);
                frameAcquired = true;
                bool unchanged = entry.hasAcquiredOnce &&
                                 info.AccumulatedFrames == 0 &&
                                 (info.LastPresentTime == 0 || info.LastPresentTime == entry.lastPresentTime);
                if (skipIfUnchanged && unchanged)
                {
                    var cleanMeta = new DirtyFrameMetadata(true, false, false, 0, 0, Rectangle.Empty);
                    entry.lastDirtyMeta = cleanMeta;
                    entry.hasDirtyMeta = true;
                    return (null, false);
                }
                DirtyFrameMetadata meta;
                bool roiTouched = false, cacheTouched = false;
                if (unchanged)
                {
                    meta = new DirtyFrameMetadata(true, false, false, 0, 0, Rectangle.Empty);
                    entry.lastDirtyMeta = meta;
                    entry.hasDirtyMeta = true;
                }
                else if (skipIfUnchanged)
                {
                    meta = ReadFrameMetadataLocked(entry, in info, screenRect, entry.lastCachedRect, out roiTouched, out cacheTouched);
                }
                else
                {
                    // skipIfUnchanged=false always returns fresh pixels: avoid the dirty/move-rect
                    // queries and copy the requested ROI straight from the desktop texture.
                    meta = new DirtyFrameMetadata(false, true, false, 0, 0, Rectangle.Empty);
                    roiTouched = true;
                    cacheTouched = true;
                    entry.lastDirtyMeta = meta;
                    entry.hasDirtyMeta = true;
                }
                bool frameChanged = info.AccumulatedFrames != 0 ||
                                    (info.LastPresentTime != 0 && info.LastPresentTime != entry.lastPresentTime);
                bool cacheContains = false;
                bool regionClean = false;
                if (entry.hasAcquiredOnce && meta.Valid && !meta.AllDirty)
                {
                    cacheContains = CacheCovers(entry, screenRect);
                    if ((skipIfUnchanged || cacheContains) && !roiTouched)
                        regionClean = true;
                }
                if (regionClean)
                {
                    if (skipIfUnchanged)
                    {
                        InvalidateCacheIfTouched(entry, in meta, frameChanged, cacheTouched);
                        if (info.LastPresentTime != 0) entry.lastPresentTime = info.LastPresentTime;
                        return (null, false);
                    }
                    if (cacheContains)
                    {
                        var cachedBmp = BuildSubBitmapFromCache(entry.lastCachedBytes, entry.lastCachedRect, screenRect);
                        if (cachedBmp != null)
                        {
                            if (info.LastPresentTime != 0) entry.lastPresentTime = info.LastPresentTime;
                            InvalidateCacheIfTouched(entry, in meta, frameChanged, cacheTouched);
                            return (cachedBmp, false);
                        }
                    }
                }
                InvalidateCacheIfTouched(entry, in meta, frameChanged, cacheTouched);
                if (resource == IntPtr.Zero) return (null, true);

                var tid = IID_ID3D11Texture2D;
                if (QueryInterface(resource, ref tid, out tex) < 0 || tex == IntPtr.Zero)
                    return (null, true);

                int w = screenRect.Width, h = screenRect.Height;
                var box = new D3D11_BOX
                {
                    left = (uint)(screenRect.Left - entry.monX),
                    top = (uint)(screenRect.Top - entry.monY),
                    front = 0,
                    right = (uint)(screenRect.Right - entry.monX),
                    bottom = (uint)(screenRect.Bottom - entry.monY),
                    back = 1
                };
                if (!IsDesktopTextureCompatible(entry, tex, in box, out uint format, out bool resetEntry))
                {
                    if (resetEntry) pendingReset = true;
                    return (null, true);
                }
                EnsureStagingLocked(entry, w, h, format);
                if (entry.staging == IntPtr.Zero) return (null, true);
                // Verified against Windows SDK 10.0.26100.0 um\d3d11.h: ID3D11DeviceContext::CopySubresourceRegion is slot 46.
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, D3D11_BOX*, void>)VtblSlot(entry.ctx, 46))(entry.ctx, entry.staging, 0, 0, 0, 0, tex, 0, &box);

                D3D11_MAPPED_SUBRESOURCE mapped;
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)VtblSlot(entry.ctx, 14))(entry.ctx, entry.staging, 0, D3D11_MAP_READ, 0, &mapped);
                if (hr < 0 || mapped.pData == IntPtr.Zero || mapped.RowPitch < (uint)w * 4u)
                {
                    if (hr >= 0) ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)VtblSlot(entry.ctx, 15))(entry.ctx, entry.staging, 0);
                    return (null, true);
                }

                Bitmap bmp = null;
                try
                {
                    bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                    int copyBytes = w * 4;
                    long neededLong = (long)copyBytes * h;
                    bool copyOk = false;
                    byte[] cacheBuf = null;
                    // Invalidate the published cache before touching the reusable buffer: a failed or partial
                    // copy must never leave lastCachedRect pointing at bytes that were overwritten or resized.
                    entry.lastCachedRect = Rectangle.Empty;
                    if (neededLong > int.MaxValue) { bmp.Dispose(); return (null, true); }
                    int needed = (int)neededLong;
                    var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        byte* mapBase = (byte*)mapped.pData;
                        byte* bmpBase = (byte*)data.Scan0;
                        int dstStride = data.Stride;
                        if (dstStride >= copyBytes)
                        {
                            // Reuse per-output cache buffer when already large enough to avoid LOH churn on full<->ROI alternation.
                            cacheBuf = entry.lastCachedBytes;
                            if (cacheBuf == null || cacheBuf.Length < needed)
                                cacheBuf = new byte[needed];
                            fixed (byte* cachePtr = cacheBuf)
                            {
                                if (format == DXGI_FORMAT_B8G8R8A8_UNORM && dstStride == copyBytes)
                                {
                                    if (mapped.RowPitch == (uint)copyBytes)
                                    {
                                        // Tightly packed BGRA: one contiguous source read feeds both destinations.
                                        CopyToBoth(mapBase, bmpBase, cachePtr, neededLong);
                                    }
                                    else
                                    {
                                        for (int y = 0; y < h; y++)
                                        {
                                            byte* srcRow = mapBase + (long)y * mapped.RowPitch;
                                            CopyToBoth(srcRow, bmpBase + (long)y * copyBytes, cachePtr + (long)y * copyBytes, copyBytes);
                                        }
                                    }
                                }
                                else
                                {
                                    if (format == DXGI_FORMAT_B8G8R8A8_UNORM)
                                        CopyBgraRows(mapBase, mapped.RowPitch, w, h, bmpBase, dstStride);
                                    else
                                        UnpackR10Rows(mapBase, mapped.RowPitch, w, h, bmpBase, dstStride);
                                    if (dstStride == copyBytes)
                                    {
                                        Buffer.MemoryCopy(bmpBase, cachePtr, needed, needed);
                                    }
                                    else
                                    {
                                        for (int y = 0; y < h; y++)
                                            Buffer.MemoryCopy(bmpBase + (long)y * dstStride, cachePtr + (long)y * copyBytes, copyBytes, copyBytes);
                                    }
                                }
                            }
                            copyOk = true;
                        }
                    }
                    finally { bmp.UnlockBits(data); }
                    if (!copyOk)
                    {
                        bmp.Dispose();
                        return (null, true);
                    }
                    entry.lastCachedBytes = cacheBuf;
                    if (info.LastPresentTime != 0) entry.lastPresentTime = info.LastPresentTime;
                    entry.lastCachedRect = screenRect;
                    entry.hasAcquiredOnce = true;
                    return (bmp, false);
                }
                catch
                {
                    bmp?.Dispose();
                    entry.lastCachedRect = Rectangle.Empty;
                    return (null, true);
                }
                finally
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)VtblSlot(entry.ctx, 15))(entry.ctx, entry.staging, 0);
                }
            }
            catch
            {
                SafeRelease(ref tex);
                SafeRelease(ref resource);
                if (frameAcquired && entry.dupl != IntPtr.Zero)
                {
                    ReleaseDuplicationFrame(entry.dupl);
                    frameAcquired = false;
                }
                if (outputs.Contains(entry)) RemoveEntryLocked(entry);
                return (null, true);
            }
            finally
            {
                SafeRelease(ref tex);
                SafeRelease(ref resource);
                if (frameAcquired && entry.dupl != IntPtr.Zero)
                    ReleaseDuplicationFrame(entry.dupl);
                if (pendingReset && outputs.Contains(entry)) RemoveEntryLocked(entry);
            }
        }
    }

    static unsafe Bitmap BuildSubBitmapFromCache(byte[] rawBgra, Rectangle cacheRect, Rectangle wantRect)
    {
        int w = wantRect.Width, h = wantRect.Height;
        long needBytes = (long)cacheRect.Width * 4 * cacheRect.Height;
        if (rawBgra == null || cacheRect.Width <= 0 || cacheRect.Height <= 0 ||
            w <= 0 || h <= 0 || rawBgra.Length < needBytes ||
            wantRect.Left < cacheRect.Left || wantRect.Top < cacheRect.Top ||
            wantRect.Right > cacheRect.Right || wantRect.Bottom > cacheRect.Bottom)
            return null;
        Bitmap bmp = null;
        try
        {
            bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            int copyBytes = w * 4;
            long cacheRowBytes = (long)cacheRect.Width * 4;
            long offX = (long)(wantRect.Left - cacheRect.Left) * 4;
            int offY = wantRect.Top - cacheRect.Top;
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                fixed (byte* srcBase = rawBgra)
                {
                    byte* dstBase = (byte*)data.Scan0;
                    if (cacheRect == wantRect && data.Stride == copyBytes)
                        Buffer.MemoryCopy(srcBase, dstBase, (long)data.Stride * h, (long)copyBytes * h);
                    else if (offX == 0 && cacheRect.Width == wantRect.Width && data.Stride == copyBytes)
                        Buffer.MemoryCopy(srcBase + (long)offY * cacheRowBytes, dstBase, (long)copyBytes * h, (long)copyBytes * h);
                    else
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(srcBase + (offY + y) * cacheRowBytes + offX,
                                dstBase + (long)y * data.Stride, data.Stride, copyBytes);
                }
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }
        catch { bmp?.Dispose(); return null; }
    }
}
