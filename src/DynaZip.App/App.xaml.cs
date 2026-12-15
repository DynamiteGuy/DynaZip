using System.Globalization;
using DynaZip.App.Logic.Services;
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

        // Explorer menu verbs and double-clicked archives arrive on the command line; a packaged
        // file association can also arrive as a file activation.
        var request = LaunchRequest.Parse(Environment.GetCommandLineArgs().Skip(1).ToList());
        if (request.Action == LaunchAction.None) request = FromFileActivation();
        if (request.Action != LaunchAction.None)
        {
            await _window.ViewModel.RunAsync(request);
        }
    }

    private static LaunchRequest FromFileActivation()
    {
        try
        {
            var activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activation.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.File &&
                activation.Data is Windows.ApplicationModel.Activation.IFileActivatedEventArgs files)
            {
                return LaunchRequest.Parse((string[])["open", .. files.Files.Select(f => f.Path)]);
            }
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Not available when running unpackaged; the command line is all there is.
        }

        return LaunchRequest.None;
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

