using Microsoft.UI.Xaml;

namespace DynaZip.App;

/// <summary>Main archive window.</summary>
public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 640));
    }
}
