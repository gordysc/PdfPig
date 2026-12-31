namespace UglyToad.PdfPig.Encryption
{
    using System;

    internal static class RC4
    {
        public static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return [];
            }

            Span<byte> s = stackalloc byte[256];
            InitializeState(key, s);
            return EncryptWithState(s, data);
        }

        public static void InitializeState(ReadOnlySpan<byte> key, Span<byte> state)
        {
            // Key-scheduling algorithm
            for (var i = 0; i < 256; i++)
            {
                state[i] = (byte)i;
            }

            var j = 0;
            var keyIndex = 0;
            var keyLength = key.Length;
            for (var i = 0; i < 256; i++)
            {
                var si = state[i];
                j = (j + si + key[keyIndex]) & 0xFF;

                state[i] = state[j];
                state[j] = si;

                if (++keyIndex == keyLength)
                {
                    keyIndex = 0;
                }
            }
        }

        public static byte[] EncryptWithState(ReadOnlySpan<byte> initialState, ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return [];
            }

            Span<byte> s = stackalloc byte[256];
            initialState.CopyTo(s);

            var result = new byte[data.Length];

            // Pseudo-random generation algorithm
            var j = 0;
            var i = 0;
            for (var step = 0; step < data.Length; step++)
            {
                i = (i + 1) & 0xFF;
                var si = s[i];
                j = (j + si) & 0xFF;
                var sj = s[j];

                s[i] = sj;
                s[j] = si;

                var k = s[(si + sj) & 0xFF];
                result[step] = (byte)(data[step] ^ k);
            }

            return result;
        }
    }
}
