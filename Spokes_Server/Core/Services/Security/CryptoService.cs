using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Spokes_Server.Core.Services.Security;

public interface ICryptoService
{
    // Asymmetric (RSA)
    (string PublicKey, string PrivateKey) GenerateRsaKeyPair();
    string EncryptRsa(string plainText, string publicKeyXml);
    string DecryptRsa(string cipherText, string privateKeyXml);

    // Symmetric (AES)
    string GenerateAesKeyBase64();
    string EncryptAes(string plainText, string base64Key);
    string DecryptAes(string cipherText, string base64Key);

    // Stream (AES)
    Task EncryptStreamAsync(Stream inputStream, Stream outputStream, string base64Key);
    Task EncryptStreamAsync(Stream inputStream, Stream outputStream, string base64Key, CancellationToken cancellationToken);
    Task DecryptStreamAsync(Stream inputStream, Stream outputStream, string base64Key);
    Task DecryptStreamAsync(Stream inputStream, Stream outputStream, string base64Key, CancellationToken cancellationToken);

    // KDF
    string DeriveKeyFromPassword(string password, string salt, int iterations = 100000);
}

public class CryptoService : ICryptoService
{
    private const int AesKeySize = 256;
    private const int RsaKeySize = 2048;

    internal static readonly byte[] MessageV2Magic = "SPKMSG02"u8.ToArray();
    internal static readonly byte[] StreamV2Magic = "SPKSTR02"u8.ToArray();
    internal const int StreamV2MinChunkSize = 1024;
    internal const int StreamV2MaxChunkSize = 1024 * 1024;
    internal const int StreamV2DefaultChunkSize = 65536;
    internal const int StreamV2NonceOffset = MagicLength + 4;
    internal const int StreamV2NonceLength = 12;
    internal const int StreamV2TagLength = 16;
    internal const int StreamV2HeaderLength = 24; // 8 magic + 4 chunkSize LE + 12 baseNonce
    private const int MagicLength = 8;

    internal static int ParseStreamV2Header(ReadOnlySpan<byte> header24)
    {
        if (header24.Length < StreamV2HeaderLength ||
            !CryptographicOperations.FixedTimeEquals(header24[..MagicLength], StreamV2Magic))
        {
            throw new CryptographicException("Invalid SPKSTR02 encrypted stream header.");
        }

        int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(header24.Slice(MagicLength, 4));
        if (chunkSize < StreamV2MinChunkSize || chunkSize > StreamV2MaxChunkSize)
        {
            throw new CryptographicException("Invalid SPKSTR02 stream chunk size.");
        }

        return chunkSize;
    }

    public (string PublicKey, string PrivateKey) GenerateRsaKeyPair()
    {
        using var rsa = RSA.Create(RsaKeySize);
        return (rsa.ToXmlString(false), rsa.ToXmlString(true));
    }

    public string EncryptRsa(string plainText, string publicKeyXml)
    {
        using var rsa = RSA.Create();
        rsa.FromXmlString(publicKeyXml);
        var bytes = Encoding.UTF8.GetBytes(plainText);
        var encrypted = rsa.Encrypt(bytes, RSAEncryptionPadding.OaepSHA256);
        return Convert.ToBase64String(encrypted);
    }

    public string DecryptRsa(string cipherText, string privateKeyXml)
    {
        using var rsa = RSA.Create();
        rsa.FromXmlString(privateKeyXml);
        var bytes = Convert.FromBase64String(cipherText);
        var decrypted = rsa.Decrypt(bytes, RSAEncryptionPadding.OaepSHA256);
        return Encoding.UTF8.GetString(decrypted);
    }

    public string GenerateAesKeyBase64()
    {
        using var aes = Aes.Create();
        aes.KeySize = AesKeySize;
        aes.GenerateKey();
        return Convert.ToBase64String(aes.Key);
    }

    public string EncryptAes(string plainText, string base64Key)
    {
        var key = Convert.FromBase64String(base64Key);
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var result = new byte[MagicLength + StreamV2NonceLength + StreamV2TagLength + plainBytes.Length];

        Buffer.BlockCopy(MessageV2Magic, 0, result, 0, MagicLength);
        var nonceSpan = result.AsSpan(MagicLength, StreamV2NonceLength);
        RandomNumberGenerator.Fill(nonceSpan);
        var tagSpan = result.AsSpan(MagicLength + StreamV2NonceLength, StreamV2TagLength);
        var cipherSpan = result.AsSpan(MagicLength + StreamV2NonceLength + StreamV2TagLength, plainBytes.Length);

        using var gcm = new AesGcm(key, StreamV2TagLength);
        gcm.Encrypt(nonceSpan, plainBytes, cipherSpan, tagSpan, MessageV2Magic);

        return Convert.ToBase64String(result);
    }

    public string DecryptAes(string cipherText, string base64Key)
    {
        var buffer = Convert.FromBase64String(cipherText);
        var key = Convert.FromBase64String(base64Key);

        if (buffer.Length >= MagicLength + StreamV2NonceLength + StreamV2TagLength &&
            CryptographicOperations.FixedTimeEquals(buffer.AsSpan(0, MagicLength), MessageV2Magic))
        {
            int cipherLen = buffer.Length - MagicLength - StreamV2NonceLength - StreamV2TagLength;
            var plainBytes = new byte[cipherLen];
            using var gcm = new AesGcm(key, StreamV2TagLength);
            gcm.Decrypt(
                buffer.AsSpan(MagicLength, StreamV2NonceLength),
                buffer.AsSpan(MagicLength + StreamV2NonceLength + StreamV2TagLength, cipherLen),
                buffer.AsSpan(MagicLength + StreamV2NonceLength, StreamV2TagLength),
                plainBytes,
                MessageV2Magic);
            return Encoding.UTF8.GetString(plainBytes);
        }

        if (buffer.Length < 16)
        {
            throw new CryptographicException("Invalid AES ciphertext buffer.");
        }

        using var aes = Aes.Create();
        aes.Key = key;

        // Extract IV (first 16 bytes for legacy AES-CBC)
        var iv = new byte[16];
        Array.Copy(buffer, 0, iv, 0, 16);
        aes.IV = iv;

        using var decryptor = aes.CreateDecryptor();
        using var ms = new MemoryStream(buffer, 16, buffer.Length - 16);
        using var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read);
        using var sr = new StreamReader(cs);

        return sr.ReadToEnd();
    }

    internal static void DeriveChunkNonce(ReadOnlySpan<byte> baseNonce12, long chunkIndex, Span<byte> destination12)
    {
        baseNonce12[..StreamV2NonceLength].CopyTo(destination12);
        Span<byte> idxBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(idxBytes, chunkIndex);
        for (int i = 0; i < 8; i++)
        {
            destination12[4 + i] ^= idxBytes[i];
        }
    }

    internal static void BuildStreamChunkAad(ReadOnlySpan<byte> header24, long chunkIndex, bool isFinal, Span<byte> aad33)
    {
        header24[..StreamV2HeaderLength].CopyTo(aad33);
        BinaryPrimitives.WriteInt64LittleEndian(aad33.Slice(StreamV2HeaderLength, 8), chunkIndex);
        aad33[StreamV2HeaderLength + 8] = isFinal ? (byte)1 : (byte)0;
    }

    public Task EncryptStreamAsync(Stream inputStream, Stream outputStream, string base64Key) =>
        EncryptStreamAsync(inputStream, outputStream, base64Key, CancellationToken.None);

    public async Task EncryptStreamAsync(Stream inputStream, Stream outputStream, string base64Key, CancellationToken cancellationToken)
    {
        var key = Convert.FromBase64String(base64Key);
        try
        {
            await EncryptStreamV2Async(inputStream, outputStream, key, cancellationToken: cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    internal static async Task EncryptStreamV2Async(
        Stream inputStream,
        Stream outputStream,
        byte[] key,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[StreamV2HeaderLength];
        Buffer.BlockCopy(StreamV2Magic, 0, header, 0, MagicLength);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(MagicLength, 4), StreamV2DefaultChunkSize);
        RandomNumberGenerator.Fill(header.AsSpan(StreamV2NonceOffset, StreamV2NonceLength));

        await outputStream.WriteAsync(header, cancellationToken);

        var currentBuf = new byte[StreamV2DefaultChunkSize];
        var nextBuf = new byte[StreamV2DefaultChunkSize];
        var cipherBuf = new byte[StreamV2DefaultChunkSize];
        var tagBuf = new byte[StreamV2TagLength];
        var nonce = new byte[StreamV2NonceLength];
        var aad = new byte[StreamV2HeaderLength + 8 + 1];

        try
        {
            int currentLen = await inputStream.ReadAtLeastAsync(currentBuf, currentBuf.Length, throwOnEndOfStream: false, cancellationToken);
            long totalRead = currentLen;
            if (totalRead > 0)
            {
                progress?.Report(totalRead);
            }

            long chunkIndex = 0;
            using var gcm = new AesGcm(key, StreamV2TagLength);

            while (true)
            {
                int nextLen = currentLen == 0
                    ? 0
                    : await inputStream.ReadAtLeastAsync(nextBuf, nextBuf.Length, throwOnEndOfStream: false, cancellationToken);
                if (nextLen > 0)
                {
                    totalRead += nextLen;
                    progress?.Report(totalRead);
                }

                bool isFinal = nextLen == 0;

                DeriveChunkNonce(header.AsSpan(StreamV2NonceOffset, StreamV2NonceLength), chunkIndex, nonce);
                BuildStreamChunkAad(header, chunkIndex, isFinal, aad);
                gcm.Encrypt(nonce, currentBuf.AsSpan(0, currentLen), cipherBuf.AsSpan(0, currentLen), tagBuf, aad);

                if (currentLen > 0)
                {
                    await outputStream.WriteAsync(cipherBuf.AsMemory(0, currentLen), cancellationToken);
                }
                await outputStream.WriteAsync(tagBuf, cancellationToken);

                if (isFinal)
                {
                    break;
                }

                chunkIndex++;
                (currentBuf, nextBuf) = (nextBuf, currentBuf);
                currentLen = nextLen;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(currentBuf);
            CryptographicOperations.ZeroMemory(nextBuf);
            CryptographicOperations.ZeroMemory(cipherBuf);
            CryptographicOperations.ZeroMemory(tagBuf);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(aad);
        }
    }

    public Task DecryptStreamAsync(Stream inputStream, Stream outputStream, string base64Key) =>
        DecryptStreamAsync(inputStream, outputStream, base64Key, CancellationToken.None);

    public async Task DecryptStreamAsync(Stream inputStream, Stream outputStream, string base64Key, CancellationToken cancellationToken)
    {
        var key = Convert.FromBase64String(base64Key);
        try
        {
            var prefix = new byte[MagicLength];
            int prefixRead = await inputStream.ReadAtLeastAsync(prefix, MagicLength, throwOnEndOfStream: false, cancellationToken);
            if (prefixRead < MagicLength)
            {
                throw new InvalidDataException("Invalid encrypted stream (no IV).");
            }

            if (CryptographicOperations.FixedTimeEquals(prefix, StreamV2Magic))
            {
                await DecryptStreamV2Async(inputStream, outputStream, key, prefix, cancellationToken);
                return;
            }

            var ivRest = new byte[8];
            int restRead = await inputStream.ReadAtLeastAsync(ivRest, 8, throwOnEndOfStream: false, cancellationToken);
            if (restRead < 8)
            {
                throw new InvalidDataException("Invalid encrypted stream (no IV).");
            }

            var iv = new byte[16];
            Buffer.BlockCopy(prefix, 0, iv, 0, 8);
            Buffer.BlockCopy(ivRest, 0, iv, 8, 8);

            using var aes = Aes.Create();
            aes.Key = key;
            aes.IV = iv;

            using var decryptor = aes.CreateDecryptor();
            await using var cs = new CryptoStream(inputStream, decryptor, CryptoStreamMode.Read, leaveOpen: true);
            await cs.CopyToAsync(outputStream, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    internal static async Task DecryptStreamV2Async(
        Stream inputStream,
        Stream outputStream,
        byte[] key,
        byte[]? preReadMagic8 = null,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[StreamV2HeaderLength];
        if (preReadMagic8 is not null)
        {
            if (preReadMagic8.Length < MagicLength)
            {
                throw new ArgumentException("Pre-read magic prefix must be at least 8 bytes.", nameof(preReadMagic8));
            }
            Buffer.BlockCopy(preReadMagic8, 0, header, 0, MagicLength);
            int tailRead = await inputStream.ReadAtLeastAsync(
                header.AsMemory(MagicLength, StreamV2HeaderLength - MagicLength),
                StreamV2HeaderLength - MagicLength,
                throwOnEndOfStream: false,
                cancellationToken);
            if (tailRead < StreamV2HeaderLength - MagicLength)
            {
                throw new CryptographicException("Encrypted stream header is truncated.");
            }
        }
        else
        {
            int headerRead = await inputStream.ReadAtLeastAsync(header, StreamV2HeaderLength, throwOnEndOfStream: false, cancellationToken);
            if (headerRead < StreamV2HeaderLength)
            {
                throw new CryptographicException("Encrypted stream header is truncated.");
            }
        }

        int chunkSize = ParseStreamV2Header(header);

        int frameSize = chunkSize + StreamV2TagLength;
        var frameBuf = new byte[frameSize + 1];
        var plainBuf = new byte[chunkSize];
        var nonce = new byte[StreamV2NonceLength];
        var aad = new byte[StreamV2HeaderLength + 8 + 1];

        try
        {
            using var gcm = new AesGcm(key, StreamV2TagLength);

            int buffered = await inputStream.ReadAtLeastAsync(frameBuf, frameSize + 1, throwOnEndOfStream: false, cancellationToken);
            if (buffered < StreamV2TagLength)
            {
                throw new CryptographicException("Encrypted stream payload is truncated.");
            }

            long chunkIndex = 0;
            while (true)
            {
                bool hasMore = buffered > frameSize;
                int currentFrameLen = hasMore ? frameSize : buffered;
                if (currentFrameLen < StreamV2TagLength)
                {
                    throw new CryptographicException("Encrypted stream frame is truncated.");
                }

                bool isFinal = !hasMore;
                int plainLen = currentFrameLen - StreamV2TagLength;

                DeriveChunkNonce(header.AsSpan(StreamV2NonceOffset, StreamV2NonceLength), chunkIndex, nonce);
                BuildStreamChunkAad(header, chunkIndex, isFinal, aad);
                gcm.Decrypt(
                    nonce,
                    frameBuf.AsSpan(0, plainLen),
                    frameBuf.AsSpan(plainLen, StreamV2TagLength),
                    plainBuf.AsSpan(0, plainLen),
                    aad);

                if (plainLen > 0)
                {
                    await outputStream.WriteAsync(plainBuf.AsMemory(0, plainLen), cancellationToken);
                }

                if (isFinal)
                {
                    break;
                }

                // Carry the 1 lookahead byte into position 0 for the next frame
                frameBuf[0] = frameBuf[frameSize];
                int additional = await inputStream.ReadAtLeastAsync(
                    frameBuf.AsMemory(1, frameSize),
                    frameSize,
                    throwOnEndOfStream: false,
                    cancellationToken);
                buffered = 1 + additional;
                chunkIndex++;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frameBuf);
            CryptographicOperations.ZeroMemory(plainBuf);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(aad);
        }
    }

    public string DeriveKeyFromPassword(string password, string salt, int iterations = 100000)
    {
        var saltBytes = Encoding.UTF8.GetBytes(salt);
        using var pbkdf2 = new Rfc2898DeriveBytes(password, saltBytes, iterations, HashAlgorithmName.SHA256);
        var key = pbkdf2.GetBytes(32); // 256 bits
        return Convert.ToBase64String(key);
    }
}
