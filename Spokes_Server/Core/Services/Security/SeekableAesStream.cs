using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Spokes_Server.Core.Services.Security;

public class SeekableAesStream : Stream
{
    private readonly Stream _baseStream;
    private readonly byte[] _key;
    private readonly long _length;
    private readonly bool _isV2;
    private readonly byte[]? _v2Header;
    private readonly int _v2ChunkSize;
    private readonly long _v2TotalChunks;
    private readonly byte[]? _v2FrameBuf;
    private readonly byte[]? _v2PlainChunkBuf;
    private readonly AesGcm? _v2AesGcm;
    private long _v2LoadedChunkIndex = -1;
    private int _v2LoadedChunkPlainLen;

    private long _position;
    private CryptoStream? _cryptoStream;
    private ICryptoTransform? _decryptor;
    private bool _disposed;

    public SeekableAesStream(Stream baseStream, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(baseStream);
        ArgumentNullException.ThrowIfNull(key);

        _baseStream = baseStream;
        _key = key;

        if (!_baseStream.CanSeek || !_baseStream.CanRead)
            throw new ArgumentException("Base stream must be readable and seekable.");

        long fileLen = _baseStream.Length;
        if (fileLen < 8)
        {
            throw new CryptographicException("Invalid encrypted stream length.");
        }

        _baseStream.Seek(0, SeekOrigin.Begin);
        var prefix = new byte[8];
        ReadExactlyFromBase(prefix, 0, 8);

        if (CryptographicOperations.FixedTimeEquals(prefix, CryptoService.StreamV2Magic))
        {
            if (fileLen < CryptoService.StreamV2HeaderLength + CryptoService.StreamV2TagLength)
            {
                throw new CryptographicException("Invalid SPKSTR02 encrypted stream length.");
            }

            _isV2 = true;
            _v2Header = new byte[CryptoService.StreamV2HeaderLength];
            Buffer.BlockCopy(prefix, 0, _v2Header, 0, 8);
            ReadExactlyFromBase(_v2Header, 8, CryptoService.StreamV2HeaderLength - 8);
            _v2ChunkSize = CryptoService.ParseStreamV2Header(_v2Header);

            long payloadLen = fileLen - CryptoService.StreamV2HeaderLength;
            long frameSize = _v2ChunkSize + CryptoService.StreamV2TagLength;
            long fullChunks = (payloadLen - CryptoService.StreamV2TagLength) / frameSize;
            long finalFrameLen = payloadLen - (fullChunks * frameSize);
            if (finalFrameLen < CryptoService.StreamV2TagLength || finalFrameLen > frameSize)
            {
                throw new CryptographicException("Corrupted SPKSTR02 encrypted stream framing.");
            }

            _v2TotalChunks = fullChunks + 1;
            _length = (fullChunks * _v2ChunkSize) + (finalFrameLen - CryptoService.StreamV2TagLength);
            _v2FrameBuf = new byte[(int)frameSize];
            _v2PlainChunkBuf = new byte[_v2ChunkSize];
            _v2AesGcm = new AesGcm(_key, CryptoService.StreamV2TagLength);

            try
            {
                // Fail closed on open by authenticating the final chunk + header/chunk-count binding
                LoadV2Chunk(_v2TotalChunks - 1);
            }
            catch
            {
                _v2AesGcm.Dispose();
                throw;
            }
            _position = 0;
            return;
        }

        // Legacy v1 AES-256-CBC stream structure: 16 bytes IV + N blocks of ciphertext (last block PKCS7 padded)
        if (fileLen < 32 || fileLen % 16 != 0)
        {
            throw new CryptographicException("Invalid AES-CBC encrypted stream length.");
        }

        _baseStream.Seek(-32, SeekOrigin.End);
        var lastTwoBlocks = new byte[32];
        ReadExactlyFromBase(lastTwoBlocks, 0, 32);

        var ivForLastBlock = new byte[16];
        Buffer.BlockCopy(lastTwoBlocks, 0, ivForLastBlock, 0, 16);

        var lastCipherBlock = new byte[16];
        Buffer.BlockCopy(lastTwoBlocks, 16, lastCipherBlock, 0, 16);

        using var aes = Aes.Create();
        aes.Key = _key;
        aes.IV = ivForLastBlock;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;

        using var decryptor = aes.CreateDecryptor();
        var plainBlock = decryptor.TransformFinalBlock(lastCipherBlock, 0, 16);

        int paddingLen = plainBlock[15];
        if (paddingLen < 1 || paddingLen > 16)
        {
            throw new CryptographicException("Invalid PKCS7 padding length in encrypted stream.");
        }
        for (int i = 16 - paddingLen; i < 16; i++)
        {
            if (plainBlock[i] != paddingLen)
            {
                throw new CryptographicException("Invalid PKCS7 padding bytes in encrypted stream.");
            }
        }

        _length = fileLen - 16 - paddingLen;
        Seek(0, SeekOrigin.Begin);
    }

    private void ReadExactlyFromBase(byte[] buffer, int offset, int count)
    {
        try
        {
            _baseStream.ReadExactly(buffer, offset, count);
        }
        catch (EndOfStreamException ex)
        {
            throw new CryptographicException("Unexpected end of encrypted stream.", ex);
        }
    }

    private static async Task ReadExactlyFromBaseAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException ex)
        {
            throw new CryptographicException("Unexpected end of encrypted stream.", ex);
        }
    }

    private int GetV2FrameLength(long chunkIndex)
    {
        if (chunkIndex < _v2TotalChunks - 1)
        {
            return _v2ChunkSize + CryptoService.StreamV2TagLength;
        }
        long finalPlainLen = _length - (chunkIndex * _v2ChunkSize);
        return (int)finalPlainLen + CryptoService.StreamV2TagLength;
    }

    private void ComputeV2ChunkSpan(long chunkIndex, out long offset, out int frameLen, out int plainLen)
    {
        long frameSize = _v2ChunkSize + CryptoService.StreamV2TagLength;
        offset = CryptoService.StreamV2HeaderLength + (chunkIndex * frameSize);
        frameLen = GetV2FrameLength(chunkIndex);
        plainLen = frameLen - CryptoService.StreamV2TagLength;
    }

    private void LoadV2Chunk(long chunkIndex)
    {
        if (_v2LoadedChunkIndex == chunkIndex) return;

        ComputeV2ChunkSpan(chunkIndex, out long offset, out int frameLen, out int plainLen);
        _baseStream.Seek(offset, SeekOrigin.Begin);
        ReadExactlyFromBase(_v2FrameBuf!, 0, frameLen);
        DecryptV2Frame(chunkIndex, plainLen);
    }

    private async Task LoadV2ChunkAsync(long chunkIndex, CancellationToken cancellationToken)
    {
        if (_v2LoadedChunkIndex == chunkIndex) return;

        ComputeV2ChunkSpan(chunkIndex, out long offset, out int frameLen, out int plainLen);
        _baseStream.Seek(offset, SeekOrigin.Begin);
        await ReadExactlyFromBaseAsync(_baseStream, _v2FrameBuf.AsMemory(0, frameLen), cancellationToken).ConfigureAwait(false);
        DecryptV2Frame(chunkIndex, plainLen);
    }

    private void DecryptV2Frame(long chunkIndex, int plainLen)
    {
        bool isFinal = chunkIndex == _v2TotalChunks - 1;
        Span<byte> nonce = stackalloc byte[CryptoService.StreamV2NonceLength];
        Span<byte> aad = stackalloc byte[CryptoService.StreamV2HeaderLength + 8 + 1];

        CryptoService.DeriveChunkNonce(_v2Header.AsSpan(CryptoService.StreamV2NonceOffset, CryptoService.StreamV2NonceLength), chunkIndex, nonce);
        CryptoService.BuildStreamChunkAad(_v2Header, chunkIndex, isFinal, aad);

        _v2AesGcm!.Decrypt(
            nonce,
            _v2FrameBuf.AsSpan(0, plainLen),
            _v2FrameBuf.AsSpan(plainLen, CryptoService.StreamV2TagLength),
            _v2PlainChunkBuf.AsSpan(0, plainLen),
            aad);

        _v2LoadedChunkIndex = chunkIndex;
        _v2LoadedChunkPlainLen = plainLen;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SeekableAesStream));
        if (_position >= _length || count == 0) return 0;

        if (_isV2)
        {
            int totalCopied = 0;
            while (totalCopied < count && _position < _length)
            {
                long chunkIndex = _position / _v2ChunkSize;
                int chunkOffset = (int)(_position % _v2ChunkSize);
                LoadV2Chunk(chunkIndex);

                int available = _v2LoadedChunkPlainLen - chunkOffset;
                int toCopy = Math.Min(count - totalCopied, available);
                Buffer.BlockCopy(_v2PlainChunkBuf!, chunkOffset, buffer, offset + totalCopied, toCopy);
                _position += toCopy;
                totalCopied += toCopy;
            }
            return totalCopied;
        }

        if (_cryptoStream == null)
            ResetCryptoStream();

        long remaining = _length - _position;
        int toRead = count < remaining ? count : (int)remaining;

        int bytesRead = _cryptoStream!.Read(buffer, offset, toRead);
        _position += bytesRead;
        return bytesRead;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SeekableAesStream));
        cancellationToken.ThrowIfCancellationRequested();

        if (_position >= _length || buffer.Length == 0) return 0;

        if (_isV2)
        {
            int totalCopied = 0;
            while (totalCopied < buffer.Length && _position < _length)
            {
                long chunkIndex = _position / _v2ChunkSize;
                int chunkOffset = (int)(_position % _v2ChunkSize);
                await LoadV2ChunkAsync(chunkIndex, cancellationToken).ConfigureAwait(false);

                int available = _v2LoadedChunkPlainLen - chunkOffset;
                int toCopy = Math.Min(buffer.Length - totalCopied, available);
                _v2PlainChunkBuf.AsSpan(chunkOffset, toCopy).CopyTo(buffer.Slice(totalCopied, toCopy).Span);
                _position += toCopy;
                totalCopied += toCopy;
            }
            return totalCopied;
        }

        if (_cryptoStream == null)
            ResetCryptoStream();

        long remaining = _length - _position;
        int toRead = buffer.Length < remaining ? buffer.Length : (int)remaining;

        int bytesRead = await _cryptoStream!.ReadAsync(buffer.Slice(0, toRead), cancellationToken).ConfigureAwait(false);
        _position += bytesRead;
        return bytesRead;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SeekableAesStream));

        long targetPosition = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentException("Invalid seek origin")
        };

        targetPosition = Math.Clamp(targetPosition, 0, _length);

        if (_isV2)
        {
            _position = targetPosition;
            return _position;
        }

        if (targetPosition == _position && _cryptoStream != null)
            return _position;

        _position = targetPosition;
        ResetCryptoStream();
        return _position;
    }

    private void ResetCryptoStream()
    {
        if (_isV2) return;

        _cryptoStream?.Dispose();
        _decryptor?.Dispose();

        long blockIndex = _position / 16;
        int blockOffset = (int)(_position % 16);

        long ivPosition = blockIndex == 0 ? 0 : 16 + (blockIndex - 1) * 16;
        _baseStream.Seek(ivPosition, SeekOrigin.Begin);

        var iv = new byte[16];
        ReadExactlyFromBase(iv, 0, 16);

        using var aes = Aes.Create();
        aes.Key = _key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;

        _decryptor = aes.CreateDecryptor();
        _cryptoStream = new CryptoStream(_baseStream, _decryptor, CryptoStreamMode.Read, leaveOpen: true);

        if (blockOffset > 0)
        {
            var discard = new byte[blockOffset];
            int discarded = 0;
            while (discarded < blockOffset)
            {
                int r = _cryptoStream.Read(discard, discarded, blockOffset - discarded);
                if (r == 0) break;
                discarded += r;
            }
        }
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _v2AesGcm?.Dispose();
                _cryptoStream?.Dispose();
                _decryptor?.Dispose();
                _baseStream.Dispose();
                if (_v2PlainChunkBuf != null) CryptographicOperations.ZeroMemory(_v2PlainChunkBuf);
            }
            _disposed = true;
        }
        base.Dispose(disposing);
    }
}
