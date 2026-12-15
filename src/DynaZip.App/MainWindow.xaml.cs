using System.ComponentModel;
using DynaZip.App.Logic.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace DynaZip.App;

/// <summary>Main archive window. All behaviour lives in <see cref="MainViewModel"/>; this class wires up the controls.</summary>
public sealed partial class MainWindow : Window
{
    private List<EntryItem> _dragItems = [];
    private bool _draggingOut;

    public MainWindow()
    {
        ViewModel = new MainViewModel(new WinUiInteraction(this));
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1100, 700));
        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "DynaZip.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        Closed += (_, _) => ViewModel.Dispose();
    }

    public MainViewModel ViewModel { get; }

    /// <summary>The element dialogs attach to.</summary>
    internal XamlRoot? DialogRoot => Root.XamlRoot;

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Title)) Title = ViewModel.Title;
    }

    // ------------------------------------------------------------ browsing

    private async void EntryList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is EntryItem item)
        {
            await ViewModel.OpenItemAsync(item);
        }
    }

    private async void EntryList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Enter when EntryList.SelectedItem is EntryItem item:
                e.Handled = true;
                await ViewModel.OpenItemAsync(item);
                break;
            case Windows.System.VirtualKey.Delete when ViewModel.DeleteCommand.CanExecute(null):
                e.Handled = true;
                await ViewModel.DeleteCommand.ExecuteAsync(null);
                break;
            case Windows.System.VirtualKey.F2 when ViewModel.RenameCommand.CanExecute(null):
                e.Handled = true;
                await ViewModel.RenameCommand.ExecuteAsync(null);
                break;
        }
    }

    private void EntryList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ViewModel.UpdateSelection(EntryList.SelectedItems.OfType<EntryItem>().ToList());

    private void Breadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Item is Crumb crumb) ViewModel.NavigateTo(crumb);
    }

    private void SortHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<SortColumn>(tag, out var column))
        {
            ViewModel.SortCommand.Execute(column);
        }
    }

    // ------------------------------------------------------------ keyboard

    private async void NewAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ViewModel.NewArchiveCommand.CanExecute(null)) await ViewModel.NewArchiveCommand.ExecuteAsync(null);
    }

    private async void OpenAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ViewModel.OpenArchiveCommand.CanExecute(null)) await ViewModel.OpenArchiveCommand.ExecuteAsync(null);
    }

    private async void ExtractAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        var command = ViewModel.ExtractSelectedCommand.CanExecute(null) ? ViewModel.ExtractSelectedCommand : ViewModel.ExtractAllCommand;
        if (command.CanExecute(null)) await command.ExecuteAsync(null);
    }

    private async void TestAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ViewModel.TestCommand.CanExecute(null)) await ViewModel.TestCommand.ExecuteAsync(null);
    }

    private void UpAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        // Backspace in a text box (such as a dialog) must still delete text.
        if (args.Element is TextBox or PasswordBox or AutoSuggestBox) return;
        args.Handled = true;
        if (ViewModel.UpCommand.CanExecute(null)) ViewModel.UpCommand.Execute(null);
    }

    // ------------------------------------------------------------ drag and drop in

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (_draggingOut || ViewModel.IsBusy || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        string text = ViewModel.HasArchive
            ? (ViewModel.CurrentPath.Length == 0 ? $"Add to {ViewModel.ArchiveName}" : $"Add to {ViewModel.CurrentPath.TrimEnd('/')}")
            : "Open or make an archive";
        e.DragUIOverride.Caption = text;
        DropOverlayText.Text = text;
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void Root_DragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (_draggingOut || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        var deferral = e.GetDeferral();
        IReadOnlyList<IStorageItem> items;
        try
        {
            items = await e.DataView.GetStorageItemsAsync();
        }
        finally
        {
            deferral.Complete();
        }

        var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        await ViewModel.DropAsync(paths);
    }

    // ------------------------------------------------------------ drag and drop out

    private void EntryList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        _dragItems = e.Items.OfType<EntryItem>().ToList();
        if (_dragItems.Count == 0 || ViewModel.IsBusy)
        {
            e.Cancel = true;
            return;
        }

        _draggingOut = true;
        e.Data.RequestedOperation = DataPackageOperation.Copy;

        // Delayed rendering: nothing is extracted unless the items are actually dropped somewhere.
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, ProvideStorageItems);
    }

    private void EntryList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) => _draggingOut = false;

    private void ProvideStorageItems(DataProviderRequest request)
    {
        var deferral = request.GetDeferral();
        var items = _dragItems;
        bool queued = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                var paths = await ViewModel.PrepareDragAsync(items);
                var storage = new List<IStorageItem>(paths.Count);
                foreach (string path in paths)
                {
                    storage.Add(Directory.Exists(path)
                        ? await StorageFolder.GetFolderFromPathAsync(path)
                        : await StorageFile.GetFileFromPathAsync(path));
                }

                request.SetData(storage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                // The drop target gets nothing; the view model has already shown any extract problem.
            }
            finally
            {
                deferral.Complete();
            }
        });

        if (!queued) deferral.Complete();
    }
}
