using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
    const double TerminalScore = -1e9;
    // Every searched value is SurvivalBaseline + heuristic score. The TT stores the score delta
    // (value - SurvivalBaseline) as float so typical positions keep sub-milliscore precision
    // instead of spending 1e6-scale float mantissa bits on the constant offset.
    const double SurvivalBaseline = 1e6;
    const double ProbabilityCutoff = 0.0001;
    const double CriticalProbabilityCutoff = 0.0000001;
    const ulong NibbleMask = 0x1111111111111111UL;
    const ulong CornerMask = 0x1001000000001001UL;
    const ulong BorderMask = NibbleMask & ~((1UL << 20) | (1UL << 24) | (1UL << 36) | (1UL << 40));
    const float CrowdedMergeBonus = 180f;
    const float CrowdedEmptyBonus = 70f;
    const uint MergeMetaBit = 1u << 4;

    readonly struct RowEntry
    {
        internal readonly float Score;
        internal readonly uint Meta;

        internal RowEntry(float score, uint meta)
        {
            Score = score;
            Meta = meta;
        }

        internal int MaxRank
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (int)(Meta & 0xf);
        }

        internal int Merges
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (int)((Meta >> 8) & 0xff);
        }
    }

    static readonly uint[] RowMoves = new uint[Rows];
    static readonly int[] LeftScores = new int[Rows];
    static readonly int[] RightScores = new int[Rows];
    static readonly RowEntry[] RowEntries = new RowEntry[Rows];
    static readonly double[] ProbCutoffByEmpty = new double[17];
    static readonly float[] Pow35 = new float[16];
    static readonly float[] Pow4 = new float[16];
    static readonly float[] CornerBonus = new float[16];
    static readonly float[] EdgeBonus = new float[16];
    static readonly float[] InteriorPenalty = new float[16];

    // Zero-allocation direct-mapped transposition tables (per-thread, Fibonacci hashed).
    // Key, value and generation stamp live in one struct so a probe touches one cache line.
    const int TtBits = 17;
    const int TtSize = 1 << TtBits;
    const ulong Fibonacci = 11400714819323198485UL;

    // 16 bytes exactly (8 key + 4 float delta value + 4 stamp): four entries per 64-byte line.
    // 2^17 entries per table = 2 MB each, 4 MB total, keeping both tables cache-resident;
    // 2^18 doubled that to 8 MB total and measurably lowered nodes/sec on this bench.
    struct TtEntry
    {
        public ulong Key;
        public float Value;
        public uint Stamp;
    }

    [ThreadStatic] static TtEntry[] tPlayerTt;
    [ThreadStatic] static TtEntry[] tChanceTt;
    [ThreadStatic] static uint tGeneration;

    static TilePlayer()
    {
        for (int rank = 0; rank < 16; rank++)
        {
            Pow35[rank] = (float)Math.Pow(rank, 3.5);
            Pow4[rank] = (float)Math.Pow(rank, 4.0);
            CornerBonus[rank] = 2.4f * Pow35[rank];
            // Soft edge recovery: a max tile forced off-corner stays rewarded on an edge
            // instead of triggering a panic move, while an interior max tile is still penalized.
            EdgeBonus[rank] = 0.25f * Pow35[rank];
            InteriorPenalty[rank] = 0.90f * Pow35[rank];
        }
        for (int empty = 0; empty <= 16; empty++)
        {
            ProbCutoffByEmpty[empty] = empty <= 2 ? 0.0 : empty <= 4 ? CriticalProbabilityCutoff : ProbabilityCutoff;
        }
        for (int row = 0; row < Rows; row++)
        {
            ushort left = MoveRow((ushort)row, false, out int leftScore);
            ushort right = MoveRow((ushort)row, true, out int rightScore);
            RowMoves[row] = (uint)left | ((uint)right << 16);
            LeftScores[row] = leftScore;
            RightScores[row] = rightScore;

            int r0 = row & 0xf, r1 = (row >> 4) & 0xf, r2 = (row >> 8) & 0xf, r3 = (row >> 12) & 0xf;
            bool hasMerge = (r0 != 0 && r0 == r1) || (r1 != 0 && r1 == r2) || (r2 != 0 && r2 == r3);
            int max = r0;
            if (r1 > max) max = r1;
            if (r2 > max) max = r2;
            if (r3 > max) max = r3;
            RowEntries[row] = new RowEntry(ScoreRow((ushort)row, out int rowMerges),
                (uint)max | ((uint)rowMerges << 8) | (hasMerge ? MergeMetaBit : 0u));
        }
    }

    static void EnsureTables()
    {
        if (tPlayerTt != null) return;
        tPlayerTt = new TtEntry[TtSize];
        tChanceTt = new TtEntry[TtSize];
        tGeneration = 0;
    }

    static uint NextGeneration()
    {
        uint gen = (tGeneration + 1) & 0xFFFFFFu;
        if (gen == 0)
        {
            Array.Clear(tPlayerTt, 0, tPlayerTt.Length);
            Array.Clear(tChanceTt, 0, tChanceTt.Length);
            gen = 1;
        }
        tGeneration = gen;
        return gen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int TableIndex(ulong board) => (int)((board * Fibonacci) >> (64 - TtBits));

    internal static ulong Pack(int[] values)
    {
        if (values == null || values.Length != 16) throw new ArgumentException("board must contain 16 cells", nameof(values));
        ulong packed = 0;
        for (int i = 0; i < 16; i++)
        {
            int value = values[i];
            if (value == 0) continue;
            if (value < 2 || (value & (value - 1)) != 0) throw new ArgumentException("tile values must be powers of two", nameof(values));
            int exponent = BitOperations.Log2((uint)value);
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
        switch (direction)
        {
            case Left:
                moved = ApplyLeft(board, out gained);
                return moved != board;
            case Right:
                moved = ApplyRight(board, out gained);
                return moved != board;
            case Up:
            {
                ulong work = ApplyLeft(Transpose(board), out gained);
                moved = Transpose(work);
                return moved != board;
            }
            case Down:
            {
                ulong work = ApplyRight(Transpose(board), out gained);
                moved = Transpose(work);
                return moved != board;
            }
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
        if (values == null) return 0;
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
        int maxDepth, budget;
        if (fast)
        {
            maxDepth = empty <= 3 ? 8 : empty <= 5 ? 7 : 6;
            budget = empty <= 3 ? 100000 : empty <= 5 ? 90000 : 80000;
        }
        else
        {
            maxDepth = empty <= 3 ? 10 : empty <= 5 ? 9 : empty <= 7 ? 8 : 7;
            budget = empty <= 3 ? 360000 : empty <= 5 ? 340000 : 280000;
        }

        Span<int> rootDirs = stackalloc int[4];
        Span<ulong> rootMoves = stackalloc ulong[8];
        int rootCount = GenerateMovesRoot(board, Transpose(board), rootDirs, rootMoves);
        if (rootCount == 0)
        {
            nodes = 0;
            return -1;
        }
        if (rootCount == 1)
        {
            // Forced move: no search can change the only legal direction.
            nodes = 0;
            return rootDirs[0];
        }

        EnsureTables();
        var state = new SearchState(budget, NextGeneration());
        int bestDirection = -1;

        // Iterative deepening commits only fully completed depths so hitting NodeBudget mid-root
        // never mixes depth-0 scores with deep chance-averaged survival scores.
        for (int depth = 1; depth <= maxDepth; depth++)
        {
            state.Aborted = false;
            state.AllowAbort = depth > 1;
            int depthBestDir = -1;
            double depthBestVal = double.NegativeInfinity;

            for (int i = 0; i < rootCount; i++)
            {
                double value = ChanceValue(rootMoves[i], depth - 1, 1.0, state, rootMoves[4 + i]);
                if (state.Aborted) break;
                if (value > depthBestVal)
                {
                    depthBestVal = value;
                    depthBestDir = rootDirs[i];
                }
            }

            if (state.Aborted) break;
            if (depthBestDir >= 0) bestDirection = depthBestDir;
            if (depth >= 2 && (state.Nodes >= budget * 3 / 4 || state.Leaves >= state.LeafBudget * 3 / 4)) break;
        }

        nodes = state.Nodes;
        return bestDirection;
    }

    static double PlayerValue(ulong board, int depthRemaining, double prob, SearchState state, ulong transposed, int empty)
    {
        if (state.AllowAbort && state.BudgetExhausted) { state.Aborted = true; return 0; }
        if (depthRemaining <= 0) { state.Leaves++; return Evaluate(board, transposed, empty); }
        // ProbCutoffByEmpty is at most ProbabilityCutoff (1e-4), so a single compare is
        // equivalent to the old (prob < ProbabilityCutoff && prob < table[empty]) test.
        if (prob < ProbCutoffByEmpty[empty])
        {
            state.Leaves++;
            return Evaluate(board, transposed, empty);
        }

        int slot = TableIndex(board);
        if (state.TryGetPlayer(slot, board, depthRemaining, out double cached)) return cached;

        state.Nodes++;
        ref uint moveTable = ref MemoryMarshal.GetArrayDataReference(RowMoves);
        uint lr0 = Unsafe.Add(ref moveTable, (int)(board & 0xffff));
        uint lr1 = Unsafe.Add(ref moveTable, (int)((board >> 16) & 0xffff));
        uint lr2 = Unsafe.Add(ref moveTable, (int)((board >> 32) & 0xffff));
        uint lr3 = Unsafe.Add(ref moveTable, (int)((board >> 48) & 0xffff));
        uint tc0 = Unsafe.Add(ref moveTable, (int)(transposed & 0xffff));
        uint tc1 = Unsafe.Add(ref moveTable, (int)((transposed >> 16) & 0xffff));
        uint tc2 = Unsafe.Add(ref moveTable, (int)((transposed >> 32) & 0xffff));
        uint tc3 = Unsafe.Add(ref moveTable, (int)((transposed >> 48) & 0xffff));

        double best = double.NegativeInfinity;
        int count = 0;

        ulong upT = (ulong)(tc0 & 0xffff)
                  | ((ulong)(tc1 & 0xffff) << 16)
                  | ((ulong)(tc2 & 0xffff) << 32)
                  | ((ulong)(tc3 & 0xffff) << 48);
        if (upT != transposed)
        {
            count++;
            double value = ChanceValue(Transpose(upT), depthRemaining - 1, prob, state, upT);
            if (state.Aborted) return 0;
            if (value > best) best = value;
        }

        ulong moved = (ulong)(lr0 >> 16)
                    | ((ulong)(lr1 >> 16) << 16)
                    | ((ulong)(lr2 >> 16) << 32)
                    | ((ulong)(lr3 >> 16) << 48);
        if (moved != board)
        {
            count++;
            double value = ChanceValue(moved, depthRemaining - 1, prob, state, Transpose(moved));
            if (state.Aborted) return 0;
            if (value > best) best = value;
        }

        ulong downT = (ulong)(tc0 >> 16)
                    | ((ulong)(tc1 >> 16) << 16)
                    | ((ulong)(tc2 >> 16) << 32)
                    | ((ulong)(tc3 >> 16) << 48);
        if (downT != transposed)
        {
            count++;
            double value = ChanceValue(Transpose(downT), depthRemaining - 1, prob, state, downT);
            if (state.Aborted) return 0;
            if (value > best) best = value;
        }

        moved = (ulong)(lr0 & 0xffff)
              | ((ulong)(lr1 & 0xffff) << 16)
              | ((ulong)(lr2 & 0xffff) << 32)
              | ((ulong)(lr3 & 0xffff) << 48);
        if (moved != board)
        {
            count++;
            double value = ChanceValue(moved, depthRemaining - 1, prob, state, Transpose(moved));
            if (state.Aborted) return 0;
            if (value > best) best = value;
        }

        if (count == 0) best = TerminalScore;
        // Cutoff leaves return before this point; everything stored here actually expanded.
        // The earlier prob >= 0.001 gate discarded valid deep TT entries whose probability was
        // merely below 1e-3 (still above the 1e-4 cutoff), forcing re-expansion and lowering
        // effective depth under the fixed node budget.
        state.StorePlayer(slot, board, depthRemaining, best);
        return best;
    }

    static double ChanceValue(ulong beforeSpawn, int depthRemaining, double prob, SearchState state, ulong transposed)
    {
        // Chance nodes also count toward the budget, so they must check it before incrementing;
        // otherwise the first chance node after Nodes reaches NodeBudget pushes Nodes to budget + 1.
        if (state.AllowAbort && state.BudgetExhausted) { state.Aborted = true; return 0; }
        int slot = TableIndex(beforeSpawn);
        if (state.TryGetChance(slot, beforeSpawn, depthRemaining, out double cached)) return cached;
        state.Nodes++;

        ulong empties = EmptyMask(beforeSpawn);
        int emptyCount = BitOperations.PopCount(empties);
        if (emptyCount == 0)
        {
            double pv = PlayerValue(beforeSpawn, depthRemaining, prob, state, transposed, 0);
            if (!state.Aborted) state.StoreChance(slot, beforeSpawn, depthRemaining, pv);
            return pv;
        }

        double total = 0;
        if (depthRemaining == 0)
        {
            // Bottom chance layer: evaluate every exact 0.9 spawn-2 / 0.1 spawn-4 outcome directly.
            // A spawn only changes one row and one column, so cache the eight row entries once
            // and patch the two affected entries per spawn instead of re-reading all eight.
            ref RowEntry entries = ref MemoryMarshal.GetArrayDataReference(RowEntries);
            RowEntry br0 = Unsafe.Add(ref entries, (int)(beforeSpawn & 0xffff));
            RowEntry br1 = Unsafe.Add(ref entries, (int)((beforeSpawn >> 16) & 0xffff));
            RowEntry br2 = Unsafe.Add(ref entries, (int)((beforeSpawn >> 32) & 0xffff));
            RowEntry br3 = Unsafe.Add(ref entries, (int)((beforeSpawn >> 48) & 0xffff));
            RowEntry bc0 = Unsafe.Add(ref entries, (int)(transposed & 0xffff));
            RowEntry bc1 = Unsafe.Add(ref entries, (int)((transposed >> 16) & 0xffff));
            RowEntry bc2 = Unsafe.Add(ref entries, (int)((transposed >> 32) & 0xffff));
            RowEntry bc3 = Unsafe.Add(ref entries, (int)((transposed >> 48) & 0xffff));
            float baseScore = br0.Score + br1.Score + br2.Score + br3.Score
                            + bc0.Score + bc1.Score + bc2.Score + bc3.Score;
            int baseMaxRank = br0.MaxRank;
            if (br1.MaxRank > baseMaxRank) baseMaxRank = br1.MaxRank;
            if (br2.MaxRank > baseMaxRank) baseMaxRank = br2.MaxRank;
            if (br3.MaxRank > baseMaxRank) baseMaxRank = br3.MaxRank;
            uint baseMergeOr = br0.Meta | br1.Meta | br2.Meta | br3.Meta | bc0.Meta | bc1.Meta | bc2.Meta | bc3.Meta;
            int newEmpty = emptyCount - 1;
            int baseMerges = 0;
            if (newEmpty <= 4)
            {
                baseMerges = br0.Merges + br1.Merges + br2.Merges + br3.Merges
                           + bc0.Merges + bc1.Merges + bc2.Merges + bc3.Merges;
            }
            // A spawn below the current max rank never moves the max-tile bonus; only early
            // boards with rank <= 2 need the per-spawn corner recomputation.
            float baseCorner = baseMaxRank > 0 ? CornerAdjust(beforeSpawn, baseMaxRank) : 0f;
            // Keep the raw row/column slices so each empty cell can patch its two lines
            // without re-shifting beforeSpawn/transposed twice (once per spawn rank).
            uint rowBits0 = (uint)(beforeSpawn & 0xffffUL);
            uint rowBits1 = (uint)((beforeSpawn >> 16) & 0xffffUL);
            uint rowBits2 = (uint)((beforeSpawn >> 32) & 0xffffUL);
            uint rowBits3 = (uint)((beforeSpawn >> 48) & 0xffffUL);
            uint colBits0 = (uint)(transposed & 0xffffUL);
            uint colBits1 = (uint)((transposed >> 16) & 0xffffUL);
            uint colBits2 = (uint)((transposed >> 32) & 0xffffUL);
            uint colBits3 = (uint)((transposed >> 48) & 0xffffUL);
            bool crowded = newEmpty <= 4;
            int crowdedScale = 5 - newEmpty;
            bool rank1UsesBaseCorner = 1 < baseMaxRank;
            int rank1CornerRank = 1 > baseMaxRank ? 1 : baseMaxRank;
            bool rank2UsesBaseCorner = 2 < baseMaxRank;
            int rank2CornerRank = 2 > baseMaxRank ? 2 : baseMaxRank;
            ulong cells = empties;
            while (cells != 0)
            {
                int shift = BitOperations.TrailingZeroCount(cells);
                int k = shift >> 2;
                int y = k >> 2;
                int x = k & 3;
                int xNib = x << 2;
                int yNib = y << 2;
                uint oldRowBits = y == 0 ? rowBits0 : y == 1 ? rowBits1 : y == 2 ? rowBits2 : rowBits3;
                uint oldTRowBits = x == 0 ? colBits0 : x == 1 ? colBits1 : x == 2 ? colBits2 : colBits3;
                RowEntry oldR = y == 0 ? br0 : y == 1 ? br1 : y == 2 ? br2 : br3;
                RowEntry oldC = x == 0 ? bc0 : x == 1 ? bc1 : x == 2 ? bc2 : bc3;
                int mergesBase = crowded ? baseMerges - oldR.Merges - oldC.Merges : 0;

                // Spawn 2 (rank 1). The target nibble is empty, so OR is equivalent to the old mask+OR.
                RowEntry nr1 = Unsafe.Add(ref entries, (int)(oldRowBits | (1u << xNib)));
                RowEntry nc1 = Unsafe.Add(ref entries, (int)(oldTRowBits | (1u << yNib)));
                float score1 = baseScore + (nr1.Score - oldR.Score) + (nc1.Score - oldC.Score);
                double e1;
                if (newEmpty == 0 && ((baseMergeOr | nr1.Meta | nc1.Meta) & MergeMetaBit) == 0)
                {
                    e1 = TerminalScore;
                }
                else
                {
                    if (rank1UsesBaseCorner) score1 += baseCorner;
                    else score1 += CornerAdjust(beforeSpawn | (1UL << shift), rank1CornerRank);
                    if (crowded)
                    {
                        int merges1 = mergesBase + nr1.Merges + nc1.Merges;
                        score1 += crowdedScale * (CrowdedMergeBonus * merges1 + CrowdedEmptyBonus);
                    }
                    e1 = SurvivalBaseline + score1;
                }

                // Spawn 4 (rank 2).
                RowEntry nr2 = Unsafe.Add(ref entries, (int)(oldRowBits | (2u << xNib)));
                RowEntry nc2 = Unsafe.Add(ref entries, (int)(oldTRowBits | (2u << yNib)));
                float score2 = baseScore + (nr2.Score - oldR.Score) + (nc2.Score - oldC.Score);
                double e2;
                if (newEmpty == 0 && ((baseMergeOr | nr2.Meta | nc2.Meta) & MergeMetaBit) == 0)
                {
                    e2 = TerminalScore;
                }
                else
                {
                    if (rank2UsesBaseCorner) score2 += baseCorner;
                    else score2 += CornerAdjust(beforeSpawn | (2UL << shift), rank2CornerRank);
                    if (crowded)
                    {
                        int merges2 = mergesBase + nr2.Merges + nc2.Merges;
                        score2 += crowdedScale * (CrowdedMergeBonus * merges2 + CrowdedEmptyBonus);
                    }
                    e2 = SurvivalBaseline + score2;
                }

                total += 0.9 * e1 + 0.1 * e2;
                cells &= cells - 1;
            }
            state.Leaves += 2 * emptyCount;
            double avg0 = total / emptyCount;
            state.StoreChance(slot, beforeSpawn, depthRemaining, avg0);
            return avg0;
        }

        double p2 = prob * 0.9;
        double p4 = prob * 0.1;
        int childEmpty = emptyCount - 1;
        ulong remaining = empties;
        while (remaining != 0)
        {
            int shift = BitOperations.TrailingZeroCount(remaining);
            int k = shift >> 2;
            int tshift = ((k & 3) << 4) | (k & 12);
            ulong spawn2 = beforeSpawn | (1UL << shift);
            total += 0.9 * PlayerValue(spawn2, depthRemaining, p2, state, transposed | (1UL << tshift), childEmpty);
            if (state.Aborted) return 0;
            ulong spawn4 = beforeSpawn | (2UL << shift);
            total += 0.1 * PlayerValue(spawn4, depthRemaining, p4, state, transposed | (2UL << tshift), childEmpty);
            if (state.Aborted) return 0;
            remaining &= remaining - 1;
        }
        double avg = total / emptyCount;
        state.StoreChance(slot, beforeSpawn, depthRemaining, avg);
        return avg;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double Evaluate(ulong board) => Evaluate(board, Transpose(board), CountEmpty(board));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double Evaluate(ulong board, ulong transposed, int empty)
    {
        if (board == 0) return TerminalScore;

        ref RowEntry entries = ref MemoryMarshal.GetArrayDataReference(RowEntries);
        RowEntry r0 = Unsafe.Add(ref entries, (int)(board & 0xffff));
        RowEntry r1 = Unsafe.Add(ref entries, (int)((board >> 16) & 0xffff));
        RowEntry r2 = Unsafe.Add(ref entries, (int)((board >> 32) & 0xffff));
        RowEntry r3 = Unsafe.Add(ref entries, (int)((board >> 48) & 0xffff));

        RowEntry c0 = Unsafe.Add(ref entries, (int)(transposed & 0xffff));
        RowEntry c1 = Unsafe.Add(ref entries, (int)((transposed >> 16) & 0xffff));
        RowEntry c2 = Unsafe.Add(ref entries, (int)((transposed >> 32) & 0xffff));
        RowEntry c3 = Unsafe.Add(ref entries, (int)((transposed >> 48) & 0xffff));

        float score = r0.Score + r1.Score + r2.Score + r3.Score
                    + c0.Score + c1.Score + c2.Score + c3.Score;

        int maxRank = r0.MaxRank;
        if (r1.MaxRank > maxRank) maxRank = r1.MaxRank;
        if (r2.MaxRank > maxRank) maxRank = r2.MaxRank;
        if (r3.MaxRank > maxRank) maxRank = r3.MaxRank;

        // A full board with no equal horizontal or vertical neighbours is dead.
        if (empty == 0 &&
            ((r0.Meta | r1.Meta | r2.Meta | r3.Meta | c0.Meta | c1.Meta | c2.Meta | c3.Meta) & MergeMetaBit) == 0)
            return TerminalScore;

        if (maxRank > 0) score += CornerAdjust(board, maxRank);

        // Crowded endgames live or die on keeping merge lines open: scale merge and space
        // rewards up as the board fills instead of using one fixed weight at empty <= 4.
        if (empty <= 4)
        {
            int merges = r0.Merges + r1.Merges + r2.Merges + r3.Merges
                       + c0.Merges + c1.Merges + c2.Merges + c3.Merges;
            score += (5 - empty) * (CrowdedMergeBonus * merges + CrowdedEmptyBonus);
        }
        return SurvivalBaseline + score;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float CornerAdjust(ulong board, int maxRank)
    {
        ulong diff = board ^ ((ulong)maxRank * NibbleMask);
        ulong matches = ~(diff | (diff >> 1) | (diff >> 2) | (diff >> 3)) & NibbleMask;
        if ((matches & CornerMask) != 0) return CornerBonus[maxRank];
        if ((matches & BorderMask) != 0) return EdgeBonus[maxRank];
        return -InteriorPenalty[maxRank];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong EmptyMask(ulong board)
    {
        ulong x = board | (board >> 1);
        x |= x >> 2;
        return ~x & 0x1111111111111111UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int CountEmpty(ulong board) => BitOperations.PopCount(EmptyMask(board));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong ApplyLeft(ulong board, out int gained)
    {
        int r0 = (int)(board & 0xffff);
        int r1 = (int)((board >> 16) & 0xffff);
        int r2 = (int)((board >> 32) & 0xffff);
        int r3 = (int)((board >> 48) & 0xffff);
        ref uint moveTable = ref MemoryMarshal.GetArrayDataReference(RowMoves);
        ref int scoreTable = ref MemoryMarshal.GetArrayDataReference(LeftScores);
        uint m0 = Unsafe.Add(ref moveTable, r0);
        uint m1 = Unsafe.Add(ref moveTable, r1);
        uint m2 = Unsafe.Add(ref moveTable, r2);
        uint m3 = Unsafe.Add(ref moveTable, r3);
        gained = Unsafe.Add(ref scoreTable, r0) + Unsafe.Add(ref scoreTable, r1)
               + Unsafe.Add(ref scoreTable, r2) + Unsafe.Add(ref scoreTable, r3);
        return (ulong)(m0 & 0xffff)
             | ((ulong)(m1 & 0xffff) << 16)
             | ((ulong)(m2 & 0xffff) << 32)
             | ((ulong)(m3 & 0xffff) << 48);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong ApplyRight(ulong board, out int gained)
    {
        int r0 = (int)(board & 0xffff);
        int r1 = (int)((board >> 16) & 0xffff);
        int r2 = (int)((board >> 32) & 0xffff);
        int r3 = (int)((board >> 48) & 0xffff);
        ref uint moveTable = ref MemoryMarshal.GetArrayDataReference(RowMoves);
        ref int scoreTable = ref MemoryMarshal.GetArrayDataReference(RightScores);
        uint m0 = Unsafe.Add(ref moveTable, r0);
        uint m1 = Unsafe.Add(ref moveTable, r1);
        uint m2 = Unsafe.Add(ref moveTable, r2);
        uint m3 = Unsafe.Add(ref moveTable, r3);
        gained = Unsafe.Add(ref scoreTable, r0) + Unsafe.Add(ref scoreTable, r1)
               + Unsafe.Add(ref scoreTable, r2) + Unsafe.Add(ref scoreTable, r3);
        return (ulong)(m0 >> 16)
             | ((ulong)(m1 >> 16) << 16)
             | ((ulong)(m2 >> 16) << 32)
             | ((ulong)(m3 >> 16) << 48);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int GenerateMovesRoot(ulong board, ulong transposed, Span<int> dirs, Span<ulong> moves)
    {
        int count = 0;
        ref uint moveTable = ref MemoryMarshal.GetArrayDataReference(RowMoves);
        uint lr0 = Unsafe.Add(ref moveTable, (int)(board & 0xffff));
        uint lr1 = Unsafe.Add(ref moveTable, (int)((board >> 16) & 0xffff));
        uint lr2 = Unsafe.Add(ref moveTable, (int)((board >> 32) & 0xffff));
        uint lr3 = Unsafe.Add(ref moveTable, (int)((board >> 48) & 0xffff));
        uint tc0 = Unsafe.Add(ref moveTable, (int)(transposed & 0xffff));
        uint tc1 = Unsafe.Add(ref moveTable, (int)((transposed >> 16) & 0xffff));
        uint tc2 = Unsafe.Add(ref moveTable, (int)((transposed >> 32) & 0xffff));
        uint tc3 = Unsafe.Add(ref moveTable, (int)((transposed >> 48) & 0xffff));

        ulong upT = (ulong)(tc0 & 0xffff)
                  | ((ulong)(tc1 & 0xffff) << 16)
                  | ((ulong)(tc2 & 0xffff) << 32)
                  | ((ulong)(tc3 & 0xffff) << 48);
        if (upT != transposed) { dirs[count] = Up; moves[count] = Transpose(upT); moves[4 + count] = upT; count++; }

        ulong moved = (ulong)(lr0 >> 16)
                    | ((ulong)(lr1 >> 16) << 16)
                    | ((ulong)(lr2 >> 16) << 32)
                    | ((ulong)(lr3 >> 16) << 48);
        if (moved != board) { dirs[count] = Right; moves[count] = moved; moves[4 + count] = Transpose(moved); count++; }

        ulong downT = (ulong)(tc0 >> 16)
                    | ((ulong)(tc1 >> 16) << 16)
                    | ((ulong)(tc2 >> 16) << 32)
                    | ((ulong)(tc3 >> 16) << 48);
        if (downT != transposed) { dirs[count] = Down; moves[count] = Transpose(downT); moves[4 + count] = downT; count++; }

        moved = (ulong)(lr0 & 0xffff)
              | ((ulong)(lr1 & 0xffff) << 16)
              | ((ulong)(lr2 & 0xffff) << 32)
              | ((ulong)(lr3 & 0xffff) << 48);
        if (moved != board) { dirs[count] = Left; moves[count] = moved; moves[4 + count] = Transpose(moved); count++; }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Transpose(ulong board)
    {
        ulong a1 = board & 0xF0F00F0FF0F00F0FUL;
        ulong a2 = board & 0x0000F0F00000F0F0UL;
        ulong a3 = board & 0x0F0F00000F0F0000UL;
        ulong a = a1 | (a2 << 12) | (a3 >> 12);
        ulong b1 = a & 0xFF00FF0000FF00FFUL;
        ulong b2 = a & 0x00FF00FF00000000UL;
        ulong b3 = a & 0x00000000FF00FF00UL;
        return b1 | (b2 >> 24) | (b3 << 24);
    }

    static float ScoreRow(ushort row, out int mergesOut)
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
        float smoothness = 0;
        for (int i = 1; i < 4; i++)
        {
            float left = Pow4[line[i - 1]];
            float right = Pow4[line[i]];
            if (line[i - 1] > line[i]) monotonicityLeft += left - right;
            else monotonicityRight += right - left;
            if (line[i - 1] != 0 && line[i] != 0)
                smoothness += Math.Abs(line[i] - line[i - 1]);
        }

        mergesOut = merges;
        // Proven expectimax row heuristic shape: reward space and merge options,
        // penalize disorder, high-rank scatter, and ragged neighbor ranks. Constants are rank-based, not tile-value-based.
        return 270f * empty + 700f * merges - 47f * Math.Min(monotonicityLeft, monotonicityRight) - 11f * sum - 6f * smoothness;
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
        internal readonly int NodeBudget;
        internal readonly int LeafBudget;
        internal readonly uint Generation;
        internal readonly TtEntry[] PlayerTable;
        internal readonly TtEntry[] ChanceTable;
        internal int Nodes;
        internal int Leaves;
        internal bool Aborted;
        internal bool AllowAbort;
        internal bool BudgetExhausted
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Nodes >= NodeBudget || Leaves >= LeafBudget;
        }

        internal SearchState(int nodeBudget, uint generation)
        {
            NodeBudget = nodeBudget;
            LeafBudget = nodeBudget * 6;
            Generation = generation;
            PlayerTable = tPlayerTt;
            ChanceTable = tChanceTt;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetPlayer(int slot, ulong board, int depth, out double value)
        {
            ref TtEntry table = ref MemoryMarshal.GetArrayDataReference(PlayerTable);
            ref TtEntry e = ref Unsafe.Add(ref table, slot);
            // A deeper search value for the same board is valid for any shallower query.
            if (e.Key == board)
            {
                uint stamp = e.Stamp;
                if ((stamp >> 8) == Generation && (stamp & 0xFF) >= (uint)depth)
                {
                    value = (double)e.Value + SurvivalBaseline;
                    return true;
                }
            }
            value = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void StorePlayer(int slot, ulong board, int depth, double value)
        {
            ref TtEntry table = ref MemoryMarshal.GetArrayDataReference(PlayerTable);
            ref TtEntry e = ref Unsafe.Add(ref table, slot);
            bool replace = e.Key != board;
            if (!replace)
            {
                uint stamp = e.Stamp;
                replace = (stamp >> 8) != Generation || (stamp & 0xFF) <= (uint)depth;
            }
            if (replace)
            {
                e.Key = board;
                e.Value = (float)(value - SurvivalBaseline);
                e.Stamp = (Generation << 8) | (uint)depth;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetChance(int slot, ulong board, int depth, out double value)
        {
            ref TtEntry table = ref MemoryMarshal.GetArrayDataReference(ChanceTable);
            ref TtEntry e = ref Unsafe.Add(ref table, slot);
            if (e.Key == board)
            {
                uint stamp = e.Stamp;
                if ((stamp >> 8) == Generation && (stamp & 0xFF) >= (uint)depth)
                {
                    value = (double)e.Value + SurvivalBaseline;
                    return true;
                }
            }
            value = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void StoreChance(int slot, ulong board, int depth, double value)
        {
            ref TtEntry table = ref MemoryMarshal.GetArrayDataReference(ChanceTable);
            ref TtEntry e = ref Unsafe.Add(ref table, slot);
            bool replace = e.Key != board;
            if (!replace)
            {
                uint stamp = e.Stamp;
                replace = (stamp >> 8) != Generation || (stamp & 0xFF) <= (uint)depth;
            }
            if (replace)
            {
                e.Key = board;
                e.Value = (float)(value - SurvivalBaseline);
                e.Stamp = (Generation << 8) | (uint)depth;
            }
        }
    }
}
