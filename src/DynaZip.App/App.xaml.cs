using System.Globalization;
using Microsoft.UI.Xaml;

namespace DynaZip.App;

/// <summary>Application entry point.</summary>
public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => CrashLog.Write("Unhandled UI exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("Unhandled exception", e.ExceptionObject as Exception);

        // XAML parse errors carry no detail in the exception; these say which resource or binding failed.
        DebugSettings.XamlResourceReferenceFailed += (_, e) => CrashLog.Write("XAML resource not found: " + e.Message, null);
        DebugSettings.BindingFailed += (_, e) => CrashLog.Write("Binding failed: " + e.Message, null);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {

        try
        {
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception ex)
        {
            CrashLog.Write("Startup failed", ex);
            throw;
        }

        // "DynaZip.exe archive.zip" opens the archive (used by file associations from Phase 4).
        string? archive = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(File.Exists);
        if (archive is not null)
        {
            await _window.ViewModel.OpenArchiveAsync(archive);
        }
    }
}

/// <summary>Writes crashes to %LOCALAPPDATA%\DynaZip\crash.log so they can be reported.</summary>
internal static class CrashLog
{
    public static string PathName { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynaZip", "crash.log");

    public static void Write(string what, Exception? exception)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathName)!);
            File.AppendAllText(PathName, string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.Now:O} {what}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}"));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

