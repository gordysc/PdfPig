namespace UglyToad.PdfPig.PdfFonts.Composite
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics.CodeAnalysis;
    using CidFonts;
    using Cmap;
    using Core;
    using Geometry;
    using Tokens;
    using Debug = System.Diagnostics.Debug;

    /// <summary>
    /// Defines glyphs using a CIDFont
    /// </summary>
    internal sealed class Type0Font : IFont, IVerticalWritingSupported
    {
        private static readonly string[] AsciiStrings = CreateAsciiStrings();

        private readonly CMap? ucs2CMap;
        // ReSharper disable once NotAccessedField.Local
        private readonly bool isChineseJapaneseOrKorean;
        private readonly Dictionary<int, CharacterBoundingBox> boundingBoxCache
            = new Dictionary<int, CharacterBoundingBox>();
        private readonly Dictionary<int, string?>? unicodeCache;
        private Dictionary<int, PdfVector>? positionVectorCache;
        private Dictionary<int, PdfVector>? displacementVectorCache;

        private readonly bool useLenientParsing;
        private readonly double ascent;
        private readonly double descent;

        public NameToken Name => BaseFont;

        public NameToken BaseFont { get; }

        public ICidFont CidFont { get; }

        public CMap CMap { get; }

        public ToUnicodeCMap ToUnicode { get; }

        public bool IsVertical => CMap.WritingMode == WritingMode.Vertical;

        public FontDetails Details { get; }

        public Type0Font(
            NameToken baseFont,
            ICidFont cidFont,
            CMap cmap,
            CMap? toUnicodeCMap,
            CMap? ucs2CMap,
            ParsingOptions parsingOptions,
            bool isChineseJapaneseOrKorean)
        {
            this.ucs2CMap = ucs2CMap;
            this.isChineseJapaneseOrKorean = isChineseJapaneseOrKorean;

            BaseFont = baseFont ?? throw new ArgumentNullException(nameof(baseFont));
            CidFont = cidFont ?? throw new ArgumentNullException(nameof(cidFont));
            CMap = cmap ?? throw new ArgumentNullException(nameof(cmap));
            ToUnicode = new ToUnicodeCMap(toUnicodeCMap);
            Details = cidFont.Details?.WithName(Name.Data)
                      ?? FontDetails.GetDefault(Name.Data);

            if ((!ToUnicode.CanMapToUnicode && ucs2CMap != null) || ToUnicode.IsUsingIdentityAsUnicodeMap)
            {
                unicodeCache = new Dictionary<int, string?>();
            }

            useLenientParsing = parsingOptions.UseLenientParsing;
            ascent = ComputeAscent();
            descent = ComputeDescent();
        }

        private static string[] CreateAsciiStrings()
        {
            var result = new string[128];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = ((char)i).ToString();
            }

            return result;
        }

        private double ComputeDescent()
        {
            double d = CidFont.GetDescent();
            if (Math.Abs(d) > double.Epsilon)
            {
                return GetFontMatrix().TransformY(d);
            }

            return -0.25;
        }

        private double ComputeAscent()
        {
            double a = CidFont.GetAscent();
            if (Math.Abs(a) > double.Epsilon)
            {
                return GetFontMatrix().TransformY(a);
            }

            return 0.75;
        }

        public int ReadCharacterCode(IInputBytes bytes, out int codeLength)
        {
            var current = bytes.CurrentOffset;

            var code = CMap.ReadCode(bytes, useLenientParsing);

            codeLength = (int)(bytes.CurrentOffset - current) + 1;

            return code;
        }

        public bool TryGetUnicode(int characterCode, [NotNullWhen(true)] out string? value)
        {
            if (ToUnicode.CanMapToUnicode)
            {
                // According to PdfBox certain providers incorrectly using Identity CMaps as ToUnicode.
                if (ToUnicode.IsUsingIdentityAsUnicodeMap)
                {
                    if ((uint)characterCode < (uint)AsciiStrings.Length)
                    {
                        value = AsciiStrings[characterCode];
                        return true;
                    }

                    if (unicodeCache!.TryGetValue(characterCode, out value))
                    {
                        return value is not null;
                    }

                    value = new string((char)characterCode, 1);
                    unicodeCache[characterCode] = value;
                    return true;
                }

                return ToUnicode.TryGet(characterCode, out value);
            }

            if (ucs2CMap is null)
            {
                value = null;
                return false;
            }

            if (unicodeCache!.TryGetValue(characterCode, out value))
            {
                return value is not null;
            }

            // Have both ucs2Map and CMap convert to unicode by
            // characterCode  ----by CMAP---> CID ---ucs2Map---> Unicode
            var cid = CMap.ConvertToCid(characterCode);
            if (cid == 0)
            {
                Debug.WriteLine($"Warning: No mapping from characterCode (0x{characterCode:X} to CID by ucs2Map.");
                unicodeCache[characterCode] = null;
                value = null;
                return false; // No mapping from characterCode to CID.
            }

            // CID ---ucs2Map---> Unicode
            if (ucs2CMap.TryConvertToUnicode(cid, out value))
            {
                unicodeCache[characterCode] = value;
                return value is not null;
            }

            // 2022-12-24 @fnatzke left as fall-back. Possible?
            // characterCode ---ucs2Map---> Unicode (?) @fnatzke possible?
            if (ucs2CMap.TryConvertToUnicode(characterCode, out value))
            {
                unicodeCache[characterCode] = value;
                return value is not null;
            }

            unicodeCache[characterCode] = null;
            value = null;
            return false;
        }

        public CharacterBoundingBox GetBoundingBox(int characterCode)
        {
            if (boundingBoxCache.TryGetValue(characterCode, out var cached))
            {
                return cached;
            }

            var characterIdentifier = CMap.ConvertToCid(characterCode);

            // Get the bounding box in glyph space
            var boundingBox = CidFont.GetBoundingBox(characterIdentifier);

            boundingBox = CidFont.GetFontMatrix(characterIdentifier).Transform(boundingBox);

            var width = CidFont.GetWidthFromDictionary(characterIdentifier);

            var advanceWidth = width / 1000.0;

            var result = new CharacterBoundingBox(boundingBox, advanceWidth);

            boundingBoxCache[characterCode] = result;

            return result;
        }

        public TransformationMatrix GetFontMatrix()
        {
            return CidFont.FontMatrix;
        }

        public double GetDescent()
        {
            return descent;
        }

        public double GetAscent()
        {
            return ascent;
        }

        public PdfVector GetPositionVector(int characterCode)
        {
            if (positionVectorCache != null && positionVectorCache.TryGetValue(characterCode, out var cached))
            {
                return cached;
            }

            var characterIdentifier = CMap.ConvertToCid(characterCode);
            var result = CidFont.GetPositionVector(characterIdentifier).Scale(-1 / 1000.0);

            positionVectorCache ??= new Dictionary<int, PdfVector>();
            positionVectorCache[characterCode] = result;

            return result;
        }

        public PdfVector GetDisplacementVector(int characterCode)
        {
            if (displacementVectorCache != null && displacementVectorCache.TryGetValue(characterCode, out var cached))
            {
                return cached;
            }

            var characterIdentifier = CMap.ConvertToCid(characterCode);
            var result = CidFont.GetDisplacementVector(characterIdentifier).Scale(1 / 1000.0);

            displacementVectorCache ??= new Dictionary<int, PdfVector>();
            displacementVectorCache[characterCode] = result;

            return result;
        }

        /// <inheritdoc/>
        public bool TryGetPath(int characterCode, [NotNullWhen(true)] out IReadOnlyList<PdfSubpath>? path)
        {
            var characterIdentifier = CMap.ConvertToCid(characterCode);

            return CidFont.TryGetPath(characterIdentifier, out path);
        }

        /// <inheritdoc/>
        public bool TryGetNormalisedPath(int characterCode, [NotNullWhen(true)] out IReadOnlyList<PdfSubpath>? path)
        {
            var characterIdentifier = CMap.ConvertToCid(characterCode);

            return CidFont.TryGetNormalisedPath(characterIdentifier, out path);
        }

        /// <inheritdoc/>
        public bool TryGetGlyphIndex(int characterCode, out int glyphIndex)
        {
            var characterIdentifier = CMap.ConvertToCid(characterCode);

            return CidFont.TryGetGlyphIndex(characterIdentifier, out glyphIndex);
        }
    }
}
