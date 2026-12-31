namespace UglyToad.PdfPig.Tests.Fonts.Cmap
{
    using System;
    using System.Collections.Generic;
    using System.Text;
    using System.Threading.Tasks;
    using PdfFonts;
    using PdfFonts.CidFonts;
    using PdfFonts.Cmap;
    using PdfFonts.Composite;
    using PdfFonts.Parser;
    using PdfPig.Core;
    using PdfPig.Filters;
    using PdfPig.Geometry;
    using PdfPig.Tokenization.Scanner;
    using PdfPig.Tokens;

    public class CMapTests
    {
        [Theory]
        [InlineData("UniCNS-UCS2-H")]
        [InlineData("UniGB-UCS2-H")]
        [InlineData("UniJIS-UCS2-H")]
        [InlineData("UniKS-UCS2-H")]
        [InlineData("Identity-H")]
        [InlineData("Identity-V")]
        [InlineData("GBK-EUC-H")]
        [InlineData("UniCNS-UCS2-V")]
        [InlineData("UniGB-UCS2-V")]
        [InlineData("UniJIS-UCS2-V")]
        [InlineData("UniKS-UCS2-V")]
        public void ConvertToCidMatchesLinearScanOnPredefinedCMaps(string cmapName)
        {
            Assert.True(CMapCache.TryGet(cmapName, StackDepthGuard.Infinite, out var cmap));

            // Check negative and above-16-bit boundary codes plus every 16-bit code.
            Assert.Equal(LinearConvertToCid(cmap, -1), cmap.ConvertToCid(-1));
            Assert.Equal(LinearConvertToCid(cmap, 0x10000), cmap.ConvertToCid(0x10000));

            for (int code = 0; code <= 0xFFFF; code++)
            {
                int expected = LinearConvertToCid(cmap, code);
                int actual = cmap.ConvertToCid(code);
                if (expected != actual)
                {
                    Assert.Fail($"CMap {cmapName} mismatch for code 0x{code:X4}: expected {expected}, got {actual}");
                }
            }
        }

        [Fact]
        public void ConvertToCidPreservesFirstMatchOnUnsortedAndOverlappingRanges()
        {
            // Sorted prefix followed by overlapping & unsorted tail ranges.
            var ranges = new[]
            {
                new CidRange(10, 20, 100),
                new CidRange(30, 40, 200),
                new CidRange(50, 60, 300),
                new CidRange(70, 80, 400),
                // Overlaps [30, 40] and [50, 60], and starts earlier than previous range:
                new CidRange(35, 55, 900),
                // Earlier than all preceding ranges:
                new CidRange(0, 15, 500),
                // Duplicate exact range:
                new CidRange(0, 15, 800)
            };

            var mappings = new[]
            {
                new CidCharacterMapping(12, 9999)
            };

            var cmap = new CMap(
                default,
                1,
                0,
                "Synthetic-Unsorted",
                null,
                new Dictionary<int, string>(),
                Array.Empty<CodespaceRange>(),
                ranges,
                mappings);

            for (int code = -2; code <= 90; code++)
            {
                Assert.Equal(LinearConvertToCid(cmap, code), cmap.ConvertToCid(code));
            }

            // Explicit spot checks for precedence:
            Assert.Equal(9999, cmap.ConvertToCid(12)); // CidCharacterMapping wins
            Assert.Equal(105, cmap.ConvertToCid(15));  // [10,20] precedes [0,15]
            Assert.Equal(505, cmap.ConvertToCid(5));   // [0,15] (cid 500) precedes duplicate [0,15] (cid 800)
            Assert.Equal(205, cmap.ConvertToCid(35));  // [30,40] precedes [35,55]
            Assert.Equal(910, cmap.ConvertToCid(45));  // Only in [35,55]: 900 + (45 - 35)
            Assert.Equal(300, cmap.ConvertToCid(50));  // [50,60] precedes [35,55]
        }

        [Fact]
        public void ReadCodeHandles1Byte2ByteAnd4ByteCodes()
        {
            var cmap = new CMap(
                default,
                1,
                0,
                "Mixed-1-2-4",
                null,
                new Dictionary<int, string>(),
                new[]
                {
                    new CodespaceRange(new byte[] { 0x00 }, new byte[] { 0x7F }),
                    new CodespaceRange(new byte[] { 0x80, 0x40 }, new byte[] { 0x9F, 0xFF }),
                    new CodespaceRange(new byte[] { 0xA0, 0x00, 0x00, 0x00 }, new byte[] { 0xAF, 0xFF, 0xFF, 0xFF })
                },
                Array.Empty<CidRange>(),
                Array.Empty<CidCharacterMapping>());

            var data = new byte[]
            {
                0x41,                   // 1-byte: 0x41
                0x81, 0x50,             // 2-byte: 0x8150
                0xA1, 0x02, 0x03, 0x04  // 4-byte: 0xA1020304 (signed int)
            };

            var input = new MemoryInputBytes(data);

            Assert.True(input.MoveNext());
            Assert.Equal(0x41, cmap.ReadCode(input, useLenientParsing: false));

            Assert.True(input.MoveNext());
            Assert.Equal(0x8150, cmap.ReadCode(input, useLenientParsing: false));

            Assert.True(input.MoveNext());
            Assert.Equal(unchecked((int)0xA1020304), cmap.ReadCode(input, useLenientParsing: false));

            Assert.False(input.MoveNext());
        }

        [Fact]
        public void ReadCodeHandlesIdentity2ByteFastPathAndLenientEof()
        {
            Assert.True(CMapCache.TryGet("Identity-H", StackDepthGuard.Infinite, out var identity));

            var data = new byte[] { 0x12, 0x34, 0xAB };
            var input = new MemoryInputBytes(data);

            Assert.True(input.MoveNext());
            Assert.Equal(0x1234, identity.ReadCode(input, useLenientParsing: true));

            // Trailing single byte at EOF pads with 0 in lenient mode.
            Assert.True(input.MoveNext());
            Assert.Equal(0xAB00, identity.ReadCode(input, useLenientParsing: true));

            // Same behavior for strict mode on MemoryInputBytes (IsAtEnd breaks early before ReadByte).
            var strictInput = new MemoryInputBytes(new byte[] { 0xAB });
            Assert.True(strictInput.MoveNext());
            Assert.Equal(0xAB00, identity.ReadCode(strictInput, useLenientParsing: false));
        }

        [Fact]
        public void ReadCodeHandlesInvalidCodeFallbackAndStrictException()
        {
            // Only accepts 2-byte codes in [0x8140, 0xFEFE] and 3-byte codes in [0x010000, 0x01FFFF].
            var cmap = new CMap(
                default,
                1,
                0,
                "Fallback-Test",
                null,
                new Dictionary<int, string>(),
                new[]
                {
                    new CodespaceRange(new byte[] { 0x81, 0x40 }, new byte[] { 0xFE, 0xFE }),
                    new CodespaceRange(new byte[] { 0x01, 0x00, 0x00 }, new byte[] { 0x01, 0xFF, 0xFF })
                },
                Array.Empty<CidRange>(),
                Array.Empty<CidCharacterMapping>());

            // 0x20 0x30 0x40 0x50 matches neither range.
            // In lenient mode, seeks back to myPosition (after 0x20) and reads minCodeLength (2) bytes: 0x30, 0x40 -> 0x3040.
            var lenientBytes = new MemoryInputBytes(new byte[] { 0x20, 0x30, 0x40, 0x50 });
            Assert.True(lenientBytes.MoveNext());
            int fallback = cmap.ReadCode(lenientBytes, useLenientParsing: true);
            Assert.Equal(0x3040, fallback);
            Assert.Equal(3, lenientBytes.CurrentOffset);

            // In strict mode, throws PdfDocumentFormatException.
            var strictBytes = new MemoryInputBytes(new byte[] { 0x20, 0x30, 0x40, 0x50 });
            Assert.True(strictBytes.MoveNext());
            Assert.Throws<PdfDocumentFormatException>(() => cmap.ReadCode(strictBytes, useLenientParsing: false));
        }

        [Fact]
        public void ReadCodeLenientEofDuringExtensionReturnsZeroPadded()
        {
            var cmap = new CMap(
                default,
                1,
                0,
                "Eof-Extension",
                null,
                new Dictionary<int, string>(),
                new[]
                {
                    new CodespaceRange(new byte[] { 0x00 }, new byte[] { 0x7F }),
                    new CodespaceRange(new byte[] { 0x80, 0x00 }, new byte[] { 0xFF, 0xFF })
                },
                Array.Empty<CidRange>(),
                Array.Empty<CidCharacterMapping>());

            // Single byte 0x85 does not match 1-byte range; extending to 2 bytes hits EOF -> 0x00 -> 0x8500 matches 2-byte range.
            var lenientBytes = new MemoryInputBytes(new byte[] { 0x85 });
            Assert.True(lenientBytes.MoveNext());
            Assert.Equal(0x8500, cmap.ReadCode(lenientBytes, useLenientParsing: true));

            // Strict mode throws InvalidOperationException on EOF during ReadByte.
            var strictBytes = new MemoryInputBytes(new byte[] { 0x85 });
            Assert.True(strictBytes.MoveNext());
            Assert.Throws<InvalidOperationException>(() => cmap.ReadCode(strictBytes, useLenientParsing: false));
        }

        [Theory]
        [InlineData("/CMapName /Foo def", "Foo")]
        [InlineData("/CMapName/Foo def", "Foo")]
        [InlineData("/CMapName\n/Foo\r\ndef", "Foo")]
        [InlineData("/CMapName\t /Adobe-Identity-UCS def", "Adobe-Identity-UCS")]
        [InlineData("/CMapNameFoo /Ignored def\n/CMapName/RealName def", "RealName")]
        public void CMapLocalCacheTryGetNameFastParsesValidCMapNameSyntax(string content, string expectedName)
        {
            var bytes = Encoding.ASCII.GetBytes(content);
            Assert.True(CMapLocalCache.TryGetNameFast(bytes, out var actual));
            Assert.Equal(expectedName, actual);
        }

        [Fact]
        public void CMapLocalCacheCachesNoSpaceCMapNameAndAvoidsRedecodingSameStream()
        {
            const string cmapText = """
                /CIDInit /ProcSet findresource begin
                12 dict begin
                begincmap
                /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def
                /CMapName/NoSpaceCMap def
                /CMapType 2 def
                1 begincodespacerange
                <0000> <FFFF>
                endcodespacerange
                1 beginbfchar
                <0041> <0041>
                endbfchar
                endcmap
                end
                end
                """;

            var bytes = Encoding.ASCII.GetBytes(cmapText);
            var countingFilterProvider = new CountingFilterProvider();
            var localCache = new CMapLocalCache(countingFilterProvider, null!, StackDepthGuard.Infinite);

            var stream1 = new StreamToken(new DictionaryToken(new Dictionary<NameToken, IToken>()), bytes);
            var stream2 = new StreamToken(
                new DictionaryToken(new Dictionary<NameToken, IToken> { { NameToken.Length, new NumericToken(bytes.Length) } }),
                (byte[])bytes.Clone());

            Assert.True(localCache.TryGet(stream1, out var first));
            Assert.Equal("NoSpaceCMap", first.Name);
            Assert.Equal(1, countingFilterProvider.Calls);

            // Second lookup with same StreamToken hits _streamCache without decoding again.
            Assert.True(localCache.TryGet(stream1, out var second));
            Assert.Same(first, second);
            Assert.Equal(1, countingFilterProvider.Calls);

            // Lookup with a different StreamToken having identical decoded CMap bytes hits _cache via /CMapName/NoSpaceCMap.
            Assert.True(localCache.TryGet(stream2, out var third));
            Assert.Same(first, third);
            Assert.Equal(2, countingFilterProvider.Calls);
        }

        [Fact]
        public async Task UseCMapReusesCMapCacheAndSupportsConcurrentAccess()
        {
            Assert.True(CMapCache.TryGet("UniCNS-UCS2-V", StackDepthGuard.Infinite, out var vertical));
            Assert.True(CMapCache.TryGet("UniCNS-UCS2-H", StackDepthGuard.Infinite, out var horizontal));

            Assert.NotNull(vertical);
            Assert.NotNull(horizontal);
            Assert.True(vertical.CidRanges.Count >= horizontal.CidRanges.Count);

            // Verify concurrent lock-free cache reads converge on the exact same instance.
            var tasks = new Task<CMap>[16];
            for (int i = 0; i < tasks.Length; i++)
            {
                tasks[i] = Task.Run(() =>
                {
                    Assert.True(CMapCache.TryGet("UniCNS-UCS2-H", StackDepthGuard.Infinite, out var c));
                    return c;
                });
            }

            var results = await Task.WhenAll(tasks);
            foreach (var c in results)
            {
                Assert.Same(horizontal, c);
            }
        }

        [Fact]
        public void UseCMapDetectsDirectAndIndirectCycles()
        {
            var parser = new CMapParser();

            const string cmapA = """
                /CIDInit /ProcSet findresource begin
                12 dict begin
                begincmap
                /CMapB usecmap
                /CMapName /CMapA def
                endcmap
                end
                end
                """;

            const string cmapB = """
                /CIDInit /ProcSet findresource begin
                12 dict begin
                begincmap
                /CMapA usecmap
                /CMapName /CMapB def
                endcmap
                end
                end
                """;

            var sources = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["CMapA"] = Encoding.ASCII.GetBytes(cmapA),
                ["CMapB"] = Encoding.ASCII.GetBytes(cmapB)
            };

            bool Resolve(string name, StackDepthGuard guard, HashSet<string>? active, out CMap? resolved)
            {
                resolved = null;
                if (!sources.TryGetValue(name, out var data))
                {
                    return false;
                }

                active ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!active.Add(name))
                {
                    throw new InvalidOperationException($"Cyclic external cmap reference detected: {name}");
                }

                try
                {
                    resolved = parser.Parse(new MemoryInputBytes(data), guard, Resolve, active);
                    return true;
                }
                finally
                {
                    active.Remove(name);
                }
            }

            var initialActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CMapA" };
            var ex = Assert.Throws<InvalidOperationException>(() =>
                parser.Parse(new MemoryInputBytes(sources["CMapA"]), StackDepthGuard.Infinite, Resolve, initialActive));

            Assert.Contains("Cyclic", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void UseCMapRespectsStackDepthGuard()
        {
            var parser = new CMapParser();
            const string cmapUsingIdentity = """
                /CIDInit /ProcSet findresource begin
                12 dict begin
                begincmap
                /Identity-H usecmap
                /CMapName /CustomUsingIdentity def
                endcmap
                end
                end
                """;

            var bytes = Encoding.ASCII.GetBytes(cmapUsingIdentity);

            // Enter() inside usecmap hits depth 1; if we pre-enter once, depth 2 exceeds maxStackDepth=1.
            var tightGuard = new StackDepthGuard(1);
            tightGuard.Enter();
            try
            {
                Assert.Throws<PdfDocumentStackDepthException>(() =>
                    parser.Parse(new MemoryInputBytes(bytes), tightGuard));
            }
            finally
            {
                tightGuard.Exit();
            }

            // Subsequent lookup with a normal guard still works cleanly (no poisoned cache).
            Assert.True(CMapCache.TryGet("Identity-H", StackDepthGuard.Infinite, out var identity));
            Assert.NotNull(identity);
        }

        [Fact]
        public void Type0FontCachesIdentityUnicodeStrings()
        {
            Assert.True(CMapCache.TryGet("Identity-H", StackDepthGuard.Infinite, out var identity));

            var font = new Type0Font(
                NameToken.Create("TestType0"),
                new StubCidFont(),
                identity,
                identity,
                null,
                new ParsingOptions(),
                false);

            Assert.True(font.TryGetUnicode('A', out var a1));
            Assert.True(font.TryGetUnicode('A', out var a2));
            Assert.Equal("A", a1);
            Assert.Same(a1, a2);

            Assert.True(font.TryGetUnicode(0x4E2D, out var cjk1));
            Assert.True(font.TryGetUnicode(0x4E2D, out var cjk2));
            Assert.Equal("\u4E2D", cjk1);
            Assert.Same(cjk1, cjk2);
        }

        [Fact]
        public void Type0FontCachesUcs2AndVerticalVectorLookups()
        {
            Assert.True(CMapCache.TryGet("GBK-EUC-H", StackDepthGuard.Infinite, out var gbk));
            Assert.True(CMapCache.TryGet("Adobe-GB1-UCS2", StackDepthGuard.Infinite, out var ucs2));

            var stubCid = new StubCidFont();
            var font = new Type0Font(
                NameToken.Create("TestCjkType0"),
                stubCid,
                gbk,
                null,
                ucs2,
                new ParsingOptions(),
                true);

            // 0xC1A6 -> CID 0x09EF -> "力"
            Assert.True(font.TryGetUnicode(0xC1A6, out var v1));
            Assert.True(font.TryGetUnicode(0xC1A6, out var v2));
            Assert.Equal("力", v1);
            Assert.Same(v1, v2);

            // Unmapped code caches negative lookup cleanly.
            Assert.False(font.TryGetUnicode(0xFFFF, out var missing1));
            Assert.Null(missing1);
            Assert.False(font.TryGetUnicode(0xFFFF, out var missing2));
            Assert.Null(missing2);

            // Position & displacement vectors are cached after first call.
            var pos1 = font.GetPositionVector(0xC1A6);
            var pos2 = font.GetPositionVector(0xC1A6);
            Assert.Equal(pos1, pos2);
            Assert.Equal(1, stubCid.PositionVectorCalls);

            var disp1 = font.GetDisplacementVector(0xC1A6);
            var disp2 = font.GetDisplacementVector(0xC1A6);
            Assert.Equal(disp1, disp2);
            Assert.Equal(1, stubCid.DisplacementVectorCalls);
        }

        private static int LinearConvertToCid(CMap cmap, int code)
        {
            if (cmap.CidCharacterMappings.TryGetValue(code, out var mapping))
            {
                return mapping.DestinationCid;
            }

            for (int i = 0; i < cmap.CidRanges.Count; i++)
            {
                if (cmap.CidRanges[i].TryMap(code, out var cid))
                {
                    return cid;
                }
            }

            return 0;
        }

        private sealed class CountingFilterProvider : ILookupFilterProvider
        {
            public int Calls { get; private set; }

            public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary)
            {
                Calls++;
                return DefaultFilterProvider.Instance.GetFilters(dictionary);
            }

            public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary, IPdfTokenScanner scanner)
            {
                Calls++;
                return DefaultFilterProvider.Instance.GetFilters(dictionary);
            }

            public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names)
            {
                return DefaultFilterProvider.Instance.GetNamedFilters(names);
            }

            public IReadOnlyList<IFilter> GetAllFilters()
            {
                return DefaultFilterProvider.Instance.GetAllFilters();
            }
        }

        private sealed class StubCidFont : ICidFont
        {
            public int PositionVectorCalls { get; private set; }
            public int DisplacementVectorCalls { get; private set; }

            public NameToken Type => NameToken.Font;
            public NameToken SubType => NameToken.CidFontType2;
            public NameToken BaseFont => NameToken.Create("StubCid");
            public CharacterIdentifierSystemInfo SystemInfo => default;
            public TransformationMatrix FontMatrix => TransformationMatrix.Identity;
            public CidFontType CidFontType => default;
            public FontDetails Details => FontDetails.GetDefault("StubCid");
            public FontDescriptor Descriptor => null!;
            public double GetWidthFromFont(int characterIdentifier) => 1000;
            public double GetWidthFromDictionary(int cid) => 1000;
            public PdfRectangle GetBoundingBox(int characterIdentifier) => new PdfRectangle(0, 0, 1000, 1000);
            public PdfVector GetPositionVector(int characterIdentifier)
            {
                PositionVectorCalls++;
                return new PdfVector(500, 880);
            }
            public PdfVector GetDisplacementVector(int characterIdentifier)
            {
                DisplacementVectorCalls++;
                return new PdfVector(0, -1000);
            }
            public TransformationMatrix GetFontMatrix(int characterIdentifier) => TransformationMatrix.Identity;
            public double GetDescent() => -200;
            public double GetAscent() => 800;
            public bool TryGetPath(int characterCode, out IReadOnlyList<PdfSubpath>? path)
            {
                path = null;
                return false;
            }
            public bool TryGetPath(int characterCode, Func<int, int?> characterCodeToGlyphId, out IReadOnlyList<PdfSubpath>? path)
            {
                path = null;
                return false;
            }
            public bool TryGetNormalisedPath(int characterCode, out IReadOnlyList<PdfSubpath>? path)
            {
                path = null;
                return false;
            }
            public bool TryGetNormalisedPath(int characterCode, Func<int, int?> characterCodeToGlyphId, out IReadOnlyList<PdfSubpath>? path)
            {
                path = null;
                return false;
            }
            public bool TryGetGlyphIndex(int characterIdentifier, out int glyphIndex)
            {
                glyphIndex = 0;
                return false;
            }
        }
    }
}
