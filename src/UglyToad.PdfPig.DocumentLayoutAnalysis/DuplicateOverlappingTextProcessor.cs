namespace UglyToad.PdfPig.DocumentLayoutAnalysis
{
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.Runtime.CompilerServices;
    using UglyToad.PdfPig.Content;

    /// <summary>
    /// Checks if each letter is a duplicate and overlaps any other letter and remove the duplicate, and flag the remaining as bold.
    /// <para>Logic inspired from PdfBox's PDFTextStripper class.</para>
    /// </summary>
    public static class DuplicateOverlappingTextProcessor
    {
        // Power-of-two cell size so multiplication by InvCellSize is exact for normal doubles
        // and preserves IEEE-754 monotonicity across floor(min), floor(coord), floor(max).
        private const double CellSize = 16.0;
        private const double InvCellSize = 1.0 / CellSize;
        private const double MinGridCell = int.MinValue + 2;
        private const double MaxGridCell = int.MaxValue - 2;
        private const int GridPromotionThreshold = 8;
        private const int MaxGridQueryCells = 25;

        /// <summary>
        /// Checks if each letter is a duplicate and overlaps any other letter and remove the duplicate, and flag the remaining as bold.
        /// <para>Logic inspired from PdfBox's PDFTextStripper class.</para>
        /// </summary>
        /// <param name="letters">Letters to be processed.</param>
        /// <returns>Letters with no duplicate overlapping.</returns>
        public static IReadOnlyList<Letter> Get(IEnumerable<Letter> letters)
        {
            if (letters is null)
            {
                return null;
            }

            bool hasCount = TryGetCount(letters, out int knownCount);
            if (hasCount && knownCount == 0)
            {
                return new List<Letter>();
            }

            var cleanLetters = hasCount ? new List<Letter>(knownCount) : new List<Letter>();
            var bucketIds = new Dictionary<(string, string), int>();

            int initialNodeCapacity = hasCount ? knownCount : 64;
            int estimatedGridEntries = hasCount ? knownCount : 256;

            var nodes = ArrayPool<LetterNode>.Shared.Rent(initialNodeCapacity);
            var buckets = ArrayPool<Bucket>.Shared.Rent(64);
            var grid = default(SpatialGrid);
            int bucketCount = 0;

            try
            {
                foreach (var letter in letters)
                {
                    var key = (letter.Value, letter.FontName);
                    var bottomLeft = letter.BoundingBox.BottomLeft;
                    double x = bottomLeft.X;
                    double y = bottomLeft.Y;

                    if (!bucketIds.TryGetValue(key, out int bucketId))
                    {
                        bucketId = bucketCount++;
                        EnsureCapacity(ref buckets, bucketCount);
                        bucketIds.Add(key, bucketId);

                        int newIndex = cleanLetters.Count;
                        cleanLetters.Add(letter);
                        EnsureCapacity(ref nodes, newIndex + 1);

                        nodes[newIndex] = new LetterNode
                        {
                            X = x,
                            Y = y,
                            NextInBucket = -1,
                            NextInCell = -1
                        };

                        buckets[bucketId] = new Bucket
                        {
                            Head = newIndex,
                            Tail = newIndex,
                            OverflowHead = -1,
                            Count = 1,
                            UseGrid = false
                        };

                        continue;
                    }

                    ref var bucket = ref buckets[bucketId];
                    int duplicatesOverlappingIndex = FindDuplicate(
                        bucketId,
                        ref bucket,
                        letter,
                        x,
                        y,
                        nodes,
                        ref grid);

                    if (duplicatesOverlappingIndex == -1)
                    {
                        int newIndex = cleanLetters.Count;
                        cleanLetters.Add(letter);
                        EnsureCapacity(ref nodes, newIndex + 1);

                        nodes[newIndex] = new LetterNode
                        {
                            X = x,
                            Y = y,
                            NextInBucket = -1,
                            NextInCell = -1
                        };

                        nodes[bucket.Tail].NextInBucket = newIndex;
                        bucket.Tail = newIndex;
                        bucket.Count++;

                        if (bucket.UseGrid)
                        {
                            InsertIntoBucketSpatialIndex(bucketId, ref bucket, newIndex, nodes, ref grid);
                        }
                        else if (bucket.Count > GridPromotionThreshold)
                        {
                            if (!grid.IsInitialized)
                            {
                                grid.Initialize(estimatedGridEntries);
                            }

                            for (int idx = bucket.Head; idx != -1; idx = nodes[idx].NextInBucket)
                            {
                                InsertIntoBucketSpatialIndex(bucketId, ref bucket, idx, nodes, ref grid);
                            }

                            bucket.UseGrid = true;
                        }
                    }
                    else
                    {
                        // TODO: need to update the bounding box
                        // TODO: need to update bottom left/right
                        // TODO: need to update width
                        // update textSequence?

                        // update font details to bold

                        // update markedContentStack?

                        // update letters
                        cleanLetters[duplicatesOverlappingIndex] = letter.AsBold();

                        ref var existingNode = ref nodes[duplicatesOverlappingIndex];
                        double oldX = existingNode.X;
                        double oldY = existingNode.Y;
                        if (x != oldX || y != oldY)
                        {
                            existingNode.X = x;
                            existingNode.Y = y;

                            if (bucket.UseGrid)
                            {
                                UpdateBucketSpatialIndex(
                                    bucketId,
                                    ref bucket,
                                    duplicatesOverlappingIndex,
                                    oldX,
                                    oldY,
                                    x,
                                    y,
                                    nodes,
                                    ref grid);
                            }
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<LetterNode>.Shared.Return(nodes, clearArray: false);
                ArrayPool<Bucket>.Shared.Return(buckets, clearArray: false);
                grid.Dispose();
            }

            return cleanLetters;
        }

        private static int FindDuplicate(
            int bucketId,
            ref Bucket bucket,
            Letter letter,
            double x,
            double y,
            LetterNode[] nodes,
            ref SpatialGrid grid)
        {
            double tolerance = letter.BoundingBox.Width / (letter.Value.Length == 0 ? 1 : letter.Value.Length) / 3.0;
            double minX = x - tolerance;
            double maxX = x + tolerance;
            double minY = y - tolerance;
            double maxY = y + tolerance;

            // Handles NaN coordinates/widths and negative tolerances without scanning.
            if (!(minX <= maxX && minY <= maxY))
            {
                return -1;
            }

            if (!bucket.UseGrid)
            {
                return ScanBucket(bucket.Head, minX, maxX, minY, maxY, nodes);
            }

            double minCxd = Math.Floor(minX * InvCellSize);
            double maxCxd = Math.Floor(maxX * InvCellSize);
            double minCyd = Math.Floor(minY * InvCellSize);
            double maxCyd = Math.Floor(maxY * InvCellSize);

            if (minCxd >= MinGridCell && maxCxd <= MaxGridCell &&
                minCyd >= MinGridCell && maxCyd <= MaxGridCell)
            {
                double cellCount = (maxCxd - minCxd + 1.0) * (maxCyd - minCyd + 1.0);
                if (cellCount <= MaxGridQueryCells && cellCount < bucket.Count)
                {
                    int minCx = (int)minCxd;
                    int maxCx = (int)maxCxd;
                    int minCy = (int)minCyd;
                    int maxCy = (int)maxCyd;

                    int bestIndex = int.MaxValue;
                    for (int cy = minCy; cy <= maxCy; cy++)
                    {
                        for (int cx = minCx; cx <= maxCx; cx++)
                        {
                            int head = grid.FindCellHead(bucketId, cx, cy);
                            for (int idx = head; idx != -1; idx = nodes[idx].NextInCell)
                            {
                                if (idx < bestIndex)
                                {
                                    double lx = nodes[idx].X;
                                    double ly = nodes[idx].Y;
                                    if (minX <= lx && maxX >= lx && minY <= ly && maxY >= ly)
                                    {
                                        bestIndex = idx;
                                    }
                                }
                            }
                        }
                    }

                    if (bucket.OverflowHead != -1)
                    {
                        for (int idx = bucket.OverflowHead; idx != -1; idx = nodes[idx].NextInCell)
                        {
                            if (idx < bestIndex)
                            {
                                double lx = nodes[idx].X;
                                double ly = nodes[idx].Y;
                                if (minX <= lx && maxX >= lx && minY <= ly && maxY >= ly)
                                {
                                    bestIndex = idx;
                                }
                            }
                        }
                    }

                    return bestIndex == int.MaxValue ? -1 : bestIndex;
                }
            }

            return ScanBucket(bucket.Head, minX, maxX, minY, maxY, nodes);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ScanBucket(
            int head,
            double minX,
            double maxX,
            double minY,
            double maxY,
            LetterNode[] nodes)
        {
            // Bucket list is maintained in ascending cleanLetters index order,
            // so the first match is guaranteed to have the lowest index.
            for (int idx = head; idx != -1; idx = nodes[idx].NextInBucket)
            {
                double lx = nodes[idx].X;
                double ly = nodes[idx].Y;
                if (minX <= lx && maxX >= lx && minY <= ly && maxY >= ly)
                {
                    return idx;
                }
            }

            return -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void InsertIntoBucketSpatialIndex(
            int bucketId,
            ref Bucket bucket,
            int nodeIndex,
            LetterNode[] nodes,
            ref SpatialGrid grid)
        {
            if (TryGetGridCell(nodes[nodeIndex].X, nodes[nodeIndex].Y, out int cx, out int cy))
            {
                grid.Insert(bucketId, cx, cy, nodeIndex, nodes);
            }
            else
            {
                nodes[nodeIndex].NextInCell = bucket.OverflowHead;
                bucket.OverflowHead = nodeIndex;
            }
        }

        private static void UpdateBucketSpatialIndex(
            int bucketId,
            ref Bucket bucket,
            int nodeIndex,
            double oldX,
            double oldY,
            double newX,
            double newY,
            LetterNode[] nodes,
            ref SpatialGrid grid)
        {
            bool oldInGrid = TryGetGridCell(oldX, oldY, out int oldCx, out int oldCy);
            bool newInGrid = TryGetGridCell(newX, newY, out int newCx, out int newCy);

            if (oldInGrid && newInGrid && oldCx == newCx && oldCy == newCy)
            {
                return;
            }

            if (!oldInGrid && !newInGrid)
            {
                return;
            }

            if (oldInGrid)
            {
                grid.Remove(bucketId, oldCx, oldCy, nodeIndex, nodes);
            }
            else
            {
                RemoveFromOverflow(ref bucket.OverflowHead, nodeIndex, nodes);
            }

            if (newInGrid)
            {
                grid.Insert(bucketId, newCx, newCy, nodeIndex, nodes);
            }
            else
            {
                nodes[nodeIndex].NextInCell = bucket.OverflowHead;
                bucket.OverflowHead = nodeIndex;
            }
        }

        private static void RemoveFromOverflow(ref int overflowHead, int nodeIndex, LetterNode[] nodes)
        {
            int curr = overflowHead;
            if (curr == -1)
            {
                return;
            }

            if (curr == nodeIndex)
            {
                overflowHead = nodes[nodeIndex].NextInCell;
                nodes[nodeIndex].NextInCell = -1;
                return;
            }

            int prev = curr;
            curr = nodes[curr].NextInCell;
            while (curr != -1)
            {
                if (curr == nodeIndex)
                {
                    nodes[prev].NextInCell = nodes[curr].NextInCell;
                    nodes[curr].NextInCell = -1;
                    return;
                }

                prev = curr;
                curr = nodes[curr].NextInCell;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryGetGridCell(double x, double y, out int cellX, out int cellY)
        {
            double cxd = Math.Floor(x * InvCellSize);
            double cyd = Math.Floor(y * InvCellSize);
            if (cxd >= MinGridCell && cxd <= MaxGridCell && cyd >= MinGridCell && cyd <= MaxGridCell)
            {
                cellX = (int)cxd;
                cellY = (int)cyd;
                return true;
            }

            cellX = 0;
            cellY = 0;
            return false;
        }

        private static bool TryGetCount(IEnumerable<Letter> letters, out int count)
        {
            if (letters is ICollection<Letter> collection)
            {
                count = collection.Count;
                return true;
            }

            if (letters is IReadOnlyCollection<Letter> readOnlyCollection)
            {
                count = readOnlyCollection.Count;
                return true;
            }

            count = 0;
            return false;
        }

        private static void EnsureCapacity<T>(ref T[] array, int requiredLength)
        {
            if (requiredLength <= array.Length)
            {
                return;
            }

            int newSize = array.Length * 2;
            if (newSize < requiredLength)
            {
                newSize = requiredLength;
            }

            var newArray = ArrayPool<T>.Shared.Rent(newSize);
            Array.Copy(array, newArray, array.Length);
            ArrayPool<T>.Shared.Return(array, clearArray: false);
            array = newArray;
        }

        private static int NextPowerOfTwo(int value)
        {
            if (value <= 256)
            {
                return 256;
            }

            if (value >= (1 << 30))
            {
                return 1 << 30;
            }

            int v = value - 1;
            v |= v >> 1;
            v |= v >> 2;
            v |= v >> 4;
            v |= v >> 8;
            v |= v >> 16;
            return v + 1;
        }

        private struct Bucket
        {
            public int Head;
            public int Tail;
            public int OverflowHead;
            public int Count;
            public bool UseGrid;
        }

        private struct LetterNode
        {
            public double X;
            public double Y;
            public int NextInBucket;
            public int NextInCell;
        }

        private struct CellSlot
        {
            public int BucketId;
            public int CellX;
            public int CellY;
            // 0 = empty, -1 = emptied cell (tombstone), > 0 = (headIndex + 1)
            public int Head;
        }

        private struct SpatialGrid
        {
            private CellSlot[] slots;
            private int tableSize;
            private int mask;
            private int occupiedSlots;
            private int liveSlots;
            private int resizeThreshold;

            public bool IsInitialized => slots != null;

            public void Initialize(int estimatedEntries)
            {
                int target = estimatedEntries > (1 << 29)
                    ? (1 << 30)
                    : estimatedEntries + (estimatedEntries >> 1);
                tableSize = NextPowerOfTwo(target);
                mask = tableSize - 1;
                occupiedSlots = 0;
                liveSlots = 0;
                resizeThreshold = (tableSize >> 1) + (tableSize >> 3);
                slots = ArrayPool<CellSlot>.Shared.Rent(tableSize);
                Array.Clear(slots, 0, tableSize);
            }

            public void Dispose()
            {
                if (slots != null)
                {
                    ArrayPool<CellSlot>.Shared.Return(slots, clearArray: false);
                    slots = null;
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static uint HashCell(int bucketId, int cellX, int cellY)
            {
                uint h = unchecked(((uint)bucketId * 0x9E3779B1u) + ((uint)cellX * 0x85EBCA77u) + ((uint)cellY * 0xC2B2AE3Du));
                h ^= h >> 16;
                return h;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int FindCellHead(int bucketId, int cellX, int cellY)
            {
                int slot = (int)(HashCell(bucketId, cellX, cellY) & (uint)mask);
                var localSlots = slots;
                while (true)
                {
                    ref var s = ref localSlots[slot];
                    int head = s.Head;
                    if (head == 0)
                    {
                        return -1;
                    }

                    if (s.BucketId == bucketId && s.CellX == cellX && s.CellY == cellY)
                    {
                        return head > 0 ? head - 1 : -1;
                    }

                    slot = (slot + 1) & mask;
                }
            }

            public void Insert(int bucketId, int cellX, int cellY, int nodeIndex, LetterNode[] nodes)
            {
                if (occupiedSlots >= resizeThreshold)
                {
                    Resize();
                }

                int slot = (int)(HashCell(bucketId, cellX, cellY) & (uint)mask);
                var localSlots = slots;
                while (true)
                {
                    ref var s = ref localSlots[slot];
                    int head = s.Head;
                    if (head == 0)
                    {
                        s.BucketId = bucketId;
                        s.CellX = cellX;
                        s.CellY = cellY;
                        s.Head = nodeIndex + 1;
                        nodes[nodeIndex].NextInCell = -1;
                        occupiedSlots++;
                        liveSlots++;
                        return;
                    }

                    if (s.BucketId == bucketId && s.CellX == cellX && s.CellY == cellY)
                    {
                        if (head == -1)
                        {
                            nodes[nodeIndex].NextInCell = -1;
                            liveSlots++;
                        }
                        else
                        {
                            nodes[nodeIndex].NextInCell = head - 1;
                        }

                        s.Head = nodeIndex + 1;
                        return;
                    }

                    slot = (slot + 1) & mask;
                }
            }

            public void Remove(int bucketId, int cellX, int cellY, int nodeIndex, LetterNode[] nodes)
            {
                int slot = (int)(HashCell(bucketId, cellX, cellY) & (uint)mask);
                var localSlots = slots;
                while (true)
                {
                    ref var s = ref localSlots[slot];
                    int head = s.Head;
                    if (head == 0)
                    {
                        return;
                    }

                    if (s.BucketId == bucketId && s.CellX == cellX && s.CellY == cellY)
                    {
                        if (head <= 0)
                        {
                            return;
                        }

                        int curr = head - 1;
                        if (curr == nodeIndex)
                        {
                            int next = nodes[nodeIndex].NextInCell;
                            if (next == -1)
                            {
                                s.Head = -1;
                                liveSlots--;
                            }
                            else
                            {
                                s.Head = next + 1;
                            }

                            nodes[nodeIndex].NextInCell = -1;
                            return;
                        }

                        int prev = curr;
                        curr = nodes[curr].NextInCell;
                        while (curr != -1)
                        {
                            if (curr == nodeIndex)
                            {
                                nodes[prev].NextInCell = nodes[curr].NextInCell;
                                nodes[curr].NextInCell = -1;
                                return;
                            }

                            prev = curr;
                            curr = nodes[curr].NextInCell;
                        }

                        return;
                    }

                    slot = (slot + 1) & mask;
                }
            }

            private void Resize()
            {
                var oldSlots = slots;
                int oldSize = tableSize;
                int newSize = liveSlots >= (oldSize >> 1) && oldSize < (1 << 30) ? oldSize << 1 : oldSize;
                int newMask = newSize - 1;

                var newSlots = ArrayPool<CellSlot>.Shared.Rent(newSize);
                Array.Clear(newSlots, 0, newSize);

                int newOccupied = 0;
                for (int i = 0; i < oldSize; i++)
                {
                    var entry = oldSlots[i];
                    if (entry.Head <= 0)
                    {
                        continue;
                    }

                    int slot = (int)(HashCell(entry.BucketId, entry.CellX, entry.CellY) & (uint)newMask);
                    while (newSlots[slot].Head != 0)
                    {
                        slot = (slot + 1) & newMask;
                    }

                    newSlots[slot] = entry;
                    newOccupied++;
                }

                ArrayPool<CellSlot>.Shared.Return(oldSlots, clearArray: false);
                slots = newSlots;
                tableSize = newSize;
                mask = newMask;
                occupiedSlots = newOccupied;
                liveSlots = newOccupied;
                resizeThreshold = (newSize >> 1) + (newSize >> 3);
            }
        }
    }
}
