namespace UglyToad.PdfPig.Tests.Dla
{
    using UglyToad.PdfPig.Content;
    using UglyToad.PdfPig.Core;
    using UglyToad.PdfPig.DocumentLayoutAnalysis;
    using UglyToad.PdfPig.Graphics.Colors;
    using UglyToad.PdfPig.PdfFonts;

    public class DuplicateOverlappingTextProcessorTests
    {
        private static readonly FontDetails DefaultFont = new FontDetails("Helvetica", false, 400, false);

        private static Letter CreateLetter(
            string value,
            double x,
            double y,
            double width = 6.0,
            double height = 10.0,
            FontDetails font = null,
            int textSequence = 0)
        {
            var bbox = new PdfRectangle(x, y, x + width, y + height);
            return new Letter(
                value,
                bbox,
                bbox,
                bbox.BottomLeft,
                bbox.BottomRight,
                width,
                10,
                font ?? DefaultFont,
                TextRenderingMode.Fill,
                GrayColor.Black,
                GrayColor.Black,
                10,
                textSequence);
        }

        private static List<Letter> CreateGridPromotingFillers(string value, int count = 12, double startX = 500.0, FontDetails font = null)
        {
            var fillers = new List<Letter>(count);
            for (int i = 0; i < count; i++)
            {
                fillers.Add(CreateLetter(value, startX + i * 50.0, 500.0, width: 6.0, font: font, textSequence: i));
            }

            return fillers;
        }

        private static IReadOnlyList<Letter> ReferenceGet(IEnumerable<Letter> letters)
        {
            if (letters?.Any() != true)
            {
                return letters?.ToList();
            }

            var duplicateIndex = new Dictionary<(string, string), List<int>>();
            var cleanLetters = new List<Letter>();

            foreach (var letter in letters)
            {
                bool addLetter = true;
                int duplicatesOverlappingIndex = -1;

                var key = (letter.Value, letter.FontName);
                if (duplicateIndex.TryGetValue(key, out var candidateIndices))
                {
                    double tolerance = letter.BoundingBox.Width / (letter.Value.Length == 0 ? 1 : letter.Value.Length) / 3.0;
                    double minX = letter.BoundingBox.BottomLeft.X - tolerance;
                    double maxX = letter.BoundingBox.BottomLeft.X + tolerance;
                    double minY = letter.BoundingBox.BottomLeft.Y - tolerance;
                    double maxY = letter.BoundingBox.BottomLeft.Y + tolerance;

                    for (int ci = 0; ci < candidateIndices.Count; ci++)
                    {
                        int idx = candidateIndices[ci];
                        var l = cleanLetters[idx];
                        if (minX <= l.BoundingBox.BottomLeft.X &&
                            maxX >= l.BoundingBox.BottomLeft.X &&
                            minY <= l.BoundingBox.BottomLeft.Y &&
                            maxY >= l.BoundingBox.BottomLeft.Y)
                        {
                            addLetter = false;
                            duplicatesOverlappingIndex = idx;
                            break;
                        }
                    }
                }

                if (addLetter)
                {
                    int newIndex = cleanLetters.Count;
                    cleanLetters.Add(letter);

                    if (!duplicateIndex.TryGetValue(key, out var list))
                    {
                        list = new List<int>();
                        duplicateIndex[key] = list;
                    }
                    list.Add(newIndex);
                }
                else if (duplicatesOverlappingIndex != -1)
                {
                    cleanLetters[duplicatesOverlappingIndex] = letter.AsBold();
                }
            }

            return cleanLetters;
        }

        private static void AssertLettersIdentical(IReadOnlyList<Letter> expected, IReadOnlyList<Letter> actual)
        {
            Assert.Equal(expected.Count, actual.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.Equal(expected[i].Value, actual[i].Value);
                Assert.Equal(expected[i].FontName, actual[i].FontName);
                Assert.Equal(expected[i].FontDetails?.IsBold, actual[i].FontDetails?.IsBold);
                Assert.Equal(expected[i].BoundingBox, actual[i].BoundingBox);
                Assert.Equal(expected[i].TextSequence, actual[i].TextSequence);
            }
        }

        [Fact]
        public void NullAndEmptyInputs()
        {
            Assert.Null(DuplicateOverlappingTextProcessor.Get(null));
            Assert.Empty(DuplicateOverlappingTextProcessor.Get(Array.Empty<Letter>()));
            Assert.Empty(DuplicateOverlappingTextProcessor.Get(new List<Letter>()));
            Assert.Empty(DuplicateOverlappingTextProcessor.Get(Enumerable.Empty<Letter>()));
        }

        [Fact]
        public void EnumeratesInputSequenceOnlyOnce()
        {
            int enumerations = 0;
            IEnumerable<Letter> SinglePass()
            {
                enumerations++;
                yield return CreateLetter("A", 10, 10, textSequence: 1);
                yield return CreateLetter("A", 10.5, 10, textSequence: 2);
            }

            var result = DuplicateOverlappingTextProcessor.Get(SinglePass());

            Assert.Equal(1, enumerations);
            var single = Assert.Single(result);
            Assert.True(single.FontDetails.IsBold);
            Assert.Equal(2, single.TextSequence);
        }

        [Theory]
        [InlineData(15.5, 10.0, 16.5, 10.0, true)]    // Straddles X = 16 boundary within tolerance (2.0)
        [InlineData(10.0, 15.5, 10.0, 16.5, true)]    // Straddles Y = 16 boundary within tolerance (2.0)
        [InlineData(15.5, 15.5, 16.5, 16.5, true)]    // Straddles diagonal corner (16, 16) within tolerance (2.0)
        [InlineData(-0.5, -0.5, 0.5, 0.5, true)]      // Straddles origin (0, 0) across negative/positive cells
        [InlineData(-16.5, 10.0, -15.5, 10.0, true)]  // Straddles negative X = -16 boundary
        [InlineData(14.0, 10.0, 16.0, 10.0, true)]    // Exact inclusive boundary: |16.0 - 14.0| == tolerance (2.0)
        [InlineData(13.99, 10.0, 16.0, 10.0, false)]  // Just outside tolerance (2.01 > 2.0) across cell boundary
        public void CellBoundaryDuplicateDetection(double x1, double y1, double x2, double y2, bool expectDuplicate)
        {
            var letters = CreateGridPromotingFillers("A");
            letters.Add(CreateLetter("A", x1, y1, width: 6.0, textSequence: 100));
            letters.Add(CreateLetter("A", x2, y2, width: 6.0, textSequence: 101));

            var expected = ReferenceGet(letters);
            var actual = DuplicateOverlappingTextProcessor.Get(letters);

            AssertLettersIdentical(expected, actual);
            if (expectDuplicate)
            {
                Assert.Equal(letters.Count - 1, actual.Count);
                Assert.True(actual[actual.Count - 1].FontDetails.IsBold);
                Assert.Equal(101, actual[actual.Count - 1].TextSequence);
            }
            else
            {
                Assert.Equal(letters.Count, actual.Count);
                Assert.False(actual[actual.Count - 1].FontDetails.IsBold);
            }
        }

        [Fact]
        public void TripleOverlappingLettersShiftingAcrossCellBoundary()
        {
            // Bucket is promoted into the spatial grid before the triple arrives.
            var letters = CreateGridPromotingFillers("B");

            // 1st copy in cell (0, 0) at x = 15.5 (width = 6 -> tolerance = 2.0)
            letters.Add(CreateLetter("B", 15.5, 10.0, width: 6.0, textSequence: 100));
            // 2nd copy in cell (1, 0) at x = 16.5: overlaps 1st (|16.5 - 15.5| = 1.0 <= 2.0),
            // replaces it via AsBold() and shifts the stored BottomLeft across X = 16 into cell (1, 0).
            letters.Add(CreateLetter("B", 16.5, 10.0, width: 6.0, textSequence: 101));
            // 3rd copy in cell (1, 0) at x = 18.2: query range [16.2, 20.2] ONLY visits cell (1, 0).
            // Must find the shifted entry at x = 16.5 (|18.2 - 16.5| = 1.7 <= 2.0).
            letters.Add(CreateLetter("B", 18.2, 10.0, width: 6.0, textSequence: 102));
            // 4th copy back in cell (0, 0) at x = 14.0: must NOT match the shifted entry (now at 18.2),
            // and also exercises re-inserting into the emptied cell (0, 0).
            letters.Add(CreateLetter("B", 14.0, 10.0, width: 6.0, textSequence: 103));
            // 5th copy overlapping the 4th in cell (0, 0) to confirm cell (0, 0) remains queryable.
            letters.Add(CreateLetter("B", 14.5, 10.0, width: 6.0, textSequence: 104));

            var expected = ReferenceGet(letters);
            var actual = DuplicateOverlappingTextProcessor.Get(letters);

            AssertLettersIdentical(expected, actual);
            Assert.Equal(12 + 2, actual.Count);
            Assert.Equal(102, actual[12].TextSequence);
            Assert.True(actual[12].FontDetails.IsBold);
            Assert.Equal(18.2, actual[12].BoundingBox.BottomLeft.X);
            Assert.Equal(104, actual[13].TextSequence);
            Assert.True(actual[13].FontDetails.IsBold);
        }

        [Fact]
        public void LowestIndexTieBreakingAcrossDifferentCells()
        {
            var letters = CreateGridPromotingFillers("C");

            // Earlier (lower-index) letter is placed in cell (1, 0), which is visited AFTER cell (0, 0)
            // in the nested (cy, cx) loop.
            letters.Add(CreateLetter("C", 16.5, 10.0, width: 1.5, textSequence: 200)); // index 12 (cell 1, 0)
            letters.Add(CreateLetter("C", 15.5, 10.0, width: 1.5, textSequence: 201)); // index 13 (cell 0, 0)

            // Incoming letter at x = 16.0 with width = 6.0 (tolerance = 2.0) overlaps BOTH index 12 and index 13.
            // Must replace the lowest-index match (index 12), leaving index 13 untouched.
            letters.Add(CreateLetter("C", 16.0, 10.0, width: 6.0, textSequence: 202));

            var expected = ReferenceGet(letters);
            var actual = DuplicateOverlappingTextProcessor.Get(letters);

            AssertLettersIdentical(expected, actual);
            Assert.Equal(14, actual.Count);
            Assert.Equal(202, actual[12].TextSequence);
            Assert.True(actual[12].FontDetails.IsBold);
            Assert.Equal(201, actual[13].TextSequence);
            Assert.False(actual[13].FontDetails.IsBold);
        }

        [Fact]
        public void LowestIndexTieBreakingWithinSameCell()
        {
            var letters = CreateGridPromotingFillers("D");

            // Both letters lie in cell (0, 0), spaced 3.0 apart so they don't overlap each other (tolerance 0.5).
            letters.Add(CreateLetter("D", 2.0, 5.0, width: 1.5, textSequence: 300)); // index 12
            letters.Add(CreateLetter("D", 5.0, 5.0, width: 1.5, textSequence: 301)); // index 13

            // Incoming letter at x = 3.5 with width = 9.0 (tolerance = 3.0) overlaps both index 12 and index 13.
            letters.Add(CreateLetter("D", 3.5, 5.0, width: 9.0, textSequence: 302));

            var expected = ReferenceGet(letters);
            var actual = DuplicateOverlappingTextProcessor.Get(letters);

            AssertLettersIdentical(expected, actual);
            Assert.Equal(14, actual.Count);
            Assert.Equal(302, actual[12].TextSequence);
            Assert.True(actual[12].FontDetails.IsBold);
            Assert.Equal(301, actual[13].TextSequence);
            Assert.False(actual[13].FontDetails.IsBold);
        }

        [Fact]
        public void GiantWidthGlyphFallsBackToBucketScan()
        {
            // Spread 20 letters across x = 0..950 so the bucket is promoted to the grid.
            var letters = new List<Letter>();
            for (int i = 0; i < 20; i++)
            {
                letters.Add(CreateLetter("W", i * 50.0, 100.0, width: 6.0, textSequence: i));
            }

            // Giant watermark glyph: width = 900 -> tolerance = 300 (spans ~38x38 = 1,444 cells >> MaxGridQueryCells).
            // Positioned at (450, 100), so its tolerance [150, 750] covers indices 3..15.
            // Must fall back to bucket scan and match the lowest-index letter: index 3 (x = 150).
            letters.Add(CreateLetter("W", 450.0, 100.0, width: 900.0, height: 200.0, textSequence: 999));

            var expected = ReferenceGet(letters);
            var actual = DuplicateOverlappingTextProcessor.Get(letters);

            AssertLettersIdentical(expected, actual);
            Assert.Equal(20, actual.Count);
            Assert.Equal(999, actual[3].TextSequence);
            Assert.True(actual[3].FontDetails.IsBold);
            Assert.False(actual[2].FontDetails.IsBold);
            Assert.False(actual[4].FontDetails.IsBold);
        }

        [Fact]
        public void HandlesSpecialValuesZeroWidthEmptyStringAndExtremeCoordinates()
        {
            var letters = CreateGridPromotingFillers("X");

            // Zero-width glyph (tolerance = 0): matches only exact identical BottomLeft.
            letters.Add(CreateLetter("X", 20.0, 20.0, width: 0.0, textSequence: 100));
            letters.Add(CreateLetter("X", 20.0001, 20.0, width: 0.0, textSequence: 101));
            letters.Add(CreateLetter("X", 20.0, 20.0, width: 0.0, textSequence: 102));

            // NaN coordinates: must not match anything or throw.
            letters.Add(CreateLetter("X", double.NaN, 10.0, width: 6.0, textSequence: 103));
            letters.Add(CreateLetter("X", double.NaN, 10.0, width: 6.0, textSequence: 104));

            // Extreme coordinates beyond int cell range (routed to overflow list).
            letters.Add(CreateLetter("X", 1e14, 1e14, width: 6.0, textSequence: 105));
            letters.Add(CreateLetter("X", 1e14 + 1.0, 1e14 + 0.5, width: 6.0, textSequence: 106));

            // Empty string value and multi-character ligature.
            letters.Add(CreateLetter("", 30.0, 30.0, width: 6.0, textSequence: 107));
            letters.Add(CreateLetter("", 31.5, 30.0, width: 6.0, textSequence: 108));
            letters.Add(CreateLetter("fi", 40.0, 40.0, width: 6.0, textSequence: 109));
            letters.Add(CreateLetter("fi", 41.5, 40.0, width: 6.0, textSequence: 110)); // tol = 6/2/3 = 1.0 -> no match
            letters.Add(CreateLetter("fi", 40.9, 40.0, width: 6.0, textSequence: 111)); // tol = 1.0 -> match

            var expected = ReferenceGet(letters);
            var actual = DuplicateOverlappingTextProcessor.Get(letters);

            AssertLettersIdentical(expected, actual);
        }

        [Fact]
        public void MatchesReferenceOnRandomizedDenseClusters()
        {
            var rng = new Random(12345);
            var fonts = new[]
            {
                new FontDetails("Helvetica", false, 400, false),
                new FontDetails("Times", false, 400, false),
                new FontDetails(null, false, 400, false)
            };
            string[] values = { "0", "1", "a", " ", "fi", "" };

            var letters = new List<Letter>(1500);
            for (int i = 0; i < 1500; i++)
            {
                string val = values[rng.Next(values.Length)];
                var font = fonts[rng.Next(fonts.Length)];
                // Cluster coordinates around cell boundaries (-32..64) so frequent overlaps,
                // multi-cell queries, tie-breaks, and cross-cell bold shifts occur.
                double x = rng.NextDouble() * 96.0 - 32.0;
                double y = rng.NextDouble() * 96.0 - 32.0;
                double width = rng.Next(40) == 0
                    ? rng.NextDouble() * 200.0 // occasional huge glyph triggering fallback
                    : rng.NextDouble() * 12.0;

                letters.Add(CreateLetter(val, x, y, width, 10.0, font, textSequence: i));
            }

            var expected = ReferenceGet(letters);
            var actual = DuplicateOverlappingTextProcessor.Get(letters);

            AssertLettersIdentical(expected, actual);
        }

        [SkippableFact]
        public void MatchesReferenceOnFseprd1102849()
        {
            string path = DlaHelper.GetDocumentPath("fseprd1102849.pdf");
            Skip.IfNot(File.Exists(path), $"Test document not found: {path}");

            using var document = PdfDocument.Open(path);
            var letters = document.GetPage(1).Letters;

            var expected = ReferenceGet(letters);
            var actual = DuplicateOverlappingTextProcessor.Get(letters);

            AssertLettersIdentical(expected, actual);
        }
    }
}
