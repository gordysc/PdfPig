namespace UglyToad.PdfPig.PdfFonts.Cmap
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics.CodeAnalysis;
    using Core;

    /// <summary>
    /// The CMap (character code map) maps character codes to character identifiers (CIDs).
    /// The set of characters which a CMap refers to is the "character set" (charset).
    /// </summary>
    internal sealed class CMap
    {
        private const int StackAllocThreshold = 16;
        private const int BinarySearchThreshold = 4;

        private readonly Dictionary<int, string>? baseFontCharacterMapDict;
        private readonly CodespaceRange[] codespaceRanges;
        private readonly CidRange[] cidRanges;
        private readonly Dictionary<int, CidCharacterMapping> cidCharacterMappings;
        private readonly int sortedCidRangePrefixLength;
        private readonly int identityCidRangeEnd;

        public CharacterIdentifierSystemInfo Info { get; }

        /// <summary>
        /// Defines the type of the internal organization of the CMap file.
        /// </summary>
        public int Type { get; }

        /// <summary>
        /// Defines the name of the CMap file.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// The version number of the CIDFont file.
        /// </summary>
        public string? Version { get; }

        public IReadOnlyDictionary<int, string> BaseFontCharacterMap { get; }

        /// <summary>
        /// Describes the set of valid input character codes.
        /// </summary>
        public IReadOnlyList<CodespaceRange> CodespaceRanges => codespaceRanges;

        /// <summary>
        /// Associates ranges of character codes with their corresponding CID values.
        /// </summary>
        public IReadOnlyList<CidRange> CidRanges => cidRanges;

        /// <summary>
        /// Overrides CID mappings for single character codes.
        /// </summary>
        public IReadOnlyDictionary<int, CidCharacterMapping> CidCharacterMappings => cidCharacterMappings;

        /// <summary>
        /// Controls whether the font associated with the CMap writes horizontally or vertically.
        /// </summary>
        public WritingMode WritingMode { get; }

        public bool HasCidMappings => cidCharacterMappings.Count > 0 || cidRanges.Length > 0;

        public bool HasUnicodeMappings => (baseFontCharacterMapDict?.Count ?? BaseFontCharacterMap.Count) > 0;

        /// <summary>
        /// Issue #202 seems to indicate empty codespace ranges are possible.
        /// </summary>
        private readonly bool hasEmptyCodespace;
        private readonly bool isSingleFull2ByteCodespace;
        private readonly int minCodeLength = 4;
        private readonly int maxCodeLength;

        public CMap(CharacterIdentifierSystemInfo info, int type, int wMode, string name,
            string? version,
            IReadOnlyDictionary<int, string> baseFontCharacterMap,
            IReadOnlyList<CodespaceRange> codespaceRanges,
            IReadOnlyList<CidRange> cidRanges,
            IReadOnlyList<CidCharacterMapping> cidCharacterMappings)
        {
            if (cidCharacterMappings is null)
            {
                throw new ArgumentNullException(nameof(cidCharacterMappings));
            }

            if (codespaceRanges is null)
            {
                throw new ArgumentNullException(nameof(codespaceRanges));
            }

            if (cidRanges is null)
            {
                throw new ArgumentNullException(nameof(cidRanges));
            }

            Info = info;
            Type = type;
            WritingMode = (WritingMode)wMode;
            Name = name;
            Version = version;
            BaseFontCharacterMap = baseFontCharacterMap ?? throw new ArgumentNullException(nameof(baseFontCharacterMap));
            baseFontCharacterMapDict = baseFontCharacterMap as Dictionary<int, string>;

            this.codespaceRanges = CopyToArray(codespaceRanges);
            this.cidRanges = CopyToArray(cidRanges);

            // Issue #202 possible empty codespace ranges?
            if (this.codespaceRanges.Length > 0)
            {
                int min = this.codespaceRanges[0].CodeLength;
                int max = min;
                for (int i = 1; i < this.codespaceRanges.Length; i++)
                {
                    int len = this.codespaceRanges[i].CodeLength;
                    if (len < min)
                    {
                        min = len;
                    }
                    else if (len > max)
                    {
                        max = len;
                    }
                }

                minCodeLength = min;
                maxCodeLength = max;
                isSingleFull2ByteCodespace = this.codespaceRanges.Length == 1
                    && min == 2
                    && this.codespaceRanges[0].StartInt == 0
                    && this.codespaceRanges[0].EndInt == 0xFFFF;
            }
            else
            {
                hasEmptyCodespace = true;
            }

            var characterMappings = new Dictionary<int, CidCharacterMapping>(cidCharacterMappings.Count);

            for (int i = 0; i < cidCharacterMappings.Count; i++)
            {
                var characterMapping = cidCharacterMappings[i];
                characterMappings[characterMapping.SourceCharacterCode] = characterMapping;
            }

            this.cidCharacterMappings = characterMappings;

            if (this.cidRanges.Length > 0)
            {
                int prefix = 1;
                bool isIdentity = characterMappings.Count == 0
                    && this.cidRanges[0].FirstCharacterCode == 0
                    && this.cidRanges[0].Cid == 0;

                for (int i = 1; i < this.cidRanges.Length; i++)
                {
                    ref readonly var prev = ref this.cidRanges[i - 1];
                    ref readonly var curr = ref this.cidRanges[i];

                    if (prefix == i && curr.FirstCharacterCode > prev.LastCharacterCode)
                    {
                        prefix = i + 1;
                    }

                    if (isIdentity)
                    {
                        if (prev.LastCharacterCode == int.MaxValue
                            || curr.FirstCharacterCode != prev.LastCharacterCode + 1
                            || curr.Cid != curr.FirstCharacterCode)
                        {
                            isIdentity = false;
                        }
                    }
                }

                sortedCidRangePrefixLength = prefix;
                identityCidRangeEnd = isIdentity ? this.cidRanges[this.cidRanges.Length - 1].LastCharacterCode : -1;
            }
            else
            {
                sortedCidRangePrefixLength = 0;
                identityCidRangeEnd = -1;
            }
        }

        private static T[] CopyToArray<T>(IReadOnlyList<T> source)
        {
            int count = source.Count;
            if (count == 0)
            {
                return Array.Empty<T>();
            }

            if (source is List<T> list)
            {
                return list.ToArray();
            }

            var copy = new T[count];
            if (source is T[] array)
            {
                Array.Copy(array, copy, count);
                return copy;
            }

            for (int i = 0; i < count; i++)
            {
                copy[i] = source[i];
            }

            return copy;
        }

        /// <summary>
        /// Returns the sequence of Unicode characters for the given character code.
        /// </summary>
        /// <param name="code">Character code</param>
        /// <param name="result">Unicode characters(may be more than one, e.g "fi" ligature)</param>
        /// <returns><see langword="true"/> if this character map contains an entry for this code, <see langword="false"/> otherwise.</returns>
        public bool TryConvertToUnicode(int code, [NotNullWhen(true)] out string? result)
        {
            if (baseFontCharacterMapDict is not null)
            {
                return baseFontCharacterMapDict.TryGetValue(code, out result);
            }

            return BaseFontCharacterMap.TryGetValue(code, out result);
        }

        /// <summary>
        /// Converts a character code to a CID.
        /// </summary>
        /// <param name="code">The character code.</param>
        /// <returns>The corresponding CID for the character code.</returns>
        public int ConvertToCid(int code)
        {
            if (identityCidRangeEnd >= 0)
            {
                return (uint)code <= (uint)identityCidRangeEnd ? code : 0;
            }

            if (cidCharacterMappings.Count > 0 && cidCharacterMappings.TryGetValue(code, out var mapping))
            {
                return mapping.DestinationCid;
            }

            var ranges = cidRanges;
            int startLinear = 0;

            if (sortedCidRangePrefixLength >= BinarySearchThreshold)
            {
                int lo = 0;
                int hi = sortedCidRangePrefixLength - 1;
                while (lo <= hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    ref readonly var range = ref ranges[mid];
                    if (code < range.FirstCharacterCode)
                    {
                        hi = mid - 1;
                    }
                    else if (code > range.LastCharacterCode)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        return range.Cid + (code - range.FirstCharacterCode);
                    }
                }

                startLinear = sortedCidRangePrefixLength;
            }

            for (int i = startLinear; i < ranges.Length; i++)
            {
                if (ranges[i].TryMap(code, out var cid))
                {
                    return cid;
                }
            }

            return 0;
        }

        public override string ToString()
        {
            return Name;
        }

        public int ReadCode(IInputBytes bytes, bool useLenientParsing)
        {
            if (isSingleFull2ByteCodespace)
            {
                int b0 = bytes.CurrentByte;
                int b1 = useLenientParsing
                    ? (bytes.MoveNext() ? bytes.CurrentByte : 0)
                    : (bytes.IsAtEnd() ? 0 : ReadByte(bytes, false));
                return (b0 << 8) | b1;
            }

            if (hasEmptyCodespace)
            {
                Span<byte> data = stackalloc byte[minCodeLength];
                bytes.Read(data);
                return ((ReadOnlySpan<byte>)data).ToInt();
            }

            var myPosition = bytes.CurrentOffset;

            Span<byte> result = maxCodeLength <= StackAllocThreshold
                ? stackalloc byte[maxCodeLength]
                : new byte[maxCodeLength];

            var ranges = codespaceRanges;

            if (minCodeLength > 0)
            {
                byte b0 = bytes.CurrentByte;
                result[0] = b0;
                int code = b0;

                for (int i = 1; i < minCodeLength; i++)
                {
                    if (bytes.IsAtEnd())
                    {
                        for (int j = i; j < minCodeLength; j++)
                        {
                            code <<= 8;
                        }

                        break;
                    }

                    byte b = ReadByte(bytes, useLenientParsing);
                    result[i] = b;
                    code = (code << 8) | b;
                }

                for (int i = minCodeLength - 1; i < maxCodeLength; i++)
                {
                    int byteCount = i + 1;
                    for (int r = 0; r < ranges.Length; r++)
                    {
                        if (ranges[r].IsFullMatch(code, byteCount))
                        {
                            return code;
                        }
                    }

                    if (byteCount < maxCodeLength)
                    {
                        byte b = ReadByte(bytes, useLenientParsing);
                        result[byteCount] = b;
                        code = (code << 8) | b;
                    }
                }
            }
            else
            {
                result[0] = bytes.CurrentByte;
                for (int i = -1; i < maxCodeLength; i++)
                {
                    int byteCount = i + 1;
                    ReadOnlySpan<byte> slice = result.Slice(0, byteCount);
                    for (int r = 0; r < ranges.Length; r++)
                    {
                        if (ranges[r].IsFullMatch(slice))
                        {
                            return slice.ToInt();
                        }
                    }

                    if (byteCount < maxCodeLength)
                    {
                        result[byteCount] = ReadByte(bytes, useLenientParsing);
                    }
                }
            }

            // If we encounter invalid inputs we read min bytes and convert directly to an integer.
            if (useLenientParsing)
            {
                bytes.Seek(myPosition);
                int fallbackCode = 0;
                for (var i = 0; i < minCodeLength; i++)
                {
                    fallbackCode = (fallbackCode << 8) | ReadByte(bytes, useLenientParsing);
                }

                // https://github.com/apache/pdfbox/blob/f81c7c5a06126db68aa985a0e755cdbffed7d270/fontbox/src/main/java/org/apache/fontbox/cmap/CMap.java#L207
                return fallbackCode;
            }

            throw new PdfDocumentFormatException($"CMap is invalid, min code length was {minCodeLength}, max was {maxCodeLength}. Bytes: {BitConverter.ToString(result.ToArray())}.");
        }

        private static byte ReadByte(IInputBytes bytes, bool useLenientParsing)
        {
            if (!bytes.MoveNext())
            {
                if (useLenientParsing)
                {
                    // See issue #692
                    return 0;
                }

                throw new InvalidOperationException("Read byte called on input bytes which was at end of byte set. Current offset: " + bytes.CurrentOffset);
            }

            return bytes.CurrentByte;
        }
    }
}
