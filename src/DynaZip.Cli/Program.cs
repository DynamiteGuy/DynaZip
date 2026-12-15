using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using DynaZip.Core.Model;
using DynaZip.Core.Operations;
using DynaZip.Core.Security;
using DynaZip.Formats.Zip;

namespace DynaZip.Cli;

internal static class Program
{
    private const int Ok = 0;
    private const int Problems = 1;
    private const int UsageError = 2;

    private static int Main(string[] args)
    {
        if (args.Length == 0) { PrintHelp(); return Ok; }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };

        string command = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToList();
        try
        {
            return command switch
            {
                "add" or "a" => Add(rest, cancel.Token),
                "extract" or "x" => Extract(rest, cancel.Token),
                "list" or "l" => List(rest),
                "test" or "t" => Test(rest, cancel.Token),
                "version" or "--version" => PrintVersion(),
                "help" or "--help" or "-h" or "/?" => PrintHelp(),
                _ => Usage($"Unknown command \"{args[0]}\"."),
            };
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return Problems;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException or ArgumentException or DynaZip.Core.Security.ArchivePasswordException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return Problems;
        }
    }

    private static int Add(List<string> args, CancellationToken token)
    {
        var level = CompressionLevel.Optimal;
        bool zip64 = false;
        string? password = TakeOption(args, "--password", "-p");
        string? encryptName = TakeOption(args, "--encrypt", "-e");
        string? splitText = TakeOption(args, "--split", "-s");
        var positional = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--level" or "-l" when i + 1 < args.Count:
                    string value = args[++i].ToLowerInvariant();
                    level = value switch
                    {
                        "store" or "0" => CompressionLevel.NoCompression,
                        "fast" or "1" => CompressionLevel.Fastest,
                        "normal" or "5" => CompressionLevel.Optimal,
                        "max" or "9" => CompressionLevel.SmallestSize,
                        _ => throw new ArgumentException($"Unknown level \"{value}\". Use store, fast, normal or max."),
                    };
                    break;
                case "--zip64":
                    zip64 = true;
                    break;
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        if (positional.Count < 2) return Usage("add needs an archive name and at least one file or folder.");

        string archive = Path.GetFullPath(positional[0]);
        if (File.Exists(archive))
        {
            return Usage($"\"{archive}\" already exists. Updating existing archives is not supported yet.");
        }

        var encryption = EncryptionMethod.None;
        if (password is not null || encryptName is not null)
        {
            encryption = (encryptName ?? "aes256").ToLowerInvariant() switch
            {
                "aes256" or "aes-256" => EncryptionMethod.Aes256,
                "aes192" or "aes-192" => EncryptionMethod.Aes192,
                "aes128" or "aes-128" => EncryptionMethod.Aes128,
                _ => throw new ArgumentException($"Unknown encryption \"{encryptName}\". Use aes256, aes192 or aes128."),
            };

            if (password is null)
            {
                if (Console.IsInputRedirected) return Usage("--encrypt needs --password when input is redirected.");
                password = ReadHidden("Password: ");
                if (ReadHidden("Repeat password: ") != password) return Usage("The passwords do not match.");
            }

            if (password.Length == 0) return Usage("The password cannot be empty.");
        }

        long? splitSize = splitText is null ? null : ParseSize(splitText);
        var writerOptions = new ZipWriterOptions { ForceZip64 = zip64, Encryption = encryption, Password = password };
        string temp = splitSize is null ? archive + ".dynazip-partial" : archive;
        var stopwatch = Stopwatch.StartNew();
        CreateResult result;
        IReadOnlyList<string> outputs;
        try
        {
            using var writer = splitSize is { } volume
                ? ZipWriter.CreateSplit(archive, volume, writerOptions)
                : ZipWriter.Create(temp, writerOptions);
            result = ArchiveCreator.Create(
                writer,
                positional.Skip(1),
                new CreateOptions { Level = level, ArchivePath = archive },
                new ConsoleProgress("Adding"),
                token);
            outputs = writer.VolumePaths ?? [archive];
        }
        catch
        {
            if (splitSize is null) File.Delete(temp);
            throw;
        }

        if (splitSize is null) File.Move(temp, archive);

        ConsoleProgress.Clear();
        long size = outputs.Sum(p => new FileInfo(p).Length);
        Console.WriteLine(outputs.Count > 1 ? $"Created {archive} in {outputs.Count} parts" : $"Created {archive}");
        Console.WriteLine($"  {result.FilesAdded:N0} files, {result.DirectoriesAdded:N0} folders, {Bytes(result.BytesRead)} -> {Bytes(size)} in {stopwatch.Elapsed.TotalSeconds:N1}s");
        if (encryption != EncryptionMethod.None) Console.WriteLine($"  Encrypted with {encryption.ToString().ToUpperInvariant().Replace("AES", "AES-", StringComparison.Ordinal)}");
        return Report(result.Issues);
    }

    private static int Extract(List<string> args, CancellationToken token)
    {
        var overwrite = OverwriteMode.Skip;
        string? password = TakeOption(args, "--password", "-p");
        var positional = new List<string>();
        foreach (string arg in args)
        {
            if (arg is "--overwrite" or "-y") overwrite = OverwriteMode.Overwrite;
            else positional.Add(arg);
        }

        if (positional.Count is < 1 or > 2) return Usage("extract needs an archive name and an optional destination folder.");

        string archive = positional[0];
        string destination = positional.Count > 1
            ? positional[1]
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(archive))!, Path.GetFileNameWithoutExtension(archive));

        using var reader = ZipReader.Open(archive);
        password ??= PromptIfEncrypted(reader);
        var result = ArchiveExtractor.Extract(reader, destination, new ExtractOptions { Overwrite = overwrite, Password = password }, new ConsoleProgress("Extracting"), token);
        ConsoleProgress.Clear();
        Console.WriteLine($"Extracted to {Path.GetFullPath(destination)}");
        Console.WriteLine($"  {result.FilesWritten:N0} files, {result.DirectoriesCreated:N0} folders, {Bytes(result.BytesWritten)}");
        return Report(result.Issues);
    }

    private static int List(List<string> args)
    {
        if (args.Count != 1) return Usage("list needs one archive name.");

        using var reader = ZipReader.Open(args[0]);
        Console.WriteLine($"{"Modified",-16}  {"Size",14}  {"Packed",14}  {"Method",-9}  Name");
        Console.WriteLine(new string('-', 78));
        long size = 0, packed = 0;
        bool anyEncrypted = false;
        foreach (var entry in reader.Entries)
        {
            string modified = entry.LastModified?.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";
            string method = entry.IsDirectory ? "" : reader.GetMethodName(entry) + (entry.IsEncrypted ? "*" : "");
            anyEncrypted |= entry.IsEncrypted;
            Console.WriteLine($"{modified,-16}  {(entry.IsDirectory ? "" : entry.UncompressedSize.ToString("N0", CultureInfo.CurrentCulture)),14}  {(entry.IsDirectory ? "" : entry.CompressedSize.ToString("N0", CultureInfo.CurrentCulture)),14}  {method,-9}  {entry.Name}");
            size += entry.UncompressedSize;
            packed += entry.CompressedSize;
        }

        Console.WriteLine(new string('-', 78));
        Console.WriteLine($"{reader.Entries.Count:N0} entries, {Bytes(size)} unpacked, {Bytes(packed)} packed");
        if (anyEncrypted)
        {
            var kinds = reader.Entries.Select(reader.GetEncryptionName).Where(k => k.Length > 0).Distinct();
            Console.WriteLine($"* encrypted ({string.Join(", ", kinds)})");
        }

        if (reader.Comment.Length > 0) Console.WriteLine($"Comment: {reader.Comment}");
        return Ok;
    }

    private static int Test(List<string> args, CancellationToken token)
    {
        string? password = TakeOption(args, "--password", "-p");
        if (args.Count != 1) return Usage("test needs one archive name.");

        using var reader = ZipReader.Open(args[0]);
        password ??= PromptIfEncrypted(reader);
        var result = ArchiveTester.Test(reader, password, new ConsoleProgress("Testing"), token);
        ConsoleProgress.Clear();
        Console.WriteLine(result.Succeeded
            ? $"OK: {result.EntriesTested:N0} files tested, no errors."
            : $"{result.Issues.Count:N0} of {result.EntriesTested:N0} files have problems.");
        return Report(result.Issues);
    }

    /// <summary>Parses sizes such as 700m, 4g, 100mb or a plain byte count. Units are binary (1k = 1024).</summary>
    private static long ParseSize(string text)
    {
        string t = text.Trim().ToLowerInvariant().TrimEnd('b');
        long multiplier = 1;
        if (t.EndsWith('k')) { multiplier = 1L << 10; t = t[..^1]; }
        else if (t.EndsWith('m')) { multiplier = 1L << 20; t = t[..^1]; }
        else if (t.EndsWith('g')) { multiplier = 1L << 30; t = t[..^1]; }

        if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value <= 0)
        {
            throw new ArgumentException($"Cannot read the size \"{text}\". Try 100m, 700m or 4g.");
        }

        return (long)(value * multiplier);
    }

    /// <summary>Removes "--name value" from the list and returns the value, or null.</summary>
    private static string? TakeOption(List<string> args, string name, string shortName)
    {
        int i = args.FindIndex(a => a == name || a == shortName);
        if (i < 0) return null;
        if (i + 1 >= args.Count) throw new ArgumentException($"{name} needs a value.");
        string value = args[i + 1];
        args.RemoveRange(i, 2);
        return value;
    }

    private static string? PromptIfEncrypted(ZipReader reader)
    {
        if (!reader.Entries.Any(e => e.IsEncrypted) || Console.IsInputRedirected) return null;
        return ReadHidden("Password: ");
    }

    private static string ReadHidden(string prompt)
    {
        Console.Error.Write(prompt);
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; continue; }
            if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }

        Console.Error.WriteLine();
        return text.ToString();
    }

    private static int Report(IReadOnlyList<OperationIssue> issues)
    {
        foreach (var issue in issues) Console.Error.WriteLine($"  ! {issue.Name}: {issue.Message}");
        return issues.Count == 0 ? Ok : Problems;
    }

    private static int Usage(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine("Run \"dynazip help\" for usage.");
        return UsageError;
    }

    private static int PrintVersion()
    {
        string version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        Console.WriteLine($"dynazip {version.Split('+')[0]}");
        return Ok;
    }

    private static int PrintHelp()
    {
        Console.WriteLine("""
            DynaZip command line

            Usage:
              dynazip add <archive.zip> <file|folder>... [--level store|fast|normal|max]
                          [--password <pw>] [--encrypt aes256|aes192|aes128] [--split <size>]
              dynazip extract <archive.zip> [destination] [--overwrite] [--password <pw>]
              dynazip list <archive.zip>
              dynazip test <archive.zip> [--password <pw>]
              dynazip version

            Short forms: a, x, l, t.
            Extract skips files that already exist unless --overwrite is given.
            --encrypt without --password asks for the password. Encryption defaults to AES-256.
            --split makes name.z01, name.z02, ... name.zip parts; sizes like 100m, 700m, 4g (min 64k).
            Split sets are opened through their .zip file.
            Exit codes: 0 success, 1 some files had problems, 2 usage error.
            """);
        return Ok;
    }

    private static string Bytes(long value) => value switch
    {
        < 1024 => $"{value} B",
        < 1024 * 1024 => $"{value / 1024.0:N1} KB",
        < 1024L * 1024 * 1024 => $"{value / 1024.0 / 1024:N1} MB",
        _ => $"{value / 1024.0 / 1024 / 1024:N2} GB",
    };

    /// <summary>Writes a one-line percentage to stderr when it is a console, at most 10 times a second.</summary>
    private sealed class ConsoleProgress(string verb) : IProgress<OperationProgress>
    {
        private long _lastTick;

        public void Report(OperationProgress value)
        {
            if (Console.IsErrorRedirected) return;
            long now = Environment.TickCount64;
            if (now - _lastTick < 100) return;
            _lastTick = now;
            string percent = value.Fraction is { } f ? $"{f * 100,3:N0}%" : "   ";
            string name = value.CurrentEntry ?? "";
            if (name.Length > 50) name = "..." + name[^47..];
            Console.Error.Write($"\r{verb} {percent} {name}".PadRight(Math.Max(1, Console.WindowWidth - 1))[..Math.Max(1, Console.WindowWidth - 1)]);
        }

        public static void Clear()
        {
            if (!Console.IsErrorRedirected) Console.Error.Write("\r" + new string(' ', Math.Max(1, Console.WindowWidth - 1)) + "\r");
        }
    }
}
