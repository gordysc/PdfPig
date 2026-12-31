#nullable disable

namespace UglyToad.PdfPig.Encryption
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using Core;
    using CrossReference;
    using Exceptions;
    using Tokenization.Scanner;
    using Tokens;
    using Util;

    internal sealed class EncryptionHandler : IEncryptionHandler
    {
        private static readonly byte[] PaddingBytes =
        [
            0x28, 0xBF, 0x4E, 0x5E,
            0x4E, 0x75, 0x8A, 0x41,
            0x64, 0x00, 0x4E, 0x56,
            0xFF, 0xFA, 0x01, 0x08,
            0x2E, 0x2E, 0x00, 0xB6,
            0xD0, 0x68, 0x3E, 0x80,
            0x2F, 0x0C, 0xA9, 0xFE,
            0x64, 0x53, 0x69, 0x7A
        ];

        private static readonly byte[][] PlainTextMetadataPrefixes =
        [
            OtherEncodings.StringAsLatin1Bytes("<?xpacket"),
            OtherEncodings.StringAsLatin1Bytes("<?xml"),
            OtherEncodings.StringAsLatin1Bytes("<x:xmpmeta"),
            OtherEncodings.StringAsLatin1Bytes("<rdf:RDF")
        ];

        private readonly EncryptionDictionary encryptionDictionary;
        private readonly CryptHandler cryptHandler;
        private readonly byte[] encryptionKey;
        private readonly bool useAes;
        private readonly bool isAes256;
        private readonly Aes aes;
#if !NET6_0_OR_GREATER
        private readonly byte[] aesIvBuffer;
        private readonly MD5 md5;
#endif
        private readonly byte[] keyInputBuffer;
        private readonly byte[] cachedObjectKey;
        private readonly byte[] cachedRc4State;
        private IndirectReference cachedReference;
        private bool hasCachedObjectKey;
        private bool isDisposed;

        public EncryptionHandler(EncryptionDictionary encryptionDictionary, IPdfTokenScanner tokenScanner, TrailerDictionary trailerDictionary, IReadOnlyList<string> passwords)
        {
            this.encryptionDictionary = encryptionDictionary;

            passwords ??= [string.Empty];

            if (!passwords.Contains(string.Empty))
            {
                passwords = new List<string>(passwords)
                {
                    string.Empty
                };
            }

            byte[] documentIdBytes;

            if (trailerDictionary.Identifier != null && trailerDictionary.Identifier.Count == 2)
            {
                var token = trailerDictionary.Identifier[0];

                documentIdBytes = token switch {
                    HexToken hex => hex.Bytes.ToArray(),
                    StringToken str => str.GetBytes(),
                    _ => OtherEncodings.StringAsLatin1Bytes(token.Data)
                };
            }
            else
            {
                documentIdBytes = [];
            }

            if (encryptionDictionary is null)
            {
                return;
            }

            useAes = false;

            if (encryptionDictionary.EncryptionAlgorithmCode == EncryptionAlgorithmCode.SecurityHandlerInDocument
                || encryptionDictionary.EncryptionAlgorithmCode == EncryptionAlgorithmCode.SecurityHandlerInDocument256)
            {
                if (!encryptionDictionary.TryGetCryptHandler(tokenScanner, out var cryptHandlerLocal))
                {
                    throw new PdfDocumentEncryptedException("Document encrypted with security handler in document but no crypt dictionary found.", encryptionDictionary);
                }

                cryptHandler = cryptHandlerLocal;

                useAes = cryptHandlerLocal.StreamDictionary.Name == CryptDictionary.Method.AesV2
                    || cryptHandlerLocal.StreamDictionary.Name == CryptDictionary.Method.AesV3;
            }

            var charset = OtherEncodings.Iso88591;

            if (encryptionDictionary.Revision == 5 || encryptionDictionary.Revision == 6)
            {
                // ReSharper disable once RedundantAssignment
                charset = Encoding.UTF8;
            }

            var length = encryptionDictionary.EncryptionAlgorithmCode == EncryptionAlgorithmCode.Rc4OrAes40BitKey
                ? 5
                : encryptionDictionary.KeyLength switch
                {
                    // this is as per the PDF specification, (PDF_ISO_32000-2, 7.6.2 Application of encryption, table 20, indicating Length default value is 40)
                    null when encryptionDictionary.EncryptionAlgorithmCode == EncryptionAlgorithmCode.Rc4OrAesGreaterThan40BitKey => 40,
                    null when encryptionDictionary.EncryptionAlgorithmCode == EncryptionAlgorithmCode.UnpublishedAlgorithm40To128BitKey => 40,
                    // this is based on a specific use case encountered and tested, in link with the pdf specification (PDF_ISO_32000-2, 7.6.5.3 Public-key encryption algorithms, table 25, CFM comments)
                    null when cryptHandler?.StreamDictionary.Name == CryptDictionary.Method.AesV2 => 128,
                    // this is speculation, in link with the pdf spec, in link with the pdf specification (PDF_ISO_32000-2, 7.6.5.3 Public-key encryption algorithms, table 25, CFM comments)
                    null when cryptHandler?.StreamDictionary.Name == CryptDictionary.Method.AesV3 => 256,
                    // other use cases
                    _ => encryptionDictionary.KeyLength.GetValueOrDefault()
                } / 8;

            var foundPassword = false;

            foreach (var password in passwords)
            {
                var passwordBytes = charset.GetBytes(password);

                var isUserPassword = false;
                byte[] decryptionPasswordBytes;

                if (IsOwnerPassword(passwordBytes, encryptionDictionary, length, documentIdBytes, out var userPassBytes))
                {
                    if (encryptionDictionary.Revision == 5 || encryptionDictionary.Revision == 6)
                    {
                        decryptionPasswordBytes = passwordBytes;
                    }
                    else
                    {
                        decryptionPasswordBytes = userPassBytes;
                    }
                }
                else if (IsUserPassword(passwordBytes, encryptionDictionary, length, documentIdBytes))
                {
                    decryptionPasswordBytes = passwordBytes;
                    isUserPassword = true;
                }
                else
                {
                    continue;
                }

                encryptionKey = CalculateEncryptionKey(decryptionPasswordBytes, encryptionDictionary,
                    length,
                    documentIdBytes,
                    isUserPassword);

                foundPassword = true;

                break;
            }

            if (!foundPassword)
            {
                throw new PdfDocumentEncryptedException("The document was encrypted and none of the provided passwords were the user or owner password.",
                    encryptionDictionary);
            }

            isAes256 = useAes && encryptionKey.Length == 32;

            if (useAes)
            {
                aes = Aes.Create();
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                if (isAes256)
                {
                    aes.Key = encryptionKey;
                }
#if !NET6_0_OR_GREATER
                aesIvBuffer = new byte[16];
#endif
            }

            if (!isAes256)
            {
                keyInputBuffer = new byte[encryptionKey.Length + 5 + (useAes ? 4 : 0)];
                Buffer.BlockCopy(encryptionKey, 0, keyInputBuffer, 0, encryptionKey.Length);
                if (useAes)
                {
                    keyInputBuffer[encryptionKey.Length + 5] = (byte)'s';
                    keyInputBuffer[encryptionKey.Length + 6] = (byte)'A';
                    keyInputBuffer[encryptionKey.Length + 7] = (byte)'l';
                    keyInputBuffer[encryptionKey.Length + 8] = (byte)'T';
                }

                cachedObjectKey = new byte[Math.Min(16, encryptionKey.Length + 5)];
                if (!useAes)
                {
                    cachedRc4State = new byte[256];
                }
#if !NET6_0_OR_GREATER
                md5 = MD5.Create();
#endif
            }
        }

        public void Dispose()
        {
            if (isDisposed)
            {
                return;
            }

            isDisposed = true;
            aes?.Dispose();
#if !NET6_0_OR_GREATER
            md5?.Dispose();
#endif
        }

        private static bool IsUserPassword(byte[] passwordBytes, EncryptionDictionary encryptionDictionary, int length, byte[] documentIdBytes)
        {
            if (encryptionDictionary.Revision == 5 || encryptionDictionary.Revision == 6)
            {
                return IsUserPasswordRevision5And6(passwordBytes, encryptionDictionary);
            }

            // 1. Create an encryption key based on the user password string.
            var calculatedEncryptionKey = CalculateKeyRevisions2To4(passwordBytes, encryptionDictionary, length, documentIdBytes);

            byte[] output;

            if (encryptionDictionary.Revision >= 3)
            {
                using (var md5 = MD5.Create())
                {
                    // 2. Initialize the MD5 hash function and pass the 32-byte padding string.
                    UpdateMd5(md5, PaddingBytes);

                    // 3.   Pass the first element of the file identifier array to the hash function and finish the hash. 
                    UpdateMd5(md5, documentIdBytes);
                    md5.TransformFinalBlock([], 0, 0);

                    var result = md5.Hash;

                    // 4. Encrypt the 16-byte result of the hash, using an RC4 encryption function with the encryption key from step 1.
                    var temp = RC4.Encrypt(calculatedEncryptionKey, result);

                    // 5. Do the following 19 times:
                    var key = new byte[calculatedEncryptionKey.Length];
                    for (byte i = 1; i <= 19; i++)
                    {
                        // Take the output from the previous invocation of the RC4 function
                        // and pass it as input to a new invocation of the function

                        // Use an encryption key generated by taking each byte of the original encryption key (from step 1) 
                        // and performing an XOR operation between that byte and the single-byte value of the iteration counter. 
                        for (var k = 0; k < key.Length; k++)
                        {
                            key[k] = (byte)(calculatedEncryptionKey[k] ^ i);
                        }

                        temp = RC4.Encrypt(key, temp);
                    }

                    output = temp;
                }
            }
            else
            {
                // 2. Encrypt the 32-byte padding string using an RC4 encryption function with the encryption key from the preceding step.
                output = RC4.Encrypt(calculatedEncryptionKey, PaddingBytes);
            }

            if (encryptionDictionary.Revision >= 3)
            {
                return encryptionDictionary.UserBytes.AsSpan(0, 16).SequenceEqual(output.AsSpan(0, 16));
            }

            return encryptionDictionary.UserBytes.AsSpan().SequenceEqual(output);
        }

        private static bool IsUserPasswordRevision5And6(byte[] passwordBytes, EncryptionDictionary encryptionDictionary)
        {
            // Test the password against the user key by computing the SHA-256 hash of the UTF-8 password concatenated with the 8 bytes of User Validation Salt.
            // If the 32-byte result matches the first 32 bytes of the U string, this is the user password
            var truncatedPassword = TruncatePasswordTo127Bytes(passwordBytes);

            // The 48-byte string consisting of the 32-byte hash followed by the User Validation Salt followed by the User Key Salt is stored as the U key
            var userPasswordHash = new byte[32];
            var userValidationSalt = new byte[8];
            Array.Copy(encryptionDictionary.UserBytes, userPasswordHash, 32);
            Array.Copy(encryptionDictionary.UserBytes, 32, userValidationSalt, 0, 8);

            byte[] result;
            if (encryptionDictionary.Revision == 6)
            {
                result = ComputeStupidIsoHash(truncatedPassword, userValidationSalt, null);
            }
            else
            {
                result = ComputeSha256Hash(truncatedPassword, userValidationSalt);
            }

            return result.SequenceEqual(userPasswordHash);
        }

        private static bool IsOwnerPassword(byte[] passwordBytes, EncryptionDictionary encryptionDictionary, int length, byte[] documentIdBytes,
            out byte[] userPassword)
        {
            userPassword = null;

            if (encryptionDictionary.Revision == 5 || encryptionDictionary.Revision == 6)
            {
                return IsOwnerPasswordRevision5And6(passwordBytes, encryptionDictionary);
            }

            // 1. Pad or truncate the owner password string, if there is no owner password use the user password instead.
            var paddedPassword = GetPaddedPassword(passwordBytes);

            using (var md5 = MD5.Create())
            {
                // 2. Initialize the MD5 hash function and pass the result of step 1 as input.
                var hash = md5.ComputeHash(paddedPassword);

                // 3. (Revision 3 or greater) Do the following 50 times: 
                if (encryptionDictionary.Revision >= 3)
                {
                    // Take the output from the previous MD5 hash and pass it as input into a new MD5 hash.
                    for (var i = 0; i < 50; i++)
                    {
                        hash = md5.ComputeHash(md5.Hash);
                    }
                }

                // 4. Create an RC4 encryption key using the first n bytes of the output from the final MD5 hash,
                // where n is always 5 for revision 2 but for revision 3 or greater depends on the value of the encryption dictionary's Length entry. 
                var key = hash.AsSpan(0, length).ToArray();

                if (encryptionDictionary.Revision == 2)
                {
                    // 5. (Revision 2 only) Decrypt the value of the encryption dictionary's owner entry, 
                    // using an RC4 encryption function with the encryption key computed in step 1 - 4.
                    userPassword = RC4.Encrypt(key, encryptionDictionary.OwnerBytes!);
                }
                else
                {
                    // 5. (Revision 3 or greater) Do the following 20 times:
                    byte[] output = null;
                    var keyIter = new byte[key.Length];
                    for (var i = 0; i < 20; i++)
                    {
                        // Generate a per iteration key by taking the original key and performing an XOR operation between each
                        // byte of the key and the single-byte value of the iteration counter (from 19 to 0).
                        var iter = (byte)(19 - i);
                        for (var k = 0; k < key.Length; k++)
                        {
                            keyIter[k] = (byte)(key[k] ^ iter);
                        }

                        if (i == 0)
                        {
                            output = encryptionDictionary.OwnerBytes!;
                        }

                        // Decrypt the value of the encryption dictionary's owner entry (first iteration) 
                        // or the output from the previous iteration using an RC4 encryption function. 
                        output = RC4.Encrypt(keyIter, output!);
                    }

                    userPassword = output;
                }

                // 6. The result of step 5 purports to be the user password. 
                // Authenticate this user password, if it is correct, the password supplied is the owner password. 
                var result = IsUserPassword(userPassword, encryptionDictionary, length, documentIdBytes);

                return result;
            }
        }

        private static bool IsOwnerPasswordRevision5And6(byte[] passwordBytes, EncryptionDictionary encryptionDictionary)
        {
            // Test the password against the user key by computing the SHA-256 hash of the UTF-8 password concatenated with the 8 bytes of Owner Validation Salt and the 48 byte  U string.
            // If the 32 byte result matches the first 32 bytes of the O string, this is the user password.

            var truncatedPassword = TruncatePasswordTo127Bytes(passwordBytes);

            // The 48-byte string consisting of the 32-byte hash followed by the Owner Validation Salt followed by the Owner Key Salt is stored as the O key.
            var ownerHash = new byte[32];
            var validationSalt = new byte[8];
            Array.Copy(encryptionDictionary.OwnerBytes, ownerHash, ownerHash.Length);
            Array.Copy(encryptionDictionary.OwnerBytes, ownerHash.Length, validationSalt, 0, validationSalt.Length);

            byte[] result;
            if (encryptionDictionary.Revision == 6)
            {
                result = ComputeStupidIsoHash(truncatedPassword, validationSalt, encryptionDictionary.UserBytes);
            }
            else
            {
                result = ComputeSha256Hash(truncatedPassword, validationSalt, encryptionDictionary.UserBytes);
            }

            return result.SequenceEqual(ownerHash);
        }

        public IToken Decrypt(IndirectReference reference, IToken token)
        {
            if (isDisposed)
            {
                throw new ObjectDisposedException(nameof(EncryptionHandler));
            }

            if (token is null)
            {
                throw new ArgumentNullException(nameof(token));
            }

            try
            {
                return DecryptInternal(reference, token);
            }
            catch (Exception ex)
            {
                throw new PdfDocumentEncryptedException($"The document was encrypted and decryption of a token failed. Token was: {token}.", encryptionDictionary, ex);
            }
        }

        private IToken DecryptInternal(IndirectReference reference, IToken token)
        {
            switch (token)
            {
                case StreamToken stream:
                    {
                        if (cryptHandler?.StreamDictionary?.IsIdentity == true
                            || cryptHandler?.StreamDictionary?.Name == CryptDictionary.Method.None)
                        {
                            // TODO: No idea if this is right.
                            return token;
                        }

                        if (stream.StreamDictionary.TryGet(NameToken.Type, out NameToken typeName))
                        {
                            if (NameToken.Xref.Equals(typeName))
                            {
                                return token;
                            }

                            if (NameToken.Metadata.Equals(typeName)
                                && (!encryptionDictionary.EncryptMetadata || IsPlainTextMetadata(stream.Data.Span)))
                            {
                                return token;
                            }
                        }

                        var streamDictionary = (DictionaryToken)DecryptInternal(reference, stream.StreamDictionary);

                        var decrypted = DecryptData(stream.Data, reference);

                        token = new StreamToken(streamDictionary, decrypted);

                        break;
                    }
                case StringToken stringToken:
                    {
                        if (cryptHandler?.StringDictionary?.IsIdentity == true
                            || cryptHandler?.StringDictionary?.Name == CryptDictionary.Method.None)
                        {
                            // TODO: No idea if this is right.
                            return token;
                        }

                        var decrypted = DecryptData(stringToken.Memory, reference);

                        token = new StringToken(decrypted);

                        break;
                    }
                case HexToken hexToken:
                    {
                        if (cryptHandler?.StringDictionary?.IsIdentity == true
                            || cryptHandler?.StringDictionary?.Name == CryptDictionary.Method.None)
                        {
                            return token;
                        }

                        var decrypted = DecryptData(hexToken.Memory, reference);

                        token = new HexToken(decrypted);

                        break;
                    }
                case DictionaryToken dictionary:
                    {
                        // PDFBOX-2936: avoid orphan /CF dictionaries found in US govt "I-" files
                        if (dictionary.TryGet(NameToken.Cf, out _))
                        {
                            return token;
                        }

                        var isSignatureDictionary = dictionary.TryGet(NameToken.Type, out NameToken typeName)
                                                    && (typeName.Equals(NameToken.Sig) || typeName.Equals(NameToken.DocTimeStamp));

                        Dictionary<string, IToken> updated = null;

                        if (dictionary.Data is Dictionary<string, IToken> concreteDictionary)
                        {
                            foreach (var keyValuePair in concreteDictionary)
                            {
                                if (isSignatureDictionary && keyValuePair.Key == NameToken.Contents.Data)
                                {
                                    continue;
                                }

                                var value = keyValuePair.Value;
                                if (value is StringToken or ArrayToken or DictionaryToken or HexToken)
                                {
                                    var inner = DecryptInternal(reference, value);
                                    if (!ReferenceEquals(inner, value))
                                    {
                                        updated ??= new Dictionary<string, IToken>(concreteDictionary);
                                        updated[keyValuePair.Key] = inner;
                                    }
                                }
                            }
                        }
                        else
                        {
                            foreach (var keyValuePair in dictionary.Data)
                            {
                                if (isSignatureDictionary && keyValuePair.Key == NameToken.Contents.Data)
                                {
                                    continue;
                                }

                                var value = keyValuePair.Value;
                                if (value is StringToken or ArrayToken or DictionaryToken or HexToken)
                                {
                                    var inner = DecryptInternal(reference, value);
                                    if (!ReferenceEquals(inner, value))
                                    {
                                        updated ??= CopyDictionary(dictionary.Data);
                                        updated[keyValuePair.Key] = inner;
                                    }
                                }
                            }
                        }

                        if (updated is not null)
                        {
                            token = DictionaryToken.With(updated);
                        }

                        break;
                    }
                case ArrayToken array:
                    {
                        var data = array.Data;
                        var length = array.Length;
                        IToken[] result = null;

                        for (var i = 0; i < length; i++)
                        {
                            var item = data[i];
                            if (item is StringToken or ArrayToken or DictionaryToken or HexToken or StreamToken)
                            {
                                var inner = DecryptInternal(reference, item);
                                if (!ReferenceEquals(inner, item))
                                {
                                    if (result is null)
                                    {
                                        result = new IToken[length];
                                        for (var j = 0; j < i; j++)
                                        {
                                            result[j] = data[j];
                                        }
                                    }

                                    result[i] = inner;
                                    continue;
                                }
                            }

                            if (result is not null)
                            {
                                result[i] = item;
                            }
                        }

                        if (result is not null)
                        {
                            token = new ArrayToken(result);
                        }

                        break;
                    }
            }

            return token;
        }

        private static Dictionary<string, IToken> CopyDictionary(IReadOnlyDictionary<string, IToken> source)
        {
            if (source is IDictionary<string, IToken> dict)
            {
                return new Dictionary<string, IToken>(dict);
            }

            var copy = new Dictionary<string, IToken>(source.Count);
            foreach (var kvp in source)
            {
                copy[kvp.Key] = kvp.Value;
            }

            return copy;
        }

        private static bool IsPlainTextMetadata(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0 && ReadHelper.IsWhitespace(data[0]))
            {
                data = data.Slice(1);
            }

            foreach (var prefix in PlainTextMetadataPrefixes)
            {
                if (data.StartsWith(prefix))
                {
                    return true;
                }
            }

            return false;
        }

        private byte[] DecryptData(ReadOnlyMemory<byte> data, IndirectReference reference)
        {
            if (isAes256)
            {
#if NET6_0_OR_GREATER
                return AesEncryptionHelper.Decrypt(aes, data);
#else
                return AesEncryptionHelper.Decrypt(aes, data, encryptionKey, aesIvBuffer);
#endif
            }

            var finalKey = GetObjectKey(reference);

            if (useAes)
            {
#if NET6_0_OR_GREATER
                return AesEncryptionHelper.Decrypt(aes, data);
#else
                return AesEncryptionHelper.Decrypt(aes, data, finalKey, aesIvBuffer);
#endif
            }

            return RC4.EncryptWithState(cachedRc4State, data.Span);
        }

        private byte[] GetObjectKey(IndirectReference reference)
        {
            if (hasCachedObjectKey && cachedReference.Equals(reference))
            {
                return cachedObjectKey;
            }

            // 1. Get the object and generation number from the object

            // 2. Treating the object and generation number as binary integers extend the
            // original n byte encryption key to n + 5 bytes by taking the low-order 3 bytes
            // of the object number and the low-order 2 bytes of the generation number, low order
            // byte first.
            var keyLen = encryptionKey.Length;
            keyInputBuffer[keyLen] = (byte)reference.ObjectNumber;
            keyInputBuffer[keyLen + 1] = (byte)(reference.ObjectNumber >> 8);
            keyInputBuffer[keyLen + 2] = (byte)(reference.ObjectNumber >> 16);

            keyInputBuffer[keyLen + 3] = (byte)reference.Generation;
            keyInputBuffer[keyLen + 4] = (byte)(reference.Generation >> 8);

            // 3. Initialize the MD5 hash function and pass the result of 2 as input.
            // 4. Use the first (n + 5) bytes (maximum of 16) of the MD5 output as the key for the
            // RC4 or AES symmetric key algorithms along with the string or stream data to en/de-crypt.
#if NET6_0_OR_GREATER
            Span<byte> md5Hash = stackalloc byte[16];
            MD5.TryHashData(keyInputBuffer, md5Hash, out _);
            md5Hash.Slice(0, cachedObjectKey.Length).CopyTo(cachedObjectKey);
            if (useAes)
            {
                aes.Key = cachedObjectKey;
            }
#else
            var md5Hash = md5.ComputeHash(keyInputBuffer);
            Buffer.BlockCopy(md5Hash, 0, cachedObjectKey, 0, cachedObjectKey.Length);
#endif

            if (!useAes)
            {
                RC4.InitializeState(cachedObjectKey, cachedRc4State);
            }

            cachedReference = reference;
            hasCachedObjectKey = true;

            return cachedObjectKey;
        }

        private static byte[] CalculateEncryptionKey(byte[] password, EncryptionDictionary encryptionDictionary, int length, byte[] documentId, bool isUserPassword)
        {
            if (encryptionDictionary.Revision >= 2 && encryptionDictionary.Revision <= 4)
            {
                return CalculateKeyRevisions2To4(password, encryptionDictionary, length, documentId);
            }

            if (encryptionDictionary.Revision <= 6)
            {
                return CalculateKeyRevisions5And6(password, encryptionDictionary, isUserPassword);
            }

            throw new PdfDocumentEncryptedException($"PDF encrypted with unrecognized revision: {encryptionDictionary}.");
        }

        private static byte[] CalculateKeyRevisions2To4(byte[] password, EncryptionDictionary encryptionDictionary, int length, byte[] documentId)
        {
            // 1. Pad or truncate the password string to exactly 32 bytes. 
            var passwordFull = GetPaddedPassword(password);

            var revision = encryptionDictionary.Revision;

            using (var md5 = MD5.Create())
            {
                // 2. Initialize the MD5 hash function and pass the result of step 1 as input to this function.
                UpdateMd5(md5, passwordFull);

                // 3. Pass the value of the encryption dictionary's owner key entry to the MD5 hash function. 
                UpdateMd5(md5, encryptionDictionary.OwnerBytes);

                // 4. Treat the value of the P entry as an unsigned 4-byte integer. 
                var unsigned = (uint)encryptionDictionary.UserAccessPermissions;

                // 4. Pass these bytes to the MD5 hash function, low-order byte first.
                UpdateMd5(md5,
                [
                    (byte)(unsigned),
                    (byte)(unsigned >> 8),
                    (byte)(unsigned >> 16),
                    (byte)(unsigned >> 24)
                ]);

                // 5. Pass the first element of the file's file identifier array to the hash.
                UpdateMd5(md5, documentId);

                // 6. (Revision 4 or greater) If document metadata is not being encrypted, pass 4 bytes
                // with the value 0xFFFFFFFF to the MD5 hash function.
                if (revision >= 4 && !encryptionDictionary.EncryptMetadata)
                {
                    UpdateMd5(md5, [0xFF, 0xFF, 0xFF, 0xFF]);
                }

                // 7. Do the following 50 times: Take the output from the previous MD5 hash and
                // pass the first n bytes of the output as input into a new MD5 hash,
                // where n is the number of bytes of the encryption key as defined by the value
                // of the encryption dictionary's Length entry. 
                if (revision is 3 or 4)
                {
                    var n = length;

                    md5.TransformFinalBlock([], 0, 0);

#if NET6_0_OR_GREATER
                    Span<byte> hashBuffer = stackalloc byte[16];
                    md5.Hash.AsSpan().CopyTo(hashBuffer);
                    for (var i = 0; i < 50; i++)
                    {
                        MD5.TryHashData(hashBuffer.Slice(0, n), hashBuffer, out _);
                    }

                    var result = new byte[length];
                    hashBuffer.Slice(0, length).CopyTo(result);
                    return result;
#else
                    var input = md5.Hash;
                    using (var newMd5 = MD5.Create())
                    {
                        for (var i = 0; i < 50; i++)
                        {
                            input = newMd5.ComputeHash(input, 0, n);
                        }
                    }

                    var result = new byte[length];

                    Array.Copy(input, result, length);

                    return result;
#endif
                }
                else
                {
                    md5.TransformFinalBlock([], 0, 0);

                    var result = new byte[length];

                    Array.Copy(md5.Hash, result, length);

                    return result;
                }
            }
        }

        private static byte[] CalculateKeyRevisions5And6(byte[] password, EncryptionDictionary encryptionDictionary, bool isUserPassword)
        {
            // Truncate the UTF-8 representation of the password to 127 bytes if it is longer than 127 bytes
            password = TruncatePasswordTo127Bytes(password);

            byte[] intermediateKey;
            byte[] encryptedFileKey;
            // If the password is the owner password:
            // Compute an intermediate owner key by computing the SHA-256 hash of the UTF-8 password concatenated with the 8 bytes of owner Key Salt,
            // concatenated with the 48-byte U string. The 32-byte result is the key used to decrypt the 32-byte OE string using AES-256 in CBC mode
            // with no padding and an initialization vector of zero. The 32-byte result is the file encryption key.
            if (!isUserPassword)
            {
                var ownerKeySalt = new byte[8];
                Array.Copy(encryptionDictionary.OwnerBytes, 40, ownerKeySalt, 0, ownerKeySalt.Length);

                if (encryptionDictionary.Revision == 6)
                {
                    intermediateKey = ComputeStupidIsoHash(password, ownerKeySalt, encryptionDictionary.UserBytes!);
                }
                else
                {
                    intermediateKey = ComputeSha256Hash(password, ownerKeySalt, encryptionDictionary.UserBytes!);
                }

                encryptedFileKey = encryptionDictionary.OwnerEncryptionBytes!;
            }
            else
            {
                // If the password is the user password:
                // Compute an intermediate user key by computing the SHA-256 hash of the UTF-8 password concatenated with the 8 bytes of user Key Salt.
                // The 32-byte result is the key used to decrypt the 32-byte UE string using AES-256 in CBC mode with no padding and an initialization vector of zero.
                // The 32-byte result is the file encryption key.
                var userKeySalt = new byte[8];
                Array.Copy(encryptionDictionary.UserBytes, 40, userKeySalt, 0, 8);

                if (encryptionDictionary.Revision == 6)
                {
                    intermediateKey = ComputeStupidIsoHash(password, userKeySalt, null);
                }
                else
                {
                    intermediateKey = ComputeSha256Hash(password, userKeySalt);
                }

                encryptedFileKey = encryptionDictionary.UserEncryptionBytes;
            }

            using (var aes = Aes.Create())
            {
                aes.Key = intermediateKey;
#if NET6_0_OR_GREATER
                Span<byte> zeroIv = stackalloc byte[16];
                return aes.DecryptCbc(encryptedFileKey, zeroIv, PaddingMode.None);
#else
                var iv = new byte[16];
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.None;

                using (var decryptor = aes.CreateDecryptor(intermediateKey, iv))
                {
                    return decryptor.TransformFinalBlock(encryptedFileKey, 0, encryptedFileKey.Length);
                }
#endif
            }
        }

        private static byte[] ComputeSha256Hash(byte[] input1, byte[] input2, byte[] input3 = null)
        {
            using (var sha = SHA256.Create())
            {
                sha.TransformBlock(input1, 0, input1.Length, null, 0);
                sha.TransformBlock(input2, 0, input2.Length, null, 0);

                if (input3 != null)
                {
                    sha.TransformFinalBlock(input3, 0, input3.Length);
                }
                else
                {
                    sha.TransformFinalBlock([], 0, 0);
                }

                return sha.Hash;
            }
        }

        private static void UpdateMd5(MD5 md5, byte[] data)
        {
            md5.TransformBlock(data, 0, data.Length, null, 0);
        }

        private static byte[] GetPaddedPassword(byte[] password)
        {
            if (password is null || password.Length == 0)
            {
                return PaddingBytes;
            }

            var result = new byte[32];

            var passwordBytes = password.Length <= 32 ? password.Length : 32;

            var paddingBytes = 32 - passwordBytes;

            Array.ConstrainedCopy(password, 0, result, 0, passwordBytes);

            if (paddingBytes > 0)
            {
                Array.ConstrainedCopy(PaddingBytes, 0, result, passwordBytes, paddingBytes);
            }

            return result;
        }

        private static byte[] TruncatePasswordTo127Bytes(byte[] password)
        {
            if (password.Length <= 127)
            {
                return password;
            }

            var result = new byte[127];
            Array.Copy(password, result, 127);
            return result;
        }

        /// <summary>
        /// This is the revision 6 algorithm the specification for which can't be viewed unless you pay the ISO a lot of money (which makes me extremely angry).
        /// This is an attempt to port directly from PDFBox code.
        /// </summary>
        /// <param name="password">The truncated user or owner password.</param>
        /// <param name="salt">The 8 byte user or owner key validation salt.</param>
        /// <param name="vector">Used when hashing owner password in which case it is the 48 byte /U key.</param>
        private static byte[] ComputeStupidIsoHash(byte[] password, byte[] salt, byte[] vector)
        {
            // There are some details here https://web.archive.org/web/20180311160224/esec-lab.sogeti.com/posts/2011/09/14/the-undocumented-password-validation-algorithm-of-adobe-reader-x.html
            if (vector is null)
            {
                vector = [];
            }
            else if (vector.Length > 0 && vector.Length < 48)
            {
                throw new PdfDocumentEncryptedException($"Vector for revision 6 owner password check (/U) is the wrong length, expected 48 bytes got {vector.Length} bytes.");
            }
            else if (vector.Length > 48)
            {
                var temp = new byte[48];
                Array.Copy(vector, temp, temp.Length);
                vector = temp;
            }

            password = TruncatePasswordTo127Bytes(password);

            var key = new byte[16];
            var iv = new byte[16];
            var maxRoundLength = 64 * (password.Length + 64 + vector.Length);
            var roundBuffer = new byte[maxRoundLength];

#if NET6_0_OR_GREATER
            var inputBuffer = new byte[64];
            var xBuffer = new byte[maxRoundLength];
            int inputLen;
            using (var sha256 = SHA256.Create())
            {
                sha256.TransformBlock(password, 0, password.Length, null, 0);
                sha256.TransformBlock(salt, 0, salt.Length, null, 0);
                sha256.TransformBlock(vector, 0, vector.Length, null, 0);
                sha256.TransformFinalBlock([], 0, 0);
                Buffer.BlockCopy(sha256.Hash, 0, inputBuffer, 0, 32);
                inputLen = 32;
            }

            Buffer.BlockCopy(inputBuffer, 0, key, 0, 16);
            Buffer.BlockCopy(inputBuffer, 16, iv, 0, 16);

            using (var aes = Aes.Create())
            {
                byte lastByteOfX = 0;
                var i = 0;
                while (i < 64 || i < lastByteOfX + 32)
                {
                    var chunkLen = password.Length + inputLen + vector.Length;
                    var roundLen = 64 * chunkLen;

                    var position = 0;
                    Buffer.BlockCopy(password, 0, roundBuffer, position, password.Length);
                    position += password.Length;
                    Buffer.BlockCopy(inputBuffer, 0, roundBuffer, position, inputLen);
                    position += inputLen;
                    if (vector.Length > 0)
                    {
                        Buffer.BlockCopy(vector, 0, roundBuffer, position, vector.Length);
                    }

                    // Double-copy the single chunk to fill all 64 repetitions (1 -> 2 -> 4 -> 8 -> 16 -> 32 -> 64).
                    for (var copied = chunkLen; copied < roundLen; copied <<= 1)
                    {
                        Buffer.BlockCopy(roundBuffer, 0, roundBuffer, copied, copied);
                    }

                    aes.Key = key;
                    var roundSpan = roundBuffer.AsSpan(0, roundLen);
                    var xSpan = xBuffer.AsSpan(0, roundLen);
                    aes.TryEncryptCbc(roundSpan, iv, xSpan, out _, PaddingMode.None);

                    lastByteOfX = xSpan[roundLen - 1];

                    var sumOfFirstSixteenBytesOfX = 0;
                    for (var k = 0; k < 16; k++)
                    {
                        sumOfFirstSixteenBytesOfX += xSpan[k];
                    }

                    var mod3 = sumOfFirstSixteenBytesOfX % 3;
                    switch (mod3)
                    {
                        case 0:
                            SHA256.TryHashData(xSpan, inputBuffer, out inputLen);
                            break;
                        case 1:
                            SHA384.TryHashData(xSpan, inputBuffer, out inputLen);
                            break;
                        case 2:
                            SHA512.TryHashData(xSpan, inputBuffer, out inputLen);
                            break;
                        default:
                            throw new PdfDocumentEncryptedException("Invalid remainder from summing first sixteen bytes of this round's hash.");
                    }

                    Buffer.BlockCopy(inputBuffer, 0, key, 0, 16);
                    Buffer.BlockCopy(inputBuffer, 16, iv, 0, 16);

                    i++;
                }
            }

            var result = new byte[32];
            Buffer.BlockCopy(inputBuffer, 0, result, 0, 32);
            return result;
#else
            byte[] input;
            using (var sha256 = SHA256.Create())
            using (var sha384 = SHA384.Create())
            using (var sha512 = SHA512.Create())
            using (var aes = Aes.Create())
            {
                sha256.TransformBlock(password, 0, password.Length, null, 0);
                sha256.TransformBlock(salt, 0, salt.Length, null, 0);
                sha256.TransformBlock(vector, 0, vector.Length, null, 0);
                sha256.TransformFinalBlock([], 0, 0);
                input = sha256.Hash;

                Buffer.BlockCopy(input, 0, key, 0, 16);
                Buffer.BlockCopy(input, 16, iv, 0, 16);

                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.None;

                byte[] x = null;
                var i = 0;
                while (i < 64 || i < x[x.Length - 1] + 32)
                {
                    var chunkLen = password.Length + input.Length + vector.Length;
                    var roundLen = 64 * chunkLen;

                    var position = 0;
                    Buffer.BlockCopy(password, 0, roundBuffer, position, password.Length);
                    position += password.Length;
                    Buffer.BlockCopy(input, 0, roundBuffer, position, input.Length);
                    position += input.Length;
                    if (vector.Length > 0)
                    {
                        Buffer.BlockCopy(vector, 0, roundBuffer, position, vector.Length);
                    }

                    for (var copied = chunkLen; copied < roundLen; copied <<= 1)
                    {
                        Buffer.BlockCopy(roundBuffer, 0, roundBuffer, copied, copied);
                    }

                    using (var encryptor = aes.CreateEncryptor(key, iv))
                    {
                        x = encryptor.TransformFinalBlock(roundBuffer, 0, roundLen);
                    }

                    var sumOfFirstSixteenBytesOfX = 0;
                    for (var k = 0; k < 16; k++)
                    {
                        sumOfFirstSixteenBytesOfX += x[k];
                    }

                    var mod3 = sumOfFirstSixteenBytesOfX % 3;
                    HashAlgorithm nextHash = mod3 switch
                    {
                        0 => sha256,
                        1 => sha384,
                        2 => sha512,
                        _ => throw new PdfDocumentEncryptedException("Invalid remainder from summing first sixteen bytes of this round's hash.")
                    };
                    input = nextHash.ComputeHash(x);
                    Buffer.BlockCopy(input, 0, key, 0, 16);
                    Buffer.BlockCopy(input, 16, iv, 0, 16);

                    i++;
                }
            }

            if (input.Length > 32)
            {
                var result = new byte[32];
                Buffer.BlockCopy(input, 0, result, 0, result.Length);
                return result;
            }

            return input;
#endif
        }
    }
}