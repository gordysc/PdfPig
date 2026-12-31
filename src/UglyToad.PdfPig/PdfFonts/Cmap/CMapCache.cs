namespace UglyToad.PdfPig.PdfFonts.Cmap
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics.CodeAnalysis;
    using Core;
    using Parser;

    internal static class CMapCache
    {
        private static readonly ConcurrentDictionary<string, CMap?> Cache =
            new ConcurrentDictionary<string, CMap?>(StringComparer.OrdinalIgnoreCase);

        private static readonly CMapParser CMapParser = new CMapParser();

        public static bool TryGet(string name, StackDepthGuard stackDepthGuard, [NotNullWhen(true)] out CMap? result)
        {
            return TryGet(name, stackDepthGuard, activeExternalNames: null, out result);
        }

        internal static bool TryGet(
            string name,
            StackDepthGuard stackDepthGuard,
            HashSet<string>? activeExternalNames,
            [NotNullWhen(true)] out CMap? result)
        {
            if (Cache.TryGetValue(name, out result))
            {
                return result is not null;
            }

            if (activeExternalNames is not null && activeExternalNames.Contains(name))
            {
                throw new InvalidOperationException($"Cyclic external cmap reference detected: {name}");
            }

            if (!CMapParser.HasExternalResource(name))
            {
                Cache.TryAdd(name, null);
                result = null;
                return false;
            }

            activeExternalNames ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            activeExternalNames.Add(name);
            try
            {
                if (CMapParser.TryParseExternal(name, stackDepthGuard, activeExternalNames, out var parsed))
                {
                    result = Cache.GetOrAdd(name, parsed)!;
                    return true;
                }
            }
            finally
            {
                activeExternalNames.Remove(name);
            }

            result = null;
            return false;
        }

        public static CMap Parse(IInputBytes bytes, StackDepthGuard stackDepthGuard)
        {
            if (bytes is null)
            {
                throw new ArgumentNullException(nameof(bytes));
            }

            return CMapParser.Parse(bytes, stackDepthGuard);
        }
    }
}
