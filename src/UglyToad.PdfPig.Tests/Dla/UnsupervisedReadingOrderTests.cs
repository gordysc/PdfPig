namespace UglyToad.PdfPig.Tests.Dla
{
    using PdfFonts;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using UglyToad.PdfPig.Content;
    using UglyToad.PdfPig.Core;
    using UglyToad.PdfPig.DocumentLayoutAnalysis;
    using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
    using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
    using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

    public class UnsupervisedReadingOrderTests
    {
        [Fact]
        public void ReadingOrderOrdersItemsOnTheSameRowContents()
        {
            TextBlock leftTextBlock = CreateFakeTextBlock(new PdfRectangle(new PdfPoint(0, 0), new PdfPoint(10, 10)));
            TextBlock rightTextBlock = CreateFakeTextBlock(new PdfRectangle(new PdfPoint(100, 0), new PdfPoint(110, 10)));

            // We deliberately submit in the wrong order
            var textBlocks = new List<TextBlock>() { rightTextBlock, leftTextBlock };

            var unsupervisedReadingOrderDetector = new UnsupervisedReadingOrderDetector(5, UnsupervisedReadingOrderDetector.SpatialReasoningRules.RowWise);
            var orderedBlocks = unsupervisedReadingOrderDetector.Get(textBlocks);

            var ordered = orderedBlocks.OrderBy(x => x.ReadingOrder).ToList();
            Assert.Equal(0, ordered[0].BoundingBox.Left);
            Assert.Equal(100, ordered[1].BoundingBox.Left);
        }


        [Fact]
        public void DocumentTest()
        {
            var title = CreateFakeTextBlock(new PdfRectangle(new PdfPoint(x: 42.6, y: 709.06), new PdfPoint(x: 42.6, y: 709.06)));
            var line1_Left = CreateFakeTextBlock(new PdfRectangle(new PdfPoint(x: 42.6, y: 668.86), new PdfPoint(x: 42.6, y: 668.86)));
            var line1_Right = CreateFakeTextBlock(new PdfRectangle(new PdfPoint(x: 302.21, y: 668.86), new PdfPoint(x: 302.21, y: 668.86)));
            var line2_Left = CreateFakeTextBlock(new PdfRectangle(new PdfPoint(x: 42.6, y: 608.26), new PdfPoint(x: 42.6, y: 608.26)));
            var line2_Taller_Right = CreateFakeTextBlock(new PdfRectangle(new PdfPoint(x: 302.21, y: 581.35), new PdfPoint(x: 302.21, y: 581.35)));
            var line3 = CreateFakeTextBlock(new PdfRectangle(new PdfPoint(x: 42.6, y: 515.83), new PdfPoint(x: 42.6, y: 515.83)));
            var line4_left = CreateFakeTextBlock(new PdfRectangle(new PdfPoint(x: 42.6, y: 490.27), new PdfPoint(x: 42.6, y: 490.27)));
            var line4_right = CreateFakeTextBlock(new PdfRectangle(new PdfPoint(x: 302.21, y: 491.59), new PdfPoint(x: 302.21, y: 491.59)));

            // We deliberately submit in the wrong order
            var textBlocks = new List<TextBlock>() { title, line4_left, line2_Taller_Right, line4_right, line1_Right, line1_Left, line3, line2_Left };

            var unsupervisedReadingOrderDetector = new UnsupervisedReadingOrderDetector(5, UnsupervisedReadingOrderDetector.SpatialReasoningRules.RowWise);
            var orderedBlocks = unsupervisedReadingOrderDetector.Get(textBlocks);

            var ordered = orderedBlocks.OrderBy(x => x.ReadingOrder).ToList();
            Assert.Equal(title.BoundingBox, ordered[0].BoundingBox);
            Assert.Equal(line1_Left.BoundingBox, ordered[1].BoundingBox);
            Assert.Equal(line1_Right.BoundingBox, ordered[2].BoundingBox);
            Assert.Equal(line2_Left.BoundingBox, ordered[3].BoundingBox);
            Assert.Equal(line2_Taller_Right.BoundingBox, ordered[4].BoundingBox);
            Assert.Equal(line3.BoundingBox, ordered[5].BoundingBox);
            Assert.Equal(line4_left.BoundingBox, ordered[6].BoundingBox);
            Assert.Equal(line4_right.BoundingBox, ordered[7].BoundingBox);
        }

        [Theory]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.ColumnWise, true)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.ColumnWise, false)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.RowWise, true)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.RowWise, false)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.Basic, true)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.Basic, false)]
        public void TieBreakingSelectsLowestBlockIndexFirst(
            UnsupervisedReadingOrderDetector.SpatialReasoningRules rule,
            bool useRenderingOrder)
        {
            var rect = new PdfRectangle(10, 10, 50, 30);
            var blocks = Enumerable.Range(0, 70)
                .Select(_ => CreateFakeTextBlock(rect, textSequence: 7))
                .ToList();

            var detector = new UnsupervisedReadingOrderDetector(5, rule, useRenderingOrder);
            var result = detector.Get(blocks).ToList();

            Assert.Equal(blocks.Count, result.Count);
            for (int i = 0; i < blocks.Count; i++)
            {
                Assert.Same(blocks[i], result[i]);
                Assert.Equal(i, result[i].ReadingOrder);
            }
        }

        [Fact]
        public void RenderingOrderFallbackUsesAverageTextSequenceAcrossAllLetters()
        {
            var rect = new PdfRectangle(10, 10, 50, 30);
            // Averages: blockA = (10 + 20) / 2 = 15, blockB = (1 + 2 + 3) / 3 = 2, blockC = (5 + 15) / 2 = 10
            var blockA = CreateMultiLetterTextBlock(rect, new[] { new[] { 10 }, new[] { 20 } });
            var blockB = CreateMultiLetterTextBlock(rect, new[] { new[] { 1, 2, 3 } });
            var blockC = CreateMultiLetterTextBlock(rect, new[] { new[] { 5, 15 } });
            var blocks = new List<TextBlock> { blockA, blockB, blockC };

            var withRendering = new UnsupervisedReadingOrderDetector(5, UnsupervisedReadingOrderDetector.SpatialReasoningRules.ColumnWise, useRenderingOrder: true);
            var orderedWithRendering = withRendering.Get(blocks).ToList();
            Assert.Equal(new[] { blockB, blockC, blockA }, orderedWithRendering);
            Assert.Equal(new[] { 0, 1, 2 }, orderedWithRendering.Select(b => b.ReadingOrder).ToArray());

            var withoutRendering = new UnsupervisedReadingOrderDetector(5, UnsupervisedReadingOrderDetector.SpatialReasoningRules.ColumnWise, useRenderingOrder: false);
            var orderedWithoutRendering = withoutRendering.Get(blocks).ToList();
            Assert.Equal(new[] { blockA, blockB, blockC }, orderedWithoutRendering);
        }

        [Fact]
        public void LazyEnumerationAndSmallInputsPreserveSemantics()
        {
            var detector = UnsupervisedReadingOrderDetector.Instance;

            Assert.Empty(detector.Get(Array.Empty<TextBlock>()));

            var single = CreateFakeTextBlock(new PdfRectangle(0, 0, 10, 10), textSequence: 1);
            var singleResult = detector.Get(new[] { single }).ToList();
            Assert.Single(singleResult);
            Assert.Same(single, singleResult[0]);
            Assert.Equal(0, single.ReadingOrder);

            var blocks = new List<TextBlock>
            {
                CreateFakeTextBlock(new PdfRectangle(200, 100, 220, 110), textSequence: 3),
                CreateFakeTextBlock(new PdfRectangle(0, 100, 20, 110), textSequence: 1),
                CreateFakeTextBlock(new PdfRectangle(100, 100, 120, 110), textSequence: 2)
            };

            var lazySequence = detector.Get(blocks);
            Assert.All(blocks, b => Assert.Equal(-1, b.ReadingOrder));

            var firstTwo = lazySequence.Take(2).ToList();
            Assert.Equal(2, firstTwo.Count);
            Assert.Same(blocks[1], firstTwo[0]);
            Assert.Same(blocks[2], firstTwo[1]);
            Assert.Equal(0, blocks[1].ReadingOrder);
            Assert.Equal(1, blocks[2].ReadingOrder);
            Assert.Equal(-1, blocks[0].ReadingOrder);
        }

        [Theory]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.ColumnWise, true, 5.0)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.ColumnWise, false, 5.0)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.RowWise, true, 5.0)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.RowWise, false, 5.0)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.Basic, true, 5.0)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.Basic, false, 5.0)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.ColumnWise, true, 0.0)]
        [InlineData(UnsupervisedReadingOrderDetector.SpatialReasoningRules.RowWise, false, -1.0)]
        public void RotatedOverlappingAndDenseBlocksMatchReferenceAlgorithm(
            UnsupervisedReadingOrderDetector.SpatialReasoningRules rule,
            bool useRenderingOrder,
            double tolerance)
        {
            var rng = new Random(12345);
            // 135 blocks crosses multiple 64-bit bitmatrix word boundaries (64, 128)
            var blocks = new List<TextBlock>(135);

            // 1. Dense overlapping grid with deliberate rendering-order vs spatial conflicts (cycles)
            for (int r = 0; r < 15; r++)
            {
                for (int c = 0; c < 7; c++)
                {
                    double x = c * 22.0 + (rng.NextDouble() - 0.5) * 10.0;
                    double y = (15 - r) * 14.0 + (rng.NextDouble() - 0.5) * 10.0;
                    double w = rng.Next(4) == 0 ? 0.0 : 12.0 + rng.NextDouble() * 16.0;
                    double h = rng.Next(4) == 0 ? 0.0 : 8.0 + rng.NextDouble() * 12.0;
                    var rect = new PdfRectangle(x, y, x + w, y + h);
                    int seq = rng.Next(0, 40); // Intentional ties and reversals
                    blocks.Add(CreateFakeTextBlock(rect, seq));
                }
            }

            // 2. Rotated blocks where PdfRectangle.Left > Right or Bottom > Top
            for (int i = 0; i < 30; i++)
            {
                double cx = rng.NextDouble() * 160.0;
                double cy = rng.NextDouble() * 220.0;
                PdfRectangle rotated;
                switch (i % 3)
                {
                    case 0: // 90-degree orientation (Left > Right, Bottom > Top)
                        rotated = new PdfRectangle(
                            new PdfPoint(cx + 15, cy + 25),
                            new PdfPoint(cx + 15, cy),
                            new PdfPoint(cx, cy + 25),
                            new PdfPoint(cx, cy));
                        break;
                    case 1: // 180-degree orientation
                        rotated = new PdfRectangle(
                            new PdfPoint(cx + 20, cy),
                            new PdfPoint(cx, cy),
                            new PdfPoint(cx + 20, cy + 12),
                            new PdfPoint(cx, cy + 12));
                        break;
                    default: // Exact tolerance boundary overlaps
                        rotated = new PdfRectangle(cx, cy, cx + 5.0, cy + 5.0);
                        break;
                }

                blocks.Add(CreateFakeTextBlock(rotated, rng.Next(0, 40)));
            }

            var detector = new UnsupervisedReadingOrderDetector(tolerance, rule, useRenderingOrder);
            var actual = detector.Get(blocks).ToList();
            var expected = ReferenceGet(blocks, tolerance, rule, useRenderingOrder);

            Assert.Equal(expected.Count, actual.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.Same(expected[i], actual[i]);
                Assert.Equal(i, actual[i].ReadingOrder);
            }
        }

        [Theory]
        [InlineData("90 180 270 rotated.pdf")]
        [InlineData("complex rotated.pdf")]
        [InlineData("Random 2 Columns Lists Hyph - Justified.pdf")]
        public void RealPdfDocumentsMatchReferenceAlgorithm(string fileName)
        {
            using var document = PdfDocument.Open(DlaHelper.GetDocumentPath(fileName));
            var allBlocks = new List<TextBlock>();
            foreach (var page in document.GetPages())
            {
                var words = NearestNeighbourWordExtractor.Instance.GetWords(page.Letters);
                allBlocks.AddRange(DocstrumBoundingBoxes.Instance.GetBlocks(words));
            }

            Assert.NotEmpty(allBlocks);

            foreach (var rule in new[]
            {
                UnsupervisedReadingOrderDetector.SpatialReasoningRules.ColumnWise,
                UnsupervisedReadingOrderDetector.SpatialReasoningRules.RowWise,
                UnsupervisedReadingOrderDetector.SpatialReasoningRules.Basic
            })
            {
                foreach (var useRenderingOrder in new[] { true, false })
                {
                    var detector = new UnsupervisedReadingOrderDetector(5, rule, useRenderingOrder);
                    var actual = detector.Get(allBlocks).ToList();
                    var expected = ReferenceGet(allBlocks, 5, rule, useRenderingOrder);

                    Assert.Equal(expected.Count, actual.Count);
                    for (int i = 0; i < expected.Count; i++)
                    {
                        Assert.Same(expected[i], actual[i]);
                        Assert.Equal(i, actual[i].ReadingOrder);
                    }
                }
            }
        }

        private static List<TextBlock> ReferenceGet(
            IReadOnlyList<TextBlock> textBlocks,
            double t,
            UnsupervisedReadingOrderDetector.SpatialReasoningRules rule,
            bool useRenderingOrder)
        {
            var graph = new Dictionary<int, List<int>>(textBlocks.Count);
            for (int i = 0; i < textBlocks.Count; i++)
            {
                graph.Add(i, new List<int>());
            }

            for (int i = 0; i < textBlocks.Count; i++)
            {
                var a = textBlocks[i];
                for (int j = 0; j < textBlocks.Count; j++)
                {
                    if (i == j) continue;
                    var b = textBlocks[j];

                    bool before = rule switch
                    {
                        UnsupervisedReadingOrderDetector.SpatialReasoningRules.ColumnWise => ReferenceBeforeVertical(a, b, t),
                        UnsupervisedReadingOrderDetector.SpatialReasoningRules.RowWise => ReferenceBeforeHorizontal(a, b, t),
                        _ => ReferenceBeforeBasic(a, b, t)
                    };

                    if (!before && useRenderingOrder)
                    {
                        var avgA = a.TextLines.SelectMany(tl => tl.Words).SelectMany(w => w.Letters).Select(l => l.TextSequence).Average();
                        var avgB = b.TextLines.SelectMany(tl => tl.Words).SelectMany(w => w.Letters).Select(l => l.TextSequence).Average();
                        before = avgA < avgB;
                    }

                    if (before)
                    {
                        graph[i].Add(j);
                    }
                }
            }

            var result = new List<TextBlock>(textBlocks.Count);
            while (graph.Count > 0)
            {
                var maxCount = graph.Max(kvp => kvp.Value.Count);
                var current = graph.FirstOrDefault(kvp => kvp.Value.Count == maxCount);
                graph.Remove(current.Key);
                int index = current.Key;

                foreach (var g in graph)
                {
                    g.Value.Remove(index);
                }

                result.Add(textBlocks[index]);
            }

            return result;
        }

        private static bool ReferenceBeforeBasic(TextBlock a, TextBlock b, double t)
        {
            var x = IntervalRelationsHelper.GetRelationX(a.BoundingBox, b.BoundingBox, t);
            var y = IntervalRelationsHelper.GetRelationY(a.BoundingBox, b.BoundingBox, t);
            return x == IntervalRelations.Precedes || y == IntervalRelations.Precedes ||
                   x == IntervalRelations.Meets || y == IntervalRelations.Meets ||
                   x == IntervalRelations.Overlaps || y == IntervalRelations.Overlaps;
        }

        private static bool ReferenceBeforeVertical(TextBlock a, TextBlock b, double t)
        {
            var x = IntervalRelationsHelper.GetRelationX(a.BoundingBox, b.BoundingBox, t);
            var y = IntervalRelationsHelper.GetRelationY(a.BoundingBox, b.BoundingBox, t);
            bool yBefore = y == IntervalRelations.Precedes || y == IntervalRelations.Meets || y == IntervalRelations.Overlaps;
            return x == IntervalRelations.Precedes ||
                   x == IntervalRelations.Meets ||
                   (x == IntervalRelations.Overlaps && yBefore) ||
                   (yBefore && (x == IntervalRelations.Precedes || x == IntervalRelations.Meets || x == IntervalRelations.Overlaps ||
                                x == IntervalRelations.Starts || x == IntervalRelations.FinishesI || x == IntervalRelations.Equals ||
                                x == IntervalRelations.During || x == IntervalRelations.DuringI || x == IntervalRelations.Finishes ||
                                x == IntervalRelations.StartsI || x == IntervalRelations.OverlapsI));
        }

        private static bool ReferenceBeforeHorizontal(TextBlock a, TextBlock b, double t)
        {
            var x = IntervalRelationsHelper.GetRelationX(a.BoundingBox, b.BoundingBox, t);
            var y = IntervalRelationsHelper.GetRelationY(a.BoundingBox, b.BoundingBox, t);
            bool xBefore = x == IntervalRelations.Precedes || x == IntervalRelations.Meets || x == IntervalRelations.Overlaps;
            return y == IntervalRelations.Precedes ||
                   y == IntervalRelations.Meets ||
                   (y == IntervalRelations.Overlaps && xBefore) ||
                   (xBefore && (y == IntervalRelations.Precedes || y == IntervalRelations.Meets || y == IntervalRelations.Overlaps ||
                                y == IntervalRelations.Starts || y == IntervalRelations.FinishesI || y == IntervalRelations.Equals ||
                                y == IntervalRelations.During || y == IntervalRelations.DuringI || y == IntervalRelations.Finishes ||
                                y == IntervalRelations.StartsI || y == IntervalRelations.OverlapsI));
        }

        private static TextBlock CreateFakeTextBlock(PdfRectangle boundingBox, int textSequence = 0)
        {
            var letter = new Letter("a",
                boundingBox,
                boundingBox,
                boundingBox.BottomLeft,
                boundingBox.BottomRight,
                10, 1, (FontDetails)null, TextRenderingMode.NeitherClip, null, null, 0, textSequence);// These don't matter
            var leftTextBlock = new TextBlock(new[] { new TextLine(new[] { new Word(new[] { letter }) }) });
            return leftTextBlock;
        }

        private static TextBlock CreateMultiLetterTextBlock(PdfRectangle boundingBox, int[][] lineWordSequences)
        {
            var lines = new List<TextLine>(lineWordSequences.Length);
            foreach (var sequences in lineWordSequences)
            {
                var letters = sequences
                    .Select(seq => new Letter("a",
                        boundingBox,
                        boundingBox,
                        boundingBox.BottomLeft,
                        boundingBox.BottomRight,
                        10, 1, (FontDetails)null, TextRenderingMode.NeitherClip, null, null, 0, seq))
                    .ToArray();
                lines.Add(new TextLine(new[] { new Word(letters) }));
            }

            return new TextBlock(lines);
        }
    }
}
