#nullable enable
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Lightning.Earlybird;

/// <summary>
/// Math primitives for Earlybird-29M matching <c>EarlybirdEngine.swift</c> exactly.
/// </summary>
public static partial class EarlybirdMath
{
    private const float InvSqrt2 = 0.7071067811865475f;
    private const double TwoOverSqrtPi = 1.12837916709551257390;

    /// <summary>
    /// Per-frame CMVN matching <c>MoonshineStreamingEncoderEmbedder.cmvn</c> (<c>eps = 1e-6</c>).
    /// </summary>
    public static float[] ApplyFrameCmvn(ReadOnlySpan<float> frame, float eps = 1e-6f)
    {
        if (frame.IsEmpty)
        {
            return Array.Empty<float>();
        }

        var output = new float[frame.Length];
        ApplyFrameCmvn(frame, output, eps);
        return output;
    }

    /// <summary>
    /// Per-frame CMVN writing into <paramref name="dst"/>.
    /// </summary>
    public static unsafe void ApplyFrameCmvn(ReadOnlySpan<float> frame, Span<float> dst, float eps = 1e-6f)
    {
        int n = frame.Length;
        if (n == 0)
        {
            return;
        }
        if (dst.Length < n)
        {
            throw new ArgumentException("Destination span is shorter than the frame.", nameof(dst));
        }

        fixed (float* srcPtr = frame)
        fixed (float* dstPtr = dst)
        {
            float invN = 1.0f / n;
            float mean = SumPtr(srcPtr, n) * invN;
            if (!float.IsFinite(mean))
            {
                dst.Slice(0, n).Clear();
                return;
            }
            float sqSum = 0.0f;
            {
                int i = 0;
                if (Fma.IsSupported && Avx.IsSupported)
                {
                    Vector256<float> vMean = Vector256.Create(mean);
                    Vector256<float> vSq = Vector256<float>.Zero;
                    for (; i + 8 <= n; i += 8)
                    {
                        Vector256<float> d = Avx.Subtract(Avx.LoadVector256(srcPtr + i), vMean);
                        Avx.Store(dstPtr + i, d);
                        vSq = Fma.MultiplyAdd(d, d, vSq);
                    }
                    sqSum = Vector256.Sum(vSq);
                }
                for (; i < n; i++)
                {
                    float d = srcPtr[i] - mean;
                    dstPtr[i] = d;
                    sqSum += d * d;
                }
            }

            if (!float.IsFinite(sqSum))
            {
                dst.Slice(0, n).Clear();
                return;
            }
            float invRms = 1.0f / MathF.Sqrt(sqSum * invN + eps);
            for (int i = 0; i < n; i++)
            {
                dstPtr[i] *= invRms;
            }
        }
    }

    /// <summary>
    /// Fused per-frame CMVN + <c>asinh(compK * x)</c> compression (<c>compK = exp(log_k)</c>, <c>eps = 1e-6</c>).
    /// </summary>
    public static unsafe void ApplyFrameCmvnAndAsinh(
        ReadOnlySpan<float> frames,
        int numFrames,
        int frameLen,
        float compK,
        Span<float> dst,
        float eps = 1e-6f)
    {
        if (numFrames <= 0 || frameLen <= 0)
        {
            return;
        }
        long needed = (long)numFrames * frameLen;
        if (frames.Length < needed || dst.Length < needed)
        {
            throw new ArgumentException("Frame or destination span is too short for the requested frame count.");
        }

        float invF = 1.0f / frameLen;
        fixed (float* xBase = frames)
        fixed (float* fBase = dst)
        {
            for (int fIdx = 0; fIdx < numFrames; fIdx++)
            {
                int rowOff = fIdx * frameLen;
                float* xRow = xBase + rowOff;
                float* fRow = fBase + rowOff;

                float mean = SumPtr(xRow, frameLen) * invF;
                if (!float.IsFinite(mean))
                {
                    dst.Slice(rowOff, frameLen).Clear();
                    continue;
                }
                float sqSum = 0.0f;
                {
                    int j = 0;
                    if (Fma.IsSupported && Avx.IsSupported)
                    {
                        Vector256<float> vMean = Vector256.Create(mean);
                        Vector256<float> vSq = Vector256<float>.Zero;
                        for (; j + 8 <= frameLen; j += 8)
                        {
                            Vector256<float> d = Avx.Subtract(Avx.LoadVector256(xRow + j), vMean);
                            Avx.Store(fRow + j, d);
                            vSq = Fma.MultiplyAdd(d, d, vSq);
                        }
                        sqSum = Vector256.Sum(vSq);
                    }
                    for (; j < frameLen; j++)
                    {
                        float d = xRow[j] - mean;
                        fRow[j] = d;
                        sqSum += d * d;
                    }
                }

                if (!float.IsFinite(sqSum))
                {
                    dst.Slice(rowOff, frameLen).Clear();
                    continue;
                }
                float scale = compK / MathF.Sqrt(sqSum * invF + eps);
                if (!float.IsFinite(scale))
                {
                    dst.Slice(rowOff, frameLen).Clear();
                    continue;
                }
                for (int j = 0; j < frameLen; j++)
                {
                    fRow[j] = MathF.Asinh(fRow[j] * scale);
                }
            }
        }
    }

    /// <summary>
    /// Row-wise LayerNorm (<c>eps = 1e-5</c>, bias-free). Set <paramref name="unitOffset"/> to <c>1.0f</c>
    /// for <c>MoonshineStreamingLayerNorm</c> (encoder), or <c>0.0f</c> for standard decoder LayerNorm
    /// and pre-baked encoder gammas.
    /// </summary>
    public static unsafe float[] ApplyLayerNorm(
        ReadOnlySpan<float> x,
        int rows,
        int dim,
        ReadOnlySpan<float> weight,
        float unitOffset = 0.0f,
        float eps = 1e-5f)
    {
        if (rows <= 0 || dim <= 0)
        {
            return Array.Empty<float>();
        }
        if (x.Length < (long)rows * dim || weight.Length < dim)
        {
            throw new ArgumentException("Input or weight span is too short for the requested LayerNorm shape.");
        }

        var output = new float[rows * dim];
        float invDim = 1.0f / dim;
        int width = Vector<float>.Count;

        fixed (float* xBase = x)
        fixed (float* wBase = weight)
        fixed (float* oBase = output)
        {
            var vOffset = new Vector<float>(unitOffset);
            for (int r = 0; r < rows; r++)
            {
                int rowOff = r * dim;
                float* xRow = xBase + rowOff;
                float* oRow = oBase + rowOff;

                float mean = SumPtr(xRow, dim) * invDim;
                if (!float.IsFinite(mean))
                {
                    for (int k = 0; k < dim; k++) oRow[k] = 0.0f;
                    continue;
                }
                float varSum = 0.0f;
                int j = 0;
                var vMean = new Vector<float>(mean);
                Vector<float> vSq = Vector<float>.Zero;
                for (; j + width <= dim; j += width)
                {
                    Vector<float> diff = Vector.Load(xRow + j) - vMean;
                    Vector.Store(diff, oRow + j);
                    vSq += diff * diff;
                }

                varSum = Vector.Sum(vSq);
                for (; j < dim; j++)
                {
                    float diff = xRow[j] - mean;
                    oRow[j] = diff;
                    varSum += diff * diff;
                }

                float invStd = 1.0f / MathF.Sqrt(varSum * invDim + eps);
                if (!float.IsFinite(invStd) || invStd <= 0.0f)
                {
                    for (int k = 0; k < dim; k++) oRow[k] = 0.0f;
                    continue;
                }
                var vInvStd = new Vector<float>(invStd);

                j = 0;
                if (unitOffset == 0.0f)
                {
                    for (; j + width <= dim; j += width)
                    {
                        Vector.Store(Vector.Load(oRow + j) * vInvStd * Vector.Load(wBase + j), oRow + j);
                    }

                    for (; j < dim; j++)
                    {
                        oRow[j] *= invStd * wBase[j];
                    }
                }
                else
                {
                    for (; j + width <= dim; j += width)
                    {
                        Vector.Store(Vector.Load(oRow + j) * vInvStd * (Vector.Load(wBase + j) + vOffset), oRow + j);
                    }

                    for (; j < dim; j++)
                    {
                        oRow[j] *= invStd * (wBase[j] + unitOffset);
                    }
                }
            }
        }

        return output;
    }

    /// <summary>
    /// Row-wise unit-offset LayerNorm (<c>gamma + 1.0</c>, <c>eps = 1e-5</c>).
    /// </summary>
    public static float[] ApplyUnitOffsetLayerNorm(
        ReadOnlySpan<float> x,
        int rows,
        int dim,
        ReadOnlySpan<float> gamma,
        float eps = 1e-5f) =>
        ApplyLayerNorm(x, rows, dim, gamma, unitOffset: 1.0f, eps: eps);

    /// <summary>
    /// Moonshine decoder gated SiLU activation:
    /// first half <c>0..half</c> is <c>val</c>, second half <c>half..2*half</c> is <c>gate</c>,
    /// returning <c>silu(gate) * val</c>.
    /// </summary>
    public static unsafe float[] ApplyDecoderGatedSiLU(ReadOnlySpan<float> up, int rows, int half)
    {
        if (rows <= 0 || half <= 0)
        {
            return Array.Empty<float>();
        }
        int stride = half * 2;
        if (up.Length < (long)rows * stride)
        {
            throw new ArgumentException("Input span is too short for the requested gated SiLU shape.", nameof(up));
        }

        var output = new float[rows * half];

        fixed (float* upBase = up)
        fixed (float* outBase = output)
        {
            for (int r = 0; r < rows; r++)
            {
                float* valPtr = upBase + r * stride;
                float* gatePtr = valPtr + half;
                float* dstPtr = outBase + r * half;
                for (int j = 0; j < half; j++)
                {
                    float g = gatePtr[j];
                    float val = valPtr[j];
                    if (!float.IsFinite(g) || !float.IsFinite(val) || g <= -88.0f)
                    {
                        dstPtr[j] = 0.0f;
                        continue;
                    }
                    float denom = 1.0f + MathF.Exp(-g);
                    dstPtr[j] = (val * g) / denom;
                }
            }
        }

        return output;
    }

    /// <summary>
    /// Exact GELU in place: <c>0.5 * x * (1 + erf(x / sqrt(2)))</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void GeluInPlace(Span<float> x)
    {
        for (int i = 0; i < x.Length; i++)
        {
            float v = x[i];
            if (!float.IsFinite(v))
            {
                x[i] = 0.0f;
                continue;
            }
            x[i] = 0.5f * v * (1.0f + ErfF(v * InvSqrt2));
        }
    }

    /// <summary>
    /// Error function <c>erf(x)</c> in FP32 precision (Maclaurin near zero, Abramowitz &amp; Stegun 7.1.26 otherwise).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ErfF(float x)
    {
        if (x == 0.0f)
        {
            return 0.0f;
        }

        if (float.IsNaN(x))
        {
            return float.NaN;
        }

        double sign = x < 0.0f ? -1.0 : 1.0;
        double ax = Math.Abs((double)x);
        if (ax >= 6.0)
        {
            return (float)sign;
        }

        if (ax < 0.05)
        {
            double x2 = ax * ax;
            return (float)(sign * TwoOverSqrtPi * ax * (1.0 - x2 * (1.0 / 3.0 - x2 * 0.1)));
        }

        double t = 1.0 / (1.0 + 0.3275911 * ax);
        double poly = ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t;
        double y = 1.0 - poly * Math.Exp(-ax * ax);
        return (float)(sign * y);
    }

    /// <summary>
    /// SiLU in place: <c>x / (1 + exp(-x))</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SiluInPlace(Span<float> x)
    {
        for (int i = 0; i < x.Length; i++)
        {
            float v = x[i];
            if (!float.IsFinite(v)) { x[i] = 0.0f; continue; }
            x[i] = v <= -88.0f ? 0.0f : v / (1.0f + MathF.Exp(-v));
        }
    }

    /// <summary>
    /// Numerically stable in-place softmax matching Swift's attention normalization (<c>max(sumExp, 1e-12f)</c>).
    /// </summary>
    public static unsafe void SoftmaxInPlace(Span<float> scores)
    {
        int n = scores.Length;
        if (n == 0)
        {
            return;
        }

        fixed (float* ptr = scores)
        {
            float maxVal = float.NegativeInfinity;
            for (int i = 0; i < n; i++)
            {
                float v = ptr[i];
                if (float.IsFinite(v) && v > maxVal)
                {
                    maxVal = v;
                }
            }

            if (!float.IsFinite(maxVal))
            {
                for (int i = 0; i < n; i++) ptr[i] = 0.0f;
                return;
            }

            float sumExp = 0.0f;
            for (int i = 0; i < n; i++)
            {
                float v = ptr[i];
                float e = float.IsFinite(v) ? MathF.Exp(v - maxVal) : 0.0f;
                ptr[i] = e;
                sumExp += e;
            }

            float invSum = 1.0f / MathF.Max(sumExp, 1e-12f);
            int iScale = 0;
            if (Avx.IsSupported)
            {
                Vector256<float> vInv = Vector256.Create(invSum);
                for (; iScale + 8 <= n; iScale += 8)
                {
                    Avx.Store(ptr + iScale, Avx.Multiply(Avx.LoadVector256(ptr + iScale), vInv));
                }
            }
            for (; iScale < n; iScale++)
            {
                ptr[iScale] *= invSum;
            }
        }
    }

    /// <summary>
    /// Interleaved partial RoPE (<c>rotaryDim = 32</c> of <c>headDim = 40</c>):
    /// pairs <c>(2k, 2k+1)</c> rotated by <c>(cos, sin)</c>, remaining dims <c>32..39</c> unchanged.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ApplyInterleavedRoPE(
        Span<float> vec,
        int offset,
        int rotaryPairs,
        ReadOnlySpan<float> cosRow,
        ReadOnlySpan<float> sinRow)
    {
        if (rotaryPairs <= 0 || offset < 0 || offset + (rotaryPairs << 1) > vec.Length ||
            cosRow.Length < rotaryPairs || sinRow.Length < rotaryPairs) return;
        for (int k = 0; k < rotaryPairs; k++)
        {
            int i0 = offset + (k << 1);
            int i1 = i0 + 1;
            float x0 = vec[i0];
            float x1 = vec[i1];
            float c = cosRow[k];
            float s = sinRow[k];
            vec[i0] = x0 * c - x1 * s;
            vec[i1] = x1 * c + x0 * s;
        }
    }

    /// <summary>
    /// Argmax + exact softmax probability of the winning token (matching Swift's <c>argmaxAndProb</c>).
    /// </summary>
    public static unsafe (int Token, float Prob) ArgmaxAndProb(
        ReadOnlySpan<float> logits,
        int rowOffset,
        int vocabSize,
        EarlybirdWorkspace? workspace = null)
    {
        if (vocabSize <= 0 || rowOffset < 0 || rowOffset > logits.Length - vocabSize)
        {
            return (0, 1.0f);
        }

        _ = workspace;
        int bestIdx = 0;
        float maxVal;
        float sumExp = 0.0f;

        fixed (float* basePtr = logits)
        {
            float* lPtr = basePtr + rowOffset;
            maxVal = float.NegativeInfinity;
            for (int i = 0; i < vocabSize; i++)
            {
                float v = lPtr[i];
                if (float.IsFinite(v) && v > maxVal)
                {
                    maxVal = v;
                    bestIdx = i;
                }
            }

            if (!float.IsFinite(maxVal))
            {
                return (0, 0.0f);
            }

            float s0 = 0.0f, s1 = 0.0f, s2 = 0.0f, s3 = 0.0f;
            int iExp = 0;
            for (; iExp + 3 < vocabSize; iExp += 4)
            {
                float v0 = lPtr[iExp], v1 = lPtr[iExp + 1], v2 = lPtr[iExp + 2], v3 = lPtr[iExp + 3];
                if (float.IsFinite(v0)) s0 += MathF.Exp(v0 - maxVal);
                if (float.IsFinite(v1)) s1 += MathF.Exp(v1 - maxVal);
                if (float.IsFinite(v2)) s2 += MathF.Exp(v2 - maxVal);
                if (float.IsFinite(v3)) s3 += MathF.Exp(v3 - maxVal);
            }

            sumExp = (s0 + s1) + (s2 + s3);
            for (; iExp < vocabSize; iExp++)
            {
                float v = lPtr[iExp];
                if (float.IsFinite(v)) sumExp += MathF.Exp(v - maxVal);
            }
        }

        if (!float.IsFinite(sumExp) || sumExp <= 0.0f)
        {
            return (bestIdx, 0.0f);
        }

        float prob = 1.0f / MathF.Max(sumExp, 1e-12f);
        return (bestIdx, Math.Clamp(prob, 0.0f, 1.0f));
    }

    /// <summary>
    /// Element-wise <c>dst[i] += src[i]</c>.
    /// </summary>
    public static unsafe void AddInPlace(Span<float> dst, ReadOnlySpan<float> src)
    {
        int n = Math.Min(dst.Length, src.Length);
        if (n == 0)
        {
            return;
        }

        fixed (float* dPtr = dst)
        fixed (float* sPtr = src)
        {
            AddInPlacePtr(dPtr, sPtr, n);
        }
    }

    /// <summary>
    /// Element-wise <c>dst[i] = a[i] + b[i]</c>.
    /// </summary>
    public static unsafe void Add(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> dst)
    {
        int n = Math.Min(dst.Length, Math.Min(a.Length, b.Length));
        if (n == 0)
        {
            return;
        }

        fixed (float* aPtr = a)
        fixed (float* bPtr = b)
        fixed (float* dPtr = dst)
        {
            int i = 0;
            int width = Vector<float>.Count;
            for (; i + width <= n; i += width)
            {
                Vector.Store(Vector.Load(aPtr + i) + Vector.Load(bPtr + i), dPtr + i);
            }

            for (; i < n; i++)
            {
                dPtr[i] = aPtr[i] + bPtr[i];
            }
        }
    }

    /// <summary>
    /// Streaming causal Conv1D matching <c>EarlybirdStream.runCausalConv1D</c> and PyTorch
    /// weight layout <c>[outCh, inCh, kernel]</c>.
    /// </summary>
    public static (float[] NextBuf, int NextBufLen, int NextSeen, float[] Output, int OutLen) CausalConv1D(
        EarlybirdPackedMatrix weight,
        float[] bias,
        int inCh,
        int outCh,
        int kernel,
        int stride,
        ReadOnlySpan<float> buf,
        int bufLen,
        int nSeen,
        ReadOnlySpan<float> newData,
        int newLen,
        EarlybirdWorkspace? workspace = null)
    {
        _ = outCh;
        long bufElemsLong = (long)bufLen * inCh;
        long newElemsLong = (long)newLen * inCh;
        long xLenLong = (long)bufLen + newLen;
        if (inCh <= 0 || outCh <= 0 || kernel <= 0 || stride <= 0 || bufLen < 0 || newLen < 0 || nSeen < 0 ||
            bufElemsLong > buf.Length || newElemsLong > newData.Length ||
            xLenLong > int.MaxValue || bufElemsLong + newElemsLong > int.MaxValue ||
            (long)nSeen + newLen > int.MaxValue)
        {
            return (Array.Empty<float>(), 0, Math.Max(0, nSeen), Array.Empty<float>(), 0);
        }
        int total = nSeen + newLen;
        int xLen = (int)xLenLong;
        int bufElems = (int)bufElemsLong;
        int newElems = (int)newElemsLong;
        int xElems = bufElems + newElems;
        float[] x = xElems > 0 ? ArrayPool<float>.Shared.Rent(xElems) : Array.Empty<float>();
        float[]? im2col = null;
        try
        {
            if (bufElems > 0)
            {
                buf.Slice(0, bufElems).CopyTo(x.AsSpan(0, bufElems));
            }

            if (newElems > 0)
            {
                newData.Slice(0, newElems).CopyTo(x.AsSpan(bufElems, newElems));
            }

            int first = total - xLen;
            int i0 = (nSeen + stride - 1) / stride;
            int i1 = total > 0 ? ((total - 1) / stride + 1) : 0;
            if (i1 <= i0)
            {
                float[] held = xElems > 0 ? new float[xElems] : Array.Empty<float>();
                if (xElems > 0)
                {
                    Array.Copy(x, held, xElems);
                }
                return (held, xLen, total, Array.Empty<float>(), 0);
            }

            int outLen = i1 - i0;
            int colWidth = inCh * kernel;
            int im2colElems = outLen * colWidth;
            im2col = ArrayPool<float>.Shared.Rent(im2colElems);
            Array.Clear(im2col, 0, im2colElems);

            BuildCausalIm2Col(x, im2col, inCh, kernel, stride, first, total, i0, outLen, colWidth);

            float[] y = LinearPacked(im2col, outLen, colWidth, weight, bias, workspace);

            int keepGlobal = stride * i1 - (kernel - 1);
            int keepRel = Math.Max(0, keepGlobal - first);
            int nextLen = Math.Max(0, xLen - keepRel);
            float[] nextBuf;
            if (nextLen > 0)
            {
                int nextElems = nextLen * inCh;
                nextBuf = new float[nextElems];
                Array.Copy(x, keepRel * inCh, nextBuf, 0, nextElems);
            }
            else
            {
                nextBuf = Array.Empty<float>();
            }

            return (nextBuf, nextLen, total, y, outLen);
        }
        finally
        {
            if (im2col is not null)
            {
                ArrayPool<float>.Shared.Return(im2col);
            }

            if (xElems > 0)
            {
                ArrayPool<float>.Shared.Return(x);
            }
        }
    }

    private static unsafe void BuildCausalIm2Col(
        float[] x,
        float[] im2col,
        int inCh,
        int kernel,
        int stride,
        int first,
        int total,
        int i0,
        int outLen,
        int colWidth)
    {
        fixed (float* xPtr = x)
        fixed (float* imPtr = im2col)
        {
            for (int m = 0; m < outLen; m++)
            {
                int outGlobal = i0 + m;
                int baseGlobal = stride * outGlobal - (kernel - 1);
                float* dstRow = imPtr + m * colWidth;

                for (int tap = 0; tap < kernel; tap++)
                {
                    int gIdx = baseGlobal + tap;
                    if (gIdx >= first && gIdx < total)
                    {
                        float* xRow = xPtr + (gIdx - first) * inCh;
                        for (int ic = 0; ic < inCh; ic++)
                        {
                            dstRow[ic * kernel + tap] = xRow[ic];
                        }
                    }
                }
            }
        }
    }
}
