using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MsSqlOperator.Services.Backup;

/// <summary>
/// Encrypts backup bundles for S3. Format v2: a 5-byte header (magic "MSOB" +
/// format version) prefixes the payload and is authenticated, together with the caller's
/// logical identity (AAD), by AES-GCM — a bundle substituted by another valid one, or
/// replayed under a different object key, fails decryption. Legacy v1 payloads (no magic) are
/// read only on explicit request (<c>allowLegacyV1</c>): nothing binds them to their
/// identity, so accepting them by default undid the protection of v2.
/// </summary>
public class BackupEncryptor : IBackupEncryptor
{
    private const int IvLength = 12;
    private const int TagLength = 16;
    private const byte FormatVersion = 2;
    private static ReadOnlySpan<byte> Magic => "MSOB"u8;
    private const int HeaderLength = 5; // Magic(4) + Version(1)

    private static byte[] BuildHeader()
    {
        var header = new byte[HeaderLength];
        Magic.CopyTo(header);
        header[4] = FormatVersion;
        return header;
    }

    private static byte[] BuildAssociatedData(byte[] header, byte[] aad)
        => [.. header, .. aad];

    private static bool HasMagic(byte[] data)
        => data.Length >= HeaderLength && data.AsSpan(0, 4).SequenceEqual(Magic);

    /// <summary>The payload is in the current format (v2: header, AAD-bound).</summary>
    public static bool IsCurrentFormat(byte[] data) => HasMagic(data) && data[4] == FormatVersion;

    public byte[] EncryptWithAesKey(byte[] plaintext, byte[] aesKey, byte[] aad)
    {
        if (aesKey.Length != 32)
            throw new ArgumentException("AES key must be 32 bytes (AES-256)");

        // Format v2: Header(5) + IV(12) + Tag(16) + Ciphertext
        var result = new byte[HeaderLength + IvLength + TagLength + plaintext.Length];
        var header = BuildHeader();
        header.CopyTo(result, 0);
        Seal(result.AsSpan(HeaderLength), plaintext, aesKey, BuildAssociatedData(header, aad));
        return result;
    }

    /// <summary>Writes IV(12) + Tag(16) + Ciphertext in place, under a new random IV.</summary>
    private static void Seal(Span<byte> destination, byte[] plaintext, byte[] key, byte[] associatedData)
    {
        var iv = destination[..IvLength];
        RandomNumberGenerator.Fill(iv);
        using var aes = new AesGcm(key, TagLength);
        aes.Encrypt(iv, plaintext, destination[(IvLength + TagLength)..], destination.Slice(IvLength, TagLength), associatedData);
    }

    public byte[] DecryptWithAesKey(byte[] data, byte[] aesKey, byte[] aad, bool allowLegacyV1 = false)
    {
        if (aesKey.Length != 32)
            throw new ArgumentException("AES key must be 32 bytes (AES-256)");

        if (data.Length < IvLength + TagLength)
            throw new ArgumentException("Data too short to contain IV and tag");
        if (!HasMagic(data))
            return allowLegacyV1 ? DecryptAesLegacyV1(data, aesKey) : throw LegacyRefused();

        if (data[4] != FormatVersion)
            throw new CryptographicException($"Unsupported backup bundle format version {data[4]}.");
        if (data.Length < HeaderLength + IvLength + TagLength)
            throw new ArgumentException("Data too short to contain IV and tag");

        var header = data.AsSpan(0, HeaderLength).ToArray();
        var iv = data.AsSpan(HeaderLength, IvLength);
        var tag = data.AsSpan(HeaderLength + IvLength, TagLength);
        var ciphertext = data.AsSpan(HeaderLength + IvLength + TagLength);
        var plaintext = new byte[ciphertext.Length];

        using var aes = new AesGcm(aesKey, TagLength);
        aes.Decrypt(iv, ciphertext, tag, plaintext, BuildAssociatedData(header, aad));
        return plaintext;
    }

    /// <summary>v1: IV(12) + Tag(16) + Ciphertext, no header, no AAD. Read-only support.</summary>
    private static CryptographicException LegacyRefused() => new(
        "Legacy v1 backup bundle refused: its format authenticates nothing beyond the ciphertext. " +
        "Decrypt it with allowLegacyV1 only for a backup known to predate format v2.");

    private static byte[] DecryptAesLegacyV1(byte[] data, byte[] aesKey)
    {
        if (data.Length < IvLength + TagLength)
            throw new ArgumentException("Data too short to contain IV and tag");

        var iv = data.AsSpan(0, IvLength);
        var tag = data.AsSpan(IvLength, TagLength);
        var ciphertext = data.AsSpan(IvLength + TagLength);
        var plaintext = new byte[ciphertext.Length];

        using var aes = new AesGcm(aesKey, TagLength);
        aes.Decrypt(iv, ciphertext, tag, plaintext);
        return plaintext;
    }

    public byte[] EncryptWithEnvelope(byte[] plaintext, byte[] rsaPublicKeyPem, byte[] aad)
    {
        var dek = RandomNumberGenerator.GetBytes(32);

        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(System.Text.Encoding.UTF8.GetString(rsaPublicKeyPem));
            var encryptedDek = rsa.Encrypt(dek, RSAEncryptionPadding.OaepSHA256);

            // Format v2: Header(5) + EncKeyLen(4 BE) + EncryptedDEK + IV(12) + Tag(16) + Ciphertext
            var result = new byte[HeaderLength + 4 + encryptedDek.Length + IvLength + TagLength + plaintext.Length];
            var header = BuildHeader();
            header.CopyTo(result, 0);
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(HeaderLength, 4), encryptedDek.Length);
            encryptedDek.CopyTo(result, HeaderLength + 4);
            Seal(result.AsSpan(HeaderLength + 4 + encryptedDek.Length), plaintext, dek, BuildAssociatedData(header, aad));
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    public byte[] DecryptWithEnvelope(byte[] data, byte[] rsaPrivateKeyPem, byte[] aad, bool allowLegacyV1 = false)
    {
        var headerLength = HasMagic(data) ? HeaderLength : 0;
        var v2 = headerLength > 0;
        if (data.Length < headerLength + 4)
            throw new ArgumentException("Data too short to contain envelope header");
        if (!v2 && !allowLegacyV1)
            throw LegacyRefused();
        if (v2 && data[4] != FormatVersion)
            throw new CryptographicException($"Unsupported backup bundle format version {data[4]}.");

        if (data.Length < headerLength + 4)
            throw new ArgumentException("Data too short to contain envelope header");

        var encKeyLen = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(headerLength, 4));
        // Bound-check the announced key length before slicing.
        if (encKeyLen <= 0 || encKeyLen > data.Length - (headerLength + 4 + IvLength + TagLength))
            throw new ArgumentException($"Envelope announces an invalid encrypted-key length ({encKeyLen}).");

        var encryptedDek = data.AsSpan(headerLength + 4, encKeyLen);
        var offset = headerLength + 4 + encKeyLen;
        var iv = data.AsSpan(offset, IvLength);
        var tag = data.AsSpan(offset + IvLength, TagLength);
        var ciphertext = data.AsSpan(offset + IvLength + TagLength);

        using var rsa = RSA.Create();
        rsa.ImportFromPem(System.Text.Encoding.UTF8.GetString(rsaPrivateKeyPem));
        var dek = rsa.Decrypt(encryptedDek.ToArray(), RSAEncryptionPadding.OaepSHA256);

        try
        {
            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(dek, TagLength);
            if (v2)
                aes.Decrypt(iv, ciphertext, tag, plaintext, BuildAssociatedData(data.AsSpan(0, HeaderLength).ToArray(), aad));
            else
                aes.Decrypt(iv, ciphertext, tag, plaintext);
            return plaintext;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }
}
