namespace UglyToad.PdfPig.PdfFonts.Cmap
{
    using System;
    using System.Runtime.CompilerServices;

    /// <summary>
    ///  A codespace range is specified by a pair of codes of some particular length giving the lower and upper bounds of that range.
    /// </summary>
    internal sealed class CodespaceRange
    {
        /// <summary>
        /// The lower-bound of this range.
        /// </summary>
        public ReadOnlyMemory<byte> Start { get; }

        /// <summary>
        /// The upper-bound of this range.
        /// </summary>
        public ReadOnlyMemory<byte> End { get; }

        /// <summary>
        /// The lower-bound of this range as an integer.
        /// </summary>
        public int StartInt { get; }

        /// <summary>
        /// The upper-bound of this range as an integer.
        /// </summary>
        public int EndInt { get; }

        /// <summary>
        /// The number of bytes for numbers in this range.
        /// </summary>
        public int CodeLength { get; }

        /// <summary>
        /// Creates a new instance of <see cref="CodespaceRange"/>.
        /// </summary>
        public CodespaceRange(ReadOnlyMemory<byte> start, ReadOnlyMemory<byte> end)
        {
            Start = start;
            End = end;
            StartInt = start.Span.ToInt();
            EndInt = end.Span.ToInt();
            CodeLength = start.Length;
        }

        /// <summary>
        /// Returns <see langword="true"/> if the given code bytes match this codespace range.
        /// </summary>
        public bool Matches(byte[] code)
        {
            if (code is null)
            {
                throw new ArgumentNullException(nameof(code));
            }

            return IsFullMatch((ReadOnlySpan<byte>)code);
        }

        /// <summary>
        /// Returns true if the given code bytes match this codespace range.
        /// </summary>
        public bool IsFullMatch(byte[] code, int codeLength)
        {
            if (code is null)
            {
                throw new ArgumentNullException(nameof(code));
            }

            // the code must be the same length as the bounding codes
            if (codeLength != CodeLength)
            {
                return false;
            }

            return IsFullMatch(((ReadOnlySpan<byte>)code).Slice(0, codeLength));
        }

        /// <summary>
        /// Returns true if the given code bytes match this codespace range.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsFullMatch(ReadOnlySpan<byte> code)
        {
            if (code.Length != CodeLength)
            {
                return false;
            }

            var value = code.ToInt();
            return value >= StartInt && value <= EndInt;
        }

        /// <summary>
        /// Returns true if the given pre-decoded integer code and byte length match this codespace range.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsFullMatch(int codeValue, int codeLength)
        {
            return codeLength == CodeLength && codeValue >= StartInt && codeValue <= EndInt;
        }

        public override string ToString()
        {
            return $"Length {CodeLength}: {StartInt} -> {EndInt}";
        }
    }
}
