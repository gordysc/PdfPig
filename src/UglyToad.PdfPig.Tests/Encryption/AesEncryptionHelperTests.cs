namespace UglyToad.PdfPig.Tests.Encryption
{
    using System.Security.Cryptography;
    using PdfPig.Core;
    using PdfPig.Encryption;

    public class AesEncryptionHelperTests
    {
        [Fact]
        public void CanDecryptDateString()
        {
            var key = new byte[]
            {
                54, 109, 249, 186, 109, 210, 209, 44, 94, 28, 227, 232, 73, 86, 128, 186
            };

            var data = new byte[]
            {
                123, 28, 227, 85, 79, 126, 149, 28, 211, 96, 199, 192, 105, 149, 76, 231,
                8, 136, 51, 141, 139, 44, 0, 230, 228, 116, 12, 145, 132, 157, 5, 123, 235, 247, 232, 244, 36, 217, 73, 147, 157, 124, 27, 143, 255, 79, 220, 194
            };

            var output = AesEncryptionHelper.Decrypt(data, key);

            var actual = OtherEncodings.BytesAsLatin1String(output);

            Assert.Equal("D:20180808103317-07'00'", actual);
        }

        [Fact]
        public void EmptyDataReturnsEmpty()
        {
            var key = new byte[16];
            Assert.Empty(AesEncryptionHelper.Decrypt([], key));
        }

        [Fact]
        public void IvOnlyDataReturnsEmpty()
        {
            var key = new byte[16];
            var ivOnly = new byte[16];
            Assert.Empty(AesEncryptionHelper.Decrypt(ivOnly, key));
        }

        [Fact]
        public void TruncatedIvThrowsArgumentException()
        {
            var key = new byte[16];
            var truncated = new byte[10];
            Assert.Throws<ArgumentException>(() => AesEncryptionHelper.Decrypt(truncated, key));
        }

        [Fact]
        public void ReusableAesInstanceDecryptsMultipleCiphertexts()
        {
            var key = new byte[32];
            for (var i = 0; i < key.Length; i++)
            {
                key[i] = (byte)(i + 1);
            }

            using var aes = Aes.Create();
            aes.Key = key;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;

            var iv1 = new byte[16];
            var iv2 = new byte[16];
            for (var i = 0; i < 16; i++)
            {
                iv1[i] = (byte)(i * 3);
                iv2[i] = (byte)(255 - i * 5);
            }

            var plain1 = "First secret payload"u8.ToArray();
            var plain2 = "Second longer secret payload with more blocks 0123456789"u8.ToArray();

            var ct1 = aes.EncryptCbc(plain1, iv1, PaddingMode.PKCS7);
            var ct2 = aes.EncryptCbc(plain2, iv2, PaddingMode.PKCS7);

            var msg1 = new byte[16 + ct1.Length];
            Buffer.BlockCopy(iv1, 0, msg1, 0, 16);
            Buffer.BlockCopy(ct1, 0, msg1, 16, ct1.Length);

            var msg2 = new byte[16 + ct2.Length];
            Buffer.BlockCopy(iv2, 0, msg2, 0, 16);
            Buffer.BlockCopy(ct2, 0, msg2, 16, ct2.Length);

            var dec1 = AesEncryptionHelper.Decrypt(aes, msg1, key);
            var dec2 = AesEncryptionHelper.Decrypt(aes, msg2, key);
            var decEmpty = AesEncryptionHelper.Decrypt(aes, iv1, key);

            Assert.Equal(plain1, dec1);
            Assert.Equal(plain2, dec2);
            Assert.Empty(decEmpty);
        }
    }
}
