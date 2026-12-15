using System.Security.Cryptography;
using System.Text;

namespace DynaZip.Formats.Zip.Crypto;

/// <summary>
/// Key handling for WinZip AES encryption (AE-1 and AE-2), from WinZip's published specification:
/// PBKDF2 with HMAC-SHA1 and 1000 iterations derives the AES key, the HMAC key and a 2-byte
/// password verifier from the password and a random salt.
/// </summary>
internal static class WinZipAes
{
    public const int Iterations = 1000;
    public const int VerifierLength = 2;
    public const int AuthCodeLength = 10;
    public const ushort VendorAe1 = 1;
    public const ushort VendorAe2 = 2;
    public const ushort VendorId = 0x4541; // "AE", little-endian
    public const int ExtraDataLength = 7;

    public static int KeyLength(byte strength) => strength switch
    {
        1 => 16,
        2 => 24,
        3 => 32,
        _ => throw new NotSupportedException($"Unknown AES strength code {strength}."),
    };

    public static int SaltLength(byte strength) => KeyLength(strength) / 2;

    /// <summary>Bytes the encryption adds to an entry's data: salt, verifier and authentication code.</summary>
    public static int Overhead(byte strength) => SaltLength(strength) + VerifierLength + AuthCodeLength;

    /// <summary>Password bytes DynaZip writes with: UTF-8, which reads the same on every system.</summary>
    public static byte[] PasswordBytes(string password) => Encoding.UTF8.GetBytes(password);

    /// <summary>
    /// Encodings to try when reading. The spec does not fix one, and tools differ for non-ASCII
    /// passwords: some use UTF-8, others the Windows OEM or ANSI code page. ASCII passwords are
    /// the same in all of them. A wrong guess fails the 2-byte verifier (or, rarely, the HMAC).
    /// </summary>
    public static IEnumerable<(string Name, byte[] Bytes)> PasswordCandidates(string password)
    {
        var seen = new List<byte[]>();
        foreach (var (name, encoding) in CandidateEncodings())
        {
            byte[] bytes;
            try
            {
                bytes = encoding.GetBytes(password);
            }
            catch (EncoderFallbackException)
            {
                continue;
            }

            if (seen.Any(b => b.AsSpan().SequenceEqual(bytes))) continue;
            seen.Add(bytes);
            yield return (name, bytes);
        }
    }

    private static IEnumerable<(string Name, Encoding Encoding)> CandidateEncodings()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        yield return ("UTF-8", Encoding.UTF8);
        var text = System.Globalization.CultureInfo.CurrentCulture.TextInfo;
        foreach (int codePage in new[] { text.ANSICodePage, text.OEMCodePage, 1252, 437 }.Distinct())
        {
            Encoding? encoding = null;
            try
            {
                encoding = Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
            }

            if (encoding is not null) yield return ($"code page {codePage}", encoding);
        }
    }

    public static (byte[] AesKey, byte[] MacKey, byte[] Verifier) DeriveKeys(string password, ReadOnlySpan<byte> salt, byte strength) =>
        DeriveKeys(PasswordBytes(password), salt, strength);

    public static (byte[] AesKey, byte[] MacKey, byte[] Verifier) DeriveKeys(byte[] password, ReadOnlySpan<byte> salt, byte strength)
    {
        int keyLength = KeyLength(strength);
        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA1, 2 * keyLength + VerifierLength);
        return (derived[..keyLength], derived[keyLength..(2 * keyLength)], derived[(2 * keyLength)..]);
    }
}

/// <summary>
/// AES in counter mode as WinZip AES uses it: a 16-byte little-endian counter that starts at 1.
/// Encryption and decryption are the same operation.
/// </summary>
internal sealed class AesCtrTransform : IDisposable
{
    private const int BlockSize = 16;
    private const int BatchBlocks = 256;

    private readonly Aes _aes;
    private readonly byte[] _counter = new byte[BlockSize];
    private readonly byte[] _counterBatch = new byte[BlockSize * BatchBlocks];
    private readonly byte[] _keystream = new byte[BlockSize * BatchBlocks];
    private int _keystreamPosition;
    private int _keystreamLength;

    public AesCtrTransform(byte[] key)
    {
        _aes = Aes.Create();
        _aes.Key = key;
        _counter[0] = 0; // incremented to 1 before the first block
    }

    public void Transform(Span<byte> data)
    {
        int i = 0;
        while (i < data.Length)
        {
            if (_keystreamPosition == _keystreamLength) Refill();
            int n = Math.Min(data.Length - i, _keystreamLength - _keystreamPosition);
            var target = data.Slice(i, n);
            var key = _keystream.AsSpan(_keystreamPosition, n);
            for (int j = 0; j < n; j++) target[j] ^= key[j];
            _keystreamPosition += n;
            i += n;
        }
    }

    private void Refill()
    {
        for (int b = 0; b < BatchBlocks; b++)
        {
            for (int k = 0; k < BlockSize; k++)
            {
                if (++_counter[k] != 0) break;
            }

            _counter.CopyTo(_counterBatch, b * BlockSize);
        }

        _aes.EncryptEcb(_counterBatch, _keystream, PaddingMode.None);
        _keystreamPosition = 0;
        _keystreamLength = _keystream.Length;
    }

    public void Dispose() => _aes.Dispose();
}
