using System.Text;
using DynaZip.Core.Security;

namespace DynaZip.Formats.Zip.Crypto;

/// <summary>
/// Decrypts entries protected with the original PKWARE "traditional" encryption (APPNOTE 6.1),
/// often called ZipCrypto. It is weak and DynaZip only reads it, never writes it.
/// </summary>
internal sealed class ZipCryptoReadStream : Stream
{
    public const int HeaderLength = 12;

    private static readonly uint[] CrcTable = BuildTable();

    private readonly Stream _inner;
    private uint _key0, _key1, _key2;

    private ZipCryptoReadStream(Stream inner, uint k0, uint k1, uint k2)
    {
        _inner = inner;
        _key0 = k0;
        _key1 = k1;
        _key2 = k2;
    }

    /// <summary>
    /// Reads and checks the 12-byte encryption header, then returns a stream of the decrypted data.
    /// <paramref name="checkByte"/> is the high byte of the CRC, or of the DOS time when the entry uses a data descriptor.
    /// </summary>
    public static Stream Open(Stream inner, string password, byte checkByte, string entryName)
    {
        Span<byte> header = stackalloc byte[HeaderLength];
        inner.ReadExactly(header);

        Span<byte> plain = stackalloc byte[HeaderLength];

        // Older tools encoded passwords in the OEM code page; newer ones sometimes use UTF-8.
        foreach (byte[] candidate in PasswordCandidates(password))
        {
            var keys = new ZipCryptoReadStream(Stream.Null, 0x12345678, 0x23456789, 0x34567890);
            foreach (byte b in candidate) keys.UpdateKeys(b);

            header.CopyTo(plain);
            keys.Decrypt(plain);
            if (plain[HeaderLength - 1] == checkByte)
            {
                return new ZipCryptoReadStream(inner, keys._key0, keys._key1, keys._key2);
            }
        }

        throw new ArchivePasswordException(entryName, PasswordProblem.Incorrect);
    }

    private static IEnumerable<byte[]> PasswordCandidates(string password)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(password);
        byte[]? oem = null;
        try
        {
            oem = Encoding.GetEncoding(437, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetBytes(password);
        }
        catch (EncoderFallbackException)
        {
        }

        if (oem is not null) yield return oem;
        if (oem is null || !oem.AsSpan().SequenceEqual(utf8)) yield return utf8;
    }

    private void Decrypt(Span<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            uint temp = (_key2 | 2) & 0xFFFF;
            byte plain = (byte)(data[i] ^ (byte)((temp * (temp ^ 1)) >> 8));
            UpdateKeys(plain);
            data[i] = plain;
        }
    }

    private void UpdateKeys(byte value)
    {
        _key0 = Crc(_key0, value);
        _key1 = unchecked(((_key1 + (_key0 & 0xFF)) * 134775813) + 1);
        _key2 = Crc(_key2, (byte)(_key1 >> 24));
    }

    private static uint Crc(uint crc, byte value) => CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        return table;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int read = _inner.Read(buffer);
        Decrypt(buffer[..read]);
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
