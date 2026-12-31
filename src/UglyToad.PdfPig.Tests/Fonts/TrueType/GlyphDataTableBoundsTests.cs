namespace UglyToad.PdfPig.Tests.Fonts.TrueType
{
    using System;
    using System.Collections.Generic;
    using System.Buffers.Binary;
    using PdfPig.Core;
    using PdfPig.Fonts.TrueType;
    using PdfPig.Fonts.TrueType.Parser;

    public class GlyphDataTableBoundsTests
    {
        [Theory]
        [InlineData("Roboto-Regular")]
        [InlineData("Andada-Regular")]
        [InlineData("PMingLiU")]
        [InlineData("google-simple-doc")]
        public void TryGetGlyphBoundsMatchesReadGlyphsWithoutLoadingGlyphs(string fontName)
        {
            var bytes = TrueTypeTestHelper.GetFileBytes(fontName);
            var font = TrueTypeFontParser.Parse(new TrueTypeDataBytes(bytes));

            var glyphTable = font.TableRegister.GlyphTable;
            Assert.NotNull(glyphTable);
            Assert.False(glyphTable.AreGlyphsLoaded);

            var offsets = font.TableRegister.IndexToLocationTable.GlyphOffsets;
            int glyphCount = offsets.Count - 1;

            Assert.False(glyphTable.TryGetGlyphBounds(-1, out _));
            Assert.False(glyphTable.TryGetGlyphBounds(glyphCount, out _));
            Assert.False(glyphTable.TryGetGlyphBounds(int.MaxValue, out _));

            var fastBounds = new PdfRectangle[glyphCount];
            for (int i = 0; i < glyphCount; i++)
            {
                Assert.True(glyphTable.TryGetGlyphBounds(i, out fastBounds[i]));
            }

            // Reading bounds for every glyph must never trigger full outline parsing.
            Assert.False(glyphTable.AreGlyphsLoaded);

            var fullGlyphs = glyphTable.Glyphs;
            Assert.True(glyphTable.AreGlyphsLoaded);
            Assert.Equal(glyphCount, fullGlyphs.Count);

            for (int i = 0; i < glyphCount; i++)
            {
                var expected = offsets[i + 1] <= offsets[i]
                    ? new PdfRectangle(0, 0, 0, 0)
                    : fullGlyphs[i].Bounds;

                Assert.Equal(expected.Left, fastBounds[i].Left);
                Assert.Equal(expected.Bottom, fastBounds[i].Bottom);
                Assert.Equal(expected.Right, fastBounds[i].Right);
                Assert.Equal(expected.Top, fastBounds[i].Top);
            }
        }

        [Fact]
        public void TryGetGlyphBoundsHandlesEmptyZeroContourSimpleCompositeAndInvalidOffsets()
        {
            // Glyph 0: empty (nextOffset == offset)
            // Glyph 1: simple glyph with negative and positive bbox coordinates
            // Glyph 2: zero-contour glyph with non-zero header bbox bytes (must yield 0,0,0,0)
            // Glyph 3: composite glyph referencing glyph 1
            // Glyph 4: out-of-bounds offset (>= glyf.Length), must yield head maxGlyphBounds
            // Glyph 5: truncated tail (< 10 bytes remaining in glyf)
            var simpleGlyph = CompositeInt8OffsetsTests.MakeSimpleSquare(-120, -45, 512, 780);

            var zeroContourGlyph = new byte[12];
            BinaryPrimitives.WriteInt16BigEndian(zeroContourGlyph.AsSpan(0, 2), 0); // contourCount = 0
            BinaryPrimitives.WriteInt16BigEndian(zeroContourGlyph.AsSpan(2, 2), 10);
            BinaryPrimitives.WriteInt16BigEndian(zeroContourGlyph.AsSpan(4, 2), 20);
            BinaryPrimitives.WriteInt16BigEndian(zeroContourGlyph.AsSpan(6, 2), 300);
            BinaryPrimitives.WriteInt16BigEndian(zeroContourGlyph.AsSpan(8, 2), 400);

            var compositeGlyph = new byte[20];
            BinaryPrimitives.WriteInt16BigEndian(compositeGlyph.AsSpan(0, 2), -1); // composite
            BinaryPrimitives.WriteInt16BigEndian(compositeGlyph.AsSpan(2, 2), -50);
            BinaryPrimitives.WriteInt16BigEndian(compositeGlyph.AsSpan(4, 2), -10);
            BinaryPrimitives.WriteInt16BigEndian(compositeGlyph.AsSpan(6, 2), 600);
            BinaryPrimitives.WriteInt16BigEndian(compositeGlyph.AsSpan(8, 2), 820);
            // Component: flags = ArgsAreXAndYValues | Args1And2AreWords (0x0003), glyphIndex = 1, dx = 10, dy = 20
            BinaryPrimitives.WriteUInt16BigEndian(compositeGlyph.AsSpan(10, 2), 0x0003);
            BinaryPrimitives.WriteUInt16BigEndian(compositeGlyph.AsSpan(12, 2), 1);
            BinaryPrimitives.WriteInt16BigEndian(compositeGlyph.AsSpan(14, 2), 10);
            BinaryPrimitives.WriteInt16BigEndian(compositeGlyph.AsSpan(16, 2), 20);

            // Truncated glyph: only 6 bytes at the very end of glyf (contourCount = 1, minX = 11, minY = 22, maxX = 0, maxY = 0)
            var truncatedGlyph = new byte[6];
            BinaryPrimitives.WriteInt16BigEndian(truncatedGlyph.AsSpan(0, 2), 1);
            BinaryPrimitives.WriteInt16BigEndian(truncatedGlyph.AsSpan(2, 2), 11);
            BinaryPrimitives.WriteInt16BigEndian(truncatedGlyph.AsSpan(4, 2), 22);

            var glyf = new List<byte>();
            uint off0 = 0;
            uint off1 = 0;
            glyf.AddRange(simpleGlyph);
            uint off2 = (uint)glyf.Count;
            glyf.AddRange(zeroContourGlyph);
            uint off3 = (uint)glyf.Count;
            glyf.AddRange(compositeGlyph);
            uint off5 = (uint)glyf.Count;
            glyf.AddRange(truncatedGlyph);
            uint glyfEnd = (uint)glyf.Count;

            // Glyph 0: empty [0, 0)
            // Glyph 1: simple [off1, off2)
            // Glyph 2: zero-contour [off2, off3)
            // Glyph 3: composite [off3, off5)
            // Glyph 4: truncated [off5, glyfEnd)
            // Glyph 5: invalid offset >= glyfEnd [glyfEnd, invalidNext)
            uint invalidNext = glyfEnd + 20;
            uint[] loca = [off0, off1, off2, off3, off5, glyfEnd, invalidNext];

            var fontBytes = CompositeInt8OffsetsTests.AssembleSfnt(6, glyf.ToArray(), loca);
            var font = TrueTypeFontParser.Parse(new TrueTypeDataBytes(fontBytes));
            var glyphTable = font.TableRegister.GlyphTable!;

            Assert.False(glyphTable.AreGlyphsLoaded);

            Assert.True(glyphTable.TryGetGlyphBounds(0, out var b0));
            Assert.Equal(new PdfRectangle(0, 0, 0, 0), b0);

            Assert.True(glyphTable.TryGetGlyphBounds(1, out var b1));
            Assert.Equal(new PdfRectangle(-120, -45, 512, 780), b1);

            Assert.True(glyphTable.TryGetGlyphBounds(2, out var b2));
            Assert.Equal(new PdfRectangle(0, 0, 0, 0), b2);

            Assert.True(glyphTable.TryGetGlyphBounds(3, out var b3));
            Assert.Equal(new PdfRectangle(-50, -10, 600, 820), b3);

            Assert.True(glyphTable.TryGetGlyphBounds(4, out var b4));
            Assert.Equal(new PdfRectangle(11, 22, 0, 0), b4);

            Assert.True(glyphTable.TryGetGlyphBounds(5, out var b5));
            Assert.Equal(font.TableRegister.HeaderTable.Bounds, b5);

            Assert.False(glyphTable.TryGetGlyphBounds(-1, out _));
            Assert.False(glyphTable.TryGetGlyphBounds(6, out _));

            // Still never triggered full outline parsing.
            Assert.False(glyphTable.AreGlyphsLoaded);

            // Verify composite path still resolves lazily after bounds checks.
            Assert.True(glyphTable.TryGetGlyphPath(3, out var compositePath));
            Assert.True(glyphTable.AreGlyphsLoaded);
            Assert.Single(compositePath);

            // Compare all non-empty glyphs against eagerly parsed Glyphs[i].Bounds.
            Assert.Equal(glyphTable.Glyphs[1].Bounds, b1);
            Assert.Equal(glyphTable.Glyphs[2].Bounds, b2);
            Assert.Equal(glyphTable.Glyphs[3].Bounds, b3);
            Assert.Equal(glyphTable.Glyphs[4].Bounds, b4);
            Assert.Equal(glyphTable.Glyphs[5].Bounds, b5);
        }
    }
}
