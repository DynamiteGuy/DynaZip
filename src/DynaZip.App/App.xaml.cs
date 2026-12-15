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
        if (int.TryParse(Environment.GetEnvironmentVariable("DYNAZIP_XAMLCHECK"), out int child))
        {
            // Diagnostic run: load one part of the window's XAML and report.
            CrashLog.Write("XAML check result: " + XamlCheck.Explain("MainWindow.xaml", child), null);
            Exit();
            return;
        }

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

/// <summary>
/// Explains a XAML load failure. Compiled XAML errors only say "XAML parsing failed", so this
/// loads a copy of the page through XamlReader (without x:Bind and event handlers), whose
/// errors give the line and the reason.
/// </summary>
internal static partial class XamlCheck
{
    [System.Text.RegularExpressions.GeneratedRegex("\\s[A-Za-z.]+=\"\\{x:Bind[^\"]*\"")]
    private static partial System.Text.RegularExpressions.Regex BindAttribute();

    [System.Text.RegularExpressions.GeneratedRegex("\\s(Click|DragOver|Drop|DragLeave|Invoked|ItemClicked|DragItemsStarting|DragItemsCompleted|SelectionChanged|DoubleTapped|KeyDown)=\"[^\"]*\"")]
    private static partial System.Text.RegularExpressions.Regex EventAttribute();

    public static string Explain(string file, int? onlyChild = null)
    {
        string path = System.IO.Path.Combine(AppContext.BaseDirectory, "Diagnostics", file);
        if (!File.Exists(path)) return "no copy of " + file;
        string xaml = File.ReadAllText(path);
        xaml = BindAttribute().Replace(xaml, string.Empty);
        xaml = EventAttribute().Replace(xaml, string.Empty);
        xaml = xaml.Replace(" x:DataType=\"vm:EntryItem\"", string.Empty, StringComparison.Ordinal);
        xaml = System.Text.RegularExpressions.Regex.Replace(xaml, "<Window.SystemBackdrop>.*?</Window.SystemBackdrop>", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline);
        xaml = System.Text.RegularExpressions.Regex.Replace(xaml, "<Window\\b[^>]*>", "<UserControl xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:vm=\"using:DynaZip.App.Logic.ViewModels\">");
        xaml = xaml.Replace("</Window>", "</UserControl>", StringComparison.Ordinal);
        xaml = xaml.Replace("<?xml version=\"1.0\" encoding=\"utf-8\"?>", string.Empty, StringComparison.Ordinal);
        if (onlyChild is { } keep)
        {
            var doc = System.Xml.Linq.XDocument.Parse(xaml);
            var grid = doc.Root!.Elements().First(e => e.Name.LocalName == "Grid");
            var children = grid.Elements().ToList();
            if (keep >= children.Count) return "no child " + keep;
            for (int i = 0; i < children.Count; i++)
            {
                if (i != keep && children[i].Name.LocalName.StartsWith("Grid.", StringComparison.Ordinal) && children[i].Name.LocalName != "Grid.RowDefinitions") children[i].Remove();
                else if (i != keep && !children[i].Name.LocalName.StartsWith("Grid.", StringComparison.Ordinal)) children[i].Remove();
            }

            xaml = doc.ToString();
            CrashLog.Write($"XAML check child {keep}: {children[keep].Name.LocalName} {children[keep].Attribute("Grid.Row")?.Value}", null);
        }

        try
        {
            Microsoft.UI.Xaml.Markup.XamlReader.Load(xaml);
            return "loads fine through XamlReader";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ex.Message;
        }
    }
}
