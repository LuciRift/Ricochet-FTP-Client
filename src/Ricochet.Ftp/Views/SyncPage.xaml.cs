using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Ricochet.Ftp.ViewModels;
using Windows.Storage.Pickers;

namespace Ricochet.Ftp.Views;

/// <summary>Compare a local folder with a remote one, preview, then run.</summary>
public sealed partial class SyncPage : UserControl, INotifyPropertyChanged
{
    public SyncPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Bindings.Update();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static readonly DependencyProperty ShellProperty =
        DependencyProperty.Register(nameof(Shell), typeof(ShellViewModel), typeof(SyncPage), new PropertyMetadata(null, OnShellChanged));

    public ShellViewModel? Shell
    {
        get => (ShellViewModel?)GetValue(ShellProperty);
        set => SetValue(ShellProperty, value);
    }

    /// <summary>The empty state shows only when there is no plan and
    /// nothing is being worked out.</summary>
    public bool ShowEmptyState => Shell is { } shell && !shell.Sync.HasPlan && !shell.Sync.Busy;

    private static void OnShellChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var page = (SyncPage)sender;
        if (args.NewValue is ShellViewModel shell)
        {
            shell.Sync.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(SyncViewModel.HasPlan) or nameof(SyncViewModel.Busy) or nameof(SyncViewModel.ShowEmpty))
                {
                    page.PropertyChanged?.Invoke(page, new PropertyChangedEventArgs(nameof(ShowEmptyState)));
                }
            };
        }
        page.Bindings.Update();
    }

    private async void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        if (Shell is null) return;
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        if (App.Window is { } window) WinRT.Interop.InitializeWithWindow.Initialize(picker, window.Handle);
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null) Shell.Sync.LocalPath = folder.Path;
    }

    private void OnShowTransfersClick(object sender, RoutedEventArgs e) => App.Window?.ShowTransfers();
}
