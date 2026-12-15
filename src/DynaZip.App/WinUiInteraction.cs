using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using DynaZip.App.Logic.Services;
using DynaZip.Core.Operations;
using DynaZip.Core.Security;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace DynaZip.App;

/// <summary>Pickers, dialogs and the shell for <see cref="Logic.ViewModels.MainViewModel"/>.</summary>
internal sealed partial class WinUiInteraction(MainWindow window) : IUserInteraction
{
    private static readonly (string Label, CompressionLevel Level)[] Levels =
    [
        ("Normal (recommended)", CompressionLevel.Optimal),
        ("Maximum (slower, smaller)", CompressionLevel.SmallestSize),
        ("Fast (bigger, quicker)", CompressionLevel.Fastest),
        ("None (store only)", CompressionLevel.NoCompression),
    ];

    private static readonly (string Label, EncryptionMethod Method)[] Encryptions =
    [
        ("No password", EncryptionMethod.None),
        ("AES-256 (recommended)", EncryptionMethod.Aes256),
        ("AES-128", EncryptionMethod.Aes128),
    ];

    private static readonly (string Label, long? Bytes)[] Splits =
    [
        ("One file", null),
        ("100 MB parts (email, uploads)", 100L * 1024 * 1024),
        ("700 MB parts (CD)", 700L * 1024 * 1024),
        ("4 GB parts (FAT32 USB drives)", 4L * 1024 * 1024 * 1024 - 1),
    ];

    // The last choices are offered again next time.
    private int _levelIndex;
    private int _encryptionIndex;
    private bool _replaceExisting;
    private bool _openFolder = true;

    public async Task<string?> PickArchiveToOpenAsync()
    {
        var picker = new FileOpenPicker(window.AppWindow.Id) { CommitButtonText = "Open archive" };
        foreach (string extension in new[] { ".zip", ".zipx", ".z01", ".001" }) picker.FileTypeFilter.Add(extension);
        var result = await picker.PickSingleFileAsync();
        return result?.Path;
    }

    public async Task<IReadOnlyList<string>> PickFilesToAddAsync()
    {
        var picker = new FileOpenPicker(window.AppWindow.Id) { CommitButtonText = "Add" };
        picker.FileTypeFilter.Add("*");
        var results = await picker.PickMultipleFilesAsync();
        return results.Select(r => r.Path).ToList();
    }

    public async Task<string?> PickFolderToAddAsync()
    {
        var picker = new FolderPicker(window.AppWindow.Id) { CommitButtonText = "Add this folder" };
        var result = await picker.PickSingleFolderAsync();
        return result?.Path;
    }

    public async Task<string?> PickNewArchivePathAsync(string suggestedName)
    {
        var picker = new FileSavePicker(window.AppWindow.Id)
        {
            SuggestedFileName = Path.GetFileNameWithoutExtension(suggestedName),
            DefaultFileExtension = ".zip",
            CommitButtonText = "Save",
        };
        picker.FileTypeChoices.Add("ZIP archive", [".zip"]);
        var result = await picker.PickSaveFileAsync();
        if (result is null) return null;
        string path = result.Path;
        return path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? path : path + ".zip";
    }

    public async Task<ArchiveSettings?> AskArchiveSettingsAsync(string title, bool allowSplit)
    {
        var level = Combo("Compression", Levels.Select(l => l.Label), _levelIndex);
        var encryption = Combo("Encryption", Encryptions.Select(e => e.Label), _encryptionIndex);
        var password = new PasswordBox { Header = "Password", PlaceholderText = "At least 8 characters is a good idea" };
        var confirm = new PasswordBox { Header = "Type it again" };
        var passwordPanel = new StackPanel { Spacing = 8, Children = { password, confirm } };
        var split = Combo("Split into parts", Splits.Select(s => s.Label), 0);
        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };
        var note = Note("Anyone who has the password can open the files. If you forget it, the files can't be recovered.");

        void Sync()
        {
            bool encrypt = encryption.SelectedIndex > 0;
            passwordPanel.Visibility = encrypt ? Visibility.Visible : Visibility.Collapsed;
            note.Visibility = passwordPanel.Visibility;
        }

        encryption.SelectionChanged += (_, _) => Sync();
        Sync();

        var panel = new StackPanel { Spacing = 12, MinWidth = 360, Children = { level, encryption, passwordPanel, note } };
        if (allowSplit) panel.Children.Add(split);
        panel.Children.Add(error);

        var dialog = NewDialog(title, panel, "OK");
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (encryption.SelectedIndex > 0)
            {
                if (password.Password.Length == 0)
                {
                    error.Text = "Type a password, or choose No password.";
                    args.Cancel = true;
                }
                else if (password.Password != confirm.Password)
                {
                    error.Text = "The two passwords don't match.";
                    args.Cancel = true;
                }
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        _levelIndex = level.SelectedIndex;
        _encryptionIndex = encryption.SelectedIndex;
        var method = Encryptions[encryption.SelectedIndex].Method;
        return new ArchiveSettings(
            Levels[level.SelectedIndex].Level,
            method,
            method == EncryptionMethod.None ? null : password.Password,
            allowSplit ? Splits[split.SelectedIndex].Bytes : null);
    }

    public async Task<ExtractSettings?> AskExtractSettingsAsync(string suggestedFolder, int itemCount)
    {
        var folder = new TextBox { Header = "Extract to", Text = suggestedFolder, MinWidth = 320 };
        var browse = new Button { Content = "Browse…", VerticalAlignment = VerticalAlignment.Bottom };
        browse.Click += async (_, _) =>
        {
            var picker = new FolderPicker(window.AppWindow.Id) { CommitButtonText = "Extract here" };
            var result = await picker.PickSingleFolderAsync();
            if (result is not null) folder.Text = result.Path;
        };

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(folder);
        Grid.SetColumn(browse, 1);
        row.Children.Add(browse);

        var replace = new CheckBox { Content = "Replace files that already exist", IsChecked = _replaceExisting };
        var open = new CheckBox { Content = "Open the folder when done", IsChecked = _openFolder };
        string what = itemCount == 1 ? "1 item" : $"{itemCount.ToString("N0", CultureInfo.CurrentCulture)} items";
        var panel = new StackPanel { Spacing = 12, Children = { Note($"Extracting {what}."), row, replace, open } };

        var dialog = NewDialog("Extract", panel, "Extract");
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(folder.Text) || !Path.IsPathFullyQualified(folder.Text.Trim()))
            {
                folder.Header = "Extract to (choose a full folder path, like C:\\Users\\you\\Documents)";
                args.Cancel = true;
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        _replaceExisting = replace.IsChecked == true;
        _openFolder = open.IsChecked == true;
        return new ExtractSettings(folder.Text.Trim(), _replaceExisting ? OverwriteMode.Overwrite : OverwriteMode.Skip, _openFolder);
    }

    public async Task<string?> AskPasswordAsync(string archiveName, PasswordPrompt prompt)
    {
        var password = new PasswordBox { Header = "Password" };
        string message = prompt == PasswordPrompt.WrongPassword
            ? "That password didn't work. Check Caps Lock and try again."
            : $"Some files in {archiveName} are protected with a password.";
        var panel = new StackPanel { Spacing = 12, MinWidth = 320, Children = { Note(message), password } };
        var dialog = NewDialog(prompt == PasswordPrompt.WrongPassword ? "Wrong password" : "Password needed", panel, "OK");
        dialog.Opened += (_, _) => password.Focus(FocusState.Programmatic);
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? password.Password : null;
    }

    public async Task<string?> AskNewNameAsync(string currentName)
    {
        var name = new TextBox { Header = "New name", Text = currentName, MinWidth = 320 };
        name.Loaded += (_, _) =>
        {
            // Select the name without its extension, as Explorer does.
            int dot = currentName.LastIndexOf('.');
            name.Select(0, dot > 0 ? dot : currentName.Length);
            name.Focus(FocusState.Programmatic);
        };
        var dialog = NewDialog("Rename", name, "Rename");
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? name.Text : null;
    }

    public async Task<bool> ConfirmAsync(string title, string message, string confirmLabel)
    {
        var dialog = NewDialog(title, Note(message), confirmLabel);
        dialog.DefaultButton = ContentDialogButton.Close;
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        var dialog = NewDialog(title, Note(message), primary: null);
        dialog.CloseButtonText = "OK";
        await dialog.ShowAsync();
    }

    public async Task ShowIssuesAsync(string title, string summary, IReadOnlyList<OperationIssue> issues)
    {
        var list = new StackPanel { Spacing = 6 };
        foreach (var issue in issues.Take(500))
        {
            list.Children.Add(new TextBlock { Text = $"{issue.Name}: {issue.Message}", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        }

        if (issues.Count > 500) list.Children.Add(Note($"…and {(issues.Count - 500).ToString("N0", CultureInfo.CurrentCulture)} more."));
        var panel = new StackPanel
        {
            Spacing = 12,
            MinWidth = 420,
            Children = { Note(summary), new ScrollViewer { Content = list, MaxHeight = 320 } },
        };
        var dialog = NewDialog(title, panel, primary: null);
        dialog.CloseButtonText = "OK";
        await dialog.ShowAsync();
    }

    public void LaunchFile(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();

    public void OpenFolder(string path)
    {
        var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
        info.ArgumentList.Add(path);
        Process.Start(info)?.Dispose();
    }

    private ContentDialog NewDialog(string title, UIElement content, string? primary)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            XamlRoot = window.DialogRoot,
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
        };

        if (primary is not null)
        {
            dialog.PrimaryButtonText = primary;
            dialog.CloseButtonText = "Cancel";
            dialog.DefaultButton = ContentDialogButton.Primary;
        }

        return dialog;
    }

    private static ComboBox Combo(string header, IEnumerable<string> items, int selected)
    {
        var combo = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (string item in items) combo.Items.Add(item);
        combo.SelectedIndex = selected;
        return combo;
    }

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}
