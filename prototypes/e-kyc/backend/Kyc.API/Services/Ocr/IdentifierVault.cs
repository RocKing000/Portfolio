using System.Security.Cryptography;
using System.Text;
using Kyc.API.Services.Storage;

namespace Kyc.API.Services.Ocr;

/// <summary>
/// AES-256-GCM protection for full identifier values (decision D2 = B). Uses the evidence key provider; the associated
/// data binds a ciphertext to its OCR result and field, so a value copied onto another row fails to decrypt.
/// Never used for Aadhaar numbers.
/// </summary>
public sealed class IdentifierVault(EvidenceKeyProvider keys)
{
    private const int NonceSize = 12, TagSize = 16;

    public (byte[] KeyId, byte[] Nonce, byte[] Tag, byte[] Ciphertext) Protect(Guid resultId, string fieldName, string value)
    {
        var plaintext = Encoding.UTF8.GetBytes(value);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var ciphertext = new byte[plaintext.Length];
        using var aes = new AesGcm(keys.Key, TagSize);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, Aad(resultId, fieldName));
        CryptographicOperations.ZeroMemory(plaintext);
        return (keys.KeyId, nonce, tag, ciphertext);
    }

    public string Reveal(Guid resultId, string fieldName, byte[] keyId, byte[] nonce, byte[] tag, byte[] ciphertext)
    {
        if (!keyId.AsSpan().SequenceEqual(keys.KeyId))
            throw new CryptographicException("The identifier was encrypted with a different key.");
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(keys.Key, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, Aad(resultId, fieldName));
        try
        {
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] Aad(Guid resultId, string fieldName) => Encoding.UTF8.GetBytes($"ekyc-ocr:{resultId:N}:{fieldName}");
}
