#nullable enable
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;

namespace Lightning.Earlybird;

public enum EarlybirdStorageKind
{
    Q4,
    Q8,
    Fp32,
}

/// <summary>
/// Compact quantized weight matrix kept packed in RAM (~17.5 MB total for Earlybird-29M vs ~116 MB FP32).
/// Preserves exact group-128 <c>(float)code * scale + zero</c> dequantization math.
/// </summary>
public sealed class EarlybirdPackedMatrix
{
    public int Rows { get; }
    public int Cols { get; }
    public int GroupSize { get; }
    public EarlybirdStorageKind Storage { get; }
    public byte[]? Quant { get; }
    public float[]? Scales { get; }
    public float[]? Zeros { get; }
    public float[]? Data { get; }

    internal int QRows { get; }
    internal int QN { get; }
    internal int NumGroups { get; }
    internal int TotalCodes { get; }

    public int Count => Rows * Cols;

    public EarlybirdPackedMatrix(
        int rows,
        int cols,
        int groupSize,
        EarlybirdStorageKind storage,
        byte[]? quant,
        float[]? scales,
        float[]? zeros,
        float[]? data)
        : this(
            rows,
            cols,
            groupSize,
            storage,
            quant,
            scales,
            zeros,
            data,
            rows,
            cols,
            groupSize > 0 ? (cols + groupSize - 1) / groupSize : 0,
            rows * cols)
    {
    }

    internal EarlybirdPackedMatrix(
        int rows,
        int cols,
        int groupSize,
        EarlybirdStorageKind storage,
        byte[]? quant,
        float[]? scales,
        float[]? zeros,
        float[]? data,
        int qRows,
        int qN,
        int numGroups,
        int totalCodes)
    {
        Rows = rows;
        Cols = cols;
        GroupSize = groupSize;
        Storage = storage;
        Quant = quant;
        Scales = scales;
        Zeros = zeros;
        Data = data;
        QRows = qRows;
        QN = qN;
        NumGroups = numGroups;
        TotalCodes = totalCodes;
    }

    public static EarlybirdPackedMatrix CreateFp32(int rows, int cols, float[] data) =>
        new(rows, cols, 0, EarlybirdStorageKind.Fp32, null, null, null, data, 0, 0, 0, data.Length);

    public static EarlybirdPackedMatrix CreateQ4(
        int rows,
        int cols,
        byte[] quant,
        float[] scales,
        float[] zeros,
        int qRows,
        int qN,
        int numGroups,
        int groupSize,
        int totalCodes) =>
        new(rows, cols, groupSize, EarlybirdStorageKind.Q4, quant, scales, zeros, null, qRows, qN, numGroups, totalCodes);

    public static EarlybirdPackedMatrix CreateQ8(
        int rows,
        int cols,
        byte[] quant,
        float[] scales,
        float[] zeros,
        int qRows,
        int qN,
        int numGroups,
        int groupSize,
        int totalCodes) =>
        new(rows, cols, groupSize, EarlybirdStorageKind.Q8, quant, scales, zeros, null, qRows, qN, numGroups, totalCodes);

    internal EarlybirdPackedMatrix WithShape(int rows, int cols)
    {
        if (rows == Rows && cols == Cols)
        {
            return this;
        }

        return new EarlybirdPackedMatrix(
            rows,
            cols,
            GroupSize,
            Storage,
            Quant,
            Scales,
            Zeros,
            Data,
            QRows,
            QN,
            NumGroups,
            TotalCodes);
    }

    /// <summary>
    /// Dequantize the full matrix to a newly allocated FP32 array.
    /// </summary>
    public float[] DequantizeAll()
    {
        if (Storage == EarlybirdStorageKind.Fp32)
        {
            if (Data is null || Data.Length == 0)
            {
                return Array.Empty<float>();
            }

            var copy = new float[Data.Length];
            Array.Copy(Data, copy, Data.Length);
            return copy;
        }

        int total = Rows * Cols;
        if (total <= 0)
        {
            return Array.Empty<float>();
        }

        var result = new float[total];
        DequantizeRows(0, Rows, result);
        return result;
    }

    /// <summary>
    /// Exact dequantizer matching Swift's <c>unpackQuantizedGroup128</c> (used when unpacking a quantized vector).
    /// </summary>
    internal float[] UnpackAllCodes()
    {
        if (Storage == EarlybirdStorageKind.Fp32)
        {
            return Data ?? Array.Empty<float>();
        }

        return UnpackQuantizedGroup128(
            Quant ?? Array.Empty<byte>(),
            Scales ?? Array.Empty<float>(),
            Zeros ?? Array.Empty<float>(),
            Storage == EarlybirdStorageKind.Q4 ? 4 : 8,
            QRows,
            QN,
            NumGroups,
            GroupSize,
            TotalCodes);
    }

    /// <summary>
    /// Exact dequantizer matching <c>earlybird.py:_unpack</c> for 4-bit packed nibbles and 8-bit group-128 tensors.
    /// </summary>
    public static float[] UnpackQuantizedGroup128(
        ReadOnlySpan<byte> qBytes,
        ReadOnlySpan<float> scales,
        ReadOnlySpan<float> zeros,
        int bits,
        int rows,
        int n,
        int numGroups,
        int groupSize,
        int totalCodes)
    {
        int count = Math.Min(rows * n, totalCodes);
        if (count <= 0)
        {
            return Array.Empty<float>();
        }

        var result = new float[count];
        if (bits == 4)
        {
            for (int r = 0; r < rows; r++)
            {
                int rowBase = r * n;
                int sRowBase = r * numGroups;
                for (int c = 0; c < n; c++)
                {
                    int idx = rowBase + c;
                    if (idx >= count)
                    {
                        break;
                    }

                    int byteIdx = idx >> 1;
                    if (byteIdx >= qBytes.Length)
                    {
                        break;
                    }

                    byte b = qBytes[byteIdx];
                    int code = (idx & 1) == 0 ? (b & 0x0F) : (b >> 4);
                    int g = c / groupSize;
                    result[idx] = code * scales[sRowBase + g] + zeros[sRowBase + g];
                }
            }
        }
        else
        {
            for (int r = 0; r < rows; r++)
            {
                int rowBase = r * n;
                int sRowBase = r * numGroups;
                for (int c = 0; c < n; c++)
                {
                    int idx = rowBase + c;
                    if (idx >= count || idx >= qBytes.Length)
                    {
                        break;
                    }

                    int g = c / groupSize;
                    result[idx] = qBytes[idx] * scales[sRowBase + g] + zeros[sRowBase + g];
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Dequantize a single row <paramref name="row"/> into <paramref name="dst"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void DequantizeRow(int row, Span<float> dst)
    {
        if ((uint)row >= (uint)Rows)
        {
            return;
        }

        DequantizeRows(row, 1, dst);
    }

    /// <summary>
    /// Dequantize contiguous rows <c>[startRow, startRow + count)</c> into <paramref name="dst"/>.
    /// </summary>
    public unsafe void DequantizeRows(int startRow, int count, Span<float> dst)
    {
        if (count <= 0 || Cols <= 0)
        {
            return;
        }

        if (startRow < 0 || startRow + count > Rows)
        {
            throw new ArgumentOutOfRangeException(nameof(startRow));
        }

        int totalOut = count * Cols;
        if (dst.Length < totalOut)
        {
            throw new ArgumentException($"Destination span must hold at least {totalOut} floats.", nameof(dst));
        }

        switch (Storage)
        {
            case EarlybirdStorageKind.Fp32:
            {
                float[] w = Data ?? throw new InvalidOperationException("FP32 matrix data is null.");
                w.AsSpan(startRow * Cols, totalOut).CopyTo(dst);
                return;
            }

            case EarlybirdStorageKind.Q4:
            {
                byte[] qBytes = Quant ?? throw new InvalidOperationException("Q4 quant buffer is null.");
                float[] scales = Scales ?? throw new InvalidOperationException("Q4 scales buffer is null.");
                float[] zeros = Zeros ?? throw new InvalidOperationException("Q4 zeros buffer is null.");
                int cols = Cols;
                int groupSize = GroupSize;
                int numGroups = NumGroups;
                int qRows = QRows;
                int qN = QN;
                int totalCodes = TotalCodes;

                bool aligned = qRows == Rows
                    && qN == cols
                    && totalCodes >= Rows * cols
                    && (cols & 1) == 0
                    && (groupSize & 1) == 0
                    && groupSize > 0;

                fixed (byte* qPtr = qBytes)
                fixed (float* sPtr = scales)
                fixed (float* zPtr = zeros)
                fixed (float* dstPtr = dst)
                {
                    if (aligned)
                    {
                        int rowByteStride = cols >> 1;
                        for (int localR = 0; localR < count; localR++)
                        {
                            int r = startRow + localR;
                            byte* rowQ = qPtr + r * rowByteStride;
                            float* rowS = sPtr + r * numGroups;
                            float* rowZ = zPtr + r * numGroups;
                            float* outRow = dstPtr + localR * cols;

                            for (int g = 0; g < numGroups; g++)
                            {
                                int cStart = g * groupSize;
                                int cEnd = Math.Min(cols, cStart + groupSize);
                                if (cStart >= cEnd)
                                {
                                    break;
                                }

                                float sc = rowS[g];
                                float zr = rowZ[g];
                                for (int c = cStart; c < cEnd; c += 2)
                                {
                                    byte b = rowQ[c >> 1];
                                    outRow[c] = (b & 0x0F) * sc + zr;
                                    outRow[c + 1] = (b >> 4) * sc + zr;
                                }
                            }
                        }
                    }
                    else
                    {
                        int qLen = qBytes.Length;
                        for (int localR = 0; localR < count; localR++)
                        {
                            int r = startRow + localR;
                            int rowBase = r * cols;
                            float* outRow = dstPtr + localR * cols;

                            for (int c = 0; c < cols; c++)
                            {
                                int idx = rowBase + c;
                                int byteIdx = idx >> 1;
                                if (idx < totalCodes && byteIdx < qLen)
                                {
                                    byte b = qPtr[byteIdx];
                                    int code = (idx & 1) == 0 ? (b & 0x0F) : (b >> 4);
                                    int qr = idx / qN;
                                    int qc = idx % qN;
                                    int sg = qr * numGroups + (qc / groupSize);
                                    outRow[c] = code * sPtr[sg] + zPtr[sg];
                                }
                                else
                                {
                                    outRow[c] = 0.0f;
                                }
                            }
                        }
                    }
                }

                return;
            }

            case EarlybirdStorageKind.Q8:
            {
                byte[] qBytes = Quant ?? throw new InvalidOperationException("Q8 quant buffer is null.");
                float[] scales = Scales ?? throw new InvalidOperationException("Q8 scales buffer is null.");
                float[] zeros = Zeros ?? throw new InvalidOperationException("Q8 zeros buffer is null.");
                int cols = Cols;
                int groupSize = GroupSize;
                int numGroups = NumGroups;
                int qRows = QRows;
                int qN = QN;
                int totalCodes = TotalCodes;

                bool aligned = qRows == Rows
                    && qN == cols
                    && totalCodes >= Rows * cols
                    && groupSize > 0;

                fixed (byte* qPtr = qBytes)
                fixed (float* sPtr = scales)
                fixed (float* zPtr = zeros)
                fixed (float* dstPtr = dst)
                {
                    if (aligned)
                    {
                        for (int localR = 0; localR < count; localR++)
                        {
                            int r = startRow + localR;
                            byte* rowQ = qPtr + r * cols;
                            float* rowS = sPtr + r * numGroups;
                            float* rowZ = zPtr + r * numGroups;
                            float* outRow = dstPtr + localR * cols;

                            for (int g = 0; g < numGroups; g++)
                            {
                                int cStart = g * groupSize;
                                int cEnd = Math.Min(cols, cStart + groupSize);
                                if (cStart >= cEnd)
                                {
                                    break;
                                }

                                float sc = rowS[g];
                                float zr = rowZ[g];
                                for (int c = cStart; c < cEnd; c++)
                                {
                                    outRow[c] = rowQ[c] * sc + zr;
                                }
                            }
                        }
                    }
                    else
                    {
                        int qLen = qBytes.Length;
                        for (int localR = 0; localR < count; localR++)
                        {
                            int r = startRow + localR;
                            int rowBase = r * cols;
                            float* outRow = dstPtr + localR * cols;

                            for (int c = 0; c < cols; c++)
                            {
                                int idx = rowBase + c;
                                if (idx < totalCodes && idx < qLen)
                                {
                                    int qr = idx / qN;
                                    int qc = idx % qN;
                                    int sg = qr * numGroups + (qc / groupSize);
                                    outRow[c] = qPtr[idx] * sPtr[sg] + zPtr[sg];
                                }
                                else
                                {
                                    outRow[c] = 0.0f;
                                }
                            }
                        }
                    }
                }

                return;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Float16BitsToFloat32(ushort bits) =>
        (float)BitConverter.UInt16BitsToHalf(bits);
}

/// <summary>
/// Reusable per-stream scratch workspace eliminating per-step allocations for fused GEMV, tiled GEMM, and softmax.
/// </summary>
public sealed class EarlybirdWorkspace
{
    internal float[] TileBuf = Array.Empty<float>();
    internal float[] XEven = Array.Empty<float>();
    internal float[] XOdd = Array.Empty<float>();
    internal float[] XGroupSum = Array.Empty<float>();
    internal float[] Scores = Array.Empty<float>();
    internal float[] ExpBuf = Array.Empty<float>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureTileCapacity(int count)
    {
        if (TileBuf.Length < count)
        {
            TileBuf = new float[count];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureGemvScratch(int rows, int halfIn, int numGroups)
    {
        int needHalf = rows * halfIn;
        if (XEven.Length < needHalf)
        {
            XEven = new float[needHalf];
        }

        if (XOdd.Length < needHalf)
        {
            XOdd = new float[needHalf];
        }

        int needGroups = rows * numGroups;
        if (XGroupSum.Length < needGroups)
        {
            XGroupSum = new float[needGroups];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureScoresCapacity(int count)
    {
        if (Scores.Length < count)
        {
            Scores = new float[Math.Max(count, 256)];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureExpCapacity(int count)
    {
        if (ExpBuf.Length < count)
        {
            ExpBuf = new float[count];
        }
    }
}

/// <summary>
/// Reader for Earlybird-29M packed group-128 <c>safetensors</c> files.
/// </summary>
public static class SafetensorsLoader
{
    private const string PosEmbTensorName = "model.decoder.pos_emb.weight";
    private const int DefaultHiddenSize = 320;

    private readonly record struct TensorEntry(string Dtype, int[] Shape, long Start, long End);

    /// <summary>
    /// Load packed Q4/Q8 and FP16 (converted to FP32) tensors from <paramref name="safetensorsPath"/>,
    /// slicing <c>model.decoder.pos_emb.weight</c> to at most <paramref name="maxPosEmb"/> rows.
    /// </summary>
    public static Dictionary<string, EarlybirdPackedMatrix> LoadPacked(
        string safetensorsPath,
        int maxPosEmb = 1024)
    {
        ArgumentException.ThrowIfNullOrEmpty(safetensorsPath);

        if (!File.Exists(safetensorsPath))
        {
            throw EarlybirdException.InvalidSafetensors($"file not found: {safetensorsPath}");
        }

        using FileStream fs = new(
            safetensorsPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 65536,
            FileOptions.RandomAccess);

        long fileLen = fs.Length;
        if (fileLen < 8)
        {
            throw EarlybirdException.InvalidSafetensors("file shorter than 8 bytes");
        }

        Span<byte> lenBuf = stackalloc byte[8];
        fs.ReadExactly(lenBuf);
        ulong headerLenU64 = BinaryPrimitives.ReadUInt64LittleEndian(lenBuf);
        if (headerLenU64 == 0 || headerLenU64 > int.MaxValue - 8 || (long)(8 + headerLenU64) > fileLen)
        {
            throw EarlybirdException.InvalidSafetensors($"invalid header length {headerLenU64}");
        }

        int headerLen = (int)headerLenU64;
        long dataBase = 8L + headerLen;
        byte[] headerBytes = ArrayPool<byte>.Shared.Rent(headerLen);
        JsonDocument headerDoc;
        try
        {
            fs.ReadExactly(headerBytes, 0, headerLen);
            headerDoc = JsonDocument.Parse(headerBytes.AsMemory(0, headerLen));
        }
        catch (JsonException ex)
        {
            throw EarlybirdException.InvalidSafetensors($"invalid JSON header: {ex.Message}", ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBytes);
        }

        var entries = new Dictionary<string, TensorEntry>(StringComparer.Ordinal);
        string? ebMetaStr = null;

        using (headerDoc)
        {
            JsonElement root = headerDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw EarlybirdException.InvalidSafetensors("header root is not a JSON object");
            }

            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (string.Equals(prop.Name, "__metadata__", StringComparison.Ordinal))
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object
                        && prop.Value.TryGetProperty("earlybird", out JsonElement ebEl)
                        && ebEl.ValueKind == JsonValueKind.String)
                    {
                        ebMetaStr = ebEl.GetString();
                    }

                    continue;
                }

                JsonElement dict = prop.Value;
                if (dict.ValueKind != JsonValueKind.Object
                    || !dict.TryGetProperty("dtype", out JsonElement dtypeEl)
                    || dtypeEl.ValueKind != JsonValueKind.String
                    || !dict.TryGetProperty("shape", out JsonElement shapeEl)
                    || shapeEl.ValueKind != JsonValueKind.Array
                    || !dict.TryGetProperty("data_offsets", out JsonElement offsetsEl)
                    || offsetsEl.ValueKind != JsonValueKind.Array
                    || offsetsEl.GetArrayLength() != 2
                    || !offsetsEl[0].TryGetInt64(out long relStart)
                    || !offsetsEl[1].TryGetInt64(out long relEnd)
                    || relStart < 0
                    || relEnd < relStart
                    || dataBase + relEnd > fileLen)
                {
                    continue;
                }

                int shapeRank = shapeEl.GetArrayLength();
                var shape = new int[shapeRank];
                bool shapeOk = true;
                for (int i = 0; i < shapeRank; i++)
                {
                    if (!shapeEl[i].TryGetInt32(out shape[i]))
                    {
                        shapeOk = false;
                        break;
                    }
                }

                if (!shapeOk)
                {
                    continue;
                }

                entries[prop.Name] = new TensorEntry(
                    dtypeEl.GetString() ?? string.Empty,
                    shape,
                    dataBase + relStart,
                    dataBase + relEnd);
            }
        }

        if (string.IsNullOrEmpty(ebMetaStr))
        {
            throw EarlybirdException.InvalidSafetensors("missing __metadata__.earlybird");
        }

        JsonDocument metaDoc;
        try
        {
            metaDoc = JsonDocument.Parse(ebMetaStr);
        }
        catch (JsonException ex)
        {
            throw EarlybirdException.InvalidSafetensors($"invalid __metadata__.earlybird JSON: {ex.Message}", ex);
        }

        var result = new Dictionary<string, EarlybirdPackedMatrix>(StringComparer.Ordinal);
        byte[]? f16Scratch = null;

        try
        {
            using (metaDoc)
            {
                if (metaDoc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw EarlybirdException.InvalidSafetensors("__metadata__.earlybird is not a JSON object");
                }

                foreach (JsonProperty prop in metaDoc.RootElement.EnumerateObject())
                {
                    string name = prop.Name;
                    JsonElement m = prop.Value;
                    if (m.ValueKind != JsonValueKind.Object)
                    {
                        throw EarlybirdException.InvalidSafetensors($"metadata entry for {name} is not an object");
                    }

                    int bits = m.TryGetProperty("bits", out JsonElement bitsEl)
                        && bitsEl.ValueKind == JsonValueKind.Number
                        && bitsEl.TryGetInt32(out int parsedBits)
                        ? parsedBits
                        : 16;

                    if (bits == 16)
                    {
                        if (!entries.TryGetValue(name, out TensorEntry entry))
                        {
                            throw EarlybirdException.MissingTensor(name);
                        }

                        int? cap = null;
                        int rowWidth = entry.Shape.Length == 2 && entry.Shape[1] > 0
                            ? entry.Shape[1]
                            : DefaultHiddenSize;
                        if (string.Equals(name, PosEmbTensorName, StringComparison.Ordinal) && maxPosEmb >= 0)
                        {
                            cap = maxPosEmb * rowWidth;
                        }

                        float[] values = ReadFloat16Tensor(fs, entry, cap, ref f16Scratch);
                        (int rows, int cols) = InferMatrixShape(entry.Shape, values.Length);
                        result[name] = EarlybirdPackedMatrix.CreateFp32(rows, cols, values);
                        continue;
                    }

                    if ((bits != 4 && bits != 8)
                        || !entries.TryGetValue(name + ".q", out TensorEntry qEntry)
                        || !entries.TryGetValue(name + ".s", out TensorEntry sEntry)
                        || !entries.TryGetValue(name + ".z", out TensorEntry zEntry)
                        || !m.TryGetProperty("n", out JsonElement nEl)
                        || !nEl.TryGetInt32(out int n)
                        || !m.TryGetProperty("group", out JsonElement groupEl)
                        || !groupEl.TryGetInt32(out int group)
                        || sEntry.Shape.Length != 2)
                    {
                        throw EarlybirdException.MissingTensor(name);
                    }

                    if (n <= 0 || group <= 0)
                    {
                        throw EarlybirdException.InvalidSafetensors($"invalid quantization params for {name} (n={n}, group={group})");
                    }

                    int qRows = sEntry.Shape[0];
                    int numGroups = sEntry.Shape[1];
                    float[] scales = ReadFloat16Tensor(fs, sEntry, null, ref f16Scratch);
                    float[] zeros = ReadFloat16Tensor(fs, zEntry, null, ref f16Scratch);

                    long qByteCountLong = qEntry.End - qEntry.Start;
                    if (qByteCountLong < 0 || qByteCountLong > int.MaxValue)
                    {
                        throw EarlybirdException.InvalidSafetensors($"invalid .q byte length for {name}");
                    }

                    var qBytes = new byte[(int)qByteCountLong];
                    if (qBytes.Length > 0)
                    {
                        fs.Seek(qEntry.Start, SeekOrigin.Begin);
                        fs.ReadExactly(qBytes);
                    }

                    int expectedCodes = m.TryGetProperty("codes", out JsonElement codesEl)
                        && codesEl.ValueKind == JsonValueKind.Number
                        && codesEl.TryGetInt32(out int parsedCodes)
                        ? parsedCodes
                        : qRows * n;

                    result[name] = bits == 4
                        ? EarlybirdPackedMatrix.CreateQ4(qRows, n, qBytes, scales, zeros, qRows, n, numGroups, group, expectedCodes)
                        : EarlybirdPackedMatrix.CreateQ8(qRows, n, qBytes, scales, zeros, qRows, n, numGroups, group, expectedCodes);
                }
            }
        }
        finally
        {
            if (f16Scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(f16Scratch);
            }
        }

        return result;
    }

    private static float[] ReadFloat16Tensor(FileStream fs, TensorEntry entry, int? maxElements, ref byte[]? scratch)
    {
        long byteLen = entry.End - entry.Start;
        if (byteLen <= 0)
        {
            return Array.Empty<float>();
        }

        if (string.Equals(entry.Dtype, "F32", StringComparison.Ordinal))
        {
            long avail32 = byteLen / 4;
            int count32 = maxElements.HasValue ? (int)Math.Min(maxElements.Value, avail32) : (int)avail32;
            if (count32 <= 0)
            {
                return Array.Empty<float>();
            }

            int readBytes32 = count32 * 4;
            EnsureScratch(ref scratch, readBytes32);
            fs.Seek(entry.Start, SeekOrigin.Begin);
            fs.ReadExactly(scratch!, 0, readBytes32);

            var arr32 = new float[count32];
            ReadOnlySpan<byte> span32 = scratch!.AsSpan(0, readBytes32);
            for (int i = 0; i < count32; i++)
            {
                arr32[i] = BinaryPrimitives.ReadSingleLittleEndian(span32.Slice(i * 4, 4));
            }

            return arr32;
        }

        long avail = byteLen / 2;
        int count = maxElements.HasValue ? (int)Math.Min(maxElements.Value, avail) : (int)avail;
        if (count <= 0)
        {
            return Array.Empty<float>();
        }

        int readBytes = count * 2;
        EnsureScratch(ref scratch, readBytes);
        fs.Seek(entry.Start, SeekOrigin.Begin);
        fs.ReadExactly(scratch!, 0, readBytes);

        var arr = new float[count];
        ReadOnlySpan<byte> span = scratch!.AsSpan(0, readBytes);
        for (int i = 0; i < count; i++)
        {
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(i * 2, 2));
            arr[i] = (float)BitConverter.UInt16BitsToHalf(bits);
        }

        return arr;
    }

    private static void EnsureScratch(ref byte[]? scratch, int needed)
    {
        if (scratch is not null && scratch.Length >= needed)
        {
            return;
        }

        if (scratch is not null)
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }

        scratch = ArrayPool<byte>.Shared.Rent(needed);
    }

    private static (int Rows, int Cols) InferMatrixShape(int[] shape, int actualLength)
    {
        if (actualLength == 0)
        {
            return (0, 0);
        }

        if (shape.Length == 0)
        {
            return (1, actualLength);
        }

        if (shape.Length == 1)
        {
            return (1, actualLength);
        }

        if (shape.Length == 2 && shape[1] > 0 && actualLength % shape[1] == 0)
        {
            return (actualLength / shape[1], shape[1]);
        }

        int d0 = shape[0] > 0 ? shape[0] : 1;
        return actualLength % d0 == 0 ? (d0, actualLength / d0) : (1, actualLength);
    }
}

public static partial class EarlybirdMath
{
    private const int ParallelOutDimThreshold = 4096;
    private const long ParallelWorkThreshold = 2_000_000;
    private const int Q4RowBlock = 256;
    private const int Q8RowBlock = 128;
    private const int TileRowsMax = 64;

    /// <summary>
    /// Dense FP32 linear projection <c>Y = X @ W^T (+ bias)</c> where <c>X</c> is <c>[rows, inDim]</c>
    /// and <c>W</c> is <c>[outDim, inDim]</c>.
    /// </summary>
    public static float[] Linear(
        float[] x,
        int rows,
        int inDim,
        float[] weight,
        int outDim,
        float[]? bias = null)
    {
        if (rows <= 0 || inDim <= 0 || outDim <= 0)
        {
            return Array.Empty<float>();
        }

        var output = new float[rows * outDim];
        bool useParallel = outDim >= ParallelOutDimThreshold
            || (long)rows * outDim * inDim >= ParallelWorkThreshold;

        if (useParallel)
        {
            int numBlocks = (outDim + Q8RowBlock - 1) / Q8RowBlock;
            Parallel.For(0, numBlocks, blockIdx =>
            {
                int rStart = blockIdx * Q8RowBlock;
                int rEnd = Math.Min(outDim, rStart + Q8RowBlock);
                ComputeDenseBlock(x, weight, output, rows, inDim, outDim, rStart, rEnd);
            });
        }
        else
        {
            ComputeDenseBlock(x, weight, output, rows, inDim, outDim, 0, outDim);
        }

        if (bias is not null)
        {
            AddBiasInPlace(output, rows, outDim, bias);
        }

        return output;
    }

    private static unsafe void ComputeDenseBlock(
        float[] x,
        float[] weight,
        float[] output,
        int rows,
        int inDim,
        int outDim,
        int rStart,
        int rEnd)
    {
        fixed (float* xPtr = x)
        fixed (float* wPtr = weight)
        fixed (float* oPtr = output)
        {
            for (int m = 0; m < rows; m++)
            {
                float* xRow = xPtr + m * inDim;
                float* oRow = oPtr + m * outDim;
                int r = rStart;
                for (; r + 3 < rEnd; r += 4)
                {
                    oRow[r] = DotPtr(xRow, wPtr + (long)r * inDim, inDim);
                    oRow[r + 1] = DotPtr(xRow, wPtr + (long)(r + 1) * inDim, inDim);
                    oRow[r + 2] = DotPtr(xRow, wPtr + (long)(r + 2) * inDim, inDim);
                    oRow[r + 3] = DotPtr(xRow, wPtr + (long)(r + 3) * inDim, inDim);
                }

                for (; r < rEnd; r++)
                {
                    oRow[r] = DotPtr(xRow, wPtr + (long)r * inDim, inDim);
                }
            }
        }
    }

    /// <summary>
    /// Packed-weight linear projection <c>Y = X @ W^T (+ bias)</c>:
    /// <list type="bullet">
    /// <item><c>rows &lt;= 4</c> (aligned): fused SIMD group-128 Q4/Q8 GEMV (zero full-matrix unpack).</item>
    /// <item><c>rows &gt; 4</c> or unaligned: 64-row tiled dequantization GEMM with reusable scratch buffer.</item>
    /// </list>
    /// Uses <see cref="Parallel.For"/> for large output dimensions (e.g. 19,007-token tied LM head) or large batches.
    /// </summary>
    public static float[] LinearPacked(
        float[] x,
        int rows,
        int inDim,
        EarlybirdPackedMatrix weight,
        float[]? bias = null,
        EarlybirdWorkspace? workspace = null)
    {
        ArgumentNullException.ThrowIfNull(x);
        ArgumentNullException.ThrowIfNull(weight);

        int outDim = weight.Rows;
        if (rows <= 0 || inDim <= 0 || outDim <= 0)
        {
            return Array.Empty<float>();
        }

        switch (weight.Storage)
        {
            case EarlybirdStorageKind.Fp32:
                return Linear(x, rows, inDim, weight.Data!, outDim, bias);

            case EarlybirdStorageKind.Q4:
            {
                bool canFused = rows <= 4
                    && weight.QRows == outDim
                    && weight.QN == inDim
                    && weight.TotalCodes >= (long)outDim * inDim
                    && (inDim & 1) == 0
                    && (weight.GroupSize & 1) == 0
                    && weight.GroupSize > 0;

                if (canFused)
                {
                    return FusedQ4Gemv(
                        x,
                        rows,
                        inDim,
                        outDim,
                        weight.Quant!,
                        weight.Scales!,
                        weight.Zeros!,
                        weight.NumGroups,
                        weight.GroupSize,
                        bias,
                        workspace);
                }

                return TiledPackedGemm(x, rows, inDim, weight, bias, workspace);
            }

            case EarlybirdStorageKind.Q8:
            {
                bool canFused = rows <= 4
                    && weight.QRows == outDim
                    && weight.QN == inDim
                    && weight.TotalCodes >= (long)outDim * inDim
                    && weight.GroupSize > 0;

                if (canFused)
                {
                    return FusedQ8Gemv(
                        x,
                        rows,
                        inDim,
                        outDim,
                        weight.Quant!,
                        weight.Scales!,
                        weight.Zeros!,
                        weight.NumGroups,
                        weight.GroupSize,
                        bias,
                        workspace);
                }

                return TiledPackedGemm(x, rows, inDim, weight, bias, workspace);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(weight), "Unknown EarlybirdStorageKind.");
        }
    }

    private static float[] FusedQ4Gemv(
        float[] x,
        int rows,
        int inDim,
        int outDim,
        byte[] qBytes,
        float[] scales,
        float[] zeros,
        int numGroups,
        int groupSize,
        float[]? bias,
        EarlybirdWorkspace? workspace)
    {
        int halfIn = inDim >> 1;
        EarlybirdWorkspace ws = workspace ?? new EarlybirdWorkspace();
        ws.EnsureGemvScratch(rows, halfIn, numGroups);

        float[] xEven = ws.XEven;
        float[] xOdd = ws.XOdd;
        float[] xGroupSum = ws.XGroupSum;

        PrepareQ4Input(x, xEven, xOdd, xGroupSum, rows, inDim, halfIn, numGroups, groupSize);

        var output = new float[rows * outDim];
        bool useParallel = outDim >= ParallelOutDimThreshold
            || (long)rows * outDim * inDim >= ParallelWorkThreshold;

        if (useParallel)
        {
            int numBlocks = (outDim + Q4RowBlock - 1) / Q4RowBlock;
            Parallel.For(0, numBlocks, blockIdx =>
            {
                int rStart = blockIdx * Q4RowBlock;
                int rEnd = Math.Min(outDim, rStart + Q4RowBlock);
                ComputeQ4Block(qBytes, scales, zeros, xEven, xOdd, xGroupSum, output, rows, inDim, halfIn, outDim, numGroups, groupSize, rStart, rEnd);
            });
        }
        else
        {
            ComputeQ4Block(qBytes, scales, zeros, xEven, xOdd, xGroupSum, output, rows, inDim, halfIn, outDim, numGroups, groupSize, 0, outDim);
        }

        if (bias is not null)
        {
            AddBiasInPlace(output, rows, outDim, bias);
        }

        return output;
    }

    private static unsafe void PrepareQ4Input(
        float[] x,
        float[] xEven,
        float[] xOdd,
        float[] xGroupSum,
        int rows,
        int inDim,
        int halfIn,
        int numGroups,
        int groupSize)
    {
        fixed (float* xPtr = x)
        fixed (float* xePtr = xEven)
        fixed (float* xoPtr = xOdd)
        fixed (float* xgPtr = xGroupSum)
        {
            for (int m = 0; m < rows; m++)
            {
                float* xRow = xPtr + m * inDim;
                float* xeRow = xePtr + m * halfIn;
                float* xoRow = xoPtr + m * halfIn;
                for (int k = 0; k < halfIn; k++)
                {
                    xeRow[k] = xRow[k << 1];
                    xoRow[k] = xRow[(k << 1) + 1];
                }

                float* xgRow = xgPtr + m * numGroups;
                for (int g = 0; g < numGroups; g++)
                {
                    int cStart = g * groupSize;
                    int cEnd = Math.Min(inDim, cStart + groupSize);
                    xgRow[g] = cEnd > cStart ? SumPtr(xRow + cStart, cEnd - cStart) : 0.0f;
                }
            }
        }
    }

    private static unsafe void ComputeQ4Block(
        byte[] qBytes,
        float[] scales,
        float[] zeros,
        float[] xEven,
        float[] xOdd,
        float[] xGroupSum,
        float[] output,
        int rows,
        int inDim,
        int halfIn,
        int outDim,
        int numGroups,
        int groupSize,
        int rStart,
        int rEnd)
    {
        const int ByteChunk = 64; // 64 bytes = 128 Q4 weights (one full group-128)
        float* loBuf = stackalloc float[ByteChunk];
        float* hiBuf = stackalloc float[ByteChunk];

        fixed (byte* qPtr = qBytes)
        fixed (float* sPtr = scales)
        fixed (float* zPtr = zeros)
        fixed (float* xePtr = xEven)
        fixed (float* xoPtr = xOdd)
        fixed (float* xgPtr = xGroupSum)
        fixed (float* oPtr = output)
        {
            if (rows == 1)
            {
                for (int r = rStart; r < rEnd; r++)
                {
                    byte* rowQ = qPtr + (long)r * halfIn;
                    float* rowS = sPtr + (long)r * numGroups;
                    float* rowZ = zPtr + (long)r * numGroups;
                    float total = 0.0f;

                    for (int g = 0; g < numGroups; g++)
                    {
                        int cStart = g * groupSize;
                        int cEnd = Math.Min(inDim, cStart + groupSize);
                        int bStart = cStart >> 1;
                        int bEnd = cEnd >> 1;
                        float groupDot = 0.0f;

                        int b = bStart;
                        while (b < bEnd)
                        {
                            int chunk = Math.Min(ByteChunk, bEnd - b);
                            byte* src = rowQ + b;
                            for (int i = 0; i < chunk; i++)
                            {
                                byte packed = src[i];
                                loBuf[i] = packed & 0x0F;
                                hiBuf[i] = packed >> 4;
                            }

                            groupDot += DotPtr(loBuf, xePtr + b, chunk) + DotPtr(hiBuf, xoPtr + b, chunk);
                            b += chunk;
                        }

                        total += groupDot * rowS[g] + rowZ[g] * xgPtr[g];
                    }

                    oPtr[r] = total;
                }
            }
            else
            {
                float* xe1 = xePtr + halfIn;
                float* xo1 = xoPtr + halfIn;
                float* xe2 = rows >= 3 ? xePtr + 2 * halfIn : null;
                float* xo2 = rows >= 3 ? xoPtr + 2 * halfIn : null;
                float* xe3 = rows == 4 ? xePtr + 3 * halfIn : null;
                float* xo3 = rows == 4 ? xoPtr + 3 * halfIn : null;

                for (int r = rStart; r < rEnd; r++)
                {
                    byte* rowQ = qPtr + (long)r * halfIn;
                    float* rowS = sPtr + (long)r * numGroups;
                    float* rowZ = zPtr + (long)r * numGroups;
                    float t0 = 0.0f, t1 = 0.0f, t2 = 0.0f, t3 = 0.0f;

                    for (int g = 0; g < numGroups; g++)
                    {
                        int cStart = g * groupSize;
                        int cEnd = Math.Min(inDim, cStart + groupSize);
                        int bStart = cStart >> 1;
                        int bEnd = cEnd >> 1;
                        float d0 = 0.0f, d1 = 0.0f, d2 = 0.0f, d3 = 0.0f;

                        int b = bStart;
                        while (b < bEnd)
                        {
                            int chunk = Math.Min(ByteChunk, bEnd - b);
                            byte* src = rowQ + b;
                            for (int i = 0; i < chunk; i++)
                            {
                                byte packed = src[i];
                                loBuf[i] = packed & 0x0F;
                                hiBuf[i] = packed >> 4;
                            }

                            d0 += DotPtr(loBuf, xePtr + b, chunk) + DotPtr(hiBuf, xoPtr + b, chunk);
                            d1 += DotPtr(loBuf, xe1 + b, chunk) + DotPtr(hiBuf, xo1 + b, chunk);
                            if (rows >= 3)
                            {
                                d2 += DotPtr(loBuf, xe2 + b, chunk) + DotPtr(hiBuf, xo2 + b, chunk);
                            }

                            if (rows == 4)
                            {
                                d3 += DotPtr(loBuf, xe3 + b, chunk) + DotPtr(hiBuf, xo3 + b, chunk);
                            }

                            b += chunk;
                        }

                        float sc = rowS[g];
                        float zr = rowZ[g];
                        t0 += d0 * sc + zr * xgPtr[g];
                        t1 += d1 * sc + zr * xgPtr[numGroups + g];
                        if (rows >= 3)
                        {
                            t2 += d2 * sc + zr * xgPtr[2 * numGroups + g];
                        }

                        if (rows == 4)
                        {
                            t3 += d3 * sc + zr * xgPtr[3 * numGroups + g];
                        }
                    }

                    oPtr[r] = t0;
                    oPtr[outDim + r] = t1;
                    if (rows >= 3)
                    {
                        oPtr[2 * outDim + r] = t2;
                    }

                    if (rows == 4)
                    {
                        oPtr[3 * outDim + r] = t3;
                    }
                }
            }
        }
    }

    private static float[] FusedQ8Gemv(
        float[] x,
        int rows,
        int inDim,
        int outDim,
        byte[] qBytes,
        float[] scales,
        float[] zeros,
        int numGroups,
        int groupSize,
        float[]? bias,
        EarlybirdWorkspace? workspace)
    {
        EarlybirdWorkspace ws = workspace ?? new EarlybirdWorkspace();
        ws.EnsureGemvScratch(rows, 0, numGroups);
        float[] xGroupSum = ws.XGroupSum;

        PrepareGroupSums(x, xGroupSum, rows, inDim, numGroups, groupSize);

        var output = new float[rows * outDim];
        bool useParallel = outDim >= ParallelOutDimThreshold
            || (long)rows * outDim * inDim >= ParallelWorkThreshold;

        if (useParallel)
        {
            int numBlocks = (outDim + Q8RowBlock - 1) / Q8RowBlock;
            Parallel.For(0, numBlocks, blockIdx =>
            {
                int rStart = blockIdx * Q8RowBlock;
                int rEnd = Math.Min(outDim, rStart + Q8RowBlock);
                ComputeQ8Block(x, qBytes, scales, zeros, xGroupSum, output, rows, inDim, outDim, numGroups, groupSize, rStart, rEnd);
            });
        }
        else
        {
            ComputeQ8Block(x, qBytes, scales, zeros, xGroupSum, output, rows, inDim, outDim, numGroups, groupSize, 0, outDim);
        }

        if (bias is not null)
        {
            AddBiasInPlace(output, rows, outDim, bias);
        }

        return output;
    }

    private static unsafe void PrepareGroupSums(
        float[] x,
        float[] xGroupSum,
        int rows,
        int inDim,
        int numGroups,
        int groupSize)
    {
        fixed (float* xPtr = x)
        fixed (float* xgPtr = xGroupSum)
        {
            for (int m = 0; m < rows; m++)
            {
                float* xRow = xPtr + m * inDim;
                float* xgRow = xgPtr + m * numGroups;
                for (int g = 0; g < numGroups; g++)
                {
                    int cStart = g * groupSize;
                    int cEnd = Math.Min(inDim, cStart + groupSize);
                    xgRow[g] = cEnd > cStart ? SumPtr(xRow + cStart, cEnd - cStart) : 0.0f;
                }
            }
        }
    }

    private static unsafe void ComputeQ8Block(
        float[] x,
        byte[] qBytes,
        float[] scales,
        float[] zeros,
        float[] xGroupSum,
        float[] output,
        int rows,
        int inDim,
        int outDim,
        int numGroups,
        int groupSize,
        int rStart,
        int rEnd)
    {
        const int ElemChunk = 128;
        float* wBuf = stackalloc float[ElemChunk];

        fixed (float* xPtr = x)
        fixed (byte* qPtr = qBytes)
        fixed (float* sPtr = scales)
        fixed (float* zPtr = zeros)
        fixed (float* xgPtr = xGroupSum)
        fixed (float* oPtr = output)
        {
            for (int r = rStart; r < rEnd; r++)
            {
                byte* rowQ = qPtr + (long)r * inDim;
                float* rowS = sPtr + (long)r * numGroups;
                float* rowZ = zPtr + (long)r * numGroups;
                float t0 = 0.0f, t1 = 0.0f, t2 = 0.0f, t3 = 0.0f;

                for (int g = 0; g < numGroups; g++)
                {
                    int cStart = g * groupSize;
                    int cEnd = Math.Min(inDim, cStart + groupSize);
                    float d0 = 0.0f, d1 = 0.0f, d2 = 0.0f, d3 = 0.0f;

                    int c = cStart;
                    while (c < cEnd)
                    {
                        int chunk = Math.Min(ElemChunk, cEnd - c);
                        byte* src = rowQ + c;
                        for (int i = 0; i < chunk; i++)
                        {
                            wBuf[i] = src[i];
                        }

                        d0 += DotPtr(wBuf, xPtr + c, chunk);
                        if (rows >= 2)
                        {
                            d1 += DotPtr(wBuf, xPtr + inDim + c, chunk);
                        }

                        if (rows >= 3)
                        {
                            d2 += DotPtr(wBuf, xPtr + 2 * inDim + c, chunk);
                        }

                        if (rows == 4)
                        {
                            d3 += DotPtr(wBuf, xPtr + 3 * inDim + c, chunk);
                        }

                        c += chunk;
                    }

                    float sc = rowS[g];
                    float zr = rowZ[g];
                    t0 += d0 * sc + zr * xgPtr[g];
                    if (rows >= 2)
                    {
                        t1 += d1 * sc + zr * xgPtr[numGroups + g];
                    }

                    if (rows >= 3)
                    {
                        t2 += d2 * sc + zr * xgPtr[2 * numGroups + g];
                    }

                    if (rows == 4)
                    {
                        t3 += d3 * sc + zr * xgPtr[3 * numGroups + g];
                    }
                }

                oPtr[r] = t0;
                if (rows >= 2)
                {
                    oPtr[outDim + r] = t1;
                }

                if (rows >= 3)
                {
                    oPtr[2 * outDim + r] = t2;
                }

                if (rows == 4)
                {
                    oPtr[3 * outDim + r] = t3;
                }
            }
        }
    }

    private static float[] TiledPackedGemm(
        float[] x,
        int rows,
        int inDim,
        EarlybirdPackedMatrix weight,
        float[]? bias,
        EarlybirdWorkspace? workspace)
    {
        int outDim = weight.Rows;
        int tileRows = Math.Min(TileRowsMax, outDim);
        int tileElems = tileRows * inDim;
        int numTiles = (outDim + tileRows - 1) / tileRows;

        var output = new float[rows * outDim];
        bool useParallel = numTiles > 1
            && (outDim >= ParallelOutDimThreshold || (long)rows * outDim * inDim >= ParallelWorkThreshold);

        if (useParallel)
        {
            Parallel.For(
                0,
                numTiles,
                () => ArrayPool<float>.Shared.Rent(tileElems),
                (tileIdx, _, localTile) =>
                {
                    int r0 = tileIdx * tileRows;
                    int chunkR = Math.Min(tileRows, outDim - r0);
                    weight.DequantizeRows(r0, chunkR, localTile.AsSpan(0, chunkR * inDim));
                    MultiplyTile(x, localTile, output, rows, inDim, outDim, r0, chunkR);
                    return localTile;
                },
                localTile => ArrayPool<float>.Shared.Return(localTile));
        }
        else
        {
            EarlybirdWorkspace ws = workspace ?? new EarlybirdWorkspace();
            ws.EnsureTileCapacity(tileElems);
            float[] tileBuf = ws.TileBuf;

            for (int r0 = 0; r0 < outDim; r0 += tileRows)
            {
                int chunkR = Math.Min(tileRows, outDim - r0);
                weight.DequantizeRows(r0, chunkR, tileBuf.AsSpan(0, chunkR * inDim));
                MultiplyTile(x, tileBuf, output, rows, inDim, outDim, r0, chunkR);
            }
        }

        if (bias is not null)
        {
            AddBiasInPlace(output, rows, outDim, bias);
        }

        return output;
    }

    private static unsafe void MultiplyTile(
        float[] x,
        float[] tileBuf,
        float[] output,
        int rows,
        int inDim,
        int outDim,
        int r0,
        int chunkR)
    {
        fixed (float* xPtr = x)
        fixed (float* tPtr = tileBuf)
        fixed (float* oPtr = output)
        {
            for (int m = 0; m < rows; m++)
            {
                float* xRow = xPtr + (long)m * inDim;
                float* oRow = oPtr + (long)m * outDim + r0;
                int tr = 0;
                for (; tr + 3 < chunkR; tr += 4)
                {
                    oRow[tr] = DotPtr(xRow, tPtr + (long)tr * inDim, inDim);
                    oRow[tr + 1] = DotPtr(xRow, tPtr + (long)(tr + 1) * inDim, inDim);
                    oRow[tr + 2] = DotPtr(xRow, tPtr + (long)(tr + 2) * inDim, inDim);
                    oRow[tr + 3] = DotPtr(xRow, tPtr + (long)(tr + 3) * inDim, inDim);
                }

                for (; tr < chunkR; tr++)
                {
                    oRow[tr] = DotPtr(xRow, tPtr + (long)tr * inDim, inDim);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe float DotPtr(float* a, float* b, int length)
    {
        int i = 0;
        if (Fma.IsSupported && Avx.IsSupported)
        {
            Vector256<float> acc0 = Vector256<float>.Zero;
            Vector256<float> acc1 = Vector256<float>.Zero;
            for (; i + 16 <= length; i += 16)
            {
                acc0 = Fma.MultiplyAdd(Avx.LoadVector256(a + i), Avx.LoadVector256(b + i), acc0);
                acc1 = Fma.MultiplyAdd(Avx.LoadVector256(a + i + 8), Avx.LoadVector256(b + i + 8), acc1);
            }

            if (i + 8 <= length)
            {
                acc0 = Fma.MultiplyAdd(Avx.LoadVector256(a + i), Avx.LoadVector256(b + i), acc0);
                i += 8;
            }

            float sumFma = Vector256.Sum(acc0 + acc1);
            for (; i < length; i++)
            {
                sumFma += a[i] * b[i];
            }

            return sumFma;
        }

        int width = Vector<float>.Count;
        Vector<float> vAcc0 = Vector<float>.Zero;
        Vector<float> vAcc1 = Vector<float>.Zero;
        int stride2 = width * 2;
        for (; i + stride2 <= length; i += stride2)
        {
            vAcc0 += Vector.Load(a + i) * Vector.Load(b + i);
            vAcc1 += Vector.Load(a + i + width) * Vector.Load(b + i + width);
        }

        if (i + width <= length)
        {
            vAcc0 += Vector.Load(a + i) * Vector.Load(b + i);
            i += width;
        }

        float sum = Vector.Sum(vAcc0 + vAcc1);
        for (; i < length; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe float SumPtr(float* a, int length)
    {
        int i = 0;
        int width = Vector<float>.Count;
        Vector<float> acc = Vector<float>.Zero;
        for (; i + width <= length; i += width)
        {
            acc += Vector.Load(a + i);
        }

        float sum = Vector.Sum(acc);
        for (; i < length; i++)
        {
            sum += a[i];
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe void AddInPlacePtr(float* dst, float* src, int length)
    {
        int i = 0;
        int width = Vector<float>.Count;
        for (; i + width <= length; i += width)
        {
            Vector.Store(Vector.Load(dst + i) + Vector.Load(src + i), dst + i);
        }

        for (; i < length; i++)
        {
            dst[i] += src[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe void AxpyInPlacePtr(float* y, float alpha, float* x, int length)
    {
        int i = 0;
        if (Fma.IsSupported && Avx.IsSupported)
        {
            Vector256<float> va = Vector256.Create(alpha);
            for (; i + 8 <= length; i += 8)
            {
                Vector256<float> res = Fma.MultiplyAdd(va, Avx.LoadVector256(x + i), Avx.LoadVector256(y + i));
                Avx.Store(y + i, res);
            }

            for (; i < length; i++)
            {
                y[i] += alpha * x[i];
            }

            return;
        }

        int width = Vector<float>.Count;
        var vAlpha = new Vector<float>(alpha);
        for (; i + width <= length; i += width)
        {
            Vector.Store(Vector.Load(y + i) + vAlpha * Vector.Load(x + i), y + i);
        }

        for (; i < length; i++)
        {
            y[i] += alpha * x[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void AddBiasInPlace(float[] output, int rows, int outDim, float[] bias)
    {
        fixed (float* oPtr = output)
        fixed (float* bPtr = bias)
        {
            for (int r = 0; r < rows; r++)
            {
                AddInPlacePtr(oPtr + (long)r * outDim, bPtr, outDim);
            }
        }
    }
}
