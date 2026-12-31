namespace UglyToad.PdfPig.Tests.Encryption
{
    using System.Security.Cryptography;
    using System.Text;
    using PdfPig.Core;
    using PdfPig.CrossReference;
    using PdfPig.Encryption;
    using PdfPig.Filters;
    using PdfPig.Parser.FileStructure;
    using PdfPig.Tokenization.Scanner;
    using PdfPig.Tokens;

    public class EncryptionHandlerTests
    {
        private static readonly byte[] Padding =
        [
            0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41,
            0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
            0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80,
            0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A
        ];

        public enum Mode
        {
            Rc4_128,
            Aes128,
            Aes256R5,
            Aes256R6
        }

        [Theory]
        [InlineData(Mode.Rc4_128)]
        [InlineData(Mode.Aes128)]
        [InlineData(Mode.Aes256R5)]
        [InlineData(Mode.Aes256R6)]
        public void DecryptsLargeDictionaryWithoutMutatingOriginal(Mode mode)
        {
            using var setup = CreateHandler(mode, "secret");
            var reference = new IndirectReference(42, 0);

            var entries = new Dictionary<NameToken, IToken>();
            var originalEncryptedTokens = new Dictionary<string, IToken>();
            const int pairCount = 125; // 250 encrypted values + 2 unencrypted values

            entries[NameToken.Type] = NameToken.Create("Custom");
            entries[NameToken.Count] = new NumericToken(pairCount * 2);

            for (var i = 0; i < pairCount; i++)
            {
                var strKey = $"S{i}";
                var hexKey = $"H{i}";
                var strCipher = Encrypt(mode, setup.FileKey, reference, Encoding.Latin1.GetBytes($"StringValue_{i}"));
                var hexCipher = Encrypt(mode, setup.FileKey, reference, Encoding.Latin1.GetBytes($"HexValue_{i}"));

                var strToken = new StringToken(strCipher);
                var hexToken = new HexToken(hexCipher);

                entries[NameToken.Create(strKey)] = strToken;
                entries[NameToken.Create(hexKey)] = hexToken;
                originalEncryptedTokens[strKey] = strToken;
                originalEncryptedTokens[hexKey] = hexToken;
            }

            var originalDict = new DictionaryToken(entries);
            var decrypted = Assert.IsType<DictionaryToken>(setup.Handler.Decrypt(reference, originalDict));

            Assert.NotSame(originalDict, decrypted);
            Assert.Equal(originalDict.Data.Count, decrypted.Data.Count);

            for (var i = 0; i < pairCount; i++)
            {
                var strKey = $"S{i}";
                var hexKey = $"H{i}";

                var decryptedStr = Assert.IsType<StringToken>(decrypted.Data[strKey]);
                var decryptedHex = Assert.IsType<HexToken>(decrypted.Data[hexKey]);

                Assert.Equal($"StringValue_{i}", decryptedStr.Data);
                Assert.Equal($"HexValue_{i}", decryptedHex.Data);

                // Original dictionary must not be mutated.
                Assert.Same(originalEncryptedTokens[strKey], originalDict.Data[strKey]);
                Assert.Same(originalEncryptedTokens[hexKey], originalDict.Data[hexKey]);
            }
        }

        [Theory]
        [InlineData(Mode.Rc4_128)]
        [InlineData(Mode.Aes128)]
        [InlineData(Mode.Aes256R5)]
        [InlineData(Mode.Aes256R6)]
        public void DecryptsStreamsStringsAndHexTokenEncodings(Mode mode)
        {
            using var setup = CreateHandler(mode, "secret");
            var ref1 = new IndirectReference(10, 0);
            var ref2 = new IndirectReference(11, 2);

            // 1. StreamToken
            var streamPlain = Encoding.UTF8.GetBytes("BT /F1 12 Tf (Decrypted Stream Content) Tj ET");
            var streamCipher = Encrypt(mode, setup.FileKey, ref1, streamPlain);
            var streamTitleCipher = Encrypt(mode, setup.FileKey, ref1, Encoding.Latin1.GetBytes("StreamTitle"));
            var streamDict = new DictionaryToken(new Dictionary<NameToken, IToken>
            {
                [NameToken.Length] = new NumericToken(streamCipher.Length),
                [NameToken.Title] = new StringToken(streamTitleCipher)
            });
            var decryptedStream = Assert.IsType<StreamToken>(setup.Handler.Decrypt(ref1, new StreamToken(streamDict, streamCipher)));
            Assert.Equal(streamPlain, decryptedStream.Data.ToArray());
            Assert.Equal("StreamTitle", Assert.IsType<StringToken>(decryptedStream.StreamDictionary.Data[NameToken.Title.Data]).Data);

            // 2. Empty and IV-only AES StringToken & HexToken
            var emptyDecryptedStr = Assert.IsType<StringToken>(setup.Handler.Decrypt(ref1, new StringToken(Array.Empty<byte>())));
            Assert.Empty(emptyDecryptedStr.Bytes.ToArray());
            Assert.Equal(string.Empty, emptyDecryptedStr.Data);

            var emptyDecryptedHex = Assert.IsType<HexToken>(setup.Handler.Decrypt(ref1, new HexToken(Array.Empty<byte>())));
            Assert.Empty(emptyDecryptedHex.Bytes.ToArray());
            Assert.Equal(string.Empty, emptyDecryptedHex.Data);

            if (mode != Mode.Rc4_128)
            {
                var ivOnly = new byte[16];
                for (var i = 0; i < 16; i++) ivOnly[i] = (byte)(i + 1);
                var ivStr = Assert.IsType<StringToken>(setup.Handler.Decrypt(ref1, new StringToken(ivOnly)));
                var ivHex = Assert.IsType<HexToken>(setup.Handler.Decrypt(ref1, new HexToken(ivOnly)));
                Assert.Empty(ivStr.Bytes.ToArray());
                Assert.Empty(ivHex.Bytes.ToArray());
            }

            // 3. UTF-16BE BOM, UTF-8 BOM, and null-containing HexToken on a different IndirectReference
            var utf16Text = "Héllo 日本語";
            var utf16Payload = Encoding.BigEndianUnicode.GetBytes(utf16Text);
            var utf16WithBom = new byte[2 + utf16Payload.Length];
            utf16WithBom[0] = 0xFE;
            utf16WithBom[1] = 0xFF;
            Buffer.BlockCopy(utf16Payload, 0, utf16WithBom, 2, utf16Payload.Length);

            var utf8Text = "UTF-8 Café ✓";
            var utf8Payload = Encoding.UTF8.GetBytes(utf8Text);
            var utf8WithBom = new byte[3 + utf8Payload.Length];
            utf8WithBom[0] = 0xEF;
            utf8WithBom[1] = 0xBB;
            utf8WithBom[2] = 0xBF;
            Buffer.BlockCopy(utf8Payload, 0, utf8WithBom, 3, utf8Payload.Length);

            var nullContaining = new byte[] { 0x00, (byte)'A', 0x00, (byte)'B', 0x00, (byte)'C' };

            var encUtf16Str = new StringToken(Encrypt(mode, setup.FileKey, ref2, utf16WithBom));
            var encUtf16Hex = new HexToken(Encrypt(mode, setup.FileKey, ref2, utf16WithBom));
            var encUtf8Str = new StringToken(Encrypt(mode, setup.FileKey, ref2, utf8WithBom));
            var encUtf8Hex = new HexToken(Encrypt(mode, setup.FileKey, ref2, utf8WithBom));
            var encNullHex = new HexToken(Encrypt(mode, setup.FileKey, ref2, nullContaining));

            var decUtf16Str = Assert.IsType<StringToken>(setup.Handler.Decrypt(ref2, encUtf16Str));
            var decUtf16Hex = Assert.IsType<HexToken>(setup.Handler.Decrypt(ref2, encUtf16Hex));
            var decUtf8Str = Assert.IsType<StringToken>(setup.Handler.Decrypt(ref2, encUtf8Str));
            var decUtf8Hex = Assert.IsType<HexToken>(setup.Handler.Decrypt(ref2, encUtf8Hex));
            var decNullHex = Assert.IsType<HexToken>(setup.Handler.Decrypt(ref2, encNullHex));

            Assert.Equal(utf16Text, decUtf16Str.Data);
            Assert.Equal(utf16Text, decUtf16Hex.Data);
            Assert.Equal(utf16WithBom, decUtf16Hex.Bytes.ToArray());

            Assert.Equal(utf8Text, decUtf8Str.Data);
            Assert.Equal(utf8Text, decUtf8Hex.Data);
            Assert.Equal(utf8WithBom, decUtf8Hex.Bytes.ToArray());

            Assert.Equal("ABC", decNullHex.Data);
            Assert.Equal(nullContaining, decNullHex.Bytes.ToArray());
        }

        [Fact]
        public void UnmodifiedDictionaryAndArrayReturnSameInstance()
        {
            using var setup = CreateHandler(Mode.Aes128, "secret");
            var reference = new IndirectReference(5, 0);

            var array = new ArrayToken([new NumericToken(0), new NumericToken(0), new NumericToken(612), new NumericToken(792)]);
            var dict = new DictionaryToken(new Dictionary<NameToken, IToken>
            {
                [NameToken.Type] = NameToken.Page,
                [NameToken.MediaBox] = array,
                [NameToken.Count] = new NumericToken(1)
            });

            var result = setup.Handler.Decrypt(reference, dict);
            Assert.Same(dict, result);
        }

        [Theory]
        [InlineData(Mode.Rc4_128)]
        [InlineData(Mode.Aes128)]
        [InlineData(Mode.Aes256R5)]
        [InlineData(Mode.Aes256R6)]
        public void DisposeIsIdempotentAndPreventsSubsequentDecryption(Mode mode)
        {
            var setup = CreateHandler(mode, "secret");
            var handler = setup.Handler;
            var reference = new IndirectReference(1, 0);
            var cipher = new StringToken(Encrypt(mode, setup.FileKey, reference, Encoding.Latin1.GetBytes("ok")));

            Assert.Equal("ok", Assert.IsType<StringToken>(handler.Decrypt(reference, cipher)).Data);

            handler.Dispose();
            handler.Dispose(); // idempotent

            Assert.Throws<ObjectDisposedException>(() => handler.Decrypt(reference, cipher));
        }

        [Fact]
        public void PdfTokenScannerDisposesEncryptionHandlerOnDisposeAndUpdate()
        {
            var setup1 = CreateHandler(Mode.Aes256R6, "secret");
            var setup2 = CreateHandler(Mode.Aes128, "secret");
            var reference = new IndirectReference(1, 0);

            var inputBytes = new MemoryInputBytes(Array.Empty<byte>());
            var locationProvider = new ObjectLocationProvider(
                new Dictionary<IndirectReference, XrefLocation>(),
                null,
                inputBytes);
            var scanner = new PdfTokenScanner(
                inputBytes,
                locationProvider,
                new FilterProviderWithLookup(DefaultFilterProvider.Instance),
                setup1.Handler,
                new FileHeaderOffset(0),
                new ParsingOptions(),
                new StackDepthGuard(100));

            // Replacing handler disposes the previous one.
            scanner.UpdateEncryptionHandler(setup2.Handler);
            Assert.Throws<ObjectDisposedException>(() => setup1.Handler.Decrypt(reference, new StringToken(Array.Empty<byte>())));

            // Disposing scanner disposes the active handler.
            scanner.Dispose();
            Assert.Throws<ObjectDisposedException>(() => setup2.Handler.Decrypt(reference, new StringToken(Array.Empty<byte>())));

            // NoOpEncryptionHandler.Instance remains usable after Dispose.
            NoOpEncryptionHandler.Instance.Dispose();
            var token = new NumericToken(7);
            Assert.Same(token, NoOpEncryptionHandler.Instance.Decrypt(reference, token));
        }

        private sealed class HandlerSetup : IDisposable
        {
            public EncryptionHandler Handler { get; }
            public byte[] FileKey { get; }

            public HandlerSetup(EncryptionHandler handler, byte[] fileKey)
            {
                Handler = handler;
                FileKey = fileKey;
            }

            public void Dispose() => Handler.Dispose();
        }

        private static HandlerSetup CreateHandler(Mode mode, string password)
        {
            var fileId = new byte[16];
            for (var i = 0; i < 16; i++) fileId[i] = (byte)(0x20 + i);

            var passwordBytes = Encoding.UTF8.GetBytes(password);
            const UserAccessPermissions permissions = (UserAccessPermissions)(-4);

            byte[] fileKey;
            EncryptionDictionary encDict;

            if (mode is Mode.Aes256R5 or Mode.Aes256R6)
            {
                var revision = mode == Mode.Aes256R6 ? 6 : 5;
                fileKey = new byte[32];
                for (var i = 0; i < 32; i++) fileKey[i] = (byte)(0x90 + i);

                var uValSalt = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
                var uKeySalt = new byte[] { 9, 10, 11, 12, 13, 14, 15, 16 };
                var oValSalt = new byte[] { 17, 18, 19, 20, 21, 22, 23, 24 };
                var oKeySalt = new byte[] { 25, 26, 27, 28, 29, 30, 31, 32 };

                byte[] Hash(byte[] p, byte[] s, byte[] v) =>
                    revision == 6 ? ComputeR6Hash(p, s, v) : ComputeSha256(p, s, v);

                var uHash = Hash(passwordBytes, uValSalt, []);
                var uBytes = new byte[48];
                Buffer.BlockCopy(uHash, 0, uBytes, 0, 32);
                Buffer.BlockCopy(uValSalt, 0, uBytes, 32, 8);
                Buffer.BlockCopy(uKeySalt, 0, uBytes, 40, 8);

                var ueBytes = AesCbcNoPadEncrypt(fileKey, Hash(passwordBytes, uKeySalt, []), new byte[16]);

                var oHash = Hash(passwordBytes, oValSalt, uBytes);
                var oBytes = new byte[48];
                Buffer.BlockCopy(oHash, 0, oBytes, 0, 32);
                Buffer.BlockCopy(oValSalt, 0, oBytes, 32, 8);
                Buffer.BlockCopy(oKeySalt, 0, oBytes, 40, 8);

                var oeBytes = AesCbcNoPadEncrypt(fileKey, Hash(passwordBytes, oKeySalt, uBytes), new byte[16]);

                var stdCf = new DictionaryToken(new Dictionary<NameToken, IToken>
                {
                    [NameToken.Type] = NameToken.CryptFilter,
                    [NameToken.Cfm] = NameToken.Aesv3,
                    [NameToken.AuthEvent] = NameToken.DocOpen,
                    [NameToken.Length] = new NumericToken(32)
                });
                var cf = new DictionaryToken(new Dictionary<NameToken, IToken>
                {
                    [NameToken.StdCf] = stdCf
                });
                var dictToken = new DictionaryToken(new Dictionary<NameToken, IToken>
                {
                    [NameToken.Cf] = cf,
                    [NameToken.StmF] = NameToken.StdCf,
                    [NameToken.StrF] = NameToken.StdCf
                });

                encDict = new EncryptionDictionary(
                    "Standard",
                    EncryptionAlgorithmCode.SecurityHandlerInDocument256,
                    256,
                    revision,
                    oBytes,
                    uBytes,
                    oeBytes,
                    ueBytes,
                    permissions,
                    dictToken,
                    encryptMetadata: true);
            }
            else
            {
                var isAes = mode == Mode.Aes128;
                var padded = PadPassword(passwordBytes);

                var oKeyHash = MD5.HashData(padded);
                for (var i = 0; i < 50; i++) oKeyHash = MD5.HashData(oKeyHash);
                var oBytes = (byte[])padded.Clone();
                for (var i = 0; i < 20; i++)
                {
                    var k = XorKey(oKeyHash, 16, (byte)i);
                    oBytes = RC4.Encrypt(k, oBytes);
                }

                using var ms = new MemoryStream();
                ms.Write(padded);
                ms.Write(oBytes);
                var pUint = unchecked((uint)(int)permissions);
                ms.WriteByte((byte)pUint);
                ms.WriteByte((byte)(pUint >> 8));
                ms.WriteByte((byte)(pUint >> 16));
                ms.WriteByte((byte)(pUint >> 24));
                ms.Write(fileId);
                var hash = MD5.HashData(ms.ToArray());
                for (var i = 0; i < 50; i++) hash = MD5.HashData(hash.AsSpan(0, 16));
                fileKey = hash.AsSpan(0, 16).ToArray();

                using var uMs = new MemoryStream();
                uMs.Write(Padding);
                uMs.Write(fileId);
                var uTemp = RC4.Encrypt(fileKey, MD5.HashData(uMs.ToArray()));
                for (byte i = 1; i <= 19; i++)
                {
                    uTemp = RC4.Encrypt(XorKey(fileKey, 16, i), uTemp);
                }
                var uBytes = new byte[32];
                Buffer.BlockCopy(uTemp, 0, uBytes, 0, 16);

                DictionaryToken dictToken;
                if (isAes)
                {
                    var stdCf = new DictionaryToken(new Dictionary<NameToken, IToken>
                    {
                        [NameToken.Type] = NameToken.CryptFilter,
                        [NameToken.Cfm] = NameToken.Aesv2,
                        [NameToken.AuthEvent] = NameToken.DocOpen,
                        [NameToken.Length] = new NumericToken(16)
                    });
                    var cf = new DictionaryToken(new Dictionary<NameToken, IToken>
                    {
                        [NameToken.StdCf] = stdCf
                    });
                    dictToken = new DictionaryToken(new Dictionary<NameToken, IToken>
                    {
                        [NameToken.Cf] = cf,
                        [NameToken.StmF] = NameToken.StdCf,
                        [NameToken.StrF] = NameToken.StdCf
                    });
                }
                else
                {
                    dictToken = DictionaryToken.Empty;
                }

                encDict = new EncryptionDictionary(
                    "Standard",
                    isAes ? EncryptionAlgorithmCode.SecurityHandlerInDocument : EncryptionAlgorithmCode.Rc4OrAesGreaterThan40BitKey,
                    128,
                    isAes ? 4 : 3,
                    oBytes,
                    uBytes,
                    null,
                    null,
                    permissions,
                    dictToken,
                    encryptMetadata: true);
            }

            var trailerDict = new DictionaryToken(new Dictionary<NameToken, IToken>
            {
                [NameToken.Root] = new IndirectReferenceToken(new IndirectReference(1, 0)),
                [NameToken.Size] = new NumericToken(10),
                [NameToken.Id] = new ArrayToken([new HexToken(fileId), new HexToken(fileId)])
            });
            var trailer = new TrailerDictionary(trailerDict, isLenientParsing: true);

            using var inputBytes = new MemoryInputBytes(Array.Empty<byte>());
            var locationProvider = new ObjectLocationProvider(
                new Dictionary<IndirectReference, XrefLocation>(),
                null,
                inputBytes);
            using var scanner = new PdfTokenScanner(
                inputBytes,
                locationProvider,
                new FilterProviderWithLookup(DefaultFilterProvider.Instance),
                NoOpEncryptionHandler.Instance,
                new FileHeaderOffset(0),
                new ParsingOptions(),
                new StackDepthGuard(100));

            var handler = new EncryptionHandler(encDict, scanner, trailer, [password]);
            return new HandlerSetup(handler, fileKey);
        }

        private static byte[] Encrypt(Mode mode, byte[] fileKey, IndirectReference reference, byte[] plain)
        {
            if (mode is Mode.Aes256R5 or Mode.Aes256R6)
            {
                return AesCbcPkcs7Encrypt(plain, fileKey, (int)reference.ObjectNumber);
            }

            var isAes = mode == Mode.Aes128;
            var keyInput = new byte[fileKey.Length + 5 + (isAes ? 4 : 0)];
            Buffer.BlockCopy(fileKey, 0, keyInput, 0, fileKey.Length);
            keyInput[fileKey.Length] = (byte)reference.ObjectNumber;
            keyInput[fileKey.Length + 1] = (byte)(reference.ObjectNumber >> 8);
            keyInput[fileKey.Length + 2] = (byte)(reference.ObjectNumber >> 16);
            keyInput[fileKey.Length + 3] = (byte)reference.Generation;
            keyInput[fileKey.Length + 4] = (byte)(reference.Generation >> 8);
            if (isAes)
            {
                keyInput[fileKey.Length + 5] = (byte)'s';
                keyInput[fileKey.Length + 6] = (byte)'A';
                keyInput[fileKey.Length + 7] = (byte)'l';
                keyInput[fileKey.Length + 8] = (byte)'T';
            }

            var objKey = MD5.HashData(keyInput).AsSpan(0, Math.Min(16, fileKey.Length + 5)).ToArray();
            return isAes ? AesCbcPkcs7Encrypt(plain, objKey, (int)reference.ObjectNumber) : RC4.Encrypt(objKey, plain);
        }

        private static byte[] AesCbcPkcs7Encrypt(byte[] plain, byte[] key, int seed)
        {
            var iv = new byte[16];
            for (var i = 0; i < 16; i++) iv[i] = (byte)((seed * 31 + i * 17) & 0xFF);
            using var aes = Aes.Create();
            aes.Key = key;
            var ct = aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);
            var result = new byte[16 + ct.Length];
            Buffer.BlockCopy(iv, 0, result, 0, 16);
            Buffer.BlockCopy(ct, 0, result, 16, ct.Length);
            return result;
        }

        private static byte[] AesCbcNoPadEncrypt(byte[] plain, byte[] key, byte[] iv)
        {
            using var aes = Aes.Create();
            aes.Key = key;
            return aes.EncryptCbc(plain, iv, PaddingMode.None);
        }

        private static byte[] PadPassword(byte[] password)
        {
            var res = new byte[32];
            var len = Math.Min(32, password.Length);
            Buffer.BlockCopy(password, 0, res, 0, len);
            if (len < 32) Buffer.BlockCopy(Padding, 0, res, len, 32 - len);
            return res;
        }

        private static byte[] XorKey(byte[] key, int len, byte val)
        {
            var res = new byte[len];
            for (var i = 0; i < len; i++) res[i] = (byte)(key[i] ^ val);
            return res;
        }

        private static byte[] ComputeSha256(byte[] p, byte[] s, byte[] v)
        {
            var combined = new byte[p.Length + s.Length + v.Length];
            Buffer.BlockCopy(p, 0, combined, 0, p.Length);
            Buffer.BlockCopy(s, 0, combined, p.Length, s.Length);
            Buffer.BlockCopy(v, 0, combined, p.Length + s.Length, v.Length);
            return SHA256.HashData(combined);
        }

        private static byte[] ComputeR6Hash(byte[] password, byte[] salt, byte[] vector)
        {
            var input = ComputeSha256(password, salt, vector);
            var key = input.AsSpan(0, 16).ToArray();
            var iv = input.AsSpan(16, 16).ToArray();

            byte[] x = [];
            var i = 0;
            while (i < 64 || i < x[x.Length - 1] + 32)
            {
                var round = new byte[64 * (password.Length + input.Length + vector.Length)];
                var pos = 0;
                for (var r = 0; r < 64; r++)
                {
                    Buffer.BlockCopy(password, 0, round, pos, password.Length); pos += password.Length;
                    Buffer.BlockCopy(input, 0, round, pos, input.Length); pos += input.Length;
                    if (vector.Length > 0) { Buffer.BlockCopy(vector, 0, round, pos, vector.Length); pos += vector.Length; }
                }

                using (var aes = Aes.Create())
                {
                    aes.Key = key;
                    x = aes.EncryptCbc(round, iv, PaddingMode.None);
                }

                var sum = 0;
                for (var b = 0; b < 16; b++) sum += x[b];
                input = (sum % 3) switch
                {
                    0 => SHA256.HashData(x),
                    1 => SHA384.HashData(x),
                    _ => SHA512.HashData(x)
                };
                Buffer.BlockCopy(input, 0, key, 0, 16);
                Buffer.BlockCopy(input, 16, iv, 0, 16);
                i++;
            }

            return input.Length > 32 ? input.AsSpan(0, 32).ToArray() : input;
        }
    }
}
