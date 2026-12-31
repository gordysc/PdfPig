namespace UglyToad.PdfPig.Fonts.TrueType.Parser
{
    using System;
    using System.Buffers.Binary;
    using System.Text;
    using Core;
    using Names;
    using Tables;

    internal class NameTableParser : ITrueTypeTableParser<NameTable>
    {
        public NameTable Parse(TrueTypeHeaderTable header, TrueTypeDataBytes data, TableRegister.Builder register)
        {
            data.Seek(header.Offset);
            // ReSharper disable once UnusedVariable
            var format = data.ReadUnsignedShort();
            var count = data.ReadUnsignedShort();
            var stringOffset = data.ReadUnsignedShort();

            var names = new NameRecordBuilder[count];
            for (var i = 0; i < count; i++)
            {
                names[i] = NameRecordBuilder.Read(data);
            }

            var strings = new TrueTypeNameRecord[count];
            var offset = header.Offset + stringOffset;
            // Records may share or overlap their strings, so cap the total decoded by the font size or a few bytes can be decoded again and again.
            var bytesLeft = data.Length;
            for (var i = 0; i < count && names[i].Length <= bytesLeft; i++)
            {
                bytesLeft -= names[i].Length;
                strings[i] = GetTrueTypeNameRecord(names[i], data, offset);
            }

            return new NameTable(header, GetName(4, strings), GetName(1, strings), GetName(2, strings), strings);
        }

        /// <summary>
        /// Reads only the PostScript name (name ID 6, preferring Windows platform) or, if absent,
        /// the full font name (name ID 4, preferring Windows en-US then Windows then any) directly
        /// from raw <c>name</c> table bytes, without decoding any other name records.
        /// </summary>
        internal static string? ReadPostscriptOrFontName(ReadOnlySpan<byte> nameTableBytes)
        {
            if (nameTableBytes.Length < 6)
            {
                return null;
            }

            int count = BinaryPrimitives.ReadUInt16BigEndian(nameTableBytes.Slice(2, 2));
            int stringOffset = BinaryPrimitives.ReadUInt16BigEndian(nameTableBytes.Slice(4, 2));
            int maxCount = Math.Min(count, (nameTableBytes.Length - 6) / 12);

            string? anyPostscript = null;
            bool hasNameId4 = false;

            for (int i = 0; i < maxCount; i++)
            {
                var record = nameTableBytes.Slice(6 + (i * 12), 12);
                ushort nameId = BinaryPrimitives.ReadUInt16BigEndian(record.Slice(6, 2));

                if (nameId == 4)
                {
                    hasNameId4 = true;
                    continue;
                }

                if (nameId != 6)
                {
                    continue;
                }

                var platformId = (TrueTypePlatformIdentifier)BinaryPrimitives.ReadUInt16BigEndian(record);
                ushort platformEncodingId = BinaryPrimitives.ReadUInt16BigEndian(record.Slice(2, 2));
                ushort length = BinaryPrimitives.ReadUInt16BigEndian(record.Slice(8, 2));
                ushort offset = BinaryPrimitives.ReadUInt16BigEndian(record.Slice(10, 2));

                if (!TryDecodeNameRecord(nameTableBytes, stringOffset, platformId, platformEncodingId, length, offset, out var decoded))
                {
                    continue;
                }

                if (platformId == TrueTypePlatformIdentifier.Windows)
                {
                    return decoded;
                }

                anyPostscript = decoded;
            }

            if (anyPostscript is not null || !hasNameId4)
            {
                return anyPostscript;
            }

            const int windowsEnUs = 409;
            string? windows = null;
            string? any = null;

            for (int i = 0; i < maxCount; i++)
            {
                var record = nameTableBytes.Slice(6 + (i * 12), 12);
                ushort nameId = BinaryPrimitives.ReadUInt16BigEndian(record.Slice(6, 2));
                if (nameId != 4)
                {
                    continue;
                }

                var platformId = (TrueTypePlatformIdentifier)BinaryPrimitives.ReadUInt16BigEndian(record);
                ushort platformEncodingId = BinaryPrimitives.ReadUInt16BigEndian(record.Slice(2, 2));
                ushort languageId = BinaryPrimitives.ReadUInt16BigEndian(record.Slice(4, 2));
                ushort length = BinaryPrimitives.ReadUInt16BigEndian(record.Slice(8, 2));
                ushort offset = BinaryPrimitives.ReadUInt16BigEndian(record.Slice(10, 2));

                if (!TryDecodeNameRecord(nameTableBytes, stringOffset, platformId, platformEncodingId, length, offset, out var decoded))
                {
                    continue;
                }

                if (platformId == TrueTypePlatformIdentifier.Windows && languageId == windowsEnUs)
                {
                    return decoded;
                }

                if (platformId == TrueTypePlatformIdentifier.Windows)
                {
                    windows = decoded;
                }

                any = decoded;
            }

            return windows ?? any;
        }

        private static bool TryDecodeNameRecord(
            ReadOnlySpan<byte> nameTableBytes,
            int stringOffset,
            TrueTypePlatformIdentifier platformId,
            ushort platformEncodingId,
            ushort length,
            ushort offset,
            out string value)
        {
            value = null!;
            try
            {
                int position = stringOffset + offset;
                if (position >= nameTableBytes.Length || position + length > nameTableBytes.Length)
                {
                    return false;
                }

                var encoding = GetEncoding(platformId, platformEncodingId);
                value = encoding.GetString(nameTableBytes.Slice(position, length));
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static Encoding GetEncoding(TrueTypePlatformIdentifier platformId, ushort platformEncodingId)
        {
            switch (platformId)
            {
                case TrueTypePlatformIdentifier.Windows:
                    {
                        var platformEncoding = (TrueTypeWindowsEncodingIdentifier)platformEncodingId;

                        if (platformEncoding == TrueTypeWindowsEncodingIdentifier.Symbol
                            || platformEncoding == TrueTypeWindowsEncodingIdentifier.UnicodeBmp)
                        {
                            return Encoding.BigEndianUnicode;
                        }
                        break;
                    }
                case TrueTypePlatformIdentifier.Unicode:
                    {
                        return Encoding.BigEndianUnicode;
                    }
                case TrueTypePlatformIdentifier.Iso:
                    {
                        switch (platformEncodingId)
                        {
                            case 0:
                                return Encoding.GetEncoding("US-ASCII");
                            case 1:
                                return Encoding.GetEncoding("ISO-10646-UCS-2");
                        }

                        break;
                    }
            }

            return OtherEncodings.Iso88591;
        }

        private static TrueTypeNameRecord GetTrueTypeNameRecord(NameRecordBuilder nameRecord, TrueTypeDataBytes data, uint offset)
        {
            try
            {
                var encoding = GetEncoding(nameRecord.PlatformId, nameRecord.PlatformEncodingId);

                var position = offset + nameRecord.Offset;

                if (position >= data.Length)
                {
                    return null;
                }

                data.Seek(position);

                if (data.TryReadString(nameRecord.Length, encoding, out var str))
                { 
                    return nameRecord.ToNameRecord(str);
                }

                // Damaged font
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static string GetName(int nameId, TrueTypeNameRecord[] names)
        {
            const int windowsEnUs = 409;
            string windows = null;
            string any = null;

            for (var i = 0; i < names.Length; i++)
            {
                var name = names[i];

                if (name is null || name.NameId != nameId)
                {
                    continue;
                }

                if (name.PlatformId == TrueTypePlatformIdentifier.Windows && name.LanguageId == windowsEnUs)
                {
                    return name.Value;
                }

                if (name.PlatformId == TrueTypePlatformIdentifier.Windows)
                {
                    windows = name.Value;
                }

                any = name.Value;
            }

            return windows ?? any;
        }

        private readonly struct NameRecordBuilder
        {
            public TrueTypePlatformIdentifier PlatformId { get; }

            public ushort PlatformEncodingId { get; }

            private ushort LanguageId { get; }

            private ushort NameId { get; }

            public ushort Length { get; }

            public ushort Offset { get; }

            private NameRecordBuilder(ushort platformId, ushort platformEncodingId, ushort languageId,
                ushort nameId,
                ushort length,
                ushort offset)
            {
                PlatformId = (TrueTypePlatformIdentifier)platformId;
                PlatformEncodingId = platformEncodingId;
                LanguageId = languageId;
                NameId = nameId;
                Length = length;
                Offset = offset;
            }

            public TrueTypeNameRecord ToNameRecord(string s)
            {
                return new TrueTypeNameRecord(PlatformId, PlatformEncodingId,
                    LanguageId, NameId, s);
            }

            public static NameRecordBuilder Read(TrueTypeDataBytes data)
            {
                return new NameRecordBuilder(data.ReadUnsignedShort(),
                    data.ReadUnsignedShort(),
                    data.ReadUnsignedShort(),
                    data.ReadUnsignedShort(),
                    data.ReadUnsignedShort(),
                    data.ReadUnsignedShort());
            }
        }
    }
}
