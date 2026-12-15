using System.Security.Cryptography;
using DynaZip.Core.Security;

namespace DynaZip.Formats.Zip.Crypto;

/// <summary>
/// Decrypts a WinZip AES entry. Checks the password verifier up front, authenticates the
/// ciphertext with HMAC-SHA1 as it is read, and compares the 10-byte authentication code at the end.
/// </summary>
internal sealed class WinZipAesReadStream : Stream
{
    private readonly Stream _inner;
    private readonly string _entryName;
    private readonly AesCtrTransform _ctr = null!;
    private readonly IncrementalHash _hmac = null!;
    private long _remaining;
    private bool _authenticated;

    public WinZipAesReadStream(Stream inner, long totalLength, byte strength, string password, string entryName)
    {
        _inner = inner;
        _entryName = entryName;

        int saltLength = WinZipAes.SaltLength(strength);
        _remaining = totalLength - WinZipAes.Overhead(strength);
        if (_remaining < 0) throw new InvalidDataException($"\"{entryName}\" is too short to be AES-encrypted.");

        Span<byte> header = stackalloc byte[saltLength + WinZipAes.VerifierLength];
        inner.ReadExactly(header);
        byte[] salt = header[..saltLength].ToArray();
        byte[] stored = header[saltLength..].ToArray();
        foreach (var (encodingName, bytes) in WinZipAes.PasswordCandidates(password))
        {
            var (aesKey, macKey, verifier) = WinZipAes.DeriveKeys(bytes, salt, strength);
            if (CryptographicOperations.FixedTimeEquals(verifier, stored))
            {
                _ctr = new AesCtrTransform(aesKey);
                _hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA1, macKey);
                PasswordEncoding = encodingName;
                return;
            }
        }

        throw new ArchivePasswordException(entryName, PasswordProblem.Incorrect);
    }

    /// <summary>Which password encoding matched, for diagnostics.</summary>
    public string PasswordEncoding { get; } = string.Empty;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        if (_remaining == 0)
        {
            Authenticate();
            return 0;
        }

        if (buffer.Length > _remaining) buffer = buffer[..(int)_remaining];
        int read = _inner.Read(buffer);
        if (read == 0) throw new InvalidDataException($"\"{_entryName}\" ends before its encrypted data does.");

        var chunk = buffer[..read];
        _hmac.AppendData(chunk);
        _ctr.Transform(chunk);
        _remaining -= read;
        return read;
    }

    private void Authenticate()
    {
        if (_authenticated) return;
        _authenticated = true;

        Span<byte> stored = stackalloc byte[WinZipAes.AuthCodeLength];
        _inner.ReadExactly(stored);
        Span<byte> computed = stackalloc byte[20];
        _hmac.GetHashAndReset(computed);
        if (!CryptographicOperations.FixedTimeEquals(stored, computed[..WinZipAes.AuthCodeLength]))
        {
            throw new InvalidDataException($"\"{_entryName}\" failed AES authentication: the data is damaged or was altered.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _ctr.Dispose();
            _hmac.Dispose();
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
