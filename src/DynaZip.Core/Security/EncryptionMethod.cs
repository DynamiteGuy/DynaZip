namespace DynaZip.Core.Security;

/// <summary>Encryption applied to new archive entries.</summary>
public enum EncryptionMethod
{
    None,

    /// <summary>AES with a 128-bit key (WinZip AE-2 format for ZIP).</summary>
    Aes128,

    /// <summary>AES with a 192-bit key (WinZip AE-2 format for ZIP).</summary>
    Aes192,

    /// <summary>AES with a 256-bit key (WinZip AE-2 format for ZIP). The recommended choice.</summary>
    Aes256,
}
