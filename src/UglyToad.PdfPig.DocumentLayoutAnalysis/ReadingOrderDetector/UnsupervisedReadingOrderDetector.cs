namespace UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector
{
    using System;
    using System.Buffers;
    using System.Collections.Generic;
#if NETCOREAPP3_0_OR_GREATER
    using System.Numerics;
#endif
    using System.Runtime.CompilerServices;
    using UglyToad.PdfPig.Core;

    /// <summary>
    /// Algorithm that retrieve the blocks' reading order using spatial reasoning (Allen’s interval relations) and possibly the rendering order (TextSequence).
    /// <para>See section 4.1 of 'Unsupervised document structure analysis of digital scientific articles' by S. Klampfl, M. Granitzer, K. Jack, R. Kern
    /// and 'Document Understanding for a Broad Class of Documents' by L. Todoran, M. Worring, M. Aiello and C. Monz.</para>
    /// </summary>
    public class UnsupervisedReadingOrderDetector : IReadingOrderDetector
    {
        /// <summary>
        /// The rules encoding the spatial reasoning constraints.
        /// <para>See 'Document Understanding for a Broad Class of Documents' by L. Todoran, M. Worring, M. Aiello and C. Monz.</para>
        /// </summary>
        public enum SpatialReasoningRules
        {
            /// <summary>
            /// Basic spacial reasoning.
            /// <para>In western culture the reading order is from left to right and from top to bottom.</para>
            /// </summary>
            Basic = 0,

            /// <summary>
            /// Text-blocks are read in rows from left-to-right, top-to-bottom.
            /// <para>The diagonal direction 'left-bottom to top-right' cannot be present among the Basic relations allowed.</para>
            /// </summary>
            RowWise = 1,

            /// <summary>
            /// Text-blocks are read in columns, from top-to-bottom and from left-to-right.
            /// <para>The diagonal direction 'right-top to bottom-left' cannot be present among the Basic relations allowed.</para>
            /// </summary>
            ColumnWise = 2
        }

        private readonly struct BlockBounds
        {
            public readonly double Left;
            public readonly double Right;
            public readonly double Top;
            public readonly double Bottom;

            public BlockBounds(PdfRectangle rect)
            {
                Left = rect.Left;
                Right = rect.Right;
                Top = rect.Top;
                Bottom = rect.Bottom;
            }
        }

#if !NETCOREAPP3_0_OR_GREATER
        private static readonly byte[] DeBruijnTrailingZeroCount =
        {
            0,  1, 48,  2, 57, 49, 28,  3,
            61, 58, 50, 42, 38, 29, 17,  4,
            62, 55, 59, 36, 53, 51, 43, 22,
            45, 39, 33, 30, 24, 18, 12,  5,
            63, 47, 56, 27, 60, 41, 37, 16,
            54, 35, 52, 21, 44, 32, 23, 11,
            46, 26, 40, 15, 34, 20, 31, 10,
            25, 14, 19,  9, 13,  8,  7,  6
        };
#endif

        /// <summary>
        /// Create an instance of unsupervised reading order detector, <see cref="UnsupervisedReadingOrderDetector"/>.
        /// <para>This detector uses spatial reasoning (Allen’s interval relations) and possibly the rendering order (TextSequence).</para>
        /// </summary>
        public static UnsupervisedReadingOrderDetector Instance { get; } = new UnsupervisedReadingOrderDetector();

        /// <summary>
        /// Whether or not to also use the rendering order, as indicated by the TextSequence.
        /// </summary>
        public bool UseRenderingOrder { get; }

        /// <summary>
        /// The rule to be used that encodes the spatial reasoning constraints.
        /// </summary>
        public SpatialReasoningRules SpatialReasoningRule { get; }

        /// <summary>
        /// The tolerance parameter T. If two coordinates are closer than T they are considered equal.
        /// <para>This flexibility is necessary because due to the inherent noise in the PDF extraction text blocks in the
        /// same column might not be exactly aligned.</para>
        /// </summary>
        public double T { get; }

        /// <summary>
        /// Algorithm that retrieve the blocks' reading order using spatial reasoning (Allen’s interval relations) and possibly the rendering order (TextSequence).
        /// </summary>
        /// <param name="T">The tolerance parameter T. If two coordinates are closer than T they are considered equal.
        /// This flexibility is necessary because due to the inherent noise in the PDF extraction text blocks in the
        /// same column might not be exactly aligned.</param>
        /// <param name="spatialReasoningRule">The rule to be used that encodes the spatial reasoning constraints.</param>
        /// <param name="useRenderingOrder">Whether or not to also use the rendering order, as indicated by the TextSequence.</param>
        public UnsupervisedReadingOrderDetector(double T = 5, SpatialReasoningRules spatialReasoningRule = SpatialReasoningRules.ColumnWise, bool useRenderingOrder = true)
        {
            this.T = T;
            this.SpatialReasoningRule = spatialReasoningRule;
            this.UseRenderingOrder = useRenderingOrder;
        }

        /// <summary>
        /// Gets the blocks in reading order and sets the <see cref="TextBlock.ReadingOrder"/>.
        /// </summary>
        /// <param name="textBlocks">The <see cref="TextBlock"/>s to order.</param>
        public IEnumerable<TextBlock> Get(IReadOnlyList<TextBlock> textBlocks)
        {
            int count = textBlocks.Count;
            if (count == 0)
            {
                yield break;
            }

            if (count == 1)
            {
                var single = textBlocks[0];
                single.SetReadingOrder(0);
                yield return single;
                yield break;
            }

            int wordsPerRow = (count + 63) >> 6;
            int matrixLength = checked(count * wordsPerRow);

            int[] outDegree = ArrayPool<int>.Shared.Rent(count);
            ulong[] inAdj = ArrayPool<ulong>.Shared.Rent(matrixLength);
            ulong[] activeMask = ArrayPool<ulong>.Shared.Rent(wordsPerRow);

            try
            {
                BuildGraph(textBlocks, count, wordsPerRow, outDegree, inAdj);

                for (int w = 0; w < wordsPerRow - 1; w++)
                {
                    activeMask[w] = ulong.MaxValue;
                }

                int remainingBits = count & 63;
                activeMask[wordsPerRow - 1] = remainingBits == 0 ? ulong.MaxValue : ((1UL << remainingBits) - 1UL);

                int firstActive = 0;
                int lastActive = count - 1;

                for (int readingOrder = 0; readingOrder < count; readingOrder++)
                {
                    int maxCount = -1;
                    int index = -1;
                    for (int u = firstActive; u <= lastActive; u++)
                    {
                        int deg = outDegree[u];
                        if (deg > maxCount)
                        {
                            maxCount = deg;
                            index = u;
                        }
                    }

                    outDegree[index] = -1;
                    activeMask[index >> 6] &= ~(1UL << (index & 63));

                    if (index == firstActive)
                    {
                        while (firstActive <= lastActive && outDegree[firstActive] < 0)
                        {
                            firstActive++;
                        }
                    }
                    else if (index == lastActive)
                    {
                        while (lastActive >= firstActive && outDegree[lastActive] < 0)
                        {
                            lastActive--;
                        }
                    }

                    if (firstActive <= lastActive)
                    {
                        int rowOffset = index * wordsPerRow;
                        int firstWord = firstActive >> 6;
                        int lastWord = lastActive >> 6;
                        for (int w = firstWord; w <= lastWord; w++)
                        {
                            ulong bits = inAdj[rowOffset + w] & activeMask[w];
                            if (bits != 0)
                            {
                                int baseU = w << 6;
                                do
                                {
                                    int tz = TrailingZeroCount(bits);
                                    outDegree[baseU + tz]--;
                                    bits &= bits - 1;
                                }
                                while (bits != 0);
                            }
                        }
                    }

                    var block = textBlocks[index];
                    block.SetReadingOrder(readingOrder);
                    yield return block;
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(outDegree);
                ArrayPool<ulong>.Shared.Return(inAdj);
                ArrayPool<ulong>.Shared.Return(activeMask);
            }
        }

        private void BuildGraph(IReadOnlyList<TextBlock> textBlocks, int count, int wordsPerRow, int[] outDegree, ulong[] inAdj)
        {
            // We incorporate both relations into a single partial ordering of blocks by specifying a
            // directed graph with an edge between every pair of blocks for which at least one of the
            // two relations hold.
            // inAdj stores incoming edges per target block j: bit i of row j is set iff edge i -> j exists.

            Array.Clear(outDegree, 0, count);

            BlockBounds[] bounds = ArrayPool<BlockBounds>.Shared.Rent(count);
            double[] avgTextSequences = UseRenderingOrder ? ArrayPool<double>.Shared.Rent(count) : null;

            try
            {
                bool canUseFastBounds = T >= 0;
                for (int i = 0; i < count; i++)
                {
                    var block = textBlocks[i];
                    var b = new BlockBounds(block.BoundingBox);
                    bounds[i] = b;
                    if (double.IsNaN(b.Left) || double.IsNaN(b.Right) || double.IsNaN(b.Top) || double.IsNaN(b.Bottom))
                    {
                        canUseFastBounds = false;
                    }

                    if (avgTextSequences != null)
                    {
                        avgTextSequences[i] = ComputeAverageTextSequence(block);
                    }
                }

                switch (SpatialReasoningRule)
                {
                    case SpatialReasoningRules.ColumnWise:
                        BuildGraphColumnWise(bounds, avgTextSequences, count, wordsPerRow, T, canUseFastBounds, outDegree, inAdj);
                        break;

                    case SpatialReasoningRules.RowWise:
                        BuildGraphRowWise(bounds, avgTextSequences, count, wordsPerRow, T, canUseFastBounds, outDegree, inAdj);
                        break;

                    case SpatialReasoningRules.Basic:
                    default:
                        BuildGraphBasic(bounds, avgTextSequences, count, wordsPerRow, T, canUseFastBounds, outDegree, inAdj);
                        break;
                }
            }
            finally
            {
                ArrayPool<BlockBounds>.Shared.Return(bounds);
                if (avgTextSequences != null)
                {
                    ArrayPool<double>.Shared.Return(avgTextSequences);
                }
            }
        }

        private static void BuildGraphColumnWise(
            BlockBounds[] bounds,
            double[] avgTextSequences,
            int count,
            int wordsPerRow,
            double t,
            bool canUseFastBounds,
            int[] outDegree,
            ulong[] inAdj)
        {
            bool useRendering = avgTextSequences != null;

            for (int j = 0; j < count; j++)
            {
                BlockBounds b = bounds[j];
                double bL = b.Left;
                double bR = b.Right;
                double bT = b.Top;
                double bB = b.Bottom;
                double bLMinusT = bL - t;
                double bLPlusT = bL + t;
                double bRMinusT = bR - t;
                double bRPlusT = bR + t;
                double bTMinusT = bT - t;
                double bTPlusT = bT + t;
                double bBMinusT = bB - t;
                double bBPlusT = bB + t;
                double bMinX = bL <= bR ? bL : bR;
                double bMaxX = bL >= bR ? bL : bR;
                double bMinXMinusT = bMinX - t;
                double bMaxXPlusT = bMaxX + t;
                double bMinY = bB <= bT ? bB : bT;
                double bMaxY = bB >= bT ? bB : bT;
                double bMinYMinusT = bMinY - t;
                double bMaxYPlusT = bMaxY + t;
                double avgB = useRendering ? avgTextSequences[j] : 0.0;
                int rowOffset = j * wordsPerRow;

                for (int w = 0; w < wordsPerRow; w++)
                {
                    int iStart = w << 6;
                    int iEnd = iStart + 64;
                    if (iEnd > count)
                    {
                        iEnd = count;
                    }

                    ulong bits = 0;
                    ulong mask = 1UL;
                    for (int i = iStart; i < iEnd; i++, mask <<= 1)
                    {
                        if (i == j)
                        {
                            continue;
                        }

                        if (useRendering && avgTextSequences[i] < avgB)
                        {
                            bits |= mask;
                            outDegree[i]++;
                            continue;
                        }

                        BlockBounds a = bounds[i];
                        double aL = a.Left;
                        double aR = a.Right;

                        if (canUseFastBounds)
                        {
                            double aMaxX = aL >= aR ? aL : aR;
                            if (aMaxX < bMinXMinusT && aMaxX + t < bMinX)
                            {
                                bits |= mask;
                                outDegree[i]++;
                                continue;
                            }

                            double aMinX = aL <= aR ? aL : aR;
                            if (bMaxXPlusT < aMinX && bMaxX < aMinX - t)
                            {
                                continue;
                            }
                        }

                        IntervalRelations xRelation = GetRelationX(aL, aR, bL, bR, bLMinusT, bLPlusT, bRMinusT, bRPlusT, t);
                        if (xRelation == IntervalRelations.Precedes || xRelation == IntervalRelations.Meets)
                        {
                            bits |= mask;
                            outDegree[i]++;
                            continue;
                        }

                        if (xRelation == IntervalRelations.PrecedesI ||
                            xRelation == IntervalRelations.MeetsI ||
                            xRelation == IntervalRelations.Unknown)
                        {
                            continue;
                        }

                        double aT = a.Top;
                        double aB = a.Bottom;
                        if (canUseFastBounds)
                        {
                            double aMinY = aB <= aT ? aB : aT;
                            if (bMaxYPlusT < aMinY && bMaxY < aMinY - t)
                            {
                                bits |= mask;
                                outDegree[i]++;
                                continue;
                            }

                            double aMaxY = aB >= aT ? aB : aT;
                            if (aMaxY < bMinYMinusT && aMaxY + t < bMinY)
                            {
                                continue;
                            }
                        }

                        if (IsBeforeRelation(GetRelationY(aT, aB, bT, bB, bTMinusT, bTPlusT, bBMinusT, bBPlusT, t)))
                        {
                            bits |= mask;
                            outDegree[i]++;
                        }
                    }

                    inAdj[rowOffset + w] = bits;
                }
            }
        }

        private static void BuildGraphRowWise(
            BlockBounds[] bounds,
            double[] avgTextSequences,
            int count,
            int wordsPerRow,
            double t,
            bool canUseFastBounds,
            int[] outDegree,
            ulong[] inAdj)
        {
            bool useRendering = avgTextSequences != null;

            for (int j = 0; j < count; j++)
            {
                BlockBounds b = bounds[j];
                double bL = b.Left;
                double bR = b.Right;
                double bT = b.Top;
                double bB = b.Bottom;
                double bLMinusT = bL - t;
                double bLPlusT = bL + t;
                double bRMinusT = bR - t;
                double bRPlusT = bR + t;
                double bTMinusT = bT - t;
                double bTPlusT = bT + t;
                double bBMinusT = bB - t;
                double bBPlusT = bB + t;
                double bMinX = bL <= bR ? bL : bR;
                double bMaxX = bL >= bR ? bL : bR;
                double bMinXMinusT = bMinX - t;
                double bMaxXPlusT = bMaxX + t;
                double bMinY = bB <= bT ? bB : bT;
                double bMaxY = bB >= bT ? bB : bT;
                double bMinYMinusT = bMinY - t;
                double bMaxYPlusT = bMaxY + t;
                double avgB = useRendering ? avgTextSequences[j] : 0.0;
                int rowOffset = j * wordsPerRow;

                for (int w = 0; w < wordsPerRow; w++)
                {
                    int iStart = w << 6;
                    int iEnd = iStart + 64;
                    if (iEnd > count)
                    {
                        iEnd = count;
                    }

                    ulong bits = 0;
                    ulong mask = 1UL;
                    for (int i = iStart; i < iEnd; i++, mask <<= 1)
                    {
                        if (i == j)
                        {
                            continue;
                        }

                        if (useRendering && avgTextSequences[i] < avgB)
                        {
                            bits |= mask;
                            outDegree[i]++;
                            continue;
                        }

                        BlockBounds a = bounds[i];
                        double aT = a.Top;
                        double aB = a.Bottom;

                        if (canUseFastBounds)
                        {
                            double aMinY = aB <= aT ? aB : aT;
                            if (bMaxYPlusT < aMinY && bMaxY < aMinY - t)
                            {
                                bits |= mask;
                                outDegree[i]++;
                                continue;
                            }

                            double aMaxY = aB >= aT ? aB : aT;
                            if (aMaxY < bMinYMinusT && aMaxY + t < bMinY)
                            {
                                continue;
                            }
                        }

                        IntervalRelations yRelation = GetRelationY(aT, aB, bT, bB, bTMinusT, bTPlusT, bBMinusT, bBPlusT, t);
                        if (yRelation == IntervalRelations.Precedes || yRelation == IntervalRelations.Meets)
                        {
                            bits |= mask;
                            outDegree[i]++;
                            continue;
                        }

                        if (yRelation == IntervalRelations.PrecedesI ||
                            yRelation == IntervalRelations.MeetsI ||
                            yRelation == IntervalRelations.Unknown)
                        {
                            continue;
                        }

                        double aL = a.Left;
                        double aR = a.Right;
                        if (canUseFastBounds)
                        {
                            double aMaxX = aL >= aR ? aL : aR;
                            if (aMaxX < bMinXMinusT && aMaxX + t < bMinX)
                            {
                                bits |= mask;
                                outDegree[i]++;
                                continue;
                            }

                            double aMinX = aL <= aR ? aL : aR;
                            if (bMaxXPlusT < aMinX && bMaxX < aMinX - t)
                            {
                                continue;
                            }
                        }

                        if (IsBeforeRelation(GetRelationX(aL, aR, bL, bR, bLMinusT, bLPlusT, bRMinusT, bRPlusT, t)))
                        {
                            bits |= mask;
                            outDegree[i]++;
                        }
                    }

                    inAdj[rowOffset + w] = bits;
                }
            }
        }

        private static void BuildGraphBasic(
            BlockBounds[] bounds,
            double[] avgTextSequences,
            int count,
            int wordsPerRow,
            double t,
            bool canUseFastBounds,
            int[] outDegree,
            ulong[] inAdj)
        {
            bool useRendering = avgTextSequences != null;

            for (int j = 0; j < count; j++)
            {
                BlockBounds b = bounds[j];
                double bL = b.Left;
                double bR = b.Right;
                double bT = b.Top;
                double bB = b.Bottom;
                double bLMinusT = bL - t;
                double bLPlusT = bL + t;
                double bRMinusT = bR - t;
                double bRPlusT = bR + t;
                double bTMinusT = bT - t;
                double bTPlusT = bT + t;
                double bBMinusT = bB - t;
                double bBPlusT = bB + t;
                double bMinX = bL <= bR ? bL : bR;
                double bMaxX = bL >= bR ? bL : bR;
                double bMinXMinusT = bMinX - t;
                double bMaxXPlusT = bMaxX + t;
                double bMinY = bB <= bT ? bB : bT;
                double bMaxY = bB >= bT ? bB : bT;
                double bMinYMinusT = bMinY - t;
                double bMaxYPlusT = bMaxY + t;
                double avgB = useRendering ? avgTextSequences[j] : 0.0;
                int rowOffset = j * wordsPerRow;

                for (int w = 0; w < wordsPerRow; w++)
                {
                    int iStart = w << 6;
                    int iEnd = iStart + 64;
                    if (iEnd > count)
                    {
                        iEnd = count;
                    }

                    ulong bits = 0;
                    ulong mask = 1UL;
                    for (int i = iStart; i < iEnd; i++, mask <<= 1)
                    {
                        if (i == j)
                        {
                            continue;
                        }

                        if (useRendering && avgTextSequences[i] < avgB)
                        {
                            bits |= mask;
                            outDegree[i]++;
                            continue;
                        }

                        BlockBounds a = bounds[i];
                        double aL = a.Left;
                        double aR = a.Right;
                        double aT = a.Top;
                        double aB = a.Bottom;

                        if (canUseFastBounds)
                        {
                            double aMaxX = aL >= aR ? aL : aR;
                            if (aMaxX < bMinXMinusT && aMaxX + t < bMinX)
                            {
                                bits |= mask;
                                outDegree[i]++;
                                continue;
                            }

                            double aMinY = aB <= aT ? aB : aT;
                            if (bMaxYPlusT < aMinY && bMaxY < aMinY - t)
                            {
                                bits |= mask;
                                outDegree[i]++;
                                continue;
                            }

                            double aMinX = aL <= aR ? aL : aR;
                            if (!(bMaxXPlusT < aMinX && bMaxX < aMinX - t))
                            {
                                if (IsBeforeRelation(GetRelationX(aL, aR, bL, bR, bLMinusT, bLPlusT, bRMinusT, bRPlusT, t)))
                                {
                                    bits |= mask;
                                    outDegree[i]++;
                                    continue;
                                }
                            }

                            double aMaxY = aB >= aT ? aB : aT;
                            if (!(aMaxY < bMinYMinusT && aMaxY + t < bMinY))
                            {
                                if (IsBeforeRelation(GetRelationY(aT, aB, bT, bB, bTMinusT, bTPlusT, bBMinusT, bBPlusT, t)))
                                {
                                    bits |= mask;
                                    outDegree[i]++;
                                }
                            }

                            continue;
                        }

                        if (IsBeforeRelation(GetRelationX(aL, aR, bL, bR, bLMinusT, bLPlusT, bRMinusT, bRPlusT, t)) ||
                            IsBeforeRelation(GetRelationY(aT, aB, bT, bB, bTMinusT, bTPlusT, bBMinusT, bBPlusT, t)))
                        {
                            bits |= mask;
                            outDegree[i]++;
                        }
                    }

                    inAdj[rowOffset + w] = bits;
                }
            }
        }

        private static double ComputeAverageTextSequence(TextBlock block)
        {
            long sum = 0;
            long count = 0;
            var lines = block.TextLines;
            for (int l = 0; l < lines.Count; l++)
            {
                var words = lines[l].Words;
                for (int w = 0; w < words.Count; w++)
                {
                    var letters = words[w].Letters;
                    for (int k = 0; k < letters.Count; k++)
                    {
                        checked
                        {
                            sum += letters[k].TextSequence;
                        }
                        count++;
                    }
                }
            }

            if (count == 0)
            {
                throw new InvalidOperationException("Sequence contains no elements");
            }

            return (double)sum / count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsBeforeRelation(IntervalRelations relation)
        {
            return relation == IntervalRelations.Precedes ||
                   relation == IntervalRelations.Meets ||
                   relation == IntervalRelations.Overlaps;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static IntervalRelations GetRelationX(
            double aL,
            double aR,
            double bL,
            double bR,
            double bLMinusT,
            double bLPlusT,
            double bRMinusT,
            double bRPlusT,
            double t)
        {
            // Mirrors IntervalRelationsHelper.GetRelationX(a, b, t) exactly.
            if (bLMinusT <= aL && aL <= bLPlusT && bRMinusT <= aR && aR <= bRPlusT)
            {
                return IntervalRelations.Equals;
            }

            if (bLMinusT <= aR && aR <= bLPlusT)
            {
                return IntervalRelations.Meets;
            }

            double aLMinusT = aL - t;
            double aLPlusT = aL + t;
            if (aLMinusT <= bR && bR <= aLPlusT)
            {
                return IntervalRelations.MeetsI;
            }

            if (bLMinusT <= aL && aL <= bLPlusT && aR < bRMinusT)
            {
                return IntervalRelations.Starts;
            }

            double aRMinusT = aR - t;
            if (aLMinusT <= bL && bL <= aLPlusT && bR < aRMinusT)
            {
                return IntervalRelations.StartsI;
            }

            if (aL > bLPlusT && bRMinusT <= aR && aR <= bRPlusT)
            {
                return IntervalRelations.Finishes;
            }

            double aRPlusT = aR + t;
            if (bL > aLPlusT && aRMinusT <= bR && bR <= aRPlusT)
            {
                return IntervalRelations.FinishesI;
            }

            if (aL > bLPlusT && aR < bRMinusT)
            {
                return IntervalRelations.During;
            }

            if (bL > aLPlusT && bR < aRMinusT)
            {
                return IntervalRelations.DuringI;
            }

            if (aL < bLMinusT && bLPlusT < aR && aR < bRMinusT)
            {
                return IntervalRelations.Overlaps;
            }

            if (bL < aLMinusT && aLPlusT < bR && bR < aRMinusT)
            {
                return IntervalRelations.OverlapsI;
            }

            if (aR < bLMinusT)
            {
                return IntervalRelations.Precedes;
            }

            if (bR < aLMinusT)
            {
                return IntervalRelations.PrecedesI;
            }

            return IntervalRelations.Unknown;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static IntervalRelations GetRelationY(
            double aT,
            double aB,
            double bT,
            double bB,
            double bTMinusT,
            double bTPlusT,
            double bBMinusT,
            double bBPlusT,
            double t)
        {
            // Mirrors IntervalRelationsHelper.GetRelationY(a, b, t) exactly.
            if (bTMinusT <= aT && aT <= bTPlusT && bBMinusT <= aB && aB <= bBPlusT)
            {
                return IntervalRelations.Equals;
            }

            double aTMinusT = aT - t;
            double aTPlusT = aT + t;
            if (aTMinusT <= bB && bB <= aTPlusT)
            {
                return IntervalRelations.MeetsI;
            }

            if (bTMinusT <= aB && aB <= bTPlusT)
            {
                return IntervalRelations.Meets;
            }

            if (bTMinusT <= aT && aT <= bTPlusT && aB < bBMinusT)
            {
                return IntervalRelations.StartsI;
            }

            double aBMinusT = aB - t;
            if (aTMinusT <= bT && bT <= aTPlusT && bB < aBMinusT)
            {
                return IntervalRelations.Starts;
            }

            if (aT > bTPlusT && bBMinusT <= aB && aB <= bBPlusT)
            {
                return IntervalRelations.FinishesI;
            }

            double aBPlusT = aB + t;
            if (bT > aTPlusT && aBMinusT <= bB && bB <= aBPlusT)
            {
                return IntervalRelations.Finishes;
            }

            if (aT > bTPlusT && aB < bBMinusT)
            {
                return IntervalRelations.DuringI;
            }

            if (bT > aTPlusT && bB < aBMinusT)
            {
                return IntervalRelations.During;
            }

            if (aT < bTMinusT && bBPlusT < aT && aB < bBMinusT)
            {
                return IntervalRelations.OverlapsI;
            }

            if (bT < aTMinusT && aBPlusT < bT && bB < aBMinusT)
            {
                return IntervalRelations.Overlaps;
            }

            if (aB < bTMinusT)
            {
                return IntervalRelations.PrecedesI;
            }

            if (bB < aTMinusT)
            {
                return IntervalRelations.Precedes;
            }

            return IntervalRelations.Unknown;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int TrailingZeroCount(ulong value)
        {
#if NETCOREAPP3_0_OR_GREATER
            return BitOperations.TrailingZeroCount(value);
#else
            return DeBruijnTrailingZeroCount[((value & (ulong)-(long)value) * 0x03F79D71B4CB0A89UL) >> 58];
#endif
        }
    }
}
