using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Spokes_Server.Core.Exceptions;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Services.Maintenance;

public interface IBackupEncryptionService
{
    Task EncryptBackupAsync(Stream inputZipStream, Stream outputEncryptedStream, string masterPassword, IProgress<long>? progress = null, CancellationToken cancellationToken = default);
    Task DecryptBackupAsync(Stream inputEncryptedStream, Stream outputZipStream, string masterPassword, CancellationToken cancellationToken = default);
    bool IsEncryptedArchive(Stream stream);
    bool IsEncryptedFile(string filePath);
    bool VerifyMasterPassword(Stream inputEncryptedStream, string masterPassword);
}

public class BackupEncryptionService : IBackupEncryptionService
{
    private static readonly byte[] MagicBytesV1 = Encoding.ASCII.GetBytes("SPKENC01");
    private static readonly byte[] MagicBytesV2 = Encoding.ASCII.GetBytes("SPKENC02");
    private const int MagicLength = 8;
    private const int SaltLength = 16;
    private const int TagLength = 32;
    private const int IvLength = 16;
    private const int Pbkdf2Iterations = 100000;

    public bool IsEncryptedArchive(Stream stream)
    {
        if (stream == null || !stream.CanRead) return false;

        var initialPosition = stream.CanSeek ? stream.Position : 0;
        try
        {
            var header = new byte[MagicLength];
            int read = stream.ReadAtLeast(header, MagicLength, throwOnEndOfStream: false);
            if (read < MagicLength) return false;

            return CryptographicOperations.FixedTimeEquals(header, MagicBytesV2) ||
                   CryptographicOperations.FixedTimeEquals(header, MagicBytesV1);
        }
        finally
        {
            if (stream.CanSeek)
            {
                stream.Position = initialPosition;
            }
        }
    }

    public bool IsEncryptedFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return IsEncryptedArchive(fs);
        }
        catch
        {
            return false;
        }
    }

    public bool VerifyMasterPassword(Stream inputEncryptedStream, string masterPassword)
    {
        ArgumentNullException.ThrowIfNull(inputEncryptedStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(masterPassword);

        var initialPosition = inputEncryptedStream.CanSeek ? inputEncryptedStream.Position : 0;
        byte[]? aesKey = null;
        try
        {
            var magic = new byte[MagicLength];
            if (inputEncryptedStream.ReadAtLeast(magic, MagicLength, throwOnEndOfStream: false) < MagicLength)
            {
                return false;
            }

            bool isV2 = CryptographicOperations.FixedTimeEquals(magic, MagicBytesV2);
            bool isV1 = !isV2 && CryptographicOperations.FixedTimeEquals(magic, MagicBytesV1);
            if (!isV1 && !isV2)
            {
                return false;
            }

            var salt = new byte[SaltLength];
            if (inputEncryptedStream.ReadAtLeast(salt, SaltLength, throwOnEndOfStream: false) < SaltLength) return false;

            var expectedTag = new byte[TagLength];
            if (inputEncryptedStream.ReadAtLeast(expectedTag, TagLength, throwOnEndOfStream: false) < TagLength) return false;

            return VerifyHeaderTag(masterPassword, magic, salt, expectedTag, isV2, out aesKey);
        }
        finally
        {
            if (aesKey != null) CryptographicOperations.ZeroMemory(aesKey);
            if (inputEncryptedStream.CanSeek)
            {
                inputEncryptedStream.Position = initialPosition;
            }
        }
    }

    private static byte[] ComputeHeaderTag(byte[] verifyKey, ReadOnlySpan<byte> magic, ReadOnlySpan<byte> salt, bool isV2)
    {
        using var hmac = new HMACSHA256(verifyKey);
        if (!isV2)
        {
            return hmac.ComputeHash(salt.ToArray());
        }

        Span<byte> headerInput = stackalloc byte[MagicLength + SaltLength];
        magic[..MagicLength].CopyTo(headerInput);
        salt[..SaltLength].CopyTo(headerInput.Slice(MagicLength, SaltLength));
        var tag = new byte[TagLength];
        hmac.TryComputeHash(headerInput, tag, out _);
        return tag;
    }

    private static bool VerifyHeaderTag(
        string masterPassword,
        byte[] magic,
        byte[] salt,
        byte[] expectedTag,
        bool isV2,
        out byte[] aesKey)
    {
        var (derivedAesKey, verifyKey) = DeriveKeys(masterPassword, salt);
        try
        {
            byte[] actualTag = ComputeHeaderTag(verifyKey, magic, salt, isV2);
            aesKey = derivedAesKey;
            return CryptographicOperations.FixedTimeEquals(expectedTag, actualTag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(verifyKey);
        }
    }

    private static Aes CreateAesCbc(byte[] key, byte[] iv)
    {
        var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        return aes;
    }

    public async Task EncryptBackupAsync(Stream inputZipStream, Stream outputEncryptedStream, string masterPassword, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputZipStream);
        ArgumentNullException.ThrowIfNull(outputEncryptedStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(masterPassword);

        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var (aesKey, verifyKey) = DeriveKeys(masterPassword, salt);

        try
        {
            // Authenticate MagicV2 || Salt in the header verification tag
            var headerTag = ComputeHeaderTag(verifyKey, MagicBytesV2, salt, isV2: true);

            await outputEncryptedStream.WriteAsync(MagicBytesV2, cancellationToken);
            await outputEncryptedStream.WriteAsync(salt, cancellationToken);
            await outputEncryptedStream.WriteAsync(headerTag, cancellationToken);

            await CryptoService.EncryptStreamV2Async(inputZipStream, outputEncryptedStream, aesKey, progress, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
            CryptographicOperations.ZeroMemory(verifyKey);
        }
    }

    public async Task DecryptBackupAsync(Stream inputEncryptedStream, Stream outputZipStream, string masterPassword, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputEncryptedStream);
        ArgumentNullException.ThrowIfNull(outputZipStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(masterPassword);

        var magic = new byte[MagicLength];
        var magicRead = await inputEncryptedStream.ReadAtLeastAsync(magic, MagicLength, throwOnEndOfStream: false, cancellationToken);
        bool isV2 = magicRead == MagicLength && CryptographicOperations.FixedTimeEquals(magic, MagicBytesV2);
        bool isV1 = !isV2 && magicRead == MagicLength && CryptographicOperations.FixedTimeEquals(magic, MagicBytesV1);
        if (!isV1 && !isV2)
        {
            throw new CryptographicException("Invalid encrypted backup archive: unrecognized or corrupted header.");
        }

        var salt = new byte[SaltLength];
        if (await inputEncryptedStream.ReadAtLeastAsync(salt, SaltLength, throwOnEndOfStream: false, cancellationToken) < SaltLength)
        {
            throw new CryptographicException("Corrupted backup file: incomplete salt header.");
        }

        var expectedTag = new byte[TagLength];
        if (await inputEncryptedStream.ReadAtLeastAsync(expectedTag, TagLength, throwOnEndOfStream: false, cancellationToken) < TagLength)
        {
            throw new CryptographicException("Corrupted backup file: incomplete verification tag header.");
        }

        if (!VerifyHeaderTag(masterPassword, magic, salt, expectedTag, isV2, out var aesKey))
        {
            CryptographicOperations.ZeroMemory(aesKey);
            throw new InvalidMasterPasswordException("The server's configured master password does not match the password used to encrypt this backup archive.");
        }

        try
        {
            if (isV2)
            {
                await CryptoService.DecryptStreamV2Async(inputEncryptedStream, outputZipStream, aesKey, cancellationToken: cancellationToken);
            }
            else
            {
                var iv = new byte[IvLength];
                if (await inputEncryptedStream.ReadAtLeastAsync(iv, IvLength, throwOnEndOfStream: false, cancellationToken) < IvLength)
                {
                    throw new CryptographicException("Corrupted backup file: incomplete IV header.");
                }

                using var aes = CreateAesCbc(aesKey, iv);
                using var decryptor = aes.CreateDecryptor();
                await using var cryptoStream = new CryptoStream(inputEncryptedStream, decryptor, CryptoStreamMode.Read, leaveOpen: true);
                await cryptoStream.CopyToAsync(outputZipStream, cancellationToken);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    private static (byte[] aesKey, byte[] verifyKey) DeriveKeys(string password, byte[] salt)
    {
        var derivedBytes = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 64);
        var aesKey = new byte[32];
        var verifyKey = new byte[32];
        try
        {
            Buffer.BlockCopy(derivedBytes, 0, aesKey, 0, 32);
            Buffer.BlockCopy(derivedBytes, 32, verifyKey, 0, 32);
            return (aesKey, verifyKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedBytes);
        }
    }
}
