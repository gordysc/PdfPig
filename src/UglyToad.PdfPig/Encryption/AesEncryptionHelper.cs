namespace UglyToad.PdfPig.Encryption
{
    using System;
#if !NET6_0_OR_GREATER
    using System.Runtime.InteropServices;
#endif
    using System.Security.Cryptography;

    internal static class AesEncryptionHelper
    {
        private const int IvLength = 16;

        public static byte[] Encrypt256()
        {
            // See https://stackoverflow.com/questions/73779169/cryptographicexception-bad-pkcs7-padding-invalid-length-0-cannot-decrypt-sa
            throw new NotImplementedException();
        }

        public static byte[] Decrypt(byte[] data, byte[] finalKey)
        {
            if (data.Length == 0)
            {
                return data;
            }

            if (data.Length < IvLength)
            {
                throw new ArgumentException("AES encrypted data must contain at least a 16-byte IV.", nameof(data));
            }

            if (data.Length == IvLength)
            {
                return [];
            }

            using (var aes = Aes.Create())
            {
                aes.Key = finalKey;
                return Decrypt(aes, data, finalKey);
            }
        }

        public static byte[] Decrypt(Aes aes, ReadOnlyMemory<byte> data, byte[]? key = null, byte[]? ivBuffer = null)
        {
            var span = data.Span;
            if (span.Length == 0)
            {
                return [];
            }

            if (span.Length < IvLength)
            {
                throw new ArgumentException("AES encrypted data must contain at least a 16-byte IV.", nameof(data));
            }

            if (span.Length == IvLength)
            {
                return [];
            }

#if NET6_0_OR_GREATER
            return aes.DecryptCbc(span.Slice(IvLength), span.Slice(0, IvLength), PaddingMode.PKCS7);
#else
            var iv = ivBuffer ?? new byte[IvLength];
            span.Slice(0, IvLength).CopyTo(iv);

            using (var decryptor = key != null ? aes.CreateDecryptor(key, iv) : aes.CreateDecryptor(aes.Key, iv))
            {
                if (MemoryMarshal.TryGetArray(data, out var segment) && segment.Array != null)
                {
                    return decryptor.TransformFinalBlock(segment.Array, segment.Offset + IvLength, segment.Count - IvLength);
                }

                var encrypted = span.Slice(IvLength).ToArray();
                return decryptor.TransformFinalBlock(encrypted, 0, encrypted.Length);
            }
#endif
        }
    }
}
