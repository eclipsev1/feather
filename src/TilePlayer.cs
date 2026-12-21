using System;
using System.Collections.Generic;

namespace Lightning;

/// <summary>
/// Pure 2048 move logic and a small expectimax planner. Boards are row-major:
/// index y * 4 + x, values are tile values (0 means empty) at the public edge,
/// and packed boards store log2(tile value) in sixteen nibbles internally.
/// </summary>
internal static class TilePlayer
{
    internal const int Up = 0;
    internal const int Right = 1;
    internal const int Down = 2;
    internal const int Left = 3;

    const int Rows = 1 << 16;
    static readonly ushort[] LeftRows = new ushort[Rows];
    static readonly ushort[] RightRows = new ushort[Rows];
    static readonly ushort[] LeftScores = new ushort[Rows];
    static readonly ushort[] RightScores = new ushort[Rows];
    static readonly float[] HeuristicRows = new float[Rows];
    static readonly float[] Pow35 = new float[16];
    static readonly float[] Pow4 = new float[16];

    static TilePlayer()
    {
        for (int rank = 0; rank < 16; rank++)
        {
            Pow35[rank] = (float)Math.Pow(rank, 3.5);
            Pow4[rank] = (float)Math.Pow(rank, 4.0);
        }
        for (int row = 0; row < Rows; row++)
        {
            LeftRows[row] = MoveRow((ushort)row, false, out int leftScore);
            RightRows[row] = MoveRow((ushort)row, true, out int rightScore);
            LeftScores[row] = (ushort)Math.Min(ushort.MaxValue, leftScore);
            RightScores[row] = (ushort)Math.Min(ushort.MaxValue, rightScore);
            HeuristicRows[row] = ScoreRow((ushort)row);
        }
    }

    internal static ulong Pack(int[] values)
    {
        if (values == null || values.Length != 16) throw new ArgumentException("board must contain 16 cells", nameof(values));
        ulong packed = 0;
        for (int i = 0; i < 16; i++)
        {
            int value = values[i];
            if (value == 0) continue;
            if (value < 2 || (value & (value - 1)) != 0) throw new ArgumentException("tile values must be powers of two", nameof(values));
            int exponent = 0;
            for (int v = value; v > 1; v >>= 1) exponent++;
            // The workflow terminates at 2048. Exponent 14 still permits one represented merge
            // to exponent 15; rejecting higher inputs avoids silent nibble overflow.
            if (exponent > 14) throw new ArgumentException("tile is above the supported 16384 input limit", nameof(values));
            packed |= (ulong)exponent << (i * 4);
        }
        return packed;
    }

    internal static int[] Unpack(ulong packed)
    {
        int[] values = new int[16];
        for (int i = 0; i < 16; i++)
        {
            int exponent = (int)((packed >> (i * 4)) & 0xf);
            values[i] = exponent == 0 ? 0 : 1 << exponent;
        }
        return values;
    }

    internal static bool TryMove(ulong board, int direction, out ulong moved, out int gained)
    {
        ulong work;
        switch (direction)
        {
            case Left:
                moved = ApplyRows(board, LeftRows, LeftScores, out gained);
                return moved != board;
            case Right:
                moved = ApplyRows(board, RightRows, RightScores, out gained);
                return moved != board;
            case Up:
                work = Transpose(board);
                work = ApplyRows(work, LeftRows, LeftScores, out gained);
                moved = Transpose(work);
                return moved != board;
            case Down:
                work = Transpose(board);
                work = ApplyRows(work, RightRows, RightScores, out gained);
                moved = Transpose(work);
                return moved != board;
            default:
                throw new ArgumentOutOfRangeException(nameof(direction));
        }
    }

    internal static int LegalMoveMask(ulong board)
    {
        int mask = 0;
        for (int direction = 0; direction < 4; direction++)
        {
            if (TryMove(board, direction, out _, out _)) mask |= 1 << direction;
        }
        return mask;
    }

    internal static bool HasLegalMoveValues(int[] values)
    {
        return LegalMoveMask(Pack(values)) != 0;
    }

    internal static int MaxTile(int[] values)
    {
        int max = 0;
        for (int i = 0; i < values.Length; i++) max = Math.Max(max, values[i]);
        return max;
    }

    /// <summary>
    /// Reference move implementation used both for verification and as a cross-check
    /// for the packed planner. It returns the board after movement but before the random spawn.
    /// </summary>
    internal static bool TryMoveValues(int[] before, int direction, int[] after, out int gained, out bool[] merged)
    {
        if (before == null || before.Length != 16) throw new ArgumentException("board must contain 16 cells", nameof(before));
        if (after == null || after.Length != 16) throw new ArgumentException("board must contain 16 cells", nameof(after));
        if (direction is < Up or > Left) throw new ArgumentOutOfRangeException(nameof(direction));

        Array.Clear(after, 0, after.Length);
        gained = 0;
        merged = new bool[16];

        for (int line = 0; line < 4; line++)
        {
            int[] positions = LinePositions(line, direction);
            int[] tiles = new int[4];
            int count = 0;
            for (int i = 0; i < 4; i++)
            {
                int value = before[positions[i]];
                if (value != 0) tiles[count++] = value;
            }

            int write = 0;
            for (int read = 0; read < count; read++)
            {
                int value = tiles[read];
                if (read + 1 < count && tiles[read + 1] == value)
                {
                    value *= 2;
                    gained += value;
                    merged[positions[write]] = true;
                    read++;
                }
                after[positions[write++]] = value;
            }
        }

        for (int i = 0; i < 16; i++)
        {
            if (after[i] != before[i]) return true;
        }
        return false;
    }

    internal static int ChooseMove(int[] values, bool fast, out int nodes)
    {
        return ChooseMove(Pack(values), fast, out nodes);
    }

    internal static int ChooseMove(ulong board, bool fast, out int nodes)
    {
        int empty = CountEmpty(board);
        int depth = fast ? (empty <= 5 ? 3 : 2) : (empty <= 4 ? 4 : 3);
        var state = new SearchState(depth, fast ? 45000 : 180000);
        int bestDirection = -1;
        double bestValue = double.NegativeInfinity;

        for (int direction = 0; direction < 4; direction++)
        {
            if (!TryMove(board, direction, out ulong moved, out _)) continue;
            double value = ChanceValue(moved, depth - 1, state);
            if (value > bestValue)
            {
                bestValue = value;
                bestDirection = direction;
            }
        }

        nodes = state.Nodes;
        return bestDirection;
    }

    static double PlayerValue(ulong board, int depthRemaining, SearchState state)
    {
        if (depthRemaining <= 0) return Evaluate(board);
        if (state.Nodes >= state.NodeBudget) return Evaluate(board);

        Dictionary<ulong, double> cache = state.Cache[depthRemaining];
        if (cache.TryGetValue(board, out double cached)) return cached;

        state.Nodes++;
        double best = double.NegativeInfinity;
        bool legal = false;
        for (int direction = 0; direction < 4; direction++)
        {
            if (!TryMove(board, direction, out ulong moved, out _)) continue;
            legal = true;
            double value = ChanceValue(moved, depthRemaining - 1, state);
            if (value > best) best = value;
        }

        if (!legal) best = -200000.0 + Evaluate(board) * 0.001;
        cache[board] = best;
        return best;
    }

    static double ChanceValue(ulong beforeSpawn, int depthRemaining, SearchState state)
    {
        if (state.Nodes >= state.NodeBudget) return Evaluate(beforeSpawn);
        state.Nodes++;

        int emptyCount = CountEmpty(beforeSpawn);
        if (emptyCount == 0) return PlayerValue(beforeSpawn, depthRemaining, state);

        double total = 0;
        for (int cell = 0; cell < 16; cell++)
        {
            int shift = cell * 4;
            if (((beforeSpawn >> shift) & 0xf) != 0) continue;
            ulong spawn2 = beforeSpawn | (1UL << shift);
            ulong spawn4 = beforeSpawn | (2UL << shift);
            total += 0.9 * PlayerValue(spawn2, depthRemaining, state);
            total += 0.1 * PlayerValue(spawn4, depthRemaining, state);
        }
        return total / emptyCount;
    }

    static double Evaluate(ulong board)
    {
        double score = RowHeuristic(board) + RowHeuristic(Transpose(board));
        if (LegalMoveMask(board) == 0) score -= 200000;
        return score;
    }

    static double RowHeuristic(ulong board)
    {
        double total = 0;
        for (int row = 0; row < 4; row++)
        {
            total += HeuristicRows[(int)((board >> (row * 16)) & 0xffff)];
        }
        return total;
    }

    static float ScoreRow(ushort row)
    {
        Span<int> line = stackalloc int[4];
        ReadRow(row, line);
        float sum = 0;
        int empty = 0;
        int merges = 0;
        int previous = 0;
        int repeatCounter = 0;

        for (int i = 0; i < 4; i++)
        {
            int rank = line[i];
            sum += Pow35[rank];
            if (rank == 0)
            {
                empty++;
            }
            else
            {
                if (previous == rank) repeatCounter++;
                else if (repeatCounter > 0)
                {
                    merges += 1 + repeatCounter;
                    repeatCounter = 0;
                }
                previous = rank;
            }
        }
        if (repeatCounter > 0) merges += 1 + repeatCounter;

        float monotonicityLeft = 0;
        float monotonicityRight = 0;
        for (int i = 1; i < 4; i++)
        {
            float left = Pow4[line[i - 1]];
            float right = Pow4[line[i]];
            if (line[i - 1] > line[i]) monotonicityLeft += left - right;
            else monotonicityRight += right - left;
        }

        // Proven expectimax row heuristic shape: reward space and merge options,
        // penalize disorder and high-rank scatter. Constants are rank-based, not tile-value-based.
        return 270f * empty + 700f * merges - 47f * Math.Min(monotonicityLeft, monotonicityRight) - 11f * sum;
    }

    static ushort MoveRow(ushort row, bool reverse, out int gained)
    {
        Span<int> line = stackalloc int[4];
        ReadRow(row, line);
        if (reverse) line.Reverse();

        Span<int> compact = stackalloc int[4];
        int count = 0;
        for (int i = 0; i < 4; i++)
        {
            if (line[i] != 0) compact[count++] = line[i];
        }

        Span<int> output = stackalloc int[4];
        int write = 0;
        gained = 0;
        for (int read = 0; read < count; read++)
        {
            int rank = compact[read];
            if (read + 1 < count && compact[read + 1] == rank)
            {
                rank++;
                gained += 1 << rank;
                read++;
            }
            output[write++] = Math.Min(rank, 0xf);
        }

        if (reverse) output.Reverse();
        return PackRow(output);
    }

    static void ReadRow(ushort row, Span<int> line)
    {
        line[0] = row & 0xf;
        line[1] = (row >> 4) & 0xf;
        line[2] = (row >> 8) & 0xf;
        line[3] = (row >> 12) & 0xf;
    }

    static ushort PackRow(ReadOnlySpan<int> line)
    {
        return (ushort)((line[0] & 0xf) | ((line[1] & 0xf) << 4) | ((line[2] & 0xf) << 8) | ((line[3] & 0xf) << 12));
    }

    static ulong ApplyRows(ulong board, ushort[] rows, ushort[] scores, out int gained)
    {
        ulong moved = 0;
        gained = 0;
        for (int row = 0; row < 4; row++)
        {
            int shift = row * 16;
            ushort source = (ushort)((board >> shift) & 0xffff);
            moved |= (ulong)rows[source] << shift;
            gained += scores[source];
        }
        return moved;
    }

    static ulong Transpose(ulong board)
    {
        ulong result = 0;
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int sourceShift = (y * 4 + x) * 4;
                int targetShift = (x * 4 + y) * 4;
                result |= ((board >> sourceShift) & 0xfUL) << targetShift;
            }
        }
        return result;
    }

    static int CountEmpty(ulong board)
    {
        int empty = 0;
        for (int cell = 0; cell < 16; cell++)
        {
            if (((board >> (cell * 4)) & 0xf) == 0) empty++;
        }
        return empty;
    }

    static int[] LinePositions(int line, int direction)
    {
        int[] positions = new int[4];
        for (int i = 0; i < 4; i++)
        {
            positions[i] = direction switch
            {
                Left => line * 4 + i,
                Right => line * 4 + (3 - i),
                Up => i * 4 + line,
                Down => (3 - i) * 4 + line,
                _ => throw new ArgumentOutOfRangeException(nameof(direction))
            };
        }
        return positions;
    }

    sealed class SearchState
    {
        internal readonly Dictionary<ulong, double>[] Cache;
        internal readonly int NodeBudget;
        internal int Nodes;

        internal SearchState(int depth, int nodeBudget)
        {
            NodeBudget = nodeBudget;
            Cache = new Dictionary<ulong, double>[depth + 1];
            for (int i = 0; i < Cache.Length; i++) Cache[i] = new Dictionary<ulong, double>();
        }
    }
}
