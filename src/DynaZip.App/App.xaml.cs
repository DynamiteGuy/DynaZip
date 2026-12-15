using Microsoft.UI.Xaml;

namespace DynaZip.App;

/// <summary>Application entry point.</summary>
public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();

        // "DynaZip.exe archive.zip" opens the archive (used by file associations from Phase 4).
        string? archive = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(File.Exists);
        if (archive is not null)
        {
            await _window.ViewModel.OpenArchiveAsync(archive);
        }
    }
}
