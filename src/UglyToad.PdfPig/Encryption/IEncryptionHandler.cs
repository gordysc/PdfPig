namespace UglyToad.PdfPig.Encryption
{
    using System;
    using Core;
    using Tokens;

    /// <summary>
    ///  Manages decryption of tokens in a PDF document where encryption is used.
    /// </summary>
    internal interface IEncryptionHandler : IDisposable
    {
        IToken Decrypt(IndirectReference reference, IToken token);
    }
}
