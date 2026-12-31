namespace UglyToad.PdfPig.Tokens
{
    using System;
    using System.Collections.Generic;
    using System.Text;

    /// <summary>
    /// A token containing string data where the string is encoded as hexadecimal.
    /// </summary>
    public sealed class HexToken : IDataToken<string>
    {
        private string? _data;

        /// <summary>
        /// The string contained in the hex data.
        /// </summary>
        public string Data => _data ??= DecodeBytes(_bytes);

        private readonly byte[] _bytes;

        /// <summary>
        /// The bytes of the hex data.
        /// </summary>
        public ReadOnlySpan<byte> Bytes => _bytes;

        /// <summary>
        /// The memory of the hex data.
        /// </summary>
        public ReadOnlyMemory<byte> Memory => _bytes;

        /// <summary>
        /// Create a new <see cref="HexToken"/> from the provided hex characters.
        /// </summary>
        /// <param name="characters">A set of hex characters 0-9, A - F, a - f representing a string.</param>
        public HexToken(ReadOnlySpan<char> characters)
        {
            if (characters == null)
            {
                throw new ArgumentNullException(nameof(characters));
            }

            // if the final character is missing, it is considered to be a 0, as per 7.3.4.3
            // adding 1 to the characters array length ensure the size of the byte array is correct
            // in all situations
            var bytes = new byte[(characters.Length + 1) / 2];
            int index = 0;

            for (var i = 0; i < characters.Length; i += 2)
            {
                char high = characters[i];
                char low = i == characters.Length - 1 ? '0' : characters[i + 1];

                bytes[index++] = ConvertPair(high, low);
            }

            _bytes = bytes;
        }

        internal HexToken(byte[] bytes)
        {
            _bytes = bytes ?? throw new ArgumentNullException(nameof(bytes));
        }

        private static string DecodeBytes(byte[] bytes)
        {
            if (bytes.Length == 0)
            {
                return string.Empty;
            }

            // PDF 2.0 added UTF-8, marked by a byte order mark, as a text string encoding, see ISO 32000-2, 7.9.2.2.
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }

            // Handle UTF-16BE format strings.
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            }

#if NET6_0_OR_GREATER
            var nonZeroCount = bytes.Length;
            if (bytes.AsSpan().IndexOf((byte)0) >= 0)
            {
                nonZeroCount = 0;
                for (var i = 0; i < bytes.Length; i++)
                {
                    if (bytes[i] != 0)
                    {
                        nonZeroCount++;
                    }
                }

                if (nonZeroCount == 0)
                {
                    return string.Empty;
                }
            }

            return string.Create(nonZeroCount, bytes, static (chars, src) =>
            {
                var pos = 0;
                for (var i = 0; i < src.Length; i++)
                {
                    var b = src[i];
                    if (b != 0)
                    {
                        chars[pos++] = (char)b;
                    }
                }
            });
#else
            var chars = new char[bytes.Length];
            var pos = 0;
            for (var i = 0; i < bytes.Length; i++)
            {
                var b = bytes[i];
                if (b != 0)
                {
                    chars[pos++] = (char)b;
                }
            }

            return pos == 0 ? string.Empty : new string(chars, 0, pos);
#endif
        }

        /// <summary>
        /// Convert two hex characters to a byte.
        /// </summary>
        /// <param name="high">The high nibble.</param>
        /// <param name="low">The low nibble.</param>
        /// <returns>The byte.</returns>
        public static byte ConvertPair(char high, char low)
        {
            var highByte = GetNibble(high);
            var lowByte = GetNibble(low);

            return (byte)(highByte << 4 | lowByte);
        }

        private static byte GetNibble(char c)
        {
            if (c >= '0' && c <= '9')
            {
                return (byte)(c - '0');
            }

            if (c >= 'A' && c <= 'F')
            {
                return (byte)(c - 'A' + 10);
            }

            if (c >= 'a' && c <= 'f')
            {
                return (byte)(c - 'a' + 10);
            }

            throw new KeyNotFoundException($"The given key '{c}' was not present in the dictionary.");
        }

        /// <summary>
        /// Convert the bytes in this hex token to an integer.
        /// </summary>
        /// <param name="token">The token containing the data to convert.</param>
        /// <returns>The integer corresponding to the bytes.</returns>
        public static int ConvertHexBytesToInt(HexToken token)
        {
            if (token == null)
            {
                throw new ArgumentNullException(nameof(token));
            }

            var bytes = token.Bytes;

            var value = bytes[0] & 0xFF;
            if (bytes.Length == 2)
            {
                value <<= 8;
                value += bytes[1] & 0xFF;
            }

            return value;
        }
        
        /// <inheritdoc />
        public override int GetHashCode()
        {
            return Data.GetHashCode();
        }

        /// <inheritdoc />
        public override bool Equals(object? obj)
        {
            return obj is IToken token && Equals(token);
        }

        /// <inheritdoc />
        public bool Equals(IToken obj)
        {
            if (ReferenceEquals(this, obj))
            {
                return true;
            }

            if (obj is not HexToken other)
            {
                return false;
            }

            return Data == other.Data;
        }

        /// <summary>
        /// Converts the binary data back to a hex string representation.
        /// </summary>
        public string GetHexString()
        {
#if NET8_0_OR_GREATER
            return Convert.ToHexString(Bytes);
#else
            return BitConverter.ToString(_bytes).Replace("-", string.Empty);
#endif
        }
    }
}