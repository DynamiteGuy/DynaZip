using System.Buffers;
using System.Security.Cryptography;

namespace DynaZip.Formats.Zip.Crypto;

/// <summary>
/// Encrypts entry data in WinZip AES format: writes a random salt and the password verifier,
/// then AES-CTR ciphertext, then (on dispose) the 10-byte HMAC-SHA1 authentication code.
/// Does not close the stream it writes to.
/// </summary>
internal sealed class WinZipAesWriteStream : Stream
{
    private readonly Stream _output;
    private readonly AesCtrTransform _ctr;
    private readonly IncrementalHash _hmac;
    private bool _closed;

    public WinZipAesWriteStream(Stream output, string password, byte strength)
    {
        _output = output;
        byte[] salt = RandomNumberGenerator.GetBytes(WinZipAes.SaltLength(strength));
        var (aesKey, macKey, verifier) = WinZipAes.DeriveKeys(password, salt, strength);
        _ctr = new AesCtrTransform(aesKey);
        _hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA1, macKey);
        output.Write(salt);
        output.Write(verifier);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        byte[] scratch = ArrayPool<byte>.Shared.Rent(Math.Min(buffer.Length, 1 << 17));
        try
        {
            while (!buffer.IsEmpty)
            {
                int n = Math.Min(buffer.Length, scratch.Length);
                var chunk = scratch.AsSpan(0, n);
                buffer[..n].CopyTo(chunk);
                _ctr.Transform(chunk);
                _hmac.AppendData(chunk);
                _output.Write(chunk);
                buffer = buffer[n..];
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            _closed = true;
            Span<byte> mac = stackalloc byte[20];
            _hmac.GetHashAndReset(mac);
            _output.Write(mac[..WinZipAes.AuthCodeLength]);
            _ctr.Dispose();
            _hmac.Dispose();
        }

        base.Dispose(disposing);
    }

    public override void Flush() => _output.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
