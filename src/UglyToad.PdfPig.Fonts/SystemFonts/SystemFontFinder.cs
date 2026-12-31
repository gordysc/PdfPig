namespace UglyToad.PdfPig.Fonts.SystemFonts;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CompactFontFormat;
using Standard14Fonts;
using System.Runtime.InteropServices;
using TrueType;
using TrueType.Parser;

/// <inheritdoc />
public sealed class SystemFontFinder : ISystemFontFinder
{
    private static readonly IReadOnlyDictionary<string, string[]> NameSubstitutes;
    private static readonly Lazy<IReadOnlyList<SystemFontRecord>> AvailableFonts;

    private static readonly ConcurrentDictionary<string, TrueTypeFont?> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<Standard14Font, SubstituteFont> SubstituteFonts = new();

    /// <summary>
    /// Fonts grouped by the upper-case first character of their filename (e.g. 'A' → all fonts
    /// whose file starts with 'a' or 'A'). Built lazily from <see cref="AvailableFonts"/> so the
    /// O(n) grouping is paid only once, turning the per-lookup first-letter scan into an O(1) dict
    /// lookup.
    /// </summary>
    private static readonly Lazy<IReadOnlyDictionary<char, SystemFontRecord[]>> FontsByFirstChar;

    /// <summary>
    /// Additional directories where to search fonts
    /// </summary>
    private static readonly HashSet<string> AdditionalFontSearchDirectories = new HashSet<string>();
    private static readonly object FontSearchDirectoryLock = new();

    /// <summary>
    /// The instance of <see cref="SystemFontFinder"/>.
    /// </summary>
    public static readonly ISystemFontFinder Instance = new SystemFontFinder();

    static SystemFontFinder()
    {
        var dict = new Dictionary<string, string[]>
            {
                {"Courier", new[] {"CourierNew", "CourierNewPSMT", "LiberationMono", "NimbusMonL-Regu"}},
                {"Courier-Bold", new[] {"CourierNewPS-BoldMT", "CourierNew-Bold", "LiberationMono-Bold", "NimbusMonL-Bold"}},
                {"Courier-Oblique", new[] {"CourierNewPS-ItalicMT", "CourierNew-Italic", "LiberationMono-Italic", "NimbusMonL-ReguObli"}},
                {"Courier-BoldOblique", new[] {"CourierNewPS-BoldItalicMT", "CourierNew-BoldItalic", "LiberationMono-BoldItalic", "NimbusMonL-BoldObli"}},
                {"Helvetica", new[] {"ArialMT", "Arial", "LiberationSans", "NimbusSanL-Regu"}},
                {"Helvetica-Bold", new[] {"Arial-BoldMT", "Arial-Bold", "LiberationSans-Bold", "NimbusSanL-Bold"}},
                {"Helvetica-BoldOblique", new[] {"Arial-BoldItalicMT", "Helvetica-BoldItalic", "LiberationSans-BoldItalic", "NimbusSanL-BoldItal"}},
                {"Helvetica-Oblique", new[] {"Arial-ItalicMT", "Arial-Italic", "Helvetica-Italic", "LiberationSans-Italic", "NimbusSanL-ReguItal"}},
                {"Times-Roman", new[] {"TimesNewRomanPSMT", "TimesNewRoman", "TimesNewRomanPS", "LiberationSerif", "NimbusRomNo9L-Regu"}},
                {"Times-Bold", new[] {"TimesNewRomanPS-BoldMT", "TimesNewRomanPS-Bold", "TimesNewRoman-Bold", "LiberationSerif-Bold", "NimbusRomNo9L-Medi"}},
                {"Times-Italic", new[] {"TimesNewRomanPS-ItalicMT", "TimesNewRomanPS-Italic", "TimesNewRoman-Italic", "LiberationSerif-Italic", "NimbusRomNo9L-ReguItal"}},
                {"Times-BoldItalic", new[] {"TimesNewRomanPS-BoldItalicMT", "TimesNewRomanPS-BoldItalic", "TimesNewRoman-BoldItalic", "LiberationSerif-BoldItalic", "NimbusRomNo9L-MediItal"}},
                {"Symbol", new[] {"SymbolMT", "StandardSymL"}},
                {"ZapfDingbats", new[] {"ZapfDingbatsITC", "Dingbats", "MS-Gothic"}}
            };

        HashSet<string> names;
        try
        {
            names = Standard14.GetNames();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to load the Standard 14 fonts from the assembly's resources.", ex);
        }

        foreach (var name in names)
        {
            if (!dict.ContainsKey(name))
            {
                var value = Standard14.GetMappedFontName(name);

                if (dict.TryGetValue(value, out var subs))
                {
                    dict[name] = subs;
                }
                else
                {
                    dict[name] = new[] { value };
                }
            }
        }

        NameSubstitutes = dict;

        ISystemFontLister lister;
#if NETSTANDARD2_0_OR_GREATER || NET
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            lister = new WindowsSystemFontLister();
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            lister = new MacSystemFontLister();
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            lister = new LinuxSystemFontLister();
        }
#if NET
        else if (OperatingSystem.IsAndroid())
        {
            lister = new AndroidSystemFontLister();
        }
        else if (OperatingSystem.IsBrowser())
        {
            lister = new BrowserSystemFontLister();
        }
        else if (OperatingSystem.IsMacCatalyst())
        {
            lister = new MacSystemFontLister();
        }
        else if (OperatingSystem.IsIOS())
        {
            lister = new IOSSystemFontLister();
        }
#endif
        else
        {
            throw new NotSupportedException($"Unsupported operating system: {RuntimeInformation.OSDescription}.");
        }
#elif NETFRAMEWORK
            lister = new WindowsSystemFontLister();
#else
#error Missing ISystemFontLister for target framework
#endif

        AvailableFonts = new Lazy<IReadOnlyList<SystemFontRecord>>(() =>
        {
            lock (FontSearchDirectoryLock)
            {
                return lister.GetAllFonts(AdditionalFontSearchDirectories).ToArray();
            }
        });

        FontsByFirstChar = new Lazy<IReadOnlyDictionary<char, SystemFontRecord[]>>(() =>
        {
            var fonts = AvailableFonts.Value;
            var byChar = new Dictionary<char, List<SystemFontRecord>>();

            foreach (var record in fonts)
            {
                var fn = Path.GetFileName(record.Path);
                if (string.IsNullOrEmpty(fn))
                {
                    continue;
                }

                var key = char.ToUpperInvariant(fn[0]);
                if (!byChar.TryGetValue(key, out var list))
                {
                    byChar[key] = list = new List<SystemFontRecord>();
                }

                list.Add(record);
            }

            var result = new Dictionary<char, SystemFontRecord[]>(byChar.Count);
            foreach (var kvp in byChar)
            {
                result[kvp.Key] = kvp.Value.ToArray();
            }

            return result;
        });
    }

    // Font name to the file holding it and, in a font collection (.ttc), the index of its face; -1 for a single font.
    private readonly ConcurrentDictionary<string, (string Path, int FaceIndex)> nameToFileNameMap = new(StringComparer.OrdinalIgnoreCase);

    // Tracks font file paths that have already been scanned for name matching, so we never open
    // the same file twice during a search.  Value is always 0 – the dictionary is used as a
    // lock-free concurrent set.
    private readonly ConcurrentDictionary<string, byte> readFiles = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

    // Set once both scan passes over AvailableFonts have completed; every readable font file has had
    // its face names added to nameToFileNameMap before being marked in readFiles.
    private volatile bool allFilesScanned;

    /// <summary>
    /// Create a new <see cref="SystemFontFinder"/>.
    /// </summary>
    private SystemFontFinder()
    { }

    /// <inheritdoc />
    public TrueTypeFont? GetTrueTypeFont(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        if (Cache.TryGetValue(name, out var cached))
        {
            return cached;
        }

        var result = GetTrueTypeFontNamed(name);

        if (result is null && name.Contains('-'))
        {
            result = GetTrueTypeFontNamed(name.Replace("-", string.Empty));
        }

        if (result is null && name.Contains(','))
        {
            result = GetTrueTypeFontNamed(name.Replace(',', '-'));
        }

        if (result is null)
        {
            foreach (var substituteName in GetSubstituteNames(name))
            {
                result = GetTrueTypeFontNamed(substituteName);

                if (result is not null)
                {
                    break;
                }
            }
        }

        if (result is null)
        {
            result = GetTrueTypeFontNamed(name + "-Regular");
        }

        Cache.TryAdd(name, result);

        return result;
    }

    private static string[] GetSubstituteNames(string name)
    {
        if (name.Contains(' '))
        {
            name = name.Replace(" ", string.Empty);
        }

        if (NameSubstitutes.TryGetValue(name, out var values))
        {
            return values;
        }

        return Array.Empty<string>();
    }

    private TrueTypeFont? GetTrueTypeFontNamed(string name)
    {
        if (Cache.TryGetValue(name, out var cachedResult))
        {
            return cachedResult;
        }

        if (TryGetMappedFont(name, out var mappedFont))
        {
            return mappedFont;
        }

        if (allFilesScanned)
        {
            return null;
        }

        // First pass: fonts whose filename starts with the same letter as the requested name –
        // the most likely match.  FontsByFirstChar is built once, making this O(1) vs the
        // previous O(n) LINQ scan that also allocated a string for name[0].ToString().
        char firstChar = char.ToUpperInvariant(name[0]);

        if (FontsByFirstChar.Value.TryGetValue(firstChar, out var candidates))
        {
            foreach (var record in candidates)
            {
                if (TryGetTrueTypeFont(name, record, out var font))
                {
                    return font;
                }
            }
        }

        // Second pass: all remaining fonts (those whose filename does NOT start with the same
        // letter).  We skip first-char matches to avoid re-processing what was already tried
        // above – the original code iterated all fonts a second time without this guard.
        // GetFirstFileNameChar avoids allocating a substring on every iteration.
        foreach (var record in AvailableFonts.Value)
        {
#if NET
            char localFirstChar = Path.GetFileName(record.Path.AsSpan())[0];
#else
            char localFirstChar = Path.GetFileName(record.Path)[0];
#endif

            if (char.ToUpperInvariant(localFirstChar) == firstChar)
            {
                continue; // Already tried in first pass
            }

            if (TryGetTrueTypeFont(name, record, out var font))
            {
                return font;
            }
        }

        allFilesScanned = true;

        // Another search may have read the font's file since the map was checked above, and the passes then skipped it:
        // the names of a file are mapped before it is marked as read.
        return TryGetMappedFont(name, out mappedFont) ? mappedFont : null;
    }

    /// <summary>
    /// Read the font that <paramref name="name"/> is mapped to.
    /// </summary>
    /// <returns><see langword="true"/> if the name is mapped, even if its font cannot be read.</returns>
    private bool TryGetMappedFont(string name, out TrueTypeFont? font)
    {
        font = null;

        if (!nameToFileNameMap.TryGetValue(name, out var location))
        {
            return false;
        }

        var found = location.FaceIndex < 0
            ? TryReadFile(location.Path, false, name, out var result)
            : TryReadCollectionFace(location.Path, location.FaceIndex, out result);

        font = found ? result : null;
        return true;
    }

    private bool TryGetTrueTypeFont(string name, SystemFontRecord record, out TrueTypeFont? font)
    {
        font = null;

        // OpenType files are read the same way: the parser handles TrueType and CFF outlines alike.
        bool isCollection;
        switch (record.Type)
        {
            case SystemFontType.TrueType:
            case SystemFontType.OpenType:
                isCollection = false;
                break;
            case SystemFontType.TrueTypeCollection:
            case SystemFontType.OpenTypeCollection:
                isCollection = true;
                break;
            default:
                return false;
        }

        if (readFiles.ContainsKey(record.Path))
        {
            return false;
        }

        return isCollection
            ? TryReadCollection(record.Path, name, out font)
            : TryReadFile(record.Path, true, name, out font);
    }

    /// <summary>
    /// Map the name of every face of the font collection <paramref name="fileName"/>, reading only their headers and
    /// name tables from the file stream, and load the full file only if one of its faces matches <paramref name="fontName"/>.
    /// </summary>
    private bool TryReadCollection(string fileName, string fontName, out TrueTypeFont? font)
    {
        font = null;

        try
        {
            using var stream = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);

            if (!TryReadCollectionOffsetsFromStream(stream, out var offsets))
            {
                readFiles.TryAdd(fileName, 0);
                return false;
            }

            // Map every face before marking the file as read, so a later search for another of its
            // faces finds it through the map.
            int match = -1;
            for (int i = 0; i < offsets.Length; i++)
            {
                try
                {
                    if (!TryReadFontNameFromStream(stream, offsets[i], out var faceName) || string.IsNullOrEmpty(faceName))
                    {
                        continue;
                    }

                    nameToFileNameMap.TryAdd(faceName!, (fileName, i));
                    if (match < 0 && string.Equals(faceName, fontName, StringComparison.OrdinalIgnoreCase))
                    {
                        match = i;
                    }
                }
                catch (Exception e)
                {
                    System.Diagnostics.Debug.WriteLine(e);
                }
            }

            readFiles.TryAdd(fileName, 0);

            if (match < 0)
            {
                return false;
            }

            var data = new TrueTypeDataBytes(ReadAllBytesFromStream(stream));
            return TryParseCollectionFace(data, offsets[match], out font);
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine(e);
            readFiles.TryAdd(fileName, 0);
            return false;
        }
    }

    /// <summary>
    /// Parse face <paramref name="faceIndex"/> of the font collection <paramref name="fileName"/>.
    /// </summary>
    private static bool TryReadCollectionFace(string fileName, int faceIndex, out TrueTypeFont? font)
    {
        font = null;

        return TryReadCollectionOffsets(fileName, out var data, out var offsets)
               && faceIndex < offsets.Count
               && TryParseCollectionFace(data, offsets[faceIndex], out font);
    }

    private static bool TryReadCollectionOffsets(string fileName, out TrueTypeDataBytes data, out IReadOnlyList<long> offsets)
    {
        try
        {
            data = new TrueTypeDataBytes(File.ReadAllBytes(fileName));
            offsets = TrueTypeFontParser.ReadCollectionOffsets(data);
            return true;
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine(e);
            data = null!;
            offsets = [];
            return false;
        }
    }

    private static bool TryParseCollectionFace(TrueTypeDataBytes data, long offset, out TrueTypeFont? font)
    {
        // Table offsets in a collection are from the start of the file, so the face is parsed in place.
        data.Seek(offset);
        font = TrueTypeFontParser.Parse(data);
        if (IsCidKeyedCff(font))
        {
            font = null;
            return false;
        }

        var psName = font.TableRegister.NameTable?.GetPostscriptName() ?? font.Name;
        if (psName is not null)
        {
            Cache.TryAdd(psName, font);
        }

        return true;
    }

    private bool TryReadFile(string fileName, bool readNameFirst, string fontName, out TrueTypeFont? font)
    {
        font = null;

        try
        {
            if (readNameFirst)
            {
                using var stream = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);

                if (!TryReadFontNameFromStream(stream, 0, out var fontNameFromFile))
                {
                    readFiles.TryAdd(fileName, 0);
                    return false;
                }

                if (!string.IsNullOrEmpty(fontNameFromFile))
                {
                    nameToFileNameMap.TryAdd(fontNameFromFile!, (fileName, -1));
                }

                if (!string.Equals(fontNameFromFile, fontName, StringComparison.OrdinalIgnoreCase))
                {
                    readFiles.TryAdd(fileName, 0);
                    return false;
                }

                var bytes = ReadAllBytesFromStream(stream);
                return TryParseSingleFont(fileName, bytes, fontNameFromFile, out font);
            }
            else
            {
                var bytes = File.ReadAllBytes(fileName);
                return TryParseSingleFont(fileName, bytes, null, out font);
            }
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine(e);
            readFiles.TryAdd(fileName, 0);
            return false;
        }
    }

    private bool TryParseSingleFont(string fileName, byte[] bytes, string? psName, out TrueTypeFont? font)
    {
        var data = new TrueTypeDataBytes(bytes);
        font = TrueTypeFontParser.Parse(data);
        readFiles.TryAdd(fileName, 0);
        if (IsCidKeyedCff(font))
        {
            font = null;
            return false;
        }

        psName ??= font.TableRegister.NameTable?.GetPostscriptName() ?? font.Name;
        if (!string.IsNullOrEmpty(psName))
        {
            Cache.TryAdd(psName!, font);
        }

        return true;
    }

    internal static bool TryReadCollectionOffsetsFromStream(Stream stream, out long[] offsets)
    {
        offsets = Array.Empty<long>();

        var fileLength = stream.Length;
        if (fileLength < 12)
        {
            return false;
        }

        var headerBuf = ArrayPool<byte>.Shared.Rent(12);
        try
        {
            stream.Seek(0, SeekOrigin.Begin);
            if (ReadFully(stream, headerBuf, 0, 12) < 12)
            {
                return false;
            }

            if (headerBuf[0] != (byte)'t' || headerBuf[1] != (byte)'t' || headerBuf[2] != (byte)'c' || headerBuf[3] != (byte)'f')
            {
                return false;
            }

            var count = BinaryPrimitives.ReadUInt32BigEndian(headerBuf.AsSpan(8, 4));
            if (count > (ulong)(fileLength - 12) / 4)
            {
                return false;
            }

            if (count == 0)
            {
                return true;
            }

            int tableBytes = (int)(count * 4);
            var offsetBuf = ArrayPool<byte>.Shared.Rent(tableBytes);
            try
            {
                if (ReadFully(stream, offsetBuf, 0, tableBytes) < tableBytes)
                {
                    return false;
                }

                offsets = new long[count];
                var span = offsetBuf.AsSpan(0, tableBytes);
                for (int i = 0; i < offsets.Length; i++)
                {
                    offsets[i] = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(i * 4, 4));
                }

                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(offsetBuf);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuf);
        }
    }

    internal static bool TryReadFontNameFromStream(Stream stream, long faceOffset, out string? fontName)
    {
        fontName = null;

        var fileLength = stream.Length;
        if (faceOffset < 0 || faceOffset + 12 > fileLength)
        {
            return false;
        }

        // Read the 12-byte offset table + up to 31 table directory entries (512 bytes) in a single read.
        const int initialReadSize = 512;
        int toRead = (int)Math.Min(initialReadSize, fileLength - faceOffset);
        var headerBuf = ArrayPool<byte>.Shared.Rent(toRead);
        uint nameOffset = 0;
        uint nameLength = 0;
        bool foundNameTable = false;

        try
        {
            stream.Seek(faceOffset, SeekOrigin.Begin);
            int bytesRead = ReadFully(stream, headerBuf, 0, toRead);
            if (bytesRead < 12)
            {
                return false;
            }

            int numberOfTables = BinaryPrimitives.ReadUInt16BigEndian(headerBuf.AsSpan(4, 2));
            long maxTablesInFile = (fileLength - faceOffset - 12) / 16;
            if (numberOfTables > maxTablesInFile)
            {
                numberOfTables = (int)maxTablesInFile;
            }

            int directoryBytesNeeded = 12 + (numberOfTables * 16);
            byte[] directoryBuf = headerBuf;
            bool rentedLarger = false;

            try
            {
                if (directoryBytesNeeded > bytesRead)
                {
                    directoryBuf = ArrayPool<byte>.Shared.Rent(directoryBytesNeeded);
                    rentedLarger = true;
                    Buffer.BlockCopy(headerBuf, 0, directoryBuf, 0, bytesRead);
                    bytesRead += ReadFully(stream, directoryBuf, bytesRead, directoryBytesNeeded - bytesRead);
                    numberOfTables = Math.Min(numberOfTables, (bytesRead - 12) / 16);
                }

                var dirSpan = directoryBuf.AsSpan(12, numberOfTables * 16);
                for (int i = 0; i < numberOfTables; i++)
                {
                    var entry = dirSpan.Slice(i * 16, 16);
                    if (entry[0] == (byte)'n' && entry[1] == (byte)'a' && entry[2] == (byte)'m' && entry[3] == (byte)'e')
                    {
                        uint length = BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(12, 4));
                        if (length > 0)
                        {
                            nameOffset = BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(8, 4));
                            nameLength = length;
                            foundNameTable = true;
                            break;
                        }
                    }
                }
            }
            finally
            {
                if (rentedLarger)
                {
                    ArrayPool<byte>.Shared.Return(directoryBuf);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuf);
        }

        if (!foundNameTable || nameOffset >= fileLength)
        {
            return false;
        }

        int nameBytesToRead = (int)Math.Min((long)nameLength, fileLength - nameOffset);
        if (nameBytesToRead < 6)
        {
            return false;
        }

        var nameBuf = ArrayPool<byte>.Shared.Rent(nameBytesToRead);
        try
        {
            stream.Seek(nameOffset, SeekOrigin.Begin);
            int actualRead = ReadFully(stream, nameBuf, 0, nameBytesToRead);
            if (actualRead < 6)
            {
                return false;
            }

            fontName = NameTableParser.ReadPostscriptOrFontName(nameBuf.AsSpan(0, actualRead));
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(nameBuf);
        }
    }

    private static byte[] ReadAllBytesFromStream(FileStream stream)
    {
        var length = stream.Length;
        if (length > int.MaxValue)
        {
            throw new IOException("Font file exceeds maximum supported size.");
        }

        var bytes = new byte[(int)length];
        stream.Seek(0, SeekOrigin.Begin);
        int totalRead = ReadFully(stream, bytes, 0, bytes.Length);
        if (totalRead != bytes.Length)
        {
            Array.Resize(ref bytes, totalRead);
        }

        return bytes;
    }

    private static int ReadFully(Stream stream, byte[] buffer, int offset, int count)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            int read = stream.Read(buffer, offset + totalRead, count - totalRead);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead;
    }

    /// <summary>
    /// Whether the font has CID-keyed CFF outlines, which glyphs cannot be read from correctly yet: such a font is
    /// not returned, as if it was not installed.
    /// </summary>
    /// <remarks>
    /// TODO (CID-keyed CFF, mostly CJK OpenType fonts such as Source Han / Noto Sans CJK .otf and .otc/.ttc):
    /// <see cref="TrueTypeFont"/> resolves a character code to a glyph index (cmap or supplied mapping), then asks the
    /// CFF for that glyph's name with <c>CompactFontFormatFont.GetCharacterName(glyphIndex, isCid: true)</c>. For a
    /// CID-keyed CFF that calls <c>Charset.GetNameByStringId(glyphIndex)</c>, i.e. it looks up the glyph whose CID
    /// equals the glyph index: right only when the charset maps glyph indexes to themselves, which installed CJK fonts
    /// generally do not, so glyphs would come out wrong. It is also a linear scan of the charset on every lookup.
    /// To fix: give the CFF font a path/bounding-box lookup by glyph index (CharStrings INDEX position, which is what
    /// the cmap gives), use it from TrueTypeFont's CFF branch, check the embedded CFF-in-OpenType CID case
    /// (https://github.com/UglyToad/PdfPig/issues/1320, P2P-33713919.pdf) still renders, then remove this check.
    /// </remarks>
    private static bool IsCidKeyedCff(TrueTypeFont font)
    {
        var cff = font.CffFontCollection?.FirstFont;
        return cff is CompactFontFormatCidFont || cff?.Charset.IsCidCharset == true;
    }

    /// <summary>
    /// Register the font programs to draw <paramref name="font"/> with whenever a document uses it without embedding
    /// it, replacing any previous registration. Without one, such glyphs have no outline and renderers fall back to an
    /// installed font, so output varies between machines.
    /// </summary>
    /// <param name="font">The Standard 14 font to substitute.</param>
    /// <param name="fontPrograms">
    /// One or more Compact Font Format (CFF), Adobe Type 1 (PFB or PFA), TrueType or OpenType (TrueType or CFF outlines)
    /// font programs, or TrueType/OpenType collections (TTC/OTC), from which the faces whose PostScript name is
    /// <paramref name="font"/>'s are used, or all faces if none is. Each glyph comes from
    /// the first program that has it, looked up by its glyph name (TrueType: post table name, else its Unicode value
    /// through the (3,1) cmap, else its code in <paramref name="font"/>'s built-in encoding through the (3,0) cmap).
    /// A program without the standard name is also searched for the usual alternative: ligatures by their components
    /// (<c>f_i</c> for <c>fi</c>, <c>f_f_l</c> for <c>ffl</c>...) and <c>elipsis</c>, ArialMT's spelling of <c>ellipsis</c>.
    /// </param>
    /// <remarks>
    /// Process-wide. Applies to fonts read after the call: documents keep the fonts they have already loaded.
    /// </remarks>
    /// <exception cref="ArgumentException">A program cannot be parsed.</exception>
    public static void AddSubstituteFont(Standard14Font font, params byte[][] fontPrograms)
    {
        if (fontPrograms is null || fontPrograms.Length == 0 || fontPrograms.Any(p => p is null))
        {
            throw new ArgumentNullException(nameof(fontPrograms));
        }

        var substitute = new SubstituteFont(font, fontPrograms.Select(p => (Func<byte[]>)(() => p)).ToArray());
        if (!substitute.LoadAll())
        {
            throw new ArgumentException($"Could not parse a substitute font program for {font}.", nameof(fontPrograms));
        }

        SubstituteFonts[font] = substitute;
    }

    /// <summary>
    /// Register the font programs to draw <paramref name="font"/> with, like
    /// <see cref="AddSubstituteFont(Standard14Font, byte[][])"/>, but read each program only the first time a document
    /// needs one of its glyphs. A program that fails to load is skipped.
    /// </summary>
    /// <param name="font">The Standard 14 font to substitute.</param>
    /// <param name="fontProgramLoaders">Functions returning the font programs, in lookup order. Called at most once each.</param>
    public static void AddSubstituteFont(Standard14Font font, params Func<byte[]>[] fontProgramLoaders)
    {
        if (fontProgramLoaders is null || fontProgramLoaders.Length == 0 || fontProgramLoaders.Any(p => p is null))
        {
            throw new ArgumentNullException(nameof(fontProgramLoaders));
        }

        SubstituteFonts[font] = new SubstituteFont(font, fontProgramLoaders);
    }

    /// <summary>
    /// Remove the substitute registered for <paramref name="font"/> with <see cref="AddSubstituteFont(Standard14Font, byte[][])"/>.
    /// </summary>
    /// <returns><see langword="true"/> if there was one.</returns>
    public static bool RemoveSubstituteFont(Standard14Font font)
    {
        return SubstituteFonts.TryRemove(font, out _);
    }

    /// <summary>
    /// Get the substitute registered for the Standard 14 font <paramref name="fontName"/> maps to, including additional
    /// names such as <c>Symbol,Bold</c> and loose matches such as <c>ABCDEF+Helvetica</c> or <c>Arial-Bold</c>
    /// (see <see cref="Standard14.TryGetStandard14Font"/>).
    /// </summary>
    public static bool TryGetSubstituteFont(string? fontName, out SubstituteFont? substitute)
    {
        substitute = null;

        return !SubstituteFonts.IsEmpty
               && fontName is not null
               && Standard14.TryGetStandard14Font(fontName, out var font)
               && SubstituteFonts.TryGetValue(font, out substitute);
    }

    /// <summary>
    /// Add a directory to the list of additional directories where to search for fonts.
    /// </summary>
    /// <param name="directory"></param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the available fonts have already been initialized and the font search directory is added too late.
    /// </exception>
    public static void AddFontSearchDirectory(string directory)
    {
        lock (FontSearchDirectoryLock)
        {
            if (AvailableFonts.IsValueCreated)
            {
                throw new InvalidOperationException("A font search directory cannot be added after the font collection has been initialized.");
            }

            if (!string.IsNullOrWhiteSpace(directory))
            {
                AdditionalFontSearchDirectories.Add(directory);
            }
        }
    }
}
