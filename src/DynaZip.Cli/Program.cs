using System.Reflection;

namespace DynaZip.Cli;

internal static class Program
{
    private static int Main(string[] args)
    {
        string command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        switch (command)
        {
            case "--version":
            case "version":
                Console.WriteLine($"dynazip {GetVersion()}");
                return 0;
            case "help":
            case "--help":
            case "-h":
                PrintHelp();
                return 0;
            default:
                Console.Error.WriteLine($"Unknown command \"{args[0]}\". Run \"dynazip help\".");
                return 2;
        }
    }

    private static string GetVersion() =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "0.0.0";

    private static void PrintHelp()
    {
        Console.WriteLine("""
            DynaZip command line

            Usage:
              dynazip version        Show the version
              dynazip help           Show this help

            Coming in Phase 1: add, extract, list, test.
            """);
    }
}
