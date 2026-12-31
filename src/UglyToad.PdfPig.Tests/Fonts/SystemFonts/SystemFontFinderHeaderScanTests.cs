namespace UglyToad.PdfPig.Tests.Fonts.SystemFonts
{
    using System;
    using System.Buffers.Binary;
    using System.Collections.Concurrent;
    using System.IO;
    using System.Reflection;
    using System.Text;
    using PdfPig.Fonts.SystemFonts;
    using PdfPig.Fonts.TrueType;
    using PdfPig.Fonts.TrueType.Parser;
    using UglyToad.PdfPig.Tests.Fonts.TrueType;
    using static UglyToad.PdfPig.Tests.Fonts.TestFontPrograms;

    public class SystemFontFinderHeaderScanTests
    {
        [Theory]
        [InlineData("Roboto-Regular")]
        [InlineData("Andada-Regular")]
        [InlineData("PMingLiU")]
        [InlineData("google-simple-doc")]
        public void HeaderOnlyScanMatchesFullNameTableParserAndReadsFractionOfFile(string fontName)
        {
            var bytes = TrueTypeTestHelper.GetFileBytes(fontName);
            var fullNameTable = TrueTypeFontParser.GetNameTable(new TrueTypeDataBytes(bytes));
            var expected = fullNameTable?.GetPostscriptName() ?? fullNameTable?.FontName;

            using var stream = new TrackingMemoryStream(bytes);
            Assert.True(SystemFontFinder.TryReadFontNameFromStream(stream, 0, out var actual));
            Assert.Equal(expected, actual);

            // Header + directory + name table should never read more than the header buffer plus the name table itself.
            var maxExpectedRead = 512 + (long)fullNameTable!.DirectoryTable.Length;
            Assert.True(stream.TotalBytesRead <= maxExpectedRead && stream.TotalBytesRead < bytes.Length,
                $"Expected header-only read to touch <= {maxExpectedRead} bytes (< {bytes.Length}), but read {stream.TotalBytesRead} bytes.");
        }

        [Fact]
        public void HeaderOnlyScanMatchesCollectionFacesWithoutReadingFullPayload()
        {
            var face1 = SingleGlyphFont('A', unicode: true, glyph: 'a', postScriptName: "HeaderScan-First");
            var face2 = SingleGlyphFont('B', unicode: true, glyph: 'o', postScriptName: "HeaderScan-Second");
            // Pad collection payload with a large dummy tail to verify we never read the whole file.
            var collection = FontCollection(face1, face2);
            var padded = new byte[collection.Length + 256 * 1024];
            Buffer.BlockCopy(collection, 0, padded, 0, collection.Length);

            using var stream = new TrackingMemoryStream(padded);

            Assert.True(SystemFontFinder.TryReadCollectionOffsetsFromStream(stream, out var offsets));
            Assert.Equal(2, offsets.Length);

            Assert.True(SystemFontFinder.TryReadFontNameFromStream(stream, offsets[0], out var name0));
            Assert.True(SystemFontFinder.TryReadFontNameFromStream(stream, offsets[1], out var name1));

            Assert.Equal("HeaderScan-First", name0);
            Assert.Equal("HeaderScan-Second", name1);
            Assert.True(stream.TotalBytesRead < 4096,
                $"Expected collection header scan to read <4 KB, but read {stream.TotalBytesRead} bytes.");
        }

        [Fact]
        public void HeaderOnlyScanHandlesFontWithMoreThan31Tables()
        {
            // Build a minimal sfnt with 40 dummy table directory entries + 1 "name" table at the end,
            // forcing the directory read past the initial 512-byte buffer.
            const int dummyTableCount = 40;
            const int totalTables = dummyTableCount + 1;
            int headerAndDirSize = 12 + (totalTables * 16);

            var nameString = Encoding.BigEndianUnicode.GetBytes("ManyTables-PS");
            var nameTable = new byte[6 + 12 + nameString.Length];
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(2, 2), 1); // count
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(4, 2), 18); // stringOffset
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(6, 2), 3); // Windows
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(8, 2), 1); // UnicodeBmp
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(10, 2), 1033); // en-US
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(12, 2), 6); // PostScript name
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(14, 2), (ushort)nameString.Length);
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(16, 2), 0);
            nameString.CopyTo(nameTable.AsSpan(18));

            int nameOffset = headerAndDirSize + 64;
            var sfnt = new byte[nameOffset + nameTable.Length];
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), totalTables);

            for (int i = 0; i < dummyTableCount; i++)
            {
                int entryOff = 12 + (i * 16);
                sfnt[entryOff] = (byte)'z';
                sfnt[entryOff + 1] = (byte)'z';
                sfnt[entryOff + 2] = (byte)('0' + (i / 10));
                sfnt[entryOff + 3] = (byte)('0' + (i % 10));
                BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(entryOff + 8, 4), (uint)headerAndDirSize);
                BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(entryOff + 12, 4), 4);
            }

            int nameEntryOff = 12 + (dummyTableCount * 16);
            sfnt[nameEntryOff] = (byte)'n';
            sfnt[nameEntryOff + 1] = (byte)'a';
            sfnt[nameEntryOff + 2] = (byte)'m';
            sfnt[nameEntryOff + 3] = (byte)'e';
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(nameEntryOff + 8, 4), (uint)nameOffset);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(nameEntryOff + 12, 4), (uint)nameTable.Length);
            nameTable.CopyTo(sfnt.AsSpan(nameOffset));

            using var stream = new MemoryStream(sfnt);
            Assert.True(SystemFontFinder.TryReadFontNameFromStream(stream, 0, out var fontName));
            Assert.Equal("ManyTables-PS", fontName);
        }

        [Fact]
        public void HeaderOnlyScanFallsBackToFontNameWhenPostScriptNameIsAbsent()
        {
            var fullNameBytes = Encoding.BigEndianUnicode.GetBytes("Fallback Full Name");
            var nameTable = new byte[6 + 12 + fullNameBytes.Length];
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(2, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(4, 2), 18);
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(6, 2), 3); // Windows
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(8, 2), 1); // UnicodeBmp
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(10, 2), 409);
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(12, 2), 4); // Full font name
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(14, 2), (ushort)fullNameBytes.Length);
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(16, 2), 0);
            fullNameBytes.CopyTo(nameTable.AsSpan(18));

            var fontBytes = ReplaceTable(Roboto, "name", nameTable);

            var expected = TrueTypeFontParser.GetNameTable(new TrueTypeDataBytes(fontBytes))?.FontName;
            Assert.Equal("Fallback Full Name", expected);

            using var stream = new MemoryStream(fontBytes);
            Assert.True(SystemFontFinder.TryReadFontNameFromStream(stream, 0, out var actual));
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void NegativeMissCacheStoresMissingFontName()
        {
            const string missingName = "PdfPig_Definitely_NonExistent_Font_XYZ_987654";

            var first = SystemFontFinder.Instance.GetTrueTypeFont(missingName);
            Assert.Null(first);

            var cache = (ConcurrentDictionary<string, TrueTypeFont?>)typeof(SystemFontFinder)
                .GetField("Cache", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;

            Assert.True(cache.TryGetValue(missingName, out var cached));
            Assert.Null(cached);

            // Second lookup hits negative cache immediately without allocating.
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var second = SystemFontFinder.Instance.GetTrueTypeFont(missingName);
            var allocAfter = GC.GetAllocatedBytesForCurrentThread();

            Assert.Null(second);
            Assert.Equal(0, allocAfter - allocBefore);
        }

        [SkippableFact]
        public void HeaderOnlyScanMatchesFullParserAcrossInstalledLinuxFonts()
        {
            var fontDirs = new[] { "/usr/share/fonts/liberation", "/usr/share/fonts/Adwaita", "/usr/share/fonts/noto-cjk" };
            var existingDirs = Array.FindAll(fontDirs, Directory.Exists);
            Skip.If(existingDirs.Length == 0, "Skipped because standard Linux test font directories are not installed.");

            int checkedFaces = 0;
            foreach (var dir in existingDirs)
            {
                foreach (var file in Directory.GetFiles(dir))
                {
                    if (file.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
                    {
                        var bytes = File.ReadAllBytes(file);
                        var expectedTable = TrueTypeFontParser.GetNameTable(new TrueTypeDataBytes(bytes));
                        var expected = expectedTable?.GetPostscriptName() ?? expectedTable?.FontName;

                        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
                        Assert.True(SystemFontFinder.TryReadFontNameFromStream(fs, 0, out var actual));
                        Assert.Equal(expected, actual);
                        checkedFaces++;
                    }
                    else if (file.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".otc", StringComparison.OrdinalIgnoreCase))
                    {
                        var bytes = File.ReadAllBytes(file);
                        var data = new TrueTypeDataBytes(bytes);
                        var expectedOffsets = TrueTypeFontParser.ReadCollectionOffsets(data);

                        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
                        Assert.True(SystemFontFinder.TryReadCollectionOffsetsFromStream(fs, out var actualOffsets));
                        Assert.Equal(expectedOffsets.Count, actualOffsets.Length);

                        for (int i = 0; i < expectedOffsets.Count; i++)
                        {
                            Assert.Equal(expectedOffsets[i], actualOffsets[i]);
                            data.Seek(expectedOffsets[i]);
                            var expectedTable = TrueTypeFontParser.GetNameTable(data);
                            var expected = expectedTable?.GetPostscriptName() ?? expectedTable?.FontName;

                            Assert.True(SystemFontFinder.TryReadFontNameFromStream(fs, actualOffsets[i], out var actual));
                            Assert.Equal(expected, actual);
                            checkedFaces++;
                        }
                    }
                }
            }

            Assert.True(checkedFaces > 0);
        }

        private sealed class TrackingMemoryStream : MemoryStream
        {
            public long TotalBytesRead { get; private set; }

            public TrackingMemoryStream(byte[] buffer) : base(buffer, writable: false) { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = base.Read(buffer, offset, count);
                TotalBytesRead += read;
                return read;
            }
        }
    }
}
