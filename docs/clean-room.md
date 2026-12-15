# Clean-room rules

DynaZip is original software. These rules keep it that way.

## Allowed sources

- PKWARE `APPNOTE.TXT` (the ZIP file format specification).
- WinZip's public AES encryption specification (AE-1 / AE-2).
- RFC 1951 (Deflate), RFC 2898 / 8018 (PBKDF2), FIPS-197 (AES), RFC 2104 (HMAC).
- Microsoft documentation for Windows, WinUI 3 and Explorer extensions.
- Open-source archivers such as PeaZip and NanaZip, **for ideas only** (UX, how Explorer integration is wired). No code is copied from them, because their GPL/LGPL terms would apply to ours.

## Not allowed

- Decompiling, disassembling or otherwise reverse engineering WinZip or any other commercial archiver.
- Copying WinZip's name, logo, icons, artwork, dialog layouts or wording.
- Using the word "WinZip" anywhere in the product.
- Creating RAR archives (the unRAR license allows extraction only).

## Third-party code

Only MIT, BSD, Apache 2.0 or similarly permissive packages ship in the app. Each new dependency is added to `THIRD-PARTY-NOTICES.md` in the same pull request.
