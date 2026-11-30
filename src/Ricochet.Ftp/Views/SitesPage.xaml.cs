using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Ricochet.Ftp.Core.Diagnostics;
using Ricochet.Ftp.Core.Remote;
using Ricochet.Ftp.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace Ricochet.Ftp.Views;

/// <summary>
/// Saved sites beside the selected site's card, editor or file browser.
/// </summary>
/// <remarks>
/// The view model does the work. What lives here is what needs the window:
/// file and folder pickers, drag and drop with Explorer, the context menu,
/// and the keyboard shortcuts.
/// </remarks>
public sealed partial class SitesPage : UserControl
{
    public SitesPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Bindings.Update();
    }

    public static readonly DependencyProperty ShellProperty =
        DependencyProperty.Register(nameof(Shell), typeof(ShellViewModel), typeof(SitesPage), new PropertyMetadata(null, OnShellChanged));

    public ShellViewModel? Shell
    {
        get => (ShellViewModel?)GetValue(ShellProperty);
        set => SetValue(ShellProperty, value);
    }

    private static void OnShellChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var page = (SitesPage)sender;
        if (args.NewValue is ShellViewModel shell)
        {
            shell.Sites.Editor.PropertyChanged += page.OnEditorChanged;
        }
        page.Bindings.Update();
    }

    private BrowserViewModel? Browser => Shell?.Sites.Current;

    /// <summary>The password box can't be bound safely, so it is cleared
    /// whenever the editor opens and copied to the view model as it changes.</summary>
    private void OnEditorChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SiteEditorViewModel.IsOpen) && Shell?.Sites.Editor.IsOpen == true)
        {
            PasswordField.Password = string.Empty;
        }
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (Shell is not null) Shell.Sites.Editor.Password = PasswordField.Password;
    }

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tab } && Shell is not null) Shell.Sites.Tab = tab;
    }

    private async void OnSiteDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (Shell?.Sites.Selected is { } row && row.Session?.IsConnected != true) await Shell.Sites.ConnectAsync(row);
    }

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        if (Shell is null) return;
        var path = Core.Import.FileZillaImporter.DefaultPath;
        if (!File.Exists(path))
        {
            // Not in the usual place: let them find an exported file.
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".xml");
            Initialize(picker);
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            path = file.Path;
        }
        await Shell.Sites.ImportAsync(path);
    }

    private async void OnBrowseKeyClick(object sender, RoutedEventArgs e)
    {
        if (Shell is null) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");
        Initialize(picker);
        var file = await picker.PickSingleFileAsync();
        if (file is not null) Shell.Sites.Editor.KeyPath = file.Path;
    }

    private async void OnBrowseEditorLocalClick(object sender, RoutedEventArgs e)
    {
        if (Shell is null) return;
        var folder = await PickFolderAsync();
        if (folder is not null) Shell.Sites.Editor.LocalPath = folder;
    }

    private async void OnBrowseLocalClick(object sender, RoutedEventArgs e)
    {
        if (Browser is null) return;
        var folder = await PickFolderAsync();
        if (folder is not null) Browser.LocalFolder = folder;
    }

    private async void OnUploadClick(object sender, RoutedEventArgs e)
    {
        if (Browser is null) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");
        Initialize(picker);
        var files = await picker.PickMultipleFilesAsync();
        if (files.Count > 0) Browser.Upload(files.Select(f => f.Path));
    }

    private void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        Browser?.Download(SelectedRows());
    }

    private async void OnFileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (Browser is null) return;
        if ((e.OriginalSource as FrameworkElement)?.DataContext is FileRow row) await Browser.OpenAsync(row);
    }

    /// <summary>A right-click on an unselected row selects just that row, as
    /// Explorer does, so the menu acts on what was clicked.</summary>
    private void OnFileRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is FileRow row && !Files.SelectedItems.Contains(row))
        {
            Files.SelectedItems.Clear();
            Files.SelectedItems.Add(row);
        }
    }

    private async void OnFilesKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Browser is null || e.Key != VirtualKey.Enter) return;
        if (SelectedRows() is [var row])
        {
            e.Handled = true;
            await Browser.OpenAsync(row);
        }
    }

    private void OnFileMenuOpening(object sender, object e)
    {
        var rows = SelectedRows();
        var single = rows.Count == 1;
        MenuOpen.IsEnabled = single;
        MenuEdit.IsEnabled = single && !rows[0].IsDirectory;
        MenuRename.IsEnabled = single;
        foreach (var item in FileMenu.Items.OfType<MenuFlyoutItem>().Where(i => i != MenuOpen && i != MenuEdit && i != MenuRename))
        {
            item.IsEnabled = rows.Count > 0;
        }
    }

    private async void OnMenuOpen(object sender, RoutedEventArgs e)
    {
        if (Browser is not null && SelectedRows() is [var row]) await Browser.OpenAsync(row);
    }

    private async void OnMenuEdit(object sender, RoutedEventArgs e)
    {
        if (Browser is not null && SelectedRows() is [var row]) await Browser.EditAsync(row);
    }

    private void OnMenuDownload(object sender, RoutedEventArgs e) => Browser?.Download(SelectedRows());

    private async void OnMenuDownloadTo(object sender, RoutedEventArgs e)
    {
        if (Browser is null) return;
        var rows = SelectedRows();
        var folder = await PickFolderAsync();
        if (folder is not null) Browser.Download(rows, folder);
    }

    private async void OnMenuRename(object sender, RoutedEventArgs e)
    {
        if (Browser is not null && SelectedRows() is [var row]) await Browser.RenameAsync(row);
    }

    private void OnMenuCopyPath(object sender, RoutedEventArgs e)
    {
        var rows = SelectedRows();
        if (rows.Count == 0) return;
        var package = new DataPackage();
        package.SetText(string.Join(Environment.NewLine, rows.Select(r => r.Entry.FullPath)));
        Clipboard.SetContent(package);
    }

    private async void OnMenuDelete(object sender, RoutedEventArgs e)
    {
        if (Browser is not null) await Browser.DeleteAsync(SelectedRows());
    }

    private async void OnRenameKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (!FilesHaveFocus()) return;
        e.Handled = true;
        if (Browser is not null && SelectedRows() is [var row]) await Browser.RenameAsync(row);
    }

    private async void OnDeleteKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (!FilesHaveFocus()) return;
        e.Handled = true;
        if (Browser is not null) await Browser.DeleteAsync(SelectedRows());
    }

    private void OnUpKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        // Backspace in a text box deletes a character; only go up from the list.
        if (!FilesHaveFocus()) return;
        e.Handled = true;
        Browser?.Up.Execute(null);
    }

    private void OnRefreshKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (Visibility != Visibility.Visible || Browser is null) return;
        e.Handled = true;
        Browser.Refresh.Execute(null);
    }

    private void OnNewSiteKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (Visibility != Visibility.Visible || Shell is null) return;
        e.Handled = true;
        Shell.Sites.NewSite.Execute(null);
    }

    /// <summary>Ctrl+L: type a path to go to, like an address bar.</summary>
    private async void OnGoToKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (Visibility != Visibility.Visible || Browser is not { IsConnected: true } browser || Shell is null) return;
        e.Handled = true;
        var path = await Shell.Prompt.AskTextAsync(
            "GO TO", "Go to folder", "Type the full path of a folder on the server.", "Go", browser.Path, "/var/www");
        if (path is not null) await browser.NavigateAsync(path);
    }

    private void OnBrowserDragOver(object sender, DragEventArgs e)
    {
        if (Browser is not { IsConnected: true } browser || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        // Our own rows dragged within the list aren't an upload.
        if (e.DataView.Properties.ContainsKey("ricochet")) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = $"Upload to {browser.Path}";
        DropText.Text = $"Drop to upload to {browser.Path}";
        DropHint.Visibility = Visibility.Visible;
    }

    private async void OnBrowserDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (Browser is not { IsConnected: true } browser || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        browser.Upload(items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)));
    }

    protected override void OnDragLeave(DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        base.OnDragLeave(e);
    }

    /// <summary>
    /// Dragging files out to Explorer.
    /// </summary>
    /// <remarks>
    /// Explorer asks for the files only when they are dropped, so nothing is
    /// downloaded for a drag that is abandoned. Folders can't be dragged out
    /// this way; Download handles those.
    /// </remarks>
    private void OnFilesDragStarting(object sender, DragItemsStartingEventArgs e)
    {
        var browser = Browser;
        var rows = e.Items.OfType<FileRow>().Where(r => !r.IsDirectory).ToList();
        if (browser is null || Shell is null || rows.Count == 0)
        {
            e.Cancel = true;
            return;
        }

        var shell = Shell;
        var site = browser.Site;
        e.Data.Properties["ricochet"] = true;
        e.Data.RequestedOperation = DataPackageOperation.Copy;
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                var folder = Path.Combine(Path.GetTempPath(), "Ricochet", "drag", Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(folder);
                var fs = await shell.Pool.RentAsync(site, CancellationToken.None);
                var files = new List<IStorageItem>();
                try
                {
                    foreach (var row in rows)
                    {
                        var local = Path.Combine(folder, Core.Transfers.TransferQueue.LocalSafe(row.Name));
                        await using (var stream = File.Create(local))
                        {
                            await fs.DownloadAsync(row.Entry.FullPath, stream, 0, null, CancellationToken.None);
                        }
                        files.Add(await StorageFile.GetFileFromPathAsync(local));
                    }
                    shell.Pool.Return(site, fs);
                }
                catch
                {
                    await ConnectionPool.DiscardAsync(fs);
                    throw;
                }
                request.SetData(files);
            }
            catch (Exception ex)
            {
                Log.Warn("Drag out failed: " + ex.Message);
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    private bool FilesHaveFocus()
    {
        if (Visibility != Visibility.Visible) return false;
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (focused is not null)
        {
            if (focused == Files) return true;
            focused = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(focused);
        }
        return false;
    }

    private List<FileRow> SelectedRows() => Files.SelectedItems.OfType<FileRow>().ToList();

    private async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        Initialize(picker);
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private static void Initialize(object picker)
    {
        if (App.Window is { } window) WinRT.Interop.InitializeWithWindow.Initialize(picker, window.Handle);
    }
}
