namespace UglyToad.PdfPig.PdfFonts.Cmap
{
    using Core;
    using Filters;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics.CodeAnalysis;
    using System.Text;
    using Tokenization.Scanner;
    using Tokens;
    using UglyToad.PdfPig.Util;

    /// <summary>
    /// Provides a local (per document) cache for CMap objects, allowing efficient retrieval and storage of CMap instances based on
    /// their names and unique identifiers.
    /// </summary>
    /// <remarks>This class is designed to cache CMap objects to improve performance by avoiding redundant
    /// parsing of CMap data. It uses a combination of CMap names and GUIDs derived from the CMap data to uniquely
    /// identify and store CMap instances.</remarks>
    internal sealed class CMapLocalCache
    {
        private static ReadOnlySpan<byte> CMapNameTag => "/CMapName"u8;
        private readonly object cacheLock = new object();

        private readonly Dictionary<StreamToken, CMap> _streamCache = new();
        private readonly Dictionary<string, Dictionary<Guid, CMap>> _cache = new();
        private readonly ILookupFilterProvider _filterProvider;
        private readonly IPdfTokenScanner _scanner;
        private readonly StackDepthGuard _stackDepthGuard;

        /// <summary>
        /// Provides a local (per document) cache for CMap objects, allowing efficient retrieval and storage of CMap instances based on
        /// their names and unique identifiers.
        /// </summary>
        /// <remarks>This class is designed to cache CMap objects to improve performance by avoiding redundant
        /// parsing of CMap data. It uses a combination of CMap names and GUIDs derived from the CMap data to uniquely
        /// identify and store CMap instances.</remarks>
        public CMapLocalCache(ILookupFilterProvider filterProvider, IPdfTokenScanner scanner, StackDepthGuard stackDepthGuard)
        {
            _filterProvider = filterProvider;
            _scanner = scanner;
            _stackDepthGuard = stackDepthGuard;
        }
        
        public bool TryGet(string name, [NotNullWhen(true)] out CMap? result)
        {
            return CMapCache.TryGet(name, _stackDepthGuard, out result);
        }

        private static Guid GetGuid(ReadOnlySpan<byte> bytes)
        {
            // Assumes MurmurHash3 is good enough for hashing CMap data to create unique identifiers,
            // i.e. collisions should be extremely rare.
            return new Guid(MurmurHash3.Compute_x64_128(bytes));
        }

        public bool TryGet(StreamToken token, [NotNullWhen(true)] out CMap? result)
        {
            if (token.Data.IsEmpty)
            {
                result = null;
                return false;
            }

            lock (cacheLock)
            {
                if (_streamCache.TryGetValue(token, out result))
                {
                    return true;
                }
            }

            var decodedUnicodeCMap = token.Decode(_filterProvider, _scanner);
            
            if (!TryGetNameFast(decodedUnicodeCMap.Span, out string? cmapName))
            {
                result = CMapCache.Parse(new MemoryInputBytes(decodedUnicodeCMap), _stackDepthGuard);
                lock (cacheLock)
                {
                    _streamCache[token] = result;
                }

                return true;
            }

            var guid = GetGuid(decodedUnicodeCMap.Span);

            lock (cacheLock)
            {
                if (!_cache.TryGetValue(cmapName, out var cMaps))
                {
                    cMaps = new Dictionary<Guid, CMap>();
                    _cache[cmapName] = cMaps;
                }

                if (cMaps.TryGetValue(guid, out result))
                {
                    _streamCache[token] = result;
                    return true;
                }

                result = CMapCache.Parse(new MemoryInputBytes(decodedUnicodeCMap), _stackDepthGuard);
                cMaps[guid] = result;
                _streamCache[token] = result;
            }

            return true;
        }

        internal static bool TryGetNameFast(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out string? name)
        {
            name = null;
            int searchOffset = 0;

            while (searchOffset < bytes.Length)
            {
                int relativeIndex = bytes.Slice(searchOffset).IndexOf(CMapNameTag);
                if (relativeIndex < 0)
                {
                    return false;
                }

                int afterTag = searchOffset + relativeIndex + CMapNameTag.Length;
                if (afterTag >= bytes.Length)
                {
                    return false;
                }

                byte nextByte = bytes[afterTag];
                if (nextByte != (byte)'/' && !IsPdfWhitespace(nextByte))
                {
                    searchOffset = afterTag;
                    continue;
                }

                int pos = afterTag;
                while (pos < bytes.Length && IsPdfWhitespace(bytes[pos]))
                {
                    pos++;
                }

                if (pos >= bytes.Length || bytes[pos] != (byte)'/')
                {
                    searchOffset = pos;
                    continue;
                }

                pos++; // Skip leading '/'
                int nameStart = pos;
                while (pos < bytes.Length && !IsPdfWhitespace(bytes[pos]) && !IsPdfDelimiter(bytes[pos]))
                {
                    pos++;
                }

                if (pos == nameStart)
                {
                    return false;
                }

                name = Encoding.UTF8.GetString(bytes.Slice(nameStart, pos - nameStart));
                return true;
            }

            return false;
        }

        private static bool IsPdfWhitespace(byte b)
        {
            return b == (byte)' '
                || b == (byte)'\n'
                || b == (byte)'\r'
                || b == (byte)'\t'
                || b == (byte)'\f'
                || b == 0;
        }

        private static bool IsPdfDelimiter(byte b)
        {
            return b == (byte)'/'
                || b == (byte)'('
                || b == (byte)')'
                || b == (byte)'<'
                || b == (byte)'>'
                || b == (byte)'['
                || b == (byte)']'
                || b == (byte)'{'
                || b == (byte)'}'
                || b == (byte)'%';
        }
    }
}
